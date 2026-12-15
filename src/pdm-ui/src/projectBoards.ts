import {
  Layers, ShieldAlert, CalendarX, Link2Off, CalendarDays, CalendarCheck, Files, TriangleAlert,
  Copy, CircleCheck, DraftingCompass, Boxes, Wrench, SlidersHorizontal, BadgeCheck, CircleHelp,
  FileCheck, PackageCheck, Component, CircuitBoard, Shapes,
} from '@lucide/vue'
import {
  bars, blue, checkedArray, dueDays, gauge, heat, lines, metric, noValues, orange,
  percent, progress, purple, ratio, red, ring, sum, teal, type Period, type Portfolio, type Values,
} from './portfolio'

type Sample = { onTime: number; total: number }
interface ProjectSummary {
  stages: number[]
  warned: number[]
  late: number[] | null
  blocked: number[] | null
  other: number[]
  primary: number[]
  due: number[] | null
  dueWarned: number[] | null
  riskAge: number[]
  ageUnknown: number
  deliveryTrend: (Sample | null)[]
  designTrend: (Sample | null)[]
  opened: Values
  closed: Values
  hasPlans: boolean
  hasDelivery: boolean
  hasRisks: boolean
}
interface DesignSummary {
  projects: number[]
  tasks: number[]
  late: number[]
  today: number[]
  overlap: number[]
  parallel: number[]
  staff: number[]
  due: number[]
  scheduled: number
  lateProjects: number
  dueProjects: number
  overlapProjects: number
  planned: Values
  completed: Values
  active: number[][]
}
export interface BoardSnapshot {
  generatedAt: string | null
  snapshotRefreshing: boolean
  snapshotRefreshFailed: boolean
  canViewCompany: boolean
  period: Period
  weekStart: string
  asOf: string
  project: ProjectSummary
  design: DesignSummary | null
}

const count = (n: unknown) => typeof n === 'number' && Number.isSafeInteger(n) && n >= 0
const counts = (a: unknown, n: number) => checkedArray(a,n,count)
const daily = (a: unknown) => checkedArray(a,7,n => n === null || count(n))
const date = (d:string) => typeof d === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(d) && Number.isFinite(Date.parse(d))
const samples = (a: (Sample | null)[]) => Array.isArray(a) && a.length === 7 && a.every(s =>
  s === null || (s && count(s.onTime) && count(s.total) && s.onTime <= s.total))

/** 只允许固定维度的数字进入图表，业务标签一律来自本地定义。 */
export function validateBoard(data: BoardSnapshot, period: Period = 'current') {
  const p = data?.project, d = data?.design
  if (!p || data.period !== period || !date(data.asOf) || !date(data.weekStart)
    || data.generatedAt !== null && (typeof data.generatedAt !== 'string' || !Number.isFinite(Date.parse(data.generatedAt)))
    || ![data.snapshotRefreshing,data.snapshotRefreshFailed,data.canViewCompany,p.hasPlans,p.hasDelivery,p.hasRisks].every(x => typeof x === 'boolean')
    || ![p.stages,p.warned,p.other].every(a => counts(a,6))
    || ![p.late,p.blocked].every(a => a === null || counts(a,6))
    || ![p.due,p.dueWarned].every(a => a === null || counts(a,7))
    || !counts(p.primary,3) || !counts(p.riskAge,4) || !count(p.ageUnknown)
    || !samples(p.deliveryTrend) || !samples(p.designTrend) || !daily(p.opened) || !daily(p.closed)
    || d !== null && (!d || ![d.projects,d.tasks,d.late,d.today,d.overlap].every(a => counts(a,6))
      || !counts(d.parallel,4) || !counts(d.staff,4) || !counts(d.due,7)
      || ![d.scheduled,d.lateProjects,d.dueProjects,d.overlapProjects].every(count)
      || !daily(d.planned) || !daily(d.completed) || !checkedArray(d.active,6,daily))) {
    throw new Error('看板数据格式异常，请刷新重试。')
  }
  return data
}
const stage = ['设计','备料','装配','调试','验收','待定']
const stageIcons = [DraftingCompass,Boxes,Wrench,SlidersHorizontal,BadgeCheck,CircleHelp]
const gates = ['机械','会签','标准件','非标件','电气','其他']
const gateIcons = [DraftingCompass,FileCheck,PackageCheck,Component,CircuitBoard,Shapes]
const rates = (a: (Sample | null)[]) => a.map(v => v && ratio(v.onTime,v.total))
function onTime(label: string, a: (Sample | null)[]) {
  const s = a.filter((v): v is Sample => !!v).at(-1)
  return metric(CalendarCheck,label,s ? ratio(s.onTime,s.total) : null,
    s?.total ? '近 30 天按期 ' + s.onTime + ' / ' + s.total : '近 30 天暂无样本','%')
}
const total = (a: number[] | null) => a && sum(a)

export function projectPortfolio(p: ProjectSummary, filter: number): Portfolio {
  const active = sum(p.stages), risk = sum(p.warned)
  const due = total(p.due), dueRisk = total(p.dueWarned)
  const safe = due == null || dueRisk == null ? null : due - dueRisk
  const n = p.stages[5] ? 6 : 5
  const phases = stage.slice(0,n)
  const slice = (a: number[] | null) => a?.slice(0,n) ?? noValues(n)
  return {
    scope:'授权范围内 · 按主项目去重',
    empty: active ? '' : '授权范围内暂无执行中项目',
    metrics: [
      metric(Layers,'执行中项目',active,'主项目去重'),
      metric(ShieldAlert,'预警项目',risk,active ? '占执行中项目 ' + percent(ratio(risk,active)) : '暂无执行中项目','','danger'),
      metric(CalendarX,'交付逾期',total(p.late),p.hasDelivery ? '按项目计' : '暂无交付依据','','danger'),
      metric(Link2Off,'受阻项目',total(p.blocked),p.hasPlans ? '存在未解阻塞' : '暂无可读计划','','warning'),
      metric(CalendarDays,'7 天内待交付',due,dueRisk == null ? '暂无交付依据' : '其中预警 ' + dueRisk + ' 个'),
      onTime('交付按期率',p.deliveryTrend),
    ],
    charts: [
      bars('项目阶段分布',phases,slice(filter ? p.warned : p.stages),'个',{options:['全部','预警'],description:'执行中主项目按当前阶段归类，缺少可读阶段时归入待定。'}),
      lines('按期率趋势',[rates(p.deliveryTrend),rates(p.designTrend)],['交付','设计'],'%','所选周各日向前 30 天的到期主项目按期率。交付以计划节点完成为准。'),
      ring('项目首要风险',['交付逾期','前置阻塞','其他风险'],p.primary,'预警项目','个',{colors:[red,orange,purple],description:'按交付逾期、前置阻塞、其他风险的优先级，每个预警项目只计一次。'}),
      gauge('近期交付项目',safe == null || !due ? null : ratio(safe,due),'无预警占比',['无预警','有预警'],[safe,dueRisk],'个','含今天在内未来七天待交付项目的预警情况。'),
      bars('未来 7 天交付',dueDays,p.due ?? noValues(7),'个',{rows:[p.due ?? noValues(7),p.dueWarned ?? noValues(7)],legend:['待交付','有预警'],colors:[blue,orange],description:'有预警项目已包含在待交付总数内。'}),
      progress('各阶段预警率',phases,stageIcons,p.warned.slice(0,n).map((v,j)=>ratio(v,p.stages[j])),'%',orange,'各阶段预警项目数除以该阶段执行中主项目数。'),
      bars('风险持续天数',['1–3天','4–7天','8–14天','≥15天'],p.riskAge,'个',{colors:[purple],note:p.ageUnknown ? '起日待定 ' + p.ageUnknown + ' 个' : '项目数',description:'按首要风险可核实的起日计算，缺失起日不计入天数分组。'}),
      lines('问题处理趋势',[p.opened,p.closed],['新增','关闭'],'项','按所选周登记风险的创建和关闭日期统计。'),
      heat('阶段风险分布',['逾期','阻塞','其他'],[slice(p.late),slice(p.blocked),slice(p.other)],'个',{columns:phases,risk:true,note:'可重叠',description:'同一项目在同类风险内去重，跨类可重复。'}),
    ],
  }
}
export function designPortfolio(d: DesignSummary | null, trend: ProjectSummary['designTrend'], filter: number): Portfolio {
  const scope = '跨项目汇总 · 同一项目可涉及多个环节'
  if (!d) return { scope, empty:'暂无可读取的生效设计计划', metrics:[], charts:[] }
  const count = sum(d.parallel), overlaps = sum(d.overlap)
  return {
    scope,
    empty: count ? '' : '暂无未完成设计任务',
    metrics: [
      metric(Layers,'并行设计项目',count,'存在未完成设计任务'),
      metric(Files,'未完成任务',sum(d.tasks),'共 6 个环节'),
      metric(TriangleAlert,'逾期项目',d.lateProjects,'涉及 ' + sum(d.late) + ' 项任务','','danger'),
      metric(CalendarDays,'7 天内到期',sum(d.due),'涉及 ' + d.dueProjects + ' 个项目','项'),
      metric(Copy,'排程重叠项目',d.overlapProjects,'涉及 ' + overlaps + ' 项任务','','warning'),
      onTime('设计按期率',trend),
    ],
    charts: [
      bars('各环节工作量',gates,filter ? d.tasks : d.projects,filter ? '项' : '个',{options:['项目','任务'],description:'每个项目在同一环节只计一次，跨环节可以重复。'}),
      lines('设计任务趋势',[d.planned,d.completed],['计划','完成'],'项','所选周内按计划和实际完成日期统计。'),
      ring('项目并行环节数',['1 个环节','2 个环节','3 个环节','≥4 个环节'],d.parallel,'设计项目','个'),
      gauge('跨项目排程重叠',ratio(overlaps,d.scheduled),'任务占比',['重叠','已排程'],[overlaps,d.scheduled],'项','未来 7 天内同人同日跨项目的重叠任务占比，重叠仅提示潜在冲突。'),
      bars('设计节点预警',gates,d.late,'项',{rows:[d.late,d.today],legend:['逾期','今日到期'],colors:[red,orange]}),
      progress('重叠任务分布',gates,gateIcons,d.overlap,'项',purple,'同一任务即使多日重叠也只计一次。'),
      bars('人员并行项目数',['1个','2个','3个','≥4个'],d.staff,'人',{colors:[teal],note:'人数',description:'按未来 7 天每人单日最多并行的主项目数分组，不能仅凭项目数判断人员超负荷。'}),
      heat('各环节在排项目',gates,d.active,'个',{note:'按日统计',description:'所选周每日各环节有排程的项目数，同一项目在一个格子内只计一次。'}),
      bars('未来 7 天到期任务',dueDays,d.due,'项',{colors:[blue]}),
    ],
  }
}
