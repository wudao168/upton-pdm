import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ReleaseDrawingReviewPanel from '../src/components/ReleaseDrawingReviewPanel.vue'
import * as api from '../src/api'
import type { ReleasePackageSummary } from '../src/types'
import { entry, progress } from './reviewProgressFixture'
import { userDisplayNameKey } from '../src/userDisplay'
vi.mock('../src/api', () => ({ requestJson: vi.fn(), readReleaseDrawingPreview: vi.fn(), decideReleaseDrawing: vi.fn(), decideReleaseDrawingNode: vi.fn(), generateReleaseDrawingPreview: vi.fn() }))
const fixture = (): ReleasePackageSummary => ({ id:'package',number:'RP-TEST',state:'工艺审核',scope:'NonStandardWithDrawing',steps:[{id:"main",stage:"主设审核",assignee:"admin",status:"current",detail:""}],workflowVersion:1,selectedBomItemIds:['bom'],createsManufacturingBaseline:false,locksDocuments:true,
  standardBomSnapshot:[],electricalBomSnapshot:[],wholeSetMultiplier:2,
  nonStandardBomSnapshot:[{id:'bom',kind:'NonStandard',sequence:1,drawingNumber:'M1',name:'测试支架',specification:'M1',quantity:3,unit:'件',revision:'W1',complete:true}],
  drawingReview:{revision:1,roundId:'round',items:[{documentId:'drawing',versionId:'v1',sha256:'hash',token:'token',fileName:'M1.SLDDRW',required:true,status:'Pending',bomItemIds:['bom'],notes:[],preview:{sourceSha256:'hash',format:'Pdf'}}]}
})
const render = (release=fixture(), ready=true, editable=true) => mount(ReleaseDrawingReviewPanel,{props:{release,token:'login',editable,username:'admin',embedded:true,selectedDocumentId:'drawing',externalPreviewReady:ready}})
beforeEach(()=>{
  vi.resetAllMocks()
  vi.mocked(api.requestJson).mockResolvedValue(progress([entry('drawing', 'drawing', true), entry('drawing2', 'drawing', true)]))
})
describe('原图与冻结BOM联合审核',()=>{
  it('同一发布包和节点更换冻结图纸后，重新核对目标版本，不沿用旧版已审时间', async () => {
    const view = render()
    await flushPromises()
    const approve = () => view.get('.review-actions .pdm-primary-action')
    expect(approve().attributes('disabled')).toBeUndefined()
    await view.setProps({ release: fixture() })
    expect(api.requestJson).toHaveBeenCalledTimes(1)
    const next = fixture()
    next.drawingReview!.revision++
    Object.assign(next.drawingReview!.items[0]!, { token: 'new-token', versionId: 'v2' })
    vi.mocked(api.requestJson).mockResolvedValue(progress([{ ...entry('drawing', 'drawing'), versionId: 'v2' }]))
    await view.setProps({ release: next })
    await flushPromises()
    expect(api.requestJson).toHaveBeenCalledTimes(2)
    expect(approve().attributes('disabled')).toBeDefined()
    expect(approve().text()).toContain('5s')
    view.unmount()
  })
  it('复用图纸也按实际节点逐张确认，下一位审核人仅看得到进度和受限说明', async () => {
    const release = fixture()
    release.steps = [
      { id: 'previous', stage: '工艺审核', assignee: 'previous', status: 'approved', detail: '' },
      { id: 'main', stage: '主设审核', assignee: 'first', status: 'current', detail: '' },
      { id: 'next', stage: '主管批准', assignee: 'second', status: 'waiting', detail: '' },
    ]
    release.drawingReview!.items[0]!.required = false
    release.drawingReview!.items.push({ ...release.drawingReview!.items[0]!, documentId: 'drawing2', versionId: 'v2', token: 'token2' })
    vi.mocked(api.requestJson).mockResolvedValue(progress([entry('drawing','drawing',true), entry('drawing2','drawing'), entry('bom')]))
    const view = mount(ReleaseDrawingReviewPanel, {
      props: { release, token: 'session', username: 'second', editable: false, embedded: true, selectedDocumentId: 'drawing', externalPreviewReady: true },
      global: { provide: { [userDisplayNameKey as symbol]: (id: string) => id.toLowerCase() === 'first' ? '主设甲' : '主管乙' } },
    })
    try {
      expect(view.text()).toContain('当前登录人：主管乙')
      expect(view.get('[aria-current="step"]').text()).toContain('主设审核主设甲')
      expect(view.get('.step-waiting').text()).toContain('主管批准主管乙')
      expect(view.text()).toContain('您是下一节点的审核人')
      expect(view.text()).not.toContain('second')
      expect(view.find('.review-decision').exists()).toBe(false)
      expect(view.findAll('.review-navigation button')).toHaveLength(2)
      expect(api.requestJson).not.toHaveBeenCalled()
      await view.setProps({ username: 'FIRST', editable: true, token: 'new-session' })
      await flushPromises()
      expect(view.findAll('.review-actions button').slice(0, 2).every(b => b.attributes('disabled') == null)).toBe(true)
      const saved = JSON.parse(JSON.stringify(release))
      saved.drawingReview.items[0].notes = [{ approvalTaskId: 'main', roundId: 'round', token: 'token', actor: 'first', status: 'Confirmed' }]
      vi.mocked(api.decideReleaseDrawing).mockResolvedValue(saved)
      await view.get('.review-actions button').trigger('click')
      await flushPromises()
      expect(view.emitted('selectDocument')?.at(-1)).toEqual(['drawing2'])
      expect(view.get('.review-actions button').attributes('disabled')).toBeDefined()
      expect(api.decideReleaseDrawingNode).not.toHaveBeenCalled()
    } finally { view.unmount() }
  })
  it('所有图纸已确认但还有BOM待审时，禁止整节点通过', async () => {
    const release = fixture()
    release.drawingReview!.preservedConfirmations = { main: ['token'] }
    vi.mocked(api.requestJson).mockResolvedValue(progress([entry('bom')]))
    const view = render(release)
    try {
      await flushPromises()
      expect(view.get('.review-actions button').attributes('disabled')).toBeDefined()
      await view.get('.review-actions button').trigger('click')
      expect(api.decideReleaseDrawingNode).not.toHaveBeenCalled()
      expect(view.text()).toContain('明细 1 条 × 2 秒')
    } finally { view.unmount() }
  })
 it('无PDF时原图就绪可以提交冻结版本审核',async()=>{const release=fixture();release.drawingReview!.items[0]!.preview=null;const w=render(release);await flushPromises();expect(api.readReleaseDrawingPreview).not.toHaveBeenCalled();expect(api.generateReleaseDrawingPreview).not.toHaveBeenCalled();expect(w.text()).not.toContain('缺少预览');expect(w.text()).not.toContain('本节点全部必审图纸');expect(w.text()).not.toContain('生成预览');vi.mocked(api.decideReleaseDrawing).mockResolvedValue(release);await w.findAll('button').find(b=>b.text()==='通过')!.trigger('click');await flushPromises();expect(api.decideReleaseDrawing).toHaveBeenCalledWith('package',expect.objectContaining({documentId:'drawing',token:'token',status:'Confirmed',approvalTaskId:'main',roundId:'round'}),'login',false);w.unmount()});
 it('未加载原图不能确认，问题说明必填',async()=>{const w=render(fixture(),false);await flushPromises();expect(w.findAll('button').find(b=>b.text()==='通过')!.attributes('disabled')).toBeDefined();await w.findAll('button').find(b=>b.text()==='退回')!.trigger('click');expect(w.get('[role="alert"]').text()).toContain('请填写退回原因');expect(api.decideReleaseDrawing).not.toHaveBeenCalled();w.unmount()});
 it('只读与已完成审批只保留翻图，不能提交',async()=>{
   const w=render(fixture(),true,false)
   expect(w.find('.review-decision').exists()).toBe(false)
   expect(w.findAll('.review-navigation button')).toHaveLength(2)
   await w.setProps({release:{...fixture(),state:'已发布'},editable:true})
   expect(w.find('.review-decision').exists()).toBe(false)
   expect(api.decideReleaseDrawing).not.toHaveBeenCalled()
   w.unmount()
 })
 it('复用外部原图和树选择',async()=>{const release=fixture();release.drawingReview!.items.push({...release.drawingReview!.items[0]!,documentId:'drawing2',versionId:'v2',token:'token2',fileName:'M2.SLDDRW'});const w=render(release,false);await flushPromises();expect(w.find('.review-workspace>aside').exists()).toBe(false);expect(w.find('.review-pdf').exists()).toBe(false);await w.setProps({externalPreviewReady:true});expect(w.findAll('button').find(b=>b.text()==='通过')!.attributes('disabled')).toBeUndefined();await w.setProps({selectedDocumentId:'drawing2',externalPreviewReady:false});expect(w.emitted('selectDocument')?.at(-1)).toEqual(['drawing2']);expect(w.findAll('button').find(b=>b.text()==='通过')!.attributes('disabled')).toBeDefined();w.unmount()});
 it('浏览器不能通过PDF替代原图审核',async()=>{const w=mount(ReleaseDrawingReviewPanel,{props:{release:fixture(),token:'login',editable:true,username:'admin'}});await flushPromises();expect(w.text()).toContain('Windows 客户端');expect(api.readReleaseDrawingPreview).not.toHaveBeenCalled();expect(w.findAll('button').find(b=>b.text()==='通过')!.attributes('disabled')).toBeDefined();w.unmount()});
 it('紧急代批使用明确入口且原因必填',async()=>{
   const release=fixture();release.steps[0]!.participants={policy:{requireOpinion:true}} as NonNullable<typeof release.steps[number]['participants']>;
   const w=render(release);await w.setProps({emergency:true});await flushPromises();
   expect(w.findAll('textarea')).toHaveLength(1);expect(w.find('[aria-label="图纸审核代批原因"]').exists()).toBe(false);expect(w.find('[aria-label="本节点审批意见"]').exists()).toBe(false);
   const confirm=w.findAll('button').find(b=>b.text()==='紧急代批')!;await confirm.trigger('click');expect(api.decideReleaseDrawing).not.toHaveBeenCalled();
   expect(w.get('[role="alert"]').text()).toContain('请填写紧急代批原因');
   expect(w.findAll('button').some(b=>b.text()==='通过')).toBe(false);
   vi.mocked(api.decideReleaseDrawing).mockResolvedValue(release);
   await w.get('[aria-label="紧急代批原因"]').setValue('负责人出差，受托核对尺寸无误');await confirm.trigger('click');await flushPromises();
   expect(api.decideReleaseDrawing).toHaveBeenCalledWith('package',expect.objectContaining({comment:'负责人出差，受托核对尺寸无误',emergencyReason:'负责人出差，受托核对尺寸无误'}),'login',true);w.unmount()
 });
 it('退回节点使用下方同一意见，失败后保留输入供修改',async()=>{
   const w=render();await flushPromises();const reject=w.findAll('button').find(b=>b.text()==='退回')!;await reject.trigger('click');expect(api.decideReleaseDrawingNode).not.toHaveBeenCalled();
   await w.get('[aria-label="图纸审核意见"]').setValue('孔径与BOM不符，请修改');vi.mocked(api.decideReleaseDrawing).mockRejectedValue(new Error('审批状态已改变，请刷新后重试。'));
   await reject.trigger('click');await flushPromises();expect(api.decideReleaseDrawing).toHaveBeenCalledWith('package',expect.objectContaining({documentId:'drawing',token:'token',status:'Issue',comment:'孔径与BOM不符，请修改',approvalTaskId:'main',roundId:'round'}),'login',false);expect((w.get('textarea').element as HTMLTextAreaElement).value).toBe('孔径与BOM不符，请修改');w.unmount()
 });
 it('没有送审图纸的发布仍可填写意见并完成节点',async()=>{
   const release=fixture();release.drawingReview!.items=[];const w=render(release);await flushPromises();expect(w.findAll('textarea')).toHaveLength(1);
   expect(w.get('.review-drawing-position').text()).toBe('共 0 张')
   vi.mocked(api.decideReleaseDrawingNode).mockResolvedValue(release);await w.get('textarea').setValue('仅移除旧BOM，已核对');await w.findAll('button').find(b=>b.text()==='通过')!.trigger('click');await flushPromises();expect(api.decideReleaseDrawingNode).toHaveBeenCalledWith('package',expect.objectContaining({decision:'Approved',comment:'仅移除旧BOM，已核对'}),'login',false);w.unmount()
 });
 it('翻图、外部选择和更换发布包都更新当前位置及图纸总数', async () => {
   const release = fixture()
   const first = release.drawingReview!.items[0]!
   release.drawingReview!.items = [first, ...Array.from({ length: 34 }, (_, index) => ({
     ...first, documentId: `drawing${index + 2}`, fileName: `M${index + 2}.SLDDRW`,
   }))]
   const w = render(release)
   const [next, previous] = w.findAll('.review-navigation button')
   const position = () => w.get('.review-drawing-position').text()

   expect(position()).toBe('第 1 张 / 共 35 张')
   expect(previous!.attributes('disabled')).toBeDefined()
   await next!.trigger('click')
   expect(position()).toBe('第 2 张 / 共 35 张')
   await previous!.trigger('click')
   expect(position()).toBe('第 1 张 / 共 35 张')
   await w.setProps({ selectedDocumentId: 'drawing35' })
   expect(position()).toBe('第 35 张 / 共 35 张')
   expect(next!.attributes('disabled')).toBeDefined()
   await w.setProps({ release: { ...fixture(), id: 'other-package' }, selectedDocumentId: 'drawing' })
   expect(position()).toBe('第 1 张 / 共 1 张')
   w.unmount()
 })
 it('独立审核筛选后按可翻阅列表显示位置', async () => {
   const release = fixture()
   release.drawingReview!.items.push({ ...release.drawingReview!.items[0]!, documentId: 'drawing2', fileName: 'M2.SLDDRW' })
   const w = mount(ReleaseDrawingReviewPanel, { props: { release, token: 'login', editable: false } })
   const position = () => w.get('.review-drawing-position').text()
   await w.get('[aria-label="搜索审核图纸"]').setValue('M2')
   expect(position()).toBe('共 1 张')
   await w.get('.review-navigation button').trigger('click')
   expect(position()).toBe('第 1 张 / 共 1 张')
   await w.get('[aria-label="搜索审核图纸"]').setValue('无匹配')
   expect(position()).toBe('共 0 张')
   w.unmount()
 })
 it('BOM明细与图纸分别计数，同图多明细不合并或丢失数量',()=>{
   const release=fixture();release.nonStandardBomSnapshot.push({...release.nonStandardBomSnapshot[0]!,id:'bom2',quantity:4});release.drawingReview!.items[0]!.bomItemIds.push('bom2');
   const w=render(release);expect(w.text()).toContain('冻结BOM（2条明细／1张图纸）');
   for(const table of w.findAll('table')){expect(table.findAll('th').map(h=>h.text())).toEqual(['物料 / 型号','总量']);expect(table.findAll('tbody tr').map(r=>r.findAll('td')[1]!.text())).toEqual(['6','8'])}w.unmount()
 });
 it('同版同包审批只审一张图，原件和两条未分配料号的副本分别显示工艺和净变更', async () => {
   const release = fixture()
   const base = fixture()
   base.id = 'base'
   base.state = '已发布'
   base.publishedAt = '2026-12-23T08:00:00Z'
   base.wholeSetMultiplier = 1
   const original = { ...release.nonStandardBomSnapshot[0]!, sourceDocumentId: 'model', material: '#45', quantity: 2 }
   base.nonStandardBomSnapshot = [{ ...original, quantity: 1 }]
   const copy = { ...original, id: 'copy', copiedFromBomItemId: original.id, material: 'SUS304', drawingNumber: '', quantity: 1 }
   release.scope = 'NonStandardSupplement'
   release.nonStandardBomSnapshot = [original, copy, { ...copy, id: 'other', surfaceTreatment: '镀镍', quantity: 3 }]
   release.wholeSetMultiplier = 1
   release.selectedBomItemIds = ['bom', 'copy', 'other']
   release.drawingReview!.items[0]!.bomItemIds = release.selectedBomItemIds
   const wrapper = render(release)
   try {
     await wrapper.setProps({ history: [release, base] })
     await flushPromises()
     const table = wrapper.get('.release-review-bom-table')
     expect(table.findAll('tbody tr').map(row => row.findAll('td')[1]!.text())).toEqual(['+1', '+1', '+3'])
     expect(table.text()).toContain('原件 · 材质 #45')
     expect(table.text()).toContain('复制件 · 材质 SUS304')
     expect(table.text()).toContain('表面处理 镀镍')
     expect(table.text().match(/待分配料号/g)).toHaveLength(2)
     vi.mocked(api.decideReleaseDrawing).mockResolvedValue(release)
     await wrapper.findAll('button').find(button => button.text() === '通过')!.trigger('click')
     await flushPromises()
     expect(api.decideReleaseDrawing).toHaveBeenCalledTimes(1)
   } finally { wrapper.unmount() }
 })
 it('变更审核按发布基线逐物料显示带符号的需求净变更', async () => {
   const release = fixture()
   release.scope = 'NonStandardSupplement'
   release.wholeSetMultiplier = 1
   const base = fixture()
   base.id = 'baseline'
   base.state = '已发布'
   base.publishedAt = '2026-11-17T08:00:00Z'
   base.wholeSetMultiplier = 1
   const plate = { ...release.nonStandardBomSnapshot[0]!, id: 'plate', drawingNumber: 'M2', name: '定位板', quantity: 1 }
   const removed = { ...plate, id: 'removed', drawingNumber: 'M3', quantity: 4 }
   base.nonStandardBomSnapshot = [{ ...base.nonStandardBomSnapshot[0]!, quantity: 1 }, plate, removed]
   release.nonStandardBomSnapshot.push(plate)
   release.selectedBomItemIds.push('plate')
   release.confirmedRemovedBomItemIds = ['removed']
   const w = render(release)
   expect(w.text()).toContain('暂无法核对需求净变更')
   await w.setProps({ history: [release, base] })
   const tables = w.findAll('table')
   expect(tables[0]!.findAll('td:last-child').map(cell => cell.text())).toEqual(['+2', '-4', '0'])
   expect(tables[1]!.get('th:last-child').text()).toBe('变更')
   expect(tables[1]!.get('td:last-child').text()).toBe('+2')
   w.unmount()
 })
 it('刷新相同版本保留未提交意见，切换图纸清空避免误用',async()=>{
   const release=fixture();release.drawingReview!.items.push({...release.drawingReview!.items[0]!,documentId:'drawing2',token:'token2'});const w=render(release);await flushPromises();await w.get('textarea').setValue('只属于当前图纸');
   await w.setProps({release:JSON.parse(JSON.stringify(release))});expect((w.get('textarea').element as HTMLTextAreaElement).value).toBe('只属于当前图纸');await w.setProps({selectedDocumentId:'drawing2'});expect((w.get('textarea').element as HTMLTextAreaElement).value).toBe('');w.unmount()
 });

 it('通过和不通过配合翻图按钮，成功后自动定位下一张未通过图纸',async()=>{
   const release=fixture();release.drawingReview!.items.push({...release.drawingReview!.items[0]!,documentId:'drawing2',versionId:'v2',token:'token2',notes:[]});
   const w=render(release);await flushPromises();expect(w.findAll('.review-actions button').map(b=>b.text())).toEqual(['通过','退回','下一张','上一张']);
   const saved=JSON.parse(JSON.stringify(release));saved.drawingReview.revision++;saved.drawingReview.items[0].notes=[{approvalTaskId:'main',roundId:'round',token:'token',actor:'admin',status:'Confirmed'}];vi.mocked(api.decideReleaseDrawing).mockResolvedValue(saved);
   await w.findAll('button').find(b=>b.text()==='通过')!.trigger('click');await flushPromises();expect(w.emitted('selectDocument')?.at(-1)).toEqual(['drawing2']);expect(w.get('.review-drawing-position').text()).toBe('第 2 张 / 共 2 张');expect(api.decideReleaseDrawingNode).not.toHaveBeenCalled();w.unmount()
 });
 it('退回当前图纸保留原因，同一节点可继续审核其他图纸', async () => {
   const release = fixture()
   const wrapper = render(release)
   await flushPromises()
   vi.mocked(api.decideReleaseDrawing).mockResolvedValue(release)
   await wrapper.get('textarea').setValue('孔径不符，请改为12')
   await wrapper.findAll('button').find(button => button.text() === '退回')!.trigger('click')
   await flushPromises()
   expect(api.decideReleaseDrawing).toHaveBeenCalledTimes(1)
   expect(api.decideReleaseDrawing).toHaveBeenCalledWith('package', expect.objectContaining({
     documentId: 'drawing', token: 'token', status: 'Issue', comment: '孔径不符，请改为12',
   }), 'login', false)
   expect(api.decideReleaseDrawingNode).not.toHaveBeenCalled()
   expect(wrapper.get('[role="status"]').text()).toContain('当前图纸已退回')
   wrapper.unmount()
 })
 it('审核请求失败不自动跳图，也不清空原因',async()=>{
   const w=render();await flushPromises();vi.mocked(api.decideReleaseDrawing).mockRejectedValue(new Error('审批节点已变化，请刷新后重试。'));await w.get('textarea').setValue('尺寸无误');await w.findAll('button').find(b=>b.text()==='通过')!.trigger('click');await flushPromises();expect(w.emitted('selectDocument')).toBeUndefined();expect((w.get('textarea').element as HTMLTextAreaElement).value).toBe('尺寸无误');w.unmount()
 });

})
