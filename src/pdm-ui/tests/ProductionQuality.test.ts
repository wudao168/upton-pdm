import { flushPromises, mount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import ProductionQuality from '../src/components/ProductionQuality.vue'
import { readQuality, type QualityLot } from '../src/productionSupply'

vi.mock('../src/productionSupply', async importOriginal => ({
  ...await importOriginal<typeof import('../src/productionSupply')>(),
  readQuality: vi.fn(),
}))

it.each([
  ['待复检', { toReinspect: 2, toInspect: 2 }, { toReinspect: 1, toInspect: 1 }, '复检'],
  ['待重新收货', { toReceiveAgain: 2, toReceive: 2 }, { toReceiveAgain: 1, toReceive: 1 }, '重新收货'],
] as const)('部分办理后从最新队列更新抽屉的%s数量', async (label, initial, partial, action) => {
  const lot: QualityLot = {
    releaseId: 'pack', lotId: 'lot-1', project: 'P1', package: 'RP-1', route: 'External',
    drawing: 'A', name: '连接件', revision: 'A', unit: '个', received: 4, qualified: 2,
    toReceive: 0, toInspect: 0, stage: '返工中', reworkReason: '第一轮退回',
  }
  let complete: (rows: QualityLot[]) => void = () => {}
  const read = vi.mocked(readQuality)
  read.mockReset()
  read.mockResolvedValueOnce([{ ...lot, ...initial }])
  read.mockImplementationOnce(() => new Promise(resolve => { complete = resolve }))
  read.mockResolvedValueOnce([{ ...lot, qualified: 4, stage: '质检完成' }])
  const wrapper = mount(ProductionQuality, {
    props: { active: true, token: 'token', username: 'inspector' },
    global: {
      stubs: {
        ElDrawer: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' },
        ProductionLotAction: { emits: ['updated'], template: `<button @click="$emit('updated')">模拟保存</button>` },
      },
    },
  })
  const click = (text: string) => wrapper.findAll('button').find(b => b.text() === text)!.trigger('click')
  await flushPromises()
  await click(action)
  expect(wrapper.text()).toContain('本批' + label + ' 2')
  await click('模拟保存')
  expect(wrapper.text()).not.toContain('本批' + label + ' 2')
  expect(wrapper.text()).toContain('正在更新本批返工数量')
  complete([{ ...lot, ...partial }, { ...lot, lotId: 'other', ...initial }])
  await flushPromises()
  expect(wrapper.text()).toContain('本批' + label + ' 1')
  await click('模拟保存')
  await flushPromises()
  expect(wrapper.text()).toContain('本批' + label + ' 0')
  expect(read).toHaveBeenCalledTimes(3)
  await wrapper.setProps({ token: '' })
  expect(wrapper.text()).not.toContain('本批' + label)
  wrapper.unmount()
})
