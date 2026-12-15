import ElementPlus, { ElMessageBox } from 'element-plus'
import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ValidationPlanManager from '../src/components/ValidationPlanManager.vue'
import { fresh, gageProjectSavedEvent } from '../src/gageStudy'
import { grrProjectSavedEvent, newGrrStudy } from '../src/designTools/grrStudy'
import { userDisplayNameKey } from '../src/userDisplay'

const api = vi.hoisted(() => ({
  requestJson: vi.fn(),
  readValidationCheckCatalog: vi.fn(),
  readProjectValidationPlan: vi.fn(),
  readProjectValidationPlanSummaries: vi.fn(),
  validationPlanSummaryBatchSize: 500,
  saveProjectValidationPlan: vi.fn(),
  appendProjectValidationPlanItems: vi.fn(),
  updateProjectValidationPlanStandards: vi.fn(),
  saveValidationCheckCategory: vi.fn(),
  deleteValidationCheckCategory: vi.fn(),
  saveValidationCheckItem: vi.fn(),
  deleteValidationCheckItem: vi.fn(),
  exportProjectValidationPlan: vi.fn(),
  createProjectValidationPlanRevision: vi.fn(),
  submitProjectValidationPlan: vi.fn(),
  decideValidationPlanApproval: vi.fn(),
  uploadValidationPlanAttachment: vi.fn(),
  downloadValidationPlanAttachment: vi.fn(),
  recognizeValidationPlanAttachment: vi.fn(),
  readValidationPlanExecutionRecords: vi.fn(),
  confirmValidationPlanExecution: vi.fn(),
}))

vi.mock('../src/api', () => api)

const category = { id: 'category-1', name: '安全相关', sortOrder: 10, isActive: true, itemCount: 1, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 }
const item = { id: 'item-1', categoryId: category.id, content: '急停按钮应在一秒内触及', defaultInformationSource: '内部评审', sortOrder: 10, isActive: true, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 }
const projectDefaults = { owner: 'engineer', stage: '正常', vaultName: 'UPLM', vaultLocation: '', releaseLocation: '', quantity: 1, serialNumbers: [], responsibleUsers: [], collaborativeProjectManagers: [], designers: [], canAssignExecutionUnit: false, canManageMainStaffing: false, canAssignDesigners: false, canReadContent: true }
const rootProject = { ...projectDefaults, id: 'project-root', code: 'P700005', name: '钢珠送料机' }
const childProject = { ...projectDefaults, id: 'project-1', code: 'P700005-3', name: '切料机构', parentProjectId: rootProject.id, rootProjectId: rootProject.id }
const childPlan = {
  id: 'plan-1', projectId: childProject.id, preparedBy: 'engineer', validationDate: '2026-09-09',
  revisionNumber: 1, state: 'Draft' as const, approvalTasks: [],
  attachments: [
    { id: 'file-plan', planId: 'plan-1', kind: 'PlanDocument' as const, originalFileName: '验证计划.xlsx', fileVersion: 2, storageRelativePath: '验收资料/验证计划/.versions/R001/PlanDocument/验证计划.xlsx', fileLength: 2048, sha256: 'A'.repeat(64), uploadedBy: 'engineer', uploadedAt: '2026-09-09T12:00:00Z' },
    { id: 'file-evidence', planId: 'plan-1', kind: 'Evidence' as const, originalFileName: 'GRR数据.xlsx', fileVersion: 1, storageRelativePath: '验收资料/验证计划/.versions/R001/Evidence/GRR数据.xlsx', fileLength: 4096, sha256: 'B'.repeat(64), uploadedBy: 'engineer', uploadedAt: '2026-09-09T12:10:00Z' },
  ],
  items: [], createdBy: 'engineer', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'engineer', updatedAt: '2026-09-09T12:10:00Z', rowVersion: 1,
}

describe('ValidationPlanManager', () => {
  const mountSummary = (extra: Record<string, unknown> = {}) => mount(ValidationPlanManager, {
    props: { projectId:childProject.id, projectCode:childProject.code, projectName:childProject.name, projects:[rootProject, childProject], token:'token', currentUsername:'engineer', currentDisplayName:'工程师', canEdit:true, canManageCatalog:false, ...extra },
    global: { plugins:[ElementPlus], stubs: {
      GageStudy: { props: ['projectReport'], template: '<div data-gage-report>{{ projectReport.summary.title }}</div>' },
      GrrStudyReport: { props: ['study'], template: '<div data-grr-report>{{ study.item }}</div>' },
    } },
  })
  describe('质量验收报告列', () => {
    const cg = 'Cg/Cgk 分析报告'
    const grr = 'GRR 分析报告'
    const reports = (project: typeof rootProject, kind = cg) =>
      `/api/projects/${project.id}/quality-acceptance/${kind === cg ? 'gage' : 'grr'}-records`
    const page = (project: typeof rootProject, kind = cg, offset = 0) => `${reports(project, kind)}?offset=${offset}`
    const summary = (project: typeof rootProject, title: string, id = 'report-id') =>
      ({ projectId: project.id, id, title, author: '张工', ownerId: 'owner-id', saved: '2026-12-14T09:00:00Z' })
    const urls = () => api.requestJson.mock.calls.map(([url]) => url)
    function cell(wrapper: ReturnType<typeof mountSummary>, project: typeof rootProject, column: string) {
      const table = wrapper.get('.validation-plan-summary__table')
      const index = table.findAll('thead th').findIndex(th => th.text() === column)
      expect(index).toBeGreaterThan(-1)
      const row = table.findAll('tbody tr').find(tr => tr.get('td').text() === project.code)!
      return row.findAll('td')[index]!
    }
    beforeEach(() => {
      // 默认测试环境的观察器不报告交叉，模拟验收列表中的可见行。
      vi.stubGlobal('IntersectionObserver', class {
        constructor(private callback: IntersectionObserverCallback) {}
        observe(target: Element) {
          queueMicrotask(() => this.callback([{ target, isIntersecting: true, intersectionRatio: 1 } as IntersectionObserverEntry], this as unknown as IntersectionObserver))
        }
        unobserve() {}
        disconnect() {}
      })
    })
    it('验证计划列表不展示或读取任何项目报告', async () => {
      const wrapper = mountSummary({ canGrr: true })
      try {
        await flushPromises()
        expect(wrapper.get('thead').text()).not.toContain(cg)
        expect(wrapper.get('thead').text()).not.toContain(grr)
        expect(api.requestJson).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })
    it('汇总授权返回前不读取报告，跳过不可读项目和被拒绝的子项目，未授权 GRR 时不显示该列', async () => {
      const noRead = { ...childProject, id: 'unreadable', code: 'P700005-4', canReadContent: false }
      const denied = { ...childProject, id: 'denied', code: 'P700005-5' }
      let finish!: (value: unknown) => void
      api.readProjectValidationPlanSummaries.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
      api.requestJson.mockImplementation(async url => ({ items: url === page(childProject) ? [summary(childProject, '子项目量具')] : [], more: false }))
      const wrapper = mountSummary({ qualityAcceptance: true, canGrr: false, projects: [rootProject, childProject, noRead, denied] })
      try {
        await flushPromises()
        expect(api.requestJson).not.toHaveBeenCalled()
        finish({ plans: [], deniedProjectIds: [denied.id] })
        await flushPromises()
        expect(urls().sort()).toEqual([page(rootProject), page(childProject)].sort())
        expect(wrapper.get('thead').text()).not.toContain(grr)
        expect(cell(wrapper, rootProject, cg).text()).toBe('—')
        expect(cell(wrapper, childProject, cg).text()).toBe('子项目量具')
        expect(cell(wrapper, denied, cg).find('button').exists()).toBe(false)
        expect(cell(wrapper, noRead, cg).find('button').exists()).toBe(false)
        expect(wrapper.find('.gs-project-records').exists()).toBe(false)
      } finally { wrapper.unmount() }
    })
    it.each([[cg, childProject], [grr, rootProject]] as const)('%s 单击最新名称按本行项目与保存人打开报告，保持验收列表', async (kind, project) => {
      const row = summary(project, project.code + ' 报告')
      const detail = `${reports(project, kind)}/${row.ownerId}/${row.id}`
      const study = newGrrStudy()
      study.operators = ['a', 'b', 'c']
      study.parts.forEach((part, i) => {
        part.values = [-0.01, 0, 0.01].map(bias => [-0.002, 0, 0.002].map(delta => (10 + i + bias + delta).toFixed(3)))
      })
      const data = kind === cg
        ? { ...fresh('张工'), tolerance: '1', reference: '10', values: Array.from({ length: 10 }, (_, i) => String(10 + i / 1000)) }
        : { ...study, item: row.title }
      api.requestJson.mockImplementation(async url => url === detail
        ? { summary: row, content: JSON.stringify({ ...data, projectId: project.id, id: row.id }) }
        : { items: url === page(project, kind) ? [row] : [], more: false })
      const wrapper = mountSummary({ qualityAcceptance: true, canGrr: true })
      try {
        await flushPromises()
        const target = cell(wrapper, project, kind)
        expect(target.text()).toBe(row.title)
        expect(cell(wrapper, project === rootProject ? childProject : rootProject, kind).text()).toBe('—')
        await target.get('button').trigger('click')
        await flushPromises()
        expect(api.requestJson).toHaveBeenLastCalledWith(detail, expect.objectContaining({ signal: expect.any(AbortSignal) }), 'token')
        expect(document.querySelector(kind === cg ? '[data-gage-report]' : '[data-grr-report]')?.textContent).toBe(row.title)
        expect(api.readProjectValidationPlan).not.toHaveBeenCalled()
        expect(wrapper.find('.validation-plan-summary__table').exists()).toBe(true)
      } finally { wrapper.unmount() }
    })
    it('更多只展示当前项目的报告，支持前后翻页及查看历史记录', async () => {
      const first = Array.from({ length: 15 }, (_, i) => summary(rootProject, `主项目报告 ${i + 1}`, String(i + 1)))
      const older = summary(rootProject, '主项目历史报告', 'older')
      api.requestJson.mockImplementation(async url => {
        if (url === page(rootProject)) return { items: first, more: true }
        if (url === page(rootProject, cg, 15)) return { items: [older], more: false }
        if (url === page(childProject)) return { items: [summary(childProject, '子项目报告')], more: false }
        return { summary: older, content: '{}' }
      })
      const wrapper = mountSummary({ qualityAcceptance: true })
      const dialogAction = async (name: string) => {
        const button = [...document.querySelectorAll<HTMLButtonElement>('.el-dialog button')].find(b => b.textContent?.trim() === name)
        expect(button?.disabled).toBe(false)
        button!.click()
        await flushPromises()
      }
      try {
        await flushPromises()
        const target = cell(wrapper, rootProject, cg)
        expect(target.text()).toContain('主项目报告 1')
        expect(target.text()).not.toContain('主项目报告 2')
        await target.findAll('button').find(button => button.text() === '更多')!.trigger('click')
        await flushPromises()
        expect(document.body.textContent).toContain('主项目报告 15')
        expect(document.body.textContent).not.toContain('子项目报告')
        await dialogAction('下一页')
        expect(document.body.textContent).toContain(older.title)
        await dialogAction('上一页')
        expect(document.body.textContent).toContain('主项目报告 15')
        expect(urls().filter(url => url === page(rootProject))).toHaveLength(1)
        await dialogAction('下一页')
        await dialogAction('查看报告')
        expect(urls().at(-1)).toBe(`${reports(rootProject)}/${older.ownerId}/${older.id}`)
        expect(api.readProjectValidationPlan).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })
    it('保存事件仅更新对应项目和报告列，工具栏刷新重新获取全部可见报告', async () => {
      const wrapper = mountSummary({ qualityAcceptance: true, canGrr: true })
      try {
        await flushPromises()
        const all = [page(rootProject), page(childProject), page(rootProject, grr), page(childProject, grr)].sort()
        expect(urls().sort()).toEqual(all)
        api.requestJson.mockClear()
        window.dispatchEvent(new CustomEvent(gageProjectSavedEvent, { detail: 'other-project' }))
        await flushPromises()
        expect(api.requestJson).not.toHaveBeenCalled()
        for (const [event, project, kind] of [[gageProjectSavedEvent, childProject, cg], [grrProjectSavedEvent, rootProject, grr]] as const) {
          api.requestJson.mockResolvedValueOnce({ items: [summary(project, '已更新 ' + kind)], more: false })
          window.dispatchEvent(new CustomEvent(event, { detail: project.id }))
          await flushPromises()
          expect(urls()).toEqual([page(project, kind)])
          expect(cell(wrapper, project, kind).text()).toBe('已更新 ' + kind)
          api.requestJson.mockClear()
        }
        await wrapper.findAll('.validation-plan__toolbar button').find(button => button.text() === '刷新')!.trigger('click')
        await flushPromises()
        expect(urls().sort()).toEqual(all)
        expect(cell(wrapper, childProject, cg).text()).toBe('—')
        expect(cell(wrapper, rootProject, grr).text()).toBe('—')
      } finally { wrapper.unmount() }
    })
  })
  it.each([false, true])('列表提交审批保持列表视图，并使用最新版本与正确接口范围（质量验收=%s）', async qualityAcceptance => {
    api.readProjectValidationPlan.mockResolvedValue(childPlan)
    api.submitProjectValidationPlan.mockResolvedValue({ ...childPlan, state:'PendingApproval' })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mountSummary({ qualityAcceptance })
    try {
      await flushPromises()
      api.readProjectValidationPlan.mockResolvedValue({ ...childPlan, rowVersion:99 })
      await wrapper.get(`[aria-label="提交计划审批 ${childProject.code}"]`).trigger('click'); await flushPromises()
      expect(api.submitProjectValidationPlan).toHaveBeenCalledWith(childProject.id, 99, 'token', ...(qualityAcceptance ? ['/quality'] : []))
      expect(wrapper.find('.validation-plan__meta').exists()).toBe(false)
      expect(wrapper.find('.validation-plan-summary__table').exists()).toBe(true)
      expect(wrapper.get(`[aria-label="查看计划 ${childProject.code}"]`).element.closest('tr')?.textContent).toContain('审批中')
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })
  it.each(['Approved', 'Rejected'] as const)('列表可以处理当前审批节点：%s', async decision => {
    const pending = { ...childPlan, state:'PendingApproval', approvalTasks:[{ id:'task-1', assignee:'engineer', stepOrder:1, decision:null }] }
    api.readProjectValidationPlan.mockResolvedValue(pending)
    api.decideValidationPlanApproval.mockResolvedValue({ ...childPlan, state:decision === 'Approved' ? 'Effective' : 'Rejected' })
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockImplementation(async () => ({ value:'核对意见', action:'confirm' }) as never)
    const wrapper = mountSummary({ canDecideApproval:true })
    try {
      await flushPromises()
      await wrapper.get(`[aria-label="${decision === 'Approved' ? '批准' : '退回'}计划 ${childProject.code}"]`).trigger('click'); await flushPromises()
      expect(api.decideValidationPlanApproval).toHaveBeenCalledWith('task-1', decision, '核对意见', 'token')
      expect(wrapper.find('.validation-plan__meta').exists()).toBe(false)
    } finally { wrapper.unmount(); prompt.mockRestore() }
  })
  it('列表不向只读人员或非当前审批人显示操作，过期状态更新后禁止继续提交', async () => {
    api.readProjectValidationPlan.mockResolvedValue(childPlan)
    const wrapper = mountSummary({ canEdit:false, canDecideApproval:true })
    try {
      await flushPromises()
      expect(wrapper.find('[aria-label^="提交计划审批"]').exists()).toBe(false)
      await wrapper.setProps({ canEdit:true }); await flushPromises()
      api.readProjectValidationPlan.mockResolvedValue({ ...childPlan, state:'PendingApproval', approvalTasks:[{ id:'task-1', assignee:'other', stepOrder:1, decision:null }] })
      await wrapper.get(`[aria-label="提交计划审批 ${childProject.code}"]`).trigger('click'); await flushPromises()
      expect(api.submitProjectValidationPlan).not.toHaveBeenCalled()
      expect(wrapper.find('[aria-label^="批准计划"]').exists()).toBe(false)
    } finally { wrapper.unmount() }
  })
  it('提交失败后保留原状态并解除操作锁', async () => {
    api.readProjectValidationPlan.mockResolvedValue(childPlan)
    api.submitProjectValidationPlan.mockRejectedValueOnce(new Error('当前计划缺少必填内容，请补充后重试。'))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(async () => 'confirm' as never)
    const wrapper = mountSummary()
    try {
      await flushPromises()
      await wrapper.get(`[aria-label="提交计划审批 ${childProject.code}"]`).trigger('click'); await flushPromises()
      expect(wrapper.get(`[aria-label="提交计划审批 ${childProject.code}"]`).attributes('disabled')).toBeUndefined()
      expect(wrapper.get(`[aria-label="查看计划 ${childProject.code}"]`).element.closest('tr')?.textContent).toContain('草稿')
    } finally { wrapper.unmount(); confirm.mockRestore() }
  })
  it('质量验收使用独立接口并显示独立标题', async () => {
    const wrapper = mount(ValidationPlanManager, {
      props: { qualityAcceptance: true, projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    expect(wrapper.get('h2').text()).toBe('质量验收')
    expect(api.readProjectValidationPlanSummaries).toHaveBeenCalledWith([rootProject.id, childProject.id], 'token', '/quality', expect.any(AbortSignal))
    expect(api.readProjectValidationPlan).not.toHaveBeenCalled()
    await wrapper.findAll('tbody tr').find(row => row.text().includes(childProject.code))!.trigger('click')
    await flushPromises()
    expect(api.readProjectValidationPlan).toHaveBeenCalledWith(childProject.id, 'token', '/quality')
    expect(api.readValidationCheckCatalog).not.toHaveBeenCalled()
    await wrapper.findAll('button').find(button => button.text() === '选取内容')!.trigger('click')
    await flushPromises()
    expect(api.readValidationCheckCatalog).toHaveBeenCalledWith('token', false, '/quality')
    wrapper.unmount()
  })

  it('计划列表对失败提供重试，并区分已生效、未建立和无权限', async () => {
    const deniedProject = { ...childProject, id: 'denied-plan', code: 'P700005-4' }
    const emptyProject = { ...childProject, id: 'empty-plan', code: 'P700005-5' }
    api.readProjectValidationPlanSummaries.mockRejectedValueOnce(new Error('SQLSTATE[HY000] timeout'))
    const wrapper = mountSummary({ projects: [rootProject, childProject, deniedProject, emptyProject] })
    try {
      await flushPromises()
      expect(wrapper.get('[aria-label="重试读取计划 P700005-3"]').attributes('title')).not.toContain('SQLSTATE')
      api.readProjectValidationPlanSummaries.mockResolvedValueOnce({
        plans: [{ ...childPlan, state: 'Effective', itemCount: 36 }],
        deniedProjectIds: [deniedProject.id],
      })
      await wrapper.get('[aria-label="重试读取计划 P700005-3"]').trigger('click')
      await flushPromises()
      expect(api.readProjectValidationPlanSummaries).toHaveBeenLastCalledWith([childProject.id], 'token', '', expect.any(AbortSignal))
      expect(wrapper.get('[aria-label="查看计划 P700005-3"]').element.closest('tr')?.textContent).toContain('已生效')
      expect(wrapper.get('[aria-label="查看计划 P700005-3"]').element.closest('tr')?.textContent).toContain('36')
      api.readProjectValidationPlanSummaries.mockResolvedValueOnce({ plans: [], deniedProjectIds: [deniedProject.id] })
      await wrapper.get('[aria-label="重试读取计划 P700005-4"]').trigger('click')
      await flushPromises()
      expect(wrapper.get('[aria-label="查看计划 P700005-4"]').attributes('disabled')).toBeDefined()
      expect(wrapper.get('[aria-label="查看计划 P700005-4"]').element.closest('tr')?.textContent).toContain('无访问权限')
      api.readProjectValidationPlanSummaries.mockResolvedValueOnce({ plans: [], deniedProjectIds: [] })
      await wrapper.get('[aria-label="重试读取计划 P700005-5"]').trigger('click')
      await flushPromises()
      expect(wrapper.get('[aria-label="查看计划 P700005-5"]').element.closest('tr')?.textContent).toContain('未建立')
      expect(api.readProjectValidationPlan).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('切换登录范围后丢弃上一次列表响应', async () => {
    let finishOldBatch!: (result: unknown) => void
    api.readProjectValidationPlanSummaries.mockImplementationOnce(() => new Promise(resolve => { finishOldBatch = resolve }))
      .mockResolvedValueOnce({ plans: [], deniedProjectIds: [childProject.id] })
    const wrapper = mountSummary()
    try {
      const oldSignal = api.readProjectValidationPlanSummaries.mock.calls[0]![3] as AbortSignal
      await wrapper.setProps({ token:'new-token' })
      await flushPromises()
      expect(oldSignal.aborted).toBe(true)
      finishOldBatch({ plans: [{ ...childPlan, itemCount: 26 }], deniedProjectIds: [] })
      await flushPromises()
      expect(wrapper.get('[aria-label="查看计划 P700005-3"]').attributes('disabled')).toBeDefined()
      expect(wrapper.get('[aria-label="查看计划 P700005-3"]').element.closest('tr')?.textContent).toContain('无访问权限')
    } finally { wrapper.unmount() }
  })

  it('同一账号续期保留未保存明细并忽略旧令牌的执行记录', async () => {
    let finishOldExecution!: (result: unknown) => void
    const record = (sourceFileName: string) => [{ id: sourceFileName, sourceFileName, confirmedBy: 'engineer', confirmedAt: '2026-12-03', items: [] }]
    api.readProjectValidationPlan.mockResolvedValue(childPlan)
    api.readValidationPlanExecutionRecords.mockImplementation((_, token) => token === 'token'
      ? new Promise(resolve => { finishOldExecution = resolve })
      : Promise.resolve(record('当前执行记录.xlsx')))
    const wrapper = mountSummary()
    try {
      await flushPromises()
      await wrapper.get('[aria-label="查看计划 P700005-3"]').trigger('click')
      await flushPromises()
      await wrapper.get('[aria-label="添加自定义项"]').trigger('click')
      expect(wrapper.text()).toContain('有未保存修改')
      const summaryCalls = api.readProjectValidationPlanSummaries.mock.calls.length
      await wrapper.setProps({ token: 'renewed-token' })
      await flushPromises()
      expect(wrapper.text()).toContain('有未保存修改')
      expect(wrapper.text()).toContain('共 1 项')
      expect(wrapper.text()).toContain('当前执行记录.xlsx')
      finishOldExecution(record('旧令牌执行记录.xlsx'))
      await flushPromises()
      expect(wrapper.text()).toContain('当前执行记录.xlsx')
      expect(wrapper.text()).not.toContain('旧令牌执行记录.xlsx')
      expect(api.readProjectValidationPlanSummaries).toHaveBeenCalledTimes(summaryCalls)
      expect(api.readValidationPlanExecutionRecords.mock.calls).toEqual([[childPlan.id, 'token'], [childPlan.id, 'renewed-token']])
    } finally { wrapper.unmount() }
  })

  beforeEach(() => {
    vi.clearAllMocks()
    api.requestJson.mockReset().mockResolvedValue({ items: [], more: false })
    api.readValidationCheckCatalog.mockResolvedValue({ categories: [category], items: [item] })
    api.readProjectValidationPlan.mockResolvedValue(null)
    api.readProjectValidationPlanSummaries.mockImplementation(async (projectIds: string[], ...args: unknown[]) => {
      const plans = await Promise.all(projectIds.map(async projectId => {
        const plan = await api.readProjectValidationPlan.getMockImplementation()?.(projectId, ...args)
        return plan ? { ...plan, projectId, itemCount: plan.items.length } : null
      }))
      return { plans: plans.filter(Boolean), deniedProjectIds: [] }
    })
    api.readValidationPlanExecutionRecords.mockResolvedValue([])
    api.saveProjectValidationPlan.mockImplementation(async (projectId: string, input: any) => ({
      id: 'plan-1', projectId, preparedBy: input.preparedBy, validationDate: input.validationDate,
      revisionNumber: 1, state: 'Draft', approvalTasks: [], attachments: [],
      items: input.items.map((value: any, index: number) => ({ ...value, id: `row-${index}`, catalogCategoryId: category.id, categoryName: category.name, validationContent: item.content })),
      createdBy: 'engineer', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'engineer', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1,
    }))
    api.appendProjectValidationPlanItems.mockImplementation(async (projectId: string, input: any) => ({
      ...childPlan, projectId, state: 'Effective', rowVersion: 2,
      items: input.items.map((value: any, index: number) => ({ ...value, id: `appended-${index}`, catalogCategoryId: category.id, categoryName: category.name, validationContent: item.content })),
    }))
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('最近保存人显示姓名而不是账号', async () => {
    api.readProjectValidationPlan.mockResolvedValue(childPlan)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus], provide: { [userDisplayNameKey as symbol]: (username?: string | null) => username === 'engineer' ? '王勇煌' : username || '' } },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    expect(wrapper.get('.validation-plan__footer').text()).toContain('最近保存：王勇煌')
    expect(wrapper.get('.validation-plan__footer').text()).not.toContain('engineer')
    wrapper.unmount()
  })

  it('按分类选择检查项并保存项目快照字段', async () => {
    vi.stubGlobal('crypto', {})
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus], provide: { [userDisplayNameKey as symbol]: (username?: string | null) => username === 'engineer' ? '工程师' : username || '' } },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('P700005 · 主项目及子项目验证计划')
    expect(wrapper.text()).toContain('模板管理')
    expect(wrapper.text()).not.toContain('检查项库管理')
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('当前项目还没有验证检查项')
    const uploadActions = wrapper.findAll<HTMLButtonElement>('.validation-plan__upload-action')
    expect(uploadActions).toHaveLength(2)
    expect(uploadActions.every(button => button.element.disabled)).toBe(true)
    const emptySelectButton = wrapper.get('.validation-plan__empty .pdm-primary-action')
    expect(emptySelectButton.text()).toBe('选取内容')
    await emptySelectButton.trigger('click')
    await flushPromises()

    const checkbox = document.querySelector<HTMLInputElement>('.validation-selector__items input[type="checkbox"]')!
    checkbox.click()
    await flushPromises()
    const addButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('加入计划'))!
    addButton.click()
    await flushPromises()

    expect(wrapper.text()).toContain('急停按钮应在一秒内触及')
    await wrapper.findAll('button').find(button => button.text().includes('保存'))!.trigger('click')
    await flushPromises()

    expect(api.saveProjectValidationPlan).toHaveBeenCalledWith('project-1', expect.objectContaining({
      preparedBy: '工程师',
      items: [expect.objectContaining({ catalogItemId: item.id, informationSource: '内部评审', sortOrder: 1 })],
    }), 'token')
    wrapper.unmount()
  })

  it('新建计划自动带入当前项目、当前用户和当天日期且四项只读', async () => {
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '王勇煌', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    const fields = wrapper.findAll<HTMLInputElement>('.validation-plan__meta input')
    expect(fields.map(field => field.element.value)).toEqual([
      'P700005-3',
      '切料机构',
      '王勇煌',
      new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' }),
    ])
    expect(fields.every(field => field.element.readOnly)).toBe(true)
    wrapper.unmount()
  })

  it('在结果右侧显示审核人列并保存审核人', async () => {
    const planWithRow = { ...childPlan, items: [{ id: 'row-1', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, informationSource: '内部评审', validationDate: null, result: null, responsiblePerson: null, remark: null, sortOrder: 1 }] }
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? planWithRow : null)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '王勇煌', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    expect(wrapper.findAll('.validation-plan__table th').map(cell => cell.text())).toEqual([
      '序号', '分类', '验证内容', '验证标准', '信息来源', '验证日期', '责任人', '结果', '审核人', '备注', '操作',
    ])
    await wrapper.find<HTMLInputElement>('input[placeholder="填写验证标准"]').setValue('安全门关闭后方可启动')
    await wrapper.find<HTMLInputElement>('input[placeholder="审核人"]').setValue('李审核')
    await wrapper.findAll('button').find(button => button.text().includes('保存'))!.trigger('click')
    await flushPromises()
    expect(api.saveProjectValidationPlan).toHaveBeenCalledWith('project-1', expect.objectContaining({
      items: [expect.objectContaining({ validationStandard: '安全门关闭后方可启动', reviewer: '李审核' })],
    }), 'token')
    wrapper.unmount()
  })

  it('显示当前审批人、自动通过记录和分配给主设计的审批按钮', async () => {
    const pendingPlan = {
      ...childPlan,
      state: 'PendingApproval' as const,
      approvalTasks: [
        { id: 'task-1', planId: childPlan.id, stepOrder: 1, stage: 'MechanicalEngineer', stepName: '编制人自检', assignee: 'engineer', decision: 'Approved' as const, decisionBy: 'engineer', decisionComment: '提交验证计划即完成编制人自检', createdAt: '2026-09-14T00:00:00Z', decidedAt: '2026-09-14T00:00:00Z' },
        { id: 'task-2', planId: childPlan.id, stepOrder: 2, stage: 'MainDesigner', stepName: '主设计审核', assignee: 'designer', decision: null, decisionBy: null, decisionComment: null, createdAt: '2026-09-14T00:00:00Z', decidedAt: null },
      ],
    }
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? pendingPlan : null)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'designer', currentDisplayName: '钟先睿', canEdit: true, canManageCatalog: false, canDecideApproval: true },
      global: {
        plugins: [ElementPlus],
        provide: { [userDisplayNameKey]: (username?: string) => username === 'designer' ? '钟先睿' : username === 'engineer' ? '王勇煌' : '姓名待补充' },
      },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    expect(wrapper.text()).toContain('当前等待：主设计审核 · 钟先睿')
    expect(wrapper.text()).toContain('编制人自检 · 王勇煌 · 系统自动通过')
    expect(wrapper.findAll('button').some(button => button.text().includes('批准'))).toBe(true)
    expect(wrapper.findAll('button').some(button => button.text().includes('退回'))).toBe(true)
    wrapper.unmount()
  })

  it('添加自定义项后置顶并保存', async () => {
    const planWithCatalogRow = {
      ...childPlan,
      items: [{ id: 'row-catalog', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, informationSource: '内部评审', validationDate: null, result: null, responsiblePerson: null, remark: null, sortOrder: 1 }],
    }
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? planWithCatalogRow : null)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="添加自定义项"]').trigger('click')
    await flushPromises()

    expect(wrapper.findAll('.validation-plan__table tbody tr')[0]!.text()).toContain('自定义')
    const content = wrapper.find<HTMLInputElement>('input[placeholder="请输入验证内容"]')
    await content.setValue('自定义确认安全门互锁')
    await wrapper.findAll('button').find(button => button.text().includes('保存'))!.trigger('click')
    await flushPromises()

    expect(api.saveProjectValidationPlan).toHaveBeenCalledWith('project-1', expect.objectContaining({
      items: [
        expect.objectContaining({ catalogItemId: null, validationContent: '自定义确认安全门互锁', sortOrder: 1 }),
        expect.objectContaining({ catalogItemId: item.id, sortOrder: 2 }),
      ],
    }), 'token')
    wrapper.unmount()
  })

  it('支持全选和取消全选当前检查项列表', async () => {
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: 'project-1', projectCode: 'P700005-3', projectName: '切料机构', projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().includes('选取内容'))!.trigger('click')
    await flushPromises()

    const filter = document.querySelector<HTMLElement>('.validation-selector__filter')!
    const selectAllLabel = filter.querySelector<HTMLLabelElement>('.validation-selector__select-all')!
    expect(selectAllLabel.textContent?.trim()).toBe('全选')
    expect(filter.firstElementChild).toBe(selectAllLabel)
    expect(filter.querySelector('input[aria-label="搜索验证检查项"]')).not.toBeNull()
    const selectAll = document.querySelector<HTMLInputElement>('.validation-selector__select-all input')!
    selectAll.click()
    await flushPromises()
    expect(document.body.textContent).toContain('已选 1 项')

    selectAll.click()
    await flushPromises()
    expect(document.body.textContent).toContain('已选 0 项')
    wrapper.unmount()
  })

  it('跨分类保留多选并一次加入且优先打开仍有可加入项的分类', async () => {
    const secondCategory = { ...category, id: 'category-2', name: '独立工装', itemCount: 1 }
    const secondItem = { ...item, id: 'item-2', categoryId: secondCategory.id, content: '独立工装应完成装配确认' }
    const planWithExistingItem = {
      ...childPlan,
      items: [{ id: 'row-existing', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, informationSource: '内部评审', validationDate: null, result: null, responsiblePerson: null, remark: null, sortOrder: 1 }],
    }
    api.readValidationCheckCatalog.mockResolvedValue({ categories: [category, secondCategory], items: [item, secondItem] })
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? planWithExistingItem : null)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().includes('选取内容'))!.trigger('click')
    await flushPromises()

    const categoryButtons = [...document.querySelectorAll<HTMLButtonElement>('.validation-selector aside .validation-catalog__category')]
    expect(categoryButtons[0]!.querySelector('small')?.textContent?.trim()).toBe('0')
    expect(categoryButtons[0]!.textContent).not.toContain('可加')
    expect(categoryButtons[1]!.classList.contains('is-active')).toBe(true)
    document.querySelector<HTMLInputElement>('.validation-selector__items input[type="checkbox"]')!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('跨分类已选 1 项')

    categoryButtons[0]!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('该分类的 1 项已全部加入当前计划')
    expect(document.body.textContent).toContain('跨分类已选 1 项')

    categoryButtons[1]!.click()
    await flushPromises()
    const addButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('加入计划（1）'))!
    expect(addButton.disabled).toBe(false)
    addButton.click()
    await flushPromises()
    expect(wrapper.text()).toContain('独立工装应完成装配确认')
    wrapper.unmount()
  })

  it('汇总页只展示当前主项目及其子项目并可进入后返回', async () => {
    const unrelatedProject = { ...projectDefaults, id: 'project-other', code: 'P700006', name: '其他主项目' }
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject, unrelatedProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('P700005')
    expect(wrapper.text()).toContain('P700005-3')
    expect(wrapper.text()).not.toContain('P700006')
    expect(api.readProjectValidationPlanSummaries).toHaveBeenCalledExactlyOnceWith([rootProject.id, childProject.id], 'token', '', expect.any(AbortSignal))
    expect(api.readProjectValidationPlan).not.toHaveBeenCalled()

    const summaryRow = wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!
    expect(wrapper.text()).not.toContain('进入计划')
    await summaryRow.trigger('click')
    await flushPromises()
    expect(api.readProjectValidationPlan).toHaveBeenCalledExactlyOnceWith(childProject.id, 'token')
    expect(wrapper.find('button[title="返回验证计划列表"]').exists()).toBe(true)
    await wrapper.find<HTMLButtonElement>('button[title="返回验证计划列表"]').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('共 2 个项目')
    wrapper.unmount()
  })

  it('后台项目列表刷新时保持在当前验证计划明细', async () => {
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    expect(wrapper.find('button[title="返回验证计划列表"]').exists()).toBe(true)

    await wrapper.setProps({ projects: [{ ...rootProject }, { ...childProject }] })
    await flushPromises()
    expect(wrapper.find('button[title="返回验证计划列表"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('P700005-3 · 切料机构')
    wrapper.unmount()
  })

  it('汇总页分别查看验证计划文件和附件且不触发行进入', async () => {
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? childPlan : null)
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus], provide: { [userDisplayNameKey as symbol]: (username?: string | null) => username === 'engineer' ? '工程师' : username || '' } },
    })
    await flushPromises()

    expect(wrapper.find('thead').text()).toContain('验证计划')
    expect(wrapper.find('thead').text()).toContain('附件')
    const planFilesButton = wrapper.find<HTMLButtonElement>('button[aria-label="查看 P700005-3 的验证计划文件"]')
    expect(planFilesButton.text()).toBe('1')
    await planFilesButton.trigger('click')
    await flushPromises()

    expect(wrapper.find('button[title="返回验证计划列表"]').exists()).toBe(false)
    expect(document.body.textContent).toContain('P700005-3 · 验证计划文件')
    expect(document.body.textContent).toContain('验证计划.xlsx')
    expect(document.body.textContent).toContain('V2')
    expect(document.body.textContent).toContain('工程师')
    expect(document.body.textContent).toContain('2.0 KB')
    expect(document.body.textContent).toContain('A'.repeat(64))

    const closeButton = [...document.querySelectorAll<HTMLButtonElement>('.el-dialog button')].find(button => button.textContent?.trim() === '关闭')!
    closeButton.click()
    await flushPromises()
    const evidenceButton = wrapper.find<HTMLButtonElement>('button[aria-label="查看 P700005-3 的附件"]')
    expect(evidenceButton.text()).toBe('1')
    await evidenceButton.trigger('click')
    await flushPromises()
    expect(document.body.textContent).toContain('GRR数据.xlsx')
    expect(document.body.textContent).toContain('B'.repeat(64))
    wrapper.unmount()
  })

  it('审批生效后开放上传并由人工确认OCR结果到执行记录', async () => {
    const planItem = { id: 'row-1', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, informationSource: '内部评审', validationDate: null, result: null, responsiblePerson: null, remark: null, sortOrder: 1 }
    const attachment = { id: 'file-image', planId: childPlan.id, kind: 'PlanDocument' as const, originalFileName: '现场结果.png', fileVersion: 1, storageRelativePath: '验收资料/验证计划/现场结果.png', fileLength: 2048, sha256: 'C'.repeat(64), uploadedBy: 'engineer', uploadedAt: '2026-09-10T00:00:00Z' }
    const effectivePlan = { ...childPlan, state: 'Effective' as const, effectiveAt: '2026-09-10T00:20:00Z', items: [planItem], attachments: [attachment] }
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? effectivePlan : null)
    api.recognizeValidationPlanAttachment.mockResolvedValue({ planId: childPlan.id, attachmentId: attachment.id, originalFileName: attachment.originalFileName, recognizedAt: '2026-09-10T00:10:00Z', ocrText: `${item.content} 结果：合格`, candidates: [{ planItemId: planItem.id, categoryName: category.name, validationContent: item.content, matchConfidence: 0.98, matchStatus: 'Matched', recognizedResult: '合格', recognizedValidationDate: '2026-09-10', recognizedResponsiblePerson: '张三', recognizedRemark: null, sourceText: `${item.content} 结果：合格` }] })
    api.confirmValidationPlanExecution.mockResolvedValue({ id: 'execution-1', planId: childPlan.id, sourceAttachmentId: attachment.id, sourceFileName: attachment.originalFileName, ocrText: `${item.content} 结果：合格`, items: [], confirmedBy: 'engineer', confirmedAt: '2026-09-10T00:20:00Z' })
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    expect(wrapper.text()).toContain('编制日期')
    expect(wrapper.findAll<HTMLInputElement>('.validation-plan__meta input[type="date"]')[0]!.element.value).toBe('2026-09-10')
    expect(wrapper.findAll<HTMLInputElement>('.validation-plan__meta input[type="date"]')[0]!.element.readOnly).toBe(true)
    expect(wrapper.findAll<HTMLButtonElement>('button').find(button => button.text().includes('上传计划'))!.element.disabled).toBe(false)
    expect(wrapper.findAll<HTMLButtonElement>('button').find(button => button.text().includes('上传附件'))!.element.disabled).toBe(false)
    await wrapper.findAll('button').find(button => button.text().includes('识别结果'))!.trigger('click')
    await flushPromises()
    expect(document.body.textContent).toContain('OCR结果不会修改已审批的验证计划')
    expect(document.body.textContent).toContain('已匹配')
    expect(document.querySelector<HTMLInputElement>('.validation-recognition__table input[placeholder="人工确认结果"]')!.value).toBe('合格')
    const confirmButton = [...document.querySelectorAll<HTMLButtonElement>('.el-dialog button')].find(button => button.textContent?.includes('确认写入执行记录'))!
    confirmButton.click()
    await flushPromises()
    expect(api.confirmValidationPlanExecution).toHaveBeenCalledWith(childPlan.id, expect.objectContaining({
      sourceAttachmentId: attachment.id,
      items: [expect.objectContaining({ planItemId: planItem.id, result: '合格', responsiblePerson: '张三' })],
    }), 'token')
    wrapper.unmount()
  })

  it.each(['PendingApproval', 'Effective'])('%s 直接显示 BOM 自动补入的内容及全部来源', async state => {
    const materials = [{materialId:'m1',materialCode:'A01',name:'气缸'},{materialId:'m2',materialCode:'A02',name:'电磁阀'}]
    const required = {catalogItemId:item.id,categoryName:category.name,content:item.content,informationSource:'内部评审',materials}
    const approved = {id:'saved',catalogCategoryId:category.id,catalogItemId:item.id,categoryName:category.name,validationContent:item.content,informationSource:'内部评审',sortOrder:1}
    const added = {...approved,id:'new',catalogItemId:'additional',validationContent:'行程检查',sortOrder:2}
    const plan = {...childPlan,state,items:[approved,added],bomRequirements:[required,{...required,catalogItemId:'additional',content:'行程检查'}]}
    api.readProjectValidationPlan.mockImplementation(async (id:string) => id === childProject.id ? plan : null)
    const wrapper=mount(ValidationPlanManager,{props:{projectId:childProject.id,projectCode:childProject.code,projectName:childProject.name,
      projects:[rootProject,childProject],token:'test',currentUsername:'engineer',currentDisplayName:'工程师',canEdit:true,canManageCatalog:false},global:{plugins:[ElementPlus]}})
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row=>row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()
    expect(wrapper.get('.validation-plan__table details').text()).toContain('A02 · 电磁阀')
    expect(wrapper.get('.validation-plan__table').text()).toContain('行程检查')
    expect(wrapper.find('.validation-plan__pending-bom').exists()).toBe(false)
    expect(api.appendProjectValidationPlanItems).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it.each(['PendingApproval','Effective'] as const)('%s 可手动添加并直接保存', async state => {
    const addedItem = { ...item, id: 'item-2', content: '新增检查防护罩固定状态' }
    const approvedRow = { id: 'row-approved', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, informationSource: '内部评审', validationDate: null, result: null, reviewer: null, responsiblePerson: null, remark: null, sortOrder: 1 }
    const effectivePlan = { ...childPlan, state, effectiveAt: '2026-09-10T00:20:00Z', items: [approvedRow] }
    api.readValidationCheckCatalog.mockResolvedValue({ categories: [{ ...category, itemCount: 2 }], items: [item, addedItem] })
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? effectivePlan : null)
    api.saveProjectValidationPlan.mockResolvedValue({ ...effectivePlan, rowVersion: 2, items: [approvedRow, { ...approvedRow, id: 'row-added', catalogItemId: addedItem.id, validationContent: addedItem.content, sortOrder: 2 }] })
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    const selectButton = wrapper.findAll<HTMLButtonElement>('button').find(button => button.text().includes('选取内容'))!
    expect(selectButton.element.disabled).toBe(false)
    expect(wrapper.find<HTMLButtonElement>('button[title="移除"]').element.disabled).toBe(false)
    expect(wrapper.find<HTMLSelectElement>('.validation-plan__table select').element.disabled).toBe(false)
    await selectButton.trigger('click')
    await flushPromises()
    document.querySelector<HTMLInputElement>('.validation-selector__items input[type="checkbox"]')!.click()
    await flushPromises()
    ;[...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.includes('加入计划（1）'))!.click()
    await flushPromises()

    const saveButton = wrapper.findAll<HTMLButtonElement>('button').find(button => button.text() === '保存')!
    expect(saveButton.element.disabled).toBe(false)
    await saveButton.trigger('click')
    await flushPromises()

    expect(api.saveProjectValidationPlan).toHaveBeenCalledWith(childProject.id, expect.objectContaining({
      expectedRowVersion: effectivePlan.rowVersion,
      items: [expect.objectContaining({id: approvedRow.id}), expect.objectContaining({ catalogItemId: addedItem.id })],
    }), 'token')
    expect(api.submitProjectValidationPlan).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('已生效计划可直接维护验证标准和结果', async () => {
    const approvedRow = { id: 'row-approved', catalogCategoryId: category.id, catalogItemId: item.id, categoryName: category.name, validationContent: item.content, validationStandard: '初始标准', informationSource: '内部评审', validationDate: null, result: null, reviewer: null, responsiblePerson: null, remark: null, sortOrder: 1 }
    const effectivePlan = { ...childPlan, state: 'Effective' as const, effectiveAt: '2026-09-10T00:20:00Z', items: [approvedRow] }
    api.readProjectValidationPlan.mockImplementation(async (projectId: string) => projectId === childProject.id ? effectivePlan : null)
    api.saveProjectValidationPlan.mockResolvedValue({ ...effectivePlan, rowVersion: 2, items: [{ ...approvedRow, validationStandard: '更新后的标准' }] })
    const wrapper = mount(ValidationPlanManager, {
      attachTo: document.body,
      props: { projectId: childProject.id, projectCode: childProject.code, projectName: childProject.name, projects: [rootProject, childProject], token: 'token', currentUsername: 'engineer', currentDisplayName: '工程师', canEdit: true, canManageCatalog: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('tbody tr').find(row => row.text().includes('P700005-3'))!.trigger('click')
    await flushPromises()

    const standard = wrapper.find<HTMLInputElement>('input[placeholder="填写验证标准"]')
    expect(standard.element.disabled).toBe(false)
    expect(wrapper.find<HTMLInputElement>('input[placeholder="填写结果"]').element.disabled).toBe(false)
    await standard.setValue('更新后的标准')
    const saveButton = wrapper.findAll<HTMLButtonElement>('button').find(button => button.text() === '保存')!
    expect(saveButton.element.disabled).toBe(false)
    await saveButton.trigger('click')
    await flushPromises()

    expect(api.saveProjectValidationPlan).toHaveBeenCalledWith(childProject.id, expect.objectContaining({
      expectedRowVersion: effectivePlan.rowVersion,
      items: [expect.objectContaining({ id: approvedRow.id, validationStandard: '更新后的标准' })],
    }), 'token')
    expect(api.appendProjectValidationPlanItems).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})
