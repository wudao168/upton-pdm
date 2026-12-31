import { config, flushPromises, mount } from '@vue/test-utils'
import { ElMessage } from '../src/statusMessage'
import { ElDropdown, ElMessageBox } from 'element-plus'
import ElementPlus from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshMaterialStockPlans, setMaterialStockContext } from '../src/materialStockPlans'
import { computed, reactive, ref } from 'vue'
import { projectCenterAccessKey, projectCenterSchema } from '../src/projectCenterAccess'
import BomManager from '../src/components/BomManager.vue'
import type { BomGenerationResult, BomItem, BomVersion, DocumentNode, DocumentVersionSummary, DrawingReviewCandidate, ManagedDocument, MaterialRelationCompleteness, PdmMaterial, ProjectSummary, ReleasePackageSummary } from '../src/types'

it('从图档定位到工作 BOM 的第二页，且不会勾选或保存目标行', async () => {
  const rows = Array.from({ length: 65 }, (_, index) => ({
    id: 'part-' + index, sequence: index + 1, drawingNumber: 'M-' + index, name: '零件 ' + index,
    quantity: 1, unit: '001', revision: 'W1', complete: true, kind: 'NonStandard' as const,
  }))
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: rows, electrical: [],
    declarations: [], pending: false, projectId: 'test-project' }, global: { plugins: [ElementPlus] } })
  try {
    await wrapper.setProps({ requestedComponentBom: { projectId: 'test-project', matches: [{ kind: 'NonStandard', item: rows[63]! }] } })
    await flushPromises()
    const row = wrapper.get('tr[data-component-bom-current]')
    expect(row.text()).toContain(rows[63]!.name)
    expect(row.find('input[type=checkbox]:checked').exists()).toBe(false)
    expect(wrapper.emitted('save')).toBeUndefined()
  } finally { wrapper.unmount() }
})

it('在当前汇总BOM状态显示本次计划外数量，并可查看各次发布记录', async () => {
  const row: BomItem = { id: 'material-1', summaryItemIds: ['material-1', 'material-2'], kind: 'Standard',
    sequence: 1, drawingNumber: 'STD-1', name: '定位件', quantity: 12, unit: '001', revision: 'A', complete: true }
  const latest = { releasePackageId: 'new', packageNumber: 'RP-NEW', publishedAt: '2026-12-07T12:00:00+08:00',
    reason: '丢失补订', publishedQuantity: 1, unitCode: '001' }
  materialApi.requestJson.mockResolvedValueOnce([
    { bomItemId: 'material-1', releases: [latest, { ...latest, releasePackageId: 'old', packageNumber: 'RP-OLD',
      reason: '维修更换', publishedAt: '2026-12-06T12:00:00+08:00', publishedQuantity: null }] },
    { bomItemId: 'material-2', releases: [latest] },
  ])
  const wrapper = mount(BomManager, { props: { standard: [row], nonStandard: [], electrical: [], declarations: [],
    pending: false, token: 'test-token', projectId: 'project', requestedBomKind: 'Standard' } })
  try {
    await flushPromises()
    const badge = wrapper.get('.pdm-bom-planned-outside')
    expect(badge.attributes('aria-label')).toBe('计划外 · 丢失补订 +2 个')
    await badge.trigger('click')
    const details = wrapper.get('[role="dialog"]')
    expect(details.text()).toContain('RP-NEW')
    expect(details.text()).toContain('维修更换 数量待核对 · RP-OLD')
    expect(row.quantity).toBe(12)
  } finally { wrapper.unmount() }
})

it('非标件图档工作版本更新不进入明细状态或异常筛选', async () => {
  const item: BomItem = { id: 'plate', kind: 'NonStandard', sequence: 1, drawingNumber: '', name: '下封板',
    specification: '70003340.M0.04-001', quantity: 2, unit: '001', revision: 'W1', complete: true, sourceDocumentId: 'plate-model' }
  const document: ManagedDocument = { id: 'plate-model', projectId: 'project', drawingNumber: '70003340.M0.04-001',
    fileName: '70003340.M0.04-001.SLDPRT', name: '下封板', kind: 'Part', state: 'Work', revision: 'W2', storedVersionCount: 2 }
  const archived: BomVersion = { id: 'historical-plate', projectId: 'project', kind: 'NonStandard', label: 'N-HISTORY-V01',
    versionNumber: 1, state: 'Released', items: [{ ...item }], createdBy: 'designer', updatedBy: 'designer',
    createdAt: '2026-11-14', updatedAt: '2026-11-14' }
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [item], electrical: [], declarations: [], pending: false,
    editable: false, projectId: 'project', requestedBomKind: 'NonStandard', versions: [archived], documents: [document] } })
  try {
    await flushPromises()
    expect(wrapper.get('.pdm-bom-table').text()).not.toContain('图档已更新')
    expect(wrapper.get('[aria-label="筛选异常类型"]').text()).not.toContain('图档已更新')
    await wrapper.get('[aria-label="选择BOM版本"]').setValue(archived.id)
    expect(wrapper.get('.pdm-bom-table').text()).not.toContain('图档已更新')
    expect(archived.items[0]).toMatchObject({ revision: 'W1', quantity: 2 })
    expect(wrapper.emitted('save')).toBeUndefined()
  } finally { wrapper.unmount() }
})

it('BOM 默认每五分钟保存，提交中或编辑权限撤回时跳过自动保存', async () => {
  const item: BomItem = { id: 'auto-save-default', kind: 'NonStandard', sequence: 1, drawingNumber: 'AUTO-TIMER',
    name: '自动保存测试', specification: 'AUTO-TIMER', material: '钢', quantity: 1, unit: '001', revision: 'W1', complete: true }
  materialApi.listDrawingReviewCandidates.mockResolvedValue([])
  vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [item], electrical: [], declarations: [], pending: false,
    editable: true, projectId: 'project', username: 'timer-test', token: 'test-token', requestedBomKind: 'NonStandard' },
    global: { plugins: [ElementPlus] } })
  try {
    await flushPromises()
    const interval = wrapper.get<HTMLSelectElement>('[aria-label="BOM 自动保存间隔"]')
    expect(interval.element.value).toBe('5')
    await wrapper.get('button[aria-label="编辑备注信息"]').trigger('click')
    const editor = wrapper.get('input[aria-label="内联编辑备注信息"]')
    await editor.setValue('待保存备注')
    await editor.trigger('keydown.enter')
    await vi.advanceTimersByTimeAsync(299_999)
    expect(wrapper.emitted('save')).toBeUndefined()
    await vi.advanceTimersByTimeAsync(1)
    expect(wrapper.emitted('save')).toHaveLength(1)
    await wrapper.setProps({ pending: true })
    await vi.advanceTimersByTimeAsync(300_000)
    expect(wrapper.emitted('save')).toHaveLength(1)
    await wrapper.setProps({ pending: false, operationError: '保存失败，请重试。', editable: false })
    await vi.advanceTimersByTimeAsync(300_000)
    expect(wrapper.emitted('save')).toHaveLength(1)
    expect(wrapper.find('[aria-label="BOM 自动保存间隔"]').exists()).toBe(false)
  } finally {
    wrapper.unmount()
    vi.useRealTimers()
  }
})

it.each([
  { label: '明确服务不可用', retryable: true, manual: false },
  { label: '保存结果未知', retryable: false, manual: false },
  { label: '手工保存失败', retryable: true, manual: true },
])('自动保存区分 $label，最多只重试一次并保留编辑基准', async ({ retryable, manual }) => {
  const item: BomItem = { id: 'auto-save-retry', kind: 'NonStandard', sequence: 1, drawingNumber: 'AUTO-RETRY',
    name: '重试验证', specification: 'AUTO-RETRY', material: '钢', quantity: 1, unit: '001', revision: 'W1', complete: true }
  materialApi.listDrawingReviewCandidates.mockResolvedValue([])
  vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: Object.assign([item], { editBase: 'base-A' }),
    electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', username: 'timer-retry',
    token: 'test-token', requestedBomKind: 'NonStandard' }, global: { plugins: [ElementPlus] } })
  try {
    await flushPromises()
    await wrapper.get('button[aria-label="编辑备注信息"]').trigger('click')
    const editor = wrapper.get('input[aria-label="内联编辑备注信息"]')
    await editor.setValue('保留原编辑')
    await editor.trigger('keydown.enter')
    if (manual) await wrapper.get('.pdm-bom-save-action').trigger('click')
    else await vi.advanceTimersByTimeAsync(300_000)
    expect(wrapper.emitted('save')).toHaveLength(1)
    expect(wrapper.emitted('save')![0]![2]).toBe('base-A')
    const fail = async () => {
      await wrapper.setProps({ pending: true, operationError: '', bomSaveRetryable: false })
      await wrapper.setProps({ pending: false, operationError: retryable ? '保存服务暂不可用，请重试。' : '保存结果尚未确认', bomSaveRetryable: retryable })
      await flushPromises()
    }
    await fail()
    await vi.advanceTimersByTimeAsync(299_999)
    expect(wrapper.emitted('save')).toHaveLength(1)
    await vi.advanceTimersByTimeAsync(1)
    const expected = retryable && !manual ? 2 : 1
    expect(wrapper.emitted('save')).toHaveLength(expected)
    if (expected === 2) {
      expect(wrapper.emitted('save')![1]).toEqual(wrapper.emitted('save')![0])
      await fail()
    }
    await vi.advanceTimersByTimeAsync(600_000)
    expect(wrapper.emitted('save')).toHaveLength(expected)
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toContain('未保存')
    expect(wrapper.get('button[aria-label="编辑备注信息"]').text()).toBe('保留原编辑')
  } finally {
    wrapper.unmount()
    vi.useRealTimers()
  }
})

it('回收站恢复非标件后在当前页刷新审核候选，并忽略更早的请求结果', async () => {
  showDetailedColumns()
  const item: BomItem = { id: 'plate', kind: 'NonStandard', sequence: 1, drawingNumber: '', name: '下封板',
    specification: 'MODEL-OLD', quantity: 2, unit: '001', revision: 'W1', complete: true, sourceDocumentId: 'plate-model' }
  const candidate = { candidateId: item.id, bomItemId: item.id, modelDocumentId: 'plate-model', drawingNumber: 'MODEL-CURRENT',
    name: item.name, bomKinds: ['NonStandard'], modelRevision: 'W1', drawingDocumentId: 'plate-drawing' }
  const unavailable = { ...candidate, state: 'Unavailable', reason: '非标BOM缺少关联2D工程图' }
  const requests = materialApi.listDrawingReviewCandidates
  requests.mockReset().mockResolvedValue([unavailable])
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [item], electrical: [], declarations: [],
    pending: false, projectId: 'project', token: 'test-token', requestedBomKind: 'NonStandard' } })
  try {
    await flushPromises()
    const badge = '.pdm-bom-drawing-review-status'
    expect(wrapper.get(badge).text()).toBe('不可审核')
    let finishEarlier!: (value: unknown) => void
    requests.mockImplementationOnce(() => new Promise(resolve => { finishEarlier = resolve }))
    await wrapper.setProps({ nonStandard: [{ ...item, manuallyExcluded: true }] })
    expect(finishEarlier).toBeDefined()
    requests.mockResolvedValue([{ ...candidate, state: 'Ready' }])
    await wrapper.setProps({ nonStandard: [{ ...item, manuallyExcluded: false }] })
    await flushPromises()
    expect(wrapper.get(badge).text()).toBe('待发起')
    finishEarlier([unavailable])
    await flushPromises()
    expect(wrapper.get(badge).text()).toBe('待发起')
  } finally {
    wrapper.unmount()
    requests.mockReset().mockResolvedValue([])
  }
})

it('移除发布后本轮归零，历史仍可筛选分页且不修改冻结快照', async () => {
  const removed: BomItem[] = Array.from({ length: 35 }, (_, index) => ({ id: 'removed-' + index, kind: 'Standard', sequence: index + 1,
    drawingNumber: 'HISTORY-' + String(index).padStart(2, '0'), name: '历史支座' + index, specification: 'SH12', brand: '测试品牌', quantity: 4, unit: '001', revision: 'W1', complete: true }))
  const kept: BomItem = { ...removed[0]!, id: 'kept', drawingNumber: 'KEPT', name: '保留项', quantity: 1 }
  const version = (number: number, items: BomItem[]): BomVersion => ({ id: 'history-v' + number, projectId: 'project', kind: 'Standard', versionNumber: number, label: 'S-HISTORY-V0' + number,
    state: 'Released', items, createdBy: 'admin', updatedBy: 'admin', createdAt: '2026-11-0' + number, updatedAt: '2026-11-0' + number })
  const first = version(1, [...removed, kept]), second = version(2, [kept])
  const releases: ReleasePackageSummary[] = [first, second].map((v, index) => ({ id: 'history-rp' + index, number: 'RP-HISTORY-' + (index + 1), state: '已发布', scope: index ? 'StandardSupplement' : 'StandardFormal',
    standardBomSnapshot: v.items, nonStandardBomSnapshot: [], electricalBomSnapshot: [], standardBomVersionId: v.id, selectedBomItemIds: [], confirmedRemovedBomItemIds: index ? removed.map(item => item.id!) : [],
    steps: [], workflowVersion: 1, createsManufacturingBaseline: false, locksDocuments: false, wholeSetMultiplier: index ? 1 : 2, createdAt: v.createdAt, publishedAt: v.createdAt }))
  const frozen = JSON.stringify({ first, second, releases })
  const wrapper = mount(BomManager, { props: { standard: [kept], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project',
    requestedBomKind: 'Standard', versions: [second, first], releasePackages: releases } })
  try {
    await flushPromises()
    expect(wrapper.get('.pdm-bom-comparison-summary .is-removed').text()).toBe('已移除 0')
    await wrapper.get('.pdm-bom-comparison-summary .is-history-removed').trigger('click')
    await wrapper.get('[aria-label="BOM明细每页条数"]').setValue('30')
    const table = () => wrapper.get('table[aria-label="历史已移除物料"]')
    expect(table().findAll('tbody tr')).toHaveLength(30)
    expect(table().text()).toContain('RP-HISTORY-2')
    expect(table().get('tbody tr td:nth-child(6)').text()).toBe('8')
    expect(table().findAll('input,button')).toHaveLength(0)
    expect(wrapper.get('[aria-label="BOM明细分页"]').text()).toContain('共 35 条')
    await wrapper.get('[aria-label="BOM明细下一页"]').trigger('click')
    expect(table().findAll('tbody tr')).toHaveLength(5)
    const scope = wrapper.get('[aria-label="移除记录范围"]')
    await scope.findAll('button')[0]!.trigger('click')
    expect(wrapper.get('table[aria-label="本轮已移除物料"]').text()).toContain('当前没有本轮已移除')
    await scope.findAll('button')[1]!.trigger('click')
    expect(table().findAll('tbody tr')).toHaveLength(30)
    await wrapper.get('input[aria-label="搜索BOM物料"]').setValue('HISTORY-00')
    expect(table().findAll('tbody tr')).toHaveLength(1)
    expect(table().text()).toContain('HISTORY-00')
    expect(JSON.stringify({ first, second, releases })).toBe(frozen)
    expect(wrapper.emitted('save')).toBeUndefined()
  } finally { wrapper.unmount() }
})

afterEach(() => setMaterialStockContext(''))

it('空白录入与未匹配草稿显示录入状态，物料匹配后切换展示状态', async () => {
  const oldMatches=materialApi.matchApprovedMaterials.getMockImplementation()
  const material={id:'entry-master',materialCode:'ENTRY-001',name:'匹配物料',kind:'Standard',unitCode:'001',specification:'MODEL',brand:'UPTON',approvalStatus:'Approved'} as PdmMaterial
  materialApi.matchApprovedMaterials.mockResolvedValue([material])
  const wrapper=mount(BomManager,{props:{standard:[],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  try {
    await flushPromises()
    await wrapper.get('tr.is-quick-entry input[aria-label="物料名称"]').setValue('待匹配输入')
    const pending=wrapper.get('tr.is-entry-pending')
    const code=pending.get('input[aria-label="物料编码"]')
    await code.setValue(material.materialCode);await code.trigger('blur');await flushPromises()
    await vi.waitFor(()=>expect(wrapper.find('tr.is-entry-matched').exists()).toBe(true))
    expect((wrapper.get('tr.is-entry-matched input[aria-label="物料名称"]').element as HTMLInputElement).value).toBe(material.name)
    expect(wrapper.find('tr.is-entry-pending').exists()).toBe(false)
    expect(wrapper.find('tr.is-quick-entry').exists()).toBe(true)
    expect(wrapper.emitted('save')).toBeUndefined()
  }finally{
    wrapper.unmount();if(oldMatches)materialApi.matchApprovedMaterials.mockImplementation(oldMatches);else materialApi.matchApprovedMaterials.mockReset()
  }
})

it('输入型号关联已有发布物料后收起录入边框且不修改发布数量', async () => {
  const oldKits=materialApi.listEngineeringKits.getMockImplementation()
  materialApi.listEngineeringKits.mockResolvedValue([])
  const source:BomItem={id:'reuse-published',kind:'Standard',sequence:1,drawingNumber:'REUSE-001',name:'已有物料',specification:'MODEL-REUSE',brand:'UPTON',quantity:4,unit:'001',revision:'W1',complete:true}
  const version:BomVersion={id:'released',projectId:'project',kind:'Standard',versionNumber:1,label:'S-REUSE-V01',state:'Released',items:[source],createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'}
  const wrapper=mount(BomManager,{props:{standard:[source],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard',versions:[version]}})
  try{
    await flushPromises()
    const model=wrapper.get('tr.is-quick-entry input[aria-label="型号"]')
    await model.setValue(source.specification);await model.trigger('blur');await flushPromises()
    await vi.waitFor(()=>expect(wrapper.find('tr.is-entry-matched').exists()).toBe(true))
    expect((wrapper.get('tr.is-entry-matched input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe(source.drawingNumber)
    expect(source.quantity).toBe(4);expect(version.items[0]!.quantity).toBe(4)
    expect(wrapper.emitted('save')).toBeUndefined()
  }finally{wrapper.unmount();if(oldKits)materialApi.listEngineeringKits.mockImplementation(oldKits);else materialApi.listEngineeringKits.mockReset()}
})

it.each([false,true])('已发布物料移除后显示冻结基线明细，回收记录存在：%s', async inRecycle => {
  const removed:BomItem={id:'removed-published',kind:'Standard',sequence:1,drawingNumber:'REMOVED-STD',name:'已发布后删除的物料',specification:'MODEL',brand:'测试品牌',quantity:2,unit:'001',revision:'W1',complete:true}
  const kept:BomItem={...removed,id:'kept',sequence:2,drawingNumber:'KEPT',name:'保留物料',quantity:1}
  const unpublished:BomItem={...removed,id:'removed-draft',drawingNumber:'DRAFT-DELETED',name:'未发布就删除',manuallyExcluded:true,deletedAt:'2026-11-04'}
  const version:BomVersion={id:'released',projectId:'project',kind:'Standard',versionNumber:1,label:'S-TEST-V01',state:'Released',items:[removed,kept],createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'}
  const wrapper=mount(BomManager,{props:{standard:[kept,unpublished,...inRecycle?[{...removed,manuallyExcluded:true,deletedAt:'2026-11-04'}]:[]],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,projectId:'project',requestedBomKind:'Standard',versions:[version]}})
  await flushPromises()
  expect(wrapper.get('.pdm-bom-comparison-summary .is-removed').text()).toBe('已移除 1')
  await wrapper.get('.pdm-bom-comparison-summary .is-removed').trigger('click')
  const table=wrapper.get('table[aria-label="本轮已移除物料"]')
  expect(table.text()).toContain('REMOVED-STD');expect(table.text()).toContain('测试品牌');expect(table.text()).toContain('S-TEST-V01')
  expect(table.text()).not.toContain('DRAFT-DELETED')
  expect(table.get('tbody tr td:nth-child(6)').text()).toBe('2')
  expect(table.findAll('input,button')).toHaveLength(0)
  expect(wrapper.findAll('button').some(button=>button.text()===`回收站 ${inRecycle?2:1}`)).toBe(true)
  expect(wrapper.emitted('save')).toBeUndefined()
  expect(version.items).toEqual([removed,kept])
  wrapper.unmount()
})

it('历史删除不重复计入新发布基线的已移除，并说明回收站入口', async () => {
  const old:BomItem={id:'historical-deleted',kind:'Standard',sequence:1,drawingNumber:'OLD-DELETED',name:'历史删除',quantity:1,unit:'001',revision:'W1',complete:true}
  const kept:BomItem={...old,id:'kept',drawingNumber:'KEPT',name:'当前物料'}
  const version=(number:number,items:BomItem[]):BomVersion=>({id:'version-'+number,projectId:'project',kind:'Standard',versionNumber:number,label:'S-TEST-V0'+number,state:'Released',items,createdBy:'admin',createdAt:'2026-11-0'+number,updatedBy:'admin',updatedAt:'2026-11-0'+number})
  const wrapper=mount(BomManager,{props:{standard:[kept,{...old,manuallyExcluded:true}],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,requestedBomKind:'Standard',versions:[version(2,[kept]),version(1,[kept,old])]}})
  await flushPromises()
  const removed=wrapper.get('.pdm-bom-comparison-summary .is-removed')
  expect(removed.text()).toBe('已移除 0');expect(removed.attributes('title')).toContain('S-TEST-V02')
  await removed.trigger('click')
  const table=wrapper.get('table[aria-label="本轮已移除物料"]')
  expect(table.text()).toContain('已发布的移除记录请切换到历史已移除')
  expect(table.text()).not.toContain('OLD-DELETED')
  wrapper.unmount()
})

it('套件分组可独立勾选，删除仅移除当前发布状态分组的整套引用', async () => {
  seedTypedKit()
  const parts=(reference:string,sequence:number):BomItem[]=>[5,2].map((quantity,index)=>({id:reference+'-'+index,kind:'Standard',sequence:sequence+index,
    drawingNumber:'PART-'+index,name:'套件子料'+index,specification:'MODEL-'+index,brand:'UPTON',quantity,unit:'001',revision:'W1',complete:true,
    source:'EngineeringKit',engineeringKitId:'kit-1',engineeringKitReferenceId:reference,engineeringKitRevisionId:'release-1',
    engineeringKitCode:'UKIT-000001',engineeringKitVersionNumber:1,engineeringKitComponentId:'component-'+(index+1)}))
  const old=parts('released-ref',1), added=[...parts('new-ref-1',3),...parts('new-ref-2',5)]
  const version:BomVersion={id:'released',projectId:'project',kind:'Standard',versionNumber:7,label:'S-KIT-V07',state:'Released',items:old,
    createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'}
  const wrapper=mount(BomManager,{props:{standard:[...old,...added],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,
    token:'token',projectId:'project',requestedBomKind:'Standard',versions:[version]}})
  await flushPromises()
  const parents=wrapper.findAll('.pdm-bom-kit-group')
  expect(parents).toHaveLength(2)
  const oldSelection=parents[0]!.get('input[type="checkbox"]'),newSelection=parents[1]!.get('input[type="checkbox"]')
  await newSelection.setValue(true)
  expect((oldSelection.element as HTMLInputElement).checked).toBe(false)
  expect((newSelection.element as HTMLInputElement).checked).toBe(true)
  expect(parents[1]!.get('button[aria-expanded]').attributes('aria-expanded')).toBe('false')
  const confirm=vi.spyOn(ElMessageBox,'confirm').mockRejectedValue('cancel')
  const remove=wrapper.findAll('.pdm-bom-selection-actions button').find(button=>button.text()==='移除套件')!
  expect(remove.attributes('disabled')).toBeUndefined()
  await remove.trigger('click');await flushPromises()
  expect(confirm).toHaveBeenCalledWith(expect.stringContaining('2 个完整套件'),expect.any(String),expect.any(Object))
  expect(wrapper.emitted('save')).toBeUndefined()
  confirm.mockResolvedValue('confirm' as never)
  await remove.trigger('click');await flushPromises()
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  expect(saved.map(row=>row.id).sort()).toEqual(old.map(row=>row.id).sort())
  expect(saved.map(row=>row.quantity)).toEqual(old.map(row=>row.quantity))
  wrapper.unmount();confirm.mockRestore()
})

it('关联主物料的多个组合可联动勾选，取消任一组合时清除主料选择', async () => {
  materialApi.getMaterialRelationCompleteness.mockResolvedValue({projectId:'project',isComplete:true,mainMaterialCount:0,incompleteGroupCount:0,mainMaterials:[]})
  const main:BomItem={id:'group-main',kind:'Standard',sequence:1,drawingNumber:'MOTOR',name:'电机',quantity:3,unit:'001',revision:'W1',complete:true,
    relationAllocations:['A','B'].map((name,index)=>({id:'allocation-'+name,name:'组合'+name,quantity:index+1,revisionId:'recipe',revisionVersion:1,
      groups:[{groupId:'drive',groupName:'驱动器',optionIds:[name],confirmNoAccessory:false,options:[{optionId:name,materialCode:'DRIVE-'+name,materialName:'配件'+name,
        unitCode:'001',quantityMode:'PerMainQuantity',quantityPerSet:1,quantity:index+1}]}]}))}
  const wrapper=mount(BomManager,{props:{standard:[main],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  const parents=wrapper.findAll('.pdm-bom-relation-group')
  expect(parents).toHaveLength(2)
  const first=parents[0]!.get('input[type="checkbox"]'),second=parents[1]!.get('input[type="checkbox"]')
  expect(first.attributes('disabled')).toBeUndefined()
  expect(first.attributes('title')).toContain('全部组合')
  await first.setValue(true)
  expect((second.element as HTMLInputElement).checked).toBe(true)
  await second.setValue(false)
  expect((first.element as HTMLInputElement).checked).toBe(false)
  await wrapper.get('input[aria-label="选择当前分类全部物料"]').setValue(true)
  expect((first.element as HTMLInputElement).checked).toBe(true)
  expect((second.element as HTMLInputElement).checked).toBe(true)
  wrapper.unmount()
})

it('套件内关联主料勾选时联动所属整套子料', async () => {
  seedTypedKit()
  const main:BomItem={id:'kit-related-main',kind:'Standard',sequence:1,drawingNumber:'PART-1',name:'配套主料',quantity:5,unit:'001',revision:'W1',complete:true,
    source:'EngineeringKit',engineeringKitId:'kit-1',engineeringKitReferenceId:'kit-ref',engineeringKitRevisionId:'release-1',engineeringKitCode:'UKIT-000001',
    engineeringKitVersionNumber:1,engineeringKitComponentId:'component-1',
    relationAllocations:[{id:'allocation',name:'组合A',quantity:5,revisionId:'recipe',revisionVersion:1,groups:[]}]}
  const part:BomItem={...main,id:'kit-other-part',sequence:2,drawingNumber:'PART-2',name:'另一子料',quantity:2,engineeringKitComponentId:'component-2',relationAllocations:[]}
  const wrapper=mount(BomManager,{props:{standard:[main,part],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  const selection=wrapper.get('.pdm-bom-relation-group input[type="checkbox"]')
  expect(selection.attributes('title')).toContain('整套套件')
  await selection.setValue(true)
  expect((wrapper.get('.pdm-bom-kit-group:not(.pdm-bom-relation-group) input[type="checkbox"]').element as HTMLInputElement).checked).toBe(true)
  const confirm=vi.spyOn(ElMessageBox,'confirm').mockResolvedValue('confirm' as never)
  await wrapper.findAll('.pdm-bom-selection-actions button').find(button=>button.text()==='移除套件')!.trigger('click');await flushPromises()
  expect(wrapper.emitted('save')![0]![1]).toEqual([])
  wrapper.unmount();confirm.mockRestore()
})

it('同版套件多次引用汇总为一行，整套数量合计且保留每次来源及新增未发布状态', async () => {
  seedTypedKit()
  const base: BomItem={id:'kit-old',kind:'Standard',sequence:1,drawingNumber:'PART-ONE',name:'子料',quantity:5,unit:'001',revision:'W1',complete:true,
    source:'EngineeringKit',engineeringKitId:'kit-1',engineeringKitReferenceId:'ref-old',engineeringKitRevisionId:'release-1',engineeringKitCode:'UKIT-000001',engineeringKitVersionNumber:1,engineeringKitComponentId:'component-1'}
  const items=[{...base,pendingRemoval:false,manuallyExcluded:false},...[1,2,3].map(i=>({...base,id:'kit-new-'+i,sequence:i+1,engineeringKitReferenceId:'ref-new-'+i}))]
  const released={id:'released',projectId:'project',kind:'Standard',versionNumber:7,label:'S-KIT-V07',state:'Released',items:[base],createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'} as BomVersion
  const wrapper=mount(BomManager,{props:{standard:items,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard',versions:[released]}})
  await flushPromises()
  expect(wrapper.findAll('.pdm-bom-kit-group')).toHaveLength(2)
  const parents=wrapper.findAll('.pdm-bom-kit-group');const parent=parents[0]!
  expect(parent.text()).toContain('1 套');expect(parent.text()).toContain('S-KIT-V07');expect(parents[1]!.text()).toContain('3 套');expect(parents[1]!.text()).toContain('未发布')
  expect(wrapper.findAll('.pdm-bom-table tbody tr')[0]!.classes()).toContain('is-quick-entry')
  await expandBomGroups(wrapper)
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(2)
  expect(wrapper.findAll('tr.is-group-child')[0]!.text()).toContain('S-KIT-V07')
  expect(wrapper.findAll('tr.is-group-child')[1]!.text()).toContain('未发布')
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  expect(saved.map(row=>row.engineeringKitReferenceId)).toEqual(items.map(row=>row.engineeringKitReferenceId))
  expect(saved.reduce((sum,row)=>sum+row.quantity,0)).toBe(20)
  wrapper.unmount()
})

it.each(['Standard','Electrical','NonStandard'] as const)('%s新增同料号只合并未发布行，不增加旧发布行数量', async kind => {
  showDetailedColumns()
  materialApi.listDrawingReviewCandidates.mockResolvedValue([])
  materialApi.listEngineeringKits.mockResolvedValue([])
  materialApi.resolveBomMaterialCodes.mockResolvedValue([])
  materialApi.validateBomMaterialCodes.mockResolvedValue([])
  const warning=vi.spyOn(ElMessage,'warning');warning.mockClear()
  const old: BomItem={id:'published-old',kind,sequence:1,drawingNumber:'CODE-OLD',name:'已有物料',specification:'MODEL',material:'钢',surfaceTreatment:'发黑',quantity:1,unit:'001',revision:'W1',complete:true,displayRevision:kind==='NonStandard'?'A':undefined}
  const version={id:'released',projectId:'project',kind,versionNumber:7,label:(kind==='Electrical'?'E':'S')+'-TEST-V07',state:'Released',items:[old],createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'} as BomVersion
  materialApi.matchApprovedMaterials.mockResolvedValue([{id:'master',materialCode:'CODE-OLD',name:old.name,specification:old.specification,material:old.material,surfaceTreatment:old.surfaceTreatment,unitCode:'001',kind,approvalStatus:'Approved'}])
  const wrapper=mount(BomManager,{props:{standard:kind==='Standard'?[old]:[],nonStandard:kind==='NonStandard'?[old]:[],electrical:kind==='Electrical'?[old]:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',versions:kind==='NonStandard'?[]:[version]}})
  await wrapper.findAll('button[role="tab"]')[kind==='Standard'?1:kind==='NonStandard'?2:3]!.trigger('click')
  await flushPromises()
  expect(wrapper.find('tr.is-quick-entry').exists()).toBe(true)
  for(let i=0;i<2;i++){
    const input=wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]');await input.setValue('CODE-OLD');await input.trigger('blur');await flushPromises()
  }
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  expect(wrapper.emitted('save'),JSON.stringify(warning.mock.calls)).toBeDefined()
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  expect(saved).toHaveLength(2);expect(saved.find(row=>row.id==='published-old')?.quantity).toBe(1)
  expect(saved.find(row=>!row.id)?.quantity).toBe(2)
  if(kind==='NonStandard')expect(wrapper.get('tr[data-row-index="0"] input[aria-label="版本"]').element).toHaveProperty('value','W1')
  else expect(wrapper.get('tr[data-row-index="0"]').text()).toContain('未发布')
  if(kind!=='NonStandard')expect(wrapper.get('tr[data-row-index="0"]').classes()).toContain('is-release-added')
  wrapper.unmount();warning.mockRestore()
})

it('数量为1的计件组合不能再拆分或复制出小数', async () => {
  const warning=vi.spyOn(ElMessage,'warning')
  const main:BomItem={id:'whole-main',sequence:1,drawingNumber:'MOTOR',name:'电机',quantity:1,unit:'001',revision:'W1',complete:true}
  materialApi.getMaterialRelationCompleteness.mockResolvedValue({projectId:'project',isComplete:false,mainMaterialCount:1,incompleteGroupCount:1,
    mainMaterials:[{mainBomItemId:main.id,mainMaterialCode:main.drawingNumber,mainMaterialName:main.name,mainQuantity:1,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[]}]})
  const wrapper=mount(BomManager,{props:{standard:[main],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises();await wrapper.get('.pdm-bom-relation-action').trigger('click');await flushPromises()
  for(const label of ['拆分组合','复制组合'])await wrapper.findAll('button').find(button=>button.text()===label)!.trigger('click')
  expect(wrapper.get('[aria-label="主料配置组合"]').findAll('button')).toHaveLength(1)
  expect((wrapper.get('input[aria-label="组合分配数量"]').element as HTMLInputElement).value).toBe('1')
  expect(warning).toHaveBeenCalledWith('计件组合只能按整数拆分；数量为1时不能继续拆分或复制。')
  wrapper.unmount();warning.mockRestore()
})

it('保存的配件数量已不匹配时左侧必须显示待核对', async () => {
  const main:BomItem={id:'stale-main',sequence:1,drawingNumber:'MOTOR',name:'电机',quantity:2,unit:'001',revision:'W1',complete:true}
  const group={groupId:'group',groupName:'驱动器',isRequired:true,selectionMode:'Single',maxSelection:1,isComplete:false,status:'数量不匹配，应为2',expectedQuantity:1,actualQuantity:1,selectedOptionIds:['option'],reviewDecision:'Selected',options:[{id:'option',materialId:'acc',materialCode:'ACC',materialName:'配件',materialKind:'Standard',unitCode:'001',quantityMode:'PerMainQuantity',quantityPerSet:1,isDefault:false,sortOrder:1}]}
  materialApi.getMaterialRelationCompleteness.mockResolvedValue({projectId:'project',isComplete:false,mainMaterialCount:1,incompleteGroupCount:1,mainMaterials:[{mainBomItemId:main.id,mainMaterialCode:'MOTOR',mainMaterialName:'电机',mainQuantity:2,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[group]}]})
  const wrapper=mount(BomManager,{props:{standard:[main],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises();await wrapper.get('.pdm-bom-relation-action').trigger('click');await flushPromises()
  expect(wrapper.get('.pdm-material-relation-main-table tbody tr').text()).toContain('待核对')
  expect(wrapper.get('.pdm-material-relation-main-table .pdm-material-relation-status').text()).toBe('待核对')
  expect(wrapper.get('.pdm-material-relation-group').classes()).toContain('is-incomplete')
  expect(wrapper.get('.pdm-material-relation-groups').text()).toContain('1 × 2 = 2')
  wrapper.unmount()
})

it('套件默认折叠，主行按各列展示套件自身资料和整套数量', async () => {
  seedTypedKit()
  const kits=await materialApi.listEngineeringKits('token',true)
  kits[0].description='套件备注'
  materialApi.listEngineeringKits.mockResolvedValue(kits)
  const source: BomItem={id:'kit-child-one',sequence:1,drawingNumber:'PART-ONE',name:'第一子料名称',quantity:10,unit:'001',revision:'W1',complete:true,
    source:'EngineeringKit',engineeringKitId:'kit-1',engineeringKitReferenceId:'kit-main-ref',engineeringKitRevisionId:'release-1',engineeringKitCode:'UKIT-000001',engineeringKitVersionNumber:1,engineeringKitComponentId:'component-1'}
  const wrapper=mount(BomManager,{props:{standard:[source],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard',
    versions:[{id:'kit-bom-release',projectId:'project',kind:'Standard',versionNumber:2,label:'S-KIT-V02',state:'Released',items:[source],createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'}]}})
  await flushPromises()
  const parent=wrapper.get('.pdm-bom-kit-group')
  expect(parent.text()).toContain('安装套件');expect(parent.text()).toContain('PK-MOUNT-01');expect(parent.text()).toContain('UPTON');expect(parent.text()).toContain('套件备注');expect(parent.text()).toContain('2 套')
  expect(parent.text()).not.toContain('第一子料名称')
  expect(parent.text()).toContain('S-KIT-V02')
  expect(parent.text()).toContain('套件 V01')
  expect(wrapper.find('tr[data-row-index="0"]').exists()).toBe(false)
  const arrow=parent.get('button[aria-expanded="false"]')
  expect(arrow.get('.pdm-bom-structure-arrow').attributes('aria-hidden')).toBe('true')
  await arrow.trigger('click')
  expect(arrow.attributes('aria-expanded')).toBe('true')
  expect(wrapper.get('tr.is-group-child').text()).toContain('第一子料名称')
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  expect(wrapper.emitted('save')![0]![1]).toHaveLength(1)
  wrapper.unmount()
})

it('可选配的主料箭头跟随本行明细展开和折叠', async () => {
  const main: BomItem = { id:'actuator', kind:'Standard', sequence:1, drawingNumber:'ACT', name:'执行器', quantity:2, unit:'001', revision:'W1', complete:true }
  const child: BomItem = { ...main, id:'child', sequence:2, drawingNumber:'ACC', name:'连接线', source:'MaterialRelation', relationMainBomItemId:main.id }
  materialApi.getMaterialRelationCompleteness.mockResolvedValue({ projectId:'project', isComplete:false, mainMaterialCount:1, incompleteGroupCount:1,
    mainMaterials:[{ mainBomItemId:main.id!, mainMaterialCode:'ACT', mainMaterialName:'执行器', mainQuantity:2, templateId:'template', revisionId:'revision', revisionVersion:1, isComplete:false,
      groups:[{ groupId:'cable', groupName:'线缆', isRequired:true, selectionMode:'Single', maxSelection:1, isComplete:false, status:'待核对', expectedQuantity:0, actualQuantity:0, selectedOptionIds:[], options:[] }] }] })
  const wrapper=mount(BomManager,{props:{standard:[main,child],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  const row=wrapper.get('.pdm-bom-relation-group')
  const arrow=row.get('button[aria-label="选择关联物料 ACT"]')
  const icon=arrow.get('.pdm-bom-structure-arrow').element
  expect(arrow.attributes('aria-expanded')).toBe('false')
  await row.trigger('click')
  expect(wrapper.get('tr.is-group-child').text()).toContain('连接线')
  expect(arrow.attributes('aria-expanded')).toBe('true')
  await row.trigger('click')
  expect(wrapper.find('tr.is-group-child').exists()).toBe(false)
  expect(arrow.attributes('aria-expanded')).toBe('false')
  expect(arrow.get('.pdm-bom-structure-arrow').element).toBe(icon)
  wrapper.unmount()
})

it('未选配主料箭头打开分组页签，切换后保留选项', async () => {
  materialApi.applyMaterialRelations.mockClear()
  const main: BomItem = {id:'allocation-main',sequence:1,drawingNumber:'MOTOR-A',name:'电机',quantity:2,unit:'001',revision:'W1',complete:true}
  const group = {groupId:'drive',groupName:'驱动器',isRequired:true,selectionMode:'Single' as const,maxSelection:1,isComplete:false,status:'待核对',expectedQuantity:0,actualQuantity:0,selectedOptionIds:[],
    options:['A','B'].map(id=>({id,materialId:id,materialCode:id,materialName:`驱动${id}`,materialKind:'Standard' as const,unitCode:'001',quantityMode:'PerMainQuantity' as const,quantityPerSet:1,isDefault:false,sortOrder:1}))}
  const result: MaterialRelationCompleteness={projectId:'project',isComplete:false,mainMaterialCount:1,incompleteGroupCount:1,
    mainMaterials:[{mainBomItemId:main.id!,mainMaterialCode:main.drawingNumber,mainMaterialName:main.name,mainQuantity:2,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[group,{...group,groupId:'cable',groupName:'线缆',options:[{...group.options[0]!,id:'C',materialCode:'C'}]}]}]}
  materialApi.getMaterialRelationCompleteness.mockResolvedValue(result)
  materialApi.applyMaterialRelations.mockResolvedValue(result)
  const wrapper=mount(BomManager,{props:{standard:[main],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  const arrow=wrapper.get('button[aria-label="选择关联物料 MOTOR-A"]')
  expect(arrow.attributes('aria-expanded')).toBe('false')
  await arrow.trigger('click');await flushPromises()
  await wrapper.get('input[aria-label="选择关联物料 A"]').setValue(true)
  const tabs = wrapper.findAll('.relation-group-tabs button')
  const combo = wrapper.get('[aria-label="主料配置组合"] .pdm-tab-update-dot')
  expect(combo.classes()).not.toContain('is-reviewed')
  expect(tabs.map(tab => tab.text())).toEqual(['驱动器', '线缆'])
  expect(tabs[0].get('.pdm-tab-update-dot').classes()).toContain('is-reviewed')
  expect(tabs[1].get('.pdm-tab-update-dot').classes()).not.toContain('is-reviewed')
  await tabs[1]!.trigger('click')
  expect(wrapper.find('input[aria-label="选择关联物料 A"]').exists()).toBe(false)
  await wrapper.get('input[aria-label="选择关联物料 C"]').setValue(true)
  expect(tabs[1].get('.pdm-tab-update-dot').classes()).toContain('is-reviewed')
  expect(combo.classes()).toContain('is-reviewed')
  await tabs[0]!.trigger('click')
  expect((wrapper.get('input[aria-label="选择关联物料 A"]').element as HTMLInputElement).checked).toBe(true)
  expect(wrapper.findAll('.pdm-material-relation-group')).toHaveLength(1)
  wrapper.unmount()
})

it('同一主料按数量拆分两种配置，分配总数错误时阻止保存', async () => {
  materialApi.applyMaterialRelations.mockClear()
  const main: BomItem = {id:'allocation-main',sequence:1,drawingNumber:'MOTOR-A',name:'电机',quantity:2,unit:'001',revision:'W1',complete:true}
  const group = {groupId:'drive',groupName:'驱动器',isRequired:true,selectionMode:'Single' as const,maxSelection:1,isComplete:false,status:'待核对',expectedQuantity:0,actualQuantity:0,selectedOptionIds:[],
    options:['A','B'].map(id=>({id,materialId:id,materialCode:id,materialName:`驱动${id}`,materialKind:'Standard' as const,unitCode:'001',quantityMode:'PerMainQuantity' as const,quantityPerSet:1,isDefault:false,sortOrder:1}))}
  const result: MaterialRelationCompleteness={projectId:'project',isComplete:false,mainMaterialCount:1,incompleteGroupCount:1,
    mainMaterials:[{mainBomItemId:main.id!,mainMaterialCode:main.drawingNumber,mainMaterialName:main.name,mainQuantity:2,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[group]}]}
  materialApi.getMaterialRelationCompleteness.mockResolvedValue(result)
  materialApi.applyMaterialRelations.mockResolvedValue(result)
  const wrapper=mount(BomManager,{props:{standard:[main],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises();await wrapper.get('.pdm-bom-relation-action').trigger('click');await flushPromises()
  await wrapper.get('input[aria-label="选择关联物料 A"]').setValue(true)
  await wrapper.findAll('button').find(button=>button.text()==='拆分组合')!.trigger('click')
  expect((wrapper.get('input[aria-label="组合分配数量"]').element as HTMLInputElement).value).toBe('1')
  const combinations = () => wrapper.findAll('[aria-label="主料配置组合"] .pdm-tab-update-dot').map(dot => dot.classes().includes('is-reviewed'))
  expect(combinations()).toEqual([true, false])
  await wrapper.get('input[aria-label="选择关联物料 B"]').setValue(true)
  expect(combinations()).toEqual([true, true])
  await wrapper.get('input[aria-label="组合分配数量"]').setValue('2')
  await wrapper.findAll('button').find(button=>button.text()==='保存结果')!.trigger('click')
  expect(materialApi.applyMaterialRelations).not.toHaveBeenCalled()
  await wrapper.get('input[aria-label="组合分配数量"]').setValue('1')
  await wrapper.findAll('button').find(button=>button.text()==='保存结果')!.trigger('click');await flushPromises()
  const payload=materialApi.applyMaterialRelations.mock.calls[0]![1][0]
  expect(payload.allocations.map((item:{quantity:number})=>item.quantity)).toEqual([1,1])
  expect(payload.allocations.map((item:{choices:Array<{optionIds:string[]}>})=>item.choices[0]!.optionIds)).toEqual([['A'],['B']])
  wrapper.unmount()
})

it('同料号汇总包含两个来源时逐行显示真实数量，并支持勾选统一应用', async () => {
  materialApi.applyMaterialRelations.mockClear()
  const group={groupId:'shared-group',groupName:'配件',isRequired:true,selectionMode:'Single' as const,maxSelection:1,isComplete:false,status:'待核对',expectedQuantity:0,actualQuantity:0,selectedOptionIds:[],options:[{id:'shared-option',materialId:'acc',materialCode:'ACC',materialName:'配件',materialKind:'Standard' as const,unitCode:'001',quantityMode:'PerMainQuantity' as const,quantityPerSet:1,isDefault:false,sortOrder:1}]}
  const checks=['instance-a','instance-b'].map((id,index)=>({mainBomItemId:id,bomSequence:index+1,mainMaterialCode:'SAME',mainMaterialName:'相同主料',mainQuantity:1,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[group]}))
  const result: MaterialRelationCompleteness={projectId:'project',isComplete:false,mainMaterialCount:2,incompleteGroupCount:2,mainMaterials:checks}
  materialApi.getMaterialRelationCompleteness.mockResolvedValue(result);materialApi.applyMaterialRelations.mockResolvedValue(result)
  const wrapper=mount(BomManager,{props:{standard:[{id:'instance-a',summaryItemIds:['instance-a','instance-b'],sequence:1,drawingNumber:'SAME',name:'相同主料',quantity:2,unit:'001',revision:'W1',complete:true}],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises();await wrapper.get('.pdm-bom-relation-action').trigger('click');await flushPromises()
  expect(wrapper.findAll('.pdm-material-relation-main-table tbody tr')).toHaveLength(2)
  expect(wrapper.findAll('.pdm-material-relation-main-table tbody tr').map(row=>row.findAll('td')[4]!.text())).toEqual(['1 个','1 个'])
  await wrapper.get('input[aria-label="选择关联物料 ACC"]').setValue(true)
  await wrapper.get('input[aria-label="全选关联主料"]').setValue(true)
  expect(wrapper.findAll('button').some(button=>button.text()==='应用当前选配到勾选主料')).toBe(false)
  const preview = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValueOnce('confirm' as never)
  await wrapper.findAll('button').find(button=>button.text()==='保存结果')!.trigger('click');await flushPromises()
  expect(preview).toHaveBeenCalledWith('第1行 SAME · 配件（ACC） 0 → 1\n第2行 SAME · 配件（ACC） 0 → 1',
    '确认选配 2 条主料', expect.objectContaining({ confirmButtonText: '确认保存' }))
  preview.mockRestore()
  expect(materialApi.applyMaterialRelations.mock.calls[0]![1].map((item:{choices:Array<{optionIds:string[]}>})=>item.choices[0]!.optionIds)).toEqual([['shared-option'],['shared-option']])
  wrapper.unmount()
})

function relationIsolationChecks() {
  return ['main-a', 'main-b', 'main-c'].map((id, index) => ({ mainBomItemId: id, bomSequence: index + 1,
    mainMaterialCode: index === 2 ? 'OTHER' : 'SAME', mainMaterialName: '独立主料', mainQuantity: index + 2,
    templateId: 'template', revisionId: index === 2 ? 'different-revision' : 'revision', revisionVersion: 1, isComplete: false,
    groups: [{ groupId: 'panel', groupName: '面板', isRequired: true, selectionMode: 'Single' as const, maxSelection: 1,
      isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [index === 1 ? 'B' : 'A'],
      options: ['A', 'B'].map(option => ({ id: option, materialId: option, materialCode: option, materialName: `面板${option}`,
        materialKind: 'Standard' as const, unitCode: '001', quantityMode: 'PerMainQuantity' as const, quantityPerSet: 1, isDefault: false, sortOrder: 1 })) }] }))
}

async function openRelationIsolationFixture(checks = relationIsolationChecks()) {
  materialApi.applyMaterialRelations.mockClear()
  const result: MaterialRelationCompleteness = { projectId: 'project', isComplete: false, mainMaterialCount: checks.length,
    incompleteGroupCount: checks.length, mainMaterials: checks }
  materialApi.getMaterialRelationCompleteness.mockResolvedValue(result)
  materialApi.applyMaterialRelations.mockResolvedValue(result)
  const wrapper = mount(BomManager, { props: { standard: checks.map(check => ({ id: check.mainBomItemId, sequence: check.bomSequence,
    drawingNumber: check.mainMaterialCode, name: check.mainMaterialName, quantity: check.mainQuantity, unit: '001', revision: 'W1', complete: true })),
    nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project', requestedBomKind: 'Standard' } })
  await flushPromises(); await wrapper.get('.pdm-bom-relation-action').trigger('click'); await flushPromises()
  return wrapper
}

it('默认只看待处理，批量全选不覆盖已核对的同配置主料，保存后定位下一项', async () => {
  const checks = relationIsolationChecks().map((main, index) => ({ ...main, isComplete: index === 0,
    selectionVersion: 'version-' + index, groups: main.groups.map(group => ({ ...group, isComplete: index === 0,
      status: index === 0 ? '已选配' : '待核对' })) }))
  const wrapper = await openRelationIsolationFixture(checks)
  const preview = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValueOnce('confirm' as never)
  try {
    const mainPane = wrapper.get('[aria-label="主物料明细"]')
    const pendingOnly = mainPane.get<HTMLInputElement>('header input[type="checkbox"]')
    expect(pendingOnly.element.checked).toBe(true)
    expect(mainPane.text()).toContain('只看待处理 2 / 3')
    expect(mainPane.find('input[aria-label="勾选主料 SAME 第1行"]').exists()).toBe(false)
    expect(mainPane.get('tr.is-selected input').attributes('aria-label')).toBe('勾选主料 SAME 第2行')
    await wrapper.get('input[aria-label="选择关联物料 A"]').setValue(true)
    await mainPane.get('input[aria-label="全选关联主料"]').setValue(true)
    materialApi.applyMaterialRelations.mockResolvedValueOnce({ projectId: 'project', isComplete: false, mainMaterialCount: 3,
      incompleteGroupCount: 1, mainMaterials: checks.map((main, index) => index === 1 ? { ...main, isComplete: true,
        groups: main.groups.map(group => ({ ...group, isComplete: true, status: '已选配', selectedOptionIds: ['A'] })) } : main) })
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click')
    await flushPromises()
    expect(preview).toHaveBeenCalledWith(expect.stringContaining('第2行 SAME'), '确认选配 1 条主料', expect.any(Object))
    expect(materialApi.applyMaterialRelations).toHaveBeenCalledWith('project', [
      expect.objectContaining({ mainBomItemId: 'main-b', expectedSelectionVersion: 'version-1',
        choices: [expect.objectContaining({ groupId: 'panel', optionIds: ['A'] })] }),
    ], 'token')
    expect(mainPane.get('tr.is-selected input').attributes('aria-label')).toBe('勾选主料 OTHER 第3行')
    expect(mainPane.text()).toContain('只看待处理 1 / 3')
    await pendingOnly.setValue(false)
    expect(mainPane.findAll('tbody tr')).toHaveLength(3)
    expect(mainPane.findAll('tbody input:checked')).toHaveLength(0)
  } finally { wrapper.unmount(); preview.mockRestore() }
})

it('配置升级后回显仍有效的历史选配，保存前显示待保存，保存后显示已核对', async () => {
  const main = relationIsolationChecks()[0]!
  main.groups[0]!.selectedOptionIds = []
  const result: MaterialRelationCompleteness = { projectId: 'project', isComplete: false, mainMaterialCount: 1,
    incompleteGroupCount: 1, mainMaterials: [main] }
  materialApi.getMaterialRelationCompleteness.mockResolvedValue(result)
  materialApi.applyMaterialRelations.mockClear().mockResolvedValue({ ...result, isComplete: true, incompleteGroupCount: 0,
    mainMaterials: [{ ...main, isComplete: true, groups: [{ ...main.groups[0]!, isComplete: true, status: '已选配', selectedOptionIds: ['B'] }] }] })
  const wrapper = mount(BomManager, { props: { standard: [{ id: main.mainBomItemId, sequence: 1, drawingNumber: 'SAME', name: '主料',
    quantity: 2, unit: '001', revision: 'W1', complete: true, relationAllocations: [{ id: 'old-allocation', name: '统一配置', quantity: 2,
      revisionId: 'old-revision', revisionVersion: 0, groups: [{ groupId: 'old-group', groupName: '面板', optionIds: ['old-B'], confirmNoAccessory: false,
        options: [{ optionId: 'old-B', materialCode: 'B', materialName: '面板B', unitCode: '001', quantityMode: 0, quantityPerSet: 1, quantity: 2 }] }] }] }],
    nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project', requestedBomKind: 'Standard' } })
  try {
    await flushPromises(); await wrapper.get('.pdm-bom-relation-action').trigger('click'); await flushPromises()
    expect(wrapper.find('.pdm-material-relation-help').exists()).toBe(false)
    expect((wrapper.get('input[aria-label="选择关联物料 B"]').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.get('.pdm-material-relation-status').text()).toBe('待保存')
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    expect(materialApi.applyMaterialRelations.mock.calls[0]![1]).toEqual([{ mainBomItemId: main.mainBomItemId,
      choices: [{ groupId: 'panel', optionIds: ['B'], confirmNoAccessory: false, noAccessoryReason: null }] }])
    expect(wrapper.get('.pdm-material-relation-status').text()).toBe('已核对')
  } finally { wrapper.unmount() }
})

it('保存核对时自动应用到勾选主料，数量各自计算且不提交未勾选主料', async () => {
  const wrapper = await openRelationIsolationFixture()
  try {
    await wrapper.get('input[aria-label="选择关联物料 B"]').setValue(true)
    await wrapper.get('input[aria-label="全选关联主料"]').setValue(true)
    expect(wrapper.get('input[aria-label="勾选主料 OTHER 第3行"]').attributes('disabled')).toBeDefined()
    const preview = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click')
    await flushPromises()
    expect(preview).toHaveBeenCalledWith('第1行 SAME · 面板A（A） 2 → 0\n第1行 SAME · 面板B（B） 0 → 2',
      '确认选配 2 条主料', expect.objectContaining({ cancelButtonText: '返回核对' }))
    expect(materialApi.applyMaterialRelations).not.toHaveBeenCalled()
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    const payload = materialApi.applyMaterialRelations.mock.calls[0]![1]
    expect(payload.map((item: { mainBomItemId: string }) => item.mainBomItemId)).toEqual(['main-a', 'main-b'])
    expect(payload.map((item: { choices: Array<{ optionIds: string[] }> }) => item.choices[0]!.optionIds)).toEqual([['B'], ['B']])
    expect(preview).toHaveBeenCalledTimes(2)
    preview.mockRestore()
  } finally { wrapper.unmount() }
})

it('未勾选时只保存当前编辑行，不重写另一个同料号未核对实例', async () => {
  const checks = relationIsolationChecks(), original = JSON.stringify(checks[1])
  const wrapper = await openRelationIsolationFixture(checks)
  try {
    await wrapper.get('input[aria-label="选择关联物料 B"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    const payload = materialApi.applyMaterialRelations.mock.calls[0]![1]
    expect(payload).toHaveLength(1)
    expect(payload[0].mainBomItemId).toBe('main-a')
    expect(JSON.stringify(checks[1])).toBe(original)
  } finally { wrapper.unmount() }
})

it('当前选配可只应用到另一个勾选实例，未勾选的来源主料不保存', async () => {
  const wrapper = await openRelationIsolationFixture()
  try {
    await wrapper.get('input[aria-label="选择关联物料 A"]').setValue(true)
    await wrapper.get('input[aria-label="勾选主料 SAME 第2行"]').setValue(true)
    expect(wrapper.get('.pdm-material-relation-groups').text()).toContain('1 × 2 = 2')
    const preview = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValueOnce('confirm' as never)
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    expect(preview).toHaveBeenCalledWith('第2行 SAME · 面板A（A） 0 → 3\n第2行 SAME · 面板B（B） 3 → 0',
      '确认选配 1 条主料', expect.objectContaining({ confirmButtonText: '确认保存' }))
    preview.mockRestore()
    const payload = materialApi.applyMaterialRelations.mock.calls[0]![1]
    expect(payload).toHaveLength(1)
    expect(payload[0].mainBomItemId).toBe('main-b')
    expect(payload[0].choices[0].optionIds).toEqual(['A'])
  } finally { wrapper.unmount() }
})

it.each(['revision', 'material', 'quantity'] as const)('关联%s不一致时禁止同时勾选', async difference => {
  const checks = relationIsolationChecks()
  if (difference === 'revision') checks[1]!.revisionId = 'other-revision'
  if (difference === 'material') checks[1]!.groups[0]!.options[0]!.materialCode = 'OTHER-ACCESSORY'
  if (difference === 'quantity') checks[1]!.groups[0]!.options[0]!.quantityPerSet = 2
  const wrapper = await openRelationIsolationFixture(checks)
  try {
    await wrapper.get('input[aria-label="勾选主料 SAME 第1行"]').setValue(true)
    expect(wrapper.get('input[aria-label="勾选主料 SAME 第2行"]').attributes('disabled')).toBeDefined()
    await wrapper.get('input[aria-label="全选关联主料"]').setValue(true)
    expect((wrapper.get('input[aria-label="勾选主料 SAME 第2行"]').element as HTMLInputElement).checked).toBe(false)
  } finally { wrapper.unmount() }
})

it('同配置两条实例选配不同时反复切换仍显示各自的真实单选值', async () => {
  const wrapper = await openRelationIsolationFixture()
  try {
    for (let round = 0; round < 3; round++) {
      await wrapper.findAll('.pdm-material-relation-main-table tbody tr')[1]!.trigger('click')
      expect((wrapper.get('input[aria-label="选择关联物料 B"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('input[aria-label="选择关联物料 A"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('input[aria-label="组合分配数量"]').element as HTMLInputElement).value).toBe('3')
      await wrapper.findAll('.pdm-material-relation-main-table tbody tr')[0]!.trigger('click')
      expect((wrapper.get('input[aria-label="选择关联物料 A"]').element as HTMLInputElement).checked).toBe(true)
      expect((wrapper.get('input[aria-label="选择关联物料 B"]').element as HTMLInputElement).checked).toBe(false)
      expect((wrapper.get('input[aria-label="组合分配数量"]').element as HTMLInputElement).value).toBe('2')
    }
  } finally { wrapper.unmount() }
})

it('批量组合会产生计件小数时阻止保存，目标实例原配置和数量不变', async () => {
  const warning = vi.spyOn(ElMessage, 'warning')
  const wrapper = await openRelationIsolationFixture()
  try {
    await wrapper.findAll('button').find(button => button.text() === '拆分组合')!.trigger('click')
    await wrapper.get('input[aria-label="选择关联物料 B"]').setValue(true)
    await wrapper.get('input[aria-label="全选关联主料"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    expect(materialApi.applyMaterialRelations).not.toHaveBeenCalled()
    expect(warning).toHaveBeenCalledWith(expect.stringContaining('计件小数'))
    await wrapper.findAll('.pdm-material-relation-main-table tbody tr')[1]!.trigger('click')
    expect((wrapper.get('input[aria-label="组合分配数量"]').element as HTMLInputElement).value).toBe('3')
    expect(wrapper.get('[aria-label="主料配置组合"]').text()).toContain('统一配置 · 3')
  } finally { wrapper.unmount(); warning.mockRestore() }
})

it('保存关联核对期间锁定选项、数量和主料切换，避免新编辑被返回结果覆盖', async () => {
  const wrapper = await openRelationIsolationFixture()
  let complete!: (result: MaterialRelationCompleteness) => void
  const pending = new Promise<MaterialRelationCompleteness>(resolve => { complete = resolve })
  materialApi.applyMaterialRelations.mockImplementationOnce(() => pending)
  try {
    await wrapper.get('input[aria-label="选择关联物料 B"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '保存结果')!.trigger('click'); await flushPromises()
    expect(wrapper.get('input[aria-label="选择关联物料 A"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('input[aria-label="组合分配数量"]').attributes('disabled')).toBeDefined()
    await wrapper.findAll('.pdm-material-relation-main-table tbody tr')[1]!.trigger('click')
    expect(wrapper.findAll('.pdm-material-relation-main-table tbody tr')[0]!.classes()).toContain('is-selected')
    complete(await materialApi.getMaterialRelationCompleteness('project', 'token'))
    await flushPromises()
    expect(materialApi.applyMaterialRelations).toHaveBeenCalledTimes(1)
  } finally { wrapper.unmount() }
})

function mockSetSheet(demandSets = 3) {
  materialApi.requestJson.mockResolvedValueOnce({
    revision: 0, demandSets, bomFingerprint: 'source', availableItems: [], configurations: [],
  })
}
async function openSetPanel(wrapper: ReturnType<typeof mount>, sets = 3) {
  await flushPromises()
  mockSetSheet(sets)
  await wrapper.get('.pdm-bom-set-action').trigger('click')
  await flushPromises()
}
async function chooseClassification(wrapper: ReturnType<typeof mount>, category: string) {
  expect(wrapper.get('.pdm-bom-classify').attributes('disabled')).toBeUndefined()
  wrapper.getComponent(ElDropdown).vm.$emit('command', category)
  await flushPromises()
}

it('BOM倍率默认使用当前项目数量，允许手动保存，并显示手动值及精简分类页签', async () => {
  const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
  const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false,
    editable: true, projectId: 'child', project: { id:'child', quantity:3 } as never, requestedBomKind:'Standard' },
    global: {stubs:{BomHierarchyOverview:true}} })
  expect(wrapper.find('[aria-label="BOM需求数量"]').exists()).toBe(false)
  expect(wrapper.get('.pdm-bom-set-action').text()).toBe('按套设置')
  await openSetPanel(wrapper)
  expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
  expect(wrapper.get('.set-config').text()).toContain('单套配置')
  const input = wrapper.get('input[aria-label="BOM需求数量"]')
  expect((input.element as HTMLInputElement).value).toBe('3')
  expect(wrapper.get('.pdm-bom-multiplier-control').attributes('title')).toContain('项目默认')
  expect(wrapper.findAll('input[aria-label="BOM需求数量"]')).toHaveLength(1)
  expect(wrapper.get('.pdm-bom-operation-menu').find('input[aria-label="BOM需求数量"]').exists()).toBe(false)
  expect(wrapper.get('.set-config .pdm-bom-multiplier-control').text()).toBe('需求数量套')
  expect(input.attributes('readonly')).toBeDefined()
  await input.trigger('click'); await flushPromises()
  expect(confirm).toHaveBeenCalledWith(expect.stringContaining('发布总数量'), '修改需求数量确认', expect.objectContaining({ confirmButtonText: '确认修改', cancelButtonText: '取消' }))
  expect(input.attributes('readonly')).toBeUndefined()
  await input.setValue(5)
  expect(wrapper.emitted('saveMultiplier')?.[0]).toEqual(['Standard',5,3])
  expect(input.attributes('readonly')).toBeDefined()
  mockSetSheet(5)
  await wrapper.setProps({versions:[{id:'bom-draft',projectId:'child',kind:'Standard',versionNumber:1,label:'S-CHILD-B01',state:'Draft',items:[],
    createdBy:'admin',createdAt:'2026-11-02T00:00:00Z',updatedBy:'admin',updatedAt:'2026-11-02T00:00:00Z',wholeSetMultiplier:5,isMultiplierOverridden:true}]})
  await flushPromises()
  expect(wrapper.get<HTMLInputElement>('[aria-label="BOM需求数量"]').element.value).toBe('5')
  expect(wrapper.get('.pdm-bom-multiplier-control').attributes('title')).toContain('手动设置')
  const labels = wrapper.findAll('button[role="tab"]').map(tab=>tab.text())
  expect(labels).toEqual(expect.arrayContaining(['标准件 0','非标件 0','电气件 0','易损件 0']))
  expect(labels.some(label=>/^(标准件|非标件|电气件|易损件)BOM/.test(label))).toBe(false)
  wrapper.unmount()
  confirm.mockRestore()
})

it.each(['Standard', 'NonStandard', 'Electrical'] as const)('%s 表格只在多选时显示批量编辑，按套设置集中在同一处', async kind => {
  const data = ['轴承', '支架'].map((name, index) => ({
    id: 'row-' + index, sequence: index + 1, kind, drawingNumber: 'STD-' + index, name,
    quantity: 1, unit: '个', revision: 'W1', complete: true,
  }))
  const wrapper = mount(BomManager, { props: {
    standard: kind === 'Standard' ? data : [], nonStandard: kind === 'NonStandard' ? data : [],
    electrical: kind === 'Electrical' ? data : [], declarations: [], editable: true, pending: false,
    canManageMechanicalRelease: true, canManageRelease: true, requestedBomKind: kind, projectId: 'child',
  } })
  try {
    await flushPromises()
    const toolbar = wrapper.get('.pdm-bom-selection-actions')
    const editActions = () => toolbar.findAll('button').map(button => button.text()).filter(text => /^(批量)?编辑$/.test(text))
    expect(editActions()).toEqual([])
    expect(toolbar.text()).not.toContain('单套配置')
    expect(toolbar.find('[aria-label="BOM需求数量"]').exists()).toBe(false)
    const boxes = wrapper.findAll('input[aria-label="选择物料"]')
    await boxes[0].setValue(true)
    expect(editActions()).toEqual([])
    await boxes[1].setValue(true)
    expect(editActions()).toEqual(['批量编辑'])
    await boxes[0].setValue(false)
    expect(editActions()).toEqual([])
    await openSetPanel(wrapper)
    expect(wrapper.find('.set-config [aria-label="BOM需求数量"]').exists()).toBe(true)
    expect(wrapper.get('.set-config').text()).toContain('单套配置')
  } finally { wrapper.unmount() }
})

describe('倍率修改前二次确认', () => {
  function openMultiplier() {
    return mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false,
      editable: true, projectId: 'child', project: { id: 'child', quantity: 3 } as never, requestedBomKind: 'Standard' },
      global: { stubs: { BomHierarchyOverview: true } } })
  }
  it('默认只读，直接触发变更和取消确认都不保存', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue('cancel')
    const wrapper = openMultiplier(); await openSetPanel(wrapper)
    const input = wrapper.get<HTMLInputElement>('[aria-label="BOM需求数量"]')
    await input.setValue(7)
    expect(input.element.value).toBe('3')
    expect(wrapper.emitted('saveMultiplier')).toBeUndefined()
    await input.trigger('click'); await flushPromises()
    expect(input.attributes('readonly')).toBeDefined()
    expect(wrapper.emitted('saveMultiplier')).toBeUndefined()
    wrapper.unmount(); confirm.mockRestore()
  })
  it.each(['项目', '工作版'])('确认未完成时不解锁且不重复弹窗，%s变化后旧确认失效', async context => {
    let approve!: (value: never) => void
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(() => new Promise(resolve => { approve = resolve }) as never)
    const wrapper = openMultiplier(); await openSetPanel(wrapper)
    const input = wrapper.get('[aria-label="BOM需求数量"]')
    await input.trigger('click'); await input.trigger('click')
    expect(confirm).toHaveBeenCalledTimes(1)
    expect(input.attributes('readonly')).toBeDefined()
    if (context === '项目') await wrapper.setProps({ projectId: 'other' })
    else await wrapper.setProps({ versions: [{ id: 'new-draft', projectId: 'child', kind: 'Standard', versionNumber: 2, label: 'S-CHILD-B02', state: 'Draft', items: [], createdBy: 'admin', createdAt: '', updatedBy: 'admin', updatedAt: '', wholeSetMultiplier: 3, isMultiplierOverridden: true }] })
    approve('confirm' as never); await flushPromises()
    expect(input.attributes('readonly')).toBeDefined()
    expect(wrapper.emitted('saveMultiplier')).toBeUndefined()
    wrapper.unmount(); confirm.mockRestore()
  })
  it('确认后可编辑，Esc取消并恢复原值，权限或类别变化重新锁定', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = openMultiplier(); await openSetPanel(wrapper)
    const input = wrapper.get<HTMLInputElement>('[aria-label="BOM需求数量"]')
    await input.trigger('keydown', { key: 'Enter' }); await flushPromises()
    expect(input.attributes('readonly')).toBeUndefined()
    input.element.value = '9'
    await input.trigger('keydown', { key: 'Escape' })
    expect(input.element.value).toBe('3')
    expect(input.attributes('readonly')).toBeDefined()
    expect(wrapper.emitted('saveMultiplier')).toBeUndefined()
    await input.trigger('click'); await flushPromises()
    await wrapper.setProps({ editable: false })
    expect(input.attributes('disabled')).toBeDefined()
    expect(input.attributes('readonly')).toBeDefined()
    await wrapper.setProps({ editable: true })
    await input.trigger('click'); await flushPromises()
    await wrapper.setProps({ requestedBomKind: 'NonStandard' }); await flushPromises()
    expect(wrapper.find('[aria-label="BOM需求数量"]').exists()).toBe(false)
    await openSetPanel(wrapper)
    expect(wrapper.get('[aria-label="BOM需求数量"]').attributes('readonly')).toBeDefined()
    wrapper.unmount(); confirm.mockRestore()
  })
  it.each([0, 2.5, 1001])('确认后仍拒绝无效倍率 %s，不改写原值', async value => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = openMultiplier(); await openSetPanel(wrapper)
    const input = wrapper.get<HTMLInputElement>('[aria-label="BOM需求数量"]')
    await input.trigger('click'); await flushPromises()
    await input.setValue(value)
    expect(input.element.value).toBe('3')
    expect(input.attributes('readonly')).toBeDefined()
    expect(wrapper.emitted('saveMultiplier')).toBeUndefined()
    expect(input.attributes('min')).toBe('1'); expect(input.attributes('max')).toBe('1000')
    wrapper.unmount(); confirm.mockRestore()
  })
})

it('发布历史比较使用上一发布包的冻结数量和倍率，即使多次发布复用同一BOM版本', async () => {
  const item: BomItem = {id:'history-item',kind:'Standard',sequence:1,drawingNumber:'1001',name:'历史物料',quantity:2,unit:'001',revision:'W1',complete:true}
  const version = (id:string,n:number,quantity:number): BomVersion => ({id,projectId:'project',kind:'Standard',versionNumber:n,label:`S-P-B0${n}`,
    state:'Released',items:[{...item,quantity}],createdBy:'admin',createdAt:'2026-10-01T00:00:00Z',updatedBy:'admin',updatedAt:'2026-10-01T00:00:00Z'})
  const earlier: ReleasePackageSummary = {id:'history-earlier',number:'RP-0001',scope:'StandardSupplement',state:'已发布',publishedAt:'2026-11-01T00:00:00Z',
    createdAt:'2026-10-31T00:00:00Z',workflowVersion:1,selectedBomItemIds:[item.id!],createsManufacturingBaseline:false,locksDocuments:false,
    standardBomVersionId:'shared-version',standardBomSnapshot:[item],nonStandardBomSnapshot:[],electricalBomSnapshot:[],wholeSetMultiplier:2,steps:[]}
  const selected = {...earlier,id:'history-selected',number:'RP-0002',publishedAt:'2026-11-02T00:00:00Z',createdAt:'2026-11-01T01:00:00Z',
    standardBomSnapshot:[{...item,quantity:3}],wholeSetMultiplier:3}
  const wrapper = mount(BomManager,{props:{standard:[item],nonStandard:[],electrical:[],declarations:[],pending:false,
    projectId:'project',requestedBomKind:'Standard',versions:[version('old-version',1,1),version('shared-version',2,99)],
    releasePackages:[selected,earlier],requestedReleasePackageId:selected.id},global:{stubs:{BomHierarchyOverview:true,
      ReleaseCenter:{name:'ReleaseCenter',props:['previousVersionItems','previousVersionMultiplier'],template:'<div class="history-release-stub" />'}}}})
  await flushPromises()
  const release = wrapper.getComponent({name:'ReleaseCenter'})
  expect(release.props('previousVersionItems')).toEqual([item])
  expect(release.props('previousVersionMultiplier')).toBe(2)
  wrapper.unmount()
})

function mockMaterialPickerPage<T extends { brand?: string }>(items: T[]) {
  materialApi.listMaterialPage.mockReset().mockImplementation(async (_token, { brand, page = 1, pageSize = 20 }) => {
    const matched = brand ? items.filter(item => item.brand?.toLowerCase().includes(brand.toLowerCase())) : items
    return {
      items: matched.slice((page - 1) * pageSize, page * pageSize),
      total: matched.length, page, pageSize,
      brandOptions: [...new Set(items.map(item => item.brand).filter(Boolean))],
    }
  })
}

function showDetailedColumns() {
  const visible = ['kind', 'wearPart', 'impact', 'unit', 'drawingNumber', 'name', 'parentDrawingNumber', 'specification', 'revision', 'remark', 'brand', 'material', 'surfaceTreatment', 'weight', 'quantity', 'quantityReference', 'drawing', 'issue', 'dataStatus']
  for (const view of ['Standard', 'NonStandard', 'Electrical', 'WearPart']) {
    window.localStorage.setItem(`upton-pdm:bom-columns:anonymous:${view}`, JSON.stringify({ visible }))
  }
}

const materialApi = vi.hoisted(() => ({
  resolveBomSourceQuantity: vi.fn().mockResolvedValue([]),
  copyNonStandardBomItem: vi.fn(),
  listMaterialBrands: vi.fn().mockResolvedValue([]),
  listMaterialPage: vi.fn().mockResolvedValue({ items: [], total: 0, page: 1, pageSize: 20 }),
  listMaterialInventory: vi.fn().mockResolvedValue({ items: [], total: 0 }),
  refreshMaterialInventory: vi.fn(),
  queryU9Material: vi.fn(),
  matchApprovedMaterials: vi.fn(),
  getBomInstances: vi.fn().mockResolvedValue([]),
  previewBomConfigurationQuantity: vi.fn(),
  linkBomMaterial: vi.fn(),
  linkBomMaterials: vi.fn(),
  resolveBomMaterialCodes: vi.fn(),
  validateBomMaterialCodes: vi.fn().mockResolvedValue([]),
  applyForBomMaterialCodes: vi.fn(),
  withdrawMaterialCodeApplication: vi.fn(),
  previewBomSourceReclassification: vi.fn(),
  reclassifyBomItemsFromSource: vi.fn(),
  getMaterialRelationCompleteness: vi.fn(),
  applyMaterialRelations: vi.fn(),
  listEngineeringKits: vi.fn(),
  expandEngineeringKit: vi.fn(),
  listDocumentVersions: vi.fn(),
  listDrawingReviewCandidates: vi.fn(),
  listCadPropertyWritebackVersions: vi.fn(),
  downloadDocumentPreviewFile: vi.fn(),
  readDocumentPreviewFile: vi.fn().mockResolvedValue(new Blob(['pdf'], { type: 'application/pdf' })),
  listProductionDrawings: vi.fn().mockResolvedValue([]),
  readProductionDrawingPreview: vi.fn().mockResolvedValue(new Blob(['pdf'], { type: 'application/pdf' })),
  requestJson: vi.fn().mockResolvedValue([]),
}))

const quantityDetailKeys = ['targetQuantity', 'publishedQuantity', 'inReviewQuantity', 'pendingQuantity']
const quantityDetailLabels = ['需求数量', '已发布数量', '审批中数量', '待发布数量']

it.each(['Standard', 'NonStandard', 'Electrical'] as const)('%s 保留列顺序，旧版不再自动添加数量明细，个人选择可保存和恢复默认', async kind => {
  const username = 'quantity-settings'
  const key = 'upton-plm:bom-columns:' + username + ':' + kind
  const base = ['name', 'drawingNumber', 'quantity', 'quantityReference']
  const settings = (details: string[]) => ({
    visible: [...base, ...details], order: [...base, ...quantityDetailKeys], standardFiles: true, releaseQuantities: true,
  })
  const open = () => mount(BomManager, {
    props: { standard: [], nonStandard: [], electrical: [], declarations: [], requestedBomKind: kind,
      token: 'test-token', projectId: 'project', username, pending: false },
    global: { plugins: [ElementPlus] },
  })
  const headers = () => wrapper.findAll('.pdm-bom-table th').map(th => th.text()).filter(text => text && text !== '序号')
  const expected = ['物料名称', '物料编码', '数量', '累计已发  单套总/源']
  window.localStorage.setItem(key, JSON.stringify({ visible: base, order: base, standardFiles: true }))
  let wrapper = open()
  try {
    await flushPromises()
    expect(headers()).toEqual(expected)
    wrapper.unmount()
    window.localStorage.setItem(key, JSON.stringify(settings(['inReviewQuantity'])))
    wrapper = open()
    await flushPromises()
    expect(headers()).toEqual([...expected, '审批中数量'])
    wrapper.unmount()
    const legacy = JSON.stringify(settings(quantityDetailKeys))
    window.localStorage.setItem(key, legacy)
    wrapper = open()
    await flushPromises()
    expect(headers()).toEqual(expected)
    expect(window.localStorage.getItem(key)).toBe(legacy)
    const dialogButton = (text: string) => wrapper.findAll('.el-dialog button').find(button => button.text() === text)!
    await wrapper.get('.pdm-bom-column-settings-action').trigger('click')
    for (const label of quantityDetailLabels) {
      const option = wrapper.findAll('.pdm-column-settings-list label').find(item => item.text() === label)!
      const box = option.get<HTMLInputElement>('input[type=checkbox]')
      expect(box.element.checked).toBe(false)
      await box.setValue(true)
    }
    await dialogButton('保存').trigger('click')
    await flushPromises()
    expect(headers()).toEqual([...expected, ...quantityDetailLabels])
    wrapper.unmount()
    wrapper = open()
    await flushPromises()
    expect(headers()).toEqual([...expected, ...quantityDetailLabels])
    await wrapper.get('.pdm-bom-column-settings-action').trigger('click')
    await dialogButton('恢复默认').trigger('click')
    await dialogButton('保存').trigger('click')
    await flushPromises()
    expect(headers().filter(label => quantityDetailLabels.includes(label))).toEqual([])
    expect(headers()).toContain('累计已发  单套总/源')
    expect(wrapper.get('.bom-quantity-summary').findAll('strong')).toHaveLength(4)
  } finally { wrapper.unmount(); window.localStorage.removeItem(key) }
})

it.each(['Standard', 'NonStandard', 'Electrical'] as const)('%s 按套分批发布和单套用量差异分别着色', async kind => {
  const item: BomItem = { id: 'cylinder', kind, sequence: 1, drawingNumber: 'A-001', name: '气缸',
    quantity: 4, unit: '001', revision: 'A', complete: true, sourceDocumentId: 'model-1' }
  const line = { sourceBomItemIds: [item.id], targetQuantity: 20, publishedQuantity: 8, inReviewQuantity: 0, quantity: 12 }
  materialApi.requestJson.mockImplementation(async (path: string) => path.endsWith('/set-quantities') ? [{ ...line }] : [])
  const wrapper = mount(BomManager, { props: {
    standard: kind === 'Standard' ? [item] : [], nonStandard: kind === 'NonStandard' ? [item] : [],
    electrical: kind === 'Electrical' ? [item] : [], sourceData: [{ ...item, quantity: 3 }],
    declarations: [], pending: false, token: 'first', projectId: 'project', requestedBomKind: kind,
  } })
  const cell = () => wrapper.get('.pdm-bom-table .pdm-bom-quantity-reference-line')
  try {
    await flushPromises()
    expect(cell().get('.has-pending-release').text()).toBe('8')
    expect(cell().get('.is-total-source-mismatch').text()).toBe('4/3')
    expect(cell().find('.is-published').exists()).toBe(false)
    Object.assign(line, { inReviewQuantity: 12, quantity: 0 })
    await wrapper.setProps({ token: 'reviewing' })
    await flushPromises()
    expect(cell().find('.is-published, .has-pending-release').exists()).toBe(false)
    expect(cell().get('.is-total-source-mismatch').text()).toBe('4/3')
    Object.assign(line, { publishedQuantity: 20, inReviewQuantity: 0 })
    await wrapper.setProps({ token: 'approved' })
    await flushPromises()
    expect(cell().get('.is-published').text()).toBe('20')
    expect(cell().get('.is-total-source-mismatch').text()).toBe('4/3')
    expect(wrapper.get('.pdm-bom-quantity-reference').attributes('title')).toContain('已全部发布 · 单套总量与源数据不一致')
    await wrapper.setProps({ sourceData: [item] })
    await flushPromises()
    expect(cell().find('.is-total-source-mismatch').exists()).toBe(false)
    expect(cell().get('.is-published').text()).toBe('20')
  } finally { wrapper.unmount() }
})

it('分类默认展示发布总量与单套和源用量，悬停及顶部保留四项数量，切换类别后丢弃旧响应', async () => {
  const item: BomItem = { id: 'material-1', summaryItemIds: ['material-1', 'material-2'], kind: 'Standard',
    sequence: 1, drawingNumber: 'STD-1', name: '定位件', quantity: 31, unit: '001', revision: 'A', complete: true }
  const line = { materialKey: 'STD-1|001', materialCode: 'STD-1', name: '定位件', unit: '001', sourceBomItemIds: item.summaryItemIds,
    targetQuantity: 62, publishedQuantity: 58, inReviewQuantity: 2, quantity: 2, batchQuantity: 62, creditedQuantity: 58 }
  let resolveOld!: (value: typeof line[]) => void
  let requests = 0
  materialApi.requestJson.mockImplementation(async (path: string) => {
    if (path.endsWith('/Standard/set-quantities')) {
      if (++requests === 1) return [line]
      return new Promise<typeof line[]>(resolve => { resolveOld = resolve })
    }
    return []
  })
  const wrapper = mount(BomManager, { props: { standard: [item], nonStandard: [], electrical: [], declarations: [],
    pending: false, token: 'test-token', projectId: 'project', requestedBomKind: 'Standard' } })
  try {
    await flushPromises()
    expect(requests).toBe(1)
    const table = wrapper.get('.pdm-bom-table')
    const headers = table.findAll('th').map(th => th.text())
    expect(headers.slice(headers.indexOf('数量'), headers.indexOf('数量') + 2)).toEqual(['数量', '累计已发  单套总/源'])
    expect(headers).not.toContain('单套/源')
    expect(table.findAll('tbody td.pdm-bom-quantity')).toHaveLength(0)
    const reference = table.get('.pdm-bom-quantity-reference')
    expect(reference.text()).toBe('5831/—')
    expect(reference.get('.has-pending-release').text()).toBe('58')
    expect(reference.attributes('title')).toContain('需求数量 62 · 已发布数量 58 · 审批中数量 2 · 待发布数量 2')
    expect(reference.attributes('aria-label')).toBe(reference.attributes('title'))
    expect(wrapper.get('.bom-quantity-summary').text()).toContain('审批中数量 2')
    await wrapper.setProps({ token: 'changed' })
    await flushPromises()
    expect(requests).toBe(2)
    expect(table.get('.pdm-bom-quantity-reference').attributes('title')).not.toContain('已发布数量 58')
    expect(table.find('.has-pending-release, .is-published').exists()).toBe(false)
    await wrapper.findAll('[role=tab]').find(tab => tab.text().startsWith('非标件'))!.trigger('click')
    await flushPromises()
    resolveOld([line])
    await flushPromises()
    expect(wrapper.get('.bom-quantity-summary').text()).toContain('审批中数量 0')
  } finally {
    wrapper.unmount()
    materialApi.requestJson.mockResolvedValue([])
  }
})

vi.mock('../src/api', () => materialApi)

config.global.stubs = {
  ...config.global.stubs,
  Teleport: true,
  ElDrawer: {
    props: ['modelValue'],
    template: '<div v-if="modelValue"><header><slot name="header" /><slot name="footer" /></header><slot /></div>',
  },
}

function seedTypedKit() {
  materialApi.listEngineeringKits.mockResolvedValue([{
    id: 'kit-1', code: 'UKIT-000001', model: 'PK-MOUNT-01', name: '安装套件', brand: 'UPTON', currentReleasedRevisionId: 'release-1', revisions: [
      { id: 'release-1', versionNumber: 1, state: 'Released', components: [{id:'component-1',materialCode:'0102000001',materialName:'螺栓',specification:'M8',brand:'UPTON',quantity:5,unit:'001',isOptional:false},{id:'component-2',materialCode:'0102000002',materialName:'垫圈',specification:'D8',brand:'UPTON',quantity:2,unit:'001',isOptional:false}] },
      { id: 'draft-2', versionNumber: 2, state: 'Draft', components: [] },
    ],
  }])
  materialApi.expandEngineeringKit.mockImplementation(async (_id: string, input: { quantity: number }) => ({
    referenceId: 'typed-reference', kitId: 'kit-1', revisionId: 'release-1', kitCode: 'UKIT-000001', kitName: '安装套件', versionNumber: 1, kitQuantity: input.quantity,
    lines: [
      { kitComponentId: 'component-1', materialId: 'material-1', materialCode: '0102000001', materialName: '螺栓', quantity: 5 * input.quantity, unit: '001', material: '钢', specification: 'M8', brand: 'UPTON', isOptional: false },
      { kitComponentId: 'component-2', materialId: 'material-2', materialCode: '0102000002', materialName: '垫圈', quantity: 2 * input.quantity, unit: '001', material: '钢', specification: 'D8', brand: 'UPTON', isOptional: false },
    ],
  }))
}

async function expandBomGroups(wrapper: ReturnType<typeof mount>) {
  for (let depth = 0; depth < 4; depth++) {
    const buttons = wrapper.findAll('.pdm-bom-table button[aria-expanded="false"]:not([aria-haspopup])')
    if (!buttons.length) return
    for (const button of buttons) await button.trigger('click')
    await flushPromises()
  }
}

async function confirmTypedKit(wrapper: ReturnType<typeof mount>) {
  await wrapper.findAll('button').find(button => button.text() === '确认添加到BOM')!.trigger('click')
  await flushPromises()
}

describe('BomManager', () => {
  async function dragBomHandle(handle:Element,target:Element,after=false) {
    Object.defineProperty(document,'elementFromPoint',{configurable:true,value:()=>target})
    const bounds=vi.spyOn(target,'getBoundingClientRect').mockReturnValue({top:100,left:0,width:720,height:40,bottom:140,right:720,x:0,y:100,toJSON:()=>({})} as DOMRect)
    const event=(type:string)=>{const value=new MouseEvent(type,{bubbles:true,button:0,clientX:20,clientY:after?130:110});Object.defineProperty(value,'pointerId',{value:77});return value}
    handle.dispatchEvent(event('pointerdown'));await flushPromises()
    document.dispatchEvent(event('pointermove'));await flushPromises()
    document.dispatchEvent(event('pointerup'));await flushPromises();bounds.mockRestore()
  }
  function groupedActionRows(type:'kit'|'relation'):BomItem[] {
    const row=(id:string,sequence:number):BomItem=>({id,kind:'Standard',summaryItemIds:[id],summaryFingerprint:'v1-'+id,sequence,drawingNumber:id,name:id,quantity:1,unit:'001',revision:'W1',complete:true,source:'Manual'})
    const allocation=(id:string,code:string)=>({id,name:'组合'+id,quantity:1,revisionId:'recipe',revisionVersion:1,groups:[{groupId:'accessory',groupName:'配件',optionIds:[code],confirmNoAccessory:false,options:[{optionId:code,materialCode:code,materialName:code,unitCode:'001',quantityMode:'PerMainQuantity' as const,quantityPerSet:1,quantity:1}]}]})
    if(type==='relation')return [row('FIRST',1),{...row('MAIN',2),drawingNumber:'MOTOR',quantity:2,relationAllocations:[allocation('A','ACC-A'),allocation('B','ACC-B')]},row('MIDDLE',3),
      {...row('ACC-A',4),source:'MaterialRelation',relationMainBomItemId:'MAIN'},{...row('ACC-B',5),source:'MaterialRelation',relationMainBomItemId:'MAIN'},row('LAST',6),{...row('UNRELATED',7),drawingNumber:'MOTOR',quantity:8}]
    const kit={source:'EngineeringKit' as const,engineeringKitId:'kit-1',engineeringKitReferenceId:'kit-ref',engineeringKitRevisionId:'release-1',engineeringKitCode:'UKIT-000001',engineeringKitVersionNumber:1}
    return [row('FIRST',1),{...row('PART-A',2),...kit,engineeringKitComponentId:'component-1',quantity:5},row('MIDDLE',3),
      {...row('PART-B',4),...kit,engineeringKitComponentId:'component-2',quantity:2},{...row('KIT-ACC',5),source:'MaterialRelation',relationMainBomItemId:'kit-ref'},row('LAST',6),{...row('UNRELATED',7),drawingNumber:'PART-A',quantity:8}]
  }
  it.each(['kit','relation'] as const)('%s父行可整组拖动和插入独立物料，共用组合、配件和数量保持不变',async type=>{
    seedTypedKit();showDetailedColumns()
    const originals=groupedActionRows(type),before=JSON.stringify(originals)
    const wrapper=mount(BomManager,{props:{standard:originals,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
    await flushPromises()
    const parent=()=>type==='kit'?wrapper.get('tr.pdm-bom-kit-group[data-configuration="统一配置"]'):wrapper.get('tr.pdm-bom-relation-group[data-configuration="组合B"]')
    expect(parent().find('.pdm-bom-row-drag-handle').exists()).toBe(true)
    await parent().get('.pdm-bom-insert-button').trigger('click');await flushPromises()
    const inserted=wrapper.get('tr.is-inserted-row');const previous=inserted.element.previousElementSibling
    expect(previous?.textContent).toContain(type==='kit'?'UKIT-000001':'MOTOR')
    expect((inserted.get('input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    await inserted.get('.pdm-bom-delete-draft-button').trigger('click');await flushPromises()
    const first=wrapper.get('tr[data-row-index="0"]')
    await dragBomHandle(parent().get('.pdm-bom-row-drag-handle').element,first.element)
    await wrapper.get('.pdm-bom-save-action').trigger('click');await flushPromises()
    const saved=wrapper.emitted('save')!.at(-1)![1] as BomItem[]
    expect(saved.map(item=>item.id)).toEqual([originals[1]!.id,originals[3]!.id,originals[4]!.id,'FIRST','MIDDLE','LAST','UNRELATED'])
    expect(saved.map(item=>item.sequence)).toEqual([1,2,3,4,5,6,7])
    for(const item of originals){const next=saved.find(row=>row.id===item.id)!;expect(next.quantity).toBe(item.quantity);expect(next.engineeringKitReferenceId).toBe(item.engineeringKitReferenceId);expect(next.relationMainBomItemId).toBe(item.relationMainBomItemId);expect(next.relationAllocations).toEqual(item.relationAllocations)}
    expect(JSON.stringify(originals)).toBe(before);wrapper.unmount()
  })
  it('普通物料拖到已展开套件子料处按整组定位，不会加入套件',async()=>{
    seedTypedKit();showDetailedColumns()
    const originals=groupedActionRows('kit')
    const wrapper=mount(BomManager,{props:{standard:originals,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
    await flushPromises();await wrapper.get('button[aria-label="展开套件 UKIT-000001"]').trigger('click');await flushPromises()
    const source=wrapper.get('tr[data-row-index="5"] .pdm-bom-row-drag-handle'),child=wrapper.get('tr.is-group-child')
    await dragBomHandle(source.element,child.element,true)
    const roots=wrapper.findAll('.pdm-bom-table tbody>tr').filter(row=>!row.classes().includes('is-group-child')&&!row.classes().includes('is-quick-entry'))
    expect(roots.map(row=>row.text())).toEqual([expect.stringContaining('FIRST'),expect.stringContaining('UKIT-000001'),expect.stringContaining('LAST'),expect.stringContaining('MIDDLE'),expect.stringContaining('UNRELATED')])
    await wrapper.get('.pdm-bom-save-action').trigger('click');const saved=wrapper.emitted('save')!.at(-1)![1] as BomItem[]
    expect(saved.find(row=>row.id==='LAST')?.engineeringKitReferenceId).toBeUndefined();expect(saved.filter(row=>row.engineeringKitReferenceId==='kit-ref').map(row=>row.quantity)).toEqual([5,2]);wrapper.unmount()
  })
  it('只读BOM和保存期间不允许操作分组拖拽与插入',async()=>{
    seedTypedKit()
    const wrapper=mount(BomManager,{props:{standard:groupedActionRows('kit'),nonStandard:[],electrical:[],declarations:[],pending:false,editable:false,token:'token',projectId:'project',requestedBomKind:'Standard'}})
    await flushPromises();expect(wrapper.find('tr.pdm-bom-kit-group .pdm-bom-row-actions').exists()).toBe(false)
    await wrapper.setProps({editable:true,pending:true});await flushPromises()
    expect(wrapper.get('tr.pdm-bom-kit-group .pdm-bom-insert-button').attributes('disabled')).toBeDefined()
    await wrapper.get('tr.pdm-bom-kit-group .pdm-bom-row-drag-handle').trigger('pointerdown',{button:0,pointerId:77})
    expect(document.querySelector('.pdm-bom-drag-ghost')).toBeNull();expect(wrapper.emitted('save')).toBeUndefined();wrapper.unmount()
  })
  it('套件父行不等待整页关联检查即可改套数，二次确认后提交整套联动',async()=>{
    seedTypedKit()
    let resolveCheck!:(value:MaterialRelationCompleteness)=>void
    const check=new Promise<MaterialRelationCompleteness>(resolve=>{resolveCheck=resolve})
    materialApi.getMaterialRelationCompleteness.mockReturnValue(check)
    const base:BomItem={id:'kit-child-one',kind:'Standard',summaryItemIds:['kit-child-one'],summaryFingerprint:'one',sequence:1,drawingNumber:'0102000001',name:'螺栓',quantity:5,unit:'001',revision:'W1',complete:true,
      source:'EngineeringKit',engineeringKitId:'kit-1',engineeringKitReferenceId:'kit-main-ref',engineeringKitRevisionId:'release-1',engineeringKitCode:'UKIT-000001',engineeringKitVersionNumber:1,engineeringKitComponentId:'component-1'}
    const second:BomItem={...base,id:'kit-child-two',summaryItemIds:['kit-child-two'],summaryFingerprint:'two',sequence:2,drawingNumber:'0102000002',name:'垫圈',quantity:2,engineeringKitComponentId:'component-2'}
    const part:BomItem={id:'accessory',kind:'Standard',summaryItemIds:['accessory'],summaryFingerprint:'part',sequence:3,drawingNumber:'ACC',name:'套件配件',quantity:1,unit:'001',revision:'W1',complete:true,source:'MaterialRelation',relationMainBomItemId:'kit-main-ref'}
    const items=[base,second,part],after=items.map(row=>({...row,quantity:row.quantity*2}))
    materialApi.previewBomConfigurationQuantity.mockResolvedValue({confirmationToken:'kit-confirmation',items:after,changes:items.map(row=>({bomItemId:row.id,materialCode:row.drawingNumber,materialName:row.name,before:row.quantity,after:row.quantity*2,isAccessory:row===part,unit:row.unit}))})
    const wrapper=mount(BomManager,{props:{standard:items,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
    await flushPromises()
    const quantity=()=>wrapper.get('button[aria-label="修改套件数量 UKIT-000001 统一配置"]')
    expect(quantity().attributes('disabled')).toBeUndefined()
    const edit=async()=>{await quantity().trigger('click');await wrapper.get('input[aria-label="配置汇总数量"]').setValue('2');await wrapper.get('input[aria-label="配置汇总数量"]').trigger('keydown',{key:'Enter'});await flushPromises()}
    await edit();expect(wrapper.get('[aria-label="确认主料与配件同步修改"]').text()).toContain('安装套件')
    expect(wrapper.get('[aria-label="确认主料与配件同步修改"]').text()).toContain('套件配件')
    await wrapper.findAll('button').find(button=>button.text()==='取消')!.trigger('click');expect(quantity().text()).toBe('1 套')
    await edit();await wrapper.findAll('button').find(button=>button.text()==='确认同步修改')!.trigger('click');await flushPromises()
    expect(quantity().text()).toBe('2 套')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved=wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved[0]!.configurationQuantities).toEqual([{members:[{mainBomItemId:'kit-main-ref',allocationId:undefined}],quantity:2,expectedQuantity:1,confirmed:true,confirmationToken:'kit-confirmation'}])
    expect(saved.map(row=>row.quantity)).toEqual([5,2,1])
    resolveCheck({projectId:'project',isComplete:true,mainMaterialCount:0,incompleteGroupCount:0,mainMaterials:[]});await flushPromises();wrapper.unmount()
  })
  it('项目写权限异步就绪后重新加载关联检查',async()=>{
    materialApi.getMaterialRelationCompleteness.mockClear().mockResolvedValue({projectId:'project',isComplete:true,mainMaterialCount:0,incompleteGroupCount:0,mainMaterials:[]})
    const permissions=ref<readonly string[]>([projectCenterSchema,'project.tab.bom.view'])
    const wrapper=mount(BomManager,{props:{standard:[],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'},global:{provide:{[projectCenterAccessKey as symbol]:computed(()=>permissions.value)}}})
    await flushPromises();expect(materialApi.getMaterialRelationCompleteness).not.toHaveBeenCalled()
    permissions.value=[...permissions.value,'project.content.write'];await flushPromises()
    expect(materialApi.getMaterialRelationCompleteness).toHaveBeenCalledWith('project','token');wrapper.unmount()
  })
  it('关联配置数量先展示配件变化，取消不改值，确认后暂存并随保存提交',async()=>{
    const allocation={id:'allocation',name:'组合A',quantity:2,revisionId:'revision',revisionVersion:1,groups:[{groupId:'drive',groupName:'驱动器',optionIds:['option'],confirmNoAccessory:false,options:[{optionId:'option',materialCode:'DRIVE',materialName:'驱动器',unitCode:'001',quantityMode:'PerMainQuantity' as const,quantityPerSet:2,quantity:4}]}]}
    const main:BomItem={id:'main',kind:'Standard',summaryItemIds:['main'],summaryFingerprint:'main-v1',sequence:1,drawingNumber:'MOTOR',name:'电机',quantity:2,unit:'001',revision:'W1',complete:true,relationAllocations:[allocation]}
    const part:BomItem={...main,id:'part',summaryItemIds:['part'],summaryFingerprint:'part-v1',sequence:2,drawingNumber:'DRIVE',name:'驱动器',quantity:4,relationAllocations:[],source:'MaterialRelation',relationMainBomItemId:'main'}
    const check={mainBomItemId:'main',mainMaterialCode:'MOTOR',mainMaterialName:'电机',mainQuantity:2,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:true,allocations:[allocation],groups:[{groupId:'drive',groupName:'驱动器',isRequired:true,selectionMode:'Single' as const,maxSelection:1,isComplete:true,status:'已选配',expectedQuantity:4,actualQuantity:4,selectedOptionIds:['option'],reviewDecision:'Selected' as const,options:[{id:'option',materialId:'master-part',materialCode:'DRIVE',materialName:'驱动器',unitCode:'001',materialKind:'Standard' as const,quantityMode:'PerMainQuantity' as const,quantityPerSet:2,isDefault:false,sortOrder:1}]}]}
    materialApi.getMaterialRelationCompleteness.mockResolvedValue({projectId:'project',isComplete:true,mainMaterialCount:1,incompleteGroupCount:0,mainMaterials:[check]})
    const nextMain={...main,quantity:4,relationAllocations:[{...allocation,quantity:4}]}, nextPart={...part,quantity:8}
    materialApi.previewBomConfigurationQuantity.mockResolvedValue({changes:[{bomItemId:'main',materialCode:'MOTOR',materialName:'电机',before:2,after:4,isAccessory:false},{bomItemId:'part',materialCode:'DRIVE',materialName:'驱动器',before:4,after:8,isAccessory:true}],items:[nextMain,nextPart]})
    const wrapper=mount(BomManager,{props:{standard:[main,part],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
    await flushPromises()
    const edit=async()=>{await wrapper.get('button[aria-label="修改配置数量 MOTOR 组合A"]').trigger('click');await wrapper.get('input[aria-label="配置汇总数量"]').setValue('4');await wrapper.get('input[aria-label="配置汇总数量"]').trigger('keydown',{key:'Enter'});await flushPromises()}
    await edit();const dialog=wrapper.get('[aria-label="确认主料与配件同步修改"]');expect(dialog.text()).toContain('驱动器');expect(dialog.findAll('tbody tr')[1]!.text()).toContain('48')
    await dialog.findAll('button').find(button=>button.text()==='取消')!.trigger('click');await flushPromises()
    expect(wrapper.get('button[aria-label="修改配置数量 MOTOR 组合A"]').text()).toBe('2');expect(wrapper.emitted('save')).toBeUndefined()
    await edit();await wrapper.get('[aria-label="确认主料与配件同步修改"]').findAll('button').find(button=>button.text()==='确认同步修改')!.trigger('click');await flushPromises()
    expect(wrapper.get('button[aria-label="修改配置数量 MOTOR 组合A"]').text()).toBe('4')
    await wrapper.get('button[aria-label="展开配套 MOTOR"]').trigger('click');expect(wrapper.get('tr.is-group-child').text()).toContain('8')
    await wrapper.get('.pdm-bom-save-action').trigger('click');const saved=wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved[0].configurationQuantities).toEqual([{members:[{mainBomItemId:'main',allocationId:'allocation'}],quantity:4,expectedQuantity:2,confirmed:true}])
    expect(saved[0].editedFields).not.toContain('quantity');expect(main.quantity).toBe(2);expect(part.quantity).toBe(4)
    await wrapper.setProps({pending:true});await wrapper.setProps({standard:[nextMain,nextPart],pending:false});await flushPromises()
    expect(wrapper.get('button[aria-label="修改配置数量 MOTOR 组合A"]').text()).toBe('4');expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false);wrapper.unmount()
  })
  it.each(['Standard', 'Electrical'] as const)('%s物料行发布版本同步发布记录，并在新记录返回后更新', async kind => {
    showDetailedColumns()
    const prefix = kind === 'Standard' ? 'S' : 'E'
    const item: BomItem = { id: 'released-row', kind, sequence: 1, drawingNumber: 'PART-RELEASED', name: '已发布物料', quantity: 1, unit: '001', revision: 'W1', displayRevision: '未发布', complete: true }
    const added = { ...item, id: 'new-row', sequence: 2, drawingNumber: 'PART-NEW', name: '新物料' }
    const independent = { ...item, id: 'independent', sequence: 3, drawingNumber: 'PART-A', name: '独立版本物料', revision: 'A', displayRevision: 'A' }
    const release = (number: number) => ({ id: `rp-${number}`, number: `RP-${number}`, state: '已发布', scope: kind === 'Standard' ? 'StandardFormal' : 'ElectricalFormal', publishedAt: `2026-10-${10 + number}`,
      standardBomRevision: kind === 'Standard' ? `${prefix}-P700016-2-B0${number}` : undefined, electricalBomRevision: kind === 'Electrical' ? `${prefix}-P700016-2-B0${number}` : undefined,
      standardBomSnapshot: kind === 'Standard' ? [item, independent] : [], electricalBomSnapshot: kind === 'Electrical' ? [item, independent] : [], nonStandardBomSnapshot: [], versionBindings: [],
      steps: [], workflowVersion: 1, selectedBomItemIds: [item.id!], createsManufacturingBaseline: true, locksDocuments: false }) as ReleasePackageSummary
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? [item, added, independent] : [], electrical: kind === 'Electrical' ? [item, added, independent] : [], nonStandard: [], declarations: [], pending: false, editable: false, releasePackages: [release(6)] } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click')
    const index = wrapper.findAll('thead th').findIndex(header => header.text() === '发布版本')
    const cell = (code: string) => wrapper.findAll('tr[data-row-index]').find(row => row.text().includes(code))!.findAll('td')[index]!.text()
    expect(cell('PART-RELEASED')).toBe(`${prefix}-P700016-2-V06`)
    expect(cell('PART-NEW')).toBe('未发布')
    expect(cell('PART-A')).toBe('A')
    await wrapper.setProps({ releasePackages: [release(6), release(7)] })
    expect(cell('PART-RELEASED')).toBe(`${prefix}-P700016-2-V07`)
    expect(cell('PART-NEW')).toBe('未发布')
    wrapper.unmount()
  })
  it.each(['Standard', 'NonStandard', 'Electrical'] as const)('keeps %s actions beside the difference filters and available when filters close', async kind => {
    const item: BomItem = { id: 'part', sequence: 1, drawingNumber: 'PART', name: '已发布物料', quantity: 1, unit: '个', revision: 'A', complete: true }
    const wrapper = mount(BomManager, { props: {
      standard: [item], nonStandard: [item], electrical: [item], declarations: [], pending: false, editable: true,
      versions: [{ id: 'released', projectId: 'project', kind, versionNumber: 1, label: 'V01', state: 'Released', items: [item], createdBy: 'admin', updatedBy: 'admin', createdAt: '2026-10-27', updatedAt: '2026-10-27' }],
    } })
    const index = { Standard: 1, NonStandard: 2, Electrical: 3 }[kind]
    await wrapper.findAll('button[role="tab"]')[index]!.trigger('click')
    const toolbar = wrapper.get('.pdm-bom-selection-toolbar')
    expect(wrapper.find('.pdm-bom-comparison-filters').exists()).toBe(true)
    expect(toolbar.text()).toContain('刷新')
    const releaseInfo = wrapper.get('.pdm-bom-release-info')
    expect(releaseInfo.get('.pdm-bom-release-info-trigger').text()).toContain('发布信息')
    expect(releaseInfo.find('.pdm-bom-publish-actions').exists()).toBe(false)
    expect(toolbar.text()).not.toContain('对比已发布基线')
    await wrapper.findAll('.pdm-bom-version-picker button').find(button => button.text() === '收起差异')!.trigger('click')
    expect(wrapper.find('.pdm-bom-comparison-filters').exists()).toBe(false)
    expect(toolbar.get('.pdm-bom-save-action').text()).toContain('保存BOM')
    await wrapper.setProps({ versions: [] })
    expect(toolbar.text()).toContain('刷新')
  })

  it('发布包多选对比只读，退出后保留工作区草稿，切换分类清空对比', async () => {
    const versions = [1, 2, 3, 4].map(version => ({ id: `compare-v${version}`, projectId: 'project', kind: 'Standard' as const, versionNumber: version,
      label: `S-V0${version}`, state: 'Released' as const, items: [{ sequence: 1, drawingNumber: 'PART', name: '已发布零件', quantity: version, unit: '001', revision: 'A', complete: true }],
      createdBy: 'admin', updatedBy: 'admin', createdAt: `2026-10-${10 + version}`, updatedAt: `2026-10-${10 + version}` }))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], versions, pending: false, editable: true, token: 'token', projectId: 'project' }, global: { plugins: [ElementPlus] } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await wrapper.get('tr.is-quick-entry input[aria-label="物料名称"]').setValue('尚未保存的新物料')
    await wrapper.get('button[aria-label="选择发布包"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('.pdm-bom-release-picker-content>header .pdm-bom-start-release-comparison').exists()).toBe(true)
    for (const label of ['S-V03', 'S-V01', 'S-V02', 'S-V04']) await wrapper.get(`input[aria-label="对比 ${label}"]`).setValue(true)
    expect(wrapper.find('.bom-release-comparison').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-table').element.parentElement?.getAttribute('style') || '').not.toContain('display: none')
    expect(wrapper.get('input[aria-label="对比 S-V04"]').attributes('disabled')).toBeUndefined()
    await wrapper.get('.pdm-bom-start-release-comparison').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('.bom-release-comparison thead th strong').map(item => item.text())).toEqual(['S-V01', 'S-V02', 'S-V03', 'S-V04'])
    expect(wrapper.get('.pdm-bom-table').element.parentElement?.getAttribute('style')).toContain('display: none')
    expect(wrapper.find('.pdm-bom-save-action').exists()).toBe(false)
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.findAll('.pdm-bom-version-picker button').find(button => button.text() === '关闭对比')!.trigger('click')
    await wrapper.get('button[aria-label="选择发布包"]').trigger('click')
    await flushPromises()
    await wrapper.get('input[aria-label="对比 S-V03"]').setValue(false)
    await wrapper.get('input[aria-label="对比 S-V04"]').setValue(false)
    expect(wrapper.find('.bom-release-comparison').exists()).toBe(false)
    await wrapper.get('.pdm-bom-start-release-comparison').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('.bom-release-comparison thead th strong')).toHaveLength(2)
    await wrapper.findAll('.pdm-bom-version-picker button').find(button => button.text() === '关闭对比')!.trigger('click')
    expect(wrapper.get('.pdm-bom-table').element.parentElement?.getAttribute('style') || '').not.toContain('display: none')
    expect(wrapper.findAll('input[aria-label="物料名称"]').some(input => (input.element as HTMLInputElement).value === '尚未保存的新物料')).toBe(true)
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.get('input[aria-label="对比 S-V01"]').setValue(true)
    await wrapper.findAll('button[role="tab"]')[3]!.trigger('click')
    await flushPromises()
    expect(wrapper.find('.bom-release-comparison').exists()).toBe(false)
    wrapper.unmount()
  })

  it.each([
    ['Standard', 'S', 1], ['NonStandard', 'N', 2], ['Electrical', 'E', 3],
  ] as const)('%s关闭对比恢复原版本，单版选择立即退出对比', async (kind, prefix, tabIndex) => {
    const versions: BomVersion[] = [1, 2].map(number => ({ id: `version-${number}`, projectId: 'project', kind, versionNumber: number,
      label: `${prefix}-V0${number}`, state: 'Released', items: [{ sequence: 1, drawingNumber: 'PART', name: `历史版本物料${number}`, quantity: number, unit: '001', revision: 'A', complete: true }],
      createdBy: 'admin', updatedBy: 'admin', createdAt: `2026-10-0${number}`, updatedAt: `2026-10-0${number}` }))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], versions, pending: false, editable: true, token: 'token', projectId: 'project' }, global: { plugins: [ElementPlus] } })
    await wrapper.findAll('button[role="tab"]')[tabIndex]!.trigger('click')
    const versionPicker = wrapper.get('select[aria-label="选择BOM版本"]')
    await versionPicker.setValue('version-1')
    const startComparison = async () => {
      for (const number of [1, 2]) await wrapper.get(`input[aria-label="对比 ${prefix}-V0${number}"]`).setValue(true)
      await wrapper.get('.pdm-bom-release-picker-content>header .pdm-bom-start-release-comparison').trigger('click')
      await flushPromises()
      expect(wrapper.findAll('.bom-release-comparison thead th strong')).toHaveLength(2)
    }
    await startComparison()
    await wrapper.findAll('.pdm-bom-version-picker button').find(button => button.text() === '关闭对比')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('.bom-release-comparison').exists()).toBe(false)
    expect((versionPicker.element as HTMLSelectElement).value).toBe('version-1')
    expect(wrapper.get('.pdm-bom-table').isVisible()).toBe(true)
    expect(wrapper.get('.pdm-bom-table').text()).toContain('历史版本物料1')
    await startComparison()
    await versionPicker.setValue('version-2')
    await flushPromises()
    expect(wrapper.find('.bom-release-comparison').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-table').isVisible()).toBe(true)
    expect(wrapper.get('.pdm-bom-table').text()).toContain('历史版本物料2')
    expect(wrapper.find('.pdm-bom-release-picker-content[role="dialog"]').exists()).toBe(false)
    expect(wrapper.emitted('save')).toBeUndefined()
    wrapper.unmount()
  })

  it('第一页快捷录入插入当前页附近并自动定位高亮，不再追加到整个BOM末尾', async () => {
    const standard=Array.from({length:160},(_,i)=>({id:'paged-'+i,sequence:i+1,drawingNumber:'PART-'+i,name:'已有物料'+i,specification:'SPEC-'+i,quantity:1,unit:'001',revision:'W1',complete:true}))
    const wrapper=mount(BomManager,{props:{standard,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project'}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input=wrapper.get('tr.is-quick-entry input[aria-label="物料名称"]');await input.setValue('N');await flushPromises()
    expect(wrapper.get('.pdm-bom-pagination').text()).toContain('1 / 4')
    const inserted=wrapper.get('tr.is-inserted-row');expect(inserted.attributes('data-row-index')).toBe('0');expect(inserted.get('input[aria-label="物料名称"]').element).toHaveProperty('value','N')
    await inserted.get('input[aria-label="物料名称"]').setValue('NEW-ROW');await flushPromises();expect(wrapper.get('tr.is-inserted-row input[aria-label="物料名称"]').element).toHaveProperty('value','NEW-ROW')
    wrapper.unmount()
  })

  it('分页末行下方插入立即定位并显示新增空白行', async () => {
    const standard=Array.from({length:60},(_,i)=>({id:'insert-'+i,sequence:i+1,drawingNumber:'PART-'+i,name:'已有物料'+i,quantity:1,unit:'001',revision:'W1',complete:true}))
    const wrapper=mount(BomManager,{props:{standard,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project'}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click');await wrapper.get('button[aria-label="在第 50 行下方插入物料"]').trigger('click');await flushPromises()
    expect(wrapper.get('.pdm-bom-pagination').text()).toContain('2 / 2');expect(wrapper.get('tr.is-inserted-row').attributes('data-row-index')).toBe('50')
    wrapper.unmount()
  })

  it.each(['物料编码', '型号'])('已停用套件不能通过%s新增引用，已有套件子料保留', async field => {
    seedTypedKit()
    const kits = await materialApi.listEngineeringKits('token',true)
    materialApi.listEngineeringKits.mockResolvedValue(kits.map((kit: { isActive?: boolean }) => ({...kit,isActive:false})))
    const warning=vi.spyOn(ElMessage,'warning')
    const wrapper=mount(BomManager,{props:{standard:[{id:'old-line',sequence:1,drawingNumber:'0102000001',name:'原套件子料',quantity:2,unit:'001',revision:'W1',complete:true,source:'EngineeringKit',engineeringKitReferenceId:'old-ref'}],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project'}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input=wrapper.get(`tr.is-quick-entry input[aria-label="${field}"]`)
    await input.setValue(field==='型号'?'PK-MOUNT-01':'UKIT-000001');await input.trigger('keydown',{key:'Enter'});await flushPromises()
    expect(warning).toHaveBeenLastCalledWith('套件已停用，请恢复启用后再引用。')
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled()
    await expandBomGroups(wrapper)
    expect(wrapper.text()).toContain('原套件子料')
    expect(wrapper.emitted('save')).toBeUndefined();wrapper.unmount()
  })

  it.each([1, 2, 3])('通过套件型号识别已发布套件并保留真实子料及套数（分类页%s）', async tab => {
    seedTypedKit()
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[tab]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="型号"]')
    await input.setValue(' pk-mount-01 ')
    await input.trigger('keydown', { key: 'Enter' }); await flushPromises()
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled()
    expect(wrapper.get('[aria-label="套件展开明细"]').text()).toContain('每套数量')
    await confirmTypedKit(wrapper)
    expect(materialApi.expandEngineeringKit).toHaveBeenCalledWith('kit-1', { revisionId: 'release-1', quantity: 1, selectedOptionalComponentIds: [] }, 'token')
    expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved.map(row => row.drawingNumber)).toEqual(['0102000001', '0102000002'])
    expect(saved.map(row => row.quantity)).toEqual([5, 2])
    expect(saved.every(row => row.engineeringKitRevisionId === 'release-1' && row.source === 'EngineeringKit')).toBe(true)
    wrapper.unmount()
  })

  it('同型号多个套件须选择，取消后保留原行并阻止误保存，再次选择替换原行', async () => {
    seedTypedKit()
    const kits = await materialApi.listEngineeringKits('token', true)
    materialApi.listEngineeringKits.mockResolvedValue([...kits, { ...kits[0], id: 'kit-2', code: 'UKIT-000002', name: '另一套件' }, { ...kits[0], id: 'unreleased', code: undefined, currentReleasedRevisionId: undefined }])
    const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    vi.spyOn(ElMessage, 'info').mockImplementation(() => undefined as never)
    const wrapper = mount(BomManager, { props: { standard: [{ sequence: 1, drawingNumber: '', name: '', quantity: 3, unit: '001', revision: 'W1', complete: false, isWearPart: true, parentDrawingNumber: 'PARENT' }], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]')
    await input.setValue('PK-MOUNT-01'); await input.trigger('blur'); await flushPromises()
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled();expect(wrapper.findAll('.pdm-kit-reference-list tbody tr')).toHaveLength(2)
    await wrapper.findAll('.pdm-material-reference-dialog button').find(button => button.text() === '取消')!.trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click'); expect(wrapper.emitted('save')).toBeUndefined()
    expect(warning).toHaveBeenLastCalledWith('套件型号尚未展开，请完成套件选择或重新识别后再保存BOM。')
    await input.trigger('blur'); await flushPromises()
    await wrapper.get('.pdm-kit-reference-list tbody tr').trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '确认添加到BOM')!.trigger('click'); await flushPromises()
    expect(materialApi.expandEngineeringKit).toHaveBeenCalledWith('kit-1', { revisionId: 'release-1', quantity: 3, selectedOptionalComponentIds: [] }, 'token')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved).toHaveLength(2); expect(saved.map(row => row.quantity)).toEqual([15,6]);expect(saved.every(row => row.isWearPart && row.parentDrawingNumber === 'PARENT')).toBe(true)
    wrapper.unmount()
  })

  it('套件引用列表支持按型号片段筛选并显示完整型号', async () => {
    seedTypedKit()
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '新增物料')!.trigger('click'); await flushPromises()
    await wrapper.get('.pdm-reference-kind-switch button:last-child').trigger('click'); await flushPromises()
    await wrapper.get('input[aria-label="搜索套件"]').setValue('mount');await flushPromises()
    expect(wrapper.get('.pdm-kit-reference-list').text()).toContain('PK-MOUNT-01');expect(wrapper.get('.pdm-kit-reference-list tbody').text()).toContain('UKIT-000001')
    await wrapper.get('input[aria-label="搜索套件"]').setValue('missing');expect(wrapper.get('.pdm-kit-reference-list tbody').text()).toContain('暂无已发布套件')
    wrapper.unmount()
  })

  it('型号查询延迟时重复失焦只请求一次且迟到响应不覆盖新型号', async () => {
    seedTypedKit();const kits = await materialApi.listEngineeringKits('token', true)
    let finish!: (value: unknown) => void
    materialApi.listEngineeringKits.mockReset().mockImplementation(() => new Promise(resolve => { finish = resolve }))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="型号"]')
    await input.setValue('PK-MOUNT-01');await input.trigger('blur');await input.trigger('blur');await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(materialApi.listEngineeringKits).toHaveBeenCalledTimes(1);expect(wrapper.emitted('save')).toBeUndefined()
    await input.setValue('OTHER');finish(kits);await flushPromises()
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled();expect(input.element).toHaveProperty('value','OTHER');expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('已展开的套件子料不再次按型号识别为另一套件', async () => {
    seedTypedKit()
    const wrapper = mount(BomManager, { props: { standard: [{sequence:1,drawingNumber:'0102000001',name:'套件子料',quantity:1,unit:'001',revision:'W1',complete:true,source:'EngineeringKit',engineeringKitReferenceId:'existing-ref'}], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token:'token',projectId:'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await expandBomGroups(wrapper)
    const input=wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]');await input.setValue('PK-MOUNT-01');await input.trigger('blur');await flushPromises()
    expect(materialApi.listEngineeringKits).not.toHaveBeenCalled();expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled();wrapper.unmount()
  })

  it('普通料品在数量尚未填写时仍可按型号匹配', async () => {
    const wrapper=mount(BomManager,{props:{standard:[{sequence:1,drawingNumber:'',name:'',quantity:0,unit:'001',revision:'W1',complete:false}],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project'}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input=wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]');await input.setValue('ORDINARY');await input.trigger('blur');await flushPromises()
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledWith('token','specification','ORDINARY');wrapper.unmount()
  })

  it('无套件查看权限时仍执行普通料品型号匹配', async () => {
    materialApi.listEngineeringKits.mockRejectedValue(new Error('无标准库查看权限'))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="型号"]');await input.setValue('ORDINARY');await input.trigger('blur');await flushPromises()
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledWith('token','specification','ORDINARY');expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled();expect(input.element).toHaveProperty('value','ORDINARY')
    wrapper.unmount()
  })

  it.each([1, 2, 3])('输入套件料号后按已发布版本展开，保留来源并仅保存真实子料（分类页%s）', async tab => {
    seedTypedKit()
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[tab]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue(' ukit-000001 ')
    await input.trigger('blur')
    await flushPromises()
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled()
    await confirmTypedKit(wrapper)
    expect(materialApi.listEngineeringKits).toHaveBeenCalledWith('token', true)
    expect(materialApi.expandEngineeringKit).toHaveBeenCalledWith('kit-1', { revisionId: 'release-1', quantity: 1, selectedOptionalComponentIds: [] }, 'token')
    expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
    expect(wrapper.findAll('tr.is-quick-entry')).toHaveLength(1)
    await expandBomGroups(wrapper)
    expect(wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')).toHaveLength(2)
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved.map(row => row.drawingNumber)).toEqual(['0102000001', '0102000002'])
    expect(saved.map(row => row.quantity)).toEqual([5, 2])
    expect(saved.every(row => row.source === 'EngineeringKit' && row.engineeringKitRevisionId === 'release-1' && row.engineeringKitReferenceId === 'typed-reference')).toBe(true)
    wrapper.unmount()
  })

  it('套件按输入套数乘算，保留上级和易损件标记，回车也可触发展开', async () => {
    seedTypedKit()
    const wrapper = mount(BomManager, { props: { standard: [{ sequence: 1, drawingNumber: '', name: '', quantity: 3, unit: '001', revision: 'W1', complete: false, parentDrawingNumber: 'PARENT', isWearPart: true }], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]')
    await input.setValue('UKIT-000001')
    await input.trigger('keydown', { key: 'Enter' })
    await flushPromises()
    expect(wrapper.get('[aria-label="套件展开明细"]').text()).toContain('15')
    await confirmTypedKit(wrapper)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved.map(row => row.quantity)).toEqual([15, 6])
    expect(saved.every(row => row.parentDrawingNumber === 'PARENT' && row.isWearPart)).toBe(true)
    wrapper.unmount()
  })

  it('不存在或未发布的套件保留输入并阻止虚拟料号保存', async () => {
    vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue('UKIT-999999')
    await input.trigger('blur')
    await flushPromises()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(materialApi.expandEngineeringKit).not.toHaveBeenCalled()
    expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(ElMessage.warning).toHaveBeenCalledWith(expect.stringContaining('未找到已发布的套件料号'))
    wrapper.unmount()
  })

  it('重复子料须确认，取消不增加行，确认后保留独立套件来源', async () => {
    seedTypedKit()
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel')
    const wrapper = mount(BomManager, { props: { standard: [{ id: 'existing', sequence: 1, drawingNumber: '0102000001', name: '原螺栓', quantity: 1, unit: '001', revision: 'W1', complete: true }], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue('UKIT-000001')
    await input.trigger('blur')
    await flushPromises()
    await confirmTypedKit(wrapper)
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('0102000001'), '重复料号确认', expect.any(Object))
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()
    confirm.mockResolvedValueOnce('confirm' as never)
    await input.trigger('blur')
    await flushPromises()
    await confirmTypedKit(wrapper)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved.filter(row => row.engineeringKitReferenceId === 'typed-reference')).toHaveLength(2)
    expect(saved.find(row => row.id === 'existing')?.quantity).toBe(1)
    expect(saved).toHaveLength(3)
    wrapper.unmount()
  })

  it.each(['Standard', 'NonStandard', 'Electrical'] as const)('汇总%s重复添加同一套件时不修改已有引用', async kind => {
    seedTypedKit()
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const existing: BomItem = { id: 'existing', summaryItemIds: ['existing'], summaryFingerprint: 'original', kind,
      sequence: 1, drawingNumber: '0102000001', name: '原螺栓', quantity: 5, unit: '001', material: '钢', revision: 'W1', complete: true,
      source: 'EngineeringKit', engineeringKitReferenceId: 'existing-reference', engineeringKitCode: 'UKIT-000001' }
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? [existing] : [], nonStandard: kind === 'NonStandard' ? [existing] : [],
      electrical: kind === 'Electrical' ? [existing] : [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : kind === 'NonStandard' ? 2 : 3]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue('UKIT-000001'); await input.trigger('blur'); await flushPromises()
    await confirmTypedKit(wrapper)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved.find(row => row.id === existing.id)).toMatchObject({ quantity: 5, engineeringKitReferenceId: 'existing-reference', editedFields: [] })
    const additions = saved.filter(row => !row.id)
    expect(additions).toHaveLength(2)
    expect(additions.map(row => row.quantity)).toEqual([5, 2])
    expect(additions.every(row => row.engineeringKitReferenceId === 'typed-reference' && !row.summaryItemIds?.length)).toBe(true)
    wrapper.unmount()
  })

  it.each(['Standard', 'NonStandard', 'Electrical'] as const)('汇总%s新增同料号普通物料时只累加已有行数量', async kind => {
    showDetailedColumns()
    const existing: BomItem = { id: 'existing', summaryItemIds: ['existing'], summaryFingerprint: 'original', kind,
      sequence: 1, drawingNumber: '0102000001', name: '已有物料', quantity: 1, unit: '001', material: '钢', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? [existing] : [], nonStandard: kind === 'NonStandard' ? [existing] : [],
      electrical: kind === 'Electrical' ? [existing] : [], declarations: [], pending: false, editable: true, projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : kind === 'NonStandard' ? 2 : 3]!.trigger('click')
    await wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]').setValue('0102000001')
    const draftRow = wrapper.findAll('tr[data-row-index]').find(row => !row.classes().includes('is-quick-entry') && row.find('input[aria-label="物料编码"]').exists())!
    await draftRow.get('input[aria-label="材质"]').setValue('钢')
    await draftRow.get('select[aria-label="设置0102000001影响阶段"]').setValue('Assembly')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved).toHaveLength(1)
    expect(saved[0]).toMatchObject({ id: existing.id, quantity: 2, editedFields: ['quantity'] })
    wrapper.unmount()
  })

  it('识别中重复失焦只展开一次，并阻止保存，迟到响应不覆盖新输入', async () => {
    seedTypedKit()
    let complete!: (value: unknown) => void
    materialApi.expandEngineeringKit.mockImplementationOnce(() => new Promise(resolve => { complete = resolve }))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue('UKIT-000001')
    await input.trigger('blur')
    await flushPromises()
    await input.trigger('blur')
    await wrapper.findAll('button').find(button => button.text() === '确认添加到BOM')!.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(materialApi.expandEngineeringKit).toHaveBeenCalledTimes(1)
    expect(wrapper.emitted('save')).toBeUndefined()
    await input.setValue('0102000003')
    complete({ lines: [] })
    await flushPromises()
    expect((input.element as HTMLInputElement).value).toBe('0102000003')
    expect(wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')).toHaveLength(1)
    wrapper.unmount()
  })

  it('套件展开失败保留确认框并允许重新确认重试', async () => {
    seedTypedKit()
    vi.spyOn(ElMessage, 'error').mockImplementation(() => undefined as never)
    materialApi.expandEngineeringKit.mockRejectedValueOnce(new Error('Failed to fetch'))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const input = wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
    await input.setValue('UKIT-000001')
    await input.trigger('blur')
    await flushPromises()
    await confirmTypedKit(wrapper)
    expect(ElMessage.error).toHaveBeenCalledWith('无法连接服务器，请检查网络后重试。')
    await input.trigger('blur')
    await flushPromises()
    await confirmTypedKit(wrapper)
    await expandBomGroups(wrapper)
    expect(wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')).toHaveLength(2)
    wrapper.unmount()
  })
  it.each(['Standard', 'Electrical'] as const)('stages reviewed %s inventory replacements and links only after BOM save', async kind => {
    showDetailedColumns()
    const original: BomItem = { id: 'inventory-old', summaryItemIds: ['inventory-old'], summaryFingerprint: 'before', kind,
      sequence: 1, drawingNumber: 'OLD', name: '旧物料', specification: 'ABC-100', brand: 'SMC', quantity: 4,
      unit: '个', revision: 'W1', complete: true, remark: '保留项目备注', sourceDocumentId: 'source-document' }
    const material = { id: 'inventory-new', materialCode: 'NEW', kind, name: '新物料', specification: 'ABC-110',
      brand: 'SMC', unitCode: '个', approvalStatus: 'Approved', isArchived: false, material: '铝', surfaceTreatment: '阳极氧化', weight: 2 } as PdmMaterial
    materialApi.listMaterialInventory.mockResolvedValue({ items: [{ organizationCode: '7', warehouseCode: '01', warehouseName: '常备仓',
      materialCode: 'NEW', itemName: '新物料', specification: 'ABC-110', brand: 'SMC', stockQuantity: 8, similarityPercent: 90,
      refreshedAt: '2026-10-15T00:00:00Z' }], total: 1 })
    materialApi.matchApprovedMaterials.mockResolvedValue([material])
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? [original] : [], nonStandard: [],
      electrical: kind === 'Electrical' ? [original] : [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click'); await flushPromises()
    await wrapper.get('.pdm-bom-inventory-action').trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(value => value.text() === '查看对比')!.trigger('click'); await flushPromises()
    await wrapper.get('.bom-inventory input[type="checkbox"]').setValue(true)
    await wrapper.findAll('button').find(value => value.text() === '确认替换')!.trigger('click'); await flushPromises()
    expect(materialApi.linkBomMaterials).not.toHaveBeenCalled()
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(original.drawingNumber).toBe('OLD')
    expect(wrapper.get('.pdm-bom-inventory-original').text()).toBe('原料号 OLD')
    expect(wrapper.get('.pdm-bom-inventory-original').attributes('title')).toBe('原料号 OLD')
    await wrapper.get('[aria-label="关闭库存推荐"]').trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = (wrapper.emitted('save')![0]![1] as BomItem[])[0]!
    expect(saved).toMatchObject({ drawingNumber: 'NEW', specification: 'ABC-110', name: '新物料', quantity: 4,
      unit: '个', revision: 'W1', remark: '保留项目备注', sourceDocumentId: 'source-document', summaryItemIds: ['inventory-old'], inventoryReplacementMaterialCode: 'NEW' })
    expect(saved.editedFields).toContain('drawingNumber')
    expect(saved.editedFields).toContain('specification')
    expect(saved.editedFields).toContain('inventoryReplacementMaterialCode')
    expect(saved.inventoryReplacementOriginalMaterialCode).toBe('OLD')
    expect(saved.editedFields).toContain('inventoryReplacementOriginalMaterialCode')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toContain('库存替换')
    await wrapper.setProps(kind === 'Standard' ? { standard: [{ ...saved, summaryFingerprint: 'after' }] } : { electrical: [{ ...saved, summaryFingerprint: 'after' }] })
    await flushPromises()
    expect(materialApi.linkBomMaterials).toHaveBeenCalledWith('project', ['inventory-old'], 'inventory-new', 'token')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toContain('库存替换')
    expect(wrapper.get('.pdm-bom-inventory-original').text()).toBe('原料号 OLD')
    const grouped = { ...saved, summaryFingerprint: 'grouped', inventoryReplacementOriginalMaterialCodes: ['OLD', 'OLD-2'] }
    await wrapper.setProps(kind === 'Standard' ? { standard: [grouped] } : { electrical: [grouped] })
    expect(wrapper.get('.pdm-bom-inventory-original').text()).toBe('原料号 OLD、OLD-2')
    const changed = { ...grouped, summaryFingerprint: 'changed', drawingNumber: 'OTHER' }
    await wrapper.setProps(kind === 'Standard' ? { standard: [changed] } : { electrical: [changed] })
    expect(wrapper.find('.pdm-bom-inventory-original').exists()).toBe(false)
    wrapper.unmount()
  })
  it('scans the full BOM despite search filters, and hides recommendations for read-only views', async () => {
    const rows = [1, 2].map(sequence => ({ id: `stock-${sequence}`, sequence, drawingNumber: `OLD-${sequence}`,
      name: '气缸', specification: `ABC-10${sequence}`, quantity: 1, unit: '个', revision: 'W1', complete: true }))
    materialApi.listMaterialInventory.mockResolvedValue({ items: [], total: 0, warehouseNames: ['常备仓'] })
    const wrapper = mount(BomManager, { props: { standard: rows, nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click'); await flushPromises()
    await wrapper.get('[aria-label="搜索BOM物料"]').setValue('无匹配结果')
    await wrapper.get('.pdm-bom-inventory-action').trigger('click'); await flushPromises()
    expect(materialApi.listMaterialInventory.mock.calls.filter(([filters]) => filters.similarSpecification)).toHaveLength(2)
    expect(wrapper.findAll('.bom-inventory__existing-table tbody tr')).toHaveLength(0)
    expect(wrapper.text()).toContain('暂无有库存推荐的物料')
    await wrapper.setProps({ editable: false })
    expect(wrapper.find('.bom-inventory').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-inventory-action').exists()).toBe(false)
    wrapper.unmount()
  })

  it.each(['Standard', 'Electrical'] as const)('keeps nonexistent %s codes until explicit verification and permits applications before saving', async kind => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([
      { bomItemId: 'missing', status: 'CodeNotFound', material: null, candidates: [], issues: ['料号不存在'] },
    ])
    const item: BomItem = { id: 'missing', summaryItemIds: ['missing'], kind, sequence: 1,
      drawingNumber: 'INVALID', name: '零件', specification: 'MODEL', brand: '品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? [item] : [], nonStandard: [], electrical: kind === 'Electrical' ? [item] : [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click')
    await flushPromises()
    expect(item.drawingNumber).toBe('INVALID')
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenLastCalledWith('project', ['missing'], 'token', false)
    expect(wrapper.text()).toContain('INVALID')
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenLastCalledWith('project', ['missing'], 'token', true)
    expect(wrapper.find('.pdm-bom-table').text()).not.toContain('INVALID')
    expect(wrapper.get('.pdm-material-code-apply').text()).toBe('申请')
    materialApi.applyForBomMaterialCodes.mockResolvedValue([])
    await wrapper.get('.pdm-material-code-apply').trigger('click')
    await flushPromises()
    expect(materialApi.applyForBomMaterialCodes).toHaveBeenCalledWith('project', ['missing'], 'token')
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved[0]).toMatchObject({ drawingNumber: '', editedFields: ['drawingNumber'] })
    expect(item.drawingNumber).toBe('INVALID')
    wrapper.unmount()
  })

  it.each(['Standard', 'Electrical'] as const)('shows %s material application failures on the affected BOM row', async kind => {
    const blocked: BomItem = { id: 'blocked', kind, sequence: 1, drawingNumber: '', name: '停用候选物料',
      specification: 'STOP-A', brand: '品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const unaffected = { ...blocked, id: 'unaffected', sequence: 2, name: '其他物料', specification: 'OTHER-B' }
    const reason = '已存在料品：01020000232（分类 0102，已停用）。请先启用后复用。'
    materialApi.resolveBomMaterialCodes.mockResolvedValue([blocked, unaffected].map(item => ({
      bomItemId: item.id, status: 'NoMatch', material: null, candidates: [], issues: [],
    })))
    materialApi.applyForBomMaterialCodes.mockResolvedValueOnce([
      { bomItemId: 'blocked', status: 'ApplicationBlocked', material: null, candidates: [], issues: [reason] },
    ])
    const items = [blocked, unaffected]
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? items : [], nonStandard: [],
      electrical: kind === 'Electrical' ? items : [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click')
    await flushPromises()
    const row = (model: string) => wrapper.findAll('.pdm-bom-table tbody tr').find(entry => entry.text().includes(model))!
    await row('STOP-A').get('.pdm-material-code-apply').trigger('click')
    await flushPromises()
    const marker = 'button[aria-label="查看问题详情：料号申请受阻"]'
    expect(row('STOP-A').get(marker).attributes('title')).toBe(reason)
    expect(row('OTHER-B').find(marker).exists()).toBe(false)
    const filter = wrapper.get('select[aria-label="筛选异常类型"]')
    await filter.setValue('料号申请受阻')
    expect(row('OTHER-B')).toBeUndefined()
    await row('STOP-A').get(marker).trigger('click')
    expect(wrapper.get('.pdm-bom-issue-dialog').text()).toContain(reason)
    wrapper.unmount()
  })

  it.each(['Standard', 'Electrical'] as const)('flags %s duplicates and archived codes when checking materials', async kind => {
    const duplicate: BomItem = { id: 'duplicate', kind, sequence: 1, drawingNumber: '', name: '重复物料',
      specification: 'DUPLICATE-MODEL', brand: '常用品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const archived = { ...duplicate, id: 'archived', sequence: 2, drawingNumber: kind === 'Standard' ? '01020000232' : '', name: '停用物料', specification: 'ARCHIVED-MODEL' }
    const ordinary = { ...duplicate, id: 'ordinary', sequence: 3, name: '普通物料', specification: 'ORDINARY-MODEL' }
    const reason = '按全局查重规则（型号+品牌）已存在料品：01020000231（已批准）、01020000233（已批准）。请核对后引用。'
    materialApi.resolveBomMaterialCodes.mockResolvedValueOnce([]).mockResolvedValueOnce([
      { bomItemId: 'duplicate', status: 'Ambiguous', material: null, candidates: [], issues: [reason] },
      kind === 'Standard'
        ? { bomItemId: 'archived', status: 'ValidationFailed', material: { materialCode: archived.drawingNumber, isArchived: true, approvalStatus: 'Approved' }, candidates: [], issues: ['料品主档已归档'] }
        : { bomItemId: 'archived', status: 'ApplicationBlocked', hasArchivedDuplicate: true, material: null, candidates: [], issues: ['重复料品 01020000232 已停用，请启用后复用。'] },
      { bomItemId: 'ordinary', status: 'NoMatch', material: null, candidates: [], issues: [] },
    ])
    materialApi.applyForBomMaterialCodes.mockClear()
    const items = [duplicate, archived, ordinary]
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? items : [], nonStandard: [],
      electrical: kind === 'Electrical' ? items : [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    const row = (model: string) => wrapper.findAll('.pdm-bom-table tbody tr').find(entry => entry.text().includes(model))!
    const duplicateMarker = row('DUPLICATE-MODEL').get('button[aria-label="查看问题详情：料品重复"]')
    expect(duplicateMarker.classes()).toContain('is-critical')
    expect(duplicateMarker.attributes('title')).toBe(reason)
    const archivedMarker = row('ARCHIVED-MODEL').get('button[aria-label="查看问题详情：料品已停用"]')
    expect(archivedMarker.classes()).toContain('is-critical')
    expect(archivedMarker.attributes('title')).toContain('01020000232 已停用')
    await archivedMarker.trigger('click')
    expect(wrapper.get('.pdm-bom-issue-dialog').text()).toContain('请启用后复用')
    expect(row('ORDINARY-MODEL').find('.is-critical').exists()).toBe(false)
    expect(materialApi.applyForBomMaterialCodes).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it.each(['切换项目', '撤销编辑权限', '主档校验失败'])('%s时保留原始料号', async scenario => {
    let finish!: () => void
    materialApi.resolveBomMaterialCodes.mockImplementationOnce(() => new Promise(resolve => {
      finish = () => resolve([{ bomItemId: 'check', status: scenario === '主档校验失败' ? 'ValidationFailed' : 'CodeNotFound',
        material: null, candidates: [], issues: ['校验异常'] }])
    })).mockResolvedValue([])
    const standard: BomItem[] = [{ id: 'check', kind: 'Standard', sequence: 1, drawingNumber: 'SAFE-CODE',
      name: '核对物料', specification: 'MODEL', brand: '品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }]
    const wrapper = mount(BomManager, { props: { standard, nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'first', requestedBomKind: 'Standard' } })
    await flushPromises()
    if (scenario === '切换项目') await wrapper.setProps({ projectId: 'second', standard: [{ ...standard[0] }] })
    if (scenario === '撤销编辑权限') await wrapper.setProps({ editable: false })
    finish()
    await flushPromises()
    expect(wrapper.get('.pdm-bom-table').text()).toContain('SAFE-CODE')
    expect(wrapper.find('.pdm-bom-discard-action').exists()).toBe(false)
    expect(wrapper.emitted('save')).toBeUndefined()
    wrapper.unmount()
  })

  it('fills a uniquely matched code only on explicit verification and saves it as an edited field', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{ bomItemId: 'unique', status: 'Matched',
      material: { materialCode: '01020000123' }, candidates: [{ materialCode: '01020000123' }], issues: [] }])
    const wrapper = mount(BomManager, { props: { standard: [{ id: 'unique', summaryItemIds: ['unique'],
      kind: 'Standard', sequence: 1, drawingNumber: '', name: '唯一物料', specification: 'MODEL', quantity: 1,
      unit: '001', revision: 'W1', complete: true }], nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await flushPromises()
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect(wrapper.find('.pdm-bom-table').text()).toContain('01020000123')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')![0]![1] as BomItem[])[0]).toMatchObject({ drawingNumber: '01020000123', editedFields: ['drawingNumber'] })
    wrapper.unmount()
  })

  it('removes deleted summary rows during refresh while retaining unrelated unsaved edits', async () => {
    showDetailedColumns()
    const items: BomItem[] = ['keep', 'delete'].map((id, index) => ({ id, summaryItemIds: [id],
      summaryFingerprint: 'old', kind: 'Standard', sequence: index + 1, drawingNumber: id,
      name: id, brand: '旧品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }))
    const wrapper = mount(BomManager, { props: { standard: items, nonStandard: [], electrical: [],
      declarations: [], pending: false, editable: true } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await wrapper.findAll('button[aria-label="编辑品牌"]')[0]!.trigger('click')
    await wrapper.get('input[aria-label="内联编辑品牌"]').setValue('保留修改')
    await wrapper.get('input[aria-label="内联编辑品牌"]').trigger('keydown.enter')
    await wrapper.setProps({ standard: [{ ...items[0]!, summaryFingerprint: 'new', quantity: 2 }] })
    expect(wrapper.findAll('button[aria-label="编辑品牌"]')).toHaveLength(1)
    expect(wrapper.get('button[aria-label="编辑品牌"]').text()).toBe('保留修改')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved).toHaveLength(1)
    expect(saved[0]).toMatchObject({ id: 'keep', brand: '保留修改', quantity: 2, summaryFingerprint: 'new' })
    wrapper.unmount()
  })

  it('全部异常筛选与品牌叠加，排除正常及仅不发布的物料，切换无需重新核对', async () => {
    const standard: BomItem[] = ['GOOD', 'SKIP', 'BAD', 'OTHER'].map((id, index) => ({
      id, sequence: index + 1, kind: 'Standard', drawingNumber: id, name: id, specification: 'MODEL',
      brand: id === 'OTHER' ? '乙' : '甲', quantity: 1, unit: '001', revision: 'W1', complete: true, releaseExcluded: id === 'SKIP',
    }))
    materialApi.resolveBomMaterialCodes.mockResolvedValue(standard.map(({ id }) => ({
      bomItemId: id!, status: id === 'BAD' || id === 'OTHER' ? 'CodeNotFound' : 'Verified',
      material: null, candidates: [], application: null, issues: [],
    })))
    const wrapper = mount(BomManager, { props: { standard, nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: false, token: 'token', projectId: 'project', requestedBomKind: 'Standard' } })
    await flushPromises()
    const table = wrapper.get('.pdm-bom-table tbody')
    const type = wrapper.get('select[aria-label="筛选异常类型"]')
    expect(type.get('option[value="*"]').text()).toBe('全部异常 (2)')
    expect(type.text()).toContain('料号不存在 (2)')
    const calls = materialApi.resolveBomMaterialCodes.mock.calls.length
    await wrapper.get('select[aria-label="筛选品牌"]').setValue('甲')
    expect(type.get('option[value="*"]').text()).toBe('全部异常 (1)')
    await type.setValue('料号不存在')
    expect(table.text()).toContain('BAD')
    expect(table.text()).not.toMatch(/GOOD|SKIP|OTHER/)
    await type.setValue('')
    expect(table.text()).toContain('GOOD')
    expect(table.text()).not.toContain('OTHER')
    await type.setValue('*')
    await wrapper.findAll('.pdm-bom-filters button').find(btn => btn.text() === '清空筛选')!.trigger('click')
    expect((type.element as HTMLSelectElement).value).toBe('')
    expect(table.text()).toContain('OTHER')
    expect(materialApi.resolveBomMaterialCodes.mock.calls).toHaveLength(calls)
    wrapper.unmount()
  })

  it('多项缺失按物料行去重，异常类型切换和零结果保持同步', async () => {
    const items: BomItem[] = ['缺两项', '缺材质', '正常'].map((name, i) => ({
      id: 'part-' + i, name, sequence: i + 1, drawingNumber: 'NS-' + i, kind: 'NonStandard',
      material: i === 2 ? '钢' : '', quantity: i ? 1 : 0, unit: '001', revision: 'W1', complete: !!i,
    }))
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: items, electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project', requestedBomKind: 'NonStandard' } })
    await flushPromises()
    const type = wrapper.get('select[aria-label="筛选异常类型"]')
    const table = wrapper.get('.pdm-bom-table tbody')
    expect(type.get('option[value="*"]').text()).toBe('全部异常 (2)')
    expect(type.text()).toContain('缺少数量 (1)')
    expect(type.text()).toContain('缺少材质 (2)')
    await type.setValue('缺少数量')
    expect(table.text()).toContain('缺两项')
    expect(table.text()).not.toContain('NS-1')
    await type.setValue('缺少材质')
    expect(table.text()).toContain('NS-1')
    await wrapper.get('input[aria-label="搜索BOM物料"]').setValue('NS-2')
    expect(type.get('option[value="*"]').text()).toBe('全部异常 (0)')
    expect(type.text()).toContain('缺少材质 (0)')
    expect(table.text()).toContain('没有符合当前筛选条件')
    await type.setValue('')
    expect(table.text()).toContain('NS-2')
    wrapper.unmount()
  })

  it('checks every summary instance without selecting the row when a hidden instance fails', async () => {
    materialApi.resolveBomMaterialCodes.mockImplementation(async (_project, ids: string[]) => ids.map(id => ({
      bomItemId: id, status: id === 'coded' ? 'Verified' : 'CodeNotFound', material: null,
      candidates: [], application: null, issues: id === 'coded' ? [] : ['料号不存在于料品主档'],
    })))
    const item: BomItem = { id: 'coded', summaryItemIds: ['coded', 'uncoded-1', 'uncoded-2'], summaryFingerprint: 'summary-v1',
      kind: 'Standard', sequence: 1, drawingNumber: '01021000088', name: 'HFC71-50', specification: 'HFC71-50', brand: '国优',
      quantity: 3, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, { props: { standard: [item], nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await flushPromises()
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledWith('project-1', item.summaryItemIds, 'token', false)
    expect(wrapper.find('button[aria-label="查看问题详情：料号不存在"]').exists()).toBe(true)
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect((wrapper.get('tbody tr:not(.is-quick-entry) input[type="checkbox"]').element as HTMLInputElement).checked).toBe(false)
    materialApi.resolveBomMaterialCodes.mockClear()
    await wrapper.setProps({ standard: [{ ...item, quantity: 4, summaryItemIds: [...item.summaryItemIds!, 'uncoded-3'], summaryFingerprint: 'summary-v2' }] })
    await flushPromises()
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledWith('project-1', [...item.summaryItemIds!, 'uncoded-3'], 'token', false)
    wrapper.unmount()
  })

  it('does not hide a failed summary instance behind a matched instance', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([
      { bomItemId: 'matched', status: 'Matched', material: null, candidates: [], application: null, issues: [] },
      { bomItemId: 'invalid', status: 'ValidationFailed', material: null, candidates: [], application: null, issues: ['品牌与料品主档不一致'] },
    ])
    const wrapper = mount(BomManager, { props: { standard: [{ id: 'matched', summaryItemIds: ['matched', 'invalid'],
      kind: 'Standard', sequence: 1, drawingNumber: '01021000088', name: 'HFC71-50', specification: 'HFC71-50', brand: '国优',
      quantity: 2, unit: '001', revision: 'W1', complete: true }], nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('品牌与料品主档不一致')
    wrapper.unmount()
  })

  it('confirms selected U9 attributes into BOM working rows without changing unselected properties', async () => {
    materialApi.queryU9Material.mockResolvedValue({ responseCode: 0, items: [{ u9ItemCode: '01021000086', u9Material: 'U9材质', u9Weight: 4.93 }] })
    const item: BomItem = { id: 'u9-diff', kind: 'Standard', sequence: 1, drawingNumber: '01021000086', name: '显示器', material: '旧材质', weight: '4.929', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, { props: { standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token' } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    await wrapper.get('tbody tr:not(.is-quick-entry) input[type="checkbox"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '按U9校正')!.trigger('click')
    await flushPromises()
    const dialog = wrapper.get('[aria-label="按U9校正BOM属性"]')
    expect(wrapper.emitted('save')).toBeUndefined()
    await dialog.get('input[aria-label="01021000086 材质"]').setValue(true)
    await dialog.findAll('button').find(button => button.text() === '确认保存')!.trigger('click')
    const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(saved[0]?.material).toBe('U9材质')
    expect(saved[0]?.weight).toBe('4.929')
    expect(item.material).toBe('旧材质')
    wrapper.unmount()
  })
  it('marks only fields filled by the material master on the standard BOM', async () => {
    showDetailedColumns()
    const item = { id: 'master-item', kind: 'Standard' as const, sequence: 1, drawingNumber: 'PART-1', name: '端面连接件', brand: '得发', specification: 'MODEL', quantity: 2, unit: '001', revision: 'W1', complete: true, masterFilledFields: 5 }
    const wrapper = mount(BomManager, { props: {
      standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    for (const label of ['编辑物料名称', '编辑品牌'])
      expect(wrapper.get(`button[aria-label="${label}"]`).attributes('title')).toContain('来源：料品主档')
    expect(wrapper.get('button[aria-label="编辑型号"]').attributes('title')).not.toContain('来源：料品主档')
    wrapper.unmount()
  })

  describe('发布行锁', () => {
    const row: BomItem = { id: 'first', summaryItemIds: ['first', 'second'], kind: 'Standard', sequence: 1,
      drawingNumber: 'STD-1', name: '定位块', brand: '品牌', specification: '型号', quantity: 2, unit: '001', revision: 'A', complete: true }
    const other: BomItem = { ...row, id: 'other', summaryItemIds: ['other'], sequence: 2, name: '同料号的另一实例' }
    const electrical: BomItem = { ...row, id: 'electrical', summaryItemIds: ['electrical'], kind: 'Electrical' }
    const lock = { kind: 'Standard', itemIds: ['second'], scope: 'StandardLongLead', number: 'RP-1',
      state: 'Approval', nodeName: '终审', approverNames: ['张一', '李二'] }
    function mountLocked(getLocks: () => unknown) {
      showDetailedColumns()
      materialApi.requestJson.mockImplementation(async (url: string) => url.endsWith('/bom-release-locks') ? getLocks() : [])
      return mount(BomManager, { props: { standard: [row, other], nonStandard: [], electrical: [electrical],
        declarations: [], pending: false, token: 'token', projectId: 'project', editable: true, requestedBomKind: 'Standard' } })
    }
    afterEach(() => { materialApi.requestJson.mockResolvedValue([]) })
    it('部分来源在审时整行只读，另一实例及其他BOM仍可编辑，倍率按类别拦截', async () => {
      const wrapper = mountLocked(() => [lock, { ...lock, itemIds: ['other'], state: 'Draft' }])
      try {
        await flushPromises()
        expect(wrapper.findAll('.pdm-bom-release-lock')).toHaveLength(1)
        const badge = wrapper.get('.pdm-bom-release-lock')
        expect(badge.text()).toBe('审批中')
        for (const value of ['RP-1', '标准件长交期', '终审', '张一、李二']) expect(badge.attributes('title')).toContain(value)
        expect(wrapper.findAll('button[aria-label="编辑品牌"]')).toHaveLength(1)
        await openSetPanel(wrapper, 1)
        expect(wrapper.get('input[aria-label="BOM需求数量"]').attributes('disabled')).toBeDefined()
        await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith('电气件'))!.trigger('click')
        await flushPromises()
        expect(wrapper.find('.pdm-bom-release-lock').exists()).toBe(false)
        expect(wrapper.findAll('button[aria-label="编辑品牌"]')).toHaveLength(1)
        await openSetPanel(wrapper, 1)
        expect(wrapper.get('input[aria-label="BOM需求数量"]').attributes('disabled')).toBeUndefined()
      } finally { wrapper.unmount() }
    })
    it('混选需确认未锁定数量，取消不改变勾选，无明细权限仅提示原因', async () => {
      const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
      const wrapper = mountLocked(() => [{ kind: 'Standard', itemIds: ['second'] }])
      try {
        await flushPromises()
        const title = wrapper.get('.pdm-bom-release-lock').attributes('title')
        expect(title).toContain('暂不可修改')
        expect(title).not.toContain('发布单号')
        await wrapper.get('input[aria-label="选择当前分类全部物料"]').setValue(true)
        const batch = wrapper.findAll('button').find(button => button.text() === '批量编辑')!
        await batch.trigger('click')
        await flushPromises()
        expect(confirm).toHaveBeenCalledWith(expect.stringContaining('1 条未锁定'), '部分物料已锁定',
          expect.objectContaining({ confirmButtonText: '仅处理未锁定物料' }))
        expect(wrapper.findAll('input[aria-label="选择物料"]:checked')).toHaveLength(2)
        await batch.trigger('click')
        await flushPromises()
        expect(wrapper.findAll('input[aria-label="选择物料"]:checked')).toHaveLength(1)
        expect(wrapper.get('input[aria-label="选择物料"]:checked').element.closest('tr')!.textContent).toContain(other.name)
      } finally { wrapper.unmount() }
    })
    it('源数据混选归类只提交确认后的未锁定实例', async () => {
      const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
      const wrapper = mountLocked(() => [lock])
      try {
        await wrapper.setProps({ sourceData: [
          { ...row, summaryItemIds: undefined, id: 'second', source: 'Auto' },
          { ...other, summaryItemIds: undefined, drawingNumber: 'STD-2', source: 'Auto' },
        ] })
        await wrapper.get('.pdm-source-data-tab').trigger('click')
        await flushPromises()
        expect(wrapper.findAll('.pdm-bom-release-lock')).toHaveLength(1)
        await wrapper.get('input[aria-label="选择全部源数据物料"]').setValue(true)
        await chooseClassification(wrapper, 'Virtual')
        await flushPromises()
        expect(confirm).toHaveBeenCalledWith(expect.stringContaining('1 条未锁定'), '部分物料已锁定',
          expect.objectContaining({ confirmButtonText: '仅处理未锁定物料' }))
        expect(wrapper.emitted('batchUpdate')?.[0]?.[0]).toEqual({ itemIds: ['other'], fields: ['kind'], targetKind: 'Virtual' })
      } finally { wrapper.unmount() }
    })
    it('切换项目后忽略前一项目迟到的锁定信息', async () => {
      let resolveOld!: (locks: unknown[]) => void
      const old = new Promise<unknown[]>(resolve => { resolveOld = resolve })
      let first = true
      const wrapper = mountLocked(() => first ? old : [])
      try {
        await flushPromises()
        first = false
        await wrapper.setProps({ projectId: 'new-project', token: 'new-token' })
        await flushPromises()
        resolveOld([lock])
        await flushPromises()
        expect(wrapper.find('.pdm-bom-release-lock').exists()).toBe(false)
        expect(wrapper.findAll('button[aria-label="编辑品牌"]')).toHaveLength(2)
      } finally { wrapper.unmount() }
    })
    it('保存时新进入审批，保留现场并重新取锁，发布结束后可继续保存', async () => {
      let state = 'Draft'
      const wrapper = mountLocked(() => [{ ...lock, state }])
      try {
        await flushPromises()
        await wrapper.findAll('button[aria-label="编辑品牌"]')[0]!.trigger('click')
        await wrapper.get('input[aria-label="内联编辑品牌"]').setValue('保留修改')
        await wrapper.get('input[aria-label="内联编辑品牌"]').trigger('keydown.enter')
        await wrapper.get('.pdm-bom-save-action').trigger('click')
        await wrapper.setProps({ pending: true })
        state = 'Publishing'
        await wrapper.setProps({ pending: false, operationError: '物料已进入发布' })
        await flushPromises()
        expect(wrapper.text()).toContain('锁定行修改已保留')
        await wrapper.get('.pdm-bom-save-action').trigger('click')
        expect(wrapper.emitted('save')).toHaveLength(1)
        state = 'Published'
        await wrapper.setProps({ releasePackages: [] })
        await flushPromises()
        expect(wrapper.findAll('button[aria-label="编辑品牌"]')[0]!.text()).toBe('保留修改')
        await wrapper.get('.pdm-bom-save-action').trigger('click')
        expect(wrapper.emitted('save')).toHaveLength(2)
      } finally { wrapper.unmount() }
    })
  })
  it('各类BOM均按可见列预留单行表头宽度，切换时不复用上一页签的手动列宽', async () => {
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [],
      pending: false, declarations: [], editable: true } })
    try {
      for (const label of ['源数据', '标准件', '非标件', '电气件', '易损件']) {
        await wrapper.findAll('[role="tab"]').find(button => button.text().startsWith(label))!.trigger('click')
        await flushPromises()
        const table = wrapper.get('table.pdm-bom-table')
        expect(table.attributes('data-pdm-compact-columns')).toBe('28,80,36')
        const minimum = Number(table.attributes('data-pdm-min-width'))
        const headers = table.findAll('th')
        const columns = table.findAll('col')
        expect(columns).toHaveLength(headers.length)
        const widths = columns.map(col => {
          const style = (col.element as HTMLElement).style.width
          expect(style.endsWith('px')).toBe(true)
          return parseFloat(style)
        })
        expect(widths.reduce((sum, width) => sum + width, 0)).toBeCloseTo(minimum, 0)
        headers.forEach((cell, i) => {
          const text = cell.text()
          const glyphs = [...text].reduce((sum, char) => sum + (char.charCodeAt(0) > 255 ? 12 : 6), 0)
          expect(widths[i], label + text).toBeGreaterThanOrEqual(glyphs + 6)
        })
        const version = table.get('col.is-revision').element as HTMLElement
        expect(parseFloat(version.style.width)).toBeGreaterThanOrEqual(68)
        version.style.width = '18px'
      }
    } finally { wrapper.unmount() }
  })
  it.each(['Standard', 'NonStandard'] as const)('retains %s edits after a save timeout and a later source refresh', async kind => {
    showDetailedColumns()
    const item = { id: 'timeout-item', kind, sequence: 1, drawingNumber: 'PART-1', name: '零件', brand: '旧品牌', specification: 'MODEL', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, { props: {
      standard: kind === 'Standard' ? [item] : [], nonStandard: kind === 'NonStandard' ? [item] : [],
      electrical: [], declarations: [], pending: false, editable: true,
    } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 2]!.trigger('click')
    await wrapper.get('button[aria-label="编辑品牌"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑品牌"]').setValue('保留修改')
    await wrapper.get('input[aria-label="内联编辑品牌"]').trigger('keydown.enter')
    const unsaved = wrapper.text().match(/未保存 \d+ 条物料/)?.[0]
    expect(unsaved).toBeTruthy()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    await wrapper.setProps({ pending: true })
    expect(wrapper.get('.pdm-bom-save-action').text()).toContain('保存中')
    await wrapper.setProps({ pending: false, operationError: '保存结果尚未确认' })
    await wrapper.setProps(kind === 'Standard' ? { standard: [{ ...item }] } : { nonStandard: [{ ...item }] })
    expect(wrapper.get('button[aria-label="编辑品牌"]').text()).toBe('保留修改')
    expect(wrapper.text()).toContain(unsaved)
    expect(wrapper.get('.pdm-bom-save-action').attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })

  it('searches library brands as text is entered and keeps the selected brand for saving', async () => {
    materialApi.listMaterialBrands.mockResolvedValue(['SMC', 'SMC中国'])
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'bom-brand', sequence: 1, drawingNumber: 'STD-1', name: '气缸', specification: 'MODEL', quantity: 1, unit: '001', revision: 'W1', complete: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
    } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑品牌"]').trigger('click')
    const input = wrapper.get('input[aria-label="内联编辑品牌"]')
    await input.setValue('sm')
    await new Promise(resolve => setTimeout(resolve, 230))
    await flushPromises()
    expect(materialApi.listMaterialBrands).toHaveBeenCalledWith('token', 'sm')
    const options = wrapper.findAll('[role="option"]')
    expect(options.map(option => option.text())).toEqual(['SMC', 'SMC中国'])
    await options[0]!.trigger('click')
    await flushPromises()
    expect(wrapper.find('input[aria-label="内联编辑品牌"]').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="编辑品牌"]').text()).toBe('SMC')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]?.brand).toBe('SMC')
    wrapper.unmount()
  })
  it('indexes library brands on unsaved new rows and fills a selected brand once', async () => {
    materialApi.listMaterialBrands.mockResolvedValue(['SMC', 'SMC中国'])
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('tr.is-quick-entry input[aria-label="物料名称"]').setValue('新增气缸')
    await flushPromises()
    const draft = wrapper.get('tbody tr:not(.is-quick-entry)')
    await draft.get('input[aria-label="品牌"]').setValue('sm')
    await new Promise(resolve => setTimeout(resolve, 230))
    await flushPromises()
    await wrapper.findAll('[role="option"]').find(option => option.text() === 'SMC')!.trigger('click')
    await flushPromises()
    expect((draft.get('input[aria-label="品牌"]').element as HTMLInputElement).value).toBe('SMC')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]?.brand).toBe('SMC')
    wrapper.unmount()
  })

  it('opens a requested category after project initialization and consumes the request', async () => {
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, projectId: 'child', projects: [{ id: 'child' } as never], requestedBomKind: 'Electrical' },
      global: { stubs: { BomHierarchyOverview: true } },
    })
    await flushPromises()
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toContain('电气件')
    expect(wrapper.emitted('bomRequestHandled')).toHaveLength(1)
    await wrapper.setProps({ requestedBomKind: 'NonStandard' })
    await flushPromises()
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toContain('非标件')
    wrapper.unmount()
  })
  it('源数据视图也不显示图纸列', async () => {
    const source = { id: 'source-1', sequence: 1, drawingNumber: 'STD-001', name: '源物料', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', sourceInstancePath: 'root/1' }
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [], electrical: [], sourceData: [source], declarations: [], pending: false, editable: true,
      },
      global: { stubs: { BomHierarchyOverview: true } },
    } as never)
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[0].trigger('click')
    await flushPromises()
    expect(wrapper.findAll('.pdm-bom-table thead th').map(th => th.text())).not.toContain('图纸')
    expect(wrapper.find('.pdm-bom-drawing-audit-header').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-drawing-link').exists()).toBe(false)
    wrapper.unmount()
  })

  it('切换独立装配体范围同时刷新源数据表格和统计，不残留上一棵树', async () => {
    const rootA = '11111111-1111-1111-1111-111111111111'
    const rootB = '22222222-2222-2222-2222-222222222222'
    const source: BomItem = { id: 'source-b', kind: 'NonStandard', sequence: 1, drawingNumber: 'QA-B', name: 'B树零件', quantity: 3, unit: '个', revision: 'W1', complete: true, sourceInstancePath: `roots/${rootB.replaceAll('-', '')}/child` }
    const wrapper = mount(BomManager, { props: {
      standard: [], nonStandard: [], electrical: [], sourceData: [source], declarations: [], pending: false, editable: true,
      referenceRoot: { id: 'forest', name: '项目装配结构', kind: 'Assembly', children: [
        { id: rootA, documentId: rootA, name: '装配A', kind: 'Assembly', children: [] },
        { id: rootB, documentId: rootB, name: '装配B', kind: 'Assembly', children: [] },
      ] } as any,
    }, global: { stubs: { BomHierarchyOverview: true } } } as never)
    await wrapper.findAll('button[role="tab"]')[0]!.trigger('click')
    await flushPromises()
    const scope = wrapper.get('select[aria-label="装配体统计范围"]')
    await scope.setValue(rootA)
    await flushPromises()
    expect(wrapper.text()).toContain('实例 0 · 汇总 0')
    expect(wrapper.find('.pdm-bom-table').text()).not.toContain('B树零件')
    await scope.setValue(rootB)
    await flushPromises()
    expect(wrapper.text()).toContain('实例 1 · 汇总 1')
    expect(wrapper.find('.pdm-bom-table').text()).toContain('B树零件')
    await scope.setValue('')
    await flushPromises()
    expect(wrapper.find('.pdm-bom-table').text()).toContain('B树零件')
    wrapper.unmount()
  })

  it('标准件合并显示图纸附件；电气件保持原列；非标件显示图纸审批列', async () => {
    const row = (id: string, kind: string, drawingNumber: string, name: string) => ({
      id, kind, sequence: 1, drawingNumber, name, quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto',
      sourceDocumentId: 'document-1', sourceInstancePath: 'root/1',
    })
    const wrapper = mount(BomManager, {
      props: {
        standard: [row('standard-1', 'Standard', 'STD-001', '标准件一')],
        nonStandard: [row('non-standard-1', 'NonStandard', 'NST-001', '非标件一')],
        electrical: [row('electrical-1', 'Electrical', 'ELE-001', '电气件一')],
        declarations: [], pending: false, editable: true, requestedBomKind: 'Standard',
      },
      global: { stubs: { BomHierarchyOverview: true } },
    } as never)
    await flushPromises()
    const headers = () => wrapper.findAll('.pdm-bom-table thead th').map(th => th.text())
    expect(headers()).not.toContain('图纸')
    expect(wrapper.find('.pdm-bom-drawing-audit-cell').exists()).toBe(false)
    expect(headers()).toContain('图纸附件')
    for (const label of ['2D图纸', '3D模型', '附件']) expect(headers()).not.toContain(label)
    expect(wrapper.findAll('.pdm-bom-standard-files-cell')).toHaveLength(1)

    await wrapper.setProps({ requestedBomKind: 'Electrical' })
    await flushPromises()
    expect(headers()).not.toContain('图纸')
    expect(wrapper.find('.pdm-bom-drawing-link').exists()).toBe(false)

    await wrapper.setProps({ requestedBomKind: 'NonStandard' })
    await flushPromises()
    expect(headers()).toContain('图纸审批')
    wrapper.unmount()
  })

  it('配置主料直接显示附件数量，保存回填后仍可打开且不误触折叠', async () => {
    const file={id:'drawing-file',materialId:'material',kind:'Drawing2D',fileName:'安装图.pdf',versionNumber:1,fileLength:1,sha256:'A',uploadedBy:'admin',uploadedAt:'2026-11-04',source:'标准物料',purpose:'图纸'}
    const main:BomItem={id:'file-main',kind:'Standard',sequence:1,drawingNumber:'WITH-FILES',name:'有附件主料',quantity:1,unit:'001',revision:'W1',complete:true,
      files:[file],relationAllocations:[{id:'allocation',name:'组合A',quantity:1,revisionId:'recipe',revisionVersion:1,groups:[{groupId:'group',groupName:'配件',optionIds:['option'],confirmNoAccessory:false,
        options:[{optionId:'option',materialCode:'FILE-CHILD',materialName:'配件',unitCode:'001',quantityMode:'PerMainQuantity',quantityPerSet:1,quantity:1}]}]}]}
    const child:BomItem={...main,id:'file-child',drawingNumber:'FILE-CHILD',relationMainBomItemId:main.id,relationAllocations:[],files:[]}
    const wrapper=mount(BomManager,{props:{standard:[main,child],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'},
      global:{stubs:{BomFilesDialog:{name:'BomFilesDialog',props:['row'],template:'<div class="test-files-dialog">{{ row.drawingNumber }}</div>'}}}})
    await flushPromises()
    const link=()=>wrapper.get('.pdm-bom-kit-group .pdm-bom-files-link')
    expect(link().text()).toBe('查看（1）')
    expect(link().attributes('title')).toContain('安装图.pdf')
    await wrapper.setProps({standard:[{...main,quantity:2},{...child,quantity:2}]});await flushPromises()
    expect(link().text()).toBe('查看（1）')
    await link().trigger('click');await flushPromises()
    expect(wrapper.get('.test-files-dialog').text()).toBe('WITH-FILES')
    expect(wrapper.findComponent({name:'BomFilesDialog'}).props('row')).toMatchObject({id:'file-main',drawingNumber:'WITH-FILES'})
    expect(wrapper.get('.pdm-bom-kit-group .pdm-bom-structure-toggle').attributes('aria-expanded')).toBe('false')
    wrapper.unmount()
  })

  beforeEach(() => {
    vi.restoreAllMocks()
    window.localStorage.clear()
    materialApi.matchApprovedMaterials.mockReset().mockResolvedValue([])
    materialApi.listMaterialBrands.mockReset().mockResolvedValue([])
    mockMaterialPickerPage([])
    materialApi.listMaterialInventory.mockReset().mockResolvedValue({ items: [], total: 0 })
    materialApi.refreshMaterialInventory.mockReset()
    materialApi.linkBomMaterials.mockReset().mockResolvedValue({})
    materialApi.linkBomMaterial.mockReset()
    materialApi.resolveBomMaterialCodes.mockReset().mockResolvedValue([])
    materialApi.validateBomMaterialCodes.mockReset().mockResolvedValue([])
    materialApi.applyForBomMaterialCodes.mockReset().mockResolvedValue([])
    materialApi.withdrawMaterialCodeApplication.mockReset()
    materialApi.previewBomSourceReclassification.mockReset()
    materialApi.reclassifyBomItemsFromSource.mockReset().mockResolvedValue([])
    materialApi.getMaterialRelationCompleteness.mockReset().mockResolvedValue({ projectId: 'project', isComplete: true, mainMaterialCount: 0, incompleteGroupCount: 0, mainMaterials: [] })
    materialApi.applyMaterialRelations.mockReset()
    materialApi.listEngineeringKits.mockReset().mockResolvedValue([])
    materialApi.expandEngineeringKit.mockReset()
    materialApi.listDocumentVersions.mockReset().mockResolvedValue([])
    materialApi.listDrawingReviewCandidates.mockReset().mockResolvedValue([])
    materialApi.listCadPropertyWritebackVersions.mockReset().mockResolvedValue([])
    materialApi.downloadDocumentPreviewFile.mockReset().mockResolvedValue(undefined)
  })

  it('places the orange source-data view before categorized BOM tabs and treats empty BOMs automatically', async () => {
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    const toolbar = wrapper.get('.pdm-bom-detail-toolbar')
    expect(wrapper.get('[aria-label="BOM维护"]').classes()).toContain('pdm-bom-manager-panel')
    expect(wrapper.find('h2').exists()).toBe(false)
    expect(toolbar.find('.pdm-segmented').exists()).toBe(true)
    expect(toolbar.get('.pdm-source-data-tab').text()).toBe('源数据0')
    expect(toolbar.get('.pdm-source-data-tab').attributes('aria-selected')).toBe('true')
    expect(toolbar.get('.pdm-source-data-tab').classes()).toContain('pdm-source-data-tab')
    expect(toolbar.find('.pdm-bom-empty-declaration').exists()).toBe(false)
    expect(toolbar.get('button[aria-label="对比源数据"]').classes()).not.toContain('is-reconcile-needed')
    expect(toolbar.findAll('.pdm-manager-actions button').map(button => button.text())).toEqual(['源数据'])
    expect(wrapper.findAll('button').some(button => button.text() === '新增物料')).toBe(false)
    expect(wrapper.find('.pdm-bom-selection-summary').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-selection-actions').classes()).toContain('pdm-bom-selection-actions')
    const sourceActions = wrapper.findAll('.pdm-bom-selection-actions button').map(button => button.text())
    expect(sourceActions).toEqual(['归类', '回收站 0'])

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.find('.pdm-bom-empty-declaration').exists()).toBe(false)
    expect(wrapper.get('.pdm-empty-info').text()).toContain('系统自动按无此类物料处理')
  })

  it('shows heat treatment as a read-only column in source data', () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [{ id: 'source-1', sequence: 1, drawingNumber: 'NST-001', name: '热处理零件', quantity: 1, unit: '个', heatTreatment: '调质', revision: 'W1', complete: true, source: 'Auto' }],
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    const table = wrapper.get('.pdm-bom-table')
    expect(table.findAll('thead th').map(header => header.text())).toContain('热处理')
    expect(table.find('col.is-heat').exists()).toBe(true)
    expect(table.findAll('tbody td').some(cell => cell.text() === '调质')).toBe(true)
    expect(table.find('[aria-label="编辑热处理"]').exists()).toBe(false)
    expect(table.find('[aria-label="热处理"]').exists()).toBe(false)
  })

  it('aggregates duplicate source instances into one material row and keeps categorized BOM counts', () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [
          { id: 'source-1', sequence: 1, drawingNumber: 'STD-001', name: '重复零件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', sourceConfiguration: 'Default', sourceInstancePath: 'root/1' },
          { id: 'source-2', sequence: 2, drawingNumber: 'STD-001', name: '重复零件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', sourceConfiguration: 'Alternate', sourceInstancePath: 'root/2' },
          { id: 'source-3', sequence: 3, drawingNumber: 'STD-002', name: '另一零件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', sourceConfiguration: 'Default', sourceInstancePath: 'root/3' },
        ],
        standard: [
          { id: 'standard-1', sequence: 1, drawingNumber: 'STD-001', name: '标准件一', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'standard-2', sequence: 2, drawingNumber: 'STD-002', name: '标准件二', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        nonStandard: [{ id: 'non-standard-1', sequence: 1, drawingNumber: 'NST-001', name: '非标件', quantity: 1, unit: '个', revision: 'W1', complete: true }],
        electrical: [{ id: 'electrical-1', sequence: 1, drawingNumber: 'ELE-001', name: '电气件', quantity: 1, unit: '个', revision: 'W1', complete: true }],
        declarations: [], pending: false,
      },
    })

    const tabs = wrapper.findAll('button[role="tab"]')
    expect(tabs.map(tab => tab.text())).toEqual(['源数据2', '标准件 2', '非标件 1', '电气件 1', '易损件 0'])
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-bom-quantity-audit')[0].text()).toBe('2')
    expect(wrapper.findAll('.pdm-bom-quantity-reference')[0].text()).toBe('0—/2')
  })

  it('collects automatic and manual wear parts without exposing release actions', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'auto-wear', kind: 'Standard', sequence: 1, drawingNumber: 'WEAR-001', name: '自动易损件', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', isWearPart: true },
          { id: 'normal', kind: 'Standard', sequence: 2, drawingNumber: 'NORMAL-001', name: '普通件', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', isWearPart: false },
        ],
        nonStandard: [
          { id: 'manual-wear', kind: 'NonStandard', sequence: 1, drawingNumber: 'WEAR-001', name: '手动易损件', quantity: 2, unit: '001', revision: 'W1', complete: true, source: 'Manual', isWearPart: true },
        ],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith('易损件'))!.trigger('click')

    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toBe('易损件 1')
    expect(wrapper.get('[aria-label="易损件BOM统计说明"]').text()).toContain('统计物料1 种')
    expect(wrapper.get('[aria-label="易损件BOM统计说明"]').text()).toContain('结构实例2 条')
    expect(wrapper.get('[aria-label="易损件BOM统计说明"]').text()).toContain('合计数量3')
    expect(wrapper.get('[aria-label="易损件BOM统计说明"]').text()).toContain('手动添加1 条')
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('3')
    expect(wrapper.get('.pdm-bom-reconciliation-cell').text()).toContain('图档自动提取、手动添加')
    expect(wrapper.get('.pdm-wear-part-no-release').text()).toBe('不参与发布')
    expect(wrapper.findAll('button').some(button => button.text() === '发布')).toBe(false)
    expect(wrapper.findAll('button').some(button => button.text() === '保存BOM')).toBe(false)
    await wrapper.get('[aria-label="易损件BOM统计说明"] button').trigger('click')
    const exportDialog = '[aria-labelledby="pdm-export-dialog-title"]'
    const drawingCheckbox = `${exportDialog} input[type="checkbox"]`
    expect(wrapper.find(`${exportDialog} input[type="radio"]`).exists()).toBe(false)
    expect((wrapper.get(drawingCheckbox).element as HTMLInputElement).checked).toBe(true)
    await wrapper.get(`${exportDialog} .pdm-primary-action`).trigger('click')
    await wrapper.get('[aria-label="易损件BOM统计说明"] button').trigger('click')
    await wrapper.get(drawingCheckbox).setValue(false)
    await wrapper.get(`${exportDialog} .pdm-primary-action`).trigger('click')
    expect(wrapper.emitted('exportWearParts')).toEqual([[true], [false]])
  })

  it('uses an explicit yes-or-no selector for wear parts and saves the selected value', async () => {
    const wrapper = mount(BomManager, {
      props: { projectId: 'project-1', standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const quickEntry = wrapper.get('.pdm-bom-table tbody tr.is-quick-entry')
    const wearPartSelect = quickEntry.get('select[aria-label^="选择"]')
    expect(wearPartSelect.findAll('option').map(option => option.text())).toEqual(['否', '是'])
    await wearPartSelect.setValue('true')
    await flushPromises()
    const draft = wrapper.findAll('.pdm-bom-table tbody tr').find(row => !row.classes().includes('is-quick-entry'))!
    await draft.get('input[aria-label="物料名称"]').setValue('手动易损件')
    await draft.get('input[aria-label="物料编码"]').setValue('MANUAL-WEAR')
    await draft.get('input[aria-label="型号"]').setValue('M1')
    await wrapper.findAll('button').find(button => button.text().includes('保存BOM'))!.trigger('click')

    expect(wrapper.emitted('save')?.[0]?.[0]).toBe('Standard')
    const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(saved).toHaveLength(1)
    expect(saved[0]).toMatchObject({ drawingNumber: 'MANUAL-WEAR', isWearPart: true, source: 'Manual' })
  })

  it('allows a source-backed formal BOM row to select whether it is a wear part', async () => {
    const wrapper = mount(BomManager, {
      props: {
        projectId: 'project-1',
        standard: [{ id: 'auto-part', sequence: 1, drawingNumber: 'AUTO-001', name: '图档物料', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', isWearPart: false }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    const selector = wrapper.get('select[aria-label="选择AUTO-001是否为易损件"]')
    expect((selector.element as HTMLSelectElement).value).toBe('false')
    await selector.setValue('true')
    await wrapper.get('.pdm-bom-save-action').trigger('click')

    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]).toMatchObject({ id: 'auto-part', isWearPart: true, source: 'Auto' })
  })

  it('batch edits wear-part state for source-backed and manual mechanical BOM rows only', async () => {
    const standard: BomItem[] = [
      { id: 'auto-part', kind: 'Standard', sequence: 1, drawingNumber: 'AUTO-001', name: '图档物料', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', isWearPart: false },
      { id: 'manual-part', kind: 'Standard', sequence: 2, drawingNumber: 'MANUAL-001', name: '人工物料', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual', isWearPart: false },
    ]
    const wrapper = mount(BomManager, {
      props: { projectId: 'project-1', standard, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    for (const checkbox of wrapper.findAll('input[aria-label="选择物料"]')) await checkbox.setValue(true)
    await wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text().includes('编辑'))!.trigger('click')

    const dialog = wrapper.get('[role="dialog"][aria-labelledby="pdm-bom-batch-title"]')
    await dialog.get('input[aria-label="修改易损件"]').setValue(true)
    await dialog.get('select[aria-label="易损件批量值"]').setValue('true')
    expect(dialog.text()).toContain('2 条物料 · 1 个属性')
    await dialog.findAll('button').find(button => button.text() === '确认批量修改')!.trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')

    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[]).map(item => ({ id: item.id, source: item.source, isWearPart: item.isWearPart }))).toEqual([
      { id: 'auto-part', source: 'Auto', isWearPart: true },
      { id: 'manual-part', source: 'Manual', isWearPart: true },
    ])
    wrapper.unmount()

    const electricalWrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: standard.map(row => ({ ...row, kind: 'Electrical' as const, isWearPart: false })), declarations: [], pending: false, editable: true },
    })
    await electricalWrapper.findAll('button[role="tab"]')[3].trigger('click')
    for (const checkbox of electricalWrapper.findAll('input[aria-label="选择物料"]')) await checkbox.setValue(true)
    await electricalWrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量编辑')!.trigger('click')
    expect(electricalWrapper.find('input[aria-label="修改易损件"]').exists()).toBe(false)
    electricalWrapper.unmount()
  })

  it.each([
    ['standard', 1], ['nonStandard', 2], ['electrical', 3],
  ] as const)('compares %s summary quantities with source totals while preserving per-instance differences', async (category, tabIndex) => {
    const sourceData: BomItem[] = [
      { id: 'source-1', sequence: 1, drawingNumber: 'PART-001', name: '重复零件', quantity: 4, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'doc-1', sourceInstancePath: 'root/1' },
      { id: 'source-2', sequence: 2, drawingNumber: 'PART-001', name: '重复零件', quantity: 6, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'doc-1', sourceInstancePath: 'root/2' },
      { id: 'other-unit', sequence: 3, drawingNumber: 'PART-001', name: '不同单位', quantity: 20, unit: '米', revision: 'W1', complete: true },
      { id: 'other-part', sequence: 4, drawingNumber: 'PART-002', name: '其他零件', quantity: 30, unit: '个', revision: 'W1', complete: true },
    ]
    const categorized = sourceData.slice(0, 2).map(item => ({ ...item, drawingNumber: 'OFFICIAL-001' }))
    const wrapper = mount(BomManager, {
      props: { sourceData, standard: [], nonStandard: [], electrical: [], [category]: categorized, declarations: [], pending: false },
    })

    await wrapper.findAll('button[role="tab"]')[tabIndex].trigger('click')
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('10')
    expect(wrapper.get('.pdm-bom-quantity-reference').text()).toBe('010/10')
    expect(wrapper.find('.pdm-bom-quantity-reference [role="img"][aria-label="手工新增"]').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-quantity-reference-line span').text()).toBe('0')
    expect(wrapper.find('.pdm-bom-quantity-reference .has-pending-release').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-quantity-reference .is-published').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-quantity-reference .is-total-source-mismatch').exists()).toBe(false)

    await wrapper.setProps({ [category]: [{ ...categorized[0]! }, { ...categorized[1]!, quantity: 5 }] })
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('9')
    expect(wrapper.get('.pdm-bom-quantity-reference').text()).toBe('09/10')
    expect(wrapper.get('.pdm-bom-quantity-reference .is-total-source-mismatch').text()).toBe('9/10')

    expect(wrapper.find('[aria-label="BOM显示方式"] button').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-bom-quantity-audit').map(cell => cell.text())).toEqual(['9'])
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(sourceData.map(item => item.quantity)).toEqual([4, 6, 20, 30])
  })

  it('没有当前需求时仅显示历史数值，手工行缺少图档源数据不标红', async () => {
    const item: BomItem = { id: 'manual', source: 'Manual', sequence: 1, drawingNumber: 'S-001', name: '手工物料', quantity: 3, unit: '个', revision: 'W1', complete: true }
    const version = { id: 'published', projectId: 'project', kind: 'Standard' as const, versionNumber: 1, label: 'S-V01', state: 'Released' as const,
      createdBy: 'admin', createdAt: '2026-09-07', updatedBy: 'admin', updatedAt: '2026-09-07', releasedAt: '2026-09-07' }
    const wrapper = mount(BomManager, { props: {
      standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false,
      versions: [{ ...version, items: [{ ...item, quantity: 2 }] }],
    } })
    try {
      await wrapper.findAll('button[role="tab"]')[1].trigger('click')
      const quantity = wrapper.get('.pdm-bom-quantity-reference')
      expect(quantity.text()).toBe('23/')
      expect(quantity.get('[role="img"][aria-label="手工新增"]').classes()).toContain('pdm-bom-manual-source-icon')
      expect(quantity.find('.has-pending-release, .is-published, .is-total-source-mismatch').exists()).toBe(false)
      expect(quantity.attributes('title')).toContain('手工新增，未关联图档源数据')
      await wrapper.setProps({ versions: [{ ...version, items: [{ ...item, quantity: 3 }] }] })
      expect(quantity.find('.has-pending-release, .is-published').exists()).toBe(false)
      const source = { ...item, sourceDocumentId: 'cad-document', sourceInstancePath: 'root/1', quantity: 5 }
      await wrapper.setProps({ standard: [{ ...source, quantity: 3 }], sourceData: [source] })
      expect(quantity.text()).toBe('33/5')
      expect(quantity.find('[role="img"][aria-label="手工新增"]').exists()).toBe(false)
    } finally { wrapper.unmount() }
  })

  it.each([['standard',1],['nonStandard',2],['electrical',3]] as const)('直接保存%s汇总总数，不再分配到结构',async(category,tab)=>{
    const original:BomItem[]=Array.from({length:6},(_,i)=>({id:'source-'+i,sequence:i+1,drawingNumber:'PART-001',name:'重复物料',quantity:1,unit:'001',material:'钢',specification:'MODEL',revision:'W1',complete:true,sourceDocumentId:'doc',sourceInstancePath:'ROOT/'+i}))
    const wrapper=mount(BomManager,{props:{sourceData:original,standard:[],nonStandard:[],electrical:[],[category]:original,declarations:[],pending:false,editable:true}})
    await wrapper.findAll('button[role="tab"]')[tab]!.trigger('click');await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('2');await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown',{key:'Enter'})
    expect(wrapper.find('[aria-labelledby="pdm-summary-quantity-title"]').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="编辑数量"]').text()).toBe('2')
    await wrapper.get('.pdm-bom-save-action').trigger('click');const saved=wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved).toHaveLength(1);expect(saved[0]).toMatchObject({id:'source-0',quantity:2,isSummaryQuantity:true})
    expect(original.map(row=>row.quantity)).toEqual([1,1,1,1,1,1]);wrapper.unmount()
  })

  it.each(['Standard', 'NonStandard'] as const)('preserves unedited instance attributes when saving %s summary rows', async kind => {
    const items: BomItem[] = [
      { id: 'instance-a', kind, sequence: 1, drawingNumber: 'SAME', name: '名称A', quantity: 2, unit: '个', revision: 'W1', complete: true, material: '钢', brand: 'A', heatTreatment: '处理A', source: 'Auto', sourceDocumentId: 'doc', sourceInstancePath: 'root/a' },
      { id: 'instance-b', kind, sequence: 2, drawingNumber: 'SAME', name: '名称B', quantity: 3, unit: '个', revision: 'W1', complete: true, material: '铝', brand: 'B', heatTreatment: '处理B', source: 'Auto', sourceDocumentId: 'doc', sourceInstancePath: 'root/b' },
    ]
    const wrapper = mount(BomManager, { props: { sourceData: items, standard: kind === 'Standard' ? items : [], nonStandard: kind === 'NonStandard' ? items : [], electrical: [], declarations: [], pending: false, editable: true } })
    await wrapper.findAll('button[role="tab"]').find(button => button.text().startsWith(kind === 'Standard' ? '标准件' : '非标件'))!.trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const first = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(first.map(item => [item.name, item.brand, item.material, item.heatTreatment])).toEqual(items.map(item => [item.name, item.brand, item.material, item.heatTreatment]))
    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').setValue('修改名称')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').trigger('keydown', { key: 'Enter' })
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const edited = wrapper.emitted('save')![1]![1] as BomItem[]
    expect(edited.map(item => item.name)).toEqual(['修改名称', '修改名称'])
    expect(edited.map(item => [item.brand, item.material, item.heatTreatment, item.quantity])).toEqual(items.map(item => [item.brand, item.material, item.heatTreatment, item.quantity]))
  })

  it('edits a summarized material without confirmation and preserves each instance quantity when saving', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm')
    const items: BomItem[] = [
      { id: 'instance-1', sequence: 1, drawingNumber: 'PART-001', name: '原名称', quantity: 4, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'doc-1', sourceInstancePath: 'root/1' },
      { id: 'instance-2', sequence: 2, drawingNumber: 'PART-001', name: '原名称', quantity: 6, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'doc-1', sourceInstancePath: 'root/2' },
    ]
    const wrapper = mount(BomManager, {
      props: { sourceData: items, standard: items, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('10')
    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    const editor = wrapper.get('input[aria-label="内联编辑物料名称"]')
    await editor.setValue('统一名称')
    await editor.trigger('keydown', { key: 'Enter' })

    expect(confirm).not.toHaveBeenCalled()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const savedItems = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(savedItems.map(item => item.name)).toEqual(['统一名称', '统一名称'])
    expect(savedItems.map(item => item.quantity)).toEqual([4, 6])
  })

  it('非均匀来源只维护新的总数，不产生比例小数',async()=>{
    const source:BomItem[]=[{id:'a',sequence:1,drawingNumber:'PART',name:'物料',quantity:6,unit:'001',revision:'W1',complete:true},{id:'b',sequence:2,drawingNumber:'PART',name:'物料',quantity:4,unit:'001',revision:'W1',complete:true}]
    const wrapper=mount(BomManager,{props:{standard:source,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click');await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('8');await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown',{key:'Enter'})
    await wrapper.get('.pdm-bom-save-action').trigger('click');const saved=wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved).toHaveLength(1);expect(saved[0].quantity).toBe(8);expect(source.map(row=>row.quantity)).toEqual([6,4]);wrapper.unmount()
  })

  it('requires a second confirmation before staging zero as a structure-position deletion', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const item: BomItem = { id: 'instance-1', sequence: 1, drawingNumber: 'PART-001', name: '单位置物料', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, {
      props: { standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('0')
    await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown', { key: 'Enter' })
    await flushPromises()

    expect(confirm).toHaveBeenCalledWith(
      expect.stringContaining('保存BOM时会自动删除该物料'),
      '二次确认：删除物料',
      expect.objectContaining({ confirmButtonText: '确认删除并继续' }),
    )
    expect(wrapper.get('button[aria-label="编辑数量"]').text()).toBe('0')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]?.quantity).toBe(0)
  })

  it('keeps the original quantity when zero-deletion confirmation is cancelled', async () => {
    vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue('cancel')
    const item: BomItem = { id: 'instance-1', sequence: 1, drawingNumber: 'PART-001', name: '单位置物料', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, {
      props: { standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('0')
    await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown', { key: 'Enter' })
    await flushPromises()

    expect(wrapper.get('button[aria-label="编辑数量"]').text()).toBe('1')
    expect(wrapper.emitted('save')).toBeUndefined()
  })

  it('offers a safe reconciliation for legacy multiplied quantities and clears it after repair', async () => {
    const sourceData: BomItem[] = [
      { id: 'instance-1', sequence: 1, drawingNumber: 'PART-001', name: '零件', quantity: 4, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'doc-1', sourceInstancePath: 'root/1' },
      { id: 'instance-2', sequence: 2, drawingNumber: 'PART-001', name: '零件', quantity: 6, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'doc-1', sourceInstancePath: 'root/2' },
    ]
    const corrupted = [
      { ...sourceData[0]!, quantity: 16 },
      { ...sourceData[1]!, quantity: 36 },
    ]
    const wrapper = mount(BomManager, {
      props: { sourceData, standard: corrupted, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    expect(wrapper.get('.pdm-bom-reconcile-hint').text()).toBe('机械BOM待对账 1 类（2 个实例）')
    const reconciliationButton = wrapper.get('button[aria-label="对比源数据"]')
    expect(reconciliationButton.text()).toBe('源数据')
    expect(reconciliationButton.classes()).toContain('is-reconcile-needed')
    await reconciliationButton.trigger('click')
    expect(wrapper.emitted('generate')).toHaveLength(1)

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('52')
    expect(wrapper.get('.pdm-bom-quantity-reference').text()).toBe('052/10')
    await wrapper.setProps({ standard: sourceData })
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('10')
    expect(wrapper.get('.pdm-bom-quantity-reference').text()).toBe('010/10')
    await wrapper.get('.pdm-source-data-tab').trigger('click')
    expect(wrapper.find('.pdm-bom-reconcile-hint').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="对比源数据"]').classes()).not.toContain('is-reconcile-needed')
  })

  it('来源数量从 4 到 0 但保留人工 6，预览不写入，确认时携带版本及原因', async () => {
    const preview: BomGenerationResult = {
      standardItems: [], nonStandardItems: [], electricalItems: [], unclassifiedItems: [], virtualItems: [], componentDrawingItems: [],
      virtualCount: 0, unclassifiedCount: 0, pendingRemovalCount: 0, manualUnmatchedCount: 0, applied: false,
      quantityDifferences: [{ itemId: 'main', materialCode: 'A001', name: '导轨', sourceQuantity: 0, previousQuantity: 4,
        manualQuantity: 6, effectiveQuantity: 6, releasedQuantity: 5, expectedToken: 'before', canFollow: true }],
    }
    const previewReconciliation = vi.fn().mockResolvedValue(preview)
    const wrapper = mount(BomManager, {
      props: { projectId: 'P1', token: 'token', sourceData: [], standard: [], nonStandard: [], electrical: [], declarations: [],
        pending: false, editable: true, previewReconciliation },
    })
    await wrapper.get('button[aria-label="对比源数据"]').trigger('click')
    await flushPromises()
    const table = wrapper.get('table[aria-label="来源数量变化"]')
    expect(table.findAll('tbody td').slice(0, 7).map(cell => cell.text())).toEqual(['A001', '4', '0', '6', '6', '5', '待确认'])
    expect(materialApi.resolveBomSourceQuantity).not.toHaveBeenCalled()
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValueOnce({ value: '装配预留' } as never)
    try {
      await table.findAll('button').find(button => button.text() === '保留并注明原因')!.trigger('click')
      await flushPromises()
      expect(materialApi.resolveBomSourceQuantity).toHaveBeenCalledWith('P1', 'main', 'quantity-retain', 'before', '装配预留', 'token')
      expect(previewReconciliation).toHaveBeenCalledTimes(2)
    } finally {
      prompt.mockRestore()
      wrapper.unmount()
    }
  })

  it('previews mechanical BOM differences as a read-only reminder', async () => {
    const source: BomItem = {
      id: 'source-1', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '来源零件', quantity: 2,
      unit: '个', revision: 'W2', complete: true, source: 'Auto', sourceDocumentId: 'document-1', sourceConfiguration: 'Default',
    }
    const maintained: BomItem = { ...source, name: '当前零件', quantity: 1, revision: 'W1' }
    const preview: BomGenerationResult = {
      standardItems: [source], nonStandardItems: [], electricalItems: [], unclassifiedItems: [], virtualItems: [], componentDrawingItems: [],
      virtualCount: 0, unclassifiedCount: 0, pendingRemovalCount: 0, manualUnmatchedCount: 0, applied: false,
    }
    let resolvePreview!: (value: BomGenerationResult) => void
    const previewReconciliation = vi.fn(() => new Promise<BomGenerationResult>((resolve) => { resolvePreview = resolve }))
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [maintained], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        previewReconciliation,
      },
    })

    await wrapper.get('button[aria-label="对比源数据"]').trigger('click')
    expect(wrapper.get('.pdm-reconciliation-loading').text()).toContain('正在读取最新图档源数据并计算机械BOM差异')
    expect(previewReconciliation).toHaveBeenCalledOnce()

    resolvePreview(preview)
    await flushPromises()
    expect(wrapper.get('.pdm-reconciliation-scope').text()).toContain('最新归档设计树／图档源数据')
    expect(wrapper.get('.pdm-reconciliation-scope').text()).toContain('当前机械BOM工作区')
    expect(wrapper.get('.pdm-reconciliation-scope').text()).toContain('仅核对，不自动更新')
    expect(wrapper.get('.pdm-reconciliation-scope').text()).toContain('机械BOM · 电气件BOM · 已发布BOM版本')
    expect(wrapper.get('.pdm-reconciliation-table').text()).toContain('数量')
    expect(wrapper.get('.pdm-reconciliation-table').text()).toContain('当前零件')
    expect(wrapper.findAll('.pdm-reconciliation-table thead th').map(header => header.text())).toEqual([
      '物料标识', '字段', '当前机械BOM', '最新源数据', '实例',
    ])
    expect(wrapper.findAll('.pdm-reconciliation-table tbody tr').every(row => row.findAll('td').length === 5)).toBe(true)
    expect(wrapper.get('.pdm-reconciliation-table').text()).not.toContain('差异类型')
    expect(wrapper.get('.pdm-reconciliation-table').text()).not.toContain('建议值')
    expect(wrapper.get('.pdm-reconciliation-table').text()).not.toContain('提醒人工')
    expect(wrapper.get('.pdm-reconciliation-note').text()).toContain('不写入机械BOM')
    expect(wrapper.findAll('.pdm-bom-reconciliation-drawer header button').map(button => button.text())).toEqual(['关闭'])
    expect(wrapper.findAll('button').some(button => button.text() === '确认更新机械BOM')).toBe(false)

    await wrapper.get('.pdm-bom-reconciliation-drawer header button').trigger('click')
    expect(wrapper.find('.pdm-reconciliation-workspace').exists()).toBe(false)
  })

  it('safely aggregates uncoded rows only when they come from the same 3D document and configuration', async () => {
    const rows: BomItem[] = [
      { id: 'same-1', kind: 'Standard', sequence: 1, drawingNumber: '', name: '同一零件', specification: 'M1', brand: 'FESTO', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'doc-same', sourceConfiguration: 'Default' },
      { id: 'same-2', kind: 'Standard', sequence: 2, drawingNumber: '', name: '同一零件', specification: 'M1', brand: 'FESTO', quantity: 2, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'doc-same', sourceConfiguration: 'Default' },
      { id: 'other', kind: 'Standard', sequence: 3, drawingNumber: '', name: '同一零件', specification: 'M1', brand: 'FESTO', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'doc-other', sourceConfiguration: 'Default' },
    ]
    const wrapper = mount(BomManager, {
      props: { sourceData: rows, standard: rows, nonStandard: [], electrical: [], declarations: [], pending: false },
    })

    expect(wrapper.get('.pdm-source-data-tab').text()).toBe('源数据2')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-bom-quantity-audit').map(cell => cell.text())).toContain('3')
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('.pdm-bom-quantity-audit').map(cell => cell.text())).toEqual(['3', '1'])
    expect(wrapper.findAll('.pdm-bom-quantity-reference').map(cell => cell.text())).toEqual(['03/3', '01/1'])
  })

  it('classifies every source instance represented by an aggregated material row', async () => {
    const duplicateSource = [
      { id: 'source-1', sequence: 1, drawingNumber: 'STD-001', name: '重复零件', quantity: 1, unit: '个', revision: 'W1', complete: false, source: 'Auto' as const, pendingClassification: true },
      { id: 'source-2', sequence: 2, drawingNumber: 'STD-001', name: '重复零件', quantity: 2, unit: '个', revision: 'W1', complete: false, source: 'Auto' as const, pendingClassification: true },
    ]
    const wrapper = mount(BomManager, {
      props: { sourceData: duplicateSource, standard: [], nonStandard: [], unclassified: duplicateSource, electrical: [], declarations: [], pending: false, editable: true },
    })

    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1)
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('3')
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await chooseClassification(wrapper, 'Standard')
    await flushPromises()

    expect(wrapper.emitted('batchUpdate')).toEqual([[{
      itemIds: ['source-1', 'source-2'], fields: ['kind'], targetKind: 'Standard',
    }]])
  })

  it('previews and confirms source-backed reclassification before writing', async () => {
    const sourceItem = {
      id: 'source-classified', kind: 'Standard' as const, sequence: 1, drawingNumber: 'CAD-001', name: '旧名称',
      quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto' as const,
      sourceDocumentId: 'document-1', sourceInstancePath: 'root/1',
    }
    materialApi.previewBomSourceReclassification.mockResolvedValue({
      targetKind: 'NonStandard', itemCount: 1, changedItemCount: 1,
      items: [{
        itemId: sourceItem.id, currentKind: 'Standard', targetKind: 'NonStandard',
        currentDrawingNumber: 'OFFICIAL-001', sourceDrawingNumber: 'CAD-001', resultDrawingNumber: 'OFFICIAL-001',
        currentName: '旧名称', sourceName: '源名称', changedFields: ['物料分类', '物料名称'], officialMaterialCodeProtected: true,
      }],
    })
    const wrapper = mount(BomManager, {
      props: {
        projectId: 'project-1', token: 'token', sourceData: [sourceItem], standard: [sourceItem],
        nonStandard: [], unclassified: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await chooseClassification(wrapper, 'NonStandard')
    await flushPromises()

    expect(materialApi.previewBomSourceReclassification).toHaveBeenCalledWith('project-1', ['source-classified'], 'NonStandard', 'token')
    expect(wrapper.get('[aria-labelledby="pdm-bom-reclassify-title"]').text()).toContain('正式料号已保护')
    await wrapper.get('[aria-labelledby="pdm-bom-reclassify-title"] .pdm-primary-action').trigger('click')
    await flushPromises()
    expect(materialApi.reclassifyBomItemsFromSource).toHaveBeenCalledWith('project-1', ['source-classified'], 'NonStandard', 'token')
    expect(wrapper.emitted('materialCodeChanged')).toHaveLength(1)
  })

  it('所有BOM采用汇总展示，旧的结构显示偏好不再生效',async()=>{
    const data:BomItem[]=[{id:'a',sequence:1,drawingNumber:'PART',name:'物料',quantity:1,unit:'001',revision:'W1',complete:true,sourceInstancePath:'ROOT/1'},{id:'b',sequence:2,drawingNumber:'PART',name:'物料',quantity:2,unit:'001',revision:'W1',complete:true,sourceInstancePath:'ROOT/2'}]
    localStorage.setItem('pdm:bom-display:project','Structure')
    const wrapper=mount(BomManager,{props:{projectId:'project',sourceData:data,standard:data,nonStandard:data,electrical:data,declarations:[],pending:false}})
    expect(wrapper.find('[aria-label="BOM显示方式"] button').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1)
    for(const tab of [1,2,3]){await wrapper.findAll('button[role="tab"]')[tab]!.trigger('click');expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1)}
    expect(wrapper.emitted('save')).toBeUndefined();expect(data.map(row=>row.quantity)).toEqual([1,2]);wrapper.unmount()
  })

  it('发布首页常驻总览，点击单据才打开抽屉，关闭后刷新数据仍保留总览', async () => {
    const release: ReleasePackageSummary = {
      id: 'release-tab-1', number: 'RP-P1-1', scope: 'NonStandardWithDrawing', state: '草稿',
      createdAt: '2026-09-20T00:00:00Z', changeNumber: 'RP-P1-1',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
    }
    const wrapper = mount(BomManager, {
      props: {
        projectId: 'project-release-tab', sourceData: [], standard: [], nonStandard: [], electrical: [],
        declarations: [], pending: false, releasePackages: [release], versions: [], baselines: [], requestedBomKind: 'Release',
      },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    expect(wrapper.findAll('.pdm-release-tab')).toHaveLength(0)
    expect(wrapper.find('.release-surface-drawer').exists()).toBe(false)
    const page = wrapper.get('[aria-label="发布管理"]')
    expect(page.findAll('.pdm-release-stream-card')).toHaveLength(3)
    expect(page.find('[aria-label="发布分类"]').exists()).toBe(false)
    expect(page.find('.release-workspace').exists()).toBe(false)
    expect(page.findAll('button').some(button => button.text() === '发布统计')).toBe(false)
    const overview = page.get('.pdm-release-overview').element
    await page.get('.pdm-release-package-row').trigger('click')
    await flushPromises()
    const current = () => wrapper.get('.release-workspace__history .release-record[aria-current="true"]').text()
    expect(current()).toContain(release.number)
    expect(wrapper.get('.release-surface-drawer [aria-label="发布分类"] .is-active').text()).toBe('非标件')
    wrapper.getComponent({ name: 'ReleaseSurface' }).vm.$emit('update:modelValue', false)
    await flushPromises()
    await wrapper.setProps({ releasePackages: [{ ...release, state: '已发布' }] })
    expect(wrapper.find('.release-workspace').exists()).toBe(false)
    expect(page.get('.pdm-release-overview').element).toBe(overview)
    await page.findAll('.release-stream-link')[1]!.trigger('click')
    await flushPromises()
    expect(current()).toContain(release.number)
    await wrapper.setProps({ active: false })
    expect(wrapper.find('.release-surface-drawer').exists()).toBe(false)
    expect(wrapper.emitted('kindChange')).toEqual([['Release']])
    expect(wrapper.emitted('bomRequestHandled')).toHaveLength(1)
    wrapper.unmount()
  })

  it('merges instances that miss the material code into the same part in the summary view', async () => {
    const shared = {
      kind: 'NonStandard' as const, name: '导杆立柱', specification: '7080113.00-05', brand: 'UPTON', material: 'GCr15',
      surfaceTreatment: '镀硬铬', weight: '552.8', unit: '个', revision: 'W1', complete: true, source: 'Auto' as const,
      sourceDocumentId: 'document-05', sourceConfiguration: '默认',
    }
    const rows: BomItem[] = [
      { ...shared, id: 'post-1', sequence: 4, drawingNumber: '02041000004', quantity: 1, sourceInstancePath: '7080113.00/7080113.00-05-1' },
      { ...shared, id: 'post-2', sequence: 5, drawingNumber: '', quantity: 1, sourceInstancePath: '7080113.00/7080113.00-05-2' },
    ]
    const wrapper = mount(BomManager, {
      props: {
        projectId: 'project-summary-code', sourceData: rows, nonStandard: rows, standard: [], electrical: [],
        declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    expect(wrapper.get('[aria-label="BOM显示方式"] small').text()).toBe('物料种类 1')
    expect(wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')).toHaveLength(1)
    const merged = wrapper.get('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')
    expect(merged.get('button[aria-label="编辑物料编码"]').text()).toBe('02041000004')
    expect(merged.get('button[aria-label="编辑数量"]').text()).toBe('2')
    expect(merged.get('td.pdm-bom-quantity-reference').text()).toContain('2/2')

    expect(wrapper.find('[aria-label="BOM显示方式"] button').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)')).toHaveLength(1)
    wrapper.unmount()
  })

  it('shows the actual parent assembly drawing number when the stored parent code is empty', async () => {
    showDetailedColumns()
    const readInstancePath = vi.fn(() => 'ROOT/PART-1')
    const row: BomItem = {
      id: 'part-with-parent', kind: 'Standard', sequence: 1, drawingNumber: 'PART-001', name: '零件', quantity: 1,
      unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'part-document', sourceInstancePath: 'ROOT/PART-1',
    }
    const referenceRoot: DocumentNode = reactive({
      id: 'root-node', documentId: 'root-document', instancePath: 'ROOT', drawingNumber: 'ASM-ROOT', fileName: 'ASM-ROOT.SLDASM',
      name: '根装配体', kind: 'Assembly', configuration: '默认', quantity: 1, version: 'W1', status: 'Normal',
      children: [{
        id: 'part-node', documentId: 'part-document', get instancePath() { return readInstancePath() }, drawingNumber: 'PART-001', fileName: 'PART-001.SLDPRT',
        name: '零件', kind: 'Part', configuration: '默认', quantity: 1, version: 'W1', status: 'Normal', children: [],
      }],
    })
    const wrapper = mount(BomManager, {
      props: { projectId: 'project-parent-display', sourceData: [row], standard: [row], nonStandard: [], electrical: [], referenceRoot, declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().includes('标准件'))!.trigger('click')
    const parentButton = wrapper.get('.pdm-bom-table span[title="ASM-ROOT"]')
    expect(parentButton.text()).toBe('ASM-ROOT')
    expect(parentButton.attributes('title')).toBe('ASM-ROOT')
    await flushPromises()
    readInstancePath.mockClear()
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    expect(wrapper.get<HTMLInputElement>('input[aria-label="选择物料"]').element.checked).toBe(true)
    expect(readInstancePath).not.toHaveBeenCalled()

    referenceRoot.drawingNumber = 'ASM-UPDATED'
    await flushPromises()
    expect(wrapper.get('.pdm-bom-table span[title="ASM-UPDATED"]').text()).toBe('ASM-UPDATED')
    wrapper.unmount()
  })

  it('keeps parent lookup path priority, configuration ambiguity and refreshed source identity', async () => {
    showDetailedColumns()
    const node = (id: string, kind: DocumentNode['kind'], children: DocumentNode[] = []): DocumentNode => ({
      id, documentId: id, instancePath: `ROOT/${id}`, drawingNumber: id, name: id, fileName: id,
      kind, configuration: '默认', quantity: 1, version: 'W1', status: 'Normal', children,
    })
    const firstPart = { ...node('part-a', 'Part'), documentId: 'shared', configuration: 'A', instancePath: 'ROOT/A/PART' }
    const secondPart = { ...node('part-b', 'Part'), documentId: 'shared', configuration: 'B', instancePath: 'ROOT/B/PART' }
    const referenceRoot = node('ROOT', 'Assembly', [node('ASM-A', 'Assembly', [firstPart]), node('ASM-B', 'Assembly', [secondPart])])
    const rows: BomItem[] = [
      { sourceInstancePath: '\\root\\b\\part\\', sourceConfiguration: 'A' },
      { sourceConfiguration: 'A' },
      { sourceConfiguration: 'B' },
      {},
    ].map((source, index) => ({
      id: `row-${index}`, kind: 'Standard', sequence: index + 1, drawingNumber: `PART-${index}`, name: `零件${index}`,
      quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'shared', ...source,
    }))
    const wrapper = mount(BomManager, {
      props: { projectId: 'parent-index', sourceData: rows, standard: rows, nonStandard: [], electrical: [], referenceRoot, declarations: [], pending: false, editable: true },
      global: { stubs: { BomHierarchyOverview: true } },
    })
    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().includes('标准件'))!.trigger('click')
    const parents = () => wrapper.findAll('.pdm-bom-table tbody tr[data-row-index]:not(.is-quick-entry)').map(row =>
      row.findAll('span.pdm-bom-cell-value').find(span => ['ASM-A', 'ASM-B', 'ROOT'].includes(span.text()))?.text())
    expect(parents()).toEqual(['ASM-B', 'ASM-A', 'ASM-B', 'ROOT'])
    await wrapper.setProps({ sourceData: [{ ...rows[0]!, sourceInstancePath: 'ROOT/A/PART' }, ...rows.slice(1)] })
    await flushPromises()
    expect(parents()).toEqual(['ASM-A', 'ASM-A', 'ASM-B', 'ROOT'])
    wrapper.unmount()
  })

  it('源数据与三类BOM均汇总展示，原存档来源保持只读',async()=>{
    const source:BomItem[]=[{id:'a',kind:'Standard',sequence:1,drawingNumber:'SAME',name:'物料',quantity:0.5,unit:'001',revision:'W1',complete:true,sourceInstancePath:'ROOT/1'},{id:'b',kind:'Standard',sequence:2,drawingNumber:'SAME',name:'物料',quantity:0.5,unit:'001',revision:'W1',complete:true,sourceInstancePath:'ROOT/2'}]
    const wrapper=mount(BomManager,{props:{sourceData:source,standard:source,nonStandard:[],electrical:[],declarations:[],pending:false}})
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1);expect(wrapper.find('[aria-label="BOM显示方式"] button').exists()).toBe(false)
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click');expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1)
    expect(source.map(row=>row.quantity)).toEqual([0.5,0.5]);expect(wrapper.emitted('save')).toBeUndefined();wrapper.unmount()
  })

  it('keeps release actions out of source data and shows per-BOM release state', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-standard-1', number: 'RP-S-001', state: '审批中', steps: [], scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], createdAt: '2026-08-21T08:00:00Z',
    }
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [], electrical: [], declarations: [], releasePackages: [releasePackage], pending: false, editable: true, canManageRelease: true, canManageMechanicalRelease: true,
        versions: [{ id: 'standard-draft', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Draft', items: [], createdBy: 'admin', createdAt: '2026-08-21', updatedBy: 'admin', updatedAt: '2026-08-21' }],
      },
      global: { plugins: [ElementPlus] },
    })

    expect(wrapper.find('.pdm-bom-release-info').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-publish-actions').exists()).toBe(false)
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const releaseInfo = wrapper.get('.pdm-bom-release-info')
    const actions = wrapper.get('.pdm-bom-selection-toolbar')
    expect(releaseInfo.get('.pdm-bom-release-in-flight').text()).toBe('在途 1')
    expect(releaseInfo.get('.pdm-bom-release-versions').text()).toContain('工作版 V01')
    await releaseInfo.get('.pdm-bom-release-info-trigger').trigger('click')
    const details = await vi.waitFor(() => wrapper.get('[role="dialog"][aria-label="BOM发布信息"]'))
    expect(details.text()).toContain('在途发布包1 个')
    expect(actions.text()).toContain('处理审批 1')
    expect(actions.get('.pdm-bom-publish-actions [data-pdm-primary]').text()).toBe('发布')
    expect(details.text()).toContain('当前工作版S-V01')
    expect(details.text()).not.toContain('S-B01')
    expect(wrapper.get('.pdm-bom-save-action').text()).toBe('保存BOM')
    expect(details.findAll('button').map(button => button.text())).toEqual(['查看发布历史'])
    expect(releaseInfo.find('.pdm-bom-publish-actions').exists()).toBe(false)
    const releaseActions = ['刷新', '导入', '导出', '库存推荐', '按U9校正', '保存BOM', '发布']
    const toolbarLabels = actions.findAll('button').map(button => button.text())
    expect(toolbarLabels).toEqual(expect.arrayContaining([...releaseActions, '处理审批 1']))
    expect(toolbarLabels[toolbarLabels.indexOf('导出') - 1]).toBe('导入')
    expect(toolbarLabels).not.toContain('对账源数据')
    expect(releaseInfo.findAll('button').some(button => button.text() === '新增物料')).toBe(false)
    await details.trigger('keydown.esc')

    await actions.findAll('button').find(button => button.text() === '处理审批 1')!.trigger('click')
    expect(wrapper.find('.pdm-release-summary').exists()).toBe(true)
    const history = () => wrapper.get('.release-workspace__history')
    expect(history().get('.release-record[aria-current="true"]').text()).toContain(releasePackage.number)
    await history().get('header button').trigger('click')
    expect(wrapper.find('.pdm-release-create-form').exists()).toBe(true)
    expect(wrapper.find('.pdm-release-summary').exists()).toBe(false)
    await history().get('.release-record').trigger('click')
    expect(history().get('.release-record[aria-current="true"]').text()).toContain(releasePackage.number)
    expect(wrapper.find('.pdm-release-summary').exists()).toBe(true)

    await wrapper.setProps({ releasePackages: [] })
    const labels = actions.findAll('button').map(button => button.text())
    expect(labels).toEqual(expect.arrayContaining(releaseActions))
    expect(labels).not.toContain('发布记录')
    expect(labels).not.toContain('处理审批 1')
    wrapper.unmount()
  })

  it('发布窗口沿用已勾选的非标件，源数据待处理项不阻止创建草稿', async () => {
    const selected: BomItem = { id: 'selected', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-01',
      name: '已选零件', quantity: 5, unit: '个', revision: 'W1', complete: true }
    const other: BomItem = { ...selected, id: 'other', sequence: 2, drawingNumber: 'NS-02', name: '其余零件' }
    const unresolved: BomItem = { ...selected, id: 'unresolved', sequence: 3, drawingNumber: 'PENDING',
      name: '待分类零件', kind: 'Unclassified', pendingClassification: true }
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [selected, other], electrical: [], unclassified: [unresolved],
        declarations: [], pending: false, editable: true, canManageMechanicalRelease: true,
        drawingReviewCandidates: [selected, other].map<DrawingReviewCandidate>(item => ({
          candidateId: item.id!, bomItemId: item.id!, drawingDocumentId: `drawing-${item.id}`,
          drawingNumber: item.drawingNumber, name: item.name, bomKinds: ['NonStandard'], modelRevision: 'W1',
          state: 'ApprovedCurrent', selectable: false,
        })),
      },
      global: { stubs: { ElDrawer: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' } } },
    })
    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith('非标件'))!.trigger('click')
    const row = wrapper.findAll('.pdm-bom-table tbody tr').find(entry => entry.text().includes('NS-01'))!
    await row.get('input[aria-label="选择物料"]').setValue(true)
    await wrapper.get('.pdm-bom-publish-actions [data-pdm-primary]').trigger('click')
    await flushPromises()
    const form = wrapper.get('.pdm-release-create-form')
    const checkboxes = form.findAll<HTMLInputElement>('input[aria-label^="选择长交期物料"]')
    expect(checkboxes.filter(checkbox => checkbox.element.checked).map(checkbox => checkbox.attributes('aria-label')))
      .toEqual(['选择长交期物料 NS-01'])
    expect(form.text()).not.toContain('源数据中仍有待分类或待核对的物料')
    const requiredDate = form.get('input[aria-label="整包需求日期"]')
    expect(requiredDate.element).toHaveProperty('value', '')
    expect(form.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await requiredDate.setValue('2027-01-15')
    expect(form.get('button[type="submit"]').attributes('disabled')).toBeUndefined()
    await form.trigger('submit')
    expect(wrapper.emitted('releaseCreate')?.[0]?.[0]).toMatchObject({
      selectedBomItemIds: ['selected'], selectedBomItemQuantities: { selected: 5 },
    })
    wrapper.unmount()
  })

  it('limits standard and non-standard BOM publishing without restricting electrical publishing', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false,
        editable: true, canManageRelease: true, canManageMechanicalRelease: false,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('button').some(button => button.text() === '发布')).toBe(false)

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    expect(wrapper.findAll('button').some(button => button.text() === '发布')).toBe(false)

    await wrapper.findAll('button[role="tab"]')[3].trigger('click')
    expect(wrapper.findAll('button').some(button => button.text() === '发布')).toBe(true)
  })

  it('C3 电气件只读时不能沿用机械维护、导出或发布权限，撤权后隐藏分类', async () => {
    const mechanical = ['project.tab.bom.view', 'project.content.write', 'project.content.export', 'release.manage',
      'release.create', 'bom.mechanical.row.view', 'bom.mechanical.row.update', 'bom.mechanical.row.export']
    const project = { id: 'project', permissionSchemaVersion: 2,
      effectiveProjectPermissions: [...mechanical, 'bom.electrical.row.view'] } as ProjectSummary
    const wrapper = mount(BomManager, { props: {
      project, standard: [], nonStandard: [], electrical: [], declarations: [], pending: false,
      editable: true, canManageRelease: true, canManageMechanicalRelease: true,
    } })
    const tab = (name: string) => wrapper.findAll('button[role="tab"]').find(item => item.text().startsWith(name))
    const button = (name: string) => wrapper.findAll('button').some(item => item.text() === name)
    try {
      await tab('标准件')!.trigger('click')
      expect(button('发布')).toBe(true)
      expect(button('导出')).toBe(true)
      await tab('电气件')!.trigger('click')
      expect(button('发布')).toBe(false)
      expect(button('导出')).toBe(false)
      expect(button('导入')).toBe(false)
      await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: [...project.effectiveProjectPermissions!, 'bom.electrical.row.update'] } })
      expect(button('发布')).toBe(true)
      expect(button('导出')).toBe(false)
      await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: mechanical } })
      expect(tab('电气件')).toBeUndefined()
      expect(tab('源数据')?.attributes('aria-selected')).toBe('true')
    } finally { wrapper.unmount() }
  })

  it('C3 仅当前项目硬件工程师可用电气维护，未获机械、导出、发布授权时不显示相应入口', async () => {
    const project = { id: 'project', permissionSchemaVersion: 2, effectiveProjectPermissions: [
      'project.tab.bom.view', 'project.content.write', 'project.content.export', 'bom.electrical.edit',
      ...['view', 'create', 'update', 'delete', 'restore', 'import'].map(action => 'bom.electrical.row.' + action),
    ] } as ProjectSummary
    const wrapper = mount(BomManager, { props: {
      project, projectId: 'project', standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })
    try {
      const tabs = wrapper.findAll('button[role="tab"]')
      expect(tabs.map(item => item.text()).join()).not.toMatch(/标准件|非标件|源数据/)
      expect(tabs.find(item => item.attributes('aria-selected') === 'true')?.text()).toContain('电气件')
      const buttons = wrapper.findAll('button').map(item => item.text())
      expect(buttons).toContain('导入')
      expect(buttons).not.toContain('导出')
      expect(buttons).not.toContain('发布')
    } finally { wrapper.unmount() }
  })

  it('电气专属发布不需要通用发布管理，不可发起机械发布，单项授权和写入前置均单独核验', async () => {
    const permissions = ['project.content.view', 'project.content.write', 'project.tab.release.view', 'project.tab.bom.view',
      'bom.electrical.row.view', 'bom.electrical.row.update', 'release.electrical.view', 'release.electrical.create']
    const project = { id: 'hardware', permissionSchemaVersion: 2,
      effectiveProjectPermissions: [...permissions, 'bom.mechanical.row.view'] } as ProjectSummary
    const wrapper = mount(BomManager, { props: {
      project, projectId: project.id, standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })
    const tab = (name: string) => wrapper.findAll('button[role="tab"]').find(item => item.text().startsWith(name))!
    const publish = () => wrapper.findAll('button').some(item => item.text() === '发布')
    try {
      await tab('标准件').trigger('click')
      expect(publish()).toBe(false)
      await tab('非标件').trigger('click')
      expect(publish()).toBe(false)
      await tab('电气件').trigger('click')
      expect(publish()).toBe(true)
      for (const revoked of permissions) {
        await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: permissions.filter(code => code !== revoked) } })
        expect(publish(), revoked).toBe(false)
      }
    } finally { wrapper.unmount() }
  })

  it('发布入口按当前项目的创建发布包权限显示', async () => {
    const project = { id: 'project', permissionSchemaVersion: 2, effectiveProjectPermissions: ['project.tab.bom.view', 'bom.mechanical.row.view', 'release.manage'] } as ProjectSummary
    const wrapper = mount(BomManager, { props: {
      project, standard: [], nonStandard: [], electrical: [], declarations: [], pending: false,
      canManageRelease: true, canManageMechanicalRelease: true,
    } })
    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith('标准件'))!.trigger('click')
    const publish = () => wrapper.findAll('button').some(button => button.text() === '发布')
    expect(publish()).toBe(false)
    await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: [...project.effectiveProjectPermissions!, 'release.create'] } })
    expect(publish()).toBe(true)
    await wrapper.setProps({ project })
    expect(publish()).toBe(false)
    wrapper.unmount()
  })

  it('直接导出标准件、非标件和电气件的汇总清单', async () => {
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false },
    })

    for (const label of ['标准件', '非标件', '电气件']) {
      await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith(label))!.trigger('click')
      await wrapper.get('button[title="汇总导出 Excel"]').trigger('click')
      expect(wrapper.find('[aria-labelledby="pdm-export-dialog-title"]').exists()).toBe(false)
    }
    expect(wrapper.emitted('export')).toEqual([['Standard'], ['NonStandard'], ['Electrical']])
  })

  it('长交期发布后新建默认正式发布，首次正式发布后仅允许增补/变更', async () => {
    const longLead: ReleasePackageSummary = {
      id: 'release-long-lead', number: 'RP-LL-001', state: '已发布', steps: [], scope: 'StandardLongLead',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], createdAt: '2026-08-20T08:00:00Z',
    }
    const formal: ReleasePackageSummary = {
      ...longLead, id: 'release-formal', number: 'RP-S-001', scope: 'StandardFormal', createdAt: '2026-08-21T08:00:00Z',
    }
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [], electrical: [], declarations: [], releasePackages: [longLead], pending: false, editable: true, canManageRelease: true, canManageMechanicalRelease: true,
      },
      global: { plugins: [ElementPlus] },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('.pdm-bom-publish-actions [data-pdm-primary]').trigger('click')
    await flushPromises()
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardFormal')
    expect(wrapper.findAll('.release-mode-options button').map(button => button.attributes('value')))
      .toEqual(['StandardLongLead', 'StandardFormal', 'StandardSupplement'])

    await wrapper.setProps({ releasePackages: [longLead, formal] })
    await wrapper.get('.release-workspace__history header button').trigger('click')
    expect(wrapper.findAll('.release-mode-options button').map(button => button.attributes('value')))
      .toEqual(['StandardLongLead', 'StandardFormal', 'StandardSupplement'])
    expect(wrapper.findAll('.release-mode-options button:not([disabled])').map(button => button.attributes('value')))
      .toEqual(['StandardSupplement'])
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardSupplement')
    wrapper.unmount()
  })

  it('shows the complete material property columns in the required order', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    expect(wrapper.findAll('thead th').map(header => header.text())).toEqual([
      '', '', '序号', '物料分类', '易损', '关键', '单位', '物料编码', '物料名称', '上级物料编码', '型号', '发布版本', '备注信息', '品牌', '材质', '表面处理', '重量', '数量', '累计已发  单套总/源', '图纸附件', '状态',
    ])
  })

  it.each([
    ['standard2d', 'standard3d', 'attachments'],
    ['standard2d'],
  ])('merges saved legacy file columns into one entry: %j', async (...legacyKeys) => {
    window.localStorage.setItem('upton-pdm:bom-columns:anonymous:Standard', JSON.stringify({ visible: ['drawingNumber', ...legacyKeys], standardFiles: true }))
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, requestedBomKind: 'Standard' },
      global: { stubs: { BomHierarchyOverview: true } },
    })
    await flushPromises()
    const headers = wrapper.findAll('.pdm-bom-table thead th').map(header => header.text())
    expect(headers.filter(label => label === '图纸附件')).toHaveLength(1)
    expect(headers).not.toContain('2D图纸')
    expect(headers).not.toContain('3D模型')
    wrapper.unmount()
  })

  it('defaults heat treatment by BOM type and saves personal column visibility', async () => {
    const standard = { id: 'standard-heat', kind: 'Standard' as const, sequence: 1, drawingNumber: 'S-001', name: '标准件', quantity: 1, unit: '001', revision: 'W1', complete: true, heatTreatment: '调质' }
    const nonStandard = { id: 'non-standard-heat', kind: 'NonStandard' as const, sequence: 1, drawingNumber: 'N-001', name: '非标件', quantity: 1, unit: '001', revision: 'W1', complete: true, heatTreatment: '淬火', isWearPart: true }
    const electrical = { id: 'electrical-heat', kind: 'Electrical' as const, sequence: 1, drawingNumber: 'E-001', name: '电气件', quantity: 1, unit: '001', revision: 'W1', complete: true, heatTreatment: '退火' }
    const wrapper = mount(BomManager, {
      props: { standard: [standard], nonStandard: [nonStandard], electrical: [electrical], declarations: [], pending: false, editable: true, username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    const headers = () => wrapper.findAll('thead th').map(header => header.text())

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(headers()).not.toContain('热处理')
    await wrapper.get('.pdm-bom-column-settings-action').trigger('click')
    const heatTreatmentOption = wrapper.findAll('.pdm-column-settings-list label').find(option => option.text() === '热处理')!
    await heatTreatmentOption.get('input[type="checkbox"]').setValue(true)
    await wrapper.get('button[aria-label="上移物料名称"]').trigger('click')
    await wrapper.findAll('.el-dialog button').find(button => button.text() === '保存')!.trigger('click')
    expect(headers()).toContain('热处理')
    expect(window.localStorage.getItem('upton-plm:bom-columns:engineer:Standard')).toContain('heatTreatment')
    expect(headers().indexOf('物料名称')).toBeLessThan(headers().indexOf('物料编码'))
    expect(JSON.parse(window.localStorage.getItem('upton-plm:bom-columns:engineer:Standard')!).order)
      .toEqual(expect.arrayContaining(['name', 'drawingNumber']))

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    expect(headers()).toContain('热处理')
    expect(wrapper.get('button[aria-label="编辑热处理"]').text()).toBe('淬火')

    await wrapper.findAll('button[role="tab"]')[3].trigger('click')
    expect(headers()).not.toContain('热处理')

    await wrapper.findAll('button[role="tab"]')[4].trigger('click')
    expect(headers()).toContain('热处理')
    expect(wrapper.get('.pdm-bom-table tbody').text()).toContain('淬火')

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    await wrapper.get('button[aria-label="编辑热处理"]').trigger('click')
    const heatTreatmentEditor = wrapper.get('input[aria-label="内联编辑热处理"]')
    await heatTreatmentEditor.setValue('渗碳')
    await heatTreatmentEditor.trigger('keydown', { key: 'Enter' })
    expect(wrapper.get('button[aria-label="编辑热处理"]').text()).toBe('渗碳')
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
  })

  it('keeps the three-category BOM toolbar labels compact', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-toolbar', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '标准件', quantity: 1, unit: '001', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    expect(wrapper.get('.pdm-bom-version-picker').text()).not.toContain('查看版本')
    expect(wrapper.get('.pdm-bom-version-picker [aria-label="选择发布包"]').text()).toContain('发布对比')
  })

  it('keeps one quick-entry row at the top and excludes an untouched row from save', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: { projectId: 'project-1', standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(1)
    const quickEntry = wrapper.get('.pdm-bom-table tbody tr')
    expect(quickEntry.classes()).toContain('is-quick-entry')
    expect(quickEntry.text()).toContain('标准件')
    expect(quickEntry.text()).toContain('个')
    // 版本列紧跟型号列，标准件BOM又不显示图纸列，因此这里是第 12 个单元格。
    expect(quickEntry.findAll('td')[11].text()).toBe('未发布')
    expect(quickEntry.text()).toContain('待录入')
    expect(quickEntry.text()).not.toContain('缺3D图')
    expect(quickEntry.find('input[aria-label="选择物料"]').exists()).toBe(false)
    expect(quickEntry.find('input[aria-label="数量"]').exists()).toBe(false)
    expect(quickEntry.get('input[aria-label="上级物料编码"]').attributes('placeholder')).toBe('')

    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')?.[0]?.[1]).toEqual([])

    await wrapper.get('input[aria-label="物料名称"]').setValue('快捷新增物料')
    await flushPromises()
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-bom-table tbody tr')[0]!.classes()).toContain('is-quick-entry')

    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')?.[1]?.[1] as BomItem[]
    expect(saved).toHaveLength(1)
    expect(saved[0].name).toBe('快捷新增物料')
  })

  it('counts pending materials with the same distinct-material rule as source data', async () => {
    const duplicatePending = [
      { id: 'pending-1', kind: 'Unclassified' as const, sequence: 1, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, pendingClassification: true },
      { id: 'pending-2', kind: 'Unclassified' as const, sequence: 2, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, pendingClassification: true },
    ]
    const wrapper = mount(BomManager, {
      props: { sourceData: duplicatePending, standard: [], nonStandard: [], unclassified: duplicatePending, electrical: [], declarations: [], pending: false },
    })

    const sourceTab = wrapper.get('.pdm-source-data-tab')
    expect(sourceTab.text()).toBe('源数据1')
    expect(sourceTab.attributes('title')).toBe('待处理 1 项')
    expect(sourceTab.find('.pdm-tab-update-dot').exists()).toBe(true)
    expect(wrapper.get('.pdm-bom-unresolved-count').text()).toBe('待处理 1')
    await wrapper.setProps({ unclassified: duplicatePending.map(item => ({ ...item, manuallyExcluded: true })) })
    expect(sourceTab.find('.pdm-tab-update-dot').exists()).toBe(false)
    expect(sourceTab.attributes('title')).toBeUndefined()
    expect(wrapper.find('.pdm-bom-unresolved-count').exists()).toBe(false)
    wrapper.unmount()
  })

  it('warns beside the model when it differs from the linked design-tree drawing name', () => {
    const row: BomItem = {
      id: 'bom-drawing-name', kind: 'Standard', sequence: 1, drawingNumber: 'P-002', name: '物料名称', specification: 'MODEL-002', quantity: 1, unit: '件', revision: 'W1', complete: true,
      source: 'Auto', sourceDocumentId: 'document-2', sourceInstancePath: 'R70000050.02-1/CQ-WS-ISO63-PT2-20250520113101861-1', manuallyOverridden: true, reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与图档源数据不一致：物料分类。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [row], standard: [row], nonStandard: [], electrical: [], declarations: [], pending: false,
        documents: [{ id: 'document-2', projectId: 'project-1', drawingNumber: 'P-002', name: 'R70000050.02-1/CQ-WS-ISO63-PT2-20250520113101861-1', fileName: 'CQ-WS-ISO63-PT2-20250520113101861.SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' }],
      },
    })

    expect(wrapper.find('.pdm-bom-drawing-name-cell').exists()).toBe(false)
    expect(wrapper.findAll('thead th').map(header => header.text())).not.toContain('图纸名称')
    const warning = wrapper.get('.pdm-bom-drawing-name-warning')
    expect(warning.attributes('aria-label')).toBe('图纸名称与BOM型号不一致')
    expect(warning.attributes('title')).toBe('设计树图纸名称：CQ-WS-ISO63-PT2-20250520113101861；BOM型号：MODEL-002')
    expect(wrapper.get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(wrapper.find('.pdm-bom-reconciliation').exists()).toBe(false)
  })

  it('shows drawing approval status instead of 2D and 3D before the first non-standard BOM release', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [], electrical: [], declarations: [], pending: false, editable: true,
        nonStandard: [{ id: 'non-standard-unreviewed', kind: 'NonStandard', sequence: 1, drawingNumber: '', name: '待发布非标件', material: '6061', quantity: 1, unit: '件', revision: 'W1', complete: true, sourceDocumentId: 'model-unreviewed' }],
        validationRules: {
          standard: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
          nonStandard: ['drawingNumber', 'name', 'unit', 'material', 'quantity', 'revision'],
          electrical: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
        },
        drawingReviewCandidates: [{ candidateId: 'review-unreviewed', bomItemId: 'non-standard-unreviewed', modelDocumentId: 'model-unreviewed', drawingNumber: '', name: '待发布非标件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'Ready', reason: '当前工程图尚未发起审核', selectable: true }],
      },
    })

    const nonStandardTab = wrapper.findAll('button[role="tab"]').find(tab => tab.text().includes('非标件'))
    expect(nonStandardTab).toBeDefined()
    await nonStandardTab!.trigger('click')
    expect(wrapper.text()).not.toContain('缺少物料编码')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(wrapper.findAll('thead th').map(header => header.text())).toContain('图纸审批')
    expect(wrapper.get('.pdm-bom-drawing-review-status').text()).toBe('待发起')
    expect(wrapper.get('.pdm-bom-drawing-review-status').attributes('title')).toBe('当前工程图尚未发起审核')
    expect(wrapper.get('.pdm-bom-drawing-audit-cell').text()).not.toContain('2D')
    expect(wrapper.get('.pdm-bom-drawing-audit-cell').text()).not.toContain('3D')
  })

  it('keeps 2D and 3D in the drawing column after the non-standard BOM is formally released', async () => {
    const row: BomItem = { id: 'non-standard-released', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-001', name: '已发布非标件', quantity: 1, unit: '件', revision: 'W1', complete: true }
    const release = { id: 'release-ns-1', number: 'RP-NS-1', scope: 'NonStandardWithDrawing', state: '已发布', nonStandardBomSnapshot: [] } as unknown as ReleasePackageSummary
    const wrapper = mount(BomManager, {
      props: { standard: [], electrical: [], nonStandard: [row], declarations: [], pending: false, releasePackages: [release] },
    })

    const nonStandardTab = wrapper.findAll('button[role="tab"]').find(tab => tab.text().includes('非标件'))
    await nonStandardTab!.trigger('click')
    expect(wrapper.findAll('thead th').map(header => header.text())).toContain('图纸')
    expect(wrapper.findAll('thead th').map(header => header.text())).not.toContain('图纸审批')
    expect(wrapper.find('.pdm-bom-drawing-review-status').exists()).toBe(true)
    expect(wrapper.get('.pdm-bom-drawing-audit-cell').text()).toContain('2D3D')
  })

  it('只从已发布非标件原件复制，沿用正式属性且单独保存、选择和编辑新物料', async () => {
    const original: BomItem = { id: 'source', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-001', name: '底板',
      material: '45钢', specification: '板-01', surfaceTreatment: '发黑', heatTreatment: '无',
      quantity: 5, unit: '001', revision: 'A', complete: true, sourceDocumentId: 'model' }
    const copy: BomItem = { ...original, id: 'copy', source: 'MaterialCopy', copiedFromBomItemId: 'source',
      copiedFromReleasePackageId: 'release', sequence: 2, drawingNumber: '', material: '铝', quantity: 1 }
    const release = { id: 'release', number: 'RP-1', scope: 'NonStandardWithDrawing', state: '已发布',
      nonStandardBomSnapshot: [original], selectedBomItemIds: ['source'], versionBindings: [], publishedAt: '2026-11-03' } as unknown as ReleasePackageSummary
    materialApi.copyNonStandardBomItem.mockResolvedValueOnce(copy)
    const wrapper = mount(BomManager, { props: { standard: [], electrical: [], nonStandard: [{ ...original, material: '铜' }],
      declarations: [], pending: false, editable: true, token: 'token', projectId: 'project', requestedBomKind: 'NonStandard',
      documentRelations: [{ modelDocumentId: 'model', drawingDocumentId: 'drawing' }], releasePackages: [release] },
      global: { stubs: { ElDialog: { template: '<div><slot /></div>' } } } })
    try {
      await flushPromises()
      const button = wrapper.get('.pdm-bom-copy-action')
      expect(button.attributes('disabled')).toBeDefined()
      await wrapper.get('tr[data-row-index="0"] input[type=checkbox]').setValue(true)
      expect(button.attributes('disabled')).toBeUndefined()
      await button.trigger('click')
      const form = wrapper.get('.bom-copy')
      expect(form.get('[aria-label="材质"]').element).toHaveProperty('value', '45钢')
      await form.get('[aria-label="材质"]').setValue('铝')
      await form.get('[aria-label="单套数量"]').setValue('0.5')
      expect(form.get('button[type=submit]').attributes('disabled')).toBeDefined()
      await form.get('[aria-label="单套数量"]').setValue('1')
      expect(form.get('button[type=submit]').attributes('disabled')).toBeDefined()
      await form.get('.process-confirmation input').setValue(true)
      expect(form.get('button[type=submit]').attributes('disabled')).toBeUndefined()
      await form.trigger('submit')
      await flushPromises()
      expect(materialApi.copyNonStandardBomItem).toHaveBeenCalledWith('project', {
        requestId: expect.any(String), sourceBomItemId: 'source', name: '底板', specification: '板-01',
        material: '铝', surfaceTreatment: '发黑', heatTreatment: '无', quantity: 1, processConfirmed: true,
      }, 'token')
      expect(wrapper.emitted('materialCodeChanged')).toHaveLength(1)
      await wrapper.setProps({ nonStandard: [original, copy] })
      await flushPromises()
      const added = wrapper.get('tr[data-row-index="1"]')
      expect(added.text()).toContain('待分配料号')
      expect(added.get('input[type=checkbox]').element).toHaveProperty('checked', true)
      expect(button.attributes('disabled')).toBeDefined()
      expect(added.find('[aria-label="编辑物料编码"]').exists()).toBe(false)
      expect(added.find('[aria-label="编辑物料分类"]').exists()).toBe(false)
      expect(added.find('[aria-label="编辑材质"]').exists()).toBe(true)
      await added.get('[aria-label="编辑型号"]').trigger('click')
      await flushPromises()
      const editor = wrapper.get('.pdm-bom-inline-editor')
      await editor.setValue('板-02')
      await editor.trigger('blur')
      expect(added.text()).toContain('板-02')
      expect(original.specification).toBe('板-01')
      expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
      await wrapper.setProps({ editable: false })
      expect(wrapper.find('.pdm-bom-copy-action').exists()).toBe(false)
    } finally { wrapper.unmount() }
  })

  it('edits one impact stage on formal BOMs and hides the field from wear parts', async () => {
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'bom-impact', sequence: 1, drawingNumber: 'S-001', name: '关键件', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual', isWearPart: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const impact = wrapper.get('select[aria-label="设置S-001影响阶段"]')
    expect(impact.findAll('option').map(option => option.text())).toEqual(['—', '装配', '调试'])
    await impact.setValue('Commissioning')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.at(-1)?.[1] as BomItem[])[0].impactStage).toBe('Commissioning')
    wrapper.unmount()

    const wearWrapper = mount(BomManager, { props: {
      standard: [{ id: 'bom-impact', sequence: 1, drawingNumber: 'S-001', name: '关键件', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual', isWearPart: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })
    await wearWrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith('易损件'))!.trigger('click')
    expect(wearWrapper.findAll('thead th').map(header => header.text())).not.toContain('关键')
    expect(wearWrapper.find('.pdm-bom-impact-cell').exists()).toBe(false)
    wearWrapper.unmount()
  })

  it('opens the full issue comparison from the problem column while keeping the model warning passive', async () => {
    const source: BomItem = {
      id: 'bom-issue-detail', kind: 'Standard', sequence: 1, drawingNumber: 'P-003', name: '源物料', specification: 'SOURCE-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: true,
      source: 'Auto', sourceDocumentId: 'document-3', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：型号。',
    }
    const maintained: BomItem = { ...source, name: '维护物料', specification: 'BOM-MODEL', manuallyOverridden: true }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [maintained], nonStandard: [], electrical: [], declarations: [], pending: false,
        documents: [{ id: 'document-3', projectId: 'project-1', drawingNumber: 'P-003', name: '设计树零件', fileName: 'DESIGN-TREE-NAME.SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' }],
      },
    })

    expect(wrapper.get('.pdm-bom-drawing-name-warning').element.tagName).toBe('SPAN')
    const issueButton = wrapper.get('button[aria-label="查看问题详情：型号不一致"]')
    expect(issueButton.text()).toBe('型号不一致')

    await issueButton.trigger('click')
    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.attributes('role')).toBe('dialog')
    expect(dialog.text()).toContain('问题详情')
    expect(dialog.text()).toContain('设计树图纸名称')
    expect(dialog.text()).toContain('DESIGN-TREE-NAME')
    expect(dialog.find('[aria-label^="BOM型号："]').exists()).toBe(true)
    expect(dialog.text()).toContain('BOM-MODEL')
    expect(dialog.text()).toContain('仅用于提醒，不限制保存、审批及后续操作。')

    await wrapper.get('button[aria-label="关闭问题详情"]').trigger('click')
    expect(wrapper.find('.pdm-bom-issue-dialog').exists()).toBe(false)
  })

  it('attributes issue fields to the data source that actually differs', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'standard-01020070208', status: 'NoMatch', material: null, candidates: [], application: null,
      issues: ['料号不存在于料品主档'],
    }])
    const source: BomItem = {
      id: 'standard-01020070208', kind: 'Standard', sequence: 1, drawingNumber: '01020070208', name: '接头',
      specification: 'SDBT-MSB-1L-PU-K-0.3-M8', brand: 'FESTO', quantity: 1, unit: '001', revision: 'W1', complete: true,
      source: 'Auto', sourceDocumentId: 'document-1',
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料编码、型号、品牌。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [source], nonStandard: [], electrical: [], declarations: [], pending: false,
        editable: true, token: 'token', projectId: 'project-1',
        documents: [{ id: 'document-1', projectId: 'project-1', drawingNumber: '01020070208', name: '接头', fileName: 'SDBT-MSB-1L-PU-K-0.3-M8-20211029105700974 (1).SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：料号不存在"]').trigger('click')

    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.text()).toContain('不存在于料品主档，无法核对型号和品牌')
    expect(dialog.text()).toContain('请引用已有料品或申请料号')
    expect(dialog.text()).not.toContain('与最新图档源数据不一致')
    expect(dialog.text()).not.toContain('图档源物料编码')
    expect(dialog.text()).not.toContain('图档源品牌')
    expect(dialog.findAll('.pdm-bom-issue-basis').map(item => item.text()))
      .toEqual(['料品主档', '设计树图纸名称'])
  })

  it.each(['Standard', 'Electrical'] as const)('%s 工具栏直接打开列设置，选行只切换新增和替换入口', async kind => {
    const item: BomItem = { id: 'A', sequence: 1, kind, drawingNumber: 'A', name: '原名', specification: '旧型号',
      brand: '原品牌', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, {
      props: { standard: kind === 'Standard' ? [item] : [], electrical: kind === 'Electrical' ? [item] : [],
        nonStandard: [], declarations: [], requestedBomKind: kind, projectId: 'project', token: 'token', pending: false, editable: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const toolbar = wrapper.get('.pdm-bom-selection-toolbar')
    const settings = toolbar.get('.pdm-bom-filters > .pdm-bom-column-settings-action')
    expect(settings.text()).toBe('列设置')
    expect(toolbar.text()).not.toMatch(/查看设置|本页资料缺项|按主档填入|新增引用/)
    const add = toolbar.get('.pdm-bom-material-code-toolbar-action')
    expect(add.text()).toBe('新增物料')
    const select = wrapper.get('input[aria-label="选择物料"]')
    await select.setValue(true)
    expect(add.text()).toBe('替换物料')
    expect(toolbar.text()).not.toContain('按主档填入')
    await select.setValue(false)
    expect(add.text()).toBe('新增物料')
    await settings.trigger('click')
    expect(wrapper.get('.el-dialog').text()).toContain('BOM列设置')
    expect(wrapper.emitted('save')).toBeUndefined()
    wrapper.unmount()
  })

  it('confirms master model and brand independently, clears resolved warnings and retains quantity issues', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'model-brand', status: 'ValidationFailed', candidates: [], application: null, issues: ['型号与料品主档不一致', '图档品牌缺失'],
      material: { id: 'master-model', materialCode: '01020012220', name: '接头', specification: 'GD-150F', brand: '福鸟', approvalStatus: 'Approved', isArchived: false },
    }])
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'model-brand', kind: 'Standard', sequence: 1, drawingNumber: '01020012220', name: '旧名称', specification: 'GD-150F-2021122809001663', brand: '', sourceDocumentId: 'document-1', source: 'Auto', quantity: 2, unit: '001', revision: 'W1', complete: true,
        reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：型号、品牌、数量。' }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
    } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：型号等3项不一致"]').trigger('click')
    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.text()).toContain('物料名称将更新为料品主档中的「接头」')
    await dialog.findAll('button').find(button => button.text() === '填入主档信息')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：数量不一致"]').exists()).toBe(true)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = (wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]!
    expect(saved).toMatchObject({ drawingNumber: '01020012220', name: '接头', specification: 'GD-150F', brand: '福鸟', quantity: 2 })
    // 保存后服务器返回历史提示时，也应依据当前值判断。
    await wrapper.setProps({ standard: [{ ...saved }] })
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：数量不一致"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it.each(['Standard', 'Electrical'] as const)('核对%s重新启用的料品后立即清除历史编码提示，无需改号或保存', async kind => {
    const material = { id: 'reactivated-master', materialCode: '01020007010', name: '限位开关',
      specification: 'APL6-01', brand: 'AIRTAC', approvalStatus: 'Approved', isArchived: true }
    const item: BomItem = { id: 'reactivated', kind, sequence: 1, drawingNumber: material.materialCode,
      name: material.name, specification: material.specification, brand: material.brand, quantity: 3, unit: '001',
      revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1',
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码。' }
    const resolve = (archived: boolean) => [{ bomItemId: item.id, status: archived ? 'ValidationFailed' : 'Verified',
      material: { ...material, isArchived: archived }, candidates: [], application: null, issues: archived ? ['料品主档已归档'] : [] }]
    materialApi.resolveBomMaterialCodes.mockResolvedValue(resolve(true))
    const items = { [kind === 'Standard' ? 'standard' : 'electrical']: [item] }
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], ...items,
      declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1', requestedBomKind: kind } })
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：料品已停用"]').exists()).toBe(true)
    materialApi.resolveBomMaterialCodes.mockResolvedValue(resolve(false))
    await wrapper.findAll('button').find(button => button.text() === '核对料号')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：料品已停用"]').exists()).toBe(false)
    expect(wrapper.find('button[aria-label="查看问题详情：物料编码不一致"]').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe(material.materialCode)
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(item.quantity).toBe(3)
    // 后台刷新仍带旧记录时，继续按最新核对结果显示；重新进入页面也自动核对。
    await wrapper.setProps({ [kind === 'Standard' ? 'standard' : 'electrical']: [{ ...item }] })
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：物料编码不一致"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('重新启用后只清除编码旧提示，保留型号及数量差异', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'reactivated-with-differences', status: 'ValidationFailed', candidates: [], application: null,
      issues: ['型号与料品主档不一致'],
      material: { id: 'master', materialCode: '01020013853', name: '型材', specification: 'MX-78*74', brand: '国优', approvalStatus: 'Approved', isArchived: false },
    }])
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'reactivated-with-differences', kind: 'Standard', sequence: 1, drawingNumber: '01020013853',
        name: '型材', specification: 'MX-OLD', brand: '国优', quantity: 4, unit: '001', revision: 'W1', complete: true,
        source: 'Auto', sourceDocumentId: 'document-1', reconciliationStatus: 'ManualOverrideMismatch',
        reconciliationNote: 'BOM维护值与料品主档不一致：物料编码、型号、数量。' }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      token: 'token', projectId: 'project-1', requestedBomKind: 'Standard',
    } })
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：型号、数量不一致"]').exists()).toBe(true)
    expect(wrapper.emitted('save')).toBeUndefined()
    wrapper.unmount()
  })

  it('fills archived master model and brand while retaining the archived material code warning', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'model-brand', status: 'ValidationFailed', candidates: [], application: null, issues: ['料品主档已归档', '型号与料品主档不一致', '图档品牌缺失'],
      material: { id: 'master-model', materialCode: '01020012220', name: '接头', specification: 'GD-150F', brand: '福鸟', approvalStatus: 'Approved', isArchived: true },
    }])
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'model-brand', kind: 'Standard', sequence: 1, drawingNumber: '01020012220', name: '接头', specification: 'GD-150F-2021122809001663', brand: '', sourceDocumentId: 'document-1', source: 'Auto', quantity: 2, unit: '001', revision: 'W1', complete: true,
        reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码、型号、品牌。' }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
    } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：料品已停用"]').trigger('click')
    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    await dialog.findAll('button').find(button => button.text() === '填入主档信息')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：料品已停用"]').exists()).toBe(true)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = (wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]!
    expect(saved).toMatchObject({ drawingNumber: '01020012220', specification: 'GD-150F', brand: '福鸟', quantity: 2 })
    // 保存后服务器返回历史提示时，也应依据当前值判断。
    await wrapper.setProps({ standard: [{ ...saved }] })
    await flushPromises()
    expect(wrapper.find('button[aria-label="查看问题详情：料品已停用"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it.each([['接头', '接头'], ['  ', '旧名称']])('fills brand and uses master name %j when available', async (masterName, expectedName) => {
    const success = vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'brand-empty', status: 'ValidationFailed', candidates: [], application: null, issues: ['图档品牌缺失'],
      material: { id: 'material-brand', materialCode: '01020009750', name: masterName, specification: 'CEF-1.0', brand: '西霸士', approvalStatus: 'Approved', isArchived: false },
    }])
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'brand-empty', kind: 'Standard', sequence: 1, drawingNumber: '01020009750', name: '旧名称', specification: 'CEF-1.0', brand: '', sourceDocumentId: 'document-1', source: 'Auto', quantity: 1, unit: '001', revision: 'W1', complete: true, reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：品牌。' }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
    } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：品牌不一致"]').trigger('click')
    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.text()).toContain('西霸士')
    expect(dialog.findAll('button').some(button => button.text() === '知道了')).toBe(false)
    expect(dialog.findAll('button').filter(button => button.text() === '填入主档信息')).toHaveLength(1)
    expect(dialog.text().includes('物料名称将更新为料品主档中的「接头」')).toBe(Boolean(masterName.trim()))
    await dialog.findAll('button').find(button => button.text() === '填入主档信息')!.trigger('click')
    await flushPromises()
    const comparisonRows = dialog.findAll('.pdm-bom-issue-comparison')
    expect(comparisonRows.map(row => row.get('[role="rowheader"]').text())).toEqual(masterName.trim() ? ['品牌', '物料名称'] : ['品牌'])
    expect(comparisonRows[0]!.findAll('[role="cell"]').map(cell => cell.text())).toEqual(['西霸士', '西霸士'])
    if (masterName.trim()) expect(comparisonRows[1]!.findAll('[role="cell"]').map(cell => cell.text())).toEqual([expectedName, expectedName])
    expect(dialog.find('mark').exists()).toBe(false)
    await dialog.findAll('button').find(button => button.text() === '撤销填入')!.trigger('click')
    expect(dialog.get('[role="rowheader"]').text()).toBe('品牌')
    expect(dialog.findAll('.pdm-bom-issue-comparison')[0]!.findAll('[role="cell"]').map(cell => cell.text())).toEqual(['西霸士', '未填写'])
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    await dialog.findAll('button').find(button => button.text() === '填入主档信息')!.trigger('click')
    await dialog.get('button[aria-label="关闭问题详情"]').trigger('click')
    expect(wrapper.find('.pdm-bom-issue-dialog').exists()).toBe(false)
    expect(wrapper.find('button[aria-label="查看问题详情：品牌不一致"]').exists()).toBe(false)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]).toMatchObject({ brand: '西霸士', name: expectedName, drawingNumber: '01020009750', specification: 'CEF-1.0' })
    wrapper.unmount()
    success.mockRestore()
  })

  it('keeps the source-data basis when the drawing source really differs', async () => {
    const source: BomItem = {
      id: 'source-1', kind: 'Standard', sequence: 1, drawingNumber: 'P-100', name: '源物料', specification: 'SRC-M', brand: 'SRC-B',
      quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1',
    }
    const maintained: BomItem = {
      ...source, specification: 'BOM-M', brand: 'BOM-B', manuallyOverridden: true,
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：型号、品牌。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [maintained], nonStandard: [], electrical: [], declarations: [], pending: false,
        editable: true, token: 'token', projectId: 'project-1',
        documents: [{ id: 'document-1', projectId: 'project-1', drawingNumber: 'P-100', name: '源物料', fileName: 'P-100.SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：型号、品牌不一致"]').trigger('click')
    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.text()).toContain('与最新图档源数据不一致：品牌')
    expect(dialog.text()).toContain('设计树图纸名称与BOM型号不一致（型号）')
    expect(dialog.text()).toContain('SRC-B')
    expect(dialog.text()).toContain('BOM-B')
    expect(dialog.findAll('.pdm-bom-issue-basis').map(item => item.text()))
      .toEqual(['设计树图纸名称', '图档源数据'])
  })

  it('reports a quantity difference against the design tree as a source mismatch', async () => {
    const source: BomItem = {
      id: 'source-quantity', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-100', name: '导杆立柱', specification: '7080113.00-05',
      quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-9',
      sourceInstancePath: '7080113.00/7080113.00-05-1',
    }
    const maintained: BomItem = {
      ...source, quantity: 2, manuallyOverridden: true,
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：数量。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [], nonStandard: [maintained], electrical: [], declarations: [], pending: false,
        editable: true, token: 'token', projectId: 'project-1',
        documents: [{ id: 'document-9', projectId: 'project-1', drawingNumber: 'NS-100', name: '导杆立柱', fileName: 'NS-100.SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    await flushPromises()
    await wrapper.get('button[aria-label="查看问题详情：数量不一致"]').trigger('click')

    const dialog = wrapper.get('.pdm-bom-issue-dialog')
    expect(dialog.text()).toContain('与最新图档源数据不一致：数量')
    expect(dialog.findAll('[role="columnheader"]').map(header => header.text())).toEqual(['字段', '图档源数据', '当前 BOM'])
    expect(dialog.get('[role="rowheader"]').text()).toBe('数量')
    expect(dialog.get('[aria-label="图档源数量：1"]').text()).toBe('1')
    expect(dialog.get('[aria-label="BOM数量：2"]').text()).toBe('2')
    wrapper.unmount()
  })

  it('marks stocked material codes and keeps only issue details in status cells', async () => {
    setMaterialStockContext('bom-information-test')
    await refreshMaterialStockPlans(async () => ({ enterpriseCode: '01', organizationCode: '7', items: ['S-001', 'S-002'].map(materialCode => ({ enterpriseCode: '01', organizationCode: '7', materialCode, isEffective: true, safetyStockQuantity: 15, reorderQuantity: 50, unitName: '个', syncedAt: '2026-10-23T08:00:00Z' })) }))
    const autoAdded: BomItem = {
      id: 'bom-auto-added', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '正常物料', quantity: 1, unit: '件', revision: 'W1', complete: true,
      source: 'Auto', sourceDocumentId: 'document-1', reconciliationStatus: 'AutoAdded', reconciliationNote: '图档源数据新增，已根据物料分类自动进入标准件BOM。',
    }
    const mismatch: BomItem = {
      ...autoAdded, id: 'bom-mismatch', sequence: 2, drawingNumber: 'S-002', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料编码、型号、品牌。',
    }
    const writebackFailed: BomItem = {
      ...autoAdded, id: 'bom-writeback-failed', sequence: 3, drawingNumber: 'S-003', reconciliationStatus: 'SourceMatched', reconciliationNote: '属性写回SolidWorks失败，请检查本地文件。', propertyWritebackStatus: 'Failed',
    }
    const legacyNameMismatch: BomItem = {
      ...autoAdded, id: 'bom-legacy-name', sequence: 4, drawingNumber: 'S-004', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料名称。',
    }
    const legacyCodeAndNameMismatch: BomItem = {
      ...autoAdded, id: 'bom-legacy-code-name', sequence: 5, drawingNumber: 'S-005', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料编码、物料名称。',
    }
    const wrapper = mount(BomManager, {
      props: { sourceData: [autoAdded, mismatch, writebackFailed, legacyNameMismatch, legacyCodeAndNameMismatch], standard: [autoAdded, mismatch, writebackFailed, legacyNameMismatch, legacyCodeAndNameMismatch], nonStandard: [], electrical: [], declarations: [], pending: false },
    })

    const rows = wrapper.findAll('.pdm-bom-table tbody tr')
    expect(rows[0].get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(rows[0].get('[data-bom-field="drawingNumber"] .pdm-stocked-material-highlight').attributes('title')).toContain('安全库存：15个')
    expect(rows[0].get('.pdm-bom-name-value').text()).toBe('正常物料')
    expect(rows[0].findAll('.pdm-stocked-material-highlight')).toHaveLength(1)
    expect(rows[0].get('[data-bom-field="drawingNumber"] .pdm-stocked-material-highlight').text()).toBe(autoAdded.drawingNumber)
    expect(rows[2].find('.pdm-stocked-material-highlight').exists()).toBe(false)
    expect(rows[0].find('.pdm-stocked-badge').exists()).toBe(false)
    expect(rows[0].classes()).not.toContain('is-reconciliation-issue')
    expect(rows[1].get('.pdm-bom-reconciliation-cell').text()).toBe('物料编码不一致')
    expect(rows[1].get('.pdm-bom-reconciliation').attributes('title')).toBe('BOM维护值与最新图档源数据不一致：物料编码。')
    expect(rows[1].classes()).toContain('is-reconciliation-issue')
    expect(rows[2].get('.pdm-bom-reconciliation-cell').text()).toBe('写回失败')
    expect(rows[2].get('.pdm-bom-source').classes()).toContain('is-critical')
    expect(rows[2].get('.pdm-bom-reconciliation').attributes('title')).toBe('属性写回SolidWorks失败，请检查本地文件。')
    expect(rows[3].get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(rows[3].classes()).not.toContain('is-reconciliation-issue')
    expect(rows[4].get('.pdm-bom-reconciliation-cell').text()).toBe('物料编码不一致')
    expect(rows[4].get('.pdm-bom-reconciliation').attributes('title')).toBe('BOM维护值与最新图档源数据不一致：物料编码。')
  })

  it('paginates source and categorized BOM rows at 50 by default with 30, 100 and 200 choices', async () => {
    const items: BomItem[] = Array.from({ length: 55 }, (_, index) => ({
      id: `bom-page-${index + 1}`, kind: 'Standard', sequence: index + 1, drawingNumber: `P-${String(index + 1).padStart(3, '0')}`,
      name: `零件${index + 1}`, quantity: 1, unit: '件', revision: 'W1', complete: true,
    }))
    const wrapper = mount(BomManager, {
      props: { sourceData: items, standard: items, nonStandard: [], electrical: [], declarations: [], pending: false },
    })

    const pageSize = wrapper.get('select[aria-label="BOM明细每页条数"]')
    expect((pageSize.element as HTMLSelectElement).value).toBe('50')
    expect(pageSize.findAll('option').map(option => option.text())).toEqual(['30条/页', '50条/页', '100条/页', '200条/页'])
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(50)

    await wrapper.get('button[aria-label="BOM明细下一页"]').trigger('click')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(5)
    await pageSize.setValue('100')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(55)

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await pageSize.setValue('50')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(50)

    expect(wrapper.find('[aria-label="BOM显示方式"] button').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(50)
    expect((wrapper.get('select[aria-label="BOM明细每页条数"]').element as HTMLSelectElement).value).toBe('50')
    await wrapper.get('button[aria-label="BOM明细下一页"]').trigger('click')
    expect(wrapper.findAll('.pdm-bom-table tbody tr')).toHaveLength(5)
  })

  it('selects and clears only the current source-data page from the header checkbox', async () => {
    const items: BomItem[] = Array.from({ length: 55 }, (_, index) => ({
      id: `bom-select-page-${index + 1}`, kind: 'Standard', sequence: index + 1, drawingNumber: `S-${String(index + 1).padStart(3, '0')}`,
      name: `分页物料${index + 1}`, quantity: 1, unit: '件', revision: 'W1', complete: true,
    }))
    const wrapper = mount(BomManager, {
      props: { sourceData: items, standard: items, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })
    const selectPage = wrapper.get('input[aria-label="选择全部源数据物料"]')

    await selectPage.setValue(true)
    expect(wrapper.get('.pdm-bom-selection-summary').text()).toBe('已选择 50 项')
    expect(wrapper.findAll('input[aria-label="选择物料"]').filter(input => (input.element as HTMLInputElement).checked)).toHaveLength(50)

    await wrapper.get('button[aria-label="BOM明细下一页"]').trigger('click')
    expect((wrapper.get('input[aria-label="选择全部源数据物料"]').element as HTMLInputElement).checked).toBe(false)
    expect(wrapper.findAll('input[aria-label="选择物料"]').filter(input => (input.element as HTMLInputElement).checked)).toHaveLength(0)

    await wrapper.get('input[aria-label="选择全部源数据物料"]').setValue(true)
    expect(wrapper.get('.pdm-bom-selection-summary').text()).toBe('已选择 55 项')
    expect(wrapper.findAll('input[aria-label="选择物料"]').filter(input => (input.element as HTMLInputElement).checked)).toHaveLength(5)

    await wrapper.get('input[aria-label="选择全部源数据物料"]').setValue(false)
    expect(wrapper.get('.pdm-bom-selection-summary').text()).toBe('已选择 50 项')
    await wrapper.get('button[aria-label="BOM明细上一页"]').trigger('click')
    expect((wrapper.get('input[aria-label="选择全部源数据物料"]').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.findAll('input[aria-label="选择物料"]').filter(input => (input.element as HTMLInputElement).checked)).toHaveLength(50)
  })

  it('keeps the full material name as a tooltip while the column is visually truncated', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-name', sequence: 1, drawingNumber: 'STD-001', name: '这是一个超过八个字的物料名称', quantity: 1, unit: '件', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    const nameValue = wrapper.get('.pdm-bom-name-value')
    expect(nameValue.attributes('title')).toBe('这是一个超过八个字的物料名称')
    expect(nameValue.text()).toBe('这是一个超过八个字的物料名称')
  })

  it('counts deleted summary groups and restores all members of the selected group', async () => {
    const deleted: BomItem = { id: 'deleted-first', kind: 'Standard', sequence: 1, drawingNumber: 'DELETED', name: '回收物料', quantity: 100, unit: '001', revision: 'W1', complete: true,
      manuallyExcluded: true, sourceDocumentId: 'doc', summaryItemIds: ['deleted-first', 'deleted-second'], summaryFingerprint: 'fingerprint' }
    const wrapper = mount(BomManager, { props: { standard: [deleted], nonStandard: [{ ...deleted, id: 'other-kind', kind: 'NonStandard' }], electrical: [], declarations: [], pending: false, editable: true } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '回收站 1')!.trigger('click')
    expect(wrapper.findAll('.pdm-bom-recycle-dialog tbody tr')).toHaveLength(1)
    await wrapper.get('input[aria-label="选择回收站物料"]').setValue(true)
    await wrapper.findAll('.pdm-bom-recycle-dialog button').find(button => button.text().includes('恢复选中'))!.trigger('click')
    expect(wrapper.emitted('batchRestore')).toEqual([[['deleted-first', 'deleted-second'], 'Original']])
    wrapper.unmount()
  })

  it('服务端汇总数量直接提交总数，不读取和分配结构明细',async()=>{
    const row:BomItem={id:'first',summaryItemIds:['first','second','third'],summaryFingerprint:'fingerprint',kind:'Standard',sequence:1,drawingNumber:'STD',name:'物料',quantity:3,unit:'001',revision:'W1',complete:true}
    const wrapper=mount(BomManager,{props:{standard:[row],nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,projectId:'project',token:'token'}})
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click');await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('4');await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown',{key:'Enter'});await flushPromises()
    expect(materialApi.getBomInstances).not.toHaveBeenCalled();expect(wrapper.find('[aria-labelledby="pdm-summary-quantity-title"]').exists()).toBe(false)
    await wrapper.get('.pdm-bom-save-action').trigger('click');const saved=wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved[0]).toMatchObject({quantity:4,editedFields:['quantity'],summaryItemIds:row.summaryItemIds});expect(saved[0].quantityAllocations).toBeUndefined();wrapper.unmount()
  })

  it('shows downloadable 2D and 3D drawings for released non-standard BOM rows', async () => {
    const linked = { id: 'bom-linked', kind: 'NonStandard' as const, sequence: 1, drawingNumber: 'N-001', name: '非标零件', quantity: 2, unit: '件', revision: 'W1', complete: true, source: 'Auto' as const, sourceDocumentId: 'model-1' }
    const missingDrawing = { id: 'bom-missing-drawing', kind: 'NonStandard' as const, sequence: 2, drawingNumber: 'N-002', name: '缺工程图零件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto' as const, sourceDocumentId: 'model-2' }
    const manual = { id: 'bom-manual', kind: 'NonStandard' as const, sequence: 3, drawingNumber: 'N-003', name: '人工非标件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [linked, missingDrawing], standard: [], nonStandard: [linked, missingDrawing, manual], electrical: [], declarations: [], pending: false, editable: true,
        documents: [
          { id: 'model-1', projectId: 'project-1', drawingNumber: 'N-001', name: '非标零件', fileName: 'N-001.SLDPRT', kind: 'Part', state: 'Released', revision: 'W1' },
          { id: 'model-2', projectId: 'project-1', drawingNumber: 'N-002', name: '缺工程图零件', fileName: 'N-002.SLDPRT', kind: 'Part', state: 'Working', revision: 'W1' },
          { id: 'drawing-1', projectId: 'project-1', drawingNumber: 'N-001', name: '非标工程图', fileName: 'N-001.SLDDRW', kind: 'Drawing', state: 'Released', revision: 'W2' },
        ],
        documentRelations: [{ modelDocumentId: 'model-1', drawingDocumentId: 'drawing-1' }], token: 'token-1',
        releasePackages: [{ id: 'release-ns-drawings', number: 'RP-NS-2', scope: 'NonStandardWithDrawing', state: '已发布', nonStandardBomSnapshot: [] } as unknown as ReleasePackageSummary],
      },
    })

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')

    expect(wrapper.get('.pdm-bom-drawing-audit-header').text()).toBe('图纸')
    // 有已发布图纸的行正常显示可下载；未关联或未发布的置灰显示，方便一眼看出“没有图”。
    expect(wrapper.findAll('.pdm-bom-drawing-link').map(item => item.text())).toEqual(['2D', '3D', '2D', '3D', '2D', '3D'])
    expect(wrapper.findAll('button.pdm-bom-drawing-link')).toHaveLength(2)
    const missingSlots = wrapper.findAll('.pdm-bom-drawing-link.is-missing')
    expect(missingSlots).toHaveLength(4)
    expect(missingSlots[0].attributes('title')).toBe('尚未关联2D工程图')
    expect(missingSlots[1].attributes('title')).toBe('N-002 尚未发布，暂不能下载')
    // 图纸链接保留，同时区分是否有关联的2D工程图。
    expect(wrapper.findAll('.pdm-bom-drawing-audit-cell').map(item => item.text())).toEqual(['有2D待审核2D3D', '无2D图纸2D3D', '无2D图纸2D3D'])

    materialApi.listDocumentVersions.mockResolvedValueOnce([{
      id: 'drawing-version-1', documentId: 'drawing-1', revision: { display: 'W2' }, status: 'Released', fileLength: 12, sha256: 'drawing', createdBy: 'developer', createdAt: '2026-09-16T00:00:00Z', changeNote: '',
      preview: { format: 'Pdf', storageRelativePath: 'previews/N-001.pdf', fileLength: 10, sha256: 'pdf', sourceSha256: 'drawing' },
    }])
    const delivery = { documentId: 'drawing-1', versionId: 'drawing-version-1', releasePackageId: 'release-1', releasePackageNumber: 'RP-1', drawingNumber: 'N-001', revision: 'A', isCurrent: true, pdfReady: true }
    materialApi.listProductionDrawings.mockResolvedValueOnce([delivery])
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:preview-test')
    await wrapper.get('button[aria-label="预览2D图纸 N-001"]').trigger('click')
    await flushPromises()
    expect(materialApi.listProductionDrawings).toHaveBeenCalledWith('token-1', true, 'project-1')
    expect(materialApi.readProductionDrawingPreview).toHaveBeenCalledWith(delivery, 'token-1')
    expect(materialApi.downloadDocumentPreviewFile).not.toHaveBeenCalled()
    expect(createUrl).toHaveBeenCalled()
    expect(wrapper.get('a[download="RP-1-N-001.pdf"]').attributes('href')).toBe('blob:preview-test')
    expect(wrapper.get('a[download="RP-1-N-001.pdf"]').text()).toBe('下载 PDF')
    createUrl.mockRestore()
    expect(wrapper.findAll('.pdm-bom-quantity-audit').map(item => item.text())).toEqual(['2', '1', '1'])
    const references = wrapper.findAll('.pdm-bom-quantity-reference')
    expect(references.map(item => item.text())).toEqual(['02/2', '01/1', '01/'])
    expect(references.map(item => item.find('[role="img"][aria-label="手工新增"]').exists())).toEqual([false, false, true])
  })

  describe('历史BOM图纸版本', () => {
    function historicalFixture() {
      const row: BomItem = { id: 'item', kind: 'NonStandard', sequence: 1, drawingNumber: 'N-001', name: '非标件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'model' }
      const versions: BomVersion[] = [1, 2, 3].map(number => ({ id: `bom-${number}`, projectId: 'project', kind: 'NonStandard', versionNumber: number, label: `N-B0${number}`, state: 'Released', items: [row], createdBy: 'engineer', createdAt: `2026-10-${number + 10}`, updatedBy: 'engineer', updatedAt: `2026-10-${number + 10}` }))
      const releases = [1, 2, 3].map(number => ({ id: `release-${number}`, number: `RP-${number}`, state: '已发布', scope: number === 1 ? 'NonStandardWithDrawing' : 'NonStandardSupplement', nonStandardBomVersionId: `bom-${number}`, nonStandardBomSnapshot: [row], publishedAt: `2026-10-${number + 10}`, versionBindings: number === 3 ? [] : ['model', 'drawing'].map(id => ({ documentId: id, versionId: `${id}-work-${number}`, revision: number === 1 ? 'W1' : 'A-W1', sha256: id, publish: true, requiresPromotion: true, targetRevision: number === 1 ? 'A' : 'B' })) })) as unknown as ReleasePackageSummary[]
      const history = (id: string): DocumentVersionSummary[] => [2, 1].map(number => ({ id: `${id}-formal-${number}`, documentId: id, revision: { display: number === 1 ? 'A' : 'B' }, status: 'Released', sourceVersionId: `${id}-work-${number}`, releasePackageId: `release-${number}`, fileLength: 10, sha256: id, createdBy: 'engineer', createdAt: `2026-10-${number + 10}`, changeNote: '发布', preview: { format: id === 'model' ? 'Step' : 'Pdf', storageRelativePath: id, fileLength: 10, sha256: id, sourceSha256: id } }))
      materialApi.listDocumentVersions.mockImplementation(async id => history(id))
      const drawings = history('drawing').map(version => ({ projectId: 'project', projectCode: 'P1', projectName: '测试项目', documentId: 'drawing', versionId: version.id,
        releasePackageId: version.releasePackageId, releasePackageNumber: version.releasePackageId === 'release-1' ? 'RP-1' : 'RP-2', drawingNumber: 'N-001', model: 'N-001', name: '工程图', revision: version.revision.display,
        isCurrent: version.id === 'drawing-formal-2', pdfReady: true, publishedAt: version.createdAt, priority: 'Normal', legacyUnverified: false,
        bomQuantities: [{ materialKey: 'N-001|001', sourceBomItemIds: ['item'], singleSetQuantity: 3, wholeSetMultiplier: 1, totalQuantity: 3, priorReleasedQuantity: 1, netIssueQuantity: 2 }] }))
      materialApi.listProductionDrawings.mockResolvedValue(drawings)
      const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [row], electrical: [], declarations: [], pending: false, editable: false, token: 'token', projectId: 'project', versions, releasePackages: releases, documents: [
        { id: 'model', projectId: 'project', drawingNumber: 'N-001', name: '非标件', fileName: 'N-001.SLDPRT', kind: 'Part', state: 'Working', revision: 'B-W1' },
        { id: 'drawing', projectId: 'project', drawingNumber: 'N-001', name: '工程图', fileName: 'N-001.SLDDRW', kind: 'Drawing', state: 'Working', revision: 'B-W1' },
      ], documentRelations: [{ modelDocumentId: 'model', drawingDocumentId: 'drawing' }] }, global: { plugins: [ElementPlus], stubs: {
        ElDialog: { props: ['modelValue', 'title'], template: '<section v-if="modelValue" role="dialog" :aria-label="title"><h2>{{ title }}</h2><slot /></section>' }, PdfDrawingViewer: true,
      } } })
      return { wrapper, history, releases, drawings }
    }

    it('同一A版的当前BOM显示累计3，预览最新发布2件；历史BOM仍取首批1件', async () => {
      const { wrapper, drawings } = historicalFixture()
      for (const item of drawings) { item.versionId = 'same-formal-A'; item.revision = 'A'; item.bomQuantities[0].netIssueQuantity = item.releasePackageId === 'release-1' ? 1 : 2 }
      const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:publication')
      try {
        await wrapper.setProps({ nonStandard: wrapper.props('nonStandard').map(item => ({ ...item, quantity: 3 })), documents: wrapper.props('documents')!.map(item => ({ ...item, state: 'Released' as const })) })
        await wrapper.findAll('button[role="tab"]')[2].trigger('click')
        await wrapper.get('button[aria-label="预览2D图纸 N-001"]').trigger('click'); await flushPromises()
        expect(materialApi.readProductionDrawingPreview).toHaveBeenLastCalledWith(expect.objectContaining({ versionId: 'same-formal-A', releasePackageId: 'release-2' }), 'token')
        expect(wrapper.text()).toContain('本次下发2 · 当前BOM数量3')
        await wrapper.get('select[aria-label="选择BOM版本"]').setValue('bom-1')
        await wrapper.get('button[aria-label="预览2D图纸 N-001"]').trigger('click'); await flushPromises()
        expect(materialApi.readProductionDrawingPreview).toHaveBeenLastCalledWith(expect.objectContaining({ versionId: 'same-formal-A', releasePackageId: 'release-1' }), 'token')
        expect(wrapper.text()).toContain('本次下发1 · 所选BOM数量1')
      } finally { createUrl.mockRestore(); wrapper.unmount() }
    })

    it.each([[1, 1, 'A'], [2, 2, 'B'], [3, 2, 'B']])('B0%s取用对应PDF与STEP，增补未变化项沿用此前绑定', async (bom, formal, revision) => {
      const { wrapper } = historicalFixture()
      const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:history')
      try {
        await wrapper.findAll('button[role="tab"]')[2].trigger('click')
        await wrapper.get('select[aria-label="选择BOM版本"]').setValue(`bom-${bom}`)
        await wrapper.get('button[aria-label="预览2D图纸 N-001"]').trigger('click')
        await flushPromises()
        expect(materialApi.readProductionDrawingPreview).toHaveBeenLastCalledWith(expect.objectContaining({ documentId: 'drawing', versionId: `drawing-formal-${formal}`, releasePackageId: `release-${formal}` }), 'token')
        expect(wrapper.text()).toContain(`2D图纸预览 · N-001 · ${revision}`)
        expect(wrapper.get(`a[download="RP-${formal}-N-001.pdf"]`).attributes('href')).toBe('blob:history')
        await wrapper.get('button[aria-label="下载3D图纸 N-001"]').trigger('click')
        await flushPromises()
        expect(materialApi.downloadDocumentPreviewFile).toHaveBeenLastCalledWith('model', `model-formal-${formal}`, `N-001-${revision}.step`, 'token')
      } finally { createUrl.mockRestore(); wrapper.unmount() }
    })

    it('旧版预览缺失时明确提示该版，不取新版或更旧版替代', async () => {
      const { wrapper, drawings } = historicalFixture()
      const warning = vi.spyOn(ElMessage, 'warning')
      drawings.find(item => item.versionId === 'drawing-formal-1')!.pdfReady = false
      materialApi.readProductionDrawingPreview.mockClear()
      try {
        await wrapper.findAll('button[role="tab"]')[2].trigger('click')
        await wrapper.get('select[aria-label="选择BOM版本"]').setValue('bom-1')
        await wrapper.get('button[aria-label="预览2D图纸 N-001"]').trigger('click')
        await flushPromises()
        expect(materialApi.readProductionDrawingPreview).not.toHaveBeenCalled()
        expect(warning).toHaveBeenCalledWith(expect.stringContaining('对应发布包的PDF尚未就绪'))
      } finally { warning.mockRestore(); wrapper.unmount() }
    })

    it('冻结版本被其他包复用时按版本ID取用，缺少对应版本时不回退新版', async () => {
      const { wrapper, history, releases } = historicalFixture()
      const versions = history('model')
      releases[1].versionBindings = [{ documentId: 'model', versionId: 'model-formal-1', revision: 'A', sha256: 'model', publish: true, requiresPromotion: false }]
      await wrapper.setProps({ releasePackages: releases })
      try {
        await wrapper.findAll('button[role="tab"]')[2].trigger('click')
        await wrapper.get('select[aria-label="选择BOM版本"]').setValue('bom-2')
        await wrapper.get('button[aria-label="下载3D图纸 N-001"]').trigger('click')
        await flushPromises()
        expect(materialApi.downloadDocumentPreviewFile).toHaveBeenLastCalledWith('model', 'model-formal-1', 'N-001-A.step', 'token')
        materialApi.downloadDocumentPreviewFile.mockClear()
        materialApi.listDocumentVersions.mockResolvedValue(versions.filter(version => version.id !== 'model-formal-1'))
        await wrapper.get('button[aria-label="下载3D图纸 N-001"]').trigger('click')
        await flushPromises()
        expect(materialApi.downloadDocumentPreviewFile).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })
  })

  it('allows an empty reason when deleting selected categorized rows', async () => {
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValue({ value: '', action: 'confirm' } as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [],
        nonStandard: [
          { id: 'bom-1', sequence: 1, drawingNumber: '1', name: '1111', quantity: 1, unit: '件', material: '11', specification: '1', revision: 'W1', complete: true, source: 'Manual' },
          { id: 'bom-2', sequence: 2, drawingNumber: '2', name: '1', quantity: 1, unit: '件', material: '1', specification: '1', revision: 'W1', complete: true, source: 'Manual' },
        ],
        electrical: [],
        declarations: [],
        pending: false,
        editable: true,
      },
    })

    await wrapper.get('button[role="tab"]:nth-child(3)').trigger('click')
    await wrapper.get('input[aria-label="选择当前分类全部物料"]').setValue(true)
    await wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量删除')!.trigger('click')
    await flushPromises()

    expect(prompt).toHaveBeenCalledOnce()
    expect(prompt).toHaveBeenCalledWith(
      expect.stringContaining('删除后统一移入回收站'),
      '移入BOM回收站',
      expect.objectContaining({ customClass: 'pdm-bom-recycle-prompt', inputPlaceholder: '请输入删除原因（选填）' }),
    )
    expect(wrapper.emitted('batchDelete')).toEqual([[['bom-1', 'bom-2'], '']])
  })

  it('keeps drawing items in source data while classification is edited in the batch editor', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [],
        nonStandard: [],
        sourceData: [{ id: 'bom-pending', kind: 'Unclassified', sequence: 1, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1', pendingClassification: true }],
        unclassified: [{ id: 'bom-pending', kind: 'Unclassified', sequence: 1, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1', pendingClassification: true }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.get('.pdm-source-data-tab').text()).toBe('源数据1')
    expect(wrapper.text()).toContain('待处理 1')
    expect(wrapper.find('.pdm-bom-reconcile-hint').exists()).toBe(false)
    expect(wrapper.find('.pdm-source-data-hint').exists()).toBe(false)
    expect(wrapper.text()).toContain('待分类')
    expect(wrapper.findAll('button[role="tab"]')[2].text()).toBe('非标件 0')
    expect(wrapper.findAll('thead th').map(header => header.text())).not.toContain('操作')
    expect(wrapper.find('tbody .pdm-table-action').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-classification-indicator').classes()).toContain('is-unclassified')
    expect(wrapper.get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('未归类')
    expect(wrapper.findAll('tbody td')[1].find('.pdm-bom-classification-indicator').exists()).toBe(true)
    expect(wrapper.findAll('tbody td')[2].find('.pdm-bom-classification-indicator').exists()).toBe(false)
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await chooseClassification(wrapper, 'Standard')

    expect(wrapper.emitted('batchUpdate')).toEqual([[{
      itemIds: ['bom-pending'], fields: ['kind'], targetKind: 'Standard',
    }]])
    expect(wrapper.get('.pdm-source-data-tab').text()).toBe('源数据1')
  })

  it('recognizes and filters component drawings without adding them to purchase BOMs', async () => {
    const component = { id: 'component-1', kind: 'ComponentDrawing' as const, sequence: 1, drawingNumber: 'C-001', name: '按钮组件', quantity: 2, unit: '件', revision: 'W1', complete: false, sourceDocumentId: 'document-1' }
    const pending = { id: 'pending-1', kind: 'Unclassified' as const, sequence: 2, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, pendingClassification: true, sourceDocumentId: 'document-2' }
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], sourceData: [component, pending], unclassified: [pending], electrical: [], declarations: [], pending: false, editable: true },
    })
    expect(wrapper.text()).toContain('待处理 1')
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('ComponentDrawing')
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.get('tbody').text()).toContain('按钮组件')
    expect(wrapper.get('tbody').text()).toContain('部件图')
    expect(wrapper.get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('已归类')
    expect(wrapper.get('tbody').text()).not.toContain('缺少')
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('Unclassified')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await chooseClassification(wrapper, 'ComponentDrawing')
    expect(wrapper.emitted('batchUpdate')).toEqual([[{ itemIds: ['pending-1'], fields: ['kind'], targetKind: 'ComponentDrawing' }]])
    expect(wrapper.findAll('button[role="tab"]').some(button => button.text() === '非标件 0')).toBe(true)
  })

  it('filters source data to pending items only', async () => {
    const classified = { id: 'bom-classified', kind: 'Standard' as const, sequence: 1, drawingNumber: 'S-001', name: '已归类零件', specification: 'S-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto' as const, sourceDocumentId: 'document-1' }
    const pending = { id: 'bom-pending', kind: 'Unclassified' as const, sequence: 2, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto' as const, sourceDocumentId: 'document-2', pendingClassification: true }
    const wrapper = mount(BomManager, {
      props: {
        standard: [classified], nonStandard: [], sourceData: [classified, pending], unclassified: [pending], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.findAll('tbody tr')).toHaveLength(2)
    const pendingOnly = wrapper.get('input[aria-label="仅显示待处理"]')
    await pendingOnly.setValue(true)

    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.text()).toContain('待分类零件')
    expect(wrapper.text()).not.toContain('已归类零件')
    await wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '清空筛选')!.trigger('click')
    expect((pendingOnly.element as HTMLInputElement).checked).toBe(false)
    expect(wrapper.findAll('tbody tr')).toHaveLength(2)
  })

  it('routes quantity changes to quantity repair without reporting excluded reconciliation fields', async () => {
    const source: BomItem = {
      id: 'bom-updated', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '更新后的零件', quantity: 2, unit: '件', revision: 'W2', complete: true,
      source: 'Auto', sourceDocumentId: 'document-1', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与图档源数据不一致：数量、版本。',
    }
    const maintained: BomItem = {
      ...source, name: '原零件', quantity: 1, revision: 'W1', reconciliationStatus: 'SourceMatched', reconciliationNote: 'BOM维护值已与图档源数据一致。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source], standard: [maintained], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    const reconcileButton = wrapper.get('button[aria-label="对比源数据"]')
    expect(wrapper.get('.pdm-bom-reconcile-hint').text()).toBe('机械BOM待对账 1 类（1 个实例）')
    expect(reconcileButton.text()).toBe('源数据')
    expect(reconcileButton.classes()).toContain('is-reconcile-needed')
    await reconcileButton.trigger('click')
    expect(wrapper.emitted('generate')).toEqual([[false]])

    await wrapper.setProps({
      sourceData: [{ ...source, reconciliationStatus: 'SourceMatched', reconciliationNote: 'BOM维护值已与图档源数据一致。' }],
      standard: [{ ...source, reconciliationStatus: 'SourceMatched', reconciliationNote: 'BOM维护值已与图档源数据一致。' }],
    })
    expect(wrapper.find('.pdm-bom-reconcile-hint').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="对比源数据"]').classes()).not.toContain('is-reconcile-needed')
  })

  it('keeps no-publish items visible and exposes only the matching publish action', async () => {
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValue({ value: '其他项目已发布', action: 'confirm' } as never)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const item: BomItem = { id: 'bom-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '公共件', quantity: 2, unit: '001', specification: 'M1', revision: 'W1', complete: true, releaseReviewTokens: { 'bom-1': 'work-1' } }
    const wrapper = mount(BomManager, {
      props: { standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        versions: [{ id: 'confirmed-baseline', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-V01', state: 'Released', items: [item], createdBy: 'admin', createdAt: '2026-10-11', updatedBy: 'admin', updatedAt: '2026-10-11' }] },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    const noPublish = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '暂不发布')!
    expect(noPublish.attributes('disabled')).toBeUndefined()
    expect(wrapper.findAll('.pdm-bom-no-publish-action')).toHaveLength(1)
    expect(wrapper.findAll('.pdm-bom-selection-actions button').some(button => button.text() === '恢复发布')).toBe(false)

    await noPublish.trigger('click')
    await flushPromises()
    expect(prompt).toHaveBeenCalledOnce()
    expect(wrapper.emitted('releaseConfirmation')).toEqual([[{ 'bom-1': 'work-1' }, true, '其他项目已发布']])

    await wrapper.setProps({ standard: [{ ...item, releaseConfirmation: { token: 'work-1', actor: 'admin', confirmedAt: '2026-10-11', reason: '其他项目已发布' } }] })
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    expect(wrapper.text()).toContain('本次无需发布')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('全部 1')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已发布 0')
    expect(wrapper.get('.pdm-bom-table tbody tr').classes()).not.toContain('is-release-unchanged')
    expect(wrapper.findAll('.pdm-bom-reconciliation[title]').some(status => status.attributes('title')?.includes('其他项目已发布'))).toBe(true)
    const restore = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '恢复发布')!
    expect(restore.attributes('disabled')).toBeUndefined()
    await restore.trigger('click')
    await flushPromises()
    expect(confirm).toHaveBeenCalledOnce()
    expect(wrapper.emitted('releaseConfirmation')?.at(-1)).toEqual([{ 'bom-1': 'work-1' }, false, ''])
    await wrapper.setProps({ standard: [...wrapper.props('standard'), { ...item, id: 'bom-2', drawingNumber: 'STD-002' }] })
    for (const input of wrapper.findAll('input[aria-label="选择物料"]')) await input.setValue(true)
    expect(wrapper.get('.pdm-bom-no-publish-action').attributes('disabled')).toBeDefined()
    expect(wrapper.get('.pdm-bom-no-publish-action').attributes('title')).toContain('状态不同')
  })

  it('keeps unsaved edits when a read-only BOM refresh returns newer data', async () => {
    const original = { id: 'bom-1', kind: 'Standard' as const, sequence: 1, drawingNumber: 'S-001', name: '原名称', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: { sourceData: [], standard: [original], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').setValue('未保存名称')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').trigger('keydown', { key: 'Enter' })

    expect(wrapper.find('button[aria-label="对比源数据"]').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')

    await wrapper.setProps({ standard: [{ ...original, name: '重新对账名称' }] })
    await flushPromises()
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
    expect(wrapper.get('button[aria-label="编辑物料名称"]').text()).toBe('未保存名称')
  })

  it('asks before discarding unsaved edits when switching BOM categories', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm')
      .mockRejectedValueOnce('cancel')
      .mockResolvedValueOnce('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-1', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '标准件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' }],
        nonStandard: [{ id: 'custom-1', kind: 'NonStandard', sequence: 1, drawingNumber: 'N-001', name: '非标件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    const tabs = wrapper.findAll('button[role="tab"]')
    await tabs[1].trigger('click')
    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').setValue('未保存名称')
    await wrapper.get('input[aria-label="内联编辑物料名称"]').trigger('keydown', { key: 'Enter' })

    await tabs[2].trigger('click')
    await flushPromises()
    expect(tabs[1].attributes('aria-selected')).toBe('true')
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')

    await tabs[2].trigger('click')
    await flushPromises()
    expect(confirm).toHaveBeenLastCalledWith(
      expect.stringContaining('切换分类将放弃这些修改'),
      '放弃未保存修改？',
      expect.objectContaining({ confirmButtonText: '放弃修改并切换', cancelButtonText: '取消' }),
    )
    expect(tabs[2].attributes('aria-selected')).toBe('true')
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
  })

  it('does not request reconciliation for a legacy standard-item name-only mismatch', () => {
    const maintained: BomItem = {
      id: 'bom-manual', kind: 'Standard', sequence: 1, drawingNumber: 'S-002', name: '人工维护名称', quantity: 1, unit: '件', revision: 'W2', complete: true,
      source: 'Auto', sourceDocumentId: 'document-2', manuallyOverridden: true, reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料名称。',
    }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [{ ...maintained, name: '图档名称', reconciliationNote: 'BOM维护值与图档源数据不一致：物料名称。' }],
        standard: [maintained], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.find('.pdm-bom-reconcile-hint').exists()).toBe(false)
  })

  it('shows raw drawing values and reconciliation columns in the read-only source view', async () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [{ id: 'bom-raw', kind: 'Standard', sequence: 1, drawingNumber: 'RAW-001', name: '图档原始名称', specification: 'RAW-M1', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与图档源数据不一致：物料编码、物料名称、型号。' }],
        standard: [{ id: 'bom-raw', kind: 'Standard', sequence: 1, drawingNumber: 'BOM-001', name: '维护后名称', specification: 'BOM-M1', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1', manuallyOverridden: true, reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据不一致：物料编码、物料名称、型号。' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.text()).toContain('RAW-001')
    expect(wrapper.text()).toContain('图档原始名称')
    expect(wrapper.text()).not.toContain('BOM-001')
    expect(wrapper.findAll('thead th').map(header => header.text())).toEqual(expect.arrayContaining(['信息', '资料状态']))
    expect(wrapper.get('.pdm-bom-source').text()).toBe('物料编码、型号不一致')
    expect(wrapper.get('.pdm-bom-data-status').text()).toBe('已完善')
    expect(wrapper.get('.pdm-bom-classification-indicator').classes()).toContain('is-classified')
    expect(wrapper.get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('已归类')

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.text()).toContain('BOM-001')
    expect(wrapper.text()).toContain('维护后名称')
    expect(wrapper.find('.pdm-bom-classification-indicator').exists()).toBe(false)
    expect(wrapper.find('tbody .pdm-bom-row-actions').exists()).toBe(true)
    expect(wrapper.get('.pdm-bom-source').text()).toBe('物料编码、型号不一致')
    expect(wrapper.get('.pdm-bom-reconciliation').attributes('title')).toContain('物料编码、型号')
    expect(wrapper.get('.pdm-bom-reconciliation').attributes('title')).not.toContain('物料名称')
    expect(wrapper.find('tbody tr').classes()).not.toContain('is-bom-classification-mismatch')
  })

  it('shows the persisted reconciliation status and concrete explanation', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{
          id: 'bom-status', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '标准件', specification: 'S-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: true,
          source: 'Auto', sourceDocumentId: 'document-1', reconciliationStatus: 'ClassificationChanged', reconciliationNote: '图档源数据分类由非标件变更为标准件，已自动迁移。',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(wrapper.get('[data-bom-field="kind"]').attributes('data-field-issue')).toBeUndefined()
    expect(wrapper.find('.pdm-bom-reconciliation').exists()).toBe(false)
  })

  it('confirms manual unmatched rows directly from the reconciliation cell', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValue({ value: '确认删除无来源人工项' } as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{
          id: 'manual-unmatched', kind: 'Standard', sequence: 1, drawingNumber: 'S-MANUAL', name: '人工待确认项', quantity: 1, unit: '件', revision: 'W1', complete: true,
          source: 'Manual', manualUnmatched: true, reconciliationStatus: 'ManualUnmatched', reconciliationNote: 'BOM中存在，但最新图档源数据中无对应项，等待确认删除或人工保留。',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const actions = wrapper.get('.pdm-bom-reconciliation-actions')
    expect(actions.findAll('button').map(button => button.text())).toEqual(['保留', '删除'])
    expect(actions.attributes('title')).toBeUndefined()

    await actions.get('button[aria-label="确认保留人工BOM项 S-MANUAL"]').trigger('click')
    expect(confirm).not.toHaveBeenCalled()
    expect(wrapper.find('.pdm-bom-issue-button').exists()).toBe(false)
    expect(wrapper.emitted('resolve')).toEqual([['manual-unmatched', 'retain']])

    await actions.get('button[aria-label="确认删除人工BOM项 S-MANUAL"]').trigger('click')
    expect(prompt).toHaveBeenCalledOnce()
    expect(wrapper.emitted('batchDelete')).toEqual([[['manual-unmatched'], '确认删除无来源人工项']])
  })

  it.each([
    ['Standard', '标准件', 'mechanical'],
    ['NonStandard', '非标件', 'mechanical'],
    ['Electrical', '电气件', 'electrical'],
  ] as const)('requires the matching delete grant through confirmation for %s manual rows', async (kind, label, scope) => {
    const permissions = ['project.tab.bom.view', 'project.content.write', `bom.${scope}.row.view`, `bom.${scope}.row.update`,
      `bom.${scope === 'mechanical' ? 'electrical' : 'mechanical'}.row.delete`]
    const project = { id: 'project', permissionSchemaVersion: 2, effectiveProjectPermissions: permissions } as ProjectSummary
    const manual: BomItem = { id: 'manual', kind, sequence: 1, drawingNumber: 'M-1', name: '人工维护项', quantity: 1,
      unit: '件', revision: 'W1', complete: false, source: 'Manual', manualUnmatched: true }
    const rows: BomItem[] = [manual, { ...manual, sequence: 2, id: 'dup', drawingNumber: 'M-2', reconciliationStatus: 'DuplicateSourcePending' }]
    const wrapper = mount(BomManager, { props: {
      project, projectId: project.id, standard: kind === 'Standard' ? rows : [],
      nonStandard: kind === 'NonStandard' ? rows : [], electrical: kind === 'Electrical' ? rows : [],
      declarations: [], pending: false, editable: true,
    } })
    let finish!: () => void
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(() => new Promise(resolve => {
      finish = () => resolve('confirm' as never)
    }))
    try {
      await wrapper.findAll('button[role="tab"]').find(tab => tab.text().startsWith(label))!.trigger('click')
      const buttons = () => wrapper.findAll('.pdm-bom-reconciliation-actions button').map(item => item.text())
      expect(buttons()).toEqual(['保留', '保留人工维护'])
      await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: [...permissions, `bom.${scope}.row.delete`] } })
      expect(buttons()).toEqual(['保留', '删除', '合并到源数据', '保留人工维护'])
      await wrapper.get('button[aria-label="合并人工BOM项到源数据 M-2"]').trigger('click')
      expect(confirm).toHaveBeenCalledOnce()
      await wrapper.setProps({ project })
      finish()
      await flushPromises()
      expect(wrapper.emitted('resolve')).toBeUndefined()
      expect(buttons()).toEqual(['保留', '保留人工维护'])
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('offers merge or retain for a manual row matching a source material code', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{
          id: 'duplicate-manual', kind: 'Standard', sequence: 1, drawingNumber: 'S-DUPLICATE', name: '人工维护项', quantity: 1, unit: '件', revision: 'W1', complete: false,
          source: 'Manual', manualUnmatched: true, reconciliationStatus: 'DuplicateSourcePending',
          reconciliationNote: '与图档源数据同编码，待处理。',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const actions = wrapper.get('.pdm-bom-reconciliation-actions')
    expect(actions.findAll('button').map(button => button.text())).toEqual(['合并到源数据', '保留人工维护'])
    expect(wrapper.find('.pdm-bom-issue-button').exists()).toBe(false)

    await actions.get('button[aria-label="合并人工BOM项到源数据 S-DUPLICATE"]').trigger('click')
    expect(confirm).toHaveBeenCalledOnce()
    expect(wrapper.emitted('resolve')).toEqual([['duplicate-manual', 'merge-source']])
  })

  it('batch confirms retainable rows while rejecting a mixed ordinary selection', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'manual-1', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '人工待确认一', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual', manualUnmatched: true },
          { id: 'manual-2', kind: 'Standard', sequence: 2, drawingNumber: 'S-002', name: '人工待确认二', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual', manualUnmatched: true },
          { id: 'ordinary', kind: 'Standard', sequence: 3, drawingNumber: 'S-003', name: '普通物料', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const checkboxes = wrapper.findAll('input[aria-label="选择物料"]')
    await checkboxes[0].setValue(true)
    await checkboxes[2].setValue(true)
    let retainButton = wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量确认保留')!
    expect((retainButton.element as HTMLButtonElement).disabled).toBe(true)
    expect(retainButton.attributes('title')).toBe('仅支持同时保留人工待确认或待确认删除的物料')

    await checkboxes[2].setValue(false)
    await checkboxes[1].setValue(true)
    retainButton = wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量确认保留')!
    expect((retainButton.element as HTMLButtonElement).disabled).toBe(false)
    await retainButton.trigger('click')
    await flushPromises()

    expect(confirm).not.toHaveBeenCalled()
    expect(wrapper.emitted('batchRetain')).toEqual([[['manual-1', 'manual-2']]])
    expect(wrapper.find('.pdm-bom-selection-summary').exists()).toBe(false)
  })

  it('treats a restored classification-only difference as reconciled', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{
          id: 'bom-classified', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '已归类零件', specification: 'S-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: true,
          source: 'Auto', sourceDocumentId: 'document-1', manuallyOverridden: true, reconciliationStatus: 'ManualOverrideMismatch',
          reconciliationNote: '已由admin恢复图档属性；BOM分类与排序保持不变，仍与图档源数据不一致：物料分类。',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(wrapper.get('[data-bom-field="kind"]').attributes('data-field-issue')).toBeUndefined()
    expect(wrapper.find('.pdm-bom-reconciliation').exists()).toBe(false)
  })

  it('restores selected maintained properties from source while keeping classification and order server-side', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [],
        standard: [
          { id: 'bom-source', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '维护名称', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' },
          { id: 'bom-manual', kind: 'Standard', sequence: 2, drawingNumber: 'S-002', name: '人工名称', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    const editor = wrapper.get('input[aria-label="内联编辑物料名称"]')
    await editor.setValue('待恢复名称')
    await editor.trigger('keydown', { key: 'Enter' })
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
    await wrapper.findAll('input[aria-label="选择物料"]')[0].setValue(true)
    const restore = wrapper.get('.pdm-bom-selection-toolbar [aria-label="恢复至源"]')
    expect(restore.text()).toBe('恢复至源')
    expect(restore.attributes('disabled')).toBeUndefined()
    await restore.trigger('click')
    await flushPromises()

    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('分类与当前排序不会改变'), '恢复源数据', expect.any(Object))
    expect(wrapper.emitted('restoreSource')).toEqual([[['bom-source']]])
    await wrapper.setProps({
      standard: [
        { id: 'bom-source', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '图档源名称', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' },
        { id: 'bom-manual', kind: 'Standard', sequence: 2, drawingNumber: 'S-002', name: '人工名称', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
      ],
    })
    await flushPromises()
    expect(wrapper.findAll('button[aria-label="编辑物料名称"]')[0].text()).toBe('图档源名称')
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('重置')
    expect(wrapper.text()).toContain('清空筛选')
  })

  it('shows source differences only in the reconciliation status', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          {
            id: 'bom-mismatch', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '待写回分类', specification: 'M1', brand: '测试品牌', quantity: 1, unit: '件', revision: 'W1', complete: true,
            source: 'Auto', sourceDocumentId: 'document-1', manuallyOverridden: true, reconciliationStatus: 'ManuallyClassified', reconciliationNote: '已由admin人工归入标准件BOM。', propertyWritebackStatus: 'Pending',
          },
          {
            id: 'bom-synced', kind: 'Standard', sequence: 2, drawingNumber: 'S-002', name: '已同步分类', specification: 'M2', brand: '测试品牌', quantity: 1, unit: '件', revision: 'W1', complete: true,
            source: 'Auto', sourceDocumentId: 'document-2', manuallyOverridden: true, reconciliationStatus: 'ManuallyClassified', reconciliationNote: '已由admin人工归入标准件BOM。', propertyWritebackStatus: 'Succeeded',
          },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const rows = wrapper.findAll('tbody tr')
    expect(rows[0].classes()).not.toContain('is-bom-classification-mismatch')
    expect(rows[0].get('.pdm-bom-source').classes()).not.toContain('is-classification-mismatch')
    expect(rows[0].get('.pdm-bom-source').classes()).toContain('is-warning')
    expect(rows[0].get('.pdm-bom-source').text()).toBe('分类不一致')
    expect(rows[0].classes()).toContain('is-reconciliation-issue')
    expect(rows[0].findAll('td').filter(cell => cell.classes().some(name => name.endsWith('-cell'))).map(cell => cell.classes())).toEqual([
      ['pdm-bom-wear-part-cell'],
      ['pdm-bom-impact-cell'],
      ['pdm-bom-model-cell'],
      ['pdm-bom-standard-files-cell'],
      ['pdm-bom-reconciliation-cell'],
    ])
    expect(rows[1].classes()).not.toContain('is-bom-classification-mismatch')
    expect(rows[1].get('.pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(rows[1].find('.pdm-bom-source').exists()).toBe(false)
  })

  it('keeps source rows read-only and exposes maintained and virtual classifications', async () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [
          { id: 'missing-1', sequence: 1, drawingNumber: 'S-001', name: '已删除一', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1', pendingRemoval: true },
          { id: 'missing-2', sequence: 2, drawingNumber: 'S-002', name: '已删除二', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-2', pendingRemoval: true },
        ],
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.get('input[aria-label="选择全部源数据物料"]').setValue(true)
    expect(wrapper.get('.pdm-bom-selection-summary').text()).toBe('已选择 2 项')
    const sourceActions = wrapper.findAll('.pdm-bom-selection-actions button').map(button => button.text())
    expect(sourceActions).toEqual(['归类', '回收站 0'])
    expect(wrapper.emitted('batchDelete')).toBeUndefined()
  })

  it('preserves virtual source classifications in summary, structure and filters without saving', async () => {
    const virtual: BomItem = { id: 'virtual-1', kind: 'Virtual', sequence: 1, drawingNumber: 'BALL', name: '钢球', quantity: 1, unit: '个', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'ball', sourceInstancePath: 'root/1' }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [virtual, { ...virtual, id: 'virtual-2', sequence: 2, quantity: 2, sourceInstancePath: 'root/2' }],
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.get('.pdm-bom-kind').text()).toBe('虚拟件')
    expect(wrapper.get('.pdm-bom-kind').attributes('data-kind')).toBe('Virtual')
    expect(wrapper.find('.is-bom-unresolved').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('已归类')
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('3')
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('Virtual')
    expect(wrapper.findAll('.pdm-bom-kind')).toHaveLength(1)
    await wrapper.get('input[aria-label="仅显示待处理"]').setValue(true)
    expect(wrapper.findAll('.pdm-bom-kind')).toHaveLength(0)
    await wrapper.get('input[aria-label="仅显示待处理"]').setValue(false)
    expect(wrapper.findAll('.pdm-bom-kind').map(cell => cell.text())).toEqual(['虚拟件'])
    expect(wrapper.findAll('.pdm-bom-kind').map(cell => cell.attributes('data-kind'))).toEqual(['Virtual'])
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('Unclassified')
    expect(wrapper.findAll('.pdm-bom-kind')).toHaveLength(0)
    expect(wrapper.emitted('save')).toBeUndefined()
  })

  it.each([
    ['Standard', 'standard', '标准件', 1],
    ['NonStandard', 'nonStandard', '非标件', 2],
    ['Electrical', 'electrical', '电气件', 3],
  ] as const)('marks %s text consistently for category colors in source and editable BOMs', async (kind, category, label, tabIndex) => {
    const item: BomItem = { id: 'item', kind, sequence: 1, drawingNumber: 'PART', name: '零件', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(BomManager, {
      props: { sourceData: [item], standard: [], nonStandard: [], electrical: [], [category]: [item], declarations: [], pending: false, editable: true },
    })
    expect(wrapper.get('.pdm-bom-kind').text()).toBe(label)
    expect(wrapper.get('.pdm-bom-kind').attributes('data-kind')).toBe(kind)
    await wrapper.findAll('button[role="tab"]')[tabIndex].trigger('click')
    expect(wrapper.get('.pdm-bom-kind').text()).toBe(label)
    expect(wrapper.get('.pdm-bom-kind').attributes('data-kind')).toBe(kind)
    if (kind === 'Electrical') {
      expect(wrapper.find('button.pdm-bom-kind').exists()).toBe(false)
    } else {
      await wrapper.get('button.pdm-bom-kind').trigger('click')
      expect(wrapper.findAll('select[aria-label="内联编辑物料分类"] option').map(option => option.text()))
        .toEqual(['标准件', '非标件', '虚拟件', '部件图'])
    }
    expect(wrapper.emitted('save')).toBeUndefined()
  })

  it('源数据机械权限允许只读检查，撤权后隐藏检查，分类维护还需更新权限', async () => {
    const projectWith = (...permissions: string[]) => ({
      id: 'project', permissionSchemaVersion: 2, effectiveProjectPermissions: [
        'project.tab.bom.view', 'project.content.view', 'project.content.write', 'bom.mechanical.edit', ...permissions,
      ],
    }) as ProjectSummary
    const wrapper = mount(BomManager, {
      props: { project: projectWith('bom.mechanical.row.view'), projectId: 'project', token: 'token',
        sourceData: [], standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, requestedBomKind: 'Source' },
    })
    try {
      const maintenance = () => wrapper.findAll('button').filter(button => /^归/.test(button.text())).map(button => button.text())
      expect(wrapper.find('.pdm-bom-classification-trigger').exists()).toBe(true)
      expect(maintenance()).toEqual([])
      await wrapper.setProps({ project: { ...projectWith('bom.mechanical.row.view'), canReadContent: false } })
      expect(wrapper.find('.pdm-bom-classification-trigger').exists()).toBe(false)
      await wrapper.setProps({ project: projectWith('bom.mechanical.row.view', 'bom.mechanical.row.update') })
      expect(maintenance()).toEqual(['归类'])
      expect(wrapper.get('.pdm-bom-classify').attributes('disabled')).toBeDefined()
      await wrapper.setProps({ project: projectWith('bom.electrical.row.view') })
      expect(wrapper.find('.pdm-bom-classification-trigger').exists()).toBe(false)
      expect(maintenance()).toEqual([])
    } finally { wrapper.unmount() }
  })

  it('keeps a consistently classified source group classified before it is synchronized to a maintained BOM', () => {
    const source: BomItem = { id: 'standard-1', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '标准组件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [source, { ...source, id: 'standard-2', sequence: 2, quantity: 2, sourceInstancePath: 'root/2' }],
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.get('.pdm-bom-kind').text()).toBe('标准件')
    expect(wrapper.get('.pdm-bom-kind').attributes('data-kind')).toBe('Standard')
    expect(wrapper.get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('已归类')
    expect(wrapper.find('.is-bom-unresolved').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-quantity-audit').text()).toBe('3')
  })

  it('does not hide pending or mixed classifications when virtual source rows are summarized', () => {
    const item: BomItem = { id: 'virtual', kind: 'Virtual', sequence: 1, drawingNumber: 'PART', name: '零件', quantity: 1, unit: '个', revision: 'W1', complete: false }
    const standard: BomItem = { ...item, id: 'standard', kind: 'Standard', sequence: 2 }
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [item, standard, { ...item, id: 'pending', drawingNumber: 'PENDING', sequence: 3, pendingClassification: true }],
        standard: [standard], nonStandard: [], electrical: [], declarations: [], pending: false,
      },
    })
    expect(wrapper.findAll('.pdm-bom-kind').map(cell => cell.text())).toEqual(['待分类', '待分类'])
    expect(wrapper.findAll('.is-bom-unresolved')).toHaveLength(2)
  })

  it('uses maintained BOM classification for source-row status', () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [
          { id: 'classified', kind: 'Unclassified', sequence: 1, drawingNumber: 'S-001', name: '已归类零件', specification: 'S-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1', pendingClassification: true },
          { id: 'pending', kind: 'Unclassified', sequence: 2, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-2', pendingClassification: true },
        ],
        standard: [{ id: 'classified', kind: 'Standard', sequence: 1, drawingNumber: 'S-001', name: '已归类零件', specification: 'S-MODEL', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [],
        unclassified: [{ id: 'pending', kind: 'Unclassified', sequence: 1, drawingNumber: 'P-001', name: '待分类零件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-2', pendingClassification: true }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    const rows = wrapper.findAll('tbody tr')
    expect(rows[0].get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('已归类')
    expect(rows[0].get('.pdm-bom-kind').text()).toBe('标准件')
    expect(rows[0].classes()).not.toContain('is-bom-unresolved')
    expect(rows[1].get('.pdm-bom-classification-indicator').attributes('aria-label')).toBe('未归类')
    expect(rows[1].get('.pdm-bom-kind').text()).toBe('待分类')
    expect(rows[1].classes()).toContain('is-bom-unresolved')
  })

  it('keeps excluded drawing rows in source data but hides them from categorized BOM counts', async () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [
          { id: 'source-standard', sequence: 1, drawingNumber: 'S-001', name: '图纸标准件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-s' },
          { id: 'source-custom', sequence: 2, drawingNumber: 'N-001', name: '图纸非标件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-n' },
        ],
        standard: [
          { id: 'source-standard', sequence: 1, drawingNumber: 'S-001', name: '图纸标准件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-s', manuallyExcluded: true },
          { id: 'manual-standard', sequence: 2, drawingNumber: 'S-002', name: '人工标准件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' },
        ],
        nonStandard: [{ id: 'source-custom', sequence: 1, drawingNumber: 'N-001', name: '图纸非标件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-n' }],
        electrical: [{ id: 'electrical', sequence: 1, drawingNumber: 'E-001', name: '电气件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' }],
        declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.get('.pdm-source-data-tab').text()).toBe('源数据2')
    expect(wrapper.findAll('.pdm-bom-name-value').map(value => value.text())).toEqual(['图纸标准件', '图纸非标件'])
    expect(wrapper.text()).not.toContain('已人工排除')
    expect(wrapper.find('tbody .pdm-table-action').exists()).toBe(false)

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('button[role="tab"]')[1].text()).toBe('标准件 1')
    expect(wrapper.findAll('.pdm-bom-name-value').map(value => value.text())).toEqual(['人工标准件'])
    expect(wrapper.findAll('thead th').map(header => header.text())).not.toContain('操作')
    expect(wrapper.findAll('.pdm-bom-selection-toolbar button').map(button => button.text())).not.toContain('编辑')
  })

  it('lists deleted source and manual rows in the recycle bin and restores both by their original source', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'deleted-source', kind: 'Standard', sequence: 1, drawingNumber: 'S-DEL', name: '有源删除项', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-s', manuallyExcluded: true, deletedBy: 'admin', deletedAt: '2026-08-20T10:00:00Z', deleteReason: '误删' }],
        nonStandard: [],
        electrical: [{ id: 'deleted-manual', kind: 'Electrical', sequence: 1, drawingNumber: 'E-DEL', name: '人工删除项', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual', manuallyExcluded: true, deleteReason: '停用前确认' }],
        declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '回收站 2')!.trigger('click')
    expect(wrapper.get('#pdm-bom-recycle-title').text()).toBe('BOM回收站')
    expect(wrapper.findAll('.pdm-bom-recycle-table tbody tr')).toHaveLength(2)

    await wrapper.get('input[aria-label="选择回收站全部物料"]').setValue(true)
    expect(wrapper.text()).toContain('恢复后保持删除前的数据来源')
    expect(wrapper.text()).toContain('有源数据仍关联原图档')
    expect(wrapper.text()).toContain('人工添加数据仍保持人工')
    expect(wrapper.findAll('.pdm-bom-recycle-dialog footer button')).toHaveLength(2)
    await wrapper.findAll('.pdm-bom-recycle-dialog footer button').find(button => button.text() === '恢复选中')!.trigger('click')
    expect(wrapper.emitted('batchRestore')).toEqual([[['deleted-source', 'deleted-manual'], 'Original']])
  })

  it('permanently deletes only selected manual recycle-bin rows after explicit confirmation', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'deleted-source', kind: 'Standard', sequence: 1, drawingNumber: 'S-DEL', name: '有源删除项', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-s', manuallyExcluded: true }],
        electrical: [{ id: 'deleted-manual', kind: 'Electrical', sequence: 1, drawingNumber: 'E-DEL', name: '人工删除项', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual', manuallyExcluded: true }],
        nonStandard: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '回收站 2')!.trigger('click')
    let permanentDelete = wrapper.findAll('.pdm-bom-recycle-dialog footer button').find(button => button.text().includes('彻底删除人工项'))!
    expect((permanentDelete.element as HTMLButtonElement).disabled).toBe(true)
    await wrapper.get('input[aria-label="选择回收站全部物料"]').setValue(true)
    await flushPromises()
    permanentDelete = wrapper.findAll('.pdm-bom-recycle-dialog footer button').find(button => button.text().includes('彻底删除人工项'))!
    expect(permanentDelete.text()).toContain('（1）')
    expect((permanentDelete.element as HTMLButtonElement).disabled).toBe(false)
    await permanentDelete.trigger('click')
    expect(wrapper.emitted('batchPermanentlyDeleteManual')).toBeUndefined()
    await permanentDelete.trigger('click')

    expect(confirm).toHaveBeenLastCalledWith(
      expect.stringContaining('所选有图档来源的物料不会删除'),
      '确认彻底删除',
      expect.objectContaining({ confirmButtonText: '彻底删除', closeOnClickModal: false }),
    )
    expect(wrapper.emitted('batchPermanentlyDeleteManual')).toEqual([[['deleted-manual']]])
    expect(wrapper.emitted('batchRestore')).toBeUndefined()
  })

  it('drags whole rows from the left handle and removes arrow ordering controls', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '第一项', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' },
          { id: 'bom-2', sequence: 2, drawingNumber: 'S-002', name: '第二项', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('.pdm-bom-selection-toolbar button').map(button => button.text())).not.toEqual(expect.arrayContaining(['上移', '下移', '插入物料']))
    expect(wrapper.find('button[aria-label^="上移第"]').exists()).toBe(false)
    expect(wrapper.find('button[aria-label^="下移第"]').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-bom-row-drag-handle')).toHaveLength(2)

    const targetRow = wrapper.findAll('tbody tr')[1]
    Object.defineProperty(document, 'elementFromPoint', {
      configurable: true,
      value: () => null,
    })
    const elementFromPoint = vi.spyOn(document, 'elementFromPoint').mockReturnValue(targetRow.element)
    await wrapper.get('[aria-label="拖动第 1 行排序"]').trigger('pointerdown', { button: 0, pointerId: 7, clientX: 20, clientY: 1 })
    const move = new MouseEvent('pointermove', { bubbles: true, clientX: 20, clientY: 1 })
    Object.defineProperty(move, 'pointerId', { value: 7 })
    document.dispatchEvent(move)
    await flushPromises()
    expect(wrapper.findAll('tbody tr')[1].classes()).toContain('is-drag-over-after')
    const up = new MouseEvent('pointerup', { bubbles: true, clientX: 20, clientY: 1 })
    Object.defineProperty(up, 'pointerId', { value: 7 })
    document.dispatchEvent(up)
    await flushPromises()
    elementFromPoint.mockRestore()
    expect(wrapper.findAll('tbody tr').some(row => row.classes().includes('is-drag-over-after'))).toBe(false)
    expect(wrapper.findAll('tbody tr').slice(0, 2).map(row => row.find('td:nth-child(8)').text())).toEqual(['S-002', 'S-001'])
    expect(wrapper.findAll('tbody tr').slice(0, 2).map(row => row.get('.pdm-bom-sequence-value').text())).toEqual(['1', '2'])
    expect(wrapper.find('td:nth-child(3) input').exists()).toBe(false)
    expect(wrapper.findAll('thead th').map(header => header.text())).not.toContain('操作')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([true])
    await wrapper.setProps({ standard: wrapper.props('standard').map(row => ({ ...row })) })
    expect(wrapper.findAll('tbody tr').map(row => row.find('td:nth-child(8)').text())).toEqual(['S-002', 'S-001'])
    await dragBomHandle(wrapper.get('[aria-label="拖动第 1 行排序"]').element, wrapper.findAll('tbody tr')[1].element, true)
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([false])
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
  })

  it('inserts a new material directly below the clicked row from the plus column', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '第一项', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
          { id: 'bom-2', sequence: 2, drawingNumber: 'S-002', name: '第二项', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.find('.pdm-bom-insert-button').exists()).toBe(false)
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('.pdm-bom-insert-button')).toHaveLength(2)

    await wrapper.get('button[aria-label="在第 1 行下方插入物料"]').trigger('click')

    const rows = wrapper.findAll('tbody tr')
    expect(rows).toHaveLength(3)
    expect(rows.map(row => row.get('.pdm-bom-sequence-value').text())).toEqual(['1', '2', '3'])
    expect(rows[0].find('td:nth-child(8)').text()).toBe('S-001')
    expect((rows[1].get('input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    expect(rows[1].find('td:nth-child(7)').text()).toBe('个')
    expect(rows[2].find('td:nth-child(8)').text()).toBe('S-002')
    expect(wrapper.findAll('.pdm-bom-insert-button')).toHaveLength(3)
    expect(wrapper.findAll('.pdm-bom-delete-draft-button')).toHaveLength(1)
    expect(wrapper.emitted('dirtyChange')).toEqual([[false]])
    const newName = rows[1].get('input[aria-label="物料名称"]')
    await newName.setValue('临时物料')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([true])
    await newName.setValue('')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([false])

    await wrapper.get('button[aria-label="删除未保存的第 2 行"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('tbody tr').map(row => row.get('.pdm-bom-sequence-value').text())).toEqual(['1', '2'])
    expect(wrapper.findAll('.pdm-bom-delete-draft-button')).toHaveLength(0)
  })

  it('keeps duplicate material codes as separate relationship rows', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'bom-1', sequence: 1, drawingNumber: 'SAME-001', name: '配套物料', parentDrawingNumber: 'PARENT-A', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="在第 1 行下方插入物料"]').trigger('click')
    const draft = wrapper.get('tr.is-inserted-row')
    await draft.get('input[aria-label="物料编码"]').setValue('SAME-001')
    await draft.get('input[aria-label="物料名称"]').setValue('配套物料')
    await draft.get('input[aria-label="上级物料编码"]').setValue('PARENT-B')
    await wrapper.get('.pdm-bom-save-action').trigger('click')

    const savedItems = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(savedItems).toHaveLength(2)
    expect(savedItems.map(item => item.drawingNumber)).toEqual(['SAME-001', 'SAME-001'])
    expect(savedItems.map(item => item.parentDrawingNumber)).toEqual(['PARENT-A', 'PARENT-B'])
  })

  it('keeps an inserted material while its fields are edited and parent BOM data refreshes', async () => {
    const standard = [
      { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '第一项', specification: 'M1', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' as const },
      { id: 'bom-2', sequence: 2, drawingNumber: 'S-002', name: '第二项', specification: 'M2', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' as const },
    ]
    const wrapper = mount(BomManager, {
      props: { standard, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="在第 1 行下方插入物料"]').trigger('click')

    const draft = wrapper.findAll('tbody tr')[1]
    await draft.get('input[aria-label="物料编码"]').setValue('S-NEW')
    await draft.get('input[aria-label="物料名称"]').setValue('新增物料')
    await draft.get('input[aria-label="型号"]').setValue('M-NEW')
    await draft.get('input[aria-label="数量"]').setValue('2')
    expect(draft.get('input[aria-label="数量"]').classes()).toContain('pdm-bom-quantity-editor')

    await wrapper.setProps({ standard: standard.map(item => ({ ...item })) })
    await flushPromises()

    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    const preserved = wrapper.findAll('tbody tr')[1]
    expect((preserved.get('input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('S-NEW')
    expect((preserved.get('input[aria-label="数量"]').element as HTMLInputElement).value).toBe('2')

    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const savedItems = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(savedItems[1]).toMatchObject({ drawingNumber: 'S-NEW', name: '新增物料', specification: 'M-NEW', quantity: 2 })
    expect(savedItems[1] as unknown as Record<string, unknown>).not.toHaveProperty('_clientKey')

    await wrapper.setProps({
      pending: true,
      standard: [standard[0], { ...savedItems[1], id: 'bom-new' }, standard[1]],
    })
    await flushPromises()
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    expect(wrapper.find('input[aria-label="物料编码"]').exists()).toBe(false)
  })

  it('edits clicked cells inline and reserves the dialog for checkbox-driven editing', async () => {
    showDetailedColumns()
    const wrapper = mount(BomManager, {
      props: {
        standard: [{
          id: 'bom-edit', sequence: 1, drawingNumber: 'STD-001', name: '轴承', specification: '6204', remark: '备注', brand: '品牌', material: 'GCr15', surfaceTreatment: '发黑', quantity: 2, unit: '个', revision: 'W1', complete: true, source: 'Manual',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.findAll('tbody button.pdm-bom-cell-edit').map(button => button.attributes('aria-label'))).toEqual([
      '编辑物料分类', '编辑物料编码', '编辑物料名称', '编辑型号', '编辑备注信息', '编辑品牌', '编辑材质', '编辑表面处理', '编辑数量',
    ])

    await wrapper.get('button[aria-label="编辑物料名称"]').trigger('click')
    expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
    const nameField = wrapper.get('input[aria-label="内联编辑物料名称"]')
    expect((nameField.element as HTMLInputElement).value).toBe('轴承')
    await nameField.setValue('新轴承')
    await nameField.trigger('keydown', { key: 'Enter' })
    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
    expect(wrapper.get('button[aria-label="编辑物料名称"]').text()).toBe('新轴承')

    await wrapper.get('button[aria-label="编辑物料分类"]').trigger('click')
    await wrapper.get('select[aria-label="内联编辑物料分类"]').setValue('NonStandard')
    expect(wrapper.emitted('batchUpdate')?.[0]).toEqual([{
      itemIds: ['bom-edit'], fields: ['kind'], targetKind: 'NonStandard',
    }])

    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    expect((wrapper.get('input[aria-label="选择物料"]').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.get('.pdm-bom-selection-actions').text()).not.toContain('编辑')
    await wrapper.setProps({ standard: [...wrapper.props('standard'), { ...wrapper.props('standard')[0], id: 'second', name: '另一行', drawingNumber: 'STD-002', sequence: 2 }] })
    for (const checkbox of wrapper.findAll('input[aria-label="选择物料"]')) await checkbox.setValue(true)
    await wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量编辑')!.trigger('click')
    expect(wrapper.get('[role="dialog"]').isVisible()).toBe(true)
    const classificationField = wrapper.get('.pdm-bom-batch-field')
    expect(classificationField.findAll('option').map(option => option.text())).toEqual(['标准件', '非标件', '虚拟件', '部件图'])
    await classificationField.get('input[type="checkbox"]').setValue(true)
    await classificationField.get('select').setValue('Virtual')
    await wrapper.findAll('[role="dialog"] button').find(button => button.text() === '确认批量修改')!.trigger('click')
    expect(wrapper.emitted('batchUpdate')?.[1]).toEqual([{
      itemIds: ['bom-edit', 'second'], fields: ['kind'], targetKind: 'Virtual',
    }])
  })

  it('在两行间切换编辑并取消时，其他物料的单元格保持原状', async () => {
    const standard = ['轴承', '支架', '垫片'].map((name, index) => ({
      id: `row-${index}`, sequence: index + 1, drawingNumber: `STD-${index}`, name,
      quantity: 1, unit: '个', revision: 'W1', complete: true,
    }))
    const wrapper = mount(BomManager, { props: {
      standard, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, requestedBomKind: 'Standard',
    } })
    const changes: MutationRecord[] = []
    const observer = new MutationObserver(records => changes.push(...records))
    try {
      await flushPromises()
      const buttons = wrapper.findAll('button[aria-label="编辑物料名称"]')
      const unchanged = buttons.find(button => button.text() === '垫片')!
      observer.observe(unchanged.element.closest('tr')!, { attributes: true, childList: true, subtree: true })
      for (const name of ['轴承', '支架']) {
        await buttons.find(button => button.text() === name)!.trigger('click')
        const editor = wrapper.get('input[aria-label="内联编辑物料名称"]')
        expect((editor.element as HTMLInputElement).value).toBe(name)
        await editor.setValue('未保存')
        await editor.trigger('keydown', { key: 'Escape' })
      }
      await flushPromises()
      expect(changes.concat(observer.takeRecords())).toHaveLength(0)
      expect(wrapper.findAll('button[aria-label="编辑物料名称"]').map(button => button.text())).toEqual(expect.arrayContaining(['轴承', '支架', '垫片']))
      expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    } finally {
      observer.disconnect()
      wrapper.unmount()
    }
  })

  it('does not rematch or stage an unchanged inline material-code edit', async () => {
    mockMaterialPickerPage([])
    const wrapper = mount(BomManager, {
      props: {
        projectId: 'project-1', token: 'token',
        standard: [{
          id: 'bom-unchanged', kind: 'Standard', sequence: 1, drawingNumber: '01020014733', name: '导向轴支座', specification: 'SHF20', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1',
        }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    materialApi.listMaterialPage.mockClear()

    await wrapper.get('button[aria-label="编辑物料编码"]').trigger('click')
    const editor = wrapper.get('input[aria-label="内联编辑物料编码"]')
    expect((editor.element as HTMLInputElement).value).toBe('01020014733')
    await editor.trigger('blur')
    await flushPromises()

    expect(materialApi.listMaterialPage).not.toHaveBeenCalled()
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01020014733')
  })

  it('allows an unclassified drawing item to select non-standard on the first attempt', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [],
        nonStandard: [],
        sourceData: [{
          id: 'bom-first-classification', kind: 'Unclassified', sequence: 1, drawingNumber: 'N-001', name: '首次分类零件', quantity: 1, unit: '个', revision: 'W1', complete: false,
          source: 'Auto', sourceDocumentId: 'document-1', pendingClassification: true,
        }],
        unclassified: [{
          id: 'bom-first-classification', kind: 'Unclassified', sequence: 1, drawingNumber: 'N-001', name: '首次分类零件', quantity: 1, unit: '个', revision: 'W1', complete: false,
          source: 'Auto', sourceDocumentId: 'document-1', pendingClassification: true,
        }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await chooseClassification(wrapper, 'NonStandard')

    expect(wrapper.emitted('batchUpdate')).toEqual([[{
      itemIds: ['bom-first-classification'], fields: ['kind'], targetKind: 'NonStandard',
    }]])
  })

  it('filters materials by searchable fields, classification, brand and material', async () => {
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [
          { id: 'standard-bearing', kind: 'Standard', sequence: 1, drawingNumber: 'STD-6204', name: '深沟球轴承', specification: '6204', brand: 'SKF', material: '轴承钢', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' },
          { id: 'custom-base', kind: 'NonStandard', sequence: 2, drawingNumber: 'N-001', name: '安装底座', specification: 'BASE-01', brand: 'UPTON', material: '6061', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-2' },
          { id: 'pending-part', kind: 'Unclassified', sequence: 3, drawingNumber: 'P-001', name: '待确认零件', specification: 'PENDING', quantity: 1, unit: '个', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-3', pendingClassification: true },
        ],
        standard: [{
          id: 'standard-bearing', kind: 'Standard', sequence: 1, drawingNumber: 'STD-6204', name: '深沟球轴承', specification: '6204', brand: 'SKF', material: '轴承钢', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1',
        }],
        nonStandard: [{
          id: 'custom-base', kind: 'NonStandard', sequence: 2, drawingNumber: 'N-001', name: '安装底座', specification: 'BASE-01', brand: 'UPTON', material: '6061', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-2',
        }],
        unclassified: [{
          id: 'pending-part', kind: 'Unclassified', sequence: 3, drawingNumber: 'P-001', name: '待确认零件', specification: 'PENDING', quantity: 1, unit: '个', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-3', pendingClassification: true,
        }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    await wrapper.get('input[aria-label="搜索BOM物料"]').setValue('6204')
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.get('.pdm-bom-name-value').text()).toBe('深沟球轴承')
    expect(wrapper.find('.pdm-bom-selection-summary').exists()).toBe(false)

    await wrapper.get('input[aria-label="搜索BOM物料"]').setValue('')
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('NonStandard')
    await wrapper.get('select[aria-label="筛选品牌"]').setValue('UPTON')
    await wrapper.get('select[aria-label="筛选材质"]').setValue('6061')
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.get('.pdm-bom-name-value').text()).toBe('安装底座')

    await wrapper.get('input[aria-label="选择全部源数据物料"]').setValue(true)
    expect(wrapper.findAll('input[aria-label="选择物料"]').filter(input => (input.element as HTMLInputElement).checked)).toHaveLength(1)

    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('All')
    await wrapper.get('select[aria-label="筛选品牌"]').setValue('')
    await wrapper.get('select[aria-label="筛选材质"]').setValue('')
    expect((wrapper.get('select[aria-label="筛选物料分类"]').element as HTMLSelectElement).value).toBe('All')
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
  })

  it('shows fixed material-code actions in order and rechecks the standard BOM on demand', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-1', sequence: 1, drawingNumber: '01020000001', name: '标准轴承', specification: '6204', brand: 'SKF', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()

    const materialCodeActions = wrapper.findAll('.pdm-bom-selection-actions .pdm-bom-material-code-toolbar-action')
    expect(materialCodeActions.map(button => button.text())).toEqual(['新增物料', '关联物料', '核对料号', '申请料号'])
    expect(materialCodeActions.every(button => button.classes().includes('pdm-bom-material-code-toolbar-action'))).toBe(true)
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledTimes(1)

    await materialCodeActions[2].trigger('click')
    await flushPromises()

    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledTimes(2)
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenLastCalledWith('project-1', ['standard-1'], 'token', true)
  })

  it('references a released UKIT and expands every fixed component into real materials', async () => {
    materialApi.listEngineeringKits.mockResolvedValue([{
      id: 'kit-1', code: 'UKIT-000001', name: '安装附件套件', description: 'PDM工程引用', currentReleasedRevisionId: 'revision-1',
      revisions: [{
        id: 'revision-1', kitId: 'kit-1', versionNumber: 1, state: 'Released', createdBy: 'admin', createdAt: '2026-09-08T00:00:00Z',
        components: [
          { id: 'component-1', revisionId: 'revision-1', materialId: 'material-1', materialCode: '0102000001', materialName: '螺栓', quantity: 5, unit: '001', isOptional: false, sortOrder: 1 },
          { id: 'component-2', revisionId: 'revision-1', materialId: 'material-2', materialCode: '0102000002', materialName: '垫圈', quantity: 2, unit: '001', isOptional: false, sortOrder: 2 },
        ],
      }],
      createdBy: 'admin', createdAt: '2026-09-08T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-08T00:00:00Z', rowVersion: 2,
    }])
    materialApi.expandEngineeringKit.mockResolvedValue({
      referenceId: 'reference-1', kitId: 'kit-1', revisionId: 'revision-1', kitCode: 'UKIT-000001', kitName: '安装附件套件', versionNumber: 1, kitQuantity: 1,
      lines: [
        { kitComponentId: 'component-1', materialId: 'material-1', materialCode: '0102000001', materialName: '螺栓', quantity: 5, unit: '001', isOptional: false },
        { kitComponentId: 'component-2', materialId: 'material-2', materialCode: '0102000002', materialName: '垫圈', quantity: 2, unit: '001', isOptional: false },
      ],
    })
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.findAll('button').find(button => button.text() === '新增物料')!.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-reference-kind-switch button:last-child').trigger('click')
    await flushPromises()

    expect(materialApi.listEngineeringKits).toHaveBeenCalledWith('token', true)
    expect(wrapper.get('#pdm-material-reference-title').text()).toBe('确认添加套件')
    expect(wrapper.get('.pdm-reference-kind-switch button:last-child').classes()).toContain('is-active')
    await wrapper.get('.pdm-kit-reference-list tbody tr').trigger('click')
    const preview = wrapper.get('[aria-label="套件展开明细"]')
    expect(preview.findAll('tbody tr')).toHaveLength(2)
    expect(preview.text()).toContain('本次数量')

    await wrapper.findAll('button').find(button => button.text() === '确认添加到BOM')!.trigger('click')
    await flushPromises()
    expect(materialApi.expandEngineeringKit).toHaveBeenCalledWith('kit-1', { revisionId: 'revision-1', quantity: 1, selectedOptionalComponentIds: [] }, 'token')
    const save = wrapper.emitted('save')?.at(-1) as [string, BomItem[]]
    expect(save[0]).toBe('Standard')
    expect(save[1]).toHaveLength(2)
    expect(save[1][0]).toMatchObject({ drawingNumber: '0102000001', quantity: 5, source: 'EngineeringKit', engineeringKitCode: 'UKIT-000001', engineeringKitVersionNumber: 1, engineeringKitComponentOptional: false })
    expect(save[1][0].drawingNumber).not.toBe('UKIT-000001')
  })

  it('searches approved material masters by code and links the selected BOM row', async () => {
    mockMaterialPickerPage([{
      id: 'material-2', materialCode: '01020000002', name: '备用轴承', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: '6205', brand: 'FAG', remark: '备用', referenceCount: 2, approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19T00:00:00Z',
      updatedBy: 'admin', updatedAt: '2026-08-19T00:00:00Z', rowVersion: 2, categoryCode: '0102', isArchived: false,
    }, {
      id: 'material-1', materialCode: '01020000001', name: '标准轴承', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: '6204', brand: 'SKF', material: '轴承钢', surfaceTreatment: '发黑', remark: '优先选用', referenceCount: 5, approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19T00:00:00Z',
      updatedBy: 'admin', updatedAt: '2026-08-19T00:00:00Z', rowVersion: 2, categoryCode: '0102', isArchived: false,
    }])
    materialApi.linkBomMaterial.mockResolvedValue({ id: 'material-1' })
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', quantity: 1, unit: '件', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text().includes('替换物料'))!.trigger('click')
    await flushPromises()

    expect(materialApi.listMaterialPage).toHaveBeenCalledWith('token', expect.objectContaining({ query: 'OLD-001', page: 1, pageSize: 20, picker: { type: 'bomReference', kind: 'Standard' } }), expect.any(AbortSignal))
    expect(wrapper.text()).toContain('01020000001')
    const dialog = wrapper.get('.pdm-material-reference-dialog')
    expect(dialog.findAll('th').map(cell => cell.text())).toEqual(['物料编码', '名称', '分类', '引用次数', '规格', '品牌', '单位', '材质 / 表面处理', '备注', '同步', '操作'])
    expect(dialog.findAll('tbody tr').map(row => row.findAll('td')[0].text())).toEqual(['01020000002', '01020000001'])
    expect(dialog.findAll('tbody tr')[1].text()).toContain('SKF')
    const chosen = dialog.findAll('tbody tr')[1]!
    expect(chosen.findAll('td').slice(6, 10).map(cell => cell.text())).toEqual(['个', '轴承钢 / 发黑', '优先选用', '已同步'])
    const differences = chosen.get('button').attributes('title')
    expect(differences).toMatch(/料号 OLD-001 → 01020000001.*名称 旧名称 → 标准轴承.*型号 .*→ 6204.*品牌 .*→ SKF/)
    expect(differences).toMatch(/材质 .*→ 轴承钢.*表面处理 .*→ 发黑.*备注 .*→ 优先选用/)
    expect(dialog.findAll('tbody tr')[1].text()).toContain('5')
    await dialog.get('input[aria-label="筛选引用料品品牌"]').setValue('sk')
    expect(dialog.findAll('tbody tr')).toHaveLength(2)
    await dialog.findAll('button').find(button => button.text() === '查询')!.trigger('click')
    await flushPromises()
    expect(dialog.findAll('tbody tr')).toHaveLength(1)
    const confirmReplace = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
    await dialog.findAll('button').find(button => button.text() === '引用')!.trigger('click')
    await flushPromises()
    expect(confirmReplace).toHaveBeenCalledWith(expect.stringContaining(differences + '。将更新 1 个来源实例的物料属性，数量保持不变。'),
      '确认替换物料', expect.objectContaining({ confirmButtonText: '确认替换' }))
    expect(materialApi.linkBomMaterials).not.toHaveBeenCalled()
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(wrapper.find('.pdm-material-reference-dialog').exists()).toBe(true)
    await dialog.findAll('button').find(button => button.text() === '引用')!.trigger('click')
    await flushPromises()

    expect(materialApi.linkBomMaterials).not.toHaveBeenCalled()
    expect(wrapper.emitted('save')?.[0]?.[1]).toEqual(expect.arrayContaining([expect.objectContaining({ drawingNumber: '01020000001', name: '标准轴承', quantity: 1 })]))
    const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    await wrapper.setProps({ pending: true, standard: Object.assign(saved, { editBase: 'next', createdIds: [] }) })
    await flushPromises()
    expect(materialApi.linkBomMaterials).toHaveBeenCalledWith('project-1', ['bom-1'], 'material-1', 'token')
    expect(materialApi.linkBomMaterials).toHaveBeenCalledTimes(1)
  })

  it('selects a newly inserted row and links its material after the save assigns a BOM id', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    mockMaterialPickerPage([{
      id: 'material-new', materialCode: '01020000999', name: '新增引用料品', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: 'NEW-999', brand: 'UPTON', remark: '新增行引用', referenceCount: 0, approvalStatus: 'Approved', syncStatus: 'Succeeded',
      createdBy: 'admin', createdAt: '2026-08-21T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-08-21T00:00:00Z', rowVersion: 1,
      categoryCode: '0102', isArchived: false,
    }])
    materialApi.linkBomMaterial.mockResolvedValue({ id: 'material-new' })
    const existing = { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '原物料', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: {
        standard: [existing], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="在第 1 行下方插入物料"]').trigger('click')
    const draft = wrapper.get('tr.is-inserted-row')
    const draftCheckbox = draft.get('input[aria-label="选择物料"]')
    expect((draftCheckbox.element as HTMLInputElement).disabled).toBe(false)

    await draftCheckbox.setValue(true)
    const referenceButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '新增物料')!
    const editButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text().includes('编辑'))
    const deleteButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '删除')!
    expect((referenceButton.element as HTMLButtonElement).disabled).toBe(false)
    expect(editButton).toBeUndefined()
    expect((deleteButton.element as HTMLButtonElement).disabled).toBe(true)

    await referenceButton.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
    await flushPromises()

    expect(materialApi.linkBomMaterial).not.toHaveBeenCalled()
    const savedItems = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(savedItems[1]).toMatchObject({ drawingNumber: '01020000999', name: '新增引用料品', specification: 'NEW-999' })

    await wrapper.setProps({ pending: true, standard: [existing, { ...savedItems[1], id: 'bom-new' }] })
    await flushPromises()

    expect(materialApi.linkBomMaterial).toHaveBeenCalledWith('project-1', 'bom-new', 'material-new', 'token')
    expect(ElMessage.success).toHaveBeenCalledWith('已引用料品 01020000999')
  })

  it('仅有更新权限时，未选行不能新增引用或误替换末行，选行后可以替换', async () => {
    const project = { id: 'project-1', permissionSchemaVersion: 2, effectiveProjectPermissions: [
      'project.tab.bom.view', 'project.content.view', 'project.content.write', 'bom.mechanical.edit',
      'bom.mechanical.row.view', 'bom.mechanical.row.update',
    ] } as ProjectSummary
    const existing: BomItem = { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '原物料',
      quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' }
    const wrapper = mount(BomManager, { props: { project, standard: [existing], nonStandard: [], electrical: [],
      declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    try {
      await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
      const actions = wrapper.get('.pdm-bom-selection-actions')
      const add = actions.findAll('button').find(button => button.text() === '新增物料')!
      expect(add.attributes('disabled')).toBeDefined()
      await add.trigger('click')
      await flushPromises()
      expect(wrapper.find('.pdm-material-reference-dialog').exists()).toBe(false)
      expect(wrapper.emitted('save')).toBeUndefined()
      expect(materialApi.linkBomMaterial).not.toHaveBeenCalled()
      expect(materialApi.linkBomMaterials).not.toHaveBeenCalled()
      await wrapper.get('input[aria-label="选择物料"]').setValue(true)
      const replace = actions.findAll('button').find(button => button.text() === '替换物料')!
      expect(replace.attributes('disabled')).toBeUndefined()
      await replace.trigger('click')
      await flushPromises()
      expect(wrapper.find('.pdm-material-reference-dialog').exists()).toBe(true)
      expect(materialApi.listMaterialPage).toHaveBeenCalledWith('token', expect.objectContaining({ query: 'S-001' }), expect.any(AbortSignal))
    } finally { wrapper.unmount() }
  })

  it('opens material references without a selected row and appends the chosen material at the bottom', async () => {
    mockMaterialPickerPage([{
      id: 'material-new', materialCode: '01020000999', name: '新增引用料品', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: 'NEW-999', brand: 'UPTON', remark: '新增行引用', referenceCount: 0, approvalStatus: 'Approved', syncStatus: 'Succeeded',
      createdBy: 'admin', createdAt: '2026-08-21T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-08-21T00:00:00Z', rowVersion: 1,
      categoryCode: '0102', isArchived: false,
    }])
    const existing = { id: 'bom-1', sequence: 1, drawingNumber: 'S-001', name: '原物料', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: {
        standard: [existing], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const referenceButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '新增物料')!
    expect((referenceButton.element as HTMLButtonElement).disabled).toBe(false)
    expect(referenceButton.classes()).toContain('pdm-secondary-action')

    await referenceButton.trigger('click')
    await flushPromises()
    expect(materialApi.listMaterialPage).toHaveBeenCalledWith('token', expect.objectContaining({ query: '', page: 1, picker: { type: 'bomReference', kind: 'Standard' } }), expect.any(AbortSignal))

    await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
    await flushPromises()

    expect(materialApi.linkBomMaterial).not.toHaveBeenCalled()
    const savedItems = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
    expect(savedItems).toHaveLength(2)
    expect(savedItems[0]).toMatchObject({ id: 'bom-1', drawingNumber: 'S-001' })
    expect(savedItems[1]).toMatchObject({ sequence: 2, drawingNumber: '01020000999', name: '新增引用料品', specification: 'NEW-999', quantity: 1 })
    const saved = Object.assign([existing, { ...savedItems[1]!, id: 'other', sequence: 2 },
      { ...savedItems[1]!, id: 'new-id', sequence: 3 }], { editBase: 'next', createdIds: ['new-id'] })
    await wrapper.setProps({ pending: true, standard: saved })
    await flushPromises()
    expect(materialApi.linkBomMaterial).toHaveBeenCalledWith('project-1', 'new-id', 'material-new', 'token')
    expect(materialApi.linkBomMaterial).toHaveBeenCalledTimes(1)
  })

  it('opens an ambiguous material review with the current row filters and only its candidates', async () => {
    const candidates = [
      { id: 'material-1', materialCode: '01020000001', name: '气缸A', kind: 'Standard' as const, supplyMode: 'Purchase' as const, unitCode: '001', specification: 'CP96', brand: 'SMC', approvalStatus: 'Approved' as const, syncStatus: 'Succeeded' as const, createdBy: 'admin', createdAt: '2026-09-02', updatedBy: 'admin', updatedAt: '2026-09-02', rowVersion: 1, isArchived: false },
      { id: 'material-2', materialCode: '01020000002', name: '气缸B', kind: 'Standard' as const, supplyMode: 'Purchase' as const, unitCode: '001', specification: 'CP96', brand: 'SMC', approvalStatus: 'Approved' as const, syncStatus: 'Succeeded' as const, createdBy: 'admin', createdAt: '2026-09-02', updatedBy: 'admin', updatedAt: '2026-09-02', rowVersion: 1, isArchived: false },
    ]
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{ bomItemId: 'bom-1', status: 'Ambiguous', material: null, candidates, application: null, issues: [] }])
    mockMaterialPickerPage([{ ...candidates[0], id: 'unrelated', materialCode: '01020000999', name: '无关料品', specification: 'OTHER' }])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: '', name: '待核对气缸', specification: 'CP96', brand: 'SMC', quantity: 1, unit: '001', revision: 'W1', complete: false }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().includes('匹配到 2 个'))!.trigger('click')

    const dialog = wrapper.get('.pdm-material-reference-dialog')
    expect((dialog.get('input[aria-label="筛选引用料品品牌"]').element as HTMLInputElement).value).toBe('SMC')
    expect((dialog.get('input[aria-label="搜索料品主档"]').element as HTMLInputElement).value).toBe('CP96')
    expect(dialog.text()).toContain('01020000001')
    expect(dialog.text()).toContain('01020000002')
    expect(dialog.text()).not.toContain('无关料品')
    expect(materialApi.listMaterialPage).not.toHaveBeenCalled()
  })

  it('places brand first and only applies its filter after querying', async () => {
    mockMaterialPickerPage([
      { id: 'material-smc', materialCode: '01020000001', name: 'SMC气缸', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'CP96', brand: 'SMC', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
      { id: 'material-festo', materialCode: '01020000002', name: 'FESTO气缸', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'CP96', brand: 'FESTO', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
    ])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧物料', quantity: 1, unit: '001', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text().includes('替换物料'))!.trigger('click')
    await flushPromises()

    const dialog = wrapper.get('.pdm-material-reference-dialog')
    expect(dialog.findAll('.pdm-material-reference-search input').map(input => input.attributes('aria-label'))).toEqual(['筛选引用料品品牌', '搜索料品主档'])
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(2)
    expect(materialApi.listMaterialPage).toHaveBeenCalledTimes(1)

    await dialog.get('input[aria-label="筛选引用料品品牌"]').setValue('SMC')
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(2)
    expect(materialApi.listMaterialPage).toHaveBeenCalledTimes(1)

    await dialog.findAll('button').find(button => button.text() === '查询')!.trigger('click')
    await flushPromises()
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(1)
    expect(dialog.text()).toContain('SMC气缸')
    expect(dialog.text()).not.toContain('FESTO气缸')
    expect(materialApi.listMaterialPage).toHaveBeenCalledTimes(2)
  })

  it('paginates material references by 20 items by default and supports 50 or 100 items per page', async () => {
    mockMaterialPickerPage(Array.from({ length: 60 }, (_, index) => ({
      id: `material-${index + 1}`,
      materialCode: `0102${String(index + 1).padStart(7, '0')}`,
      name: `料品${index + 1}`,
      kind: 'Standard' as const,
      supplyMode: 'Purchase' as const,
      unitCode: '001',
      specification: `SPEC-${index + 1}`,
      brand: 'FESTO',
      remark: '测试料品',
      referenceCount: index,
      approvalStatus: 'Approved' as const,
      syncStatus: 'Succeeded' as const,
      createdBy: 'admin',
      createdAt: '2026-08-21T00:00:00Z',
      updatedBy: 'admin',
      updatedAt: '2026-08-21T00:00:00Z',
      rowVersion: 1,
      categoryCode: '0102',
      isArchived: false,
    })))
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', quantity: 1, unit: '件', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text().includes('替换物料'))!.trigger('click')
    await flushPromises()

    const dialog = wrapper.get('.pdm-material-reference-dialog')
    const pageSize = dialog.get('select[aria-label="料品引用每页条数"]')
    expect((pageSize.element as HTMLSelectElement).value).toBe('20')
    expect(pageSize.findAll('option').map(option => option.text())).toEqual(['20条/页', '50条/页', '100条/页'])
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(20)
    expect(dialog.get('.pdm-material-reference-pagination').text()).toContain('1 / 3')

    await pageSize.setValue('50')
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(50)
    expect(dialog.get('.pdm-material-reference-pagination').text()).toContain('1 / 2')
    await dialog.get('button[aria-label="料品引用下一页"]').trigger('click')
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(10)
    expect(dialog.get('.pdm-material-reference-pagination').text()).toContain('2 / 2')

    await pageSize.setValue('100')
    expect(dialog.findAll('.pdm-material-reference-table tbody tr')).toHaveLength(60)
    expect(dialog.get('.pdm-material-reference-pagination').text()).toContain('1 / 1')
  })

  it('autofills material-master properties after an exact material-code edit', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.matchApprovedMaterials.mockResolvedValue([{
      id: 'material-1', materialCode: '01020000001', name: '标准轴承', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: '6204', remark: '深沟球轴承', brand: 'SKF', material: 'GCr15', surfaceTreatment: '防锈', weight: 0.12,
      approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19T00:00:00Z',
      updatedBy: 'admin', updatedAt: '2026-08-19T00:00:00Z', rowVersion: 2, categoryCode: '0102', isArchived: false,
    }])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑物料编码"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑物料编码"]').setValue('01020000001')
    await wrapper.get('input[aria-label="内联编辑物料编码"]').trigger('keydown.enter')
    await flushPromises()

    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledWith('token', 'drawingNumber', '01020000001')
    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toContain('未保存')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = (wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]
    expect(saved).toMatchObject({
      drawingNumber: '01020000001', name: '标准轴承', specification: '6204', remark: '深沟球轴承',
      brand: 'SKF', material: 'GCr15', surfaceTreatment: '防锈', weight: '0.12', unit: '001',
    })
  })

  it('autofills by model only when the approved material-master match is unique', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.matchApprovedMaterials.mockResolvedValue([{
      id: 'material-1', materialCode: '01010000009', name: '接近开关', kind: 'Electrical', supplyMode: 'Purchase', unitCode: '001',
      specification: 'BES-M12', brand: 'BALLUFF', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19T00:00:00Z',
      updatedBy: 'admin', updatedAt: '2026-08-19T00:00:00Z', rowVersion: 2, categoryCode: '0101', isArchived: false,
    }])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', specification: 'OLD-MODEL', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑型号"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑型号"]').setValue('BES-M12')
    await wrapper.get('input[aria-label="内联编辑型号"]').trigger('keydown.enter')
    await flushPromises()

    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')?.[0]?.[1] as BomItem[])[0]).toMatchObject({
      drawingNumber: '01010000009', name: '接近开关', specification: 'BES-M12', brand: 'BALLUFF', unit: '001',
    })
  })

  it('requires an explicit choice when an inline model edit matches duplicate material masters', async () => {
    materialApi.matchApprovedMaterials.mockResolvedValue([
      { id: 'material-1', materialCode: '01010000009', name: '接近开关A', kind: 'Electrical', supplyMode: 'Purchase', unitCode: '001', specification: 'BES-M12', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
      { id: 'material-2', materialCode: '01010000010', name: '接近开关B', kind: 'Electrical', supplyMode: 'Purchase', unitCode: '001', specification: 'BES-M12', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
    ])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', specification: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑型号"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑型号"]').setValue('BES-M12')
    await wrapper.get('input[aria-label="内联编辑型号"]').trigger('keydown.enter')
    await flushPromises()

    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    expect(wrapper.get('button[aria-label="编辑型号"]').text()).toBe('BES-M12')
    await wrapper.get('.pdm-bom-inline-match button').trigger('click')
    await flushPromises()
    const dialog = wrapper.get('.pdm-duplicate-material-dialog')
    expect(dialog.text()).toContain('型号“BES-M12”检出 2 个重复候选')
    expect(dialog.findAll('tbody tr')).toHaveLength(2)
    await dialog.findAll('button').filter(button => button.text() === '确认选择')[1]!.trigger('click')
    await flushPromises()
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01010000010')
    expect(wrapper.get('button[aria-label="编辑物料名称"]').text()).toBe('接近开关B')
  })

  it('requires the same duplicate choice before a batch model edit is applied', async () => {
    materialApi.matchApprovedMaterials.mockResolvedValue([
      { id: 'material-1', materialCode: '01020000001', name: 'PH602候选一', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'PH602', brand: '品牌A', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
      { id: 'material-2', materialCode: '01020000002', name: 'PH602候选二', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'PH602', brand: '品牌B', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false },
    ])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧物料', specification: 'OLD', quantity: 1, unit: '001', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.setProps({ standard: [...wrapper.props('standard'), { ...wrapper.props('standard')[0], id: 'bom-2', name: '另一物料', drawingNumber: 'OLD-002', sequence: 2 }] })
    for (const checkbox of wrapper.findAll('input[aria-label="选择物料"]')) await checkbox.setValue(true)
    await wrapper.findAll('.pdm-bom-selection-toolbar button').find(button => button.text() === '批量编辑')!.trigger('click')
    const modelField = wrapper.findAll('.pdm-bom-batch-field').find(field => field.text().includes('型号'))!
    await modelField.get('input[type="checkbox"]').setValue(true)
    await modelField.findAll('input')[1]!.setValue('PH602')
    await wrapper.findAll('[role="dialog"] button').find(button => button.text() === '确认批量修改')!.trigger('click')
    await flushPromises()

    const dialog = wrapper.get('.pdm-duplicate-material-dialog')
    expect(dialog.findAll('tbody tr')).toHaveLength(2)
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    await dialog.findAll('button').filter(button => button.text() === '确认选择')[0]!.trigger('click')
    await flushPromises()
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01020000001')
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toContain('未保存')
  })

  it('reuses an existing uncoded BOM row when a new row has the same model and brand', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-existing', sequence: 1, drawingNumber: '', name: '磁性开关', specification: 'D-A93L', brand: 'SMC', quantity: 1, unit: '001', revision: 'W1', complete: false }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const quickModel = wrapper.get('input[aria-label="型号"]')
    await quickModel.setValue('D-A93L')
    await quickModel.trigger('blur')
    await flushPromises()

    expect(wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料名称"]').element).toHaveProperty('value', '磁性开关')
    expect(wrapper.get('tr:not(.is-quick-entry) input[aria-label="品牌"]').element).toHaveProperty('value', 'SMC')
    expect(materialApi.matchApprovedMaterials).not.toHaveBeenCalled()
    expect(ElMessage.success).toHaveBeenCalledWith('已自动关联同型号BOM物料，料号申请将共用一次')
  })

  it('autofills a new unsaved standard row when its model uniquely matches', async () => {
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    materialApi.matchApprovedMaterials.mockResolvedValue([{
      id: 'material-1', materialCode: '01020000055', name: '阀岛', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: '10P-10-4A', brand: 'FESTO', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-08-19',
      updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false,
    }])
    const draft = { sequence: 1, drawingNumber: '', name: '', specification: '', brand: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: { standard: [draft], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').setValue('10P-10-4A')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').trigger('blur')
    await flushPromises()

    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('01020000055')
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料名称"]').element as HTMLInputElement).value).toBe('阀岛')
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="品牌"]').element as HTMLInputElement).value).toBe('FESTO')

    materialApi.matchApprovedMaterials.mockResolvedValue([])
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').setValue('OTHER-MODEL')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').trigger('blur')
    await flushPromises()
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
  })

  it('opens only one duplicate confirmation for Enter followed by focus loss and allows an explicit retry', async () => {
    const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    const model = 'S6-L-P124-10.0'
    const candidates = ['01020137086', '01021000045', '01021000237'].map(materialCode => ({
      id: materialCode, materialCode, name: '编码器线缆', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: model, brand: '汇川', approvalStatus: 'Approved', isArchived: false,
    }))
    materialApi.matchApprovedMaterials.mockResolvedValue(candidates)
    const draft = { sequence: 1, drawingNumber: '', name: '编码器线缆', specification: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: { standard: [draft], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })
    const row = () => wrapper.get('tbody tr:not(.is-quick-entry)')
    const input = () => row().get('input[aria-label="型号"]')
    const choice = () => wrapper.find('.pdm-duplicate-material-dialog')
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await input().setValue(model)
    await input().trigger('keydown.enter')
    await flushPromises()
    expect(choice().exists()).toBe(true)
    await input().trigger('blur')
    await flushPromises()
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledTimes(1)
    expect(warning).not.toHaveBeenCalledWith('未确认重复料品，已保留本次手工输入')
    await wrapper.get('button[aria-label="关闭重复料品确认"]').trigger('click')
    await input().trigger('blur')
    await flushPromises()
    expect(choice().exists()).toBe(false)
    expect(input().element).toHaveProperty('value', model)
    expect(row().get('input[aria-label="物料编码"]').element).toHaveProperty('value', '')
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledTimes(1)
    await input().trigger('keydown.enter')
    await flushPromises()
    expect(choice().exists()).toBe(true)
    await choice().findAll('tbody tr')[2]!.get('button').trigger('click')
    await flushPromises()
    expect(row().get('input[aria-label="物料编码"]').element).toHaveProperty('value', '01021000237')
    await input().trigger('blur')
    await flushPromises()
    expect(choice().exists()).toBe(false)
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('keeps the first duplicate confirmation open and leaves an explicit action on another row', async () => {
    const makeMatches = (specification: string) => [1, 2].map(i => ({
      id: `${specification}-${i}`, materialCode: `${specification}-${i}`, name: '模拟候选', kind: 'Standard',
      specification, unitCode: '001', approvalStatus: 'Approved', isArchived: false,
    }))
    let finishAnother!: (candidates: ReturnType<typeof makeMatches>) => void
    materialApi.matchApprovedMaterials.mockImplementation((_token, _field, specification: string) => specification === 'MODEL-B'
      ? new Promise(resolve => { finishAnother = resolve }) : Promise.resolve(makeMatches(specification)))
    const draft: BomItem = { sequence: 1, drawingNumber: '', name: '手工物料', specification: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' }
    const wrapper = mount(BomManager, {
      props: { standard: [draft, { ...draft, sequence: 2 }], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const models = () => wrapper.findAll('tbody tr:not(.is-quick-entry) input[aria-label="型号"]')
    await models()[1]!.setValue('MODEL-B')
    await models()[1]!.trigger('blur')
    await flushPromises()
    await models()[0]!.setValue('MODEL-A')
    await models()[0]!.trigger('keydown.enter')
    await flushPromises()
    expect(wrapper.get('.pdm-duplicate-material-dialog').text()).toContain('MODEL-A')
    finishAnother(makeMatches('MODEL-B'))
    await flushPromises()
    expect(wrapper.get('.pdm-duplicate-material-dialog').text()).toContain('MODEL-A')
    await wrapper.get('button[aria-label="关闭重复料品确认"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('.pdm-duplicate-material-dialog').exists()).toBe(false)
    materialApi.matchApprovedMaterials.mockResolvedValueOnce(makeMatches('MODEL-B'))
    const second = wrapper.findAll('tbody tr:not(.is-quick-entry)')[1]!
    await second.get('.pdm-bom-inline-match button').trigger('click')
    await flushPromises()
    expect(wrapper.get('.pdm-duplicate-material-dialog').text()).toContain('MODEL-B')
    await wrapper.get('.pdm-duplicate-material-dialog tbody button').trigger('click')
    await flushPromises()
    expect(second.get('input[aria-label="物料编码"]').element).toHaveProperty('value', 'MODEL-B-1')
    wrapper.unmount()
  })

  it('requires repeat confirmation for PH602 even when brand narrows the preferred duplicate', async () => {
    vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    vi.spyOn(ElMessage, 'success').mockImplementation(() => undefined as never)
    const base = { kind: 'Standard' as const, supplyMode: 'Purchase' as const, unitCode: '001', specification: 'PH602', approvalStatus: 'Approved' as const, syncStatus: 'Succeeded' as const, createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false }
    materialApi.matchApprovedMaterials.mockResolvedValue([
      { ...base, id: 'material-1', materialCode: '01020000001', name: 'SMC气缸', brand: 'SMC' },
      { ...base, id: 'material-2', materialCode: '01020000002', name: 'FESTO气缸', brand: 'FESTO' },
    ])
    const draft = { sequence: 1, drawingNumber: '', name: '', specification: '', brand: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' as const }
    const wrapper = mount(BomManager, {
      props: { standard: [draft], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').setValue('PH602')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').trigger('blur')
    await flushPromises()
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    expect(wrapper.get('.pdm-duplicate-material-dialog').text()).toContain('检出 2 个重复候选')
    await wrapper.get('button[aria-label="关闭重复料品确认"]').trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()

    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="品牌"]').setValue('FESTO')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="品牌"]').trigger('blur')
    await flushPromises()
    const dialog = wrapper.get('.pdm-duplicate-material-dialog')
    expect(dialog.findAll('tbody tr')).toHaveLength(2)
    expect(dialog.findAll('tbody tr')[0]!.text()).toContain('FESTO气缸')
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    await dialog.findAll('button').filter(button => button.text() === '确认选择')[0]!.trigger('click')
    await flushPromises()
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('01020000002')
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料名称"]').element as HTMLInputElement).value).toBe('FESTO气缸')
  })

  it.each([
    ['standard', 'Standard', 1], ['nonStandard', 'NonStandard', 2], ['electrical', 'Electrical', 3],
  ] as const)('uses the same duplicate confirmation for new %s BOM rows', async (category, materialKind, tabIndex) => {
    const base = { kind: materialKind, supplyMode: 'Purchase' as const, unitCode: '001', specification: 'PH602', approvalStatus: 'Approved' as const, syncStatus: 'Succeeded' as const, createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19', rowVersion: 1, isArchived: false }
    materialApi.matchApprovedMaterials.mockResolvedValue([
      { ...base, id: `${category}-1`, materialCode: '01020000001', name: 'PH602候选一', brand: '品牌A' },
      { ...base, id: `${category}-2`, materialCode: '01020000002', name: 'PH602候选二', brand: '品牌B' },
    ])
    const draft: BomItem = { sequence: 1, drawingNumber: '', name: '', specification: '', brand: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' }
    const wrapper = mount(BomManager, {
      props: { standard: [], nonStandard: [], electrical: [], [category]: [draft], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' },
    })

    await wrapper.findAll('button[role="tab"]')[tabIndex].trigger('click')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').setValue('PH602')
    await wrapper.get('tr:not(.is-quick-entry) input[aria-label="型号"]').trigger('blur')
    await flushPromises()

    const dialog = wrapper.get('.pdm-duplicate-material-dialog')
    expect(dialog.findAll('tbody tr')).toHaveLength(2)
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    await dialog.findAll('button').filter(button => button.text() === '确认选择')[1]!.trigger('click')
    await flushPromises()
    expect((wrapper.get('tr:not(.is-quick-entry) input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('01020000002')
  })

  it('checks unsaved new rows and displays nonexistent codes before save', async () => {
    materialApi.validateBomMaterialCodes.mockImplementation(async (_project, items) => items.map((item: BomItem) => ({
      bomItemId: item.id, status: 'CodeNotFound', material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'],
    })))
    const warning = vi.spyOn(ElMessage, 'warning')
    const success = vi.spyOn(ElMessage, 'success')
    const wrapper = mount(BomManager, { props: { projectId: 'project-1', token: 'token',
      standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('tr.is-quick-entry input[aria-label="物料名称"]').setValue('测试1')
    await flushPromises()
    const draft = wrapper.get('tbody tr:not(.is-quick-entry)')
    await draft.get('input[aria-label="物料编码"]').setValue('01030000968')
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect(materialApi.validateBomMaterialCodes).toHaveBeenCalledWith('project-1', [expect.objectContaining({ drawingNumber: '01030000968' })], 'token', 'Standard')
    expect((draft.get('input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    expect(warning).toHaveBeenCalledWith(expect.stringContaining('需人工维护 1 项'))
    expect(success).not.toHaveBeenCalledWith(expect.stringContaining('全部通过'))
    await draft.get('input[aria-label="物料编码"]').setValue('01030000666')
    expect(wrapper.find('button[aria-label="查看问题详情：料号不存在"]').exists()).toBe(false)
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect((draft.get('input[aria-label="物料编码"]').element as HTMLInputElement).value).toBe('')
    wrapper.unmount()
  })

  it('validates manually added standard codes without requiring a drawing source', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{ bomItemId: 'manual-absent', status: 'CodeNotFound', material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'] }])
    const wrapper = mount(BomManager, { props: { standard: [{ id: 'manual-absent', kind: 'Standard', sequence: 1, drawingNumber: '01021812460', name: '手动新增', specification: 'MODEL', brand: 'TEST', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledWith('project-1', ['manual-absent'], 'token', false)
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01021812460')
    expect(wrapper.get('button[aria-label="查看问题详情：料号不存在"]').text()).toBe('料号不存在')
    expect(wrapper.findAll('tbody tr')[0].text()).not.toContain('已完善')
    wrapper.unmount()
  })

  it('keeps the manual code when the material master has no exact match', async () => {
    vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    materialApi.matchApprovedMaterials.mockResolvedValue([])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'bom-1', sequence: 1, drawingNumber: 'OLD-001', name: '旧名称', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('button[aria-label="编辑物料编码"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑物料编码"]').setValue('MANUAL-001')
    await wrapper.get('input[aria-label="内联编辑物料编码"]').trigger('keydown.enter')
    await flushPromises()

    expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('MANUAL-001')
    expect(ElMessage.warning).toHaveBeenCalledWith('料品主档中未找到物料编码“MANUAL-001”，已保留手工输入')
  })

  function mountInlineMatchRows() {
    return mount(BomManager, {
      props: {
        standard: [0, 1].map(index => ({ id: `slow-${index}`, sequence: index + 1, drawingNumber: `OLD-${index}`, name: `原名称${index}`, specification: `OLD-MODEL-${index}`, quantity: 1, unit: '个', revision: 'W1', complete: false })),
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'slow-project', requestedBomKind: 'Standard' as const,
      },
    })
  }

  async function editInline(wrapper: ReturnType<typeof mountInlineMatchRows>, field: string, value: string, index = 0) {
    await wrapper.findAll(`button[aria-label="编辑${field}"]`)[index]!.trigger('click')
    await wrapper.get(`input[aria-label="内联编辑${field}"]`).setValue(value)
    await wrapper.get(`input[aria-label="内联编辑${field}"]`).trigger('keydown.enter')
  }

  const matchedMaterial = (specification: string) => ({ id: specification, materialCode: `CODE-${specification}`, name: '主档名称', specification, brand: '主档品牌', unitCode: '个', approvalStatus: 'Approved', isArchived: false } as PdmMaterial)

  async function previewInlineRows(wrapper: ReturnType<typeof mountInlineMatchRows>) {
    const instance = wrapper.vm.$ as unknown as { setupState: { configurationQuantityPreview: BomItem[] } }
    instance.setupState.configurationQuantityPreview = wrapper.props('standard').map(row => ({ ...row, kind: 'Standard' }))
    await flushPromises()
  }

  it.each(['pending', 'failed', 'duplicate'] as const)('clears a removed row %s match and saves the remaining edits', async status => {
    let finish!: (materials: PdmMaterial[]) => void
    if (status === 'pending') materialApi.matchApprovedMaterials.mockReturnValue(new Promise(resolve => { finish = resolve }))
    else if (status === 'failed') materialApi.matchApprovedMaterials.mockRejectedValue(new Error('timeout'))
    else materialApi.matchApprovedMaterials.mockResolvedValue([matchedMaterial('REMOVED'), { ...matchedMaterial('REMOVED'), id: 'second', materialCode: 'SECOND' }])
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await editInline(wrapper, '型号', 'REMOVED')
    await editInline(wrapper, '物料名称', '保留行的修改', 1)
    await flushPromises()
    expect(wrapper.find('.pdm-bom-inline-match').exists()).toBe(true)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.setProps({ standard: wrapper.props('standard').slice(1) })
    if (status === 'pending') finish([matchedMaterial('REMOVED')])
    await flushPromises()
    expect(wrapper.find('.pdm-bom-inline-match').exists()).toBe(false)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toHaveLength(1)
    expect(wrapper.emitted('save')![0]![1]).toEqual([expect.objectContaining({ id: 'slow-1', name: '保留行的修改', drawingNumber: 'OLD-1' })])
    wrapper.unmount()
  })

  it('matches and saves an edited material from quantity preview instead of reusing its own display copy', async () => {
    materialApi.matchApprovedMaterials.mockResolvedValue([matchedMaterial('PREVIEW')])
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await previewInlineRows(wrapper)
    await editInline(wrapper, '型号', 'PREVIEW')
    await flushPromises()
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledWith('token', 'specification', 'PREVIEW')
    expect(wrapper.findAll('[aria-label="编辑物料编码"]')[0]!.text()).toBe('CODE-PREVIEW')
    expect(wrapper.find('.pdm-bom-inline-match').exists()).toBe(false)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')![0]![1] as BomItem[])[0]).toMatchObject({ drawingNumber: 'CODE-PREVIEW', specification: 'PREVIEW', name: '主档名称' })
    wrapper.unmount()
  })

  it('keeps duplicate matching visible in quantity preview until an explicit material choice', async () => {
    materialApi.matchApprovedMaterials.mockResolvedValue([matchedMaterial('DUPLICATE'), { ...matchedMaterial('DUPLICATE'), id: 'second', materialCode: 'SECOND' }])
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await previewInlineRows(wrapper)
    await editInline(wrapper, '型号', 'DUPLICATE')
    await flushPromises()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()
    const confirm = wrapper.findAll('.pdm-bom-inline-match button').find(button => button.text() === '确认料品')!
    await confirm.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-duplicate-material-dialog').findAll('button').filter(button => button.text() === '确认选择')[1]!.trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')![0]![1] as BomItem[])[0]).toMatchObject({ drawingNumber: 'SECOND', specification: 'DUPLICATE' })
    wrapper.unmount()
  })

  it.each(['Standard', 'Electrical'] as const)('浏览 %s 的 130 行物料仅核对，29 个料号差异不拦截切换或自动保存', async kind => {
    const items: BomItem[] = Array.from({ length: 130 }, (_, index) => ({
      id: 'bom-' + index, summaryItemIds: ['bom-' + index], kind, sequence: index + 1,
      drawingNumber: index < 10 ? '' : 'OLD-' + index, name: '物料' + index, specification: 'M' + index,
      quantity: 1, unit: '001', revision: 'W1', complete: true,
    }))
    materialApi.resolveBomMaterialCodes.mockResolvedValue(items.map((item, index) => ({
      bomItemId: item.id, status: index < 10 ? 'Matched' : index < 29 ? 'CodeNotFound' : 'Verified',
      material: index < 10 ? { materialCode: 'NEW-' + index } : null, candidates: [], issues: [],
    })))
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    const props = { standard: kind === 'Standard' ? items : [], nonStandard: [], electrical: kind === 'Electrical' ? items : [],
      declarations: [], pending: false, editable: true, token: 'token', projectId: 'project', requestedBomKind: kind }
    const wrapper = mount(BomManager, { props })
    try {
      await flushPromises()
      expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
      expect(wrapper.get('.pdm-bom-table').text()).toContain('OLD-10')
      expect(wrapper.get('.pdm-bom-table').text()).not.toContain('NEW-0')
      await wrapper.setProps({ standard: props.standard.map(row => ({ ...row })), electrical: props.electrical.map(row => ({ ...row })) })
      await flushPromises()
      await vi.advanceTimersByTimeAsync(300_000)
      expect(wrapper.emitted('save')).toBeUndefined()
      expect(wrapper.emitted('dirtyChange')).toEqual([[false]])
      expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledTimes(1)
      await wrapper.findAll('button[role="tab"]')[2]!.trigger('click')
      expect(wrapper.emitted('kindChange')?.at(-1)).toEqual(['NonStandard'])
    } finally {
      wrapper.unmount()
      vi.useRealTimers()
    }
  })

  it('汇总行逐项改回原值后解除切换限制，保留其他真正修改的字段', async () => {
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'a', summaryItemIds: ['a', 'b'], kind: 'Standard', sequence: 1,
        drawingNumber: 'A', name: '原名称', quantity: 2, unit: '个', revision: 'W1', complete: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, requestedBomKind: 'Standard',
    } })
    await flushPromises()
    await editInline(wrapper, '物料名称', '临时名称')
    await editInline(wrapper, '备注信息', '临时备注')
    await editInline(wrapper, '物料名称', '原名称')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([true])
    await editInline(wrapper, '备注信息', '')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([false])
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    await editInline(wrapper, '物料名称', '保留修改')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect((wrapper.emitted('save')![0]![1] as BomItem[])[0]!.editedFields).toEqual(['name'])
    wrapper.unmount()
  })

  it('counts unsaved material rows once across multiple field edits and material autofill', async () => {
    materialApi.matchApprovedMaterials.mockResolvedValue([matchedMaterial('COUNT')])
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await editInline(wrapper, '型号', 'COUNT')
    await flushPromises()
    await editInline(wrapper, '物料名称', '手工名称')
    await editInline(wrapper, '备注信息', '手工备注')
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
    expect(wrapper.get('.pdm-bom-save-action').text()).toBe('保存BOM')
    await editInline(wrapper, '物料名称', '第二条修改', 1)
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 2 条物料')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    const saved = wrapper.emitted('save')![0]![1] as BomItem[]
    expect(saved[0]).toMatchObject({ drawingNumber: 'CODE-COUNT', name: '手工名称', remark: '手工备注' })
    expect(saved[1]).toMatchObject({ name: '第二条修改' })
    await wrapper.setProps({ standard: saved })
    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    wrapper.unmount()
  })

  it('counts a summary material once when multiple source instances and fields change', async () => {
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'summary-1', summaryItemIds: ['summary-1', 'summary-2'], kind: 'Standard', sequence: 1,
        drawingNumber: 'SUMMARY', name: '汇总物料', quantity: 2, unit: '个', revision: 'W1', complete: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, requestedBomKind: 'Standard',
    } })
    await flushPromises()
    await editInline(wrapper, '物料名称', '汇总名称')
    await editInline(wrapper, '备注信息', '汇总备注')
    expect(wrapper.get('.pdm-bom-unsaved-count').text()).toBe('未保存 1 条物料')
    wrapper.unmount()
  })

  it.each([false, true])('shows edits immediately during slow matching and protects subsequent manual fields (quantity preview: %s)', async preview => {
    let resolve!: (materials: PdmMaterial[]) => void
    materialApi.matchApprovedMaterials.mockReturnValue(new Promise<PdmMaterial[]>(done => { resolve = done }))
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    if (preview) await previewInlineRows(wrapper)
    await editInline(wrapper, '型号', 'NEW')
    expect(wrapper.findAll('[aria-label="编辑型号"]')[0]!.text()).toBe('NEW')
    expect(wrapper.text()).toContain('匹配中')
    await editInline(wrapper, '物料名称', '后续手工名称')
    await editInline(wrapper, '物料名称', '另一行也可编辑', 1)
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()
    resolve([matchedMaterial('NEW')])
    await flushPromises()
    expect(wrapper.findAll('[aria-label="编辑物料名称"]')[0]!.text()).toBe('后续手工名称')
    expect(wrapper.findAll('[aria-label="编辑物料名称"]')[1]!.text()).toBe('另一行也可编辑')
    expect(wrapper.findAll('[aria-label="编辑物料编码"]')[0]!.text()).toBe('CODE-NEW')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toHaveLength(1)
    wrapper.unmount()
  })

  it('ignores out-of-order matches after editing model and brand again', async () => {
    const resolvers: Array<(materials: PdmMaterial[]) => void> = []
    materialApi.matchApprovedMaterials.mockImplementation(() => new Promise<PdmMaterial[]>(done => resolvers.push(done)))
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await editInline(wrapper, '型号', 'FIRST')
    await editInline(wrapper, '型号', 'SECOND')
    await editInline(wrapper, '品牌', '手工品牌')
    expect(materialApi.matchApprovedMaterials).toHaveBeenCalledTimes(2)
    resolvers[1]!([matchedMaterial('SECOND')])
    await flushPromises()
    resolvers[0]!([matchedMaterial('FIRST')])
    await flushPromises()
    expect(wrapper.findAll('[aria-label="编辑型号"]')[0]!.text()).toBe('SECOND')
    expect(wrapper.findAll('[aria-label="编辑品牌"]')[0]!.text()).toBe('手工品牌')
    expect(wrapper.findAll('[aria-label="编辑物料编码"]')[0]!.text()).toBe('CODE-SECOND')
    wrapper.unmount()
  })

  it.each([false, true])('keeps failed matches editable and requires retry or explicit manual retention before saving (quantity preview: %s)', async preview => {
    materialApi.matchApprovedMaterials.mockRejectedValue(new Error('timeout'))
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    if (preview) await previewInlineRows(wrapper)
    await editInline(wrapper, '型号', 'TIMEOUT')
    await flushPromises()
    expect(wrapper.findAll('[aria-label="编辑型号"]')[0]!.text()).toBe('TIMEOUT')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toBeUndefined()
    await wrapper.findAll('.pdm-bom-inline-match button').find(button => button.text() === '保留手工输入')!.trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    expect(wrapper.emitted('save')).toHaveLength(1)
    wrapper.unmount()
  })

  it('preserves the active input when a background BOM refresh arrives', async () => {
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await wrapper.findAll('[aria-label="编辑物料名称"]')[0]!.trigger('click')
    await wrapper.get('[aria-label="内联编辑物料名称"]').setValue('正在输入的名称')
    await wrapper.setProps({ standard: wrapper.props('standard').map(row => ({ ...row })) })
    expect(wrapper.get('[aria-label="内联编辑物料名称"]').element).toHaveProperty('value', '正在输入的名称')
    await wrapper.get('[aria-label="内联编辑物料名称"]').trigger('keydown.enter')
    expect(wrapper.findAll('[aria-label="编辑物料名称"]')[0]!.text()).toBe('正在输入的名称')
    wrapper.unmount()
  })

  it('does not apply a pending match after discarding edits', async () => {
    let resolve!: (materials: PdmMaterial[]) => void
    materialApi.matchApprovedMaterials.mockReturnValue(new Promise<PdmMaterial[]>(done => { resolve = done }))
    const wrapper = mountInlineMatchRows()
    await flushPromises()
    await editInline(wrapper, '型号', 'DISCARDED')
    await wrapper.findAll('button').find(button => button.text() === '撤销修改')!.trigger('click')
    resolve([matchedMaterial('DISCARDED')])
    await flushPromises()
    expect(wrapper.findAll('[aria-label="编辑型号"]')[0]!.text()).toBe('OLD-MODEL-0')
    expect(wrapper.find('.pdm-bom-inline-match').exists()).toBe(false)
    wrapper.unmount()
  })

  it('derives data status automatically and does not require material for electrical items', async () => {
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard', sequence: 1, drawingNumber: 'S-001', name: '标准件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' }],
        nonStandard: [{ id: 'custom', sequence: 1, drawingNumber: 'N-001', name: '非标件', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' }],
        electrical: [{ id: 'electrical', sequence: 1, drawingNumber: 'E-001', name: '电气件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Manual' }],
        declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('缺少型号')
    expect(wrapper.get('[data-bom-field="specification"]').attributes('data-field-issue')).toBe('missing')
    expect(wrapper.get('[data-bom-field="brand"]').attributes('data-field-issue')).toBeUndefined()
    expect(wrapper.get('[data-bom-field="name"]').attributes('data-field-issue')).toBeUndefined()
    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('缺少材质')
    expect(wrapper.get('[data-bom-field="material"]').attributes('data-field-issue')).toBe('missing')
    await wrapper.findAll('button[role="tab"]')[3].trigger('click')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('—')
    expect(wrapper.find('[data-bom-field="material"][data-field-issue]').exists()).toBe(false)
    expect(wrapper.find('input[aria-label="物料完整"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('完整状态')
  })

  it('requires non-standard material when saving instead of deferring the error to release', async () => {
    const error = vi.spyOn(ElMessage, 'error').mockImplementation(() => undefined as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [],
        nonStandard: [{ id: 'custom', sequence: 1, drawingNumber: 'N-001', name: '非标件', quantity: 1, unit: '件', revision: 'W1', complete: false, source: 'Manual' }],
        electrical: [], declarations: [], pending: false, editable: true,
      },
    })

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')

    expect(wrapper.emitted('save')).toBeUndefined()
    expect(error).toHaveBeenCalledWith('非标件BOM保存前必须补全材质；第 1 行缺少材质')
  })

  it('reports material code verification results without automatically selecting rows', async () => {
    const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    materialApi.resolveBomMaterialCodes.mockResolvedValue([
      { bomItemId: 'code-missing', status: 'CodeNotFound', material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'] },
      { bomItemId: 'code-verified', status: 'Verified', material: null, candidates: [], application: null, issues: [] },
    ])
    const wrapper = mount(BomManager, {
      props: {
        standard: [
          { id: 'code-missing', sequence: 1, drawingNumber: '01020070208', name: '磁性开关', specification: 'D-A93L', brand: 'SMC', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' },
          { id: 'code-verified', sequence: 2, drawingNumber: '01020000056', name: '平垫', specification: 'Φ3', brand: '国优', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-2' },
        ],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    warning.mockClear()
    await wrapper.findAll('button').find(button => button.text() === '核对料号')!.trigger('click')
    await flushPromises()

    expect(warning).toHaveBeenCalledWith(expect.stringContaining('料号不存在于料品主档 1 项'))
    expect(warning).not.toHaveBeenCalledWith(expect.stringContaining('已自动勾选'))
    expect(wrapper.findAll('input[aria-label="选择物料"]').every(input => !(input.element as HTMLInputElement).checked)).toBe(true)
    const applyButton = wrapper.findAll('button').find(button => button.text() === '申请料号')!
    expect(applyButton.attributes('disabled')).toBeDefined()
    await wrapper.findAll('input[aria-label="选择物料"]')[0]!.setValue(true)
    expect(applyButton.attributes('disabled')).toBeUndefined()
    await applyButton.trigger('click')
    await flushPromises()
    expect(materialApi.applyForBomMaterialCodes).toHaveBeenCalledWith('project-1', ['code-missing'], 'token')
    warning.mockRestore()
  })

  it.each(['Standard', 'Electrical'] as const)('clears checked %s BOM rows after verification and leaves failure selections intact', async kind => {
    const items: BomItem[] = ['one', 'two'].map((id, index) => ({ id, kind, sequence: index + 1, drawingNumber: `CODE-${id}`,
      name: `物料${index + 1}`, specification: `MODEL-${id}`, brand: 'SMC', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' }))
    materialApi.resolveBomMaterialCodes.mockResolvedValue(items.map(item => ({ bomItemId: item.id, status: 'NoMatch', material: null, candidates: [], application: null, issues: [] })))
    const wrapper = mount(BomManager, { props: { standard: kind === 'Standard' ? items : [], nonStandard: [],
      electrical: kind === 'Electrical' ? items : [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1' } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : 3]!.trigger('click')
    await flushPromises()
    const check = wrapper.findAll('button').find(button => button.text() === '核对料号')!
    const selections = () => wrapper.findAll('input[aria-label="选择物料"]')
    for (const input of selections()) await input.setValue(true)
    expect(wrapper.text()).toContain('已选择 2 项')
    await check.trigger('click'); await flushPromises()
    expect(selections().every(input => !(input.element as HTMLInputElement).checked)).toBe(true)
    expect(wrapper.text()).not.toContain('已选择 2 项')
    await selections()[0]!.setValue(true)
    materialApi.resolveBomMaterialCodes.mockResolvedValue(items.map(item => ({ bomItemId: item.id, status: 'Verified', material: null, candidates: [], application: null, issues: [] })))
    await check.trigger('click'); await flushPromises()
    expect(selections().every(input => !(input.element as HTMLInputElement).checked)).toBe(true)
    await selections()[0]!.setValue(true)
    materialApi.resolveBomMaterialCodes.mockRejectedValueOnce(new Error('料号核对暂时失败，请稍后重试。'))
    await check.trigger('click'); await flushPromises()
    expect((selections()[0]!.element as HTMLInputElement).checked).toBe(true)
    expect((selections()[1]!.element as HTMLInputElement).checked).toBe(false)
    wrapper.unmount()
  })

  it('validates drawing material codes against model and brand without rewriting the code', async () => {
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'standard-drawing', status: 'ValidationFailed', material: null, candidates: [], application: null,
      issues: ['型号与料品主档不一致', '料品主档品牌缺失'],
    }])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-drawing', sequence: 1, drawingNumber: '01020000512', name: '气缸', specification: 'DFM-10', brand: 'FESTO', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()

    expect(materialApi.resolveBomMaterialCodes).toHaveBeenCalledWith('project-1', ['standard-drawing'], 'token', false)
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01020000512')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toContain('型号')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation').attributes('title')).toContain('型号与料品主档不一致')
    expect(wrapper.emitted('materialCodeChanged')).toBeUndefined()
  })

  it('shows a row-level brand warning while applying a uniquely matched material code', async () => {
    const material: PdmMaterial = {
      id: 'material-ph602', materialCode: '01020000089', name: 'PH602气缸', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: 'PH602', brand: 'AIRTAC', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin',
      createdAt: '2026-09-04T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-04T00:00:00Z', rowVersion: 1,
      isArchived: false, u9SyncConfirmed: true, sourceSystem: 'U9C', masterOwner: 'U9C', referenceCount: 0,
      model3DAttachmentCount: 0, documentAttachmentCount: 0,
    }
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{
      bomItemId: 'standard-ph602', status: 'Matched', material, candidates: [material], application: null,
      issues: ['图档品牌缺失'],
    }])
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-ph602', sequence: 1, drawingNumber: '', name: 'PH602气缸', specification: 'PH602', brand: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()

    expect(wrapper.find('.pdm-bom-unsaved-count').exists()).toBe(false)
    await wrapper.get('.pdm-bom-code-check-action').trigger('click')
    await flushPromises()
    expect(wrapper.get('button[aria-label="编辑物料编码"]').text()).toBe('01020000089')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toContain('缺少品牌')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation').attributes('title')).toContain('主档有品牌')
    expect(wrapper.text()).toMatch(/未保存 \d+ 条物料/)
    expect(wrapper.emitted('materialCodeChanged')).toHaveLength(1)
    await editInline(wrapper, '备注信息', '保留此项修改')
    await wrapper.setProps({ standard: [{ ...wrapper.props('standard')[0]!, drawingNumber: '01020000089' }] })
    await flushPromises()
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([true])
    await editInline(wrapper, '备注信息', '')
    expect(wrapper.emitted('dirtyChange')?.at(-1)).toEqual([false])
    expect(wrapper.find('.pdm-bom-discard-action').exists()).toBe(false)
    wrapper.unmount()
  })

  it('hides material-code application when any summarized instance is already pending approval', async () => {
    const standardRows: BomItem[] = [
      { id: 'standard-a', sequence: 1, drawingNumber: '', name: '接头', specification: 'PTL6', brand: 'AIRTAC', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' },
      { id: 'standard-b', sequence: 2, drawingNumber: '', name: '接头', specification: 'PTL6', brand: 'AIRTAC', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Auto', sourceDocumentId: 'document-1' },
    ]
    materialApi.resolveBomMaterialCodes
      .mockResolvedValueOnce(standardRows.map(row => ({ bomItemId: row.id!, status: 'NoMatch', material: null, candidates: [], application: null, issues: [] })))
      .mockResolvedValueOnce([
        { bomItemId: 'standard-a', status: 'NoMatch', material: null, candidates: [], application: null, issues: [] },
        { bomItemId: 'standard-b', status: 'ApplicationPending', material: null, candidates: [], application: { id: 'application-1' }, issues: [] },
      ])
    const wrapper = mount(BomManager, {
      props: {
        standard: standardRows, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    expect(wrapper.get('.pdm-material-code-apply').text()).toBe('申请')

    await wrapper.setProps({ standard: standardRows.map(row => ({ ...row, brand: 'AIRTAC-UPDATED', reconciliationNote: 'server-refreshed' })) })
    await flushPromises()

    expect(materialApi.resolveBomMaterialCodes).toHaveBeenLastCalledWith('project-1', ['standard-a', 'standard-b'], 'token', false)
    expect(wrapper.find('.pdm-bom-code-request-action').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-table tbody tr:not(.is-quick-entry)').classes()).toContain('is-data-exception')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    const applyButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '申请料号')
    expect(applyButton?.attributes('disabled')).toBeDefined()
  })

  it.each([
    ['Standard', 'PendingMaterialSync', '待同步 U9C'],
    ['Electrical', 'MaterialSyncFailed', 'U9C 同步失败'],
  ] as const)('shows the approved code for %s during %s without offering withdrawal', async (kind, workflowState, label) => {
    const item: BomItem = { id: 'approved-item', sequence: 1, kind, drawingNumber: '01021000280', name: '开关',
      specification: 'TEST', brand: '示例', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' }
    const application = { id: 'app', projectId: 'project-1', bomItemId: item.id, requestedBy: 'engineer', status: 'Approved', workflowState }
    materialApi.resolveBomMaterialCodes.mockResolvedValue([{ bomItemId: item.id, status: 'ApplicationApproved', application,
      material: { materialCode: item.drawingNumber, approvalStatus: 'Approved', specification: item.specification, brand: item.brand }, candidates: [], issues: [] }])
    const wrapper = mount(BomManager, {
      props: { standard: kind === 'Standard' ? [item] : [], nonStandard: [], electrical: kind === 'Electrical' ? [item] : [],
        declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1', username: 'engineer' },
    })
    await wrapper.findAll('button[role="tab"]').find(tab => tab.text().includes(kind === 'Standard' ? '标准件' : '电气件'))!.trigger('click')
    await flushPromises()
    const row = wrapper.get('.pdm-bom-table tbody tr:not(.is-quick-entry)')
    expect(row.get('.pdm-bom-code-text').text()).toBe(item.drawingNumber)
    expect(row.text()).toContain(label)
    expect(row.text()).not.toContain('料号申请中')
    expect(row.find('.pdm-bom-code-request-action').exists()).toBe(false)
    wrapper.unmount()
  })

  it('lets the original requester withdraw a pending BOM material-code application from its row', async () => {
    const item: BomItem = { id: 'standard-switch', sequence: 1, drawingNumber: '', name: '磁性开关', specification: 'D-M9BL', brand: '亿格', quantity: 2, unit: '001', revision: 'W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' }
    const application = { id: 'application-1', projectId: 'project-1', bomItemId: item.id, requestedBy: 'engineer', status: 'Pending', rowVersion: 3 }
    materialApi.resolveBomMaterialCodes
      .mockResolvedValueOnce([{ bomItemId: item.id, status: 'ApplicationPending', material: null, candidates: [], application, issues: [] }])
      .mockResolvedValueOnce([{ bomItemId: item.id, status: 'NoMatch', material: null, candidates: [], application: null, issues: [] }])
    materialApi.withdrawMaterialCodeApplication.mockResolvedValue({ ...application, status: 'Withdrawn', rowVersion: 4 })
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, {
      props: { standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        token: 'token', projectId: 'project-1', username: 'engineer' },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()
    expect(wrapper.findAll('.pdm-bom-code-request-action').map(button => button.text())).toEqual(['撤回'])
    await wrapper.setProps({ username: 'another-engineer' })
    expect(wrapper.find('.pdm-bom-code-request-action').exists()).toBe(false)
    await wrapper.setProps({ username: 'engineer' })
    await wrapper.get('.pdm-material-code-withdraw').trigger('click')
    await flushPromises()

    expect(materialApi.withdrawMaterialCodeApplication).toHaveBeenCalledWith('application-1', 3, 'token')
    expect(wrapper.get('.pdm-material-code-apply').attributes('disabled')).toBeUndefined()
    expect(wrapper.find('.pdm-material-code-withdraw').exists()).toBe(false)
    expect(wrapper.get('.pdm-material-code-apply').text()).toBe('申请')
    expect(wrapper.emitted('materialCodeChanged')).toHaveLength(1)
  })

  it('blocks standard material-code applications until name, model, and brand are complete', async () => {
    const error = vi.spyOn(ElMessage, 'error').mockImplementation(() => undefined as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'standard-incomplete', sequence: 3, drawingNumber: '', name: '', specification: '', brand: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, token: 'token', projectId: 'project-1',
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    const applyButton = wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '申请料号')
    expect(applyButton).toBeDefined()
    await applyButton!.trigger('click')

    expect(materialApi.applyForBomMaterialCodes).not.toHaveBeenCalled()
    expect(error).toHaveBeenCalledWith('BOM料号申请前必须补全物料名称、型号、品牌；第 3 行缺少物料名称、型号、品牌')
  })

  it('uses configured rules for the working BOM and the stored rule snapshot for history', async () => {
    const item: BomItem = { id: 'standard', sequence: 1, drawingNumber: 'S-001', name: '标准件', specification: 'M1', quantity: 1, unit: '件', revision: 'W1', complete: true, source: 'Manual' }
    const wrapper = mount(BomManager, {
      props: {
        standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        validationRules: {
          standard: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
          nonStandard: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
          electrical: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
        },
        versions: [{
          id: 'standard-released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Released',
          validationRequiredFields: ['drawingNumber', 'name', 'unit', 'quantity', 'revision', 'brand'],
          items: [item], createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18', releasedAt: '2026-08-18',
        }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('—')
    expect((wrapper.get('select[aria-label="选择BOM版本"]').element as HTMLSelectElement).value).toBe('current')
    await wrapper.get('select[aria-label="选择BOM版本"]').setValue('standard-released')
    expect(wrapper.get('tr:not(.is-quick-entry) .pdm-bom-reconciliation-cell').text()).toBe('缺少品牌')
    expect(wrapper.text()).not.toContain('默认显示PLM最新正式发布版')
  })

  it('shows the selected released quantity independently of its previous comparison baseline', async () => {
    const oldItem: BomItem = { id: 'washer', sequence: 1, drawingNumber: '01021000007', name: '平垫', quantity: 12, unit: '个', revision: 'W2', complete: true }
    const newItem = { ...oldItem, quantity: 8 }
    const wrapper = mount(BomManager, { props: {
      sourceData: [oldItem], standard: [newItem], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      versions: [
        { id: 'v1', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-V01', state: 'Released', items: [oldItem], createdBy: 'admin', createdAt: '2026-09-07', updatedBy: 'admin', updatedAt: '2026-09-07', releasedAt: '2026-09-07' },
        { id: 'v2', projectId: 'project', kind: 'Standard', versionNumber: 2, label: 'S-V02', state: 'Released', items: [newItem], createdBy: 'admin', createdAt: '2026-09-08', updatedBy: 'admin', updatedAt: '2026-09-08', releasedAt: '2026-09-08' },
      ],
    } })
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('select[aria-label="选择BOM版本"]').setValue('v2')
    expect(wrapper.get('.pdm-bom-quantity-reference').attributes('title')).toBe('已发布基线总量（含冻结倍率）：8；当前BOM单套合计：8；源数据合计：12\n单套总量与源数据不一致')
    await wrapper.findAll('.pdm-bom-version-picker button').at(-1)!.trigger('click')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('修改 1')
    expect(wrapper.get('tr.is-release-modified').attributes('title')).toContain('数量 12 → 8')
    await wrapper.get('select[aria-label="选择BOM版本"]').setValue('v1')
    expect(wrapper.get('.pdm-bom-quantity-reference').attributes('title')).toBe('已发布基线总量（含冻结倍率）：12；当前BOM单套合计：12；源数据合计：12')
  })

  it('shows independent BOM history as read-only and displays the three-version manufacturing baseline', async () => {
    const releasedItem: BomItem = { id: 'released-item', sequence: 1, drawingNumber: 'S-001', name: '旧标准件', specification: 'M1', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' }
    const currentItem: BomItem = { ...releasedItem, id: 'current-item', releaseTrackingId: 'released-item', name: '新标准件', quantity: 2 }
    const wrapper = mount(BomManager, {
      props: {
        standard: [currentItem], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        versions: [
          { id: 'standard-draft', projectId: 'project', kind: 'Standard', versionNumber: 2, label: 'S-B02', state: 'Draft', baseVersionId: 'standard-released', wholeSetMultiplier: 4, items: [currentItem], createdBy: 'admin', createdAt: '2026-08-19', updatedBy: 'admin', updatedAt: '2026-08-19' },
          { id: 'standard-released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Released', changeNumber: 'ECN-001', items: [releasedItem], createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18', releasedAt: '2026-08-18' },
          { id: 'nonstandard-released', projectId: 'project', kind: 'NonStandard', versionNumber: 1, label: 'N-B01', state: 'Released', items: [], createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18' },
          { id: 'electrical-released', projectId: 'project', kind: 'Electrical', versionNumber: 1, label: 'E-B01', state: 'Released', items: [], createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18' },
        ],
        baselines: [{ id: 'baseline', projectId: 'project', sequence: 1, label: 'BL-001', standardBomVersionId: 'standard-released', nonStandardBomVersionId: 'nonstandard-released', electricalBomVersionId: 'electrical-released', changeNumber: 'ECN-001', changeReason: '首次发布', effectiveSerialFrom: '70000001', releasePackageId: 'release', createdBy: 'admin', createdAt: '2026-08-18' }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('select[aria-label="选择BOM版本"]').text()).toContain('S-V02 · 工作中')
    expect(wrapper.get('select[aria-label="选择BOM版本"]').text()).toContain('S-V01 · 已发布 · 2026-08-18')
    expect(wrapper.get('select[aria-label="选择BOM版本"]').text()).not.toContain('ECN-001')
    expect((wrapper.get('select[aria-label="选择BOM版本"]').element as HTMLSelectElement).value).toBe('current')
    await wrapper.get('.pdm-bom-release-info-trigger').trigger('click')
    const details = await vi.waitFor(() => wrapper.get('[role="dialog"][aria-label="BOM发布信息"]'))
    expect(details.get<HTMLSelectElement>('select[aria-label="选择制造BOM基线"]').element.value).toBe('baseline')
    expect(details.findAll('dl:last-child > *').map(item => item.text())).toEqual(['标准件', 'S-V01', '非标件', 'N-V01', '电气件', 'E-V01'])
    expect(details.text()).not.toContain('序列号')
    expect(details.text()).not.toContain('70000001')
    await details.trigger('keydown.esc')
    expect(wrapper.get('.pdm-bom-selection-toolbar').element.lastElementChild?.classList).toContain('pdm-bom-version-picker')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('修改 1')

    await wrapper.get('select[aria-label="选择BOM版本"]').setValue('standard-draft')
    expect(wrapper.get('.pdm-bom-version-state').text()).toBe('工作中 · 只读 · 冻结需求 4 套')
    expect(wrapper.find('.pdm-bom-set-action').exists()).toBe(false)
    expect(wrapper.find('[aria-label="BOM需求数量"]').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-selection-toolbar').exists()).toBe(true)
    expect(wrapper.find('.pdm-bom-selection-toolbar > button').exists()).toBe(false)
    expect(wrapper.find('.pdm-bom-version-picker').exists()).toBe(true)
    expect(wrapper.find('button[aria-label="编辑物料名称"]').exists()).toBe(false)
    await wrapper.findAll('.pdm-bom-version-picker button').at(-1)!.trigger('click')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('修改 1')
  })

  it.each(['Standard', 'NonStandard', 'Electrical'] as const)('已发布%s套件子料与同料号普通行保持独立对比，新增和修改为空', async kind => {
    const kit: BomItem = { id: 'kit-child', kind, sequence: 1, drawingNumber: '01021000071', name: 'CQ-90-ISO63', quantity: 2, unit: '001', revision: 'W1', complete: true,
      source: 'EngineeringKit', engineeringKitReferenceId: 'kit-ref', engineeringKitCode: 'UKIT-000003' }
    const manual: BomItem = { ...kit, id: 'manual-child', sequence: 2, quantity: 1, source: 'Manual', engineeringKitReferenceId: undefined, engineeringKitCode: undefined }
    const otherKit: BomItem = { ...kit, id: 'other-kit-child', sequence: 3, quantity: 4, engineeringKitReferenceId: 'other-kit-ref', engineeringKitCode: 'UKIT-000004' }
    const items = [kit, manual, otherKit]
    // 工作区返回服务端汇总行，发布版本保留原始实例；行顺序不影响来源匹配。
    const current = [...items].reverse().map(item => ({ ...item, summaryItemIds: [item.id!], summaryFingerprint: item.id }))
    const wrapper = mount(BomManager, { props: {
      standard: kind === 'Standard' ? current : [], nonStandard: kind === 'NonStandard' ? current : [], electrical: kind === 'Electrical' ? current : [],
      declarations: [], pending: false, editable: true,
      versions: [{ id: 'released', projectId: 'project', kind, versionNumber: 2, label: 'V02', state: 'Released', items,
        createdBy: 'admin', createdAt: '2026-10-28', updatedBy: 'admin', updatedAt: '2026-10-28', releasedAt: '2026-10-28' }],
    } })
    await wrapper.findAll('button[role="tab"]')[kind === 'Standard' ? 1 : kind === 'NonStandard' ? 2 : 3]!.trigger('click')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已发布 3')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('新增 0')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('修改 0')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已移除 0')
    await expandBomGroups(wrapper)
    expect(wrapper.findAll('tr.is-release-unchanged')).toHaveLength(3)
    for (const filter of ['新增 0', '修改 0']) {
      await wrapper.findAll('.pdm-bom-comparison-filters button').find(button => button.text() === filter)!.trigger('click')
      expect(wrapper.findAll('.pdm-bom-table tbody tr').filter(row => row.find('.pdm-bom-quantity-audit').exists())).toHaveLength(0)
    }
    wrapper.unmount()
  })

  it('同料号套件来源变化仍识别真实新增、移除及数量修改', async () => {
    const kit: BomItem = { id: 'kit-child', kind: 'Standard', sequence: 1, drawingNumber: '01021000071', name: 'CQ-90-ISO63', quantity: 2, unit: '001', revision: 'W1', complete: true,
      source: 'EngineeringKit', engineeringKitReferenceId: 'kit-ref' }
    const manual: BomItem = { ...kit, id: 'manual-child', sequence: 2, quantity: 1, source: 'Manual', engineeringKitReferenceId: undefined }
    const added: BomItem = { ...kit, id: 'added-kit-child', sequence: 3, engineeringKitReferenceId: 'new-kit-ref' }
    const wrapper = mount(BomManager, { props: {
      standard: [added, { ...kit, quantity: 3 }].map(item => ({ ...item, summaryItemIds: [item.id!] })), nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      versions: [{ id: 'released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-V01', state: 'Released', items: [kit, manual],
        createdBy: 'admin', createdAt: '2026-10-28', updatedBy: 'admin', updatedAt: '2026-10-28', releasedAt: '2026-10-28' }],
    } })
    await wrapper.findAll('button[role="tab"]')[1]!.trigger('click')
    const summary = wrapper.get('.pdm-bom-comparison-summary').text()
    expect(summary).toContain('新增 1')
    expect(summary).toContain('修改 1')
    expect(summary).toContain('已移除 1')
    await expandBomGroups(wrapper)
    expect(wrapper.get('tr.is-release-modified').attributes('title')).toContain('数量 2 → 3')
    wrapper.unmount()
  })

  it('defaults the workspace to the latest released comparison and identifies quantity changes', async () => {
    const releasedRows: BomItem[] = [
      { id: 'part-a', sequence: 1, drawingNumber: 'STD-A', name: '数量变化件', quantity: 4, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
      { id: 'part-b', sequence: 2, drawingNumber: 'STD-B', name: '已移除件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
      { id: 'part-d', sequence: 3, drawingNumber: 'STD-D', name: '发布未变化件', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
    ]
    const currentRows: BomItem[] = [
      { ...releasedRows[0], quantity: 6 },
      { id: 'part-c', sequence: 2, drawingNumber: 'STD-C', name: '新增件', quantity: 2, unit: '个', revision: 'W1', complete: true, source: 'Manual' },
      { ...releasedRows[2], sequence: 3 },
    ]
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, {
      props: {
        standard: currentRows, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        versions: [{
          id: 'standard-released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Released',
          items: releasedRows, createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18', releasedAt: '2026-08-18',
        }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect((wrapper.get('select[aria-label="选择BOM版本"]').element as HTMLSelectElement).value).toBe('current')
    expect(wrapper.get('.pdm-bom-summary-actions').text()).not.toContain('对比已发布基线')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已发布 1')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('新增 1')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('修改 1')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已移除 1')

    const currentTableRows = wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))
    const modifiedRow = currentTableRows.find(row => row.text().includes('STD-A'))!
    const addedRow = currentTableRows.find(row => row.text().includes('STD-C'))!
    const releasedRow = currentTableRows.find(row => row.text().includes('STD-D'))!
    expect(modifiedRow.classes()).toContain('is-release-modified')
    expect(modifiedRow.get('.pdm-bom-quantity-audit').text()).toBe('6')
    expect(modifiedRow.get('.pdm-bom-quantity-reference').text()).toBe('46/')
    expect(modifiedRow.get('.pdm-bom-quantity-reference [role="img"]').attributes('aria-label')).toBe('手工新增')
    expect(modifiedRow.find('.pdm-bom-quantity-reference .is-published').exists()).toBe(false)
    expect(modifiedRow.attributes('title')).toContain('数量 4 → 6')
    expect(addedRow.classes()).toContain('is-release-added')
    expect(releasedRow.classes()).toContain('is-release-unchanged')

    await wrapper.findAll('.pdm-bom-comparison-filters button').find(button => button.text() === '修改 1')!.trigger('click')
    expect(wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))).toHaveLength(1)
    await wrapper.findAll('.pdm-bom-comparison-filters button').find(button => button.text() === '全部 3')!.trigger('click')
    await wrapper.findAll('.pdm-bom-table tbody tr').find(row => row.text().includes('STD-D'))!.get('button[aria-label="编辑物料名称"]').trigger('click')
    await flushPromises()
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('不会改动已发布版本'), '已发布基线物料', expect.any(Object))
    expect(wrapper.find('input[aria-label="内联编辑物料名称"]').exists()).toBe(true)
  })

  it.each([false, true])('matches existing CAD rows after code loss and counts two edited work versions (missing codes: %s)', async missingCodes => {
    const baseline: BomItem[] = [1, 2, 3, 4].map(index => ({
      id: `row-${index}`, sourceDocumentId: `doc-${index}`, sourceConfiguration: '默认', sourceInstancePath: `root/part-${index}`,
      kind: 'NonStandard', source: 'Auto', sequence: index, drawingNumber: `0204100001${index}`,
      name: `零件${index}`, specification: `7002541.00-0${index}`, quantity: 1, unit: '001', revision: 'W1', complete: true,
    }))
    const current = [...baseline].reverse().map(item => ({ ...item,
      drawingNumber: missingCodes ? '' : item.drawingNumber,
      revision: ['row-1', 'row-4'].includes(item.id!) ? 'A-W1' : 'W1',
    }))
    const wrapper = mount(BomManager, { props: {
      standard: [], nonStandard: current, electrical: [], declarations: [], pending: false, editable: true,
      versions: [{ id: 'released', projectId: 'project', kind: 'NonStandard', versionNumber: 1, label: 'N-B01', state: 'Released',
        items: baseline, createdBy: 'admin', createdAt: '2026-09-27', updatedBy: 'admin', updatedAt: '2026-09-27' }],
    } })
    await wrapper.findAll('button[role="tab"]')[2]!.trigger('click')
    const summary = wrapper.get('.pdm-bom-comparison-summary').text()
    expect(summary).toContain('新增 0')
    expect(summary).toContain('已移除 0')
    expect(summary).toContain('修改 2')
    expect(summary).toContain('已发布 2')
    wrapper.unmount()
  })

  it('classifies revision-only differences as version updates instead of modifications', async () => {
    const releasedRows: BomItem[] = [
      { id: 'part-e', sequence: 1, drawingNumber: 'STD-E', name: '仅版本变化件', quantity: 1, unit: '个', revision: 'A-W1', complete: true, source: 'Manual' },
      { id: 'part-f', sequence: 2, drawingNumber: 'STD-F', name: '内容也变化件', quantity: 1, unit: '个', revision: 'A-W1', complete: true, source: 'Manual' },
    ]
    const currentRows: BomItem[] = [
      { ...releasedRows[0], revision: 'B' },
      { ...releasedRows[1], revision: 'B', quantity: 3 },
    ]
    const wrapper = mount(BomManager, {
      props: {
        standard: currentRows, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        versions: [{
          id: 'standard-released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Released',
          items: releasedRows, createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18', releasedAt: '2026-08-18',
        }],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const summary = wrapper.get('.pdm-bom-comparison-summary').text()
    expect(summary).toContain('版本更新 1')
    expect(summary).toContain('修改 1')

    const rows = wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))
    const versionRow = rows.find(row => row.text().includes('STD-E'))!
    const modifiedRow = rows.find(row => row.text().includes('STD-F'))!
    expect(versionRow.classes()).toContain('is-release-version-updated')
    expect(versionRow.attributes('title')).toContain('版本更新（内容未变）：版本 A-W1 → B')
    expect(modifiedRow.classes()).toContain('is-release-modified')

    await wrapper.findAll('.pdm-bom-comparison-filters button').find(button => button.text() === '版本更新 1')!.trigger('click')
    const filtered = wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))
    expect(filtered).toHaveLength(1)
    expect(filtered[0]!.text()).toContain('STD-E')
  })

  it('classifies property-writeback versions as property updates instead of modifications', async () => {
    materialApi.listCadPropertyWritebackVersions.mockResolvedValue([{ documentId: 'document-1', versionId: 'version-b', revision: 'B' }])
    const releasedRows: BomItem[] = [
      { id: 'part-g', sequence: 1, drawingNumber: 'STD-G', name: '回写件', quantity: 1, unit: '个', revision: 'A-W1', complete: true, source: 'Auto', sourceDocumentId: 'document-1' },
      { id: 'part-h', sequence: 2, drawingNumber: 'STD-H', name: '真改件', quantity: 1, unit: '个', revision: 'A-W1', complete: true, source: 'Auto', sourceDocumentId: 'document-2' },
    ]
    const currentRows: BomItem[] = [
      { ...releasedRows[0], revision: 'B', remark: 'PLM回写值' },
      { ...releasedRows[1], revision: 'B', remark: 'PLM回写值' },
    ]
    const wrapper = mount(BomManager, {
      props: {
        standard: currentRows, nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        projectId: 'project', token: 'token',
        versions: [{
          id: 'standard-released', projectId: 'project', kind: 'Standard', versionNumber: 1, label: 'S-B01', state: 'Released',
          items: releasedRows, createdBy: 'admin', createdAt: '2026-08-18', updatedBy: 'admin', updatedAt: '2026-08-18', releasedAt: '2026-08-18',
        }],
      },
    })

    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await flushPromises()

    const summary = wrapper.get('.pdm-bom-comparison-summary').text()
    expect(summary).toContain('属性更新 1')
    expect(summary).toContain('修改 1')

    const rows = wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))
    const writebackRow = rows.find(row => row.text().includes('STD-G'))!
    const modifiedRow = rows.find(row => row.text().includes('STD-H'))!
    expect(writebackRow.classes()).toContain('is-release-property-updated')
    expect(writebackRow.attributes('title')).toContain('属性更新（属性回写产生，几何未变）')
    expect(modifiedRow.classes()).toContain('is-release-modified')

    await wrapper.findAll('.pdm-bom-comparison-filters button').find(button => button.text() === '属性更新 1')!.trigger('click')
    const filtered = wrapper.findAll('.pdm-bom-table tbody tr').filter(row => !row.classes().includes('is-quick-entry'))
    expect(filtered).toHaveLength(1)
    expect(filtered[0]!.text()).toContain('STD-G')
  })

  it('uses the latest published package snapshot when a long-lead release has no released BOM version', async () => {
    const publishedItem: BomItem = { id: 'long-lead-item', sequence: 1, drawingNumber: 'STD-L', name: '长交期件', quantity: 2, unit: '个', revision: 'W2', complete: true, source: 'Manual' }
    const releasePackage: ReleasePackageSummary = {
      id: 'long-lead-release', number: 'RP-LONG-001', state: '已发布', steps: [], scope: 'StandardLongLead',
      workflowVersion: 1, selectedBomItemIds: ['long-lead-item'], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [publishedItem], nonStandardBomSnapshot: [], electricalBomSnapshot: [], publishedAt: '2026-09-02T20:00:00Z',
    }
    const wrapper = mount(BomManager, {
      props: {
        standard: [publishedItem, { id: 'new-item', sequence: 2, drawingNumber: 'STD-N', name: '新物料', quantity: 1, unit: '个', revision: 'W1', complete: true, source: 'Manual' }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, releasePackages: [releasePackage], versions: [],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-comparison-summary').find('strong').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已发布 1')
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('新增 1')
    expect(wrapper.findAll('tr.is-release-unchanged')).toHaveLength(1)
    expect(wrapper.findAll('tr.is-release-added')).toHaveLength(1)
  })

  it('shows the cumulative published quantity across repeated long-lead releases', async () => {
    const currentItem: BomItem = { id: 'flat-washer-current', releaseTrackingId: 'flat-washer-current', sequence: 1, drawingNumber: '01020000056', name: '平垫', quantity: 4, unit: '个', revision: 'W2', complete: true, source: 'Manual' }
    const releasePackages: ReleasePackageSummary[] = [
      {
        id: 'long-lead-release-1', number: 'RP-LONG-001', state: '已发布', steps: [], scope: 'StandardLongLead',
        workflowVersion: 1, selectedBomItemIds: ['flat-washer-current'], createsManufacturingBaseline: false, locksDocuments: false,
        standardBomSnapshot: [{ ...currentItem, id: 'flat-washer-release-1', quantity: 1 }], nonStandardBomSnapshot: [], electricalBomSnapshot: [], publishedAt: '2026-09-01T08:00:00Z',
      },
      {
        id: 'long-lead-release-2', number: 'RP-LONG-002', state: '已发布', steps: [], scope: 'StandardLongLead',
        workflowVersion: 1, selectedBomItemIds: ['flat-washer-current'], createsManufacturingBaseline: false, locksDocuments: false,
        standardBomSnapshot: [{ ...currentItem, id: 'flat-washer-release-2', quantity: 3 }], nonStandardBomSnapshot: [], electricalBomSnapshot: [], publishedAt: '2026-09-02T08:00:00Z',
      },
    ]
    const wrapper = mount(BomManager, {
      props: {
        sourceData: [currentItem], standard: [currentItem], nonStandard: [], electrical: [], declarations: [],
        pending: false, editable: true, releasePackages, versions: [],
      },
    })

    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    expect(wrapper.get('.pdm-bom-comparison-summary').find('strong').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-comparison-summary').text()).toContain('已发布 1')
    expect(wrapper.findAll('tr.is-release-unchanged')).toHaveLength(1)
    expect(wrapper.find('tr.is-release-modified').exists()).toBe(false)
    expect(wrapper.get('.pdm-bom-quantity-reference').text()).toBe('44/4')
    expect(wrapper.get('.pdm-bom-quantity-reference').attributes('title')).toBe('已发布基线总量（含冻结倍率）：4；当前BOM单套合计：4；源数据合计：4')
  })

  it.each([true, false])('keeps related material unselected and records an explicit no-accessory review (required=%s)', async required => {
    const main: BomItem = { id: 'main-bom-1', sequence: 1, drawingNumber: 'MOTOR-1', name: '伺服电机', quantity: 2, unit: '个', revision: 'W1', complete: true, source: 'Manual' }
    const reminder: MaterialRelationCompleteness = {
      projectId: 'project', isComplete: false, mainMaterialCount: 1, incompleteGroupCount: 1,
      mainMaterials: [{
        mainBomItemId: main.id ?? '', mainMaterialCode: main.drawingNumber, mainMaterialName: main.name, mainQuantity: main.quantity,
        templateId: 'relation', revisionId: 'revision', revisionVersion: 1, isComplete: false,
        groups: [{
          groupId: 'group', groupName: '伺服控制器', isRequired: required, selectionMode: 'Single', maxSelection: 1,
          isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null,
          options: [{ id: 'option', materialId: 'controller', materialCode: 'CTRL-1', materialName: '控制器', materialKind: 'Electrical', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: true, sortOrder: 1, selectionAdvice: '适配 750W 电机', specification: 'HMI-750', brand: 'UPTON' }],
        }],
      }],
    }
    const reviewed: MaterialRelationCompleteness = {
      ...reminder, isComplete: true, incompleteGroupCount: 0,
      mainMaterials: [{ ...reminder.mainMaterials[0], isComplete: true, groups: [{ ...reminder.mainMaterials[0].groups[0], isComplete: true, status: '已确认无需', reviewDecision: 'NoAccessory', reviewReason: '仅补充主物料' }] }],
    }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue(reminder)
    materialApi.applyMaterialRelations.mockResolvedValue(reviewed)
    const wrapper = mount(BomManager, {
      props: { standard: [main], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const reviewButton = wrapper.get('.pdm-bom-relation-action')
    expect(reviewButton.text()).toBe('关联物料')
    expect(reviewButton.attributes('title')).toBe('1项待核对')
    expect(reviewButton.classes()).toContain('pdm-bom-material-code-toolbar-action')
    await reviewButton.trigger('click')
    await flushPromises()

    const drawer = wrapper.get('.pdm-material-relation-drawer')
    expect(drawer.text()).toContain('选择配件或确认无需配套')
    expect(drawer.text()).toContain('待核对')
    expect(drawer.text()).toContain('优先')
    expect(drawer.text()).toContain('适配 750W 电机')
    expect(drawer.text()).toContain('HMI-750')
    expect(drawer.text()).toContain('UPTON')
    expect(drawer.get('[aria-label="关联物料候选列表"]').findAll('th').map(cell => cell.text())).toEqual(['选择', '名称', '型号', '品牌', '选型建议', '数量'])
    expect(drawer.get('[aria-label="关联物料明细"] header').text()).toBe('关联物料明细配置 V1')
    expect((drawer.get('input[type="radio"]').element as HTMLInputElement).checked).toBe(false)
    const noAccessoryButton = drawer.findAll('button').find(button => button.text() === '无需配套')!
    expect(noAccessoryButton.classes()).toContain('pdm-material-relation-none-button')
    expect(drawer.find('input[aria-label="MOTOR-1 伺服控制器 无需配套原因"]').exists()).toBe(false)
    const reopenButton = drawer.findAll('button').find(button => button.text() === '重新核对')!
    const clearButton = drawer.findAll('button').find(button => button.text() === '清除选择')!
    expect(drawer.get('.pdm-material-relation-group-title > div').text()).toBe('伺服控制器')
    expect(reopenButton.attributes('disabled')).toBeDefined()
    expect([noAccessoryButton, reopenButton, clearButton].every(button => button.classes().includes('pdm-material-relation-group-button'))).toBe(true)
    const confirmNoAccessory = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
    const promptReason = vi.spyOn(ElMessageBox, 'prompt').mockRejectedValueOnce('cancel')
      .mockResolvedValueOnce({ action: 'confirm', value: '  仅补充主物料  ' } as never)
    await noAccessoryButton.trigger('click')
    await flushPromises()
    expect(wrapper.find('input[aria-label="MOTOR-1 伺服控制器 无需配套原因"]').exists()).toBe(false)
    expect(noAccessoryButton.attributes('disabled')).toBeUndefined()
    expect(materialApi.applyMaterialRelations).not.toHaveBeenCalled()
    await noAccessoryButton.trigger('click')
    await flushPromises()
    if (required) {
      expect(confirmNoAccessory).not.toHaveBeenCalled()
      expect(promptReason).toHaveBeenCalledWith(expect.stringContaining('伺服控制器'), '确认无需配套',
        expect.objectContaining({ inputType: 'textarea', confirmButtonText: '确认无需配套' }))
      const validate = promptReason.mock.calls[0]![2]!.inputValidator as (value: string) => string | boolean
      expect(validate('   ')).not.toBe(true)
      expect(validate('长'.repeat(201))).not.toBe(true)
      expect(validate('仅补充主物料')).toBe(true)
      expect(promptReason).toHaveBeenCalledTimes(2)
    } else {
      expect(promptReason).not.toHaveBeenCalled()
      expect(confirmNoAccessory).toHaveBeenCalledWith(expect.stringContaining('会清空当前组已选'), '二次确认',
        expect.objectContaining({ confirmButtonText: '确认无需配套', confirmButtonClass: 'pdm-danger-confirm' }))
    }
    const updatedDrawer = wrapper.get('.pdm-material-relation-drawer')
    expect(updatedDrawer.findAll('button').find(button => button.text() === '重新核对')!.classes()).toContain('pdm-material-relation-review-button')
    expect(updatedDrawer.find('input[placeholder="补充原因（选填）"]').exists()).toBe(false)
    expect(updatedDrawer.findAll('button').find(button => button.text() === '无需配套')!.attributes('disabled')).toBeDefined()
    await updatedDrawer.findAll('button').find(button => button.text() === '保存结果')!.trigger('click')
    await flushPromises()

    expect(materialApi.applyMaterialRelations).toHaveBeenCalledWith('project', [{
      mainBomItemId: 'main-bom-1', choices: [{ groupId: 'group', optionIds: [], confirmNoAccessory: true, noAccessoryReason: required ? '仅补充主物料' : null }],
    }], 'token')
    expect(reviewButton.text()).toBe('关联物料')
    expect(reviewButton.attributes('title')).toBe('已核对')
  })

  it('opens the related-material drawer for electrical BOM and scopes the lists and save payload to the current BOM', async () => {
    const standard: BomItem = { id: 'standard-main', kind: 'Standard', sequence: 1, drawingNumber: 'STD-1', name: '标准主料', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const electrical: BomItem = { id: 'electrical-main', kind: 'Electrical', sequence: 1, drawingNumber: 'ELE-1', name: '电气主料', specification: 'E-100', quantity: 2, unit: '001', revision: 'W1', complete: true }
    const unconfiguredElectrical: BomItem = { id: 'electrical-unconfigured', kind: 'Electrical', sequence: 2, drawingNumber: 'ELE-2', name: '无关联配置电气料', specification: 'E-200', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const relationResult: MaterialRelationCompleteness = {
      projectId: 'project', isComplete: false, mainMaterialCount: 2, incompleteGroupCount: 2,
      mainMaterials: [
        { mainBomItemId: 'standard-main', mainMaterialCode: 'STD-1', mainMaterialName: '标准主料', mainQuantity: 1, templateId: 'std-template', revisionId: 'std-revision', revisionVersion: 1, isComplete: false, groups: [{ groupId: 'std-group', groupName: '标准配件', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [] }] },
        { mainBomItemId: 'electrical-main', mainMaterialCode: 'ELE-1', mainMaterialName: '电气主料', mainQuantity: 2, templateId: 'ele-template', revisionId: 'ele-revision', revisionVersion: 3, isComplete: false, groups: [{ groupId: 'ele-group', groupName: '电气配件', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [{ id: 'ele-option', materialId: 'accessory', materialCode: 'ACC-1', materialName: '电气附件', materialKind: 'Electrical', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: true, sortOrder: 1 }] }] },
      ],
    }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue(relationResult)
    materialApi.applyMaterialRelations.mockResolvedValue(relationResult)
    const wrapper = mount(BomManager, { props: { standard: [standard], nonStandard: [], electrical: [electrical, unconfiguredElectrical], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token' } })
    await flushPromises()

    await wrapper.findAll('button[role="tab"]')[2].trigger('click')
    expect(wrapper.find('.pdm-bom-relation-action').exists()).toBe(false)
    await wrapper.findAll('button[role="tab"]')[3].trigger('click')
    const relationButton = wrapper.get('.pdm-bom-relation-action')
    await relationButton.trigger('click')
    await flushPromises()

    const drawer = wrapper.get('.pdm-material-relation-drawer')
    const mainPane = drawer.get('[aria-label="主物料明细"]')
    expect(mainPane.text()).toContain('ELE-1')
    expect(mainPane.text()).not.toContain('ELE-2')
    expect(mainPane.text()).not.toContain('STD-1')
    expect(mainPane.text()).toContain('只看待处理 1 / 1')
    expect(mainPane.get<HTMLInputElement>('header input[type="checkbox"]').element.checked).toBe(true)
    expect(drawer.text()).toContain('当前 BOM 共 1 条已配置主物料')
    expect(drawer.find('input[aria-label="选择关联物料 ACC-1"]').exists()).toBe(true)
    await drawer.get('input[aria-label="选择关联物料 ACC-1"]').setValue(true)
    await drawer.findAll('button').find(button => button.text() === '保存结果')!.trigger('click')
    await flushPromises()

    expect(materialApi.applyMaterialRelations).toHaveBeenCalledWith('project', [{ mainBomItemId: 'electrical-main', choices: [{ groupId: 'ele-group', optionIds: ['ele-option'], confirmNoAccessory: false, noAccessoryReason: null }] }], 'token')
  })

  it('refreshes related-material reminders after a BOM save completes', async () => {
    const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    materialApi.getMaterialRelationCompleteness
      .mockResolvedValueOnce({ projectId: 'project', isComplete: true, mainMaterialCount: 0, incompleteGroupCount: 0, mainMaterials: [] })
      .mockResolvedValue({ projectId: 'project', isComplete: false, mainMaterialCount: 1, incompleteGroupCount: 2, mainMaterials: [] })
    const wrapper = mount(BomManager, {
      props: {
        standard: [{ id: 'main', sequence: 1, drawingNumber: 'MOTOR-1', name: '电机', quantity: 1, unit: '个', revision: 'W1', complete: true }],
        nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token',
      },
    })
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    await wrapper.setProps({ pending: true })
    await wrapper.setProps({ pending: false })
    await flushPromises()

    expect(materialApi.getMaterialRelationCompleteness).toHaveBeenCalledTimes(2)
    expect(warning).toHaveBeenCalledWith('BOM已保存；另有 2 个关联物料组待核对，完成选配或确认无需配套后才能发布')
  })

  it('does not publish a stale related-material warning when a newer refresh supersedes the save check', async () => {
    const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => undefined as never)
    const main: BomItem = { id: 'main', sequence: 1, drawingNumber: 'MOTOR-1', name: '电机', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const incomplete: MaterialRelationCompleteness = {
      projectId: 'project', isComplete: false, mainMaterialCount: 1, incompleteGroupCount: 1,
      mainMaterials: [{
        mainBomItemId: 'main', mainMaterialCode: 'MOTOR-1', mainMaterialName: '电机', mainQuantity: 1,
        templateId: 'template', revisionId: 'revision', revisionVersion: 1, isComplete: false,
        groups: [{ groupId: 'group', groupName: '驱动器', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [] }],
      }],
    }
    const complete: MaterialRelationCompleteness = {
      ...incomplete, isComplete: true, incompleteGroupCount: 0,
      mainMaterials: [{ ...incomplete.mainMaterials[0], isComplete: true, groups: [{ ...incomplete.mainMaterials[0].groups[0], isComplete: true, status: '已确认无需', reviewDecision: 'NoAccessory' }] }],
    }
    materialApi.getMaterialRelationCompleteness.mockResolvedValueOnce(incomplete)
    const wrapper = mount(BomManager, { props: {
      standard: [main], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token',
    } })
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')

    let resolveSaveCheck!: (result: MaterialRelationCompleteness) => void
    let resolveLatestRefresh!: (result: MaterialRelationCompleteness) => void
    materialApi.getMaterialRelationCompleteness
      .mockReturnValueOnce(new Promise(resolve => { resolveSaveCheck = resolve }))
      .mockReturnValueOnce(new Promise(resolve => { resolveLatestRefresh = resolve }))
    await wrapper.get('.pdm-bom-save-action').trigger('click')
    await wrapper.setProps({ pending: true })
    await wrapper.setProps({ pending: false })
    await wrapper.setProps({ standard: [{ ...main, reconciliationUpdatedAt: '2026-09-17T10:00:00Z' }] })
    resolveSaveCheck(incomplete)
    await flushPromises()
    resolveLatestRefresh(complete)
    await flushPromises()

    expect(warning).not.toHaveBeenCalled()
    expect(wrapper.get('.pdm-bom-relation-action').attributes('title')).toBe('已核对')
  })

  it('套件展开子料在关联物料中仅显示一次整套主料及整套数量', async () => {
    const first: BomItem = { id: 'component-a', sequence: 1, drawingNumber: 'PART-A', name: '子料甲', quantity: 6, unit: '001', revision: 'W1', complete: true, engineeringKitReferenceId: 'kit-reference', engineeringKitCode: 'UKIT-000004' }
    const second = { ...first, id: 'component-b', sequence: 2, drawingNumber: 'PART-B', name: '子料乙', quantity: 9 }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue({ projectId: 'project', isComplete: true, mainMaterialCount: 1, incompleteGroupCount: 0, mainMaterials: [{ mainBomItemId: 'kit-reference', mainMaterialCode: 'UKIT-000004', mainMaterialName: 'HMI组件', mainQuantity: 3, templateId: 'template', revisionId: 'revision', revisionVersion: 1, isComplete: true, groups: [] }] })
    const wrapper = mount(BomManager, { props: { standard: [first, second], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises(); await wrapper.findAll('button[role="tab"]')[1]!.trigger('click'); await wrapper.get('.pdm-bom-relation-action').trigger('click'); await flushPromises()
    const table = wrapper.element.querySelector('.pdm-material-relation-main-table')!
    expect(table).not.toBeNull(); expect(table.querySelectorAll('tbody tr')).toHaveLength(1)
    expect(table.textContent).toContain('UKIT-000004'); expect(table.textContent).toContain('HMI组件')
    expect(table.querySelector('tbody tr td:nth-child(5)')?.textContent).toContain('3')
    wrapper.unmount()
  })

  it('invalidates the green relation button when BOM props change and ignores stale requests', async () => {
    const main: BomItem = { id: 'main', sequence: 1, drawingNumber: 'MOTOR-1', name: '电机', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const completeMain: MaterialRelationCompleteness['mainMaterials'][number] = { mainBomItemId: 'main', mainMaterialCode: 'MOTOR-1', mainMaterialName: '电机', mainQuantity: 1, templateId: 'template', revisionId: 'revision', revisionVersion: 1, isComplete: true, groups: [] }
    const incompleteMain: MaterialRelationCompleteness['mainMaterials'][number] = {
      ...completeMain, isComplete: false,
      groups: [{ groupId: 'group', groupName: '驱动器', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [] }],
    }
    const complete: MaterialRelationCompleteness = { projectId: 'project', isComplete: true, mainMaterialCount: 1, incompleteGroupCount: 0, mainMaterials: [completeMain] }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue(complete)
    const wrapper = mount(BomManager, { props: { standard: [main], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token' } })
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    const button = wrapper.get('.pdm-bom-relation-action')
    expect(button.classes()).toContain('is-complete')
    let resolveStale!: (result: MaterialRelationCompleteness) => void
    materialApi.getMaterialRelationCompleteness.mockReturnValueOnce(new Promise(resolve => { resolveStale = resolve }))
    await wrapper.setProps({ standard: [{ ...main, quantity: 2 }] })
    expect(button.classes()).toContain('is-warning')
    materialApi.getMaterialRelationCompleteness.mockResolvedValueOnce({ ...complete, isComplete: false, incompleteGroupCount: 1, mainMaterials: [incompleteMain] })
    await wrapper.setProps({ standard: [{ ...main, quantity: 3 }] })
    await flushPromises()
    resolveStale(complete)
    await flushPromises()
    expect(button.classes()).toContain('is-warning')
    expect(button.attributes('title')).toBe('1项待核对')
    expect(wrapper.findAll('button').find(item => item.text() === '核对料号')!.classes()).toContain('pdm-bom-code-check-action')
  })

  it('shows orange immediately for unsaved BOM edits', async () => {
    materialApi.getMaterialRelationCompleteness.mockResolvedValue({ projectId: 'project', isComplete: true, mainMaterialCount: 1, incompleteGroupCount: 0, mainMaterials: [] })
    const wrapper = mount(BomManager, { props: {
      standard: [{ id: 'main', sequence: 1, drawingNumber: 'MOTOR', name: '电机', quantity: 1, unit: '个', revision: 'W1', complete: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token',
    } })
    await flushPromises()
    await wrapper.findAll('button[role="tab"]')[1].trigger('click')
    expect(wrapper.get('.pdm-bom-relation-action').classes()).toContain('is-complete')
    await wrapper.get('button[aria-label="编辑数量"]').trigger('click')
    await wrapper.get('input[aria-label="内联编辑数量"]').setValue('2')
    await wrapper.get('input[aria-label="内联编辑数量"]').trigger('keydown', { key: 'Enter' })
    expect(wrapper.get('.pdm-bom-relation-action').classes()).toContain('is-warning')
    expect(wrapper.get('.pdm-bom-relation-action').attributes('title')).toBe('BOM已修改，请保存后重新核对')
    expect(wrapper.emitted('save')).toBeUndefined()
  })

  it('blocks release submission and identifies each unhandled main material and group', async () => {
    const alert = vi.spyOn(ElMessageBox, 'alert').mockResolvedValue('confirm' as never)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const releasePackage: ReleasePackageSummary = {
      id: 'release-draft', number: 'RP-001', state: '草稿', scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: true, locksDocuments: true,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
    }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue({
      projectId: 'project', isComplete: false, mainMaterialCount: 2, incompleteGroupCount: 2,
      mainMaterials: ['1', '2'].map(id => ({ mainBomItemId: id, bomSequence: Number(id), mainMaterialCode: `MOTOR-${id}`, mainMaterialName: `电机${id}`, mainQuantity: 1, templateId: 'relation', revisionId: 'revision', revisionVersion: 1, isComplete: false,
        groups: [{ groupId: `group-${id}`, groupName: `控制器${id}`, isRequired: false, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [] }] })),
    })
    const wrapper = mount(BomManager, {
      props: {
        standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
        projectId: 'project', token: 'token', canManageRelease: true, canManageMechanicalRelease: true, releasePackages: [releasePackage], requestedReleasePackageId: 'release-draft',
      },
    })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '提交审批')!.trigger('click')
    await flushPromises()

    expect(alert).toHaveBeenCalledWith(expect.stringContaining('2 个关联物料组未处理'), '关联物料未处理，不能发布', expect.objectContaining({ confirmButtonText: '知道了' }))
    const message = String(alert.mock.calls[0]![0])
    expect(message).toContain('第1行 MOTOR-1 电机1 / 控制器1')
    expect(message).toContain('第2行 MOTOR-2 电机2 / 控制器2')
    expect(confirm).not.toHaveBeenCalled()
    expect(wrapper.emitted('releaseSubmit')).toBeUndefined()
    wrapper.unmount()
  })

  it.each(['Selected', 'NoAccessory', 'ReadFailed'] as const)('release relation preflight handles %s without a bypass confirmation', async mode => {
    const error = vi.spyOn(ElMessage, 'error').mockImplementation(() => undefined as never)
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const result: MaterialRelationCompleteness = { projectId: 'project', isComplete: true, mainMaterialCount: 1, incompleteGroupCount: 0,
      mainMaterials: [{ mainBomItemId: 'main', mainMaterialCode: 'MOTOR', mainMaterialName: '电机', mainQuantity: 1, templateId: 'template', revisionId: 'revision', revisionVersion: 1, isComplete: true,
        groups: [{ groupId: 'group', groupName: '控制器', isRequired: false, selectionMode: 'Single', maxSelection: 1, isComplete: true, status: mode === 'Selected' ? '已选配' : '已确认无需', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: mode === 'Selected' ? ['option'] : [], reviewDecision: mode === 'Selected' ? 'Selected' : 'NoAccessory', options: [] }] }] }
    materialApi.getMaterialRelationCompleteness.mockResolvedValue(result)
    const releasePackage: ReleasePackageSummary = { id: 'release-draft', number: 'RP-001', state: '草稿', scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: true, locksDocuments: true, standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [] }
    const wrapper = mount(BomManager, { props: { standard: [], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      projectId: 'project', token: 'token', canManageRelease: true, canManageMechanicalRelease: true, releasePackages: [releasePackage], requestedReleasePackageId: releasePackage.id } })
    await flushPromises()
    if (mode === 'ReadFailed') materialApi.getMaterialRelationCompleteness.mockRejectedValueOnce(new Error('Failed to fetch'))
    await wrapper.findAll('button').find(button => button.text() === '提交审批')!.trigger('click')
    await flushPromises()
    expect(confirm).not.toHaveBeenCalled()
    if (mode === 'ReadFailed') {
      expect(wrapper.emitted('releaseSubmit')).toBeUndefined()
      expect(error).toHaveBeenCalledWith(expect.stringContaining('已阻止提交审批'))
    } else expect(wrapper.emitted('releaseSubmit')).toEqual([[releasePackage.id]])
    wrapper.unmount()
  })

  it.each(['outside', 'kit', 'accessory'] as const)('uses the release-scoped relation response for %s references', async mode => {
    const kit = mode === 'kit'
    const alert = vi.spyOn(ElMessageBox, 'alert').mockResolvedValue('confirm' as never)
    materialApi.getMaterialRelationCompleteness.mockResolvedValue({ projectId: 'project', isComplete: false, mainMaterialCount: 1, incompleteGroupCount: 1,
      mainMaterials: [{ mainBomItemId: kit ? 'kit-reference' : 'outside-release', mainMaterialCode: 'REL-MAIN', mainMaterialName: '关联主料', mainQuantity: 1, templateId: 'template', revisionId: 'revision', revisionVersion: 1, isComplete: false,
        groups: [{ groupId: 'group', groupName: '控制器', isRequired: false, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [] }] }] })
    const release: ReleasePackageSummary = { id: 'release-scope', number: 'RP-SCOPE', state: '草稿', scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: ['selected'], createsManufacturingBaseline: true, locksDocuments: false, standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [] }
    const wrapper = mount(BomManager, { props: { standard: [{ id: 'selected', kind: 'Standard', sequence: 1, drawingNumber: 'COMPONENT', name: '子料', quantity: 1, unit: '001', revision: 'W1', complete: true, engineeringKitReferenceId: kit ? 'kit-reference' : undefined }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true, projectId: 'project', token: 'token', canManageRelease: true, canManageMechanicalRelease: true,
      releasePackages: [release], requestedReleasePackageId: release.id } })
    await flushPromises()
    if (mode === 'outside') materialApi.getMaterialRelationCompleteness.mockResolvedValueOnce({ projectId: 'project', isComplete: true, mainMaterialCount: 0, incompleteGroupCount: 0, mainMaterials: [] })
    await wrapper.findAll('button').find(button => button.text() === '提交审批')!.trigger('click')
    await flushPromises()
    expect(materialApi.getMaterialRelationCompleteness).toHaveBeenCalledWith('project', 'token', release.id)
    if (mode !== 'outside') { expect(alert).toHaveBeenCalled(); expect(wrapper.emitted('releaseSubmit')).toBeUndefined() }
    else { expect(alert).not.toHaveBeenCalled(); expect(wrapper.emitted('releaseSubmit')).toEqual([[release.id]]) }
    wrapper.unmount()
  })
})


it('配套行紧跟主料，共用配件分别归属，套件二级折叠不改变保存数量', async () => {
  const base: BomItem = {sequence:1,drawingNumber:'MAIN-A',name:'主料甲',quantity:2,unit:'001',revision:'W1',complete:true}
  const items: BomItem[] = [ {...base,id:'main-a'}, {...base,id:'main-b',sequence:2,drawingNumber:'MAIN-B',name:'主料乙'},
    {...base,id:'acc-a',sequence:3,drawingNumber:'SHARED',name:'配件甲',source:'MaterialRelation',relationMainBomItemId:'main-a'},
    {...base,id:'acc-b',sequence:4,drawingNumber:'SHARED',name:'配件乙',quantity:3,source:'MaterialRelation',relationMainBomItemId:'main-b'},
    {...base,id:'manual',sequence:5,drawingNumber:'SHARED',name:'手动物料',quantity:5},
    {...base,id:'kit-a',sequence:6,drawingNumber:'KIT-A',source:'EngineeringKit',engineeringKitReferenceId:'kit',engineeringKitCode:'UKIT-001',engineeringKitVersionNumber:2},
    {...base,id:'kit-b',sequence:7,drawingNumber:'KIT-B',source:'EngineeringKit',engineeringKitReferenceId:'kit',engineeringKitCode:'UKIT-001',engineeringKitVersionNumber:2} ]
  const wrapper=mount(BomManager,{props:{standard:items,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,requestedBomKind:'Standard'}})
  await flushPromises()
  expect(wrapper.findAll('.pdm-bom-relation-group')).toHaveLength(2)
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(0)
  await wrapper.get('button[aria-label="展开配套 MAIN-A"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(1)
  expect(wrapper.get('tr.is-group-child').text()).toContain('SHARED')
  await wrapper.get('button[aria-label="展开配套 MAIN-B"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(2)
  await wrapper.get('button[aria-label="展开套件 UKIT-001"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(4)
  await wrapper.get('button[aria-label="折叠配套 MAIN-A"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(3)
  await wrapper.get('button[aria-label="折叠套件 UKIT-001"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(1)
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  expect(saved).toHaveLength(7)
  expect(saved.reduce((sum,row)=>sum+row.quantity,0)).toBe(18)
  expect(saved.find(row=>row.id==='acc-a')?.relationMainBomItemId).toBe('main-a')
  expect(saved.find(row=>row.id==='acc-b')?.relationMainBomItemId).toBe('main-b')
  wrapper.unmount()
})

it('重复添加跨页物料后定位并高亮原行，数量累加且不吸收套件和关联来源', async () => {
  const items: BomItem[]=Array.from({length:65},(_,i)=>({id:`item-${i}`,sequence:i+1,drawingNumber:`CODE-${i}`,name:`物料${i}`,quantity:2,unit:'001',revision:'W1',complete:true}))
  materialApi.matchApprovedMaterials.mockResolvedValue([{id:'master',materialCode:'CODE-0',name:'物料0',unitCode:'001',kind:'Standard',approvalStatus:'Approved'}])
  const wrapper=mount(BomManager,{props:{standard:items,nonStandard:[],electrical:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  await wrapper.get('button[aria-label="BOM明细下一页"]').trigger('click')
  const input=wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
  await input.setValue('CODE-0'); await input.trigger('blur'); await flushPromises()
  const target=wrapper.get('tr.is-inserted-row')
  expect(target.text()).toContain('CODE-0')
  expect(wrapper.get('.pdm-bom-pagination').text()).toContain('1 / 2')
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  expect(saved).toHaveLength(65)
  expect(saved[0].quantity).toBe(3)
  expect(items[0].quantity).toBe(2)
  wrapper.unmount()
})

it('跨分类配套显示只读主料分组，折叠不混入实际BOM行', async () => {
  const main: BomItem={id:'external-main',sequence:1,drawingNumber:'MOTOR',name:'标准电机',quantity:1,unit:'001',revision:'W1',complete:true}
  const accessory: BomItem={...main,id:'external-accessory',drawingNumber:'DRIVE',name:'电气驱动器',source:'MaterialRelation',relationMainBomItemId:main.id}
  const wrapper=mount(BomManager,{props:{standard:[main],electrical:[accessory],nonStandard:[],declarations:[],pending:false,editable:true,requestedBomKind:'Electrical'}})
  await flushPromises()
  expect(wrapper.get('.pdm-bom-relation-group').text()).toContain('MOTOR')
  expect(wrapper.get('.pdm-bom-relation-group').text()).toContain('标准电机')
  expect(wrapper.get('.pdm-bom-relation-group').text()).toContain('主物料在其他分类')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(0)
  await wrapper.get('button[aria-label="展开配套 MOTOR"]').trigger('click')
  expect(wrapper.findAll('tr.is-group-child')).toHaveLength(1)
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  expect(wrapper.emitted('save')![0]![1]).toHaveLength(1)
  wrapper.unmount()
})

it('保存重复物料后，迟到的料品匹配不得重新留下未保存修改', async () => {
  let finish!: (value: unknown[])=>void
  materialApi.matchApprovedMaterials.mockImplementationOnce(()=>new Promise(resolve=>{finish=resolve}))
  const item: BomItem={id:'persisted',summaryItemIds:['persisted'],summaryFingerprint:'f',sequence:1,drawingNumber:'LATE',name:'原物料',quantity:2,unit:'001',revision:'W1',complete:true}
  const wrapper=mount(BomManager,{props:{standard:[item],electrical:[],nonStandard:[],declarations:[],pending:false,editable:true,token:'token',projectId:'project',requestedBomKind:'Standard'}})
  await flushPromises()
  const input=wrapper.get('tr.is-quick-entry input[aria-label="物料编码"]')
  await input.setValue('LATE'); await input.trigger('blur')
  await wrapper.get('.pdm-bom-save-action').trigger('click')
  const saved=wrapper.emitted('save')![0]![1] as BomItem[]
  await wrapper.setProps({standard:saved})
  finish([{id:'late-master',materialCode:'LATE',name:'迟到名称',kind:'Standard',unitCode:'001',approvalStatus:'Approved'}])
  await flushPromises()
  expect(wrapper.emitted('dirtyChange')!.at(-1)).toEqual([false])
  expect(wrapper.text()).not.toContain('迟到名称')
  wrapper.unmount()
})

it.each([
  [['drawingNumber', 'dataStatus'], ['dataStatus', 'drawingNumber', 'issue'], ['状态', '物料编码']],
  [['drawingNumber', 'issue'], ['drawingNumber', 'issue', 'dataStatus'], ['物料编码', '状态']],
  [['drawingNumber', 'issue', 'dataStatus'], ['dataStatus', 'drawingNumber', 'issue'], ['状态', '物料编码']],
  [['drawingNumber'], ['dataStatus', 'drawingNumber', 'issue'], ['物料编码']],
] as const)('restores legacy BOM status column settings %j', async (visible, order, expected) => {
  const key = 'upton-plm:bom-columns:bom-status-migration:Standard'
  window.localStorage.setItem(key, JSON.stringify({ visible, order, standardFiles: true }))
  const wrapper = mount(BomManager, {
    props: { standard: [], nonStandard: [], electrical: [], pending: false, declarations: [],
      requestedBomKind: 'Standard', username: 'bom-status-migration' },
  })
  await flushPromises()
  const headers = wrapper.findAll('.pdm-bom-table thead th').map(header => header.text()).filter(label => label !== '' && label !== '序号')
  expect(headers).toEqual(expected)
  wrapper.unmount()
  window.localStorage.removeItem(key)
})
