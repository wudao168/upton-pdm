import { mount } from '@vue/test-utils'
import { defineComponent, nextTick, ref, shallowRef } from 'vue'
import { afterEach, describe, expect, it, onTestFinished, vi } from 'vitest'
import { readProjectWorkbench } from '../src/api'
import { buttonContentSelector } from '../src/buttonStyles'
import type { WorkbenchData } from '../src/projectWorkbench'
import { indexBoard } from '../src/workshop/allocation'
import { breathCycleMs } from '../src/workshop/tourTiming'
import WorkshopStatus from '../src/workshop/WorkshopStatus.vue'
import { occupiedProjects, projectDetails, useWorkshopDetails, useWorkshopTour } from '../src/workshop/workshopStatus'
import type { WorkshopBoard } from '../src/workshop/types'

vi.mock('../src/api', () => ({ readProjectWorkbench: vi.fn() }))
const today = '2026-12-12'
const data: WorkshopBoard = {
  version: 3, today, canAssign: true, canManage: true, canUndo: true, history: [], reservedCells: ['B.7.7'],
  plan: {
    halls: ['A', 'B', 'C'].map((id, i) => ({ id, name: id + ' 车间', x: i * 20, y: 0, width: 20, height: 80 })),
    cellWidth: 2, cellHeight: 2, custom: [], facilities: {},
  },
  projects: ['p1','p2','p3','p4'].map(id => ({ id, code: id, name: id, managerName: '李明', canAssign: id === 'p1' })),
  allocations: [
    ['p1', ['A.3.4','A.3.5'], '2026-12-25'], ['p2', ['C.2.2'], '2026-12-15'],
    ['p1', ['C.1.4'], '2026-12-10'], ['p3', ['B.6.5'], null], [null, ['B.1.1'], null],
  ].map(([projectId,cells,expectedReleaseDate],i)=>({id:String(i),projectId,cells,expectedReleaseDate,
    startDate:'2026-12-01',color:'#2864df',remark:''})) as WorkshopBoard['allocations'],
}
const rows = occupiedProjects(indexBoard(data), data.plan, today)
const example = {
  projects: [{project:{id:'p1'},completionPercent:64,plan:{approvalStatus:'Approved',currentStage:'Assembly',tasks:[
    {stage:'Assembly',status:'Completed',name:'划线',isMilestone:true,plannedFinish:'2026-12-02'},
    {stage:'Assembly',status:'InProgress',name:'接线',plannedFinish:'2026-12-16'},
    {stage:'Commissioning',status:'NotStarted',name:'联机',isMilestone:true,plannedFinish:'2026-12-21'},
  ]}}, {project:{id:'p2'},plan:null}, {project:{id:'unrelated'},plan:null}],
  risks:[{projectId:'unrelated',title:'其他项目'},{projectId:'p1',title:'已关闭',closed:true},{projectId:'p1',title:'待处理'}],
} as unknown as WorkbenchData

describe('车间项目状态',()=>{
  it('新旧分配按可见主项目合并，汇总、高亮与管理权限各自按实际范围计算',()=>{
    const child = { ...data.projects[1], isSubproject:true, rootProjectId:'p1', canAssign:true }
    const inaccessible = { ...data.projects[2], isSubproject:true, rootProjectId:null, canAssign:true }
    const main = { ...data.projects[0], name:'物流总线', customerName:'甲方', executionUnitName:'制造事业部', canAssign:false }
    const index = indexBoard({ ...data, projects:[child, inaccessible, main] })
    const result = occupiedProjects(index, data.plan, today)
    expect(result).toHaveLength(1)
    expect(result[0]).toMatchObject({id:'p1', manageKey:'C.2.2', project:main, end:'2026-12-10'})
    expect(result[0].cells).toHaveLength(4)
    expect(result[0].search).toContain('甲方 制造事业部')
    expect(index.statusOccupied.get('C.2.2')).toMatchObject({projectId:'p1',label:'p1'})
    expect(index.occupied.get('C.2.2')?.projectId).toBe('p2')
    expect(index.cells.get('C.2.2')?.projectId).toBe('p2')
    expect(index.statusOccupied.get('B.6.5')?.projectId).toBeUndefined()
    expect(index.statusOccupied.size).toBe(index.occupied.size)
    expect(index.totals.get('p1')?.cells).toHaveLength(3)
  })
  it('只有子项目占用时仍关联主项目计划，缺少主项目授权时不读取计划', async()=>{
    const {details,wrapper}=session()
    const query=vi.mocked(readProjectWorkbench)
    query.mockResolvedValue(example)
    const child = { ...data.projects[1], isSubproject:true, rootProjectId:'p1' }
    const board = {...data, allocations:data.allocations.filter(a=>a.projectId==='p2')}
    const limited = indexBoard({...board, projects:[child]})
    await details.update(limited,today)
    expect(query).not.toHaveBeenCalled()
    const normal = indexBoard({...board, projects:[child,data.projects[0]]})
    await details.update(normal,today)
    expect([...details.extra.value.keys()]).toEqual(['p1'])
    expect(details.extra.value.get('p1')?.stage).toBe('装配')
    wrapper.unmount()
  })
  it('合并非连续区域与多批次，按最近预计释放排序，排除匿名、后续预约和未占用项目',()=>{
    expect(rows.map(r=>r.id)).toEqual(['p1','p2','p3'])
    expect(rows[0].positions).toEqual([{name:'A 车间',count:2},{name:'C 车间',count:1}])
    expect(rows[0].entries.length).toBe(2)
    expect(rows[0].dueText).toBe('逾期 2 天')
    expect(rows[1].urgency).toBe('soon')
    expect(rows[2].dueText).toBe('释放待定')
  })
  it('按有效计划计算装配任务与近期节点，只关联有权查看的在场项目',()=>{
    const result=projectDetails(example,new Set(rows.map(r=>r.id)))
    expect(result.get('p1')).toMatchObject({percent:64,stage:'装配',assembly:'1 / 2 项完成',next:'接线 · 2026-12-16',milestone:'联机 · 2026-12-21',risks:['待处理']})
    expect(result.get('p2')).toMatchObject({stage:'未排程',percent:null,scheduled:false})
    expect(result.has('unrelated')).toBe(false)
  })
})
function session(reduced=false){
  const list=shallowRef(rows), active=ref(true), motion=ref(reduced)
  let tour!:ReturnType<typeof useWorkshopTour>, details!:ReturnType<typeof useWorkshopDetails>
  const wrapper=mount(defineComponent({
    setup(){tour=useWorkshopTour(list,()=>active.value,motion); details=useWorkshopDetails(()=>'fixture');return ()=>null},
  }))
  return {list,active,motion,tour,details,wrapper}
}
afterEach(()=>{vi.useRealTimers();vi.resetAllMocks()})
function mountStatus(items = rows) {
  return mount(WorkshopStatus, {
    slots:{ tour: '<div class="wl-tour">轮巡</div>' },
    props:{ rows:items, focus:'p1', details:new Map(), planState:'ready', day:today, today, search:'', masked:true,
      area:(count:number)=>count*4+' m²', readonly:false, fullscreen:false, disabled:false },
    global:{ stubs:{ ElInput:true } },
  })
}
it('轮巡位于管理占用之前，只读及空状态仍提供轮巡位置', async () => {
  const wrapper = mountStatus()
  const tour = wrapper.get('.ws-summary .wl-tour').element
  expect(tour.nextElementSibling).toBe(wrapper.get('.ws-ops').element)
  await wrapper.setProps({focus:'p2', readonly:true})
  expect(wrapper.get('.ws-summary .wl-tour').element).toBe(tour)
  expect(wrapper.find('.ws-ops').exists()).toBe(false)
  await wrapper.setProps({rows:[],focus:''})
  expect(wrapper.findAll('.ws-data .wl-tour')).toHaveLength(1)
  wrapper.unmount()
})

it('轮巡只切换静态选中卡片，详情操作与格数面积保持同组', async () => {
  const animate = vi.fn()
  const previous = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'animate')
  Object.defineProperty(HTMLElement.prototype, 'animate', { configurable:true, value:animate })
  onTestFinished(() => {
    if (previous) Object.defineProperty(HTMLElement.prototype, 'animate', previous)
    else Reflect.deleteProperty(HTMLElement.prototype, 'animate')
  })
  const wrapper = mountStatus()
  for (const focus of ['p1','p2','p1']) {
    await wrapper.setProps({ focus })
    expect(wrapper.get('.ws-open .ws-title b').text()).toBe(focus)
    expect(wrapper.findAll('.ws-open')).toHaveLength(1)
    expect(wrapper.find('.ws-pulse').exists()).toBe(false)
    expect(animate).not.toHaveBeenCalled()
  }
  const summary = wrapper.get('.ws-record > .ws-row .ws-summary')
  expect(summary.get('b').text()).toContain('格')
  expect(summary.get('.ws-ops').text()).toContain('管理占用')
  await wrapper.setProps({ readonly:true })
  expect(wrapper.find('.ws-ops').exists()).toBe(false)
  expect(summary.get('b').text()).toContain('格')
  wrapper.unmount()
})

it('项目详情单独常驻在列表上方，复选不收起，切换后按钮始终针对所选记录', async()=>{
  const project = { ...rows[0].project, name:'装配台', code:'P123456', customerName:'示例客户', executionUnitName:'T3事业部',
    mechanicalAssemblyName:'张华', electricalAssemblyName:'陈杰' }
  const items = [{ ...rows[0], project },rows[1]]
  const wrapper = mountStatus(items)
  const detail=wrapper.get('.ws-data')
  expect(detail.element.nextElementSibling).toBe(wrapper.get('.ws-status').element)
  expect(wrapper.find('.ws-list .ws-data').exists()).toBe(false)
  expect(detail.text()).toContain('P123456')
  expect(wrapper.get('.ws-title').text()).toBe('P123456装配台')
  expect(wrapper.get('.ws-name > .ws-field').text()).toBe('示例客户')
  expect(wrapper.get('.ws-meta').text()).toContain('T3事业部')
  expect(wrapper.get('.ws-meta').text()).not.toContain('事业部T3')
  expect(wrapper.get('.ws-team').findAll('span').map(el=>el.text())).toEqual(['T3事业部','李明','张华','陈杰'])
  expect(wrapper.findAll('.ws-team')[1].text()).toBe('待分配李明')
  const first=wrapper.get('.ws-project')
  expect(first.element.matches(buttonContentSelector)).toBe(true)
  expect(first.attributes('aria-pressed')).toBe('true')
  await first.trigger('click')
  expect(wrapper.emitted('inspect')).toEqual([['p1']])
  await wrapper.get('.ws-ops button').trigger('click')
  expect(wrapper.emitted('manage')![0][0]).toMatchObject({id:'p1'})
  await wrapper.setProps({focus:'p2'})
  expect(wrapper.get('.ws-data').element).toBe(detail.element)
  expect(detail.text()).toContain('p2')
  expect(detail.text()).not.toContain('P123456')
  expect(wrapper.find('.ws-ops').exists()).toBe(false)
  await wrapper.setProps({rows:[],focus:''})
  expect(detail.text()).toContain('暂无可显示的项目详情')
  wrapper.unmount()
})
it('大项目与小项目均按所选间隔切换，格数变化和静默刷新不推迟轮巡', async()=>{
  vi.useFakeTimers()
  const {list,tour,wrapper}=session()
  list.value=[{...rows[0],cells:Array.from({length:64},(_,i)=>String(i))},rows[1]]
  await nextTick()
  await vi.advanceTimersByTimeAsync(15000)
  expect(tour.focused.value).toBe('p1')
  list.value=list.value.map(row=>({...row}))
  await nextTick()
  await vi.advanceTimersByTimeAsync(14999)
  expect(tour.focused.value).toBe('p1')
  await vi.advanceTimersByTimeAsync(1)
  expect(tour.focused.value).toBe('p2')
  tour.interval.value=5
  await nextTick()
  await vi.advanceTimersByTimeAsync(5000)
  expect(tour.focused.value).toBe('p1')
  await vi.advanceTimersByTimeAsync(3600)
  list.value=[{...list.value[0],cells:list.value[0].cells.slice(0,60)},rows[1]]
  await nextTick()
  await vi.advanceTimersByTimeAsync(1399)
  expect(tour.focused.value).toBe('p1')
  await vi.advanceTimersByTimeAsync(1)
  expect(tour.focused.value).toBe('p2')
  wrapper.unmount()
})
it('单项目保持播放且不设切换计时器，新增项目后按间隔切换，回到单项目时清理计时器', async()=>{
  vi.useFakeTimers()
  const {tour,list,wrapper}=session()
  list.value=rows.slice(0,1)
  await nextTick()
  expect(tour.playing.value).toBe(true)
  expect(vi.getTimerCount()).toBe(0)
  await vi.advanceTimersByTimeAsync(90000)
  expect(tour.focused.value).toBe('p1')
  tour.toggle()
  await nextTick()
  expect(tour.playing.value).toBe(false)
  tour.toggle()
  tour.interval.value=5
  await nextTick()
  expect(tour.playing.value).toBe(true)
  expect(vi.getTimerCount()).toBe(0)
  list.value=rows.slice(0,2)
  await nextTick()
  expect(vi.getTimerCount()).toBe(1)
  await vi.advanceTimersByTimeAsync(4999)
  expect(tour.focused.value).toBe('p1')
  await vi.advanceTimersByTimeAsync(1)
  expect(tour.focused.value).toBe('p2')
  list.value=rows.slice(1,2)
  await nextTick()
  expect(tour.playing.value).toBe(true)
  expect(vi.getTimerCount()).toBe(0)
  wrapper.unmount()
})
it('默认 30 秒切换，跨页签暂停，单击锁定，恢复后可切换间隔并循环，卸载后不再执行',async()=>{
  vi.useFakeTimers()
  const {active,tour,wrapper}=session()
  expect(tour.focused.value).toBe('p1')
  expect(tour.interval.value).toBe(30)
  await vi.advanceTimersByTimeAsync(29999)
  expect(tour.focused.value).toBe('p1')
  await vi.advanceTimersByTimeAsync(1)
  expect(tour.focused.value).toBe('p2')
  active.value=false; await nextTick()
  await vi.advanceTimersByTimeAsync(30000)
  expect(tour.focused.value).toBe('p2')
  active.value=true; tour.focus('p3'); await nextTick()
  await vi.advanceTimersByTimeAsync(10000)
  expect(tour.focused.value).toBe('p3')
  tour.interval.value=5; tour.toggle(); await nextTick()
  await vi.advanceTimersByTimeAsync(5000)
  expect(tour.focused.value).toBe('p1')
  expect(readProjectWorkbench).not.toHaveBeenCalled()
  wrapper.unmount()
  expect(vi.getTimerCount()).toBe(0)
})
it('减少动态时保留首项静态详情，项目退出范围时清理焦点，空闲和单项目无循环计时器',async()=>{
  vi.useFakeTimers()
  const {tour,wrapper,list}=session(true)
  expect(tour.focused.value).toBe('p1')
  expect(tour.playing.value).toBe(false)
  list.value=rows.slice(1,2); await nextTick()
  expect(tour.focused.value).toBe('p2')
  tour.toggle();await nextTick()
  expect(vi.getTimerCount()).toBe(0)
  list.value=[];await nextTick()
  expect(tour.focused.value).toBe('')
  wrapper.unmount()
})
it('无占用与历史不读取计划，迟到回执不会把当天资料带入历史，同一时间段静默刷新复用结果',async()=>{
  const {details,wrapper}=session()
  const index=indexBoard(data)
  await details.update(indexBoard({...data,allocations:[]}),today)
  const query=vi.mocked(readProjectWorkbench)
  expect(query).not.toHaveBeenCalled()
  let resolve!:(value:WorkbenchData)=>void
  query.mockImplementationOnce(()=>new Promise(done=>{resolve=done}))
  const pending=details.update(index,today)
  await details.update(index,'2026-12-01')
  resolve(example);await pending
  expect(details.extra.value.size).toBe(0)
  query.mockResolvedValueOnce(example)
  await details.update(index,today)
  await details.update(index,today,true)
  expect(query).toHaveBeenCalledTimes(2)
  expect(details.extra.value.size).toBe(2)
  query.mockRejectedValueOnce(new Error('request failed'))
  await details.update(index,today)
  expect(details.state.value).toBe('failed')
  expect(details.extra.value.size).toBe(0)
  wrapper.unmount()
})
