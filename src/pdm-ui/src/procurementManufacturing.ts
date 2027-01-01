import { packageFlowLabel, productionMovementNote } from './productionTracking'
import type { ProjectProcurementTrackingItem } from './types'

// 计划外采购也可归到非标件。只有旧版本缺少来源标志时才按分类兼容。
export const isManufacturing = (row: ProjectProcurementTrackingItem) =>
  !!row.manufacturing || (row.isPurchase == null ? /非标件|NonStandard/.test(row.bomKind) : !row.isPurchase)
export function isManufacturingReady(row: ProjectProcurementTrackingItem) {
  const demand = row.quantity ?? 0
  return demand > 0 && !row.isDemandCanceled && row.manufacturing?.status !== '变更待处理'
    && (row.manufacturing?.qualifiedQuantity ?? 0) >= demand
}
export function outstandingDates(batch: import('./types').ProcurementManufacturingBatch) {
  const current = batch.external
  if (!current || current.node == null || !current.pendingResubmit) return [batch.promisedOn]
  return current.pendingDelivery ? [batch.promisedOn, current.reworkPromise] : [current.reworkPromise]
}
export function manufacturingValue(row: ProjectProcurementTrackingItem, key: string, displayName?: (account: string) => string): unknown {
  const m = row.manufacturing
  const flow = packageFlowLabel(m?.flowStatus)
  if (flow && (key === 'purchaseRequisitionStatus' || key === 'purchaseOrderStatus')) return flow
  switch (key) {
    case 'dataSource': return isManufacturing(row) ? '制造中心' : 'U9C'
    case 'revision': return m?.revision
    case 'supplier': return m?.suppliers
    case 'productionReceivedAt': return m?.receivedAt
  }
  if (!isManufacturing(row)) return row[key as keyof ProjectProcurementTrackingItem]
  switch (key) {
    case 'purchaseRequisitionNumbers': return row.releasePackageNumber?.split('、') ?? []
    case 'purchaseRequisitionStatus': return m?.receivedAt ? '已接收' : '待生产接收'
    case 'purchaseRequisitionCreatedAt': return m?.publishedAt
    case 'purchaseRequisitionDeliveryDate': return m?.requiredOn
    case 'purchaseOrderNumbers': return m?.batches.map(b => `${b.route === 'Self' ? '自制' : '外协'} · ${b.id.slice(0,8)}`) ?? []
    case 'purchaseOrderStatus': return m?.status ?? '待生产接收'
    case 'buyerName': return m?.responsible
    case 'purchaseQuantity': return m?.assignedQuantity ?? 0
    case 'arrivedQuantity': return m?.submittedQuantity ?? 0
    case 'purchaseRemark': {
      const note = m?.latestNote
      if (!note || (note !== 'External' && note !== 'Self' && !note.includes('；负责人：'))) return note
      let latest: import('./productionTracking').ProductionMovement | undefined
      for (const batch of m?.batches ?? []) {
        for (const move of batch.history ?? []) {
          if (move.note === note && (!latest || move.occurredAt > latest.occurredAt)) latest = move
        }
      }
      return productionMovementNote(note, latest?.kind, displayName)
    }
    case 'purchaseDeliveryDate': case 'latestDeliveryDate': return m?.forecastOn
    case 'requestedQuantity': case 'approvedQuantity': return row.quantity
    case 'inventoryQuantity': return Math.max(0, (m?.qualifiedQuantity ?? 0) - (m?.issuedQuantity ?? 0))
    case 'receiptQuantity': return m?.qualifiedQuantity ?? 0
    case 'receiptDate': return m?.qualifiedAt
    case 'issueQuantity': return m?.issuedQuantity ?? 0
    case 'issueDate': return m?.issuedAt
    default: return row[key as keyof ProjectProcurementTrackingItem]
  }
}

export function manufacturingStats(items: ProjectProcurementTrackingItem[], today: string) {
  const rows = items.filter(r => isManufacturing(r) && (r.quantity ?? 0) > 0)
  const complete = isManufacturingReady
  const open = rows.filter(r => !complete(r))
  const pendingDates = (r: ProjectProcurementTrackingItem) => packageFlowLabel(r.manufacturing?.flowStatus) ? [] : r.manufacturing?.batches.filter(b=>b.quantity>b.qualifiedQuantity).flatMap(outstandingDates) ?? []
  const late = (r: ProjectProcurementTrackingItem, target?: string | null) => !!target && [r.manufacturing?.forecastOn,...pendingDates(r)].some(date=>!!date&&date.slice(0,10)>target.slice(0,10))
  const critical = rows.filter(r => r.impactStage === 'Assembly' || r.impactStage === 'Commissioning')
  return {
    total:rows.length, complete:rows.filter(complete).length,
    overdue:open.filter(r => [r.manufacturing?.forecastOn,...pendingDates(r)].some(date=>!!date&&date.slice(0,10)<today)).length,
    mismatch:open.filter(r => late(r,r.manufacturing?.requiredOn)).length,
    shortage:open.filter(r => late(r,r.impactStage === 'Assembly' ? r.assemblyStartDate : r.impactStage === 'Commissioning' ? r.commissioningStartDate : null)).length,
    critical:critical.length,criticalComplete:critical.filter(complete).length,
    unreceived:rows.filter(r => !r.manufacturing?.receivedAt).length,
    unassigned:rows.filter(r => (r.manufacturing?.assignedQuantity ?? 0) < (r.quantity ?? 0)).length,
  }
}
