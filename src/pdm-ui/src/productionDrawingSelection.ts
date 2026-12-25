import type { ProductionDrawingItem } from './types'
import { isMaterialCopy } from './materialCopy'
import type { ProductionLine, ProductionReleaseState } from './productionTracking'

export const productionDrawingKey = (item: ProductionDrawingItem) =>
  `${item.releasePackageId}:${item.documentId}:${item.versionId}:${item.deliveryId ?? item.documentId}`

export function drawingsForProductionLine(items: ProductionDrawingItem[], state: ProductionReleaseState, line: ProductionLine) {
  const packageId = state.formalReleasePackageId || state.releasePackageId
  return items.filter(item => item.projectId === state.projectId && item.releasePackageId === packageId && (
    item.bomQuantities?.some(quantity => quantity.materialKey === line.materialKey)
    || item.bomItems?.some(bom => bom.id && line.sourceBomItemIds?.includes(bom.id))
    || !line.sourceBomItemIds?.length && !item.materialCopyBomItemId && !item.bomItems?.some(isMaterialCopy) && item.documentId === line.sourceDocumentId
      && (!line.sourceVersionId || item.versionId === line.sourceVersionId)))
}
