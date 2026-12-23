import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import OrganizationSettings from '../src/components/OrganizationSettings.vue'
import { readOrganizationUnitDeletionReadiness } from '../src/organizationUnitDeletionApi'
import { activeCompanyKey } from '../src/plmStorage'
import type { OrganizationDirectory, OrganizationUnitDeletionReadiness } from '../src/types'

vi.mock('../src/organizationUnitDeletionApi', () => ({ readOrganizationUnitDeletionReadiness: vi.fn() }))
const readDeletion = vi.mocked(readOrganizationUnitDeletionReadiness)

const directory: OrganizationDirectory = {
  organizations: [
    { id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', projectCompanyCode: '7', modelCompanyCode: 'AK', crmCompanyName: '昆山阿普顿自动化系统有限公司', isActive: true, currentProjectSequence: 1, currentSerialSequence: 1 },
    { id: 'org-gz', name: '广州阿普顿自动化系统有限公司', projectCompanyCode: '3', modelCompanyCode: 'AG', crmCompanyName: '广州阿普顿自动化系统有限公司', isActive: true, currentProjectSequence: 1, currentSerialSequence: 1 },
  ],
  units: [
    { id: 'ks-division', organizationId: 'org-ks', code: 'KS-AUTO', name: '昆山自动化事业部', kind: 'BusinessDivision', canManufacture: true, isActive: true, sortOrder: 1 },
    { id: 'ks-department', organizationId: 'org-ks', parentUnitId: 'ks-division', code: 'KS-AUTO-DESIGN', name: '昆山设计部', kind: 'Department', canManufacture: false, isActive: true, sortOrder: 1 },
    { id: 'ks-other', organizationId: 'org-ks', code: 'KS-OTHER', name: '昆山其他部门', kind: 'BusinessDivision', canManufacture: false, isActive: true, sortOrder: 2 },
    { id: 'gz-division', organizationId: 'org-gz', code: 'GZ-AUTO', name: '广州自动化事业部', kind: 'BusinessDivision', canManufacture: true, isActive: true, sortOrder: 1 },
  ],
  memberships: [
    { unitId: 'ks-department', username: 'ks-user', isPrimary: true },
    { unitId: 'ks-other', username: 'existing-user', isPrimary: true },
    { unitId: 'gz-division', username: 'gz-user', isPrimary: true },
  ],
  managers: [{ unitId: 'ks-division', primaryManager: 'ks-user', collaborativeManagers: [] }],
  users: [
    { username: 'ks-user', displayName: '昆山设计员', role: 'Engineer', isActive: true, companyId: 'org-ks' },
    { username: 'gz-user', displayName: '广州设计员', role: 'Engineer', isActive: true, companyId: 'org-gz' },
    { username: 'new-user', displayName: '待分配人员', role: 'Engineer', isActive: true, companyId: 'org-ks' },
    { username: 'existing-user', displayName: '已分配人员', role: 'Engineer', isActive: true, companyId: 'org-ks' },
  ],
}

function buttonByText(wrapper: ReturnType<typeof mount>, text: string) {
  const button = wrapper.findAll('button').find(item => item.text().trim() === text)
  if (!button) throw new Error(`Button not found: ${text}`)
  return button
}

function dialogButton(text: string) {
  const button = [...document.body.querySelectorAll<HTMLButtonElement>('.el-dialog button')].find(item => item.textContent?.trim() === text)
  if (!button) throw new Error(`Dialog button not found: ${text}`)
  return button
}

function mountMembershipPanel(overrides: Partial<InstanceType<typeof OrganizationSettings>['$props']> = {}) {
  return mount(OrganizationSettings, {
    attachTo: document.body,
    props: {
      directory, activeCompanyId: 'org-ks', pending: false, canEditUserMemberships: () => true,
      onSaveOrganization: vi.fn(), onSaveUnit: vi.fn(), onUpdateMemberships: vi.fn(), onUpdateManagers: vi.fn(),
      ...overrides,
    },
    global: { plugins: [ElementPlus] },
  })
}

describe('OrganizationSettings', () => {
  beforeEach(() => { localStorage.clear(); readDeletion.mockReset() })
  afterEach(() => { document.body.innerHTML = '' })

  it('组织树仅给一级部门名称加底色，成员和负责人使用纯文字，保留公司标识', async () => {
    const wrapper = mountMembershipPanel()
    await flushPromises()
    expect(wrapper.get('.org-tree-panel').text()).toContain('昆山自动化事业部')
    expect(wrapper.findAll('.org-tree-node .pdm-department-name').map(label => label.text()))
      .toEqual(['昆山自动化事业部', '昆山其他部门'])
    expect(wrapper.get('.org-tree-panel').text()).toContain('昆山设计部')
    expect(wrapper.get('.org-tree-panel h2').text()).toBe('昆山阿普顿自动化系统有限公司')
    expect(wrapper.find('.org-company-root').exists()).toBe(false)
    expect(wrapper.get('.org-table-scroll').text()).toContain('昆山设计员')
    expect(wrapper.find('.pdm-company-name .pdm-person-initial').exists()).toBe(true)
    expect(wrapper.get('.org-table-scroll').find('.pdm-person-initial, .pdm-department-name').exists()).toBe(false)
    await buttonByText(wrapper, '设置负责人').trigger('click')
    await flushPromises()
    expect(document.querySelector('.el-dialog .pdm-user-select')?.textContent).toContain('昆山设计员')
    expect(document.querySelector('.pdm-user-select .pdm-person-initial, .el-select-dropdown .pdm-person-initial')).toBeNull()
    wrapper.unmount()
  })

  it('显示阻止删除的服务端引用和处理办法，不对仍有人员的组织提交删除', async () => {
    readDeletion.mockResolvedValue({ unitId: 'ks-division', unitName: '昆山自动化事业部', canDelete: false, blockers: [
      { code: 'members', label: '人员组织关系', count: 2 }, { code: 'authorization', label: '权限中心部门授权', count: 1 },
    ] })
    const remove = vi.fn()
    const wrapper = mountMembershipPanel({ token: 'test', canDeleteUnit: true, onDeleteUnit: remove })
    await buttonByText(wrapper, '删除组织').trigger('click')
    await flushPromises()
    expect(readDeletion).toHaveBeenCalledExactlyOnceWith('ks-division', 'test', expect.any(AbortSignal))
    const dialog = document.body.querySelector('.org-deletion')!
    expect(dialog.textContent).toContain('人员组织关系（2）')
    expect(dialog.textContent).toContain('设置归属')
    expect(dialog.textContent).toContain('权限中心部门授权（1）')
    expect(dialog.textContent).toContain('取消启用')
    expect(document.body.querySelector('.el-dialog button.pdm-danger-action')).toBeNull()
    expect(remove).not.toHaveBeenCalled()
    dialogButton('取消').click()
    await flushPromises()
    expect(document.body.querySelector('.org-deletion')).toBeNull()
    wrapper.unmount()
  })

  it('取消跨公司当前检查，忽略旧结果，撤销权限或查看未分配人员时不显示入口', async () => {
    let deliver!: (result: OrganizationUnitDeletionReadiness) => void
    readDeletion.mockImplementationOnce(() => new Promise(resolve => { deliver = resolve }))
    const remove = vi.fn()
    const wrapper = mountMembershipPanel({ token: 'test', canDeleteUnit: true, onDeleteUnit: remove })
    const deleteButton = buttonByText(wrapper, '删除组织')
    deleteButton.element.click()
    deleteButton.element.click()
    expect(readDeletion).toHaveBeenCalledTimes(1)
    await wrapper.setProps({ activeCompanyId: 'org-gz' })
    await flushPromises()
    expect(readDeletion.mock.calls[0]?.[2]?.aborted).toBe(true)
    deliver({ unitId: 'ks-division', unitName: '昆山自动化事业部', canDelete: true, blockers: [] })
    await flushPromises()
    expect(document.body.querySelector('.org-deletion')).toBeNull()
    expect(wrapper.get('[aria-label="组织详情"] h2').text()).toBe('广州自动化事业部')
    await wrapper.get('.org-unassigned-button').trigger('click')
    expect(wrapper.findAll('button').some(button => button.text() === '删除组织')).toBe(false)
    await wrapper.get('.org-tree-node').trigger('click')
    readDeletion.mockResolvedValueOnce({ unitId: 'gz-division', unitName: '广州自动化事业部', canDelete: true, blockers: [] })
    await buttonByText(wrapper, '删除组织').trigger('click')
    await flushPromises()
    const oldConfirm = dialogButton('确认删除')
    await wrapper.setProps({ canDeleteUnit: false })
    oldConfirm.click()
    await flushPromises()
    expect(wrapper.findAll('button').some(button => button.text() === '删除组织')).toBe(false)
    expect(document.body.querySelector('.org-deletion')).toBeNull()
    expect(remove).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('确认空组织后只提交一次，成功后返回上级或公司根', async () => {
    let currentDirectory: OrganizationDirectory = { ...directory, units: [...directory.units,
      { ...directory.units[1]!, id: 'empty-child', code: 'KS-AUTO-EMPTY', name: '空团队', kind: 'Team', isActive: false },
      { ...directory.units[2]!, id: 'empty-root', code: 'KS-ROOT-EMPTY', name: '空直属部门' },
    ] }
    const remove = vi.fn<(unitId: string) => Promise<void>>()
    const wrapper = mountMembershipPanel({ directory: currentDirectory, token: 'test', canDeleteUnit: true, onDeleteUnit: remove })
    remove.mockImplementation(async unitId => {
      currentDirectory = { ...currentDirectory, units: currentDirectory.units.filter(unit => unit.id !== unitId) }
      await wrapper.setProps({ directory: currentDirectory })
    })
    readDeletion.mockImplementation(async unitId => ({ unitId, unitName: currentDirectory.units.find(unit => unit.id === unitId)!.name, canDelete: true, blockers: [] }))
    for (const name of ['空团队', '空直属部门']) {
      await wrapper.findAll('.org-tree-node').find(node => node.text().includes(name))!.trigger('click')
      await buttonByText(wrapper, '删除组织').trigger('click')
      await flushPromises()
      const confirm = dialogButton('确认删除')
      confirm.click()
      confirm.click()
      await flushPromises()
      expect(wrapper.get('[aria-label="公司组织树"]').text()).not.toContain(name)
      expect(wrapper.get('[aria-label="组织详情"]').text()).toContain(name === '空团队' ? '昆山自动化事业部' : '昆山阿普顿自动化系统有限公司')
    }
    expect(remove.mock.calls).toEqual([['empty-child'], ['empty-root']])
    expect(wrapper.get('.org-detail-empty').text()).toContain('从左侧组织树选择部门或团队。')
    expect(wrapper.findAll('button').some(button => button.text() === '删除组织')).toBe(false)
    wrapper.unmount()
  })

  it('提交遭到并发引用拦住后清掉检查结果，重新检查再显示实际原因', async () => {
    const remove = vi.fn().mockRejectedValue(new Error('组织已有人员归属，请重新检查。'))
    readDeletion.mockResolvedValueOnce({ unitId: 'ks-division', unitName: '昆山自动化事业部', canDelete: true, blockers: [] })
      .mockResolvedValueOnce({ unitId: 'ks-division', unitName: '昆山自动化事业部', canDelete: false,
        blockers: [{ code: 'members', label: '人员组织关系', count: 1 }] })
    const wrapper = mountMembershipPanel({ token: 'test', canDeleteUnit: true, onDeleteUnit: remove })
    await buttonByText(wrapper, '删除组织').trigger('click')
    await flushPromises()
    dialogButton('确认删除').click()
    await flushPromises()
    expect(document.body.querySelector('.org-deletion [role="alert"]')?.textContent).toContain('组织已有人员归属')
    expect(document.body.querySelector('.el-dialog button.pdm-danger-action')).toBeNull()
    dialogButton('重新检查').click()
    await flushPromises()
    expect(document.body.querySelector('.org-deletion')?.textContent).toContain('人员组织关系（1）')
    expect(remove).toHaveBeenCalledTimes(1)
    expect(readDeletion).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('按当前公司隔离组织树，并将公司维护与组织架构分开', async () => {
    localStorage.setItem('pdm_active_organization', 'org-ks')
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        pending: false,
        canEditUserMemberships: () => true,
        onSaveOrganization: vi.fn(),
        onSaveUnit: vi.fn(),
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    const companySelect = wrapper.get('select[aria-label="选择当前公司"]')
    expect((companySelect.element as HTMLSelectElement).value).toBe('org-ks')
    expect(buttonByText(wrapper, '新建部门').text()).toBe('新建部门')
    expect(wrapper.text()).not.toContain('新增事业部')
    expect(wrapper.get('[aria-label="公司组织树"]').text()).toContain('昆山自动化事业部')
    expect(wrapper.get('[aria-label="公司组织树"]').text()).not.toContain('广州自动化事业部')
    expect(wrapper.get('[aria-label="组织详情"]').text()).toContain('昆山设计员')
    expect(wrapper.get('[aria-label="公司组织树"]').text()).toContain('未分配人员1')

    await companySelect.setValue('org-gz')
    await flushPromises()
    expect(localStorage.getItem(activeCompanyKey)).toBe('org-gz')
    expect(wrapper.get('[aria-label="公司组织树"]').text()).toContain('广州自动化事业部')
    expect(wrapper.get('[aria-label="公司组织树"]').text()).not.toContain('昆山自动化事业部')
    expect(wrapper.get('[aria-label="组织详情"]').text()).toContain('广州设计员')

    await buttonByText(wrapper, '公司管理').trigger('click')
    expect(wrapper.get('[aria-label="公司管理"]').text()).toContain('昆山阿普顿自动化系统有限公司')
    expect(wrapper.get('[aria-label="公司管理"]').text()).toContain('广州阿普顿自动化系统有限公司')
    await buttonByText(wrapper, '编辑').trigger('click')
    await flushPromises()
    const companyDialog = document.body.querySelector('.el-dialog')!
    expect(companyDialog.querySelector('.org-form-check span')?.textContent).toBe('启用')
  })

  it('新建组织显示明确保存按钮且不再要求排序，所有层级均可设置负责人', async () => {
    const saveUnit = vi.fn().mockResolvedValue({ id: 'new-unit', organizationId: 'org-ks', code: 'KS-NEW', name: '新部门', kind: 'BusinessDivision', isActive: true, sortOrder: 2 })
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        activeCompanyId: 'org-ks',
        pending: false,
        canEditUserMemberships: () => true,
        onSaveOrganization: vi.fn(),
        onSaveUnit: saveUnit,
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await buttonByText(wrapper, '新建部门').trigger('click')
    await flushPromises()
    const dialog = document.body.querySelector('.el-dialog')!
    expect(dialog.textContent).not.toContain('排序')
    expect(dialog.textContent).toContain('保存组织')
    expect(Array.from(dialog.querySelectorAll('.org-form-check span')).map(item => item.textContent)).toEqual(['制造部门（可承接项目）', '标准库存档授权（本部门及下级成员）', '启用'])
    Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存组织')!.click()
    await flushPromises()
    expect(dialog.querySelector('.pdm-dialog-status')?.textContent).toContain('提醒请完整填写组织资料')
    expect(document.body.querySelector(':scope > .el-message')).toBeNull()
    const inputs = Array.from(dialog.querySelectorAll<HTMLInputElement>('input:not([disabled]):not([type="checkbox"])'))
    inputs[0].value = 'KS-NEW'; inputs[0].dispatchEvent(new Event('input'))
    inputs[1].value = '新部门'; inputs[1].dispatchEvent(new Event('input'))
    Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存组织')!.click()
    await flushPromises()
    expect(saveUnit).toHaveBeenCalledWith(expect.objectContaining({ organizationId: 'org-ks', code: 'KS-NEW', name: '新部门' }))

    await wrapper.get('[aria-label="组织架构树"]').findAll('[role="treeitem"]')[1].trigger('click')
    await flushPromises()
    expect(wrapper.get('[aria-label="组织详情"]').text()).toContain('设置负责人')
    expect(wrapper.get('[aria-label="组织详情"]').text()).toContain('主负责人')
  })

  it('公司直属部门可标记为制造部门并承接项目', async () => {
    const saveUnit = vi.fn().mockImplementation(input => Promise.resolve({ id: 'ks-division', ...input }))
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        activeCompanyId: 'org-ks',
        pending: false,
        canEditUserMemberships: () => true,
        onSaveOrganization: vi.fn(),
        onSaveUnit: saveUnit,
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await buttonByText(wrapper, '编辑').trigger('click')
    await flushPromises()
    const dialog = document.body.querySelector('.el-dialog')!
    const manufacturingLabel = Array.from(dialog.querySelectorAll('label')).find(label => label.textContent?.includes('制造部门'))
    expect(manufacturingLabel?.textContent).toContain('可承接项目')
    expect(manufacturingLabel?.classList.contains('org-form-check')).toBe(true)
    const manufacturingCheckbox = manufacturingLabel!.querySelector<HTMLInputElement>('input[type="checkbox"]')!
    manufacturingCheckbox.checked = true
    manufacturingCheckbox.dispatchEvent(new Event('change'))
    Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存组织')!.click()
    await flushPromises()

    expect(saveUnit).toHaveBeenCalledWith(expect.objectContaining({ id: 'ks-division', canManufacture: true }))
  })

  it('下级组织仅编辑本级编码并按上级生成完整编码', async () => {
    const saveUnit = vi.fn().mockImplementation(input => Promise.resolve({ id: 'ks-department', ...input }))
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        activeCompanyId: 'org-ks',
        pending: false,
        canEditUserMemberships: () => true,
        onSaveOrganization: vi.fn(),
        onSaveUnit: saveUnit,
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.get('[aria-label="组织架构树"]').findAll('[role="treeitem"]')[1].trigger('click')
    await flushPromises()
    await buttonByText(wrapper, '编辑').trigger('click')
    await flushPromises()
    const dialog = document.body.querySelector('.el-dialog')!
    const codeInput = dialog.querySelector<HTMLInputElement>('input[aria-label="本级组织编码"]')!
    expect(codeInput.value).toBe('DESIGN')
    expect(dialog.textContent).toContain('完整编码：KS-AUTO-DESIGN')
    const parentLabel = Array.from(dialog.querySelectorAll('label')).find(label => label.textContent?.includes('上级组织'))!
    const parentSelect = parentLabel.querySelector('select')!
    parentSelect.value = 'ks-other'
    parentSelect.dispatchEvent(new Event('change'))
    await flushPromises()
    expect(dialog.textContent).toContain('完整编码：KS-OTHER-DESIGN')
    Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存组织')!.click()
    await flushPromises()

    expect(saveUnit).toHaveBeenCalledWith(expect.objectContaining({ id: 'ks-department', parentUnitId: 'ks-other', code: 'KS-OTHER-DESIGN' }))
  })

  it('可向当前组织批量添加人员并分别保留原归属', async () => {
    const updateMemberships = vi.fn().mockResolvedValue(directory)
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        activeCompanyId: 'org-ks',
        pending: false,
        canEditUserMemberships: () => true,
        onSaveOrganization: vi.fn(),
        onSaveUnit: vi.fn(),
        onUpdateMemberships: updateMemberships,
        onUpdateManagers: vi.fn(),
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await buttonByText(wrapper, '添加人员').trigger('click')
    await flushPromises()
    const select = wrapper.findComponent({ name: 'ElSelect' })
    expect(select.props('filterable')).toBe(true)
    expect(select.props('multiple')).toBe(true)
    expect(select.findAllComponents({ name: 'ElOption' }).map(option => option.props('label'))).toContain('已分配人员')
    select.vm.$emit('update:modelValue', ['existing-user', 'new-user'])
    await flushPromises()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '添加到本组织')!.click()
    await flushPromises()

    expect(updateMemberships).toHaveBeenCalledWith('existing-user', ['ks-other', 'ks-division'], 'ks-other')
    expect(updateMemberships).toHaveBeenCalledWith('new-user', ['ks-division'], 'ks-division')
    expect(updateMemberships).toHaveBeenCalledTimes(2)
  })

  it('清空主负责人后可删除部门负责人', async () => {
    const updateManagers = vi.fn().mockResolvedValue(directory)
    const wrapper = mount(OrganizationSettings, {
      attachTo: document.body,
      props: {
        directory,
        activeCompanyId: 'org-ks',
        pending: false,
        canEditUserMemberships: () => false,
        onSaveOrganization: vi.fn(),
        onSaveUnit: vi.fn(),
        onUpdateMemberships: vi.fn(),
        onUpdateManagers: updateManagers,
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await buttonByText(wrapper, '设置负责人').trigger('click')
    await flushPromises()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '清空负责人')!.click()
    await flushPromises()
    Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.trim() === '保存负责人')!.click()
    await flushPromises()

    expect(updateManagers).toHaveBeenCalledWith('ks-division', '', [])
  })

  it('保留公司内的人员名单和负责人设置，只为获权账号开放两个归属入口', async () => {
    const allowed = ref(new Set(['new-user']))
    const wrapper = mountMembershipPanel({ canEditUserMemberships: username => allowed.value.has(username) })
    await flushPromises()
    const details = wrapper.get('[aria-label="组织详情"]')
    expect(details.text()).toContain('昆山设计员')
    expect(buttonByText(wrapper, '设置归属').attributes('disabled')).toBeDefined()
    expect(buttonByText(wrapper, '设置负责人').attributes('disabled')).toBeUndefined()
    expect(buttonByText(wrapper, '添加人员').attributes('disabled')).toBeUndefined()
    await wrapper.get('[aria-label="公司组织树"]').findAll('button').find(button => button.text().includes('未分配人员'))!.trigger('click')
    expect(details.text()).toContain('待分配人员')
    expect(buttonByText(wrapper, '设置归属').attributes('disabled')).toBeUndefined()
    allowed.value.clear()
    await flushPromises()
    expect(details.text()).toContain('待分配人员')
    expect(buttonByText(wrapper, '设置归属').attributes('disabled')).toBeDefined()
    wrapper.unmount()
  })

  it('组织归属草稿在权限撤销时冻结，恢复后仍可使用原公司单位重试', async () => {
    const allowed = ref(true)
    const update = vi.fn().mockRejectedValueOnce(new Error('connection reset')).mockResolvedValue(directory)
    const wrapper = mountMembershipPanel({ canEditUserMemberships: username => allowed.value && username === 'ks-user', onUpdateMemberships: update })
    await buttonByText(wrapper, '设置归属').trigger('click')
    await flushPromises()
    const selectors = wrapper.findAllComponents({ name: 'ElSelect' })
    selectors[0].vm.$emit('update:modelValue', ['ks-department', 'ks-other'])
    await flushPromises()
    selectors[1].vm.$emit('update:modelValue', 'ks-other')
    allowed.value = false
    await flushPromises()
    selectors[0].vm.$emit('update:modelValue', ['gz-division'])
    await flushPromises()
    expect(selectors.every(select => select.props('disabled'))).toBe(true)
    expect(dialogButton('保存').disabled).toBe(true)
    expect(document.body.textContent).toContain('当前无权修改该人员的组织归属')
    dialogButton('保存').dispatchEvent(new MouseEvent('click', { bubbles: true }))
    expect(update).not.toHaveBeenCalled()
    allowed.value = true
    await flushPromises()
    expect(selectors[0].props('modelValue')).toEqual(['ks-department', 'ks-other'])
    expect(selectors[1].props('modelValue')).toBe('ks-other')
    dialogButton('保存').click()
    await flushPromises()
    expect(document.body.textContent).toContain('人员归属保存失败')
    dialogButton('保存').click()
    await flushPromises()
    expect(update).toHaveBeenCalledTimes(2)
    expect(update).toHaveBeenLastCalledWith('ks-user', ['ks-department', 'ks-other'], 'ks-other')
    wrapper.unmount()
  })

  it('批量选择按账号过滤同名、停用及其他公司人员，权限撤销时阻止批量提交', async () => {
    const allowed = ref(new Set(['new-user', 'gz-user', 'inactive-user']))
    const panelDirectory = { ...directory, users: [...directory.users.map(user =>
      ['new-user', 'existing-user'].includes(user.username) ? { ...user, displayName: '同名人员' } : user),
    { username: 'inactive-user', displayName: '停用人员', role: 'Engineer', isActive: false, companyId: 'org-ks' }] }
    const update = vi.fn().mockResolvedValue(panelDirectory)
    const wrapper = mountMembershipPanel({ directory: panelDirectory, canEditUserMemberships: username => allowed.value.has(username), onUpdateMemberships: update })
    await buttonByText(wrapper, '添加人员').trigger('click')
    await flushPromises()
    const select = wrapper.findComponent({ name: 'ElSelect' })
    expect(select.findAllComponents({ name: 'ElOption' }).map(option => [option.props('label'), option.props('value')])).toEqual([['同名人员', 'new-user']])
    select.vm.$emit('update:modelValue', ['new-user', 'gz-user'])
    await flushPromises()
    expect(select.props('modelValue')).toEqual([])
    select.vm.$emit('update:modelValue', ['new-user'])
    allowed.value.delete('new-user')
    await flushPromises()
    expect(dialogButton('添加到本组织').disabled).toBe(true)
    expect(document.body.textContent).toContain('人员权限已变化')
    dialogButton('添加到本组织').dispatchEvent(new MouseEvent('click', { bubbles: true }))
    expect(update).not.toHaveBeenCalled()
    await wrapper.setProps({ activeCompanyId: 'org-gz' })
    await flushPromises()
    expect(wrapper.get('[aria-label="组织详情"]').text()).toContain('广州设计员')
    expect(update).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('批量添加等待所有回执，只重试失败人员并保留已有主组织', async () => {
    let finishExisting!: (value: OrganizationDirectory) => void
    const pendingExisting = new Promise<OrganizationDirectory>(resolve => { finishExisting = resolve })
    const update = vi.fn().mockReturnValueOnce(pendingExisting).mockRejectedValueOnce(new Error('network down')).mockResolvedValue(directory)
    const wrapper = mountMembershipPanel({ onUpdateMemberships: update })
    await buttonByText(wrapper, '添加人员').trigger('click')
    await flushPromises()
    const select = wrapper.findComponent({ name: 'ElSelect' })
    select.vm.$emit('update:modelValue', ['existing-user', 'new-user'])
    await flushPromises()
    dialogButton('添加到本组织').click()
    await flushPromises()
    expect(dialogButton('添加到本组织').disabled).toBe(true)
    finishExisting(directory)
    await flushPromises()
    expect(select.props('modelValue')).toEqual(['new-user'])
    expect(document.body.textContent).toContain('1 人已添加，1 人未添加')
    dialogButton('添加到本组织').click()
    await flushPromises()
    expect(update.mock.calls).toEqual([
      ['existing-user', ['ks-other', 'ks-division'], 'ks-other'],
      ['new-user', ['ks-division'], 'ks-division'],
      ['new-user', ['ks-division'], 'ks-division'],
    ])
    wrapper.unmount()
  })
})
