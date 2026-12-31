import ElementPlus, { ElDatePicker, ElInputNumber, ElSelect, ElSlider, ElMessageBox } from 'element-plus'
import { mount, flushPromises } from '@vue/test-utils'
import { beforeEach, afterEach, describe, it, expect, vi } from 'vitest'
import ProjectPlanManager from '../src/components/ProjectPlanManager.vue'
import type { ProjectPlan, ProjectPlanTemplate, ProjectSummary } from '../src/types'
import { userDisplayNameKey } from '../src/userDisplay'
import { ElMessage } from '../src/statusMessage'

const api = vi.hoisted(() => ({
  createAuxiliaryPlan: vi.fn(), updateAuxiliaryPlan: vi.fn(), requestJson: vi.fn(), generateProjectPlan: vi.fn(), deleteProjectPlan: vi.fn(), supplementProjectPlanStageSchedule: vi.fn(), submitProjectPlanBaseline: vi.fn(), submitProjectPlanChange: vi.fn(), abandonProjectPlanChange: vi.fn(),
  listProjectPlanTemplates: vi.fn(), getProjectPositionMembers: vi.fn().mockResolvedValue({ positions: [], members: {} }), listProjectPlanVersions: vi.fn(), readProjectPlan: vi.fn(), readProjectPlanAssignees: vi.fn().mockResolvedValue([]), readProjectPlanPortfolio: vi.fn(),
  reuseProjectPlan: vi.fn(), saveProjectPlan: vi.fn(), saveProjectPlanHolidays: vi.fn(), saveProjectPlanTemplate: vi.fn(),
  updateProjectPlanTaskProgress: vi.fn(), getProjectExportMetadata: vi.fn(),
}))
vi.mock('../src/api', () => api)
const childSchedules = vi.hoisted(() => ({ previewChildPlanDates: vi.fn(), saveChildPlanDates: vi.fn() }))
vi.mock('../src/childPlanSchedule', () => childSchedules)
const statusContent = vi.hoisted(() => ({ loadGlobalStatusContent: vi.fn() }))
vi.mock('../src/globalStatusContent', () => statusContent)
const planExport = vi.hoisted(() => ({ exportProjectPlansExcel: vi.fn(), exportProjectPlansPdf: vi.fn() }))
vi.mock('../src/projectPlanExport', async (importOriginal) => ({ ...await importOriginal<typeof import('../src/projectPlanExport')>(), ...planExport }))

const base = { owner: 'pm', primaryProjectManager: 'pm', collaborativeProjectManagers: [], designLeads: [], designers: [], quantity: 1, serialNumbers: [], responsibleUsers: [] }
const root = { ...base, id: 'root', name: '主项目', code: 'P1', customerName: '测试客户', projectTypeCode: '自动化设备', deviceModel: 'AK-1', serialNumbers: ['70000032'], executionUnitName: 'T3事业部', designLead: 'designer', designers: ['designer'] } as unknown as ProjectSummary
const child = { ...base, id: 'child', name: '设备一', code: 'P1-1', parentProjectId: 'root', effectiveProjectPermissions: ['project.plan.edit'] } as unknown as ProjectSummary
const target = { ...child, id: 'target', name: '设备二', code: 'P1-2' }
const approvedTarget = { ...child, id: 'approved', name: '设备三', code: 'P1-3' }
const stages = [{ code: 'custom-review', name: '方案确认' }, { code: 'custom-handover', name: '交付' }]
const metadata = { createdBy: 'admin', createdAt: '2026-09-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-10T00:00:00Z' }
const draft = {
  ...metadata,
  id: 'plan', projectId: 'child', templateId: 'template', templateName: '设备模板', currentStage: 'custom-review',
  approvalStatus: 'Draft', stages, baselineVersion: 0, plannedStart: '2026-09-10', plannedFinish: '2026-09-15', forecastFinish: '2026-09-15', rowVersion: 1,
  tasks: [{ id: 'task', name: '方案检查', stage: 'custom-review', plannedStart: '2026-09-10', plannedFinish: '2026-09-15', durationDays: 6, status: 'NotStarted', completionPercent: 0, weight: 1, isRequired: true, isMilestone: false, predecessorTaskIds: [], sortOrder: 10 }],
} as ProjectPlan
const template = { ...metadata, id: 'template', name: '设备模板', isActive: true, createdBy: 'admin', rowVersion: 1, stages, tasks: [{ id: 'tt', name: '方案检查', stage: 'custom-review', durationRatio: .5, predecessorSortOrders: [], weight: 1, isRequired: true, isMilestone: false, defaultAssigneeRole: 'ProjectManager', sortOrder: 10 }] } as ProjectPlanTemplate
const wrappers: ReturnType<typeof mount>[] = []
function render(project = child, requestedTaskId?: string) {
  const names: Record<string, string> = { pm: '刘鹏搏', designer: '马文豪' }
  const wrapper = mount(ProjectPlanManager, { attachTo: document.body, props: { requestedTaskId, project, projects: [root, child, target, approvedTarget], companyName: '昆山阿普顿自动化系统有限公司', token: 'test', currentUsername: 'pm', currentRole: 'ProjectManager', developer: false, canEdit: true, canManageSystemTemplates: false }, global: { plugins: [ElementPlus], provide: { [userDisplayNameKey as symbol]: (username?: string | null, emptyText = '—') => username ? names[username] ?? username : emptyText } } })
  wrappers.push(wrapper)
  return wrapper
}
function deleteMenuItem(wrapper: import('@vue/test-utils').VueWrapper) {
  const trigger = wrapper.findAll('button').find(item => item.text() === '更多操作')
  if (trigger?.attributes('aria-expanded') !== 'true') trigger?.element.click()
  const item = [...document.querySelectorAll<HTMLElement>('[role=menuitem]')].find(element => element.textContent?.trim() === '删除计划')
  return { attributes: (name: string) => name === 'disabled'
    ? item?.getAttribute('aria-disabled') === 'true' ? '' : undefined
    : item?.getAttribute(name) ?? undefined }
}
async function clickText(text: string) {
  if (['新建副计划', '删除计划', '复制计划', '计划模板', '导出计划', '假期'].includes(text)) {
    const trigger = [...document.querySelectorAll<HTMLButtonElement>('.pdm-plan-toolbar button')].find(item => item.textContent?.trim() === '更多操作')
    if (trigger?.getAttribute('aria-expanded') !== 'true') trigger?.click()
    await flushPromises()
  }
  const button = [...document.querySelectorAll<HTMLElement>('button, [role=menuitem]')].find(item => item.textContent?.trim() === text)
  expect(button, text).toBeTruthy()
  button!.click()
  await flushPromises()
}
async function openAllChildPlans() {
  await clickText('编辑子计划')
  const all = [...document.querySelectorAll<HTMLButtonElement>('.pdm-child-plan-tabs button')]
    .find(button => button.textContent?.startsWith('全部子项目'))
  expect(all).toBeTruthy()
  all!.click()
  await flushPromises()
}
beforeEach(() => {
  vi.clearAllMocks()
  statusContent.loadGlobalStatusContent.mockResolvedValue({ holidayCalendars: [{ year: 2026, papers: ['https://www.gov.cn/zhengce/zhengceku/202511/content_7047091.htm'], days: [
    { name: '国庆节', date: '2026-09-20', isOffDay: false },
    { name: '中秋节', date: '2026-09-25', isOffDay: true },
    { name: '中秋节', date: '2026-09-27', isOffDay: true },
  ] }] })
  api.listProjectPlanTemplates.mockResolvedValue([structuredClone(template)])
  api.readProjectPlan.mockResolvedValue(structuredClone(draft))
  api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
    { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: false },
    { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: structuredClone(draft) },
    { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', hasPlan: false },
    { projectId: 'approved', projectCode: 'P1-3', projectName: '设备三', hasPlan: true, plan: { ...structuredClone(draft), projectId: 'approved', approvalStatus: 'Approved' } },
  ] })
  api.saveProjectPlan.mockResolvedValue(structuredClone(draft))
  api.getProjectExportMetadata.mockResolvedValue({ title: '项目计划', company: '昆山阿普顿自动化系统有限公司', scope: '项目', versionLabel: '版本', version: 'W1', exportedAt: '2026-10-15T00:00:00Z', exportedBy: 'pm', fields: [] })
})
afterEach(() => { wrappers.splice(0).forEach(item => item.unmount()); document.body.innerHTML = ''; vi.restoreAllMocks() })

describe('项目计划基线和配置', () => {
  function authorized(project: ProjectSummary, ...actions: string[]) {
    return { ...project, permissionSchemaVersion: 2, effectiveProjectPermissions: [
      'project.view', 'project.plan.edit', 'project.content.write', 'project.tab.project-plan.view', 'project.plan.view',
      ...actions.map(action => 'project.plan.' + action),
    ] }
  }
  it('计划总权限不代替创建、更新、提交和删除，重新生成已有草稿须同时具备创建和更新权限', async () => {
    const wrapper = render(authorized(child, 'create'))
    await flushPromises()
    expect(wrapper.text()).not.toContain('重新生成')
    expect(wrapper.text()).not.toContain('批量调整')
    const submitButton = () => wrapper.findAll('button').find(button => button.text() === '提交基线')
    expect(submitButton()).toBeUndefined()
    await wrapper.setProps({ project: authorized(child, 'update', 'submit') })
    expect(submitButton()?.exists()).toBe(true)
    expect(wrapper.text()).toContain('批量调整')
    expect(wrapper.text()).not.toContain('重新生成')
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    await wrapper.setProps({ project: authorized(child, 'update', 'create') })
    expect(wrapper.text()).toContain('重新生成')
    expect(submitButton()).toBeUndefined()
    await wrapper.setProps({ project: authorized(child, 'delete') })
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeUndefined()
    expect(wrapper.text()).not.toContain('批量调整')
  })
  it('提交首版基线后立即展示 V1 生效状态，取消确认时不发请求', async () => {
    const dialog = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValue('confirm' as never)
    api.submitProjectPlanBaseline.mockResolvedValue({ ...draft, approvalStatus: 'Approved', baselineVersion: 1, rowVersion: 2 })
    const wrapper = render(authorized(child, 'submit'))
    await flushPromises()
    await clickText('提交基线')
    expect(api.submitProjectPlanBaseline).not.toHaveBeenCalled()
    await clickText('提交基线')
    expect(dialog).toHaveBeenLastCalledWith(expect.stringContaining('基线V1并立即生效'), '提交基线', expect.any(Object))
    expect(api.submitProjectPlanBaseline).toHaveBeenCalledWith(child.id, draft.rowVersion, 'test')
    expect(wrapper.text()).toContain('V1')
    expect(wrapper.findAll('button').some(button => button.text() === '提交基线')).toBe(false)
  })
  it('进度、阶段和变更分别授权，撤销进度后任务弹窗同步只读', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved' })
    const wrapper = render(authorized(child, 'stage'))
    await flushPromises()
    expect(wrapper.text()).not.toContain('暂停/取消/终止')
    expect(wrapper.text()).not.toContain('变更计划')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(false)
    await wrapper.setProps({ project: authorized(child, 'progress') })
    expect(wrapper.text()).not.toContain('暂停/取消/终止')
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(true)
    await wrapper.get('.pdm-gantt-info-row.is-task').trigger('click')
    await flushPromises()
    expect(wrapper.getComponent(ElSlider).props('disabled')).toBe(false)
    await wrapper.setProps({ project: authorized(child, 'change') })
    expect(wrapper.text()).toContain('变更计划')
    expect(wrapper.getComponent(ElSlider).props('disabled')).toBe(true)
    expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
  })
  it('复制计划校验主项目、来源和每个目标的复用权限，新增目标另核创建权限', async () => {
    const wrapper = render(authorized(root, 'reuse'))
    await wrapper.setProps({ projects: [root, authorized(child, 'reuse'), authorized(target, 'reuse'), authorized(approvedTarget)] })
    await flushPromises()
    await clickText('复制计划')
    const confirm = () => [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.trim() === '确认复制')!
    expect(confirm().disabled).toBe(true)
    await wrapper.setProps({ projects: [root, authorized(child, 'reuse'), authorized(target, 'reuse', 'create'), authorized(approvedTarget)] })
    await flushPromises()
    const selectAll = document.querySelector<HTMLInputElement>('.pdm-plan-targets__header input')!
    selectAll.click()
    await flushPromises()
    expect(confirm().disabled).toBe(false)
    await wrapper.setProps({ projects: [root, authorized(child), authorized(target, 'reuse', 'create'), authorized(approvedTarget)] })
    expect(confirm().disabled).toBe(true)
    expect(api.reuseProjectPlan).not.toHaveBeenCalled()
  })
  it('工具栏的阶段和责任人组合筛选保留阶段行，支持待分配且不改变原计划', async () => {
    const task = structuredClone(draft.tasks[0]!)
    const source = { ...structuredClone(draft), tasks: [
      { ...task, id: 'mechanical', name: '机械方案评审', assignee: 'pm' },
      { ...task, id: 'electrical', name: '电气方案评审', assignee: 'designer' },
      { ...task, id: 'handover', name: '交付资料整理', stage: 'custom-handover', assignee: 'designer' },
      { ...task, id: 'training', name: '交付培训', stage: 'custom-handover' },
    ] }
    const snapshot = JSON.stringify(source)
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    const names = () => wrapper.findAll('.pdm-gantt-info-row.is-task .pdm-gantt-name strong').map(item => item.text())
    const selects = wrapper.get('.pdm-plan-toolbar .pdm-plan-filters').findAllComponents(ElSelect)
    expect(wrapper.find('input[aria-label="筛选任务"]').exists()).toBe(false)
    const ticks = wrapper.get('.pdm-gantt-timeline-head').text()
    selects[0]!.vm.$emit('update:modelValue', ['方案确认']); await flushPromises()
    expect(names()).toEqual(['机械方案评审', '电气方案评审'])
    expect(wrapper.findAll('.pdm-gantt-info-row.is-stage')).toHaveLength(1)
    expect(wrapper.get('.pdm-gantt-timeline-head').text()).toBe(ticks)
    selects[1]!.vm.$emit('update:modelValue', ['__unassigned__']); await flushPromises()
    expect(wrapper.text()).toContain('暂无符合筛选条件的任务')
    expect(wrapper.find('.pdm-gantt-shell').exists()).toBe(false)
    selects[1]!.vm.$emit('update:modelValue', ['designer']); await flushPromises()
    expect(names()).toEqual(['电气方案评审'])
    selects[0]!.vm.$emit('update:modelValue', ['方案确认', '交付'])
    selects[1]!.vm.$emit('update:modelValue', ['pm', 'designer']); await flushPromises()
    expect(names()).toEqual(['机械方案评审', '电气方案评审', '交付资料整理'])
    selects[1]!.vm.$emit('update:modelValue', ['__unassigned__']); await flushPromises()
    expect(names()).toEqual(['交付培训'])
    expect(wrapper.find('.pdm-plan-filters [role=status]').text()).toBe('匹配 1 / 4 项任务')
    await wrapper.find('.pdm-plan-filters').findAll('button').find(button => button.text() === '清空筛选')!.trigger('click')
    expect(names()).toHaveLength(4)
    expect(wrapper.findAll('.pdm-gantt-info-row')).toHaveLength(wrapper.findAll('.pdm-gantt-timeline-row').length)
    expect(JSON.stringify(source)).toBe(snapshot)
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })

  it('主子项目都没有计划时不生成甘特图占位行，保留编辑入口', async () => {
    api.readProjectPlan.mockResolvedValue(null)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', projects: [
      { projectId: 'root', projectCode: 'P1', isRoot: true, hasPlan: false },
      { projectId: 'child', projectCode: 'P1-1', hasPlan: false },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.find('.pdm-gantt-shell').exists()).toBe(false)
    expect(wrapper.get('.pdm-plan-empty').text()).toContain('尚未建立项目计划')
    expect(wrapper.get('.pdm-plan-toolbar').text()).toContain('编辑主计划')
    wrapper.unmount()
  })

  it('单个主项目初次折叠，展开后仍可编辑，创建副计划时可手选项目', async () => {
    const master = { ...structuredClone(draft), projectId: 'root', id: 'master' }
    api.readProjectPlan.mockResolvedValue(master)
    const portfolio = { rootProjectId: root.id, projects: [
      { projectId: root.id, projectCode: root.code, projectName: root.name, isRoot: true, hasPlan: true, plan: master },
    ] }
    api.readProjectPlanPortfolio.mockResolvedValue(portfolio)
    const wrapper = render(root)
    await wrapper.setProps({ projects: [root] })
    await flushPromises()
    const row = wrapper.get('.pdm-gantt-info-row.is-project')
    expect(row.text()).toContain(root.code)
    expect(row.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find('.is-task').exists()).toBe(false)
    await row.trigger('click')
    expect(wrapper.get('.is-task').text()).toContain('方案检查')
    await wrapper.setProps({ projects: [root, child] })
    await clickText('新建副计划')
    const form = document.querySelector('.pdm-auxiliary-form')!
    expect(form.textContent).toContain('P1 · 主项目')
    const selector = wrapper.findAllComponents(ElSelect).find(c => c.attributes('aria-label') === '归属项目'
      || c.props('placeholder') === '搜索项目号或名称')!
    selector.vm.$emit('update:modelValue', child.id)
    await flushPromises()
    const input = form.querySelector<HTMLInputElement>('input[aria-label="副计划名称"]')!
    input.value = '现场整改'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    const saved = { ...master, id: 'aux', projectId: child.id, tasks: [], auxiliary: { name: '现场整改' } }
    api.createAuxiliaryPlan.mockResolvedValue(saved)
    api.readProjectPlanPortfolio.mockResolvedValue({ ...portfolio, auxiliaryPlans: [
      { projectId: child.id, projectCode: child.code, projectName: child.name, plan: saved },
    ] })
    await flushPromises()
    await clickText('创建副计划')
    expect(api.createAuxiliaryPlan).toHaveBeenCalledWith(child.id,
      { name: '现场整改', rootProjectId: root.id, copySchedule: false, owner: null, notes: null }, 'test')
    expect(wrapper.get('.pdm-auxiliary-link').text()).toContain('现场整改')
    await wrapper.get('.pdm-auxiliary-link').trigger('click')
    expect(wrapper.find('[aria-label="在方案确认新增自定义任务"]').exists()).toBe(true)
    expect(wrapper.get('.pdm-plan-toolbar').text()).not.toContain('提交基线')
    expect(wrapper.get('.pdm-plan-toolbar').text()).not.toContain('重新生成')
  })

  it('在子项目新建副计划只能选本组有创建权限的项目，模板按目标读取', async () => {
    const other = { ...child, id: 'other', parentProjectId: 'different', code: 'P1-11', name: '同前缀无关设备' }
    const matchingRoot = { ...root, effectiveProjectPermissions: ['project.plan.edit'] }
    const available = { ...template, id: 'personal', name: '个人设备模板' }
    api.listProjectPlanTemplates.mockResolvedValue([available])
    const wrapper = render(child)
    await wrapper.setProps({ projects: [other, matchingRoot, child, target, { ...approvedTarget, effectiveProjectPermissions: [] }] })
    await flushPromises()
    await clickText('新建副计划')
    const selector = wrapper.findAllComponents(ElSelect).find(c => c.props('placeholder') === '搜索项目号或名称')!
    expect(selector.props('modelValue')).toBe(child.id)
    const form = document.querySelector('.pdm-auxiliary-form')!
    const name = form.querySelector<HTMLInputElement>('input[aria-label="副计划名称"]')!
    name.value = '按模板生成'
    name.dispatchEvent(new Event('input', { bubbles: true }))
    for (const invalid of [other.id, approvedTarget.id]) {
      selector.vm.$emit('update:modelValue', invalid)
      await flushPromises()
      form.dispatchEvent(new Event('submit', { bubbles: true }))
      expect(api.createAuxiliaryPlan).not.toHaveBeenCalled()
    }
    selector.vm.$emit('update:modelValue', root.id)
    await flushPromises()
    expect(form.textContent).toContain('P1 · 主项目')
    selector.vm.$emit('update:modelValue', target.id)
    await flushPromises()
    form.querySelector<HTMLInputElement>('input[value="template"]')!.click()
    await flushPromises()
    expect(api.listProjectPlanTemplates).toHaveBeenLastCalledWith('test', false, target.id)
    expect(form.textContent).toContain('个人设备模板')
    api.createAuxiliaryPlan.mockResolvedValue({ ...draft, id: 'added', projectId: target.id, auxiliary: { name: '按模板生成' } })
    await clickText('创建副计划')
    expect(api.createAuxiliaryPlan).toHaveBeenCalledWith(target.id, expect.objectContaining({
      templateId: available.id, rootProjectId: root.id, startDate: expect.stringMatching(/^\d{4}-\d\d-\d\d$/), totalDurationDays: 60, copySchedule: false,
    }), 'test')
  })

  it('计划列表直接点同名阶段只修改所在的主计划、独立子计划或副计划，保留展开状态', async () => {
    const master = { ...structuredClone(draft), id: 'master', projectId: root.id, rowVersion: 13 }
    const sub = { ...structuredClone(draft), rowVersion: 16 }
    const extra = { ...structuredClone(sub), id: 'extra', auxiliary: { name: '试装计划' }, rowVersion: 3 }
    const item = (p: ProjectSummary, plan: ProjectPlan) => ({ projectId: p.id, projectCode: p.code, projectName: p.name, isRoot: plan === master, hasPlan: true, plan })
    const data = { rootProjectId: root.id, projects: [item(root, master), item(child, sub)],
      auxiliaryPlans: [item(child, extra)] }
    api.readProjectPlan.mockResolvedValue(master)
    api.readProjectPlanPortfolio.mockImplementation(async () => structuredClone(data))
    const wrapper = render(root)
    await flushPromises()
    for (const row of wrapper.findAll('.pdm-gantt-info-row.is-project')) await row.trigger('click')
    const rows = () => wrapper.findAll('.pdm-gantt-info-row.is-stage')
    expect(rows().map(row => row.get('strong').text())).toEqual(['方案确认','方案确认','方案确认','交付'])
    const current = [master, sub, extra]
    for (const [index, owner] of current.entries()) {
      const expanded = rows()[index]!.attributes('aria-expanded')
      await rows()[index]!.get('[aria-label="修改阶段名称 方案确认"]').trigger('click')
      await flushPromises()
      expect(rows()[index]!.attributes('aria-expanded')).toBe(expanded)
      const name = document.querySelector<HTMLInputElement>('.pdm-plan-stage-editor input')!
      name.value = '阶段' + index
      name.dispatchEvent(new Event('input', { bubbles: true }))
      const version = owner.rowVersion
      api.saveProjectPlan.mockImplementationOnce(async (_target, input) => {
        Object.assign(owner, { stages: JSON.parse(JSON.stringify(input.stages)), rowVersion: version + 1 })
        return structuredClone(owner)
      })
      await clickText('保存阶段')
      expect(api.saveProjectPlan).toHaveBeenLastCalledWith(owner.auxiliary
        ? { projectId: child.id, auxiliaryId: extra.id } : owner.projectId,
      expect.objectContaining({ expectedRowVersion: version, stages: [
        { ...stages[0], name: '阶段' + index }, stages[1],
      ] }), 'test')
      expect(rows()[index]!.get('strong').text()).toBe('阶段' + index)
    }
    expect(rows().map(row => row.get('strong').text())).toEqual(['阶段0', '阶段1', '阶段2', '交付'])
  })

  it('列表阶段按所属计划检查权限，已生效或无权的阶段只允许展开，权限撤销后不能保存', async () => {
    const wrapper = render(root)
    await flushPromises()
    for (const row of wrapper.findAll('.pdm-gantt-info-row.is-project')) await row.trigger('click')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-stage')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-stage-rename')).toHaveLength(1)
    await wrapper.get('.pdm-stage-rename').trigger('click')
    await flushPromises()
    await wrapper.setProps({ projects: [root, { ...child, effectiveProjectPermissions: [] }, target, approvedTarget] })
    expect(wrapper.find('.pdm-stage-rename').exists()).toBe(false)
    await clickText('保存阶段')
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })

  it('普通计划能改阶段名，新增阶段独立跟踪，保存后空阶段仍能添加任务', async () => {
    const initial = { ...structuredClone(draft), stages: [
      { code: 'custom-review', name: '方案确认', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
    ] }
    api.readProjectPlan.mockResolvedValue(initial)
    api.saveProjectPlan.mockImplementationOnce(async (_id, input) => ({ ...initial, ...input, rowVersion: 2 }))
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="修改阶段名称 方案确认"]').trigger('click')
    await flushPromises()
    await clickText('增加阶段')
    const fields = [...document.querySelectorAll<HTMLInputElement>('.pdm-plan-stage-editor input')]
    expect(fields.length).toBe(2)
    fields.forEach((field, i) => {
      field.value = i ? '现场联调' : '方案设计'
      field.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await clickText('保存阶段')
    expect(api.saveProjectPlan).toHaveBeenCalledWith(child.id, expect.objectContaining({ stages: [
      { ...initial.stages[0], name: '方案设计' }, expect.objectContaining({ name: '现场联调', participatesInDelivery: false }),
    ] }), 'test')
    expect(wrapper.find('[aria-label="在现场联调新增自定义任务"]').exists()).toBe(true)
  })

  it('副计划紧跟归属计划，跟随子项目归入主计划，单独编辑和提交不会写到主计划', async () => {
    const master = { ...structuredClone(draft), projectId: 'root', id: 'master' }
    const extra = (project: ProjectSummary, id: string) => ({ ...structuredClone(draft), id, projectId: project.id, auxiliary: { name: id } })
    const a = extra(root, '整改'), b = extra(child, '设备整改'), c = extra(target, '跟随整改')
    b.tasks[0]!.plannedFinish = '2027-01-22'
    const item = (p: ProjectSummary, plan: ProjectPlan) => ({ projectId: p.id, projectCode: p.code, projectName: p.name, isRoot: plan === master, hasPlan: true, plan })
    api.readProjectPlan.mockResolvedValue(master)
    api.readProjectPlanPortfolio.mockResolvedValue({
      rootProjectId: root.id, projects: [item(root, master), item(child, draft), item(target, { ...draft, projectId: target.id, id: 'follower', followsParentPlan: true, parentPlanId: master.id })],
      auxiliaryPlans: [item(child, b), item(root, a), item(target, c)],
    })
    const wrapper = render(root)
    await flushPromises()
    const rows = wrapper.findAll('.pdm-gantt-info-row.is-project')
    expect(rows.map(row => row.get('.pdm-gantt-name small').text())).toEqual(['主项目','整改','跟随整改','设备一','设备整改'])
    expect(rows.every(row => row.attributes('aria-expanded') === 'false')).toBe(true)
    expect(wrapper.get('.pdm-budget__card-value').text()).toContain('2026-09-15')
    await rows[1]!.trigger('click')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(1)
    await wrapper.setProps({ requestedBaseline: { projectId: root.id, planId: a.id } })
    await flushPromises()
    expect(wrapper.get('.pdm-plan-auxiliary-info').text()).toContain('整改')
    await wrapper.setProps({ requestedBaseline: undefined })
    await clickText('返回计划列表')
    await wrapper.get('[aria-label="打开副计划 设备整改"]').trigger('click')
    expect(wrapper.get('.pdm-plan-auxiliary-info').text()).toContain(child.code)
    api.submitProjectPlanBaseline.mockResolvedValue({ ...b, baselineVersion: 1, approvalStatus: 'Approved' })
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    await clickText('提交基线')
    expect(api.submitProjectPlanBaseline).toHaveBeenCalledWith({ projectId: child.id, auxiliaryId: b.id }, b.rowVersion, 'test')
    await clickText('返回计划列表')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project')).toHaveLength(5)
  })

  it('汇总筛选自动展开命中的项目，按项目隔离重复任务ID并在切换项目时清空筛选', async () => {
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'custom-review', completionPercent: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: false },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: { ...structuredClone(draft), tasks: [{ ...draft.tasks[0]!, assignee: 'designer' }] } },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', hasPlan: true, plan: { ...structuredClone(draft), projectId: 'target', tasks: [{ ...draft.tasks[0]!, assignee: 'pm' }] } },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(0)
    wrapper.find('.pdm-plan-filters').findAllComponents(ElSelect)[1]!.vm.$emit('update:modelValue', ['designer'])
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project')).toHaveLength(1)
    expect(wrapper.find('.pdm-gantt-info-row.is-project').text()).toContain('P1-1')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(1)
    expect(wrapper.findAll('.pdm-gantt-info-row')).toHaveLength(wrapper.findAll('.pdm-gantt-timeline-row').length)
    await wrapper.setProps({ project: child }); await flushPromises()
    expect(wrapper.find('.pdm-plan-filters').findAllComponents(ElSelect)[1]!.props('modelValue')).toEqual([])
    expect(wrapper.find('.pdm-plan-filters [role=status]').text()).toBe('1 项任务')
    expect(wrapper.find('.pdm-plan-filters').text()).not.toContain('清空筛选')
  })
  it('从概览节点进入主项目时打开对应任务而非子项目汇总', async () => {
    const rootPlan = { ...structuredClone(draft), projectId: 'root' }
    api.readProjectPlan.mockResolvedValue(rootPlan)
    const wrapper = render(root, 'task')
    await flushPromises()
    expect(document.body.querySelector('[aria-label="任务名称"]')).not.toBeNull()
    expect(wrapper.emitted('taskRequestHandled')).toHaveLength(1)
  })

  it('可按主项目或多个子项目导出 Excel 和 PDF', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root', tasks: [{ ...structuredClone(draft.tasks[0]!), assignee: 'pm' }] }
    api.readProjectPlan.mockResolvedValue(rootPlan)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, plan: rootPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', isRoot: false, hasPlan: true, plan: structuredClone(draft) },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', isRoot: false, hasPlan: false },
    ] })
    const wrapper = render(root)
    await flushPromises()
    await clickText('导出计划')
    expect(document.body.textContent).toContain('请选择导出主项目计划')
    await clickText('导出 Excel')
    expect(planExport.exportProjectPlansExcel).toHaveBeenCalledWith('P1', [expect.objectContaining({
      projectCode: 'P1',
      plan: expect.objectContaining({ projectId: 'root' }),
      assigneeDisplayNames: { pm: '刘鹏搏' },
      metadata: expect.objectContaining({ companyName: '昆山阿普顿自动化系统有限公司', customerName: '测试客户', projectManager: '刘鹏搏', designLead: '马文豪', engineers: ['马文豪'] }),
    })])

    await clickText('导出计划')
    await wrapper.get('.pdm-plan-export__scope input[value="children"]').setValue(true)
    const childChecks = wrapper.findAll('.pdm-plan-export__children input[type="checkbox"]')
    expect(childChecks).toHaveLength(2)
    await childChecks[0]!.setValue(true)
    await childChecks[1]!.setValue(true)
    const popup = { close: vi.fn() } as unknown as Window
    vi.spyOn(window, 'open').mockReturnValue(popup)
    await clickText('导出 PDF')
    expect(planExport.exportProjectPlansPdf).toHaveBeenCalledWith('P1', [
      expect.objectContaining({ projectCode: 'P1-1', inherited: false }),
      expect.objectContaining({ projectCode: 'P1-2', inherited: true }),
    ], popup)
  })

  it('编辑工期保留开始日期，跨月调整结束日期，阶段及里程碑只读', async () => {
    const source = { ...structuredClone(draft), tasks: [
      { ...structuredClone(draft.tasks[0]!), plannedStart: '2026-09-28', plannedFinish: '2026-09-30' },
      { ...structuredClone(draft.tasks[0]!), id: 'milestone', name: '完成节点', isMilestone: true, plannedStart: '2026-10-01', plannedFinish: '2026-10-01', durationDays: 0 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const prompt = vi.spyOn(ElMessageBox, 'prompt')
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-head').text()).toBe('项目 / 任务阶段责任人进度计划日期工期完成日期')
    expect(wrapper.find('[aria-label="在方案确认新增自定义任务"]').exists()).toBe(true)
    expect(wrapper.find('.pdm-gantt-info-row.is-stage > span:nth-child(7)').text()).toBe('4天')
    expect(wrapper.find('[aria-label="编辑完成节点工期"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').findAll('time').map(item => item.text())).toEqual(['2026-09-28', '2026-09-30'])
    await wrapper.find('[aria-label="编辑方案检查工期"]').trigger('click')
    wrapper.findComponent(ElInputNumber).vm.$emit('update:modelValue', 5)
    await clickText('保存工期')
    expect(prompt).not.toHaveBeenCalled()
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ expectedRowVersion: 1, tasks: [expect.objectContaining({ plannedStart: '2026-09-28', plannedFinish: '2026-10-02' }), source.tasks[1]] }), 'test')
    expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
  })

  it('拖动后直接保存且自动记录原因，不弹确认或原因框；无位移不保存', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    api.readProjectPlan.mockResolvedValue(structuredClone(draft))
    const prompt = vi.spyOn(ElMessageBox, 'prompt')
    const confirm = vi.spyOn(ElMessageBox, 'confirm')
    const wrapper = render()
    await flushPromises()
    const bar = wrapper.find('.pdm-gantt-bar.is-draggable')
    Object.assign(bar.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
    const pointer = async (type: string, clientX: number) => {
      const event = new Event(type, { bubbles: true })
      Object.assign(event, { pointerId: 1, button: 0, clientX })
      bar.element.dispatchEvent(event)
      await flushPromises()
    }
    await pointer('pointerdown', 100)
    await pointer('pointerup', 100)
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
    await pointer('pointerdown', 100)
    await pointer('pointermove', 220)
    await pointer('pointerup', 220)
    expect(prompt).not.toHaveBeenCalled()
    expect(confirm).not.toHaveBeenCalled()
    const command = api.saveProjectPlan.mock.calls[0][1]
    expect(command.expectedRowVersion).toBe(1)
    expect(command.changeReason).toContain('拖动排期')
    expect(command.tasks[0].plannedStart).not.toBe(draft.tasks[0].plannedStart)
    expect(new Date(command.tasks[0].plannedFinish).getTime() - new Date(command.tasks[0].plannedStart).getTime()).toBe(5 * 86400000)
    expect(command.tasks[0].completionPercent).toBe(0)
  })

  it('甘特条左右端可分别调整开始和结束日期，且最短保持一天', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    api.readProjectPlan.mockResolvedValue(structuredClone(draft))
    const wrapper = render()
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-resize-handle')).toHaveLength(4)
    const dragHandle = async (selector: string, from: number, to: number) => {
      const handle = wrapper.find(selector)
      Object.assign(handle.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
      for (const [type, clientX] of [['pointerdown', from], ['pointermove', to], ['pointerup', to]] as const) {
        const event = new Event(type, { bubbles: true })
        Object.assign(event, { pointerId: 2, button: 0, clientX })
        handle.element.dispatchEvent(event)
        await flushPromises()
      }
    }
    await dragHandle('[aria-label="拖动调整方案检查开始日期"]', 100, 1100)
    const startCommand = api.saveProjectPlan.mock.calls[0][1]
    expect(startCommand.tasks[0]).toEqual(expect.objectContaining({ plannedStart: '2026-09-15', plannedFinish: '2026-09-15' }))
    expect(startCommand.changeReason).toContain('拖动调整工期')
    expect(startCommand.changeReason).toContain('工期由 6 天调整为 1 天')
    api.saveProjectPlan.mockClear()
    await dragHandle('[aria-label="拖动调整方案检查结束日期"]', 100, 180)
    const finishCommand = api.saveProjectPlan.mock.calls[0][1]
    expect(finishCommand.tasks[0].plannedStart).toBe('2026-09-10')
    expect(finishCommand.tasks[0].plannedFinish).not.toBe('2026-09-15')
    expect(new Date(finishCommand.tasks[0].plannedFinish).getTime()).toBeGreaterThan(new Date('2026-09-15').getTime())
  })

  it('拖动阶段边界只调整当前阶段并允许与相邻阶段交叉', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const source = { ...structuredClone(draft), plannedFinish: '2026-09-20', forecastFinish: '2026-09-20', tasks: [
      { ...structuredClone(draft.tasks[0]!), id: 'a1', name: '设计启动', plannedStart: '2026-09-10', plannedFinish: '2026-09-11', durationDays: 2, sortOrder: 10 },
      { ...structuredClone(draft.tasks[0]!), id: 'a2', name: '设计输出', plannedStart: '2026-09-12', plannedFinish: '2026-09-14', durationDays: 3, predecessorTaskIds: ['a1'], sortOrder: 20 },
      { ...structuredClone(draft.tasks[0]!), id: 'b1', name: '交付准备', stage: 'custom-handover', plannedStart: '2026-09-15', plannedFinish: '2026-09-16', durationDays: 2, predecessorTaskIds: [], sortOrder: 30 },
      { ...structuredClone(draft.tasks[0]!), id: 'b2', name: '交付完成', stage: 'custom-handover', plannedStart: '2026-09-17', plannedFinish: '2026-09-20', durationDays: 4, predecessorTaskIds: ['b1'], sortOrder: 40 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-bar.is-stage-adjustable')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-gantt-resize-handle.is-stage-handle')).toHaveLength(4)
    expect(wrapper.findAll('.pdm-gantt-timeline-row.is-stage').map(item => item.attributes('aria-label'))).toEqual(['方案确认', '交付'])
    expect(wrapper.findAll('.pdm-gantt-timeline-row:not(.is-stage)').map(item => item.attributes('aria-label'))).toEqual(expect.arrayContaining(['设计启动', '设计输出', '交付准备', '交付完成']))
    const handle = wrapper.find('[aria-label="拖动调整方案确认阶段结束边界"]')
    Object.assign(handle.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
    for (const [type, clientX] of [['pointerdown', 100], ['pointermove', 180], ['pointerup', 180]] as const) {
      const event = new Event(type, { bubbles: true })
      Object.assign(event, { pointerId: 7, button: 0, clientX })
      handle.element.dispatchEvent(event)
      await flushPromises()
    }
    const command = api.saveProjectPlan.mock.calls[0][1]
    expect(command.expectedRowVersion).toBe(1)
    expect(command.changeReason).toContain('其他阶段不再保持首尾连续')
    expect(command.tasks).toHaveLength(4)
    const [a1, a2, b1, b2] = command.tasks
    expect(a1.plannedStart).toBe(source.plannedStart)
    expect(b2.plannedFinish).toBe(source.plannedFinish)
    expect(b1.plannedStart).toBe('2026-09-15')
    expect(new Date(b2.plannedStart).getTime() - new Date(b1.plannedFinish).getTime()).toBeGreaterThanOrEqual(86400000)
    const firstStageFinish = [a1.plannedFinish, a2.plannedFinish].sort().at(-1)
    const secondStageStart = [b1.plannedStart, b2.plannedStart].sort()[0]
    expect(new Date(firstStageFinish).getTime()).toBeGreaterThanOrEqual(new Date(secondStageStart).getTime())
  })

  it('阶段调整只联动显式前置任务，无依赖任务保持原日期', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const source = { ...structuredClone(draft), plannedFinish: '2026-09-20', forecastFinish: '2026-09-20', tasks: [
      { ...structuredClone(draft.tasks[0]!), id: 'design', name: '设计输出', plannedStart: '2026-09-10', plannedFinish: '2026-09-14', durationDays: 5, sortOrder: 10 },
      { ...structuredClone(draft.tasks[0]!), id: 'dependent', name: '依赖任务', stage: 'custom-handover', plannedStart: '2026-09-15', plannedFinish: '2026-09-16', durationDays: 2, predecessorTaskIds: ['design'], sortOrder: 20 },
      { ...structuredClone(draft.tasks[0]!), id: 'independent', name: '并行任务', stage: 'custom-handover', plannedStart: '2026-09-15', plannedFinish: '2026-09-20', durationDays: 6, predecessorTaskIds: [], sortOrder: 30 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    const handle = wrapper.find('[aria-label="拖动调整方案确认阶段结束边界"]')
    Object.assign(handle.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
    for (const [type, clientX] of [['pointerdown', 100], ['pointermove', 180], ['pointerup', 180]] as const) {
      const event = new Event(type, { bubbles: true })
      Object.assign(event, { pointerId: 9, button: 0, clientX })
      handle.element.dispatchEvent(event)
      await flushPromises()
    }
    const tasks = api.saveProjectPlan.mock.calls[0][1].tasks as ProjectPlan['tasks']
    const design = tasks.find(task => task.id === 'design')!
    const dependent = tasks.find(task => task.id === 'dependent')!
    const independent = tasks.find(task => task.id === 'independent')!
    expect(new Date(dependent.plannedStart).getTime() - new Date(design.plannedFinish).getTime()).toBeGreaterThanOrEqual(86400000)
    expect(independent.plannedStart).toBe('2026-09-15')
    expect(independent.plannedFinish).toBe('2026-09-20')
  })

  it('拖动阶段条会整体平移本阶段且不移动无依赖阶段', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const source = { ...structuredClone(draft), plannedFinish: '2026-09-20', forecastFinish: '2026-09-20', tasks: [
      { ...structuredClone(draft.tasks[0]!), id: 'design', name: '设计任务', plannedStart: '2026-09-10', plannedFinish: '2026-09-14', durationDays: 5 },
      { ...structuredClone(draft.tasks[0]!), id: 'handover', name: '交付任务', stage: 'custom-handover', plannedStart: '2026-09-15', plannedFinish: '2026-09-20', durationDays: 6, sortOrder: 20 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    const bar = wrapper.find('.pdm-gantt-timeline-row.is-stage .pdm-gantt-bar')
    Object.assign(bar.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
    for (const [type, clientX] of [['pointerdown', 100], ['pointermove', 180], ['pointerup', 180]] as const) {
      const event = new Event(type, { bubbles: true })
      Object.assign(event, { pointerId: 10, button: 0, clientX })
      bar.element.dispatchEvent(event)
      await flushPromises()
    }
    const command = api.saveProjectPlan.mock.calls[0][1]
    const design = command.tasks.find((task: ProjectPlan['tasks'][number]) => task.id === 'design')
    const handover = command.tasks.find((task: ProjectPlan['tasks'][number]) => task.id === 'handover')
    expect(command.changeReason).toContain('阶段整体平移')
    expect(design.plannedStart).not.toBe('2026-09-10')
    expect(new Date(design.plannedFinish).getTime() - new Date(design.plannedStart).getTime()).toBe(4 * 86400000)
    expect(handover.plannedStart).toBe('2026-09-15')
    expect(handover.plannedFinish).toBe('2026-09-20')
  })

  it('阶段汇总按任务真实日期显示交叉，并展示多个当前活动阶段', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const now = new Date()
    const today = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`
    const source = { ...structuredClone(draft), approvalStatus: 'Approved' as const, plannedStart: today, plannedFinish: today, forecastFinish: today, tasks: [
      { ...structuredClone(draft.tasks[0]!), id: 'design', name: '设计任务', plannedStart: today, plannedFinish: today, durationDays: 1 },
      { ...structuredClone(draft.tasks[0]!), id: 'handover', name: '交付任务', stage: 'custom-handover', plannedStart: today, plannedFinish: today, durationDays: 1, sortOrder: 20 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-plan-summary > article:nth-child(2) strong').text()).toContain('方案确认、交付')
    const bars = wrapper.findAll('.pdm-gantt-timeline-row.is-stage .pdm-gantt-bar')
    expect(bars).toHaveLength(2)
    expect(bars[0].attributes('style')).toBe(bars[1].attributes('style'))
  })

  it('已生效计划取得变更权限前不可拖动，取得后保存草稿且原计划副本保留', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const source = { ...structuredClone(draft), approvalStatus: 'Approved' as const, approvedBy: 'approver', plannedFinish: '2026-09-20', tasks: [
      { ...structuredClone(draft.tasks[0]!), plannedStart: '2026-09-10', plannedFinish: '2026-09-14', durationDays: 5 },
      { ...structuredClone(draft.tasks[0]!), id: 'handover', name: '交付确认', stage: 'custom-handover', plannedStart: '2026-09-15', plannedFinish: '2026-09-20', durationDays: 6, sortOrder: 20 },
    ] }
    api.readProjectPlan.mockResolvedValue(source)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-gantt-bar.is-draggable').exists()).toBe(false)
    expect(wrapper.find('[aria-label="拖动调整方案确认阶段结束边界"]').exists()).toBe(false)
    expect(wrapper.find('.pdm-gantt-action-head').exists()).toBe(false)
    const editable = { ...source, changeDraftSource: structuredClone(source), changeRequest: { id: 'request', tasks: [], reason: '客户调整交期', submittedBy: 'pm', submittedAt: '', approvalAssignee: 'approver', status: 'Approved' as const } }
    api.readProjectPlan.mockResolvedValue(editable)
    await wrapper.unmount()
    const draftWrapper = render()
    await flushPromises()
    expect(draftWrapper.find('.pdm-gantt-action-head').exists()).toBe(true)
    const handle = draftWrapper.find('[aria-label="拖动调整方案确认阶段结束边界"]')
    expect(handle.exists()).toBe(true)
    Object.assign(handle.element, { setPointerCapture: vi.fn(), releasePointerCapture: vi.fn() })
    for (const [type, clientX] of [['pointerdown', 100], ['pointermove', 180], ['pointerup', 180]] as const) {
      const event = new Event(type, { bubbles: true })
      Object.assign(event, { pointerId: 8, button: 0, clientX })
      handle.element.dispatchEvent(event)
      await flushPromises()
    }
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ expectedRowVersion: 1 }), 'test')
    expect(api.submitProjectPlanChange).not.toHaveBeenCalled()
    expect(editable.changeDraftSource.tasks[0]!.plannedFinish).toBe('2026-09-14')
  })

  it('默认按周显示，切换日视图在计划首尾各留两天空白，周视图仍显示ISO周号和周一起始日', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1181)
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), tasks: [{ ...structuredClone(draft.tasks[0]!), plannedStart: '2026-09-10', plannedFinish: '2026-11-08' }] })
    const wrapper = render()
    await flushPromises()
    const dayButton = wrapper.findAll('.pdm-plan-zoom button').find(button => button.text() === '日')!
    expect(wrapper.get('.pdm-plan-zoom .is-active').text()).toBe('周')
    await dayButton.trigger('click')
    expect(dayButton.classes()).toContain('is-active')
    expect(wrapper.find('.pdm-gantt-tick time').attributes('datetime')).toBe('2026-09-08')
    const timelineWidth = Number.parseFloat((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width)
    const barStyle = (wrapper.find('.pdm-gantt-timeline-row .pdm-gantt-bar').element as HTMLElement).style
    expect(Number.parseFloat(barStyle.left)).toBeCloseTo((timelineWidth / 64) * 2)
    expect(Number.parseFloat(barStyle.left) + Number.parseFloat(barStyle.width)).toBeLessThan(timelineWidth)
    expect(timelineWidth).toBe(64 * 18)
    const weekButton = wrapper.findAll('.pdm-plan-zoom button').find(button => button.text() === '周')!
    await weekButton.trigger('click')
    const nonWorkingDays = wrapper.find<HTMLInputElement>('input[aria-label="显示假期"]')
    expect(nonWorkingDays.element.checked).toBe(false)
    expect(nonWorkingDays.element.parentElement?.textContent).toContain('假期')
    expect(wrapper.find('.pdm-gantt-calendar-shade').exists()).toBe(false)
    await nonWorkingDays.setValue(true)
    expect(wrapper.find('.pdm-gantt-calendar-band.is-year').text()).toBe('2026年')
    expect(wrapper.findAll('.pdm-gantt-calendar-band.is-month').map(item => item.text())).toEqual(expect.arrayContaining(['9月', '10月', '11月']))
    const ticks = wrapper.findAll('.pdm-gantt-tick')
    expect(ticks.length).toBeGreaterThan(1)
    expect(new Date(`${ticks[0].find('time').attributes('datetime')}T00:00:00`).getDay()).toBe(1)
    const stepDays = new Date(ticks[1].find('time').attributes('datetime')!).getTime() - new Date(ticks[0].find('time').attributes('datetime')!).getTime()
    for (const [index, tick] of ticks.entries()) {
      expect(tick.find('.pdm-gantt-tick__week').exists()).toBe(true)
      const dates = tick.findAll('time')
      expect(dates).toHaveLength(1)
      const startDate = dates[0].attributes('datetime')!
      expect(tick.attributes('title')).toMatch(new RegExp(`^${startDate} ～ `))
      expect(tick.find('.pdm-gantt-tick__week').text()).toMatch(/^W\d{2}$/)
      expect(dates[0].text()).toBe(String(Number(startDate.slice(8))))
      expect(dates[0].classes()).toContain('pdm-gantt-tick__week-start')
      if (index > 0) {
        expect(new Date(startDate).getTime() - new Date(ticks[index - 1].find('time').attributes('datetime')!).getTime()).toBe(7 * 86_400_000)
        expect(Number.parseFloat((tick.element as HTMLElement).style.left) - Number.parseFloat((ticks[index - 1].element as HTMLElement).style.left)).toBeGreaterThanOrEqual(18)
      }
      const left = Number.parseFloat((tick.element as HTMLElement).style.left)
      const gridline = wrapper.find('.pdm-gantt-timeline-row').findAll('.pdm-gantt-gridline')[index]
      expect(Number.parseFloat((gridline.element as HTMLElement).style.left)).toBeCloseTo(left)
    }
    expect(stepDays).toBe(7 * 86_400_000)
    expect(ticks.every(tick => !tick.find('.pdm-gantt-tick__dates').exists())).toBe(true)
    const monthButton = wrapper.findAll('.pdm-plan-zoom button').find(button => button.text() === '月')!
    await monthButton.trigger('click')
    const monthTicks = wrapper.findAll('.pdm-gantt-tick')
    expect(monthTicks.every(tick => !tick.find('.pdm-gantt-tick__week').exists())).toBe(true)
    expect(monthTicks[0].find('time').text()).toBe(String(Number(monthTicks[0].find('time').attributes('datetime')!.slice(8))))
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    const timelineWidthBefore = Number.parseFloat((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width)
    await wrapper.find('[aria-label="折叠信息列"]').trigger('click')
    const widerTicks = wrapper.findAll('.pdm-gantt-tick')
    expect(Number.parseFloat((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width)).toBeGreaterThan(timelineWidthBefore)
    expect(widerTicks.length).toBeGreaterThanOrEqual(monthTicks.length)
    for (let index = 1; index < widerTicks.length; index += 1) {
      expect(Number.parseFloat((widerTicks[index].element as HTMLElement).style.left) - Number.parseFloat((widerTicks[index - 1].element as HTMLElement).style.left)).toBeGreaterThanOrEqual(18)
    }
    expect(wrapper.find('.pdm-gantt-timeline-head [title="2026-09-20 · 国庆节调休上班"]').classes()).toContain('is-workday')
    expect(wrapper.find('.pdm-gantt-timeline-head [title="2026-09-25 · 中秋节（法定节假日）"]').classes()).toContain('is-holiday')
    expect(wrapper.find('.pdm-gantt-timeline-head [title="2026-09-13 · 周日"]').classes()).toContain('is-sunday')
    expect(wrapper.find('.pdm-gantt-timeline-row .pdm-gantt-calendar-shade.is-holiday').exists()).toBe(true)
  })

  it('无排期数据时默认时间轴也从ISO周一开始', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const emptyPlan = { ...structuredClone(draft), projectId: 'root', tasks: [], plannedStart: '', plannedFinish: '', forecastFinish: '' }
    api.readProjectPlan.mockResolvedValue(emptyPlan)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, plan: emptyPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: false },
    ] })
    const wrapper = render(root)
    await flushPromises()
    const dates = wrapper.findAll('.pdm-gantt-tick time')
    expect(dates.length).toBeGreaterThan(1)
    expect(new Date(`${dates[0].attributes('datetime')}T00:00:00`).getDay()).toBe(1)
  })

  it('主项目可切换编辑，保存同步入口展示保留项差异且不删除子项目', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), projectId: 'root', childSyncResults: [
      { projectId: 'target', projectCode: 'P1-2', result: '已同步（草稿）', differences: [] },
      { projectId: 'approved', projectCode: 'P1-3', result: '已生效，保留原计划', differences: ['方案检查日期与主项目不同'] },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.find('.pdm-plan-view-tabs').text()).toBe('项目计划（2）')
    expect(wrapper.findAll('.pdm-plan-toolbar__actions > button').slice(0, 3).map(item => item.text())).toEqual(['编辑主计划', '编辑子计划', '刷新'])
    expect(wrapper.find('.pdm-plan-toolbar__actions').text()).toContain('更多操作')
    expect(wrapper.find('.pdm-plan-toolbar__actions').text()).not.toContain('同步子项目')
    expect(wrapper.find('.pdm-plan-toolbar__actions').text()).not.toContain('同步结果与差异')
    expect(wrapper.find('.pdm-plan-toolbar__actions').text()).not.toContain('显示基线')
    await clickText('编辑主计划')
    expect(wrapper.text()).not.toContain('保存主项目计划会同步跟随且未批准的子项目计划')
    expect(wrapper.text()).not.toContain('点击责任人、计划日期或工期可直接编辑')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').exists()).toBe(true)
    expect(wrapper.find('.pdm-plan-toolbar').text()).toContain('更多操作')
    await clickText('查看子项目汇总')
    await openAllChildPlans()
    expect(document.body.textContent).toContain('主项目同步')
    await clickText('同步跟随项目')
    expect(api.saveProjectPlan).toHaveBeenCalledWith('root', expect.objectContaining({ expectedRowVersion: 1, createMissingFollowers: true }), 'test')
    expect(document.body.textContent).toContain('方案检查日期与主项目不同')
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
    expect(api.generateProjectPlan).not.toHaveBeenCalled()
  })

  it('项目汇总行名称单元格仅分两行显示项目号和项目名称', async () => {
    const wrapper = render(root)
    await flushPromises()
    const projectRows = wrapper.findAll('.pdm-gantt-info-row.is-project')
    const childRow = projectRows.find(row => row.text().includes('P1-1'))!
    const name = childRow.find('.pdm-gantt-name')
    expect(name.find('strong').text()).toBe('P1-1')
    expect(name.find('small').text()).toBe('设备一')
    expect(name.text()).toBe('P1-1设备一')
    expect(name.text()).not.toContain('草稿')
  })

  it('主计划默认折叠，默认沿用和同步跟随的子项目不重复展示或参与任务筛选，仍可管理', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root', approvalStatus: 'Approved' as const, plannedStart: '2026-09-11', plannedFinish: '2026-11-04' }
    api.readProjectPlan.mockResolvedValue(rootPlan)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'custom-review', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, currentStage: 'custom-review', completionPercent: 20, plannedStart: '2026-09-11', plannedFinish: '2026-11-04', plan: rootPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: { ...structuredClone(draft), followsParentPlan: true, parentPlanId: rootPlan.id, tasks: [{ ...draft.tasks[0]!, assignee: 'designer' }] } },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', isRoot: false, hasPlan: false, completionPercent: 0 },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project')).toHaveLength(1)
    expect(wrapper.findAll('.pdm-gantt-timeline-row.is-project')).toHaveLength(1)
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    const rootRow = wrapper.get('.pdm-gantt-info-row.is-project')
    expect(rootRow.attributes('aria-expanded')).toBe('false')
    await rootRow.trigger('click')
    expect(rootRow.attributes('aria-expanded')).toBe('true')
    expect(rootRow.get('.pdm-gantt-followers').text()).toBe('2 个子项目跟随')
    expect(rootRow.find('.pdm-gantt-stage-cell').text()).toBe('方案确认')
    expect(rootRow.find('.pdm-gantt-stage-cell').classes()).toContain('is-current')
    expect(rootRow.findAll('time').map(item => item.text())).toEqual(['2026-09-11', '2026-11-04'])
    expect(rootRow.text()).toContain('20%')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(1)
    expect(wrapper.get('.pdm-plan-view-tabs').text()).toBe('项目计划（1）')
    expect(wrapper.get('.pdm-plan-filters [role=status]').text()).toBe('1 项任务')
    expect(wrapper.findAll('.pdm-gantt-info-row')).toHaveLength(wrapper.findAll('.pdm-gantt-timeline-row').length)
    await rootRow.trigger('click')
    await clickText('刷新')
    expect(wrapper.get('.pdm-gantt-info-row.is-project').attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(0)
    expect(wrapper.get('.pdm-plan-view-tabs').text()).toBe('项目计划（1）')
    await openAllChildPlans()
    const children = document.querySelectorAll('.pdm-plan-management-list article')
    expect(children).toHaveLength(2)
    expect(children[0]!.textContent).toContain('跟随主项目计划')
    expect(children[1]!.textContent).toContain('默认跟随主项目计划')
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })

  it('同日期的独立计划、单独批准的跟随副本及旧主计划的副本保留且默认折叠', async () => {
    const master = { ...structuredClone(draft), id: 'master', projectId: root.id, rowVersion: 3 }
    const follower = { ...structuredClone(draft), followsParentPlan: true, parentPlanId: master.id, parentPlanRowVersion: 2 }
    const plans = [master, draft, { ...follower, projectId: target.id, parentPlanId: 'old' }, { ...follower, projectId: approvedTarget.id, approvalStatus: 'Approved' }]
    api.readProjectPlan.mockResolvedValue(master)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: root.id, projects: [root, child, target, approvedTarget].map((project, i) => ({
      projectId: project.id, projectCode: project.code, projectName: project.name, isRoot: i === 0, hasPlan: true, plan: plans[i],
    })) })
    const wrapper = render(root)
    await flushPromises()
    const projectRows = () => wrapper.findAll('.pdm-gantt-info-row.is-project')
    expect(projectRows().map(row => row.attributes('aria-expanded'))).toEqual(['false', 'false', 'false', 'false'])
    await projectRows()[0]!.trigger('click')
    expect(wrapper.get('.pdm-plan-filters [role=status]').text()).toBe('4 项任务')
    await projectRows()[3]!.trigger('click')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(2)
    await openAllChildPlans()
    expect(document.querySelectorAll('.pdm-plan-management-list article')[2]!.textContent).toContain('已生效')
  })

  it('未同步的旧排期仍显示，刷新为同一排期后归入主计划，切换项目后主计划保持默认折叠', async () => {
    const master = { ...structuredClone(draft), id: 'master', projectId: root.id, rowVersion: 3 }
    const follower = { ...structuredClone(draft), followsParentPlan: true, parentPlanId: master.id, parentPlanRowVersion: 2 }
    follower.tasks[0]!.plannedFinish = '2026-09-16'
    api.readProjectPlan.mockResolvedValue(master)
    api.readProjectPlanPortfolio.mockImplementation(async () => structuredClone({ rootProjectId: root.id, projects: [
      { projectId: root.id, projectCode: root.code, projectName: root.name, isRoot: true, hasPlan: true, plan: master },
      { projectId: child.id, projectCode: child.code, projectName: child.name, hasPlan: true, plan: follower },
    ] }))
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project')).toHaveLength(2)
    await wrapper.get('.pdm-gantt-info-row.is-project').trigger('click')
    follower.tasks[0]!.plannedFinish = master.tasks[0]!.plannedFinish
    await clickText('刷新')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project')).toHaveLength(1)
    api.readProjectPlan.mockResolvedValue(follower)
    await wrapper.setProps({ project: child })
    await flushPromises()
    expect(wrapper.get('.pdm-plan-edit-hint').text()).toContain('跟随主项目基线')
    expect(wrapper.get('.pdm-gantt-info-row.is-task').text()).toContain('方案检查')
    api.readProjectPlan.mockResolvedValue(master)
    await wrapper.setProps({ project: root })
    await flushPromises()
    expect(wrapper.get('.pdm-gantt-info-row.is-project').attributes('aria-expanded')).toBe('false')
  })

  it('删除主计划默认同时删除跟随计划，可选包含独立的未批准子计划', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root' }
    const follower = { ...structuredClone(draft), followsParentPlan: true, parentPlanId: 'root-plan' }
    const independent = { ...structuredClone(draft), id: 'independent-plan', projectId: 'target' }
    api.readProjectPlan.mockResolvedValue(rootPlan)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, plan: rootPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: follower },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', hasPlan: true, plan: independent },
      { projectId: 'approved', projectCode: 'P1-3', projectName: '设备三', hasPlan: true, plan: { ...structuredClone(draft), projectId: 'approved', approvalStatus: 'Approved' } },
    ] })
    const wrapper = render(root)
    await flushPromises()
    await clickText('编辑主计划')
    await clickText('删除计划')
    expect(document.body.textContent).toContain('同时删除 1 份跟随主计划的未批准子计划')
    expect(document.body.textContent).toContain('同时删除 1 份独立的未批准子计划')
    const confirm = () => [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.trim() === '确认删除计划')!
    await wrapper.setProps({ projects: [root, authorized(child), authorized(target, 'delete'), approvedTarget] })
    expect(document.body.textContent).toContain('部分跟随子计划没有删除授权')
    expect(confirm().disabled).toBe(true)
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
    await wrapper.setProps({ projects: [root, authorized(child, 'delete'), authorized(target), approvedTarget] })
    expect(document.body.textContent).toContain('部分独立子计划没有删除授权')
    expect(confirm().disabled).toBe(false)
    expect(document.querySelector<HTMLInputElement>('.el-dialog input[type=checkbox]')!.disabled).toBe(true)
    await wrapper.setProps({ projects: [root, authorized(child, 'delete'), authorized(target, 'delete'), approvedTarget] })
    document.querySelector<HTMLInputElement>('.el-dialog input[type=checkbox]')!.click()
    api.readProjectPlan.mockImplementation((projectId: string) => Promise.resolve(projectId === 'child' ? structuredClone(follower) : null))
    await clickText('确认删除计划')
    expect(api.deleteProjectPlan).toHaveBeenCalledWith('root', 1, true, 'test')
  })

  it('父阶段按子任务统计，重新生成沿用原始总工期并实时预览阶段分配', async () => {
    api.listProjectPlanTemplates.mockResolvedValue([{ ...structuredClone(template), stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: .3, progressRatio: .3 },
      { code: 'custom-handover', name: '交付', participatesInDelivery: true, durationRatio: .7, progressRatio: .7 },
    ] }])
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: .3, progressRatio: .3 },
      { code: 'custom-handover', name: '交付', participatesInDelivery: true, durationRatio: .7, progressRatio: .7 },
    ], stageSchedules: [{ stage: 'custom-review', startDate: '2026-09-10', durationDays: 18 }, { stage: 'custom-handover', startDate: '2026-09-28', durationDays: 42 }] })
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').text()).toContain('2026-09-10 ~ 2026-09-15')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').text()).not.toContain('2026-09-27')
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').text()).toContain('2026-09-10 ~ 2026-09-15')
    expect(wrapper.text()).not.toContain('补充阶段排期')
    await clickText('重新生成')
    expect(document.querySelector<HTMLInputElement>('input[aria-label="交付总工期"]')!.value).toBe('60')
    expect(document.querySelector('[aria-label="交付阶段工期预览"]')?.textContent).toContain('设计18 天')
    expect(document.querySelector('[aria-label="交付阶段工期预览"]')?.textContent).toContain('交付42 天')
    const durationInput = document.querySelector<HTMLInputElement>('input[aria-label="交付总工期"]')!
    durationInput.value = '61'
    durationInput.dispatchEvent(new Event('input', { bubbles: true }))
    durationInput.dispatchEvent(new Event('change', { bubbles: true }))
    await flushPromises()
    expect(document.querySelector('[aria-label="交付阶段工期预览"]')?.textContent).toContain('设计18 天')
    expect(document.querySelector('[aria-label="交付阶段工期预览"]')?.textContent).toContain('交付43 天')
  })

  it('旧计划直接按子任务显示，不再提供补充阶段区间入口或修改任务', async () => {
    const old = { ...structuredClone(draft), stages: [{ code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 }] }
    api.readProjectPlan.mockResolvedValue(old)
    api.supplementProjectPlanStageSchedule.mockResolvedValue(old)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).not.toContain('补充阶段排期')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').text()).toContain('2026-09-10 ~ 2026-09-15')
    expect(api.supplementProjectPlanStageSchedule).not.toHaveBeenCalled()
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
    expect(api.generateProjectPlan).not.toHaveBeenCalled()
  })

  it('已生效任务行内填写完成日期即完成，阶段完成日期汇总并显示项目发货日期', async () => {
    const approved = { ...structuredClone(draft), approvalStatus: 'Approved', approvedBy: 'approver', approvedAt: '2026-09-10T10:00:00Z',
      tasks: draft.tasks.map(task => ({ ...task, actualStart: '2026-09-10', actualFinish: '2026-09-14' })) }
    api.readProjectPlan.mockResolvedValue(approved)
    api.updateProjectPlanTaskProgress.mockResolvedValue(approved)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-plan-summary').text()).toContain('项目发货日期2026-09-15')
    expect(wrapper.find('.pdm-plan-summary').text()).not.toContain('资源冲突')
    expect(wrapper.find('.pdm-plan-approval-strip').exists()).toBe(false)
    expect(wrapper.find('.pdm-gantt-bar').classes()).not.toContain('is-neutral')
    // Target the explicitly labelled task cell, without opening the details drawer.
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    await wrapper.find('[aria-label="编辑方案检查完成日期"]').trigger('click')
    const pickers = wrapper.find('.pdm-gantt-inline-editor.is-actual-finish').findAllComponents(ElDatePicker)
    expect(pickers).toHaveLength(2)
    pickers[1]!.vm.$emit('update:modelValue', '2026-09-10')
    await flushPromises()
    expect(document.body.textContent).not.toContain('任务详情与实际进度')
    const completed = { ...approved, tasks: approved.tasks.map(task => ({ ...task, completionPercent: 100, actualStart: '2026-09-10', actualFinish: '2026-09-10' })) }
    api.updateProjectPlanTaskProgress.mockResolvedValue({ ...completed, rowVersion: 2 })
    await clickText('保存完成日期')
    expect(api.updateProjectPlanTaskProgress).toHaveBeenCalledWith('child', 'task', { completionPercent: 100, actualStart: '2026-09-10', actualFinish: '2026-09-10', expectedRowVersion: 1 }, 'test')
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').text()).toContain('2026-09-15')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage [aria-label$="完成日期"]').exists()).toBe(false)
  })

  it('项目发货日期卡片按自然日显示倒计时', async () => {
    const date = new Date()
    date.setDate(date.getDate() + 7)
    const shippingDate = `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), plannedFinish: shippingDate, tasks: [
      { ...structuredClone(draft.tasks[0]!), plannedFinish: shippingDate },
    ] })
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-plan-summary > article:first-child').classes()).toContain('pdm-plan-shipping-card')
    const countdown = wrapper.find('.pdm-plan-shipping-countdown')
    expect(countdown.attributes('aria-label')).toBe('距发货 7 天')
    expect(countdown.find('strong b').text()).toBe('7')
    expect(countdown.find('strong em').text()).toBe('天')
    expect(countdown.find('span').text()).toBe('距发货')
    expect(countdown.classes()).not.toContain('is-overdue')
  })

  it('当前活动阶段卡片按最晚完成的并行阶段显示倒计时', async () => {
    const start = new Date()
    const finish = new Date()
    finish.setDate(finish.getDate() + 7)
    const iso = (date: Date) => `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', tasks: [
      { ...structuredClone(draft.tasks[0]!), plannedStart: iso(start), plannedFinish: iso(finish) },
    ] })
    const wrapper = render()
    await flushPromises()
    const countdown = wrapper.find('.pdm-plan-active-stage-card .pdm-plan-shipping-countdown')
    expect(countdown.attributes('aria-label')).toBe('距当前节点 7 天')
    expect(countdown.find('strong b').text()).toBe('7')
    expect(countdown.find('strong em').text()).toBe('天')
    expect(countdown.find('span').text()).toBe('距当前节点')
    expect(countdown.classes()).not.toContain('is-overdue')
  })

  it('完成日期按生效计划的实际项目权限填报，单纯被分配为责任人仍须具备授权', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', tasks: draft.tasks.map(task => ({...task, assignee: 'worker'})) })
    const wrapper = render()
    await wrapper.setProps({ canEdit: false, currentUsername: 'outsider', currentRole: 'Engineer' })
    await flushPromises()
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(false)
    await wrapper.setProps({ currentUsername: 'worker' })
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(false)
    await wrapper.setProps({ canEdit: true })
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(true)
    // 已填写过完成日期后，“完成”入口变成可编辑的日期入口。
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', tasks: draft.tasks.map(task => ({...task, assignee: 'worker', actualFinish: '2026-09-14'})) })
    await clickText('刷新')
    expect(wrapper.find('[aria-label="编辑方案检查完成日期"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(false)
    expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
  })

  it('终验收有未发布物料时可以返回核对，也可以继续一次完成', async () => {
    const approved = { ...structuredClone(draft), projectId: 'root', approvalStatus: 'Approved' as const, approvedBy: 'approver',
      currentStage: 'FinalAcceptance', stages: [{ code: 'FinalAcceptance', name: '终验收' }],
      tasks: draft.tasks.map(task => ({ ...task, stage: 'FinalAcceptance', name: '验收签字' })) }
    api.readProjectPlan.mockResolvedValue(approved)
    api.requestJson.mockResolvedValue({ projectId: 'root', rows: [{ kind: 'Standard', code: 'P320', name: '传感器', days: 7, reason: '新增未发布' }] })
    api.updateProjectPlanTaskProgress.mockResolvedValue({ ...approved, rowVersion: 2, tasks: approved.tasks.map(task =>
      ({ ...task, status: 'Completed', completionPercent: 100 })) })
    const dialog = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel')
    vi.mocked(dialog, { partial: true }).mockResolvedValueOnce('confirm')
    try {
      const wrapper = render(root)
      await wrapper.setProps({ projects: [root] })
      await flushPromises()
      await wrapper.get('.pdm-gantt-info-row.is-project').trigger('click')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
      const button = wrapper.get('[aria-label="完成验收签字"]')
      await button.trigger('click')
      await flushPromises()
      expect(api.requestJson).toHaveBeenCalledWith('/api/projects/root/unreleased-materials', {}, 'test')
      expect(dialog).toHaveBeenCalledWith(expect.anything(), '终验收物料核对', expect.objectContaining({ confirmButtonText: '继续完成', cancelButtonText: '返回核对' }))
      expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
      await button.trigger('click')
      await flushPromises()
      expect(api.updateProjectPlanTaskProgress).toHaveBeenCalledTimes(1)
      expect(api.updateProjectPlanTaskProgress).toHaveBeenCalledWith('root', 'task', expect.objectContaining({completionPercent: 100,expectedRowVersion: 1}), 'test')
    } finally { dialog.mockRestore() }
  })

  it('完成日期未填写时点“完成”按当天记录并标记100%完成', async () => {
    const approved = { ...structuredClone(draft), projectId: 'root', approvalStatus: 'Approved' as const, approvedBy: 'approver' }
    const today = new Date()
    const expected = `${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`
    api.readProjectPlan.mockResolvedValue(approved)
    api.updateProjectPlanTaskProgress.mockResolvedValue({
      ...approved, rowVersion: 2,
      tasks: approved.tasks.map(task => ({ ...task, status: 'Completed', completionPercent: 100, actualStart: expected, actualFinish: expected })),
    })
    const wrapper = render(root)
    await wrapper.setProps({ projects: [root] })
    await flushPromises()
    const gantt = wrapper.find('.pdm-gantt-shell').element
    const initialReads = [api.readProjectPlan, api.readProjectPlanPortfolio, api.listProjectPlanTemplates].map(mock => mock.mock.calls.length)
    await wrapper.get('.pdm-gantt-info-row.is-project').trigger('click')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    const button = wrapper.find('[aria-label="完成方案检查"]')
    expect(button.text()).toBe('完成')
    await button.trigger('click')
    await flushPromises()
    expect(api.updateProjectPlanTaskProgress).toHaveBeenCalledWith('root', 'task', { completionPercent: 100, actualStart: expected, actualFinish: expected, expectedRowVersion: 1 }, 'test')
    expect(wrapper.find('.pdm-gantt-shell').element).toBe(gantt)
    expect(wrapper.find('.pdm-gantt-info-row.is-task').text()).toContain('100%')
    expect([api.readProjectPlan, api.readProjectPlanPortfolio, api.listProjectPlanTemplates].map(mock => mock.mock.calls.length)).toEqual(initialReads)
    await wrapper.find('[aria-label="编辑方案检查完成日期"]').trigger('click')
    await clickText('保存完成日期')
    expect(api.updateProjectPlanTaskProgress).toHaveBeenLastCalledWith('root', 'task', expect.objectContaining({ expectedRowVersion: 2 }), 'test')
  })

  it('旧单日假期可按区间编辑，保存覆盖首尾日期且拒绝重叠', async () => {
    const legacyDay = { date: '2026-09-10', name: '原有假期', isOffDay: true }
    const original = { ...structuredClone(draft), holidayOverrides: [legacyDay] }
    api.readProjectPlan.mockResolvedValue(original)
    const wrapper = render()
    await flushPromises()
    await clickText('假期')
    const pickers = () => wrapper.findAllComponents(ElDatePicker).filter(picker => picker.props('type') === 'daterange')
    expect(pickers()[0]?.props('modelValue')).toEqual([legacyDay.date, legacyDay.date])
    await clickText('新增')
    pickers()[1]!.vm.$emit('update:modelValue', ['2026-09-10', '2026-09-12'])
    const name = document.querySelectorAll<HTMLInputElement>('input[aria-label="假期说明"]')[1]!
    name.value = '项目停工'
    name.dispatchEvent(new Event('input'))
    await clickText('保存')
    expect(document.body.textContent).toContain('日期区间在 2026-09-10 重叠')
    expect(api.saveProjectPlanHolidays).not.toHaveBeenCalled()
    pickers()[1]!.vm.$emit('update:modelValue', ['2026-09-11', '2026-09-13'])
    const holidays = [legacyDay, ...['2026-09-11', '2026-09-12', '2026-09-13'].map(date => ({ date, name: '项目停工', isOffDay: true }))]
    api.saveProjectPlanHolidays.mockResolvedValue({ ...original, holidayOverrides: holidays, rowVersion: 2 })
    await clickText('保存')
    expect(api.saveProjectPlanHolidays).toHaveBeenCalledWith('child', holidays, 1, 'test')
    expect(wrapper.findAll('.pdm-gantt-calendar-shade.is-header[title*="项目停工"]')).toHaveLength(3)
    await clickText('假期')
    expect(pickers()[1]?.props('modelValue')).toEqual(['2026-09-11', '2026-09-13'])
  })

  it('删除计划始终显示，确认前不删除，已生效或无权限时灰显', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), projectId: 'root' })
    const wrapper = render(root)
    await wrapper.setProps({ projects: [root] })
    await flushPromises()
    await clickText('删除计划')
    expect(document.body.textContent).toContain('P1 · 主项目')
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
    await clickText('取消')
    await wrapper.setProps({ canEdit: false })
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    expect(deleteMenuItem(wrapper).attributes('title')).toBe('当前账号没有删除该计划的权限')
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), projectId: 'root', approvalStatus: 'Approved' })
    await wrapper.setProps({ canEdit: true })
    await clickText('刷新')
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    expect(deleteMenuItem(wrapper).attributes('title')).toContain('已生效')
  })

  it('默认只列出与主计划不同的子项目，统一平移后先预览再批量保存', async () => {
    const master = { ...structuredClone(draft), id: 'master-plan', projectId: 'root', rowVersion: 4 }
    const second = { ...structuredClone(draft), id: 'second-plan', projectId: 'target', rowVersion: 6, plannedStart: '2026-09-19' }
    api.readProjectPlan.mockResolvedValue(master)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'Design', projects: [
      { projectId: 'root', projectCode: 'P1', isRoot: true, hasPlan: true, plan: master },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: draft, scheduleDifferences: ['方案检查日期不同'] },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', hasPlan: true, plan: second, scheduleDifferences: ['交付日期不同'] },
      { projectId: 'approved', projectCode: 'P1-3', projectName: '设备三', hasPlan: true, scheduleDifferences: [], plan: draft },
      { projectId: 'blocked', projectCode: 'P1-4', projectName: '设备四', hasPlan: true, plan: { ...draft, approvalStatus: 'Pending' },
        scheduleDifferences: ['日期不同'], batchEditBlockedReason: '计划正在审批，请先处理审批。' },
    ] })
    render(root)
    await flushPromises()
    await clickText('编辑子计划')
    const editor = document.querySelector<HTMLElement>('[aria-label="批量编辑子项目计划"]')!
    expect(editor.textContent).not.toContain('设备三')
    const rows = [...editor.querySelectorAll('.pdm-child-plan-card')]
    expect(rows).toHaveLength(3)
    expect(rows[2]!.querySelector<HTMLInputElement>('input[type="checkbox"]')!.disabled).toBe(true)
    rows[0]!.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click()
    await flushPromises()
    rows[1]!.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click()
    const shift = editor.querySelector<HTMLInputElement>('input[aria-label="统一平移天数"]')!
    shift.value = '3'
    shift.dispatchEvent(new Event('input', { bubbles: true }))
    shift.dispatchEvent(new Event('change', { bubbles: true }))
    await flushPromises()
    await clickText('统一平移')
    const input = { expectedRootRowVersion: 4, projects: [
      { projectId: 'child', expectedRowVersion: 1, startDate: '2026-09-13' },
      { projectId: 'target', expectedRowVersion: 6, startDate: '2026-09-22' },
    ] }
    childSchedules.previewChildPlanDates.mockResolvedValue(input.projects.map((item, index) => ({
      projectId: item.projectId, projectCode: `P1-${index + 1}`, originalStart: '2026-09-10', originalFinish: '2026-09-15',
      plannedStart: item.startDate, plannedFinish: '2026-09-25', tasks: [],
    })))
    childSchedules.saveChildPlanDates.mockResolvedValue([{ ...draft, rowVersion: 2 }, { ...second, rowVersion: 7 }])
    await clickText('预览调整')
    expect(childSchedules.previewChildPlanDates).toHaveBeenCalledWith('root', input, 'test')
    expect(childSchedules.saveChildPlanDates).not.toHaveBeenCalled()
    expect(editor.textContent).toContain('确认 2 个子项目的排期调整')
    await clickText('确认保存')
    expect(childSchedules.saveChildPlanDates).toHaveBeenCalledWith('root', input, 'test')
  })

  it('总览提供子项目修改入口，已生效计划没有删除按钮', async () => {
    const wrapper = render(root)
    await flushPromises()
    await openAllChildPlans()
    const rows = document.querySelectorAll('.pdm-plan-management-list article')
    expect(rows).toHaveLength(3)
    expect(rows[0]!.textContent).toContain('删除计划')
    expect(rows[1]!.textContent).toContain('默认跟随主项目计划 · 未单独建立')
    expect(rows[1]!.textContent).toContain('单独设置计划')
    expect(rows[2]!.textContent).not.toContain('删除计划')
    await clickText('修改计划')
    expect(wrapper.emitted('switchProject')).toEqual([['child']])
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
  })

  it('子项目未建立独立计划时只读使用主计划且不显示创建入口', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root', approvalStatus: 'Approved' as const }
    api.readProjectPlan.mockImplementation((projectId: string) => Promise.resolve(projectId === 'child' ? null : structuredClone(rootPlan)))
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'custom-review', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, plan: rootPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: false },
    ] })
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).toContain('当前子项目未建立独立计划')
    expect(wrapper.text()).toContain('只读使用主项目 P1 · 主项目 的计划')
    expect(wrapper.text()).not.toContain('生成初始计划')
    expect(wrapper.find('.pdm-gantt-bar.is-draggable').exists()).toBe(false)
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="编辑方案检查完成日期"]').exists()).toBe(false)
    await wrapper.find('.pdm-gantt-info-row.is-task').trigger('click')
    expect(document.body.textContent).not.toContain('任务详情与实际进度')
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
    expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
  })

  it('主项目未建立计划时子项目仅提示返回主项目且不能创建', async () => {
    api.readProjectPlan.mockResolvedValue(null)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).toContain('主项目尚未建立计划')
    expect(wrapper.text()).toContain('请返回主项目建立计划')
    expect(wrapper.text()).not.toContain('生成初始计划')
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    expect(deleteMenuItem(wrapper).attributes('title')).toBe('当前项目及其子项目没有可删除的未生效计划')
    expect(api.generateProjectPlan).not.toHaveBeenCalled()
  })

  it('主项目自身无计划但存在一份子项目草稿时可从顶部直接删除该草稿', async () => {
    const childDraft = { ...structuredClone(draft), projectId: 'child', approvalStatus: 'Draft' as const }
    api.readProjectPlan.mockImplementation((projectId: string) => Promise.resolve(projectId === 'child' ? structuredClone(childDraft) : null))
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'custom-review', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: false },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', hasPlan: true, plan: childDraft },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', hasPlan: false },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeUndefined()
    await clickText('删除计划')
    expect(document.body.textContent).toContain('确认删除 P1-1 · 设备一 的整份未生效计划')
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
    await clickText('取消')
  })

  it('主项目的子项目计划列表可为未单独排期的子项目建立独立计划', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root' }
    api.listProjectPlanTemplates.mockResolvedValue([{ ...structuredClone(template), stages: [
      { code: 'custom-review', name: '方案确认', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'custom-handover', name: '交付', participatesInDelivery: false, independentDurationDays: 1 },
    ] }])
    api.readProjectPlan.mockResolvedValue(rootPlan)
    api.generateProjectPlan.mockResolvedValue({ ...structuredClone(draft), projectId: 'target' })
    render(root)
    await flushPromises()
    await openAllChildPlans()
    const targetRow = [...document.querySelectorAll<HTMLElement>('.pdm-plan-management-list article')].find(item => item.textContent?.includes('P1-2 · 设备二'))!
    expect(targetRow.textContent).toContain('默认跟随主项目计划 · 未单独建立')
    targetRow.querySelector<HTMLButtonElement>('button')!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('单独设置子项目计划')
    expect(document.body.textContent).toContain('P1-2 · 设备二 将建立独立计划')
    await clickText('生成计划')
    expect(api.generateProjectPlan).toHaveBeenCalledWith('target', expect.objectContaining({
      startDate: '2026-09-10', totalDurationDays: 6, replaceExisting: false,
    }), 'test')
  })

  it('删除整份未生效计划前读取最新版本，取消不调用接口，确认后删除并刷新', async () => {
    api.deleteProjectPlan.mockResolvedValue(undefined)
    const wrapper = render()
    await flushPromises()
    await clickText('删除计划')
    expect(document.body.textContent).toContain('P1-1 · 设备一')
    expect(api.deleteProjectPlan).not.toHaveBeenCalled()
    await clickText('取消')
    api.readProjectPlan.mockResolvedValueOnce({ ...structuredClone(draft), rowVersion: 2 })
    await clickText('删除计划')
    api.readProjectPlan.mockResolvedValue(null)
    await clickText('确认删除计划')
    expect(api.deleteProjectPlan).toHaveBeenCalledWith('child', 2, false, 'test')
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    expect(deleteMenuItem(wrapper).attributes('title')).toBe('当前项目及其子项目没有可删除的未生效计划')
    expect(document.body.textContent).toContain('主项目尚未建立计划')
    expect(document.body.textContent).not.toContain('生成初始计划')
  })

  it('总览修改按独立计划权限授权，无权限时不能编辑安排', async () => {
    const wrapper = render(root)
    await wrapper.setProps({ canEdit: false, projects: [root, { ...child, primaryProjectManager: 'other', effectiveProjectPermissions: [] }, target, approvedTarget] })
    await flushPromises()
    await openAllChildPlans()
    expect(document.querySelectorAll('.pdm-plan-management-list article')[0]!.textContent).toContain('查看计划')
    expect(document.querySelectorAll('.pdm-plan-management-list article')[0]!.textContent).not.toContain('删除计划')
    await clickText('关闭')
    const projectRow = wrapper.findAll('.pdm-gantt-info-row')[1]!
    await projectRow.trigger('click')
    await flushPromises()
    await wrapper.find('.pdm-gantt-info-row.is-task').trigger('click')
    await flushPromises()
    expect(wrapper.findAllComponents(ElDatePicker).find(item => item.props('type') === 'daterange')!.props('disabled')).toBe(true)
    expect(wrapper.find('.pdm-gantt-info-row.is-task .pdm-gantt-cell-edit').exists()).toBe(false)
  })

  it('系统管理员或协同项目经理也不能越权维护其他项目计划', async () => {
    const wrapper = render(root)
    await wrapper.setProps({
      canEdit: false,
      currentUsername: 'other-admin',
      currentRole: 'Administrator',
      projects: [
        { ...root, primaryProjectManager: 'root-pm', collaborativeProjectManagers: ['other-admin'] },
        { ...child, primaryProjectManager: 'child-pm', collaborativeProjectManagers: ['other-admin'], effectiveProjectPermissions: [] },
        target,
        approvedTarget,
      ],
    })
    await flushPromises()
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
    await openAllChildPlans()
    expect(document.querySelectorAll('.pdm-plan-management-list article')[0]!.textContent).toContain('查看计划')
    expect(document.querySelectorAll('.pdm-plan-management-list article')[0]!.textContent).not.toContain('删除计划')
  })

  it('开发者保留跨项目维护和删除未生效计划的权限', async () => {
    const wrapper = render(root)
    await wrapper.setProps({
      canEdit: true,
      developer: true,
      currentUsername: 'developer',
      currentRole: 'Administrator',
      projects: [
        { ...root, primaryProjectManager: 'root-pm' },
        { ...child, primaryProjectManager: 'child-pm' },
        target,
        approvedTarget,
      ],
    })
    await flushPromises()
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeUndefined()
    await openAllChildPlans()
    expect(document.querySelectorAll('.pdm-plan-management-list article')[0]!.textContent).toContain('删除计划')
  })

  it('新计划交付进度与独立阶段分别显示，同责任人并行只提示不改变日期', async () => {
    const allocated = { ...structuredClone(draft), approvalStatus: 'Approved', plannedFinish: '2026-09-30', stages: [
      { code: 'custom-review', name: '方案确认', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'client', name: '客户端调试', participatesInDelivery: false, independentDurationDays: 10 },
    ], tasks: [
      { ...draft.tasks[0]!, assignee: 'pm', completionPercent: 50 },
      { ...draft.tasks[0]!, id: 'other', name: '现场调试', stage: 'client', assignee: 'pm', completionPercent: 0, plannedStart: '2026-09-16', plannedFinish: '2026-09-30' },
    ] }
    api.readProjectPlan.mockResolvedValue(allocated)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-plan-summary').text()).toContain('交付进度50%')
    expect(wrapper.findAll('.pdm-plan-summary article')).toHaveLength(6)
    expect(wrapper.find('.pdm-plan-stage-progress').exists()).toBe(false)
    await wrapper.find('[aria-label="查看阶段进度详情"]').trigger('click')
    await flushPromises()
    expect(document.querySelector('.pdm-plan-stage-details')!.textContent).toContain('客户端调试（交付后）：0%')
    await clickText('关闭')
    expect(wrapper.find('.pdm-plan-summary').text()).toContain('项目发货日期2026-09-15')
    expect(wrapper.find('.pdm-plan-summary').text()).not.toContain('2026-09-30')
    expect(wrapper.find('.pdm-gantt-shipping.is-header').attributes('title')).toBe('项目发货日期：2026-09-15')
    expect(Number.parseFloat((wrapper.find('.pdm-gantt-shipping.is-header').element as HTMLElement).style.left)).toBeGreaterThan(0)
    expect(wrapper.find('.pdm-plan-legend').text()).toContain('发货日')
    expect(wrapper.find('.pdm-plan-summary').text()).not.toContain('资源冲突')
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })
  it('生成新计划提交独立阶段排期，旧模板缺少配置时禁止生成', async () => {
    api.listProjectPlanTemplates.mockResolvedValue([{ ...template, stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'client', name: '客户端调试', participatesInDelivery: false, independentDurationDays: 12 },
    ] }])
    api.generateProjectPlan.mockResolvedValue(draft)
    render()
    await flushPromises()
    await clickText('重新生成')
    expect(document.body.textContent).toContain('客户端调试 · 开始日期')
    await clickText('生成计划')
    expect(api.generateProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ independentStages: [{ stage: 'client', startDate: '2026-09-16', durationDays: 12 }] }), 'test')
  })
  it('时间轴随可用宽度适配，草稿甘特条和阶段使用中性显示', async () => {
    const original = globalThis.ResizeObserver
    let resized = () => {}
    let width = 980
    const clientWidth = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(() => width)
    vi.stubGlobal('ResizeObserver', class {
      constructor(private callback: () => void) {}
      observe(element: Element) { if (element.classList.contains('pdm-gantt-shell')) resized = this.callback }
      disconnect() {}
      unobserve() {}
    })
    try {
      const wrapper = render()
      await flushPromises()
      expect((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width).toBe('650px')
      width = 1400
      resized()
      await flushPromises()
      expect((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width).toBe('1070px')
      expect(wrapper.find('.pdm-gantt-bar').classes()).toContain('is-neutral')
      expect(wrapper.find('.pdm-stage-badge').exists()).toBe(false)
    } finally {
      clientWidth.mockRestore()
      vi.stubGlobal('ResizeObserver', original)
    }
  })

  it('交付工期和客户端调试工期实时联动验收开始，暂不建立按连续关系联动', async () => {
    api.listProjectPlanTemplates.mockResolvedValue([{ ...template, stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'client', name: '客户端调试', participatesInDelivery: false, independentDurationDays: 12 },
      { code: 'accept', name: '验收推进', participatesInDelivery: false, independentDurationDays: 5 },
    ] }])
    api.generateProjectPlan.mockResolvedValue(draft)
    render()
    await flushPromises()
    await clickText('重新生成')
    const sections = () => [...document.querySelectorAll('.pdm-post-delivery-stage')]
    const date = (index: number) => sections()[index]!.querySelector<HTMLInputElement>('.el-date-editor input')!
    expect(date(0).value).toBe('2026-09-16')
    expect(date(1).value).toBe('2026-09-28')
    expect(date(1).disabled).toBe(true)
    const setNumber = async (label: string, value: string) => {
      const input = document.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`)!
      expect(input).toBeTruthy()
      input.value = value
      input.dispatchEvent(new Event('input', { bubbles: true }))
      input.dispatchEvent(new Event('change', { bubbles: true }))
      await flushPromises()
    }
    await setNumber('交付总工期', '60')
    expect(date(0).value).toBe('2026-11-09')
    expect(date(1).value).toBe('2026-11-21')
    await setNumber('客户端调试阶段工期', '15')
    expect(date(1).value).toBe('2026-11-24')
    const defer = (index: number) => sections()[index]!.querySelector<HTMLInputElement>('input[type=checkbox]')!
    defer(0).click()
    await flushPromises()
    expect(defer(0).checked).toBe(true)
    expect(defer(1).checked).toBe(true)
    expect(date(0).disabled).toBe(true)
    defer(1).click()
    await flushPromises()
    expect(defer(0).checked).toBe(false)
    expect(defer(1).checked).toBe(false)
    defer(1).click()
    await flushPromises()
    await clickText('生成计划')
    expect(api.generateProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({
      totalDurationDays: 60, independentStages: [{ stage: 'client', startDate: '2026-11-09', durationDays: 15 }], deferredStages: ['accept'],
    }), 'test')
  })

  it('后两阶段全部暂不建立时提交空排期和明确的暂缓阶段列表', async () => {
    api.listProjectPlanTemplates.mockResolvedValue([{ ...template, stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'client', name: '客户端调试', participatesInDelivery: false, independentDurationDays: 15 },
      { code: 'accept', name: '验收推进', participatesInDelivery: false, independentDurationDays: 15 },
    ] }])
    api.generateProjectPlan.mockResolvedValue(draft)
    render()
    await flushPromises()
    await clickText('重新生成')
    document.querySelector<HTMLInputElement>('.pdm-post-delivery-stage input[type=checkbox]')!.click()
    await flushPromises()
    await clickText('生成计划')
    expect(api.generateProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ independentStages: [], deferredStages: ['client', 'accept'] }), 'test')
  })

  it('目标子项目按复选框逐行显示，已生效计划不可覆盖', async () => {
    render(root)
    await flushPromises()
    await clickText('复制计划')
    const rows = [...document.querySelectorAll('.pdm-plan-targets__list .el-checkbox')]
    expect(rows).toHaveLength(2)
    expect(rows[0]!.textContent).toContain('P1-2 · 设备二')
    expect(rows[0]!.textContent).toContain('默认跟随主计划（复制后转独立）')
    expect(rows[0]!.querySelector('input')!.checked).toBe(true)
    expect(rows[1]!.textContent).toContain('已生效，不可覆盖')
    expect(rows[1]!.querySelector('input')!.disabled).toBe(true)
    rows[0]!.querySelector('input')!.click()
    await flushPromises()
    expect(document.querySelector('.pdm-plan-targets__header')!.textContent).toContain('已选 0')
    expect(api.reuseProjectPlan).not.toHaveBeenCalled()
  })

  it('草稿任务使用自定义阶段，保存不弹变更原因也不提交实际进度', async () => {
    const prompt = vi.spyOn(ElMessageBox, 'prompt')
    const success = vi.spyOn(ElMessage, 'success')
    const wrapper = render()
    await flushPromises()
    expect(document.body.textContent).toContain('待计划生效')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    const row = document.querySelector<HTMLElement>('.pdm-gantt-info-row.is-task')!
    expect(row.querySelector('.pdm-gantt-stage-cell')?.textContent).toBe('方案确认')
    row.click()
    await flushPromises()
    expect(document.body.textContent).toContain('基线生效后才可填报实际进度')
    for (const label of ['任务名称', '阶段', '进度权重']) expect(document.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`)!.readOnly).toBe(true)
    expect(document.querySelector<HTMLInputElement>('input[aria-label="阶段"]')!.value).toBe('方案确认')
    await clickText('保存')
    expect(prompt).not.toHaveBeenCalled()
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ changeReason: '', tasks: expect.arrayContaining([expect.objectContaining({ name: '方案检查', stage: 'custom-review', weight: 1 })]) }), 'test')
    expect(api.updateProjectPlanTaskProgress).not.toHaveBeenCalled()
    expect(success).toHaveBeenCalledWith('草稿已保存，提交基线后生效', { scope: 'page' })
  })

  it('项目页面提供计划模板入口并保留生成时模板选择', async () => {
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).not.toContain('模板设置')
    expect(wrapper.text()).not.toContain('复制为新模板')
    expect(api.listProjectPlanTemplates).toHaveBeenCalledWith('test', false, 'child')
    await clickText('重新生成')
    expect(document.body.textContent).toContain('设备模板')
    expect(api.saveProjectPlanTemplate).not.toHaveBeenCalled()
  })

  it('主项目汇总收起阶段时同时收起项目明细，再次展开恢复阶段和任务', async () => {
    const rootPlan = { ...structuredClone(draft), id: 'root-plan', projectId: 'root' }
    api.readProjectPlan.mockResolvedValue(rootPlan)
    api.readProjectPlanPortfolio.mockResolvedValue({ rootProjectId: 'root', currentStage: 'custom-review', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [
      { projectId: 'root', projectCode: 'P1', projectName: '主项目', isRoot: true, hasPlan: true, plan: rootPlan },
      { projectId: 'child', projectCode: 'P1-1', projectName: '设备一', isRoot: false, hasPlan: true, plan: { ...structuredClone(draft), projectId: 'child' } },
      { projectId: 'target', projectCode: 'P1-2', projectName: '设备二', isRoot: false, hasPlan: false },
    ] })
    const wrapper = render(root)
    await flushPromises()
    expect(wrapper.findAll('.pdm-gantt-info-row.is-project').map(row => row.attributes('aria-expanded'))).toEqual(['false', 'false'])
    await wrapper.get('.pdm-gantt-info-row.is-project').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').exists()).toBe(true)
    expect(wrapper.find('.pdm-gantt-info-row.is-task').exists()).toBe(true)
    await wrapper.find('[aria-label="收起全部阶段"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').exists()).toBe(false)
    expect(wrapper.find('.pdm-gantt-info-row.is-task').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-gantt-info-row')).toHaveLength(2)
    expect(wrapper.find('[aria-label="展开全部阶段"]').exists()).toBe(true)
    await wrapper.find('[aria-label="展开全部阶段"]').trigger('click')
    expect(wrapper.findAll('.pdm-gantt-info-row.is-task')).toHaveLength(2)
    expect(wrapper.find('.pdm-gantt-info-row.is-stage').exists()).toBe(true)
    expect(wrapper.find('.pdm-gantt-info-row.is-task').exists()).toBe(true)
  })

  it('阶段可折叠且日期轴不变，提交基线紧邻刷新左侧', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), tasks: [{ ...structuredClone(draft.tasks[0]!), status: 'Completed', completionPercent: 100, actualFinish: '2026-09-16' }] })
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    const ticks = wrapper.find('.pdm-gantt-timeline-head').text()
    expect(wrapper.find('.pdm-gantt-info-row.is-stage .pdm-gantt-name').text()).toBe('方案确认1 项任务')
    expect(wrapper.find('.pdm-gantt-info-row.is-task .pdm-gantt-name').text()).toBe('方案检查')
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').text()).toBe('2026-09-10 ~ 2026-09-15')
    expect(wrapper.find('.pdm-gantt-info-head').text()).toContain('完成日期')
    expect(wrapper.find('.pdm-gantt-info-row.is-task > span:nth-child(8)').text()).toBe('2026-09-16')
    expect(wrapper.find('.pdm-gantt-info-row.is-task').exists()).toBe(true)
    await wrapper.find('.pdm-gantt-info-row.is-stage').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-row.is-task').exists()).toBe(false)
    expect(wrapper.find('.pdm-gantt-timeline-head').text()).toBe(ticks)
    await wrapper.find('[aria-label="展开全部阶段"]').trigger('click')
    expect(wrapper.findAll('.pdm-gantt-info-row')).toHaveLength(wrapper.findAll('.pdm-gantt-timeline-row').length)
    expect(wrapper.findAll('.pdm-plan-toolbar__actions > button').slice(0, 2).map(item => item.text())).toEqual(['提交基线', '刷新'])
    expect(wrapper.find('.pdm-plan-summary').text()).toContain('项目发货日期2026-09-15')
  })

  it('窄屏保留任务和时间轴，定位今天、展开列和全屏均不重新读取或写入计划', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(428)
    const wrapper = render()
    await flushPromises()
    const width = () => parseFloat((wrapper.get('.pdm-gantt-timeline-head').element as HTMLElement).style.width)
    const initialReads = api.readProjectPlan.mock.calls.length
    expect(initialReads).toBe(2) // 当前子项目与主项目各读取一次
    const original = width()
    expect(original).toBeGreaterThan(428 * .6)
    expect(wrapper.get('.pdm-gantt-info-head').text()).toBe('项目 / 任务')
    expect(wrapper.get('.pdm-plan-zoom .is-active').text()).toBe('周')
    await wrapper.get('.pdm-plan-fullscreen').trigger('click')
    expect(wrapper.classes()).toContain('is-plan-fullscreen')
    expect(wrapper.find('.pdm-plan-summary').exists()).toBe(false)
    await clickText('定位今天')
    expect(wrapper.find('.pdm-gantt-today.is-header').exists()).toBe(true)
    expect(width()).toBeGreaterThan(original)
    await clickText('全计划')
    expect(width()).toBe(original)
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="编辑方案检查工期"]').exists()).toBe(true)
    await wrapper.get('[aria-label="折叠信息列"]').trigger('click')
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flushPromises()
    expect(wrapper.classes()).not.toContain('is-plan-fullscreen')
    expect(api.readProjectPlan).toHaveBeenCalledTimes(initialReads)
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })

  it('已生效计划按到期日显示任务风险，已完成、暂停和草稿不误报', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    try {
      vi.setSystemTime(new Date(2026, 8, 10, 12))
      const tasks = ['09', '10', '17', '18', '08'].map((day, index) => ({
        ...draft.tasks[0]!, id: String(index), name: '任务' + index, sortOrder: index * 10,
        plannedStart: '2026-09-01', plannedFinish: '2026-09-' + day,
        status: index === 4 ? 'Completed' as const : 'NotStarted' as const,
        completionPercent: index === 4 ? 100 : 0,
      }))
      const owner = { ...draft, approvalStatus: 'Approved' as const, tasks }
      api.readProjectPlan.mockResolvedValue(owner)
      const wrapper = render()
      await flushPromises()
      const labels = () => wrapper.findAll('.pdm-gantt-info-row.is-task em').map(item => item.text())
      expect(labels()).toEqual(['滞后', '风险', '风险'])
      expect(wrapper.findAll('.pdm-gantt-bar.is-lagging')).toHaveLength(1)
      expect(wrapper.findAll('.pdm-gantt-bar.is-risk')).toHaveLength(2)
      await wrapper.get('.pdm-gantt-info-row.is-task').trigger('mouseenter')
      expect(wrapper.get('.pdm-plan-legend').text()).toContain('滞后 1 天')
      for (const snapshot of [{ ...owner, currentStage: 'Paused' }, { ...owner, approvalStatus: 'Draft' as const }]) {
        api.readProjectPlan.mockResolvedValue(snapshot)
        await clickText('刷新')
        expect(labels()).toEqual([])
      }
    } finally {
      vi.useRealTimers()
    }
  })

  it('阶段列紧邻任务显示所属阶段，折叠信息列后释放时间轴空间', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(1390)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.get('.pdm-gantt-info-head').text()).toBe('项目 / 任务责任人进度')
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-info-head').text()).toBe('项目 / 任务阶段责任人进度计划日期工期完成日期')
    expect(wrapper.find('[aria-label="收起全部阶段"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="折叠信息列"]').exists()).toBe(true)
    expect(wrapper.find('.pdm-gantt-info-row.is-stage .pdm-gantt-stage-cell').text()).toBe('方案确认')
    expect(wrapper.find('.pdm-gantt-info-row.is-task .pdm-gantt-stage-cell').text()).toBe('方案确认')
    expect((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width).toBe('646px')
    await wrapper.find('[aria-label="折叠信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-table').classes()).toContain('is-info-collapsed')
    expect(wrapper.find('.pdm-gantt-info-head').text()).toBe('项目 / 任务责任人进度')
    expect(wrapper.find('.pdm-gantt-stage-cell').exists()).toBe(false)
    expect((wrapper.find('.pdm-gantt-timeline-head').element as HTMLElement).style.width).toBe('1060px')
    await wrapper.find('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('.pdm-gantt-table').classes()).not.toContain('is-info-collapsed')
    expect(wrapper.find('.pdm-gantt-info-head').text()).toBe('项目 / 任务阶段责任人进度计划日期工期完成日期')
  })

  it('新计划默认60天，厂外调试计划统一暂不建立', async () => {
    api.readProjectPlan.mockResolvedValue(null)
    api.listProjectPlanTemplates.mockResolvedValue([{ ...template, stages: [
      { code: 'custom-review', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 },
      { code: 'client', name: '客户端调试', participatesInDelivery: false, independentDurationDays: 15 },
      { code: 'accept', name: '验收推进', participatesInDelivery: false, independentDurationDays: 15 },
    ] }])
    render(root)
    await flushPromises()
    await clickText('编辑主计划')
    await clickText('生成初始计划')
    const today = new Date()
    const expectedToday = `${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`
    expect(document.querySelector<HTMLInputElement>('.pdm-plan-form__grid .el-date-editor input')!.value).toBe(expectedToday)
    expect(document.querySelector<HTMLInputElement>('input[aria-label="交付总工期"]')!.value).toBe('60')
    expect(document.querySelectorAll('.pdm-offsite-plan')).toHaveLength(1)
    expect(document.querySelector<HTMLInputElement>('.pdm-offsite-plan > header input[type=checkbox]')!.checked).toBe(true)
    expect([...document.querySelectorAll<HTMLInputElement>('.pdm-post-delivery-stage input[type=checkbox]')].every(item => item.checked)).toBe(true)
  })

  it('日期区间保存保留模板字段，实际进度提供0到100的十等分选择', async () => {
    api.readProjectPlan.mockResolvedValue({ ...draft, approvalStatus: 'Approved' })
    api.updateProjectPlanTaskProgress.mockResolvedValue(draft)
    const wrapper = render()
    await flushPromises()
    await wrapper.find('.pdm-gantt-info-row.is-task').trigger('click')
    await flushPromises()
    expect(wrapper.findAllComponents(ElDatePicker).filter(item => item.props('type') === 'daterange')).toHaveLength(1)
    const slider = wrapper.findComponent(ElSlider)
    expect(slider.props('step')).toBe(10)
    expect(slider.props('showStops')).toBe(true)
    expect(Object.keys(slider.props('marks') ?? {})).toEqual(['0','10','20','30','40','50','60','70','80','90','100'])
    slider.vm.$emit('update:modelValue', 30)
    await clickText('保存')
    expect(api.updateProjectPlanTaskProgress).toHaveBeenCalledWith('child', 'task', expect.objectContaining({ completionPercent: 30, expectedRowVersion: 1 }), 'test')
  })

  it('详情日期区间同时更新起止日期且不改模板字段', async () => {
    const wrapper = render()
    await flushPromises()
    await wrapper.find('.pdm-gantt-info-row.is-task').trigger('click')
    await flushPromises()
    const picker = wrapper.findAllComponents(ElDatePicker).find(item => item.props('type') === 'daterange')!
    picker.vm.$emit('update:modelValue', ['2026-09-15', '2026-09-20'])
    await clickText('保存')
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({ tasks: [expect.objectContaining({ ...draft.tasks[0], plannedStart: '2026-09-15', plannedFinish: '2026-09-20' })] }), 'test')
  })

  it('责任人和日期行内编辑不打开详情，保存携带版本且只修改选中字段', async () => {
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    await wrapper.find('[aria-label="编辑方案检查责任人"]').trigger('click')
    expect(document.body.textContent).not.toContain('任务详情与实际进度')
    wrapper.find('.pdm-gantt-inline-editor').findComponent(ElSelect).vm.$emit('update:modelValue', 'pm')
    await clickText('保存责任人')
    expect(api.saveProjectPlan).toHaveBeenLastCalledWith('child', expect.objectContaining({ expectedRowVersion: 1, tasks: [expect.objectContaining({ ...draft.tasks[0], assignee: 'pm' })] }), 'test')
    await wrapper.find('[aria-label="编辑方案检查计划日期"]').trigger('click')
    wrapper.findComponent(ElDatePicker).vm.$emit('update:modelValue', ['2026-09-12', '2026-09-18'])
    await clickText('保存日期')
    expect(api.saveProjectPlan).toHaveBeenLastCalledWith('child', expect.objectContaining({ tasks: [expect.objectContaining({ ...draft.tasks[0], plannedStart: '2026-09-12', plannedFinish: '2026-09-18' })] }), 'test')
    expect(document.body.textContent).not.toContain('任务详情与实际进度')
  })

  it('已生效计划排期只读，申请仅提交变更权限且原排期不变', async () => {
    const approved = { ...structuredClone(draft), approvalStatus: 'Approved', approvedBy: 'approver' }
    api.readProjectPlan.mockResolvedValue(approved)
    api.submitProjectPlanChange.mockResolvedValue(approved)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-gantt-bar.is-draggable').exists()).toBe(false)
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="编辑方案检查责任人"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="编辑方案检查工期"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="完成方案检查"]').exists()).toBe(true)
    await clickText('变更计划')
    const input = document.querySelector<HTMLTextAreaElement>('textarea[aria-label="计划变更原因"]')!
    input.value = '客户调整交期'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    api.submitProjectPlanChange.mockResolvedValue({ ...approved, rowVersion: 2, changeDraftSource: structuredClone(approved), changeRequest: { id: 'request', tasks: [], reason: '客户调整交期', submittedBy: 'pm', submittedAt: '', approvalAssignee: 'approver', status: 'Approved' } })
    await clickText('提交并取得变更权限')
    expect(api.submitProjectPlanChange).toHaveBeenCalledWith('child', { tasks: [], reason: '客户调整交期', expectedRowVersion: 1 }, 'test')
    expect(wrapper.find('.pdm-gantt-info-row.is-task').text()).toContain('2026-09-10 ~ 2026-09-15')
    await clickText('变更申请记录')
    expect(document.body.textContent).toContain('变更草稿编辑中')
    expect(document.body.textContent).toContain('未预先提交任务排期修改')
    expect([...document.querySelectorAll('button')].some(item => item.textContent === '批准权限')).toBe(false)
    await wrapper.setProps({ currentUsername: 'approver' })
    expect([...document.querySelectorAll('button')].some(item => item.textContent === '批准权限')).toBe(false)
    expect(api.saveProjectPlan).not.toHaveBeenCalled()
  })

  it('历史序号包含变更草稿，不作为基线版本号显示', async () => {
    const v1 = { ...structuredClone(draft), approvalStatus: 'Approved' as const, baselineVersion: 1,
      plannedStart: '2026-12-31', plannedFinish: '2026-12-31', forecastFinish: '2026-12-31' }
    const v2 = { ...structuredClone(v1), baselineVersion: 2, plannedStart: '2026-12-30', plannedFinish: '2026-12-30' }
    api.readProjectPlan.mockResolvedValue(v2)
    api.listProjectPlanVersions.mockResolvedValue([
      { id: 'second', versionNumber: 3, snapshot: v2, changeReason: '提交基线V2', createdBy: 'pm', createdAt: v2.updatedAt },
      { id: 'draft', versionNumber: 2, snapshot: v1, changeReason: '创建变更草稿', createdBy: 'pm', createdAt: v1.updatedAt },
      { id: 'first', versionNumber: 1, snapshot: v1, changeReason: '提交基线V1', createdBy: 'pm', createdAt: v1.updatedAt },
    ])
    render()
    await flushPromises()
    await clickText('版本对比')
    expect(Array.from(document.querySelectorAll('.pdm-plan-version-list strong'), el => el.textContent))
      .toEqual(['记录 3 · 提交基线V2', '记录 2 · 创建变更草稿', '记录 1 · 提交基线V1'])
    const dates = document.querySelectorAll('.pdm-plan-version-list small')
    expect(dates[0]?.textContent).toContain('计划 2026-12-30 — 2026-12-30 · 预计完成 2026-12-31')
    expect(dates[2]?.textContent).not.toContain('预计完成')
  })

  it('获批后的变更草稿可版本对比并由申请人完成生效', async () => {
    const source = { ...structuredClone(draft), approvalStatus: 'Approved' as const, approvedBy: 'approver' }
    const editable = { ...structuredClone(source), rowVersion: 5,
      tasks: [{ ...structuredClone(source.tasks[0]!), plannedStart: '2026-09-12', plannedFinish: '2026-09-18', completionPercent: 20 }],
      changeDraftSource: source,
      changeRequest: { id: 'request', tasks: [], reason: '客户调整交期', submittedBy: 'pm', submittedAt: '', approvalAssignee: 'approver', status: 'Approved' as const },
    }
    api.readProjectPlan.mockResolvedValue(editable)
    api.listProjectPlanVersions.mockResolvedValue([])
    api.submitProjectPlanBaseline.mockResolvedValue({ ...editable, changeDraftSource: null, baselineVersion: 2, rowVersion: 6 })
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).toContain('正在编辑变更草稿')
    expect(wrapper.find('.pdm-gantt-bar.is-draggable').exists()).toBe(true)
    await clickText('版本对比')
    expect(document.body.textContent).toContain('本次变更前的现行计划')
    expect(document.body.textContent).toContain('2026-09-10 ～ 2026-09-15')
    expect(document.body.textContent).toContain('2026-09-12 ～ 2026-09-18')
    await clickText('提交基线')
    expect(api.submitProjectPlanBaseline).toHaveBeenCalledWith('child', 5, 'test')
  })

  it('获批后的变更申请人可删除现行计划和草稿并重新生成', async () => {
    const source = { ...structuredClone(draft), approvalStatus: 'Approved' as const, approvedBy: 'approver' }
    const editable = { ...structuredClone(source), rowVersion: 5, changeDraftSource: source,
      changeRequest: { id: 'request', tasks: [], reason: '重新规划', submittedBy: 'pm', submittedAt: '', approvalAssignee: 'approver', status: 'Approved' as const },
    }
    api.readProjectPlan.mockResolvedValue(editable)
    api.deleteProjectPlan.mockResolvedValue(undefined)
    const wrapper = render()
    await flushPromises()

    const deleteButton = deleteMenuItem(wrapper)
    expect(deleteButton.attributes('disabled')).toBeUndefined()
    expect(deleteButton.attributes('title')).toBe('删除现行计划和变更草稿')
    await clickText('删除计划')
    expect(document.body.textContent).toContain('现行计划和变更草稿')
    expect(document.body.textContent).toContain('实际进度、审批记录和历史版本将永久移除')
    api.readProjectPlan.mockResolvedValue(null)
    await clickText('确认删除计划')
    expect(api.deleteProjectPlan).toHaveBeenCalledWith('child', 5, false, 'test')
    expect(deleteMenuItem(wrapper).attributes('disabled')).toBeDefined()
  })

  it('审批生效计划显示当前暂停状态，调整入口移至项目设置', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', approvedBy: 'approver', baselineVersion: 1, currentStage: 'Paused', manualStage: 'Paused', manualStageReason: '客户暂停' })
    const wrapper = render()
    await flushPromises()
    expect(wrapper.text()).not.toContain('设置基线')
    expect(wrapper.text()).toContain('暂停')
    expect(wrapper.text()).not.toContain('恢复或取消')
  })

  it('变更原因显示必填星号，未填写时在当前弹窗显示校验错误', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', approvedBy: 'approver' })
    render()
    await flushPromises()
    await clickText('变更计划')
    expect(document.querySelector('.pdm-plan-required')?.textContent).toBe('*')
    await clickText('提交并取得变更权限')
    const dialog = [...document.querySelectorAll('.el-dialog')].find(item => item.textContent?.includes('申请计划变更'))!
    expect(dialog.querySelector('[role="alert"]')?.textContent).toContain('表单校验失败')
    expect(dialog.querySelector('[role="alert"]')?.textContent).toContain('请填写变更原因')
    expect(api.submitProjectPlanChange).not.toHaveBeenCalled()
  })

  it('变更申请接口报错时在当前弹窗显示详情并保留输入', async () => {
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), approvalStatus: 'Approved', approvedBy: 'approver' })
    api.submitProjectPlanChange.mockRejectedValueOnce(new Error('计划数据已更新，请重新确认后操作。'))
    render()
    await flushPromises()
    await clickText('变更计划')
    const input = document.querySelector<HTMLTextAreaElement>('textarea[aria-label="计划变更原因"]')!
    input.value = '客户调整交期'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await clickText('提交并取得变更权限')
    const dialog = [...document.querySelectorAll('.el-dialog')].find(item => item.textContent?.includes('申请计划变更'))!
    expect(dialog.querySelector('[role="alert"]')?.textContent).toContain('变更申请提交失败')
    expect(dialog.querySelector('[role="alert"]')?.textContent).toContain('计划数据已更新，请重新确认后操作。')
    expect(dialog.querySelector<HTMLTextAreaElement>('textarea[aria-label="计划变更原因"]')?.value).toBe('客户调整交期')
  })

  it('审批中仍可拖动、编辑和重新生成，修改会提示自动撤回审批', async () => {
    api.readProjectPlan.mockResolvedValue({ ...draft, approvalStatus: 'Pending' })
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-gantt-bar.is-draggable').exists()).toBe(true)
    await wrapper.get('[aria-label="展开信息列"]').trigger('click')
    expect(wrapper.find('[aria-label="编辑方案检查计划日期"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="编辑方案检查工期"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('重新生成')
    expect(wrapper.find('.pdm-plan-summary').text()).toContain('项目发货日期2026-09-15')
    expect(wrapper.text()).not.toContain('修改计划会自动撤回本次审批')
    expect(wrapper.find('.pdm-plan-toolbar').text()).toContain('更多操作')
  })

  it('项目计划工具栏打开模板设置，项目经理可复制系统模板', async () => {
    const wrapper = render()
    await flushPromises()
    expect(wrapper.find('.pdm-plan-toolbar').text()).toContain('更多操作')
    await clickText('计划模板')
    expect(document.body.textContent).toContain('项目计划模板')
    expect(document.body.textContent).toContain('复制为个人模板')
    expect(api.listProjectPlanTemplates).toHaveBeenCalledWith('test', true, 'child')
  })

  it('计划编辑态可删除全部未开始子任务，已有进度的任务保持锁定', async () => {
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const optionalPlan = { ...structuredClone(draft), tasks: [
      structuredClone(draft.tasks[0]!),
      { ...structuredClone(draft.tasks[0]!), id: 'custom', name: '自定义任务', sortOrder: 20, isCustom: true, isRequired: false },
    ] }
    api.readProjectPlan.mockResolvedValue(optionalPlan)
    const wrapper = render()
    await flushPromises()
    expect(wrapper.findAll('[aria-label^="删除任务"]')).toHaveLength(2)
    await wrapper.findAll('.pdm-gantt-info-row.is-task')[1]!.trigger('click')
    await clickText('删除任务')
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({
      tasks: [expect.objectContaining({ id: 'task' })], expectedRowVersion: 1, changeReason: '删除任务：自定义任务',
    }), 'test')

    api.saveProjectPlan.mockClear()
    wrapper.unmount()
    api.readProjectPlan.mockResolvedValue({ ...structuredClone(draft), tasks: [
      { ...structuredClone(draft.tasks[0]!), workflowKey: 'drawing.review' },
      { ...structuredClone(draft.tasks[0]!), id: 'other', sortOrder: 20 },
    ] })
    const lockedWrapper = render()
    await flushPromises()
    await lockedWrapper.find('.pdm-gantt-info-row.is-task').trigger('click')
    expect(document.body.textContent).toContain('流程必需任务沿用模板配置')
    const deleteButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.trim() === '删除任务')!
    expect(deleteButton.disabled).toBe(false)
  })

  it('计划编辑态可修改自定义任务名称，并可拖动同阶段子任务排序', async () => {
    const editablePlan = { ...structuredClone(draft), tasks: [
      { ...structuredClone(draft.tasks[0]!), id: 'first', name: '第一任务', sortOrder: 10 },
      { ...structuredClone(draft.tasks[0]!), id: 'second', name: '第二任务', sortOrder: 20 },
      { ...structuredClone(draft.tasks[0]!), id: 'custom', name: '自定义任务', sortOrder: 30, isCustom: true, isRequired: false },
    ] }
    api.readProjectPlan.mockResolvedValue(editablePlan)
    const wrapper = render()
    await flushPromises()

    await wrapper.findAll('.pdm-gantt-info-row.is-task')[2]!.trigger('click')
    const nameInput = document.querySelector<HTMLInputElement>('input[aria-label="任务名称"]')!
    expect(nameInput.readOnly).toBe(false)
    nameInput.value = '已改名的自定义任务'
    nameInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flushPromises()
    api.saveProjectPlan.mockResolvedValueOnce({
      ...editablePlan, rowVersion: 2,
      tasks: editablePlan.tasks.map(task => task.id === 'custom' ? { ...task, name: '已改名的自定义任务' } : task),
    })
    await clickText('保存')
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({
      tasks: expect.arrayContaining([expect.objectContaining({ id: 'custom', name: '已改名的自定义任务' })]),
    }), 'test')

    api.saveProjectPlan.mockClear()
    expect(wrapper.find('[aria-label^="上移任务"]').exists()).toBe(false)
    const taskRows = wrapper.findAll('.pdm-gantt-info-row.is-task')
    const taskNames = () => wrapper.findAll('.pdm-gantt-info-row.is-task .pdm-gantt-name strong').map(item => item.text())
    expect(taskRows[1]!.attributes('draggable')).toBe('true')
    expect(wrapper.find('.pdm-gantt-timeline-row').attributes('draggable')).toBeUndefined()
    const dataTransfer = { setData: vi.fn(), effectAllowed: '', dropEffect: '' }
    let finishSave!: (result: ProjectPlan) => void
    api.saveProjectPlan.mockImplementationOnce(() => new Promise<ProjectPlan>(resolve => { finishSave = resolve }))
    await taskRows[2]!.trigger('dragstart', { dataTransfer })
    await taskRows[1]!.trigger('dragover', { dataTransfer, clientY: 0 })
    await new Promise<void>(resolve => requestAnimationFrame(() => resolve()))
    expect(taskRows[1]!.attributes('data-task-drop')).toBe('before')
    expect(taskRows[1]!.element.nextElementSibling?.getAttribute('data-task-drop')).toBe('before')
    await taskRows[1]!.trigger('drop', { dataTransfer, clientY: 0 })
    expect(wrapper.find('[data-task-drop]').exists()).toBe(false)
    expect(taskNames()).toEqual(['第一任务', '已改名的自定义任务', '第二任务'])
    expect(wrapper.text()).toContain('正在保存任务顺序')
    expect(api.saveProjectPlan).toHaveBeenCalledWith('child', expect.objectContaining({
      changeReason: '拖动调整任务排序：已改名的自定义任务', expectedRowVersion: 2,
      tasks: expect.arrayContaining([
        expect.objectContaining({ id: 'second', sortOrder: 30 }),
        expect.objectContaining({ id: 'custom', sortOrder: 20 }),
      ]),
    }), 'test')
    finishSave({ ...editablePlan, rowVersion: 3, tasks: api.saveProjectPlan.mock.lastCall![1].tasks })
    await flushPromises()
    expect(taskNames()).toEqual(['第一任务', '已改名的自定义任务', '第二任务'])

    const reorderedRows = wrapper.findAll('.pdm-gantt-info-row.is-task')
    api.saveProjectPlan.mockRejectedValueOnce(new Error('计划数据已更新，请重新确认后操作。'))
    await reorderedRows[2]!.trigger('dragstart', { dataTransfer })
    await reorderedRows[0]!.trigger('drop', { dataTransfer, clientY: 0 })
    await flushPromises()
    expect(api.saveProjectPlan).toHaveBeenLastCalledWith('child', expect.objectContaining({ expectedRowVersion: 3 }), 'test')
    expect(taskNames()).toEqual(['第一任务', '已改名的自定义任务', '第二任务'])
  })
})
