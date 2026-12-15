import { onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { requestJson, PdmApiError } from './api'
import { validateBoard, type BoardSnapshot } from './projectBoards'
import type { Period } from './portfolio'

export interface ReportAccess {
  token?: string
  companyId?: string
  currentUsername?: string
  companyName?: string
  active?: boolean
}
const checkMs = 5 * 60_000
const updatingMs = 4_000
const foreground = () => !document.hidden

/** 两块内屏复用同一份脱敏快照。权限或可见性变化时立即丢弃原账号的数据。 */
export function useProjectBoards(access: ReportAccess, enabled: () => boolean, period: () => Period) {
  const snapshot = shallowRef<BoardSnapshot>()
  const error = ref('')
  const loading = ref(false)
  let request: AbortController | undefined
  let timer: number | undefined

  function clear() {
    window.clearTimeout(timer)
    request?.abort()
    request = undefined
    loading.value = false
    snapshot.value = undefined
    error.value = ''
  }
  async function refresh(manual = false) {
    if (!enabled() || !foreground() || request) return
    window.clearTimeout(timer)
    if (!access.token) {
      error.value = '请登录后查看授权范围内的看板。'
      return
    }
    const current = new AbortController()
    request = current
    loading.value = true
    error.value = ''
    let retry = true
    try {
      const selected = period()
      const url = '/api/project-report/boards?period=' + selected + (manual ? '&refresh=true' : '')
      const data = await requestJson<BoardSnapshot>(url, { signal: current.signal }, access.token,
        120_000, '读取看板超时，请稍后重试。')
      if (request === current) snapshot.value = validateBoard(data, selected)
    } catch (reason) {
      if (current !== request) return
      snapshot.value = undefined
      const status = reason instanceof PdmApiError ? reason.status : 0
      retry = status !== 401 && status !== 403
      error.value = status === 401 ? '登录已过期，请重新登录。'
        : status === 403 ? '当前账号没有查看项目报表的权限。'
        : '看板读取失败，请稍后刷新重试。'
    } finally {
      if (current === request) {
        loading.value = false
        request = undefined
        if (retry) timer = window.setTimeout(() => void refresh(), snapshot.value?.snapshotRefreshing ? updatingMs : checkMs)
      }
    }
  }
  function validateAccess() {
    clear()
    void refresh()
  }
  watch([() => access.token, () => access.companyId, () => access.currentUsername, enabled, period],
    (next, prev) => {
      if (prev?.length && next.slice(0,-1).every((v,i) => v === prev[i])) {
        // 只切换趋势周时保留原图，待整份新快照可用后再更新。
        request?.abort()
        request = undefined
        void refresh()
      } else validateAccess()
    }, { immediate: true })
  onMounted(() => {
    window.addEventListener('pdm-authorization-changed', validateAccess)
    document.addEventListener('visibilitychange', validateAccess)
  })
  onBeforeUnmount(() => {
    clear()
    window.removeEventListener('pdm-authorization-changed', validateAccess)
    document.removeEventListener('visibilitychange', validateAccess)
  })
  return { snapshot, error, loading, refresh }
}
