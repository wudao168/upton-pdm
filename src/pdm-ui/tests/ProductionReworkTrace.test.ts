import { flushPromises, mount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import { supplyReworkTrace } from '../src/supplyReworkTrace'
import { readSupply, readSupplyDetail, type SupplyDetail, type SupplyBoard, type SupplyEntry, type SupplyEvent } from '../src/productionSupply'
import ProductionSupply from '../src/components/ProductionSupply.vue'

vi.mock('../src/productionSupply', async importOriginal => ({
  ...await importOriginal<typeof import('../src/productionSupply')>(), readSupply: vi.fn(), readSupplyDetail: vi.fn()
}))

const event = (kind: string, reworkId?: string, reinspection = false): SupplyEvent =>
  ({ kind, reworkId, reinspection, quantity: 1, date: '2026-12-31', operator: '张三' })
const entry = (reworkId: string, text: string, after?: string): SupplyEntry =>
  ({ requestId: text, kind: after ? 'ReworkPromise' : 'ReworkContact', actor: 'user', at: '2026-12-31T08:00:00Z', reworkId, after, text })
const data = {
  events: [event('QualityReceived'), { ...event('Rework', 'a'), reason: '首检退回' },
    event('ReworkDelivered', 'a'), event('ReworkReceived', 'a'),
    { ...event('Rework', 'b', true), previousReworkId: 'a', reason: '再次退回' },
    event('ReworkDelivered', 'b'), event('ReworkReceived', 'b'), event('Pass', 'b', true)],
  log: { nodes: [], category: '', entries: [entry('a', '首轮交期', '2027-01-01'), entry('a', '首次催办'),
    entry('b', '次轮交期', '2027-01-02'), entry('b', '第二次催办')] }
}

it('按来源关联同日两轮，重复退回既是上一轮的结果又是下一轮的原因', () => {
  const trace = supplyReworkTrace(data)
  const [second, first] = trace.groups
  expect(second.steps.map(e => e.kind)).toEqual(['ReworkDelivered', 'ReworkReceived', 'Pass'])
  expect(first.steps.at(-1)).toBe(second.returns[0])
  expect(trace.movement(first.steps[2])).toBe('第 1 轮 · 复检返工 → 第 2 轮')
  expect(trace.title(second.entries[1])).toBe('第 2 轮')
  expect(trace.movement(data.events[0])).toBe('质检收料')
  expect(data.events).toHaveLength(8)
})

it('未交完时共用承诺，改期保留每次记录且不将缺少标识的旧数据配给当前轮', () => {
  const trace = supplyReworkTrace({
    events: [event('Rework', 'a'), event('ReworkDelivered', 'a'), event('ReworkReceived', 'a'),
      { ...event('Rework', 'a', true), previousReworkId: 'a' }, event('ReworkCompleted', 'a'), event('Pass', undefined, true)],
    log: { ...data.log, entries: [entry('a','确认','2027-01-02'), entry('a','改期','2027-01-04'), entry('old','旧催办')] }
  })
  const [first, unknown] = trace.groups
  expect(first.returns).toHaveLength(2)
  expect(first.steps).toHaveLength(3)
  expect(first.entries).toHaveLength(2)
  expect(first.promise).toBe('2027-01-04')
  expect(first.contacts).toBe(0)
  expect(unknown.title).toBe('未明确轮次')
  expect(unknown.contacts).toBe(1)
  expect(unknown.steps[0].kind).toBe('Pass')
  expect(supplyReworkTrace().groups).toEqual([])
})

it('全宽只读详情分轮显示，切换页签与返回主表不重复取数', async () => {
  const row = { ...data, supplier: "模拟供应商", archives: [], lotId: 'lot1', quantity: 1, unit: '个', rework: { count: 2 }, returning: true, canEdit: true }
  vi.mocked(readSupply).mockResolvedValue({ counts: {}, rows: [row], projects: [], suppliers: [], owners: [], page: 1,
    total: 1, channels: [], templates: {}, pageSize: 30 } as unknown as SupplyBoard)
  vi.mocked(readSupplyDetail).mockResolvedValue({
    batch: row, today: '2026-12-31', drawingIssuedOn: '2026-12-30', permissions: [], files: [], visits: [],
    attachmentKinds: [], issueTypes: [], parties: [], impactStages: [],
  } as unknown as SupplyDetail)
  const wrapper = mount(ProductionSupply, {
    props: { active: true, token: 'test', username: 'user', canFollow: false, canAssign: false },
    global: { stubs: { ElDrawer: { template: '<div><slot /></div>' }, ElPagination: true, SearchField: true } }
  })
  await flushPromises()
  const click = (label: string) => wrapper.findAll('button').find(b => b.text() === label)!.trigger('click')
  await click('详情')
  await flushPromises()
  await click('返工记录')
  const [second, first] = wrapper.findAll('details')
  expect(second.text()).toContain('2027-01-02')
  expect(second.text()).toContain('第二次催办')
  expect(second.text()).toContain('复检合格')
  expect(second.text()).not.toContain('首次催办')
  expect(first.text()).toContain('2027-01-01')
  expect(first.text()).toContain('首次催办')
  expect(first.text()).not.toContain('第二次催办')
  expect(first.text()).toContain('复检返工 → 第 2 轮')
  expect(wrapper.findAll('button').some(b => ['返工催办','返工交期','重新交货'].includes(b.text()))).toBe(false)
  for (const tab of ['催办记录','交期留痕','分批交付','质检']) {
    await click(tab)
    expect(wrapper.text()).toContain('第 1 轮')
    expect(wrapper.text()).toContain('第 2 轮')
  }
  expect(readSupplyDetail).toHaveBeenCalledTimes(1)
  expect(readSupply).toHaveBeenCalledTimes(1)
  await click('返回主表')
  expect(wrapper.find('[aria-label="外协跟单工作台"]').exists()).toBe(false)
  expect(readSupply).toHaveBeenCalledTimes(1)
  await click('详情')
  await flushPromises()
  await click('返工记录')
  await wrapper.setProps({ token: '' })
  expect(wrapper.text()).not.toContain('第 1 轮')
  wrapper.unmount()
})
