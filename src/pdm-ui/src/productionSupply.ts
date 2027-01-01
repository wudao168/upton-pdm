import { downloadExteriorSupplyFile, requestJson } from './api'
import { productionRequestId } from './productionTracking'

export interface SupplyNode { name: string; planned: string; actual?: string | null }
export interface SupplyEntry {
  requestId: string; kind: string; actor: string; at: string; text: string; reworkId?: string | null
  channel?: string; next?: string; before?: string; after?: string; party?: string; issueId?: string
  counterparty?: string; confirmedOn?: string; issueType?: string; solution?: string; escalated?: boolean
  change?: { number: string; previousQuantity?: number; proposedQuantity?: number; previousPromise?: string; proposedPromise?: string }
}
export interface SupplyLog { original?: string; category: string; nodes: SupplyNode[]; entries: SupplyEntry[]; material?: { modulePosition?: string; impactStage?: string } }
export interface SupplyEvent {
  id?: string; sourceKind?: string; sourceUnclear?: boolean
  kind: string; date: string; quantity: number; reason?: string; operator?: string; reinspection?: boolean
  reworkId?: string | null; previousReworkId?: string | null; disposition?: string; occurredAt?: string
}
export interface SupplyBatchTrace {
  lotId: string; project: string; projectName: string; package: string
  drawing: string; revision: string; name: string; supplier: string; unit: string; stage: string
  quantity: number; delivered: number; received: number; qualified: number; conceded: number
  pools: { kind: string; name: string; quantity: number; pausedQuantity: number }[]
  events: SupplyEvent[]; previousEvents: SupplyEvent[]; reworkEntries: SupplyEntry[]; canOpenFollowUp: boolean
}
export interface SupplyTraceTarget { releaseId: string; lotId: string }
export const readSupplyTrace = (token: string, target: SupplyTraceTarget, signal: AbortSignal) =>
  requestJson<SupplyBatchTrace>('/api/production-tracking/status/releases/' + encodeURIComponent(target.releaseId) +
    '/external-trace/' + encodeURIComponent(target.lotId), { signal }, token)
export interface SupplyRow {
  releaseId: string; lotId: string; version: number; project: string; projectName: string; package: string
  materialCode: string; drawing: string; name: string; revision: string; unit: string
  supplier: string; ownerName: string; stage: string; urgent: boolean
  quantity: number; delivered: number; qualified: number; required?: string; promise?: string
  deliveredOn?: string; last?: string; next?: string; alert: string; node: string; nodeLate: boolean
  canEdit: boolean; canPromise: boolean; active: boolean; pending: boolean; risk: boolean; issues: number
  returning?: boolean; conceded?: number
  progress?: { issued?: string; fullReceipt?: string; leadDays?: number; varianceDays?: number; dataStatus: string
    received: number; changes: number; lastProgress?: string }
  rework?: { count: number; toDeliver: number; toReceive: number; toInspect: number; reason?: string
    promise?: string; next?: string; overdue: boolean; canPromise: boolean }
  events?: SupplyEvent[]; changeReason?: string
  log: SupplyLog; archives: Array<{ supplier: string; at: string; log: SupplyLog }>
}
export interface SupplyTotals {
  unit: string; required: number; delivered: number; received: number; qualified: number; rework: number; scrap: number; conceded?: number; returned?: number
}
export interface SupplyDeliveryCounts {
  batches: number; completed: number; overdue: number; dueToday: number; dueThree: number
  dueWeek: number; unconfirmed: number; urgentOpen: number; completeData: number
}
export interface SupplyOnTimeRate { onTime: number; sample: number }
export interface SupplySupplierDelivery { supplier: string; batches: number; overdue: number }
export interface SupplyBottleneck {
  lotId: string; drawing: string; name: string; revision: string; package: string
  supplier: string; owner: string; promise?: string | null; status: string; delayDays: number
  stage: string; remaining: number; unit: string
}
export interface SupplyDeliveryOverview {
  today: string; counts: SupplyDeliveryCounts; originalOnTime: SupplyOnTimeRate; latestOnTime: SupplyOnTimeRate
  latestPromise?: string | null; owners: string[]; suppliers: SupplySupplierDelivery[]
  releaseMonths: { month: string; urgent: boolean; regular: boolean }[]
  delayCategories: { category: string; count: number }[]; bottlenecks: SupplyBottleneck[]
}
export interface SupplyProjectSummary {
  project: string; name: string; drawings: number; ready: number; held: number; totals: SupplyTotals[]
  overview?: SupplyDeliveryOverview
}
export interface QualityLot {
  toReceiveAgain?: number; toReinspect?: number; reworkReason?: string; conceded?: number
  releaseId: string; lotId: string; project: string; package: string; route: string; drawing: string; name: string
  revision: string; unit: string; supplier?: string; received: number; qualified: number; toReceive: number; toInspect: number; stage: string
}
export const readSupplySummary = (token: string, month: string, signal: AbortSignal) =>
  requestJson<SupplyProjectSummary[]>('/api/production-tracking/supply/summary' + (month ? '?month=' + month + '-01' : ''), { signal }, token)
export const readQuality = (token: string, signal: AbortSignal) =>
  requestJson<QualityLot[]>('/api/production-tracking/quality', { signal }, token)
export interface SupplyBoard {
  supplierOptions?: SupplyOption[]; directoryVisible?: boolean; canReadVisits?: boolean
  today: string; counts: Record<string, number>; total: number; page: number; pageSize: number; rows: SupplyRow[]
  suppliers: string[]; owners: Array<{ username: string; displayName: string }>; projects: string[]
  templates: Record<string, string[]>; channels: string[]; readyLines: number; lines: number
}
export interface SupplyOption { key: string; label: string }
export const supplyFilter = () => ({ search: '', project: '', supplierKey: '', owner: '', category: '', metric: '全部',
  priority: '', completeness: '', sort: '', dueRange: null as string[] | null })
export function readSupply(token: string, filter: ReturnType<typeof supplyFilter>, page: number, signal: AbortSignal) {
  const { dueRange, ...fields } = filter
  const query = new URLSearchParams({ ...fields, page: String(page) })
  if (dueRange?.[0] && dueRange[1]) {
    query.set('dueFrom', dueRange[0])
    query.set('dueTo', dueRange[1])
  }
  return requestJson<SupplyBoard>('/api/production-tracking/supply?' + query, { signal }, token)
}

export function supplyCommands(rows: SupplyRow[], values: Record<string, unknown>) {
  return rows.map(row => ({ ...values, requestId: productionRequestId(), lotId: row.lotId, expectedRowVersion: row.version }))
}
export const saveSupply = (token: string, releaseId: string, commands: ReturnType<typeof supplyCommands>) =>
  requestJson<{ saved: boolean }>('/api/production-tracking/supply/' + releaseId, { method: 'POST', body: JSON.stringify(commands) }, token)

export function supplyPlan(names: string[], start: string, end?: string): SupplyNode[] {
  const first = Date.parse(start)
  const span = Math.max(0, Date.parse(end || start) - first)
  return names.map((name, index) => ({
    name, planned: new Date(first + Math.round(span / 86400000 * index / Math.max(1, names.length - 1)) * 86400000).toISOString().slice(0, 10)
  }))
}
export function openIssues(log: SupplyLog) {
  const resolved = new Set(log.entries.filter(entry => entry.kind === 'Resolve').map(entry => entry.issueId))
  return log.entries.filter(entry => entry.kind === 'Issue' && !resolved.has(entry.requestId))
}

export const supplyDetailPermissions = {
  price: 'production.supply.price.view', editPrice: 'production.supply.price.edit', settlement: 'production.supply.settlement',
  evidence: 'production.supply.evidence.view', editEvidence: 'production.supply.evidence.edit', change: 'production.supply.change',
} as const

export interface SupplyPrice {
  status?: string | null; taxMode?: string | null; taxRate?: number | null; target?: number | null; firstQuote?: number | null
  finalPrice?: number | null; historicalPrice?: number | null; freight?: number | null; paymentTerms?: string | null
  contractNumber?: string | null; advance?: number | null; arrival?: number | null; acceptance?: number | null
  retention?: number | null; deferredPricing?: boolean
}
export interface SupplyFinanceEntry {
  id: string; reference: string; amount: number; date: string; note?: string; actor: string; recordedAt: string
}
export interface SupplyCommercial {
  priceHistory?: { previous?: number; current?: number; previousHistorical?: number; currentHistorical?: number; actor: string; at: string }[]
  price: SupplyPrice; payments: SupplyFinanceEntry[]; invoices: SupplyFinanceEntry[]
  changes: { id: string; number: string; previous?: number; proposed: number; at: string }[]
  payable?: number | null; paid: number; invoiced: number; paymentStatus: string; invoiceStatus: string
  savings?: number | null; unpricedAmount?: number | null
}
export interface SupplyEvidence {
  id: string; name: string; kind: string; length: number; actor: string; recordedAt: string; visitId?: string
}
export interface SupplyVisit {
  id: string; date: string; place: string; note: string; actor: string; recordedAt: string
  purpose?: string; approvalRef?: string; editedBy?: string; editedAt?: string
}
export interface SupplyVisitStats extends SupplyOption {
  visits: number; days: number; projects: number; suppliers: number; photos: number
}
export interface SupplyVisitItem extends SupplyTraceTarget {
  project: string; package: string; drawing: string; name: string; supplier: string; visit: SupplyVisit; photos: number
}
export interface SupplyVisitReport {
  rows: SupplyVisitItem[]; page: number; pageSize: number; totals: SupplyVisitStats
  projects: SupplyOption[]; suppliers: SupplyOption[]; owners: SupplyOption[]
  byMonth: SupplyVisitStats[]; byOwner: SupplyVisitStats[]; bySupplier: SupplyVisitStats[]
}
export const visitFilter = () => ({ month: '' as string | null, project: '', supplier: '', owner: '', search: '' })
export function readSupplyVisits(token: string, filter: ReturnType<typeof visitFilter>, page: number, signal: AbortSignal) {
  const { month, ...fields } = filter
  const query = new URLSearchParams({ ...fields, page: String(page) })
  if (month) query.set('month', month + '-01')
  return requestJson<SupplyVisitReport>('/api/production-tracking/supply/visits?' + query, { signal }, token)
}
export interface SupplyDetail {
  batch: SupplyRow; today: string; drawingIssuedOn: string; material?: string; specification?: string; demand?: number
  permissions: string[]; commercial?: SupplyCommercial; files: SupplyEvidence[]; visits: SupplyVisit[]
  attachmentKinds: string[]; issueTypes: string[]; parties: string[]; impactStages: string[]
  priceStatuses: string[]; taxModes: string[]; paymentTypes: string[]; firstReceipt: number; firstInspection: number
}

const detailPath = (row: Pick<SupplyRow, 'releaseId' | 'lotId'>) => '/api/production-tracking/supply/' +
  encodeURIComponent(row.releaseId) + '/lots/' + encodeURIComponent(row.lotId)
export const readSupplyDetail = (token: string, row: SupplyTraceTarget, signal: AbortSignal) =>
  requestJson<SupplyDetail>(detailPath(row), { signal }, token)
export const saveSupplyDetail = (token: string, row: SupplyRow, body: Record<string, unknown>) =>
  requestJson<{ saved: boolean }>(detailPath(row), { method: 'POST', body: JSON.stringify(body) }, token)
export const uploadSupplyEvidence = (token: string, row: SupplyRow, file: File, kind: string, requestId: string, visitId?: string) => {
  const body = new FormData()
  body.append('file', file); body.append('kind', kind); body.append('version', String(row.version)); body.append('requestId', requestId)
  if (visitId) body.append('visitId', visitId)
  return requestJson<{ saved: boolean }>(detailPath(row) + '/attachments', { method: 'POST', body }, token)
}
export async function downloadSupplyEvidence(token: string, row: SupplyRow, file: SupplyEvidence) {
  await downloadExteriorSupplyFile(row.releaseId, row.lotId, file.id, file.name, token)
}
