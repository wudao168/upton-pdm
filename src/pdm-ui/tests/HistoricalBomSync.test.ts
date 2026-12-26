import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { afterEach, expect, it, vi } from 'vitest'
import HistoricalBomSync from '../src/components/HistoricalBomSync.vue'

const api = vi.hoisted(() => ({ historyBomTargets: vi.fn(), historyBomBatch: vi.fn() }))
vi.mock('../src/api', () => api)
afterEach(() => { vi.restoreAllMocks(); vi.clearAllMocks() })

function create(company = ref('company')) {
  return mount(HistoricalBomSync, { props: { token: 'test', projectId: 'root' }, global: {
    plugins: [ElementPlus], provide: { historicalBomCompany: company },
    stubs: { ElDrawer: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' } },
  } })
}
it('无授权公司不显示入口', () => {
  const wrapper = create(ref(''))
  expect(wrapper.find('button').exists()).toBe(false)
  wrapper.unmount()
})
it('核对后仅关联选中的可用结果，冲突项不能勾选', async () => {
  const wrapper = create()
  const project = {projectId:'root',projectCode:'P701791'}
  const row = { ...project, codes:{ Master:'03020004716' },current:{},count:1,stamp:'v1',state:'ready' }
  api.historyBomTargets.mockResolvedValue({batchSize:1,projects:[project,{projectId:'other'}]})
  api.historyBomBatch.mockResolvedValueOnce([row]).mockResolvedValueOnce([
    {...row,projectCode:'P700001',projectId:'other',state:'conflict',message:'已有发布'}
  ]).mockResolvedValueOnce([{...row,state:'done'}])
  await wrapper.get('button').trigger('click')
  await flushPromises()
  expect(api.historyBomTargets).toHaveBeenCalledWith('company','root','test',expect.anything())
  expect(wrapper.text()).toContain('03020004716')
  expect(wrapper.get('[aria-label="选择 P700001"]').attributes('disabled')).toBeDefined()
  await wrapper.get('thead input').setValue(true)
  expect(wrapper.text()).toContain('已选 1 个项目')
  const confirm = () => wrapper.findAll('button').find(b=>b.text()==='确认关联')!.trigger('click')
  vi.spyOn(ElMessageBox,'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
  await confirm()
  await flushPromises()
  expect(api.historyBomBatch).toHaveBeenCalledTimes(2)
  await confirm()
  await flushPromises()
  expect(api.historyBomBatch).toHaveBeenLastCalledWith('company','confirm',[row],'test')
  expect(wrapper.emitted('updated')).toHaveLength(1)
  wrapper.unmount()
})
it('切换公司时丢弃旧预览',async () => {
  const company = ref('a')
  const wrapper = create(company)
  api.historyBomTargets.mockResolvedValue({batchSize:60,projects:[]})
  await wrapper.get('button').trigger('click')
  await flushPromises()
  expect(wrapper.text()).toContain('没有符合条件')
  company.value='b'
  await flushPromises()
  expect(wrapper.text()).not.toContain('没有符合条件')
  wrapper.unmount()
})
