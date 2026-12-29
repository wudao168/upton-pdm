import { releaseQuantity } from './frozenBomChanges'
import type { BomSetPreviewRow } from './bomSetConfigurations'
import type { BomItem } from './types'

/** 待发布数量由服务端按物料分别扣减，不能用分类合计相减。旧冻结记录省略零占用。 */
export interface BomQuantities {
  targetQuantity: number
  publishedQuantity: number
  inReviewQuantity?: number
  quantity: number
}

export const bomQuantityColumns = [
  { key: 'targetQuantity', label: '需求数量' },
  { key: 'publishedQuantity', label: '已发布数量' },
  { key: 'inReviewQuantity', label: '审批中数量' },
  { key: 'quantity', label: '待发布数量' },
] as const

export function sumBomQuantities(rows: readonly BomQuantities[]): Required<BomQuantities> {
  const totals = { targetQuantity: 0, publishedQuantity: 0, inReviewQuantity: 0, quantity: 0 }
  for (const row of rows) {
    for (const { key } of bomQuantityColumns) totals[key] += row[key] ?? 0
  }
  for (const { key } of bomQuantityColumns) totals[key] = releaseQuantity(totals[key])
  return totals
}

export function bomQuantityText(row: BomQuantities) {
  return bomQuantityColumns.map(({ key, label }) => label + ' ' + (row[key] ?? 0)).join(' · ')
}

export function hasReviewQuantity(row: BomQuantities) {
  return (row.inReviewQuantity ?? 0) > 0
}

// 进度使用服务端按料号和单位计算的数量，审批占满剩余需求时仍不能判为已发布。
export function bomReleaseProgress(row?: BomQuantities): 'pending' | 'complete' | undefined {
  if (!row || row.targetQuantity <= 0) return
  if (row.quantity > 0) return 'pending'
  if (row.quantity === 0 && !hasReviewQuantity(row) && row.publishedQuantity >= row.targetQuantity) return 'complete'
}

type BomQuantitySource = Pick<BomItem, 'id' | 'summaryItemIds'> & {
  _sourceItemIds?: string[]
  _quantityMembers?: { mainBomItemId: string }[]
}

/** 料号和单位由服务端归并。汇总行、结构实例和配套行只按实际来源关联，未取号物料不按名称推断。 */
export function indexBomQuantities(rows: readonly BomSetPreviewRow[]) {
  const byId = new Map<string, BomSetPreviewRow>()
  for (const row of rows) for (const id of row.sourceBomItemIds) byId.set(id, row)
  return (source: BomQuantitySource): BomQuantities | undefined => {
    const sources = source._quantityMembers?.length ? source._quantityMembers.map(item => item.mainBomItemId)
      : source.summaryItemIds?.length ? source.summaryItemIds : source._sourceItemIds
    if (!sources?.length) return source.id ? byId.get(source.id) : undefined
    const matches = new Set<BomSetPreviewRow>()
    for (const id of sources) {
      const row = byId.get(id)
      if (row) matches.add(row)
    }
    return matches.size > 1 ? sumBomQuantities([...matches]) : matches.values().next().value
  }
}
