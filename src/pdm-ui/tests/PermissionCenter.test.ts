import { mount, flushPromises } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ElementPlus, { ElMessageBox } from 'element-plus'
import PermissionCenter from '../src/components/PermissionCenter.vue'
import { PdmApiError } from '../src/api'
import * as api from '../src/authorization'
vi.mock('../src/authorization', () => ({ getAuthorization: vi.fn(), saveAuthorization: vi.fn(), previewAuthorization: vi.fn(), previewAuthorizationScope: vi.fn() }))
const fixture = (): api.AuthorizationDirectory => ({
  settings: { revision: 5, migratedAt: '', positions: [], assignments: [], templates: [{ key: 'reader', name: '项目查阅', description: '', roleCode: null, isActive: true, projectAssignable: true, grants: [{ permission: 'project.view', scopes: ['company'] }] }] },
  permissions: [{ code: 'project.view', name: '查看项目', module: '项目', sensitive: false, scope: 'project', isReadOnly: true, dependencies: [] }, { code: 'project.edit', name: '编辑项目', module: '项目', sensitive: true, scope: 'project', dependencies: ['project.view'] }],
  scopes: { company: '授权范围内全部' }, users: [{ username: 'worker', displayName: '测试工程师', companyId: 'company', role: 'custom', isActive: true }], projects: [], departments: [], canEdit: true,
})
describe('统一权限中心', () => {
  beforeEach(() => { vi.clearAllMocks(); vi.mocked(api.getAuthorization).mockResolvedValue(fixture()); vi.mocked(api.previewAuthorizationScope).mockResolvedValue({ added: [], removed: [] }) })
  const masterDependencies = ['project.view', 'project.content.view', 'project.tab.bom.view', 'project.content.write']
  const masterPermission = 'bom.master.apply'
  const designer = '本人担任主设计（含子项目）'
  function masterDirectory(savedScope?: string) {
    const directory = fixture()
    directory.permissions.push(
      ...masterDependencies.slice(1).map(code => ({ code, name: code, module: '项目内容', scope: 'project' as const, sensitive: false })),
      { code: 'bom.edit', name: 'BOM表头维护', module: '项目内容', scope: 'project', sensitive: true },
      { code: masterPermission, name: '申请一级 BOM 料号', module: '项目内容', scope: 'project', sensitive: true, dependencies: masterDependencies },
    )
    if (savedScope) directory.settings.templates[0]!.grants.push(
      ...masterDependencies.slice(1).map(permission => ({ permission, scopes: ['company'] })),
      { permission: masterPermission, scopes: [savedScope] },
    )
    return directory
  }
  it.each([false, true])('一级料号申请归入项目中心 BOM 公共维护，独立于 BOM 编辑授权，保留已有范围（已授权=%s）', async granted => {
    vi.mocked(api.getAuthorization).mockResolvedValue(masterDirectory(granted ? 'company' : undefined))
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const group = wrapper.findAll('tbody').find(body => body.find('[scope="rowgroup"]').exists()
        && body.get('[scope="rowgroup"]').text() === '项目中心 → BOM · BOM公共维护')!
      const apply = group.get<HTMLInputElement>('[aria-label="授权申请一级 BOM 料号"]')
      expect(apply.element.checked).toBe(granted)
      if (!granted) await apply.setValue(true)
      expect(group.get('[aria-label="申请一级 BOM 料号适用关系"]').text()).toBe(granted ? '不限项目分工' : designer)
      expect(group.get<HTMLInputElement>('[aria-label="授权维护 BOM 表头料号与关联数据"]').element.checked).toBe(false)
      expect(group.text()).not.toContain('本角色缺少')
      await apply.setValue(false)
      expect(apply.element.checked).toBe(false)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it.each([
    { previous: 'company', mode: designer, scope: 'MainDesigner' },
    { previous: 'MainDesigner', mode: '按项目分工限制', scope: 'role-project.assigned' },
    { previous: undefined, mode: designer, scope: 'MainDesigner' },
    { previous: undefined, mode: '按项目分工限制', scope: 'role-project.assigned' },
  ])('申请一级料号保存范围 $previous → $scope，撤销保存后重勾仅限主设计', async ({ previous, mode, scope }) => {
    vi.mocked(api.getAuthorization).mockResolvedValue(masterDirectory(previous))
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => JSON.parse(JSON.stringify(settings)))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    const save = async () => {
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      return vi.mocked(api.saveAuthorization).mock.lastCall![0].templates[0]!.grants
    }
    const toggle = () => wrapper.get<HTMLInputElement>('[aria-label="授权申请一级 BOM 料号"]')
    const relation = () => wrapper.get('[aria-label="申请一级 BOM 料号适用关系"]')
    try {
      await flushPromises()
      if (!previous) await toggle().setValue(true)
      await relation().trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      expect(dialog.findAll('input[type="radio"]')).toHaveLength(3)
      expect(dialog.find('input:checked').attributes('aria-label')).toBe(previous === 'company' ? '不限项目分工' : designer)
      expect(dialog.text()).not.toContain('历史规则')
      await dialog.get('[aria-label="' + mode + '"]').setValue(true)
      await flushPromises()
      if (previous) expect(api.previewAuthorizationScope).toHaveBeenCalledWith(
        expect.objectContaining({ permission: masterPermission, scopes: [scope] }), 'token', expect.anything())
      await dialog.get('[data-pdm-primary]').trigger('click')
      const grants = await save()
      expect(grants).toHaveLength(5)
      expect(grants).toContainEqual({ permission: masterPermission, scopes: [scope] })
      for (const permission of masterDependencies)
        expect(grants).toContainEqual({ permission, scopes: [previous || permission === 'project.view' ? 'company' : scope] })
      expect(relation().text()).toBe(mode)
      await toggle().setValue(false)
      expect((await save()).map(grant => grant.permission)).not.toContain(masterPermission)
      await toggle().setValue(true)
      expect(relation().text()).toBe(designer)
      expect(await save()).toContainEqual({ permission: masterPermission, scopes: ['MainDesigner'] })
      expect(relation().text()).toBe(designer)
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it('仅保留只读先展示增减和敏感项，取消无变化，应用后仅改草稿', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.grants.push({ permission: 'project.edit', scopes: ['company'] })
    directory.permissions.push({ code: 'project.sensitive.view', name: '查看敏感记录', module: '项目', sensitive: true, scope: 'project', isReadOnly: true })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      const preview = wrapper.get('[title="仅保留当前列表的只读权限"]')
      const checked = (name: string) => (wrapper.get(`[aria-label="授权${name}"]`).element as HTMLInputElement).checked
      await preview.trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      expect(dialog.text()).toContain('新增 1 项 · 取消 1 项 · 涉及敏感只读 1 项')
      expect(dialog.text()).toContain('查看敏感记录')
      expect(dialog.text()).toContain('编辑项目')
      expect(checked('编辑项目')).toBe(true)
      await dialog.findAll('button').find(button => button.text() === '取消')!.trigger('click')
      expect(checked('查看敏感记录')).toBe(false)
      await preview.trigger('click')
      await wrapper.get('[role="dialog"] [data-pdm-primary]').trigger('click')
      expect(checked('编辑项目')).toBe(false)
      expect(checked('查看敏感记录')).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('电气主管审核与终审归入我的待办，公司资格不带出项目或发布授权', async () => {
    const directory = fixture()
    directory.permissions.push(...['supervisor', 'final'].map(action => ({
      code: 'release.electrical.approve.' + action, name: action, module: '审批发布', sensitive: true, scope: 'company' as const,
      dependencies: [], action: 'edit' as const,
    })), { code:'release.view', name:'查看发布记录', module:'审批发布', sensitive:true, scope:'project' as const })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const group = wrapper.findAll('tbody').find(body => body.find('[scope="rowgroup"]').exists()
        && body.get('[scope="rowgroup"]').text() === '我的待办 · 电气 BOM 待办审批')!
      expect(group.findAll('td[data-label="操作"]')).toHaveLength(2)
      await group.get('[aria-label="授权审核本人待办的电气 BOM"]').setValue(true)
      expect((group.get('[aria-label="授权终审本人待办的电气 BOM"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('[aria-label="授权查看发布记录"]').element as HTMLInputElement).checked).toBe(false)
      expect(group.text()).not.toContain('按项目分工限制')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('电气专属发布目录独立分组，授权时仅补电气前置，不引入通用管理、机械或审批权限', async () => {
    const directory = fixture()
    const actions = ['view', 'create', 'edit', 'submit', 'withdraw', 'delete']
    const view = ['project.content.view', 'project.tab.release.view', 'bom.electrical.row.view']
    const write = ['release.electrical.view', 'project.content.write', 'bom.electrical.row.update']
    directory.permissions.push(...[...view, ...write.slice(1)].map(code => ({
      code, name: code, module: '项目', sensitive: true, scope: 'project' as const,
    })))
    directory.permissions.push(...actions.map(action => ({
      code: 'release.electrical.' + action, name: action, module: '审批发布', sensitive: true, scope: 'project' as const,
      dependencies: action === 'view' ? view : write, isReadOnly: action === 'view',
    })))
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const group = wrapper.findAll('tbody').find(body => body.find('[scope="rowgroup"]').exists()
        && body.get('[scope="rowgroup"]').text() === '项目中心 → 发布 · 电气件 BOM 发布')!
      expect(group.findAll('td[data-label="操作"]')).toHaveLength(6)
      await group.get('[aria-label="授权提交电气件 BOM 审批"]').setValue(true)
      expect((group.get('[aria-label="授权查看电气件 BOM 发布记录"]').element as HTMLInputElement).checked).toBe(true)
      expect(group.text()).not.toContain('本角色缺少')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('C3 仅本项目硬件工程师范围只读展示，不增加可选择的分工条件', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.grants[0]!.scopes = ['current-hardware']
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      expect(dialog.findAll('input')).toHaveLength(2)
      expect(dialog.text()).toContain('本人实际担任硬件工程师的项目')
      expect(dialog.text()).toContain('主项目分工不自动覆盖子项目')
      expect(api.previewAuthorizationScope).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('历史项目范围只读显示，预览切换影响并在版本失效后重试', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.grants[0]!.scopes = ['MainDesigner', 'current-designer']
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.previewAuthorizationScope).mockRejectedValueOnce(new PdmApiError('Conflict', 409)).mockResolvedValueOnce({
      added: [{ projectId: 'new', code: 'P0001' }], removed: [{ projectId: 'old', code: 'P0002' }],
    })
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      expect(wrapper.get('.authorization-permission-table').text()).toContain('本人被分配为设计人员的项目')
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      expect(dialog.findAll('input')).toHaveLength(2)
      expect(dialog.text()).toContain('主设计负责的项目')
      expect(api.previewAuthorizationScope).not.toHaveBeenCalled()
      await dialog.get('[aria-label="不限项目分工"]').setValue(true)
      await flushPromises()
      expect(dialog.text()).toContain('刷新权限中心')
      expect(dialog.get('[data-pdm-primary]').attributes('disabled')).toBeDefined()
      await dialog.findAll('button').find(button => button.text() === '重试')!.trigger('click')
      await flushPromises()
      expect(api.previewAuthorizationScope).toHaveBeenLastCalledWith({
        templateKey: 'reader', permission: 'project.view', scopes: ['company'], revision: 5,
      }, 'token', expect.any(AbortSignal))
      expect(dialog.text()).toContain('新增 1 个项目 P0001')
      expect(dialog.text()).toContain('减少 1 个项目 P0002')
      await dialog.get('[data-pdm-primary]').trigger('click')
      expect(wrapper.get('.authorization-permission-table').text()).not.toContain('历史规则')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('撤回范围选择时中止原预览，迟到结果不影响当前选择', async () => {
    let complete!: (value: api.AuthorizationScopePreview) => void
    vi.mocked(api.previewAuthorizationScope).mockImplementationOnce(() => new Promise(resolve => { complete = resolve }))
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      expect(dialog.get('[data-pdm-primary]').attributes('disabled')).toBeDefined()
      const signal = vi.mocked(api.previewAuthorizationScope).mock.calls[0]![2]
      expect(signal.aborted).toBe(false)
      await dialog.get('[aria-label="不限项目分工"]').setValue(true)
      expect(signal.aborted).toBe(true)
      complete({ added: [{ projectId: 'old', code: '过期项目' }], removed: [] })
      await flushPromises()
      expect(dialog.text()).not.toContain('过期项目')
      expect(dialog.get('[data-pdm-primary]').attributes('disabled')).toBeUndefined()
      expect(api.previewAuthorizationScope).toHaveBeenCalledTimes(1)
    } finally { wrapper.unmount() }
  })
  it('提示历史事业部范围和本角色缺少的业务组合权限，不自动补授', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'project.file.download', name: '下载项目文件', module: '项目文件', scope: 'project', sensitive: true },
      { code: 'project.content.download', name: '下载项目文件', module: '项目中心操作', scope: 'project', sensitive: true },
    )
    directory.settings.templates[0]!.grants.push({ permission: 'project.file.download', scopes: ['division-manager'] })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const table = wrapper.get('.authorization-permission-table').text()
      expect(table).toContain('本人主管或协管的执行单位及其下级单位负责的项目')
      expect(table).toContain('本角色缺少：允许项目资料下载（通用前置）')
      expect(table).not.toContain('补齐前置')
      expect(wrapper.findAll('button').find(b => b.text() === '保存生效')!.attributes('disabled')).toBeDefined()
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('授权发起立项不会联动预算，审批明确提示本人回避', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.projectAssignable = false
    directory.permissions.push(
      { code: 'project.application.submit', name: '发起立项申请', module: '立项申请', scope: 'system', sensitive: false },
      { code: 'project.application.approve', name: '审批立项申请', module: '立项申请', scope: 'system', sensitive: true },
      { code: 'project.application.budget.view', name: '查看立项预算', module: '立项申请', scope: 'system', sensitive: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="授权发起、撤回立项及补交合同"]').setValue(true)
      expect((wrapper.get('[aria-label="授权查看立项预算"]').element as HTMLInputElement).checked).toBe(false)
      expect(wrapper.text()).toContain('发起和补合同无需预算权限')
      expect(wrapper.text()).toContain('本人提交的申请不能自行批准或退回')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('费用审批复用目录的金额说明和申请查看前置，不联动项目写入或通用审批', async () => {
    const directory = fixture()
    const description = '仅在本人可签的当前节点查看该单金额并审批。其他单据和审批后的金额仍按实际费用查看权限显示。'
    directory.permissions.push(
      { code: 'project.expense.view', name: '查看费用申请', module: '费用申请', scope: 'project', sensitive: true },
      { code: 'project.expense.approve', name: '审批费用申请', module: '费用申请', scope: 'project', sensitive: true, description, dependencies: ['project.expense.view'] },
      { code: 'project.content.write', name: '项目写入', module: '项目中心操作', scope: 'project', sensitive: true },
      { code: 'approval.decide', name: '办理审批', module: '审批管理', scope: 'system', sensitive: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="授权审批费用申请"]').setValue(true)
      expect(wrapper.get('.authorization-permission-table').text()).toContain(description)
      expect(wrapper.get('.authorization-permission-table').text()).not.toContain('本角色缺少')
      expect((wrapper.get('[aria-label="授权查看费用申请"]').element as HTMLInputElement).checked).toBe(true)
      expect(wrapper.findAll('.authorization-permission-table input:checked')).toHaveLength(3)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('说明常驻可检索，并区分两项下载和两类 BOM', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'project.content.download', name: '下载项目文件', module: '项目中心操作', sensitive: false },
      { code: 'project.file.download', name: '下载项目文件', module: '项目文件', sensitive: false },
      { code: 'bom.mechanical.row.view', name: '查看明细', module: '标准件／非标件BOM', sensitive: false },
      { code: 'bom.electrical.row.view', name: '查看明细', module: '电气件BOM', sensitive: false },
      { code: 'example.view', name: '查看记录', module: '其他', description: '仅可查看本人创建的记录。', sensitive: false },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const search = wrapper.get('[aria-label="搜索权限"]')
      const table = wrapper.get('.authorization-permission-table')
      await search.setValue('下载项目文件')
      expect(table.text()).toContain('允许项目资料下载（通用前置）')
      expect(table.text()).toContain('下载文件页签中的原件')
      await search.setValue('查看明细')
      expect(table.text()).toContain('查看标准件及非标件 BOM 明细')
      expect(table.text()).toContain('查看电气件 BOM 明细')
      await search.setValue('本人创建')
      expect(table.get('[data-label="说明"]').text()).toContain('仅可查看本人创建的记录。')
    } finally { wrapper.unmount() }
  })
  it('分工权限独立展示，项目经理旧范围只读，新增六项计划权限默认按项目分工', async () => {
    const directory = fixture()
    const actions = ['create', 'update', 'progress', 'stage', 'reuse', 'schedule']
    for (const action of actions) directory.permissions.push({ code: 'project.plan.' + action, name: '计划' + action, module: '项目计划', sensitive: true, scope: 'project' })
    for (const code of ['project.staffing.manage', 'project.designer.assign', 'project.phase-owners.manage', 'project.staffing.child.assign', 'project.staffing.custom.assign'])
      directory.permissions.push({ code, name: code, module: '项目分工', sensitive: true, scope: 'project' })
    directory.settings.templates[0]!.grants.push({ permission: 'project.staffing.manage', scopes: ['project-manager'] })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      for (const label of ['分配子项目负责人', '分配自定义岗位', '分配项目阶段负责人']) {
        await wrapper.get('[aria-label="授权' + label + '"]').setValue(true)
      }
      expect((wrapper.get('[aria-label="授权分配设计人员"]').element as HTMLInputElement).checked).toBe(false)
      for (const action of actions) {
        const label = action === 'update' ? '编辑计划内容及节假日' : action === 'stage' ? '调整项目执行状态' : '计划' + action
        await wrapper.get('[aria-label="授权' + label + '"]').setValue(true)
        expect(wrapper.get('[aria-label="' + label + '适用关系"]').text()).toContain('按项目分工限制')
      }
      await wrapper.get('[aria-label="配置主项目经理、协同经理及主设计适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      expect(dialog.text()).toContain('本人担任项目经理或协同项目经理的当前项目')
      expect(dialog.findAll('input')).toHaveLength(2)
      expect(api.previewAuthorizationScope).not.toHaveBeenCalled()
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('分配设计人员显示现有适用关系并提供范围编辑', async () => {
    const directory = fixture()
    const code = 'project.designer.assign'
    directory.permissions.push({ code, name: '分配设计人员', module: '项目分工', sensitive: true, scope: 'project' })
    directory.settings.templates[0]!.grants.push({ permission: code, scopes: ['MainDesigner', 'current-designer'] })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const row = wrapper.findAll('tr').find(item => item.find('[aria-label="授权分配设计人员"]').exists())!
      expect(row.find('[aria-label="分配设计人员适用关系"]').exists()).toBe(true)
      expect(row.get('[data-label="适用关系"]').text()).not.toBe('仅主设计')
      expect(wrapper.find('[aria-label="查看项目清单及基本信息适用关系"]').exists()).toBe(true)
    } finally { wrapper.unmount() }
  })
  it.each([true, false])('铭牌分项补选同范围前置权限，修复已有授权：%s', async repair => {
    const directory = fixture()
    const base = 'project.nameplate.edit'
    const execution = 'project.nameplate.execution.edit'
    const hardware = 'project.nameplate.hardware.edit'
    const write = 'project.content.write'
    const information = 'project.tab.information.view'
    const permissions = [
      [base, '维护项目铭牌', '项目内容'], [execution, '维护铭牌机械信息', '项目铭牌'],
      [hardware, '维护和确认铭牌电气信息', '项目铭牌'], [write, '允许项目业务操作', '项目内容'],
      [information, '查看信息页签', '项目信息'], ['nameplate.template.manage', '维护铭牌模板', '项目内容'],
    ]
    directory.permissions.push(...permissions.map(([code, name, module]) => ({ code: code!, name: name!, module: module!, sensitive: true, scope: 'project' as const })))
    if (repair) directory.settings.templates[0]!.grants.push({ permission: execution, scopes: ['current-designer'] })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => settings)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const group = wrapper.findAll('tbody').find(tbody => tbody.find('[scope="rowgroup"]').exists()
        && tbody.get('[scope="rowgroup"]').text() === '项目中心 → 信息 · 项目铭牌')!
      expect(group.findAll('td[data-label="操作"]').map(cell => cell.text())).toEqual([
        '允许编辑铭牌（共用前置）', '填写铭牌机械参数', '填写电气参数并确认发布铭牌', '维护铭牌模板',
      ])
      if (repair) {
        expect(group.text()).toContain('本角色缺少：允许编辑铭牌（共用前置）')
        await group.findAll('button').find(button => button.text() === '补齐前置')!.trigger('click')
      } else await group.get('[aria-label="授权填写电气参数并确认发布铭牌"]').setValue(true)
      expect((group.get('[aria-label="授权允许编辑铭牌（共用前置）"]').element as HTMLInputElement).checked).toBe(true)
      expect(group.text()).not.toContain('本角色缺少')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      const grants = vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]!.grants ?? []
      const scopes = repair ? ['current-designer'] : ['role-project.assigned']
      expect(grants).toEqual(expect.arrayContaining([base, write, information, repair ? execution : hardware].map(permission => ({ permission, scopes }))))
      expect(grants.some(grant => grant.permission === (repair ? hardware : execution) || grant.permission === 'nameplate.template.manage')).toBe(false)
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it('项目权限在不限分工与按分工限制之间互斥，完成前可取消', async () => {
    const directory = fixture()
    directory.roleProjectPositions = [{ key: 'design-lead', name: '主设计', isActive: true }]
    directory.settings.templates[0]!.projectPositionKeys = ['design-lead']
    directory.scopes = { ...directory.scopes, MainManager: '主项目经理', ChildManager: '子项目经理', MainDesigner: '主设计', 'company:local': '仅限当前公司' }
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      const unrestricted = dialog.get('[aria-label="不限项目分工"]')
      expect((unrestricted.element as HTMLInputElement).checked).toBe(true)
      expect(dialog.find('[aria-label="本人负责的项目"]').exists()).toBe(false)
      expect(dialog.text()).not.toContain('仅限当前公司')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      await flushPromises()
      expect(dialog.findAll('fieldset legend').map(legend => legend.text())).toEqual(['适用范围'])
      expect(dialog.find('[aria-label="负责的主项目或子项目"]').exists()).toBe(false)
      const complete = dialog.findAll('button').find(button => button.text() === '完成')!
      expect(complete.attributes('disabled')).toBeUndefined()
      await dialog.findAll('button').find(button => button.text() === '取消')!.trigger('click')
      expect(wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').text()).toBe('不限项目分工')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('角色未对应具体项目岗位也能选择独立的项目分工限制', async () => {
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      expect(wrapper.get('[aria-label="按项目分工限制"]').attributes('disabled')).toBeUndefined()
      await wrapper.get('[aria-label="按项目分工限制"]').setValue(true)
      expect(wrapper.get('[role="dialog"]').text()).toContain('仅适用于本人实际承担分工的项目。')
    } finally { wrapper.unmount() }
  })
  it('只提交独立范围，不使用角色的推荐岗位或修改岗位配置', async () => {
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
      expect(wrapper.find('.authorization-role-positions').exists()).toBe(false)
      await wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').trigger('click')
      const dialog = wrapper.get('[role="dialog"]')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      await flushPromises()
      expect(dialog.find('details').exists()).toBe(false)
      expect(dialog.find('[aria-label="销售经理"]').exists()).toBe(false)
      expect(dialog.get('button.pdm-danger-action').text()).toBe('取消')
      const complete = dialog.get('button[data-pdm-primary]')
      expect(complete.attributes('disabled')).toBeUndefined()
      await complete.trigger('click')
      expect(wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]').text()).toBe('按项目分工限制')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]).toMatchObject({
        grants: [{ permission: 'project.view', scopes: ['role-project.assigned'] }],
      })
      expect(vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]?.projectPositionKeys).toBeUndefined()
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it('旧适用关系只显示一个标签，确认其他权限时保留旧范围', async () => {
    const directory = fixture()
    const coverage = ['role-project.main-and-children', 'role-project.direct', 'division-manager']
    directory.roleProjectPositions = [
      { key: 'design-lead', name: '主设计', isActive: true },
      { key: 'designer', name: '设计人员', isActive: true },
      { key: 'project-manager', name: '项目经理（含协同）', isActive: true },
    ]
    const role = directory.settings.templates[0]!
    role.name = '机械工程师'
    role.projectPositionKeys = ['design-lead', 'designer']
    role.grants = [{ permission: 'project.view', scopes: ['company'] }, { permission: 'project.edit', scopes: coverage }]
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => settings)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      expect(wrapper.find('.authorization-role-positions').exists()).toBe(false)
      const relation = wrapper.get('[aria-label="查看项目清单及基本信息适用关系"]')
      expect(wrapper.get('[aria-label="编辑项目适用关系"]').text()).toBe('按项目分工限制')
      const save = wrapper.findAll('button').find(button => button.text() === '保存生效')!
      await wrapper.get('[aria-label="编辑项目适用关系"]').trigger('click')
      let dialog = wrapper.get('[role="dialog"]')
      expect(dialog.findAll('input[type="radio"]').map(input => input.attributes('aria-label')))
        .toEqual(['不限项目分工', '按项目分工限制'])
      expect(dialog.text()).not.toContain('高级条件')
      expect(dialog.find('[aria-label="我管理的事业部项目"]').exists()).toBe(false)
      expect(dialog.findAll('fieldset legend').map(legend => legend.text())).toEqual(['适用范围'])
      expect(dialog.findAll('input[type="checkbox"]')).toHaveLength(0)
      await dialog.get('button[data-pdm-primary]').trigger('click')
      expect(save.attributes('disabled')).toBeDefined()
      await relation.trigger('click')
      dialog = wrapper.get('[role="dialog"]')
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      await dialog.get('button.pdm-danger-action').trigger('click')
      expect(save.attributes('disabled')).toBeDefined()

      await relation.trigger('click')
      dialog = wrapper.get('[role="dialog"]')
      expect((dialog.get('[aria-label="不限项目分工"]').element as HTMLInputElement).checked).toBe(true)
      await dialog.get('[aria-label="按项目分工限制"]').setValue(true)
      await flushPromises()
      await dialog.get('button[data-pdm-primary]').trigger('click')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await save.trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]).toMatchObject({
        projectPositionKeys: ['design-lead', 'designer'],
        grants: [{ permission: 'project.view', scopes: ['role-project.assigned'] }, { permission: 'project.edit', scopes: coverage }],
      })
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it.each([true, false])('新授权存档图档默认选择独立的项目分工范围，已有岗位配置：%s', async hasPosition => {
    const directory = fixture()
    directory.roleProjectPositions = [{ key: 'designer', name: '设计人员', isActive: true }]
    if (hasPosition) directory.settings.templates[0]!.projectPositionKeys = ['designer']
    directory.permissions.push({ code: 'document.archive', name: '存档图档', module: '项目图档', sensitive: true, scope: 'project', dependencies: ['project.view'] })
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="授权存档图档"]').setValue(true)
      expect(wrapper.get('[aria-label="存档图档适用关系"]').text()).toBe('按项目分工限制')
      await wrapper.get('[aria-label="存档图档适用关系"]').trigger('click')
      expect((wrapper.get('[aria-label="按项目分工限制"]').element as HTMLInputElement).checked).toBe(true)
      expect(wrapper.get('[role="dialog"]').findAll('input[type="radio"]')).toHaveLength(2)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })
  it('新勾选和全选应用建议范围，已授权的项目操作及跨项目审批沿用各自范围', async () => {
    const directory = fixture()
    const role = directory.settings.templates[0]!
    role.grants.push({ permission: 'project.contact.edit', scopes: ['company'] })
    directory.permissions.push(
      { code: 'project.contact.edit', name: '维护客户及发货信息', module: '项目内容', scope: 'project', sensitive: true },
      { code: 'project.file.recycle', name: '回收项目文件', module: '项目文件', scope: 'project', sensitive: false },
      { code: 'release.submit', name: '提交发布包', module: '审批发布', scope: 'project', sensitive: false },
      { code: 'approval.decide', name: '处理业务审批', module: '审批发布', scope: 'project', sensitive: true },
      { code: 'project.plan-template.manage', name: '维护系统计划模板', module: '项目计划', scope: 'project', sensitive: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => settings)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const findRow = (label: string) => wrapper.findAll('tr').find(row => row.find(`[aria-label="授权${label}"]`).exists())!
      expect(findRow('回收项目文件').text()).toContain('勾选时默认按项目分工限制')
      expect(findRow('办理通用业务审批节点').text()).not.toContain('勾选时默认按项目分工限制')
      await wrapper.get('[aria-label="授权回收项目文件"]').setValue(true)
      expect(wrapper.get('[aria-label="回收项目文件适用关系"]').text()).toBe('按项目分工限制')
      await wrapper.findAll('button').find(button => button.text() === '全选')!.trigger('click')
      expect(wrapper.get('[aria-label="提交发布包适用关系"]').text()).toBe('按项目分工限制')
      expect(wrapper.get('[aria-label="编辑客户、收发货与销售联系人适用关系"]').text()).toBe('不限项目分工')
      expect(wrapper.get('[aria-label="办理通用业务审批节点适用关系"]').text()).toBe('不限项目分工')
      expect(wrapper.get('[aria-label="维护共用项目计划模板适用关系"]').text()).toBe('不限项目分工')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      const grants = vi.mocked(api.saveAuthorization).mock.lastCall?.[0].templates[0]?.grants
      expect(grants).toEqual(expect.arrayContaining([
        { permission: 'project.file.recycle', scopes: ['role-project.assigned'] },
        { permission: 'release.submit', scopes: ['role-project.assigned'] },
        { permission: 'project.contact.edit', scopes: ['company'] },
        { permission: 'approval.decide', scopes: ['company'] },
      ]))
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })
  it('为项目模板手动勾选场地分配不会附带公司的场地查看权限', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'workshop.assign', name: '分配及释放装配场地', module: '装配场地', sensitive: true, scope: 'project', dependencies: ['workshop.view', 'project.view'] },
      { code: 'workshop.view', name: '查看装配场地', module: '装配场地', sensitive: true, scope: 'company', isReadOnly: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="授权分配及释放装配场地"]').setValue(true)
      expect(wrapper.get<HTMLInputElement>('[aria-label="授权分配及释放装配场地"]').element.checked).toBe(true)
      expect(wrapper.get<HTMLInputElement>('[aria-label="授权查看装配场地"]').element.checked).toBe(false)
      expect(wrapper.get('.authorization-permission-table').text()).toContain('本角色缺少：查看装配场地')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('装配场地首行查看，分配与布局管理分开授权，撤销查看会移除两项操作', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.projectAssignable = false
    directory.permissions.push(
      { code: 'workshop.assign', name: '分配及释放装配场地', module: '装配场地', sensitive: true, scope: 'project', dependencies: ['workshop.view', 'project.view'] },
      { code: 'workshop.manage', name: '管理装配场地布局', module: '装配场地', sensitive: true, scope: 'company', dependencies: ['workshop.view'] },
      { code: 'workshop.view', name: '查看装配场地', module: '装配场地', sensitive: true, scope: 'company', isReadOnly: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      await navigation.findAll('button').find(button => button.get('span').text() === '装配场地')!.trigger('click')
      const table = wrapper.get('.authorization-permission-table')
      expect(table.get('tbody tr').text()).toContain('查看装配场地')
      expect(table.get('[scope="rowgroup"]').text()).toBe('场地操作')
      const view = table.get<HTMLInputElement>('[aria-label="授权查看装配场地"]')
      const assign = table.get<HTMLInputElement>('[aria-label="授权分配及释放装配场地"]')
      const manage = table.get<HTMLInputElement>('[aria-label="授权管理装配场地布局"]')
      expect(view.element.checked).toBe(false)
      await assign.setValue(true)
      expect(view.element.checked).toBe(true)
      expect(manage.element.checked).toBe(false)
      await manage.setValue(true)
      await view.setValue(false)
      expect(assign.element.checked).toBe(false)
      expect(manage.element.checked).toBe(false)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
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
      expect(table.find('[aria-label="授权调整项目奖金计提比例"]').exists()).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('父导航下先显示子分类标题，再显示该子分类的查看权限和业务分组', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'standard-library.view', name: '查看标准库', module: '标准库', sensitive: false, isReadOnly: true },
      { code: 'standard-library.manage', name: '管理标准库', module: '标准库', sensitive: true },
      { code: 'stock.view', name: '查看常备物料', module: '常备物料', sensitive: false, isReadOnly: true },
      { code: 'stock.manage', name: '维护常备物料', module: '常备物料', sensitive: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      await navigation.findAll('button').find(button => button.get('span').text() === '标准物料')!.trigger('click')
      const table = wrapper.get('.authorization-permission-table')
      const stockGroup = table.findAll('tbody').find(group => group.find('[aria-label="授权查看常备物料及库存规划"]').exists())!
      expect(stockGroup.get('tr:first-child th').text()).toBe('标准物料 → 常备件')
      expect((stockGroup.element.nextElementSibling as HTMLElement).textContent).toContain('维护常备物料')
      await navigation.findAll('button').find(button => button.get('span').text() === '常备件')!.trigger('click')
      expect(table.find('[aria-label="授权查看标准库"]').exists()).toBe(false)
      expect(table.find('[aria-label="授权查看常备物料及库存规划"]').exists()).toBe(true)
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
      expect(row.get('[data-label="说明"]').findAll('small')).toHaveLength(1)
      expect(row.get('[data-label="敏感操作"]').text()).toBe('敏感操作')
      expect(table.find('[aria-label="授权使用项目经理工作台视角"]').exists()).toBe(false)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('在工时管理的说明列显示三项管理权限的人员范围、操作及共同授权条件', async () => {
    const directory = fixture()
    directory.permissions.push(
      { code: 'work-hours.manage.company', name: '管理公司工时', module: '工时管理', sensitive: true, scope: 'system' },
      { code: 'work-hours.manage.department', name: '管理本部门工时', module: '工时管理', sensitive: true, scope: 'system' },
      { code: 'work-hours.roster.manage', name: '按所属事业部处理工时', module: '工时管理', sensitive: true, scope: 'system' },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const navigation = wrapper.get('[aria-label="权限分类"]')
      await navigation.findAll('button').find(button => button.get('span').text() === '工时管理')!.trigger('click')
      const descriptions = new Map(wrapper.findAll('.authorization-permission-table tbody tr').flatMap(row => {
        const name = row.find('[data-label="操作"]')
        return name.exists() ? [[name.text(), row.get('[data-label="说明"]').text()]] : []
      }))
      expect(descriptions.get('代管全公司人员工时')).toContain('当前公司人员，含未分配部门的人员')
      expect(descriptions.get('代管授权部门及下级工时')).toContain('本人所属、负责（含协同负责）或另行获授权的部门及其下级部门')
      expect(descriptions.get('将部门工时代管扩大到事业部')).toContain('须同时授予「代管授权部门及下级工时」才生效')
      expect(descriptions.get('将部门工时代管扩大到事业部')).toContain('所属事业部及其下级部门')
      for (const description of descriptions.values()) {
        expect(description).toContain('代更正')
        expect(description).toContain('暂停提醒')
        expect(description).not.toContain('敏感操作')
      }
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
      expect(table.text()).toContain('查看立项结算明细及奖金估算')
      const search = wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]')
      await search.setValue('查看立项申请金额')
      expect(table.find('[aria-label="授权查看初始预算与初始工时费用"]').exists()).toBe(true)
      await search.setValue('剩余工时费用')
      expect(table.find('[aria-label="授权查看项目实际金额与工时明细"]').exists()).toBe(true)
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
      await wrapper.get('[aria-label="授权查看项目清单及基本信息"]').setValue(false)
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
      await flushPromises(); expect(wrapper.get('[aria-label="授权查看项目清单及基本信息"]').attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').find(button => button.text() === '全选')!.attributes('disabled')).toBeDefined()
      expect(wrapper.findAll('button').find(button => button.text() === '仅保留只读')!.attributes('disabled')).toBeDefined()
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
      expect(wrapper.find('[aria-label="授权查看常备物料及库存规划"]').exists()).toBe(false)
      await wrapper.get('[aria-label="授权查看费用申请"]').setValue(true)
      expect(category('预算').text()).toContain('1/2')
      const search = wrapper.get('[aria-label="权限模块"] [aria-label="搜索权限"]')
      expect(wrapper.findAll('[aria-label="搜索权限"]')).toHaveLength(1)
      await search.setValue('标准物料 → 常备件')
      expect(wrapper.find('[aria-label="授权查看常备物料及库存规划"]').exists()).toBe(true)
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
