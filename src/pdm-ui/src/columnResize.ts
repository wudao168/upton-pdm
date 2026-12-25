import { watch, type App, type ComponentPublicInstance, type Ref } from 'vue'
import type { TableInstance } from 'element-plus'
import { readTablePreference, tablePreferenceVersion, writeTablePreference } from './plmTablePreferences'
import { ElMessage } from './statusMessage'
import { isInactiveDom } from './activeDom'

const nameColumn = 'pdm-name-column'
const isNameColumn = (title = '') => /^[^/／]*名称$/.test(title.replace(/[\s*↑↓▲▼]/g, ''))

const minimumWidth = 32
const hasFixedWidth = (column: { className?: string; type?: string }) => column.type === 'selection' || column.type === 'expand' || column.className?.split(/\s+/).includes('pdm-column-fixed-width') === true

type HeaderPosition = { start: number; span: number }
function htmlHeaders(table: HTMLTableElement) {
  const positions = new Map<HTMLTableCellElement, HeaderPosition>()
  const occupied: number[] = []
  let count = 0
  for (const [rowIndex, row] of Array.from(table.tHead?.rows ?? []).entries()) {
    let column = 0
    for (const cell of Array.from(row.cells)) {
      while ((occupied[column] ?? 0) > rowIndex) column++
      positions.set(cell, { start: column, span: cell.colSpan })
      for (let offset = 0; offset < cell.colSpan; offset++) occupied[column + offset] = rowIndex + cell.rowSpan
      column += cell.colSpan
    }
    count = Math.max(count, column)
  }
  return { positions, count }
}

export function resizeColumn(widths: number[], index: number, delta: number) {
  const result = [...widths]
  const peers = index < widths.length - 1 ? widths.map((_, i) => i).slice(index + 1) : [index - 1]
  if (peers[0] === undefined || peers[0] < 0) return result
  if (delta < 0) {
    const change = Math.max(delta, Math.min(minimumWidth, widths[index]!) - widths[index]!)
    result[index]! += change
    result[peers[0]]! -= change
  } else {
    let remaining = delta
    for (const peer of peers) {
      const change = Math.min(remaining, widths[peer]! - Math.min(minimumWidth, widths[peer]!))
      result[index]! += change
      result[peer]! -= change
      remaining -= change
      if (remaining <= 0) break
    }
  }
  return result
}

export function fitColumnWidths(widths: number[], space: number) {
  const total = widths.reduce((sum, width) => sum + width, 0)
  return total > 0 && space > 0 ? widths.map(width => width * space / total) : widths
}

/** 宽字段目录保留最小列宽；剩余空间按比例分配，空间不足时由表格内部滚动。 */
export function readableColumnWidths(widths: number[], minimums: number[], space: number, fixed: boolean[] = []) {
  const result = minimums.map((minimum, index) => fixed[index] ? minimum : Math.max(minimum, widths[index] ?? minimum))
  const extra = Math.max(0, space - result.reduce((sum, width) => sum + width, 0))
  const flexible = result.reduce((sum, width, index) => sum + (fixed[index] ? 0 : width), 0)
  return result.map((width, index) => fixed[index] || !flexible ? width : width + extra * width / flexible)
}

// 旧偏好按原表格宽度保存。仅在显式提供下限的表格中，保留各列高于下限的空间比例。
export function restoredColumnWidths(values: number[], floors: number[], space: number, compact: number[] = []) {
  if (floors.length !== values.length || floors.some(x => !Number.isFinite(x) || x < 0)) return null
  const fixed = compact.reduce((sum, value) => sum + value, 0)
  const desired = compact.concat(fitColumnWidths(values.slice(compact.length), Math.max(0, space - fixed)))
  const free = Math.max(0, space - floors.reduce((sum, value) => sum + value, 0))
  const surplus = desired.map((width, i) => Math.max(0, width - floors[i]!))
  const total = surplus.reduce((sum, value) => sum + value, 0)
  return floors.map((minimum, i) => minimum + (total > 0 ? free * surplus[i]! / total : 0))
}

/** Keep headed-table styles independent of changes inside body cells. */
export function syncTableHeaderStyle(table: HTMLElement) {
  if (table instanceof HTMLTableElement) table.toggleAttribute('data-pdm-headed', table.tHead !== null)
}

/** Delegated events also cover tables inside lazily mounted dialogs. */
export function installColumnResize(app: App, owner: Document = document) {
  const elementTables = new WeakMap<HTMLElement, TableInstance>()
  const observers = new WeakMap<ComponentPublicInstance, ResizeObserver>()
  const fitters = new WeakMap<ComponentPublicInstance, () => void>()
  const readableMinimums = new WeakMap<object, number>()
  const manualWidths = new WeakMap<HTMLElement, { key: string | null; schema: string; widths: number[] }>()
  let drag: { root: HTMLElement; key: string | null; startX: number; widths: number[]; current?: number[]; index: number; apply: (widths: number[]) => void } | null = null
  let disposed = false, restoreQueued = false
  const label = (text: string) => text.replace(/\d{4}[-/]\d{1,2}[-/]\d{1,2}|\d{1,2}[-/]\d{1,2}/g, '').replace(/\s+/g, ' ').trim()
  function preferenceKey(root: HTMLElement, columns: string[]) {
    try {
      const scope = JSON.parse(owner.querySelector('[data-pdm-preference-scope]')?.getAttribute('data-pdm-preference-scope') ?? '[]') as string[]
      if (!scope[0] || !columns.length) return null
      const path = []
      for (let node: HTMLElement | null = root; node && node !== owner.body; node = node.parentElement) {
        const classes = [...node.classList].filter(value => !/^(el-|is-|has-|theme-)|^pdm-(fit-columns|columns-resized|resized-grid-list|column-resize-edge|column-scroll)$/.test(value)).sort()
        path.push([node.tagName, classes, node.getAttribute('data-navigation-page'), label(node.getAttribute('aria-label') ?? '')])
        if (node.hasAttribute('data-pdm-preference-scope')) break
      }
      return 'upton-plm-column-widths:v1:' + JSON.stringify([scope, path, columns])
    } catch { return null }
  }
  function savedWidths(key: string | null, count: number): number[] | null {
    try {
      const values: unknown = key ? JSON.parse(readTablePreference(key) ?? 'null') : null
      return Array.isArray(values) && values.length === count && values.every(value => typeof value === 'number' && Number.isFinite(value) && value > 0 && value < 1_000_000) ? values : null
    } catch { return null }
  }
  function saveWidths(key: string | null, widths: number[]) {
    if (key) void writeTablePreference(key, JSON.stringify(widths)).catch(() => ElMessage.warning('列宽同步失败，当前调整已保留在本机，请稍后重试。'))
  }
  function elementSchema(table: TableInstance) {
    return table.store.states.columns.value.map(column => JSON.stringify([column.property, column.type, label(column.label ?? '')]))
  }
  function htmlSchema(structure: ReturnType<typeof htmlHeaders>) {
    const columns = [...structure.positions].map(([cell, position]) => JSON.stringify([label(cell.dataset.pdmColumnKey ?? cell.textContent ?? ''), position.start, position.span, cell.rowSpan]))
    const compact = structure.positions.keys().next().value?.closest('table')?.dataset.pdmCompactColumns
    return compact ? [...columns, `compact:${compact}`] : columns
  }
  function applyGrid(root: HTMLElement, widths: number[], gantt: boolean) {
    const property = gantt ? '--pdm-resized-gantt-columns' : '--pdm-resized-list-columns'
    const value = widths.map(width => gantt ? `${width}px` : `minmax(0, ${width}fr)`).join(' ')
    if (root.style.getPropertyValue(property) !== value) root.style.setProperty(property, value)
    if (gantt) root.style.setProperty('--pdm-resized-gantt-width', `${widths.reduce((sum, width) => sum + width, 0)}px`)
    root.classList.add(gantt ? 'pdm-columns-resized' : 'pdm-resized-grid-list')
  }
  function applyHtml(table: HTMLTableElement, structure: ReturnType<typeof htmlHeaders>, values: number[], compact: number[] = []) {
    let group = table.querySelector(':scope > colgroup')
    if (!group) { group = owner.createElement('colgroup'); table.prepend(group) }
    if (group.children.length !== structure.count) group.replaceChildren(...values.map(() => owner.createElement('col')))
    const total = values.slice(compact.length).reduce((sum, value) => sum + value, 0)
    const fixed = compact.reduce((sum, value) => sum + value, 0)
    const readableWidth = Math.max(0, Number(table.dataset.pdmMinWidth) || 0)
    const flexibleSpace = Math.max(0, Math.max(availableWidth(table.parentElement!), readableWidth) - fixed)
    const fitted = table.dataset.pdmColumnMinimums
      ? restoredColumnWidths(values, table.dataset.pdmColumnMinimums.split(',').map(Number), flexibleSpace + fixed, compact)
      : null
    const width = (start: number, span: number) => {
      if (fitted) return fitted.slice(start, start + span).reduce((sum, value) => sum + value, 0) + 'px'
      const pixels = compact.slice(start, start + span).reduce((sum, value) => sum + value, 0)
      const ratio = values.slice(start, start + span).reduce((sum, value, offset) => sum + (start + offset < compact.length ? 0 : value), 0) / total
      return compact.length ? `${pixels + ratio * flexibleSpace}px` : `${ratio * 100}%`
    }
    Array.from(group.children).forEach((column, index) => { (column as HTMLElement).style.setProperty('width', width(index, 1), 'important') })
    for (const [cell, position] of structure.positions) cell.style.width = width(position.start, position.span)
    table.style.setProperty('width', '100%', 'important')
    table.style.setProperty('min-width', `${readableWidth}px`, 'important')
    table.style.setProperty('max-width', readableWidth ? 'none' : '100%', 'important')
    table.classList.add('pdm-fit-columns', 'pdm-columns-resized'); table.style.tableLayout = 'fixed'
    table.parentElement?.classList.add('pdm-column-scroll')
  }
  // 复用列宽计算的表头位置，仅在列位置或表格行变化时更新原生表格。
  const nameLayouts = new WeakMap<HTMLTableElement, string>()
  function syncNames(table: HTMLTableElement, structure: ReturnType<typeof htmlHeaders>) {
    const indices = new Set<number>()
    for (const [cell, pos] of structure.positions) {
      const match = pos.span === 1 && isNameColumn(cell.textContent ?? '')
      cell.classList.toggle(nameColumn, match)
      if (match) indices.add(pos.start)
    }
    const key = [...indices].join(',')
    if (nameLayouts.get(table) === key) return
    const previous = table.hasAttribute('data-pdm-names')
    nameLayouts.set(table, key)
    table.toggleAttribute('data-pdm-names', !!key)
    if (!previous && !key) return
    for (const body of table.tBodies) {
      const occupied: number[] = []
      for (const [i, row] of Array.from(body.rows).entries()) {
        let index = 0
        for (const cell of row.cells) {
          while ((occupied[index] ?? 0) > i) index++
          cell.classList.toggle(nameColumn, cell.colSpan === 1 && indices.has(index))
          if (cell.rowSpan !== 1) for (let j = index; j < index + cell.colSpan; j++) occupied[j] = cell.rowSpan ? i + cell.rowSpan : Infinity
          index += cell.colSpan
        }
      }
    }
  }
  function restoreTables() {
    for (const root of owner.querySelectorAll<HTMLElement>('table, .pdm-gantt-table, .pdm-project-browser-list')) {
      syncTableHeaderStyle(root)
      if (isInactiveDom(root)) continue
      if (drag?.root === root || root.closest('.el-table')) continue
      if (root instanceof HTMLTableElement) {
        const structure = htmlHeaders(root)
        syncNames(root, structure)
        const schema = htmlSchema(structure)
        const values = savedWidths(preferenceKey(root, schema), structure.count)
        if (values) applyHtml(root, structure, values)
        else if (root.dataset.pdmCompactColumns) {
          const previous = savedWidths(preferenceKey(root, schema.slice(0, -1)), structure.count)
          if (previous) applyHtml(root, structure, previous, root.dataset.pdmCompactColumns.split(',').map(Number))
        }
      } else {
        const gantt = root.classList.contains('pdm-gantt-table')
        const head = root.querySelector(gantt ? '.pdm-gantt-info-head' : '.pdm-project-browser-table-head')
        if (!head) continue
        const columns = [...head.children].map(cell => label(cell.textContent ?? ''))
        const values = savedWidths(preferenceKey(root, columns), columns.length)
        if (values) applyGrid(root, values, gantt)
      }
    }
  }
  function scheduleRestore() {
    if (restoreQueued || disposed) return
    restoreQueued = true
    queueMicrotask(() => { restoreQueued = false; if (!disposed) restoreTables() })
  }
  function fitElement(table: TableInstance, widths: number[]) {
    table.store.states.columns.value.forEach((column, index) => { column.width = column.realWidth = widths[index]! })
    table.doLayout()
  }
  function availableWidth(root: HTMLElement) {
    const style = getComputedStyle(root)
    return root.clientWidth - parseFloat(style.paddingLeft || '0') - parseFloat(style.paddingRight || '0')
  }
  function enableElementTable(this: ComponentPublicInstance) {
    if (this.$options.name !== 'ElTable') return
    const root = this.$el as HTMLElement
    const table = this.$.exposed as TableInstance
    elementTables.set(root, table)
    const fit = () => {
      if (isInactiveDom(root)) return
      if (drag?.root === root) return
      const space = root.clientWidth - (table.layout.scrollY.value ? table.layout.gutterWidth : 0)
      const columns = table.store.states.columns.value
      const current = columns.map(column => column.realWidth ?? Number(column.width ?? column.minWidth ?? 80))
      const schema = JSON.stringify(elementSchema(table))
      const key = preferenceKey(root, elementSchema(table))
      const manual = manualWidths.get(root)
      const saved = savedWidths(key, columns.length)
        ?? (manual?.schema === schema && manual.key === key ? manual.widths : null)
      if (root.dataset.pdmColumnLayout === 'scroll') {
        const minimums = columns.map(column => {
          if (!readableMinimums.has(column)) readableMinimums.set(column, Number(column.width ?? column.minWidth ?? 80))
          return readableMinimums.get(column)!
        })
        const fitted = readableColumnWidths(saved ?? minimums, minimums, space, columns.map(hasFixedWidth))
        if (fitted.some((width, index) => Math.abs(width - current[index]!) > 1)) fitElement(table, fitted)
        return
      }
      if (saved) {
        root.classList.add('pdm-fit-columns')
        const fitted = fitColumnWidths(saved, space)
        if (fitted.some((width, index) => Math.abs(width - current[index]!) > 0.1)) fitElement(table, fitted)
        return
      }
      const widths = current
      // 固定宽度列与其余列在此统一分配，避免页面再次改写列宽而触发布局循环。
      const fixed = columns.map(hasFixedWidth)
      const fixedSpace = current.reduce((sum, width, index) => sum + (fixed[index] ? width : 0), 0)
      const total = widths.reduce((sum, width, index) => sum + (fixed[index] ? 0 : width), 0)
      if (space <= fixedSpace || total <= 0) return
      const fitted = widths.map((width, index) => fixed[index] ? current[index]! : width * (space - fixedSpace) / total)
      if (Math.abs(current.reduce((sum, width) => sum + width, 0) - space) > 1
        || fitted.some((width, index) => Math.abs(width - current[index]!) > 1)) {
        root.classList.add('pdm-fit-columns')
        fitElement(table, fitted)
      }
    }
    fitters.set(this, fit)
    const observer = new ResizeObserver(fit)
    observer.observe(root)
    observers.set(this, observer)
  }
  // Element Plus forces selection/index columns to be non-resizable internally.
  function enableElementColumns(this: ComponentPublicInstance) {
    if (this.$options.name !== 'ElTableColumn') return
    const instance = this.$ as typeof this.$ & { columnConfig: Ref<{ resizable: boolean; className?: string; label?: string }> }
    const column = instance.columnConfig.value
    column.resizable = true
    const classes = new Set(column.className?.split(/\s+/).filter(Boolean))
    const match = isNameColumn(column.label ?? "")
    if (classes.has(nameColumn) === match) return
    if (match) classes.add(nameColumn)
    else classes.delete(nameColumn)
    column.className = [...classes].join(' ')
  }
  app.mixin({ mounted() { enableElementColumns.call(this); enableElementTable.call(this); scheduleRestore() }, updated() { enableElementColumns.call(this); fitters.get(this)?.(); scheduleRestore() }, unmounted() { observers.get(this)?.disconnect(); fitters.delete(this) } })
  restoreTables()
  const mutationObserver = new MutationObserver(records => {
    for (const { target } of records) {
      if (target instanceof Element && target.matches('table, tbody, tr')) {
        const table = target.closest('table')
        if (table) nameLayouts.delete(table)
      }
    }
    scheduleRestore()
  })
  mutationObserver.observe(owner.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-pdm-preference-scope'] })
  let hovered: HTMLElement | null = null
  let suppressClick = false

  function target(event: PointerEvent) {
    if (!(event.target instanceof Element)) return null
    const header = event.target.closest<HTMLElement>('thead th, .pdm-gantt-info-head > span, .pdm-project-browser-table-head > span')
    if (!header) return null
    const rect = header.getBoundingClientRect()
    return rect.width > 0 && rect.right - event.clientX >= 0 && rect.right - event.clientX <= 7 ? header : null
  }

  function clearHover() {
    hovered?.classList.remove('pdm-column-resize-edge')
    hovered = null
  }

  function begin(event: PointerEvent) {
    if (event.button !== 0) return
    const header = target(event)
    if (!header) return
    let widths: number[]
    let index: number
    let apply: (widths: number[]) => void
    let root: HTMLElement, schema: string[]
    const elementRoot = header.closest<HTMLElement>('.el-table')
    const browserList = header.closest<HTMLElement>('.pdm-project-browser-list')
    const gantt = header.closest<HTMLElement>('.pdm-gantt-table')
    if (elementRoot) {
      const table = elementTables.get(elementRoot)
      if (!table) return
      const columns = table.store.states.columns.value
      root = elementRoot; schema = elementSchema(table)
      index = columns.findIndex(column => header.classList.contains(column.id))
      if (index < 0) return
      widths = columns.map(column => column.realWidth ?? Number(column.width ?? column.minWidth ?? 80))
      apply = values => {
        manualWidths.set(elementRoot, { key: preferenceKey(root, schema), schema: JSON.stringify(schema), widths: values })
        elementRoot.classList.add('pdm-fit-columns'); fitElement(table, values)
      }
    } else if (browserList) {
      const head = header.parentElement!
      root = browserList; schema = [...head.children].map(cell => label(cell.textContent ?? ''))
      widths = Array.from(head.children).map(cell => cell.getBoundingClientRect().width)
      index = Array.from(head.children).indexOf(header)
      apply = values => applyGrid(browserList, values, false)
    } else if (gantt) {
      const head = header.parentElement!
      root = gantt; schema = [...head.children].map(cell => label(cell.textContent ?? ''))
      widths = Array.from(head.children).map(cell => cell.getBoundingClientRect().width)
      index = Array.from(head.children).indexOf(header)
      apply = values => applyGrid(gantt, values, true)
    } else {
      const table = header.closest('table')!
      if (!table.tHead) return
      const structure = htmlHeaders(table)
      const { positions, count } = structure
      root = table; schema = htmlSchema(structure)
      widths = Array.from({ length: count }, () => 0)
      for (const [cell, position] of positions) {
        if (position.span === 1) widths[position.start] = cell.getBoundingClientRect().width
      }
      if (widths.some(width => width <= 0)) return
      widths = fitColumnWidths(widths, availableWidth(table.parentElement!))
      const position = positions.get(header as HTMLTableCellElement)!
      index = position.start + position.span - 1
      apply = values => applyHtml(table, structure, values)
    }
    event.preventDefault()
    event.stopImmediatePropagation()
    suppressClick = true
    drag = { root, key: preferenceKey(root, schema), startX: event.clientX, widths, index, apply }
    owner.documentElement.classList.add('pdm-column-resizing')
  }

  function move(event: PointerEvent) {
    if (drag) {
      event.preventDefault()
      drag.current = resizeColumn(drag.widths, drag.index, event.clientX - drag.startX)
      drag.apply(drag.current)
      return
    }
    const header = target(event)
    if (header === hovered) return
    clearHover()
    hovered = header
    hovered?.classList.add('pdm-column-resize-edge')
  }

  function end(event?: Event) {
    if (drag?.current && (event?.type === 'pointerup' || event?.type === 'blur')) saveWidths(drag.key, drag.current)
    drag = null
    owner.documentElement.classList.remove('pdm-column-resizing')
    clearHover()
    // The click generated by releasing a drag must not sort or activate the header.
    setTimeout(() => { suppressClick = false }, 0)
  }
  function click(event: MouseEvent) {
    if (suppressClick) { event.preventDefault(); event.stopImmediatePropagation() }
  }
  owner.addEventListener('pointerdown', begin, true)
  owner.addEventListener('pointermove', move, true)
  owner.addEventListener('pointerup', end, true)
  owner.addEventListener('pointercancel', end, true)
  owner.addEventListener('click', click, true)
  owner.defaultView?.addEventListener('blur', end)
  owner.defaultView?.addEventListener('resize', scheduleRestore)
  const stopPreferences = watch(tablePreferenceVersion, () => {
    scheduleRestore()
    for (const root of owner.querySelectorAll<HTMLElement>('.el-table')) {
      const table = elementTables.get(root)
      if (table?.$?.proxy) fitters.get(table.$.proxy)?.()
    }
  })
  app.onUnmount(() => {
    stopPreferences()
    disposed = true
    mutationObserver.disconnect()
    end()
    owner.removeEventListener('pointerdown', begin, true)
    owner.removeEventListener('pointermove', move, true)
    owner.removeEventListener('pointerup', end, true)
    owner.removeEventListener('pointercancel', end, true)
    owner.removeEventListener('click', click, true)
    owner.defaultView?.removeEventListener('blur', end)
    owner.defaultView?.removeEventListener('resize', scheduleRestore)
  })
}
