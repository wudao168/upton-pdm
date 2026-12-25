import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox, ElSelect } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import StockedMaterials from '../src/components/StockedMaterials.vue'
import StockedMaterialSettings from '../src/components/StockedMaterialSettings.vue'
import { pagePreferenceScopeKey } from '../src/pagePreference'

const api = vi.hoisted(() => ({ listStandardLibraryCategories: vi.fn(), listStockedMaterials: vi.fn(), listMaterialPage: vi.fn(),
  addStockedMaterials: vi.fn(), removeStockedMaterial: vi.fn(), maintainStockedMaterial: vi.fn(), readStockedMaterialPlan: vi.fn(), refreshStockedMaterials: vi.fn(),
  materialAttachmentObjectUrl: vi.fn(), listMaterialStockPlans: vi.fn(), readStockedMaterialSettings: vi.fn(), saveStockedMaterialSettings: vi.fn(),
  saveStandardLibraryCategory: vi.fn(), deleteStandardLibraryCategory: vi.fn(), listMaterialAttachments: vi.fn() }))
vi.mock('../src/api', () => api)
const category = { id: 'category', name: '气动元件', parentId: null, sortOrder: 1, isActive: true }
const material = { id: 'item', materialCode: '01020014079', name: '键盘', specification: 'K400+', brand: '罗技', unitCode: '001', isArchived: false, approvalStatus: 'Approved', u9SyncConfirmed: true }
const snapshot = { materialId: 'item', plan: { enterpriseCode: '001', organizationCode: '7', materialCode: '01020014079', safetyStockQuantity: 15, reorderQuantity: 50, isEffective: true, unitName: '个', syncedAt: '2026-10-26T00:00:00Z' }, stockQuantity: 5, inventorySyncedAt: '2026-10-26T00:00:00Z', isLowStock: true, lastError: null }
const settingsView = () => ({ settings: { syncIntervalMinutes: 240, notifyLowStock: true, useStandardAssistant: true, recipients: [] as string[] }, rowVersion: 1, users: [], effectiveRecipients: [], scope: { organizationCode: '7' }, lastSuccessAt: null as string | null, lastError: null as string | null })
let wrapper: ReturnType<typeof mount> | undefined
describe('常备件', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    api.materialAttachmentObjectUrl.mockReset().mockResolvedValue('/cover.png')
    api.refreshStockedMaterials.mockReset()
    api.removeStockedMaterial.mockReset().mockResolvedValue(undefined)
    api.listMaterialStockPlans.mockResolvedValue({ enterpriseCode: '001', organizationCode: '7', items: [] })
    api.listStandardLibraryCategories.mockResolvedValue([category])
    api.listStockedMaterials.mockResolvedValue({ items: [{ material, snapshot, categories: [category], coverImage: null }], total: 1, lowStockCount: 1, page: 1, pageSize: 50, scope: { organizationCode: '7' }, lastSuccessAt: null, lastError: null, canSynchronize: true, canManageSettings: false })
    api.readStockedMaterialSettings.mockReset().mockResolvedValue(settingsView())
  })
  afterEach(() => { wrapper?.unmount(); wrapper = undefined; document.body.innerHTML = ''; vi.restoreAllMocks() })
  it('保留跨页选料和品牌筛选后的一次性提交', async () => {
    const other = { ...material, id: 'item-2', materialCode: '01020014080', name: '键盘备用' }
    api.listMaterialPage.mockImplementation(async (_token, { page, pageSize }) => ({
      items: [page === 1 ? material : other], total: 21, page, pageSize, brandOptions: ['罗技', '联想'],
    }))
    api.addStockedMaterials.mockResolvedValue(undefined)
    wrapper = mount(StockedMaterials, { attachTo: document.body, props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.get('.stocked-tree .el-tree-node__content').trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '新增常备件')!.trigger('click')
    await flushPromises()
    const search = wrapper.get('input[aria-label="搜索可选料品"]')
    await search.setValue('键盘')
    await search.trigger('keyup.enter')
    await flushPromises()

    const brand = wrapper.findAllComponents(ElSelect).find(select => select.props('ariaLabel') === '筛选可选料品品牌')!
    brand.vm.$emit('update:modelValue', '罗技')
    await flushPromises()
    await search.trigger('keyup.enter')
    await flushPromises()
    const eligible = () => wrapper!.get('.stocked-add-layout > section:first-child')
    await eligible().get('.el-table__body tr input[type=checkbox]').setValue(true)
    await eligible().get('button.btn-next').trigger('click')
    await flushPromises()
    expect(api.listMaterialPage).toHaveBeenLastCalledWith('token', {
      query: '键盘', brand: '罗技', page: 2, pageSize: 20, picker: { type: 'stockedMaterial' },
    }, expect.any(AbortSignal))
    await eligible().get('.el-table__body tr input[type=checkbox]').setValue(true)
    expect(wrapper.text()).toContain('已选料品（2）')
    await eligible().get('button.btn-prev').trigger('click')
    await flushPromises()
    expect((eligible().get('.el-table__body tr input[type=checkbox]').element as HTMLInputElement).checked).toBe(true)
    await wrapper.findAll('button').find(button => button.text() === '批量加入指定分类')!.trigger('click')
    await flushPromises()
    expect(api.addStockedMaterials).toHaveBeenCalledWith(['category'], ['item', 'item-2'], 'token')
  })
  it('shows inventory while thumbnails load and limits simultaneous image requests', async () => {
    const thumbnails: ((url: string) => void)[] = []
    api.materialAttachmentObjectUrl.mockImplementation(() => new Promise<string>(resolve => thumbnails.push(resolve)))
    const rows = Array.from({ length: 6 }, (_, index) => ({
      material: { ...material, id: `item-${index}` }, snapshot, categories: [category], coverImage: { id: `cover-${index}` },
    }))
    api.listStockedMaterials.mockResolvedValue({ items: rows, total: rows.length, page: 1, pageSize: 50, scope: { organizationCode: '7' } })
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: false }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('.stocked-table .el-table__body tr')).toHaveLength(6)
    expect(wrapper.get('.stocked-toolbar button').classes()).not.toContain('is-loading')
    expect(thumbnails).toHaveLength(4)
    thumbnails[0]!('/cover-0.png')
    await flushPromises()
    expect(thumbnails).toHaveLength(5)
    expect(wrapper.get('.stocked-table img').attributes('src')).toBe('/cover-0.png')
  })
  it('分类筛选和列表刷新保留手动展开及折叠，分类变动时按编号更新', async () => {
    let nodes = [category, { ...category, id: 'cylinder', name: '气缸', parentId: category.id },
      { ...category, id: 'small', name: '薄型气缸', parentId: 'cylinder' }]
    api.listStandardLibraryCategories.mockImplementation(async () => nodes.map(item => ({ ...item })))
    api.listStockedMaterials.mockResolvedValue({ items: [], total: 0, page: 1, pageSize: 50, scope: { organizationCode: '7' } })
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: false }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const view = wrapper
    const branch = (id: string) => view.get('.stocked-tree [data-key="' + id + '"]')
    const select = async (id: string) => {
      await branch(id).get('.el-tree-node__content').trigger('click')
      await flushPromises()
    }
    const reload = async () => {
      await view.get('.stocked-toolbar button').trigger('click')
      await flushPromises()
    }
    await select(category.id)
    expect(branch(category.id).attributes('aria-expanded')).toBe('true')
    await reload()
    expect(branch(category.id).attributes('aria-expanded')).toBe('true')
    await select('cylinder')
    await select('small')
    expect(api.listStockedMaterials).toHaveBeenLastCalledWith(expect.objectContaining({ categoryId: 'small' }), 'token')
    await view.get('input[type=search]').trigger('keydown.enter')
    await flushPromises()
    expect(api.listStandardLibraryCategories).toHaveBeenCalledTimes(2)
    nodes = nodes.map(n => n.id === 'small' ? { ...n, name: '薄型气缸新版' } : n)
    await reload()
    expect(branch('small').text()).toContain('薄型气缸新版')
    expect(branch('cylinder').attributes('aria-expanded')).toBe('true')
    await branch(category.id).get('.el-tree-node__expand-icon').trigger('click')
    await reload()
    expect(branch(category.id).attributes('aria-expanded')).toBe('false')
    await branch(category.id).get('.el-tree-node__expand-icon').trigger('click')
    await flushPromises()
    expect(branch('cylinder').attributes('aria-expanded')).toBe('true')
    nodes = [category]
    await reload()
    expect(api.listStockedMaterials).toHaveBeenLastCalledWith(expect.not.objectContaining({ categoryId: 'small' }), 'token')
    expect(view.get('.stocked-tree .standard-library__all').classes()).toContain('is-active')
  })
  it('按公司记忆常备件分类，已删除的分类恢复为全部并只读取一次列表', async () => {
    const enter = async (company: string) => {
      wrapper?.unmount()
      api.listStockedMaterials.mockClear()
      wrapper = mount(StockedMaterials, {
        props: { token: 'token', active: true, canManage: false },
        global: { plugins: [ElementPlus], provide: { [pagePreferenceScopeKey]: ref(JSON.stringify(['stock-preference-test', company])) } },
      })
      await flushPromises()
      return wrapper
    }
    try {
      const original = await enter('company-a')
      await original.get('.stocked-tree .el-tree-node__content').trigger('click')
      await flushPromises()
      expect(api.listStockedMaterials).toHaveBeenLastCalledWith(expect.objectContaining({ categoryId: category.id }), 'token')
      const other = await enter('company-b')
      expect(other.get('.stocked-tree .standard-library__all').classes()).toContain('is-active')
      await enter('company-a')
      expect(api.listStockedMaterials).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ categoryId: category.id }), 'token')
      api.listStandardLibraryCategories.mockResolvedValue([])
      const withoutCategory = await enter('company-a')
      expect(withoutCategory.get('.stocked-tree .standard-library__all').classes()).toContain('is-active')
      expect(api.listStockedMaterials).toHaveBeenCalledExactlyOnceWith(expect.not.objectContaining({ categoryId: category.id }), 'token')
    } finally {
      for (const company of ['company-a', 'company-b']) {
        const key = `upton-plm-category-navigation:v1:${JSON.stringify(['stock-preference-test', company])}:stocked-materials:selection`
        sessionStorage.removeItem(key)
        localStorage.removeItem(key)
      }
    }
  })
  it('cancels stock globally even from a selected category and refreshes the shared stock flags', async () => {
    const confirmation = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(vi.fn().mockResolvedValue('confirm'))
    api.removeStockedMaterial.mockImplementation(async () => api.listStockedMaterials.mockResolvedValue({ items: [], total: 0, page: 1, pageSize: 50, scope: { organizationCode: '7' } }))
    wrapper = mount(StockedMaterials, { attachTo: document.body, props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.find('.el-tree-node__content').trigger('click'); await flushPromises()
    await wrapper.find('.stocked-table .el-table__body tr label.el-checkbox').trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '移除')!.trigger('click'); await flushPromises()
    expect(confirmation.mock.calls[0]![0]).toContain('U9C安全库存量设为0')
    expect(api.removeStockedMaterial).toHaveBeenCalledWith('item', undefined, 'token')
    expect(api.listMaterialStockPlans).toHaveBeenCalledTimes(1)
    expect(wrapper.find('.stocked-table .el-table__body').text()).not.toContain('键盘')
  })
  it('keeps the row and displays the cancellation failure when U9 readback does not confirm zero', async () => {
    vi.spyOn(ElMessageBox, 'confirm').mockImplementation(vi.fn().mockResolvedValue('confirm'))
    api.removeStockedMaterial.mockRejectedValue(new Error('U9C回查的安全库存量尚未清零，未移除PLM收录，请核对接口后重试。'))
    wrapper = mount(StockedMaterials, { attachTo: document.body, props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.find('.stocked-table .el-table__body tr label.el-checkbox').trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '移除')!.trigger('click'); await flushPromises()
    expect(wrapper.find('[role="alert"]').text()).toContain('尚未清零')
    expect(wrapper.find('.stocked-table .el-table__body').text()).toContain('键盘')
    expect(api.listMaterialStockPlans).toHaveBeenCalledTimes(1)
  })
  it('shows the low stock warning and keeps the name as plain text', async () => {
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.text()).toContain('低于安全库存 1 项，已置顶高亮')
    expect(wrapper.find('tr.is-low-stock').text()).toContain('键盘')
    expect(wrapper.find('tr.is-low-stock a').exists()).toBe(false)
    expect(wrapper.get('tr.is-low-stock').findAll('.pdm-stocked-material-highlight').map(cell => cell.text())).toEqual([material.materialCode])
    expect(wrapper.text()).toContain('安全库存量')
    expect(wrapper.text()).toContain('再订货量')
  })
  it('preserves list data and displays a Chinese failure when readback fails', async () => {
    api.refreshStockedMaterials.mockRejectedValue(new Error('U9C库存数量回读失败，已保留上次成功数据。'))
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '立即同步')!.trigger('click'); await flushPromises()
    expect(wrapper.find('[role="alert"]').text()).toContain('已保留上次成功数据')
    expect(wrapper.text()).toContain('键盘')
  })
  it('shows requisition and outstanding purchase totals and keeps both low-stock colors pinned', async () => {
    const rows = [
      { material: { ...material, id: 'requested', name: '已请购料品' }, snapshot: { ...snapshot, hasPendingRequisition: true, purchaseQuantity: 400, arrivedQuantity: 20, requisitionDate: '2026-10-26', expectedArrivalDate: '2026-11-03' } },
      { material: { ...material, id: 'request-only', name: '尚未采购料品' }, snapshot: { ...snapshot, hasPendingRequisition: true, purchaseQuantity: 0, arrivedQuantity: 0 } },
      { material: { ...material, id: 'none', name: '未请购料品' }, snapshot: { ...snapshot, hasPendingRequisition: false, purchaseQuantity: 0, arrivedQuantity: 0 } },
    ].map(row => ({ ...row, categories: [category], coverImage: null }))
    api.listStockedMaterials.mockResolvedValue({ items: rows, total: 3, lowStockCount: 3, page: 1, pageSize: 50, scope: { organizationCode: '7' }, canSynchronize: true })
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: false }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('tr.is-low-stock')).toHaveLength(3)
    expect(wrapper.findAll('tr.is-requested')).toHaveLength(2)
    const requested = wrapper.findAll('tr.is-requested').find(row => row.text().includes('已请购料品'))!
    expect(requested.text()).toContain('400'); expect(requested.text()).toContain('20')
    expect(requested.text()).toContain('是'); expect(requested.text()).toContain('低库存·已请购')
    expect(requested.text()).toContain('2026-10-26'); expect(requested.text()).toContain('2026-11-03')
    const requestOnly = wrapper.findAll('tr.is-requested').find(row => row.text().includes('尚未采购料品'))!
    expect(requestOnly.text()).toContain('是'); expect(requestOnly.text()).toContain('低库存·已请购')
    expect(wrapper.find('tr.is-low-stock:not(.is-requested)').text()).toContain('否')
    expect(wrapper.text()).toContain('按近3个月的请购业务日期汇总')
  })
  it('disables immediate sync without the assistant role and only reloads the list on refresh', async () => {
    api.listStockedMaterials.mockResolvedValue({ items: [{ material, snapshot, categories: [category], coverImage: null }], total: 1, lowStockCount: 1, page: 1, pageSize: 50, scope: { organizationCode: '7' }, lastSuccessAt: null, lastError: null, canSynchronize: false, canManageSettings: true })
    wrapper = mount(StockedMaterials, { props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('button').find(button => button.text() === '立即同步')!.attributes('disabled')).toBeDefined()
    await wrapper.findAll('button').find(button => button.text() === '刷新')!.trigger('click'); await flushPromises()
    expect(api.listStockedMaterials).toHaveBeenCalledTimes(2)
    expect(api.refreshStockedMaterials).not.toHaveBeenCalled()
  })
  it('defaults to four hours and directs users to grant the notification permission', async () => {
    wrapper = mount(StockedMaterialSettings, { props: { token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect((wrapper.find('input[aria-label="U9C自动回读间隔（小时）"]').element as HTMLInputElement).value).toBe('4.00')
    expect(wrapper.text()).toContain('接收低库存提醒')
    expect(wrapper.findAll('button').some(button => button.text() === '立即同步')).toBe(false)
    api.saveStockedMaterialSettings.mockRejectedValue(new Error('常备件设置或回读数据已更新，请刷新后重新保存。'))
    await wrapper.findAll('button').find(button => button.text() === '保存设置')!.trigger('click'); await flushPromises()
    expect(api.saveStockedMaterialSettings).toHaveBeenCalledWith(expect.objectContaining({ syncIntervalMinutes: 240 }), 1, 'token')
    expect(wrapper.find('[role="alert"]').text()).toContain('请刷新后重新保存')
  })
  it('shows zero-parameter records as drafts and allows their parameters to be maintained without editing the material information', async () => {
    const draft = { ...snapshot, plan: { ...snapshot.plan, safetyStockQuantity: 0, reorderQuantity: 0 }, isFormal: false, state: 'Draft', isLowStock: false }
    api.listStockedMaterials.mockResolvedValue({ items: [{ material, snapshot: draft, categories: [category], coverImage: null }], total: 1, lowStockCount: 0, formalCount: 0, draftCount: 1, page: 1, pageSize: 50, scope: { organizationCode: '7' }, lastSuccessAt: null, lastError: null, canSynchronize: true })
    api.readStockedMaterialPlan.mockResolvedValue(draft)
    wrapper = mount(StockedMaterials, { attachTo: document.body, props: { token: 'token', active: true, canManage: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.text()).toContain('正式 0 项 · 草稿 1 项')
    expect(wrapper.find('tr.is-low-stock').exists()).toBe(false)
    await wrapper.find('.el-table__body tr label.el-checkbox').trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '维护')!.trigger('click'); await flushPromises()
    expect(api.readStockedMaterialPlan).toHaveBeenCalledWith('item', 'token')
    const dialog = document.querySelector('.stocked-editor')!
    expect(dialog.querySelectorAll('.stocked-editor__readonly')).toHaveLength(6)
    expect(dialog.querySelectorAll('input')).toHaveLength(2)
    expect((dialog.querySelector('input[aria-label="安全库存量"]') as HTMLInputElement).value).toBe('0')
    expect((dialog.querySelector('input[aria-label="再订货量"]') as HTMLInputElement).value).toBe('0')
  })
  it('synchronizes immediately with a busy state while preserving unsaved settings and updating the data version', async () => {
    const latest = { ...settingsView(), rowVersion: 4, lastSuccessAt: '2026-10-26T01:00:00Z' }
    api.readStockedMaterialSettings.mockResolvedValueOnce(settingsView()).mockResolvedValueOnce(latest)
    let complete!: () => void
    api.refreshStockedMaterials.mockImplementation(() => new Promise<void>(resolve => { complete = resolve }))
    wrapper = mount(StockedMaterialSettings, { props: { token: 'token', canSynchronize: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const interval = wrapper.find('input[aria-label="U9C自动回读间隔（小时）"]')
    await interval.setValue('6'); await interval.trigger('change')
    await wrapper.findAll('button').find(button => button.text() === '立即同步')!.trigger('click')
    expect(wrapper.find('[role="status"]').text()).toContain('正在从U9C回读')
    expect(wrapper.findAll('button').find(button => button.text() === '刷新')!.attributes('disabled')).toBeDefined()
    expect(api.refreshStockedMaterials).toHaveBeenCalledTimes(1)
    expect(api.saveStockedMaterialSettings).not.toHaveBeenCalled()
    complete(); await flushPromises()
    expect(api.listMaterialStockPlans).toHaveBeenCalledWith('token')
    expect(wrapper.find('[role="status"]').exists()).toBe(false)
    expect((interval.element as HTMLInputElement).value).toBe('6.00')
    expect(wrapper.text()).toContain('2026/10/26')
    api.saveStockedMaterialSettings.mockResolvedValue({ ...latest, settings: { ...latest.settings, syncIntervalMinutes: 360 } })
    await wrapper.findAll('button').find(button => button.text() === '保存设置')!.trigger('click'); await flushPromises()
    expect(api.saveStockedMaterialSettings).toHaveBeenCalledWith(expect.objectContaining({ syncIntervalMinutes: 360 }), 4, 'token')
  })
  it('shows readback failure and restores the immediate sync button for retry', async () => {
    api.refreshStockedMaterials.mockRejectedValue(new Error('U9C库存数量回读失败，已保留上次成功数据。'))
    wrapper = mount(StockedMaterialSettings, { props: { token: 'token', canSynchronize: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '立即同步')!.trigger('click'); await flushPromises()
    expect(wrapper.find('[role="alert"]').text()).toContain('已保留上次成功数据')
    expect(wrapper.findAll('button').find(button => button.text() === '立即同步')!.attributes('disabled')).toBeUndefined()
    expect(api.readStockedMaterialSettings).toHaveBeenCalledTimes(2)
  })
  it('does not adopt a new settings version when another user changes settings during sync', async () => {
    api.refreshStockedMaterials.mockResolvedValue(undefined)
    api.readStockedMaterialSettings.mockResolvedValueOnce(settingsView()).mockResolvedValueOnce({ ...settingsView(), rowVersion: 9, settings: { ...settingsView().settings, notifyLowStock: false } })
    wrapper = mount(StockedMaterialSettings, { props: { token: 'token', canSynchronize: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '立即同步')!.trigger('click'); await flushPromises()
    expect(wrapper.find('[role="alert"]').text()).toContain('设置已被其他人修改')
    api.saveStockedMaterialSettings.mockRejectedValue(new Error('设置已更新，请刷新。'))
    await wrapper.findAll('button').find(button => button.text() === '保存设置')!.trigger('click'); await flushPromises()
    expect(api.saveStockedMaterialSettings).toHaveBeenCalledWith(expect.objectContaining({ notifyLowStock: true }), 1, 'token')
  })
})
