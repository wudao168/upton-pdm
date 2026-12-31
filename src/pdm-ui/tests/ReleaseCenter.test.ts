import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { computed, ref } from 'vue'
import { projectCenterAccessKey, projectCenterSchema } from '../src/projectCenterAccess'
import { describe, expect, it, vi } from 'vitest'
import ReleaseCenter from '../src/components/ReleaseCenter.vue'
import MobileApproval from '../src/components/MobileApproval.vue'
import * as api from '../src/api'
import { progress } from './reviewProgressFixture'
import type { BomItem, CreateReleasePackageInput, DrawingReviewCandidate, ReleasePackageSummary } from '../src/types'

function chooseReleaseType(wrapper: Pick<VueWrapper, 'get'>, scope: string) {
  return wrapper.get(`.release-mode-options button[value="${scope}"]`).trigger('click')
}

function fillPackageDate(wrapper: Pick<VueWrapper, 'get'>, value = '2026-11-12') {
  return wrapper.get('input[aria-label="整包需求日期"]').setValue(value)
}

describe('ReleaseCenter', () => {
  it('电气专属任务即使兼具通用签批，也只引导到我的待办，不能在旧入口签批、转交或代批', () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'electrical-review', number: 'ELE-001', state: '审批中', scope: 'ElectricalFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [{ id:'approval-1',stage:'主管审批',assignee:'engineer',status:'current',detail:'待处理',
        participants:{ members:['engineer'], requireAll:false, signatures:[],
          electricalApproval:{submitter:'other',selfReviewRoleCodes:['engineer'],peerReview:true} } }],
    }
    const wrapper=mount(ReleaseCenter,{props:{releasePackage, username:'engineer', pending:false, progress:0, error:'', canManage:false, canDecide:true, canEmergencyDecide:true}})
    expect(wrapper.text()).toContain('我的待办')
    expect(wrapper.find('.pdm-decision-box').exists()).toBe(false)
    expect(wrapper.findAll('button').map(b => b.text())).not.toContain('转交')
    wrapper.unmount()
  })
  it.each(['NonStandardLongLead', 'NonStandardWithDrawing'] as const)('新建%s按模型配置汇总空料号结构实例', async scope => {
    const base: BomItem = { id:'same-0',kind:'NonStandard',sequence:1,drawingNumber:'',name:'70006186.01.05-01',specification:'70006186.01.05-01',quantity:1,unit:'个',revision:'W1',complete:true,sourceDocumentId:'same-model',sourceConfiguration:'默认' }
    const repeated = Array.from({length:4},(_,index)=>({...base,id:`same-${index}`,sequence:index+1,sourceInstancePath:`root/instance-${index}`}))
    const items = [...repeated,{...base,id:'other-model',sourceDocumentId:'other-model'}, {...base,id:'other-config',sourceConfiguration:'备用'}, {...base,id:'manual-a',sourceDocumentId:undefined}, {...base,id:'manual-b',sourceDocumentId:undefined}]
    const wrapper=mount(ReleaseCenter,{props:{releasePackage:null,releaseItems:items,allowedScopes:[scope],preferredScope:scope,username:'engineer',pending:false,progress:0,error:'',canManage:true,canDecide:false,
      drawingReviewCandidates:items.map<DrawingReviewCandidate>(item=>({candidateId:item.id!,bomItemId:item.id,modelDocumentId:item.sourceDocumentId,drawingDocumentId:`drawing-${item.sourceDocumentId??item.id}`,drawingNumber:item.name,name:item.name,bomKinds:['NonStandard'],modelRevision:'W1',state:'ApprovedCurrent',selectable:false}))}})
    await chooseReleaseType(wrapper, scope)
    const rows=wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows).toHaveLength(5)
    expect(rows[0]!.findAll('td')[6]!.text()).toBe('4')
    if(scope==='NonStandardLongLead'){
      await rows[0]!.get('input[type="checkbox"]').setValue(true)
      await rows[0]!.get('input[type="number"]').setValue(3)
      await fillPackageDate(wrapper)
      await wrapper.get('form').trigger('submit')
      const input=wrapper.emitted<CreateReleasePackageInput[]>('create')![0]![0]!
      expect(input.selectedBomItemQuantities).toEqual({'same-0':1,'same-1':1,'same-2':1})
      expect(input.selectedBomItemIds).toEqual(['same-0','same-1','same-2'])
    }
    wrapper.unmount()
  })

  it('空料号长交期汇总扣除此前发布量，保留实际结构位置和剩余上限', async () => {
    const base: BomItem={id:'row-1',kind:'NonStandard',sequence:1,drawingNumber:'',name:'空料号零件',specification:'MODEL',quantity:1,unit:'个',revision:'W1',complete:true,sourceDocumentId:'model',sourceConfiguration:'默认'}
    const items=[base,{...base,id:'row-2',sequence:2},{...base,id:'row-3',sequence:3}]
    const wrapper=mount(ReleaseCenter,{props:{releasePackage:null,releaseItems:items,longLeadPublishedItems:[{...base,id:'old-row',quantity:1}],allowedScopes:['NonStandardLongLead'],preferredScope:'NonStandardLongLead',username:'engineer',pending:false,progress:0,error:'',canManage:true,canDecide:false,
      drawingReviewCandidates:[{candidateId:'candidate',modelDocumentId:'model',drawingDocumentId:'drawing',drawingNumber:'MODEL',name:'空料号零件',bomKinds:['NonStandard'],modelRevision:'W1',state:'ApprovedCurrent',selectable:false}]}})
    await chooseReleaseType(wrapper, 'NonStandardLongLead')
    const rows=wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0]!.findAll('td')[6]!.text()).toBe('2')
    await rows[0]!.get('input[type="checkbox"]').setValue(true)
    const quantity=rows[0]!.get('input[type="number"]')
    expect(quantity.attributes('max')).toBe('2')
    expect((quantity.element as HTMLInputElement).value).toBe('2')
    wrapper.unmount()
  })
  it('装配图的引用零件不进入正式发布选择，有独立工程图的零件仍可发布', async () => {
    const models=['assembly','reference','part'];
    const rows: BomItem[]=models.map((model,index)=>({id:model,kind:'NonStandard',sequence:index+1,drawingNumber:model,name:model,quantity:1,unit:'件',revision:'W1',complete:true,sourceDocumentId:model}));
    const wrapper=mount(ReleaseCenter,{props:{releasePackage:null,releaseItems:rows,allowedScopes:['NonStandardWithDrawing'],preferredScope:'NonStandardWithDrawing',username:'engineer',pending:false,progress:0,error:'',canManage:true,canDecide:false,
      drawingReviewCandidates:models.map<DrawingReviewCandidate>(model=>({candidateId:model,bomItemId:model,modelDocumentId:model,drawingDocumentId:model==='reference'?null:`drawing-${model}`,drawingNumber:model,name:model,bomKinds:['NonStandard'],modelRevision:'W1',state:model==='reference'?'Unavailable':'ApprovedCurrent',selectable:false,isReferenceOnly:model==='reference'}))}});
    await chooseReleaseType(wrapper, 'NonStandardWithDrawing')
    const choices=wrapper.findAll('input[aria-label^="本次发布物料"]');
    expect(choices).toHaveLength(2);
    expect(choices.map(item=>item.attributes('aria-label')).join(' ')).not.toContain('reference');
    wrapper.unmount();
  })
  it('发布明细仍按料号汇总，不按配套主料或套件层级拆行', () => {
    const item: BomItem={id:'owner-a',kind:'Standard',sequence:1,drawingNumber:'SHARED',name:'共用配件',quantity:2,unit:'001',revision:'W1',complete:true,relationMainBomItemId:'main-a'}
    const items=[item,{...item,id:'owner-b',sequence:2,quantity:3,relationMainBomItemId:'main-b'},
      {...item,id:'kit-owner',sequence:3,quantity:4,relationMainBomItemId:undefined,engineeringKitReferenceId:'kit-ref',engineeringKitCode:'UKIT-QA'}]
    const wrapper=mount(ReleaseCenter,{props:{releasePackage:{...publishedFormal('StandardFormal'),standardBomSnapshot:items},username:'admin',pending:false,progress:0,error:'',canManage:true,canDecide:false}})
    const rows=wrapper.findAll('.pdm-release-frozen-table tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0].text()).toContain('SHARED')
    expect(rows[0].findAll('td').map(cell=>cell.text())).toContain('9')
    expect(wrapper.findAll('.pdm-bom-kit-group')).toHaveLength(0)
    wrapper.unmount()
  })

  it('已发布标准件版本列显示本次冻结的BOM发布版本', () => {
    const item: BomItem = { id: 'standard-version', kind: 'Standard', sequence: 1, drawingNumber: '01021000223', name: '折弯钣金', specification: '7000-001', brand: '国优', quantity: 1, unit: '001', revision: 'W1', sourceDocumentId: 'standard-model', displayRevision: '未发布', complete: true }
    const release = { ...publishedFormal('StandardSupplement'), standardBomRevision: 'S-P700016-2-B04', standardBomSnapshot: [item], versionBindings: [] }
    const wrapper = mount(ReleaseCenter, { props: { releasePackage: release, username: 'admin', pending: false, progress: 0, error: '', canManage: true, canDecide: false } })
    const cell = wrapper.get('.pdm-release-frozen-table tbody tr').findAll('td')[4]!
    expect(cell.text()).toBe('S-P700016-2-V04')
    expect(cell.attributes('title')).toContain('标准件BOM发布版本')
    expect(cell.text()).not.toContain('未发布')
    wrapper.unmount()
  })
  it('发布记录显示整包日期和汇总物料的逐项交付要求，旧记录显示未设置', async () => {
    const item: BomItem = { id: 'delivery-a', kind: 'Standard', sequence: 1, drawingNumber: 'STD-DATE', name: '接头', quantity: 1, unit: '个', revision: 'A', complete: true }
    const release = { ...publishedFormal('StandardFormal'), drawingRequiredOn: '2026-11-02', standardBomSnapshot: [item, { ...item, id: 'delivery-b' }],
      bomItemDeliveryOverrides: { 'delivery-b': { priority: 'Urgent' as const, requiredOn: '2026-10-30' } } }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: release } })
    const information = wrapper.get('[aria-label="发布包信息"]')
    expect(information.get('.release-delivery-date input').element).toMatchObject({ value: '2026-11-02', disabled: true })
    expect(wrapper.get('.pdm-release-delivery').text()).toBe('普通 · 2026-11-02；紧急 · 2026-10-30')
    await wrapper.setProps({ releasePackage: { ...release, standardBomSnapshot: [{ ...item, quantity: 2, summaryItemIds: ['delivery-a', 'delivery-b'] }] } })
    expect(wrapper.get('.pdm-release-delivery').text()).toBe('普通 · 2026-11-02；紧急 · 2026-10-30')
    await wrapper.setProps({ releasePackage: { ...release, drawingRequiredOn: null, bomItemDeliveryOverrides: {} } })
    expect(information.get('.release-delivery-date input').attributes('placeholder')).toBe('未设置')
    expect(wrapper.get('.pdm-release-delivery').text()).toBe('普通 · 未设置')
    wrapper.unmount()
  })
  it('全选和取消全选保留已单独确认的删除项，筛选不改变提交内容', async () => {
    const removed: BomItem = { id: 'removed', kind: 'Standard', sequence: 1, drawingNumber: 'REMOVE-1', name: '待删除项', specification: 'M5', brand: '国优', quantity: 1, unit: '个', revision: 'A', complete: true }
    const wrapper = mount(ReleaseCenter, { props: { releasePackage: null, username: 'admin', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement', releaseItems: [{...removed, id:'added',drawingNumber:'ADD-2',name:'新增项'}], previousVersionItems: [removed], releasePackages: [publishedFormal('StandardFormal')] } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    await flushPromises()
    const all = wrapper.get('input[aria-label="全选可发布变更"]')
    const selection = wrapper.get('input[aria-label="本次纳入 REMOVE-1"]')
    await all.setValue(false)
    await selection.setValue(true)
    const before=(selection.element as HTMLInputElement).checked
    await all.setValue(true)
    const after=(selection.element as HTMLInputElement).checked
    await all.setValue(false)
    expect((selection.element as HTMLInputElement).checked).toBe(true)
    await all.setValue(true)
    const filter = wrapper.findAll('button').find(b => b.text()==='删除 1')!
    await filter.trigger('click')
    expect(wrapper.find('input[aria-label="本次纳入 ADD-2"]').exists()).toBe(false)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({selectedBomItemIds:['added'],confirmedRemovedBomItemIds:['removed']})
    expect(before).toBe(true)
    expect(after).toBe(true)
    wrapper.unmount()
  })
  it('requires an explicit deletion choice and never expands an empty selection to the whole BOM', async () => {
    const removed: BomItem = { id: 'removed', kind: 'Standard', sequence: 1, drawingNumber: 'REMOVE-1', name: '待删除项', specification: 'M5', brand: '国优', quantity: 1, unit: '个', revision: 'A', complete: true }
    const wrapper = mount(ReleaseCenter, { props: { releasePackage: null, username: 'admin', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement', releaseItems: [], previousVersionItems: [removed], releasePackages: [publishedFormal('StandardFormal')] } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')
    const selection = wrapper.get('input[aria-label="本次纳入 REMOVE-1"]')
    expect((selection.element as HTMLInputElement).checked).toBe(false)
    await selection.setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: [], confirmedRemovedBomItemIds: ['removed'] })
    wrapper.unmount()
  })
  it('同一原图同版可一同增补，取消原件后只提交新物料的标识', async () => {
    const source: BomItem = { id: 'source', kind: 'NonStandard', sequence: 1, quantity: 1, unit: '001',
      drawingNumber: 'NS-01', name: '板', specification: '板-01', material: '钢', complete: true,
      sourceDocumentId: 'model', revision: 'A' }
    const copy: BomItem = { ...source, sequence: 2, id: 'copy', copiedFromBomItemId: 'source', source: 'MaterialCopy',
      drawingNumber: '', material: '铝', surfaceTreatment: '阳极氧化', heatTreatment: '无' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, releaseItems: [{ ...source, quantity: 3 }, copy],
      previousVersionItems: [source], changeReasonTypes: ['物料问题 / 交期不满足'], allowedScopes: ['NonStandardSupplement'],
      preferredScope: 'NonStandardSupplement', releasePackages: [publishedFormal('NonStandardWithDrawing')],
      drawingReviewCandidates: [{ candidateId: 'drawing', bomItemId: 'source', modelDocumentId: 'model', drawingDocumentId: 'drawing',
        drawingNumber: 'NS-01', name: '板', modelRevision: 'A', bomKinds: ['NonStandard'], state: 'ApprovedCurrent',
        selectable: false, hasUnreleasedDrawingChanges: false }] } })
    await chooseReleaseType(wrapper, 'NonStandardSupplement')
    try {
      expect(wrapper.text()).not.toContain('分包提交')
      expect(wrapper.text()).toContain('表面处理 阳极氧化')
      await wrapper.get('input[aria-label="变更原因 物料问题 / 交期不满足"]').setValue(true)
      await fillPackageDate(wrapper)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['source', 'copy'] })
      await wrapper.get('input[aria-label="本次纳入 NS-01"]').setValue(false)
      expect(wrapper.text()).not.toContain('分包提交')
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[1]?.[0]).toMatchObject({ selectedBomItemIds: ['copy'] })
    } finally { wrapper.unmount() }
  })
  it('does not reselect twenty formally promoted items when only one item is new', async () => {
    const previous: BomItem[] = Array.from({ length: 20 }, (_, i) => ({ id: `old-${i}`, kind: 'NonStandard', sequence: i + 1,
      drawingNumber: `CODE-${i}`, name: `已发布${i}`, specification: `MODEL-${i}`, quantity: 1, unit: '个', revision: 'W1', complete: true }))
    const added: BomItem = { ...previous[0]!, id: 'new', drawingNumber: '', name: '圆柱', specification: 'TSST.01-02' }
    const current = [...previous.map(item => ({ ...item, revision: 'A' })), added]
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, releaseItems: current, previousVersionItems: previous,
      changeReasonTypes: ['物料问题 / 交期不满足', '物料问题 / custom-stock'], changeReasonLabels: { '物料问题 / 交期不满足': '库存交期不足', '物料问题 / custom-stock': '临时库存替代' }, allowedScopes: ['NonStandardSupplement'], preferredScope: 'NonStandardSupplement', releasePackages: [publishedFormal('NonStandardWithDrawing')],
      drawingReviewCandidates: current.map(item => ({ candidateId: item.id!, bomItemId: item.id, drawingDocumentId: `drawing-${item.id}`,
        drawingNumber: item.specification!, name: item.name, modelRevision: item.revision, bomKinds: ['NonStandard' as const], state: 'ApprovedCurrent' as const, selectable: false, hasUnreleasedDrawingChanges: false })) } })
    await chooseReleaseType(wrapper, 'NonStandardSupplement')
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['新增'])
    expect(wrapper.findAll('.release-detail-picker tbody input[type="checkbox"]')).toHaveLength(1)
    expect(wrapper.get('input[aria-label="变更原因 物料问题 / 交期不满足"]').element.closest('label')?.textContent).toContain('库存交期不足')
    await wrapper.get('input[aria-label="变更原因 物料问题 / 交期不满足"]').setValue(true)
    await wrapper.get('input[aria-label="变更原因 物料问题 / custom-stock"]').setValue(true)
    expect(wrapper.get('.release-change-reason-summary').text()).toContain('临时库存替代')
    expect(wrapper.get('.release-change-reason-summary').text()).not.toContain('custom-stock')
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['new'] })
    await wrapper.setProps({ releasePackage: { ...publishedFormal('NonStandardWithDrawing'), scope: 'NonStandardSupplement', nonStandardBomSnapshot: current } })
    const rows = wrapper.findAll('.pdm-release-frozen-table tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0]!.text()).toContain('圆柱')
    expect(wrapper.text()).not.toContain('版本：W1 → A')
    wrapper.unmount()
  })
  it('草稿汇总同一来源的空料号垫块，保留不同零件', () => {
    const spacer: BomItem = { id: 'spacer-1', sourceDocumentId: 'spacer-model', sourceConfiguration: '默认', kind: 'NonStandard',
      sequence: 1, drawingNumber: '', name: '垫块', specification: 'P700022.10.00-05', quantity: 1, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, previousVersionItems: [], releasePackage: {
      ...publishedFormal('NonStandardWithDrawing'), scope: 'NonStandardSupplement', nonStandardBomSnapshot: [spacer,
        { ...spacer, id: 'spacer-2' }, { ...spacer, id: 'other', sourceDocumentId: 'other-model', name: '背板' }] } } })
    const rows = wrapper.findAll('.pdm-release-frozen-table tbody tr')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.get('.pdm-frozen-item-name summary span').text()).toBe('垫块')
    expect(rows[0]!.get('.release-target').text()).toBe('2')
    wrapper.unmount()
  })
  it('空料号独立选择，默认及全选仅纳入审批完成的三项', async () => {
    const items: BomItem[] = Array.from({ length: 8 }, (_, i) => ({ id: `part-${i}`, kind: 'NonStandard', sequence: i + 1,
      drawingNumber: '', name: `零件${i}`, specification: `MODEL-${i}`, quantity: 1, unit: '个', revision: 'W1', complete: true }))
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, releaseItems: items,
      allowedScopes: ['NonStandardSupplement'], preferredScope: 'NonStandardSupplement', releasePackages: [publishedFormal('NonStandardWithDrawing')],
      drawingReviewCandidates: items.map((item, i) => ({ candidateId: item.id!, bomItemId: item.id, drawingNumber: '', name: item.name,
        modelRevision: 'W1', drawingDocumentId: i < 3 ? 'drawing-' + i : undefined, bomKinds: ['NonStandard' as const], state: i < 3 ? 'ApprovedCurrent' as const : 'Ready' as const, selectable: false })) } })
    await chooseReleaseType(wrapper, 'NonStandardSupplement')
    const boxes = wrapper.findAll('.release-detail-picker tbody input[type="checkbox"]')
    expect(boxes.map(box => (box.element as HTMLInputElement).checked)).toEqual([true, true, true, false, false, false, false, false])
    await boxes[0]!.setValue(false)
    expect((boxes[1]!.element as HTMLInputElement).checked).toBe(true)
    await wrapper.get('[aria-label="全选可发布变更"]').trigger('change')
    expect(boxes.every(box => !(box.element as HTMLInputElement).checked)).toBe(true)
    await wrapper.get('[aria-label="全选可发布变更"]').setValue(true)
    expect(boxes.filter(box => (box.element as HTMLInputElement).checked)).toHaveLength(3)
    wrapper.unmount()
  })
  it('多个独立装配体统一按项目汇总创建发布草稿', async () => {
    const rootA = '11111111-1111-1111-1111-111111111111'
    const rootB = '22222222-2222-2222-2222-222222222222'
    const item: BomItem = { id: 'a', kind: 'Standard', sequence: 1, drawingNumber: 'STD-A', name: 'A树物料', quantity: 1, unit: '001', revision: 'W1', complete: true, sourceInstancePath: `roots/${rootA.replaceAll('-', '')}/child` }
    const wrapper = mount(ReleaseCenter, { props: {
      referenceRoot: { id: 'forest', name: '项目装配结构', kind: 'Assembly', children: [
        { id: rootA, documentId: rootA, name: '装配A', kind: 'Assembly', children: [] },
        { id: rootB, documentId: rootB, name: '装配B', kind: 'Assembly', children: [] },
      ] } as any,
      releasePackage: null, releaseItems: [item, { ...item, id: 'b', drawingNumber: 'STD-B', name: 'B树物料', sourceInstancePath: `roots/${rootB.replaceAll('-', '')}/child` }],
      allowedScopes: ['StandardFormal'], preferredScope: 'StandardFormal', username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
    } })
    await chooseReleaseType(wrapper, 'StandardFormal')
    expect(wrapper.find('select[aria-label="发布装配体范围"]').exists()).toBe(false)
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-20')
    expect(wrapper.text()).toContain('A树物料')
    expect(wrapper.text()).toContain('B树物料')
    await wrapper.get('form').trigger('submit')
    const input = wrapper.emitted('create')?.[0]?.[0] as CreateReleasePackageInput
    expect(input.rootDocumentId).toBeUndefined()
    expect(input.selectedBomItemIds).toEqual(['a', 'b'])
    wrapper.unmount()
  })
  it('电气件BOM为空时不回退标准件且禁止创建草稿，有电气物料时仅发布电气项', async () => {
    const standard: BomItem = { id: 'standard', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '标准接头', quantity: 1, unit: '001', revision: 'W1', complete: true }
    const electrical: BomItem = { ...standard, id: 'electrical', kind: 'Electrical', drawingNumber: 'ELEC-001', name: '电气模块' }
    const wrapper = mount(ReleaseCenter, { props: { releasePackage: null, standardItems: [standard], releaseItems: [], allowedScopes: ['ElectricalFormal'], preferredScope: 'ElectricalFormal', username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false } })
    await chooseReleaseType(wrapper, 'ElectricalFormal')
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-20')
    expect(wrapper.text()).not.toContain('标准接头')
    expect(wrapper.text()).toContain('当前没有可发布的物料')
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeDefined()
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    await wrapper.setProps({ releaseItems: [standard, electrical] })
    await flushPromises()
    expect(wrapper.text()).not.toContain('标准接头')
    expect(wrapper.text()).toContain('电气模块')
    await wrapper.get('form').trigger('submit')
    const input = wrapper.emitted('create')?.[0]?.[0] as CreateReleasePackageInput
    expect(input.scope).toBe('ElectricalFormal')
    expect(input.selectedBomItemIds).toEqual(['electrical'])
    wrapper.unmount()
  })
  it.each([true, false])('restores a compact draft selection only when all instance IDs are selected: %s', async complete => {
    const item: BomItem = { id: 'first', summaryItemIds: ['first', 'second'], kind: 'Standard', sequence: 1,
      drawingNumber: '01020003283', name: '接头', quantity: 2, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(ReleaseCenter, { props: {
      releasePackage: { id: 'draft', number: 'RP-DRAFT', state: '草稿', scope: 'StandardFormal', workflowVersion: 1,
        selectedBomItemIds: complete ? ['first', 'second'] : ['first'], createsManufacturingBaseline: true, locksDocuments: false,
        standardBomSnapshot: [item], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [] },
      releaseItems: [item], allowedScopes: ['StandardFormal'], username: 'engineer',
      pending: false, progress: 0, error: '', canManage: true, canDecide: true,
    } })
    await wrapper.findAll('button').find(button => button.text() === '编辑草稿')!.trigger('click')
    expect((wrapper.get('input[aria-label^="本次发布物料"]').element as HTMLInputElement).checked).toBe(complete)
    wrapper.unmount()
  })

  it.each(['StandardFormal', 'NonStandardWithDrawing', 'ElectricalFormal'] as const)('expands compact instances when creating %s and keeps deferred groups excluded', async scope => {
    const ids = Array.from({ length: 8 }, (_, index) => `instance-${index}`)
    const kind = scope === 'StandardFormal' ? 'Standard' : scope === 'ElectricalFormal' ? 'Electrical' : 'NonStandard'
    const item: BomItem = { id: ids[0], summaryItemIds: ids, kind, sequence: 1, drawingNumber: '01020003283',
      name: '直通卡套接头', quantity: 8, unit: '001', revision: 'W1', complete: true }
    const wrapper = mount(ReleaseCenter, { props: {
      releasePackage: null, allowedScopes: [scope], preferredScope: scope, releaseItems: [item,
        { ...item, id: 'deferred', summaryItemIds: ['deferred', 'deferred-2'], drawingNumber: 'OTHER', quantity: 2 }],
      username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      drawingReviewCandidates: [{ candidateId: 'review', bomItemId: ids[0], drawingDocumentId: 'drawing-compact', drawingNumber: '01020003283', name: item.name,
        bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent', selectable: false }],
    } })
    await chooseReleaseType(wrapper, scope)
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-18')
    if (scope !== 'NonStandardWithDrawing') await wrapper.get('input[aria-label="本次发布物料 OTHER"]').setValue(false)
    else expect(wrapper.find('input[aria-label="本次发布物料 OTHER"]').exists()).toBe(false)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeUndefined()
    await wrapper.get('form').trigger('submit')
    const created = wrapper.emitted<CreateReleasePackageInput[]>('create')![0]![0]!
    expect(created.selectedBomItemIds).toEqual(ids)
    expect(created.selectedBomItemQuantities).toBeUndefined()
    wrapper.unmount()
  })

  const frozenItem = (id: string): BomItem => ({ id, kind: 'Standard', sequence: 1, drawingNumber: id,
    name: `物料${id}`, specification: 'M5', brand: '国优', quantity: 1, unit: '个', revision: 'W1', complete: true })
  const frozenPackage = (items: BomItem[], scope: ReleasePackageSummary['scope'] = 'StandardSupplement'): ReleasePackageSummary => ({
    id: 'supplement-draft', number: 'RP-SUP', state: '草稿', scope, workflowVersion: 1, selectedBomItemIds: [],
    createsManufacturingBaseline: false, locksDocuments: false, steps: [],
    standardBomSnapshot: scope === 'StandardSupplement' ? items : [], nonStandardBomSnapshot: scope === 'NonStandardSupplement' ? items : [],
    electricalBomSnapshot: scope === 'ElectricalSupplement' ? items : [],
  })
  const frozenProps = { username: 'reviewer', pending: false, progress: 0, error: '', canManage: true, canDecide: false }
  const restrictedItem: BomItem = { ...frozenItem('history'), drawingNumber: 'OLD', isHistoricalRestricted: true, historicalRestrictionLabel: '已归档',
    source: 'U9History', sourceQuantityState: { history: { code: 'OLD', total: 1, mother: 'M', version: 'A1', importedAt: '2026-12-30' } } }
  it.each(['StandardFormal', 'StandardLongLead', 'StandardSupplement'] as const)('%s 进入历史分类仅允许增补，保留受限提示与手工新增行', async scope => {
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, bomMultiplier: 3,
      standardItems: [restrictedItem, { ...frozenItem('ok'), drawingNumber: 'OK' }],
      allowedScopes:['StandardFormal','StandardLongLead','StandardSupplement'], preferredScope:scope } })
    try {
      const choices = wrapper.findAll('.release-mode-options button')
      expect(choices.map(c => c.attributes('value'))).toEqual(['StandardLongLead', 'StandardFormal', 'StandardSupplement'])
      expect(choices.filter(c => c.attributes('disabled') !== undefined).map(c => c.attributes('value')))
        .toEqual(['StandardLongLead', 'StandardFormal'])
      await chooseReleaseType(wrapper, 'StandardSupplement')
      const rows = wrapper.findAll('.release-detail-picker tbody tr')
      const blocked = rows.find(row => row.text().includes('OLD'))!
      const normal = rows.find(row => row.text().includes('OK'))!
      expect(blocked.get('input[type=checkbox]').attributes('disabled')).toBeDefined()
      expect(blocked.text()).toContain('已归档')
      expect(normal.get('input[type=checkbox]').attributes('disabled')).toBeUndefined()
      expect(normal.text()).toContain('新增')
    } finally { wrapper.unmount() }
  })
  it.each([
    ['Standard','StandardFormal','StandardLongLead','StandardSupplement'],
    ['NonStandard','NonStandardWithDrawing','NonStandardLongLead','NonStandardSupplement'],
    ['Electrical','ElectricalFormal','ElectricalLongLead','ElectricalSupplement'],
  ] as const)('P702137 %s 历史行未变化不能发布，数量变动只显示差额', async (kind, formal, early, supplement) => {
    const rows = Array.from({length:227}, (_,i): BomItem => {
      const quantity = i === 5 ? 2 : i < 71 ? 6 : 5
      const code = i === 5 ? '01020137275' : 'SIM-'+i
      return { ...frozenItem(code), kind, sequence:i+1, quantity, unit:'001', complete:i<224,
        source:'U9History', historicalBaselineUnchanged:true,
        sourceQuantityState:{history:{code, unit:'001', total:quantity, mother:'M', version:'A1', importedAt:'2026-12-30'}} }
    })
    const quantityRows = rows.map(item => ({materialKey:item.drawingNumber+'|001',materialCode:item.drawingNumber,
      name:item.name,unit:item.unit,sourceBomItemIds:[item.id!],targetQuantity:item.quantity,publishedQuantity:item.quantity,
      creditedQuantity:item.quantity,inReviewQuantity:0,quantity:0,batchQuantity:item.quantity}))
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps, releasePackage:null, bomMultiplier:3,
      releaseItems:rows, quantityRows, allowedScopes:[formal,early,supplement], preferredScope:formal }})
    try {
      await flushPromises()
      expect(wrapper.findAll('.release-mode-options button:disabled').map(c => c.attributes('value'))).toEqual([early, formal])
      await chooseReleaseType(wrapper, supplement)
      expect(wrapper.get('.bom-quantity-summary').text()).toContain('1202')
      expect(wrapper.text()).toContain('历史基线暂无变化')
      expect(wrapper.findAll('input[aria-label^="本次纳入"]')).toHaveLength(0)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')).toBeUndefined()
      const next = rows.map((row,i)=>i===5 ? {...row, quantity:3, historicalBaselineUnchanged:false} : row)
      await wrapper.setProps({ releaseItems:next })
      expect(wrapper.findAll('input[aria-label^="本次纳入"]')).toHaveLength(1)
      expect(wrapper.get('.release-change-tag').text()).toBe('修改')
      expect(wrapper.get('.release-change-details').text()).toContain('2 → 3（+1）')
      if (kind === 'NonStandard') {
        const choice = () => wrapper.get('input[aria-label^="本次纳入"]')
        expect(choice().attributes('disabled')).toBeDefined()
        await wrapper.setProps({ drawingReviewCandidates:[{ candidateId:'drawing', bomItemId:next[5]!.id, modelDocumentId:'model',
          drawingDocumentId:'drawing', name:'模拟图纸', drawingNumber:'SIM', bomKinds:['NonStandard'], modelRevision:'A1',
          state:'ApprovedCurrent', selectable:false }] })
        expect(choice().attributes('disabled')).toBeUndefined()
      }
      await wrapper.setProps({ previousVersionItems:[next[5]!] })
      expect(wrapper.findAll('input[aria-label^="本次纳入"]')).toHaveLength(0)
      await wrapper.setProps({ releaseItems:rows })
      expect(wrapper.get('.release-change-details').text()).toContain('3 → 2（-1）')
      await wrapper.setProps({previousVersionItems:[],releaseItems:[{...rows[5]!,specification:'新规格',historicalBaselineUnchanged:false}]})
      expect(wrapper.get('.release-change-details').text()).toContain('2 → 2（0）')
    } finally { wrapper.unmount() }
  })
  it('旧草稿含受限历史明细时显示原因并禁止提交', () => {
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: frozenPackage([restrictedItem]) } })
    try {
      expect(wrapper.text()).toContain('历史基线（已归档），禁止采购和正式发布。')
      expect(wrapper.findAll('button').find(button => button.text()==='提交审批')!.attributes('disabled')).toBeDefined()
    } finally { wrapper.unmount() }
  })
  const configurationItem: BomItem = { ...frozenItem('cfg-1'), quantity: 2 }
  const configurationOther: BomItem = { ...frozenItem('cfg-2'), quantity: 3 }
  const configItems = [configurationItem, configurationOther]
  const configuredBase: ReleasePackageSummary = {
    ...frozenPackage([]), id: 'formal-base', scope: 'StandardFormal', number: 'RP-BASE', state: '已发布',
    wholeSetMultiplier: 3, standardBomSnapshot: configItems,
    setSelection: { demandSets: 3, publishedSets: 2, releaseSets: 1, demandQuantities: { 'cfg-1': 5, 'cfg-2': 8 } },
  }
  const configProps = {
    ...frozenProps, projectId: 'qa-config', token: 'test', releasePackage: null,
    preferredScope: 'StandardSupplement' as const, allowedScopes: ['StandardSupplement' as const],
    releasePackages: [configuredBase], releaseItems: configItems, previousVersionItems: configItems,
    previousVersionMultiplier: 3, previousPublishedSets: 3,
  }
  const sheet = (qty: number, sets = 2) => ({
    revision: 2, demandSets: 3, bomFingerprint: 'test', availableItems: configItems,
    configurations: [
      { id: 'standard', name: '标准配置', sets: 2, publishedSets: sets,
        items: [{bomItemId:'cfg-1',quantity:qty},{bomItemId:'cfg-2',quantity:3}] },
      { id: 'special', name: '特殊配置', sets: 1, publishedSets: 1,
        items: [{bomItemId:'cfg-1',quantity:1},{bomItemId:'cfg-2',quantity:1}] },
    ],
  })

  it('标准配置已发两套，特殊配置已发一套，增补只提交勾选的 5 → 7，不将另一行 8 → 7 同时下发', async () => {
    const request = vi.spyOn(api, 'requestJson').mockResolvedValue(sheet(3))
    const wrapper = mount(ReleaseCenter, {props: configProps})
    await chooseReleaseType(wrapper, 'StandardSupplement')
    try {
      await flushPromises()
      expect(request.mock.calls.some(([path]) => path === '/api/projects/qa-config/boms/Standard/set-configurations')).toBe(true)
      const rows = wrapper.findAll('.release-detail-picker tbody tr')
      expect(rows).toHaveLength(2)
      expect(rows[0]!.findAll('td')[7]!.text()).toBe('7')
      expect(rows[0]!.get('.release-change-details').text()).toContain('5 → 7（+2）')
      expect(rows[1]!.get('.release-change-details').text()).toContain('8 → 7（-1）')
      await rows[1]!.get('input[type=checkbox]').setValue(false)
      expect(rows[1]!.findAll('td')[7]!.text()).toBe('—')
      await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
      await fillPackageDate(wrapper)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['cfg-1'], confirmedRemovedBomItemIds: [] })
    } finally { wrapper.unmount(); request.mockRestore() }
  })

  it('部分已发时依据已发布的配置套数减量，不把未发套数纳入目标，删除须另行确认', async () => {
    const request = vi.spyOn(api, 'requestJson').mockResolvedValue(sheet(3, 1))
    const wrapper = mount(ReleaseCenter, {props: { ...configProps, previousPublishedSets: 2, releaseItems: [configurationItem] }})
    await chooseReleaseType(wrapper, 'StandardSupplement')
    try {
      await flushPromises()
      const rows = wrapper.findAll('.release-detail-picker tbody tr')
      expect(rows).toHaveLength(2)
      expect(rows[0]!.findAll('td')[7]!.text()).toBe('4')
      expect(rows[0]!.get('.release-change-details').text()).toContain('5 → 4（-1）')
      expect(rows[1]!.findAll('td')[7]!.text()).toBe('—')
      await rows[1]!.get('input[type=checkbox]').setValue(true)
      expect(rows[1]!.findAll('td')[7]!.text()).toBe('0')
      expect(rows[1]!.get('.release-change-details').text()).toContain('8 → 0（-8）')
    } finally { wrapper.unmount(); request.mockRestore() }
  })

  it.each([true, false])('同料号移除第三个实例后按整组从 8 减至 6，其他单位保留冻结值（汇总显示 %s）', async summarized => {
    const ids = ['B1', 'B2', 'B3']
    const instances = ids.map(id => ({ ...configurationOther, id, quantity: 1 }))
    const otherUnit = { ...configurationOther, id: 'B4', unit: '台', quantity: 1 }
    const raw = [...instances, otherUnit]
    const items = summarized ? [{ ...instances[0]!, quantity: 3, summaryItemIds: ids }, otherUnit] : raw
    const data = sheet(2)
    const request = vi.spyOn(api, 'requestJson').mockResolvedValue({ ...data, availableItems: raw,
      configurations: data.configurations.map(c => ({ ...c, items: ids.slice(0, 2).map(bomItemId => ({ bomItemId, quantity: 1 })) })) })
    const base = { ...configuredBase, standardBomSnapshot: raw,
      setSelection: { ...configuredBase.setSelection!, demandQuantities: { B1: 3, B2: 3, B3: 2, B4: 1 } } }
    const wrapper = mount(ReleaseCenter, {props: { ...configProps, releasePackages: [base], releaseItems: items,
      previousSummaryItems: items, previousVersionItems: raw }})
    await chooseReleaseType(wrapper, 'StandardSupplement')
    try {
      await flushPromises()
      const rows = wrapper.findAll('.release-detail-picker tbody tr')
      expect(rows).toHaveLength(1)
      expect(rows[0]!.get('.release-change-details').text()).toContain(summarized ? '8 → 6（-2）' : '2 → 0（-2）')
      await rows[0]!.get('input[type=checkbox]').setValue(false)
      await rows[0]!.get('input[type=checkbox]').setValue(true)
      await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
      await fillPackageDate(wrapper)
      await wrapper.get('form').trigger('submit')
      const submitted = wrapper.emitted('create')?.[0]?.[0] as {selectedBomItemIds: string[]}
      expect([...submitted.selectedBomItemIds].sort()).toEqual(ids)
    } finally { wrapper.unmount(); request.mockRestore() }
  })

  it('增补单冻结后仅查看冻结前后数量，不再依赖现行配置和单套数量', async () => {
    const request = vi.spyOn(api, 'requestJson').mockResolvedValue(sheet(42))
    const release = { ...frozenPackage(configItems), wholeSetMultiplier: 3, selectedBomItemIds: ['cfg-1'],
      setSelection: {demandSets:3,publishedSets:3,releaseSets:0,demandQuantities:{'cfg-1':7,'cfg-2':8}} }
    const wrapper = mount(ReleaseCenter, {props: {...configProps, releasePackage: release}})
    try {
      await flushPromises()
      expect(request.mock.calls.some(([path]) => path.endsWith('/set-configurations'))).toBe(false)
      const table = wrapper.get('.pdm-release-frozen-table')
      const labels = table.findAll('th').map(h => h.text())
      expect(table.findAll('tbody tr')).toHaveLength(1)
      const cells = table.get('tbody tr').findAll('td')
      expect(['原数量','增减','现数量'].map(label => cells[labels.indexOf(label)]!.text())).toEqual(['5','+2','7'])
      await wrapper.findAll('button').find(b=>b.text().startsWith('完整 BOM'))!.trigger('click')
      const totalIndex = table.findAll('th').findIndex(c=>c.text()==='BOM总量')
      expect(table.findAll('tbody tr').map(tr=>tr.findAll('td')[totalIndex]!.text())).toEqual(['7','8'])
    } finally { wrapper.unmount(); request.mockRestore() }
  })

  it('已发配置读取失败时禁止提交，重试后恢复正确的配置变更', async () => {
    const request = vi.spyOn(api, 'requestJson').mockImplementation(async path => {
      if (path.endsWith('/set-configurations')) throw new Error('断网')
      return {}
    })
    const wrapper = mount(ReleaseCenter, {props: configProps})
    await chooseReleaseType(wrapper, 'StandardSupplement')
    try {
      await flushPromises()
      const alert = wrapper.get('.release-detail-picker [role=alert]')
      expect(alert.text()).toContain('未能核对已发布套数')
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')).toBeUndefined()
      request.mockResolvedValue(sheet(3))
      await alert.get('button').trigger('click')
      await flushPromises()
      expect(wrapper.get('.release-change-details').text()).toContain('5 → 7（+2）')
    } finally { wrapper.unmount(); request.mockRestore() }
  })
  const quantityItem: BomItem = { id: 'cylinder', kind: 'Standard', sequence: 1, drawingNumber: 'C-1', name: '气缸',
    quantity: 62, unit: '001', revision: 'W1', complete: true }
  const quantityLine = { materialKey: 'C-1|001', materialCode: 'C-1', unit: '001', name: '气缸',
    sourceBomItemIds: ['cylinder'], targetQuantity: 62, publishedQuantity: 58, creditedQuantity: 58,
    inReviewQuantity: 2, quantity: 2, batchQuantity: 62 }
  it('长交期可发布上限同时扣除既有发布和在审量，超出时不创建草稿', async () => {
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardLongLead'], standardItems: [quantityItem], quantityRows: [quantityLine],
      longLeadPublishedItems: [{ ...quantityItem, quantity: 58 }] } })
    await chooseReleaseType(wrapper, 'StandardLongLead')
    const row = wrapper.get('.release-detail-picker tbody tr')
    expect(row.findAll('td').slice(8, 12).map(td => td.text())).toEqual(['62', '58', '2', '2'])
    await row.get('input[type="checkbox"]').setValue(true)
    const input = row.get('input[type="number"]')
    await fillPackageDate(wrapper)
    expect(input.attributes('max')).toBe('2')
    await input.setValue(4)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    await input.setValue(2)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemQuantities: { cylinder: 2 } })
    wrapper.unmount()
  })
  it('正式发布不能勾选在审物料，核对失败不沿用过期数量', async () => {
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardFormal'], preferredScope: 'StandardFormal', standardItems: [quantityItem],
      quantityRows: [quantityLine] } })
    await chooseReleaseType(wrapper, 'StandardFormal')
    expect(wrapper.text()).toContain('请先处理在途发布包')
    await wrapper.get('.pdm-formal-unavailable-toggle').trigger('click')
    const checkbox = wrapper.get('[aria-label="本次发布物料 C-1"]')
    expect(checkbox.attributes()).toHaveProperty('disabled')
    expect((checkbox.element as HTMLInputElement).checked).toBe(false)
    await wrapper.setProps({ quantityRows: undefined, quantityError: '物料数量尚未核实' })
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    expect(wrapper.find('.bom-quantity-summary').exists()).toBe(false)
    await wrapper.get('.release-detail-picker [role=alert] button').trigger('click')
    expect(wrapper.emitted('retryQuantities')).toHaveLength(1)
    wrapper.unmount()
  })
  it('已勾选的增补在审批占用出现后移出范围，减量仍可选', async () => {
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement',
      standardItems: [quantityItem], previousVersionItems: [{ ...quantityItem, quantity: 65 }],
      quantityRows: [{ ...quantityLine, publishedQuantity: 65, inReviewQuantity: 0, quantity: 0 }] } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    const checkbox = wrapper.get('[aria-label="本次纳入 C-1"]')
    await checkbox.setValue(true)
    expect((checkbox.element as HTMLInputElement).checked).toBe(true)
    await wrapper.setProps({ quantityRows: [quantityLine] })
    expect(checkbox.attributes()).toHaveProperty('disabled')
    expect((checkbox.element as HTMLInputElement).checked).toBe(false)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    wrapper.unmount()
  })
  it('C3 发布冻结电气BOM导出需本品类权限，机械权限不可替代', async () => {
    const base = [projectCenterSchema, 'project.tab.bom.view', 'project.content.export',
      'bom.mechanical.row.view', 'bom.mechanical.row.export', 'bom.electrical.row.view']
    const permissions = ref(base)
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps,
      releasePackage: frozenPackage([{ ...frozenItem('electrical'), kind: 'Electrical' }], 'ElectricalSupplement') },
      global: { provide: { [projectCenterAccessKey as symbol]: computed(() => permissions.value) } } })
    const exportVisible = () => wrapper.findAll('button').some(item => item.text() === '导出BOM')
    try {
      expect(exportVisible()).toBe(false)
      permissions.value = [...base, 'bom.electrical.row.export']
      await flushPromises()
      expect(exportVisible()).toBe(true)
      permissions.value = base
      await flushPromises()
      expect(exportVisible()).toBe(false)
      await wrapper.setProps({ releasePackage: frozenPackage([frozenItem('mechanical')]) })
      expect(exportVisible()).toBe(true)
    } finally { wrapper.unmount() }
  })
  it('电气专属发布五项操作按单项显示，不加载未授权的通用发布功能或项目计划', async () => {
    const permissions = [projectCenterSchema, 'project.content.view', 'project.content.write', 'project.tab.bom.view',
      'project.tab.release.view', 'bom.electrical.row.view', 'bom.electrical.row.update', 'release.electrical.view']
    const releasePackage = frozenPackage([{...frozenItem('e-1'), kind: 'Electrical'}], 'ElectricalSupplement')
    const plan = vi.spyOn(api, 'readProjectPlan')
    const comments = vi.spyOn(api, 'listReleaseItemComments')
    const wrapper = mount(ReleaseCenter, { props: {
      ...frozenProps, releasePackage, projectId: 'p', token: 'token', canManage: false, canManageAction: action => action === 'edit',
    }, global: { provide: { [projectCenterAccessKey as symbol]: computed(() => permissions) } } })
    const button = (name: string) => wrapper.findAll('button').find(item => item.text() === name)
    try {
      await flushPromises()
      expect(button('编辑草稿')).toBeDefined()
      expect(button('删除草稿')).toBeUndefined()
      expect(button('提交审批')).toBeUndefined()
      expect(plan).not.toHaveBeenCalled()
      expect(comments).not.toHaveBeenCalled()
      expect(wrapper.text()).not.toMatch(/物料批注|交付状态|重试U9C/)
      await wrapper.setProps({ canManageAction: action => action === 'submit' })
      await button('提交审批')!.trigger('click')
      expect(wrapper.emitted('submit')).toEqual([[releasePackage.id]])
      await wrapper.setProps({ canManageAction: action => action === 'delete' })
      expect(button('删除草稿')).toBeDefined()
      await wrapper.setProps({ releasePackage: { ...releasePackage, state: '审批中' }, canManageAction: action => action === 'withdraw' })
      await button('撤回审批')!.trigger('click')
      expect(wrapper.emitted('withdraw')).toEqual([[releasePackage.id]])
      await wrapper.setProps({ releasePackage: null, allowedScopes: ['ElectricalLongLead', 'ElectricalFormal'],
        preferredScope: 'ElectricalLongLead', canManageAction: action => action === 'create' })
      expect(button('创建草稿')).toBeDefined()
      expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('ElectricalLongLead')
      expect(wrapper.get('.release-mode-options button[value="ElectricalSupplement"]').attributes('disabled')).toBeDefined()
      await chooseReleaseType(wrapper, 'ElectricalLongLead')
      expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('ElectricalLongLead')
      expect(wrapper.text()).not.toContain('标准件 · 长交期BOM发布')
    } finally { wrapper.unmount(); plan.mockRestore(); comments.mockRestore() }
  })
  it('草稿各操作使用单独授权，撤销编辑后关闭编辑表单', async () => {
    const releasePackage = frozenPackage([frozenItem('draft-item')], 'StandardFormal')
    const wrapper = mount(ReleaseCenter, { props: {
      ...frozenProps, releasePackage, canManageAction: action => action === 'submit',
    } })
    const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)
    expect(button('编辑草稿')).toBeUndefined()
    expect(button('删除草稿')).toBeUndefined()
    await button('提交审批')!.trigger('click')
    expect(wrapper.emitted('submit')).toEqual([[releasePackage.id]])

    await wrapper.setProps({ canManageAction: action => action === 'edit' })
    expect(button('提交审批')).toBeUndefined()
    await button('编辑草稿')!.trigger('click')
    expect(wrapper.find('.pdm-release-create-form').exists()).toBe(true)
    await wrapper.setProps({ canManageAction: () => false })
    expect(wrapper.find('.pdm-release-create-form').exists()).toBe(false)

    await wrapper.setProps({ releasePackage: { ...releasePackage, state: '审批中' } })
    expect(button('撤回审批')).toBeUndefined()
    await wrapper.setProps({ canManageAction: action => action === 'withdraw' })
    await button('撤回审批')!.trigger('click')
    expect(wrapper.emitted('withdraw')).toEqual([[releasePackage.id]])
    wrapper.unmount()
  })
  it('联合发布只在图档页审核，发布页保留入口而不重复通过', async () => {
    const release: ReleasePackageSummary = {...frozenPackage([],'NonStandardSupplement'),state:'工艺审核',steps:[{id:'main',stage:'主设审核',assignee:'reviewer',status:'current',detail:''}],drawingReview:{revision:1,items:[]}}
    const wrapper=mount(ReleaseCenter,{props:{...frozenProps,canDecide:true,releasePackage:release}})
    expect(wrapper.findAll('button').some(b=>b.text()==='通过')).toBe(false)
    expect(wrapper.find('.release-drawing-review').exists()).toBe(false)
    await wrapper.findAll('button').find(b=>b.text()==='图档审核')!.trigger('click')
    expect(wrapper.emitted('reviewDocuments')?.[0]).toEqual([release.id])
    wrapper.unmount()
  })
  it.each([true, false])('非标仅删除保留空审核轮次，网页和移动端按原任务权限直接审核 BOM，允许审批 %s', async canDecide => {
    const release: ReleasePackageSummary = {
      ...frozenPackage([], 'NonStandardSupplement'), state: '工艺审核', confirmedRemovedBomItemIds: ['C'],
      steps: [{id:'main',stage:'主设审核',assignee:'reviewer',status:'current',detail:''}],
      drawingReview: { revision: 1, items: [] },
    }
    const list = vi.spyOn(api, 'listReleasePackages').mockResolvedValue([release])
    const review = vi.spyOn(api, 'requestJson').mockResolvedValue(progress())
    const emergency = vi.spyOn(api, 'getApprovalEmergencyCapability').mockResolvedValue({ canDecide: false })
    const desktop = mount(ReleaseCenter, { props: { ...frozenProps, token: 'test', canDecide, releasePackage: release } })
    const mobile = mount(MobileApproval, { props: { token:'test', username:'reviewer', permissions:[],
      task: { id:'main', projectId:'qa', projectCode:'QA', projectName:'验收', kind:'release', canDecide,
        stage:'主设审核', packageState:'工艺审核', createdAt:'2026-12-29', releasePackageId: release.id } } })
    try {
      await flushPromises()
      const buttons = desktop.findAll('button')
      expect(buttons.some(button => button.text() === '图档审核')).toBe(false)
      expect(buttons.some(button => button.text() === '通过')).toBe(canDecide)
      expect(mobile.find('.mobile-approval-actions').exists()).toBe(canDecide)
      expect(mobile.find('.release-drawing-review').exists()).toBe(false)
      if (canDecide) {
        await buttons.find(button => button.text() === '通过')!.trigger('click')
        expect(desktop.emitted('decide')).toEqual([['main', 'Approved', '同意']])
        expect(mobile.get('.mobile-approval-actions button[type=submit]').attributes('disabled')).toBeUndefined()
      }
    } finally {
      desktop.unmount(); mobile.unmount()
      list.mockRestore(); review.mockRestore(); emergency.mockRestore()
    }
  })
  it('提前4首次纳入目标6只新增2，后续增加与删除恢复不重复抵扣，并按单位分开合计', async () => {
    const a = {...frozenItem('first'),drawingNumber:'FIRST',quantity:1}
    const b = {...frozenItem('deferred'),drawingNumber:'DEFERRED',quantity:6}
    const early = {...frozenPackage([b]),id:'early',scope:'StandardLongLead' as const,state:'已发布',publishedAt:'2026-11-01T01:00:00Z',standardBomSnapshot:[{...b,quantity:4}]}
    const formal = {...frozenPackage([a]),id:'formal',scope:'StandardFormal' as const,state:'已发布',publishedAt:'2026-11-01T02:00:00Z'}
    const added = {...frozenPackage([a,b]),id:'added',state:'已发布',publishedAt:'2026-11-01T03:00:00Z',selectedBomItemIds:[b.id!]}
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:added,releasePackages:[early,formal],previousVersionItems:[a]}})
    const value = (header: string) => {
      const labels=wrapper.findAll('.pdm-release-frozen-table th').map(cell=>cell.text())
      return wrapper.get('.pdm-release-frozen-table tbody tr').findAll('td')[labels.indexOf(header)]!.text()
    }
    expect(value('原数量')).toBe('0')
    expect(value('首次提前抵扣')).toBe('4')
    expect(value('增减')).toBe('+2')
    expect(value('现数量')).toBe('6')
    expect(wrapper.get('[aria-label="发布数量核对"]').text()).toContain('完整目标 7；新增需求 2；减少需求 0')
    const increased={...added,id:'increased',publishedAt:'2026-11-01T04:00:00Z',standardBomSnapshot:[a,{...b,quantity:7}]}
    await wrapper.setProps({releasePackage:increased,releasePackages:[early,formal,added],previousVersionItems:[a,b]})
    expect(wrapper.findAll('.pdm-release-frozen-table th').map(cell => cell.text())).not.toContain('首次提前抵扣')
    expect(value('增减')).toBe('+1')
    const deleted={...added,id:'deleted',publishedAt:'2026-11-01T05:00:00Z',standardBomSnapshot:[a],selectedBomItemIds:[],confirmedRemovedBomItemIds:[b.id!]}
    await wrapper.setProps({releasePackage:deleted,releasePackages:[early,formal,added,increased],previousVersionItems:increased.standardBomSnapshot})
    expect(value('增减')).toBe('-7')
    const box={...b,id:'boxed',drawingNumber:'BOXED',quantity:2,unit:'004'}
    await wrapper.setProps({releasePackage:{...added,id:'restored',publishedAt:'2026-11-01T06:00:00Z',standardBomSnapshot:[a,{...b,quantity:5},box],selectedBomItemIds:[b.id!,box.id]},
      releasePackages:[early,formal,added,increased,deleted],previousVersionItems:[a]})
    expect(wrapper.findAll('.pdm-release-frozen-table th').map(cell => cell.text())).not.toContain('首次提前抵扣')
    expect(value('增减')).toBe('+5')
    expect(wrapper.get('[aria-label="发布数量核对"]').text()).toContain('个：完整目标 6；新增需求 5')
    expect(wrapper.get('[aria-label="发布数量核对"]').text()).toContain('盒：完整目标 2；新增需求 2')
    wrapper.unmount()
  })
  it('冻结增补只展示本次选中图纸，不把其余二十张当前工作图的变化混入发布记录', async () => {
    const items: BomItem[] = Array.from({ length: 21 }, (_, index) => ({ ...frozenItem(`part-${index}`),
      kind: 'NonStandard', sourceDocumentId: `model-${index}`, specification: `MODEL-${index}` }))
    const release = { ...frozenPackage(items, 'NonStandardSupplement'), state: '发布失败', selectedBomItemIds: ['part-4'] }
    const candidates = items.map((item, index) => ({ candidateId: item.id!, bomItemId: item.id, modelDocumentId: item.sourceDocumentId,
      drawingDocumentId: `drawing-${index}`, drawingNumber: item.specification!, name: item.name, modelRevision: 'A-W1',
      bomKinds: ['NonStandard' as const], state: index === 4 ? 'ApprovedCurrent' as const : 'Ready' as const,
      selectable: false, hasUnreleasedDrawingChanges: true }))
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: release, previousVersionItems: items, drawingReviewCandidates: candidates } })
    const rows = () => wrapper.findAll('.pdm-release-frozen-table tbody tr')
    expect(rows()).toHaveLength(1)
    expect(rows()[0]!.text()).toContain('MODEL-4')
    await wrapper.setProps({ drawingReviewCandidates: [] })
    expect(rows()).toHaveLength(1)
    expect(rows()[0]!.text()).toContain('MODEL-4')
    await wrapper.findAll('button').find(button => button.text().startsWith('完整 BOM'))!.trigger('click')
    expect(rows()).toHaveLength(21)
    wrapper.unmount()
  })
  it('发布失败可退回草稿，已发布和发布处理中不能使用该入口', async () => {
    const release = { ...frozenPackage([frozenItem('failed')]), state: '发布失败' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: release } })
    const back = wrapper.findAll('button').find(button => button.text() === '退回草稿')
    expect(back).toBeDefined()
    await back!.trigger('click')
    expect(wrapper.emitted('withdraw')?.[0]).toEqual([release.id])
    for (const state of ['已发布', '发布中']) {
      await wrapper.setProps({ releasePackage: { ...release, state } })
      expect(wrapper.findAll('button').some(button => button.text() === '退回草稿')).toBe(false)
    }
    wrapper.unmount()
  })
  const publishedFormal = (scope: ReleasePackageSummary['scope']): ReleasePackageSummary => ({
    id: `published-${scope}`, number: `RP-${scope}`, state: '已发布', scope, workflowVersion: 1, selectedBomItemIds: [],
    createsManufacturingBaseline: false, locksDocuments: false, publishedAt: '2026-09-01T00:00:00Z',
    standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
  })

  it('电气长交期编辑保留打开时基准，刷新后重新打开才采用新版本', async () => {
    const item: BomItem = { ...frozenItem('E-1'), kind: 'Electrical' }
    const draft = { ...publishedFormal('ElectricalLongLead'), id: 'draft-e', state: '草稿', changeReason: '备货',
      selectedBomItemIds: [item.id!], electricalBomSnapshot: [item], electricalDraftEditBase: 'draft-e.1' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: draft,
      allowedScopes: ['ElectricalLongLead'], preferredScope: 'ElectricalLongLead', releaseItems: [item] } })
    try {
      for (const version of [1, 2]) {
        await wrapper.findAll('button').find(button => button.text() === '编辑草稿')!.trigger('click')
        await flushPromises()
        await wrapper.setProps({ releasePackage: { ...draft, electricalDraftEditBase: 'draft-e.2' } })
        const row = wrapper.get('.release-detail-picker tbody tr')
        const check = row.get('input[type="checkbox"]')
        if (!(check.element as HTMLInputElement).checked) await check.setValue(true)
        await wrapper.get('input[aria-label="整包需求日期"]').setValue('2027-01-30')
        await wrapper.get('form').trigger('submit')
        await flushPromises()
        expect(wrapper.emitted('updateDraft')?.[version - 1]?.[1]).toMatchObject({
          electricalDraftEditBase: 'draft-e.' + version, selectedBomItemIds: ['E-1'],
        })
      }
    } finally { wrapper.unmount() }
  })

  it.each(['StandardLongLead', 'StandardFormal', 'StandardSupplement', 'ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement',
    'NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement'] as const)('%s 逐项需求日期写入草稿并保留紧急度', async scope => {
    const kind = scope.startsWith('Non') ? 'NonStandard' : scope.startsWith('Electrical') ? 'Electrical' : 'Standard'
    const item: BomItem = { ...frozenItem('BOM-D1'), kind }
    const formal = kind === 'Standard' ? 'StandardFormal' : kind === 'Electrical' ? 'ElectricalFormal' : 'NonStandardWithDrawing'
    const supplement = scope.endsWith('Supplement')
    const draft = { ...publishedFormal(formal), id: 'date-draft', scope, state: '草稿', changeReason: '设计问题 / 设计变更',
      selectedBomItemIds: [item.id!], standardBomSnapshot: [item], nonStandardBomSnapshot: [item], electricalBomSnapshot: [item] }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: supplement ? draft : null,
      releasePackages: supplement ? [publishedFormal(formal)] : [], allowedScopes: [scope], preferredScope: scope,
      releaseItems: [item], drawingReviewCandidates: [{ candidateId: 'review', bomItemId: item.id,
        drawingDocumentId: 'drawing', drawingNumber: item.drawingNumber, name: item.name, modelRevision: 'W1', bomKinds: [kind], state: 'ApprovedCurrent', selectable: false }] } })
    if (!supplement) await chooseReleaseType(wrapper, scope)
    try {
      if (supplement) {
        await wrapper.findAll('button').find(button => button.text() === '编辑草稿')!.trigger('click')
        await flushPromises()
      }
      await wrapper.get('input[aria-label="整包需求日期"]').setValue('2027-01-30')
      const row = wrapper.get('.release-detail-picker tbody tr')
      const check = row.get('input[type="checkbox"]')
      if (!(check.element as HTMLInputElement).checked) await check.setValue(true)
      await row.get('select[aria-label="BOM-D1紧急程度"]').setValue('Urgent')
      const field = row.get('input[aria-label="BOM-D1需求时间"]')
      expect(field.attributes('disabled')).toBeUndefined()
      await field.trigger('focus')
      await field.setValue('2027-01-16')
      await field.trigger('keydown', { key: 'Enter', code: 'Enter' })
      await field.trigger('blur')
      await flushPromises()
      await wrapper.get('form').trigger('submit')
      const input = supplement ? wrapper.emitted('updateDraft')?.[0]?.[1] : wrapper.emitted('create')?.[0]?.[0]
      expect(input).toMatchObject({ bomItemDeliveryOverrides: { 'BOM-D1': { priority: 'Urgent', requiredOn: '2027-01-16' } } })
    } finally { wrapper.unmount() }
  })

  it.each(['StandardLongLead', 'StandardFormal', 'StandardSupplement', 'ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement', 'NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement'] as const)('keeps nodes above the BOM and details in the side column for %s', async scope => {
    const release = { ...publishedFormal(scope), steps: [{ id: 'approved', stage: '工程师自检', assignee: 'engineer', status: 'approved' as const, detail: '已同意' }] }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: release } })
    const approval = wrapper.get('.release-workspace__progress')
    const information = wrapper.get('.release-workspace__info [aria-label="发布包信息"]')
    expect(approval.text()).toContain('工程师自检')
    expect(information.text()).toContain(release.number)
    expect(information.findAll('.release-mode-options button:disabled')).toHaveLength(3)
    expect(information.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe(scope)
    expect(information.findAll('.release-priority-options button:disabled')).toHaveLength(3)
    expect(wrapper.text()).not.toContain('审批流程与记录')
    expect(wrapper.find('.flow-inspection').exists()).toBe(false)
    const archive = wrapper.get('details.release-archive')
    expect(archive.attributes('open')).toBeUndefined()
    await approval.get('.flow-label').trigger('click')
    expect(wrapper.get('.flow-inspection').text()).toContain('已同意')
    archive.element.setAttribute('open', '')
    await wrapper.setProps({ releasePackage: { ...release, id: 'next-package' } })
    expect(wrapper.find('.flow-inspection').exists()).toBe(false)
    expect(wrapper.get('details.release-archive').attributes('open')).toBeUndefined()
    wrapper.unmount()
  })

  it.each(['StandardSupplement', 'ElectricalSupplement', 'NonStandardSupplement'] as const)('shows the OPL selector only for %s and restores its draft selections', async scope => {
    const item = { ...frozenItem('opl-item'), kind: scope === 'StandardSupplement' ? 'Standard' as const : scope === 'ElectricalSupplement' ? 'Electrical' as const : 'NonStandard' as const }
    const formalScope = scope === 'StandardSupplement' ? 'StandardFormal' : scope === 'ElectricalSupplement' ? 'ElectricalFormal' : 'NonStandardWithDrawing'
    const draft = { ...publishedFormal(formalScope), id: 'opl-draft', scope, state: '草稿', changeReason: '设计问题 / 设计变更',
      relatedOplIssueIds: ['opl-a', 'opl-b'], selectedBomItemIds: [item.id!], standardBomSnapshot: [item], nonStandardBomSnapshot: [item], electricalBomSnapshot: [item] }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: draft, releasePackages: [publishedFormal(formalScope)],
      allowedScopes: [scope], preferredScope: scope, releaseItems: [item], drawingReviewCandidates: [{ candidateId: 'review', bomItemId: item.id,
        drawingDocumentId: 'drawing', drawingNumber: item.drawingNumber, name: item.name, modelRevision: 'W1', bomKinds: [item.kind], state: 'ApprovedCurrent', selectable: false }] },
      global: { stubs: { ReleaseOplPicker: { name: 'ReleaseOplPicker', props: ['modelValue', 'readonly'], template: '<div class="opl-picker-stub" />' } } } })
    expect(wrapper.findComponent({ name: 'ReleaseOplPicker' }).props('modelValue')).toEqual(['opl-a', 'opl-b'])
    await wrapper.findAll('button').find(button => button.text() === '编辑草稿')!.trigger('click')
    await flushPromises()
    const picker = wrapper.findComponent({ name: 'ReleaseOplPicker' })
    expect(picker.props('modelValue')).toEqual(['opl-a', 'opl-b'])
    picker.vm.$emit('update:modelValue', ['opl-b'])
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-30')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('updateDraft')?.[0]?.[1]).toMatchObject({ relatedOplIssueIds: ['opl-b'] })
    wrapper.unmount()
  })

  it.each(['StandardSupplement', 'ElectricalSupplement', 'NonStandardSupplement'] as const)('defaults %s to two additions and preserves the full snapshot toggle', async scope => {
    const previous = Array.from({ length: 28 }, (_, index) => frozenItem(`old-${index}`))
    const items = [...previous, frozenItem('new-1'), frozenItem('new-2')]
    const releasePackage = frozenPackage(items, scope)
    const snapshot = JSON.stringify(releasePackage)
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage, previousVersionItems: previous } })
    const rows = () => wrapper.findAll('.pdm-release-frozen-table tbody tr')
    const click = async (text: string) => wrapper.findAll('button').find(button => button.text().startsWith(text))!.trigger('click')
    expect(rows()).toHaveLength(2)
    expect(rows().map(row => row.findAll('td')[2]!.text())).toEqual(['new-1', 'new-2'])
    expect(wrapper.get('.pdm-release-diff-summary').text()).toContain('新增 2')
    expect(wrapper.findAll('.pdm-release-frozen-table th')).toHaveLength(11)
    await click('完整 BOM')
    expect(rows()).toHaveLength(30)
    expect(wrapper.findAll('.pdm-release-frozen-table th')).toHaveLength(10)
    expect(wrapper.find('[aria-label="审批快照显示方式"]').exists()).toBe(false)
    expect(rows()).toHaveLength(30)
    await click('本次变更')
    expect(rows()).toHaveLength(2)
    await click('完整 BOM')
    await wrapper.setProps({ releasePackage: { ...releasePackage, id: 'another-draft' } })
    expect(rows()).toHaveLength(2)
    expect(JSON.stringify(releasePackage)).toBe(snapshot)
    expect(wrapper.emitted('submit')).toBeUndefined()
    wrapper.unmount()
  })

  it('shows original and new values, explicitly marks deletions and has an unchanged empty state', async () => {
    const previous = [frozenItem('same'), frozenItem('modified'), frozenItem('deleted')]
    const releasePackage = frozenPackage([previous[0]!, { ...previous[1]!, quantity: 3, brand: '新品牌' }])
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage, previousVersionItems: previous } })
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['修改', '删除'])
    expect(wrapper.get('.pdm-frozen-change-details').text()).toContain('数量：1 → 3')
    expect(wrapper.get('.pdm-frozen-change-details').text()).toContain('品牌：国优 → 新品牌')
    const deleted = wrapper.findAll('.pdm-release-frozen-table tbody tr')[1]!
    expect(deleted.text()).toContain('当前发布范围已移除此项')
    expect(deleted.get('.release-target').text()).toBe('0')
    expect(deleted.find('button').exists()).toBe(false)
    await wrapper.setProps({ releasePackage: frozenPackage(previous) })
    expect(wrapper.get('.pdm-empty-info').text()).toContain('本次没有增补或变更内容')
    expect(wrapper.get('.pdm-empty-info').attributes('colspan')).toBe('11')
    wrapper.unmount()
  })

  it('does not treat wear-part or impact annotations as release changes', () => {
    const previous = [{ ...frozenItem('auxiliary'), isWearPart: false, impactStage: 'Assembly' as const }]
    const annotated = [{ ...previous[0]!, isWearPart: true, impactStage: 'Commissioning' as const }]
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: frozenPackage(annotated), previousVersionItems: previous } })

    expect(wrapper.get('.pdm-empty-info').text()).toContain('本次没有增补或变更内容')
    expect(wrapper.find('.release-change-tag').exists()).toBe(false)
  })

  it('paginates changes independently and resets pagination when switching the full BOM', async () => {
    const previous = [frozenItem('old')]
    const additions = Array.from({ length: 51 }, (_, index) => frozenItem(`new-${index}`))
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: frozenPackage([...previous, ...additions]), previousVersionItems: previous } })
    await wrapper.get('button[aria-label="固化快照下一页"]').trigger('click')
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr')).toHaveLength(1)
    await wrapper.findAll('button').find(button => button.text().startsWith('完整 BOM'))!.trigger('click')
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr')).toHaveLength(50)
    expect(wrapper.get('button[aria-label="固化快照上一页"]').attributes('disabled')).toBeDefined()
    wrapper.unmount()
  })

  it('shows total, previously released and new issue quantities and highlights existing comments', async () => {
    const item = { id: 'item-1', kind: 'Standard' as const, sequence: 1, drawingNumber: '1001', name: '平垫', quantity: 4, unit: '个', revision: 'W2', complete: true }
    const formal: ReleasePackageSummary = { id: 'formal', number: 'RP-FORMAL', state: '审批中', scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false, steps: [],
      standardBomSnapshot: [item], nonStandardBomSnapshot: [], electricalBomSnapshot: [] }
    const history: ReleasePackageSummary[] = [1, 3].map((quantity, index) => ({ ...formal, id: `long-${index}`, scope: 'StandardLongLead',
      state: '已发布', publishedAt: `2026-09-0${index + 1}T00:00:00Z`, standardBomSnapshot: [{ ...item, quantity, unit: index ? '个' : '001' }] }))
    const comments = vi.spyOn(api, 'listReleaseItemComments').mockResolvedValue([{ id: 'comment-1', releasePackageId: formal.id,
      bomItemId: item.id, materialKey: 'material:1001|个', materialCode: '1001', materialName: '平垫', comment: '请核对', createdBy: 'reviewer', createdAt: '2026-09-07T00:00:00Z' }])
    const wrapper = mount(ReleaseCenter, { props: { releasePackage: formal, releasePackages: history, token: 'test-token',
      username: 'reviewer', pending: false, progress: 0, error: '', canManage: false, canDecide: false } })
    try {
      await flushPromises()
      expect(wrapper.findAll('.pdm-release-frozen-table th').map(cell => cell.text())).toEqual(['序号', '物料编码', '物料名称', '型号', '版本', '品牌', '备注', 'BOM总量', '前期已发布', '本次新增下发', '批注', '紧急程度 / 需求日期'])
      expect(wrapper.findAll('.pdm-release-frozen-table tbody td').slice(7, 10).map(cell => cell.text())).toEqual(['4', '4', '0'])
      expect(wrapper.get('.pdm-item-comment-action').classes()).toContain('has-comments')
      expect(wrapper.get('.pdm-item-comment-action').text()).toBe('批注（1）')
      await wrapper.setProps({ releasePackage: { ...formal, wholeSetMultiplier: 3 } })
      expect(wrapper.findAll('.pdm-release-frozen-table tbody td').slice(7, 10).map(cell => cell.text())).toEqual(['12', '4', '8'])
      await wrapper.setProps({ releasePackages: [history[0]!] })
      expect(wrapper.findAll('.pdm-release-frozen-table tbody td').slice(7, 10).map(cell => cell.text())).toEqual(['12', '1', '11'])
      expect(wrapper.findAll('.pdm-release-frozen-table th')).toHaveLength(12)
      expect(wrapper.findAll('.pdm-release-frozen-table tbody td').slice(7, 10).map(cell => cell.text())).toEqual(['12', '1', '11'])
    } finally { wrapper.unmount(); comments.mockRestore() }
  })

  it('renders rejected and skipped approval steps with their real decision details', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-rejected', number: 'RP-REJECTED-001', state: '已退回', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [
        { id: 'task-1', stage: '机械工程师自检', assignee: 'engineer', decisionBy: 'engineer', status: 'approved', detail: '09/03 14:36', comment: '提交人自检' },
        { id: 'task-2', stage: '主设计审核', assignee: 'designer', decisionBy: 'designer', status: 'rejected', detail: '09/03 16:11', comment: '结构需修改' },
        { id: 'task-3', stage: '机械主管批准', assignee: 'supervisor', status: 'skipped', detail: '本轮未到达' },
      ],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'engineer', pending: false, progress: 0, error: '', canManage: false, canDecide: false,
      },
    })

    expect(wrapper.get('.release-workspace__info').text()).toContain('结构需修改')
    await wrapper.get('.step-rejected .flow-label').trigger('click')
    expect(wrapper.get('.flow-inspection').text()).toContain('结构需修改')
    await wrapper.get('.step-skipped .flow-label').trigger('click')
    expect(wrapper.get('.flow-inspection').text()).toContain('本轮未到达')
  })

  it('shows the completed approval state while publication continues in the background', () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-publishing', number: 'RP-PUBLISHING-001', state: '发布中', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: { releasePackage, username: 'designer', pending: false, progress: 0, error: '', canManage: false, canDecide: false },
    })

    expect(wrapper.get('.pdm-release-completion-status').text()).toContain('后台正在生成BOM发布资料')
    expect(wrapper.get('[aria-label="发布包信息"]').text()).toContain('审批完成 · 后台发布中')
  })

  it('shows the completed approval state while publication waits for conversion and supports retry', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-publishing', number: 'RP-PUBLISHING-001', state: '发布中', previewState: 'Pending', previewError: '转图连接超时', scope: 'NonStandardWithDrawing',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: true,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: { releasePackage, username: 'designer', pending: false, progress: 0, error: '', canManage: true, canDecide: false },
    })

    expect(wrapper.get('.pdm-release-completion-status').isVisible()).toBe(true)
    expect(wrapper.get('[aria-label="发布包信息"]').text()).toContain('审批完成 · 等待转图')
    expect(wrapper.get('.pdm-release-completion-status').text()).toContain('当前环节：等待图纸转换。最近一次转图错误：转图连接超时')
    const retry = wrapper.findAll('button').find(button => button.text() === '重试转图')!
    await retry.trigger('click')
    expect(wrapper.emitted('retryPreview')).toEqual([['release-publishing']])
  })

  it('requires a rejection reason and defaults blank approval comments to agreed', async () => {
    const review = vi.spyOn(api, 'requestJson').mockResolvedValue(progress())
    const emergency = vi.spyOn(api, 'getApprovalEmergencyCapability').mockResolvedValue({ canDecide: false })
    const releasePackage: ReleasePackageSummary = {
      id: 'release-current', number: 'RP-CURRENT-001', state: '审批中', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [{ id: 'task-current', stage: '主设计审核', assignee: 'designer', status: 'current', detail: '待处理' }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'designer', token: 'test', pending: false, progress: 0, error: '', canManage: false, canDecide: true,
      },
    })

    await wrapper.findAll('.release-workspace__actions button').find(button => button.text() === '退回')!.trigger('click')
    expect(wrapper.text()).toContain('请填写退回原因')
    expect(wrapper.emitted('decide')).toBeUndefined()
    await wrapper.findAll('.release-workspace__actions button').find(button => button.text() === '通过')!.trigger('click')
    expect(wrapper.emitted('decide')).toEqual([['task-current', 'Approved', '同意']])
    wrapper.unmount()
    review.mockRestore()
    emergency.mockRestore()
  })

  it('creates a scoped release and delegates assignees to the configured workflow', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        releaseItems: [frozenItem('scoped-change')],
        username: 'admin',
        pending: false,
        progress: 0,
        error: '',
        canManage: true,
        canDecide: true,
        releasePackages: [publishedFormal('StandardFormal')],
      },
    })
    await chooseReleaseType(wrapper, 'StandardSupplement')

    expect(wrapper.text()).not.toContain('仅输出选中的标准件')
    expect(wrapper.text()).not.toContain('发布包编号')
    expect(wrapper.text()).not.toContain('生效起始序列号')
    expect(wrapper.text()).not.toContain('生效截止序列号')
    expect(wrapper.find('input[aria-label*="变更单号"]').exists()).toBe(false)
    await wrapper.get('input[aria-label="变更原因 物料问题 / 交期不满足"]').setValue(true)
    await wrapper.get('input[aria-label="变更原因 客户原因 / 客户需求变更"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')

    const created = wrapper.emitted('create')?.[0]?.[0] as CreateReleasePackageInput
    expect(created.changeReason).toBe('物料问题 / 交期不满足；客户原因 / 客户需求变更')
    expect(created.scope).toBe('StandardSupplement')
    expect(created.selectedBomItemIds).toEqual(['scoped-change'])
    expect('number' in created).toBe(false)
    expect('changeNumber' in created).toBe(false)
    expect('effectiveSerialFrom' in created).toBe(false)
    expect('effectiveSerialTo' in created).toBe(false)
    expect(wrapper.text()).not.toContain('审批人由系统管理中的版本化模板自动解析')
  })

  it('directs new outside purchases to their own workflow and keeps the previous draft editable', async () => {
    const formal: ReleasePackageSummary = {
      id: 'formal-1', number: 'RP-FORMAL-1', state: '已发布', scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: true, locksDocuments: false, steps: [],
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      publishedAt: '2026-09-01T00:00:00Z', formalSupplementPolicySnapshotted: true,
      formalSupplementMaximumCount: 2, formalSupplementValidDays: null,
    }
    const used: ReleasePackageSummary = {
      id: 'supplement-1', number: 'RP-SUP-1', state: '已发布', scope: 'StandardSupplement', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: true, locksDocuments: false, steps: [],
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      changeReason: '正式补充', changeReasonSelections: [{ categoryCode: 'FormalSupplement', reasonCode: 'FormalSupplement', category: '正式补充', reason: '正式补充' }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement',
        releaseItems: [frozenItem('reason-change')],
        releasePackages: [formal, used], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardSupplement')

    expect(wrapper.text()).toContain('已发布 1/2 次')
    expect(wrapper.find('input[aria-label="变更原因 其他"]').exists()).toBe(false)
    expect(wrapper.get('.release-change-reason-picker').text()).not.toContain('计划外购买')
    expect(wrapper.text()).not.toContain('请至少选择一项')
    const formalReason = () => wrapper.get<HTMLInputElement>('input[aria-label="变更原因 正式补充"]')
    expect(formalReason().element.checked).toBe(false)
    await formalReason().setValue(true)
    expect(formalReason().element.checked).toBe(true)
    await formalReason().setValue(false)
    await wrapper.setProps({ releasePackages: [formal, used, { ...used, id: 'supplement-2', state: '审批中' }] })
    expect(formalReason().element.disabled).toBe(true)
    expect(wrapper.text()).toContain('次数已用完')
    await wrapper.setProps({ releasePackages: [{ ...formal, publishedAt: '2000-01-01T00:00:00Z', formalSupplementValidDays: 1 }] })
    expect(formalReason().element.disabled).toBe(true)
    expect(wrapper.text()).toContain('已超过')
    expect(wrapper.get<HTMLInputElement>('input[aria-label="变更原因 物料问题 / 交期不满足"]').element.disabled).toBe(false)
    await wrapper.setProps({ releasePackages: [formal, used] })
    await wrapper.setProps({ releasePackage: {
      ...used, id: 'legacy', state: '草稿', changeReason: '其他 / custom-repair-replacement',
      changeReasonSelections: [], selectedBomItemIds: ['reason-change'], standardBomSnapshot: [frozenItem('reason-change')],
    } })
    await wrapper.findAll('button').find(item => item.text() === '编辑草稿')!.trigger('click')
    const plannedOutsideGroup = wrapper.findAll('.release-change-reason-group')
      .find(group => group.get('strong').text() === '计划外')!
    expect(plannedOutsideGroup.text()).toContain('维修更换')
    expect(wrapper.get('.release-change-reason-picker').text()).toContain('丢失补订')
    expect(wrapper.get('.release-change-reason-picker').text()).toContain('报废补制')
    expect(wrapper.get('.release-change-reason-picker').text()).not.toContain('临时增购')
    expect(wrapper.get('.release-change-reason-picker').text()).not.toContain('非项目直接费用')
    const repair = wrapper.get('input[aria-label="变更原因 其他 / custom-repair-replacement"]')
    await repair.setValue(true)
    expect(wrapper.get('input[aria-label="变更原因 其他 / custom-loss-reorder"]').attributes()).toHaveProperty('disabled')
    expect(wrapper.get('input[aria-label="变更原因 正式补充"]').attributes()).toHaveProperty('disabled')
    expect(repair.attributes()).not.toHaveProperty('disabled')
    expect(wrapper.find('input[aria-label="其他具体原因"]').exists()).toBe(false)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect((wrapper.emitted('updateDraft')?.[0]?.[1] as CreateReleasePackageInput).changeReason).toBe('其他 / custom-repair-replacement')
    await wrapper.findAll('button').find(item => item.text() === '编辑草稿')!.trigger('click')
    await fillPackageDate(wrapper)
    await wrapper.get('input[aria-label="变更原因 其他 / custom-repair-replacement"]').setValue(false)
    await wrapper.get('input[aria-label="变更原因 其他"]').setValue(true)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')
    await wrapper.get('input[aria-label="其他具体原因"]').setValue('现场临时调整')
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).not.toHaveProperty('disabled')
    await wrapper.get('form').trigger('submit')
    expect((wrapper.emitted('updateDraft')?.[1]?.[1] as CreateReleasePackageInput).changeReason).toBe('其他 / 现场临时调整')
  })

  it('limits release types per BOM and submits the selected frozen package', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-electrical-1', number: 'RP-E-001', state: '草稿', steps: [], scope: 'ElectricalFormal',
      workflowCode: 'electrical-release', workflowVersion: 2, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomRevision: 'S-V01', electricalBomRevision: 'E-V02',
      standardBomSnapshot: [], nonStandardBomSnapshot: [],
      electricalBomSnapshot: [{ id: 'electrical-1', kind: 'Electrical', sequence: 1, drawingNumber: 'EL-001', name: '电气元件', specification: 'M18', brand: 'SMC', remark: '安装备注', quantity: 2, unit: '个', revision: 'W2', complete: true }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage,
        allowedScopes: ['ElectricalFormal', 'ElectricalSupplement'],
        previousVersionItems: [{ id: 'electrical-old', kind: 'Electrical', sequence: 1, drawingNumber: 'EL-001', name: '电气元件', quantity: 1, unit: '个', revision: 'W1', complete: true }],
        username: 'hardware-engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })

    expect(wrapper.get('.release-workspace__main [aria-label="审批固化快照"]').text()).toContain('发布 BOM')
    expect(wrapper.text()).toContain('电气发布审批 · 第2版')
    expect(wrapper.text()).not.toContain('electrical-release')
    expect(wrapper.text()).toContain('标准件：S-V01 · 非标件：未发布 · 电气件：E-V02')
    expect(wrapper.findAll('button').some(button => button.text() === '新建发布包')).toBe(false)
    expect(wrapper.text()).not.toContain('生效序列号')
    expect(wrapper.text()).toContain('EL-001')
    expect(wrapper.text()).toContain('修改 1')
    expect(wrapper.findAll('.pdm-release-frozen-table th').map(cell => cell.text())).toEqual(['序号', '物料编码', '物料名称', '型号', '版本', '品牌', '备注', 'BOM总量', '前期已发布', '本次新增下发', '批注', '紧急程度 / 需求日期'])
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr').at(0)!.findAll('td').map(cell => cell.text())).toEqual(['1', 'EL-001', '电气元件', 'M18', 'E-V02', 'SMC', '安装备注', '2', '0', '2', '批注', '普通 · 未设置'])
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr').at(0)!.findAll('td.is-release-centered')).toHaveLength(9)
    expect(wrapper.findAll('.pdm-release-frozen-table col')).toHaveLength(12)
    expect(wrapper.get('.release-workspace__actions').text()).toContain('提交审批')
    expect(wrapper.get('.release-workspace__info').text()).toContain(releasePackage.number)
    expect(wrapper.find('.release-workspace__main .pdm-release-summary').exists()).toBe(false)
    expect(wrapper.find('.release-workspace__main .pdm-release-frozen-snapshot').exists()).toBe(true)
    await wrapper.findAll('button').find(button => button.text() === '提交审批')!.trigger('click')
    expect(wrapper.emitted('submit')).toEqual([['release-electrical-1']])
  })

  it('shows long-lead batch revision without unrelated internal BOM hashes', () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-long-lead', number: 'RP-LL-001', state: '已发布', steps: [], scope: 'StandardLongLead',
      workflowCode: 'mechanical-release', workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomRevision: 'LL-ED75AF81', electricalBomRevision: 'E-4F53CDA1',
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'engineer', pending: false, progress: 0, error: '',
        canManage: true, canDecide: false,
      },
    })

    expect(wrapper.text()).toContain('标准件：长交期批次 LL-ED75AF81 · 非标件：不适用 · 电气件：不适用')
    expect(wrapper.text()).not.toContain('E-4F53CDA1')
  })

  it('lets release managers retry U9C automation for a published long-lead package', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-long-lead', number: 'RP-LL-001', state: '已发布', steps: [], scope: 'StandardLongLead',
      workflowCode: 'mechanical-release', workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'engineer', pending: false, progress: 0, error: '',
        canManage: true, canDecide: false,
      },
    })

    const retry = wrapper.findAll('button').find(button => button.text() === '重试U9C')
    expect(retry).toBeDefined()
    await retry!.trigger('click')
    expect(wrapper.emitted('retryU9')).toEqual([['release-long-lead']])
  })

  it('shows non-standard long-lead, formal and supplement scopes with the same controls as standard parts', async () => {
    const item: BomItem = { id: 'ns-1', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-001',
      name: '非标长交期件', quantity: 2, unit: '个', revision: 'W1', complete: true }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement'],
        preferredScope: 'NonStandardLongLead', releaseItems: [item], username: 'engineer',
        drawingReviewCandidates: [{ candidateId: 'review-ns-1', bomItemId: 'ns-1', drawingDocumentId: 'drawing-ns-1', drawingNumber: 'NS-001', name: '非标长交期件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent', selectable: false }],
        pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardLongLead')

    expect(wrapper.findAll('.release-mode-options button').map(button => button.attributes('title'))).toEqual([
      '非标件 · 长交期BOM发布', '非标件BOM + 图纸 · 正式发布', '非标件 · 增补/变更',
    ])
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('长交期 BOM')
    await wrapper.get('input[aria-label="选择长交期物料 NS-001"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    const created = wrapper.emitted<CreateReleasePackageInput[]>('create')![0]![0]!
    expect(created.scope).toBe('NonStandardLongLead')
    expect(created.selectedBomItemIds).toEqual(['ns-1'])
    expect(created.selectedBomItemQuantities).toEqual({ 'ns-1': 2 })
  })

  it('缺少关联图纸的物料可顺延，其余随包审核', async () => {
    const approved: BomItem = { id: 'ns-ok', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-200',
      name: '已批准件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-ok' }
    const pending: BomItem = { id: 'ns-pending', kind: 'NonStandard', sequence: 2, drawingNumber: 'NS-201',
      name: '待审图件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-pending' }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardWithDrawing'], preferredScope: 'NonStandardWithDrawing',
        releaseItems: [approved, pending], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
        drawingReviewCandidates: [
          { candidateId: 'review-ok', bomItemId: 'ns-ok', modelDocumentId: 'model-ok', drawingDocumentId: 'drawing-ok', drawingNumber: 'NS-200', name: '已批准件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent', selectable: false },
          { candidateId: 'review-pending', bomItemId: 'ns-pending', modelDocumentId: 'model-pending', drawingNumber: 'NS-201', name: '待审图件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'Ready', reason: '当前工程图尚未发起审核', selectable: true },
        ],
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardWithDrawing')

    expect(wrapper.find('input[aria-label="本次发布物料 NS-201"]').exists()).toBe(false)
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-01')
    await wrapper.get('.pdm-formal-unavailable-toggle').trigger('click')
    const blocked = wrapper.get<HTMLInputElement>('input[aria-label="本次发布物料 NS-201"]')
    expect(blocked.element.disabled).toBe(true)
    expect(blocked.element.checked).toBe(false)
    expect(wrapper.text()).toContain('缺少关联图纸')
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeUndefined()
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'NonStandardWithDrawing',
      selectedBomItemIds: ['ns-ok'],
    })
    wrapper.unmount()
  })

  it('缺少关联图纸的空料号物料默认隐藏，合格物料可提交', async () => {
    const approved: BomItem = { id: 'ns-ok', kind: 'NonStandard', sequence: 1, drawingNumber: '',
      name: '已批准件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-ok' }
    const pending: BomItem = { id: 'ns-pending', kind: 'NonStandard', sequence: 2, drawingNumber: '',
      name: '待审图件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-pending' }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardWithDrawing'], preferredScope: 'NonStandardWithDrawing',
        releaseItems: [approved, pending], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
        drawingReviewCandidates: [
          { candidateId: 'review-ok', bomItemId: 'ns-ok', modelDocumentId: 'model-ok', drawingDocumentId: 'drawing-ok', drawingNumber: '', name: '已批准件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent', selectable: false },
          { candidateId: 'review-pending', bomItemId: 'ns-pending', modelDocumentId: 'model-pending', drawingNumber: '', name: '待审图件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'Ready', reason: '当前工程图尚未发起审核', selectable: true },
        ],
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardWithDrawing')

    expect(wrapper.find('input[aria-label="本次发布物料 待审图件"]').exists()).toBe(false)
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-01')
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeUndefined()
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'NonStandardWithDrawing',
      selectedBomItemIds: ['ns-ok'],
    })
    wrapper.unmount()
  })

  it.each(['NonStandardWithDrawing', 'StandardLongLead'] as const)('%s 新建时整包需求日期留空，计划装配日期不会自动带入', async scope => {
    const plan = { tasks: [{ stage: 'Assembly', plannedStart: '2026-11-02' }] }
    const readPlan = vi.spyOn(api, 'readProjectPlan').mockResolvedValue(plan as never)
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, projectId: 'project-1', token: 'test-token', allowedScopes: [scope], preferredScope: scope,
        releaseItems: [frozenItem('ns-formal')], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
      },
    })
    try {
      await flushPromises()
      expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '')
      expect(wrapper.get('.release-delivery-date .pdm-release-required').text()).toBe('*')
      expect(wrapper.get('.release-delivery-date').text()).not.toContain('必填')
      expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
      expect(readPlan).not.toHaveBeenCalled()
    } finally {
      readPlan.mockRestore()
      wrapper.unmount()
    }
  })

  it('keeps the release type, priority buttons and demand date in the release parameter pane', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardWithDrawing'], preferredScope: 'NonStandardWithDrawing',
        releaseItems: [frozenItem('ns-formal')], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardWithDrawing')

    expect(wrapper.get('.release-workspace__info [aria-label="发布参数"]').classes()).toContain('pdm-release-create-header')
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('NonStandardWithDrawing')
    const priorities = wrapper.findAll('.release-delivery-row .release-priority-options button')
    expect(priorities.map(button => button.attributes('data-tone'))).toEqual(['neutral', 'orange', 'red'])
    expect(priorities.map(button => button.attributes('aria-pressed'))).toEqual(['true', 'false', 'false'])
    await priorities[2]!.trigger('click')
    expect(priorities.map(button => button.attributes('aria-pressed'))).toEqual(['false', 'false', 'true'])
    expect(wrapper.find('.release-delivery-row input[aria-label="整包需求日期"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
    expect(wrapper.get('.release-workspace__actions .pdm-release-draft-actions button').attributes('form')).toBe(wrapper.get('form').attributes('id'))
    wrapper.unmount()
  })

  it('does not fill a default delivery date when there is no plan', async () => {
    const readPlan = vi.spyOn(api, 'readProjectPlan').mockResolvedValue(null)
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, projectId: 'project-1', token: 'test-token', allowedScopes: ['NonStandardWithDrawing'], preferredScope: 'NonStandardWithDrawing',
        releaseItems: [frozenItem('ns-formal')], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardWithDrawing')

    try {
      await flushPromises()
      expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '')
    } finally {
      readPlan.mockRestore()
      wrapper.unmount()
    }
  })

  it('未关联图纸的非标件不能纳入审核包', async () => {
    const item: BomItem = { id: 'ns-unreviewed', kind: 'NonStandard', sequence: 1, drawingNumber: '',
      name: '待审图非标件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-unreviewed' }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardLongLead'], preferredScope: 'NonStandardLongLead',
        releaseItems: [item], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
        drawingReviewCandidates: [{ candidateId: 'review-unreviewed', bomItemId: 'ns-unreviewed', modelDocumentId: 'model-unreviewed', drawingNumber: '', name: '待审图非标件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'Ready', reason: '当前工程图尚未发起审核', selectable: true }],
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardLongLead')

    const selector = 'input[aria-label="选择长交期物料 待审图非标件"]'
    expect(wrapper.find(selector).exists()).toBe(false)
    await wrapper.get('.pdm-formal-unavailable-toggle').trigger('click')
    const checkbox = wrapper.get(selector)
    expect(checkbox.attributes()).toHaveProperty('disabled')
    expect(wrapper.text()).toContain('缺少关联图纸')
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')
    await checkbox.setValue(true)
    expect(wrapper.emitted('create')).toBeUndefined()
  })

  it('does not override current review status with a historical approved package', async () => {
    const item: BomItem = { id: 'ns-approved', kind: 'NonStandard', sequence: 1, drawingNumber: 'NS-100',
      name: '已批准非标件', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model-approved' }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['NonStandardLongLead'], preferredScope: 'NonStandardLongLead',
        releaseItems: [item], username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
        drawingReviewCandidates: [{ candidateId: 'review-approved', bomItemId: 'ns-approved', modelDocumentId: 'model-approved', drawingDocumentId: 'drawing-approved', drawingNumber: 'NS-100', name: '已批准非标件', bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'InReview', reason: '已在其他审核单中', selectable: false }],
        drawingReviews: [{
          id: 'review-approved', projectId: 'project-1', number: 'DR-1', state: 'WritingProperties', createdBy: 'submitter', createdAt: '2026-09-19T00:00:00Z', markups: [],
          items: [{
            id: 'item-approved', packageId: 'review-approved', bomItemId: 'ns-approved', drawingNumber: 'NS-100', name: '已批准非标件',
            modelDocumentId: 'model-approved', modelVersionId: 'v1', modelRevision: 'W1', modelSha256: 'A'.repeat(64), modelCreatedBy: 'designer',
            drawingDocumentId: 'drawing-approved', drawingVersionId: 'v1', drawingRevision: 'W1', drawingSha256: 'B'.repeat(64), drawingCreatedBy: 'designer',
            modelState: 'NotRequired', drawingState: 'Approved', effectiveModelVersionId: 'v1', effectiveDrawingVersionId: 'v1',
          }],
        }],
      },
    })
    await chooseReleaseType(wrapper, 'NonStandardLongLead')

    const checkbox = wrapper.get('input[aria-label="选择长交期物料 NS-100"]')
    expect(checkbox.attributes('disabled')).toBeUndefined()
    expect(wrapper.text()).toContain('随发布包审核')
    expect(wrapper.text()).not.toContain('图纸已批准')
    await wrapper.setProps({ drawingReviewCandidates: [{ ...wrapper.props('drawingReviewCandidates')![0]!, state: 'ApprovedCurrent' }] })
    expect(checkbox.attributes('disabled')).toBeUndefined()
    expect(wrapper.text()).toContain('随发布包审核')
  })

  it('lets the current assignee decide or transfer without showing the withdraw action', () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-main-designer', number: 'RP-M-001', state: '审批中', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [{ id: 'task-main-designer', stage: '主设计审核', assignee: 'main-designer', status: 'current', detail: '待处理' }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'main-designer', pending: false, progress: 0, error: '',
        canManage: true, canDecide: true,
      },
    })

    expect(wrapper.findAll('.release-workspace__actions button').map(button => button.text())).toEqual(['退回', '转交', '通过'])
    expect(wrapper.findAll('button').some(button => button.text() === '撤回审批')).toBe(false)
  })

  it('lets a rejected package be withdrawn back to draft so the BOM can be re-bound', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-rejected-withdraw', number: 'RP-R-002', state: '已退回', scope: 'NonStandardWithDrawing',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: true,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [{ id: 'task-supervisor', stage: '机械主管批准', assignee: 'supervisor', status: 'rejected', detail: '已退回' }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'initiator', pending: false, progress: 0, error: '',
        canManage: true, canDecide: false,
      },
    })

    const withdraw = wrapper.get('.release-workspace__actions')
    expect(withdraw.text()).not.toContain('退回后撤回：发布包恢复为草稿')
    await withdraw.findAll('button').find(button => button.text() === '撤回为草稿')!.trigger('click')
    expect(wrapper.emitted('withdraw')).toEqual([['release-rejected-withdraw']])
    wrapper.unmount()
  })

  it('places the withdraw action in the top workflow area used by approval decisions', () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-withdraw', number: 'RP-W-001', state: '待批准', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      steps: [{ id: 'task-supervisor', stage: '机械主管批准', assignee: 'supervisor', status: 'current', detail: '待处理' }],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'initiator', pending: false, progress: 0, error: '',
        canManage: true, canDecide: false,
      },
    })

    expect(wrapper.get('.release-workspace__actions').text()).toBe('撤回审批')
    expect(wrapper.text()).not.toContain('撤回后当前BOM版本恢复为草稿。')
    expect(wrapper.find('.release-workspace__content .pdm-withdraw-decision').exists()).toBe(false)
  })

  it('uses the preferred release type and preserves an entered date when the type changes', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardLongLead', 'StandardFormal', 'StandardSupplement'],
        preferredScope: 'StandardFormal',
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })

    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardFormal')
    expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '')
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    await fillPackageDate(wrapper)
    await chooseReleaseType(wrapper, 'StandardLongLead')
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardLongLead')
    await wrapper.setProps({ allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement', releasePackages: [publishedFormal('StandardFormal')] })
    expect(wrapper.findAll('.release-mode-options button:disabled').map(button => button.attributes('value')))
      .toEqual(['StandardLongLead', 'StandardFormal'])
    await chooseReleaseType(wrapper, 'StandardFormal')
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardSupplement')
    expect(wrapper.get('input[aria-label="整包需求日期"]').element).toHaveProperty('value', '2026-11-12')
  })

  it('首次发布可选增补/变更，正式发布后仍显示长交期与正式发布并置灰', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardLongLead', 'StandardFormal', 'StandardSupplement'],
        preferredScope: 'StandardLongLead',
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })

    expect(wrapper.findAll('.release-mode-options button').map(button => button.attributes('title')))
      .toEqual(['标准件 · 长交期BOM发布', '标准件 · 正式发布', '标准件 · 增补/变更'])
    expect(wrapper.findAll('.release-mode-options button:enabled')).toHaveLength(3)

    await wrapper.setProps({
      releasePackages: [{
        id: 'release-formal', number: 'RP-S-001', state: '已发布', scope: 'StandardFormal', workflowVersion: 1,
        selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false, publishedAt: '2026-09-01T00:00:00Z',
        standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], steps: [],
      }],
    })
    expect(wrapper.findAll('.release-mode-options button:disabled').map(button => button.attributes('title')))
      .toEqual(['标准件 · 长交期BOM发布', '标准件 · 正式发布'])
    expect(wrapper.findAll('.release-mode-options button:enabled').map(button => button.attributes('title')))
      .toEqual(['标准件 · 增补/变更'])
  })

  it.each([
    ['Standard', 'StandardLongLead', 'StandardFormal', 'StandardSupplement'],
    ['Electrical', 'ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement'],
    ['NonStandard', 'NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement'],
  ] as const)('%s 无正式版时增补由用户勾选，草稿回填原范围，首次增补后长交期与正式发布置灰', async (kind, longLead, formal, scope) => {
    const items = ['A', 'B'].map(id => ({ ...frozenItem(id), kind }))
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      preferredScope: longLead, allowedScopes: [longLead, formal, scope], releaseItems: items,
      bomMultiplier: 3, initialBomItemIds: ['A'], releasePackages: [
        publishedFormal(kind === 'Standard' ? 'ElectricalFormal' : 'StandardFormal'),
        { ...publishedFormal(formal), state: '已退回' },
        { ...publishedFormal(scope), state: '审批中' },
      ] } })
    const selectType = (value: string) => wrapper.get(`.release-mode-options button[value="${value}"]`).trigger('click')
    const selection = () => wrapper.findAll('.is-supplement tbody input[type="checkbox"]').map(input => (input.element as HTMLInputElement).checked)
    await selectType(scope)
    expect(selection()).toEqual([false, false])
    expect(wrapper.get('input[aria-label="变更原因 正式补充"]').attributes('disabled')).toBeDefined()
    await wrapper.setProps({ initialBomItemIds: undefined, drawingReviewCandidates: items.map(item => ({
      candidateId: item.id!, bomItemId: item.id, drawingDocumentId: 'drawing-' + item.id,
      drawingNumber: item.drawingNumber, name: item.name, bomKinds: [kind], modelRevision: 'W1',
      state: 'ApprovedCurrent' as const, selectable: false,
    })) })
    expect(selection()).toEqual([false, false])
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    await wrapper.get('input[aria-label="本次纳入 B"]').setValue(true)
    const extra = { ...frozenItem('C'), kind }
    await wrapper.setProps({ releaseItems: [...items, extra], releasePackages: [] })
    expect(selection()).toEqual([false, true, false])
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ scope, selectedBomItemIds: ['B'], wholeSetMultiplier: 3 })
    await selectType(formal)
    await selectType(scope)
    expect(selection()).toEqual([false, false, false])
    const draft = { ...frozenPackage([items[1]!], scope), selectedBomItemIds: ['B'], changeReason: '设计问题 / 设计变更' }
    await wrapper.setProps({ releasePackage: draft })
    await wrapper.findAll('button').find(button => button.text() === '编辑草稿')!.trigger('click')
    expect(selection()).toEqual([false, true, false])
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('updateDraft')?.[0]?.[1]).toMatchObject({ selectedBomItemIds: ['B'] })
    wrapper.unmount()

    const next = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, preferredScope: longLead,
      allowedScopes: [longLead, formal, scope], releaseItems: items, previousVersionItems: [items[1]!],
      releasePackages: [{ ...draft, state: '已发布', publishedAt: '2026-12-26T11:00:00Z' }] } })
    expect(next.findAll('.release-mode-options button').map(item => item.attributes('value'))).toEqual([longLead, formal, scope])
    expect(next.findAll('.release-mode-options button:disabled').map(item => item.attributes('value'))).toEqual([longLead, formal])
    expect(next.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe(scope)
    expect(next.findAll('.is-supplement tbody tr')).toHaveLength(1)
    expect(next.get('input[aria-label="本次纳入 A"]').element).toHaveProperty('checked', false)
    expect(next.get('input[aria-label="变更原因 正式补充"]').attributes('disabled')).toBeDefined()
    next.unmount()
  })

  it.each(['StandardFormal', 'StandardSupplement'] as const)('已有 %s 发布基准时默认选增补，无长交期或正式发布的物料校验请求', async baseline => {
    const check = vi.spyOn(api, 'getReleaseItemIssues').mockResolvedValue({})
    const plan = vi.spyOn(api, 'readProjectPlan').mockResolvedValue(null)
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, projectId: 'p1', token: 'token',
      releasePackage: null, releasePackages: [publishedFormal(baseline)], releaseItems: [frozenItem('A')],
      preferredScope: 'StandardLongLead', allowedScopes: ['StandardLongLead', 'StandardFormal', 'StandardSupplement'],
    } })
    try {
      await flushPromises()
      expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes('value')).toBe('StandardSupplement')
      expect(wrapper.get('input[aria-label="本次纳入 A"]').element).toHaveProperty('checked', baseline === 'StandardFormal')
      expect(check).not.toHaveBeenCalled()
    } finally {
      wrapper.unmount()
      check.mockRestore()
      plan.mockRestore()
    }
  })

  it('首次增补直接抵扣已发长交期，第二次以首次增补总量比较，不重复抵扣', async () => {
    const item = { ...frozenItem('B'), quantity: 6 }
    const early = { ...publishedFormal('StandardLongLead'), standardBomSnapshot: [{ ...item, quantity: 4 }] }
    const first = { ...frozenPackage([item]), selectedBomItemIds: ['B'], state: '已发布', publishedAt: '2026-12-01T00:00:00Z' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: first, releasePackages: [early, first] } })
    const value = (header: string) => {
      const labels = wrapper.findAll('.pdm-release-frozen-table th').map(cell => cell.text())
      return wrapper.get('.pdm-release-frozen-table tbody tr').findAll('td')[labels.indexOf(header)]!.text()
    }
    expect(value('原数量')).toBe('0')
    expect(wrapper.text()).not.toContain('对比上次发布基准')
    expect(value('首次提前抵扣')).toBe('4')
    expect(value('增减')).toBe('+2')
    await wrapper.setProps({ previousVersionItems: [item], releasePackage: {
      ...frozenPackage([{ ...item, quantity: 7 }]), id: 'second', selectedBomItemIds: ['B'],
    } })
    expect(value('原数量')).toBe('6')
    expect(wrapper.text()).toContain('对比上次发布基准')
    expect(value('增减')).toBe('+1')
    wrapper.unmount()
  })

  it('keeps one fixed header and detail table while switching standard release types', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardLongLead', 'StandardFormal', 'StandardSupplement'],
        preferredScope: 'StandardLongLead',
        standardItems: [
          { id: 'item-current', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '当前件', specification: 'M12', brand: 'SMC', quantity: 2, unit: '个', revision: 'W2', complete: true },
        ],
        previousVersionItems: [
          { id: 'item-previous', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '当前件', specification: 'M12', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardLongLead')

    const header = wrapper.get('.pdm-release-create-header').element
    const parameterSlot = wrapper.get('.pdm-release-parameter-slot').element
    const detail = wrapper.get('.release-detail-picker').element
    const table = wrapper.get('.release-detail-picker table').element
    const columnHeaders = wrapper.findAll('.release-detail-picker th').map(cell => cell.text())
    expect(wrapper.findAll('.release-detail-picker col')).toHaveLength(12)
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td.is-release-centered')).toHaveLength(6)

    await wrapper.get('.release-mode-options button[value="StandardFormal"]').trigger('click')
    expect(wrapper.get('.pdm-release-create-header').element).toBe(header)
    expect(wrapper.get('.pdm-release-parameter-slot').element).toBe(parameterSlot)
    expect(wrapper.get('.release-detail-picker').element).toBe(detail)
    expect(wrapper.get('.release-detail-picker table').element).toBe(table)
    expect(wrapper.findAll('.release-detail-picker th').map(cell => cell.text())).toEqual([...columnHeaders.slice(0,6), 'BOM总量', '本次下发', ...columnHeaders.slice(8)])
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('正式发布 · 已选')
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td.is-release-centered')).toHaveLength(6)

    // 正式发布完成后增补/变更继续保留逐项交付字段。
    await wrapper.setProps({ releasePackages: [publishedFormal('StandardFormal')] })
    expect(wrapper.get('.pdm-release-create-header').element).toBe(header)
    expect(wrapper.get('.pdm-release-parameter-slot').element).toBe(parameterSlot)
    expect(wrapper.get('.release-detail-picker').element).toBe(detail)
    expect(wrapper.get('.release-detail-picker table').element).toBe(table)
    expect(wrapper.findAll('.release-detail-picker th').map(cell => cell.text())).toEqual([...columnHeaders.slice(0, 6), '单套数量', '变更行总量', ...columnHeaders.slice(8, -2), '变更明细', ...columnHeaders.slice(-2)])
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('本次变更 · 已选')
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td.is-release-centered')).toHaveLength(6)
  })

  it('places draft action beside release type and renders long-lead items as a selectable list', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardLongLead'],
        standardItems: [
          { id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '长交期件', specification: 'M12', brand: 'SMC', remark: '提前采购', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardLongLead')

    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').text()).toBe('创建草稿')
    expect(wrapper.text()).toContain('备注')
    expect(wrapper.get('textarea').attributes()).not.toHaveProperty('required')
    expect(wrapper.findAll('.release-detail-picker th').map(cell => cell.text())).toEqual(['标记', '序号', '物料编码', '名称', '型号', '品牌', '可发布', '本次下发', '备注', '状态', '紧急', '需求时间'])
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td').slice(1).map(cell => cell.text())).toEqual(['1', 'STD-001', '长交期件个', 'M12', 'SMC', '1', '—', '提前采购', '剩余可发布', '普通优先紧急', ''])
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')

    await wrapper.get('input[aria-label="选择长交期物料 STD-001"]').setValue(true)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')).toBeUndefined()
    await fillPackageDate(wrapper)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).not.toHaveProperty('disabled')
  })

  it('summarizes long-lead candidates, subtracts published quantities, and submits only the remainder', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardLongLead'],
        standardItems: [
          { id: 'current-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '部分已发布件', quantity: 4, unit: '个', revision: 'W1', complete: true },
          { id: 'candidate-1', kind: 'Standard', sequence: 3, drawingNumber: 'STD-002', name: '待发布件', specification: 'M8', brand: 'FESTO', quantity: 3, unit: '个', revision: 'W1', complete: true },
          { id: 'candidate-2', kind: 'Standard', sequence: 4, drawingNumber: 'STD-002', name: '待发布件', specification: 'M8', brand: 'FESTO', quantity: 4, unit: '个', revision: 'W1', complete: true },
          { id: 'fully-published-1', kind: 'Standard', sequence: 5, drawingNumber: 'STD-003', name: '全部已发布件', quantity: 2, unit: '个', revision: 'W1', complete: true },
        ],
        longLeadPublishedItems: [
          { id: 'published-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '部分已发布件', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'published-2', kind: 'Standard', sequence: 2, drawingNumber: 'STD-003', name: '全部已发布件', quantity: 2, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardLongLead')

    expect(wrapper.get('.release-detail-pagination').text()).toContain('共 2 条 · 50 条/页')
    const rows = wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows).toHaveLength(2)
    expect(wrapper.text()).not.toContain('STD-003')
    expect(rows.at(0)!.findAll('td').slice(1).map(cell => cell.text())).toEqual(['1', 'STD-001', '部分已发布件个', '—', '—', '3', '—', '—', '剩余可发布', '普通优先紧急', ''])
    expect(rows.at(1)!.findAll('td').slice(1).map(cell => cell.text())).toEqual(['2', 'STD-002', '待发布件个', 'M8', 'FESTO', '7', '—', '—', '剩余可发布', '普通优先紧急', ''])

    await wrapper.get('input[aria-label="选择长交期物料 STD-001"]').setValue(true)
    await wrapper.get('input[aria-label="选择长交期物料 STD-002"]').setValue(true)
    await wrapper.get('input[aria-label="本次发布数量 STD-001"]').setValue('2')
    await wrapper.get('input[aria-label="本次发布数量 STD-002"]').setValue('5')
    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'StandardLongLead',
      selectedBomItemIds: ['current-1', 'candidate-1', 'candidate-2'],
      selectedBomItemQuantities: { 'current-1': 2, 'candidate-1': 3, 'candidate-2': 2 },
    })
  })

  it('edits only a draft package and keeps the release scope immutable', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'draft-long-lead', number: 'RP-LL-DRAFT', state: '草稿', steps: [], scope: 'StandardLongLead',
      workflowCode: 'mechanical-release', workflowVersion: 1, selectedBomItemIds: ['item-1'], createsManufacturingBaseline: false, locksDocuments: false,
      changeReason: '原备注', standardBomRevision: 'LL-OLD',
      standardBomSnapshot: [{ id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '长交期件', quantity: 2, unit: '个', revision: 'W1', complete: true }],
      nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, allowedScopes: ['StandardLongLead'],
        standardItems: [{ id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '长交期件', quantity: 5, unit: '个', revision: 'W1', complete: true }],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
      },
    })

    await wrapper.get('button').trigger('click')
    expect(wrapper.get('.release-mode-options button[aria-pressed="true"]').attributes()).toHaveProperty('disabled')
    expect((wrapper.get('input[aria-label="本次发布数量 STD-001"]').element as HTMLInputElement).value).toBe('2')
    await wrapper.get('input[aria-label="本次发布数量 STD-001"]').setValue('1')
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-10-09')
    await wrapper.get('textarea').setValue('调整数量')
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')

    expect(wrapper.emitted('updateDraft')).toEqual([['draft-long-lead', {
      changeReason: '调整数量', selectedBomItemIds: ['item-1'], selectedBomItemQuantities: { 'item-1': 1 }, wholeSetMultiplier: 1,
      confirmedRemovedBomItemIds: [], relatedOplIssueIds: [],
      drawingPriority: 'Normal', drawingRequiredOn: '2026-10-09', drawingDeliveryOverrides: {}, bomItemDeliveryOverrides: {},
    }]])
  })

  it('confirms before deleting a draft package', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: {
          id: 'draft-delete', number: 'RP-DRAFT-DELETE', state: '草稿', steps: [], scope: 'StandardFormal',
          workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
          standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
        },
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
      },
    })

    await wrapper.findAll('button').find(button => button.text() === '删除草稿')!.trigger('click')
    expect(confirm).toHaveBeenCalledOnce()
    expect(wrapper.emitted('deleteDraft')).toEqual([['draft-delete']])
    confirm.mockRestore()
  })

  it('paginates long-lead items at 50 rows per page', async () => {
    const standardItems = Array.from({ length: 55 }, (_, index) => ({
      id: `item-${index + 1}`, kind: 'Standard' as const, sequence: index + 1,
      drawingNumber: `STD-${String(index + 1).padStart(3, '0')}`, name: `标准件${index + 1}`,
      quantity: 1, unit: '个', revision: 'W1', complete: true,
    }))
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['StandardLongLead'], standardItems,
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardLongLead')

    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(50)
    expect(wrapper.get('.release-detail-pagination').text()).toContain('共 55 条 · 50 条/页')
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(49)!.findAll('td').at(1)!.text()).toBe('50')

    await wrapper.get('button[aria-label="发布明细下一页"]').trigger('click')
    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(5)
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td').at(1)!.text()).toBe('51')
  })

  it('defaults formal items to selected and can defer a whole summarized material group', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardFormal'],
        preferredScope: 'StandardFormal',
        standardItems: [
          { id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '提前采购件', specification: 'M12', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'item-2', kind: 'Standard', sequence: 2, drawingNumber: 'STD-001', name: '提前采购件', specification: 'M12', brand: 'SMC', quantity: 3, unit: '个', revision: 'W1', complete: true },
          { id: 'item-3', kind: 'Standard', sequence: 3, drawingNumber: 'STD-002', name: '普通件', specification: 'M8', brand: 'FESTO', quantity: 2, unit: '个', revision: 'W1', complete: true },
        ],
        longLeadPublishedItems: [
          { id: 'published-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '提前采购件', specification: 'M12', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardFormal')

    expect(wrapper.text()).toContain('正式发布 · 已选 2 / 2 项')
    expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
    const rows = wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows).toHaveLength(2)
    expect(rows.at(0)!.findAll('td').map(cell => cell.text())).toEqual(['', '1', 'STD-001', '提前采购件个', 'M12', 'SMC', '4', '3', '—', '已发布 1/4', '普通优先紧急', ''])
    expect(rows.at(1)!.text()).toContain('本次发布')
    expect(wrapper.findAll('input[aria-label^="本次发布物料"]').every(input => (input.element as HTMLInputElement).checked)).toBe(true)

    await wrapper.get('input[aria-label="本次发布物料 STD-001"]').setValue(false)
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('已选 1 / 2 项')
    expect(rows.at(0)!.findAll('td').at(7)!.text()).toBe('—')
    expect(rows.at(0)!.text()).toContain('本次不发布')
    await wrapper.get('select[aria-label="STD-002紧急程度"]').setValue('Urgent')
    const date = wrapper.get('input[aria-label="STD-002需求时间"]')
    await date.trigger('focus')
    await date.setValue('2026-11-03')
    await date.trigger('keydown', { key: 'Enter', code: 'Enter' })
    await date.trigger('blur')
    await flushPromises()
    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'StandardFormal',
      selectedBomItemIds: ['item-3'],
      bomItemDeliveryOverrides: { 'item-3': { priority: 'Urgent', requiredOn: '2026-11-03' } },
    })

    await wrapper.get('input[aria-label="本次发布物料 STD-002"]').setValue(false)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes()).toHaveProperty('disabled')
  })

  it('locks parts already published in full so they are not published again', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardFormal'],
        preferredScope: 'StandardFormal',
        standardItems: [
          { id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '已提前发布件', specification: '12X14', brand: 'UPTON', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'item-2', kind: 'Standard', sequence: 2, drawingNumber: 'STD-002', name: '普通件', specification: 'M8', brand: 'FESTO', quantity: 2, unit: '个', revision: 'W1', complete: true },
        ],
        longLeadPublishedItems: [
          { id: 'published-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '已提前发布件', specification: '12X14', brand: 'UPTON', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardFormal')

    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('已选 2 / 2 项')
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('1 项已发布不再重复下发')
    const rows = wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows.at(0)!.findAll('td').map(cell => cell.text())).toEqual(['', '1', 'STD-001', '已提前发布件个', '12X14', 'UPTON', '1', '0', '—', '已发布 1/1', '普通优先紧急', ''])

    const published = wrapper.get('input[aria-label="本次发布物料 STD-001"]')
    expect((published.element as HTMLInputElement).checked).toBe(true)
    expect((published.element as HTMLInputElement).disabled).toBe(true)
    await published.setValue(false)
    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('已选 2 / 2 项')

    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'StandardFormal',
      selectedBomItemIds: ['item-1', 'item-2'],
    })
  })

  it('takes demand from the BOM without a set editor on the release form', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['StandardFormal'], preferredScope: 'StandardFormal',
        standardItems: [{ id: 'item-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '标准件', quantity: 2, unit: '001', revision: 'W1', complete: true }],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardFormal')

    await wrapper.setProps({ bomMultiplier: 3 })
    expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
    const totalQuantityCell = wrapper.findAll('.release-detail-picker tbody td').at(7)!
    expect(totalQuantityCell.text()).toBe('6')
    expect(totalQuantityCell.classes()).toContain('is-release-multiplied')
    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')

    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ wholeSetMultiplier: 3, releaseSets: 3, expectedPublishedSets: 0 })
    expect((wrapper.props('standardItems') ?? [])[0]?.quantity).toBe(2)
  })

  it('formal release deducts prior quantity after applying the BOM multiplier and normalizing unit aliases', async () => {
    const item = { ...frozenItem('multiplier-formal'), drawingNumber: '1001', quantity: 4, unit: '001' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardFormal'], preferredScope: 'StandardFormal', standardItems: [item],
      bomMultiplier: 3, longLeadPublishedItems: [{ ...item, unit: '个' }] } })
    await chooseReleaseType(wrapper, 'StandardFormal')
    const row = wrapper.get('.release-detail-picker tbody tr')
    expect(row.findAll('td')[6]!.text()).toBe('12')
    expect(row.findAll('td')[7]!.text()).toBe('8')
    expect(row.get('input[type="checkbox"]').attributes('disabled')).toBeUndefined()
    expect(row.text()).toContain('已发布 4/12')
    wrapper.unmount()
  })

  it.each(['StandardLongLead','StandardFormal'] as const)('%s does not deduct quantities from a different unit even when tracking identity matches', async scope => {
    const item = {...frozenItem('unit-current'),drawingNumber:'1001',unit:'004',quantity:5,releaseTrackingId:'unit-tracking'}
    const prior = {...item,id:'unit-prior',unit:'001',quantity:10}
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:null,allowedScopes:[scope],preferredScope:scope,
      releaseItems:[item],longLeadPublishedItems:[prior]}})
    await chooseReleaseType(wrapper, scope)
    expect(wrapper.get('.release-detail-picker tbody tr').findAll('td')[6]!.text()).toBe('5')
    if(scope==='StandardFormal')expect(wrapper.get('.release-detail-picker tbody tr').findAll('td')[7]!.text()).toBe('5')
    wrapper.unmount()
  })

  it('long-lead release expands compact instances and allocates total quantities using the BOM multiplier', async () => {
    const first = { ...frozenItem('early-a'), drawingNumber:'1001', unit:'001', quantity:0.5 }
    const second = { ...first, id:'early-b', quantity:1.5 }
    const read = vi.spyOn(api,'getBomInstances').mockResolvedValue([first,second])
    const check = vi.spyOn(api,'getReleaseItemIssues').mockResolvedValue({ 'early-a': [], 'early-b': [] })
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:null,projectId:'project',token:'test',bomMultiplier:3,
      allowedScopes:['StandardLongLead'],preferredScope:'StandardLongLead',
      releaseItems:[{...first,summaryItemIds:['early-a','early-b'],quantity:2}]}})
    await chooseReleaseType(wrapper, 'StandardLongLead')
    await flushPromises()
    expect(read).toHaveBeenCalledWith('project','Standard','test')
    expect(check).toHaveBeenCalledWith('project','Standard','test',undefined,true)
    await wrapper.get('input[aria-label="整包需求日期"]').setValue('2026-11-20')
    await wrapper.get('input[aria-label="选择长交期物料 1001"]').setValue(true)
    await wrapper.get('input[aria-label="本次发布数量 1001"]').setValue(5)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({wholeSetMultiplier:1,selectedBomItemIds:['early-a','early-b'],
      selectedBomItemQuantities:{'early-a':1.5,'early-b':3.5}})
    expect(first.quantity).toBe(0.5)
    wrapper.unmount()
    read.mockRestore()
    check.mockRestore()
  })

  it('a new kit instance of an already published material is the only selected supplement instance', async () => {
    const old = { ...frozenItem('kit-old'), drawingNumber: '01020135090', quantity: 1, engineeringKitReferenceId: 'kit-old' }
    const added = { ...old, id: 'kit-new', quantity: 5, engineeringKitReferenceId: 'kit-new' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement',
      releasePackages: [publishedFormal('StandardFormal')], releaseItems: [added, old], previousVersionItems: [old] } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(1)
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({selectedBomItemIds:['kit-new'],wholeSetMultiplier:1})
    wrapper.unmount()
  })

  it('frozen supplement and export use the same prior, net and resulting material quantities', () => {
    const old = {...frozenItem('qty-old'),drawingNumber:'01020135090',quantity:1,engineeringKitReferenceId:'old-kit'}
    const added = {...old,id:'qty-added',quantity:5,engineeringKitReferenceId:'new-kit'}
    const release = {...frozenPackage([added,old]),selectedBomItemIds:['qty-added']}
    const before = JSON.stringify(release)
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:release,previousVersionItems:[old],previousVersionMultiplier:1}})
    const labels = wrapper.findAll('.pdm-release-frozen-table th').map(cell=>cell.text())
    const cells = wrapper.get('.pdm-release-frozen-table tbody tr').findAll('td')
    expect(cells[labels.indexOf('原数量')]!.text()).toBe('1')
    expect(cells[labels.indexOf('增减')]!.text()).toBe('+5')
    expect(cells[labels.indexOf('现数量')]!.text()).toBe('6')
    expect(JSON.stringify(release)).toBe(before)
    wrapper.unmount()
  })

  it('drawing-only supplement records zero quantity change instead of treating the frozen total as a new issue', () => {
    const item = {...frozenItem('drawing-only-qty'),kind:'NonStandard' as const,quantity:3}
    const release = {...frozenPackage([item],'NonStandardSupplement'),selectedBomItemIds:[item.id!]}
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:release,previousVersionItems:[item]}})
    const labels = wrapper.findAll('.pdm-release-frozen-table th').map(cell=>cell.text())
    const cells = wrapper.get('.pdm-release-frozen-table tbody tr').findAll('td')
    expect(cells[labels.indexOf('原数量')]!.text()).toBe('3')
    expect(cells[labels.indexOf('增减')]!.text()).toBe('0')
    expect(cells[labels.indexOf('现数量')]!.text()).toBe('3')
    wrapper.unmount()
  })

  it.each(['excluded','confirmed'] as const)('retains previously published %s rows without presenting a false removal', async state => {
    const old = frozenItem('preserved-old')
    const retained = state === 'excluded' ? {...old,releaseExcluded:true} : {...old,releaseConfirmation:{} as never}
    const added = frozenItem('new-item')
    const wrapper = mount(ReleaseCenter,{props:{...frozenProps,releasePackage:null,allowedScopes:['StandardSupplement'],
      preferredScope:'StandardSupplement',releasePackages:[publishedFormal('StandardFormal')],
      releaseItems:[retained,added],previousVersionItems:[old]}})
    await chooseReleaseType(wrapper, 'StandardSupplement')
    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(1)
    expect(wrapper.get('.release-detail-picker tbody').text()).not.toContain('删除')
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({selectedBomItemIds:['new-item'],confirmedRemovedBomItemIds:[]})
    await wrapper.setProps({bomMultiplier:2,previousVersionMultiplier:1})
    expect(wrapper.find('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })

  it('keeps a deletion-only material supplement independent of a larger demand', async () => {
    const items = [{ ...frozenItem('mult-a'), quantity: 1 }, { ...frozenItem('mult-b'), quantity: 2 }]
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement', bomMultiplier: 5, previousVersionMultiplier: 1, previousPublishedSets: 1,
      releasePackages: [publishedFormal('StandardFormal')], releaseItems: items.slice(0, 1), previousVersionItems: items } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
    await wrapper.get('input[aria-label="变更原因 设计问题 / 设计变更"]').setValue(true)
    await wrapper.get('.release-detail-picker tbody input[type="checkbox"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({selectedBomItemIds:[], confirmedRemovedBomItemIds:['mult-b'],wholeSetMultiplier:1,releaseSets:0,expectedPublishedSets:1})
    wrapper.unmount()
  })

  it('submits the fixed BOM configuration preview without a mutable set count or unrelated rows', async () => {
    const request = { configurationId: 'config-a', revision: 3, sets: 2, bomFingerprint: 'version', previewKey: 'proof' }
    const row = { materialKey: 'x', materialCode: 'ABC', name: '标准件', unit: '001', targetQuantity: 6, creditedQuantity: 4,
      quantity: 2, batchQuantity: 6, publishedQuantity: 4, sourceBomItemIds: ['a'] }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null,
      allowedScopes: ['StandardFormal'], preferredScope: 'StandardFormal',
      setBatch: { request, name:'标准配置', preview: { scope:'StandardFormal', previewKey:'proof', rows:[row] } } } })
    expect(wrapper.get('.release-set-summary').text()).toContain('标准配置 · V3 · 2 套')
    expect(wrapper.find('.release-detail-picker').exists()).toBe(false)
    await fillPackageDate(wrapper)
    await wrapper.get('form').trigger('submit')
    const result = wrapper.emitted('create')?.[0]?.[0]
    expect(result).toMatchObject({ setRequest:request, selectedBomItemIds:['a'],confirmedRemovedBomItemIds:[] })
    expect(result).not.toHaveProperty('releaseSets')
    wrapper.unmount()
  })

  it('paginates every formal release list at 50 summarized rows per page', async () => {
    const releaseItems = Array.from({ length: 55 }, (_, index) => ({
      id: `formal-${index + 1}`, kind: 'Electrical' as const, sequence: index + 1,
      drawingNumber: `EL-${String(index + 1).padStart(3, '0')}`, name: `电气件${index + 1}`,
      quantity: 1, unit: '个', revision: 'W1', complete: true,
    }))
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['ElectricalFormal'], releaseItems,
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'ElectricalFormal')

    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(50)
    expect(wrapper.get('.release-detail-pagination').text()).toContain('共 55 条 · 50 条/页')
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(49)!.findAll('td').at(1)!.text()).toBe('50')

    await wrapper.get('button[aria-label="发布明细下一页"]').trigger('click')
    expect(wrapper.findAll('.release-detail-picker tbody tr')).toHaveLength(5)
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.findAll('td').at(1)!.text()).toBe('51')
  })

  it('shows only added, modified and deleted items for a supplement', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null,
        allowedScopes: ['StandardSupplement'],
        preferredScope: 'StandardSupplement',
        releasePackages: [publishedFormal('StandardFormal')],
        standardItems: [
          { id: 'item-current-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '修改件', specification: 'M12', brand: 'SMC', quantity: 2, unit: '个', revision: 'W2', complete: true },
          { id: 'item-current-3', kind: 'Standard', sequence: 3, drawingNumber: 'STD-003', name: '新增件', specification: 'M6', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        previousVersionItems: [
          { id: 'item-old-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '修改件', specification: 'M12', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'item-old-2', kind: 'Standard', sequence: 2, drawingNumber: 'STD-002', name: '删除件', specification: 'M8', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardSupplement')

    expect(wrapper.text()).toContain('本次变更 · 已选 2 / 3 项')
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text()).sort()).toEqual(['修改', '删除', '新增'])
    expect(wrapper.text()).toContain('STD-001')
    expect(wrapper.text()).toContain('STD-002')
    expect(wrapper.text()).toContain('STD-003')
    expect(wrapper.text()).toContain('数量：1 → 2')
    expect(wrapper.text()).toContain('版本：W1 → W2')
  })

  it('lets electrical formal releases select the parts published this time', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['ElectricalFormal'], releaseItems: [
          { id: 'el-1', kind: 'Electrical', sequence: 1, drawingNumber: 'EL-001', name: '电气一', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'el-2', kind: 'Electrical', sequence: 2, drawingNumber: 'EL-002', name: '电气二', quantity: 2, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'ElectricalFormal')

    expect(wrapper.get('.pdm-release-detail-title').text()).toContain('正式发布 · 已选 2 / 2 项')
    expect(wrapper.findAll('input[aria-label^="本次发布物料"]').every(input => (input.element as HTMLInputElement).checked)).toBe(true)
    await wrapper.get('input[aria-label="本次发布物料 EL-001"]').setValue(false)
    expect(wrapper.findAll('.release-detail-picker tbody tr').at(0)!.text()).toContain('本次不发布')
    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')

    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({
      scope: 'ElectricalFormal',
      selectedBomItemIds: ['el-2'],
    })
    wrapper.unmount()
  })

  it('keeps the whole supplement scope by default and defers unchecked additions', async () => {
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage: null, allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement',
        releasePackages: [publishedFormal('StandardFormal')],
        standardItems: [
          { id: 'new-1', kind: 'Standard', sequence: 1, drawingNumber: 'NEW-001', name: '新增件', specification: 'M6', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'keep-1', kind: 'Standard', sequence: 2, drawingNumber: 'KEEP-001', name: '保持件', specification: 'M8', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'mod-1', kind: 'Standard', sequence: 3, drawingNumber: 'MOD-001', name: '修改件', specification: 'M10', brand: 'SMC', quantity: 2, unit: '个', revision: 'W2', complete: true },
        ],
        previousVersionItems: [
          { id: 'keep-1', kind: 'Standard', sequence: 1, drawingNumber: 'KEEP-001', name: '保持件', specification: 'M8', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
          { id: 'mod-1', kind: 'Standard', sequence: 2, drawingNumber: 'MOD-001', name: '修改件', specification: 'M10', brand: 'SMC', quantity: 1, unit: '个', revision: 'W1', complete: true },
        ],
        username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
      },
    })
    await chooseReleaseType(wrapper, 'StandardSupplement')

    const rows = wrapper.findAll('.release-detail-picker tbody tr')
    expect(rows.map(row => row.findAll('.release-change-tag')[0]!.text())).toEqual(['新增', '修改'])
    expect(rows.at(1)!.get('input[type="checkbox"]').attributes('title')).toContain('取消勾选后顺延到下一次增补/变更')
    const modifierCheckbox = rows.at(1)!.get('input[type="checkbox"]').element as HTMLInputElement
    expect(modifierCheckbox.disabled).toBe(false)
    await wrapper.setProps({ standardItems: wrapper.props('standardItems')!.map(item => item.id === 'mod-1'
      ? { ...item, releaseConfirmation: { token: 'current', actor: 'admin', confirmedAt: '2026-10-12', reason: '' } } : item) })
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['新增'])
    expect(wrapper.find('.release-detail-picker').text()).not.toContain('MOD-001')
    await wrapper.setProps({ standardItems: wrapper.props('standardItems')!.map(item => ({ ...item, releaseConfirmation: undefined })) })
    await wrapper.get('input[aria-label="变更原因 物料问题 / 交期不满足"]').setValue(true)
    await fillPackageDate(wrapper)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(0)?.at(0)).toMatchObject({ scope: 'StandardSupplement', selectedBomItemIds: ['new-1', 'mod-1'] })

    await wrapper.get('input[aria-label="本次纳入 NEW-001"]').setValue(false)
    expect(rows.at(0)!.text()).toContain('本次不发布')
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(1)?.at(0)).toMatchObject({
      scope: 'StandardSupplement',
      selectedBomItemIds: ['mod-1'],
    })
    await wrapper.get('input[aria-label="本次纳入 MOD-001"]').setValue(false)
    expect(wrapper.get('input[aria-label="本次纳入 MOD-001"]').element).toHaveProperty('checked', false)
    expect(wrapper.get('.pdm-release-draft-actions .pdm-primary-action').attributes('disabled')).toBeDefined()
    await wrapper.get('input[aria-label="本次纳入 NEW-001"]').setValue(true)
    await wrapper.get('.pdm-release-draft-actions .pdm-primary-action').trigger('submit')
    expect(wrapper.emitted('create')?.at(-1)?.at(0)).toMatchObject({ selectedBomItemIds: ['new-1'] })
    wrapper.unmount()
  })

  it('历史批准不制造修改或覆盖待审核，2D新存档在批准前后都纳入变更', async () => {
    const items: BomItem[] = Array.from({ length: 35 }, (_, index) => ({ id: `new-${index}`, summaryItemIds: [`new-${index}`], releaseTrackingId: `track-${index}`, kind: 'NonStandard', sequence: index + 1, drawingNumber: `NS-${index}`, name: `零件${index}`, specification: `NS-${index}`, quantity: 2, unit: '个', revision: 'W1', complete: true, sourceDocumentId: `model-${index}`, sourceConfiguration: '默认' }))
    const previous = items.map((item, index) => ({ ...item, id: `old-${index}`, summaryItemIds: [`old-${index}`], releaseTrackingId: `old-track-${index}` }))
    const candidates = items.map((item, index) => ({ candidateId: `candidate-${index}`, bomItemId: item.id, modelDocumentId: item.sourceDocumentId, drawingDocumentId: `drawing-${index}`, drawingNumber: item.drawingNumber, name: item.name, bomKinds: ['NonStandard'] as const, modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent' as const, selectable: false }))
    const review = { id: 'review', projectId: 'project', number: 'DR-UPDATE', state: 'Approved' as const, createdBy: 'designer', createdAt: '2026-10-10T01:00:00Z', approvedAt: '2026-10-10T02:00:00Z', markups: [], items: [7, 9].map(index => ({ id: `review-${index}`, packageId: 'review', bomItemId: items[index]!.id!, drawingNumber: items[index]!.drawingNumber, name: items[index]!.name, modelDocumentId: `model-${index}`, modelVersionId: 'v2', modelRevision: 'W1', modelSha256: 'sha', modelCreatedBy: 'designer', drawingDocumentId: `drawing-${index}`, drawingVersionId: 'v2', drawingRevision: 'W1', drawingState: 'Approved' as const, modelState: 'NotRequired' as const, effectiveModelVersionId: 'v2', effectiveDrawingVersionId: 'v2' })) }
    const formal = { ...publishedFormal('NonStandardWithDrawing'), publishedAt: '2026-10-09T01:00:00Z' }
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, releasePackage: null, releaseItems: items, previousVersionItems: previous, releasePackages: [formal], allowedScopes: ['NonStandardSupplement'], preferredScope: 'NonStandardSupplement', drawingReviewCandidates: candidates.map(candidate => ({ ...candidate, bomKinds: [...candidate.bomKinds] })), drawingReviews: [{ ...review, state: 'PendingSupervisorApproval' }] } })
    await chooseReleaseType(wrapper, 'NonStandardSupplement')
    expect(wrapper.findAll('.release-change-tag')).toHaveLength(0)
    await wrapper.setProps({ drawingReviews: [review] })
    expect(wrapper.findAll('.release-change-tag')).toHaveLength(0)
    const updatedCandidates = candidates.map((candidate, index) => ({ ...candidate, bomKinds: [...candidate.bomKinds], hasUnreleasedDrawingChanges: [7, 9].includes(index), state: 'Ready' as const }))
    // 只有第二张图变更，仍只出现一行物料。
    const firstSheet = { ...updatedCandidates[7]!, candidateId: 'other', drawingDocumentId: 'other', hasUnreleasedDrawingChanges: false }
    await wrapper.setProps({ drawingReviewCandidates: [firstSheet, ...updatedCandidates] })
    expect(wrapper.text()).toContain('2 张随发布包审核')
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['修改', '修改'])
    expect(wrapper.findAll('.release-detail-picker tbody tr').every(row => row.text().includes('随发布包审核'))).toBe(true)
    expect(wrapper.findAll('.release-detail-picker tbody tr').some(row => row.text().includes('图纸已批准'))).toBe(false)
    await wrapper.setProps({ drawingReviewCandidates: updatedCandidates.map(candidate => ({ ...candidate, state: 'ApprovedCurrent' as const })) })
    expect(wrapper.findAll('.release-detail-picker tbody tr').every(row => row.text().includes('随发布包审核'))).toBe(true)
    expect(wrapper.text()).toContain('2D图纸较正式版有新存档')
    const checks = wrapper.findAll('.pdm-edit-table.is-supplement tbody input[type="checkbox"]')
    expect(checks).toHaveLength(2)
    expect(checks.every(check => (check.element as HTMLInputElement).checked)).toBe(true)
    await wrapper.setProps({ drawingReviewCandidates: updatedCandidates.map(candidate => ({ ...candidate, hasUnreleasedDrawingChanges: false, state: 'ApprovedCurrent' as const })), releasePackages: [formal, { ...formal, id: 'published-update', scope: 'NonStandardSupplement', publishedAt: '2026-10-10T03:00:00Z' }] })
    expect(wrapper.findAll('.release-change-tag')).toHaveLength(0)
    wrapper.unmount()
  })
  it('matches repeated material instances one to one and shows only real field changes', async () => {
    const previous: BomItem[] = [2, 2, 2, 2, 1, 1, 1, 1].map((quantity, index) => ({
      id: `repeated-${index}`, kind: 'Standard', sequence: index + 1, drawingNumber: '01020000088',
      name: '螺钉', specification: 'M5x18', brand: '国优', quantity, unit: '个', revision: 'W2', complete: true,
    }))
    const wrapper = mount(ReleaseCenter, { props: {
      releasePackage: null, allowedScopes: ['StandardSupplement'], preferredScope: 'StandardSupplement',
      releasePackages: [publishedFormal('StandardFormal')],
      standardItems: previous.map(item => ({ ...item, sequence: item.sequence + 2 })), previousVersionItems: previous,
      username: 'engineer', pending: false, progress: 0, error: '', canManage: true, canDecide: true,
    } })
    await chooseReleaseType(wrapper, 'StandardSupplement')
    expect(wrapper.findAll('.release-change-tag')).toHaveLength(0)
    await wrapper.setProps({ standardItems: previous.map((item, index) => index === 1 ? { ...item, quantity: 3, brand: '新品牌' } : { ...item }) })
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['修改'])
    expect(wrapper.get('.release-change-details').text()).toContain('数量：2 → 3')
    expect(wrapper.get('.release-change-details').text()).toContain('品牌：国优 → 新品牌')
    await wrapper.setProps({ standardItems: previous.map(item => ({ ...item, id: `rebuilt-${item.id}` })).reverse() })
    expect(wrapper.findAll('.release-change-tag')).toHaveLength(0)
    await wrapper.setProps({ standardItems: previous.slice(1) })
    expect(wrapper.findAll('.release-change-tag').map(tag => tag.text())).toEqual(['删除'])
  })

  it('compares frozen instances against a summarized baseline without false additions or quantity changes', () => {
    const old: BomItem = { id: 'old', kind: 'Standard', sequence: 1, drawingNumber: 'OLD', name: '原物料', quantity: 4, unit: '个', revision: 'W1', complete: true }
    const instances = [0, 1, 2, 3].map(i => ({ ...old, id: `instance-${i}`, quantity: 1 }))
    const added = [0, 1].map(i => ({ ...old, id: `new-${i}`, drawingNumber: 'NEW', name: '新增物料', quantity: 1 }))
    const wrapper = mount(ReleaseCenter, { props: { ...frozenProps, previousVersionItems: [old],
      releasePackage: { ...publishedFormal('StandardFormal'), scope: 'StandardSupplement', standardBomSnapshot: [...instances, ...added] } } })
    const rows = wrapper.findAll('.pdm-release-frozen-table tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0]!.text()).toContain('NEW')
    expect(rows[0]!.get('.release-target').text()).toBe('2')
    expect(rows[0]!.text()).toContain('新增')
    wrapper.unmount()
  })

  it('keeps approval snapshots summarized with per-material comments and no structure switch', async () => {
    const releasePackage: ReleasePackageSummary = {
      id: 'release-review-view', number: 'RP-REVIEW-001', state: '审批中', scope: 'StandardFormal',
      workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      steps: [{ id: 'task-review', stage: '工艺审核', assignee: 'reviewer', status: 'current', detail: '待处理' }],
      standardBomSnapshot: [
        { id: 'instance-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '支架', specification: 'M8', brand: 'UPTON', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceInstancePath: '根装配/支架-1' },
        { id: 'instance-2', kind: 'Standard', sequence: 2, drawingNumber: 'STD-001', name: '支架', specification: 'M8', brand: 'UPTON', quantity: 3, unit: '个', revision: 'W1', complete: true, sourceInstancePath: '根装配/子装配/支架-2' },
        { id: 'instance-3', kind: 'Standard', sequence: 3, drawingNumber: 'STD-002', name: '传感器', specification: 'M12', brand: 'SMC', quantity: 2, unit: '个', revision: 'W1', complete: true, sourceInstancePath: '根装配/传感器-1' },
      ],
      nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    }
    const wrapper = mount(ReleaseCenter, {
      props: {
        releasePackage, username: 'reviewer', pending: false, progress: 0, error: '', canManage: false, canDecide: true,
      },
    })

    expect(wrapper.find('[aria-label="审批快照显示方式"]').exists()).toBe(false)
    expect(wrapper.findAll('button').some(button => button.text() === '按结构')).toBe(false)
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('.pdm-release-frozen-table tbody tr').at(0)!.findAll('td').at(7)!.text()).toBe('4')
    expect(wrapper.get('.release-list-pagination').text()).toContain('共 2 条 · 50 条/页')

    expect(wrapper.text()).not.toContain('根装配/子装配/支架-2')

    await wrapper.get('button[aria-label="查看或添加物料批注 STD-001"]').trigger('click')
    expect(wrapper.get('.pdm-item-comment-dialog').text()).toContain('STD-001 · 支架')
    expect(wrapper.get('textarea[aria-label="物料审批批注"]').attributes('placeholder')).toContain('不修改BOM内容')
    wrapper.unmount()
  })
})
