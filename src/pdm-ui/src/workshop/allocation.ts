import { gridSize, splitKey } from './mapGeometry'
import { workshopCellKind, workshopKey, type WorkshopAllocation, type WorkshopBoard, type WorkshopOccupant, type WorkshopPlan, type WorkshopProject } from './types'

const palette = ['#64B7A7', '#E7A475', '#AA93DC', '#74B4DF', '#E88BA1', '#9BC46D', '#57A0AF', '#E3BA63', '#8F9DE4']

export function isMainProject(p: WorkshopProject) {
  return !p.isSubproject && (!p.rootProjectId || p.rootProjectId === p.id)
}

export function indexBoard(data: WorkshopBoard) {
  const projects = new Map(data.projects.map(project => [project.id, project]))
  const cells = new Map<string, WorkshopAllocation>()
  const occupied = new Map<string, WorkshopOccupant>()
  const totals = new Map<string, { color: string; cells: string[]; due: boolean }>()
  for (const entry of data.allocations) {
    const project = entry.projectId && projects.get(entry.projectId)
    const item = {
      projectId: project ? project.id : undefined, color: entry.color,
      label: project ? project.code || project.name : '已占用',
    }
    for (const key of entry.cells) {
      cells.set(key, entry)
      occupied.set(key, item)
    }
    if (!project) continue
    const sum = totals.get(project.id) ?? { color: entry.color, cells: [], due: false }
    sum.cells.push(...entry.cells)
    if (entry.expectedReleaseDate && entry.expectedReleaseDate <= data.today) sum.due = true
    totals.set(project.id, sum)
  }
  const reserved = new Set(data.reservedCells)
  for (const key of reserved) occupied.set(key, { color: '#9CA3B8', label: '已预约' })
  const used = new Set([...totals.values()].map(t => t.color.toUpperCase()))
  // Keep original ownership for mutations. Only the status map and tour group existing child allocations.
  const mainTotals = new Map<string, { color: string; cells: string[] }>()
  let statusOccupied = occupied
  for (const [id, total] of totals) {
    const p = projects.get(id)!
    const root = isMainProject(p) ? p : p.rootProjectId && projects.get(p.rootProjectId)
    const main = root && isMainProject(root) ? root : undefined
    if (main) {
      const sum = mainTotals.get(main.id) ?? { color: totals.get(main.id)?.color ?? total.color, cells: [] }
      sum.cells.push(...total.cells)
      mainTotals.set(main.id, sum)
    }
    if (main?.id === id) continue
    if (statusOccupied === occupied) statusOccupied = new Map(occupied)
    const display = main
      ? { projectId: main.id, color: mainTotals.get(main.id)!.color, label: main.code || main.name }
      : { color: '#9399a4', label: '已占用' }
    for (const key of total.cells) statusOccupied.set(key, display)
  }
  return { cells, projects, occupied, totals, reserved, mainTotals, statusOccupied, today: data.today,
    nextColor: palette.find(c => !used.has(c)) ?? palette[used.size % palette.length] }
}

// A region is a four-connected area of the same project within one hall. An intervening wall splits it.
export function connectedArea(plan: WorkshopPlan, keys: string[], origin: string) {
  const remaining = new Set(keys)
  if (!remaining.delete(origin)) return []
  const result = [origin]
  for (const cell of result) {
    const { id, x, y } = splitKey(cell)
    for (const [dx, dy] of [[-1, 0], [1, 0], [0, 1], [0, -1]]) {
      const edge = (dx ? 'v:' : 'h:') + workshopKey(id, x + Math.max(dx, 0), y + Math.max(dy, 0))
      const next = workshopKey(id, x + dx, y + dy)
      if (plan.facilities[edge] !== 'wall' && remaining.delete(next)) result.push(next)
    }
  }
  return result
}

export function translateArea(plan: WorkshopPlan, keys: string[], from: string, to: string, occupied: ReadonlyMap<string, WorkshopOccupant>) {
  const start = splitKey(from), end = splitKey(to)
  const hall = plan.halls.find(h => h.id === end.id)
  const original = new Set(keys)
  if (!hall || !original.has(from)) return
  const { cols, rows } = gridSize(plan, hall)
  const result: string[] = []
  for (const key of keys) {
    const cell = splitKey(key)
    const x = end.x + cell.x - start.x, y = end.y + cell.y - start.y
    const dest = workshopKey(end.id, x, y)
    if (cell.id !== start.id || x < 0 || y < 0 || x >= cols || y >= rows ||
        workshopCellKind(plan, dest) || occupied.has(dest) && !original.has(dest)) return
    result.push(dest)
  }
  return result
}

export function utilisation(plan: WorkshopPlan, occupied: ReadonlyMap<string, WorkshopOccupant>) {
  const counts = new Map(plan.halls.map(hall => {
    const { cols, rows } = gridSize(plan, hall)
    return [hall.id, { name: hall.name, total: hall.width * hall.height, capacity: cols * rows, used: 0 }]
  }))
  for (const key of Object.keys(plan.facilities)) {
    if (!workshopCellKind(plan, key)) continue
    const entry = counts.get(splitKey(key).id)
    if (entry) entry.capacity--
  }
  for (const key of occupied.keys()) {
    const entry = counts.get(splitKey(key).id)
    if (entry) entry.used++
  }
  const halls = [...counts.values()]
  const total = halls.reduce((acc, curr) => ({
    total: acc.total + curr.total, capacity: acc.capacity + curr.capacity, used: acc.used + curr.used,
  }), { total: 0, capacity: 0, used: 0 })
  return { ...total, halls }
}
