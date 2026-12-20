import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import ProjectWorkbench from '../src/components/ProjectWorkbench.vue'
import { projectActions, relevantProject, resourceOverlaps, progress } from '../src/projectWorkbench'
import type { WorkbenchData, WorkbenchProject, WorkbenchView } from '../src/projectWorkbench'
import type { OrganizationUnit, ProjectPlanTask } from '../src/types'

vi.mock('../src/api', async importOriginal => ({ ...await importOriginal<typeof api>(), readProjectWorkbench: vi.fn(), registerWorkbenchRisk: vi.fn(), closeWorkbenchRisk: vi.fn(), readProjectOpl: vi.fn(), saveProjectOpl: vi.fn(), readProjectOverviewRecords: vi.fn(), addProjectManagerNote: vi.fn(), createProjectTodo: vi.fn(), markProjectOplViewed: vi.fn().mockResolvedValue(undefined) }))
const today = '2026-10-05'
function task(id = 't1', start = '2026-10-01', finish = '2026-10-04', assignee = 'engineer'): ProjectPlanTask {
  return { id, name: '机械设计', stage: 'Design', assignee, plannedStart: start, plannedFinish: finish, durationDays: 4, completionPercent: 20, status: 'InProgress', predecessorTaskIds: [], weight: 1, isRequired: true, isMilestone: false, sortOrder: 0 }
}
function item(id = 'root', tasks = [task()]): WorkbenchProject {
  return { project: { id, code: 'P-' + id, name: '装配项目', owner: 'pm', stage: '进行中', vaultName: 'PDM', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', quantity: 1, serialNumbers: [], responsibleUsers: ['pm'], primaryProjectManager: 'pm', collaborativeProjectManagers: [], designers: [], canAssignExecutionUnit: false, canManageMainStaffing: false, canAssignDesigners: false, canReadContent: true },
    plan: { id: 'plan-' + id, projectId: id, templateId: '', templateName: '', currentStage: 'Design', plannedStart: '2026-10-01', plannedFinish: '2026-11-10', forecastFinish: '2026-11-10', baselineVersion: 1, tasks, approvalStatus: 'Approved', createdBy: 'pm', createdAt: '', updatedBy: 'pm', updatedAt: '', rowVersion: 1 }, planState: 'Approved', completionPercent: 20,
    budget: null, procurement: null, quality: null, warnings: [], canRegisterRisk: true }
}
function data(projects: WorkbenchProject[], view: WorkbenchView = 'manager'): WorkbenchData {
  return { views: [{ key: 'manager', label: '项目经理' }, { key: 'engineer', label: '工程师' }], view, updatedAt: today + 'T00:00:00Z', projects, risks: [] }
}
function mountWorkbench(props: Partial<InstanceType<typeof ProjectWorkbench>['$props']> = {}) {
  return mount(ProjectWorkbench, { props: { users: [{ username: 'engineer', displayName: '工程师一', role: 'Engineer', isActive: true }], token: 'token', currentUsername: 'pm', companyId: 'company', ...props }, global: { plugins: [ElementPlus], stubs: { teleport: true,
    ElSelect: { name: 'ElSelect', props: ['modelValue', 'disabled'], emits: ['update:modelValue'], template: '<div><slot /></div>' },
    ElOption: { props: ['label', 'value'], template: '<span :data-option="value">{{ label }}</span>' },
    ElDatePicker: { props: ['modelValue'], emits: ['update:modelValue'], template: `<input type="date" :value="modelValue" @input="$emit('update:modelValue', $event.target.value)">` }, ElDialog: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' } } } })
}
const selectControl = (wrapper: ReturnType<typeof mountWorkbench>, label: string) => wrapper.findAllComponents({ name: 'ElSelect' }).find(control => control.attributes('aria-label') === label)!
beforeEach(() => { vi.clearAllMocks(); localStorage.clear(); vi.mocked(api.readProjectOpl).mockResolvedValue({ rows: [], people: [] }); vi.mocked(api.readProjectOverviewRecords).mockResolvedValue([]) })

describe('岗位工作台规则', () => {
  it('未审批计划不能形成逾期或进度，缺失数据不视为正常', () => {
    const entry = item(); entry.plan!.approvalStatus = 'Draft'; entry.planState = 'Draft'
    const actions = projectActions(entry, 'manager', today, 14, 'pm')
    expect(progress(entry)).toBeNull()
    expect(actions.some(action => action.title.includes('逾期'))).toBe(false)
    expect(actions.map(action => action.title)).toContain('计划未生效')
    expect(actions.map(action => action.title)).toContain('预算数据待补充')
  })
  it('工程师只收到本人任务，销售只收到里程碑，周期边界包含第14天', () => {
    const entry = item('root', [task(), task('other', today, '2026-10-12', 'other'), task('soon', '2026-10-19', '2026-10-20'), task('far', '2026-10-20', '2026-10-22')])
    expect(projectActions(entry, 'engineer', today, 14, 'engineer').map(action => action.taskId)).toEqual(['t1', 'soon'])
    expect(projectActions(entry, 'sales', today, 14, 'sales')).toHaveLength(0)
    entry.plan!.tasks[1]!.isMilestone = true
    expect(projectActions(entry, 'sales', today, 14, 'sales')[0]!.taskId).toBe('other')
  })
  it('采购待下单不因排期较远消失，生产按照近期阶段筛选，质量显示未通过', () => {
    const entry = item('future', [task('far', '2026-11-01', '2026-11-03')])
    expect(relevantProject(entry, 'production', '2026-10-19')).toBe(false)
    entry.procurement = { published: true, pendingOrder: 1, missing: 1, delayed: 0, refreshedAt: today, syncError: null }
    expect(relevantProject(entry, 'procurement', '2026-10-19')).toBe(true)
    entry.quality = { state: 'Effective', total: 2, pending: 1, failed: 1, records: 0 }
    expect(projectActions(entry, 'quality', today, 14, 'quality').some(action => action.title === '1 项验收未通过')).toBe(true)
  })
  it('多人分配识别重叠，跨周期与完成任务不计入，父子传播任务不重复判定', () => {
    const first = item('a', [task('a1', today, '2026-10-10', 'engineer、other')])
    const second = item('b', [task('b1', '2026-10-08', '2026-10-12', 'ENGINEER')])
    expect(resourceOverlaps([first, second], today, '2026-10-19').find(person => person.person === 'engineer')?.overlapCount).toBe(2)
    second.plan!.tasks[0]!.sourceTaskId = 'a1'
    expect(resourceOverlaps([first, second], today, '2026-10-19').every(person => person.overlapCount === 0)).toBe(true)
    second.plan!.tasks[0]!.status = 'Completed'
    expect(resourceOverlaps([second], today, '2026-10-19')).toHaveLength(0)
  })
})

describe('逐项目跟进工作台', () => {
  const division: OrganizationUnit = { id: 'division', organizationId: 'company', name: '第一事业部', code: 'U1', kind: 'BusinessDivision', canManufacture: false, isActive: true, sortOrder: 1 }
  const team: OrganizationUnit = { ...division, id: 'team', parentUnitId: division.id, kind: 'Team', name: '研发组' }
  const membership = { unitId: team.id, username: 'PM', isPrimary: true }
  const directory = { memberships: [membership], managers: [] }
  const summaryOptions = { summaryOnly: true }

  it('有权查看的下级组织成员优先进入事业部，可手动切换并在重新进入时恢复默认', async () => {
    vi.mocked(api.readProjectWorkbench).mockResolvedValue({ ...data([]), scopes: ['company', 'division', 'sales'] })
    localStorage.setItem('plm.workbench.review.company.pm', 'sales')
    const wrapper = mountWorkbench({ organizationUnits: [division, team], organizationDirectory: directory,
      canViewAllWorkbench: true, canUseManagerView: true, preferManagedProjects: true })
    await flushPromises()
    const activeScope = () => wrapper.get('.wr-tabs button[aria-pressed="true"]').text()
    expect(activeScope()).toBe('事业部')
    expect(api.readProjectWorkbench).toHaveBeenNthCalledWith(1, '', 'token', 'division', summaryOptions)
    expect(localStorage.getItem('plm.workbench.review.company.pm')).toBe('sales')
    await wrapper.findAll('.wr-tabs button').find(button => button.text() === '公司')!.trigger('click')
    await flushPromises()
    expect(activeScope()).toBe('公司')
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(activeScope()).toBe('事业部')
    expect(vi.mocked(api.readProjectWorkbench).mock.calls.map(call => call[2])).toEqual(['division', 'company', 'division'])
    await wrapper.setProps({ active: false, organizationDirectory: { memberships: [], managers: [] }, canUseManagerView: false })
    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(activeScope()).toBe('公司')
    expect(localStorage.getItem('plm.workbench.review.company.pm')).toBe('company')
    wrapper.unmount()
  })

  it.each([
    { label: '只有组织归属', canViewAllWorkbench: false, units: [division, team] },
    { label: '事业部已停用', canViewAllWorkbench: true, units: [{ ...division, isActive: false }, team] },
    { label: '归属其他公司', canViewAllWorkbench: true, units: [division, team].map(unit => ({ ...unit, organizationId: 'other' })) },
  ])('$label 时使用现有的公司范围', async ({ canViewAllWorkbench, units }) => {
    vi.mocked(api.readProjectWorkbench).mockResolvedValue({ ...data([]), scopes: ['company'] })
    const wrapper = mountWorkbench({ organizationUnits: units, organizationDirectory: directory, canViewAllWorkbench })
    await flushPromises()
    expect(wrapper.get('.wr-tabs button[aria-pressed="true"]').text()).toBe('公司')
    expect(api.readProjectWorkbench).toHaveBeenCalledExactlyOnceWith('', 'token', 'company', summaryOptions)
    wrapper.unmount()
  })

  it('事业部范围被服务器拒绝后回到公司范围，页签切换时不重复请求失效范围', async () => {
    vi.mocked(api.readProjectWorkbench).mockRejectedValueOnce({ status: 403 })
      .mockResolvedValue({ ...data([]), scopes: ['company'] })
    const wrapper = mountWorkbench({ organizationUnits: [division, team], organizationDirectory: directory, canViewAllWorkbench: true })
    await flushPromises()
    expect(wrapper.get('.wr-tabs button[aria-pressed="true"]').text()).toBe('公司')
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(vi.mocked(api.readProjectWorkbench).mock.calls.map(call => call[2])).toEqual(['division', 'company'])
    wrapper.unmount()
  })

  it('项目经理每次进入默认查看本人负责的主项目和协同子项目', async () => {
    const own = item('own'), parent = item('parent'), child = item('child'), other = item('other')
    parent.project.primaryProjectManager = other.project.primaryProjectManager = 'other'
    child.project.primaryProjectManager = 'other'
    child.project.collaborativeProjectManagers = ['PM']
    child.project.parentProjectId = parent.project.id
    vi.mocked(api.readProjectWorkbench).mockResolvedValue({ ...data([own, parent, child, other]), scopes: ['company', 'sales'] })
    localStorage.setItem('plm.workbench.review.company.pm', 'company')
    const wrapper = mountWorkbench({ canUseManagerView: true, preferManagedProjects: true })
    await flushPromises()
    const selectedScope = () => wrapper.get('.wr-tabs button[aria-pressed="true"]').text()
    const projectCodes = () => wrapper.findAll('.wr-project-first b').map(code => code.text())
    expect(selectedScope()).toBe('我负责')
    expect(projectCodes()).toEqual(['P-parent', 'P-own'])
    expect(api.readProjectWorkbench).toHaveBeenNthCalledWith(1, 'manager', 'token', '', { summaryOnly: true })
    expect(wrapper.findAll('.wr-tabs button').map(button => button.text())).toContain('销售')
    await wrapper.findAll('.wr-tabs button').find(button => button.text() === '公司')!.trigger('click')
    await flushPromises()
    expect(selectedScope()).toBe('公司')
    expect(projectCodes()).toContain('P-other')
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(selectedScope()).toBe('我负责')
    expect(projectCodes()).not.toContain('P-other')
    wrapper.unmount()
  })

  it('未授权项目经理视角时保留原范围，也保留销售的我负责', async () => {
    vi.mocked(api.readProjectWorkbench).mockResolvedValue({ ...data([item()]), scopes: ['company', 'sales'] })
    localStorage.setItem('plm.workbench.review.company.pm', 'sales')
    const wrapper = mountWorkbench({ preferManagedProjects: true })
    await flushPromises()
    expect(wrapper.get('.wr-tabs button[aria-pressed="true"]').text()).toBe('我负责')
    expect(api.readProjectWorkbench).toHaveBeenNthCalledWith(1, '', 'token', 'sales', { summaryOnly: true })
    wrapper.unmount()
  })

  it('单一授权视角也可主动选择，清除后回到项目范围', async () => {
    const views: WorkbenchData['views'] = [{ key: 'engineer', label: '工程师' }]
    const participating = item('participating'), another = item('another')
    vi.mocked(api.readProjectWorkbench).mockImplementation(async (requestedView, _token, _scope, options) => ({
      ...data(options?.summaryOnly && requestedView === 'engineer' ? [participating] : [participating, another], 'engineer'), views, scopes: ['company'],
    }))
    const wrapper = mountWorkbench()
    await flushPromises()
    const selector = () => selectControl(wrapper, '工作台视角')
    expect(selector().attributes('placeholder')).toBe('工作台视角')
    expect(selector().findAll('[data-option]').map(option => option.text())).toEqual(['工程师'])
    expect(wrapper.findAll('.wr-project')).toHaveLength(2)
    selector().vm.$emit('update:modelValue', 'quality')
    expect(vi.mocked(api.readProjectWorkbench).mock.calls.filter(call => call[3]?.summaryOnly)).toHaveLength(1)
    selector().vm.$emit('update:modelValue', 'engineer')
    await flushPromises()
    expect(api.readProjectWorkbench).toHaveBeenCalledWith('engineer', 'token', '', summaryOptions)
    expect(selector().props('modelValue')).toBe('engineer')
    expect(wrapper.find('[aria-label="项目范围"] button[aria-pressed="true"]').exists()).toBe(false)
    expect(wrapper.findAll('.wr-project-first b').map(code => code.text())).toEqual(['P-participating'])
    selector().vm.$emit('update:modelValue', '')
    await flushPromises()
    expect(selector().props('modelValue')).toBe('')
    expect(wrapper.get('.wr-tabs button[aria-pressed="true"]').text()).toBe('公司')
    expect(wrapper.findAll('.wr-project')).toHaveLength(2)
    wrapper.unmount()
  })

  it('保留服务器提供的多视角选项，权限撤销后恢复上次范围并清除失效选项', async () => {
    const views: WorkbenchData['views'] = [{ key: 'engineer', label: '工程师' }, { key: 'quality', label: '质量' }]
    let denyQuality: (() => void) | undefined
    vi.mocked(api.readProjectWorkbench).mockImplementation(async (requestedView, _token, _scope, options) => {
      if (requestedView === 'quality') return await new Promise((_, reject) => { denyQuality = () => reject({ status: 403 }) })
      return { ...data([], 'engineer'), views: denyQuality && options?.summaryOnly ? views.slice(0, 1) : views, scopes: ['company', 'sales'] }
    })
    localStorage.setItem('plm.workbench.review.company.pm', 'sales')
    const wrapper = mountWorkbench()
    await flushPromises()
    const selector = () => selectControl(wrapper, '工作台视角')
    expect(selector().findAll('[data-option]').map(option => option.text())).toEqual(['工程师', '质量'])
    selector().vm.$emit('update:modelValue', 'quality')
    await wrapper.vm.$nextTick()
    expect(selector().props('disabled')).toBe(true)
    expect(selector().findAll('[data-option]')).toHaveLength(2)
    denyQuality!()
    await flushPromises()
    expect(selector().props('modelValue')).toBe('')
    expect(selector().findAll('[data-option]').map(option => option.text())).toEqual(['工程师'])
    expect(wrapper.get('.wr-tabs button[aria-pressed="true"]').text()).toBe('我负责')
    expect(vi.mocked(api.readProjectWorkbench).mock.calls.map(([view, , scope]) => [view, scope])).toEqual([['', 'sales'], ['quality', ''], ['', 'sales']])
    wrapper.unmount()
  })

  it('切换公司不沿用旧视角和选项，旧请求完成后不覆盖新公司', async () => {
    const views: WorkbenchData['views'] = [{ key: 'engineer', label: '工程师' }]
    let resolveOld: ((value: WorkbenchData) => void) | undefined
    vi.mocked(api.readProjectWorkbench).mockImplementation(async (view, token) => {
      if (view === 'engineer') return await new Promise(resolve => { resolveOld = resolve })
      return { ...data([], 'engineer'), views: token === 'token' ? views : [], scopes: ['company'] }
    })
    const wrapper = mountWorkbench()
    await flushPromises()
    selectControl(wrapper, '工作台视角').vm.$emit('update:modelValue', 'engineer')
    await wrapper.setProps({ companyId: 'new-company', token: 'new-token' })
    await flushPromises()
    expect(wrapper.find('.wr-workbench-view').exists()).toBe(false)
    resolveOld!({ ...data([item('old')], 'engineer'), views })
    await flushPromises()
    expect(wrapper.find('.wr-workbench-view').exists()).toBe(false)
    expect(wrapper.findAll('.wr-project')).toHaveLength(0)
    expect(api.readProjectWorkbench).toHaveBeenLastCalledWith('', 'new-token', 'company', summaryOptions)
    wrapper.unmount()
  })

  it('阶段和项目经理与事业部组合筛选，未生效计划不会误报进度阶段', async () => {
    const design=item('design'), assembly=item('assembly'), draft=item('draft'), missing=item('missing')
    design.project.executionUnitName='T2事业部';assembly.project.executionUnitName='T2事业部';draft.project.executionUnitName='T2事业部';missing.project.executionUnitName='T3事业部'
    assembly.plan!.currentStage='Assembly';assembly.plan!.tasks[0]!.stage='Assembly';assembly.project.primaryProjectManager='PM'
    draft.plan!.approvalStatus='Draft';draft.project.primaryProjectManager='boss'
    missing.plan=null;missing.project.primaryProjectManager=undefined
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([design,assembly,draft,missing]))
    const wrapper=mountWorkbench();await flushPromises()
    expect(wrapper.findAll('.wr-project-second').map(row=>row.text())).toEqual(expect.arrayContaining([expect.stringContaining('设计'),expect.stringContaining('装配'),expect.stringContaining('计划未生效'),expect.stringContaining('未排程')]))
    expect(wrapper.find('.wr-project-second').text()).not.toContain('主设计')
    await wrapper.get('[aria-label="筛选事业部"]').setValue('T2事业部')
    await wrapper.get('[aria-label="筛选阶段"]').setValue('设计')
    selectControl(wrapper, '筛选项目经理').vm.$emit('update:modelValue', 'pm');await flushPromises()
    expect(wrapper.findAll('.wr-project-first b').map(code=>code.text())).toEqual(['P-design'])
    await wrapper.get('[aria-label="筛选阶段"]').setValue('装配');await flushPromises()
    expect(wrapper.findAll('.wr-project-first b').map(code=>code.text())).toEqual(['P-assembly'])
    await wrapper.get('[aria-label="筛选阶段"]').setValue('设计')
    selectControl(wrapper, '筛选项目经理').vm.$emit('update:modelValue', 'boss');await flushPromises()
    expect(wrapper.findAll('.wr-project')).toHaveLength(0)
    await wrapper.get('[aria-label="筛选阶段"]').setValue('');await flushPromises()
    expect(wrapper.findAll('.wr-project-first b').map(code=>code.text())).toEqual(['P-draft'])
    await wrapper.get('[aria-label="筛选事业部"]').setValue('T3事业部')
    selectControl(wrapper, '筛选项目经理').vm.$emit('update:modelValue', '__unassigned');await flushPromises()
    expect(wrapper.findAll('.wr-project-first b').map(code=>code.text())).toEqual(['P-missing'])
    wrapper.unmount()
  })

  it('按立项信息的项目编号自然倒序排列，包括缺少立项日期的项目', async () => {
    const smaller = item('9')
    const larger = item('10')
    const largest = item('100')
    smaller.project.createdAt = '2026-10-12T08:00:00Z'
    larger.project.createdAt = '2026-01-01T08:00:00Z'
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([smaller, largest, larger]))
    const wrapper = mountWorkbench()
    await flushPromises()
    expect(wrapper.findAll('.wr-project-first b').map(code => code.text())).toEqual(['P-100', 'P-10', 'P-9'])
    wrapper.unmount()
  })

  it('首屏不等待业务详情，不为46个项目读取完整OPL', async () => {
    const projects=Array.from({length:46},(_,i)=>({...item(String(i)),oplOpenCount:i}))
    const finishes = new Map<string, (value: WorkbenchData) => void>()
    let completed = false
    vi.mocked(api.readProjectWorkbench).mockImplementation((_view,_token,_scope,options)=>options?.projectId ? completed ? Promise.resolve(data(projects)) : new Promise(resolve=>{finishes.set(options.projectId!,resolve)}) : Promise.resolve(data(projects)))
    const wrapper=mountWorkbench();await flushPromises()
    expect(wrapper.findAll('.wr-project')).toHaveLength(46)
    expect(wrapper.findAll('.wr-project')[1]!.text()).not.toContain('OPL')
    expect(wrapper.find('.wr-project-first time').exists()).toBe(false)
    expect(wrapper.find('.wr-project-second').text()).toContain('设计')
    expect(api.readProjectOpl).toHaveBeenCalledTimes(1)
    expect(api.readProjectOpl).toHaveBeenCalledWith('45','token',false)
    expect(finishes.size).toBeLessThanOrEqual(2)
    completed = true
    for (const finish of finishes.values()) finish(data(projects));await flushPromises()
    wrapper.unmount()
  })

  it('事业部按组织层级排序，进度只突出当前阶段', async () => {
    const first=item('t3'), second=item('t2'), childUnit=item('team')
    first.project.executionUnitName='T3事业部';second.project.executionUnitName='T2事业部';childUnit.project.executionUnitName='T2部门'
    first.plan!.currentStage='Assembly'
    first.plan!.stages=[{code:'Design',name:'设计'},{code:'Assembly',name:'装配'},{code:'Commissioning',name:'调试'}]
    first.plan!.tasks=[{...task('design'),status:'Completed'},{...task('assembly'),stage:'Assembly'},{...task('commissioning'),stage:'Commissioning'}]
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([first,second,childUnit]))
    const wrapper=mountWorkbench();await flushPromises()
    await wrapper.setProps({organizationUnits:[
      {id:'t3',organizationId:'company',name:'T3事业部',code:'T3',kind:'BusinessDivision',sortOrder:20,isActive:true,canManufacture:true},
      {id:'dept',parentUnitId:'t2',organizationId:'company',name:'T2部门',code:'D',kind:'Department',sortOrder:99,isActive:true,canManufacture:true},
      {id:'t2',organizationId:'company',name:'T2事业部',code:'T2',kind:'BusinessDivision',sortOrder:10,isActive:true,canManufacture:true}
    ]})
    expect(wrapper.findAll('[aria-label="筛选事业部"] option').map(option=>option.text())).toEqual(['全部事业部','T2事业部','T2部门','T3事业部'])
    expect(wrapper.find('[aria-label="项目排序"]').exists()).toBe(false)
    expect(wrapper.find('input[type=checkbox]').exists()).toBe(false)
    await wrapper.get('[aria-label="选择项目 P-t3"]').trigger('click');await flushPromises()
    expect(wrapper.get('[aria-label="项目阶段进度"] [aria-current="step"]').text()).toBe('装配')
    expect(wrapper.findAll('.wr-phases .done').map(phase=>phase.text())).toEqual(['设计'])
    expect(wrapper.findAll('.wr-phases i')).toHaveLength(3)
    wrapper.unmount()
  })

  it('两行项目选择、公司范围切换与子项目日志', async () => {
    const root=item(), other=item('second'), child=item('child'); child.project.parentProjectId='root'
    vi.mocked(api.readProjectWorkbench).mockResolvedValue({...data([root,other,child]),scopes:['personal','company']})
    vi.mocked(api.readProjectOverviewRecords).mockResolvedValue([{ id: 'note', action: 'project.manager-note', actor: 'pm', entityType: 'Project', entityId: 'child', detail: '子项目准备完成', occurredAt: today }])
    const wrapper=mountWorkbench(); await flushPromises()
    expect(wrapper.findAll('.wr-project')).toHaveLength(2)
    expect(wrapper.get('.wr-project-second').text()).toContain('姓名待补充')
    expect(wrapper.get('.wr-identity').text()).toContain('P-second')
    await wrapper.get('[aria-label="下一项目"]').trigger('click'); await flushPromises()
    expect(wrapper.get('.wr-identity').text()).toContain('P-root')
    await wrapper.findAll('button').find(button=>button.text()==='公司')!.trigger('click'); await flushPromises()
    expect(api.readProjectWorkbench).toHaveBeenCalledWith('', 'token', 'company', {summaryOnly:true})
    await wrapper.get('[aria-label="选择项目 P-root"]').trigger('click'); await flushPromises()
    const log = wrapper.get('[aria-label="项目日志"]')
    expect(log.text()).toContain('P-child')
    expect(log.text()).toContain('子项目准备完成')
    expect(wrapper.find('[aria-label="子项目总览"]').exists()).toBe(false)
    wrapper.unmount()
  })
  it('OPL按编号由新到旧排序，保存保留附件、版本和所属项目', async () => {
    const base={projectId:'root',number:1,description:'普通问题',priority:'普通',status:'待处理',owner:'engineer',dueDate:'2099-01-01',solution:'待复测',createdBy:'pm',createdAt:'',updatedBy:'pm',updatedAt:'',completedAt:null,rowVersion:7,attachments:[{id:'file',name:'图纸.pdf',length:1}],relatedProjectId:'child'}
    const rows=[{issue:{...base,id:'ordinary',number:3},canEdit:true,canComplete:true},{issue:{...base,id:'late',number:2,description:'逾期问题',dueDate:'2020-01-01'},canEdit:true,canComplete:true},{issue:{...base,id:'urgent',number:1,priority:'紧急',description:'紧急问题'},canEdit:true,canComplete:true}]
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([item()]))
    const list = { rows, people: [] }
    let finishEditor!: (value: typeof list) => void
    vi.mocked(api.readProjectOpl).mockImplementation((_project, _token, includePeople = true) =>
      includePeople ? new Promise(resolve => { finishEditor = resolve }) : Promise.resolve(list))
    vi.mocked(api.saveProjectOpl).mockResolvedValue(rows[0]!.issue)
    const wrapper=mountWorkbench()
    await vi.waitFor(async () => { await flushPromises(); expect(wrapper.findAll('.wr-opl tbody tr')).toHaveLength(3) })
    const columns = wrapper.get('.wr-opl thead').text()
    expect(columns).toContain('提交日期')
    for (const label of ['附件', '完成日期', '图纸数量', '最近发布日期', '提交人']) expect(columns).not.toContain(label)
    expect(wrapper.findAll('.wr-opl tbody tr').map(row=>row.text())).toEqual([expect.stringContaining('普通问题'),expect.stringContaining('逾期问题'),expect.stringContaining('紧急问题')])
    await wrapper.get('.wr-opl tbody tr:first-child').trigger('click'); await flushPromises()
    const drawer = wrapper.get('.opl-drawer')
    expect(drawer.get<HTMLTextAreaElement>('textarea[aria-label="问题描述"]').element.value).toBe('普通问题')
    expect(drawer.text()).toContain('正在补齐问题资料')
    await drawer.get('.opl-form').trigger('submit')
    expect(api.saveProjectOpl).not.toHaveBeenCalled()
    finishEditor({ ...list })
    await flushPromises()
    await drawer.findAll('button').find(button => button.text() === '取消')!.trigger('click')
    await wrapper.get('.wr-opl tbody tr:first-child').trigger('click')
    expect(vi.mocked(api.readProjectOpl).mock.calls.filter(([, , includePeople]) => includePeople !== false)).toHaveLength(1)
    await wrapper.get('.opl-drawer .opl-form').trigger('submit');await flushPromises()
    expect(api.saveProjectOpl).toHaveBeenCalledWith('root','ordinary',expect.objectContaining({expectedRowVersion:7,attachmentIds:['file'],relatedProjectId:'child'}),[],'token')
    wrapper.unmount()
  })
  it('项目日志按实际项目权限提供编辑和待办设置，保存后刷新', async () => {
    const entry = item()
    entry.project.permissionSchemaVersion = 2
    entry.project.effectiveProjectPermissions = ['project.tab.records.view', 'project.record.manage', 'project.content.write']
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([entry]))
    const log = { id: 'log', actor: 'pm', action: 'project.manager-note', entityType: 'Project', entityId: 'root', detail: '例会结论', occurredAt: today }
    vi.mocked(api.addProjectManagerNote).mockImplementation(async () => {
      vi.mocked(api.readProjectOverviewRecords).mockResolvedValue([log])
      return log
    })
    const wrapper = mountWorkbench(); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '新增日志')!.trigger('click'); await flushPromises()
    const editor = wrapper.get('.pdm-project-record-drawer')
    expect(editor.find('[aria-label="待办设置"]').exists()).toBe(true)
    await editor.get('textarea').setValue('例会结论')
    await editor.findAll('button').find(button => button.text() === '保存记录')!.trigger('click'); await flushPromises()
    expect(api.addProjectManagerNote).toHaveBeenCalledWith('root', '例会结论', 'token')
    expect(api.createProjectTodo).not.toHaveBeenCalled()
    expect(wrapper.get('[aria-label="项目日志"]').text()).toContain('例会结论')
    wrapper.unmount()
  })
  it('缺少项目记录页签权限时不会读取项目日志', async () => {
    const entry = item()
    entry.project.permissionSchemaVersion = 2
    entry.project.effectiveProjectPermissions = ['project.content.write']
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([entry]))
    const wrapper = mountWorkbench(); await flushPromises()
    expect(wrapper.get('[aria-label="项目日志"]').text()).toContain('当前账号没有查看项目日志的权限')
    expect(api.readProjectOverviewRecords).not.toHaveBeenCalled()
    expect(wrapper.text()).not.toContain('新增日志')
    wrapper.unmount()
  })
  it('旧项目记录的迟到响应不会覆盖新选中项目，失败提示为中文', async () => {
    let resolveOld!: (value: any[]) => void
    vi.mocked(api.readProjectWorkbench).mockResolvedValue(data([item(),item('second')]))
    vi.mocked(api.readProjectOverviewRecords).mockImplementation(id=>id==='root'?new Promise(resolve=>{resolveOld=resolve}):Promise.resolve([{id:'new',occurredAt:'2026-10-12',actor:'pm',action:'project.manager-note',entityType:'Project',entityId:'second',detail:'新项目结论'}]))
    const wrapper=mountWorkbench();await flushPromises()
    await wrapper.get('[aria-label="选择项目 P-root"]').trigger('click');await flushPromises()
    await wrapper.get('[aria-label="选择项目 P-second"]').trigger('click');await flushPromises()
    resolveOld([{id:'old',occurredAt:'2026-10-12',actor:'pm',action:'project.manager-note',entityType:'Project',entityId:'root',detail:'旧项目结论'}]);await flushPromises()
    expect(wrapper.get('[aria-label="项目日志"]').text()).toContain('新项目结论')
    expect(wrapper.text()).not.toContain('旧项目结论')
    vi.mocked(api.readProjectWorkbench).mockRejectedValueOnce(new Error('Failed to fetch'))
    await wrapper.get('.wr-projects > header button').trigger('click');await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toContain('项目总览读取失败')
    expect(wrapper.find('.wr-content').exists()).toBe(false)
    wrapper.unmount()
  })
})
