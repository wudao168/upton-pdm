import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ProjectProducts from '../src/components/ProjectProducts.vue'
import { productError, productFilterOptions } from '../src/projectProducts'
import ProjectApplications from '../src/components/ProjectApplications.vue'
import * as api from '../src/api'
import { copyPresalesItems, presalesFileDragType, type ProjectApplication, type ProjectApplicationDetail, type ProjectApplicationView } from '../src/projectApplications'
import ProjectPresalesChecklist from '../src/components/ProjectPresalesChecklist.vue'
import { budgetCategories } from '../src/projectBudget'
import ProjectApplicationBudget from '../src/components/ProjectApplicationBudget.vue'
import ProjectApplicationSettlement from '../src/components/ProjectApplicationSettlement.vue'
import QuantityInputNumber from '../src/components/QuantityInputNumber.vue'

vi.mock('../src/api', () => ({
  PdmApiError: class extends Error {}, readProjectApplications: vi.fn(), readProjectApplication: vi.fn(),
  saveProductCategories: vi.fn(), saveProjectApplication: vi.fn(), actProjectApplication: vi.fn(), approveProjectApplication: vi.fn(), supplementProjectApplicationContract: vi.fn(),
  uploadProjectApplicationPresalesFile: vi.fn(), cancelProjectApplicationPresalesUpload: vi.fn(),
  saveProjectApplicationPresales: vi.fn(), supplementProjectApplicationPresales: vi.fn(), downloadProjectApplicationPresalesFile: vi.fn(),
}))

const app: ProjectApplication = { id: 'app-1', number: 'LX20261019-001', companyId: 'company', applicant: 'assistant', applicantName: '销售助理甲', status: '待审批', revision: 1, canApprove: true,
  data: { canViewBudget: true, canEditBudget: true, requiresBudget: true, input: { customerId: null, customerName: '新客户', projectName: '提前启动设备', orderDate: null, deliveryDate: '2026-12-30', salesUsername: 'sales', presalesUsernames: ['pre1', 'pre2'], remarks: '合同待签', isSpecial: true,
    budgetAmounts: Object.fromEntries(budgetCategories.map(category => [category.key, 0])) },
    salesName: '销售甲', presalesPeople: [{ username: 'pre1', displayName: '售前甲' }, { username: 'pre2', displayName: '售前乙' }] },
  rowVersion: 1, createdAt: '2026-10-19T02:00:00Z', updatedAt: '2026-10-19T02:00:00Z', projectId: null, projectCode: null }
const view: ProjectApplicationView = { canViewBudget: true, canEditBudget: true, requiresBudget: true, applications: [app], canApply: true, canApprove: true, people: [{ username: 'sales', displayName: '销售甲' }, { username: 'sales2', displayName: '销售乙' }, { username: 'pre3', displayName: '售前丙' }, ...app.data.presalesPeople],
  customers: [{ id: 'customer-1', code: 'C001', name: '正式客户', isActive: true, sourceSystem: 'u9c' }],
  numberingOptions: { organizations: [], projectTypes: [{ code: 'P', name: '标准项目', isActive: true }], equipmentTypes: [{ code: 2, name: '设备', isActive: true }] } }
const detail: ProjectApplicationDetail = { application: app, canEdit: true, canWithdraw: true, canApprove: true,
  history: [{ id: 'event-1', revision: 1, action: '提交申请', actor: 'assistant', actorName: '销售助理甲', at: app.createdAt, data: app.data, comment: null, approval: null, projectId: null, projectCode: null }] }
const wrappers: ReturnType<typeof mount>[] = []
function render(currentUsername = 'planner') { const wrapper = mount(ProjectApplications, { props: { token: 'token', active: true, currentUsername }, attachTo: document.body, global: { plugins: [ElementPlus], stubs: { ElDialog: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /><slot name="footer" /></div>' } } } }); wrappers.push(wrapper); return wrapper }

async function reviewPresales(wrapper: ReturnType<typeof render>) {
  await wrapper.get('#tab-presales').trigger('click')
  wrapper.findAllComponents(ProjectProducts).find(component => component.props('editable'))!.vm.$emit('update:modelValue',
    [{ id:'product1', name:'阀体', categoryId:'valve', model:'', tags:['气密检测'] }])
  const editor = wrapper.findAllComponents(ProjectPresalesChecklist).find(component => component.props('editable'))!
  editor.vm.$emit('update:modelValue', copyPresalesItems().map(item => ({ ...item, status: 'notApplicable', note: '测试不需要此项' })))
  await flushPromises()
  const review = wrapper.findAll('.el-checkbox').find(box => box.text() === '已核对售前资料')!
  await review.get('input').setValue(true)
}

beforeEach(() => {
  vi.resetAllMocks()
  vi.mocked(api.readProjectApplications).mockResolvedValue(structuredClone(view))
  vi.mocked(api.readProjectApplication).mockResolvedValue(structuredClone(detail))
  vi.mocked(api.saveProjectApplication).mockResolvedValue(structuredClone(app))
})
afterEach(() => { wrappers.forEach(x => x.unmount()); wrappers.length = 0; document.body.innerHTML = '' })

describe('立项申请', () => {
  it('提交时逐行核对名称分类和标签，草稿允许暂缺，型号选填', () => {
    const item = { id:'prod', name:'水泵', model:'', categoryId:'pump', categoryName:'泵', tags:['新能源'] }
    expect(productError([], true)).toContain('至少')
    expect(productError([item], true)).toBe('')
    for (const partial of [{ name:' ' }, { categoryId:null }, { tags:[' '] }, { tags:[] }]) {
      expect(productError([item, { ...item, ...partial }], true)).toContain('第 2 行')
      expect(productError([{ ...item, ...partial }], false)).toBe('')
    }
  })

  it('分类上下移动后取消不保存，保存以当前顺序传递原标识和状态，筛选采用相同顺序', async () => {
    const categories = [{ id:'a', name:'A', enabled:true }, { id:'z', name:'Z', enabled:false }]
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, canManageProductCategories:true, productCatalog:{ revision:5, tags:[], categories } })
    vi.mocked(api.saveProductCategories).mockResolvedValue({ revision:6, tags:[], categories:[categories[1]!,categories[0]!] })
    const wrapper = render()
    await flushPromises()
    const click = async (text: string) => wrapper.findAll('button').find(x => x.text() === text)!.trigger('click')
    await click('产品分类')
    expect(wrapper.get('[aria-label="上移分类 1"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[aria-label="下移分类 2"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="上移分类 2"]').trigger('click')
    expect((wrapper.get('[aria-label="分类名称 1"]').element as HTMLInputElement).value).toBe('Z')
    await wrapper.get('.category-actions').findAll('button').find(x => x.text() === '取消')!.trigger('click')
    expect(api.saveProductCategories).not.toHaveBeenCalled()
    await click('产品分类')
    expect((wrapper.get('[aria-label="分类名称 1"]').element as HTMLInputElement).value).toBe('A')
    await wrapper.get('[aria-label="下移分类 1"]').trigger('click')
    await click('保存分类')
    await flushPromises()
    expect(api.saveProductCategories).toHaveBeenCalledWith({ revision:5, categories:[categories[1],categories[0]] }, 'token')
    const rows = categories.map((c, i) => ({ categoryId:c.id, categoryName:c.name, categoryOrder:1-i, tags:[] }))
    expect(productFilterOptions([{ productFilters:rows } as unknown as import('../src/types').ProjectSummary]).categories).toEqual([['z','Z'],['a','A']])
  })

  it('产品列表位于附件前，默认保留一行并可添加多行，未授权时隐藏分类管理', async () => {
    const wrapper = render('assistant')
    await flushPromises()
    const click = async (text: string) => wrapper.findAll('button').find(x => x.text() === text)!.trigger('click')
    await click('新建申请')
    await wrapper.get('#tab-presales').trigger('click')
    expect(wrapper.find('.application-tab-files > :first-child').text()).toContain('产品信息')
    expect(wrapper.text()).not.toContain('分类管理')
    expect(wrapper.get('.application-products header').text()).toMatch(/已核对售前资料\s*添加产品/)
    expect(wrapper.findAll('.application-tab-files > .el-checkbox')).toHaveLength(0)
    expect(wrapper.findAll('.product-list tbody tr')).toHaveLength(1)
    expect(wrapper.get('[aria-label="删除产品 1"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="产品名称 1"]').setValue('水泵')
    await click('添加产品')
    await wrapper.get('[aria-label="产品名称 2"]').setValue('电磁阀')
    await click('保存草稿')
    await flushPromises()
    expect(vi.mocked(api.saveProjectApplication).mock.calls[0]![1].data.products?.map(row => row.name)).toEqual(['水泵', '电磁阀'])
  })

  it('指定协同人员可在售前资料页补技术协议，保存进入项目归档', async () => {
    const records = copyPresalesItems().map(item => item.key === 'technical-agreement' ? {
      ...item, status: 'pending' as const, responsibleName: '售前甲', note: '等客户签回', dueDate: '2027-01-15',
    } : item)
    const approved: ProjectApplicationDetail = { application: {
      ...app, status: '已批准', projectId: 'project-1', projectCode: 'P700001', presalesOnly: true, presalesItems: records,
    }, history: [], canEdit: false, canWithdraw: false, canApprove: false, canSupplementPresales: true }
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, canApply: false, canApprove: false, applications: [approved.application] })
    vi.mocked(api.readProjectApplication).mockResolvedValue(approved)
    const file = new File(['已签技术协议'], '技术协议.txt')
    const uploaded = { id: 'supplement-file', fileName: file.name, length: file.size }
    vi.mocked(api.uploadProjectApplicationPresalesFile).mockResolvedValue(uploaded)
    vi.mocked(api.supplementProjectApplicationPresales).mockResolvedValue({ ...approved, application: {
      ...approved.application, presalesSupplementFiles: [uploaded],
      presalesItems: records.map(item => item.key === 'technical-agreement' ? { ...item, status: 'provided', fileIds: [uploaded.id] } : item),
    } })
    const wrapper = render('pre1'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '查看详情')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('#tab-detail-budget').exists()).toBe(false)
    const technical = () => wrapper.get('[data-presales-key="technical-agreement"]')
    expect(technical().text()).toContain('等客户签回')
    await technical().get('button').trigger('click')
    const picker = wrapper.get('input[aria-label="上传售前资料"]')
    Object.defineProperty(picker.element, 'files', { value: [file] })
    await picker.trigger('change'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '保存并归档')!.trigger('click')
    await flushPromises()
    expect(api.supplementProjectApplicationPresales).toHaveBeenCalledWith(app.id, 'technical-agreement',
      expect.objectContaining({ fileIds: [uploaded.id], expectedRowVersion: app.rowVersion }), 'token')
    expect(technical().text()).toContain('已提供')
    expect(technical().find(`button[aria-label="${file.name}"]`).exists()).toBe(true)
    expect(api.approveProjectApplication).not.toHaveBeenCalled()
  })

  it('待审批从结算预算页签进入修改并保留原申请', async () => {
    const wrapper = render('ASSISTANT')
    await flushPromises()
    await wrapper.findAll('button').find(b => b.text() === '查看详情')!.trigger('click')
    await flushPromises()
    await wrapper.get('#tab-detail-budget').trigger('click')
    await wrapper.findAll('button').find(b => b.text() === '补录结算预算')!.trigger('click')
    await flushPromises()
    expect(wrapper.get('#pane-budget').isVisible()).toBe(true)
    expect(wrapper.text()).toContain('保存修改并重新提交')
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
  })

  it('建项后仅向目标项目导航，保留快照且不提交修改', async () => {
    const saved = structuredClone(detail)
    Object.assign(saved.application, { status: '待补合同', projectId: 'created' })
    saved.canEdit = false
    vi.mocked(api.readProjectApplication).mockResolvedValue(saved)
    const wrapper = render('ASSISTANT')
    const navigate = vi.fn().mockResolvedValue(false)
    await wrapper.setProps({ canOpenProject: () => true, openProject: navigate })
    await flushPromises()
    await wrapper.findAll('button').find(b => b.text() === '查看详情')!.trigger('click')
    await flushPromises()
    for (const [tab, label, target] of [['budget', '进入项目预算', 'budget'], ['presales', '进入售前资料', 'files']]) {
      await wrapper.get('#tab-detail-' + tab).trigger('click')
      await wrapper.findAll('button').find(b => b.text() === label)!.trigger('click')
      expect(navigate).toHaveBeenLastCalledWith('created', target)
    }
    await wrapper.setProps({ canOpenProject: () => false })
    expect(wrapper.text()).not.toContain('进入售前资料')
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
  })

  it('兼有发起和审批资格也不能批准或退回自己的申请，仍可撤回', async () => {
    const wrapper = render('ASSISTANT')
    await flushPromises()
    expect(wrapper.text()).not.toContain('引用并审批')
    await wrapper.findAll('button').find(button => button.text() === '查看详情')!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('本人提交的申请不能自行批准或退回')
    expect(wrapper.text()).not.toContain('引用申请')
    expect(wrapper.text()).not.toContain('退回修改')
    expect(wrapper.find('[aria-label="退回原因"]').exists()).toBe(false)
    vi.mocked(api.actProjectApplication).mockResolvedValue({ ...app, status: '已撤回' })
    await wrapper.findAll('button').find(button => button.text() === '撤回申请')!.trigger('click')
    await flushPromises()
    expect(api.actProjectApplication).toHaveBeenCalledWith(app.id, 'withdraw', expect.objectContaining({ expectedRowVersion: app.rowVersion }), 'token')
    expect(api.approveProjectApplication).not.toHaveBeenCalled()
  })
  it('列表逐单核验，撤销审批权后的详情不再允许操作', async () => {
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, applications: [app, { ...app, id: 'other', canApprove: false }] })
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, canApprove: false })
    const wrapper = render()
    await flushPromises()
    expect(wrapper.findAll('.application-table tbody tr').map(row => row.findAll('button').at(-1)?.text())).toEqual(['引用并审批', '查看详情'])
    await wrapper.findAll('button').find(button => button.text() === '引用并审批')!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).not.toContain('引用申请')
    expect(wrapper.text()).not.toContain('退回修改')
  })
  it('只获发起权限的申请人可以新建并提交，预算字段完全省略', async () => {
    const redacted = { ...view, applications: [], canApprove: false, canViewBudget: false, canEditBudget: false, requiresBudget: false }
    vi.mocked(api.readProjectApplications).mockResolvedValue(redacted)
    const wrapper = render('assistant')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '新建申请')!.trigger('click')
    await flushPromises()
    const selects = wrapper.findAllComponents({ name: 'ElSelect' })
    expect(selects[0]!.props('modelValue')).toBe('')
    expect(selects[2]!.props('modelValue')).toEqual([])
    selects[0]!.vm.$emit('update:modelValue', '新客户')
    selects[1]!.vm.$emit('update:modelValue', 'sales')
    wrapper.getComponent({ name: 'ElRadioGroup' }).vm.$emit('update:modelValue', true)
    await wrapper.get('[aria-label="项目名称"]').setValue('无需预算即可提交')
    await wrapper.get('[aria-label="交货日期"]').setValue('2027-01-20')
    expect(wrapper.findComponent(ProjectApplicationBudget).exists()).toBe(false)
    const product = wrapper.findAllComponents(ProjectProducts).find(component => component.props('editable'))!
    const submit = () => wrapper.findAll('button').find(button => button.text() === '提交申请')!.trigger('click')
    const output = { id:'test', name:'泵体', model:'', categoryName:'', categoryId:'pump', tags:['测试'] }
    for (const row of [{ ...output, name:'' }, { ...output, categoryId:null }, { ...output, tags:[] }]) {
      product.vm.$emit('update:modelValue', [output,row])
      await submit()
      await flushPromises()
      expect(wrapper.get('#tab-presales').attributes('aria-selected')).toBe('true')
      expect(api.saveProjectApplication).not.toHaveBeenCalled()
    }
    await reviewPresales(wrapper)
    await submit()
    await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith(undefined,
      expect.objectContaining({ submit: true, data: expect.objectContaining({ presalesUsernames: [] }) }), 'token')
    expect(vi.mocked(api.saveProjectApplication).mock.calls[0]![1].data).not.toHaveProperty('budgetAmounts')
  })
  it.each([
    ['assistant', true, true], ['planner', true, false], ['assistant', false, false],
  ] as const)('待补合同仅向仍有发起权的原申请人开放，账号 %s，发起权限 %s', async (account, canApply, allowed) => {
    const contract = { number: 'HT-1', details: '完整的在途合同' }
    const pending = { ...structuredClone(app), contract, status: '待补合同', canApprove: false, projectId: 'project-1' }
    Object.assign(pending.data, { canViewBudget: false, canEditBudget: false, requiresBudget: false })
    pending.data.input.budgetAmounts = null
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, applications: [pending], canApply, canViewBudget: false, canEditBudget: false })
    vi.mocked(api.readProjectApplication).mockResolvedValue({
      application: pending, canSupplementContract: true, canApprove: false, canEdit: false, canWithdraw: false,
      history: [{ ...detail.history[0]!, data: pending.data, approvedData: pending.data }],
    })
    vi.mocked(api.supplementProjectApplicationContract).mockResolvedValue({ ...pending, status: '已批准' })
    const wrapper = render(account)
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '查看详情')!.trigger('click')
    await flushPromises()
    expect(wrapper.findComponent(ProjectApplicationBudget).exists()).toBe(false)
    const form = wrapper.find('[aria-label="待补合同资料"] form')
    expect(form.exists()).toBe(allowed)
    if (allowed) {
      await form.trigger('submit')
      await flushPromises()
      expect(api.supplementProjectApplicationContract).toHaveBeenCalledWith(app.id, {
        expectedRowVersion: 1, contract: { ...contract, groups: null },
      }, 'token')
    } else expect(api.supplementProjectApplicationContract).not.toHaveBeenCalled()
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
  })
  it('售前文件统一上传，拖入资料项后保存关联并保留确认状态', async () => {
    const keep = new File(['测试资料'], '售前资料.txt', { type: 'text/plain' })
    const remove = new File(['临时资料'], '临时资料.txt', { type: 'text/plain' })
    vi.mocked(api.uploadProjectApplicationPresalesFile)
      .mockResolvedValueOnce({ id: 'keep', fileName: keep.name, length: keep.size })
      .mockResolvedValueOnce({ id: 'remove', fileName: remove.name, length: remove.size })
    vi.mocked(api.cancelProjectApplicationPresalesUpload).mockResolvedValue(undefined)

    const wrapper = render()
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '新建申请')!.trigger('click')
    const picker = wrapper.get<HTMLInputElement>('input[aria-label="上传售前资料"]')
    const openPicker = vi.spyOn(picker.element, 'click')
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('立项信息')
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '售前资料')!.trigger('click')
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('售前资料')
    await wrapper.findAll('button').find(button => button.text() === '上传文件')!.trigger('click')
    expect(openPicker).toHaveBeenCalledOnce()
    Object.defineProperty(picker.element, 'files', { value: [keep, remove] })
    await picker.trigger('change')
    await flushPromises()
    expect(api.uploadProjectApplicationPresalesFile).toHaveBeenCalledTimes(2)
    const inbox = wrapper.get('[aria-label="待分类文件"]')
    expect(inbox.find(`button[aria-label="${keep.name}"]`).exists()).toBe(true)
    expect(inbox.find(`button[aria-label="${remove.name}"]`).exists()).toBe(true)
    expect(api.saveProjectApplication).not.toHaveBeenCalled()

    const checklist = wrapper.get('[data-presales-key="technical-agreement"]')
    const data = new Map<string, string>()
    const dataTransfer = {
      types: [presalesFileDragType],
      setData: (type: string, value: string) => data.set(type, value),
      getData: (type: string) => data.get(type) ?? '',
    }
    const tile = (folder: typeof inbox) => folder.get(`button[draggable="true"][aria-label="${keep.name}"]`)
    await tile(inbox).trigger('dragstart', { dataTransfer })
    await checklist.trigger('dragover', { dataTransfer })
    expect(checklist.classes()).toContain('is-file-drop-target')
    await checklist.trigger('drop', { dataTransfer })
    await checklist.trigger('drop', { dataTransfer })
    expect(checklist.classes()).not.toContain('is-file-drop-target')
    expect(checklist.find(`button[aria-label="${keep.name}"]`).exists()).toBe(true)
    expect(inbox.find(`button[aria-label="${keep.name}"]`).exists()).toBe(false)
    const brands = wrapper.get('[data-presales-key="brand-list"]')
    await tile(checklist).trigger('dragstart', { dataTransfer })
    await brands.trigger('drop', { dataTransfer })
    expect(brands.find(`button[aria-label="${keep.name}"]`).exists()).toBe(true)
    expect(checklist.find(`button[aria-label="${keep.name}"]`).exists()).toBe(false)
    await tile(brands).trigger('dragstart', { dataTransfer })
    await inbox.trigger('drop', { dataTransfer })
    await tile(inbox).trigger('dragstart', { dataTransfer })
    await checklist.trigger('drop', { dataTransfer })
    expect(api.uploadProjectApplicationPresalesFile).toHaveBeenCalledTimes(2)

    await inbox.get(`button[aria-label="${remove.name}"]`).trigger('click')
    await wrapper.get(`[aria-label="移除 ${remove.name}"]`).trigger('click')
    await flushPromises()
    expect(api.cancelProjectApplicationPresalesUpload).toHaveBeenCalledWith('remove', 'token', undefined)
    expect(inbox.find(`button[aria-label="${remove.name}"]`).exists()).toBe(false)
    await wrapper.findAll('button').find(button => button.text() === '保存草稿')!.trigger('click')
    await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith(undefined, expect.objectContaining({
      submit: false, presalesFileIds: ['keep'],
      presalesItems: expect.arrayContaining([expect.objectContaining({
        key: 'technical-agreement', status: 'unconfirmed', fileIds: ['keep'],
      })]),
    }), 'token')
    expect(api.cancelProjectApplicationPresalesUpload).toHaveBeenCalledTimes(1)
  })

  it('切换页签保留输入，校验失败时返回待填写的页签', async () => {
    const wrapper = render()
    await flushPromises()
    const tab = (label: string) => wrapper.findAll('[role="tab"]').find(item => item.text() === label)!
    await wrapper.findAll('button').find(button => button.text() === '新建申请')!.trigger('click')
    expect(wrapper.findAll('[role="tab"]').map(item => item.text())).toEqual(['立项信息', '结算预算', '售前资料'])
    await wrapper.get('[aria-label="项目名称"]').setValue('待立项项目')
    await tab('结算预算').trigger('click')
    expect(wrapper.findComponent(ProjectApplicationSettlement).isVisible()).toBe(true)
    expect(wrapper.get('.application-create-form').isVisible()).toBe(false)
    await tab('售前资料').trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '提交申请')!.trigger('click')
    expect(tab('立项信息').attributes('aria-selected')).toBe('true')
    expect(wrapper.get<HTMLInputElement>('[aria-label="项目名称"]').element.value).toBe('待立项项目')
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
  })

  it('详情分页展示原申请、最终建项预算和售前资料，重新打开回到立项信息', async () => {
    const approved = structuredClone(detail)
    approved.application.status = '已批准'
    approved.application.presalesFiles = [{ id: 'part', fileName: '横梁3.SLDPRT', length: 1024 }]
    approved.history[0]!.approvedData = structuredClone(approved.application.data)
    approved.canApprove = false
    vi.mocked(api.readProjectApplication).mockResolvedValue(approved)
    const wrapper = render()
    await flushPromises()
    const open = () => wrapper.findAll('button').find(button => button.text() === '引用并审批')!.trigger('click')
    await open()
    await flushPromises()
    const tabs = () => wrapper.get('.application-detail-tabs')
    expect(tabs().findAll('[role="tab"]').map(tab => tab.text())).toEqual(['立项信息', '结算预算', '售前资料'])
    expect(tabs().get('#pane-detail-info').isVisible()).toBe(true)
    expect(tabs().get('.application-history').isVisible()).toBe(true)
    expect(tabs().get('[aria-label="最终建项资料"]').find('.application-budget').exists()).toBe(false)
    await tabs().get('#tab-detail-budget').trigger('click')
    expect(tabs().get('[aria-label="原申请结算预算"]').isVisible()).toBe(true)
    expect(tabs().get('[aria-label="最终建项结算预算"]').isVisible()).toBe(true)
    await tabs().get('#tab-detail-presales').trigger('click')
    const attachment = tabs().get('button[aria-label="横梁3.SLDPRT"]')
    expect(attachment.attributes('draggable')).not.toBe('true')
    await attachment.trigger('click')
    expect(api.downloadProjectApplicationPresalesFile).toHaveBeenCalledWith(app.id, approved.application.presalesFiles[0], 'token')
    expect(tabs().get('#pane-detail-budget').isVisible()).toBe(false)
    await wrapper.findAll('button').find(button => button.text() === '关闭')!.trigger('click')
    await open()
    await flushPromises()
    expect(tabs().get('#tab-detail-info').attributes('aria-selected')).toBe('true')
  })

  it('取消售前上传时中止余下文件，保留已完成的资料', async () => {
    const first = new File(['资料'], '完成.txt')
    const second = new File(['资料'], '取消.txt')
    vi.mocked(api.uploadProjectApplicationPresalesFile)
      .mockResolvedValueOnce({ id: 'first', fileName: first.name, length: first.size })
      .mockImplementationOnce((_file, _token, progress, signal) => new Promise((_, reject) => {
        progress?.(48)
        signal?.addEventListener('abort', () => reject(signal.reason), { once: true })
      }))
    const wrapper = render()
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '新建申请')!.trigger('click')
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '售前资料')!.trigger('click')
    const picker = wrapper.get<HTMLInputElement>('input[aria-label="上传售前资料"]')
    Object.defineProperty(picker.element, 'files', { value: [first, second, new File(['资料'], '待传.txt')] })
    await picker.trigger('change')
    await flushPromises()
    expect(wrapper.get('[role="progressbar"]').attributes('aria-valuenow')).toBe('48')
    await wrapper.get('[aria-label="取消上传"]').trigger('click')
    await flushPromises()
    expect(api.uploadProjectApplicationPresalesFile).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(false)
    expect(wrapper.get('[aria-label="待分类文件"]').find(`button[aria-label="${first.name}"]`).exists()).toBe(true)
  })

  it('无预算权限时隐藏录入及历史金额，仍可提交完整业务资料', async () => {
    const redacted = structuredClone(app)
    redacted.data.canViewBudget = false
    redacted.data.canEditBudget = false
    redacted.data.requiresBudget = false
    redacted.data.input.budgetAmounts = null
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, canApprove: false, canViewBudget: false, canEditBudget: false, requiresBudget: false, applications: [redacted] })
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, application: redacted, history: [{ ...detail.history[0]!, data: redacted.data }] })
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '查看详情')!.trigger('click'); await flushPromises()
    expect(wrapper.find('[aria-label="立项预算"]').exists()).toBe(false)
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    expect(wrapper.text()).toContain('当前账号无立项预算查看权限')
    expect(wrapper.findAllComponents({ name: 'ProjectApplicationBudget' })).toHaveLength(0)
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '保存修改并重新提交')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ submit: true }), 'token')
    expect(vi.mocked(api.saveProjectApplication).mock.calls[0]![1].data).not.toHaveProperty('budgetAmounts')
  })
  it('预算查看授权在新建和修改界面只读，保存草稿或提交都省略预算金额', async () => {
    const visible = structuredClone(app)
    visible.status = '草稿'
    Object.assign(visible.data, { canEditBudget: false, requiresBudget: false })
    visible.data.input.budgetAmounts = { Standard: 232.5 }
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, canEditBudget: false, requiresBudget: false, applications: [visible] })
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, application: visible, canApprove: false })
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '新建申请')!.trigger('click')
    expect(wrapper.findComponent(ProjectApplicationBudget).props('readonly')).toBe(true)
    await wrapper.findAll('button').find(x => x.text() === '保存草稿')!.trigger('click'); await flushPromises()
    expect(vi.mocked(api.saveProjectApplication).mock.calls[0]![1].data).not.toHaveProperty('budgetAmounts')
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    const budget = wrapper.findComponent(ProjectApplicationBudget)
    expect(budget.props('readonly')).toBe(true)
    expect(budget.get('.application-budget__total').text()).toContain('232.50')
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '提交申请')!.trigger('click'); await flushPromises()
    expect(vi.mocked(api.saveProjectApplication).mock.calls[1]?.[1].data).not.toHaveProperty('budgetAmounts')
    expect(visible.data.input.budgetAmounts).toEqual({ Standard: 232.5 })
  })
  it('可审批且只能查看预算时展示已存预算，批准不发送预算字段', async () => {
    const visible = structuredClone(app)
    Object.assign(visible.data, { canEditBudget: false, requiresBudget: false })
    visible.data.input.budgetAmounts = { Standard: 198.25 }
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, application: visible })
    vi.mocked(api.approveProjectApplication).mockResolvedValue({ ...visible, status: '已批准' })
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用申请')!.trigger('click'); await flushPromises()
    const budget = wrapper.findAllComponents(ProjectApplicationBudget).find(x => x.element.closest('[aria-label="审批结算预算"]'))!
    expect(budget.props('readonly')).toBe(true)
    expect(budget.get('.application-budget__total').text()).toContain('198.25')
    wrapper.getComponent({ name: 'ElSelect' }).vm.$emit('update:modelValue', 'customer-1')
    await wrapper.findAll('button').find(x => x.text() === '批准创建')!.trigger('click'); await flushPromises()
    expect(api.approveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ customerId: 'customer-1' }), 'token')
    expect(vi.mocked(api.approveProjectApplication).mock.calls[0]![1].projectData).not.toHaveProperty('budgetAmounts')
  })
  it('预算可编辑且未要求填齐时允许提交部分预算', async () => {
    const editable = structuredClone(app)
    editable.data.requiresBudget = false
    editable.data.input.budgetAmounts = { Standard: 158.75 }
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, application: editable })
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    expect(wrapper.findComponent(ProjectApplicationBudget).props('readonly')).toBe(false)
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '保存修改并重新提交')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ submit: true,
      data: expect.objectContaining({ budgetAmounts: expect.objectContaining({ Standard: 158.75, MechanicalDesign: null }) }) }), 'token')
  })
  it('切换会话时关闭原预算表单并忽略上一会话正在读取的详情', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '新建申请')!.trigger('click')
    expect(wrapper.findComponent(ProjectApplicationBudget).exists()).toBe(true)
    let resolvePrevious!: (value: ProjectApplicationDetail) => void
    vi.mocked(api.readProjectApplication).mockImplementationOnce(() => new Promise(resolve => { resolvePrevious = resolve }))
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click')
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...view, canViewBudget: false, canEditBudget: false, requiresBudget: false, applications: [] })
    await wrapper.setProps({ token: 'new-token' })
    resolvePrevious(detail)
    await flushPromises()
    expect(wrapper.findComponent(ProjectApplicationBudget).exists()).toBe(false)
    expect(wrapper.text()).not.toContain('原申请资料')
  })
  it('半填结算可存草稿并重新编辑，补齐后才允许提交且保留原快照', async () => {
    const draft = structuredClone(app)
    draft.status = '草稿'
    draft.data.input.settlementLines = [{ content: '合同设备', unit: '项', quantity: 2, unitPrice: null, note: null }]
    vi.mocked(api.readProjectApplications).mockResolvedValue({ ...structuredClone(view), applications: [draft] })
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...structuredClone(detail), application: draft, canApprove: false, canWithdraw: false })
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '查看详情')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    const editor = () => wrapper.findAllComponents(ProjectApplicationSettlement).find(component => !component.props('readonly'))!
    expect(editor().props('modelValue')).toEqual(draft.data.input.settlementLines)
    await wrapper.findAll('button').find(x => x.text() === '提交申请')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
    await wrapper.findAll('button').find(x => x.text() === '保存草稿')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ submit: false, data: expect.objectContaining({ settlementLines: draft.data.input.settlementLines }) }), 'token')
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    editor().vm.$emit('update:modelValue', [{ ...draft.data.input.settlementLines![0]!, unitPrice: 100.25 }]); await flushPromises()
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '提交申请')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenLastCalledWith('app-1', expect.objectContaining({ submit: true, data: expect.objectContaining({ settlementLines: [expect.objectContaining({ quantity: 2, unitPrice: 100.25 })] }) }), 'token')
    expect(draft.data.input.settlementLines![0]!.unitPrice).toBeNull()
  })
  it('预算草稿可留空，提交须补齐，输入不会改写原申请快照', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    const inputs = wrapper.findAllComponents({ name: 'ElInputNumber' }).filter(input => input.element.closest('.application-budget'))
    expect(inputs).toHaveLength(11)
    inputs[0]!.vm.$emit('update:modelValue', null)
    await wrapper.findAll('button').find(x => x.text() === '保存修改并重新提交')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).not.toHaveBeenCalled()
    inputs[0]!.vm.$emit('update:modelValue', 100.25)
    await flushPromises()
    inputs[6]!.vm.$emit('update:modelValue', 200.5)
    await flushPromises()
    expect(wrapper.get('.application-tab-budget .application-budget__total').text()).toContain('300.75')
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '保存修改并重新提交')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ data: expect.objectContaining({ budgetAmounts: expect.objectContaining({ Standard: 100.25, MechanicalDesign: 200.5 }) }) }), 'token')
    expect(app.data.input.budgetAmounts!.Standard).toBe(0)
  })
  it('展示特殊立项、空订单日期及可筛选列表', async () => {
    const wrapper = render(); await flushPromises()
    expect(wrapper.get('.application-table').text()).toContain('特殊立项')
    const customer = wrapper.get('.application-table tbody tr td:nth-child(3)')
    expect(customer.text()).toBe('新客户')
    expect(customer.get('.pdm-company-name .pdm-person-initial').attributes('data-initial')).toBe('新')
    expect(wrapper.get('.application-table').text()).toContain('未填写')
    await wrapper.get('[aria-label="搜索立项申请"]').setValue('不匹配')
    expect(wrapper.get('.application-table').text()).toContain('没有符合条件的申请')
  })
  it('申请表支持特殊立项、多位售前工程师及空订单日期提交', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '新建申请')!.trigger('click'); await flushPromises()
    const selects = wrapper.findAllComponents({ name: 'ElSelect' })
    selects[0]!.vm.$emit('update:modelValue', '新客户')
    selects[1]!.vm.$emit('update:modelValue', 'sales')
    selects[2]!.vm.$emit('update:modelValue', ['pre1', 'pre2'])
    wrapper.findComponent({ name: 'ElRadioGroup' }).vm.$emit('update:modelValue', true)
    await wrapper.get('[aria-label="项目名称"]').setValue('提前启动设备')
    await wrapper.get('[aria-label="主项目 1名称"]').setValue('合同所列设备')
    await wrapper.get('[aria-label="交货日期"]').setValue('2026-12-30')
    for (const input of wrapper.findAllComponents({ name: 'ElInputNumber' }).filter(input => input.element.closest('.application-budget'))) { input.vm.$emit('update:modelValue', 0); await flushPromises() }
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '提交申请')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith(undefined, expect.objectContaining({ submit: true, data: expect.objectContaining({ projectName: '提前启动设备', isSpecial: true, orderDate: null, presalesUsernames: ['pre1', 'pre2'] }) }), 'token')
    expect(wrapper.text()).toContain('原申请资料')
  })
  it('审批引用原资料，未关联正式客户时阻止建项，已选后发送版本号', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    expect(wrapper.text()).toContain('售前甲、售前乙')
    await wrapper.get('#tab-detail-presales').trigger('click')
    const reference = wrapper.findAll('button').find(x => x.text() === '引用申请')!
    expect(reference.attributes('data-pdm-primary')).toBeDefined()
    expect(reference.element.nextElementSibling?.textContent).toBe('关闭')
    expect(reference.element.nextElementSibling?.classList.contains('pdm-danger-action')).toBe(true)
    await reference.trigger('click'); await flushPromises()
    expect(wrapper.get('#tab-detail-info').attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[aria-label="审批项目名称"]').isVisible()).toBe(true)
    await wrapper.get('#tab-detail-presales').trigger('click')
    await wrapper.findAll('button').find(x => x.text() === '批准创建')!.trigger('click')
    expect(api.approveProjectApplication).not.toHaveBeenCalled()
    expect(wrapper.get('#tab-detail-info').attributes('aria-selected')).toBe('true')
    wrapper.getComponent({ name: 'ElSelect' }).vm.$emit('update:modelValue', 'customer-1')
    vi.mocked(api.approveProjectApplication).mockResolvedValue({ ...app, status: '已批准', projectId: 'project-1', projectCode: 'P700001' })
    await wrapper.findAll('button').find(x => x.text() === '批准创建')!.trigger('click'); await flushPromises()
    expect(api.approveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ expectedRowVersion: 1, customerId: 'customer-1' }), 'token')
  })
  it('退回必须填写原因，历史内容保持展示', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '退回修改')!.trigger('click')
    expect(api.actProjectApplication).not.toHaveBeenCalled()
    await wrapper.get('[aria-label="退回原因"]').setValue('请确认交期')
    vi.mocked(api.actProjectApplication).mockResolvedValue({ ...app, status: '已退回', rowVersion: 2 })
    await wrapper.findAll('button').find(x => x.text() === '退回修改')!.trigger('click'); await flushPromises()
    expect(api.actProjectApplication).toHaveBeenCalledWith('app-1', 'return', { expectedRowVersion: 1, comment: '请确认交期' }, 'token')
    expect(wrapper.get('.application-history').text()).toContain('提交申请')
  })
  it('申请人可直接修改待审批资料并生成新的提交版本', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '修改申请')!.trigger('click'); await flushPromises()
    expect(wrapper.findAll('button').some(x => x.text() === '保存草稿')).toBe(false)
    await wrapper.get('[aria-label="项目名称"]').setValue('申请人修改后的项目')
    await wrapper.get('[aria-label="交货日期"]').setValue('2027-01-20')
    await reviewPresales(wrapper)
    await wrapper.findAll('button').find(x => x.text() === '保存修改并重新提交')!.trigger('click'); await flushPromises()
    expect(api.saveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ expectedRowVersion: 1, submit: true,
      data: expect.objectContaining({ projectName: '申请人修改后的项目', deliveryDate: '2027-01-20', orderDate: null }) }), 'token')
    expect(app.data.input.projectName).toBe('提前启动设备')
  })
  it('引用后可修改项目、日期、人员、备注及立项方式，并单独显示最终快照', async () => {
    const wrapper = render(); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用并审批')!.trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(x => x.text() === '引用申请')!.trigger('click'); await flushPromises()
    await wrapper.get('[aria-label="审批项目名称"]').setValue('审批确认的项目')
    await wrapper.get('[aria-label="审批订单日期"]').setValue('2026-11-01')
    await wrapper.get('[aria-label="审批交货日期"]').setValue('2027-01-20')
    await wrapper.get('[aria-label="审批备注"]').setValue('审批调整后的备注')
    const selects = wrapper.findAllComponents({ name: 'ElSelect' })
    selects[0]!.vm.$emit('update:modelValue', 'customer-1')
    selects[1]!.vm.$emit('update:modelValue', 'sales2')
    selects[2]!.vm.$emit('update:modelValue', ['pre3'])
    wrapper.getComponent({ name: 'ElRadioGroup' }).vm.$emit('update:modelValue', false)
    await wrapper.findAll('button').find(x => x.text() === '批准创建')!.trigger('click'); await flushPromises()
    expect(api.approveProjectApplication).not.toHaveBeenCalled()
    const contract = { number: 'HT-2026-01', details: '',
      groups: [{ main: { name: '合同项目', specification: '设备一套', quantity: 1, remarks: '' }, children: [] }] }
    await wrapper.get('[aria-label="合同编号"]').setValue(contract.number)
    await wrapper.get('[aria-label="主项目 1名称"]').setValue('合同项目')
    await wrapper.get('[aria-label="主项目 1规格"]').setValue('设备一套')
    wrapper.findComponent(QuantityInputNumber).vm.$emit('update:modelValue', 1)
    const finalData = { input: { ...app.data.input, customerId: 'customer-1', customerName: '正式客户', projectName: '审批确认的项目', orderDate: '2026-11-01', deliveryDate: '2027-01-20', salesUsername: 'sales2', presalesUsernames: ['pre3'], remarks: '审批调整后的备注', isSpecial: false, contract },
      salesName: '销售乙', presalesPeople: [{ username: 'pre3', displayName: '售前丙' }] }
    vi.mocked(api.approveProjectApplication).mockResolvedValue({ ...app, status: '已批准', projectId: 'project-1', projectCode: 'P700001' })
    vi.mocked(api.readProjectApplication).mockResolvedValue({ ...detail, application: { ...app, status: '已批准' }, canEdit: false, canApprove: false, canWithdraw: false,
      history: [...detail.history, { ...detail.history[0]!, id: 'approval-event', action: '批准并创建主项目', approvedData: finalData }] })
    await wrapper.findAll('button').find(x => x.text() === '批准创建')!.trigger('click'); await flushPromises()
    expect(api.approveProjectApplication).toHaveBeenCalledWith('app-1', expect.objectContaining({ expectedRowVersion: 1, projectData: expect.objectContaining({ projectName: '审批确认的项目',
      orderDate: '2026-11-01', deliveryDate: '2027-01-20', salesUsername: 'sales2', presalesUsernames: ['pre3'], remarks: '审批调整后的备注', isSpecial: false, contract }) }), 'token')
    expect(wrapper.get('[aria-label="最终建项资料"]').text()).toContain('审批确认的项目')
    expect(wrapper.get('[aria-label="最终建项资料"]').text()).toContain('销售乙')
    expect(wrapper.get('.application-history details').text()).toContain('提前启动设备')
    expect(wrapper.findAll('button').some(x => x.text() === '修改申请')).toBe(false)
  })
})
