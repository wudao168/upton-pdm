import { describe, expect, it, vi } from 'vitest'
import { flushPromises, shallowMount } from '@vue/test-utils'
import * as api from '../src/api'
import ProjectReportPage from '../src/components/ProjectReportPage.vue'
import { buildReportingRows, drawingStats, knownSum, rate, type ReportingData } from '../src/projectReporting'
import type { WorkbenchProject } from '../src/projectWorkbench'
function fixture():ReportingData {
 const project={id:'p',code:'P001',name:'测试项目',customerCode:'C1',customerName:'客户一',executionUnitName:'事业部一',canReadContent:true,deliveryDate:'2026-11-05',primaryProjectManager:'经理',collaborativeProjectManagers:[],designers:[],responsibleUsers:[],serialNumbers:[]}
 const task={id:'t',name:'设计',stage:'Design',plannedStart:'2026-11-01',plannedFinish:'2026-11-05',actualFinish:'2026-11-04',status:'Completed',completionPercent:100,weight:1,predecessorTaskIds:[],isRequired:true,isMilestone:false,sortOrder:0}
 const entry={project,plan:{id:'plan',currentStage:'Design',approvalStatus:'Approved',tasks:[task],stages:[{code:'Design',name:'设计',participatesInDelivery:true}]},planState:'Approved',warnings:[],budget:null,quality:null,procurement:null,completionPercent:100,canRegisterRisk:true} as unknown as WorkbenchProject
 return {canViewCompany:true,scopeLabel:'公司',workbench:{views:[],view:'',updatedAt:'2026-11-08T00:00:00Z',projects:[entry],risks:[]},details:[{projectId:'p',finance:{settlement:100,budget:80,actual:90,estimated:110,expenses:[]},stageEnteredAt:null,drawings:[],warnings:[]}]}
}
const rows=(data:ReportingData)=>buildReportingRows(data,'2026-11-08','2026-11-01','2026-11-08')
describe('经营报表真实统计边界',()=>{
 it('执行部门按标识筛选同名部门，快照缩小后清除失效的部门选择', async () => {
   const company = fixture()
   const first = company.workbench.projects[0]!
   first.project.executionUnitId = 'department-a'
   const second = structuredClone(first)
   second.project.id = 'second'
   second.project.code = 'P002'
   second.project.executionUnitId = 'department-b'
   company.workbench.projects.push(second)
   const restricted = { ...company, canViewCompany: false, scopeLabel: '部门授权项目', workbench: { ...company.workbench, projects: [first] } }
   const read = vi.spyOn(api, 'readProjectReporting').mockResolvedValueOnce(company).mockResolvedValueOnce(restricted)
   const page = shallowMount(ProjectReportPage, { props: { token: 'report-test', active: true }, global: { stubs: { DepartmentSelectField: false } } })
   try {
     await flushPromises()
     const selector = page.get<HTMLSelectElement>('[aria-label="执行部门"]')
     const count = () => page.findAll('.report-kpi').find(button => button.text().includes('项目数'))!.get('strong').text()
     expect(selector.findAll('option').map(item => (item.element as HTMLOptionElement).value)).toEqual(['', 'department-a', 'department-b'])
     expect(count()).toBe('2')
     await selector.setValue('department-b')
     expect(count()).toBe('1')
     await page.findAll('button').find(button => button.text() === '刷新')!.trigger('click')
     await flushPromises()
     expect(selector.element.value).toBe('')
     expect(selector.text()).toContain('全部授权部门')
     expect(selector.findAll('option').map(item => (item.element as HTMLOptionElement).value)).toEqual(['', 'department-a'])
     expect(page.get('.report-snapshot-status').text()).toContain('统计范围 部门授权项目')
     expect(count()).toBe('1')
   } finally { page.unmount(); read.mockRestore() }
 })
 it('更新期间继续展示已授权的快照，失败后保留数据截至时间', async () => {
   const baseline = { ...fixture(), generatedAt: '2026-11-08T00:00:00Z' }
   vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
   const read = vi.spyOn(api, 'readProjectReporting')
     .mockResolvedValueOnce(baseline)
     .mockResolvedValueOnce({ ...baseline, snapshotRefreshing: true })
     .mockResolvedValueOnce({ ...baseline, snapshotRefreshFailed: true })
   const page = shallowMount(ProjectReportPage, { props: { token: 'report-test', active: true } })
   try {
     await flushPromises()
     const status = page.get('.report-snapshot-status')
     expect(status.text()).toContain('数据截至')
     expect(status.get('time').attributes('datetime')).toBe(baseline.generatedAt)
     expect(status.get('time').text()).toContain('08:00')
     const refresh = page.findAll('button').find(button => button.text() === '刷新')!
     await refresh.trigger('click')
     await flushPromises()
     expect(read).toHaveBeenLastCalledWith('report-test', expect.any(AbortSignal), true)
     expect(status.text()).toContain('正在更新，当前显示上次完整数据')
     expect(refresh.attributes('disabled')).toBeDefined()
     expect(page.findAll('.report-kpi').length).toBeGreaterThan(0)

     await vi.advanceTimersByTimeAsync(4_000)
     await flushPromises()
     expect(read).toHaveBeenLastCalledWith('report-test', expect.any(AbortSignal), false)
     expect(status.text()).toContain('本次更新失败，当前显示上次完整数据，可点击刷新重试。')
     expect(status.get('time').attributes('datetime')).toBe(baseline.generatedAt)
     expect(refresh.attributes('disabled')).toBeUndefined()
     expect(page.findAll('.report-kpi').length).toBeGreaterThan(0)
   } finally {
     page.unmount()
     read.mockRestore()
     vi.useRealTimers()
   }
 })
 it('授权失效后清空已显示的报表并忽略上次请求的迟到回执', async () => {
   let finishPrevious!: (value: ReportingData) => void
   const previous = new Promise<ReportingData>(resolve => { finishPrevious = resolve })
   const read = vi.spyOn(api, 'readProjectReporting')
     .mockResolvedValueOnce(fixture())
     .mockReturnValueOnce(previous)
     .mockRejectedValueOnce(new api.PdmApiError('权限已撤销', 403))
   const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {})
   const page = shallowMount(ProjectReportPage, { props: { token: 'report-test', active: true } })
   try {
     await flushPromises()
     expect(page.find('.report-kpi').exists()).toBe(true)
     await page.findAll('button').find(button => button.text() === '刷新')!.trigger('click')
     const previousSignal = read.mock.calls[1]?.[1]
     window.dispatchEvent(new Event('pdm-authorization-changed'))
     await flushPromises()
     expect(previousSignal?.aborted).toBe(true)
     expect(page.get('[role="alert"]').text()).toBe('当前账号没有查看此项目报表的权限。')
     expect(page.find('.report-kpi').exists()).toBe(false)
     finishPrevious(fixture())
     await flushPromises()
     expect(page.find('.report-snapshot-status').exists()).toBe(false)
     expect(page.find('.report-kpi').exists()).toBe(false)
   } finally {
     page.unmount()
     read.mockRestore()
     consoleError.mockRestore()
   }
 })
 it('初次生成部分失败时不显示完整快照时间', async () => {
   const read = vi.spyOn(api, 'readProjectReporting').mockResolvedValue({
     ...fixture(), generatedAt: null, snapshotRefreshFailed: true,
   })
   const page = shallowMount(ProjectReportPage, { props: { token: 'report-test', active: true } })
   try {
     await flushPromises()
     expect(page.get('.report-snapshot-status').text()).toContain('部分数据暂不可用')
     expect(page.find('.report-snapshot-status time').exists()).toBe(false)
     expect(page.find('.report-kpi').exists()).toBe(true)
   } finally {
     page.unmount()
     read.mockRestore()
   }
 })
 it('区分正式图纸读取失败、部分项目可用与已读取的零张图纸', async () => {
   const data = fixture()
   const second = structuredClone(data.workbench.projects[0]!)
   second.project.id = 'p2'
   second.project.code = 'P002'
   data.workbench.projects.push(second)
   data.details.push({ ...structuredClone(data.details[0]!), projectId: 'p2' })
   for (const detail of data.details) detail.drawings = null
   const read = vi.spyOn(api, 'readProjectReporting').mockImplementation(async () => structuredClone(data))
   const page = shallowMount(ProjectReportPage, { props: { token: 'report-test', active: true } })
   try {
     await flushPromises()
     const kpi = () => page.findAll('button.report-kpi').find(button => button.text().includes('图纸修改率'))!
     expect(kpi().text()).toContain('正式图纸记录待核对')
     expect(page.get('[aria-label="图纸变更趋势"]').text()).toContain('记录待核对')
     expect(kpi().text()).not.toContain('已发布 0')
     data.details[0]!.drawings = []
     await page.setProps({ companyId: 'second' })
     await flushPromises()
     expect(page.get('p[role="status"]').text()).toContain('有 1 个项目的正式图纸记录读取失败')
     data.details[1]!.drawings = []
     await page.setProps({ companyId: 'third' })
     await flushPromises()
     expect(page.find('p[role="status"]').exists()).toBe(false)
     expect(kpi().text()).toContain('已发布 0')
   } finally {
     page.unmount()
     read.mockRestore()
   }
 })
 it('按月复用项目行时，沿用各月自己的准时率分母和统计日', () => {
   const data = fixture()
   const today = '2026-11-08'
   const octoberRows = buildReportingRows(data, today, '2026-10-01', '2026-10-31')
   expect(rate(octoberRows, 'designResult').total).toBe(0)
   const november = { from: '2026-11-01', to: '2026-11-30', today }
   for (const key of ['designResult', 'deliveryResult'] as const) {
     expect(rate(octoberRows, key, november)).toEqual(rate(rows(data), key))
     expect(rate(octoberRows, key, { ...november, today: '2026-11-04' }).total).toBe(0)
   }
   data.workbench.projects[0]!.project.businessStatus = 'Cancelled'
   expect(rate(rows(data), 'deliveryResult', november).total).toBe(0)
 })
 it('到期未完成计入分母，未来任务不计入，缺少日期不计准时',()=>{const d=fixture();expect(rate(rows(d),'deliveryResult').value).toBe(100);d.workbench.projects[0]!.plan!.tasks[0]!.actualFinish=undefined;expect(rate(rows(d),'deliveryResult')).toMatchObject({onTime:0,total:1,value:0});d.workbench.projects[0]!.project.deliveryDate='2026-11-20';expect(rate(rows(d),'deliveryResult').value).toBeNull()})
 it('无交付阶段不得用设计或末节点冒充交付结果',()=>{const d=fixture();d.workbench.projects[0]!.plan!.stages![0]!.participatesInDelivery=false;expect(rate(rows(d),'deliveryResult').total).toBe(0);expect(rows(d)[0]!.issues).toContain('交付节点待补充')})
 it('取消项目不计准时率，草稿计划不能算有效节点',()=>{const d=fixture();d.workbench.projects[0]!.project.businessStatus='Cancelled';expect(rate(rows(d),'designResult').total).toBe(0);d.workbench.projects[0]!.project.businessStatus='';d.workbench.projects[0]!.plan!.approvalStatus='Draft';expect(rate(rows(d),'designResult').value).toBeNull()})
 it('母子项目去重，金额不重复加总，无金额不回填零',()=>{const d=fixture();const child=structuredClone(d.workbench.projects[0]!);child.project.id='c';child.project.parentProjectId='p';d.workbench.projects.push(child);expect(rows(d)).toHaveLength(1);expect(rows(d)[0]!.finance?.settlement).toBe(100);expect(knownSum([null,undefined])).toBeNull();expect(knownSum([null,0])).toBe(0)})
 it('首发不算修改，同图多次修改只计一张，期间边界正确',()=>{const d=fixture();d.details[0]!.drawings=[{id:'drawing',name:'D001',firstPublishedAt:'2026-10-01T00:00:00Z',changes:[{at:'2026-11-02T00:00:00Z',revision:'B',reasons:['客户变更']},{at:'2026-11-03T00:00:00Z',revision:'C',reasons:['设计优化']}]}];const result=drawingStats(rows(d),'2026-11-01','2026-11-08');expect(result).toMatchObject({total:1,changed:1,value:100});expect(result.changes).toHaveLength(2);expect(drawingStats(rows(d),'2026-10-01','2026-10-31').value).toBe(0)})
 it('未知客户不冒充一家客户，跨事业部筛选数据保持标识',()=>{const d=fixture();d.workbench.projects[0]!.project.customerCode=undefined;expect(rows(d)[0]!.customerKey).toBe('')})
})
