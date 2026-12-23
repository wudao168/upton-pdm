import type { StockCycleSummary, StockedMaterialRow, StockPurchaseCycle } from './stockedMaterials'
import { isFractionalCount, requiresWholeQuantity, u9UnitName } from './u9Units'

export const cycleLabels = {
  veryFrequent: '采购过于频繁', frequent: '采购偏频繁', normal: '周期合理',
  long: '采购间隔偏长', veryLong: '长周期采购', insufficient: '数据不足',
}
export const cycleFilters = [
  ['all', '全部常备件'], ['frequent', '采购频繁'], ['normal', '周期合理'],
  ['long', '间隔偏长'], ['idle', '长期未采购'], ['insufficient', '数据不足'],
] as const
export function cycleInsufficientReason(cycle: StockPurchaseCycle, summary?: StockCycleSummary | null) {
  if (summary?.insufficientReason && cycle.insufficientReason)
    return `${summary.insufficientReason}按上次有效快照统计，${cycle.insufficientReason}`
  return summary?.insufficientReason || cycle.insufficientReason || '查看采购明细与趋势'
}
export function cycleAdvice(row: StockedMaterialRow) {
  const c = row.cycle
  if (!c) return '—'
  if (c.differentUnitLines) return '核对采购单位'
  if (c.idle) return '复核库存与需求'
  if (c.rating === 'insufficient') return '暂不推荐'
  if (c.rating === 'normal') return '保持现有参数'
  const delta = (c.suggestedQuantity ?? 0) - (row.snapshot.plan?.reorderQuantity ?? 0)
  if (c.rating === 'frequent' || c.rating === 'veryFrequent')
    return c.suggestedQuantity != null && delta > 0 ? '建议增加再订货量' : '核对批量与交期'
  return c.suggestedQuantity != null && delta < 0 ? '建议减少再订货量' : '排查库存积压'
}
export function stockUnit(row: StockedMaterialRow) {
  return row.snapshot.plan?.unitCode || row.material.unitCode || row.snapshot.plan?.unitName || ''
}
export const unitLabel = (row: StockedMaterialRow) => row.snapshot.plan?.unitName || u9UnitName(stockUnit(row))
export const daysLabel = (v: number | null) => v == null ? '—' : v + '天'
export function trend(cycle: StockPurchaseCycle) {
  const max = Math.max(1, ...cycle.history.map(item => item.quantity))
  return cycle.history.map((item, i) => {
    const prev = cycle.history[i + 1]
    return { ...item, percent: item.quantity / max * 100, gap: prev ? (Date.parse(item.date) - Date.parse(prev.date)) / 86400000 : null }
  })
}

export function makeAdjustment(row: StockedMaterialRow) {
  const plan = row.snapshot.plan!
  return {
    row, selected: false, actual: null as number | null, minimum: null as number | null, pack: null as number | null,
    lead: null as number | null, buffer: null as number | null,
    safety: plan.safetyStockQuantity, reorder: plan.reorderQuantity ?? null,
    state: '' as '' | 'saving' | 'saved' | 'failed', message: '',
  }
}
export type Adjustment = ReturnType<typeof makeAdjustment>
export const maxStock = 999999999999
const valid = (value: number | null, unit: string) => value != null && Number.isFinite(value) && value > 0 && value <= maxStock
  && !isFractionalCount(value, unit) && Number(value.toFixed(9)) === value
const rounded = (amount: number) => Math.ceil(Number(amount.toFixed(9)))
export function recommendations(a: Adjustment, target: number) {
  const c = a.row.cycle!
  const unit = stockUnit(a.row)
  const usage = a.actual ?? c.monthlyEstimate
  const step = a.pack ?? 1
  if (c.rating === 'insufficient' || c.differentUnitLines || !usage || usage <= 0
    || !valid(step, unit) || (a.minimum != null && !valid(a.minimum, unit))) return null
  // 采购量按整包向上取整。未提供交期或波动缓冲时不推断安全库存。
  const amount = Math.max(usage * target, a.minimum || 0)
  const reorder = a.actual == null && a.minimum == null && a.pack == null
    ? c.suggestedQuantity : Number((rounded(amount / step) * step).toFixed(9))
  const rawSafety = a.lead != null && a.lead > 0 && a.buffer != null && a.buffer >= 0
    ? usage * (a.lead + a.buffer) / 30 : null
  const safety = rawSafety == null ? null : requiresWholeQuantity(unit) ? rounded(rawSafety) : Math.ceil(rawSafety * 1000) / 1000
  return { reorder, safety }
}
export function adjustmentError(a: Adjustment) {
  const p = a.row.snapshot.plan!
  const unit = stockUnit(a.row)
  if (!p.syncedAt || !p.isEffective || a.row.snapshot.lastError) return '请先回读库存规划'
  if (!valid(a.reorder, unit) || !valid(a.safety, unit)) return requiresWholeQuantity(unit) ? '请填写有效正整数' : '请输入正数，最多9位小数'
  if (a.reorder === p.reorderQuantity && a.safety === p.safetyStockQuantity) return '未调整'
  return ''
}
