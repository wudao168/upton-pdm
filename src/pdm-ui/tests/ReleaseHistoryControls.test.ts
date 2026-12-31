import { defineComponent, h, nextTick, ref } from 'vue'
import { mount } from '@vue/test-utils'
import { expect, it } from 'vitest'
import ReleaseCenter from '../src/components/ReleaseCenter.vue'
import type { BomItem, ReleasePackageSummary, ReleaseScope } from '../src/types'

const normal: BomItem = { id: 'ok', kind: 'Standard', sequence: 1, drawingNumber: 'OK', name: '普通件',
  specification: 'M5', brand: '国优', quantity: 1, unit: '个', revision: 'W1', complete: true }
const restricted: BomItem = { ...normal, id: 'old', sequence: 2, drawingNumber: 'L001', name: '停用件',
  source: 'U9History', isHistoricalRestricted: true, historicalRestrictionLabel: '已归档',
  summaryItemIds: ['old', 'old-second'], sourceQuantityState: { history: {
    code: 'L001', total: 2, mother: 'M', version: 'A1', importedAt: '2026-12-30',
  } } }
const warning = 'L001 历史基线（已归档），禁止采购和正式发布。'
function approval(selected: string[], scope: ReleaseScope = 'StandardFormal'): ReleasePackageSummary {
  const items = [normal, restricted]
  return { id: 'rp', number: 'RP-CHECK', state: '审批中', scope, workflowVersion: 1, selectedBomItemIds: selected,
    createsManufacturingBaseline: false, locksDocuments: false,
    standardBomSnapshot: scope === 'LegacyCombined' ? [normal] : scope.startsWith('Standard') ? items : [],
    nonStandardBomSnapshot: scope.startsWith('NonStandard') ? items.map(item => ({ ...item, kind: 'NonStandard' })) : [],
    electricalBomSnapshot: scope === 'LegacyCombined' || scope.startsWith('Electrical')
      ? items.filter(item => scope !== 'LegacyCombined' || item.id !== 'ok').map(item => ({ ...item, kind: 'Electrical' })) : [],
    steps: [{ id: 'task', stage: '主设计审核', assignee: 'reviewer', status: 'current', detail: '待处理' }] }
}

function review(releasePackage: ReleasePackageSummary, emergency = false, assigned = false) {
  const complete = ref(false)
  // Keep the actual ReleaseCenter decisions and action buttons. Drive only the child reader's public state.
  const progress = defineComponent({ setup(_, { expose }) { expose({ complete }); return () => h('span') } })
  const wrapper = mount(ReleaseCenter, {
    props: { releasePackage, username: emergency ? 'other' : 'reviewer', pending: false, progress: 0, error: '',
      canManage: true, canDecide: !emergency && !assigned, canEmergencyDecide: emergency,
      assignedApprovalTaskId: assigned ? 'task' : undefined },
    global: { stubs: { teleport: true, ReleaseReviewProgress: progress,
      RawDrawerPanel: { template: '<section><slot name="header" :setActionTarget="() => {}"/><slot/></section>' } } },
  })
  const button = (label: string) => wrapper.findAll('button').find(node => node.text() === label)!
  return { wrapper, button, complete }
}

const modes = [
  { title: '普通审批', emergency: false, approve: '通过', reject: '退回', input: '审批意见', event: 'decide' },
  { title: '紧急代批', emergency: true, approve: '紧急代批当前节点', reject: '紧急代退回', input: '紧急代批原因', event: 'emergencyDecide' },
]

it.each(modes)('$title 选中汇总行非首成员后，读完仍禁止批准，保留退回通道', async mode => {
  const { wrapper, button, complete } = review(approval(['ok', 'old-second']), mode.emergency)
  try {
    await wrapper.get('[aria-label="' + mode.input + '"]').setValue('  请移除停用件  ')
    complete.value = true
    await nextTick()
    expect(wrapper.text()).toContain(warning)
    expect(button(mode.approve).attributes('disabled')).toBeDefined()
    await button(mode.approve).trigger('click')
    expect(wrapper.emitted(mode.event)).toBeUndefined()
    await button(mode.reject).trigger('click')
    expect(wrapper.emitted(mode.event)).toEqual([['task', 'Rejected', '请移除停用件']])
  } finally { wrapper.unmount() }
})

it.each(modes)('$title 只选普通件时不受其他历史行干扰，读完且满足意见要求后方可批准', async mode => {
  const { wrapper, button, complete } = review(approval(['ok'], 'StandardSupplement'), mode.emergency)
  try {
    expect(wrapper.text()).not.toContain(warning)
    const comment = wrapper.get('[aria-label="' + mode.input + '"]')
    await comment.setValue('核对完成')
    expect(button(mode.approve).attributes('disabled')).toBeDefined()
    complete.value = true
    await nextTick()
    expect(button(mode.approve).attributes('disabled')).toBeUndefined()
    if (mode.emergency) {
      await comment.setValue('  ')
      expect(button(mode.approve).attributes('disabled')).toBeDefined()
      await comment.setValue('  核对完成  ')
    }
    await wrapper.setProps({ pending: true })
    expect(button(mode.approve).attributes('disabled')).toBeDefined()
    await wrapper.setProps({ pending: false })
    await button(mode.approve).trigger('click')
    expect(wrapper.emitted(mode.event)).toEqual([['task', 'Approved', '核对完成']])
  } finally { wrapper.unmount() }
})

it.each(['StandardFormal', 'StandardLongLead', 'ElectricalFormal', 'ElectricalLongLead', 'NonStandardWithDrawing', 'NonStandardLongLead', 'LegacyCombined'] as const)(
  '%s 已有历史基线时，旧审批单只选普通件也不能通过，仍可退回', async scope => {
    const { wrapper, button, complete } = review(approval(['ok'], scope), false, scope === 'LegacyCombined')
    try {
      complete.value = true
      await nextTick()
      expect(wrapper.text()).toContain('已有历史基线')
      expect(button('通过').attributes('disabled')).toBeDefined()
      await wrapper.get('[aria-label="审批意见"]').setValue('请改用增补')
      await button('退回').trigger('click')
      expect(wrapper.emitted('decide')).toEqual([['task', 'Rejected', '请改用增补']])
    } finally { wrapper.unmount() }
  })

it.each(['StandardSupplement', 'NonStandardSupplement', 'ElectricalSupplement'] as const)(
  '%s 未限定成员视为整包，受限行阻止批准，明确缩小到普通件后恢复', async scope => {
    const { wrapper, button, complete } = review(approval([], scope))
    try {
      complete.value = true
      await nextTick()
      expect(wrapper.text()).toContain(warning)
      expect(button('通过').attributes('disabled')).toBeDefined()
      await wrapper.setProps({ releasePackage: approval(['ok'], scope) })
      expect(wrapper.text()).not.toContain(warning)
      expect(button('通过').attributes('disabled')).toBeUndefined()
    } finally { wrapper.unmount() }
  })

it.each(['草稿', '已退回'] as const)('%s 按本次所选范围拦截历史成员，未选受限件时可送审', async state => {
  const draft = (ids: string[]) => ({ ...approval(ids, 'StandardSupplement'), state, steps: [] })
  const { wrapper, button } = review(draft(['old-second', 'ok']))
  const label = state === '草稿' ? '提交审批' : '重新提交审批'
  try {
    expect(button(label).attributes('disabled')).toBeDefined()
    await button(label).trigger('click')
    expect(wrapper.emitted('submit')).toBeUndefined()
    await wrapper.setProps({ releasePackage: draft(['ok']) })
    expect(button(label).attributes('disabled')).toBeUndefined()
    await button(label).trigger('click')
    expect(wrapper.emitted('submit')).toEqual([['rp']])
  } finally { wrapper.unmount() }
})
