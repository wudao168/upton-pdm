import { isManufacturing, isManufacturingReady, outstandingDates } from './procurementManufacturing'
import type { ProcurementReturnInput, ProjectProcurementTrackingItem } from './types'

type PurchaseBalance = Pick<ProjectProcurementTrackingItem, 'purchaseGap' | 'purchaseExcess' | 'returnReviewRequired'>
const quantityFormat = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 9 })

export function purchaseBalanceValue(row?: PurchaseBalance) {
  if (row?.returnReviewRequired) return '待核实'
  const excess = row?.purchaseExcess ?? 0
  return excess > 0 ? `超购 ${quantityFormat.format(excess)}` : row?.purchaseGap ?? '—'
}

// 仅当前采购单行随本次核实保存，其他行使用已保存值。来源不明的冲回须等服务端复核。
export function previewPurchaseBalance(row: ProjectProcurementTrackingItem, selected: number, change: ProcurementReturnInput): PurchaseBalance | null {
  const lines = row.returnLines
  if (row.returnReviewRequired || row.purchaseDemand == null || !lines?.[selected]) return null
  if (change.status === 'Pending') return { returnReviewRequired: true }
  const saved = lines[selected]
  if (saved.status === change.status && saved.returnedQuantity === change.returnedQuantity
    && saved.confirmedReplacementQuantity === change.confirmedReplacementQuantity) return null
  const round = (n: number) => Number(n.toFixed(9))
  let effective = 0
  for (const [index, line] of lines.entries()) {
    if (line.status === 'Pending') return null
    const current = index === selected ? change : line
    const deduction = current.status === 'Refund' || current.status === 'Exchange'
      ? round(current.returnedQuantity - current.confirmedReplacementQuantity) : 0
    effective = round(effective + round(line.purchaseQuantity - deduction))
  }
  const delta = round(effective - row.purchaseDemand)
  return { purchaseGap: Math.max(0, -delta), purchaseExcess: Math.max(0, delta) }
}

type ProcurementRiskMetric = 'risk-assembly' | 'risk-commissioning' | 'risk-unconfirmed'
type ProcurementPendingMetric = 'pending-purchase' | 'pending-manufacturing' | 'pending-review'
type ProcurementReadinessMetric = 'ready-complete' | 'ready-incomplete'
export type ProcurementMetric = 'ready' | 'risk' | 'exception' | 'overdue' | 'mismatch' | 'pending'
  | ProcurementReadinessMetric | ProcurementRiskMetric | ProcurementPendingMetric

export function isProcurementRiskMetric(metric: ProcurementMetric | '') {
  return metric.startsWith('risk')
}

export function deliveryDay(value?: string | null) {
  if (!value) return Number.NaN
  return new Date(value).setHours(0, 0, 0, 0)
}

interface MaterialFollowUp {
  purchaseSummary?: ProjectProcurementTrackingItem
  readiness?: ProcurementReadinessMetric
  risk?: { metric: ProcurementRiskMetric; label: string; reason: string }
  overdue: boolean
  mismatch: boolean
  pending?: ProcurementPendingMetric
}

const materialKey = (row: ProjectProcurementTrackingItem) =>
  JSON.stringify([row.projectCode, row.subprojectCode, row.materialCode.trim().toUpperCase()])

function isOpenDemand(row: ProjectProcurementTrackingItem) {
  return !row.isDemandCanceled && !row.isWarehouseMovementRow && (row.quantity ?? 0) > 0
    && !row.purchaseOrderNumbers.length && !isManufacturing(row)
}

export function matchesProcurementMetric(row: MaterialFollowUp | undefined, metric: ProcurementMetric) {
  if (!row) return false
  if (metric === 'ready') return !!row.readiness
  if (metric === 'exception') return row.overdue || row.mismatch
  if (metric === 'overdue' || metric === 'mismatch') return row[metric]
  if (metric === 'pending') return !!row.pending
  if (metric === 'risk') return !!row.risk
  return row.readiness === metric || row.risk?.metric === metric || row.pending === metric
}

export function summarizeProcurementTracking(items: ProjectProcurementTrackingItem[], today: number) {
  const stats = { total: 0, complete: 0, assembly: 0, commissioning: 0, unconfirmed: 0,
    exceptions: 0, overdue: 0, mismatch: 0, pendingPurchase: 0, pendingManufacturing: 0, pendingReview: 0 }
  const followUp = new Map<ProjectProcurementTrackingItem, MaterialFollowUp>()
  // 首行携带料号汇总，但可能属于已退款或已收齐的采购单。
  const summaries = new Map<string, ProjectProcurementTrackingItem>()
  const firstOpen = new Map<string, ProjectProcurementTrackingItem>()
  for (const row of items) {
    if (row.purchaseGap != null || row.purchaseExcess != null || row.returnReviewRequired) summaries.set(materialKey(row), row)
    if (isOpenDemand(row)) {
      const key = materialKey(row)
      if (!firstOpen.has(key)) firstOpen.set(key, row)
    }
  }

  for (const row of items) {
    const demand = row.quantity ?? 0
    if (row.isWarehouseMovementRow || row.isDemandCanceled) continue
    const manufacturing = isManufacturing(row)
    const production = row.manufacturing
    const key = manufacturing ? '' : materialKey(row)
    const summary = summaries.get(key)
    // 齐套按采购单行判断。旧快照缺少行级标记时沿用整料待核实状态。
    const linePending = row.isReturnLinePending ?? summary?.returnReviewRequired
    const available = manufacturing ? production?.qualifiedQuantity ?? 0
      : linePending ? 0 : row.effectiveArrivedQuantity ?? row.arrivedQuantity
    const entry: MaterialFollowUp = { overdue: false, mismatch: false }
    const hasGap = !summary?.returnReviewRequired && (summary?.purchaseGap ?? 0) > 0
    const gapRow = hasGap ? firstOpen.get(key) ?? summary : summary
    if (row === gapRow) entry.purchaseSummary = summary
    if (summary === row && row.returnReviewRequired) {
      entry.pending = 'pending-review'
      stats.pendingReview++
    } else if (hasGap && (row === gapRow || isOpenDemand(row))) {
      // 多条未转采购的需求均可筛选，料号计数和导出缺口仅保留一次。
      entry.pending = 'pending-purchase'
      if (row === gapRow) stats.pendingPurchase++
    }
    if (demand <= 0) {
      if (entry.pending || entry.purchaseSummary) followUp.set(row, entry)
      continue
    }
    followUp.set(row, entry)
    stats.total++
    entry.readiness = 'ready-incomplete'
    if (manufacturing ? isManufacturingReady(row) : available >= demand) {
      stats.complete++
      entry.readiness = 'ready-complete'
      continue
    }

    const online = !production?.flowStatus || production.flowStatus === 'Active'
    const outstanding = !online ? [] : production?.batches?.filter(batch => batch.qualifiedQuantity < batch.quantity) ?? []
    const batchDays = outstanding.flatMap(outstandingDates).map(deliveryDay)
    const forecast = deliveryDay(manufacturing ? online ? production?.forecastOn : null : row.latestDeliveryDate)
    const dueDays = (manufacturing ? [forecast, ...batchDays]
      : [Number.isFinite(forecast) ? forecast : deliveryDay(row.purchaseDeliveryDate)]).filter(Number.isFinite)
    const required = deliveryDay(manufacturing ? production?.requiredOn : row.purchaseRequisitionDeliveryDate)
    entry.overdue = dueDays.some(day => day < today)
    entry.mismatch = dueDays.some(day => day > required)
    if (entry.overdue) stats.overdue++
    if (entry.mismatch) stats.mismatch++
    if (entry.overdue || entry.mismatch) stats.exceptions++

    if (row.impactStage === 'Assembly' || row.impactStage === 'Commissioning') {
      const assembly = row.impactStage === 'Assembly'
      const stage = assembly ? '装配' : '调试'
      const start = deliveryDay(assembly ? row.assemblyStartDate : row.commissioningStartDate)
      if (dueDays.some(day => day > start)) {
        entry.risk = { metric: assembly ? 'risk-assembly' : 'risk-commissioning', label: `影响${stage}`, reason: `预计交期晚于${stage}计划开始日期` }
        if (assembly) stats.assembly++
        else stats.commissioning++
      } else {
        const missingDelivery = !dueDays.length || (manufacturing && batchDays.some(day => !Number.isFinite(day)))
        const missingStart = !Number.isFinite(start)
        if (missingDelivery || missingStart) {
          const missing = [missingDelivery ? '缺少交期' : '', missingStart ? `缺少${stage}计划开始日期` : ''].filter(Boolean)
          entry.risk = { metric: 'risk-unconfirmed', label: '待确认', reason: missing.join('、') }
          stats.unconfirmed++
        }
      }
    }

    if (manufacturing) {
      if (!production?.receivedAt || (production.assignedQuantity ?? 0) < demand) {
        entry.pending = 'pending-manufacturing'
        stats.pendingManufacturing++
      }
    } else if (!summary && (!row.purchaseOrderNumbers.length || (row.effectivePurchaseQuantity ?? row.purchaseQuantity) < demand)) {
      entry.pending = 'pending-purchase'
      stats.pendingPurchase++
    }
  }
  return { ...stats, followUp }
}
