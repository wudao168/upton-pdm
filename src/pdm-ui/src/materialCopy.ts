import type { BomItem, ProductionDrawingItem } from './types'

type Identity = Pick<BomItem, 'id' | 'summaryItemIds' | 'releaseTrackingId' | 'source' | 'copiedFromBomItemId'>

export const isMaterialCopy = (item: Identity) => Boolean(item.copiedFromBomItemId || item.source === 'MaterialCopy')
export const copyKey = (item: Identity) => `copy:${item.releaseTrackingId || item.id || item.summaryItemIds?.[0]}`
export const copyDescription = (item: BomItem) =>
  `${isMaterialCopy(item) ? '复制件' : '原件'} · 材质 ${item.material || '—'} · 表面处理 ${item.surfaceTreatment || '—'} · 热处理 ${item.heatTreatment || '—'}`

// 同图的物料可能同名同型号，且副本审批前还没有料号。按模型识别需要补充工艺标识的行。
export function sharedDrawingLabel(items: BomItem[]) {
  const shared = new Set(items.filter(isMaterialCopy).map(item => item.sourceDocumentId).filter(Boolean))
  return (item: BomItem) => isMaterialCopy(item) || shared.has(item.sourceDocumentId) ? copyDescription(item) : ''
}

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

// 与服务端 MaterialService.SameManufacturingProcess 使用同一组字段和无处理别名。
export function normalizeProcessValue(field?: string | null) {
  const value = field?.trim().toUpperCase() || ''
  return ['无', '-', '—', '－', '未处理', '不处理'].includes(value) ? '' : value
}

export function manufacturingProcessKey(item: Pick<BomItem, 'material' | 'surfaceTreatment' | 'heatTreatment'>) {
  return JSON.stringify([item.material, item.surfaceTreatment, item.heatTreatment].map(normalizeProcessValue))
}

export const originalProcessHint = '材质、表面处理和热处理与原件相同，请直接修改原件数量。'
export const existingProcessHint = '已有相同工艺的复制件，请直接修改该复制件数量。'

// 仅相同模型、配置和工艺的重复复制件冲突。同版不同工艺可一起增补，升版范围另行核对。
export function duplicateCopyProcess(items: BomItem[]) {
  const first = new Map<string, BomItem>()
  for (const item of items) {
    if (!item.sourceDocumentId) continue
    const key = JSON.stringify([item.sourceDocumentId, item.sourceConfiguration, manufacturingProcessKey(item)])
    const other = first.get(key)
    if (!other) first.set(key, item)
    else if ((isMaterialCopy(item) || isMaterialCopy(other)) && !sameBomInstance(item, other))
      return isMaterialCopy(item) && isMaterialCopy(other) ? existingProcessHint : originalProcessHint
  }
  return ''
}
