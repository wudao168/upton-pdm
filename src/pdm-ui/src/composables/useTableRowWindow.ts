import { nextTick, onBeforeUnmount, onMounted, ref, watch, type Ref } from 'vue'

export const minimumWindowedRows = 40
const bufferRows = 8

/** Keep native row anchors, selection and focused editors while deferring distant controls. */
export function useTableRowWindow(viewport: Ref<HTMLElement | null>, table: Ref<HTMLTableElement | null>, rows: Ref<readonly unknown[]>, enabled: Ref<boolean>) {
  const start = ref(0)
  const end = ref(Number.POSITIVE_INFINITY)
  const focusedKey = ref<string>()
  const showAll = ref(false)
  let resize: ResizeObserver | undefined

  function measure() {
    if (!enabled.value) return
    const host = viewport.value
    const body = table.value?.tBodies[0]
    if (!host || !body?.rows.length || !host.clientHeight || !table.value?.getClientRects().length) return
    const bounds = host.getBoundingClientRect()
    const measuredRows = body.rows
    // Binary search uses actual row heights, including zoom, validation messages and custom fonts.
    function firstRowBelow(y: number) {
      let low = 0
      let high = measuredRows.length
      while (low < high) {
        const middle = Math.floor((low + high) / 2)
        if (measuredRows[middle]!.getBoundingClientRect().bottom <= y) low = middle + 1
        else high = middle
      }
      return low
    }
    start.value = Math.max(0, (Math.floor(firstRowBelow(bounds.top) / bufferRows) - 1) * bufferRows)
    end.value = (Math.ceil((firstRowBelow(bounds.bottom) + 1) / bufferRows) + 1) * bufferRows
  }

  function revealAll() {
    if (enabled.value && viewport.value?.clientHeight) showAll.value = true
  }
  function resume() { showAll.value = false; measure() }
  function onKey(event: KeyboardEvent) {
    const key = event.key.toLowerCase()
    const textField = event.target instanceof Element && event.target.closest('input, textarea, [contenteditable="true"]')
    if ((event.ctrlKey || event.metaKey) && (['f', 'g', 'p'].includes(key) || !textField && ['a', 'c'].includes(key))) revealAll()
    else if (event.key === 'Tab' && viewport.value?.contains(event.target as Node)) revealAll()
  }
  function onTextSelection(event: Event) {
    if (!(event.target instanceof Element) || !event.target.closest('input, textarea, [contenteditable="true"]')) revealAll()
  }
  function rowKey(target: EventTarget | null) {
    const row = target instanceof Element ? target.closest('tr') : null
    return row?.dataset.bomGroupKey ?? row?.dataset.rowIndex
  }
  function rememberFocus(event: FocusEvent) {
    focusedKey.value = rowKey(event.target)
  }
  function forgetFocus(event: FocusEvent) {
    if (rowKey(event.relatedTarget) !== focusedKey.value) focusedKey.value = undefined
  }
  function focusPlaceholder(event: FocusEvent) {
    const position = (event.currentTarget as HTMLElement).closest('tr')?.sectionRowIndex
    revealAll()
    if (position !== undefined) void nextTick(() => table.value?.tBodies[0]?.rows[position]?.querySelector<HTMLElement>('input:enabled, button:enabled, select:enabled')?.focus({ preventScroll: true }))
  }
  function visible(position: number, key: number | string) {
    return showAll.value || (position >= start.value && position < end.value) || focusedKey.value === String(key)
  }

  watch([rows, table, enabled], measure, { flush: 'post' })
  watch(viewport, (host, old) => {
    resize?.disconnect()
    old?.removeEventListener('scroll', measure)
    host?.addEventListener('scroll', measure, { passive: true })
    if (host && typeof ResizeObserver !== 'undefined') {
      resize = new ResizeObserver(measure)
      resize.observe(host)
    }
    measure()
  }, { flush: 'post' })
  onMounted(() => {
    window.addEventListener('keydown', onKey, true)
    window.addEventListener('beforeprint', revealAll)
    window.addEventListener('afterprint', resume)
    window.addEventListener('blur', revealAll)
  })
  onBeforeUnmount(() => {
    viewport.value?.removeEventListener('scroll', measure)
    resize?.disconnect()
    window.removeEventListener('keydown', onKey, true)
    window.removeEventListener('beforeprint', revealAll)
    window.removeEventListener('afterprint', resume)
    window.removeEventListener('blur', revealAll)
  })
  return { visible, revealAll, resume, onTextSelection, rememberFocus, forgetFocus, focusPlaceholder }
}
