import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { projectCenterAccessKey, projectCenterSchema } from '../src/projectCenterAccess'
import ElectricalDrawingReleasePanel from '../src/components/ElectricalDrawingReleasePanel.vue'
import ElectricalApprovalTask from '../src/components/ElectricalApprovalTask.vue'
import * as api from '../src/api'
import { entry, progress } from './reviewProgressFixture'
import type { ElectricalApprovalDetail, MyApprovalTask } from '../src/types'

const task: MyApprovalTask = {
  id:'t1', electricalApproval:true, electricalDrawingApproval:true, canDecide:true, projectId:'p1',
  projectCode:'P1', projectName:'电气验收', stage:'HardwareSupervisor', packageState:'Approval',
  releasePackageId:'d1', releasePackageNumber:'ED-1', createdAt:'2026-12-12',
}
const file = { versionId: 'v1', versionNumber: 2, fileName: '电路图.pdf' }
const node = { stage:'标准化主管终审', names:['张工'], myTurn:true, signedByMe:false, requireAll:false,
  status:'current' as const, signedCount:0, memberCount:1 }
const detail: ElectricalApprovalDetail = { taskId:task.id, projectId:task.projectId, projectCode:task.projectCode,
  projectName:task.projectName, stage:'HardwareSupervisor',createdAt:task.createdAt,stepName:node.stage,
  scope:'ElectricalDrawing',packageNumber:'ED-1',items:[], drawingFiles:[file], approvalProgress:[node], changeReason:'机柜调整' }
const draft = { id:'d1', number:'ED-1', state:'Draft', drawingDocumentCount:1, isPublisher:true }
const approval = { ...draft, state:'Approval', approvalProgress:[node] }
const panel = { canSubmit:true, canReadSource:true, candidates:[file], packages:[draft] }
const props = { embedded:true, token:'t', projectId:'p1', initialReleaseId:'latest' }
const permissionCodes = [projectCenterSchema,'project.content.view','project.tab.release.view','release.electrical-drawing.view',
  'project.tab.files.view','project.file.view','project.content.download','project.file.download']
const base = '/api/projects/p1/electrical-drawing-releases'
const pdfProgress = (complete: boolean) => progress([{...entry('file','pdf',complete), versionId:file.versionId}])

describe('电气图纸统一发布工作区', () => {
  afterEach(() => vi.restoreAllMocks())
  it('新建、草稿、提交和撤回共用工作区，保留创建时的版本，实际提交仍走授权接口', async () => {
    const requests = vi.spyOn(api,'requestJson')
      .mockResolvedValueOnce({...panel, packages:[]})
      .mockResolvedValueOnce({id:'d1'}).mockResolvedValueOnce(panel)
      .mockResolvedValueOnce(undefined).mockResolvedValueOnce({...panel, packages:[approval]})
      .mockResolvedValueOnce(undefined).mockResolvedValueOnce(panel)
    const w = mount(ElectricalDrawingReleasePanel,{props})
    await flushPromises()
    const workspace = w.get('.release-workspace').element
    const action = (name:string) => w.findAll('.release-workspace__actions button').find(b => b.text() === name)!
    expect(action('创建草稿').attributes('disabled')).toBeDefined()
    await w.get('input[type=checkbox]').setValue(true)
    await w.get('.release-workspace__info textarea').setValue(' 机柜调整 ')
    await w.get('form').trigger('submit')
    await flushPromises()
    expect(requests).toHaveBeenCalledWith(base, expect.objectContaining({method:'POST', body:JSON.stringify({versionIds:['v1'],note:'机柜调整'})}), 't')
    expect(w.get('.release-workspace__history .is-active').text()).toContain('ED-1')
    expect(w.get('.release-workspace__main').text()).toContain('电路图.pdf')
    await action('自审并提交').trigger('click')
    await flushPromises()
    expect(requests).toHaveBeenCalledWith(base+'/d1/submit',expect.objectContaining({method:'POST'}),'t')
    expect(w.get('.release-workspace__progress').text()).toContain('标准化主管终审')
    expect(w.get('.release-workspace__info').text()).toContain('待终审')
    await action('撤回').trigger('click')
    expect(action('确认').attributes('disabled')).toBeDefined()
    await w.get('.drawing-withdraw input').setValue(' 核对版本 ')
    await action('确认').trigger('click')
    await flushPromises()
    expect(requests).toHaveBeenCalledWith(base+'/d1/withdraw',expect.objectContaining({body:JSON.stringify({comment:'核对版本'})}),'t')
    expect(w.get('.release-workspace').element).toBe(workspace)
    expect(w.find('[role="dialog"]').exists()).toBe(false)
    expect(w.emitted('saving')?.at(-1)).toEqual([false])
    w.unmount()
  })

  it('仅当前发布单匹配本人待办时允许签批，不将源目录候选当作历史冻结图纸', async () => {
    const requests = vi.spyOn(api,'requestJson')
      .mockResolvedValueOnce({...panel,packages:[approval]})
      .mockResolvedValueOnce(pdfProgress(true))
      .mockResolvedValueOnce({...panel,packages:[{...approval,state:'Publishing'}]})
    const read = vi.spyOn(api,'readElectricalApproval').mockResolvedValue(detail)
    const approve = vi.spyOn(api,'decideElectricalApproval').mockResolvedValue()
    const w=mount(ElectricalDrawingReleasePanel,{props:{...props,approvalTasks:[{...task,projectId:'other'}]}})
    await flushPromises()
    expect(read).not.toHaveBeenCalled()
    expect(w.text()).not.toContain(file.fileName)
    await w.setProps({approvalTasks:[task]})
    await flushPromises()
    expect(read).toHaveBeenCalledWith('t1','t')
    expect(w.get('.release-workspace__main').text()).toContain(file.fileName)
    expect(w.get('.release-workspace__history').text()).toContain('ED-1')
    expect(w.get('.release-workspace__info').text()).toContain('机柜调整')
    await w.get('textarea').setValue('已审核')
    await w.get('.release-workspace__actions .pdm-primary-action').trigger('click')
    await flushPromises()
    expect(approve).toHaveBeenCalledWith('t1','Approved','已审核','t')
    expect(w.emitted('done')).toHaveLength(1)
    expect(w.get('.release-workspace__info').text()).toContain('发布中')
    expect(requests).toHaveBeenCalledTimes(3)
    w.unmount()
  })

  it('待办只读送审版本，未完成审阅禁止通过，退回必填原因，撤权清空', async () => {
    vi.spyOn(api,'requestJson').mockResolvedValue(pdfProgress(false))
    const read=vi.spyOn(api,'readElectricalApproval').mockResolvedValue(detail)
    const download=vi.spyOn(api,'downloadElectricalApprovalDrawing').mockResolvedValue()
    const w=mount(ElectricalApprovalTask,{props:{task, token:'t'}})
    await flushPromises()
    expect(w.get('.release-workspace__actions .pdm-primary-action').attributes('disabled')).toBeDefined()
    await w.get('.pdm-danger-action').trigger('click')
    expect(w.get('[role="alert"]').text()).toContain('填写原因')
    await w.findAll('button').find(b=>b.text()==='下载图纸')!.trigger('click')
    expect(download).toHaveBeenCalledWith('t1','v1','电路图.pdf','t')
    await w.setProps({task:{...task,canDecide:false}})
    await flushPromises()
    expect(w.emitted('invalid')).toHaveLength(1)
    expect(w.text()).not.toContain(file.fileName)
    expect(read).toHaveBeenCalledTimes(1)
    w.unmount()
  })

  it('归档仅按项目权限和发布单加载，切换记录时旧响应不得串入', async () => {
    const permissions=ref(permissionCodes)
    const published={...draft,id:'d2',number:'ED-2',state:'Published'}
    let resolve!:(value:unknown)=>void
    const requests=vi.spyOn(api,'requestJson')
      .mockResolvedValueOnce({...panel,packages:[published,draft]})
      .mockReturnValueOnce(new Promise(done=>{ resolve=done }))
      .mockResolvedValueOnce({projectId:'other',files:[{fileName:'无权.pdf',currentVersion:{id:'v'}}]})
    const w=mount(ElectricalDrawingReleasePanel,{props,global:{provide:{[projectCenterAccessKey as symbol]:permissions}}})
    await flushPromises()
    expect(requests).toHaveBeenCalledWith(base+'/d2/drawings',expect.anything(),'t')
    await w.get('.release-workspace__history button:not(.is-active):not(.pdm-text-action)').trigger('click')
    resolve({projectId:'p1',files:[{fileName:'旧图.pdf',currentVersion:{id:'v'}}]})
    await flushPromises()
    expect(w.text()).not.toContain('旧图.pdf')
    await w.get('.release-workspace__history button:not(.is-active):not(.pdm-text-action)').trigger('click')
    await flushPromises()
    expect(w.text()).not.toContain('无权.pdf')
    expect(w.get('[role="alert"]').text()).toContain('不完整')
    permissions.value=permissionCodes.filter(x=>x!=='project.file.view')
    await flushPromises()
    expect(w.text()).not.toContain('下载图纸')
    w.unmount()
  })
})
