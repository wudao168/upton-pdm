import type { ReleaseScope } from './types'

export function mapReleaseScope(value?: string | number): ReleaseScope {
  if (value === 12) return 'PlannedOutsidePurchase'
  if (typeof value === 'string') return value as ReleaseScope
  return ['LegacyCombined', 'StandardLongLead', 'StandardFormal', 'StandardSupplement', 'ElectricalFormal', 'ElectricalSupplement', 'NonStandardWithDrawing', 'NonStandardLongLead', 'NonStandardSupplement', 'ElectricalLongLead', 'Nameplate'][value ?? 0] as ReleaseScope
}

// 制造跟踪直接读取发布包枚举。兼容数字、旧快照中的数字字符串和名称。
export function productionScope(value: string | number) {
  return mapReleaseScope(typeof value === 'string' && /^\d+$/.test(value) ? Number(value) : value)
}

export function isNonStandardProduction(value: string | number) {
  const scope = productionScope(value)
  return scope === 'NonStandardWithDrawing' || scope === 'NonStandardLongLead' || scope === 'NonStandardSupplement'
}
