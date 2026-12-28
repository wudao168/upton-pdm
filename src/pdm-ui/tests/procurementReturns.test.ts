import { flushPromises, mount } from '@vue/test-utils'
import { computed } from 'vue'
import ElementPlus from 'element-plus'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { permissionNavigationLocation } from '../src/authorizationNavigation'
import { projectCenterAccessKey, projectCenterSchema } from '../src/projectCenterAccess'
import { matchesProcurementMetric, previewPurchaseBalance, purchaseBalanceValue, summarizeProcurementTracking } from '../src/procurementMetrics'
import type { ProcurementReturnLine, ProjectProcurementTrackingItem } from '../src/types'
import ProcurementTracking from '../src/components/ProcurementTracking.vue'
import ProcurementReturnDialog from '../src/components/ProcurementReturnDialog.vue'
import { downloadProcurementWorkbook } from '../src/procurementWorkbook'

vi.mock('../src/procurementWorkbook', () => ({ downloadProcurementWorkbook: vi.fn() }))
const api = vi.hoisted(() => ({
  getProjectExportMetadata: vi.fn(async () => ({})),
  getProjectProcurementTracking: vi.fn(), saveProcurementReturn: vi.fn(),
  listBom: vi.fn(async () => []), listMaterialInventory: vi.fn(async () => ({ items: [], total: 0, lastSuccessfulRefreshAt: '2026-12-26' })),
}))
vi.mock('../src/api', () => api)
const line: ProcurementReturnLine = {
  organizationCode: '7', poLineId: '2', poNumber: 'PO-2', lineNumber: 1, purchaseQuantity: 1, receivedQuantity: 1,
  returnedQuantity: 1, confirmedReplacementQuantity: 0, status: 'Pending', canReview: true, evidenceKey: '资料版本',
  reviewId: null, note: '',
}
const row: ProjectProcurementTrackingItem = {
  projectCode: 'R700029', subprojectCode: 'R700029-23', materialCode: '01020071575', materialName: '照明灯',
  sequence: 1, quantity: 1, bomKind: '标准件', purchaseOrderNumbers: ['PO-2'], purchaseRequisitionNumbers: ['PR-1'],
  purchaseOrderStatus: '已核准', purchaseRequisitionStatus: '已核准', requestedQuantity: 1, approvedQuantity: 1, details: [],
  purchaseQuantity: 1, arrivedQuantity: 1, purchaseGap: null, returnReviewRequired: true, returnLines: [line],
}
const tail = { ...row, sequence: 2, purchaseOrderNumbers: [], purchaseQuantity: 0, arrivedQuantity: 0, returnLines: [], returnReviewRequired: false }
const unrequested = { ...tail, purchaseOrderStatus: '未采购', purchaseRequisitionStatus: '未请购' }
const props = { projectId: 'project-23', token: 'mock', username: 'test' }
const grants = [projectCenterSchema, 'project.tab.procurement.view', 'project.content.write', 'project.content.export', 'project.procurement.return.edit']
const options = (permissions = grants) => ({
  plugins: [ElementPlus], provide: { [projectCenterAccessKey as symbol]: computed(() => permissions) },
})
afterEach(() => { vi.clearAllMocks(); localStorage.clear() })

describe('备料退货核实', () => {
  const original = { ...line, status: 'Refund' as const, note: '退货退款 1', reviewId: '已登记' }
  const bought = { ...line, status: 'None' as const, returnedQuantity: 0, poLineId: '3', poNumber: 'PO-3' }
  const extra = { ...bought, poLineId: '4', poNumber: 'PO-4', receivedQuantity: 0 }
  const summary = { ...row, purchaseDemand: 2, purchaseExcess: 0, purchaseGap: 0, returnReviewRequired: false,
    returnLines: [original, bought, extra] }

  it('原单先后顺序不影响超购预览，退货待核实、旧版未给需求量时不推算', () => {
    const change = { ...original, status: 'Exchange' as const, materialCode: row.materialCode, confirmedReplacementQuantity: 1 }
    const preview = (data: ProjectProcurementTrackingItem, index = 0) => previewPurchaseBalance(data, index, change)
    expect(purchaseBalanceValue(preview(summary)!)).toBe('超购 1')
    expect(purchaseBalanceValue(preview({ ...summary, returnLines: [bought, original, extra] }, 1)!)).toBe('超购 1')
    expect(purchaseBalanceValue(preview({ ...summary, returnLines: [original, bought] })!)).toBe(0)
    expect(purchaseBalanceValue(preview({ ...summary, purchaseDemand: 4 })!)).toBe(1)
    expect(purchaseBalanceValue(preview({ ...summary, purchaseDemand: 2.999999999 })!)).toBe('超购 0.000000001')
    expect(preview({ ...summary, purchaseDemand: undefined })).toBeNull()
    expect(preview({ ...summary, returnReviewRequired: true })).toBeNull()
    expect(preview({ ...summary, returnLines: [original, line] })).toBeNull()
    expect(purchaseBalanceValue({ ...row, purchaseExcess: 1 })).toBe('待核实')
  })

  it('退款改换货即时显示超购，切换采购单不合并未保存编辑，超购时仍能保存', async () => {
    const wrapper = mount(ProcurementReturnDialog, { props: { ...props, row: summary, canEdit: true }, global: options() })
    try {
      await flushPromises()
      const fill = async (name: string, value: string) => {
        const field = document.querySelector<HTMLInputElement>(`.procurement-return [aria-label="${name}"]`)!
        field.value = value
        field.dispatchEvent(new Event(field.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }))
        await flushPromises()
      }
      const header = () => document.querySelector('.procurement-return header')!.textContent
      expect(header()).toContain('补购缺口 0')
      await fill('处理方式', 'Exchange')
      await fill('累计确认补发数', '1')
      expect(header()).toContain('保存后 超购 1')
      await fill('采购单行', '1')
      await fill('处理方式', 'NoReturn')
      expect(header()).not.toContain('超购')
      await fill('采购单行', '0')
      expect(header()).toContain('保存后 超购 1')
      const save = document.querySelector<HTMLButtonElement>('[form="procurement-return-form"]')!
      expect(save.disabled).toBe(false)
      save.click()
      await flushPromises()
      expect(api.saveProcurementReturn).toHaveBeenCalledTimes(1)
      expect(api.saveProcurementReturn).toHaveBeenCalledWith(props.projectId, expect.objectContaining({
        poLineId: original.poLineId, status: 'Exchange', returnedQuantity: 1, confirmedReplacementQuantity: 1,
      }), props.token)
    } finally { wrapper.unmount() }
  })

  it.each([false, true])('非标件购买行与制造行混合 %s，筛选非标件后列表、退货核实与导出只提示一次超购', async mixed => {
    const purchase = { ...summary, isPurchase: true, bomKind: 'NonStandard', purchaseExcess: 1, quantity: null,
      returnLines: [{ ...original, status: 'Exchange', confirmedReplacementQuantity: 1 }, bought, extra] }
    const manufacturing = { ...tail, isPurchase: false, bomKind: '非标件', materialCode: '制造件', sequence: 3 }
    const items = [purchase, { ...tail, isPurchase: true, bomKind: '非标件', purchaseOrderNumbers: ['PO-3'] },
      ...(mixed ? [manufacturing] : []), { ...unrequested, sequence: 4, materialCode: '标准件', purchaseGap: 1 }]
    api.getProjectProcurementTracking.mockResolvedValue({ items, canConfirmReturns: false })
    const wrapper = mount(ProcurementTracking, { props, global: options() })
    try {
      await flushPromises()
      await wrapper.get('select[aria-label="筛选物料分类"]').setValue('非标件')
      await flushPromises()
      expect(wrapper.get('.procurement-return-link').text()).toBe('超购 1')
      expect(wrapper.find('[title="制造件显示制造进度。"]').exists()).toBe(mixed)
      expect(wrapper.find('[title="非标件显示制造进度。"]').exists()).toBe(false)
      expect(wrapper.get('[data-metric="pending"]').text()).toContain('采购 0 项')
      await wrapper.findAll('button').find(item => item.text() === '导出 Excel')!.trigger('click')
      await flushPromises()
      const [, headers, records] = vi.mocked(downloadProcurementWorkbook).mock.calls[0]
      expect(records.map(record => record[headers.indexOf('补购缺口')])).toEqual(mixed ? ['超购 1', '—', '—'] : ['超购 1', '—'])
      await wrapper.get('.procurement-return-link').trigger('click')
      await flushPromises()
      expect(document.querySelector('.procurement-return header')?.textContent).toContain('超购 1')
      expect(document.querySelector('[form="procurement-return-form"]')).toBeNull()
    } finally { wrapper.unmount() }
  })

  it('退货待核实时，历史到货和同料号的续行不计齐套、待采购，其他项目不受影响', () => {
    const other = { ...unrequested, projectCode: 'R700030' }
    const result = summarizeProcurementTracking([row, unrequested, other], 0)
    expect(result).toMatchObject({ total: 3, complete: 0, pendingReview: 1, pendingPurchase: 1 })
    expect(matchesProcurementMetric(result.followUp.get(row), 'pending-review')).toBe(true)
    expect(matchesProcurementMetric(result.followUp.get(unrequested), 'pending-purchase')).toBe(false)
    expect(matchesProcurementMetric(result.followUp.get(other), 'pending-purchase')).toBe(true)
  })

  it.each([true, false])('退货仅影响原单，独立单按有效到货计算齐套，原单排首行 %s', originalFirst => {
    const original = { ...row, returnReviewRequired: originalFirst, isReturnLinePending: true, effectiveArrivedQuantity: 1 }
    const independent = { ...tail, purchaseOrderNumbers: ['PO-3'], purchaseQuantity: 1, arrivedQuantity: 1,
      returnReviewRequired: !originalFirst, isReturnLinePending: false }
    const items = originalFirst ? [original, independent] : [independent, original]
    const result = summarizeProcurementTracking(items, 0)
    expect(result).toMatchObject({ total: 2, complete: 1, pendingReview: 1, pendingPurchase: 0 })
    expect(matchesProcurementMetric(result.followUp.get(original), 'ready-incomplete')).toBe(true)
    expect(matchesProcurementMetric(result.followUp.get(independent), 'ready-complete')).toBe(true)
    expect(matchesProcurementMetric(result.followUp.get(items[0]), 'pending-review')).toBe(true)
    expect(summarizeProcurementTracking([original, { ...independent, effectiveArrivedQuantity: 0 }], 0).complete).toBe(0)
  })

  it('旧接口缺少行级标记时同料待核实仍按未齐套，空数量和入库续行不参与齐套', () => {
    const summary = { ...row, quantity: null }
    const arrived = { ...tail, purchaseQuantity: 1, arrivedQuantity: 1, purchaseOrderNumbers: ['PO-3'] }
    const movement = { ...arrived, isWarehouseMovementRow: true, isReturnLinePending: false }
    expect(summarizeProcurementTracking([summary, arrived, movement], 0))
      .toMatchObject({ total: 1, complete: 0, pendingReview: 1, pendingPurchase: 0 })
    expect(summarizeProcurementTracking([summary, { ...arrived, isReturnLinePending: false }, movement], 0))
      .toMatchObject({ total: 1, complete: 1, pendingReview: 1, pendingPurchase: 0 })
  })

  it('备料卡片与筛选导出保留独立已收齐采购行，料号仍提示待核实', async () => {
    const items = [
      { ...row, isReturnLinePending: true },
      { ...tail, purchaseOrderNumbers: ['PO-3'], purchaseQuantity: 1, arrivedQuantity: 1, isReturnLinePending: false },
    ]
    api.getProjectProcurementTracking.mockResolvedValue({ items, canConfirmReturns: true })
    const wrapper = mount(ProcurementTracking, { props, global: options() })
    try {
      await flushPromises()
      expect(wrapper.get('[data-metric="ready"] strong').text()).toBe('50%')
      expect(wrapper.get('[data-metric="pending"]').text()).toContain('采购 0 项')
      expect(wrapper.get('.procurement-return-link').text()).toBe('待核实')
      for (const [metric, po] of [['已齐套', 'PO-3'], ['未齐套', 'PO-2']] as const) {
        await wrapper.get(`[aria-label="筛选${metric} 1 项"]`).trigger('click')
        await wrapper.findAll('button').find(item => item.text() === '导出 Excel')!.trigger('click')
        await flushPromises()
        const [, headers, records] = vi.mocked(downloadProcurementWorkbook).mock.calls.at(-1)!
        expect(records.map(record => record[headers.indexOf('PO')])).toEqual([po])
      }
    } finally { wrapper.unmount() }
  })

  it('按首行缺口统计一次，使用有效到货，不用历史到货判定齐套，首行可以是空数量', () => {
    const refund = { ...row, returnReviewRequired: false, purchaseGap: 2, effectivePurchaseQuantity: 0, effectiveArrivedQuantity: 0 }
    expect(summarizeProcurementTracking([refund, unrequested], 0)).toMatchObject({ total: 2, complete: 0, pendingPurchase: 1 })
    expect(summarizeProcurementTracking([{ ...refund, purchaseGap: 0, effectivePurchaseQuantity: 1 }], 0))
      .toMatchObject({ total: 1, complete: 0, pendingPurchase: 0 })
    const head = { ...row, quantity: null }
    const result = summarizeProcurementTracking([head, unrequested], 0)
    expect(result).toMatchObject({ total: 1, pendingReview: 1, pendingPurchase: 0 })
    expect(matchesProcurementMetric(result.followUp.get(head), 'ready')).toBe(false)
  })

  it('待核实、数值和空白分别导出，撤权无写入入口，按项目授权和行权限交叉校验', async () => {
    expect(permissionNavigationLocation({ code: 'project.procurement.return.edit', module: '项目内容' }).path).toBe('项目中心 → 备料')
    const items = [row, unrequested, { ...tail, materialCode: 'A', purchaseGap: 1.000000001 }]
    api.getProjectProcurementTracking.mockResolvedValue({ items, canConfirmReturns: true })
    localStorage.setItem('upton-plm:procurement-columns:test',JSON.stringify({version:5,order:['materialCode','quantity'],visible:['materialCode','quantity']}))
    const wrapper = mount(ProcurementTracking, { props, global: options(grants.slice(0,-1)) })
    await flushPromises()
    await wrapper.get('.procurement-return-link').trigger('click')
    await flushPromises()
    expect(wrapper.getComponent(ProcurementReturnDialog).props('canEdit')).toBe(false)
    expect(document.querySelector('[aria-label="处理方式"]')).toBeNull()
    await wrapper.setProps({projectId:'another'})
    await flushPromises()
    expect(wrapper.findComponent(ProcurementReturnDialog).exists()).toBe(false)
    await wrapper.findAll('button').find(item=>item.text()==='导出 Excel')!.trigger('click')
    await flushPromises()
    const [, headers, records] = vi.mocked(downloadProcurementWorkbook).mock.calls[0]
    expect(headers).toEqual(['物料编码','数量','补购缺口'])
    expect(records.map(item=>item[2])).toEqual(['待核实','—',1.000000001])
    wrapper.unmount()
  })

  it('无来源只提示核对，有行但不可核实时不能登记', async () => {
    for (const returnLines of [[], [{ ...line, canReview: false }]]) {
      const wrapper = mount(ProcurementReturnDialog, { props: { ...props, row:{ ...row, returnLines }, canEdit:true }, global: options() })
      await flushPromises()
      expect(document.querySelector('.procurement-return')?.textContent).toContain('请核对原采购单行')
      expect(document.querySelector('[aria-label="处理方式"]')).toBeNull()
      wrapper.unmount()
    }
  })

  it('换货改退款时预览已保存值与本次补发数，切回时不丢原数，保存与预览一致', async () => {
    const exchange = { ...line, status: 'Exchange' as const, confirmedReplacementQuantity: 1, note: '换货单 1' }
    const wrapper = mount(ProcurementReturnDialog, {
      props: { ...props, canEdit: true, row: { ...row, returnReviewRequired: false, returnLines: [exchange] } }, global: options(),
    })
    try {
      await flushPromises()
      const field = (name: string) => document.querySelector<HTMLInputElement>(`.procurement-return [aria-label="${name}"]`)!
      const setMethod = async (value: string) => {
        const select = field('处理方式')
        select.value = value
        select.dispatchEvent(new Event('change', { bubbles: true }))
        await flushPromises()
      }
      const summary = document.querySelector('.procurement-return dl dd[aria-live="polite"]')!
      expect(summary.textContent).toBe('1')
      expect(field('核实依据').getAttribute('rows')).toBe('3')
      await setMethod('Refund')
      expect(summary.textContent).toBe('1 → 0')
      expect(summary.getAttribute('title')).toBe('已保存 1，本次确认补发 0')
      expect(field('累计确认补发数')).toBeNull()
      await setMethod('Exchange')
      expect(field('累计确认补发数').value).toBe('1')
      expect(summary.textContent).toBe('1')
      await setMethod('Refund')
      const note = field('核实依据')
      note.value = '供应商取消换货\n原单退款 1 件\n退款单 1'
      note.dispatchEvent(new Event('input', { bubbles: true }))
      await flushPromises()
      document.querySelector<HTMLButtonElement>('[form="procurement-return-form"]')!.click()
      await flushPromises()
      expect(api.saveProcurementReturn).toHaveBeenCalledWith(props.projectId, expect.objectContaining({
        status: 'Refund', returnedQuantity: 1, confirmedReplacementQuantity: 0, note: note.value,
      }), props.token)
      expect(exchange.confirmedReplacementQuantity).toBe(1)
    } finally { wrapper.unmount() }
  })

  it('没有冲回也能登记，换货校验上限和精度；切为退款清零补发数，并发失败不抹掉核实依据', async () => {
    const wrapper = mount(ProcurementReturnDialog, {
      props: { ...props, canEdit:true, row:{ ...row,returnLines:[{ ...line, status:'None',returnedQuantity:0,reviewId:'rev1' }] } }, global: options(),
    })
    await flushPromises()
    const field = (name:string) => document.querySelector<HTMLInputElement>(`.procurement-return [aria-label="${name}"]`)!
    const fill = async (name:string,value:string) => {
      const node = field(name)
      node.value=value
      node.dispatchEvent(new Event(node.tagName==='SELECT'?'change':'input',{bubbles:true}))
      await flushPromises()
    }
    const submit = document.querySelector<HTMLButtonElement>('[form="procurement-return-form"]')!
    await fill('处理方式','Exchange')
    await fill('累计退货数','1')
    await fill('核实依据','单号 100')
    await fill('累计确认补发数','2')
    expect(submit.disabled).toBe(true)
    await fill('累计确认补发数','0.0000000001')
    expect(submit.disabled).toBe(true)
    await fill('累计确认补发数','0.000000001')
    expect(submit.disabled).toBe(false)
    await fill('累计退货数','2')
    expect(submit.disabled).toBe(true)
    expect(document.body.textContent).toContain('累计退货数不能超过原采购量 1')
    await fill('累计退货数','1')
    await fill('处理方式','Refund')
    await fill('核实依据','  ')
    expect(submit.disabled).toBe(true)
    await fill('核实依据','退款 1')
    api.saveProcurementReturn.mockRejectedValueOnce(new Error('原采购信息已变化，请刷新。'))
    submit.click()
    await flushPromises()
    expect(field('核实依据').value).toBe('退款 1')
    expect(document.body.textContent).toContain('原采购信息已变化，请刷新。')
    expect(api.saveProcurementReturn).toHaveBeenCalledWith(props.projectId,expect.objectContaining({
      status:'Refund',returnedQuantity:1,confirmedReplacementQuantity:0,evidenceKey:'资料版本',reviewId:'rev1',
    }),props.token)
    await fill('处理方式','NoReturn')
    submit.click()
    await flushPromises()
    expect(api.saveProcurementReturn).toHaveBeenLastCalledWith(props.projectId,expect.objectContaining({
      status:'NoReturn',returnedQuantity:0,confirmedReplacementQuantity:0,
    }),props.token)
    expect(wrapper.emitted('saved')).toHaveLength(1)
    wrapper.unmount()
  })
})
