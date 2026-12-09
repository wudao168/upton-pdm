import { mount, flushPromises } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ElementPlus, { ElMessageBox } from 'element-plus'
import PermissionCenter from '../src/components/PermissionCenter.vue'
import { ElMessage } from '../src/statusMessage'
import * as api from '../src/authorization'
vi.mock('../src/authorization', () => ({ getAuthorization: vi.fn(), saveAuthorization: vi.fn(), previewAuthorization: vi.fn() }))
const fixture = (): api.AuthorizationDirectory => ({
  settings: { revision: 5, migratedAt: '', positions: [], assignments: [], templates: [{ key: 'reader', name: '项目查阅', description: '', roleCode: null, isActive: true, projectAssignable: true, grants: [{ permission: 'project.view', scopes: ['company'] }] }] },
  permissions: [{ code: 'project.view', name: '查看项目', module: '项目', sensitive: false, scope: 'project', isReadOnly: true, dependencies: [] }, { code: 'project.edit', name: '编辑项目', module: '项目', sensitive: true, scope: 'project', dependencies: ['project.view'] }],
  scopes: { company: '授权范围内全部' }, users: [{ username: 'worker', displayName: '测试工程师', companyId: 'company', role: 'custom', isActive: true }], projects: [], departments: [], canEdit: true,
})
describe('统一权限中心', () => {
  beforeEach(() => { vi.clearAllMocks(); vi.mocked(api.getAuthorization).mockResolvedValue(fixture()) })
  it('项目权限在不限分工与按分工限制之间互斥，完成前可取消', async () => {
    const directory = fixture()
    directory.scopes = { ...directory.scopes, MainManager: '主项目经理', ChildManager: '子项目经理', MainDesigner: '主设计', 'company:local': '仅限当前公司' }
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看项目适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      const unrestricted = dialog.get('[aria-label="不限项目分工"]')
      expect((unrestricted.element as HTMLInputElement).checked).toBe(true)
      expect(dialog.find('[aria-label="本人负责的项目"]').exists()).toBe(false)
      expect(dialog.text()).not.toContain('仅限当前公司')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      expect(dialog.findAll('details')).toHaveLength(0)
      expect(dialog.find('[aria-label="负责的主项目或子项目"]').exists()).toBe(true)
      const complete = dialog.findAll('button').find(button => button.text() === '完成')!
      expect(complete.attributes('disabled')).toBeDefined()
      await dialog.get('[aria-label="本人负责的项目"]').setValue(true)
      expect(complete.attributes('disabled')).toBeUndefined()
      await dialog.findAll('button').find(button => button.text() === '取消')!.trigger('click')
      expect(wrapper.get('[aria-label="查看项目适用关系"]').text()).toBe('不限项目分工')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('同一角色可用统一范围配置销售项目，只有保存生效才发送授权变更', async () => {
    const directory = fixture()
    directory.roleProjectPositions = [{ key: 'sales', name: '销售经理', isActive: true }]
    directory.suggestedRoleProjectPositions = { reader: ['sales'] }
    directory.scopes = { ...directory.scopes, 'sales-contact': '本人负责销售的项目' }
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => settings)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      expect(wrapper.get('.authorization-role-positions').text()).toContain('销售经理')
      await wrapper.get('[aria-label="查看项目适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      expect(dialog.find('[aria-label="销售经理"]').exists()).toBe(false)
      expect(dialog.get('[aria-label="仅直接分工的项目"]').attributes('disabled')).toBeUndefined()
      expect(dialog.get('button.pdm-danger-action').text()).toBe('取消')
      const complete = dialog.get('button[data-pdm-primary]')
      expect(complete.attributes('disabled')).toBeDefined()
      await dialog.get('[aria-label="负责的主项目及其子项目"]').setValue(true)
      await complete.trigger('click')
      expect(wrapper.get('[aria-label="查看项目适用关系"]').text()).toBe('负责的主项目及其子项目')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]).toMatchObject({
        projectPositionKeys: ['sales'], grants: [{ permission: 'project.view', scopes: ['role-project.main-and-children'] }],
      })
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it('预算页签首行用于查看授权，按业务组搜索时仍显示匹配组', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'project.budget.bonus-rate.edit', name: '维护奖金比例', module: '项目预算', action: 'edit', sensitive: true },
      { code: 'project.expense.submit', name: '发起费用申请', module: '费用申请', action: 'edit', sensitive: true },
      { code: 'project.tab.budget.view', name: '查看预算页签', module: '项目中心页签', action: 'view', sensitive: false },
      { code: 'project.expense.view', name: '查看费用申请', module: '费用申请', action: 'view', sensitive: false },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      const selectCategory = (label: string) => navigation.findAll('button').find(button => button.get('span').text() === label)!.trigger('click')
      await selectCategory('项目中心')
      await selectCategory('预算')
      const table = wrapper.get('.authorization-permission-table')
      expect(table.get('tbody tr').text()).toContain('查看预算页签')
      expect(table.findAll('[scope="rowgroup"]').map(group => group.text())).toEqual(['费用申请', '项目奖金'])
      expect(table.get('tbody:nth-of-type(2) tr:nth-child(2)').text()).toContain('查看费用申请')
      await wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]').setValue('项目奖金')
      expect(table.get('[scope="rowgroup"]').text()).toBe('项目奖金')
      expect(table.find('[aria-label="授权维护奖金比例"]').exists()).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('显示工作台视角的使用位置和岗位范围，并支持组合搜索', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'workbench.view.engineer', name: '使用工程师工作台视角', module: '项目工作台', sensitive: true, scope: 'project' },
      { code: 'workbench.view.manager', name: '使用项目经理工作台视角', module: '项目工作台', sensitive: true, scope: 'project' },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]').setValue('工作台视角 工程师')
      const table = wrapper.get('.authorization-permission-table')
      const row = table.findAll('tr').find(item => item.find('[aria-label="授权使用工程师工作台视角"]').exists())!
      expect(row.get('[data-label="说明"]').text()).toContain('项目总览 → 项目明细 → 左侧工作台视角')
      expect(row.get('[data-label="说明"]').text()).toContain('选择「工程师」，查看本人参与设计')
      expect(table.find('[aria-label="授权使用项目经理工作台视角"]').exists()).toBe(false)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('预算权限显示各阶段术语并兼容按原名称检索', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'project.budget.original.view', name: '查看立项申请金额', module: '项目预算', action: 'view', sensitive: true },
      { code: 'project.budget.summary.labor.budget.edit', name: '预算汇总 · 编辑人工预算金额', module: '项目预算', action: 'edit', sensitive: true },
      { code: 'project.budget.assessment.edit', name: '维护预算评估', module: '项目预算', action: 'edit', sensitive: true },
      { code: 'project.budget.actual.edit', name: '维护实际成本及工时', module: '项目预算', action: 'edit', sensitive: true },
      { code: 'project.budget.edit', name: '预算汇总 · 修改并保存', module: '项目预算', action: 'edit', sensitive: true },
      { code: 'financial.actual.read', name: '查看项目实际成本', module: '财务数据范围', action: 'view', sensitive: true },
      { code: 'project.budget.settlement.view', name: '查看项目结算', module: '项目预算', action: 'view', sensitive: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      const selectCategory = (label: string) => navigation.findAll('button').find(button => button.get('span').text() === label)!.trigger('click')
      await selectCategory('项目中心')
      await selectCategory('预算')
      const table = wrapper.get('.authorization-permission-table')
      expect(table.text()).toContain('查看初始预算与初始工时费用')
      expect(table.text()).toContain('编辑执行工时预算')
      expect(table.text()).toContain('维护预计金额与预计工时')
      expect(table.text()).toContain('维护实际金额与实际工时')
      expect(table.text()).toContain('剩余金额和剩余工时费用由系统按执行预算减去实际金额计算')
      expect(table.text()).toContain('查看结算明细与结算金额')
      const search = wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]')
      await search.setValue('查看立项申请金额')
      expect(table.find('[aria-label="授权查看初始预算与初始工时费用"]').exists()).toBe(true)
      await search.setValue('剩余工时费用')
      expect(table.find('[aria-label="授权查看实际金额与实际工时数据"]').exists()).toBe(true)
      expect(table.find('[aria-label="授权维护执行预算及汇总明细"]').exists()).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('撤销前置查看会同步撤销依赖操作，确认后保存', async () => {
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    vi.mocked(api.saveAuthorization).mockImplementation(async s => ({ ...s, revision: 6 }))
    try {
      await flushPromises()
      await wrapper.get('[aria-label="授权编辑项目"]').setValue(true)
      expect(wrapper.find('details').text()).toContain('编辑项目')
      await wrapper.get('[aria-label="授权查看项目"]').setValue(false)
      expect((wrapper.get('[aria-label="授权编辑项目"]').element as HTMLInputElement).checked).toBe(false)
      await wrapper.findAll('button').find(b => b.text() === '保存生效')!.trigger('click'); await flushPromises()
      expect(api.saveAuthorization).toHaveBeenCalledWith(expect.objectContaining({ revision: 5, templates: [expect.objectContaining({ grants: [] })] }), 'token')
      expect(wrapper.text()).toContain('配置版本 6')
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })
  it('只读账号不能编辑和保存，检查结果显示来源', async () => {
    vi.mocked(api.getAuthorization).mockResolvedValue({ ...fixture(), canEdit: false })
    vi.mocked(api.previewAuthorization).mockResolvedValue([{ permission: 'project.view', allowed: true, reason: '指定项目授权', sources: ['项目查阅'] }])
    const wrapper = mount(PermissionCenter, { props: { token: 'readonly', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises(); expect(wrapper.get('[aria-label="授权查看项目"]').attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').find(button => button.text() === '全选')!.attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').find(button => button.text() === '只读全选')!.attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').find(button => button.text() === '清空')!.attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').some(b => b.text() === '保存生效')).toBe(false)
      await wrapper.findAll('button').find(b => b.text() === '权限检查')!.trigger('click')
      await wrapper.get('[aria-label="人员列表"] button').trigger('click'); await flushPromises()
      expect(api.previewAuthorization).toHaveBeenCalledWith('worker', '', 'readonly')
      expect(wrapper.text()).toContain('指定项目授权'); expect(wrapper.text()).toContain('项目查阅')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('保存作废图档时只添加权限中心可以配置的前置权限', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'document.view', name: '查看图档', module: '项目图档', sensitive: false, scope: 'project', dependencies: ['project.view'] },
      { code: 'document.obsolete', name: '作废图档', module: '项目图档', sensitive: true, scope: 'project', dependencies: ['document.view', 'release.manage'] },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      await navigation.findAll('button').find(button => button.text().startsWith('项目中心'))!.trigger('click')
      await navigation.findAll('button').find(button => button.text().startsWith('图档'))!.trigger('click')
      await wrapper.get('[aria-label="授权作废图档"]').setValue(true)
      expect((wrapper.get('[aria-label="授权查看图档"]').element as HTMLInputElement).checked).toBe(true)
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      const [saved] = vi.mocked(api.saveAuthorization).mock.calls[0]!
      expect(saved.templates[0]!.grants.map(grant => grant.permission)).toEqual(['project.view', 'document.obsolete', 'document.view'])
      expect(wrapper.text()).toContain('配置版本 6')
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('按侧栏顺序及子页分类，跨分类搜索保留待保存授权', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'stock.view', name: '查看常备物料', module: '常备物料', sensitive: false },
      { code: 'project.expense.view', name: '查看费用申请', module: '费用申请', sensitive: true, scope: 'project' },
      { code: 'project.budget.view', name: '查看项目预算', module: '项目预算', sensitive: true, scope: 'project' },
      { code: 'future.view', name: '查看新功能', module: '新功能', sensitive: false },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      const category = (label: string) => navigation.findAll('button').find(button => button.get('span').text() === label)!
      expect(navigation.findAll('.authorization-category-entry > span').map(label => label.text())).toEqual(['项目总览', '项目中心', '标准物料', '其他'])
      await category('项目中心').trigger('click')
      await category('预算').trigger('click')
      expect(wrapper.get('[aria-label="权限设置"] h3').text()).toContain('项目中心 → 预算')
      expect(wrapper.find('[aria-label="授权查看常备物料"]').exists()).toBe(false)
      await wrapper.get('[aria-label="授权查看费用申请"]').setValue(true)
      expect(category('预算').text()).toContain('1/2')
      const search = wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]')
      expect(wrapper.findAll('[aria-label="搜索权限"]')).toHaveLength(1)
      await search.setValue('标准物料 → 常备件')
      expect(wrapper.find('[aria-label="授权查看常备物料"]').exists()).toBe(true)
      await search.setValue('费用申请')
      expect((wrapper.get('[aria-label="授权查看费用申请"]').element as HTMLInputElement).checked).toBe(true)
      await search.setValue('没有匹配的权限')
      expect(wrapper.get('[aria-label="权限设置"]').text()).toContain('没有符合条件的权限')
      await search.setValue('')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      expect(category('预算').attributes('aria-pressed')).toBe('true')
      await category('其他').trigger('click')
      expect(wrapper.find('[aria-label="授权查看新功能"]').exists()).toBe(true)
    } finally { wrapper.unmount() }
  })

  it('切换检查项目保留人员，较早的请求不会覆盖当前结果', async () => {
    const directory = fixture()
    directory.projects = [{ id: 'project-a', code: 'P260841', name: '生产线改造项目', organizationId: 'company' }]
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    let resolveCompany!: (rows: api.AuthorizationDecision[]) => void
    vi.mocked(api.previewAuthorization)
      .mockImplementationOnce(() => new Promise(resolve => { resolveCompany = resolve }))
      .mockResolvedValueOnce([{ permission: 'project.view', allowed: true, reason: '命中指定项目', sources: ['项目查阅'] }])
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.findAll('button').find(b => b.text() === '权限检查')!.trigger('click')
      await wrapper.get('[aria-label="人员列表"] button').trigger('click')
      await wrapper.findAll('[aria-label="检查范围"] button').find(b => b.text().includes('P260841'))!.trigger('click')
      await flushPromises()
      resolveCompany([{ permission: 'project.view', allowed: false, reason: '旧公司范围结果', sources: [] }])
      await flushPromises()
      expect(api.previewAuthorization).toHaveBeenLastCalledWith('worker', 'project-a', 'token')
      expect(wrapper.get('[aria-label="检查结果"]').text()).toContain('命中指定项目')
      expect(wrapper.text()).not.toContain('旧公司范围结果')
    } finally { wrapper.unmount() }
  })
})
