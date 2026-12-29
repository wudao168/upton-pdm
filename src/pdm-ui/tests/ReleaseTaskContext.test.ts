import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import ReleaseCenter from '../src/components/ReleaseCenter.vue'
import type { ApprovalTransferCandidate, ReleasePackageSummary } from '../src/types'

const approval = (task: string): ReleasePackageSummary => ({
  id: 'same-release', number: 'RP-CONTEXT', state: '审批中', scope: 'StandardFormal',
  workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
  standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
  steps: [{ id: task, stage: '主设计审核', assignee: 'reviewer', status: 'current', detail: '待处理' }],
})

function review(emergency = false) {
  const wrapper = mount(ReleaseCenter, {
    props: { releasePackage: approval('first'), username: emergency ? 'other' : 'reviewer', pending: false,
      progress: 0, error: '', canManage: true, canDecide: !emergency, canEmergencyDecide: emergency },
    global: { stubs: { teleport: true, RawDrawerPanel: { template: '<section><slot name="header" :setActionTarget="() => {}"/><slot/></section>' } } },
  })
  const button = (label: string) => wrapper.findAll('button').find(node => node.text() === label)!
  return { wrapper, button }
}

describe('BOM 审批办理上下文', () => {
  afterEach(() => vi.restoreAllMocks())

  it('同一发布包进入下一节点时关闭转交、清空审批意见，迟到的候选不能进入新节点', async () => {
    let deliver!: (users: ApprovalTransferCandidate[]) => void
    vi.spyOn(api, 'listApprovalTransferCandidates')
      .mockImplementationOnce(() => new Promise(resolve => { deliver = resolve }))
      .mockResolvedValueOnce([{ username: 'next', displayName: '新节点候选' }])
    const { wrapper, button } = review()
    try {
      await wrapper.get('[aria-label="审批意见"]').setValue('原节点退回意见')
      await button('转交').trigger('click')
      await wrapper.setProps({ releasePackage: approval('second') })
      expect(wrapper.find('.pdm-approval-transfer-list').exists()).toBe(false)
      expect(wrapper.get<HTMLTextAreaElement>('[aria-label="审批意见"]').element.value).toBe('')
      await button('转交').trigger('click')
      await flushPromises()
      deliver([{ username: 'old', displayName: '旧节点候选' }])
      await flushPromises()
      expect(wrapper.get('.pdm-approval-transfer-list').text()).toBe('新节点候选')
      await wrapper.get('[role="option"]').trigger('click')
      await button('确认转交').trigger('click')
      expect(wrapper.emitted('transfer')).toEqual([['second', 'next', '']])
    } finally { wrapper.unmount() }
  })

  it('取消、关闭和撤权后不能提交上次选择，重新读取失败显示中文', async () => {
    vi.spyOn(api, 'listApprovalTransferCandidates')
      .mockResolvedValueOnce([{ username: 'next', displayName: '候选人员' }])
      .mockRejectedValueOnce(new Error('Failed to fetch'))
      .mockResolvedValue([{ username: 'next', displayName: '候选人员' }])
    const { wrapper, button } = review()
    try {
      await button('转交').trigger('click')
      await flushPromises()
      await wrapper.get('[role="option"]').trigger('click')
      await button('取消').trigger('click')
      await button('转交').trigger('click')
      await flushPromises()
      expect(wrapper.get('.pdm-approval-transfer-list').text()).not.toContain('Failed to fetch')
      expect(wrapper.get('.pdm-approval-transfer-list').text()).toMatch(/[\u4e00-\u9fff]/)
      expect(button('确认转交').attributes('disabled')).toBeDefined()
      await wrapper.get('[aria-label="关闭转交审批"]').trigger('click')
      await button('转交').trigger('click')
      await flushPromises()
      await wrapper.get('[role="option"]').trigger('click')
      await wrapper.setProps({ canDecide: false })
      expect(wrapper.find('.pdm-approval-transfer-list').exists()).toBe(false)
      expect(wrapper.emitted('transfer')).toBeUndefined()
    } finally { wrapper.unmount() }
  })

  it('紧急代批原因不能沿用到下一审批，未读完不能批准，代退回只提交当前原因', async () => {
    const { wrapper, button } = review(true)
    try {
      const reason = () => wrapper.get<HTMLTextAreaElement>('[aria-label="紧急代批原因"]')
      await reason().setValue('第一节点的原因')
      await wrapper.setProps({ releasePackage: approval('second') })
      expect(reason().element.value).toBe('')
      expect(button('紧急代退回').attributes('disabled')).toBeDefined()
      await reason().setValue('核对新节点')
      expect(button('紧急代批当前节点').attributes('disabled')).toBeDefined()
      await button('紧急代退回').trigger('click')
      expect(wrapper.emitted('emergencyDecide')).toEqual([['second', 'Rejected', '核对新节点']])
    } finally { wrapper.unmount() }
  })
})

it('切换发布包后，历史批注的保存响应不能污染新包或清空新输入', async () => {
  let finish!: (value: Awaited<ReturnType<typeof api.addReleaseItemComment>>) => void
  vi.spyOn(api, 'listReleaseItemComments').mockResolvedValue([])
  vi.spyOn(api, 'addReleaseItemComment').mockImplementation(() => new Promise(resolve => { finish = resolve }))
  const { wrapper } = review()
  try {
    await wrapper.setProps({ token: 'first' })
    await flushPromises()
    const state = (wrapper.vm.$ as any).setupState
    const row = { item: { id: 'item', drawingNumber: 'M1', name: '传感器' }, materialKey: 'KEY' }
    state.openItemComment(row)
    state.itemCommentText = '旧包批注'
    const pending = state.saveItemComment()
    await wrapper.setProps({ releasePackage: { ...approval('next'), id: 'other' } })
    await flushPromises()
    state.openItemComment(row)
    state.itemCommentText = '新包草稿'
    finish({ id: 'old', materialKey: 'KEY' } as Awaited<ReturnType<typeof api.addReleaseItemComment>>)
    await pending
    expect(state.releaseItemComments).toEqual([])
    expect(state.itemCommentText).toBe('新包草稿')
  } finally { wrapper.unmount(); vi.restoreAllMocks() }
})

it('会话续期后丢弃旧会话迟到的物料批注列表', async () => {
  let deliver!: (value: Awaited<ReturnType<typeof api.listReleaseItemComments>>) => void
  vi.spyOn(api, 'listReleaseItemComments').mockImplementationOnce(() => new Promise(resolve => { deliver = resolve }))
    .mockResolvedValueOnce([])
  const { wrapper } = review()
  try {
    await wrapper.setProps({ token: 'old' })
    await wrapper.setProps({ token: 'new' })
    await flushPromises()
    deliver([{ id: 'old' }] as Awaited<ReturnType<typeof api.listReleaseItemComments>>)
    await flushPromises()
    expect(((wrapper.vm.$ as any).setupState).releaseItemComments).toEqual([])
  } finally { wrapper.unmount(); vi.restoreAllMocks() }
})
