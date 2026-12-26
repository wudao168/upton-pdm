import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch, type Ref } from 'vue'
import { createClientUuid } from './clientId'
import { requestJson } from './api'
import { userErrorMessage } from './userErrorMessage'
import type { ReleaseReviewTiming } from './types'

export interface ReviewEntry {
  key: string
  kind: 'drawing' | 'pdf' | 'item' | 'node'
  id: string
  versionId?: string
  label: string
  detail: string
  requiredMs: number
  elapsedMs: number
  complete: boolean
  pageCount: number
  pagesMs: number[]
}
export interface ReviewProgress {
  revision: string
  timing: ReleaseReviewTiming
  elapsedMs: number
  remainingMs: number
  complete: boolean
  entries: ReviewEntry[]
  delta?: boolean
}
export interface ReviewContext {
  taskId: string
  token?: string
  assigned?: boolean
  emergency?: boolean
  drawing?: { documentId: string; versionId: string; ready: boolean }
}
export interface Sheet {
  page: number
  pageCount: number
}
interface NativeSheet extends Sheet {
  documentId: string
  versionId: string
  active: boolean
  idleSeconds: number
}
type ReviewTarget = { key: string } & Partial<Sheet>

export function reviewTime(ms: number) {
  const total = Math.max(0, Math.ceil(ms / 1000))
  return [Math.floor(total / 60), total % 60].map(x => String(x).padStart(2, '0')).join(':')
}

// 放在非当前页、折叠的明细、被对话框或浮动表头遮住的行都不参与计时。
function visible(element?: HTMLElement | null) {
  if (!element?.isConnected || !document.elementFromPoint) return false
  const box = element.getBoundingClientRect()
  const x = (Math.max(0, box.left) + Math.min(innerWidth, box.right)) / 2
  const y = (box.top + box.bottom) / 2
  return box.width > 0 && box.height > 0 && x > 0 && x < innerWidth && y > 0 && y < innerHeight
    && element.contains(document.elementFromPoint(x, y))
}

function currentItem(element: HTMLElement, items: ReviewEntry[]) {
  const candidates = new Map(items.filter(x => !x.complete).map(x => [x.id, x.key]))
  if (!candidates.size) return
  const scope = element.closest('[data-review-scope]') ?? element
  for (const row of scope.querySelectorAll<HTMLElement>('[data-review-key],[data-review-item]')) {
    const key = row.dataset.reviewKey || row.dataset.reviewItem?.split(' ').map(id => candidates.get(id)).find(Boolean)
    if (key && (!row.dataset.reviewKey || items.some(x => x.key === key && !x.complete)) && visible(row)) return { key }
  }
}

export function useReleaseReviewProgress(props: ReviewContext, root: Ref<HTMLElement | undefined>,
  pdf: Ref<{ key: string; sheet?: Sheet; canvas?: HTMLElement } | undefined>) {
  const state = shallowRef<ReviewProgress>()
  const error = ref('')
  const pause = ref('')
  const activeKey = ref('')
  const entries = computed(() => state.value?.entries ?? [])
  const drawing = computed(() => entries.value.find(e => e.kind === 'drawing' && e.id === props.drawing?.documentId
    && (!e.versionId || e.versionId === props.drawing?.versionId)))
  const items = computed(() => entries.value.filter(e => e.kind === 'item'))
  const complete = computed(() => !error.value && state.value?.complete === true)
  const drawingReady = computed(() => !error.value && props.drawing?.ready && drawing.value?.complete === true)
  let sessionId = '', generation = 0, busy = false, rerun = false
  let lastInput = Date.now(), lastSheet = 0
  const nativeSheet = shallowRef<NativeSheet>()
  let timer: ReturnType<typeof setInterval>
  const activity = () => { lastInput = Date.now() }
  function nativePage(event: Event) {
    const sheet = (event as CustomEvent<NativeSheet>).detail
    if (!props.drawing || sheet?.documentId !== props.drawing.documentId || sheet.versionId !== props.drawing.versionId) return
    const native = nativeSheet.value
    const changed = native?.page !== sheet.page || native?.active !== sheet.active || native?.pageCount !== sheet.pageCount
    nativeSheet.value = sheet
    lastSheet = Date.now()
    if (changed) void sync()
  }
  function paused(message: string) { pause.value = message; return undefined }
  function target(): ReviewTarget | undefined {
    if (!state.value || !root.value || complete.value) return
    const now = Date.now()
    const native = nativeSheet.value
    const client = native && now - lastSheet < 2500 ? native : undefined
    if (document.hidden || (!document.hasFocus() && !client?.active) || root.value.getClientRects().length === 0)
      return paused('后台暂停计时')
    const idle = Math.min((now - lastInput) / 1000, client?.active ? client.idleSeconds : Infinity)
    if (idle >= state.value.timing.idleSeconds) return paused('长时间无操作，继续查看以恢复计时')
    pause.value = ''
    if (pdf.value) {
      const { key, sheet, canvas } = pdf.value
      if (sheet && visible(canvas) && entries.value.some(x => x.key === key && !x.complete)) return { key, ...sheet }
      return
    }
    const showingDrawing = drawing.value && !drawing.value.complete && props.drawing?.ready && visible(root.value)
    if (drawing.value && showingDrawing) {
      if (client?.active && client.page > 0 && client.page <= client.pageCount)
        return { key: drawing.value.key, page: client.page, pageCount: client.pageCount }
      pause.value = client
        ? '原图暂未显示有效页码，请将客户端切到前台或重新打开原图。'
        : '未收到原图页码，请确认 Windows 客户端已更新并重新打开图纸。'
    }
    const row = currentItem(root.value, items.value)
    if (row) return row
    if (showingDrawing) return
    const node = entries.value.find(x => x.kind === 'node' && !x.complete)
    if (node && visible(root.value)) return { key: node.key }
    return paused(items.value.some(x => !x.complete) ? '请继续查看未审明细' : '请查看未审图页')
  }

  // 计时由服务端按相邻心跳结算。每次最多发送一个可见对象，切页不携带上一页时长。
  async function sync() {
    if (error.value || complete.value || !props.taskId) return
    if (busy) { rerun = true; return }
    if (!props.token) { error.value = '请重新登录后核对审核进度。'; return }
    const selected = target()
    if (!selected && state.value && !activeKey.value) return
    const current = generation
    busy = true
    activeKey.value = selected?.key ?? ''
    try {
      const value = await requestJson<ReviewProgress>('/api/release-review-progress/' + encodeURIComponent(props.taskId), {
        method: 'POST', cache: 'no-store', body: JSON.stringify({
          sessionId, emergency: Boolean(props.emergency), assigned: Boolean(props.assigned),
          revision: state.value?.revision, ...selected,
        }),
      }, props.token, 8000, '读取审核进度超时，请重试。')
      if (current !== generation) return
      const old = state.value
      if (!value?.revision || !value.timing || !Array.isArray(value.entries)
        || (old && old.revision !== value.revision) || (value.delta && !old)) {
        error.value = '审核资料已变化或暂不可用，请刷新审批单后重新核对。'
        return
      }
      if (value.delta && old) {
        const changes = new Map(value.entries.map(e => [e.key, e]))
        state.value = { ...value, entries: old.entries.map(e => changes.get(e.key) ?? e) }
      } else state.value = value
      if (value.complete) { activeKey.value = ''; pause.value = '' }
      else if (!old || (selected && value.entries.some(e => e.key === selected.key && e.complete))) {
        await nextTick()
        rerun = true
      }
    } catch (cause) {
      if (current === generation) error.value = cause instanceof Error && /[\u3400-\u9fff]/.test(cause.message)
        ? '审核进度未同步。' + userErrorMessage(cause.message)
        : '审核进度未同步，请核对网络和审批资格后重试。'
    } finally {
      if (current === generation) {
        busy = false
        if (rerun) { rerun = false; void sync() }
      }
    }
  }
  function reload() {
    generation++
    sessionId = createClientUuid()
    state.value = undefined
    activeKey.value = pause.value = error.value = ''
    busy = rerun = false
    activity()
    void sync()
  }
  const inputEvents = ['pointermove', 'pointerdown', 'keydown', 'touchmove', 'wheel']
  watch([() => props.taskId, () => props.token, () => props.emergency, () => props.assigned], reload, { flush: 'sync' })
  watch([() => props.drawing?.documentId, () => props.drawing?.versionId], () => { nativeSheet.value = undefined }, { flush: 'sync' })
  watch([() => props.drawing?.ready, () => props.drawing?.documentId, () => pdf.value?.sheet], sync, { flush: 'post' })
  onMounted(() => {
    reload()
    timer = setInterval(sync, 1000)
    for (const name of inputEvents) window.addEventListener(name, activity, { passive: true, capture: true })
    window.addEventListener('pdm-review-sheet', nativePage)
    window.addEventListener('blur', sync)
    window.addEventListener('focus', sync)
    document.addEventListener('visibilitychange', sync)
  })
  onBeforeUnmount(() => {
    generation++
    clearInterval(timer)
    for (const name of inputEvents) window.removeEventListener(name, activity, true)
    window.removeEventListener('pdm-review-sheet', nativePage)
    window.removeEventListener('blur', sync)
    window.removeEventListener('focus', sync)
    document.removeEventListener('visibilitychange', sync)
  })
  return { state, error, pause, activeKey, entries, items, drawing, drawingReady, complete, reload, nativeSheet }
}
