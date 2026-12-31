import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import UserSettings from '../src/components/UserSettings.vue'
import type { OrganizationDirectory, RolePermissionDirectory, UserManagementAccess } from '../src/types'
import { listUserAccountOperations, PdmApiError, readUserManagementAccess, setCompanyPasswordChangeSchedule } from '../src/api'
import { userAccountPermissions } from '../src/navigationAccess'

vi.mock('../src/api', async importOriginal => ({ ...await importOriginal<typeof import('../src/api')>(), listUserAccountOperations: vi.fn(), readUserManagementAccess: vi.fn(), setCompanyPasswordChangeSchedule: vi.fn() }))

const directory: OrganizationDirectory = {
  organizations: [{ id: 'org-1', name: '昆山阿普顿自动化系统有限公司', projectCompanyCode: '7', modelCompanyCode: 'AK', crmCompanyName: '', isActive: true, currentProjectSequence: 1, currentSerialSequence: 1 }],
  units: [{ id: 'unit-1', organizationId: 'org-1', code: 'DESIGN', name: '设计部', kind: 'BusinessDivision', canManufacture: true, isActive: true, sortOrder: 1 }],
  memberships: [{ unitId: 'unit-1', username: 'engineer', isPrimary: true }],
  managers: [],
  users: [{ username: 'engineer', displayName: '设计工程师', role: 'Engineer', isActive: true }],
}

const roles: RolePermissionDirectory = {
  permissions: [{ code: 'project.view', name: '查看项目', module: '项目管理', sensitive: false }],
  roles: [
    { role: 'Engineer', name: '工程师', description: '设计岗位', baseRole: 'Engineer', isSystem: true, isSystemAdministrator: false, permissions: ['project.view'], userCount: 1 },
    { role: 'PlanningManager', name: '计划管理', description: '项目计划', baseRole: 'PlanningManager', isSystem: true, isSystemAdministrator: false, permissions: ['project.view'], userCount: 1 },
    { role: 'Administrator', name: '系统管理员', description: '系统管理', baseRole: 'Administrator', isSystem: true, isSystemAdministrator: true, permissions: ['project.view'], userCount: 1 },
    { role: 'platform_admin', name: '平台管理员', description: '平台设置', baseRole: 'PlatformAdministrator', isSystem: true, isSystemAdministrator: true, permissions: ['project.view'], userCount: 1 },
    { role: 'developer', name: '开发者', description: '全部权限', baseRole: 'Administrator', isSystem: true, isSystemAdministrator: true, permissions: ['project.view'], userCount: 1 },
  ],
}

describe('UserSettings', () => {
  function accessFor(companyId: string): UserManagementAccess {
    return { companyId, canCreateAccount: true, manageableCompanyIds: [companyId], adjustableScopeCompanyIds: [],
      assignableRoleCodes: ['Engineer', 'PlanningManager'], accounts: ['engineer', 'unused'].map(username => ({
      username, canViewAccount: true, canEditAccount: true, canResetPassword: true, canEditMemberships: true,
    })) }
  }
  beforeEach(() => {
    vi.mocked(readUserManagementAccess).mockReset().mockImplementation(async (_, companyId) => accessFor(companyId))
    vi.mocked(listUserAccountOperations).mockReset().mockResolvedValue([])
  })
  function mountForAccess(input = directory) {
    return mount(UserSettings, {
      attachTo: document.body,
      props: {
        token: 'test-session', directory: input, roleDirectory: roles, activeOrganizationId: 'org-1',
        permissions: ['settings.organization.manage', 'system.role.view', 'system.role.edit'],
        currentUsername: 'operator', pending: false,
        onSaveUser: vi.fn(), onResetPassword: vi.fn(), onDeactivateUser: vi.fn(), onDeleteUser: vi.fn(),
        onSaveOrganization: vi.fn(), onSaveUnit: vi.fn(), onUpdateMemberships: vi.fn(), onUpdateManagers: vi.fn(),
        onSaveRolePermissions: vi.fn(), onCreateRole: vi.fn(), onDeleteRole: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
  }

  it('公司改密默认关闭，确认后保存，取消时只清除待改要求', async () => {
    const status = { version: 0, accountCount: 6, pendingCount: 0 }
    vi.mocked(readUserManagementAccess).mockResolvedValue({ ...accessFor('org-1'), passwordChangeSchedule: status })
    const save = vi.mocked(setCompanyPasswordChangeSchedule).mockReset()
      .mockResolvedValueOnce({ ...status, version: 1, pendingCount: 6 })
      .mockResolvedValueOnce({ ...status, version: 2 })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    const wrapper = mountForAccess()
    try {
      await flushPromises()
      const checkbox = wrapper.get('input[type="checkbox"]').element as HTMLInputElement
      expect(checkbox.checked).toBe(false)
      checkbox.click()
      await flushPromises()
      expect(save).not.toHaveBeenCalled()
      expect(checkbox.checked).toBe(false)

      checkbox.click()
      await flushPromises()
      expect(save).toHaveBeenLastCalledWith('test-session', 'org-1', true, 0)
      expect(wrapper.text()).toContain('待改 6')
      expect(checkbox.checked).toBe(true)

      checkbox.click()
      await flushPromises()
      expect(save).toHaveBeenLastCalledWith('test-session', 'org-1', false, 1)
      expect(checkbox.checked).toBe(false)
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('使用用户清单中的中文角色名，角色目录未就绪时仍可按角色名称查找', async () => {
    const target = { ...directory.users[0], companyId: 'org-1', role: 'GeneralManager', roles: ['GeneralManager', 'SalesManager'] }
    const access = accessFor('org-1')
    access.accounts[0]!.roleNames = ['总经理', '销售经理']
    vi.mocked(readUserManagementAccess).mockResolvedValue(access)
    const wrapper = mountForAccess({ ...directory, users: [target] })
    await wrapper.setProps({ roleDirectory: { permissions: [], roles: [] } })
    await flushPromises()
    const roleCell = () => wrapper.get('.user-directory tbody tr td:nth-child(3)')
    expect(roleCell().text()).toBe('总经理、销售经理')
    await wrapper.get('input[aria-label="搜索用户"]').setValue('销售经理')
    expect(roleCell().text()).toBe('总经理、销售经理')
    wrapper.unmount()
  })

  it('编辑已有用户时完整显示全部已选角色并可逐项移除', async () => {
    const selected = ['Engineer', 'PlanningManager', 'role-a', 'role-b', 'role-c']
    const extra = [{ role: 'role-a', name: '标准化工程师' }, { role: 'role-b', name: '售前工程师' }, { role: 'role-c', name: '机械部门项目核对负责人' }]
    const names = ['工程师', '计划管理', ...extra.map(role => role.name)]
    vi.mocked(readUserManagementAccess).mockResolvedValue({ ...accessFor('org-1'), assignableRoleCodes: selected })
    const wrapper = mountForAccess({ ...directory, users: [{ ...directory.users[0]!, companyId: 'org-1', roles: selected }] })
    try {
      await wrapper.setProps({ roleDirectory: { ...roles, roles: [...roles.roles, ...extra.map(role => ({ ...roles.roles[0]!, ...role }))] } })
      await flushPromises()
      expect(wrapper.get('.user-role-names').text()).toBe(names.join('、'))
      await wrapper.findAll('.user-directory button').find(button => button.text() === '编辑')!.trigger('click')
      await flushPromises()
      const dialog = document.body.querySelector('.el-dialog')!
      const tags = () => [...dialog.querySelectorAll('.el-select__selection .el-tag')].map(tag => tag.textContent?.trim())
      expect(tags()).toEqual(names)
      dialog.querySelector('.el-select__selection .el-tag__close')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
      await flushPromises()
      expect(tags()).toEqual(names.slice(1))
      expect(wrapper.props('onSaveUser')).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('按服务端逐目标结果展示按钮和可分配角色，并响应用户维护权限撤销', async () => {
    const revoked = { ...directory.users[0], role: 'developer', roles: ['developer'], companyId: 'org-1' }
    const custom = { ...revoked, username: 'custom', displayName: '自定义角色测试', role: 'custom-maintainer', roles: ['custom-maintainer'] }
    const access = accessFor('org-1')
    access.assignableRoleCodes = ['developer', 'PlanningManager']
    access.accounts = [
      { username: 'ENGINEER', canViewAccount: true, canEditAccount: true, canEditMemberships: true, canResetPassword: false },
      { username: 'custom', canViewAccount: true, canEditAccount: false, canEditMemberships: false, canResetPassword: false },
    ]
    vi.mocked(readUserManagementAccess).mockResolvedValue(access)
    const wrapper = mountForAccess({ ...directory, users: [revoked, custom] })
    await flushPromises()
    const rows = wrapper.findAll('.user-directory tbody tr')
    expect(rows[0].findAll('button').map(button => button.text())).toEqual(['编辑', '组织关系'])
    expect(rows[1].findAll('button')).toHaveLength(0)
    await rows[0].get('button').trigger('click')
    await flushPromises()
    expect(wrapper.findAllComponents({ name: 'ElOption' }).map(option => option.props('value'))).toEqual(['PlanningManager', 'developer'])
    vi.mocked(readUserManagementAccess).mockResolvedValue({ ...accessFor('org-1'), accounts: [], canCreateAccount: false, assignableRoleCodes: [] })
    window.dispatchEvent(new Event('pdm-authorization-changed'))
    await flushPromises()
    expect(wrapper.findAll('.user-directory tbody tr')).toHaveLength(0)
    expect(wrapper.findAll('button').some(button => button.text() === '新建用户')).toBe(false)
    expect(wrapper.getComponent({ name: 'ElDialog' }).props('modelValue')).toBe(false)
    expect(wrapper.props('onSaveUser')).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('维护目录不可用或旧公司回包迟到时不展示旧授权，重试后恢复', async () => {
    let finish!: (access: UserManagementAccess) => void
    vi.mocked(readUserManagementAccess).mockRejectedValueOnce(new PdmApiError('找不到接口', 404))
      .mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
    const foreign = { ...directory.users[0], username: 'foreign', companyId: 'org-2', displayName: '乙公司人员' }
    const wrapper = mountForAccess({ ...directory, users: [...directory.users, foreign] })
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toContain('请更新服务后重试')
    expect(wrapper.findAll('.user-directory tbody tr')).toHaveLength(0)
    await wrapper.get('[role="alert"] button').trigger('click')
    const oldSignal = vi.mocked(readUserManagementAccess).mock.calls.at(-1)![2]
    const otherAccess = accessFor('org-2')
    otherAccess.accounts[0].username = 'foreign'
    vi.mocked(readUserManagementAccess).mockResolvedValueOnce(otherAccess)
    await wrapper.setProps({ activeOrganizationId: 'org-2' })
    await flushPromises()
    expect(oldSignal.aborted).toBe(true)
    finish(accessFor('org-1'))
    await flushPromises()
    const rows = wrapper.findAll('.user-directory tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0].text()).toContain('乙公司人员')
    expect(rows[0].text()).not.toContain('设计工程师')
    wrapper.unmount()
  })

  it('编辑普通资料保留先前跨公司范围，改换目标公司时重新读取可分配角色', async () => {
    const secondary = { ...directory.organizations[0], id: 'org-2', name: '测试乙公司' }
    const user = { ...directory.users[0], companyId: 'org-1', crossCompanyView: true, accessibleCompanyIds: ['org-2'] }
    const wrapper = mountForAccess({ ...directory, organizations: [...directory.organizations, secondary], users: [user] })
    await flushPromises()
    const row = wrapper.get('.user-directory tbody tr')
    await row.get('button').trigger('click')
    await flushPromises()
    const save = Array.from(document.body.querySelectorAll<HTMLButtonElement>('.el-dialog button')).find(button => button.textContent?.trim() === '保存')!
    save.click()
    await flushPromises()
    expect(wrapper.props('onSaveUser')).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'org-1', crossCompanyView: true, accessibleCompanyIds: ['org-2'],
    }), false)
    vi.mocked(readUserManagementAccess).mockImplementation(async (_, companyId) => ({
      ...accessFor(companyId), manageableCompanyIds: ['org-1', 'org-2'], adjustableScopeCompanyIds: ['org-2'],
    }))
    await wrapper.setProps({ platformAdministrator: true, permissions: [...wrapper.props('permissions'), 'system.platform.manage'] })
    await flushPromises()
    await wrapper.findAll('.user-directory button').find(button => button.text() === '新建用户')!.trigger('click')
    await flushPromises()
    const roleSelect = wrapper.findAllComponents({ name:'ElSelect' })[0]
    await roleSelect.vm.$emit('update:modelValue', ['Engineer'])
    const select = Array.from(document.body.querySelectorAll<HTMLSelectElement>('.el-dialog select')).find(el => [...el.options].some(option => option.value === 'org-2'))!
    vi.mocked(readUserManagementAccess).mockResolvedValueOnce({
      ...accessFor('org-2'), accounts: [], assignableRoleCodes: ['PlanningManager'],
    })
    select.value = 'org-2'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await flushPromises()
    expect(readUserManagementAccess).toHaveBeenLastCalledWith('test-session', 'org-2', expect.any(AbortSignal), true)
    expect(wrapper.findAllComponents({ name: 'ElOption' }).some(option => option.props('value') === 'Engineer')).toBe(false)
    expect(roleSelect.props('modelValue')).toEqual(['Engineer'])
    expect(document.body.textContent).toContain('请移除当前公司不可分配的角色（工程师）')
    const currentSave = Array.from(document.body.querySelectorAll<HTMLButtonElement>('.el-dialog button')).find(button => button.textContent?.trim() === '保存')!
    expect(currentSave.disabled).toBe(true)
    await roleSelect.vm.$emit('update:modelValue', ['PlanningManager'])
    await flushPromises()
    expect(currentSave.disabled).toBe(false)
    wrapper.unmount()
  })

  it('按逐公司授权提供选项，保存获准的增量时保留无权调整的既有公司', async () => {
    const company = (id: string, name: string) => ({ ...directory.organizations[0], id, name })
    const user = { ...directory.users[0], companyId: 'org-1', crossCompanyView: true, accessibleCompanyIds: ['org-3'] }
    const access = { ...accessFor('org-1'), manageableCompanyIds: ['org-1', 'org-2'], adjustableScopeCompanyIds: ['org-2'] }
    vi.mocked(readUserManagementAccess).mockResolvedValue(access)
    const wrapper = mountForAccess({ ...directory, organizations: [...directory.organizations,
      company('org-2', '可调整公司'), company('org-3', '须保留公司'), company('org-4', '仅目录可见公司')], users:[user] })
    await wrapper.setProps({ platformAdministrator:true })
    await flushPromises()
    await wrapper.get('.user-directory tbody tr button').trigger('click')
    await flushPromises()
    const home = Array.from(document.body.querySelectorAll<HTMLSelectElement>('.el-dialog select')).find(el =>
      [...el.options].some(option => option.value === 'org-1'))!
    expect([...home.options].map(option=>option.value)).toEqual(['org-1', 'org-2'])
    const scope = wrapper.findAllComponents({name:'ElSelect'}).find(select => select.props('modelValue')?.includes('org-3'))!
    expect(scope.findComponent({name:'ElOption'}).exists()).toBe(true)
    expect(scope.findAllComponents({name:'ElOption'}).map(option => [option.props('value'),option.props('disabled')]))
      .toEqual([['org-2',false],['org-3',true]])
    await scope.vm.$emit('update:modelValue',['org-2'])
    await flushPromises()
    expect(scope.props('modelValue')).toEqual(['org-3','org-2'])
    const save = Array.from(document.body.querySelectorAll<HTMLButtonElement>('.el-dialog button')).find(btn=>btn.textContent?.trim()==='保存')!
    save.click(); await flushPromises()
    expect(wrapper.props('onSaveUser')).toHaveBeenCalledWith(expect.objectContaining({ accessibleCompanyIds:['org-3','org-2'] }),false)
    wrapper.unmount()
  })
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = '' })

  it('在一个页面提供用户、权限中心和组织关系，并可创建用户', async () => {
    const saveUser = vi.fn().mockResolvedValue({ username: 'new-user', displayName: '新用户', role: 'Engineer', isActive: true })
    const wrapper = mount(UserSettings, {
      attachTo: document.body,
      props: {
        directory,
        roleDirectory: roles,
        activeOrganizationId: 'org-1',
        token: 'local-test-token',
        permissions: ['settings.organization.manage', 'system.role.view', 'system.role.edit'],
        currentUsername: 'admin',
        pending: false,
        onSaveUser: saveUser,
        onResetPassword: vi.fn(),
        onDeactivateUser: vi.fn(),
        onDeleteUser: vi.fn(),
        onSaveOrganization: vi.fn(),
        onSaveUnit: vi.fn(),
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: vi.fn(),
        onSaveRolePermissions: vi.fn(),
        onCreateRole: vi.fn(),
        onDeleteRole: vi.fn(),
      },
      slots: { permissions: '<section aria-label="权限中心">角色管理</section>' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    expect(wrapper.find('.pdm-pagebar').exists()).toBe(false)
    expect(wrapper.get('[aria-label="当前公司主体"]').text()).toContain('昆山阿普顿自动化系统有限公司')
    expect(wrapper.get('[aria-label="用户设置功能"]').text()).toContain('用户权限中心组织关系公司管理')
    expect(wrapper.get('[aria-label="用户列表"]').text()).toContain('工程师')
    expect(wrapper.get('[aria-label="用户列表"]').text()).toContain('设计部')
    const otherCompany = { ...directory.organizations[0], id: 'org-2', name: '测试公司二' }
    const secondary = { ...directory.units[0], id: 'unit-2', name: '技术组', parentUnitId: 'unit-1' }
    const external = { ...directory.units[0], id: 'unit-3', name: '外部设计部', organizationId: otherCompany.id }
    await wrapper.setProps({ directory: {
      ...directory, organizations: [...directory.organizations, otherCompany], units: [...directory.units, secondary, external],
      memberships: [
        { ...directory.memberships[0], username: 'ENGINEER' },
        { unitId: secondary.id, username: 'Engineer', isPrimary: false },
        { unitId: external.id, username: 'engineer', isPrimary: true },
      ],
    } })
    const departmentCells = () => wrapper.get('.user-directory tbody tr').findAll('td').slice(4, 6).map(cell => cell.attributes('title'))
    expect(departmentCells()).toEqual(['设计部', '设计部 / 技术组'])
    await wrapper.setProps({ activeOrganizationId: otherCompany.id })
    await flushPromises()
    expect(departmentCells()).toEqual(['外部设计部', ''])
    await wrapper.setProps({ directory, activeOrganizationId: 'org-1' })
    await flushPromises()
    expect(departmentCells()).toEqual(['设计部', ''])
    const userHeaders = () => wrapper.findAll('.user-directory th').map(cell => cell.text())
    expect(userHeaders().slice(0, 2)).toEqual(['账号', '姓名'])
    expect(wrapper.findAll('.user-directory tbody td').slice(0, 2).map(cell => cell.text())).toEqual(['engineer', '设计工程师'])
    await wrapper.setProps({ permissions: ['system.role.view'] })
    await flushPromises()
    expect(userHeaders()).not.toContain('账号')
    expect(wrapper.get('.user-directory tbody td').text()).toBe('设计工程师')
    await wrapper.setProps({ permissions: ['settings.organization.manage', 'system.role.view', 'system.role.edit'] })

    await wrapper.findAll('button').find(button => button.text() === '权限中心')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('[aria-label="当前公司主体"]').exists()).toBe(false)
    expect(wrapper.get('[aria-label="权限中心"]').text()).toBe('角色管理')
    await wrapper.findAll('button').find(button => button.text() === '用户')!.trigger('click')
    await flushPromises()

    await wrapper.findAll('button').find(button => button.text() === '新建用户')!.trigger('click')
    await flushPromises()
    const dialog = document.body.querySelector('.el-dialog')!
    const roleSelect = wrapper.findAllComponents({ name: 'ElSelect' })[0]
    expect(roleSelect.props('multiple')).toBe(true)
    expect(roleSelect.props('modelValue')).toEqual([])
    await roleSelect.vm.$emit('update:modelValue', ['Engineer', 'PlanningManager'])
    const inputs = Array.from(dialog.querySelectorAll<HTMLInputElement>('input'))
    inputs[0].value = 'new-user'; inputs[0].dispatchEvent(new Event('input'))
    inputs[1].value = '新用户'; inputs[1].dispatchEvent(new Event('input'))
    const password = dialog.querySelector<HTMLInputElement>('input[type="password"]')!
    password.value = 'FirstPass123'
    password.dispatchEvent(new Event('input'))
    const save = Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存')!
    save.click()
    await flushPromises()

    expect(saveUser).toHaveBeenCalledWith(expect.objectContaining({ username: 'new-user', displayName: '新用户', role: 'Engineer', roles: ['Engineer', 'PlanningManager'], password: 'FirstPass123' }), true)
  })

  it('停用账号可清除归属，删除确认列出预检所核对的部门', async () => {
    const user = { ...directory.users[0], isActive: false, companyId: 'org-1' }
    const access = accessFor('org-1')
    access.accounts[0]!.canEditMemberships = false
    access.accounts[0]!.canClearMemberships = true
    vi.mocked(readUserManagementAccess).mockResolvedValue(access)
    vi.mocked(listUserAccountOperations).mockImplementation(async (_token, check, _signal, username) => [{
      ...user, canDeactivate: false, canDelete: Boolean(username), canCheckDelete: check && !username,
      deleteMemberships: username ? [{ unitId: 'unit-1', name: '设计部' }] : [],
    }])
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockReturnValue(Promise.resolve('confirm') as ReturnType<typeof ElMessageBox.confirm>)
    const update = vi.fn().mockResolvedValue({ ...directory, memberships: [] })
    const remove = vi.fn().mockResolvedValue(undefined)
    const wrapper = mountForAccess({ ...directory, users: [user] })
    await wrapper.setProps({
      permissions: [...wrapper.props('permissions'), userAccountPermissions.delete],
      onUpdateMemberships: update,
      onDeleteUser: remove,
    })
    try {
      await flushPromises()
      await wrapper.get('.user-status-actions .pdm-danger-action').trigger('click')
      await flushPromises()
      expect(confirm).toHaveBeenCalledWith(expect.stringContaining('设计部'), '删除用户', expect.objectContaining({ confirmButtonText: '解除并删除' }))
      expect(remove).toHaveBeenCalledWith('engineer', ['unit-1'])
      expect(listUserAccountOperations).toHaveBeenCalledWith('test-session', true, expect.any(AbortSignal), 'engineer')
      await wrapper.findAll('.user-directory tbody button').find(button => button.text() === '组织关系')!.trigger('click')
      await flushPromises()
      const clear = Array.from(document.querySelectorAll<HTMLButtonElement>('.el-dialog button'))
        .find(button => button.textContent?.trim() === '清除部门归属')!
      expect(clear.disabled).toBe(false)
      clear.click()
      await flushPromises()
      expect(update).toHaveBeenCalledWith('engineer', [], null)
    } finally {
      wrapper.unmount()
      confirm.mockRestore()
    }
  })

  it('在状态列按授权和账号引用提供停用与删除，并在确认后提交', async () => {
    const accounts = [
      { ...directory.users[0], companyId: 'org-1', canDeactivate: true, canDelete: false, deleteReason: '用户已被组织关系引用。' },
      { username: 'unused', displayName: '待清理账号', role: 'Engineer', companyId: 'org-1', isActive: false, canDeactivate: false, canDelete: true },
    ]
    let finishReferenceCheck!: (result: typeof accounts) => void
    const referenceCheck = new Promise<typeof accounts>(resolve => { finishReferenceCheck = resolve })
    vi.mocked(listUserAccountOperations).mockImplementation((_token, checkDeleteReferences) => checkDeleteReferences
      ? referenceCheck
      : Promise.resolve(accounts.map(account => ({ ...account, canDelete: false, deleteReason: undefined }))))
    const deactivate = vi.fn().mockResolvedValue(undefined)
    const remove = vi.fn().mockResolvedValue(undefined)
    const confirmed = Promise.resolve('confirm') as ReturnType<typeof ElMessageBox.confirm>
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockReturnValue(confirmed)
    const wrapper = mount(UserSettings, {
      props: {
        directory: { ...directory, users: accounts }, roleDirectory: roles, activeOrganizationId: 'org-1',
        token: 'local-test-token', permissions: [userAccountPermissions.deactivate, userAccountPermissions.delete],
        currentUsername: 'admin', pending: false, onDeactivateUser: deactivate, onDeleteUser: remove,
        onSaveUser: vi.fn(), onResetPassword: vi.fn(), onSaveOrganization: vi.fn(), onSaveUnit: vi.fn(),
        onUpdateMemberships: vi.fn(), onUpdateManagers: vi.fn(), onSaveRolePermissions: vi.fn(),
        onCreateRole: vi.fn(), onDeleteRole: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    const [referenced, unused] = wrapper.findAll('.user-status-actions')
    expect(referenced.get('button').text()).toBe('停用')
    expect(unused.findAll('button')).toHaveLength(0)
    expect(wrapper.get('.user-delete-check').text()).toBe('检查删除引用…')
    expect(listUserAccountOperations).toHaveBeenCalledWith('local-test-token', false, expect.any(AbortSignal))
    expect(listUserAccountOperations).toHaveBeenCalledWith('local-test-token', true, expect.any(AbortSignal))
    finishReferenceCheck(accounts)
    await flushPromises()
    expect(wrapper.find('.user-delete-check').exists()).toBe(false)
    expect(referenced.get('button.pdm-danger-action').attributes('disabled')).toBeDefined()
    expect(referenced.get('[title]').attributes('title')).toBe('用户已被组织关系引用。')
    await referenced.get('button:not(.pdm-danger-action)').trigger('click')
    await flushPromises()
    expect(deactivate).not.toHaveBeenCalled()
    await referenced.get('button:not(.pdm-danger-action)').trigger('click')
    await flushPromises()
    expect(deactivate).toHaveBeenCalledWith('engineer')
    expect(unused.findAll('button')).toHaveLength(1)
    await unused.get('button').trigger('click')
    await flushPromises()
    expect(confirm).toHaveBeenLastCalledWith(expect.stringContaining('待清理账号'), '删除用户', expect.any(Object))
    expect(remove).toHaveBeenCalledWith('unused')

    const reads = vi.mocked(listUserAccountOperations).mock.calls
    const readsBeforePermissionChange = reads.length
    await wrapper.setProps({ permissions: [userAccountPermissions.deactivate] })
    await flushPromises()
    expect(reads.slice(readsBeforePermissionChange).map(([, checkDeleteReferences]) => checkDeleteReferences)).toEqual([false])
    expect(wrapper.find('.user-delete-check').exists()).toBe(false)
    await wrapper.setProps({ permissions: ['system.role.view'] })
    expect(wrapper.findAll('.user-status-actions button')).toHaveLength(0)
    expect(vi.mocked(listUserAccountOperations).mock.calls[0][2].aborted).toBe(true)
    wrapper.unmount()
  })
})
