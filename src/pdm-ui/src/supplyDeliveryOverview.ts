import type { SupplyDeliveryCounts, SupplyProjectSummary, SupplySupplierDelivery } from './productionSupply'

export const deliveryFilters = ['全部项目', '待完成', '已延期', '临期', '待确认交期', '加急未完成', '资料待补', '已齐套', '暂停或冻结'] as const
export type DeliveryFilter = typeof deliveryFilters[number]

export const deliveryRate = (value: number, total: number) => total > 0 ? (100 * value / total).toFixed(1) + '%' : '—'
export const projectReady = (project: SupplyProjectSummary) =>
  project.drawings > 0 && project.ready === project.drawings && project.held === 0

export function deliveryProjectMatches(project: SupplyProjectSummary, filter: DeliveryFilter) {
  const counts = project.overview?.counts
  switch (filter) {
    case '全部项目': return true
    case '待完成': return counts ? counts.batches > counts.completed : project.drawings > project.ready
    case '已延期': return (counts?.overdue ?? 0) > 0
    case '临期': return (counts?.dueToday ?? 0) + (counts?.dueThree ?? 0) + (counts?.dueWeek ?? 0) > 0
    case '待确认交期': return (counts?.unconfirmed ?? 0) > 0
    case '加急未完成': return (counts?.urgentOpen ?? 0) > 0
    case '资料待补': return !!counts && counts.batches > counts.completeData
    case '已齐套': return projectReady(project)
    case '暂停或冻结': return project.held > 0
  }
}

export function deliveryRollup(projects: SupplyProjectSummary[]) {
  const counts: SupplyDeliveryCounts = {
    batches: 0, completed: 0, overdue: 0, dueToday: 0, dueThree: 0, dueWeek: 0, unconfirmed: 0, urgentOpen: 0, completeData: 0,
  }
  const original = { onTime: 0, sample: 0 }, latest = { onTime: 0, sample: 0 }
  const suppliers = new Map<string, SupplySupplierDelivery>()
  const months = new Map<string, { month: string; projects: number; urgent: number }>()
  const delays = new Map<string, number>()
  let ready = 0, drawings = 0, readyProjects = 0, held = 0
  for (const project of projects) {
    ready += project.ready
    drawings += project.drawings
    held += project.held
    if (projectReady(project)) readyProjects++
    const overview = project.overview
    if (!overview) continue
    for (const key of Object.keys(counts) as (keyof SupplyDeliveryCounts)[]) counts[key] += overview.counts[key]
    original.onTime += overview.originalOnTime.onTime
    original.sample += overview.originalOnTime.sample
    latest.onTime += overview.latestOnTime.onTime
    latest.sample += overview.latestOnTime.sample
    for (const row of overview.suppliers) {
      const key = row.supplier.toLocaleLowerCase()
      const item = suppliers.get(key) ?? { supplier: row.supplier, batches: 0, overdue: 0 }
      item.batches += row.batches
      item.overdue += row.overdue
      suppliers.set(key, item)
    }
    for (const row of overview.releaseMonths) {
      const item = months.get(row.month) ?? { month: row.month.slice(0, 7), projects: 0, urgent: 0 }
      item.projects++
      if (row.urgent) item.urgent++
      months.set(row.month, item)
    }
    for (const row of overview.delayCategories) delays.set(row.category, (delays.get(row.category) ?? 0) + row.count)
  }
  return {
    counts, ready, drawings, readyProjects, held, original, latest,
    suppliers: [...suppliers.values()].filter(row => row.overdue > 0)
      .sort((a, b) => b.overdue - a.overdue || b.overdue / b.batches - a.overdue / a.batches || a.supplier.localeCompare(b.supplier, 'zh-CN')).slice(0, 8),
    delays: [...delays].map(([category, count]) => ({ category, count }))
      .sort((a, b) => b.count - a.count || a.category.localeCompare(b.category, 'zh-CN')).slice(0, 8),
    months: [...months.values()].sort((a, b) => b.month.localeCompare(a.month)).slice(0, 6),
  }
}
