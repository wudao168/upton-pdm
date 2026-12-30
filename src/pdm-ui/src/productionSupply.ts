import { requestJson } from './api'
import { productionRequestId } from './productionTracking'

export interface SupplyNode { name: string; planned: string; actual?: string | null }
export interface SupplyEntry {
  requestId: string; kind: string; actor: string; at: string; text: string
  channel?: string; next?: string; before?: string; after?: string; party?: string; issueId?: string
}
export interface SupplyLog { original?: string; category: string; nodes: SupplyNode[]; entries: SupplyEntry[] }
export interface SupplyRow {
  releaseId: string; lotId: string; version: number; project: string; projectName: string; package: string
  materialCode: string; drawing: string; name: string; revision: string; unit: string
  supplier: string; ownerName: string; stage: string; urgent: boolean
  quantity: number; delivered: number; qualified: number; required?: string; promise?: string
  deliveredOn?: string; last?: string; next?: string; alert: string; node: string; nodeLate: boolean
  canEdit: boolean; canPromise: boolean; active: boolean; pending: boolean; risk: boolean; issues: number
  events?: Array<{ kind: string; date: string; quantity: number }>; changeReason?: string
  log: SupplyLog; archives: Array<{ supplier: string; at: string; log: SupplyLog }>
}
export interface SupplyTotals {
  unit: string; required: number; delivered: number; received: number; qualified: number; rework: number; scrap: number
}
export interface SupplyProjectSummary {
  project: string; name: string; drawings: number; ready: number; held: number; totals: SupplyTotals[]
}
export interface QualityLot {
  releaseId: string; lotId: string; project: string; package: string; route: string; drawing: string; name: string
  revision: string; unit: string; supplier?: string; received: number; qualified: number; toReceive: number; toInspect: number; stage: string
}
export const readSupplySummary = (token: string, month: string, signal: AbortSignal) =>
  requestJson<SupplyProjectSummary[]>('/api/production-tracking/supply/summary' + (month ? '?month=' + month + '-01' : ''), { signal }, token)
export const readQuality = (token: string, signal: AbortSignal) =>
  requestJson<QualityLot[]>('/api/production-tracking/quality', { signal }, token)
export interface SupplyBoard {
  today: string; counts: Record<string, number>; total: number; page: number; pageSize: number; rows: SupplyRow[]
  suppliers: string[]; owners: Array<{ username: string; displayName: string }>; projects: string[]
  templates: Record<string, string[]>; channels: string[]; readyLines: number; lines: number
}
export const supplyFilter = () => ({ search: '', project: '', supplier: '', owner: '', category: '', metric: '全部' })
export const readSupply = (token: string, filter: ReturnType<typeof supplyFilter>, page: number, signal: AbortSignal) =>
  requestJson<SupplyBoard>('/api/production-tracking/supply?' + new URLSearchParams({ ...filter, page: String(page) }), { signal }, token)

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
