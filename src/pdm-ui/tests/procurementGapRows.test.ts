import { describe, expect, it } from 'vitest'
import { matchesProcurementMetric, summarizeProcurementTracking } from '../src/procurementMetrics'
import type { ProjectProcurementTrackingItem } from '../src/types'

const base: ProjectProcurementTrackingItem = {
  projectCode: 'R700029', subprojectCode: 'R700029-23', materialCode: '01020071575',
  materialName: '照明灯', bomKind: '标准件', sequence: 1, quantity: 1, purchaseQuantity: 1,
  requestedQuantity: 1, approvedQuantity: 1,
  arrivedQuantity: 1, purchaseRequisitionNumbers: ['PR1'], purchaseOrderNumbers: ['PO1'],
  purchaseRequisitionStatus: '已核准', purchaseOrderStatus: '已核准', details: [],
}
const refund = { ...base, quantity: null, effectivePurchaseQuantity: 0, effectiveArrivedQuantity: 0 }
const received = { ...base, sequence: 2, purchaseOrderNumbers: ['PO2'] }
const open = { ...base, sequence: 3, purchaseOrderNumbers: [], purchaseQuantity: 0, arrivedQuantity: 0, purchaseOrderStatus: '未采购' }

describe('按物料统计补购缺口，按需求行筛选', () => {
  it.each([true, false])('原单退款，已收齐的补购单排首行 %s', receivedFirst => {
    const orders = receivedFirst ? [received, refund] : [refund, received]
    const summary = { ...orders[0], purchaseGap: 1 }
    const items = [summary, orders[1], open]
    const stats = summarizeProcurementTracking(items, 0)
    expect(stats).toMatchObject({ total: 2, complete: 1, pendingPurchase: 1, pendingReview: 0 })
    expect(items.filter(row => matchesProcurementMetric(stats.followUp.get(row), 'pending-purchase'))).toEqual([open])
    expect(stats.followUp.get(open)?.purchaseSummary).toBe(summary)
    expect(stats.followUp.get(summary)?.purchaseSummary).toBeUndefined()
    expect(stats.followUp.get(open)?.readiness).toBe('ready-incomplete')
  })

  it('一项缺口分两行，排除冲回、已取消、制造和其他子项目，汇总只展示一次', () => {
    const head = { ...refund, purchaseGap: 2 }
    const second = { ...open, sequence: 4, purchaseRequisitionNumbers: [] }
    const another = { ...received, subprojectCode: 'R700029-24', purchaseGap: 0 }
    const items = [{ ...open, isWarehouseMovementRow: true }, { ...open, isDemandCanceled: true },
      { ...open, bomKind: '非标件' }, open, head, second, another]
    const stats = summarizeProcurementTracking(items, 0)
    expect(stats.pendingPurchase).toBe(1)
    expect(items.filter(row => stats.followUp.get(row)?.pending === 'pending-purchase')).toEqual([open, second])
    expect(items.map(row => stats.followUp.get(row)?.purchaseSummary?.purchaseGap).filter(n => n != null)).toEqual([2, 0])
  })

  it('待核实不触发补购，尚无采购单时仍能点击缺口', () => {
    const pending = { ...refund, returnReviewRequired: true }
    const stats = summarizeProcurementTracking([pending, open], 0)
    expect(stats).toMatchObject({ pendingReview: 1, pendingPurchase: 0 })
    expect(stats.followUp.get(pending)?.purchaseSummary).toBe(pending)
    const single = { ...open, purchaseGap: 1 }
    const one = summarizeProcurementTracking([single], 0)
    expect(one.followUp.get(single)?.purchaseSummary).toBe(single)
    expect(one.pendingPurchase).toBe(1)
  })
})
