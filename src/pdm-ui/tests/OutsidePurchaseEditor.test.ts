import { listMaterialPage } from '../src/api'
import { mount, flushPromises } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import OutsidePurchaseEditor from '../src/components/OutsidePurchaseEditor.vue'
import OutsidePurchaseDetails from '../src/components/OutsidePurchaseDetails.vue'
import type { BomItem, OutsideKind, OutsidePurchase, ReleasePackageSummary } from '../src/types'

vi.mock('../src/api', () => ({ saveOutsidePurchase: vi.fn(), listBom: vi.fn(), listMaterialPage: vi.fn() }))

const standard: BomItem = { id: 'part', drawingNumber: 'A003', name: '轴承', kind: 'Standard', quantity: 2, revision: 'V1', complete: true, sequence: 1, unit: '001' }
const purchase: OutsidePurchase = {
  createdBy: 'operator', reasonCode: 'loss', detail: '更换备件', costDepartment: '售后',
  items: [{ materialId: 'M1', materialCode: 'A002', materialName: '气缸', kind: 'Standard', quantity: 1, unit: '001' }],
}
const release = { number: 'PW-200', scope: 'PlannedOutsidePurchase', plannedOutsidePurchase: purchase,
  nonStandardBomSnapshot: [], selectedBomItemIds: ['F1', 'F2'] } as unknown as ReleasePackageSummary
const props = { token: 'test', projectId: 'P1', pending: false, release, allowMaster: true,
  kinds: ['Standard'] as OutsideKind[], initialBom: { Standard: [standard], NonStandard: [], Electrical: [] } }
const global = { directives: { quantity: () => {} } }

it('购买信息和记录同列，操作与物料清单分开，取消新建返回历史', async () => {
  const wrapper = mount(OutsidePurchaseEditor, { props: { ...props, release: null, canCancel: true }, global,
    slots: { history: '<button type="button">PW-200</button>' } })
  try {
    await flushPromises()
    expect(wrapper.get('.release-workspace__side').text()).toContain('PW-200')
    expect(wrapper.find('.release-workspace__info [aria-label="购买原因"]').exists()).toBe(true)
    expect(wrapper.get('.release-workspace__main .outside-results').text()).toContain('A003')
    expect(wrapper.find('.release-workspace__main .outside-list').exists()).toBe(true)
    await wrapper.get('.release-workspace__actions .pdm-secondary-action').trigger('click')
    expect(wrapper.emitted('cancel')).toHaveLength(1)
  } finally { wrapper.unmount() }
})

it('主档引用权限撤销时隐藏主档入口并阻止保存，移除主档项后仍能用项目 BOM', async () => {
  const wrapper = mount(OutsidePurchaseEditor, { props, global })
  try {
    await flushPromises()
    await wrapper.setProps({ allowMaster: false })
    expect(wrapper.find('option[value="master"]').exists()).toBe(false)
    expect(wrapper.get('[role="status"]').text()).toContain('主档引用权限')
    const disabled = () => wrapper.get('.outside-actions .pdm-primary-action').attributes('disabled')
    expect(disabled()).toBeDefined()
    await wrapper.get('.outside-list .pdm-danger-action').trigger('click')
    await wrapper.get('.outside-results .pdm-primary-action').trigger('click')
    expect(disabled()).toBeUndefined()
    expect(purchase.items[0]!.materialId).toBe('M1')
  } finally { wrapper.unmount() }
})

it('共用发布页不重复购买原因和说明，权限不足告警和移动端摘要保留', async () => {
  const wrapper = mount(OutsidePurchaseDetails, { props: { release, embedded: true } })
  try {
    expect(wrapper.text()).toContain('购买清单 · 1 项')
    expect(wrapper.text()).not.toContain('更换备件')
    expect(wrapper.get('[role="alert"]').text()).toContain('仅显示有权查看')
    await wrapper.setProps({ embedded: false })
    expect(wrapper.text()).toContain('更换备件')
    expect(wrapper.text()).toContain('售后')
    expect(wrapper.text()).toContain('丢失补购')
  } finally { wrapper.unmount() }
})

it('历史受限项在 BOM、主档原编码和已存计划外草稿均不可购买，普通物料可继续添加', async () => {
  const virtual = { ...standard, id: 'blocked', drawingNumber: 'A004', isHistoricalRestricted: true, historicalRestrictionLabel: '虚拟件',
    sourceQuantityState: { history: { code: 'A002', mother: 'M', total: 2, version: 'A1', importedAt: '2026-12-30' } } }
  const wrapper = mount(OutsidePurchaseEditor, { props: { ...props, initialBom: { ...props.initialBom, Standard: [virtual, standard] } }, global })
  try {
    await flushPromises()
    expect(wrapper.get('[role="status"]').text()).toContain('虚拟件')
    expect(wrapper.get('.outside-actions .pdm-primary-action').attributes('disabled')).toBeDefined()
    const choices = wrapper.findAll('.outside-results button')
    expect(choices[0]!.attributes('disabled')).toBeDefined()
    expect(choices[0]!.text()).toBe('禁止采购')
    await wrapper.get('.outside-list .pdm-danger-action').trigger('click')
    await choices[1]!.trigger('click')
    expect(wrapper.get('.outside-actions .pdm-primary-action').attributes('disabled')).toBeUndefined()
    vi.mocked(listMaterialPage).mockResolvedValueOnce({ items: [{ id: 'M1', kind: 'Standard', materialCode: 'A002',
      name: '气缸', unitCode: '001', approvalStatus: 'Approved' } as import('../src/types').PdmMaterial], total: 1, page: 1, pageSize: 20 })
    await wrapper.get('[aria-label="物料来源"]').setValue('master')
    await flushPromises()
    expect(wrapper.get('.outside-results button').attributes('disabled')).toBeDefined()
    expect(wrapper.get('.outside-results button').attributes('title')).toContain('禁止采购和正式发布')
    expect(wrapper.get('.outside-list').text()).not.toContain('A002')
  } finally { wrapper.unmount() }
})
