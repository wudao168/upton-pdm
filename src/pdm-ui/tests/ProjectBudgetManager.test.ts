import { mount, flushPromises } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import ProjectBudgetManager from '../src/components/ProjectBudgetManager.vue'
import { calculateBudgetRow, budgetCategories, uppercaseMoney } from '../src/projectBudget'
import type { BudgetLine } from '../src/projectBudget'

const api = vi.hoisted(() => ({ supplementProjectSettlement: vi.fn(), getBudgetAssessments: vi.fn(), getProjectBudget: vi.fn(), saveProjectBudget: vi.fn(), saveBudgetAssessment: vi.fn(), saveAssessmentLaborRates: vi.fn(), addProjectBudgetNote: vi.fn() }))
vi.mock('../src/api', () => api)
vi.mock('@lucide/vue', () => {
  const icon = { render: () => null }
  return { ArrowLeft: icon, Plus: icon, RotateCw: icon, Save: icon, Trash2: icon }
})
const line = (category: string): BudgetLine => ({ category, budgetAmount: 1000, actualAmount: 100, remainingAmount: 0,
  plannedHours: 10, hourlyRate: 100, actualHours: 1, actualHourlyRate: 100, remainingHours: 0, note: null })
const response = (editable = true) => ({ projectId: 'p1', rows: budgetCategories.filter(category => category.key !== 'RiskReserve').map(category => calculateBudgetRow(line(category.key), null)),
  orders: [], canViewSettlement: true, canEdit: editable, canViewReserve: false, rowVersion: 1, updatedAt: null, updatedBy: null })
beforeEach(() => { vi.clearAllMocks(); api.getBudgetAssessments.mockResolvedValue({ sheets: [], amounts: { Standard: 250, MechanicalDesign: 800 } }); api.getProjectBudget.mockResolvedValue(response()); api.saveProjectBudget.mockResolvedValue(response()) })

const budgetProject = (id: string) => ({ id, effectiveProjectPermissions: ['project.budget.view'] })
describe('project budget', () => {
  it('预算已保存而评估重读失败时，保留新版本并提示单独刷新评估', async () => {
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const save = () => wrapper.findAll('button').find(button => button.text() === '保存预算')!
      const updated = { ...response(), rowVersion: 2 }
      updated.rows[0]!.input.budgetAmount = 1600
      api.saveProjectBudget.mockResolvedValueOnce(updated)
      api.getBudgetAssessments.mockRejectedValueOnce(new Error('temporary failure'))
      await wrapper.get('input[aria-label="预算金额"]').setValue('1600')
      await save().trigger('click')
      await flushPromises()
      expect(save().attributes('disabled')).toBeDefined()
      expect(wrapper.text()).toContain('预算已保存')
      expect(wrapper.text()).toContain('预算评估暂时无法读取')
      expect(wrapper.text()).not.toContain('temporary failure')
      expect(wrapper.findAll('button').find(button => button.text() === '预算评估')!.attributes('disabled')).toBeDefined()
      await wrapper.get('input[aria-label="预算金额"]').setValue('1650')
      await save().trigger('click')
      await flushPromises()
      expect(api.saveProjectBudget).toHaveBeenCalledTimes(2)
      expect(api.saveProjectBudget.mock.calls[1]?.[1].expectedRowVersion).toBe(2)
      expect(wrapper.text()).not.toContain('预算评估暂时无法读取')
      expect(wrapper.findAll('button').find(button => button.text() === '预算评估')!.attributes('disabled')).toBeUndefined()
    } finally { wrapper.unmount() }
  })

  it('保存预算期间切换项目，忽略旧项目返回值且不再读取旧项目评估', async () => {
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      let finish!: (value: ReturnType<typeof response>) => void
      api.saveProjectBudget.mockReturnValueOnce(new Promise(resolve => { finish = resolve }))
      await wrapper.get('input[aria-label="预算金额"]').setValue('1600')
      await wrapper.findAll('button').find(button => button.text() === '保存预算')!.trigger('click')
      api.getProjectBudget.mockResolvedValueOnce({ ...response(), projectId: 'p2' })
      await wrapper.setProps({ project: budgetProject('p2') })
      await flushPromises()
      expect(wrapper.get('input[aria-label="预算金额"]').attributes('disabled')).toBeUndefined()
      finish(response())
      await flushPromises()
      expect(api.getBudgetAssessments.mock.calls.map(args => args[0])).toEqual(['p1', 'p2'])
    } finally { wrapper.unmount() }
  })
  it('建项后空结算可补录，成功后金额和奖金同步刷新并锁定明细', async () => {
    api.getProjectBudget.mockResolvedValueOnce({ ...response(), canEditSettlement: true })
    const lines = [{ content: '设备', unit: '套', quantity: 2, unitPrice: 150000, note: null }]
    api.supplementProjectSettlement.mockResolvedValueOnce({ ...response(), rowVersion: 2, canEditSettlement: false,
      settlementLines: lines, settlementAmount: 300000, bonusAmount: 1500 })
    const wrapper = mount(ProjectBudgetManager, { props: { token: 'token', project: budgetProject('p1') },
      global: { plugins: [ElementPlus], stubs: { ElDialog: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /><slot name="footer" /></div>' } } } })
    try {
      await flushPromises()
      await wrapper.get('[aria-label="结算金额明细"]').trigger('click')
      wrapper.getComponent({ name: 'ProjectApplicationSettlement' }).vm.$emit('update:modelValue', lines)
      await flushPromises()
      await wrapper.findAll('button').find(b => b.text() === '确认补录')!.trigger('click')
      await flushPromises()
      expect(api.supplementProjectSettlement).toHaveBeenCalledWith('p1', { lines, expectedRowVersion: 1 }, 'token')
      expect(wrapper.text()).toContain('300,000.00')
      expect(wrapper.text()).toContain('1,500.00')
      await wrapper.get('[aria-label="结算金额明细"]').trigger('click')
      expect(wrapper.text()).not.toContain('确认补录')
    } finally { wrapper.unmount() }
  })

  it('仅有费用申请授权时直接进入申请列表，不预取预算与评估，并响应权限撤销', async () => {
    const project = { id: 'p1', effectiveProjectPermissions: ['project.tab.budget.view', 'project.expense.view', 'project.expense.approve'] }
    const wrapper = mount(ProjectBudgetManager, { props: { project, token: 'token' },
      global: { plugins: [ElementPlus], stubs: { ExpenseRequests: true } } })
    try {
      await flushPromises()
      expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('费用申请')
      expect(wrapper.find('expense-requests-stub').exists()).toBe(true)
      expect(wrapper.text()).not.toContain('预算汇总')
      expect(wrapper.text()).not.toContain('预算评估')
      expect(api.getProjectBudget).not.toHaveBeenCalled()
      expect(api.getBudgetAssessments).not.toHaveBeenCalled()
      await wrapper.setProps({ project: budgetProject('p1') })
      await flushPromises()
      expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('预算汇总')
      expect(wrapper.find('expense-requests-stub').exists()).toBe(false)
      await wrapper.setProps({ project })
      await flushPromises()
      expect(wrapper.find('.pdm-budget__summary').exists()).toBe(false)
      expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('费用申请')
      expect(api.getProjectBudget).toHaveBeenCalledTimes(1)
      expect(api.getBudgetAssessments).toHaveBeenCalledTimes(1)
    } finally { wrapper.unmount() }
  })

  it('shows authorized original application amounts read-only and removes them after a revoked refresh', async () => {
    const original = { Standard: 1250.25, Nonstandard: 0, MechanicalDesign: 650.75 } as Record<string, number>
    const base = response()
    const approved = { ...base, canViewOriginalBudget: true,
      rows: base.rows.map(row => ({ ...row, originalBudgetAmount: original[row.input.category] ?? null })) }
    api.getProjectBudget.mockResolvedValue(approved)
    api.saveProjectBudget.mockResolvedValue(approved)
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const [material, labor] = wrapper.findAll('.pdm-budget__costs table')
      expect(material!.findAll('thead th').slice(0, 3).map(cell => cell.text())).toEqual(['费用分类', '立项申请金额', '预算金额'])
      expect(labor!.findAll('thead th').slice(0, 3).map(cell => cell.text())).toEqual(['费用分类', '立项申请金额', '预算工时费用'])
      expect(material!.findAll('tbody .pdm-budget__original-amount').slice(0, 3).map(cell => cell.text())).toEqual(['¥ 1,250.25', '¥ 0.00', '—'])
      expect(labor!.get('tbody .pdm-budget__original-amount').text()).toBe('¥ 650.75')
      expect(material!.get('tfoot .pdm-budget__original-amount').text()).toBe('¥ 1,250.25')
      expect(labor!.get('tfoot .pdm-budget__original-amount').text()).toBe('¥ 650.75')
      expect(wrapper.find('.pdm-budget__original-amount input').exists()).toBe(false)
      await wrapper.get('input[aria-label="预算金额"]').setValue('1500')
      await wrapper.findAll('button').find(button => button.text() === '保存预算')!.trigger('click')
      await flushPromises()
      const save = api.saveProjectBudget.mock.calls[0]?.[1]
      expect(save?.lines[0]?.budgetAmount).toBe(1500)
      expect(save?.lines.some((line: BudgetLine) => 'originalBudgetAmount' in line)).toBe(false)
      expect(material!.get('tbody .pdm-budget__original-amount').text()).toBe('¥ 1,250.25')
      api.getProjectBudget.mockResolvedValue({ ...approved, projectId: 'p2', originalBudgetSourceProjectCode: 'P700016' })
      await wrapper.setProps({ project: budgetProject('p2') })
      await flushPromises()
      const inheritedHeader = wrapper.get('th.pdm-budget__original-amount')
      expect(inheritedHeader.text()).toBe('主项目立项金额')
      expect(inheritedHeader.attributes('title')).toContain('P700016 的立项申请金额，未分摊至子项目')
      api.getProjectBudget.mockResolvedValue({ ...approved, projectId: 'p2', canViewOriginalBudget: false })
      await wrapper.findAll('button').find(button => button.text() === '刷新')!.trigger('click')
      await flushPromises()
      expect(wrapper.find('.pdm-budget__original-amount').exists()).toBe(false)
      expect(wrapper.text()).not.toContain('1,250.25')
    } finally { wrapper.unmount() }
  })

  it('保存评估保留当前编辑页，更新版本号且继续编辑不会丢失其他项目评估', async () => {
    const group = { id: 'g1', name: '控制部分', category: 'Standard', laborCategory: null, departmentId: 'old-department', items: [{ id: 'i1', name: '模块', model: null, brand: null, note: null, quantity: 1, unitPrice: 100 }] }
    const root = { projectId: 'p1', projectCode: 'P1', projectName: '主项目', designLead: 'engineer', canEdit: true, rowVersion: 1, total: 100, updatedBy: null, updatedAt: null, groups: [group] }
    const child = { ...root, projectId: 'p2', projectCode: 'P1-1', projectName: '子项目', groups: [{ ...group, id: 'g2' }] }
    const others = [10, 11, 12, 13, 14, 2, 3, 4, 5, 6, 7, 8, 9].map(number => ({
      ...child, projectId: `child-${number}`, projectCode: `P1-${number}`, groups: [],
    }))
    const expectedOrder = ['P1', ...Array.from({ length: 14 }, (_, index) => `P1-${index + 1}`)]
    api.getBudgetAssessments.mockResolvedValue({ sheets: [...others, child, root], amounts: { Standard: 200 }, departments: [{ id: 'old-department', name: '原部门' }] })
    api.saveBudgetAssessment.mockImplementation(async (id, input) => ({ sheets: [{ ...root, projectId: id, groups: JSON.parse(JSON.stringify(input.groups)), rowVersion: input.expectedRowVersion + 1 }], amounts: { Standard: 100 } }))
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '预算评估')!.trigger('click')
      const codes = () => wrapper.findAll('.pdm-budget-assessment__list tbody tr td:first-child').map(cell => cell.text())
      expect(codes()).toEqual(expectedOrder)
      await wrapper.findAll('button').find(button => button.text() === '编辑评估')!.trigger('click')
      expect(wrapper.find('[aria-label="评估归属部门"]').exists()).toBe(false)
      await wrapper.get('input[aria-label="分组名称"]').setValue('已修改的控制部分')
      await wrapper.findAll('button').find(button => button.text() === '保存评估')!.trigger('click'); await flushPromises()
      expect((wrapper.get('input[aria-label="分组名称"]').element as HTMLInputElement).value).toBe('已修改的控制部分')
      expect(wrapper.findAll('button').find(button => button.text() === '保存评估')!.attributes('disabled')).toBeDefined()
      expect(api.saveBudgetAssessment).toHaveBeenLastCalledWith('p1', expect.objectContaining({ expectedRowVersion: 1, groups: [expect.objectContaining({ departmentId: 'old-department' })] }), 'token')
      await wrapper.get('input[aria-label="分组名称"]').setValue('继续修改')
      await wrapper.findAll('button').find(button => button.text() === '保存评估')!.trigger('click'); await flushPromises()
      expect(api.saveBudgetAssessment).toHaveBeenLastCalledWith('p1', expect.objectContaining({ expectedRowVersion: 2 }), 'token')
      expect(wrapper.find('input[aria-label="分组名称"]').exists()).toBe(true)
      expect(api.getBudgetAssessments).toHaveBeenCalledTimes(1)
      await wrapper.findAll('button').find(button => button.text() === '返回列表')!.trigger('click'); await flushPromises()
      expect(wrapper.text()).toContain('子项目')
      expect(codes()).toEqual(expectedOrder)
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '预算汇总')!.trigger('click')
      await wrapper.get('input[aria-label="预算金额"]').setValue('1500')
      await wrapper.findAll('button').find(button => button.text() === '保存预算')!.trigger('click'); await flushPromises()
      expect(api.saveProjectBudget).toHaveBeenLastCalledWith('p1', expect.objectContaining({ expectedRowVersion: 3 }), 'token')
    } finally { wrapper.unmount() }
  })

  it('lets a purchaser independently save and clear a tax-exclusive price and updates the summary', async () => {
    const item = { id: 'i1', name: '模块', model: null, brand: null, note: null, quantity: 10, unitPrice: 100 }
    const group = { id: 'g1', name: '控制部分', category: 'Standard', laborCategory: null, items: [item] }
    const root = { projectId: 'p1', projectCode: 'P1', projectName: '主项目', designLead: null,
      canEdit: false, canCorrectPurchasePrices: true, rowVersion: 1, total: 1000, updatedBy: null, updatedAt: null, groups: [group] }
    api.getBudgetAssessments.mockResolvedValue({ sheets: [root], amounts: { Standard: 1000 } })
    api.saveBudgetAssessment.mockImplementation(async (_id, input) => {
      const unitPrice = input.purchaseCorrections[0].unitPrice
      return { sheets: [{ ...root, rowVersion: input.expectedRowVersion + 1, groups: [{ ...group, items: [{ ...item,
        purchaseCorrection: { unitPrice, previousUnitPrice: null, updatedBy: 'purchaser', updatedAt: '2026-12-24T08:00:00Z' } }] }] }],
      amounts: { Standard: (unitPrice ?? 100) * 10 } }
    })
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
    const tab = (label: string) => wrapper.findAll('[role="tab"]').find(item => item.text() === label)!
    try {
      await flushPromises()
      await tab('预算评估').trigger('click')
      await button('编辑评估').trigger('click')
      expect(wrapper.text()).not.toContain('请填写未税单价（不含增值税）')
      expect(wrapper.findAll('.pdm-assessment-group thead th').map(heading => heading.text()))
        .toEqual(expect.arrayContaining(['单价（未税）', '采购纠偏单价（未税）', '总价（未税）']))
      expect(wrapper.get('input[aria-label="评估单价"]').attributes('disabled')).toBeDefined()
      const correction = () => wrapper.get('input[aria-label="采购纠偏未税单价"]')
      await correction().setValue('85'); await correction().trigger('change')
      expect(wrapper.get('[aria-label="评估合计（未税）"]').text()).toContain('850.00')
      await button('保存评估').trigger('click'); await flushPromises()
      expect(api.saveBudgetAssessment).toHaveBeenLastCalledWith('p1', { expectedRowVersion: 1, groups: undefined, purchaseCorrections: [{ groupId: 'g1', itemId: 'i1', unitPrice: 85 }] }, 'token')
      await tab('预算汇总').trigger('click')
      expect(wrapper.get('.pdm-budget-correction-label').element.parentElement?.textContent).toContain('850.00')
      await tab('预算评估').trigger('click'); await button('编辑评估').trigger('click')
      await correction().setValue(''); await correction().trigger('change')
      expect(wrapper.get('[aria-label="评估合计（未税）"]').text()).toContain('1,000.00')
      await button('保存评估').trigger('click'); await flushPromises()
      expect(api.saveBudgetAssessment).toHaveBeenLastCalledWith('p1', { expectedRowVersion: 2, groups: undefined, purchaseCorrections: [{ groupId: 'g1', itemId: 'i1', unitPrice: null }] }, 'token')
      await tab('预算汇总').trigger('click')
      expect(wrapper.find('.pdm-budget-correction-label').exists()).toBe(false)
    } finally { wrapper.unmount() }
  })

  it('keeps summary edits when the same project refreshes and the login token renews', async () => {
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.get('input[aria-label="预算金额"]').setValue('1500')
      await wrapper.setProps({ project: budgetProject('p1') })
      await flushPromises()
      await wrapper.setProps({ token: 'renewed-token' })
      await flushPromises()
      expect(api.getProjectBudget).toHaveBeenCalledTimes(1)
      expect(api.getBudgetAssessments).toHaveBeenCalledTimes(1)
      expect(Number((wrapper.get('input[aria-label="预算金额"]').element as HTMLInputElement).value)).toBe(1500)
      await wrapper.findAll('button').find(button => button.text() === '保存预算')!.trigger('click')
      await flushPromises()
      expect(api.saveProjectBudget).toHaveBeenCalledWith('p1', expect.objectContaining({ lines: expect.arrayContaining([expect.objectContaining({ budgetAmount: 1500 })]) }), 'renewed-token')
    } finally { wrapper.unmount() }
  })

  it('keeps the assessment tab, selected sheet and edits during background project updates', async () => {
    api.getBudgetAssessments.mockResolvedValue({ sheets: [{ projectId: 'p1', projectCode: 'P700016-2', projectName: '评估测试', designLead: 'engineer', canEdit: true, rowVersion: 1, total: 100,
      updatedBy: 'engineer', updatedAt: null, groups: [{ id: 'g1', name: '原分组', category: 'Standard', laborCategory: null, items: [] }] }], amounts: {} })
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '预算评估')!.trigger('click')
      await wrapper.findAll('button').find(button => button.text() === '编辑评估')!.trigger('click')
      await wrapper.get('input[aria-label="分组名称"]').setValue('尚未保存的评估分组')
      await wrapper.setProps({ project: budgetProject('p1') })
      await flushPromises()
      await wrapper.setProps({ token: 'renewed-token' })
      await flushPromises()
      expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('预算评估')
      expect((wrapper.get('input[aria-label="分组名称"]').element as HTMLInputElement).value).toBe('尚未保存的评估分组')
      expect(api.getProjectBudget).toHaveBeenCalledTimes(1)
      expect(api.getBudgetAssessments).toHaveBeenCalledTimes(1)
      expect(wrapper.findAll('button').find(button => button.text() === '保存评估')!.attributes('disabled')).toBeUndefined()
      api.getProjectBudget.mockResolvedValue({ ...response(), projectId: 'p2' })
      await wrapper.setProps({ project: budgetProject('p2') })
      await flushPromises()
      expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('预算汇总')
      expect(api.getProjectBudget).toHaveBeenLastCalledWith('p2', 'renewed-token')
    } finally { wrapper.unmount() }
  })

  it('lets a viewer add notes, shows newest content, and opens the full history', async () => {
    const oldNote = { id: 'n1', category: 'Standard', content: '原备注', createdBy: 'planner', createdAt: '2026-10-01T12:00:00Z' }
    const newNote = { id: 'n2', category: 'Standard', content: '新备注', createdBy: 'viewer', createdAt: '2026-10-02T01:00:00Z' }
    api.getProjectBudget.mockResolvedValue({ ...response(false), canAddNote: true, notes: [oldNote] })
    api.addProjectBudgetNote.mockResolvedValue({ ...response(false), canAddNote: true, notes: [oldNote, newNote], rowVersion: 2 })
    const wrapper = mount(ProjectBudgetManager, { attachTo: document.body, props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.find('button[aria-label="标准件备注"]').text()).toBe('原备注')
    await wrapper.find('button[aria-label="标准件备注"]').trigger('click')
    await flushPromises()
    const dialog = document.body.querySelector('[role="dialog"]')!
    expect(dialog.textContent).toContain('原备注')
    const input = dialog.querySelector('textarea')!
    input.value = '新备注'; input.dispatchEvent(new Event('input', { bubbles: true }))
    await flushPromises()
    const add = Array.from(dialog.querySelectorAll('button')).find(button => button.textContent?.trim() === '添加备注')!
    add.click(); await flushPromises()
    expect(api.addProjectBudgetNote).toHaveBeenCalledWith('p1', { category: 'Standard', content: '新备注', expectedRowVersion: 1 }, 'token')
    expect(wrapper.find('button[aria-label="标准件备注"]').text()).toBe('新备注')
    expect(dialog.textContent).toContain('姓名待补充')
    expect(dialog.textContent).not.toContain('viewer')
    expect(dialog.textContent).toContain('原备注')
    expect(dialog.querySelector('article')?.textContent).toContain('新备注')
    expect(wrapper.text()).not.toContain('保存预算')
    wrapper.unmount()
  })

  it('shows existing notes without offering new notes or labor-rate edits to a read-only account', async () => {
    const oldNote = { id: 'n1', category: 'Standard', content: '原备注', createdBy: 'planner', createdAt: null }
    api.getProjectBudget.mockResolvedValue({ ...response(false), canAddNote: false, notes: [oldNote] })
    api.getBudgetAssessments.mockResolvedValue({ sheets: [{ projectId: 'p1', projectCode: 'P1', projectName: '名称', canEdit: false,
      canAddNote: false, rowVersion: 1, groups: [], notes: [{ ...oldNote, category: 'Assessment', content: '评估历史备注' }] }], amounts: {}, canEditLaborRates: false })
    const wrapper = mount(ProjectBudgetManager, { attachTo: document.body, props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      expect(wrapper.find('button[aria-label="非标件备注"]').exists()).toBe(false)
      await wrapper.get('button[aria-label="标准件备注"]').trigger('click')
      await flushPromises()
      const findDialog = (note: string) => Array.from(document.body.querySelectorAll('[role="dialog"]')).find(dialog => dialog.textContent?.includes(note))!
      let dialog = findDialog('原备注')
      expect(dialog.textContent).toContain('原备注')
      expect(dialog.querySelector('textarea')).toBeNull()
      expect(dialog.textContent).not.toContain('添加备注')
      Array.from(dialog.querySelectorAll('button')).find(button => button.textContent?.trim() === '关闭')!.click()
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '预算评估')!.trigger('click')
      await wrapper.get('button[aria-label="P1评估备注"]').trigger('click')
      await flushPromises()
      dialog = findDialog('评估历史备注')
      expect(dialog.textContent).toContain('评估历史备注')
      expect(dialog.querySelector('textarea')).toBeNull()
      expect(dialog.textContent).not.toContain('添加备注')
      expect(wrapper.text()).not.toContain('工时单价设置')
      expect(api.addProjectBudgetNote).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('formats Chinese uppercase money across sections and cents', () => {
    expect(uppercaseMoney(900)).toBe('人民币玖佰元整')
    expect(uppercaseMoney(10001000.05)).toBe('人民币壹仟万壹仟元零伍分')
    expect(uppercaseMoney(100000001.10)).toBe('人民币壹亿零壹元壹角')
    expect(uppercaseMoney(0)).toBe('人民币零元整')
    expect(uppercaseMoney(null)).toBe('—')
    expect(uppercaseMoney(0.01)).toBe('人民币零元零壹分')
    expect(uppercaseMoney(200.80)).toBe('人民币贰佰元捌角')
    expect(uppercaseMoney(720.75)).toBe('人民币柒佰贰拾元柒角伍分')
    expect(uppercaseMoney(1_000_000_000)).toBe('人民币壹拾亿元整')
    for (const invalid of [Number.NaN, Number.POSITIVE_INFINITY, -1]) expect(uppercaseMoney(invalid)).toBe('—')
  })
  it('compares cost sources without duplicating orders and retains unknown values', () => {
    expect(calculateBudgetRow(line('Standard'), 600).estimatedAmount).toBe(600)
    expect(calculateBudgetRow({ ...line('SiteElectrical'), budgetAmount: 1600, hourlyRate: 900, remainingHours: 2 }, null).budgetAmount).toBe(1600)
    expect(calculateBudgetRow({ ...line('SiteElectrical'), hourlyRate: 900, remainingHours: 2 }, null).estimatedAmount).toBe(300)
    expect(calculateBudgetRow({ ...line('SiteElectrical'), actualAmount: 777, actualHours: 90 }, null).actualAmount).toBe(777)
    expect(calculateBudgetRow({ ...line('SiteElectrical'), actualAmount: null }, null).actualAmount).toBeNull()
    expect(calculateBudgetRow({ ...line('Standard'), actualAmount: null }, 600).estimatedAmount).toBeNull()
    expect(calculateBudgetRow(line('Standard'), null, true).alert).toBe('Incomplete')
    expect(calculateBudgetRow({ ...line('SiteElectrical'), remainingHours: 8 }, null).alert).toBe('Warning')
  })
  it('renders four summaries, excludes hidden reserve, and persists manual amounts', async () => {
    const result = response()
    const storedDepartments: Record<string, string> = { Standard: 'material-department', MechanicalDesign: 'labor-department' }
    result.rows = result.rows.map(row => ({ ...row, input: { ...row.input, departmentId: storedDepartments[row.input.category] } }))
    api.getProjectBudget.mockResolvedValue(result)
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('.pdm-budget__cards article')).toHaveLength(6)
    expect(wrapper.text()).not.toContain('风险预留')
    expect(wrapper.text()).not.toContain('现场电气工程师调试')
    expect(wrapper.findAll('thead tr')).toHaveLength(2)
    expect(wrapper.find('.pdm-budget__header').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-budget__costs')).toHaveLength(1)
    expect(wrapper.findAll('.pdm-budget__costs .pdm-budget__group')).toHaveLength(2)
    expect(wrapper.find('.pdm-budget__costs .pdm-primary-action').exists()).toBe(true)
    expect(wrapper.findAll('thead th')).toHaveLength(14)
    expect(wrapper.text()).not.toContain('归属部门')
    expect(wrapper.findAll('tfoot tr').map(row => row.findAll('th, td').length)).toEqual([7, 7])
    expect(wrapper.findAll('tfoot tr')).toHaveLength(2)
    expect(wrapper.findAll('tfoot')[0]!.text()).toContain('¥ 5,000.00')
    expect(wrapper.findAll('tfoot')[0]!.text()).toContain('¥ 4,500.00')
    expect(wrapper.findAll('.pdm-budget__cards article')[3]!.text()).toContain('10.0%')
    expect(wrapper.findAll('.pdm-budget__cards article')[4]!.text()).toContain('50.0%')
    expect(wrapper.text()).toContain('剩余工时费用')
    expect(wrapper.find('[aria-label="计划工时"]').exists()).toBe(false)
    expect(wrapper.findAll('input[aria-label="预算金额"]')).toHaveLength(5)
    expect(wrapper.findAll('input[aria-label="预算工时费用"]')).toHaveLength(5)
    expect(wrapper.find('.pdm-budget__hint').exists()).toBe(false)
    expect(wrapper.findAll('input[aria-label="实际金额"]')).toHaveLength(5)
    expect(wrapper.findAll('input[aria-label="实际工时费用"]')).toHaveLength(5)
    const input = wrapper.find('input[aria-label="预算金额"]')
    await input.setValue('1500')
    await input.trigger('blur')
    await flushPromises()
    const save = wrapper.findAll('button').find(button => button.text().includes('保存预算'))!
    expect(save.attributes('disabled')).toBeUndefined()
    await save.trigger('click')
    await flushPromises()
    expect(api.saveProjectBudget).toHaveBeenCalledWith('p1', expect.objectContaining({ expectedRowVersion: 1, lines: expect.arrayContaining([
      expect.objectContaining({ category: 'Standard', budgetAmount: 1500, departmentId: 'material-department' }),
      expect.objectContaining({ category: 'MechanicalDesign', departmentId: 'labor-department' }),
    ]) }), 'token')
    wrapper.unmount()
  })
  it('sums entered amounts when other categories are empty', async () => {
    const result = response()
    result.rows = result.rows.map(row => calculateBudgetRow({ ...row.input, budgetAmount: row.input.category === 'Standard' ? 1000 : null, actualAmount: row.input.category === 'Standard' ? 900 : null }, null))
    api.getProjectBudget.mockResolvedValue(result)
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('tfoot')[0]!.text()).toContain('¥ 1,000.00')
    expect(wrapper.findAll('tfoot')[0]!.text()).toContain('¥ 900.00')
    expect(wrapper.findAll('tfoot')[0]!.text()).toContain('¥ 100.00')
    expect(wrapper.findAll('.pdm-budget__cards article')[3]!.text()).toContain('90.0%')
    expect(wrapper.findAll('tfoot')[1]!.text()).toContain('—')
    wrapper.unmount()
  })
  it('lets finance enter actual hours and amounts without editing budgets', async () => {
    api.getProjectBudget.mockResolvedValue({ ...response(), canEditBudget: false, canEditActual: true })
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.find('input[aria-label="预算金额"]').attributes('disabled')).toBeDefined()
    const input = wrapper.get('input[aria-label="实际工时费用"]')
    await input.setValue('777')
    await input.trigger('blur')
    await wrapper.findAll('button').find(button => button.text().includes('保存预算'))!.trigger('click')
    await flushPromises()
    expect(api.saveProjectBudget).toHaveBeenCalledWith('p1', expect.objectContaining({ lines: expect.arrayContaining([expect.objectContaining({ category: 'MechanicalDesign', actualAmount: 777, actualHours: 1 })]) }), 'token')
    wrapper.unmount()
  })
  it.each([
    ['canEditMaterialBudgetAmount', '预算金额', 'Standard', 'budgetAmount'],
    ['canEditMaterialActualAmount', '实际金额', 'Standard', 'actualAmount'],
    ['canEditLaborBudgetAmount', '预算工时费用', 'MechanicalDesign', 'budgetAmount'],
    ['canEditLaborActualAmount', '实际工时费用', 'MechanicalDesign', 'actualAmount'],
  ] as const)('honors the individual summary permission %s', async (permission, label, category, field) => {
    const permissions = {
      canEditMaterialBudgetAmount: false,
      canEditMaterialActualAmount: false,
      canEditLaborBudgetAmount: false,
      canEditLaborActualAmount: false,
    }
    const view = { ...response(), ...permissions, canEditBudget: false, canEditActual: false, [permission]: true }
    api.getProjectBudget.mockResolvedValue(view)
    api.saveProjectBudget.mockResolvedValue(view)
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const allowed = wrapper.findAll('input:not([disabled])')
    expect(allowed).toHaveLength(5)
    expect(allowed.every(input => input.attributes('aria-label') === label)).toBe(true)
    await allowed[0]!.setValue('350')
    await allowed[0]!.trigger('blur')
    await wrapper.get('.pdm-budget__actions .pdm-primary-action').trigger('click')
    await flushPromises()
    expect(api.saveProjectBudget).toHaveBeenCalledWith('p1', expect.objectContaining({
      lines: expect.arrayContaining([expect.objectContaining({ ...line(category), [field]: 350 })]),
      expectedRowVersion: 1,
    }), 'token')

    api.getProjectBudget.mockResolvedValue({ ...view, ...permissions, canEdit: false })
    await wrapper.get('.pdm-budget__actions .pdm-secondary-action').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('input:not([disabled])')).toHaveLength(0)
    expect(wrapper.find('.pdm-budget__actions .pdm-primary-action').exists()).toBe(false)
    wrapper.unmount()
  })
  it('renders a read only view for viewers and reports denied access', async () => {
    api.getProjectBudget.mockResolvedValue(response(false))
    const wrapper = mount(ProjectBudgetManager, { props: { project: budgetProject('p1'), token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.text()).not.toContain('保存预算')
    expect(wrapper.findAll('input').every(input => input.attributes('disabled') !== undefined)).toBe(true)
    api.getProjectBudget.mockRejectedValue(new Error('没有预算查看权限'))
    await wrapper.setProps({ project: budgetProject('p2') })
    await flushPromises()
    expect(wrapper.text()).toContain('没有预算查看权限')
    expect(wrapper.findAll('.pdm-budget__cards article')).toHaveLength(0)
    wrapper.unmount()
  })
})
