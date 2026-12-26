import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessage } from 'element-plus'
import { ref } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import BomHeaderMaterialDirectory from '../src/components/BomHeaderMaterialDirectory.vue'
import { pagePreferenceScopeKey } from '../src/pagePreference'

const api = vi.hoisted(() => ({ listBomHeaderMaterialDirectory: vi.fn(), previewBomHeaderRemoval: vi.fn(), removeBomHeader: vi.fn() }))
vi.mock('../src/api', () => api)
afterEach(() => vi.restoreAllMocks())
beforeEach(() => {
  vi.clearAllMocks()
  api.listBomHeaderMaterialDirectory.mockResolvedValue([
    { materialId: 'legacy', projectId: 'p1', projectCode: 'P700004', subprojectCode: 'P700004-1', projectName: '项目1', kind: 'Standard', materialCode: 'PDM-PENDING-legacy', materialName: '标准件BOM', automaticStatus: 'NotRequested', automaticMessage: '历史表头尚未进入自动流程', isArchived: false },
    { materialId: 'done', projectId: 'p2', projectCode: 'P700005', subprojectCode: '—', projectName: '项目2', kind: 'Master', materialCode: '03020000009', materialName: '项目主BOM', automaticStatus: 'Completed', automaticMessage: 'U9C正式料号已回查确认', isArchived: false },
    { materialId: 'failed', projectId: 'p3', projectCode: 'P700006', subprojectCode: '—', projectName: '项目3', kind: 'Electrical', materialCode: '01000003', materialName: '电气件BOM', automaticStatus: 'Failed', automaticMessage: '自动处理失败：缺少分类映射', isArchived: false },
  ])
})
it('separates header states, keeps refresh read-only, filters and navigates to the linked project', async () => {
  const wrapper = mount(BomHeaderMaterialDirectory, { props: { token: 'token' }, global: { plugins: [ElementPlus] } })
  await flushPromises()
  expect(wrapper.text()).toContain('待发布／核对')
  expect(wrapper.text()).toContain('已完成')
  expect(wrapper.text()).toContain('自动处理失败：缺少分类映射')
  const columns = wrapper.findAllComponents({ name: 'ElTableColumn' })
  expect(columns.filter((_, index) => [0, 1, 2, 3, 6, 8].includes(index)).map(column => column.props('width'))).toEqual(['100', '100', '150', '100', '100', '150'])
  expect(wrapper.get('.bom-header-directory__table').attributes('data-pdm-column-layout')).toBe('scroll')
  expect(columns.filter((_, index) => [4, 5, 7].includes(index)).map(column => column.props('minWidth'))).toEqual(['150', '190', '240'])
  expect(columns.slice(0, 8).every(column => column.props('showOverflowTooltip'))).toBe(true)
  const buttons = wrapper.findAll('button').map(b => b.text())
  expect(buttons).not.toContain('批准')
  expect(buttons).not.toContain('删除')
  expect(buttons).not.toContain('安全删除')
  expect(buttons).not.toContain('重试')
  const navigate = vi.fn()
  window.addEventListener('pdm-open-project', navigate)
  await wrapper.findAll('button').find(b => b.text() === '查看对应BOM')!.trigger('click')
  expect(navigate.mock.calls[0][0].detail).toEqual({ projectId: 'p1', tab: 'bom' })
  window.removeEventListener('pdm-open-project', navigate)
  await wrapper.find('input').setValue('03020000009')
  expect(wrapper.findAll('tbody tr')).toHaveLength(1)
  await wrapper.findAll('button').find(b => b.text() === '刷新')!.trigger('click')
  await flushPromises()
  expect(api.listBomHeaderMaterialDirectory).toHaveBeenCalledTimes(2)
  wrapper.unmount()
})
it('keeps load errors visible inside the header directory', async () => {
  api.listBomHeaderMaterialDirectory.mockRejectedValue(new Error('目录读取失败，请刷新重试'))
  const wrapper = mount(BomHeaderMaterialDirectory, { props: { token: 'token' }, global: { plugins: [ElementPlus] } })
  await flushPromises()
  expect(wrapper.find('.el-alert').text()).toContain('目录读取失败，请刷新重试')
  wrapper.unmount()
})

const target = { materialId: 'h1', projectId: 'p1', kind: 'Standard' }
const row = { ...target, projectCode: 'P701791', subprojectCode: '—', projectName: '验收项目', materialCode: '02011000000',
  materialName: '标准件BOM', automaticStatus: 'Completed', automaticMessage: '料号已确认', isArchived: false, canInspectRemoval: true }
const ready = { materialCode: row.materialCode, stamp: 'check-1', action: 'DeleteBoth', canRemove: true,
  plmChecks: ['未发现发布记录'], u9Checks: ['料品存在，未发现物料清单'], blockers: [] }
async function inspect() {
  const scope = ref('company-1')
  api.listBomHeaderMaterialDirectory.mockResolvedValue([row, { ...row, materialId: 'other', projectId: 'p2', materialCode: '03021000000', canInspectRemoval: false }])
  const wrapper = mount(BomHeaderMaterialDirectory, { props: { token: 'token' }, global: {
    plugins: [ElementPlus], provide: { [pagePreferenceScopeKey]: scope },
    stubs: { ElDialog: { template: '<section role="dialog"><slot/><slot name="footer"/></section>' } },
  } })
  await flushPromises()
  const button = (name: string) => wrapper.findAll('button').find(b => b.text() === name)!
  expect(wrapper.findAll('button').filter(b => b.text() === '安全删除')).toHaveLength(1)
  await button('安全删除').trigger('click')
  await flushPromises()
  expect(api.previewBomHeaderRemoval).toHaveBeenCalledWith(target, 'token', expect.any(AbortSignal))
  expect(api.removeBomHeader).not.toHaveBeenCalled()
  return { wrapper, scope, button }
}

it.each([
  ['DeleteBoth', '先删除 U9C 料品', '确认删除'],
  ['DeleteLocal', 'U9C 未找到该料品', '确认删除'],
  ['UnlinkOnly', '保留 PLM 料品及 U9C 数据', '确认解除'],
])('checks %s, requires an exact code and consumes the preview only once', async (action, warning, label) => {
  const success = vi.spyOn(ElMessage, 'success').mockImplementation(() => ({ close: vi.fn() }))
  api.previewBomHeaderRemoval.mockResolvedValue({ ...ready, action })
  const { wrapper, button } = await inspect()
  const dialog = wrapper.get('[role="dialog"]')
  expect(dialog.text()).toContain('未发现发布记录')
  expect(dialog.text()).toContain('料品存在，未发现物料清单')
  expect(dialog.text()).toContain(warning)
  const input = dialog.get('input')
  expect(button(label).attributes('disabled')).toBeDefined()
  await input.setValue(row.materialCode.slice(1))
  expect(button(label).attributes('disabled')).toBeDefined()
  await input.setValue(row.materialCode)
  expect(button(label).attributes('disabled')).toBeUndefined()
  api.listBomHeaderMaterialDirectory.mockResolvedValue([])
  api.removeBomHeader.mockResolvedValue({ message: '操作成功' })
  await Promise.all([button(label).trigger('click'), button(label).trigger('click')])
  await flushPromises()
  expect(api.removeBomHeader).toHaveBeenCalledExactlyOnceWith({ ...target, stamp: ready.stamp, materialCode: row.materialCode }, 'token')
  expect(success).toHaveBeenCalledWith('操作成功')
  expect(api.listBomHeaderMaterialDirectory).toHaveBeenCalledTimes(2)
  expect(wrapper.findAll('tbody tr')).toHaveLength(0)
  wrapper.unmount()
})

it.each([
  { ...ready, action: 'Blocked', canRemove: false, blockers: ['存在已发布版本'] },
  { ...ready, blockers: ['存在上级 BOM 引用'] },
  { ...ready, stamp: '' },
  { ...ready, materialCode: '03021000000' },
])('rejects a blocked, incomplete or changed result %#', async result => {
  api.previewBomHeaderRemoval.mockResolvedValue(result)
  const { wrapper, button } = await inspect()
  const dialog = wrapper.get('[role="dialog"]')
  expect(dialog.find('input').exists()).toBe(false)
  expect(button('确认删除')).toBeUndefined()
  if (result.blockers.length) expect(dialog.text()).toContain(result.blockers[0])
  expect(button('重新核对')).toBeDefined()
  wrapper.unmount()
})

it('requires a new preview and manual confirmation after an ambiguous submission', async () => {
  api.previewBomHeaderRemoval.mockResolvedValue(ready)
  const { wrapper, button } = await inspect()
  api.removeBomHeader.mockRejectedValueOnce(new Error('Failed to fetch'))
  await wrapper.get('[role="dialog"] input').setValue(row.materialCode)
  await button('确认删除').trigger('click')
  await flushPromises()
  expect(api.listBomHeaderMaterialDirectory).toHaveBeenCalledTimes(2)
  expect(wrapper.text()).toContain('重新核对两端状态')
  expect(wrapper.text()).not.toContain('Failed to fetch')
  expect(button('确认删除')).toBeUndefined()
  api.previewBomHeaderRemoval.mockResolvedValue({ ...ready, stamp: 'check-2', action: 'DeleteLocal' })
  await button('重新核对').trigger('click')
  await flushPromises()
  expect(wrapper.get<HTMLInputElement>('[role="dialog"] input').element.value).toBe('')
  expect(button('确认删除').attributes('disabled')).toBeDefined()
  expect(api.removeBomHeader).toHaveBeenCalledTimes(1)
  wrapper.unmount()
})

it('discards pending previews on company switch and ignores a late response', async () => {
  let finish!: (r: typeof ready) => void
  api.previewBomHeaderRemoval.mockReturnValueOnce(new Promise(resolve => { finish = resolve }))
  const { wrapper, scope } = await inspect()
  expect(wrapper.text()).toContain('正在核对')
  api.listBomHeaderMaterialDirectory.mockResolvedValue([])
  scope.value = 'company-2'
  await flushPromises()
  expect(api.previewBomHeaderRemoval.mock.calls[0][2].aborted).toBe(true)
  finish(ready)
  await flushPromises()
  expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
  expect(wrapper.text()).not.toContain(row.materialCode)
  expect(api.removeBomHeader).not.toHaveBeenCalled()
  wrapper.unmount()
})
