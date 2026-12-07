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

  it('全选只加入当前查询和分类的权限并沿用前置权限草稿', async () => {
    const directory = fixture()
    const role = directory.settings.templates[0]!
    role.grants[0]!.scopes = ['division-manager']
    directory.permissions.push(
      { code: 'production.direct.view', name: '查看当前生产批次', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['project.view'] },
      { code: 'production.direct.edit', name: '维护当前生产批次', module: '生产跟踪', scope: 'project', sensitive: true, dependencies: ['production.direct.view'] },
      { code: 'production.history.view', name: '查看历史生产批次', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true },
      { code: 'material.current.view', name: '查看当前料品', module: '料品管理', scope: 'project', sensitive: false, isReadOnly: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      await wrapper.get('[aria-label="权限分类"]').findAll('button').find(item => item.get('span').text() === '制造中心')!.trigger('click')
      await wrapper.get('[aria-label="搜索权限"]').setValue('当前')
      await button('全选').trigger('click')
      expect((wrapper.get('[aria-label="授权维护当前生产批次"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('[aria-label="授权查看当前生产批次"]').element as HTMLInputElement).checked).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await button('全选').trigger('click')
      await button('保存生效').trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.calls[0]![0]).toMatchObject({ revision: 5, templates: [{ grants: [
        { permission: 'project.view', scopes: ['division-manager'] },
        { permission: 'production.direct.view', scopes: ['company'] },
        { permission: 'production.direct.edit', scopes: ['company'] },
      ] }] })
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('只读全选替换可见授权，保留筛选外权限和外公司固定范围', async () => {
    const directory = fixture()
    const own = 'company:11111111-1111-1111-1111-111111111111'
    const foreign = 'company:22222222-2222-2222-2222-222222222222'
    directory.editableCompanyScope = own
    directory.settings.templates[0]!.grants.push(
      { permission: 'project.edit', scopes: ['division-manager'] },
      { permission: 'operations.visible.edit', scopes: ['division-manager'] },
      { permission: 'operations.foreign.edit', scopes: [own, foreign] },
    )
    directory.permissions.push(
      { code: 'operations.change', name: '修改配置', module: '生产跟踪', scope: 'project', sensitive: true },
      { code: 'operations.visible.edit', name: '维护生产批次状态', module: '生产跟踪', scope: 'project', sensitive: true },
      { code: 'operations.foreign.edit', name: '维护生产批次范围', module: '生产跟踪', scope: 'project', sensitive: true },
      { code: 'operations.dependency.view', name: '查看上游状态', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['operations.change'] },
      { code: 'operations.blocked.view', name: '查看生产批次风险', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['operations.dependency.view'] },
      { code: 'operations.local-dependency.view', name: '查看生产批次审查', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['operations.visible.edit'] },
      { code: 'operations.allowed.view', name: '查看生产批次跟踪', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['project.edit'] },
      { code: 'operations.hidden.view', name: '查看基础状态', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true },
      { code: 'operations.basic.view', name: '查看生产批次状态', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['operations.hidden.view'] },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const warning = vi.spyOn(ElMessage, 'warning')
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      await wrapper.get('[aria-label="搜索权限"]').setValue('生产批次')
      expect((wrapper.get('[aria-label="授权维护生产批次状态"]').element as HTMLInputElement).checked).toBe(true)
      await button('只读全选').trigger('click')
      expect((wrapper.get('[aria-label="授权维护生产批次状态"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('[aria-label="授权查看生产批次风险"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('[aria-label="授权查看生产批次审查"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('[aria-label="授权查看生产批次跟踪"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('[aria-label="授权查看生产批次状态"]').element as HTMLInputElement).checked).toBe(true)
      expect(warning.mock.calls.some(([message]) => message.includes('前置') && message.includes('生效'))).toBe(true)
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await button('保存生效').trigger('click')
      await flushPromises()
      const grants = vi.mocked(api.saveAuthorization).mock.calls[0]![0].templates[0]!.grants
      expect(Object.fromEntries(grants.map(grant => [grant.permission, grant.scopes]))).toEqual({
        'project.view': ['company'], 'project.edit': ['division-manager'], 'operations.foreign.edit': [foreign],
        'operations.blocked.view': ['company'], 'operations.dependency.view': ['company'],
        'operations.local-dependency.view': ['company'], 'operations.allowed.view': ['company'],
        'operations.basic.view': ['company'], 'operations.hidden.view': ['company'],
      })
    } finally { wrapper.unmount(); confirm.mockRestore(); warning.mockRestore() }
  })

  it('清空只修改当前分类和搜索内的可编辑草稿授权', async () => {
    const directory = fixture()
    const own = 'company:11111111-1111-1111-1111-111111111111'
    const foreign = 'company:22222222-2222-2222-2222-222222222222'
    directory.editableCompanyScope = own
    directory.scopes[own] = '仅限当前公司'
    directory.scopes[foreign] = '已保留的其他公司范围'
    directory.permissions.push(
      { code: 'production.current.view', name: '查看当前生产批次', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true },
      { code: 'production.current.edit', name: '维护当前生产批次', module: '生产跟踪', scope: 'project', sensitive: true },
      { code: 'production.current.foreign', name: '维护当前批次范围', module: '生产跟踪', scope: 'project', sensitive: true },
      { code: 'production.history.view', name: '查看历史生产批次', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true, dependencies: ['production.current.view'] },
      { code: 'material.current.view', name: '查看当前料品', module: '料品管理', scope: 'project', sensitive: false, isReadOnly: true },
    )
    directory.settings.templates[0]!.grants.push(
      { permission: 'production.current.view', scopes: ['division-manager'] },
      { permission: 'production.current.edit', scopes: ['company'] },
      { permission: 'production.current.foreign', scopes: [own, foreign] },
      { permission: 'production.history.view', scopes: ['company'] },
      { permission: 'material.current.view', scopes: ['company'] },
    )
    const otherRole = { ...directory.settings.templates[0]!, key: 'other', name: '其他角色' }
    directory.settings.templates.push(otherRole)
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      await wrapper.get('[aria-label="权限分类"]').findAll('button').find(item => item.get('span').text() === '制造中心')!.trigger('click')
      await wrapper.get('[aria-label="搜索权限"]').setValue('当前')
      const fixedScopes = () => wrapper.get('[aria-label="维护当前批次范围适用关系"]').attributes('title')?.split('、')
      await button('清空').trigger('click')
      expect((wrapper.get('[aria-label="授权查看当前生产批次"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('[aria-label="授权维护当前生产批次"]').element as HTMLInputElement).checked).toBe(false)
      expect(fixedScopes()).toEqual(['已保留的其他公司范围'])
      await button('全选').trigger('click')
      expect(fixedScopes()?.sort()).toEqual(['仅限当前公司', '已保留的其他公司范围'].sort())
      await button('清空').trigger('click')
      expect(fixedScopes()).toEqual(['已保留的其他公司范围'])
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await button('保存生效').trigger('click')
      await flushPromises()
      const [saved, token] = vi.mocked(api.saveAuthorization).mock.calls[0]!
      expect(saved.revision).toBe(5)
      expect(token).toBe('token')
      expect(saved.templates[0]!.grants).toEqual([
        { permission: 'project.view', scopes: ['company'] },
        { permission: 'production.current.foreign', scopes: [foreign] },
        { permission: 'production.history.view', scopes: ['company'] },
        { permission: 'material.current.view', scopes: ['company'] },
      ])
      expect(saved.templates[1]).toEqual(otherRole)
      expect((wrapper.get('[aria-label="授权查看当前生产批次"]').element as HTMLInputElement).checked).toBe(false)
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('空适用关系显示未授权并可重新勾选', async () => {
    const directory = fixture()
    directory.settings.templates[0]!.grants[0]!.scopes = []
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const view = wrapper.get('[aria-label="授权查看项目"]')
      expect((view.element as HTMLInputElement).checked).toBe(false)
      await view.setValue(true)
      expect((view.element as HTMLInputElement).checked).toBe(true)
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.calls[0]![0].templates[0]!.grants).toEqual([
        { permission: 'project.view', scopes: ['company'] },
      ])
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('批量勾选保留外公司范围并阻止项目角色获得公司级权限', async () => {
    const directory = fixture()
    directory.editableCompanyScope = 'company:11111111-1111-1111-1111-111111111111'
    directory.settings.templates[0]!.grants[0]!.scopes = ['company:22222222-2222-2222-2222-222222222222']
    directory.permissions.push(
      { code: 'company.manage', name: '维护公司操作', module: '生产跟踪', scope: 'system', sensitive: true },
      { code: 'production.safe.view', name: '查看本项目状态', module: '生产跟踪', scope: 'project', sensitive: false, isReadOnly: true },
    )
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      await button('全选').trigger('click')
      expect((wrapper.get('[aria-label="授权编辑项目"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('[aria-label="授权维护公司操作"]').element as HTMLInputElement).checked).toBe(false)
      await button('保存生效').trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.calls[0]![0].templates[0]!.grants).toEqual([
        { permission: 'project.view', scopes: ['company:22222222-2222-2222-2222-222222222222'] },
        { permission: 'production.safe.view', scopes: ['company'] },
      ])
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('管理立项预算自动授权并保留事业部负责人范围', async () => {
    const directory = fixture()
    const view = 'project.application.budget.view'
    const edit = 'project.application.budget.edit'
    const relationship = 'company-division-manager'
    directory.scopes[relationship] = '当前公司事业部负责人及协同负责人'
    directory.permissions.push(
      { code: view, name: '查看立项预算', module: '立项申请', sensitive: true, scope: 'system', isReadOnly: true },
      { code: edit, name: '维护立项预算', module: '立项申请', sensitive: true, scope: 'system', dependencies: [view] },
    )
    directory.settings.templates.push({ key: 'automatic', name: '立项预算 · 事业部负责人', description: '', roleCode: null, isActive: true, automaticRelationship: relationship, grants: [] })
    directory.defaultRoleGrants = [{ permission: 'project.view', scopes: ['company'] }]
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const roles = wrapper.get('[aria-label="角色列表"]')
      await roles.findAll('button').find(button => button.text() === '立项预算 · 事业部负责人')!.trigger('click')
      expect(wrapper.get('[aria-label="权限设置"]').text()).toContain('任职自动生效')
      expect(wrapper.find('[aria-label="授权查看项目"]').exists()).toBe(false)
      await wrapper.findAll('button').find(button => button.text() === '全选')!.trigger('click')
      expect((wrapper.get('[aria-label="授权维护立项预算"]').element as HTMLInputElement).checked).toBe(true)
      await wrapper.findAll('button').find(button => button.text() === '只读全选')!.trigger('click')
      expect((wrapper.get('[aria-label="授权查看立项预算"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('[aria-label="授权维护立项预算"]').element as HTMLInputElement).checked).toBe(false)
      await wrapper.findAll('button').find(button => button.text() === '清空')!.trigger('click')
      expect((wrapper.get('[aria-label="授权查看立项预算"]').element as HTMLInputElement).checked).toBe(false)
      await wrapper.get('[aria-label="授权维护立项预算"]').setValue(true)
      expect((wrapper.get('[aria-label="授权查看立项预算"]').element as HTMLInputElement).checked).toBe(true)
      await wrapper.findAll('button').find(button => button.text() === '保存生效')!.trigger('click')
      await flushPromises()
      const saved = vi.mocked(api.saveAuthorization).mock.calls[0]![0].templates.find(role => role.key === 'automatic')!
      expect(saved.grants).toHaveLength(2)
      expect(saved.grants).toEqual(expect.arrayContaining([{ permission: view, scopes: [relationship] }, { permission: edit, scopes: [relationship] }]))
      await wrapper.findAll('button').find(button => button.text() === '人员授权')!.trigger('click')
      await wrapper.get('[aria-label="人员列表"] button').trigger('click')
      expect(wrapper.get('[aria-label="授权明细"]').findAll('option').map(option => option.text())).not.toContain(saved.name)
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it.each([
    { key: 'budget', name: '立项预算 · 事业部负责人', roleCode: null, automaticRelationship: 'company-division-manager' },
    { key: 'reviewer', name: '审图员', roleCode: 'DrawingReviewer' },
  ])('仅按服务端名单允许删除旧角色 $name', async retiredRole => {
    const directory = fixture()
    const protectedRole = { key: 'platform', name: '平台管理员', roleCode: 'platform_admin' }
    directory.settings.templates.push(...[retiredRole, protectedRole].map(role => ({
      ...role, description: '', isActive: true, grants: [],
    })))
    directory.removableLegacyRoleKeys = [retiredRole.key]
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: 6 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, {
      props: { token: 'token', companyId: 'company', roles: [
        { role: 'platform_admin', isSystem: true, userCount: 0 },
        { role: 'DrawingReviewer', isSystem: true, userCount: 0 },
      ] },
      global: { plugins: [ElementPlus] },
    })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      await button(protectedRole.name).trigger('click')
      expect(button('删除角色').attributes('disabled')).toBeDefined()
      await button(retiredRole.name).trigger('click')
      expect(button('删除角色').attributes('disabled')).toBeUndefined()
      await button('删除角色').trigger('click')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      await button('保存生效').trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.calls[0]![0].templates.map(role => role.key))
        .toEqual(['reader', protectedRole.key])
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('按角色名称拼音展示并保持筛选顺序', async () => {
    const directory = fixture()
    const role = directory.settings.templates[0]!
    directory.settings.templates = ['系统管理员', '机械经理', '标准化主管', '标准化工程师']
      .map((name, index) => ({ ...role, key: String(index), name }))
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const list = wrapper.get('[aria-label="角色列表"]')
      const names = () => list.findAll('.authorization-pick > span').map(label => label.text())
      expect(names()).toEqual(['标准化工程师', '标准化主管', '机械经理', '系统管理员'])
      expect(list.get('[aria-pressed="true"]').text()).toBe('系统管理员')
      await list.get('[aria-label="搜索角色"]').setValue('标准化')
      expect(names()).toEqual(['标准化工程师', '标准化主管'])
      expect(api.saveAuthorization).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('管理分类并按分类筛选，删除分类后保留角色和权限', async () => {
    const directory = fixture()
    directory.settings.roleCategories = [{ id: 'management', name: '管理' }]
    const role = directory.settings.templates[0]!
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: settings.revision + 1 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      const groups = () => wrapper.get('[aria-label="角色列表"]')
      const save = async () => {
        await button('保存生效').trigger('click')
        await flushPromises()
      }
      await button('分类维护').trigger('click')
      await wrapper.get('[aria-label="分类名称 1"]').setValue('经营管理')
      await button('新增分类').trigger('click')
      await wrapper.get('[aria-label="分类名称 2"]').setValue('交付')
      await button('应用到草稿').trigger('click')
      expect(api.saveAuthorization).not.toHaveBeenCalled()
      const newCategory = wrapper.findAll('option').find(item => item.text() === '交付')!.attributes('value')!
      await wrapper.get('[aria-label="角色分类"]').setValue(newCategory)
      await save()
      expect(groups().get('[aria-label="交付"]').text()).toContain(role.name)
      await wrapper.get('[aria-label="筛选角色分类"]').setValue('management')
      expect(groups().text()).toContain('没有符合条件的角色')
      await wrapper.get('[aria-label="筛选角色分类"]').setValue(newCategory)
      expect(groups().text()).toContain(role.name)
      await button('分类维护').trigger('click')
      await wrapper.get('[aria-label="删除分类 交付"]').trigger('click')
      await button('应用到草稿').trigger('click')
      await save()
      const saved = vi.mocked(api.saveAuthorization).mock.lastCall![0]
      expect(saved.roleCategories).toEqual([{ id: 'management', name: '经营管理' }])
      expect(saved.templates).toEqual([{ ...role, categoryId: null }])
      expect(groups().get('[aria-label="未分类"]').text()).toContain(role.name)
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })

  it('在分类维护中批量加入角色，可撤销草稿后重新加入并保存', async () => {
    const directory = fixture()
    directory.settings.roleCategories = [{ id: 'management', name: '管理' }, { id: 'production', name: '生产' }]
    const reader = { ...directory.settings.templates[0]!, roleCode: 'reader' }
    const engineer = { ...reader, key: 'engineer', name: '机械工程师', roleCode: 'engineer', categoryId: 'management' }
    const manager = { ...reader, key: 'manager', name: '生产经理', roleCode: 'manager', categoryId: 'production' }
    directory.settings.templates = [reader, engineer, manager]
    vi.mocked(api.getAuthorization).mockResolvedValue(directory)
    vi.mocked(api.saveAuthorization).mockImplementation(async settings => ({ ...settings, revision: settings.revision + 1 }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mount(PermissionCenter, { props: { token: 'token', companyId: 'company' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    try {
      await flushPromises()
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
      const roles = wrapper.get('[aria-label="角色列表"]')
      const group = (label: string) => roles.get(`[role="group"][aria-label="${label}"]`)
      const stageRoles = async () => {
        await button('分类维护').trigger('click')
        await wrapper.get('[aria-label="添加角色到生产"]').trigger('click')
        await wrapper.get('[aria-label="选择角色 项目查阅"]').setValue(true)
        await wrapper.get('[aria-label="选择角色 机械工程师"]').setValue(true)
        await button('加入分类').trigger('click')
        expect(group('管理').text()).toContain(engineer.name)
        await button('应用到草稿').trigger('click')
        expect(group('生产').text()).toContain(reader.name)
        expect(group('生产').text()).toContain(engineer.name)
        expect(group('生产').text()).toContain(manager.name)
        expect(api.saveAuthorization).not.toHaveBeenCalled()
      }

      await stageRoles()
      await button('撤销修改').trigger('click')
      expect(group('管理').text()).toContain(engineer.name)
      expect(group('未分类').text()).toContain(reader.name)
      expect(group('生产').text()).toContain(manager.name)

      await stageRoles()
      await button('保存生效').trigger('click')
      await flushPromises()
      expect(vi.mocked(api.saveAuthorization).mock.lastCall![0].templates)
        .toEqual([{ ...reader, categoryId: 'production' }, { ...engineer, categoryId: 'production' }, manager])
    } finally { wrapper.unmount(); confirm.mockRestore() }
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
