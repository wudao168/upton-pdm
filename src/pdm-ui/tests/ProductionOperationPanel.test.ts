import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ProductionOperationPanel from '../src/components/ProductionOperationPanel.vue'
import * as api from '../src/api'
import { lotStage, type ProductionReleaseRecord, type ProductionScanAction } from '../src/productionTracking'
const record = (): ProductionReleaseRecord => ({ rowVersion: 1, state: { releasePackageId: 'release', projectId: 'project', companyId: 'company', projectCode: 'P1', projectName: '项目', packageNumber: 'RP1', scope: 'NonStandardWithDrawing', publishedAt: '', receivedAt: '2026-10-20T00:00:00Z',
  lines: [{ id: 'line', materialKey: 'M', drawingNumber: 'MODEL', name: '支架', revision: 'W1', requiredQuantity: 4, unit: '001', priority: 'Normal' }],
  lots: ['one', 'two'].map(id => ({ id, lineId: 'line', route: 'Self', quantity: 2, paused: false, frozen: false, schedule: [] })), movements: [] } })
const action = (lotId = 'one', workstationId = 'station'): ProductionScanAction => ({ lotId, kind: 'ProductionReceived', label: '生产签收', remainingQuantity: 2, bindingId: 'binding', post: 'Reception', workstationId, workstationName: workstationId, resourceGroup: '' })
const create = (value = record()) => mount(ProductionOperationPanel, { props: { token: 'token', username: 'operator', record: value, lineId: 'line' } })
beforeEach(() => { sessionStorage.clear(); vi.spyOn(api, 'readProductionTrackingRelease').mockResolvedValue(record()) })
afterEach(() => vi.restoreAllMocks())
it.each([6, 7, 8, '8', 'NonStandardSupplement', 'NonStandardWithDrawing', 'NonStandardLongLead'])('非标包 %s 按原批次区分外协返工各阶段', scope => {
  const { state } = record()
  state.scope = scope
  const lot = state.lots[0]!
  lot.route = 'External'
  lot.quantity = 1
  function move(kind: string, sourceKind?: string) {
    state.movements.push({ lotId: lot.id, id: kind, requestId: kind, actor: 'operator', occurredAt: '', kind, quantity: 1, sourceKind })
  }
  move('ExternalDelivered'); move('QualityReceived'); move('Rework')
  expect(lotStage(state, lot)).toBe('返工待交货')
  move('ReworkDelivered')
  expect(lotStage(state, lot)).toBe('返工待收货')
  move('ReworkReceived')
  expect(lotStage(state, lot)).toBe('待复检')
  move('Pass', 'ReworkReceived')
  expect(lotStage(state, lot)).toBe('质检完成／合格待领')
})
it.each([true, false])('同一工位的初检和返工复检按数量来源分开提交，复检=%s', async reinspection => {
  const value = record()
  value.state.lots[0]!.route = 'External'
  vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [
    { ...action(), kind: 'Pass', post: 'Inspection', label: '检验合格' },
    { ...action(), kind: 'Pass', post: 'Inspection', label: '复检合格', remainingQuantity: 1, sourceKind: 'ReworkReceived' },
  ], hint: '' })
  const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(value)
  const wrapper = mount(ProductionOperationPanel, { props: { token: 'token', username: 'operator', record: value,
    lineId: 'line', preferredLotId: 'one', allowedKinds: ['Pass', 'Rework', 'Scrap'], reinspection } })
  await flushPromises()
  expect(wrapper.get('form select').text()).toBe(reinspection ? '复检合格' : '检验合格')
  await wrapper.get('form').trigger('submit')
  await flushPromises()
  expect(save.mock.calls[0]![1].quantity).toBe(reinspection ? 1 : 2)
  expect(save.mock.calls[0]![1].sourceKind).toBe(reinspection ? 'ReworkReceived' : undefined)
  wrapper.unmount()
})
it('复检再次不合格须填写本轮原因并提交重收来源，不占用初检待办', async () => {
  const value = record()
  value.state.lots[0]!.route = 'External'
  vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [
    { ...action(), kind: 'Rework', post: 'Inspection', label: '检验返工' },
    { ...action(), kind: 'Pass', post: 'Inspection', label: '复检合格', remainingQuantity: 1, sourceKind: 'ReworkReceived' },
    { ...action(), kind: 'Rework', post: 'Inspection', label: '复检返工', remainingQuantity: 1, sourceKind: 'ReworkReceived' },
  ], hint: '' })
  const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(value)
  const wrapper = mount(ProductionOperationPanel, { props: { token: 'token', username: 'operator', record: value,
    lineId: 'line', preferredLotId: 'one', allowedKinds: ['Pass', 'Rework', 'Scrap'], reinspection: true } })
  await flushPromises()
  const steps = wrapper.get('form select')
  const choices = steps.findAll('option')
  expect(choices.map(option => option.text())).toEqual(['复检合格', '复检返工'])
  await steps.setValue(choices[1]!.element.value)
  await wrapper.get('form').trigger('submit')
  expect(save).not.toHaveBeenCalled()
  expect(wrapper.text()).toContain('返工或报废必须填写原因')
  await wrapper.get('form input[required]:not([type=number])').setValue('第二轮退回原因')
  await wrapper.get('form').trigger('submit')
  await flushPromises()
  expect(save).toHaveBeenCalledOnce()
  expect(save.mock.calls[0]![1]).toMatchObject({ lotId: 'one', kind: 'Rework', sourceKind: 'ReworkReceived',
    quantity: 1, note: '第二轮退回原因' })
  wrapper.unmount()
})
it('共用收检仅办理指定批次，另一批的待核实发料不能从检验入口重试', async () => {
  const value = record()
  const key = 'pdm-production-pending-operator-release'
  const pending = { kind: 'Issue', lotId: 'two', requestId: 'old', workstationId: 'station', quantity: 1 }
  sessionStorage.setItem(key, JSON.stringify(pending))
  vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [
    { ...action(), kind: 'Pass', post: 'Inspection', label: '检验合格' },
    { ...action(), kind: 'Issue', post: 'Issue', label: '领用' },
    { ...action('two'), kind: 'Pass', post: 'Inspection', label: '其他批次' },
  ], hint: '', canCancelUnassignedDemand: true, canPrintLabels: true })
  const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(value)
  const props = { token: 'token', username: 'operator', record: value, lineId: 'line', preferredLotId: 'one', allowedKinds: ['Pass', 'Rework', 'Scrap'] }
  const blocked = mount(ProductionOperationPanel, { props })
  await flushPromises()
  expect(blocked.text()).toContain('另有待确认操作')
  expect(blocked.find('form').exists()).toBe(false)
  expect(sessionStorage.getItem(key)).toBe(JSON.stringify(pending))
  blocked.unmount()
  sessionStorage.removeItem(key)
  const wrapper = mount(ProductionOperationPanel, { props })
  await flushPromises()
  expect(wrapper.get('form select').text()).toBe('检验合格')
  expect(wrapper.find('.production-operation__controls').exists()).toBe(false)
  await wrapper.get('form').trigger('submit')
  await flushPromises()
  expect(save).toHaveBeenCalledOnce()
  expect(save).toHaveBeenCalledWith('release', expect.objectContaining({ kind: 'Pass', lotId: 'one', quantity: 2 }), 'token')
  wrapper.unmount()
})

describe('按岗位扫码办理', () => {
  it('旧批次保留原数量，同时提示已发布增补需求并允许查看', async () => {
    const value = record(); value.state.lots = [{ ...value.state.lots[0], quantity: 10 }]
    const related = { releasePackageId: 'supplement', lineId: 'new-line', relatedToLineId: 'line', packageNumber: '增补包-002', drawingNumber: 'MODEL', name: '支架', revision: 'W1', status: '待接收', requiredQuantity: 2, unassignedQuantity: 2, unit: '001', isSupplement: true }
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action()], hint: '', relatedDemands: [related] })
    const wrapper = create(value); await flushPromises()
    const notice = wrapper.get('[aria-label="同版本已发布需求"]')
    expect(notice.text()).toContain('增补需求 2 个；待分配 2；待接收')
    expect(wrapper.props('record').state.lots[0].quantity).toBe(10)
    await notice.get('button').trigger('click')
    expect(wrapper.emitted('selectDemand')?.[0]).toEqual([related])
    wrapper.unmount()
  })
  it('无批次时也可取消未分配需求，响应丢失后沿用同一编号重试', async () => {
    const value = record(); value.state.lots = []
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [], hint: '尚未分配', canCancelUnassignedDemand: true })
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const save = vi.spyOn(api, 'cancelUnassignedProductionDemand').mockRejectedValueOnce(new Error('保存结果未确认，请重试。')).mockResolvedValue(value)
    const wrapper = create(value); await flushPromises()
    await wrapper.get('input[type=number]').setValue(1.5)
    await wrapper.get('input:not([type=number])').setValue('取消未投产需求')
    await wrapper.findAll('button').find(item => item.text() === '确认取消未分配需求')!.trigger('click')
    expect(wrapper.text()).toContain('取消数量必须填写整数')
    expect(window.confirm).not.toHaveBeenCalled()
    expect(save).not.toHaveBeenCalled()
    await wrapper.get('input[type=number]').setValue(2)
    await wrapper.findAll('button').find(item => item.text() === '确认取消未分配需求')!.trigger('click'); await flushPromises()
    expect(wrapper.text()).toContain('待核实上次需求取消：2')
    await wrapper.findAll('button').find(item => item.text() === '重试取消未分配需求')!.trigger('click'); await flushPromises()
    expect(save.mock.calls[1][1]).toEqual(save.mock.calls[0][1])
    expect(window.confirm).toHaveBeenCalledOnce()
    expect(sessionStorage.getItem('pdm-production-pending-operator-release-demand')).toBeNull()
    wrapper.unmount()
  })
  it('按环节部分取消需求，要求原因和确认且不冒充工位', async () => {
    const control = { ...action('one'), kind: 'Cancelled' as const, label: '取消业务需求', sourceKind: 'Pass', sourceName: '合格待领用', remainingQuantity: 2, post: 'Control', workstationId: '', workstationName: '流程管理', bindingId: '' }
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [control], hint: '' })
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(record())
    const wrapper = create(); await flushPromises()
    const button = wrapper.findAll('button').find(item => item.text() === '确认处理')!
    await wrapper.get('[aria-label="处理操作及发生环节"]').setValue('Cancelled:Pass')
    await button.trigger('click'); expect(save).not.toHaveBeenCalled(); expect(wrapper.text()).toContain('请填写处理原因及实物去向')
    await wrapper.get('[aria-label="处理原因及实物去向"]').setValue('项目取消，合格件留库')
    await wrapper.get('[aria-label="本次处理数量"]').setValue(1)
    await button.trigger('click'); await flushPromises()
    expect(window.confirm).toHaveBeenCalledOnce()
    expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining('会减少业务需求'))
    expect(save).toHaveBeenCalledWith('release', expect.objectContaining({ kind: 'Cancelled', sourceKind: 'Pass', lotId: 'one', quantity: 1, note: '项目取消，合格件留库' }), 'token')
    expect(save.mock.calls[0]![1].workstationId).toBeUndefined()
    wrapper.unmount()
  })
  it.each(['Pause', 'Resume', 'TaskCancelled', 'StageScrap'] as const)('外协支持%s，拦截超量并传递发生环节', async kind => {
    const value = record(); value.state.lots = [{ ...value.state.lots[0], route: 'External' }]
    const control = { ...action('one'), kind, label: kind, sourceKind: 'ExternalDelivered', sourceName: '待质检收料', post: 'Control', workstationId: '' }
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [control], hint: '' })
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(value)
    const wrapper = create(value); await flushPromises()
    await wrapper.get('[aria-label="处理操作及发生环节"]').setValue(`${kind}:ExternalDelivered`)
    await wrapper.get('[aria-label="处理原因及实物去向"]').setValue('数量核对，实物已隔离')
    await wrapper.get('[aria-label="本次处理数量"]').setValue(3)
    await wrapper.get('.production-operation__controls button').trigger('click')
    expect(save).not.toHaveBeenCalled(); expect(wrapper.text()).toContain('不能超过该环节可处理数量')
    await wrapper.get('[aria-label="本次处理数量"]').setValue(1)
    await wrapper.get('.production-operation__controls button').trigger('click'); await flushPromises()
    expect(save).toHaveBeenCalledWith('release', expect.objectContaining({ kind, quantity: 1, sourceKind: 'ExternalDelivered' }), 'token')
    if (kind === 'TaskCancelled' || kind === 'StageScrap') expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining('原业务需求保留'))
    wrapper.unmount()
  })
  it('只显示服务端允许的步骤，多批次不默认选择第一批', async () => {
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action('one'), action('two')], hint: '核对数量后确认' })
    const save = vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(record())
    const wrapper = create(); await flushPromises()
    expect(wrapper.find('form').exists()).toBe(false)
    expect(wrapper.get('select').element).toHaveProperty('value', '')
    await wrapper.get('select').setValue('two'); await flushPromises()
    expect(wrapper.findAll('form select')[0].findAll('option').map(option => option.text())).toEqual(['生产签收'])
    expect(wrapper.get('input[type=number]').element).toHaveProperty('value', '2')
    await wrapper.get('form').trigger('submit'); await flushPromises()
    expect(save).toHaveBeenCalledWith('release', expect.objectContaining({ lotId: 'two', kind: 'ProductionReceived', workstationId: 'station', quantity: 2 }), 'token')
    wrapper.unmount()
  })
  it('多个工位时必须明确选择工位，超量不发送请求', async () => {
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action('one', 'A'), action('one', 'B')], hint: '' })
    const save = vi.spyOn(api, 'recordProductionMovement')
    const value = record(); value.state.lots = [value.state.lots[0]]
    const wrapper = create(value); await flushPromises()
    expect(wrapper.findAll('form select')[1].element).toHaveProperty('value', '')
    await wrapper.findAll('form select')[1].setValue('A'); await wrapper.get('input[type=number]').setValue(3)
    await wrapper.get('form').trigger('submit'); await flushPromises()
    expect(save).not.toHaveBeenCalled(); expect(wrapper.text()).toContain('不超过可办理数量')
    wrapper.unmount()
  })
  it('保存后刷新记录仍保留本次批次，不跳到下一可办理批次', async () => {
    const actions = vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action('one'), action('two')], hint: '' })
    const updated = record(); updated.rowVersion = 2
    updated.state.movements = [{ id: 'received', requestId: 'request', lotId: 'one', kind: 'ProductionReceived', quantity: 2, actor: 'operator', occurredAt: '2026-10-20T01:00:00Z' }]
    vi.spyOn(api, 'recordProductionMovement').mockResolvedValue(updated)
    const wrapper = create(); await flushPromises(); await wrapper.get('select').setValue('one')
    actions.mockResolvedValue({ actions: [action('two')], hint: '' })
    await wrapper.get('form').trigger('submit'); await flushPromises()
    await wrapper.setProps({ record: updated }); await flushPromises()
    expect(wrapper.get('select').element).toHaveProperty('value', 'one')
    expect(wrapper.text()).toContain('生产签收已确认')
    expect(wrapper.text()).toContain('当前环节：生产已签收／待排产')
    expect(wrapper.find('form').exists()).toBe(false)
    wrapper.unmount()
  })
  it('响应丢失后锁定输入并沿用相同操作编号重试，保存成功后清除重试状态', async () => {
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action()], hint: '' })
    const save = vi.spyOn(api, 'recordProductionMovement').mockRejectedValueOnce(new Error('保存结果未确认，请重试。')).mockResolvedValueOnce(record())
    const wrapper = create(); await flushPromises(); await wrapper.get('form').trigger('submit'); await flushPromises()
    expect(wrapper.get('fieldset').attributes()).toHaveProperty('disabled')
    expect(wrapper.text()).toContain('待核实上次操作：MODEL · 支架')
    await wrapper.get('form').trigger('submit'); await flushPromises()
    expect(save.mock.calls[1][1]).toEqual(save.mock.calls[0][1])
    expect(sessionStorage.getItem('pdm-production-pending-operator-release')).toBeNull()
    wrapper.unmount()
  })
  it('明确拒绝保存时允许刷新后重新选择，不把过期步骤锁死为重试', async () => {
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [action()], hint: '' })
    vi.spyOn(api, 'recordProductionMovement').mockRejectedValue(new api.PdmApiError('可办理数量已变化，请重新确认。', 409))
    const wrapper = create(); await flushPromises(); await wrapper.get('form').trigger('submit'); await flushPromises()
    expect(wrapper.get('fieldset').attributes('disabled')).toBeUndefined()
    expect(wrapper.text()).toContain('可办理数量已变化')
    expect(sessionStorage.getItem('pdm-production-pending-operator-release')).toBeNull()
    wrapper.unmount()
  })
  it('未绑定时没有步骤表单，历史记录完整显示服务器记录的工位与前后状态', async () => {
    vi.spyOn(api, 'readProductionActions').mockResolvedValue({ actions: [], hint: '当前账号未配置岗位和工位' })
    const value = record(); value.state.lots = [value.state.lots[0]]
    value.state.movements = Array.from({ length: 12 }, (_, index) => ({ id: `move-${index}`, requestId: `request-${index}`, lotId: 'one', kind: 'Start', quantity: 1, actor: 'machine', actorName: '机加员', occurredAt: '2026-10-20T01:00:00Z', workstationName: 'CNC01', post: 'Machining', resourceGroup: 'CNC组', fromStage: '待开工', toStage: '机加中' }))
    const wrapper = create(value); await flushPromises()
    expect(wrapper.find('form').exists()).toBe(false)
    expect(wrapper.text()).toContain('当前账号未配置岗位和工位')
    expect(wrapper.findAll('.production-operation__history li')).toHaveLength(12)
    expect(wrapper.text()).toContain('CNC01'); expect(wrapper.text()).toContain('待开工 → 机加中')
    wrapper.unmount()
  })
})
