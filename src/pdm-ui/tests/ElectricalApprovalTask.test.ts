import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, afterEach, describe, expect, it, vi } from 'vitest'
import { progress, entry } from './reviewProgressFixture'
import ElectricalApprovalTask from '../src/components/ElectricalApprovalTask.vue'
import * as api from '../src/api'
import type { ElectricalApprovalDetail, MyApprovalTask } from '../src/types'

const task: MyApprovalTask = { id:'t1', electricalApproval:true, canDecide:true, projectId:'p1', projectCode:'P1',
  projectName:'电气验收', stage:'HardwareSupervisor', packageState:'ProcessReview', createdAt:'2026-12-12' }
const item = { id:'one',sequence:1,name:'电机',drawingNumber:'001',quantity:2,unit:'001',revision:'W1',complete:true }
const detail: ElectricalApprovalDetail = { taskId:task.id, projectId:task.projectId, projectCode:task.projectCode, projectName:task.projectName,
  stage:'HardwareSupervisor',createdAt:task.createdAt,stepName:'主管审核',scope:'ElectricalFormal',packageNumber:'E-1',items:[item] }
const open = () => mount(ElectricalApprovalTask,{props:{ task,token:'token' }})
describe('当前节点单据审批', () => {
  afterEach(() => vi.restoreAllMocks())
  it('只读取本单，按版本签署并清除金额', async () => {
    const fetch = vi.spyOn(window,'fetch').mockResolvedValueOnce(Response.json({
      title:'费用申请', step:'标准化审核', version:7, note:'申请服务', columns:['名称','金额'], rows:[['调试','1200.50']]
    })).mockResolvedValueOnce(new Response(null,{status:204}))
    const view=mount(ElectricalApprovalTask,{props:{task:{...task,electricalApproval:false,assignedKind:'expense',releasePackageId:'a1'},token:'token'}})
    await flushPromises()
    expect(view.text()).toContain('1200.50')
    await view.get('.pdm-primary-action').trigger('click')
    await flushPromises()
    expect(fetch.mock.calls.map(c=>new URL(String(c[0]),window.location.href).pathname)).toEqual(['/api/assigned-approvals/expense/a1/t1','/api/assigned-approvals/expense/a1/t1/decision'])
    expect(JSON.parse(fetch.mock.calls[1]![1]!.body as string)).toEqual({version:7,approve:true,comment:''})
    expect(view.text()).not.toContain('1200.50')
    expect(view.emitted('done')).toHaveLength(1)
    view.unmount()
    fetch.mockClear()
  })
})

describe('电气专属待办',()=>{
  beforeEach(() => {
    vi.spyOn(api, 'requestJson').mockResolvedValue(progress([entry('one', 'item', true)]))
  })
  afterEach(()=>vi.restoreAllMocks())
  it('仅发单笔查询和一次决策，处理完立即清除快照，退回须有原因',async()=>{
    const fetch = vi.spyOn(window,'fetch').mockResolvedValueOnce(Response.json(detail)).mockResolvedValueOnce(new Response(null,{status:204}))
    const wrapper = open()
    await flushPromises()
    expect(wrapper.text()).toContain('电机')
    expect(api.requestJson).toHaveBeenCalledWith('/api/release-review-progress/t1', expect.anything(), 'token', 8000, expect.any(String))
    expect(wrapper.text()).toContain('姓名待补充')
    await wrapper.get('.pdm-danger-action').trigger('click')
    expect(wrapper.get('[role="alert"]').text()).toContain('填写原因')
    await wrapper.get('textarea').setValue(' 请补充 ')
    await Promise.all([wrapper.get('.pdm-danger-action').trigger('click'),wrapper.get('.pdm-primary-action').trigger('click')])
    await flushPromises()
    expect(fetch.mock.calls.map(call=>new URL(String(call[0]), window.location.href).pathname)).toEqual(['/api/electrical-approval-tasks/t1','/api/electrical-approval-tasks/t1/decision'])
    expect(JSON.parse(fetch.mock.calls[1]![1]!.body as string)).toEqual({decision:'Rejected',comment:'请补充'})
    expect(wrapper.emitted('done')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('电机')
    wrapper.unmount()
  })
  it('保留移除项、缺失提示与节点必填意见',async()=>{
    vi.spyOn(api,'readElectricalApproval').mockResolvedValue({...detail,items:[],requireOpinion:true,removedItems:[item],confirmedRemovedBomItemIds:['one','missing']})
    const send=vi.spyOn(api,'decideElectricalApproval').mockResolvedValue()
    const wrapper=open()
    await flushPromises()
    expect(wrapper.text()).toContain('部分历史明细缺失')
    expect(wrapper.get('tbody').text()).toContain('移除')
    await wrapper.get('.pdm-primary-action').trigger('click')
    expect(send).not.toHaveBeenCalled()
    await wrapper.get('textarea').setValue('同意')
    await wrapper.get('.pdm-primary-action').trigger('click')
    expect(send).toHaveBeenCalledWith('t1','Approved','同意','token')
    wrapper.unmount()
  })
  it.each([403,404,409])('撤权、同岗已处理等失效响应 %s 清空详情',async status=>{
    vi.spyOn(api,'readElectricalApproval').mockResolvedValue(detail)
    vi.spyOn(api,'decideElectricalApproval').mockRejectedValue(new api.PdmApiError('已失效',status))
    const wrapper=open()
    await flushPromises()
    await wrapper.get('.pdm-primary-action').trigger('click')
    await flushPromises()
    expect(wrapper.emitted('invalid')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('电机')
    wrapper.unmount()
  })
  it('越项目快照不可显示、不可办理',async()=>{
    vi.spyOn(api,'readElectricalApproval').mockResolvedValue({...detail,projectId:'p2'})
    const wrapper=open()
    await flushPromises()
    expect(wrapper.emitted('invalid')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('电机')
    wrapper.unmount()
  })
  it('跨公司切换后忽略上一令牌未完成的响应',async()=>{
    let resolve!: (value: ElectricalApprovalDetail) => void
    vi.spyOn(api,'readElectricalApproval').mockReturnValueOnce(new Promise(ready=>{resolve=ready})).mockRejectedValueOnce(new api.PdmApiError('无权',403))
    const wrapper=open()
    await wrapper.setProps({token:'company-b'})
    resolve(detail)
    await flushPromises()
    expect(wrapper.emitted('invalid')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('电机')
    wrapper.unmount()
  })
  it('中断时先重新核对资格后才能再次签批',async()=>{
    const read=vi.spyOn(api,'readElectricalApproval').mockResolvedValue(detail)
    const send=vi.spyOn(api,'decideElectricalApproval').mockRejectedValueOnce(new Error('Failed to fetch')).mockResolvedValueOnce()
    const wrapper=open()
    await flushPromises()
    await wrapper.get('.pdm-primary-action').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('重新加载')
    expect(wrapper.find('textarea').exists()).toBe(false)
    await wrapper.get('footer button').trigger('click')
    await flushPromises()
    await wrapper.get('.pdm-primary-action').trigger('click')
    expect(read).toHaveBeenCalledTimes(2)
    expect(send).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })
})
