import type { BomItem, ProductionDrawingItem } from './types'

type Identity = Pick<BomItem, 'id' | 'summaryItemIds' | 'releaseTrackingId' | 'source' | 'copiedFromBomItemId'>

export const isMaterialCopy = (item: Identity) => Boolean(item.copiedFromBomItemId || item.source === 'MaterialCopy')
export const copyKey = (item: Identity) => `copy:${item.releaseTrackingId || item.id || item.summaryItemIds?.[0]}`
export const copyDescription = (item: BomItem) =>
  `新物料 · 材质 ${item.material || '—'} · 表面处理 ${item.surfaceTreatment || '—'} · 热处理 ${item.heatTreatment || '—'}`

export function sameBomInstance(left: Identity, right: Identity) {
  if (isMaterialCopy(left) !== isMaterialCopy(right)) return false
  if (left.releaseTrackingId && left.releaseTrackingId === right.releaseTrackingId) return true
  const ids = [right.id, ...right.summaryItemIds ?? []]
  return [left.id, ...left.summaryItemIds ?? []].some(id => id && ids.includes(id))
}

// 同一份设计图可产生多份生产图。副本只允许通过发布包中实际下发的物料身份匹配。
export function productionDrawingForRow(drawing: ProductionDrawingItem, row: BomItem) {
  if (drawing.materialCopyBomItemId)
    return isMaterialCopy(row) && [row.id, ...row.summaryItemIds ?? []].includes(drawing.materialCopyBomItemId)
  const items = drawing.bomItems ?? []
  const ids = drawing.bomQuantities?.flatMap(q => q.sourceBomItemIds) ?? []
  if (items.some(item => sameBomInstance(item, row))) return true
  if ([row.id, ...row.summaryItemIds ?? []].some(id => id && ids.includes(id))) return true
  return !isMaterialCopy(row) && !items.some(isMaterialCopy)
}

export function sharedCopyDrawing(items: BomItem[], drawingIds: (item: BomItem) => string[],
  upgradingTogether?: (item: BomItem, other: BomItem) => boolean) {
  const first = new Map<string, BomItem>()
  for (const item of items) {
    for (const id of drawingIds(item)) {
      const other = first.get(id)
      if (!other) first.set(id, item)
      else if ((isMaterialCopy(item) || isMaterialCopy(other)) && !sameBomInstance(item, other)
        && !upgradingTogether?.(item, other)) return true
    }
  }
  return false
}
