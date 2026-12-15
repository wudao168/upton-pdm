import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import { validateBoard, projectPortfolio, designPortfolio, type BoardSnapshot } from '../src/projectBoards'
import ProjectReportWorkspace from '../src/components/ProjectReportWorkspace.vue'

const week = [0,1,2,1,1,0,1]
const gates = [2,1,0,1,0,0]
const trend = [null,null,null,null,{onTime:3,total:5},{onTime:4,total:5},null]
const sample: BoardSnapshot = {
  generatedAt:'2026-12-12T00:00:00Z',snapshotRefreshing:false,snapshotRefreshFailed:false,canViewCompany:false,
  period:'current',weekStart:'2026-12-07',asOf:'2026-12-12',
  project:{
    stages:[2,1,2,1,2,0], warned:[1,0,0,1,0,0], late:[1,0,0,0,0,0], blocked:[1,0,0,1,0,0],
    other:[0,0,0,0,0,0], primary:[1,1,0], due:week, dueWarned:[0,0,0,1,0,0,0],
    riskAge:[0,1,0,0], ageUnknown:1, hasDelivery:true, hasRisks:true, hasPlans:true,
    deliveryTrend:trend, designTrend:trend, opened:week,closed:week,
  },
  design:{
    projects:gates,tasks:[3,1,0,2,0,0],late:[0,0,0,0,0,0],today:[0,0,0,0,0,0],
    overlap:[1,0,0,1,0,0],parallel:[2,1,0,0],staff:[1,1,0,0],due:week,scheduled:4,
    lateProjects:0,dueProjects:2,overlapProjects:2,planned:week,completed:week,active:gates.map(()=>week),
  },
}
let wrapper: VueWrapper | undefined
function open() {
  wrapper = mount(ProjectReportWorkspace,{props:{active:true,token:'test',companyId:'company-a'}})
  return wrapper
}
const fakeClock = () => vi.useFakeTimers({toFake:['setInterval','clearInterval','setTimeout','clearTimeout']})
afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  vi.restoreAllMocks()
  vi.useRealTimers()
})
describe('多项目汇总', () => {
  it('主项目去重、各类风险可重叠、同一环节的任务与项目可切换', () => {
    expect(validateBoard(sample)).toBe(sample)
    const board = projectPortfolio(sample.project,0)
    expect(board.metrics.map(m=>m.value)).toEqual([8,2,1,2,6,80])
    expect(board.charts[0].labels).toHaveLength(5)
    expect(board.charts[2].rows[0]).toEqual([1,1,0])
    expect(board.charts[8].rows[1][0]).toBe(1)
    expect(projectPortfolio(sample.project,1).charts[0].rows[0]).toEqual([1,0,0,1,0])
    const design = designPortfolio(sample.design,trend,0)
    expect(design.metrics.map(m=>m.value)).toEqual([3,6,0,6,2,80])
    expect(design.charts[3].value).toBe(50)
    expect(designPortfolio(sample.design,trend,1).charts[0].rows[0]).toEqual(sample.design?.tasks)
  })
  it('缺交付依据、计划或按期样本时区分未知和真实零值', async () => {
    const p = {...sample.project,hasDelivery:false,hasPlans:false,late:null,blocked:null,due:null,dueWarned:null,
      deliveryTrend:[...trend.slice(0,5),{onTime:0,total:0},null]}
    expect(projectPortfolio(p,0).metrics.slice(2).every(m=>m.value===null)).toBe(true)
    vi.spyOn(api,'requestJson').mockResolvedValue({...sample,project:p,design:null})
    const page = open()
    await flushPromises()
    expect(page.text()).toContain('暂无交付依据')
    await page.get('.board-switch button:nth-child(2)').trigger('click')
    expect(page.text()).toContain('暂无可读取的生效设计计划')
    expect(page.findAll('.portfolio-chart')).toHaveLength(0)
  })
  it('拒绝字符串、越界维度、非法样本及错误期间，不展示额外字段', async () => {
    for (const changes of [{stages:[1]}, {other:['客户',0,0,0,0,1]}, {warned:[-1,0,0,0,0,0]},
      {deliveryTrend:trend.map(()=>({onTime:2,total:1}))}]) {
      expect(() => validateBoard({...sample,project:{...sample.project,...changes}} as BoardSnapshot)).toThrow()
    }
    expect(() => validateBoard(sample,'previous')).toThrow()
    vi.spyOn(api,'requestJson').mockResolvedValue({...sample,customer:'客户名称',name:'真实项目名'})
    const page = open()
    await flushPromises()
    expect(page.html()).not.toMatch(/真实项目名|客户名称|项目 01/)
  })
  it('项目报表只保留三个内部页签，不再提供生产看板外链', async () => {
    vi.spyOn(api,'requestJson').mockResolvedValue(sample)
    const page = open()
    await flushPromises()
    const nav = page.get('.board-switch')
    expect(nav.findAll('button').map(button => button.text())).toEqual(['项目看板','设计看板','经营报表'])
    expect(nav.find('a').exists()).toBe(false)
  })
  it('内屏共享同一快照，筛选和主题不重读，无轮播，切后台停止刷新', async () => {
    fakeClock()
    const read = vi.spyOn(api,'requestJson').mockResolvedValue(sample)
    const page = open()
    await flushPromises()
    expect(read).toHaveBeenCalledWith('/api/project-report/boards?period=current',expect.anything(),'test',120000,expect.any(String))
    expect(page.findAll('.pdm-stat-card')).toHaveLength(6)
    expect(page.findAll('.portfolio-chart')).toHaveLength(9)
    await page.get('.portfolio-filter button:last-child').trigger('click')
    expect(page.get('.bar-value').text()).toBe('1')
    await page.get('.board-switch button:nth-child(2)').trigger('click')
    await page.get('[title="深色"]').trigger('click')
    expect(page.find('.focus-board.is-night').exists()).toBe(true)
    expect(page.get('.bar-value').text()).toBe('2')
    await page.get('.portfolio-filter button:last-child').trigger('click')
    expect(page.get('.bar-value').text()).toBe('3')
    await vi.advanceTimersByTimeAsync(31_000)
    expect(page.findAll('.portfolio-chart')).toHaveLength(9)
    await page.setProps({active:false})
    expect(page.find('.portfolio-grid').exists()).toBe(false)
    await vi.advanceTimersByTimeAsync(301_000)
    expect(read).toHaveBeenCalledTimes(1)
    await page.setProps({active:true})
    await flushPromises()
    expect(read).toHaveBeenCalledTimes(2)
  })
  it('切周取消旧请求并用接口的周一起日',async () => {
    let finish!: (data:BoardSnapshot) => void
    const read = vi.spyOn(api,'requestJson').mockResolvedValueOnce(sample)
      .mockReturnValueOnce(new Promise<BoardSnapshot>(resolve=>{finish=resolve}))
      .mockResolvedValueOnce(sample)
      .mockResolvedValueOnce({...sample,period:'previous',weekStart:'2026-11-30'})
    const page = open()
    await flushPromises()
    await page.get('.board-period button').trigger('click')
    expect(read.mock.calls[1][0]).toBe('/api/project-report/boards?period=previous')
    await page.get('.board-period button:last-child').trigger('click')
    expect(read.mock.calls[1][1]?.signal?.aborted).toBe(true)
    finish({...sample,period:'previous',weekStart:'2026-11-30'})
    await flushPromises()
    expect(page.text()).toContain('12/07 — 12/13')
    await page.get('.board-period button').trigger('click')
    await flushPromises()
    expect(page.text()).toContain('11/30 — 12/06')
  })
  it('切换公司后忽略上次读取，撤销时清屏，权限错误不轮询', async () => {
    fakeClock()
    let finish!: (data: BoardSnapshot) => void
    const read = vi.spyOn(api,'requestJson')
      .mockReturnValueOnce(new Promise<BoardSnapshot>(resolve => { finish = resolve }))
      .mockResolvedValueOnce({...sample,project:{...sample.project,stages:[0,0,0,0,0,0]}})
      .mockRejectedValueOnce(new api.PdmApiError('测试详情',403))
    const page = open()
    await page.setProps({companyId:'company-b'})
    await flushPromises()
    expect(read.mock.calls[0][1]?.signal?.aborted).toBe(true)
    finish(sample)
    await flushPromises()
    expect(page.text()).toContain('暂无执行中项目')
    window.dispatchEvent(new Event('pdm-authorization-changed'))
    await flushPromises()
    expect(page.text()).toContain('没有查看项目报表的权限')
    expect(page.html()).not.toContain('测试详情')
    expect(page.find('.portfolio-grid').exists()).toBe(false)
    await vi.advanceTimersByTimeAsync(310_000)
    expect(read).toHaveBeenCalledTimes(3)
  })
  it('手动更新时不并发读取，4 秒后检查快照，恢复 5 分钟间隔', async () => {
    fakeClock()
    const read = vi.spyOn(api,'requestJson').mockResolvedValue(sample)
    const page = open()
    await flushPromises()
    read.mockResolvedValueOnce({...sample,snapshotRefreshing:true})
    const refresh = page.get('[title="刷新"]')
    await refresh.trigger('click')
    await flushPromises()
    expect(read.mock.calls[1][0]).toBe('/api/project-report/boards?period=current&refresh=true')
    expect(refresh.attributes('disabled')).toBeDefined()
    await vi.advanceTimersByTimeAsync(4_000)
    expect(read).toHaveBeenCalledTimes(3)
    await vi.advanceTimersByTimeAsync(299_999)
    expect(read).toHaveBeenCalledTimes(3)
    await vi.advanceTimersByTimeAsync(1)
    expect(read).toHaveBeenCalledTimes(4)
  })
})
