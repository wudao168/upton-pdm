import { createClientUuid } from './clientId'

export const fields = {
  project: '项目编号', projectName:'项目名称', customer:'客户名称', code:'产品编号', product:'产品名称', version:'产品版本',
  specimen:'工件编号', device:'设备名称', serial:'设备编号', company:'测试公司', tester:'测试人员',
}
export const keys = Object.keys(fields) as (keyof typeof fields)[]
export const parameter = () => ({ name:'', value:'', unit:'', note:'' })
export const maxSamples = 1000
export function fresh(author:string,company='') {
  const now = new Date()
  return {
    ...Object.fromEntries(keys.map(k=>[k,''])) as Record<keyof typeof fields,string>,
    company, tester:author.trim() || '姓名待补充', projectId:'', params:[parameter()], reference:'', tolerance:'', lower:'', upper:'',
    limits:false, percent:'20', sigma:'6', cgMin:'1.33', cgkMin:'1.33', strict:false,
    values:Array<string>(50).fill(''), decision:'', note:'',
    date:new Date(+now-now.getTimezoneOffset()*60000).toISOString().slice(0,10), revision:1, id:createClientUuid()
  }
}
export type Study = ReturnType<typeof fresh> & { item?:string; unit?:string; start?:string; end?:string; seconds?:string }
export type GageSummary={id:string;projectId?:string;title:string;saved:string;author:string}
export type SavedGage={summary:GageSummary;content:string}
export const gageProjectSavedEvent='pdm:project-gage-saved'
export function readSavedGage(record:SavedGage){
  const study=JSON.parse(record.content) as Study
  if(study.revision!==1||study.id!==record.summary.id||!analyze(study).result)throw new Error('报告数据无效。')
  return study
}
export function numeric(s:string){
  return /^[+-]?(?:\d+\.?\d*|\.\d+)(?:e[+-]?\d+)?$/i.test(s.trim()) ? Number(s) : NaN
}
export function pasted(text:string){
  const lines=text.split(/\r\n|[\r\n]/)
  while(lines.length && !lines[lines.length-1].trim()) lines.pop()
  if(!lines.length) return []
  const rows=lines.map(row=>row.split(/[\t,，;；]/).flatMap(c=>c.trim().split(/\s+/)))
  if(rows.some(row=>row.length!==rows[0].length||row.some(x=>!Number.isFinite(numeric(x))))) return null
  return rows[0].flatMap((_,i)=>rows.map(row=>row[i]))
}
export function fmt(v:number, digits=8){
  if(!Number.isFinite(v))return '—'
  return v && (Math.abs(v)<1e-6||Math.abs(v)>=1e8) ? v.toExponential(6) : String(+v.toFixed(digits))
}
export function timing(d:Study){
  const start=Date.parse(d.start||''),end=Date.parse(d.end||''),seconds=numeric(d.seconds||'')
  const actual=(end-start)/1000,expected=seconds*d.values.length
  const error=(d.start||d.end)&&!(actual>0)?'请填写完整的起止时间，结束时间须晚于开始时间。':
    d.seconds&&!(seconds>0&&Number.isFinite(expected))?'单次节拍应为正数。':''
  const minutes=(s:number)=>Number.isFinite(s)?fmt(s/60,3)+' 分钟':'—'
  return {error,expected:minutes(expected),actual:minutes(actual),delta:minutes(actual-expected),average:actual>0?fmt(actual/d.values.length,3)+' 秒':'—'}
}
export function summarizeReadings(values: readonly number[]) {
  const origin = values[0]
  const offset = values.reduce((sum, value) => sum + (value - origin), 0) / values.length
  const sd = Math.sqrt(values.reduce((sum, value) => sum + ((value - origin) - offset) ** 2, 0) / (values.length - 1))
  return { origin, offset, mean: origin + offset, sd }
}
// Two-sided Student t probability using the incomplete-beta recurrence for integer degrees of freedom.
function biasProbability(t:number,df:number){
  if(!Number.isFinite(t))return 0
  const theta=Math.atan(Math.abs(t)/Math.sqrt(df)),s=Math.sin(theta),c=Math.cos(theta)
  if(df===1)return 1-2*theta/Math.PI
  let tail=df%2?1-2*theta/Math.PI:1-s
  let term=df%2?2*s*c/Math.PI:s*c*c/2
  for(let degrees=df%2?3:4;degrees<=df;degrees+=2){tail-=term;term*=c*c*(degrees-1)/degrees}
  return Math.max(0,Math.min(1,tail))
}
export function analyze(d:Study){
  const values=d.values.map(numeric),n=values.length
  const x=numeric(d.reference),t=d.limits?numeric(d.upper)-numeric(d.lower):numeric(d.tolerance)
  const k=numeric(d.percent),m=numeric(d.sigma),g=numeric(d.cgMin),h=numeric(d.cgkMin)
  const bad=values.findIndex((v,i)=>d.values[i].trim()&&!Number.isFinite(v))
  if(bad>=0)return {error:'第 '+(bad+1)+' 次读数无效，请输入数字。'}
  if(!Number.isFinite(x)||!(t>0&&Number.isFinite(t)))return {error:'请填写参考值和正的总公差，使用规格限时上限须大于下限。'}
  if(![k,m,g,h].every(v=>v>0&&Number.isFinite(v))||k>100)return {error:'公差占比须在 0～100% 之间且大于零，研究变差和判定下限须为正数。'}
  if(n<10||n>maxSamples)return {error:'测量次数须在 10～1000 次之间。'}
  const gap=values.findIndex(v=>!Number.isFinite(v))
  if(gap>=0)return {error:'请补齐第 '+(gap+1)+' 次读数，或调整计划次数。'}
  // 先减去首个读数，避免小偏差被较大的测量基值淹没。
  const {origin,offset,mean,sd}=summarizeReadings(values)
  const bias=origin-x+offset
  if(!sd)return {error:'读数无变差，无法计算能力指数。请核对量具分辨力和录入数据。'}
  const width=t*k/100,sv=m*sd,cg=width/sv,cgk=(width-2*Math.abs(bias))/sv
  if(![mean,bias,sd,sv,cg,cgk,width,x+width/2,x-width/2].every(Number.isFinite)||!(width>0))return {error:'数值超出计算范围，请更换计量单位。'}
  const meets=(v:number,min:number)=>d.strict?v>min:v>=min
  const passG=meets(cg,g),passK=meets(cgk,h),pass=passG&&passK
  const sign=d.strict?'>':'≥'
  const stats=[
    ['测量次数',String(n)],['参考值',fmt(x)],['总公差',fmt(t)],['均值',fmt(mean)],
    ['标准差',fmt(sd)],['偏倚',fmt(bias)],['最小值',fmt(Math.min(...values))],['最大值',fmt(Math.max(...values))],
    ['极差',fmt(Math.max(...values)-Math.min(...values))],['研究变差',fmt(m)+'σ = '+fmt(sv)],
    ['公差占比',fmt(k)+'%'],['重复性占公差',fmt(sv/t*100,3)+'%']
  ]
  const statistic=bias/(sd/Math.sqrt(n))
  stats.push(['绝对偏倚',fmt(Math.abs(bias))],['偏倚 t 值',fmt(statistic,4)],
    ['偏倚双侧 P 值',biasProbability(statistic,n-1)<0.000001?'＜0.000001':fmt(biasProbability(statistic,n-1),6)],
    ['综合占公差',cgk>0?fmt(k/cgk,3)+'%':'不适用'])
  const formulas=[
    'Cg = (K × T) / (m × Sg) = ('+fmt(k/100)+' × '+fmt(t)+') / ('+fmt(m)+' × '+fmt(sd)+') ≈ '+cg.toFixed(3),
    'Cgk = (K × T / 2 − |偏倚|) / (m × Sg / 2) = ('+fmt(width/2)+' − '+fmt(Math.abs(bias))+') / ('+fmt(m/2)+' × '+fmt(sd)+') ≈ '+cgk.toFixed(3)
  ]
  const conclusion=(pass?'两项指数均达标。':(!passG?'Cg 未达标，请检查重复测量条件。':'')+(!passK?'Cgk 未达标，请核对参考值和校准状态。':''))+
    (n<50?' 不足 50 次，结果仅供初步参考。':'')
  return {error:'', result:{values,n,x,t,mean,bias,sd,width,cg,cgk,passG,passK,pass,stats,formulas,conclusion,sign}}
}
export type Analysis = NonNullable<ReturnType<typeof analyze>['result']>
