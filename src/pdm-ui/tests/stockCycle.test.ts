import { describe, expect, it } from 'vitest'
import { adjustmentError, cycleAdvice, makeAdjustment, recommendations, trend } from '../src/stockCycle'
import type { StockedMaterialRow } from '../src/stockedMaterials'

function fixture() {
  return makeAdjustment({
    material: { materialCode: 'M1', unitCode: '001' },
    snapshot: { plan: { isEffective: true, safetyStockQuantity: 15, reorderQuantity: 30, unitCode: '001', syncedAt: '2026-12-15T01:00:00Z' } },
    cycle: { rating: 'frequent', monthlyEstimate: 30, suggestedQuantity: 90, differentUnitLines: 0, idle: false,
      history: [{ date: '2026-12-01', quantity: 30 }, { date: '2026-11-02', quantity: 10 }] },
  } as StockedMaterialRow)
}

describe('常备件采购周期', () => {
  it('按日期差显示间隔，最后一条不补零', () => {
    const a = fixture()
    const history = trend(a.row.cycle!)
    expect(history.map(r => r.gap)).toEqual([29, null])
    expect(history[0].percent).toBe(100)
    expect(cycleAdvice(a.row)).toBe('建议增加再订货量')
  })
  it('没有交期或缓冲不改安全库存，优先采用实际用量，满足起订和整包', () => {
    const a = fixture()
    expect(recommendations(a, 3)).toEqual({ reorder: 90, safety: null })
    a.actual = 20
    a.pack = 20
    a.minimum = 61
    a.lead = 12
    expect(recommendations(a, 3)).toEqual({ reorder: 80, safety: null })
    a.buffer = 5
    expect(recommendations(a, 3)).toEqual({ reorder: 80, safety: 12 })
    a.actual = 0
    expect(recommendations(a, 3)).toBeNull()
  })
  it('不为单位混用、数据不足和无效包装量自动计算', () => {
    const a = fixture()
    a.pack = 1.5
    expect(recommendations(a, 3)).toBeNull()
    a.pack = 10
    a.row.cycle!.differentUnitLines = 1
    expect(recommendations(a, 3)).toBeNull()
    a.row.cycle!.differentUnitLines = 0
    a.row.cycle!.rating = 'insufficient'
    expect(recommendations(a, 3)).toBeNull()
  })
  it('拒绝未变更、零库存、计件小数、回读异常的规划', () => {
    const a = fixture()
    expect(adjustmentError(a)).toBe('未调整')
    a.reorder = 21.5
    expect(adjustmentError(a)).toContain('正整数')
    a.reorder = 90
    a.safety = 0
    expect(adjustmentError(a)).toContain('正整数')
    a.safety = 17
    expect(adjustmentError(a)).toBe('')
    a.row.snapshot.lastError = '请重试'
    expect(adjustmentError(a)).toContain('回读')
  })
})
