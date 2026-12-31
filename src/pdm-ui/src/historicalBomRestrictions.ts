import type { BomItem } from './types'

export function hasHistoricalBaseline(items: readonly BomItem[], kind: string) {
  return items.some(item => item.kind === kind && !!item.sourceQuantityState?.history)
}

export function isUnpublishedHistoricalRecord(item: Pick<BomItem, 'sourceQuantityState' | 'isPublishedInBom'>) {
  return !!item.sourceQuantityState?.history && !item.isPublishedInBom
}

// 状态由服务端随来源记录返回，不能通过当前主档、名称或可编辑料号推断。
export function historicalRestriction(item: Pick<BomItem, 'isHistoricalRestricted' | 'historicalRestrictionLabel'>) {
  return item.historicalRestrictionLabel?.trim() || (item.isHistoricalRestricted ? '历史受限' : '')
}

export function historicalRestrictionMessage(item: BomItem) {
  const label = historicalRestriction(item)
  return label ? `历史基线（${label}），禁止采购和正式发布。` : ''
}
