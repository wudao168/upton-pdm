import { mount, flushPromises } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import ApprovalFlowCanvas from '../src/components/ApprovalFlowCanvas.vue'
import ApprovalWorkflowSettings from '../src/components/ApprovalWorkflowSettings.vue'
import type { OrganizationDirectory, PdmSystemSettings, ReleaseApprovalSettings } from '../src/types'

describe('ApprovalWorkflowSettings', () => {
  it('可配置审批允许添加条件分支，电气固定流程保持锁定，未填写判断条件时不得提交', async () => {
    const onSave = vi.fn(async (value: PdmSystemSettings) => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    try {
      const canvases = wrapper.findAllComponents(ApprovalFlowCanvas)
      const codes = canvases.filter(canvas => canvas.props('allowConditions')).map(canvas => canvas.props('flow').code)
      expect(codes).toEqual(expect.arrayContaining(['standard-release', 'nonstandard-release', 'material-code-application', 'planned-outside-purchase']))
      expect(codes).not.toContain('electrical-release')
      expect(codes).not.toContain('electrical-drawing-release')
      const standard = canvases.find(canvas => canvas.props('flow').code === 'standard-release')!
      standard.vm.$emit('insert', standard.props('flow').layout!, 1, 'Condition')
      await flushPromises()
      expect(standard.findAll('.branch-path')).toHaveLength(2)
      await wrapper.get('[aria-label="标准件BOM审批"] .flow-canvas-actions .pdm-primary-action').trigger('click')
      expect(onSave).not.toHaveBeenCalled()
      expect(wrapper.text()).toContain('请为每个条件分支填写完整的判断规则')
    } finally { wrapper.unmount() }
  })

  it('发布审核时长支持旧设置，保存时只更新时长并保留其他审批规则', async () => {
    const onSave = vi.fn(async (value: PdmSystemSettings) => value)
    const settings = {} as PdmSystemSettings
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings, pending: false, onSave } })
    try {
      const pane = wrapper.get('[aria-label="发布审核时长设置"]')
      expect(pane.findAll('input').map(input => input.element.value)).toEqual(['5', '2', '5', '2', '60'])
      const drawing = pane.get('input[aria-label="每张图纸（秒）"]')
      const item = pane.get('input[aria-label="每条明细（秒）"]')
      const save = pane.get('button')
      for (const invalid of ['', '-0.001', '0.0001', '3601']) {
        await drawing.setValue(invalid)
        await save.trigger('click')
        expect(wrapper.get('[role="alert"]').text()).toContain('每张图纸')
        expect(onSave).not.toHaveBeenCalled()
      }
      await drawing.setValue('12')
      await item.setValue('0.5')
      const idle = pane.get('input[aria-label="无操作后暂停计时（秒）"]')
      await idle.setValue('-0.001')
      await save.trigger('click')
      expect(wrapper.get('[role="alert"]').text()).toContain('0 到 3600')
      expect(onSave).not.toHaveBeenCalled()
      await idle.setValue('0')
      await save.trigger('click')
      await flushPromises()
      const saved = onSave.mock.calls[0]![0]
      expect(saved.approvalWorkflows?.reviewTiming).toEqual({ drawingSeconds: 12, itemSeconds: 0.5, nodeSeconds: 5, sheetSeconds: 2, idleSeconds: 0 })
      expect(settings.approvalWorkflows).toBeUndefined()
      await wrapper.setProps({ settings: saved })
      await drawing.setValue('15')
      await wrapper.get('[aria-label="标准件BOM审批"] .flow-canvas-actions .pdm-primary-action').trigger('click')
      await flushPromises()
      expect(onSave.mock.calls[1]![0].approvalWorkflows?.reviewTiming?.drawingSeconds).toBe(12)
      await wrapper.setProps({ pending: true })
      expect(save.attributes('disabled')).toBeDefined()
      expect(drawing.attributes('disabled')).toBeDefined()
    } finally { wrapper.unmount() }
  })

  it.each([
    { name: '电气发布审批', key: 'electrical', code: 'electrical-release' },
    { name: '电气图纸发布审批', key: 'electricalDrawing', code: 'electrical-drawing-release' },
  ] as const)('$name可单独配置终审抄送，保留固定审批顺序', async ({ name, key, code }) => {
    const onSave = vi.fn(async (value: PdmSystemSettings) => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    try {
      const card = wrapper.get(`[aria-label="${name}"]`)
      const button = (label: string) => card.findAll('button').find(item => item.text() === label)!
      const canvas = card.getComponent(ApprovalFlowCanvas)
      expect(canvas.props('lockRoute')).toBe(true)
      expect(card.find('[aria-label="审核节点移动到"]').exists()).toBe(false)
      expect(card.find('[aria-label="删除节点"]').exists()).toBe(false)
      await button('添加抄送').trigger('click')
      await button('添加抄送对象').trigger('click')
      await button('保存审批设置').trigger('click')
      expect(onSave).not.toHaveBeenCalled()
      expect(wrapper.get('[role="alert"]').text()).toContain('选择有效的接收对象')

      await card.get('select[aria-label="抄送对象2范围"]').setValue('Role')
      await card.get('select[aria-label="抄送对象2角色"]').setValue('Engineer')
      await card.get('textarea').setValue('终审已通过')
      await button('保存审批设置').trigger('click')
      await flushPromises()
      const saved = onSave.mock.calls[0]![0]
      const template = saved.approvalWorkflows![key]!
      expect(template.code).toBe(code)
      expect(template.steps.map(step => step.stage)).toEqual(['HardwareEngineer', 'StandardizationSupervisor'])
      expect(template.steps[0]?.copyOnApproval).toBeNull()
      const copy = template.steps[1]?.copyOnApproval
      expect(copy?.message).toBe('终审已通过')
      expect(copy?.recipients).toMatchObject([{ source: 'Submitter' }, { source: 'Role', target: 'Engineer' }])

      await wrapper.setProps({ settings: saved })
      const copyBranch = card.get('.approval-node-row .copy-branch')
      expect(copyBranch.element.parentElement!.querySelector('.node')?.textContent).toContain('标准化主管终审')
      expect(copyBranch.get('button').attributes('title')).toBe(copy?.message)
      await copyBranch.get('button').trigger('click')
      expect(copyBranch.get('button').attributes('aria-pressed')).toBe('true')
      expect(card.get('textarea').element.value).toBe(copy?.message)
      await button('移除抄送').trigger('click')
      await button('保存审批设置').trigger('click')
      await flushPromises()
      expect(onSave.mock.calls[1]![0].approvalWorkflows![key]!.steps[1]?.copyOnApproval).toBeNull()
      expect(card.find('.copy-branch').exists()).toBe(false)
    } finally { wrapper.unmount() }
  })

  it('计划外购买沿用标准件模板后独立保存，互不覆盖', async () => {
    const standard: ReleaseApprovalSettings['mechanical'] = {
      code: 'standard-release', name: '标准件BOM审批', version: 7, emergencyRoleCodes: ['Approver'],
      steps: [
        { stage: 'MechanicalEngineer', name: '自检', assigneeSource: 'Submitter' },
        { stage: 'MainDesigner', name: '定制审批', assigneeSource: 'ProjectDesignLead' },
      ],
    }
    const approvalWorkflows: ReleaseApprovalSettings = {
      standard, mechanical: { ...standard, code: 'mechanical-release' },
      electrical: { ...standard, code: 'electrical-release' }, emergencySubstituteRoleCode: 'BusinessUnitManager',
    }
    const onSave = vi.fn(async (value: PdmSystemSettings) => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: { approvalWorkflows } as PdmSystemSettings, pending: false, onSave } })
    try {
      const outside = wrapper.get('[aria-label="计划外购买审批"]')
      const standardCard = wrapper.get('[aria-label="标准件BOM审批"]')
      const reviewer = '.workflow-steps li:nth-child(2) input[required]'
      expect(outside.get(reviewer).element).toHaveProperty('value', '定制审批')
      expect(outside.text()).toContain('所有计划外购买共用此流程')
      await outside.get(reviewer).setValue('采购经理审批')
      expect(standardCard.get(reviewer).element).toHaveProperty('value', '定制审批')
      await outside.get('.flow-canvas-actions .pdm-primary-action').trigger('click')
      await flushPromises()
      const saved = onSave.mock.calls[0]![0]
      expect(saved.approvalWorkflows?.standard).toEqual(standard)
      expect(saved.approvalWorkflows?.plannedOutsidePurchase).toMatchObject({
        code: 'planned-outside-purchase', name: '计划外购买审批', version: 1, emergencyRoleCodes: ['Approver'],
      })
      expect(saved.approvalWorkflows?.plannedOutsidePurchase?.steps[1]?.name).toBe('采购经理审批')
      await wrapper.setProps({ settings: saved })
      await standardCard.get(reviewer).setValue('标准件复核')
      await standardCard.get('.flow-canvas-actions .pdm-primary-action').trigger('click')
      await flushPromises()
      expect(onSave.mock.calls[1]![0].approvalWorkflows?.plannedOutsidePurchase).toEqual(saved.approvalWorkflows?.plannedOutsidePurchase)
    } finally { wrapper.unmount() }
  })

  it('仅电气主管可选同岗审核，保存后不泄漏到其他流程或残留于更换来源的节点', async () => {
    const onSave = vi.fn().mockImplementation(async settings => settings)
    const approvalWorkflows: ReleaseApprovalSettings = {
      mechanical: { code: 'mechanical-release', name: '机械发布审批', version: 1, steps: [
        { stage: 'MechanicalEngineer', name: '自检', assigneeSource: 'Submitter' },
        { stage: 'MechanicalSupervisor', name: '机械主管批准', assigneeSource: 'PrimaryUnitManager' },
      ] },
      electrical: { code: 'electrical-release', name: '电气发布审批', version: 1, steps: [
        { stage: 'HardwareEngineer', name: '硬件工程师自检', assigneeSource: 'Submitter' },
        { stage: 'HardwareSupervisor', name: '硬件主管审核', assigneeSource: 'PrimaryUnitManager' },
        { stage: 'StandardizationSupervisor', name: '标准化主管批准', assigneeSource: 'ParentUnitManager' },
      ] },
      emergencySubstituteRoleCode: 'BusinessUnitManager',
    }
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: { approvalWorkflows } as PdmSystemSettings, pending: false, onSave } })
    const flow = wrapper.get('[aria-label="电气发布审批"]')
    expect(wrapper.get('[aria-label="标准件BOM审批"]').text()).not.toContain('互审岗位')
    const checkbox = flow.get('details.workflow-role-choices input[value="Engineer"]')
    await checkbox.setValue(true)
    expect(flow.text()).toContain('工程师中任一人审核')
    expect(flow.find('[aria-label="电气发布审批紧急代批角色"]').exists()).toBe(false)
    await flow.get('.flow-canvas-actions button').trigger('click')
    await flushPromises()
    const first = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(first.approvalWorkflows?.electrical.steps[1]?.selfReviewRoleCodes).toEqual(['Engineer'])
    await flow.get('select[aria-label="审批人来源"]').setValue('ParentUnitManager')
    expect(flow.text()).not.toContain('互审岗位')
    expect(flow.find('[aria-label="电气发布审批紧急代批角色"]').exists()).toBe(true)
    await flow.get('.flow-canvas-actions button').trigger('click')
    await flushPromises()
    expect(onSave.mock.calls[1]![0].approvalWorkflows.electrical.steps[1].selfReviewRoleCodes).toBeUndefined()
    wrapper.unmount()
  })
  it('仅费用审批可选项目执行事业部主负责人，保存后清除指定人员和部门', async () => {
    const onSave = vi.fn().mockImplementation(async settings => settings)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const expense = wrapper.get('[aria-label="费用审批"]')
    expect(wrapper.get('[aria-label="标准件BOM审批"]').find('option[value="ProjectExecutionUnitManager"]').exists()).toBe(false)
    for (const select of expense.findAll('select[aria-label="审批人来源"]')) {
      expect(select.get('option[value="ProjectExecutionUnitManager"]').text()).toBe('项目执行事业部主负责人')
      await select.setValue('ProjectExecutionUnitManager')
    }
    await expense.get('.flow-canvas-actions button').trigger('click')
    await flushPromises()
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    const steps = saved.approvalWorkflows!.expense!.steps.slice(1)
    expect(steps.length).toBeGreaterThan(0)
    for (const step of steps) {
      expect(step.assigneeSource).toBe('ProjectExecutionUnitManager')
      expect(step.fixedUnitId).toBeUndefined()
      expect(step.fixedAssignee).toBeUndefined()
    }
    expect(expense.get('.flow-canvas').text()).toContain('项目执行事业部主负责人')
    wrapper.unmount()
  })
  it('edits the active canvas node and round-trips routing, signature, note and copy settings', async () => {
    const onSave = vi.fn().mockImplementation(async settings => settings)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const flow = wrapper.get('[aria-label="标准件BOM审批"]')
    const select = flow.get('select[aria-label="审批人来源"]')
    await select.setValue('Role')
    await flow.find('details.workflow-role-choices input[value="Engineer"]').setValue(true)
    await flow.get('select[aria-label="多人审批方式"]').setValue('all')
    await flow.find('.policy-settings label:last-child input').setValue(true)
    const actions = flow.findAll('button').filter(button => button.text() === '添加抄送')
    await actions[0]!.trigger('click')
    expect(flow.get('.copy-options').text()).toContain('补充说明')
    expect(flow.get('.copy-options').text()).toContain('发布审批抄送会自动附上项目号、子项目号（如有）、发布包号及节点或整包审批结果')
    await flow.get('.copy-options textarea').setValue('技术审核已完成')
    expect(flow.get('.flow-canvas').text()).toContain('技术审核已完成')
    await flow.get('.flow-canvas-actions button').trigger('click')
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(saved.approvalWorkflows!.standard!.steps[1]).toMatchObject({
      requireAllApprovers: true, roleCodes: ['Engineer'], conditionRole: null,
      policy: { editBusinessNote: true }, copyOnApproval: { source: 'Submitter', message: '技术审核已完成' },
    })
    expect(saved.approvalWorkflows!.nonStandard).toBeUndefined()
    wrapper.unmount()
  })
  it('shows fixed specific reasons and saves formal supplement limits by BOM type', async () => {
    const settings = {
      approvalWorkflows: {
        mechanical: { code: 'mechanical-release', name: '机械发布审批', version: 2, steps: [
          { stage: 'MechanicalEngineer', name: '机械工程师自检', assigneeSource: 'Submitter' },
          { stage: 'MainDesigner', name: '主设计审核', assigneeSource: 'ProjectDesignLead' },
          { stage: 'MechanicalSupervisor', name: '机械主管批准', assigneeSource: 'PrimaryUnitManager' },
        ] },
        electrical: { code: 'electrical-release', name: '电气发布审批', version: 2, steps: [
          { stage: 'HardwareEngineer', name: '硬件工程师自检', assigneeSource: 'Submitter' },
          { stage: 'HardwareSupervisor', name: '硬件主管审核', assigneeSource: 'PrimaryUnitManager' },
          { stage: 'StandardizationSupervisor', name: '标准化主管批准', assigneeSource: 'ParentUnitManager' },
        ] },
        emergencySubstituteRoleCode: 'BusinessUnitManager',
      },
      formalSupplementPolicies: {
        standard: { maximumCount: 3, validDays: 10 },
        electrical: { maximumCount: 2, validDays: 30 },
      },
    } as PdmSystemSettings
    const onSave = vi.fn().mockResolvedValue(settings)

    const wrapper = mount(ApprovalWorkflowSettings, {
      props: { settings, pending: false, onSave },
    })

    const sourceValues = wrapper.findAll('input:disabled, select').map(input => (input.element as HTMLInputElement | HTMLSelectElement).value)
    expect(sourceValues).toContain('PrimaryUnitManager')
    expect(sourceValues).toContain('ParentUnitManager')
    expect(wrapper.find('.workflow-heading h1').exists()).toBe(false)
    expect(wrapper.find('.workflow-heading p').exists()).toBe(false)
    expect(wrapper.find('.workflow-heading').exists()).toBe(false)
    expect(wrapper.findAll('.workflow-card')).toHaveLength(8)
    expect(wrapper.get('#tab-planned-outside-purchase').text()).toBe('计划外购买审批')
    expect(wrapper.get('#tab-electrical-drawing-release').text()).toBe('电气图纸发布')
    expect(wrapper.findAll('.workflow-card').map(card => card.attributes('aria-label'))).toEqual([
      '标准件BOM审批', '非标件BOM与图纸审批', '电气发布审批', '电气图纸发布审批', '计划外购买审批', '验证计划审批', '料号申请审批', '费用审批',
    ])
    expect(wrapper.find('select').exists()).toBe(true)
    expect(wrapper.text()).not.toContain('指定账号')
    expect(wrapper.get('input[aria-label="物料问题具体原因 物料下单晚"]').element).toHaveProperty('value', '物料下单晚')
    expect(wrapper.get('input[aria-label="客户原因具体原因 客户未及时提供产品"]').element).toHaveProperty('value', '客户未及时提供产品')
    expect(wrapper.find('.change-reason-list input').exists()).toBe(true)
    const standardCount = wrapper.find('.formal-supplement-policy-card input[type="number"]')
    expect((standardCount.element as HTMLInputElement).value).toBe('3')
    await standardCount.setValue(4)
    await wrapper.get('input[aria-label="物料问题具体原因 交期不满足"]').setValue('库存交期不足')
    await wrapper.get('.change-reason-settings button').trigger('click')
    expect(onSave).toHaveBeenCalledWith(expect.objectContaining({
      releaseChangeReasonLabels: expect.objectContaining({ '正式补充': '正式补充', '物料问题 / 交期不满足': '库存交期不足' }),
      formalSupplementPolicies: expect.objectContaining({ standard: { maximumCount: 4, validDays: 10 } }),
    }))
  })

  it('edits BOM chains independently, reorders and removes nodes, and preserves settings after reload', async () => {
    const settings = { approvalWorkflows: {
      mechanical: { code: 'mechanical-release', name: '机械发布审批', version: 4, steps: [
        { stage: 'MechanicalEngineer', name: '机械自检', assigneeSource: 'Submitter' },
        { stage: 'MainDesigner', name: '主设计审核', assigneeSource: 'ProjectDesignLead' },
        { stage: 'MechanicalSupervisor', name: '主管批准', assigneeSource: 'PrimaryUnitManager' },
      ] },
      electrical: { code: 'electrical-release', name: '电气发布审批', version: 2, steps: [
        { stage: 'HardwareEngineer', name: '硬件自检', assigneeSource: 'Submitter' },
        { stage: 'HardwareSupervisor', name: '硬件审核', assigneeSource: 'PrimaryUnitManager' },
        { stage: 'StandardizationSupervisor', name: '标准化批准', assigneeSource: 'ParentUnitManager' },
      ] },
      emergencySubstituteRoleCode: 'BusinessUnitManager',
    } } as PdmSystemSettings
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings, pending: false, onSave } })
    const standard = wrapper.find('[aria-label="标准件BOM审批"]')
    const nonStandard = wrapper.find('[aria-label="非标件BOM与图纸审批"]')
    await standard.findAll('li')[1]!.find('input').setValue('标准采购审核')
    await standard.find('select').setValue('ParentUnitManager')
    await standard.findAll('[aria-label="删除节点"]')[1]!.trigger('click')
    expect(standard.findAll('li')).toHaveLength(2)
    expect(standard.find('[aria-label="删除节点"]').attributes('disabled')).toBeDefined()
    expect(nonStandard.findAll('li')).toHaveLength(3)
    expect((nonStandard.find('select').element as HTMLSelectElement).value).toBe('ProjectDesignLead')
    await nonStandard.find('[aria-label="下移节点"]').trigger('click')
    expect((nonStandard.find('select').element as HTMLSelectElement).value).toBe('PrimaryUnitManager')
    await wrapper.find('button').trigger('click')
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(saved.approvalWorkflows!.standard!.steps).toHaveLength(2)
    expect(saved.approvalWorkflows!.standard!.steps[1]).toMatchObject({ name: '标准采购审核', assigneeSource: 'ParentUnitManager' })
    expect(saved.approvalWorkflows!.nonStandard).toBe(settings.approvalWorkflows!.nonStandard)
    expect(saved.approvalWorkflows!.mechanical).toEqual(settings.approvalWorkflows!.mechanical)
    expect(saved.approvalWorkflows!.electrical).toEqual(settings.approvalWorkflows!.electrical)
    await wrapper.setProps({ settings: saved })
    expect((standard.find('select').element as HTMLSelectElement).value).toBe('ParentUnitManager')
    await standard.find('.workflow-card-footer button').trigger('click')
    expect(standard.findAll('li')).toHaveLength(3)
    expect(nonStandard.findAll('li')).toHaveLength(3)
  })

  it('selects fixed people and department managers, validates required targets, and clears stale targets', async () => {
    const directory = {
      organizations: [{ id: 'company', name: '测试公司' }],
      units: [
        { id: 'department', organizationId: 'company', name: '研发部', isActive: true },
        { id: 'empty', organizationId: 'company', name: '无负责人部门', isActive: true },
        { id: 'inactive', organizationId: 'company', name: '停用部门', isActive: false },
      ],
      managers: [{ unitId: 'department', primaryManager: 'approver' }], memberships: [],
      users: [
        { username: 'approver', displayName: '张审核', isActive: true },
        { username: 'disabled', displayName: '停用人员', isActive: false },
      ],
    } as unknown as OrganizationDirectory
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, directory, pending: false, onSave } })
    const standard = wrapper.find('[aria-label="标准件BOM审批"]')
    const electrical = wrapper.find('[aria-label="电气发布审批"]')
    await standard.find('select').setValue('FixedUser')
    await wrapper.find('button').trigger('click')
    expect(onSave).not.toHaveBeenCalled()
    expect(wrapper.find('[role="alert"]').text()).toContain('请选择有效的指定人员')
    await standard.get('.el-select__wrapper').trigger('click')
    await flushPromises()
    const personnelSelect = standard.findComponent({ name: 'ElSelect' })
    const candidates = personnelSelect.findAllComponents({ name: 'ElOption' }).map(option => option.props('label'))
    expect(candidates).toContain('张审核')
    expect(candidates).not.toContain('张审核（approver）')
    expect(candidates).not.toContain('停用人员')
    await personnelSelect.findAllComponents({ name: 'ElOption' }).find(option => option.props('value') === 'approver')!.trigger('click')
    await flushPromises()
    await electrical.find('select').setValue('FixedUnitManager')
    expect(electrical.find('.workflow-target').text()).toContain('研发部（负责人：张审核） · 测试公司')
    expect(electrical.find('.workflow-target option[value="empty"]').attributes('disabled')).toBeDefined()
    expect(electrical.find('.workflow-target option[value="inactive"]').exists()).toBe(false)
    await electrical.find('button').trigger('click')
    expect(onSave).not.toHaveBeenCalled()
    expect(wrapper.find('[role="alert"]').text()).toContain('请选择已配置有效负责人的部门')
    await electrical.find('.workflow-target select').setValue('department')
    await electrical.find('button').trigger('click')
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(saved.approvalWorkflows!.standard).toBeUndefined()
    expect(saved.approvalWorkflows!.electrical.steps[1]).toMatchObject({ assigneeSource: 'FixedUnitManager', fixedUnitId: 'department' })
    await wrapper.setProps({ settings: saved })
    expect((electrical.find('.workflow-target select').element as HTMLSelectElement).value).toBe('department')
    await standard.find('select').setValue('PrimaryUnitManager')
    await electrical.find('select').setValue('ProjectDesignLead')
    expect(standard.find('.workflow-target').exists()).toBe(false)
    expect(electrical.find('.workflow-target').exists()).toBe(false)
    await wrapper.find('button').trigger('click')
    const changed = onSave.mock.calls[1]![0] as PdmSystemSettings
    expect(changed.approvalWorkflows!.standard!.steps[1]).not.toHaveProperty('fixedAssignee')
    expect(changed.approvalWorkflows!.electrical.steps[1]!.fixedUnitId).toBe('department')
  })
  it('configures validation-plan nodes like BOM approvals and preserves its independent settings', async () => {
    const directory = { users: [{ username: 'reviewer', displayName: '审核员', isActive: true }],
      units: [{ id: 'unit', organizationId: 'company', name: '验证部门', isActive: true }],
      organizations: [{ id: 'company', name: '公司' }], managers: [{ unitId: 'unit', primaryManager: 'reviewer' }], memberships: [] } as unknown as OrganizationDirectory
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, directory, pending: false, onSave } })
    const plan = wrapper.get('[aria-label="验证计划审批"]')
    expect(plan.findAll('.workflow-node-actions')).toHaveLength(2)
    expect(plan.find('li .workflow-node-assignee input:disabled').exists()).toBe(true)
    await plan.find('select[aria-label="审批人来源"]').setValue('FixedUser')
    await plan.find('button').trigger('click')
    expect(onSave).not.toHaveBeenCalled()
    expect(wrapper.get('[role="alert"]').text()).toContain('验证计划审批')
    plan.findComponent({ name: 'ElSelect' }).vm.$emit('update:modelValue', 'reviewer')
    await flushPromises()
    await plan.findAll('select[aria-label="审批人来源"]')[1]!.setValue('FixedUnitManager')
    await plan.get('select[aria-label="指定部门"]').setValue('unit')
    await plan.findAll('li')[1]!.get('[aria-label="下移节点"]').trigger('click')
    expect(plan.findAll('li')[1]!.get('select[aria-label="指定部门"]').element).toHaveProperty('value', 'unit')
    await plan.findAll('li')[2]!.get('[aria-label="删除节点"]').trigger('click')
    expect(plan.findAll('li')).toHaveLength(2)
    expect(plan.get('[aria-label="删除节点"]').attributes('disabled')).toBeDefined()
    await plan.get('.workflow-card-footer button').trigger('click')
    expect(plan.findAll('li')).toHaveLength(3)
    await plan.find('button').trigger('click')
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(saved.approvalWorkflows!.validationPlan!.steps[1]).toMatchObject({ stage: 'MechanicalSupervisor', assigneeSource: 'FixedUnitManager', fixedUnitId: 'unit' })
    expect(saved.approvalWorkflows!.standard).toBeUndefined()
    await wrapper.setProps({ settings: saved })
    expect(plan.get('select[aria-label="指定部门"]').element).toHaveProperty('value', 'unit')
  })

  it('saves independent emergency roles and a material role-pool workflow', async () => {
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const standard = wrapper.get('[aria-label="标准件BOM审批"]')
    const electrical = wrapper.get('[aria-label="电气发布审批"]')
    const material = wrapper.get('[aria-label="料号申请审批"]')
    await standard.get('.workflow-emergency select').setValue('Administrator')
    await electrical.get('.workflow-emergency select').setValue('')
    await material.get('.workflow-emergency select').setValue('BusinessUnitManager')
    expect(material.get('.workflow-role-choices').text()).toContain('审批角色')
    await material.get('.workflow-card-footer button').trigger('click')
    expect(material.findAll('li')).toHaveLength(3)
    await material.findAll('[aria-label="上移节点"]')[1]!.trigger('click')
    await material.find('button').trigger('click')
    const saved = onSave.mock.calls[0]![0] as PdmSystemSettings
    expect(saved.approvalWorkflows!.standard).toBeUndefined()
    expect(saved.approvalWorkflows!.electrical.emergencyRoleCodes).toBeUndefined()
    expect(saved.approvalWorkflows!.materialCodeApplication!.emergencyRoleCodes).toEqual(['BusinessUnitManager'])
    expect(saved.approvalWorkflows!.materialCodeApplication!.steps).toHaveLength(3)
    expect(saved.approvalWorkflows!.materialCodeApplication!.steps[2]).toMatchObject({ assigneeSource: 'Role', roleCodes: ['ProcessReviewer', 'Approver'] })
    await wrapper.setProps({ settings: saved })
    expect(material.get('.workflow-emergency select').element).toHaveProperty('value', 'BusinessUnitManager')
  })

  it('switches sections through tabs without losing unsaved workflow edits', async () => {
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const standard = wrapper.get('[aria-label="标准件BOM审批"]')
    await standard.findAll('li')[1]!.find('input').setValue('保留未保存审核名称')
    await wrapper.get('[role="tab"][id="tab-electrical-release"]').trigger('click')
    expect(wrapper.get('#pane-electrical-release').isVisible()).toBe(true)
    expect(wrapper.get('#pane-standard-release').isVisible()).toBe(false)
    await wrapper.get('[role="tab"][id="tab-change-rules"]').trigger('click')
    expect(wrapper.get('#pane-change-rules').isVisible()).toBe(true)
    await wrapper.get('[role="tab"][id="tab-standard-release"]').trigger('click')
    expect(standard.findAll('li')[1]!.find('input').element).toHaveProperty('value', '保留未保存审核名称')
    wrapper.unmount()
  })

  it('saves only one workflow while retaining other unsaved drafts after the parent updates', async () => {
    let wrapper: ReturnType<typeof mount>
    const onSave = vi.fn().mockImplementation(async settings => {
      await wrapper.setProps({ settings })
      return settings
    })
    wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const standard = wrapper.get('[aria-label="标准件BOM审批"]')
    const electrical = wrapper.get('[aria-label="电气发布审批"]')
    await standard.findAll('li')[1]!.find('input').setValue('标准已保存')
    await electrical.find('select').setValue('FixedUser')
    await standard.find('button').trigger('click'); await flushPromises()
    expect(onSave).toHaveBeenCalledTimes(1)
    expect(onSave.mock.calls[0]![0].approvalWorkflows.electrical.steps[1].assigneeSource).toBe('Role')
    expect(electrical.find('select').element).toHaveProperty('value', 'FixedUser')
    expect(standard.findAll('li')[1]!.find('input').element).toHaveProperty('value', '标准已保存')
    wrapper.unmount()
  })

  it('adds and removes reasons and saves their stable keys and display labels', async () => {
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const group = wrapper.findAll('.change-reason-list section')[1]!
    await group.get('button[aria-label="删除物料问题原因 交期不满足"]').trigger('click')
    await group.findAll('button').find(b => b.text() === '新增原因')!.trigger('click')
    const added = group.findAll('input:not([type=checkbox])').at(-1)!
    await added.setValue('临时库存替代')
    await wrapper.get('.change-reason-settings header button').trigger('click'); await flushPromises()
    const saved = onSave.mock.lastCall![0] as PdmSystemSettings
    expect(saved.releaseChangeReasonTypes).not.toContain('物料问题 / 交期不满足')
    const key = saved.releaseChangeReasonTypes!.find(key => key.startsWith('物料问题 / custom-'))!
    expect(saved.releaseChangeReasonLabels![key]).toBe('临时库存替代')
    await wrapper.setProps({ settings: saved })
    expect(group.findAll('input:not([type=checkbox])').some(input => (input.element as HTMLInputElement).value === '临时库存替代')).toBe(true)
    wrapper.unmount()
  })

  it('persists reason order and keeps move controls within group bounds', async () => {
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const group = wrapper.findAll('.change-reason-list section')[1]!
    expect(group.get('[aria-label="上移物料问题原因 交期不满足"]').attributes('disabled')).toBeDefined()
    expect(group.get('[aria-label="下移物料问题原因 物料漏买"]').attributes('disabled')).toBeDefined()
    await group.get('[aria-label="下移物料问题原因 交期不满足"]').trigger('click')
    expect(group.findAll('input:not([type=checkbox])').map(input => (input.element as HTMLInputElement).value)).toEqual(['物料下单晚', '交期不满足', '买错物料', '物料漏买'])
    await group.get('[aria-label="上移物料问题原因 买错物料"]').trigger('click')
    await wrapper.get('.change-reason-settings header button').trigger('click'); await flushPromises()
    const saved = onSave.mock.lastCall![0] as PdmSystemSettings
    expect(saved.releaseChangeReasonTypes!.filter(key => key.startsWith('物料问题 / '))).toEqual(['物料问题 / 物料下单晚', '物料问题 / 买错物料', '物料问题 / 交期不满足', '物料问题 / 物料漏买'])
    await wrapper.setProps({ settings: saved })
    expect(group.findAll('input:not([type=checkbox])')[1]!.element).toHaveProperty('value', '买错物料')
    wrapper.unmount()
  })

  it('saves assessment choices by reason key and synchronizes the saved rules', async () => {
    const material = '物料问题 / 交期不满足'
    const drawing = '图纸问题 / 图纸错误'
    const onSave = vi.fn(async (settings: PdmSystemSettings) => ({ ...settings, releaseAssessmentReasonTypes: ['客户原因 / 客户需求变更'] }))
    const wrapper = mount(ApprovalWorkflowSettings, { props: {
      settings: { releaseAssessmentReasonTypes: [material, '其他'] } as PdmSystemSettings, pending: false, onSave,
    } })
    try {
      const box = (label: string) => wrapper.get(`input[aria-label="加入考核 ${label}"]`)
      expect(box('交期不满足').element).toHaveProperty('checked', true)
      expect(box('图纸错误').element).toHaveProperty('checked', false)
      expect(wrapper.find('.change-reason-list section:first-child .reason-assessment').exists()).toBe(false)
      expect(wrapper.find('.change-reason-list section:last-child .reason-assessment').exists()).toBe(false)
      await wrapper.get('input[aria-label="物料问题具体原因 交期不满足"]').setValue('交期异常')
      expect(box('交期异常').element).toHaveProperty('checked', true)
      await box('图纸错误').setValue(true)
      await wrapper.get('button[aria-label="删除物料问题原因 交期异常"]').trigger('click')
      expect(onSave).not.toHaveBeenCalled()
      await wrapper.get('.change-reason-settings header button').trigger('click')
      await flushPromises()
      expect(onSave).toHaveBeenCalledWith(expect.objectContaining({ releaseAssessmentReasonTypes: [drawing] }))
      expect(onSave.mock.lastCall?.[0].releaseChangeReasonTypes).not.toContain(material)
      expect(box('图纸错误').element).toHaveProperty('checked', false)
      expect(box('客户需求变更').element).toHaveProperty('checked', true)
    } finally { wrapper.unmount() }
  })

  it('adds, reorders and saves a custom reason under the unplanned category', async () => {
    const onSave = vi.fn().mockImplementation(async value => value)
    const wrapper = mount(ApprovalWorkflowSettings, { props: { settings: {} as PdmSystemSettings, pending: false, onSave } })
    const group = wrapper.findAll('.change-reason-list section').find(section => section.get('strong').text() === '计划外')!
    const values = () => group.findAll('input').map(input => (input.element as HTMLInputElement).value)
    expect(values()).toEqual(['维修更换', '丢失补订', '报废补制', '其他'])
    await group.findAll('button').find(button => button.text() === '新增原因')!.trigger('click')
    await group.findAll('input').at(-1)!.setValue('现场返修')
    await group.get('[aria-label="上移其他原因 现场返修"]').trigger('click')
    expect(values()).toEqual(['维修更换', '丢失补订', '报废补制', '现场返修', '其他'])
    await wrapper.get('.change-reason-settings header button').trigger('click')
    await flushPromises()
    const saved = onSave.mock.lastCall![0] as PdmSystemSettings
    const keys = saved.releaseChangeReasonTypes!.filter(key => key === '其他' || key.startsWith('其他 / '))
    expect(new Set(keys).size).toBe(5)
    expect(keys[3]).toMatch(/^其他 \/ custom-/)
    expect(keys.map(key => saved.releaseChangeReasonLabels![key])).toEqual(values())
    await wrapper.setProps({ settings: saved })
    expect(values()).toEqual(['维修更换', '丢失补订', '报废补制', '现场返修', '其他'])
    wrapper.unmount()
  })

})
