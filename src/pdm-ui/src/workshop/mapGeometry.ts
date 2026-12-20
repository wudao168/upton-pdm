import { annotationMaxLength, workshopKey, type WorkshopAnnotation, type WorkshopFacilityType, type WorkshopHall, type WorkshopPlan } from './types'

export const facilityTypes: WorkshopFacilityType[] = [
  { id: 'pass', name: '过道', kind: 'cell', color: '#f7e8c3', appearance: 'solid' },
  { id: 'block', name: '障碍物', kind: 'cell', color: '#9ba4b2', appearance: 'hatch' },
  { id: 'column', name: '格内立柱', kind: 'cell', color: '#596475', appearance: 'frame' },
  { id: 'fire', name: '消防栓', kind: 'cell', color: '#d44942', appearance: 'ring' },
  { id: 'machine', name: '设备', kind: 'cell', color: '#9da6be', appearance: 'bar' },
  { id: 'wall', name: '墙体', kind: 'line', color: '#363e4c', appearance: 'line' },
  { id: 'gate', name: '大门', kind: 'line', color: '#00837f', appearance: 'gate' },
  { id: 'pier', name: '边线立柱', kind: 'point', color: '#363e4c', appearance: 'pier' },
]

export type GridPoint = { x: number; y: number }
export type GridHit = GridPoint & { id: string; bx: number; by: number; direction: 'h' | 'v' }
export type MapBox = {
  hall: WorkshopHall
  x: number; y: number; w: number; h: number; cols: number; rows: number
}
export type MapView = { labelScale?: number; width: number; height: number; scale: number; sx: number; sy: number; boxes: MapBox[] }
export const precision = 10000
export const metres = (value: number) => Math.round(value * precision) / precision
export const maxCells = 20000
export const maxSide = 5000
export const maxOffset = 100000
export const minSize = 0.01
export const validDimension = (v: number) => Number.isFinite(v) && v >= minSize && v <= maxSide && metres(v) === v
export const cellCount = (size: number, step: number) => Math.floor(Math.round(size * precision) / Math.round(step * precision))
export const gridSize = (plan: WorkshopPlan, hall: WorkshopHall) => ({
  cols: cellCount(hall.width, plan.cellWidth),
  rows: cellCount(hall.height, plan.cellHeight),
})
export const totalCells = (plan: WorkshopPlan) => plan.halls.reduce((sum, hall) => {
  const size = gridSize(plan, hall)
  return sum + size.cols * size.rows
}, 0)

export function collide(halls: WorkshopHall[], next: WorkshopHall) {
  return halls.find(h => h.id !== next.id && h.x < metres(next.x + next.width) && next.x < metres(h.x + h.width)
    && h.y < metres(next.y + next.height) && next.y < metres(h.y + h.height))
}

// Use the available CSS pixels, so OS scaling and browser zoom are not counted twice.
export function boardScale(width: number, height: number, fullscreen: boolean) {
  if (!fullscreen && (width < 2080 || height < 1080)) return 1
  const fit = Math.min(width / (fullscreen ? 1480 : 1680), height / (fullscreen ? 840 : 940))
  return Math.max(1, Math.min(2.5, Math.round(fit * 20) / 20))
}

export function mapView(plan: WorkshopPlan, width: number, height: number, zoom: number, arrange: boolean, labelScale = 1): MapView {
  const minX = Math.min(...plan.halls.map(h => h.x)), minY = Math.min(...plan.halls.map(h => h.y))
  const w = Math.max(...plan.halls.map(h => h.x + h.width)) - minX
  const h = Math.max(...plan.halls.map(h => h.y + h.height)) - minY
  const fit = Math.min(Math.max(width - 24, 20) / w, Math.max(height - 50 * labelScale, 20) / h)
  const scale = fit * zoom * (arrange ? .88 : 1)
  const x0 = (width * zoom - w * scale) / 2, y0 = (height * zoom - h * scale) / 2 + 2
  const boxes = plan.halls.map(hall => ({
    hall, ...gridSize(plan, hall),
    x: x0 + (hall.x - minX) * scale, y: y0 + (hall.y - minY) * scale,
    w: hall.width * scale, h: hall.height * scale,
  }))
  return { width, height, scale, labelScale, sx: scale * plan.cellWidth, sy: scale * plan.cellHeight, boxes }
}

export function snappedHall(plan: WorkshopPlan, source: WorkshopHall, dx: number, dy: number, scale: number) {
  function coordinate(axis: 'x' | 'y', size: 'width' | 'height', delta: number, step: number) {
    const value = source[axis] + delta / scale
    let best = source[axis] + Math.round((value - source[axis]) / step) * step
    let range = Math.min(7 / scale, step)
    for (const other of plan.halls) {
      if (other.id === source.id) continue
      const near = other[axis], far = near + other[size]
      for (const candidate of [near, far, near - source[size], far - source[size]]) {
        if (Math.abs(value - candidate) < range) {
          best = candidate
          range = Math.abs(value - candidate)
        }
      }
    }
    return metres(best)
  }
  return { ...source, x: coordinate('x', 'width', dx, plan.cellWidth), y: coordinate('y', 'height', dy, plan.cellHeight) }
}

export function gridHit(view: MapView, point: GridPoint, pinned?: string, padding = 0): GridHit | null {
  const { sx, sy, boxes } = view
  const inside = (b: MapBox, pad: number) => point.x >= b.x - pad && point.x <= b.x + b.cols * sx + pad &&
    point.y >= b.y - pad && point.y <= b.y + b.rows * sy + pad
  const b = pinned ? boxes.find(t => t.hall.id === pinned) : boxes.find(t => inside(t, 0)) ?? boxes.find(t => inside(t, padding))
  if (!b) return null
  const x = (point.x - b.x) / sx, y = (point.y - b.y) / sy
  const bx = Math.max(0, Math.min(b.cols, Math.round(x))), by = Math.max(0, Math.min(b.rows, Math.round(y)))
  return {
    id: b.hall.id, bx, by, direction: Math.abs(x - bx) * sx < Math.abs(y - by) * sy ? 'v' : 'h',
    x: Math.max(0, Math.min(b.cols - 1, Math.floor(x))), y: Math.max(0, Math.min(b.rows - 1, Math.floor(y))),
  }
}

export function rectangleKeys(a: GridHit, b: GridHit) {
  const keys: string[] = []
  for (let y = Math.min(a.y, b.y); y <= Math.max(a.y, b.y); y++)
    for (let x = Math.min(a.x, b.x); x <= Math.max(a.x, b.x); x++) keys.push(workshopKey(a.id, x, y))
  return keys
}

// Pointer events can skip cells when the user sweeps quickly across the drawing.
export function appendStroke(keys: Set<string>, a: GridHit, b: GridHit) {
  const distance = Math.max(Math.abs(a.x - b.x), Math.abs(a.y - b.y), 1)
  for (let n = 0; n <= distance; n++) {
    const x = Math.round(a.x + (b.x - a.x) * n / distance)
    const y = Math.round(a.y + (b.y - a.y) * n / distance)
    keys.add(workshopKey(a.id, x, y))
  }
}

export function splitKey(key: string) {
  const colon = key.indexOf(':')
  const [id, x, y] = key.slice(colon + 1).split('.')
  return { id, x: Number(x), y: Number(y), dir: colon < 0 ? '' : key[0] }
}

function fits(dir: string, x: number, y: number, cols: number, rows: number) {
  return x >= 0 && y >= 0 && x < cols + Number(dir === 'v' || dir === 'p') && y < rows + Number(dir === 'h' || dir === 'p')
}

const edgeAddress = (dir: string, x: number, y: number) => dir + ':' + metres(x) + ':' + metres(y)

// Store a shared edge only once. The owner's local position remains stable when the hall moves.
export function worldEdges(plan: WorkshopPlan) {
  const byId = new Map(plan.halls.map(h => [h.id, h]))
  const result = new Map<string, string>()
  for (const key of Object.keys(plan.facilities)) {
    if (!key.includes(':')) continue
    const { dir, id, x, y } = splitKey(key), hall = byId.get(id)
    if (hall) result.set(edgeAddress(dir, hall.x + x * plan.cellWidth, hall.y + y * plan.cellHeight), key)
  }
  return result
}

// Even when two adjoining grids have different origins, their wall segments must not partially overlap.
export function overlappingEdges(plan: WorkshopPlan) {
  const positions = worldEdges(plan)
  if (positions.size !== Object.keys(plan.facilities).filter(k => k.includes(':')).length) return true
  const ends = new Map<string, number[]>()
  for (const address of positions.keys()) {
    const [dir, x, y] = address.split(':')
    if (dir === 'p') continue
    const axis = dir + ':' + (dir === 'v' ? x : y)
    let offsets = ends.get(axis)
    if (!offsets) { offsets = []; ends.set(axis, offsets) }
    offsets.push(Number(dir === 'v' ? y : x))
  }
  for (const [axis, values] of ends) {
    const length = axis.startsWith('v:') ? plan.cellHeight : plan.cellWidth
    values.sort((a, b) => a - b)
    if (values.some((v, i) => i > 0 && metres(v - values[i - 1]) < length)) return true
  }
  return false
}

export function edgeKeys(plan: WorkshopPlan, existing: ReadonlyMap<string, string>, owner: string, point: boolean, start: GridHit, end: GridHit) {
  const hall = plan.halls.find(h => h.id === start.id)!
  const dir = point ? 'p' : start.direction
  const a = dir === 'v' ? start.y : start.x, b = point ? a : dir === 'v' ? end.y : end.x
  const keys: string[] = []
  for (let n = Math.min(a, b); n <= Math.max(a, b); n++) {
    const x = metres(hall.x + (point ? end.bx : dir === 'v' ? start.bx : n) * plan.cellWidth)
    const y = metres(hall.y + (point ? end.by : dir === 'v' ? n : start.by) * plan.cellHeight)
    const current = existing.get(edgeAddress(dir, x, y))
    if (current) { keys.push(current); continue }
    const candidates = plan.halls.flatMap(h => {
      const { cols, rows } = gridSize(plan, h)
      const col = Math.round((x - h.x) / plan.cellWidth), row = Math.round((y - h.y) / plan.cellHeight)
      if (!fits(dir, col, row, cols, rows) || metres(h.x + col * plan.cellWidth) !== x || metres(h.y + row * plan.cellHeight) !== y) return []
      return [{ hall: h, key: dir + ':' + workshopKey(h.id, col, row) }]
    }).sort((m, n) => m.hall.x - n.hall.x || m.hall.y - n.hall.y)
    const target = candidates.find(t => t.hall.id === owner) ?? candidates[0]
    if (target) keys.push(target.key)
  }
  return keys
}

export function annotationCenter(start: GridHit, end: GridHit) {
  return { hallId: start.id, x: (start.x + end.x + 1) / 2, y: (start.y + end.y + 1) / 2 }
}

export function annotationError(text: string) {
  return !text.trim() || text.length > annotationMaxLength || /[\u0000-\u001f\u007f-\u009f]/.test(text)
    ? '请填写有效的单行文字注释，最多 ' + annotationMaxLength + ' 个字符。' : ''
}

function validateAnnotations(plan: WorkshopPlan, annotations: WorkshopAnnotation[]) {
  const bounds = new Map(plan.halls.map(h => [h.id, gridSize(plan, h)]))
  const used = new Set<string>()
  for (const note of annotations) {
    const reason = annotationError(note.text)
    if (reason) return reason
    const box = bounds.get(note.hallId)
    if (!box || note.x <= 0 || note.x >= box.cols || note.y <= 0 || note.y >= box.rows ||
        !Number.isInteger(note.x * 2) || !Number.isInteger(note.y * 2))
      return '文字注释「' + note.text + '」超出车间范围，请先移动或删除该注释。'
    const anchor = note.hallId + ':' + note.x + ',' + note.y
    if (used.has(anchor)) return '同一位置已有文字注释，请更换位置或编辑原注释。'
    used.add(anchor)
  }
  return ''
}

export function validatePlan(plan: WorkshopPlan) {
  if (!plan.halls.length) return '请至少保留一间车间。'
  if (![plan.cellWidth, plan.cellHeight].every(validDimension) || plan.halls.some(h => !validDimension(h.width) || !validDimension(h.height)))
    return '尺寸应在 0.01 至 5000 米之间，最多保留四位小数。'
  if (plan.halls.some(h => !h.name.trim() || h.name.length > 64) || new Set(plan.halls.map(h => h.name.trim().toUpperCase())).size !== plan.halls.length)
    return '请填写不重复的车间名称，最多 64 个字符。'
  for (const h of plan.halls) {
    if (![h.x, h.y].every(v => Number.isFinite(v) && Math.abs(v) <= maxOffset && metres(v) === v))
      return '位置应在正负 100000 米之间，最多保留四位小数。'
    if (h.width < plan.cellWidth || h.height < plan.cellHeight) return h.name + ' 至少要能容纳一个完整的格子。'
    const conflict = collide(plan.halls, h)
    if (conflict) return h.name + ' 与 ' + conflict.name + ' 重叠，请调整位置。'
  }
  if (totalCells(plan) > maxCells) return '网格总数不能超过 ' + maxCells + ' 格，请增大单格尺寸或缩小车间。'
  if (plan.annotations?.length) {
    const reason = validateAnnotations(plan, plan.annotations)
    if (reason) return reason
  }
  if (overlappingEdges(plan))
    return '两间车间的边线设施重叠，请先移除重复的设施。'
  return ''
}

// Propagate a size change through an existing chain of touching halls. Free-standing halls keep their coordinates.
function maintainAdjacency(previous: WorkshopHall[], halls: WorkshopHall[]) {
  const targets = new Map(halls.map(h => [h.id, { ...h }]))
  for (const axis of ['x', 'y'] as const) {
    const size = axis === 'x' ? 'width' : 'height'
    const across = axis === 'x' ? 'y' : 'x'
    const span = axis === 'x' ? 'height' : 'width'
    const ending = new Map<number, WorkshopHall[]>()
    for (const h of previous) {
      const end = metres(h[axis] + h[size])
      if (!ending.has(end)) ending.set(end, [])
      ending.get(end)!.push(h)
    }
    for (const h of [...previous].sort((a, b) => a[axis] - b[axis])) {
      const contacts = ending.get(h[axis])?.filter(other =>
        other[across] < metres(h[across] + h[span]) && h[across] < metres(other[across] + other[span]))
      if (!contacts?.length) continue
      targets.get(h.id)![axis] = Math.max(...contacts.map(other => {
        const t = targets.get(other.id)!
        return metres(t[axis] + t[size])
      }))
    }
  }
  return [...targets.values()]
}

/** Keep the outside walls on the perimeter. Never silently discard a point, line or occupied cell. */
export function resizePlan(old: WorkshopPlan, requested: WorkshopPlan, occupied: Iterable<string>, follow = true) {
  const next = follow ? { ...requested, halls: maintainAdjacency(old.halls, requested.halls) } : requested
  const conflict = validatePlan({ ...next, facilities: {} })
  if (conflict) return conflict
  const changingGrid = old.cellWidth !== next.cellWidth || old.cellHeight !== next.cellHeight
  const sizes = new Map(next.halls.map(h => [h.id, { before: gridSize(old, old.halls.find(t => t.id === h.id)!), after: gridSize(next, h) }]))
  for (const key of occupied) {
    if (changingGrid) return '请先释放已分配的场地，再调整单元格尺寸。'
    const { id, x, y } = splitKey(key), { cols, rows } = sizes.get(id)!.after
    if (!fits('', x, y, cols, rows)) return '新范围外还有项目占用，请先释放或调整项目位置。'
  }
  const facilities: Record<string, string> = {}
  // A full perimeter wall remains a full wall when an edge is resized or re-gridded.
  // A wall interrupted by a gate is never stretched over that gate.
  const rebuilt = new Set<string>()
  for (const [id, { before, after }] of sizes) {
    for (const dir of ['v', 'h']) {
      const vertical = dir === 'v'
      const count = vertical ? before.rows : before.cols
      const targetCount = vertical ? after.rows : after.cols
      if (count === targetCount) continue
      for (const side of [0, 1]) {
        const segment = (n: number, size: typeof before) => dir + ':' + workshopKey(id,
          vertical ? side * size.cols : n, vertical ? n : side * size.rows)
        if (old.facilities[segment(0, before)] !== 'wall') continue
        const previous = Array.from({ length: count }, (_, n) => segment(n, before))
        if (previous.some(key => old.facilities[key] !== 'wall')) continue
        previous.forEach(k => rebuilt.add(k))
        for (let n = 0; n < targetCount; n++) facilities[segment(n, after)] = 'wall'
      }
    }
  }
  for (const [key, value] of Object.entries(old.facilities)) {
    if (rebuilt.has(key)) continue
    const { dir, id, x, y } = splitKey(key), { before, after } = sizes.get(id)!
    const col = x === before.cols ? after.cols : x, row = y === before.rows ? after.rows : y
    const target = (dir ? dir + ':' : '') + workshopKey(id, col, row)
    if (!fits(dir, col, row, after.cols, after.rows) || target in facilities) return '调整后有设施超出范围或重叠，请先移动或移除相关设施。'
    facilities[target] = value
  }
  const result = { ...next, facilities }
  return validatePlan(result) || result
}
