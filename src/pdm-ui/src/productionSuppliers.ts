import { requestJson } from './api'
import type { SupplyOnTimeRate, SupplyTraceTarget } from './productionSupply'

export interface SupplierPerson { username: string; displayName: string }
export interface SupplierOwnerChange {
  previousOwner?: string | null; owner?: string | null; previousCollaborators: string[]; collaborators: string[]
  actorName: string; changedAt: string
}
export interface ProductionSupplierCategory { id: string; name: string; isActive: boolean }
export interface ProductionSupplier {
  id: string
  code: string
  name: string
  fullName: string
  categoryIds: string[]
  isActive: boolean
  address: string
  phone: string
  contact: string
  contactPhone: string
  remarks: string
  owner?: string | null
  ownerName?: string | null
  collaborators?: SupplierPerson[]
  ownerChanges?: SupplierOwnerChange[]
  updatedAt: string
}
export interface ProductionSupplierCatalog {
  companyId: string
  categories: ProductionSupplierCategory[]
  suppliers: ProductionSupplier[]
  rowVersion: number
}
export type ProductionSupplierChoice = Pick<ProductionSupplier, 'id' | 'code' | 'name' | 'categoryIds' | 'isActive'>
export interface ProductionSupplierChoices { companyId: string; categories: ProductionSupplierCategory[]; suppliers: ProductionSupplierChoice[] }
export type SaveProductionSupplier = Omit<ProductionSupplier, 'id' | 'updatedAt'> & { expectedRowVersion: number; collaboratorAccounts?: string[] }

export type SupplierRecordsView = 'delivery' | 'quality'
export interface SupplierQualityResult { ordinaryPass: number; conceded: number; rework: number; returned: number; scrap: number }
export interface SupplierRecord extends SupplyTraceTarget {
  project: string; projectName: string; package: string; drawing: string; revision: string; name: string
  supplier: string; unit: string; stage: string; quantity: number
  delivery?: { firstDelivered: number; firstReceived: number; originalPromise?: string; latestPromise?: string
    fullReceipt?: string; pending: boolean; overdue: boolean; canOpenFollowUp: boolean }
  quality?: { first: SupplierQualityResult; reinspection: SupplierQualityResult; unknown: SupplierQualityResult
    rounds: number; lastInspection?: string }
}
export interface SupplierRecordsPage {
  canRead: boolean; page: number; pageSize: number; total: number; rows: SupplierRecord[]
  pending: number; overdue: number; originalOnTime?: SupplyOnTimeRate; latestOnTime?: SupplyOnTimeRate
  firstPass: { unit: string; pass: number; inspected: number }[]
}
export function readSupplierRecords(token: string, supplierId: string, view: SupplierRecordsView, search: string, page: number, signal: AbortSignal) {
  const params = new URLSearchParams({ view, search, page: String(page) })
  if (supplierId) params.set('supplierId', supplierId)
  return requestJson<SupplierRecordsPage>('/api/production-suppliers/records?' + params, { signal }, token)
}
