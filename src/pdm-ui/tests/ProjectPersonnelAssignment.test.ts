import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent } from 'vue'
import ProjectPersonnelAssignment from '../src/components/ProjectPersonnelAssignment.vue'
import { getOrganizationDirectory, getProjectPositionMembers, updateProjectPositionMembers } from '../src/api'
import type { OrganizationDirectory, ProjectSummary } from '../src/types'

vi.mock('../src/api', async importOriginal => ({
  ...await importOriginal<typeof import('../src/api')>(),
  getOrganizationDirectory: vi.fn(),
  getProjectPositionMembers: vi.fn(),
  updateProjectPositionMembers: vi.fn(),
}))

const Dialog = defineComponent({ props: ['modelValue'], template: '<div v-if="modelValue" role="dialog"><slot /><slot name="footer" /></div>' })
const Select = defineComponent({
  props: { modelValue: {}, multiple: Boolean, disabled: Boolean },
  emits: ['update:modelValue'],
  methods: { blur() { (this.$el as HTMLSelectElement).blur() } },
  template: '<select :multiple="multiple" :disabled="disabled" @change="$emit(\'update:modelValue\', Array.from($event.target.selectedOptions).map(item => item.value))"><slot /></select>',
})
const directory = {
  users: [
    { username: 'existing', displayName: '现任工程师', companyId: 'company', isActive: true, canBeDesigner: true },
    { username: 'quality', displayName: '质量负责人', companyId: 'company', isActive: true, canBeDesigner: true },
  ],
  units: [{ id: 'division', organizationId: 'company', isActive: true }, { id: 'qa', name: '质量部', organizationId: 'company', isActive: true }],
  memberships: [{ username: 'existing', unitId: 'division' }, { username: 'quality', unitId: 'qa' }],
  managers: [{ unitId: 'qa', primaryManager: 'quality', collaborativeManagers: [] }],
} as unknown as OrganizationDirectory
const write = 'project.content.write'
const phaseOwners = 'project.phase-owners.manage'
const information = 'project.tab.information.view'
const assignPosition = { key: 'custom', name: '自定义协调员', description: '', scope: 'self' as const, isSystem: false, isActive: true, sortOrder: 1 }
let wrapper: ReturnType<typeof mount>

beforeEach(() => {
  vi.clearAllMocks()
  vi.mocked(getOrganizationDirectory).mockResolvedValue(directory)
  vi.mocked(getProjectPositionMembers).mockResolvedValue({ positions: [assignPosition], members: { custom: ['existing'] } })
})
afterEach(() => wrapper.unmount())

function mountAssignment(permissions: string[], owners: ProjectSummary['phaseOwners'] = { Acceptance: 'quality' }) {
  const root = {
    id: 'root', code: 'PROJECT', organizationId: 'company', executionUnitId: 'division', canReadContent: true,
    canAssignDesigners: true, canManageMainStaffing: true, effectiveProjectPermissions: permissions,
    canManagePhaseOwners: permissions.includes(write) && permissions.includes(phaseOwners),
    canAssignCustomProjectPositions: permissions.includes(write) && permissions.includes(information),
    primaryProjectManager: 'existing', collaborativeProjectManagers: [], designers: ['existing'], phaseOwners: owners,
  } as unknown as ProjectSummary
  const updateDesigners = vi.fn(async () => root)
  const updateOwners = vi.fn(async () => root)
  const updateStaffing = vi.fn(async () => root)
  const assignment = mount(ProjectPersonnelAssignment, {
    props: {
      root, directory, currentUsername: 'existing', token: 'fixture-only', canMaintainTeam: true,
      commercialStaff: { salesPeople: '', presalesPeople: '' }, canEditCommercial: false, onSaveCommercial: vi.fn(),
      onUpdateMainStaffing: updateStaffing, onUpdateDesigners: updateDesigners, onUpdatePhaseOwners: updateOwners,
    },
    global: { stubs: { 'el-dialog': Dialog, 'el-tooltip': { template: '<slot />' }, 'el-select': Select, 'el-option': { props: ['value', 'label'], template: '<option :value="value">{{ label }}</option>' }, 'el-button': { template: '<button><slot /></button>' } } },
  })
  wrapper = assignment
  return { assignment, root, updateDesigners, updateOwners, updateStaffing }
}

it('主经理本人须有转让权限，协同经理更换他人须有独立授权，原岗位编辑互不影响', async () => {
  const { assignment, root } = mountAssignment([write, information])
  const current = { ...root, canReassignPrimaryManager: false, canAssignDesigners: false, canManagePhaseOwners: true }
  await assignment.setProps({ root: current, currentUsername: 'collaborator' })
  await assignment.vm.configure()
  const locked = (label: string) => assignment.get('select[aria-label="' + label + '"]').attributes('disabled') !== undefined
  expect(locked('项目经理')).toBe(true)
  expect(locked('协同项目经理')).toBe(false)
  expect(locked('主设计')).toBe(false)
  expect(locked('设计人员')).toBe(true)
  expect(locked('硬件工程师')).toBe(false)
  expect(locked('自定义岗位自定义协调员')).toBe(false)
  await assignment.setProps({ root: { ...current, canReassignPrimaryManager: true } })
  expect(locked('项目经理')).toBe(false)
  await assignment.setProps({ currentUsername: 'EXISTING' })
  expect(locked('项目经理')).toBe(true)
  await assignment.setProps({ root: { ...current, canReassignPrimaryManager: true, effectiveProjectPermissions: [write, information, 'project.staffing.replace-self'] } })
  expect(locked('项目经理')).toBe(false)
})
it('批量分配前重新读取现有授权，任一项目撤权后不能继续原操作', async () => {
  const { assignment, root, updateDesigners } = mountAssignment([write, information])
  const child = { ...root, id: 'child', parentProjectId: 'root' }
  await assignment.setProps({ projects: [root, child] })
  await assignment.vm.configureMany([root, child])
  await assignment.get('select[aria-label="设计人员"]').setValue(['quality'])
  await assignment.setProps({ projects: [root, { ...child, canAssignDesigners: false }] })
  expect(assignment.text()).toContain('项目人员分配权限已变化')
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(updateDesigners).not.toHaveBeenCalled()
})
it('设计人员授权不开放阶段负责人，保存设计人员仅提交本次修改', async () => {
  const { assignment, updateDesigners, updateOwners, updateStaffing } = mountAssignment([write, information])
  await assignment.vm.configure()
  expect(assignment.get('select[aria-label="硬件工程师"]').attributes('disabled')).toBeDefined()
  await assignment.get('select[aria-label="设计人员"]').setValue(['quality'])
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateDesigners).toHaveBeenCalledWith('root', ['quality'])
  expect(updateOwners).not.toHaveBeenCalled()
  expect(updateStaffing).not.toHaveBeenCalled()
})

it('阶段负责人有权限且未修改时不提交请求，空值仍可采用质量部负责人', async () => {
  const { assignment, root, updateOwners } = mountAssignment([write, phaseOwners, information])
  await assignment.vm.configure()
  expect(assignment.get('select[aria-label="质量"]').attributes('disabled')).toBeUndefined()
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateOwners).not.toHaveBeenCalled()

  await assignment.setProps({ root: { ...root, phaseOwners: {} } })
  await assignment.vm.configure()
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateOwners).toHaveBeenCalledExactlyOnceWith('root', { Acceptance: 'quality' }, 'selected')
})

it('只读项目可查看岗位且撤销写权限后不能提交自定义岗位调整', async () => {
  const { assignment, root } = mountAssignment([write, information])
  vi.mocked(updateProjectPositionMembers).mockResolvedValue(root)
  await assignment.vm.configure()
  const field = assignment.get('select[aria-label="自定义岗位自定义协调员"]')
  expect(field.attributes('disabled')).toBeUndefined()
  await field.setValue(['quality'])
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateProjectPositionMembers).toHaveBeenCalledExactlyOnceWith('root', { custom: ['quality'] }, 'fixture-only')

  await assignment.vm.configure()
  const reopened = assignment.get('select[aria-label="自定义岗位自定义协调员"]')
  await reopened.setValue(['quality'])
  await assignment.setProps({ root: { ...root, canAssignCustomProjectPositions: false, effectiveProjectPermissions: [information] } })
  expect(reopened.attributes('disabled')).toBeDefined()
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateProjectPositionMembers).toHaveBeenCalledTimes(1)
  expect(assignment.get('[role="alert"]').text()).toContain('当前账号无权修改此项目的自定义岗位人员')
})

it('只有子项目自定义岗位权限时，统一入口可用且切换项目后禁止保存原草稿', async () => {
  const { assignment, root, updateDesigners, updateOwners, updateStaffing } = mountAssignment([information])
  const child = { ...root, id: 'child', code: 'PROJECT-1', parentProjectId: root.id, canAssignCustomProjectPositions: true }
  await assignment.setProps({ selectedProject: child, projects: [root, child], canMaintainTeam: false })
  await assignment.vm.configure()
  expect(getProjectPositionMembers).toHaveBeenCalledExactlyOnceWith('child', 'fixture-only')
  expect(assignment.find('select[aria-label="项目经理"]').exists()).toBe(false)
  await assignment.get('select[aria-label="自定义岗位自定义协调员"]').setValue(['quality'])
  await assignment.setProps({ selectedProject: root })
  expect(assignment.get('[role="alert"]').text()).toContain('当前选中的项目已变化')
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(updateProjectPositionMembers).not.toHaveBeenCalled()
  expect(updateDesigners).not.toHaveBeenCalled()
  expect(updateOwners).not.toHaveBeenCalled()
  expect(updateStaffing).not.toHaveBeenCalled()
})

it('刷新后项目经理和工程岗位可选择同公司的启用人员，执行事业部排在前面', async () => {
  const { assignment, updateDesigners, updateStaffing } = mountAssignment([write, information])
  const refreshed = {
    ...directory,
    users: [
      ...directory.users,
      { username: 'unassigned', displayName: '未分部门人员', companyId: 'company', isActive: true },
      { username: 'inactive', displayName: '停用人员', companyId: 'company', isActive: false },
      { username: 'other', displayName: '其他公司人员', companyId: 'other-company', isActive: true },
    ],
  } as OrganizationDirectory
  vi.mocked(getOrganizationDirectory).mockResolvedValueOnce(directory).mockResolvedValueOnce(refreshed)
  await assignment.vm.configure()
  expect(assignment.find('option[value="unassigned"]').exists()).toBe(false)
  await assignment.get('button[aria-label="取消人员分配"]').trigger('click')
  await assignment.vm.configure()
  const options = (label: string) => assignment.get(`select[aria-label="${label}"]`).findAll('option').map(option => option.attributes('value'))
  expect(options('主设计')).toEqual(['existing', 'quality', 'unassigned'])
  expect(options('设计人员')).toEqual(options('主设计'))
  expect(options('项目经理')).toEqual(options('主设计'))
  expect(options('硬件工程师')).toEqual(options('主设计'))
  await assignment.get('select[aria-label="主设计"]').setValue(['unassigned'])
  await assignment.get('select[aria-label="设计人员"]').setValue(['quality', 'unassigned'])
  await assignment.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(updateStaffing).toHaveBeenCalledExactlyOnceWith('root', { primaryProjectManager: 'existing', collaborativeProjectManagers: [], designLeads: ['unassigned'] })
  expect(updateDesigners).toHaveBeenCalledExactlyOnceWith('root', ['quality', 'unassigned'])
  expect(getOrganizationDirectory).toHaveBeenCalledTimes(2)
})

it('名单读取失败时阻止保存，并可在抽屉内重试', async () => {
  const { assignment, updateDesigners, updateStaffing } = mountAssignment([write, information])
  vi.mocked(getOrganizationDirectory).mockRejectedValueOnce(new Error('offline'))
  await assignment.vm.configure()
  expect(assignment.get('[role="alert"]').text()).toContain('读取人员名单失败')
  expect(assignment.find('select[aria-label="主设计"]').exists()).toBe(false)
  const save = assignment.get('button[aria-label="保存人员分配"]')
  expect(save.attributes('disabled')).toBeDefined()
  await save.trigger('click')
  expect(updateStaffing).not.toHaveBeenCalled()
  expect(updateDesigners).not.toHaveBeenCalled()
  await assignment.findAll('button').find(button => button.text() === '重试')!.trigger('click')
  await flushPromises()
  expect(assignment.find('select[aria-label="主设计"]').exists()).toBe(true)
  expect(save.attributes('disabled')).toBeUndefined()
})

it('刷新中关闭会取消读取，重开只采用新的人员名单', async () => {
  const { assignment } = mountAssignment([write, information])
  let completeFirst!: (value: OrganizationDirectory) => void
  const firstRead = new Promise<OrganizationDirectory>(resolve => { completeFirst = resolve })
  const fresh = { ...directory, users: directory.users.filter(user => user.username !== 'quality') }
  vi.mocked(getOrganizationDirectory).mockReturnValueOnce(firstRead).mockResolvedValueOnce(fresh)
  const firstOpen = assignment.vm.configure()
  await flushPromises()
  expect(assignment.get('[role="status"]').text()).toContain('正在刷新人员名单')
  const signal = vi.mocked(getOrganizationDirectory).mock.calls[0]?.[1]
  expect(signal?.aborted).toBe(false)
  await assignment.get('button[aria-label="取消人员分配"]').trigger('click')
  expect(signal?.aborted).toBe(true)
  await assignment.vm.configure()
  expect(vi.mocked(getOrganizationDirectory).mock.calls[1]?.[1]).not.toBe(signal)
  completeFirst(directory)
  await firstOpen
  await flushPromises()
  expect(assignment.get('select[aria-label="主设计"]').find('option[value="quality"]').exists()).toBe(false)
})
