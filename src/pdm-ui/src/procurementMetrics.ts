import { isManufacturing } from './procurementManufacturing'
import type { ProjectProcurementTrackingItem } from './types'

type ProcurementRiskMetric = 'risk-assembly' | 'risk-commissioning' | 'risk-unconfirmed'
type ProcurementPendingMetric = 'pending-purchase' | 'pending-manufacturing'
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
  readiness: ProcurementReadinessMetric
  risk?: { metric: ProcurementRiskMetric; label: string; reason: string }
  overdue: boolean
  mismatch: boolean
  pending?: ProcurementPendingMetric
}

const completedDemand: MaterialFollowUp = { readiness: 'ready-complete', overdue: false, mismatch: false }

export function matchesProcurementMetric(row: MaterialFollowUp | undefined, metric: ProcurementMetric) {
  if (!row) return false
  if (metric === 'ready') return true
  if (metric === 'exception') return row.overdue || row.mismatch
  if (metric === 'overdue' || metric === 'mismatch') return row[metric]
  if (metric === 'pending') return !!row.pending
  if (metric === 'risk') return !!row.risk
  return row.readiness === metric || row.risk?.metric === metric || row.pending === metric
}

export function summarizeProcurementTracking(items: ProjectProcurementTrackingItem[], today: number) {
  const stats = { total: 0, complete: 0, assembly: 0, commissioning: 0, unconfirmed: 0,
    exceptions: 0, overdue: 0, mismatch: 0, pendingPurchase: 0, pendingManufacturing: 0 }
  const followUp = new Map<ProjectProcurementTrackingItem, MaterialFollowUp>()

  for (const row of items) {
    const demand = row.quantity ?? 0
    if (row.isWarehouseMovementRow || row.isDemandCanceled || !(demand > 0)) continue
    stats.total++
    const manufacturing = isManufacturing(row)
    const production = row.manufacturing
    const available = manufacturing ? production?.qualifiedQuantity ?? 0 : row.arrivedQuantity
    if (available >= demand) {
      stats.complete++
      followUp.set(row, completedDemand)
      continue
    }

    const outstanding = production?.batches?.filter(batch => batch.qualifiedQuantity < batch.quantity) ?? []
    const batchDays = outstanding.map(batch => deliveryDay(batch.promisedOn))
    const forecast = deliveryDay(manufacturing ? production?.forecastOn : row.latestDeliveryDate)
    const dueDays = (manufacturing ? [forecast, ...batchDays]
      : [Number.isFinite(forecast) ? forecast : deliveryDay(row.purchaseDeliveryDate)]).filter(Number.isFinite)
    const required = deliveryDay(manufacturing ? production?.requiredOn : row.purchaseRequisitionDeliveryDate)
    const entry: MaterialFollowUp = {
      readiness: 'ready-incomplete', overdue: dueDays.some(day => day < today), mismatch: dueDays.some(day => day > required),
    }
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
    } else if (!row.purchaseOrderNumbers.length || row.purchaseQuantity < demand) {
      entry.pending = 'pending-purchase'
      stats.pendingPurchase++
    }
    followUp.set(row, entry)
  }
  return { ...stats, followUp }
}
