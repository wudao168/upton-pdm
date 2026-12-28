import { afterEach, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent } from 'vue'
import ProjectInformation from '../src/components/ProjectInformation.vue'
import { resolveUserDisplayName, userDisplayNameKey } from '../src/userDisplay'
import type { OrganizationDirectory, PdmUser, ProjectSummary } from '../src/types'
import type { ProjectNameplateView } from '../src/projectNameplate'
import * as api from '../src/api'
vi.mock('../src/api', async importOriginal => ({
  ...await importOriginal<typeof import('../src/api')>(),
  getOrganizationDirectory: vi.fn(),
  readProjectNameplate: vi.fn(async () => ({ nameplate: { enabled: false }, canEdit: false })),
  getProjectPositionMembers: vi.fn(async () => ({ positions: [], members: {} })),
  updateProjectPositionMembers: vi.fn(),
}))
const users = [
  { username: 'pm', displayName: '项目经理甲', role: 'ProjectManager', roles: [] },
  { username: 'mechanical', displayName: '机械员', role: 'Engineer', roles: [] },
  { username: 'electrical', displayName: '电气员', role: 'Engineer', roles: ['ElectricalEngineer'] },
  { username: 'hardware', displayName: '硬件员', role: 'HardwareEngineer', roles: [] },
  { username: 'software', displayName: '软件员', role: 'Engineer', roles: [] },
  { username: 'fitter', displayName: '装配员', role: 'AssemblyFitter', roles: [] },
  { username: 'electrician', displayName: '接线员', role: 'AssemblyElectrician', roles: [] },
].map(user => ({ ...user, companyId: 'org', isActive: true, canBeDesigner: user.role === 'Engineer' })) as PdmUser[]
const Select = defineComponent({
  methods: { blur() { (this.$el as HTMLSelectElement).blur() } },
  props: { modelValue: {}, multiple: Boolean },
  emits: ['update:modelValue'],
  computed: { selection: {
    get() { return this.modelValue ?? (this.multiple ? [] : '') },
    set(value: string | string[]) { this.$emit('update:modelValue', value) },
  } },
  template: '<select v-model="selection" :multiple="multiple"><slot /></select>',
})
const Dialog = defineComponent({ props: ['modelValue'], template: '<div v-if="modelValue" role="dialog"><slot /><slot name="footer" /></div>' })
const Tooltip = defineComponent({ props: { disabled: Boolean }, template: '<div><slot /><slot v-if="!disabled" name="content" /></div>' })
let wrapper: ReturnType<typeof mount>
function setup(allow = true) {
  const root = { id: 'root', code: 'P1', name: '主项目', organizationId: 'org', executionUnitId: 'unit', primaryProjectManager: 'pm', quantity: 1, serialNumbers: [], designers: ['mechanical'], collaborativeProjectManagers: [], canReadContent: true, canAssignDesigners: allow, effectiveProjectPermissions: allow ? ['project.content.write', 'project.phase-owners.manage'] : [], phaseOwners: { ElectricalEngineer: 'electrical', ElectricalHardware: 'hardware', MechanicalAssembly: 'fitter', ElectricalAssembly: 'electrician', Acceptance: 'mechanical' } } as unknown as ProjectSummary
  const child = { ...root, id: 'child', code: 'P1-1', parentProjectId: root.id, designers: [], phaseOwners: {} } as ProjectSummary
  root.canManagePhaseOwners = child.canManagePhaseOwners = allow
  const projects = [root, child]
  const save = vi.fn(async (id, owners, phase?: string) => ({ ...projects.find(item => item.id === id)!, phaseOwners: Object.fromEntries(Object.entries(phase ? { ...projects.find(item => item.id === id)?.phaseOwners, ...owners } : owners).filter(([, value]) => value)) }))
  const saveDesigners = vi.fn(async (id, designers) => ({ ...projects.find(item => item.id === id)!, designers }))
  const directory = { users, units: [{ id: 'unit', organizationId: 'org', isActive: true }], memberships: users.map(user => ({ unitId: 'unit', username: user.username })), managers: [] } as unknown as OrganizationDirectory
  vi.mocked(api.getOrganizationDirectory).mockResolvedValue(directory)
  wrapper = mount(ProjectInformation, { props: { project: root, projects, users, directory, token: 'test', currentUsername: 'pm', onUpdateMainStaffing: vi.fn(), onUpdateDesigners: saveDesigners, onUpdatePhaseOwners: save }, global: { provide: { [userDisplayNameKey as symbol]: (username: string) => resolveUserDisplayName(users, username) }, stubs: { ProjectNameplateDialog: true, ProjectContactInformation: { template: '<div><slot :staff="{salesPeople: \'\',presalesPeople: \'\'}" :can-edit="false" :save="async () => true" /></div>' }, 'el-dialog': Dialog, 'el-tooltip': Tooltip, 'el-select': Select, 'el-option': { props: ['value', 'label'], template: '<option :value="value">{{ label }}</option>' }, 'el-button': { template: '<button><slot /></button>' } } } })
  const table = wrapper.find('[aria-label="项目基本信息列表"] table')
  const rows = () => table.findAll('tbody tr').map(row => row.findAll('td').slice(1).map(cell => cell.text()))
  return { table, rows, save, saveDesigners, root, child, projects }
}
afterEach(() => wrapper?.unmount())
it('基本信息不提供项目编辑，缺少执行事业部时仍可分配', async () => {
  const { root, child, table } = setup(false)
  const main = { ...root, executionUnitId: undefined, canAssignExecutionUnit: true, effectiveProjectPermissions: ['project.edit', 'project.content.write'] }
  const editableChild = { ...child, effectiveProjectPermissions: ['project.edit', 'project.content.write'] }
  const onUpdateExecutionUnit = vi.fn(async () => main)
  await wrapper.setProps({
    project: editableChild, projects: [main, editableChild], onUpdateExecutionUnit,
    directory: { organizations: [], users, units: [{ id: 'unit', code: 'TEST', name: '测试事业部', organizationId: 'org', kind: 'BusinessDivision', isActive: true, canManufacture: true, sortOrder: 0 }], memberships: [], managers: [] },
  })
  expect(wrapper.get('.project-information__staff-hint').text()).toContain('主项目待分配执行事业部')
  expect(table.find('button[aria-label^="编辑项目"]').exists()).toBe(false)
  expect(table.findAll('thead th').map(column => column.text())).not.toContain('操作')
  expect(table.text()).toContain(child.name)
  await wrapper.findAll('button').find(button => button.text() === '分配事业部')!.trigger('click')
  const confirm = wrapper.findAll('button').find(button => button.text() === '确认分配')!
  expect(confirm.attributes()).toHaveProperty('disabled')
  await wrapper.get('[aria-label="可分配的事业部"]').get('button').trigger('click')
  await confirm.trigger('click')
  expect(onUpdateExecutionUnit).toHaveBeenCalledWith(root.id, 'unit')
  await flushPromises()
})

it('只向有主项目人员分配权限的用户开放协同项目经理快捷入口', async () => {
  const { root, child } = setup()
  const entry = 'button[aria-label="分配协同项目经理"]'
  expect(wrapper.find(entry).exists()).toBe(false)
  const editableRoot = { ...root, canManageMainStaffing: true, designLead: 'fitter' }
  const saveStaffing = vi.fn(async (_id, input) => ({ ...editableRoot, ...input }))
  await wrapper.setProps({ project: child, projects: [editableRoot, child], onUpdateMainStaffing: saveStaffing })
  expect(wrapper.get(entry).text()).toBe('分配')
  await wrapper.get(entry).trigger('click')
  expect(wrapper.find('select[aria-label="项目经理"]').exists()).toBe(false)
  expect(wrapper.find('select[aria-label="主设计"]').exists()).toBe(false)
  await wrapper.get('select[aria-label="协同项目经理"]').setValue(['electrical'])
  const dialog = wrapper.get('[role="dialog"]')
  await dialog.findAll('button').find(button => button.text() === '保存')!.trigger('click')
  await flushPromises()
  expect(saveStaffing).toHaveBeenCalledWith('root', { primaryProjectManager: 'pm', collaborativeProjectManagers: ['electrical'], designLeads: ['fitter'] })
  expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
})
it('团队分配包含设计人员，回填并保存到当前主项目且同步人员列表', async () => {
  const { saveDesigners, root } = setup()
  await wrapper.setProps({ project: { ...root, effectiveProjectPermissions: [...(root.effectiveProjectPermissions ?? []), 'project.templates.assign'] } })
  expect(wrapper.find('.project-authorization').exists()).toBe(false)
  await wrapper.get('button[aria-label="分配团队人员"]').trigger('click'); await flushPromises()
  const designers = wrapper.get('select[aria-label="设计人员"]')
  expect((designers.element as HTMLSelectElement).selectedOptions[0]?.value).toBe('mechanical')
  await designers.setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(saveDesigners).toHaveBeenCalledWith('root', ['electrical'])
  expect(root.designers).toEqual(['electrical'])
  expect(wrapper.get('.project-information__people').text()).toContain('电气员')
})
it('未获授权时空缺人员只显示未分配', async () => {
  setup(false)
  expect(wrapper.get('.project-information__people tbody').text()).toContain('未分配')
  expect(wrapper.find('button[aria-label^="分配设计人员"]').exists()).toBe(false)
})
it('由人员信息的分配入口维护当前子项目的自定义岗位', async () => {
  const { root, child, table, save, saveDesigners } = setup()
  const editable = Object.assign(child, { canAssignCustomProjectPositions: true, effectiveProjectPermissions: [...child.effectiveProjectPermissions!, 'project.tab.information.view'] })
  vi.mocked(api.getProjectPositionMembers).mockClear()
  vi.mocked(api.updateProjectPositionMembers).mockClear().mockResolvedValue(editable)
  await wrapper.setProps({ projects: [root, editable] })
  const design = table.get('button[aria-label="分配设计人员 P1-1"]')
  const customEntry = 'button[aria-label="配置自定义岗位 P1-1"]'
  expect(table.findAll('thead th')).toHaveLength(17)
  expect(table.findAll('tbody tr').every(row => row.findAll('td').length === 17)).toBe(true)
  expect(table.find(customEntry).exists()).toBe(false)
  expect(wrapper.find(customEntry).exists()).toBe(false)
  await design.trigger('click')
  await flushPromises()
  expect(wrapper.find('[aria-label^="自定义岗位"]').exists()).toBe(false)
  expect(api.getProjectPositionMembers).not.toHaveBeenCalled()
  await wrapper.get('select[aria-label="设计人员"]').setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(saveDesigners).toHaveBeenCalledExactlyOnceWith('child', ['electrical'])
  expect(design.text()).toContain('电气员')
  expect(save).not.toHaveBeenCalled()
  await wrapper.setProps({ project: editable })
  vi.mocked(api.getProjectPositionMembers).mockResolvedValueOnce({
    positions: [{ key: 'coordination', name: '协调员', description: '', scope: 'self', isActive: true, isSystem: false, sortOrder: 1 }],
    members: { coordination: ['mechanical'] },
  })
  await wrapper.get('[aria-label="项目人员信息列表"]').get('button[aria-label="分配团队人员"]').trigger('click')
  await flushPromises()
  expect(wrapper.find(customEntry).exists()).toBe(false)
  expect(wrapper.get('[role="dialog"]').text()).toContain('自定义岗位 · P1-1')
  expect(wrapper.find('select[aria-label="设计人员"]').exists()).toBe(true)
  expect(api.getProjectPositionMembers).toHaveBeenCalledExactlyOnceWith('child', 'test')
  await wrapper.get('select[aria-label="自定义岗位协调员"]').setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(api.updateProjectPositionMembers).toHaveBeenCalledExactlyOnceWith('child', { coordination: ['electrical'] }, 'test')
  expect(save).not.toHaveBeenCalled()
  expect(saveDesigners).toHaveBeenCalledTimes(1)
})
it('项目族铭牌状态只请求一次，并按各项目保留编辑状态', async () => {
  vi.mocked(api.readProjectNameplate).mockClear()
  vi.mocked(api.readProjectNameplate).mockResolvedValueOnce([
    { projectId: 'root', nameplate: { projectId: 'root', enabled: false }, canEdit: false },
    { projectId: 'child', nameplate: { projectId: 'child', enabled: true }, canEdit: true },
  ] as any)
  setup(); await flushPromises()
  expect(api.readProjectNameplate).toHaveBeenCalledTimes(1)
  expect(api.readProjectNameplate).toHaveBeenCalledWith('root', 'test', true)
  expect(wrapper.find('button[aria-label="查看铭牌 P1-1"]').exists()).toBe(true)
})
it('shows the assignment columns in order with independent child assignments', () => {
  const { table, rows } = setup()
  expect(table.findAll('th').map(cell => cell.text()).slice(7, 14)).toEqual(['设计人员', '电气工程师', '硬件工程师', '软件工程师', '机械装配', '电气装配', '数量'])
  expect(rows()[0]!.slice(7, 12)).toEqual(['电气员', '硬件员', '分配', '装配员', '接线员'])
  expect(rows()[1]!.slice(6, 12)).toEqual(Array(6).fill('分配'))
  expect(table.findAll('tbody tr')[1]!.findAll('button')).toHaveLength(6)
})
it('在人员信息的团队弹窗保存软件工程师，并在主项目回显姓名', async () => {
  const { root, child, save } = setup()
  await wrapper.get('button[aria-label="分配团队人员"]').trigger('click')
  await wrapper.get('select[aria-label="软件工程师"]').setValue(['software'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(save).toHaveBeenCalledWith('root', { SoftwareEngineer: 'software' }, 'selected')
  expect(root.phaseOwners).toMatchObject({ SoftwareEngineer: 'software', ElectricalHardware: 'hardware' })
  expect(child.phaseOwners?.SoftwareEngineer).toBeUndefined()
  expect(wrapper.get('[aria-label="项目人员信息列表"]').text()).toContain('软件员')
})
it.each([
  ['电气工程师', 'ElectricalEngineer', 'electrical', 7], ['硬件工程师', 'ElectricalHardware', 'hardware', 8],
  ['软件工程师', 'SoftwareEngineer', 'software', 9], ['机械装配', 'MechanicalAssembly', 'fitter', 10], ['电气装配', 'ElectricalAssembly', 'electrician', 11],
] as const)('saves %s to the selected child and immediately displays the returned assignment', async (label, key, username, column) => {
  const { rows, save } = setup()
  await wrapper.get(`button[aria-label="分配${label} P1-1"]`).trigger('click')
  await wrapper.get(`select[aria-label="${label}"]`).setValue([username])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(save).toHaveBeenCalledWith('child', { [key]: username }, key)
  expect(rows()[1]![column]).toBe(resolveUserDisplayName(users, username))
  expect(rows()[0]!.slice(7, 12)).toEqual(['电气员', '硬件员', '分配', '装配员', '接线员'])
  expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
})
it('从子项目的空缺设计人员入口分配，保留主项目及其他岗位', async () => {
  const { rows, saveDesigners, save } = setup()
  const entry = wrapper.get('button[aria-label="分配设计人员 P1-1"]')
  expect(entry.get('.staff-vacancy').text()).toBe('分配')
  await entry.trigger('click')
  await flushPromises()
  await wrapper.get('select[aria-label="设计人员"]').setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(saveDesigners).toHaveBeenCalledWith('child', ['electrical'])
  expect(save).not.toHaveBeenCalled()
  expect(rows()[1]![6]).toBe('电气员')
  expect(rows()[0]![6]).toBe(resolveUserDisplayName(users, 'mechanical'))
  expect(rows()[1]!.slice(7, 12)).toEqual(Array(5).fill('分配'))
})
it('clears the root assignment without restoring legacy designers or changing other positions', async () => {
  const { rows, save } = setup()
  await wrapper.get('button[aria-label="分配电气工程师 P1"]').trigger('click')
  await wrapper.get('select[aria-label="电气工程师"]').setValue([])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(rows()[0]![7]).toBe('分配')
  expect(rows()[0]!.slice(8, 12)).toEqual(['硬件员', '分配', '装配员', '接线员'])
  expect(save.mock.calls).toEqual([['root', { ElectricalEngineer: '' }, 'ElectricalEngineer']])
})
it('preserves draft and existing data on failure and displays a Chinese error', async () => {
  const { rows, save } = setup(); save.mockRejectedValueOnce(new Error('ECONNREFUSED internal-host'))
  await wrapper.get('button[aria-label="分配电气工程师 P1-1"]').trigger('click')
  await wrapper.get('select[aria-label="电气工程师"]').setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(wrapper.get('[role="alert"]').text()).toBe('人员分配保存失败，请检查网络后重试。')
  expect(wrapper.text()).not.toContain('internal-host')
  expect(rows()[1]![7]).toBe('分配')
  expect((wrapper.get('select').element as HTMLSelectElement).value).toBe('electrical')
})
it('cancels without saving and hides assignment buttons without permission', async () => {
  const { save } = setup()
  await wrapper.get('button[aria-label="分配机械装配 P1-1"]').trigger('click')
  await wrapper.get('button[aria-label="取消人员分配"]').trigger('click'); expect(save).not.toHaveBeenCalled()
  wrapper.unmount(); setup(false)
  expect(wrapper.find('button[aria-label="分配电气工程师 P1"]').exists()).toBe(false)
})

it('selects individual projects, shows mixed selection, and selects only eligible rows', async () => {
  const { root, child } = setup()
  const all = wrapper.get<HTMLInputElement>('input[aria-label="全选可分配项目"]')
  const action = wrapper.get('button[aria-label="批量分配人员"]')
  expect(action.attributes('disabled')).toBeDefined()
  await wrapper.get('input[aria-label="选择项目 P1-1"]').setValue(true)
  expect(all.element.indeterminate).toBe(true)
  expect(wrapper.text()).toContain('已选 1 项')
  await all.setValue(true)
  expect(wrapper.text()).toContain('已选 2 项')
  expect(all.element.indeterminate).toBe(false)
  await wrapper.setProps({ project: { ...root }, projects: [{ ...root }, { ...child }] })
  expect(wrapper.text()).toContain('已选 2 项')
  await wrapper.setProps({ projects: [root, { ...child, canAssignDesigners: false, canManagePhaseOwners: false }] })
  expect(wrapper.get('input[aria-label="选择项目 P1-1"]').attributes('disabled')).toBeDefined()
  expect(wrapper.text()).toContain('已选 1 项')
  expect(all.element.checked).toBe(true)
  await all.setValue(false)
  expect(action.attributes('disabled')).toBeDefined()
})

it('assigns multiple engineers only to checked projects and leaves other positions intact', async () => {
  const { saveDesigners, save, rows } = setup()
  await wrapper.get('input[aria-label="选择项目 P1-1"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(wrapper.get('[role="alert"]').text()).toBe('暂无需要保存的人员变更。')
  expect(saveDesigners).not.toHaveBeenCalled()
  await wrapper.get('select[aria-label="设计人员"]').setValue(['mechanical', 'electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(saveDesigners.mock.calls).toEqual([['child', ['mechanical', 'electrical']]])
  expect(save).not.toHaveBeenCalled()
  expect(rows()[1]![6]).toBe('机械员、电气员')
  expect(rows()[0]!.slice(7, 12)).toEqual(['电气员', '硬件员', '分配', '装配员', '接线员'])
  expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
})

it('单个项目打开批量分配时显示已分配人员，只提交主动清空的岗位', async () => {
  const { save, saveDesigners, root } = setup()
  await wrapper.get('input[aria-label="选择项目 P1"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  const selected = (label: string) => Array.from(wrapper.get<HTMLSelectElement>(`select[aria-label="${label}"]`).element.selectedOptions, option => option.value)
  expect(selected('设计人员')).toEqual(['mechanical'])
  expect(selected('硬件工程师')).toEqual(['hardware'])
  expect(selected('机械装配')).toEqual(['fitter'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(save).not.toHaveBeenCalled()
  expect(saveDesigners).not.toHaveBeenCalled()
  await wrapper.get('select[aria-label="硬件工程师"]').setValue([])
  expect(wrapper.text()).toContain('保存后将清空已移除全部人员的岗位')
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(save.mock.calls).toEqual([['root', { ElectricalHardware: '' }, 'selected']])
  expect(saveDesigners).not.toHaveBeenCalled()
  expect(root.phaseOwners?.MechanicalAssembly).toBe('fitter')
})

it('相同的人员回填，混合人员默认保留，统一时跳过已匹配项目和改回原值的岗位', async () => {
  const { save, saveDesigners, root, child } = setup()
  child.name = '子项目'
  root.designers = ['mechanical', 'electrical']
  child.designers = ['ELECTRICAL', 'mechanical']
  child.phaseOwners = { ElectricalHardware: 'mechanical', MechanicalAssembly: 'fitter' }
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  const designers = wrapper.get<HTMLSelectElement>('select[aria-label="设计人员"]')
  const hardware = wrapper.get<HTMLSelectElement>('select[aria-label="硬件工程师"]')
  const assembly = wrapper.get<HTMLSelectElement>('select[aria-label="机械装配"]')
  expect(Array.from(designers.element.selectedOptions, option => option.value)).toEqual(['mechanical', 'electrical'])
  expect(hardware.attributes('placeholder')).toBe('人员不一致')
  const roster = wrapper.get('[aria-label="硬件工程师各项目分配情况"]')
  expect(roster.findAll('dt').map(item => item.text())).toEqual(['P1 · 主项目', 'P1-1 · 子项目'])
  expect(roster.findAll('dd').map(item => item.text())).toEqual(['硬件员', '机械员'])
  expect(hardware.element.selectedOptions).toHaveLength(0)
  await hardware.setValue(['electrical'])
  await hardware.setValue([])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(save).not.toHaveBeenCalled()
  await assembly.setValue(['electrician'])
  await assembly.setValue(['fitter'])
  await hardware.setValue(['hardware'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(save.mock.calls).toEqual([['child', { ElectricalHardware: 'hardware' }, 'selected']])
  expect(saveDesigners).not.toHaveBeenCalled()
  expect(child.phaseOwners).toEqual({ ElectricalHardware: 'hardware', MechanicalAssembly: 'fitter' })
})

it('keeps batch phase assignment available when none of the selected projects allows designer assignment', async () => {
  const { root, child, save, saveDesigners } = setup()
  root.canAssignDesigners = child.canAssignDesigners = false
  await wrapper.setProps({ project: { ...root }, projects: [{ ...root }, { ...child }] })
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  expect(wrapper.find('select[aria-label="设计人员"]').exists()).toBe(false)
  expect(wrapper.findAll('select[multiple]')).toHaveLength(5)
  await wrapper.get('select[aria-label="机械装配"]').setValue(['fitter'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(save.mock.calls.map(call => call[0])).toEqual(['child'])
  expect(saveDesigners).not.toHaveBeenCalled()
})

it.each([
  ['ElectricalEngineer', '电气工程师', 'electrical'], ['ElectricalHardware', '硬件工程师', 'hardware'],
  ['SoftwareEngineer', '软件工程师', 'software'],
  ['MechanicalAssembly', '机械装配', 'fitter'], ['ElectricalAssembly', '电气装配', 'electrician'],
] as const)('assigns %s to all selected projects while preserving each project’s other positions', async (key, label, username) => {
  const { save, root, child } = setup()
  root.phaseOwners = { ...root.phaseOwners, [key]: username }
  const before = { ...root.phaseOwners }
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get(`select[aria-label="${label}"]`).setValue([username])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(save.mock.calls).toEqual([['child', { [key]: username }, 'selected']])
  expect(root.phaseOwners).toEqual({ ...before, [key]: username })
  expect(child.phaseOwners?.[key]).toBe(username)
  expect(root.designers).toEqual(['mechanical'])
})

it('reports partial completion and retries only the unsaved projects', async () => {
  const { save, root, child } = setup()
  save.mockResolvedValueOnce({ ...root, phaseOwners: { ...root.phaseOwners, MechanicalAssembly: 'electrician' } }).mockRejectedValueOnce(new Error('private failure'))
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get('select[aria-label="机械装配"]').setValue(['electrician'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(wrapper.get('[role="alert"]').text()).toContain('已保存 1 个项目，剩余 1 个项目待完成（从 P1-1 开始）')
  expect(wrapper.text()).not.toContain('private failure')
  expect(root.phaseOwners?.MechanicalAssembly).toBe('electrician')
  expect(child.phaseOwners).toEqual({})
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(save.mock.calls.map(call => call[0])).toEqual(['root', 'child', 'child'])
  expect(child.phaseOwners?.MechanicalAssembly).toBe('electrician')
  expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
})

it('同时分配设计人员和多个岗位，仅重试未完成的阶段岗位写入', async () => {
  const { save, saveDesigners, root, child } = setup()
  const owners = { ElectricalEngineer: 'hardware', MechanicalAssembly: 'electrician' }
  save.mockRejectedValueOnce(new Error('network interrupted'))
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get('select[aria-label="设计人员"]').setValue(['electrical'])
  await wrapper.get('select[aria-label="电气工程师"]').setValue(['hardware'])
  await wrapper.get('select[aria-label="机械装配"]').setValue(['electrician'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(saveDesigners.mock.calls).toEqual([['root', ['electrical']]])
  expect(wrapper.get('[role="alert"]').text()).toContain('当前项目的设计人员已保存')
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  await flushPromises()
  expect(saveDesigners.mock.calls).toEqual([['root', ['electrical']], ['child', ['electrical']]])
  expect(save.mock.calls).toEqual([['root', owners, 'selected'], ['root', owners, 'selected'], ['child', owners, 'selected']])
  expect(root.phaseOwners).toMatchObject({ ...owners, ElectricalHardware: 'hardware', Acceptance: 'mechanical' })
  expect(child.phaseOwners).toEqual(owners)
})

it('clears selection when changing project family and limits batch positions to existing permissions', async () => {
  const { root, child, save, saveDesigners } = setup()
  const designOnlyRoot = { ...root, canManagePhaseOwners: false, effectiveProjectPermissions: ['project.content.write'] }
  await wrapper.setProps({ project: designOnlyRoot, projects: [designOnlyRoot, child], currentUsername: 'mechanical' })
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  expect(wrapper.findAll('select[multiple]').map(option => option.attributes('aria-label'))).toEqual(['设计人员'])
  await wrapper.get('button[aria-label="取消人员分配"]').trigger('click')
  expect(save).not.toHaveBeenCalled(); expect(saveDesigners).not.toHaveBeenCalled()
  const other = { ...root, id: 'other', code: 'P2' }
  await wrapper.setProps({ project: other, projects: [root, child, other] })
  expect(wrapper.text()).toContain('已选 0 项')
  expect(wrapper.get('button[aria-label="批量分配人员"]').attributes('disabled')).toBeDefined()
})

it('系统管理员不必是项目经理即可单项和批量分配岗位人员', async () => {
  const { save } = setup()
  await wrapper.setProps({ currentUsername: 'admin', administrator: true })
  expect(wrapper.find('button[aria-label="分配电气工程师 P1-1"]').exists()).toBe(true)
  await wrapper.get('input[aria-label="全选可分配项目"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get('select[aria-label="电气工程师"]').setValue(['electrical'])
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click'); await flushPromises()
  expect(save.mock.calls.map(call => call[0])).toEqual(['child'])
})

it.each([
  ['执行已填写', true, false, false], ['硬件已填写', false, true, false],
  ['待硬件确认', true, true, false], ['已发布', true, true, true],
] as const)('铭牌入口根据实际填写与发布记录显示%s', async (label, execution, hardware, published) => {
  vi.mocked(api.readProjectNameplate).mockResolvedValue({
    nameplate: { projectId: 'root', enabled: true, dimensions: execution ? '1500mm x 1800mm x 2200mm' : '', weight: execution ? '12000 kg' : '', airPressure: execution ? '0.6 MPa' : '', factoryDate: execution ? '2026-10-01' : null, powerSupply: hardware ? '380V 50Hz / 5A' : '', rowVersion: 1, executionSavedAt: execution ? '2026-10-30T01:00:00Z' : null, hardwareSavedAt: hardware ? '2026-10-30T01:01:00Z' : null, releasePackageId: published ? 'release' : null },
    name: '设备', model: 'AK-001', serialNumbers: ['70000001'], template: { title: '设备铭牌', labels: {}, rowVersion: 0 }, canEdit: !published, canEditExecution: true, canEditHardware: true, canConfirm: !published, canManageTemplate: false,
  } satisfies ProjectNameplateView)
  setup(); await flushPromises()
  const entry = wrapper.get('button[aria-label="查看铭牌 P1"]')
  expect(entry.text()).toBe(label)
  expect(entry.classes('is-nameplate-published')).toBe(published)
  expect(entry.attributes('title')).toContain(published ? '内容只读' : '可继续编辑')
})

it.each([
  ['设计人员','mechanical','electrical'], ['硬件工程师','hardware','electrical'], ['机械装配','fitter','electrical'],
] as const)('点击已分配的%s，修改后从基本信息清空并同步', async (label, original, next) => {
  const { child, save, saveDesigners } = setup()
  const entry = (suffix = '') => wrapper.get('button[aria-label="分配' + label + suffix + '"]')
  const update = async (suffix: string, value: string[]) => {
    await entry(suffix).trigger('click')
    await flushPromises()
    const field = wrapper.get('select[aria-label="' + label + '"]')
    expect((field.element as HTMLSelectElement).selectedOptions[0]?.value).toBe(suffix ? next : original)
    await field.setValue(value)
    await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
    await flushPromises()
  }
  await update('', [next])
  expect(entry().text()).toBe(resolveUserDisplayName(users, next))
  expect(entry(' P1').text()).toBe(entry().text())
  await update(' P1', [])
  expect(entry().get('.staff-vacancy').text()).toBe('分配')
  expect(entry(' P1').get('.staff-vacancy').text()).toBe('分配')
  expect((label === '设计人员' ? saveDesigners : save).mock.calls.map(call => call[0])).toEqual(['root','root'])
  expect(child.designers).toEqual([])
  expect(child.phaseOwners).toEqual({})
})

it.each([
  { keys: ['MechanicalAssembly', 'ElectricalAssembly'], designers: false },
  { keys: ['designers'], designers: true },
])('clears only checked positions after explicit confirmation: $keys', async ({ keys, designers }) => {
  const { root, child, save, saveDesigners } = setup()
  const before = { ...root.phaseOwners }
  await wrapper.get('input[aria-label="选择项目 P1"]').setValue(true)
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  await wrapper.get('button[aria-label="保存人员分配"]').trigger('click')
  expect(save).not.toHaveBeenCalled()
  expect(saveDesigners).not.toHaveBeenCalled()
  await wrapper.get('input[value="clear"]').setValue()
  expect(wrapper.find('select[multiple]').exists()).toBe(false)
  await wrapper.get('button[aria-label="确认取消分配"]').trigger('click')
  expect(wrapper.get('[role="alert"]').text()).toBe('请勾选要取消分配的岗位。')
  for (const key of keys) await wrapper.get(`input[type="checkbox"][value="${key}"]`).setValue(true)
  await wrapper.get('button[aria-label="确认取消分配"]').trigger('click')
  await flushPromises()
  if (designers) {
    expect(saveDesigners.mock.calls).toEqual([['root', []]])
    expect(save).not.toHaveBeenCalled()
    expect(root.designers).toEqual([])
  } else {
    expect(save.mock.calls).toEqual([['root', { MechanicalAssembly: '', ElectricalAssembly: '' }, 'selected']])
    expect(saveDesigners).not.toHaveBeenCalled()
    for (const key of keys) Reflect.deleteProperty(before, key)
    expect(root.designers).toEqual(['mechanical'])
  }
  expect(root.phaseOwners).toEqual(before)
  expect(child.phaseOwners).toEqual({})
  await wrapper.get('button[aria-label="批量分配人员"]').trigger('click')
  expect(wrapper.get<HTMLInputElement>('input[value="replace"]').element.checked).toBe(true)
})
