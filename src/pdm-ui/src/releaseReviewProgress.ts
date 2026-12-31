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
  viewedPages?: boolean[] | null
}
export interface ReviewProgress {
  revision: string
  timing: ReleaseReviewTiming
  elapsedMs: number
  remainingMs: number
  complete: boolean
  entries: ReviewEntry[]
  details?: Pick<ReviewEntry, 'id' | 'label' | 'detail'>[] | null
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
  // 整秒心跳的网络抖动不显示为一长串毫秒，最后一秒保留实际剩余值。
  const value = ms < 1000 ? Math.max(0, ms) : Math.ceil(ms / 100) * 100
  const total = Math.floor(value / 1000)
  const clock = [Math.floor(total / 60), total % 60].map(x => String(x).padStart(2, '0')).join(':')
  return value % 1000 ? clock + '.' + String(value % 1000).padStart(3, '0').replace(/0+$/, '') : clock
}

// 图纸仍需在前台显示。明细清单独立计时，无需检测每一行的位置。
function visible(element?: HTMLElement | null) {
  if (!element?.isConnected || !document.elementFromPoint) return false
  const box = element.getBoundingClientRect()
  const x = (Math.max(0, box.left) + Math.min(innerWidth, box.right)) / 2
  const y = (box.top + box.bottom) / 2
  return box.width > 0 && box.height > 0 && x > 0 && x < innerWidth && y > 0 && y < innerHeight
    && element.contains(document.elementFromPoint(x, y))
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
  const itemTimer = computed(() => entries.value.find(e => e.kind === 'item'))
  const items = computed(() => state.value?.details ?? entries.value.filter(e => e.kind === 'item'))
  const complete = computed(() => !error.value && state.value?.complete === true)
  const drawingReady = computed(() => !error.value && props.drawing?.ready && drawing.value?.complete === true)
  let sessionId = '', generation = 0, busy = false, rerun = false
  let lastInput = Date.now(), lastSheet = 0
  const nativeSheet = shallowRef<NativeSheet>()
  let timer: ReturnType<typeof setTimeout> | undefined
  let idlePaused = false
  const activity = () => {
    lastInput = Date.now()
    if (idlePaused) void sync()
  }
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
    idlePaused = false
    if (!state.value || !root.value || complete.value) return
    const now = Date.now()
    const native = nativeSheet.value
    const client = native && now - lastSheet < 2500 ? native : undefined
    if (document.hidden || (!document.hasFocus() && !client?.active) || root.value.getClientRects().length === 0)
      return paused('已暂停 · 请将审核窗口切回前台')
    const idle = Math.min((now - lastInput) / 1000, client?.active ? client.idleSeconds + (now - lastSheet) / 1000 : Infinity)
    if (state.value.timing.idleSeconds > 0 && idle >= state.value.timing.idleSeconds) {
      idlePaused = true
      return paused('已暂停 · 长时间无操作，移动鼠标或按键继续')
    }
    pause.value = ''
    if (pdf.value) {
      const { key, sheet, canvas } = pdf.value
      if (sheet && visible(canvas) && entries.value.some(x => x.key === key && !x.complete)) return { key, ...sheet }
      return paused('已暂停 · 请查看尚未完成的图页或返回审批')
    }
    const showingDrawing = drawing.value && !drawing.value.complete && props.drawing?.ready && visible(root.value)
    if (drawing.value && showingDrawing) {
      if (client?.active && client.page > 0 && client.page <= client.pageCount)
        return { key: drawing.value.key, page: client.page, pageCount: client.pageCount }
      pause.value = client
        ? '原图暂未显示有效页码，请将客户端切到前台或重新打开原图。'
        : '未收到原图页码，请确认 Windows 客户端已更新并重新打开图纸。'
    }
    if (showingDrawing) return
    if (itemTimer.value && !itemTimer.value.complete) return { key: itemTimer.value.key }
    const node = entries.value.find(x => x.kind === 'node' && !x.complete)
    if (node) return { key: node.key }
    return paused('已暂停 · 请查看未审图页')
  }

  // 只在接近阈值时缩短心跳。每次请求结束后安排下一次，避免并发计时。
  function schedule() {
    if (error.value || complete.value || !props.taskId) return
    const active = entries.value.find(e => e.key === activeKey.value)
    const remaining = active ? active.requiredMs - active.elapsedMs : 0
    const idleMs = (state.value?.timing.idleSeconds ?? 0) * 1000
    const idleLeft = active && idleMs > 0 ? idleMs - (Date.now() - Math.max(lastInput, lastSheet - (nativeSheet.value?.idleSeconds ?? 0) * 1000)) : Infinity
    timer = setTimeout(sync, Math.max(1, Math.min(1000, remaining > 0 ? remaining : Infinity, idleLeft)))
  }
  async function sync() {
    if (error.value || complete.value || !props.taskId) return
    if (busy) { rerun = true; return }
    if (!props.token) { error.value = '请重新登录后核对审核进度。'; return }
    clearTimeout(timer)
    const selected = target()
    if (!selected && state.value && !activeKey.value) return schedule()
    const current = generation
    busy = true
    activeKey.value = selected?.key ?? ''
    try {
      const value = await requestJson<ReviewProgress>('/api/release-review-progress/' + encodeURIComponent(props.taskId), {
        method: 'POST', cache: 'no-store', body: JSON.stringify({
          sessionId, emergency: Boolean(props.emergency), assigned: Boolean(props.assigned),
          revision: state.value?.revision, idle: idlePaused, ...selected,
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
        state.value = { ...value, details: old.details, entries: old.entries.map(e => changes.get(e.key) ?? e) }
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
        else schedule()
      }
    }
  }
  function reload() {
    generation++
    clearTimeout(timer)
    idlePaused = false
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
    for (const name of inputEvents) window.addEventListener(name, activity, { passive: true, capture: true })
    window.addEventListener('pdm-review-sheet', nativePage)
    window.addEventListener('blur', sync)
    window.addEventListener('focus', sync)
    document.addEventListener('visibilitychange', sync)
  })
  onBeforeUnmount(() => {
    generation++
    clearTimeout(timer)
    for (const name of inputEvents) window.removeEventListener(name, activity, true)
    window.removeEventListener('pdm-review-sheet', nativePage)
    window.removeEventListener('blur', sync)
    window.removeEventListener('focus', sync)
    document.removeEventListener('visibilitychange', sync)
  })
  return { state, error, pause, activeKey, entries, items, drawing, drawingReady, complete, reload, nativeSheet }
}
