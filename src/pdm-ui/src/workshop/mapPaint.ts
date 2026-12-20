import { splitKey, type GridPoint, type MapBox, type MapView } from './mapGeometry'
import { facilityAppearance, facilityInk } from './facilityStyle'
import { startBreathing } from './tourTiming'
import { workshopKey, type WorkshopAnnotation, type WorkshopFacilityType, type WorkshopHall, type WorkshopMode, type WorkshopOccupant, type WorkshopPlan } from './types'

export type HallDrag = { hall: WorkshopHall; blocked: boolean }
export interface PaintData {
  plan: WorkshopPlan
  mode: WorkshopMode
  view: MapView
  occupied: ReadonlyMap<string, WorkshopOccupant>
  highlight?: string
  selected: Set<string>
  preview: Set<string>
  gap: number
  dark: boolean
  erase: boolean
  active: string
  focus?: string
  move?: HallDrag
  tools: ReadonlyMap<string, WorkshopFacilityType>
  tool?: WorkshopFacilityType
  scroll: GridPoint
}

type Bounds = { x: number; y: number; w: number; h: number }
export type AnnotationHit = Bounds & { note: WorkshopAnnotation }
type ProjectPatch = {
  x: number; y: number; cols: number; points: Set<number>; color: string; gap: number
}
type ProjectLayer = { patches: ProjectPatch[]; cutouts: Bounds[] }
export type ProjectLayers = Map<string, ProjectLayer>

function paintStyle(tool: WorkshopFacilityType, dark: boolean) {
  const mark = facilityInk(tool.color)
  // Keep the chosen color intact. A thin keyline separates similarly
  // toned fixtures and floors, including navy or burgundy on dark themes.
  const lowContrast = dark === (mark === '#fff')
  return {
    appearance: facilityAppearance(tool), mark,
    rim: lowContrast ? (dark ? '#ffffff77' : '#17203351') : '',
  }
}

// Only the viewport's visible, authorized project shapes are retained. Rotation never
// needs to rebuild the grid, connected-area labels or facility geometry.
export function paintMap(canvas: HTMLCanvasElement, data: PaintData, layers?: ProjectLayers) {
  layers?.clear()
  const ctx = canvas.getContext('2d')
  if (!ctx) return
  const { view, plan, scroll, tools, occupied, selected, preview, mode, move } = data
  const { sx, sy, width, height, scale } = view
  const dpr = Math.min(window.devicePixelRatio || 1, 3)
  if (canvas.width !== Math.round(width * dpr)) canvas.width = Math.round(width * dpr)
  if (canvas.height !== Math.round(height * dpr)) canvas.height = Math.round(height * dpr)
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
  ctx.clearRect(0, 0, width, height)
  ctx.translate(-scroll.x, -scroll.y)
  const css = getComputedStyle(canvas)
  const read = (k: string, fallback: string) => css.getPropertyValue(k).trim() || fallback
  const dark = data.dark
  const paper = read('--pdm-surface', '#fff'), muted = read('--pdm-text-soft', '#616975')
  const ink = read('--pdm-text', '#22262e'), danger = read('--pdm-danger', '#c52b3f')
  const empty = dark ? '#40454b' : '#e5e8ed', accent = dark ? '#679dff' : '#2863e9'
  const fonts = read('--pdm-font-ui', 'sans-serif')
  const size = view.labelScale ?? 1
  const scaledFont = (value: string) => size === 1 ? value : Math.round(parseFloat(value) * size) + 'px'
  const small = scaledFont(read('--pdm-font-size-caption', '11px'))
  const body = scaledFont(read('--pdm-font-size-body', '12px'))
  const half = 9 * size
  const gap = Math.min(data.gap, Math.min(sx, sy) * .36)
  const styles = new Map<WorkshopFacilityType, ReturnType<typeof paintStyle>>()
  function styleFor(tool: WorkshopFacilityType) {
    let style = styles.get(tool)
    if (!style) { style = paintStyle(tool, dark); styles.set(tool, style) }
    return style
  }
  // The shared cutouts keep labels and boundary fixtures above a selected patch,
  // even if the fixture belongs to the hall on the other side of the boundary.
  const cutouts: Bounds[] = []
  function protect(x: number, y: number, w: number, h: number) {
    if (layers && x + w > scroll.x && y + h > scroll.y && x < scroll.x + width && y < scroll.y + height)
      cutouts.push({ x: x - scroll.x, y: y - scroll.y, w, h })
  }
  const boxes = new Map(view.boxes.map(b => {
    if (b.hall.id !== move?.hall.id) return [b.hall.id, b]
    return [b.hall.id, { ...b, x: b.x + scale * (move.hall.x - b.hall.x), y: b.y + scale * (move.hall.y - b.hall.y) }]
  }))
  const c = ctx
  let lastColor = ''
  function color(value: string) {
    if (value === lastColor) return
    lastColor = value
    c.fillStyle = value
  }
  function rect(x: number, y: number, w: number, h: number, fill: string, r = 0) {
    if (w <= 0 || h <= 0) return
    color(fill)
    // At dense zoom levels only a few pixels remain per cell. Avoid a separate path per subpixel corner.
    if (r && w >= 4 && h >= 4 && c.roundRect) {
      c.beginPath()
      c.roundRect(x, y, w, h, Math.min(w / 2, h / 2, r))
      c.fill()
    } else c.fillRect(x, y, w, h)
  }
  function line(x: number, y: number, x2: number, y2: number, color: string, thick = 1) {
    c.strokeStyle = color
    c.lineWidth = thick
    c.beginPath()
    c.moveTo(x, y)
    c.lineTo(x2, y2)
    c.stroke()
  }
  function hatch(x: number, y: number, w: number, h: number, fill: string, mark?: string) {
    if (w < .1 || h < .1) return
    rect(x, y, w, h, fill, 2)
    // Clip the endpoints analytically and stroke all stripes in a single pass.
    const pitch = Math.min(5, Math.max(3, Math.min(w, h) / 2))
    c.beginPath()
    for (let t = pitch / 2; t < w + h - 1; t += pitch) {
      c.moveTo(x + Math.min(w, t), y + Math.max(0, t - w))
      c.lineTo(x + Math.max(0, t - h), y + Math.min(h, t))
    }
    c.strokeStyle = mark ?? (dark ? '#3a424e' : '#636e7e')
    c.lineWidth = Math.min(1.3, pitch / 3)
    const opacity = c.globalAlpha
    if (mark) c.globalAlpha *= .58
    c.stroke()
    if (mark) c.globalAlpha = opacity
  }
  function cell(x: number, y: number, w: number, h: number, fill: string, tool?: WorkshopFacilityType) {
    const style = tool && styleFor(tool)
    const size = Math.min(w, h)
    if (style?.appearance === 'hatch') hatch(x, y, w, h, fill, style.mark)
    else rect(x, y, w, h, fill, Math.min(2.8, size * .2))
    if (!style || size <= 1) return
    if (style.rim) {
      c.strokeStyle = style.rim
      c.lineWidth = Math.min(1, size / 4)
      c.strokeRect(x + .5, y + .5, w - 1, h - 1)
    }
    const weight = Math.min(2, size * .14)
    if (style.appearance === 'ring') {
      c.beginPath()
      c.arc(x + w / 2, y + h / 2, size * .24, 0, Math.PI * 2)
      c.strokeStyle = style.mark
      c.lineWidth = weight
      c.stroke()
    } else if (style.appearance === 'bar') {
      line(x + w * .2, y + h * .5, x + w * .8, y + h * .5, style.mark, weight)
    } else if (style.appearance === 'frame') {
      c.strokeStyle = style.mark
      c.lineWidth = weight
      c.strokeRect(x + w * .21, y + h * .21, w * .58, h * .58)
    }
  }
  c.textBaseline = 'middle'
  c.textAlign = 'center'
  function label(name: string, x: number, y: number, max: number, bg?: string, projectLabel = false, bounds?: MapBox) {
    if (max < 22) return
    c.font = '600 ' + body + ' ' + fonts
    let text = name
    // Project numbers often share a long prefix. Keep their distinguishing end on narrow runs.
    const characters = Array.from(name)
    while (characters.length && c.measureText(text).width > max - 8) {
      characters.splice(projectLabel ? 0 : characters.length - 1, 1)
      text = projectLabel ? '…' + characters.join('') : characters.join('') + '…'
    }
    if (!characters.length) return
    const w = Math.min(max, c.measureText(text).width + 10)
    if (bounds) {
      x = Math.max(bounds.x + w / 2, Math.min(x, bounds.x + bounds.w - w / 2))
      y = bounds.h < half * 2 ? bounds.y + bounds.h / 2 : Math.max(bounds.y + half, Math.min(y, bounds.y + bounds.h - half))
    }
    if (bg) protect(x - w / 2, y - half, w, half * 2)
    if (bg) rect(x - w / 2, y - half, w, half * 2, bg, 5 * size)
    color(bg && bg !== paper ? '#fff' : ink)
    c.fillText(text, x, y, max - 5)
    if (bounds) return { x: x - w / 2, y: y - half, w, h: half * 2 }
  }
  const right = scroll.x + width, bottom = scroll.y + height
  const editable = mode === 'arrange'
  const sequence = [...boxes.values()].sort((a, b) => Number(a.hall.id === move?.hall.id) - Number(b.hall.id === move?.hall.id))
  function drawCells(b: MapBox) {
    if (b.x + b.w < scroll.x || b.y + b.h < scroll.y || b.x > right || b.y > bottom) return
    const w = sx - gap, h = sy - gap
    const minX = Math.max(0, Math.floor((scroll.x - b.x) / sx)), maxX = Math.min(b.cols, Math.ceil((right - b.x) / sx))
    const minY = Math.max(0, Math.floor((scroll.y - b.y) / sy)), maxY = Math.min(b.rows, Math.ceil((bottom - b.y) / sy))
    rect(b.x, b.y, b.w, b.h, paper)
    hatch(b.x + b.cols * sx, b.y, b.w - b.cols * sx, b.h, empty)
    hatch(b.x, b.y + b.rows * sy, b.cols * sx, b.h - b.rows * sy, empty)
    const groups = new Map<string, { item: WorkshopOccupant; points: Set<number> }>()
    for (let j = minY; j < maxY; j++) {
      for (let i = minX; i < maxX; i++) {
        const x = b.x + i * sx + gap / 2, y = b.y + j * sy + gap / 2
        const key = workshopKey(b.hall.id, i, j), tool = tools.get(plan.facilities[key]), item = occupied.get(key)
        const marked = mode === 'assign' && selected.has(key), drawing = preview.has(key)
        const dim = data.highlight && item && item.projectId !== data.highlight && !marked
        const fill = (drawing && data.erase) ? danger : drawing ? (data.tool?.color ?? accent) :
          marked ? accent : item?.color ?? tool?.color ?? empty
        const mutedProject = layers && mode === 'view' && item?.projectId && !drawing
        if (dim || mutedProject) c.globalAlpha = dim ? .26 : .58
        cell(x, y, w, h, fill, drawing ? (data.erase ? undefined : data.tool) : tool)
        if (dim || mutedProject) c.globalAlpha = 1
        if (data.focus === key) {
          c.strokeStyle = ink
          c.lineWidth = 1.5
          c.strokeRect(x, y, w, h)
        }
        if (item && !dim && !marked && !drawing) {
          const id = item.projectId || item.label
          let group = groups.get(id)
          if (!group) { group = { item, points: new Set() }; groups.set(id, group) }
          group.points.add(j * b.cols + i)
        }
      }
    }
    // One label per connected patch, fitted to its longest continuous run without filling any holes.
    for (const { item, points } of groups.values()) {
      if (layers && mode === 'view' && item.projectId) {
        const layer = layers.get(item.projectId) ?? { patches: [], cutouts }
        layer.patches.push({ x: b.x - scroll.x, y: b.y - scroll.y, cols: b.cols, points: new Set(points), color: item.color, gap })
        layers.set(item.projectId, layer)
      }
      for (const start of points) {
        const group = [start], runs = new Map<number, number>()
        points.delete(start)
        let best = 0, bx = 0, by = 0, sumY = 0, yMin = start, yMax = 0
        for (const pos of group) {
          const x = pos % b.cols, y = Math.floor(pos / b.cols)
          yMin = Math.min(yMin, y)
          yMax = Math.max(yMax, y)
          sumY += y
          for (const n of [pos - b.cols, pos + b.cols, x > 0 ? pos - 1 : -1, x + 1 < b.cols ? pos + 1 : -1])
            if (points.delete(n)) group.push(n)
        }
        if ((yMax - yMin + 1) * sy < 17) continue
        const center = sumY / group.length
        group.sort((a, b) => a - b)
        for (const pos of group) {
          const x = pos % b.cols, y = Math.floor(pos / b.cols)
          const len = 1 + (x ? runs.get(pos - 1) ?? 0 : 0)
          runs.set(pos, len)
          if (len > best || (len === best && Math.abs(y - center) < Math.abs(by - center))) {
            best = len; bx = x + 1 - len / 2; by = y
          }
        }
        if (best * sx >= 36) label(item.label, b.x + bx * sx, b.y + (by + .5) * sy, best * sx - 2, paper, true)
      }
    }
  }
  for (const b of sequence) {
    drawCells(b)
    c.setLineDash([2, 4])
    c.lineWidth = .9
    c.strokeStyle = muted
    c.strokeRect(b.x, b.y, b.w, b.h)
    c.setLineDash([])
  }
  for (const b of sequence) {
    const active = editable && b.hall.id === data.active, outline = move?.blocked ? danger : accent
    if (active) {
      c.lineWidth = 1.6
      c.strokeStyle = outline
      c.strokeRect(b.x + 1, b.y + 1, b.w - 2, b.h - 2)
      for (const x of [b.x, b.x + b.w]) for (const y of [b.y, b.y + b.h]) {
        rect(x - 3.5, y - 3.5, 7, 7, outline, 2)
        rect(x - 1.8, y - 1.8, 3.6, 3.6, paper, 1)
      }
    }
    const neighbors = sequence.filter(o => o !== b && b.x + b.w > o.x + .01 && b.x < o.x + o.w - .01)
    const above = neighbors.some(o => o.y < b.y && o.y + o.h > b.y - 38 * size)
    label(b.hall.name, b.x + b.w / 2, b.y + (above ? 13 : -14) * size, b.w - 3, active ? outline : above ? paper : undefined)
    if (b.w > 68 && !neighbors.some(o => o.y > b.y && o.y < b.y + b.h + 38 * size)) {
      c.font = small + ' ' + fonts
      color(muted)
      c.fillText(b.hall.width + ' × ' + b.hall.height + ' m', b.x + b.w / 2, b.y + b.h + 12 * size, b.w - 3)
    }
  }
  function edge(key: string, previewing: boolean) {
    const { id, dir, x, y } = splitKey(key), b = boxes.get(id)
    if (!b) return
    const u = b.x + x * sx, v = b.y + y * sy
    if (u > right + 8 || v > bottom + 8 || u + sx < scroll.x - 8 || v + sy < scroll.y - 8) return
    const actual = tools.get(plan.facilities[key])
    const tool = previewing && !data.erase ? data.tool : actual
    const style = tool && styleFor(tool)
    const fill = previewing && data.erase ? danger : tool?.color ?? muted
    const rim = previewing && data.erase ? '' : style?.rim
    if (dir === 'p') {
      const z = Math.min(13, Math.max(6, Math.min(sx, sy) * .96))
      protect(u - z / 2 - 1, v - z / 2 - 1, z + 2, z + 2)
      if (style?.appearance === 'circle') {
        c.beginPath()
        c.arc(u, v, z / 2, 0, Math.PI * 2)
        c.strokeStyle = rim || paper
        c.lineWidth = 2
        c.stroke()
        color(fill)
        c.fill()
      } else {
        rect(u - z / 2 - 1, v - z / 2 - 1, z + 2, z + 2, rim || paper, 2)
        rect(u - z / 2, v - z / 2, z, z, fill, 1)
        if (style?.appearance === 'pier') {
          rect(u - z * .29, v - z * .29, z * .58, z * .58, style.mark)
          rect(u - z * .15, v - z * .15, z * .30, z * .30, fill)
        }
      }
      return
    }
    const horizontal = dir === 'h'
    const kind = style?.appearance
    const half = (kind === 'double' ? 2.5 : 2) + (rim ? 1 : 0)
    if (horizontal) protect(u, v - half, sx, half * 2)
    else protect(u - half, v, half * 2, sy)
    function segment(offset: number, weight: number) {
      const x1 = horizontal ? u : u + offset, y1 = horizontal ? v + offset : v
      const x2 = horizontal ? u + sx : x1, y2 = horizontal ? y1 : v + sy
      if (rim) line(x1, y1, x2, y2, rim, weight + 1.6)
      line(x1, y1, x2, y2, fill, weight)
    }
    if (kind === 'double') {
      segment(-1.6, 1.5)
      segment(1.6, 1.5)
      return
    }
    if (kind === 'dashed') {
      const length = horizontal ? sx : sy
      const step = length / Math.max(1, Math.round(length / 8))
      c.setLineDash([step * .62, step * .38])
      segment(0, 3)
      c.setLineDash([])
      return
    }
    segment(0, tool?.id === 'wall' ? 3.6 : 3)
    if (kind !== 'gate') return
    for (const side of [-1, 1]) {
      // Merge only neighboring spans of the same tool, including a drag preview.
      const neighbor = dir + ':' + workshopKey(id, x + (horizontal ? side : 0), y + (horizontal ? 0 : side))
      const next = preview.has(neighbor) ? (data.erase ? undefined : data.tool?.id) : plan.facilities[neighbor]
      if (next === tool?.id) continue
      const px = u + (horizontal && side === 1 ? sx : 0), py = v + (!horizontal && side === 1 ? sy : 0)
      const dx = horizontal ? 0 : 4, dy = horizontal ? 4 : 0
      protect(px - dx - 2, py - dy - 2, dx * 2 + 4, dy * 2 + 4)
      if (rim) line(px - dx, py - dy, px + dx, py + dy, rim, 3.6)
      line(px - dx, py - dy, px + dx, py + dy, fill, 2)
    }
  }
  const edges = Object.keys(plan.facilities).filter(k => k.includes(':'))
  for (const points of [false, true]) {
    for (const key of edges) if ((key[0] === 'p') === points && !preview.has(key)) edge(key, false)
    if (mode === 'facility') for (const key of preview) if (key.includes(':') && (key[0] === 'p') === points) edge(key, true)
  }
  // 注释沿用车间名称的样式和轮巡遮罩，命中范围与实际绘制的文字底板一致。
  const hits: AnnotationHit[] = []
  for (const note of plan.annotations ?? []) {
    const b = boxes.get(note.hallId)
    if (!b || b.x + b.w < scroll.x || b.y + b.h < scroll.y || b.x > right || b.y > bottom) continue
    const bounds = label(note.text, b.x + note.x * sx, b.y + note.y * sy, b.w - 3, paper, false, b)
    if (bounds) hits.push({ ...bounds, note })
  }
  return hits.reverse()
}

export function paintFocus(active: HTMLCanvasElement, layer: ProjectLayer | undefined, view: MapView, started?: number) {
  const ctx = active.getContext('2d')
  if (!ctx || !layer) {
    active.hidden = true
    delete active.dataset.phase
    return
  }
  const { sx, sy, width, height } = view
  const dpr = Math.min(window.devicePixelRatio || 1, 2)
  const border = new Path2D()
  const paths = new Map<string, Path2D>()
  const gap = layer.patches[0].gap
  const dx = sx - gap, dy = sy - gap, radius = Math.min(2.8, dx * .2, dy * .2)
  let left = width, top = height, right = 0, bottom = 0
  for (const { x, y, cols, points, color } of layer.patches) {
    let path = paths.get(color)
    if (!path) { path = new Path2D(); paths.set(color, path) }
    for (const index of points) {
      const col = index % cols, row = Math.floor(index / cols), u = x + col * sx, v = y + row * sy
      const px = u + gap / 2, py = v + gap / 2
      if (dx >= 4 && dy >= 4 && path.roundRect) path.roundRect(px, py, dx, dy, radius)
      else path.rect(px, py, dx, dy)
      left = Math.min(left, u); top = Math.min(top, v)
      right = Math.max(right, u + sx); bottom = Math.max(bottom, v + sy)
      if (!points.has(index - cols)) { border.moveTo(u, v); border.lineTo(u + sx, v) }
      if (!points.has(index + cols)) { border.moveTo(u, v + sy); border.lineTo(u + sx, v + sy) }
      if (!col || !points.has(index - 1)) { border.moveTo(u, v); border.lineTo(u, v + sy) }
      if (col === cols - 1 || !points.has(index + 1)) { border.moveTo(u + sx, v); border.lineTo(u + sx, v + sy) }
    }
  }
  left = Math.max(0, Math.floor(left) - 7)
  top = Math.max(0, Math.floor(top) - 7)
  const w = Math.min(width, Math.ceil(right) + 7) - left, h = Math.min(height, Math.ceil(bottom) + 7) - top
  const cutouts = layer.cutouts.filter(r => r.x < left + w && r.y < top + h && r.x + r.w > left && r.y + r.h > top)
  active.hidden = false
  if (active.width !== Math.round(w * dpr)) active.width = Math.round(w * dpr)
  if (active.height !== Math.round(h * dpr)) active.height = Math.round(h * dpr)
  Object.assign(active.style, { left: left + 'px', top: top + 'px', width: w + 'px', height: h + 'px' })
  ctx.setTransform(dpr, 0, 0, dpr, -left * dpr, -top * dpr)
  ctx.clearRect(left, top, w, h)
  ctx.save()
  ctx.lineCap = 'round'
  ctx.lineWidth = Math.min(2.4, sx * .4, sy * .4, gap * 1.55)
  ctx.strokeStyle = '#097c9d'
  ctx.shadowColor = '#1ecddd99'
  ctx.shadowBlur = 4 * dpr
  ctx.stroke(border)
  ctx.shadowBlur = 0
  ctx.lineWidth *= .5
  ctx.strokeStyle = '#9dfffe'
  ctx.stroke(border)
  ctx.restore()
  for (const [color, path] of paths) {
    ctx.fillStyle = color
    ctx.fill(path)
  }
  for (const r of cutouts) ctx.clearRect(r.x, r.y, r.w, r.h)

  active.dataset.phase = 'settled'
  if (started === undefined) return

  // The layer contains only the selected tiles and outline. Animate it as a
  // whole so disconnected patches breathe together without repainting the map.
  const stop = startBreathing(active, started,
    { filter: 'brightness(1)', opacity: 1 }, { filter: 'brightness(1.28)', opacity: .76 })
  if (stop) active.dataset.phase = 'breathe'
  return stop
}
