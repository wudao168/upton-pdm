import { describe, expect, it } from 'vitest'
import type { BomSetPreviewRow } from '../src/bomSetConfigurations'
import { bomQuantityText, bomReleaseProgress, indexBomQuantities, sumBomQuantities } from '../src/bomQuantities'

describe('BOM 分类数量', () => {
  const base: BomSetPreviewRow = {
    materialKey: 'A|001', materialCode: 'A', name: '定位销', unit: '001', sourceBomItemIds: ['a', 'b'],
    batchQuantity: 0, targetQuantity: 60, publishedQuantity: 58, inReviewQuantity: 2, creditedQuantity: 58, quantity: 0,
  }
  it('按实际需求判定发布进度，未取得数据、无需求和仅在审时不标记为已全部发布', () => {
    expect(bomReleaseProgress()).toBeUndefined()
    expect(bomReleaseProgress(base)).toBeUndefined()
    expect(bomReleaseProgress({ targetQuantity: 0, publishedQuantity: 0, quantity: 0 })).toBeUndefined()
    expect(bomReleaseProgress({ targetQuantity: 20, publishedQuantity: 8, quantity: 12 })).toBe('pending')
    expect(bomReleaseProgress({ targetQuantity: 20, publishedQuantity: 8, inReviewQuantity: 12, quantity: 0 })).toBeUndefined()
    expect(bomReleaseProgress({ targetQuantity: 20, publishedQuantity: 20, quantity: 0 })).toBe('complete')
    expect(bomReleaseProgress({ targetQuantity: 20, publishedQuantity: 21, quantity: 0 })).toBe('complete')
    expect(bomReleaseProgress({ ...base, publishedQuantity: 60, quantity: 1 })).toBe('pending')
  })

  it('相同料号同单位只计一次，不同单位独立，配置按来源实例去重', () => {
    const rows = [base, { ...base, materialKey: 'A|010', unit: '010', sourceBomItemIds: ['c'],
      targetQuantity: 2, publishedQuantity: 0, inReviewQuantity: undefined, quantity: 2 }]
    const lookup = indexBomQuantities(rows)
    expect(lookup({ summaryItemIds: ['a', 'b'] })).toBe(base)
    expect(lookup({ _quantityMembers: [{ mainBomItemId: 'a' }, { mainBomItemId: 'b' }] })).toBe(base)
    expect(lookup({ id: 'c' })).toBe(rows[1])
    expect(lookup({ id: 'inactive' })).toBeUndefined()
    expect(bomQuantityText(sumBomQuantities(rows))).toBe('需求数量 62 · 已发布数量 58 · 审批中数量 2 · 待发布数量 2')
  })
  it('未取号的同名实例分别占用，超发不冲减其他物料的待发量，小数合计不产生浮点尾数', () => {
    const lookup = indexBomQuantities([
      { ...base, materialCode: '', materialKey: 'a', sourceBomItemIds: ['a'],
        targetQuantity: 0.1, publishedQuantity: 0.3, inReviewQuantity: 0 },
      { ...base, materialCode: '', materialKey: 'b', sourceBomItemIds: ['b'],
        targetQuantity: 0.2, publishedQuantity: 0, inReviewQuantity: 0.1, quantity: 0.1 },
    ])
    expect(lookup({ id: 'a' })?.inReviewQuantity).toBe(0)
    expect(lookup({ id: 'b' })?.inReviewQuantity).toBe(0.1)
    expect(lookup({ _sourceItemIds: ['a', 'b'] })).toEqual({
      targetQuantity: 0.3, publishedQuantity: 0.3, inReviewQuantity: 0.1, quantity: 0.1,
    })
  })
})
