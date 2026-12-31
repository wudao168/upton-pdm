import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, expect, it, vi } from 'vitest'
import { computed } from 'vue'
import ElementPlus from 'element-plus'
import AssignedBomRelease from '../src/components/AssignedBomRelease.vue'
import OutsidePurchaseEditor from '../src/components/OutsidePurchaseEditor.vue'
import MobileApproval from '../src/components/MobileApproval.vue'
import ReleaseCenter from '../src/components/ReleaseCenter.vue'
import BomManager from '../src/components/BomManager.vue'
import { canEditOutsidePurchase, incompleteOutsidePurchase, fromOutsideBom, fromOutsideMaster, outsidePurchaseInput, outsidePurchaseKinds, outsidePurchaseProblem } from '../src/outsidePurchase'
import { decideApproval, listBom, listReleasePackages, listMaterialPage, mapApiReleasePackage, readAssignedBomRelease, requestJson, saveOutsidePurchase } from '../src/api'
import { projectCenterAccessKey, projectCenterSchema, visibleReleasePackages } from '../src/projectCenterAccess'
import type { MyApprovalTask, BomItem, OutsideKind, OutsidePurchase, PdmMaterial, ProjectSummary, ReleasePackageSummary } from '../src/types'

vi.mock('../src/api', async importOriginal => ({
  ...await importOriginal<typeof import('../src/api')>(),
  requestJson: vi.fn(),
  // 旧购买草稿可跨两个类别，未预载的类别在保存前须补查，空 BOM 返回空数组。
  listBom: vi.fn().mockResolvedValue([]),
  getBomInstances: vi.fn().mockResolvedValue([{ id: 'real-a' }, { id: 'real-b' }]),
  listReleaseItemComments: vi.fn().mockResolvedValue([]),
  readAssignedBomRelease: vi.fn(),
  decideApproval: vi.fn(),
  listMaterialPage: vi.fn(),
  listReleasePackages: vi.fn(),
  saveOutsidePurchase: vi.fn(),
}))

const standard: BomItem = { id: 'summary', summaryItemIds: ['real-a', 'real-b'], kind: 'Standard',
  drawingNumber: 'A001', name: '轴承', quantity: 23, sequence: 1, unit: '001', revision: 'A', complete: true }
const master = { id: 'master', materialCode: 'E001', name: '开关', kind: 'Electrical', approvalStatus: 'Approved', unitCode: '001' } as PdmMaterial
const kinds: OutsideKind[] = ['Standard', 'Electrical', 'NonStandard']
const purchase: OutsidePurchase = {
  createdBy: 'applicant', reasonCode: 'loss', detail: '现场丢失', costDepartment: '装配',
  items: [...fromOutsideBom([standard], 'Standard'), ...fromOutsideMaster([master], 'Electrical')],
}
const release = mapApiReleasePackage({ scope: 12, id: 'outside', number: 'PO-1', state: 'Draft', plannedOutsidePurchase: purchase,
  workflowCode: 'planned-outside-purchase', workflowVersion: 2, createsManufacturingBaseline: false, locksDocuments: false })
const permissions = [projectCenterSchema, 'project.tab.bom.view', 'release.view', 'project.tab.release.view', 'release.outside.create',
  'project.content.view', 'project.content.write', 'bom.mechanical.row.view', 'bom.electrical.row.view']
const editorProps = { projectId: 'P1', token: 'test', kinds, pending: false, allowMaster: true, release: null,
  initialBom: { Standard: [standard], Electrical: [{ ...standard, drawingNumber: 'E009' }], NonStandard: [standard] } }
const global = { plugins: [ElementPlus], directives: { quantity: () => {}, 'stocked-material': () => {} } }
afterEach(() => { vi.clearAllMocks(); vi.unstubAllGlobals() })

it('读写接口按 BomKind 枚举发送并解析原始项目单据，新建与修改使用不同路由', async () => {
  const { saveOutsidePurchase: save } = await vi.importActual<typeof import('../src/api')>('../src/api')
  const apiPurchase = { ...purchase, items: purchase.items.map((item, index) => ({ ...item, kind: index === 0 ? 2 : 1 })) }
  const fetcher = vi.fn(async (_path: string, _init: RequestInit) => new Response(JSON.stringify({
    id: 'outside', number: 'PW-P1', state: 0, scope: 12, plannedOutsidePurchase: apiPurchase,
  }), { status: 200, headers: { 'Content-Type': 'application/json' } }))
  vi.stubGlobal('fetch', fetcher)
  for (const id of [undefined, 'outside']) {
    const saved = await save('P1', outsidePurchaseInput(purchase), 'test', id)
    const [path, init] = fetcher.mock.calls.at(-1)!
    expect(path).toContain('/api/projects/P1/planned-outside-purchases' + (id ? '/outside' : ''))
    expect(init.method).toBe(id ? 'PUT' : 'POST')
    expect(JSON.parse(init.body as string).items.map((row: { kind: number }) => row.kind)).toEqual([2, 1])
    expect(saved.plannedOutsidePurchase).toEqual(purchase)
  }
})

it('独立使用项目权限和申请人，撤权、其他账号、缺失分类权限均不能维护', () => {
  expect(release.scope).toBe('PlannedOutsidePurchase')
  expect(incompleteOutsidePurchase({ ...release, selectedBomItemIds: ['A', 'B', 'C'] })).toBe(true)
  expect(release.plannedOutsidePurchase).toEqual(purchase)
  expect(canEditOutsidePurchase(purchase, 'Applicant', outsidePurchaseKinds(permissions))).toBe(true)
  expect(canEditOutsidePurchase(purchase, 'other', outsidePurchaseKinds(permissions))).toBe(false)
  for (const code of ['release.outside.create', 'release.view', 'bom.electrical.row.view', 'bom.mechanical.row.view']) {
    expect(canEditOutsidePurchase(purchase, 'applicant', outsidePurchaseKinds(permissions.filter(value => value !== code)))).toBe(false)
  }
  expect(visibleReleasePackages([release], permissions)).toEqual([release])
  expect(visibleReleasePackages([release], [projectCenterSchema, 'release.electrical.view'])).toEqual([])
})

it('非标仅能从BOM引用，排除删除和未批准料品；控制来源、重复料号和额外数量', () => {
  expect(fromOutsideMaster([{ ...master, kind: 'NonStandard' }], 'NonStandard')).toEqual([])
  expect(fromOutsideMaster([{ ...master, approvalStatus: 'Draft' }, { ...master, isArchived: true }], 'Electrical')).toEqual([])
  expect(fromOutsideBom([{ ...standard, pendingRemoval: true }], 'Standard')).toEqual([])
  const [item] = purchase.items
  expect(outsidePurchaseProblem({ ...purchase, items: [{ ...item!, quantity: 0 }] }, kinds)).toContain('大于')
  expect(outsidePurchaseProblem({ ...purchase, items: [{ ...item!, quantity: 0.2 }] }, kinds)).toContain('整数')
  expect(outsidePurchaseProblem({ ...purchase, items: [{ ...item!, materialId: 'x' }] }, kinds)).toContain('重新选择')
  expect(outsidePurchaseProblem({ ...purchase, items: [item!, { ...item!, bomItemId: undefined, materialId: 'x' }] }, kinds)).toContain('已添加')
  expect(outsidePurchaseInput(purchase).items).toEqual([
    { kind: 'Standard', bomItemId: 'real-a', quantity: 1 },
    { kind: 'Electrical', materialId: 'master', quantity: 1 },
  ])
})

it('按来源搜索并一次提交混合清单，不带入原数量和倍率，其他原因必须填写说明', async () => {
  vi.mocked(listMaterialPage).mockResolvedValue({ page: 1, pageSize: 20, total: 1, items: [master] })
  vi.mocked(saveOutsidePurchase).mockResolvedValue(release)
  const wrapper = mount(OutsidePurchaseEditor, { props: editorProps, global })
  try {
    await flushPromises()
    await wrapper.get('select[aria-label="购买原因"]').setValue('other')
    await wrapper.get('.outside-results button').trigger('click')
    expect((wrapper.get('input[aria-label="A001 额外数量"]').element as HTMLInputElement).value).toBe('1')
    await wrapper.get('input[aria-label="A001 额外数量"]').setValue(2)
    expect(wrapper.get('.outside-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')
    await wrapper.get('input[placeholder*="具体原因"]').setValue('补发给客户')
    await wrapper.get('select[aria-label="物料分类"]').setValue('Electrical')
    await wrapper.get('select[aria-label="物料来源"]').setValue('master')
    await flushPromises()
    await wrapper.get('.outside-results button').trigger('click')
    await wrapper.get('select[aria-label="物料分类"]').setValue('NonStandard')
    expect(wrapper.find('option[value="master"]').exists()).toBe(false)
    await wrapper.findAll('button').find(b => b.text() === '提交审批')!.trigger('click')
    await flushPromises()
    expect(saveOutsidePurchase).toHaveBeenCalledWith('P1', { reasonCode: 'other', detail: '补发给客户', costDepartment: '',
      items: [{ bomItemId: 'real-a', kind: 'Standard', quantity: 2 }, { materialId: 'master', kind: 'Electrical', quantity: 1 }],
    }, 'test', undefined)
    expect(wrapper.emitted('saved')?.[0]).toEqual([release, true])
    expect(standard.quantity).toBe(23)
  } finally { wrapper.unmount() }
})

it('草稿回填后编辑不修改原记录，接口失败保留编辑，重试更新同单', async () => {
  vi.mocked(saveOutsidePurchase).mockRejectedValueOnce(new Error('Server Error')).mockResolvedValueOnce(release)
  const wrapper = mount(OutsidePurchaseEditor, { props: { ...editorProps, release }, global })
  try {
    await wrapper.get('input[aria-label="A001 额外数量"]').setValue(5)
    const save = wrapper.findAll('button').find(b => b.text() === '保存草稿')!
    await save.trigger('click')
    await flushPromises()
    expect(wrapper.get('[role=alert]').text()).toContain('重试')
    expect(purchase.items[0]!.quantity).toBe(1)
    await save.trigger('click')
    await flushPromises()
    expect(saveOutsidePurchase).toHaveBeenLastCalledWith('P1', expect.objectContaining({ items: expect.arrayContaining([
      expect.objectContaining({ quantity: 5 })]) }), 'test', 'outside')
    expect(wrapper.emitted('saved')?.[0]).toEqual([release, false])
  } finally { wrapper.unmount() }
})

it('审批记录显示混合清单与费用归属，申请人可撤回，无设备基线和增补影响', async () => {
  const wrapper = mount(ReleaseCenter, { props: { releasePackage: { ...release, state: '审批中' },
    pending: false, progress: 0, error: '', username: 'applicant', canManage: true, canDecide: false }, global })
  try {
    expect(wrapper.text()).toContain('丢失补购')
    expect(wrapper.text()).toContain('装配')
    expect(wrapper.text()).toContain('A001')
    expect(wrapper.text()).toContain('E001')
    expect(wrapper.text()).toContain('计划外购买审批')
    expect(wrapper.find('.pdm-release-frozen-snapshot').exists()).toBe(false)
    await wrapper.findAll('button').find(button => button.text() === '撤回审批')!.trigger('click')
    expect(wrapper.emitted('withdraw')?.[0]).toEqual(['outside'])
  } finally { wrapper.unmount() }
})

it('移动端查看同一份计划外快照，清单不可用时不能批准', async () => {
  const task = { id: 'approval', projectId: 'P1', releasePackageId: release.id, releasePackageNumber: release.number,
    projectCode: 'P1', projectName: '设备', canDecide: true, kind: 'release' } as MyApprovalTask
  for (const available of [true, false]) {
    vi.mocked(listReleasePackages).mockResolvedValueOnce([{ ...release, state: '审批中',
      plannedOutsidePurchase: available ? purchase : null,
      steps: [{ id: task.id, stage: '审批', status: 'current', assignee: 'applicant', detail: '待审批' }] }])
    const wrapper = mount(MobileApproval, { props: { task, token: 'test', username: 'applicant', permissions }, global })
    try {
      await flushPromises()
      expect(wrapper.text()).toContain(available ? '丢失补购' : '明细不可用')
      expect(wrapper.text()).not.toContain('BOM审批内容')
      expect(wrapper.find('.mobile-approval-actions').exists()).toBe(available)
    } finally { wrapper.unmount() }
  }
})

it('从项目发布进入计划外购买，移除权限后只能查看原记录', async () => {
  const project = { id: 'P1', effectiveProjectPermissions: permissions, permissionSchemaVersion: 2 } as ProjectSummary
  const wrapper = mount(BomManager, { props: { project, username: 'applicant', projectId: project.id, declarations: [],
    standard: [standard], nonStandard: [], electrical: [], releasePackages: [release] as ReleasePackageSummary[],
    requestedBomKind: 'Release', pending: false }, global: { ...global, provide: { [projectCenterAccessKey as symbol]: computed(() => permissions) } } })
  try {
    await flushPromises()
    await wrapper.findAll('button').find(b => b.text() === '计划外购买记录')!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).not.toContain('新建购买')
    expect(wrapper.text()).toContain('编辑草稿')
    await wrapper.findAll('button').find(b => b.text() === '提交审批')!.trigger('click')
    expect(wrapper.emitted('releaseSubmit')?.[0]).toEqual(['outside'])
    await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: permissions.filter(p => p !== 'release.outside.create') } })
    expect(wrapper.text()).toContain('现场丢失')
    expect(wrapper.text()).not.toContain('新建购买')
    expect(wrapper.text()).not.toContain('编辑草稿')
  } finally { wrapper.unmount() }
})

it.each(['Release', 'Standard'] as const)('%s 入口保存中撤销购买权限时解锁记录和导航，过期响应不得触发提交', async requestedBomKind => {
  const inline = requestedBomKind === 'Release'
  const access = inline ? permissions : [...permissions, 'release.create']
  const project = { id: 'P1', effectiveProjectPermissions: access, permissionSchemaVersion: 2 } as ProjectSummary
  let finish!: (value: ReleasePackageSummary) => void
  vi.mocked(saveOutsidePurchase).mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
  const wrapper = mount(BomManager, { props: { project, username: 'applicant', projectId: project.id, token: 'test', canUseMaterialMaster: true, declarations: [],
    standard: [standard], nonStandard: [], electrical: [], releasePackages: [release] as ReleasePackageSummary[],
    requestedBomKind, canManageMechanicalRelease: !inline, pending: false }, global: { ...global, provide: { [projectCenterAccessKey as symbol]: computed(() => access) } } })
  try {
    await flushPromises()
    const click = async (label: string) => {
      await wrapper.findAll('button').find(b => b.text() === label)!.trigger('click')
      await flushPromises()
    }
    const history = () => wrapper.get('.release-workspace__history button.is-active')
    const canLeave = () => inline ? wrapper.get('.release-category-tabs button').attributes('disabled') === undefined
      : wrapper.find('.release-surface-drawer .el-drawer__close-btn').exists()
    if (!inline) await click('发布')
    await click('计划外购买记录')
    await click('编辑草稿')
    await click('提交审批')
    expect(saveOutsidePurchase).toHaveBeenCalledTimes(1)
    expect(history().attributes('disabled')).toBeDefined()
    expect(canLeave()).toBe(false)
    await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: access.filter(p => p !== 'release.outside.create') } })
    expect(wrapper.findComponent(OutsidePurchaseEditor).exists()).toBe(false)
    expect(history().attributes('disabled')).toBeUndefined()
    expect(canLeave()).toBe(true)
    // 恢复权限并重新保存。旧请求在新请求期间结束，也不能抢先解锁或重复提交。
    await wrapper.setProps({ project })
    await flushPromises()
    if (!wrapper.findComponent(OutsidePurchaseEditor).exists()) await click('编辑草稿')
    let finishNext!: (value: ReleasePackageSummary) => void
    vi.mocked(saveOutsidePurchase).mockImplementationOnce(() => new Promise(resolve => { finishNext = resolve }))
    await click('保存草稿')
    expect(saveOutsidePurchase).toHaveBeenCalledTimes(2)
    finish(release)
    await flushPromises()
    expect(wrapper.emitted('releaseSubmit')).toBeUndefined()
    expect(wrapper.emitted('outsideSaved')).toBeUndefined()
    expect(history().attributes('disabled')).toBeDefined()
    expect(canLeave()).toBe(false)
    finishNext(release)
    await flushPromises()
    expect(wrapper.emitted('outsideSaved')).toHaveLength(1)
    expect(history().attributes('disabled')).toBeUndefined()
    expect(canLeave()).toBe(true)
  } finally { wrapper.unmount() }
})

it.each([true, false])('计划外购买只从变更原因进入，普通 BOM 发布权限 %s', async allowedToReleaseBom => {
  const access = allowedToReleaseBom ? [...permissions, 'release.create'] : permissions
  const project = { id: 'P1', effectiveProjectPermissions: access, permissionSchemaVersion: 2 } as ProjectSummary
  const saved = { ...release, id: 'outside-new', plannedOutsidePurchase: { ...purchase, reasonCode: 'repair', items: [purchase.items[0]!] } }
  const historyRecord = { ...release, state: '已发布' } as ReleasePackageSummary
  vi.mocked(saveOutsidePurchase).mockResolvedValueOnce(saved)
  const wrapper = mount(BomManager, { props: { project, username: 'applicant', projectId: project.id, token: 'test', declarations: [],
    standard: [standard], nonStandard: [], electrical: [], releasePackages: [historyRecord], requestedBomKind: 'Release',
    canManageMechanicalRelease: allowedToReleaseBom, pending: false },
    attrs: { onOutsideSaved: (row: ReleasePackageSummary) => void wrapper.setProps({ releasePackages: [row, historyRecord] }) },
    global: { ...global, provide: { [projectCenterAccessKey as symbol]: computed(() => access) } } })
  try {
    const click = async (label: string) => {
      await wrapper.findAll('button').find(button => button.text() === label)!.trigger('click')
      await flushPromises()
    }
    await flushPromises()
    expect(wrapper.findAll('button').some(button => button.text() === '计划外购买')).toBe(false)
    await click('标准件BOM')
    if (allowedToReleaseBom) {
      await wrapper.get('.release-mode-options button[value="StandardSupplement"]').trigger('click')
      await wrapper.get('input[aria-label="整包需求日期"]').setValue('2027-01-15')
    }
    await wrapper.get('.release-change-reason-picker [role="tab"][aria-label="计划外购买"]').trigger('click')
    const reason = wrapper.get('.release-change-reason-picker select[aria-label="购买原因"]')
    expect(wrapper.get('.reason-outside-purchase .pdm-primary-action').attributes('disabled')).toBeDefined()
    expect(wrapper.findComponent(OutsidePurchaseEditor).exists()).toBe(false)
    await reason.setValue('repair')
    const sidebar = wrapper.get('.release-workspace__side').element
    await click('继续')
    expect(wrapper.get('.release-workspace__side').element).toBe(sidebar)
    expect(sidebar.querySelector('.outside-editor')).toBeNull()
    expect(reason.element).toHaveProperty('value', 'repair')
    expect(saveOutsidePurchase).not.toHaveBeenCalled()
    await wrapper.get('.outside-actions .pdm-secondary-action').trigger('click')
    expect(wrapper.findComponent(OutsidePurchaseEditor).exists()).toBe(false)
    expect(reason.element).toHaveProperty('value', 'repair')
    if (allowedToReleaseBom) expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '2027-01-15')
    await click('继续')
    await wrapper.get('.outside-results button').trigger('click')
    await wrapper.get('input[aria-label="A001 额外数量"]').setValue(2)
    await wrapper.get('.release-category-tabs button:last-child').trigger('click')
    await flushPromises()
    expect(wrapper.get('.release-workspace__history button.is-active').text()).toContain(historyRecord.number)
    expect(wrapper.find('.outside-actions').exists()).toBe(false)
    await wrapper.get('.release-category-tabs button:first-child').trigger('click')
    await flushPromises()
    expect(wrapper.get('.release-workspace__side').element).toBe(sidebar)
    expect(wrapper.get('input[aria-label="A001 额外数量"]').element).toHaveProperty('value', '2')
    expect(reason.element).toHaveProperty('value', 'repair')
    if (allowedToReleaseBom) expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '2027-01-15')
    await wrapper.findAll('.outside-actions button').find(button => button.text() === '提交审批')!.trigger('click')
    await flushPromises()
    expect(saveOutsidePurchase).toHaveBeenCalledOnce()
    expect(saveOutsidePurchase).toHaveBeenCalledWith('P1', expect.objectContaining({
      reasonCode: 'repair', items: [{ bomItemId: 'real-a', kind: 'Standard', quantity: 2 }],
    }), 'test', undefined)
    expect(wrapper.emitted('releaseSubmit')).toEqual([['outside-new']])
    expect(wrapper.emitted('releaseCreate')).toBeUndefined()
    expect(wrapper.get('.release-workspace__history').text()).toContain(saved.number)
    expect(wrapper.text()).not.toContain('新建购买')
  } finally { wrapper.unmount() }
})

const controlled: BomItem = {
  ...standard, kind: 'NonStandard', id: 'part-id', summaryItemIds: [], sourceDocumentId: 'model-id',
  drawingNumber: 'NT-03', name: '定位板', revision: 'V12', quantity: 8,
}
const mixed = {
  ...release, selectedBomItemIds: ['frozen-a', 'frozen-b', 'frozen-c'], nonStandardBomSnapshot: [controlled],
  plannedOutsidePurchase: { ...purchase, items: [...purchase.items, ...fromOutsideBom([controlled], 'NonStandard')] },
}
const review: ReleasePackageSummary = {
  ...mixed, state: '审批中',
  steps: [{ id: 'approval', stage: '采购主管复核', status: 'current', assignee: 'reviewer', detail: '待审批' }],
}
const reviewTask: MyApprovalTask = {
  id: 'approval', projectId: 'P1', projectCode: 'P1', projectName: '模拟设备', kind: 'release',
  releasePackageId: review.id, releasePackageNumber: review.number, stage: '采购主管复核',
  canDecide: true, createdAt: '2026-12-25', packageState: '审批中',
}

it('混单三类物料只保存一次，非标引用真实行，额外数量不乘倍率，按页查询不重复读取', async () => {
  const many = Array.from({ length: 1200 }, (_, i) => ({ ...standard, id: 'source' + i, summaryItemIds: [], drawingNumber: 'STD-' + i }))
  vi.mocked(listBom).mockResolvedValueOnce(many)
  vi.mocked(listMaterialPage).mockResolvedValueOnce({ items: [master], total: 1, pageSize: 20, page: 1 })
  vi.mocked(saveOutsidePurchase).mockResolvedValueOnce(mixed)
  const wrapper = mount(OutsidePurchaseEditor, { global, props: { ...editorProps,
    initialBom: { Standard: [], NonStandard: [controlled], Electrical: editorProps.initialBom.Electrical },
  } })
  try {
    await flushPromises()
    await wrapper.get('select[aria-label="购买原因"]').setValue('customer')
    await wrapper.get('input[placeholder="部门（选填）"]').setValue('售后')
    const add = () => wrapper.get('.outside-results button').trigger('click')
    expect(wrapper.findAll('.outside-results tbody tr')).toHaveLength(20)
    await wrapper.findAll('button').find(b => b.text() === '下一页')!.trigger('click')
    await flushPromises()
    await add()
    expect(wrapper.get('.outside-results button').attributes('disabled')).toBeDefined()
    await wrapper.get('input[aria-label="STD-20 额外数量"]').setValue(3)
    await wrapper.get('select[aria-label="物料分类"]').setValue('Electrical')
    await wrapper.get('select[aria-label="物料来源"]').setValue('master')
    await flushPromises()
    await add()
    await wrapper.get('select[aria-label="物料分类"]').setValue('NonStandard')
    await flushPromises()
    expect(wrapper.find('option[value="master"]').exists()).toBe(false)
    await add()
    await wrapper.get('select[aria-label="物料分类"]').setValue('Standard')
    await flushPromises()
    expect(listBom).toHaveBeenCalledTimes(1)
    const send = wrapper.findAll('button').find(b => b.text() === '提交审批')!
    await Promise.all([send.trigger('click'), send.trigger('click')])
    await flushPromises()
    expect(saveOutsidePurchase).toHaveBeenCalledTimes(1)
    expect(saveOutsidePurchase).toHaveBeenCalledWith('P1', {
      reasonCode: 'customer', costDepartment: '售后', detail: '',
      items: [
        { kind: 'Standard', bomItemId: 'source20', quantity: 3 },
        { kind: 'Electrical', materialId: 'master', quantity: 1 },
        { kind: 'NonStandard', bomItemId: 'part-id', quantity: 1 },
      ],
    }, 'test', undefined)
    expect(standard.quantity).toBe(23)
    expect(controlled.quantity).toBe(8)
  } finally { wrapper.unmount() }
})

it('保存非标遇到图纸变化时保留输入，不能进入审批，核对后允许重试', async () => {
  vi.mocked(saveOutsidePurchase).mockRejectedValueOnce(new Error('购买物料或受控图纸已变化，请重新核对并保存草稿。'))
  const wrapper = mount(OutsidePurchaseEditor, { props: { ...editorProps, release: mixed }, global })
  try {
    await wrapper.get('input[aria-label="NT-03 额外数量"]').setValue(4)
    await wrapper.findAll('button').find(b => b.text() === '提交审批')!.trigger('click')
    await flushPromises()
    expect(wrapper.get('[role=alert]').text()).toContain('受控图纸已变化')
    expect(wrapper.emitted('saved')).toBeUndefined()
    expect((wrapper.get('input[aria-label="NT-03 额外数量"]').element as HTMLInputElement).value).toBe('4')
    expect(mixed.plannedOutsidePurchase.items.at(-1)!.quantity).toBe(1)
    vi.mocked(saveOutsidePurchase).mockResolvedValueOnce(mixed)
    await wrapper.findAll('button').find(b => b.text() === '保存草稿')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('[role=alert]').exists()).toBe(false)
    expect(wrapper.emitted('saved')).toEqual([[mixed, false]])
  } finally { wrapper.unmount() }
})

it('申请人自检可以撤回，驳回后可原单重新提交或撤回草稿，已发布仅可查看', async () => {
  const wrapper = mount(ReleaseCenter, { global, props: {
    releasePackage: { ...review, steps: review.steps.map(step => ({ ...step, assignee: 'applicant' })) }, username: 'applicant',
    pending: false, progress: 0, error: '', canManage: true, canDecide: true } })
  try {
    const button = (label: string) => wrapper.findAll('button').find(b => b.text() === label)
    expect(wrapper.text()).toContain('V12')
    expect(button('通过')).toBeDefined()
    await button('撤回审批')!.trigger('click')
    expect(wrapper.emitted('withdraw')).toEqual([[mixed.id]])
    await wrapper.setProps({ releasePackage: { ...mixed, state: '已退回' } })
    expect(button('编辑草稿')).toBeUndefined()
    await button('重新提交审批')!.trigger('click')
    expect(wrapper.emitted('submit')).toEqual([[mixed.id]])
    await button('撤回为草稿')!.trigger('click')
    expect(wrapper.emitted('withdraw')).toEqual([[mixed.id], [mixed.id]])
    await wrapper.setProps({ releasePackage: mixed })
    await button('编辑草稿')!.trigger('click')
    expect(wrapper.emitted('editOutside')).toHaveLength(1)
    await wrapper.setProps({ releasePackage: { ...mixed, state: '已发布' } })
    for (const label of ['撤回审批', '撤回为草稿', '提交审批', '编辑草稿', '删除草稿']) expect(button(label)).toBeUndefined()
  } finally { wrapper.unmount() }
})

it('被指派待办和移动审批保留同人跳过记录，将实际办理人定位到后续节点', async () => {
  const reason = '发起人与审批人相同，自动跳过'
  const { steps } = mapApiReleasePackage({
    id:review.id, number:review.number, state:'Approval', scope:review.scope,
    approvalTasks:[
      {id:'self', stepOrder:1, stage:1, stepName:'工程师自检', assignee:'applicant', decision:0, decisionBy:'applicant', comment:'提交人自检'},
      {id:'lead', stepOrder:2, stage:2, stepName:'主设审核', assignee:'applicant', decision:0, decisionBy:null,
        isSubmitterSkipped:true, comment:reason, decidedAt:'2026-12-26T15:22:00'},
      {id:reviewTask.id, stepOrder:3, stage:3, stepName:'采购主管复核', assignee:'reviewer', decision:null},
    ],
  })
  const pack = { ...review, steps }
  vi.mocked(readAssignedBomRelease).mockResolvedValueOnce({ path:'/assigned', version:6, release:pack, removedItems:[] })
  vi.mocked(listReleasePackages).mockResolvedValueOnce([pack])
  const props = { task:reviewTask, token:'test', username:'reviewer', permissions }
  const assigned = mount(AssignedBomRelease, { props:{ ...props, task:{ ...reviewTask, assignedKind:'release' } }, global })
  const mobile = mount(MobileApproval, { props, global })
  try {
    await flushPromises()
    const skipped = assigned.get('.step-auto-skipped .flow-label')
    expect(skipped.text()).toContain('自动跳过')
    await skipped.trigger('click')
    for (const wrapper of [assigned, mobile]) {
      expect(wrapper.get('[aria-current="step"]').text()).toContain('采购主管复核')
      const history = wrapper === assigned ? wrapper.get('.flow-inspection').text()
        : wrapper.findAll('details').find(item => item.text().includes('审批流程与记录'))!.text()
      expect(history).toContain('主设审核')
      expect(history).toContain(reason)
      expect(history).toContain('15:22')
      expect(history.split(reason)).toHaveLength(2)
      expect(history).not.toContain('处理意见：' + reason)
    }
  } finally { assigned.unmount(); mobile.unmount() }
})

it('桌面与移动共用的被指派审批页展示三类物料和受控版本，退回须有意见，提交携带单据版本', async () => {
  const path = '/api/assigned-approvals/release/outside/approval'
  vi.mocked(readAssignedBomRelease).mockResolvedValueOnce({ path, version: 6, release: review, removedItems: [] })
  const wrapper = mount(AssignedBomRelease, { props: { task: { ...reviewTask, assignedKind: 'release' }, token: 'test', username: 'reviewer' }, global })
  try {
    await flushPromises()
    for (const text of ['A001', 'NT-03', 'V12', 'E001']) expect(wrapper.text()).toContain(text)
    expect(wrapper.text()).not.toContain('编辑草稿')
    const reject = wrapper.findAll('button').find(b => b.text() === '退回')!
    await reject.trigger('click')
    expect(wrapper.text()).toContain('请填写退回原因')
    expect(requestJson).toHaveBeenCalledOnce()
    expect(requestJson).toHaveBeenCalledWith('/api/release-review-progress/approval', expect.anything(), 'test', 8000, expect.any(String))
    await wrapper.get('.release-workspace__actions textarea[aria-label="审批意见"]').setValue('请核对购买数量')
    await reject.trigger('click')
    await flushPromises()
    expect(requestJson).toHaveBeenCalledWith(path + '/decision', {
      method: 'POST', body: JSON.stringify({ version: 6, approve: false, comment: '请核对购买数量' }),
    }, 'test')
    expect(wrapper.emitted('done')).toHaveLength(1)
  } finally { wrapper.unmount() }
})

it('移动审批无完整清单时隐藏操作，正常清单退回要求意见，失败重试保留意见', async () => {
  vi.mocked(listReleasePackages).mockResolvedValueOnce([{ ...review, plannedOutsidePurchase: purchase }])
    .mockResolvedValueOnce([review])
  const props = { task: reviewTask, token: 'test', username: 'reviewer', permissions }
  const partial = mount(MobileApproval, { props, global })
  try {
    await flushPromises()
    expect(partial.text()).toContain('仅显示有权查看的物料')
    expect(partial.find('.mobile-approval-actions').exists()).toBe(false)
  } finally { partial.unmount() }
  const wrapper = mount(MobileApproval, { props, global })
  try {
    await flushPromises()
    const reject = wrapper.findAll('button').find(b => b.text() === '退回修改')!
    await reject.trigger('click')
    expect(decideApproval).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('退回时请填写处理意见')
    await wrapper.get('[aria-label="审批处理意见"]').setValue('核对用量')
    vi.mocked(decideApproval).mockRejectedValueOnce(new Error('NetworkError'))
    await reject.trigger('click')
    await flushPromises()
    expect(wrapper.emitted('done')).toBeUndefined()
    expect(wrapper.text()).not.toContain('NetworkError')
    await reject.trigger('click')
    await flushPromises()
    expect(decideApproval).toHaveBeenLastCalledWith(reviewTask.id, 'Rejected', '核对用量', 'test', undefined)
    expect(wrapper.emitted('done')).toHaveLength(1)
  } finally { wrapper.unmount() }
})
