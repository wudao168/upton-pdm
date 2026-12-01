import { requestJson } from '../api'

const route = '/api/design-tools/cycle-time/schemes'
const requestTimeoutMs = 30_000

export const cycleTimeHistoryPermission = 'design-tools.cycle-time.schemes.view'
export const cycleTimeSavePermission = 'design-tools.cycle-time.schemes.save'
export const cycleTimeDeletePermission = 'design-tools.cycle-time.schemes.delete'
export const cycleTimeHistoryLabel = '记录查询'

export interface CycleTimeSchemeIdentity {
  id: string
  savedAt: string | null
  canUpdate?: boolean
}

export interface CycleTimeSchemeSummary {
  id: string
  projectNumber: string
  projectName: string
  customer: string
  productName: string
  requiredCycleTime: number | string | null
  author: string
  savedAt: string
  canUpdate?: boolean
}

export interface CycleTimeSchemePatch {
  productName?: string
  requiredCycleTime?: string | number
  notes?: string
}

export interface CycleTimeSchemePage {
  items: CycleTimeSchemeSummary[]
  page: number
  pageSize: number
  total: number
}

export function listCycleTimeSchemes(token: string, search: string, page: number, pageSize: number, signal?: AbortSignal, customer?: string) {
  const query = new URLSearchParams({ q: search, page: String(page), pageSize: String(pageSize) })
  if (customer?.trim()) query.set('customer', customer.trim())
  return requestJson<CycleTimeSchemePage>(`${route}?${query}`, { signal }, token, requestTimeoutMs, '节拍方案查询超时，请重试。')
}

export function readCycleTimeScheme(token: string, id: string, signal?: AbortSignal) {
  return requestJson<CycleTimeSchemeSummary & { scheme: unknown; canUpdate?: boolean }>(`${route}/${encodeURIComponent(id)}`, { signal }, token, requestTimeoutMs, '打开节拍方案超时，请重试。')
}

export function saveCycleTimeScheme(token: string, record: CycleTimeSchemeIdentity, snapshot: string, signal?: AbortSignal) {
  const { id, savedAt } = record
  const body = `{"id":${JSON.stringify(id)},"overwrite":true,"expectedSavedAt":${JSON.stringify(savedAt)},"scheme":${snapshot}}`
  return requestJson<CycleTimeSchemeSummary>(route, { method: 'POST', signal, body }, token, requestTimeoutMs, '节拍方案保存超时，请重试以确认保存结果。')
}

export function batchEditCycleTimeSchemes(token: string, items: { id: string; expectedSavedAt: string }[], changes: CycleTimeSchemePatch, signal?: AbortSignal) {
  return requestJson<{ updated: number }>(`${route}/batch`, { method: 'PATCH', signal, body: JSON.stringify({ items, changes }) }, token,
    requestTimeoutMs, '批量编辑等待超时，请刷新记录以核对结果。')
}

export function deleteCycleTimeScheme(token: string, id: string, expectedSavedAt: string, signal?: AbortSignal) {
  const query = new URLSearchParams({ expectedSavedAt })
  return requestJson<void>(`${route}/${encodeURIComponent(id)}?${query}`, { method: 'DELETE', signal }, token,
    requestTimeoutMs, '删除等待超时，请刷新记录以核对结果。')
}
