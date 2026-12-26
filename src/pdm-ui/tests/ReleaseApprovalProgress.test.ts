import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import ReleaseApprovalProgress from '../src/components/ReleaseApprovalProgress.vue'
import { userDisplayNameKey } from '../src/userDisplay'
import { releaseDecisionMessage, releaseTaskStage } from '../src/releaseApprovalFeedback'
import type { ApprovalStep, MyApprovalTask } from '../src/types'

const people: Record<string,string> = { a: '设计甲', b:'程健', c:'陈亮' }
const flow = (): ApprovalStep[] => [
  {id:'s1',stage:'机械工程师自检',assignee:'a',status:'approved',decisionBy:'a',detail:''},
  {id:'s2',stage:'主设审核',assignee:'b',status:'approved',decisionBy:'b',detail:''},
  {id:'s3',stage:'机械主管批准',assignee:'c',status:'current',detail:''},
  {id:'production-release',stage:'生产发布',assignee:'',status:'waiting',detail:''},
]
function render(steps=flow(), username='B', state='工艺审核') {
  return mount(ReleaseApprovalProgress, { props:{steps,username,state}, global:{provide:{
    [userDisplayNameKey as symbol]:(key:string, fallback:string) => people[key?.toLowerCase()] || fallback,
  }}})
}
describe('发布审批进度', () => {
  it('同一发布包交接后显示已审核、当前审批人，生产下发不计入审批总数', async () => {
    const panel = render()
    expect(panel.get('.flow-count').text()).toBe('已完成 2/3')
    expect(panel.get('[aria-current="step"]').text()).toContain('机械主管批准陈亮')
    expect(panel.get('[role=status]').text()).toContain('您已完成主设审核')
    expect(panel.text()).toContain('当前等待陈亮处理')
    await panel.setProps({username:'c'})
    expect(panel.get('[role=status]').text()).toBe('待您审核 · 机械主管批准')
    expect(panel.find('.flow-own').exists()).toBe(false)
    await panel.setProps({readOnly:true})
    expect(panel.text()).not.toContain('待您审核')
    await panel.setProps({compact:true})
    expect(panel.get('.flow-now').text()).toContain('机械主管批准 · 陈亮')
  })
  it('代批只认实际签署人，姓名缺失不显示账号，草稿不沿用旧状态', async () => {
    const steps = flow()
    steps[1]!.decisionBy = 'employee-unknown'
    const panel = render(steps)
    expect(panel.text()).not.toContain('您已完成')
    expect(panel.text()).toContain('姓名待补充')
    expect(panel.text()).not.toContain('employee-unknown')
    await panel.setProps({state:'草稿'})
    expect(panel.find('.release-flow').exists()).toBe(false)
  })
  it('会签本人已完成之后仍显示其余待审人', () => {
    const steps = flow()
    steps[2]!.participants = {members:['b','c'],signatures:[{actor:'b',signedAt:'now'}],requireAll:true}
    const panel = render(steps)
    expect(panel.text()).toContain('您已完成机械主管批准')
    expect(panel.text()).toContain('会签已通过 1/2 人')
    expect(panel.text()).toContain('待审核：陈亮')
    expect(panel.text()).not.toContain('待您审核')
  })
  it('区分退回、发布中、失败和已发布，终态没有当前办理人', async () => {
    const steps = flow()
    steps[2] = {...steps[2]!, status:'rejected',decisionBy:'c',comment:'缺少尺寸'}
    const panel = render(steps,'c','已退回')
    expect(panel.text()).toContain('退回原因：缺少尺寸')
    expect(panel.text()).not.toContain('您已完成')
    for (const state of ['发布中','发布失败','已发布']) {
      await panel.setProps({state,steps:[...steps.slice(0,2), {...steps[2]!,status:'approved'}]})
      expect(panel.text()).toContain('已完成 3/3')
      expect(panel.text()).toContain('审批完成 · ' + state)
      expect(panel.find('[aria-current=step]').exists()).toBe(false)
    }
  })
  it('长流程按实际节点排列，尚未到达的节点不标为已审核', () => {
    const waiting = Array.from({length:5},(_,i): ApprovalStep=>({id:'extra-'+i,stage:'后续审批'+i,assignee:'c',status:'waiting',detail:''}))
    const panel=render([...flow(), ...waiting])
    expect(panel.findAll('.flow-track.is-long .step-waiting')).toHaveLength(5)
    expect(panel.findAll('[aria-current="step"]')).toHaveLength(1)
    expect(panel.get('.flow-count').text()).toBe('已完成 2/8')
  })
  it('只用电气受限接口提供的显示字段判断本人和当前节点', () => {
    const steps = flow().slice(0,3).map((s,i)=>({stage:s.stage,status:s.status,names:[people[s.assignee]!],
      signedByMe:i===1,myTurn:false,requireAll:false,memberCount:1,signedCount:i===2?0:1}))
    const panel=mount(ReleaseApprovalProgress,{props:{state:'待终审',steps}})
    expect(panel.text()).toContain('您已完成主设审核')
    expect(panel.text()).toContain('当前等待陈亮处理')
  })
  it('只在对应发布任务显示本人处理结果', () => {
    const task = {stepName:'主设审核',releasePackageId:'p'} as MyApprovalTask
    expect(releaseDecisionMessage(task,'Approved')).toBe('您已完成主设审核。')
    expect(releaseDecisionMessage(task,'Rejected')).toContain('退回')
    expect(releaseTaskStage({...task,assignedKind:'expense'})).toBe('')
    expect(releaseTaskStage({...task,kind:'validationPlan'})).toBe('')
  })
})
