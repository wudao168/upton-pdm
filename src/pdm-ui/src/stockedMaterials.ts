import type { MaterialAttachment, PdmMaterial, StandardLibraryCategory } from './types'
import type { MaterialStockPlan } from './materialStockPlans'

export interface StockedMaterialSnapshot {
  materialId: string
  plan: (MaterialStockPlan & { unitCode?: string | null }) | null
  stockQuantity: number | null
  inventorySyncedAt: string | null
  isLowStock: boolean
  lastError: string | null
  isFormal?: boolean
  state?: 'Draft' | 'Formal'
  hasPendingRequisition?: boolean | null
  purchaseQuantity?: number | null
  arrivedQuantity?: number | null
  procurementSyncedAt?: string | null
  requisitionDate?: string | null
  expectedArrivalDate?: string | null
}
export interface StockCycleSettings {
  minDays: number; maxDays: number; targetMonths: number; usageMonths: number; historyMonths: number; idleDays: number
}
export interface StockCycleSummary {
  settings: StockCycleSettings; today: string; from: string | null; through: string | null
  notice: string | null; counts: Record<string, number>; insufficientReason?: string | null
}
export interface StockPurchaseDay { date: string; quantity: number; orders: number; excludedQuantity: number }
export interface StockPurchaseCycle {
  rating: 'veryFrequent' | 'frequent' | 'normal' | 'long' | 'veryLong' | 'insufficient'
  idle: boolean; daysSince: number | null; lastInterval: number | null; averageDays: number | null
  annualCount: number | null; sampleCount: number; sampleMonths: number; monthlyEstimate: number | null
  suggestedQuantity: number | null; differentUnitLines: number; history: StockPurchaseDay[]; insufficientReason?: string | null
}
export interface StockedMaterialRow {
  cycle?: StockPurchaseCycle | null
  material: PdmMaterial
  categories: StandardLibraryCategory[]
  snapshot: StockedMaterialSnapshot
  coverImage: MaterialAttachment | null
  managementOnly?: boolean
}
export interface StockedMaterialScope { companyId: string; enterpriseCode: string; organizationCode: string }
export interface StockedMaterialPage {
  cycles?: StockCycleSummary | null
  items: StockedMaterialRow[]; total: number; lowStockCount: number; page: number; pageSize: number
  scope: StockedMaterialScope; lastSuccessAt: string | null; lastError: string | null
  canSynchronize: boolean; canManageSettings: boolean
  formalCount?: number; draftCount?: number; managementOnlyCount?: number
}
export interface StockedMaterialSettings {
  cycle?: StockCycleSettings
  syncIntervalMinutes: number; notifyLowStock: boolean; useStandardAssistant: boolean; recipients: string[]
}
export interface StockedMaterialSettingsView {
  settings: StockedMaterialSettings; rowVersion: number; scope: StockedMaterialScope
  users: Array<{ username: string; displayName: string; isDefault: boolean }>
  effectiveRecipients: string[]; lastSuccessAt: string | null; lastError: string | null
}
export const stockTime = (value: string | null | undefined) => value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '—'
export const stockSyncLabel = (row: StockedMaterialRow) => row.snapshot.lastError ? '同步异常' : !row.snapshot.plan ? '待回读' : !row.snapshot.plan.isEffective ? 'U9C已失效' : '已同步'
export const formalStockedMaterial = (row: StockedMaterialRow) => row.snapshot.isFormal ?? (!!row.snapshot.plan?.isEffective && row.snapshot.plan.safetyStockQuantity > 0)
