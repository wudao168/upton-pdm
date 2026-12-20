import { screwLabels,screwFields,screwIssue } from './motionScrew'
import {brands,catalog,demo,type Param,type Kind,type Product} from './motionCatalog'
import type {AxisInput,MotionStudy,UnitKey} from './motion'

export const unitLabels={actuator:'丝杠 / 同步带',gear:'减速机',motor:'电机'} as const
export const unitKeys:UnitKey[]=['actuator','gear','motor']
export const autoKeys:UnitKey[]=['motor','gear','actuator']
export const isDemo=(p:Product)=>demo.some(d=>d.brand===p.brand)
export function autoBrandSummary(s:MotionStudy){
  if(s.method!=='自动选型'||!s.autoBrands)return ''
  return autoKeys.map(k=>unitLabels[k]+' '+(s.autoBrands[k]||'不限')).join(' · ')
}
export function brandOptions(kinds:Kind[],products:Product[],selected=''){
  const names=new Set(kinds.flatMap(k=>brands[k]))
  for(const p of products)if(kinds.includes(p.kind)&&p.brand?.trim())names.add(p.brand)
  if(selected)names.add(selected)
  return [...names]
}
export function availableBrands(s:MotionStudy,library:Product[],key:UnitKey,active:AxisInput[]){
  const kinds:Kind[]=key==='actuator'?[...new Set(active.map(a=>a.kind))]:[key]
  const local=active.flatMap(a=>a[key]?[a[key]!]:[])
  return brandOptions(kinds,[...catalog,...library,...local.filter(p=>!isDemo(p))],s.autoBrands?.[key])
}
export const transmission={belt:'同步带',screw:'滚珠丝杠'}
export const paramLabels:Record<Param,string>={
  ...screwLabels,
  cost:'单价 元',mass:'总质量 kg',length:'外形长度 mm',flange:'输出法兰 mm',shaft:'输出轴径 mm',
  inFlange:'输入法兰 mm',inShaft:'输入轴径 mm',carriage:'滑台质量 kg',ratio:'减速比',rated:'额定扭矩 N·m',peak:'峰值扭矩 N·m',
  ratedRpm:'额定转速 rpm',rpm:'许用转速 rpm',power:'额定功率 W',inertia:'惯量 kg·m²',brake:'保持扭矩 N·m',peakTime:'过载时长 s',regen:'周期回馈容量 J',
  efficiency:'传动效率 0～1',backlash:'回差 角分',radial:'允许径向力 N',axial:'允许轴向力 N',lead:'每转行程 mm',
  stroke:'最大行程 mm',speed:'最大速度 mm/s',accel:'加速度 m/s²',force:'推力 N',momentX:'Mx N·m',momentY:'My N·m',
  momentZ:'Mz N·m',load:'许用载荷 kg',accuracy:'重复精度 mm',dynamic:'动额定载荷 N',buckling:'抗压许用力 N',
  tension:'有效拉力 N',pitch:'齿距 mm',teeth:'带轮齿数'
}
// 整机额定字段保留在历史快照中。这里仅提供传动计算使用的几何、质量及能力参数。
const linear:Param[]=['carriage','efficiency']
const group:Record<Kind,Param[]>={
  motor:['power','rated','peak','ratedRpm','rpm','brake','peakTime','regen','flange','shaft'],
  gear:['ratio','efficiency','rated','peak','rpm','radial','axial','inFlange','inShaft','flange','shaft'],
  screw:['shaft','lead',...screwFields,...linear,'rpm','dynamic','buckling'],belt:['lead','pitch','teeth',...linear,'tension'],
}
export const paramsOf=(p:Product):Param[]=>[...group[p.kind],'inertia','mass','length','cost']
export function paramLabel(p:Product,key:Param){
  if(p.kind==='screw' && key==='shaft')return '丝杠直径 mm'
  if(p.kind==='screw' && key==='lead')return '丝杠导程 mm'
  if(p.kind==='gear' && key==='rpm')return '输入转速 rpm'
  return paramLabels[key]
}
type NumericKeys<T> = {[K in keyof T]:T[K] extends number?K:never}[keyof T]
type HeaderKey=NumericKeys<Omit<MotionStudy,'revision'>>
type InputKey=NumericKeys<AxisInput>
export const loadFields:[HeaderKey,string][]=[['payload','工件质量 kg'],['tool','夹具质量 kg'],['safety','安全系数'],['target','目标节拍 s']]
export const otherFields:[HeaderKey,string][]=[['life','目标寿命 h'],['maxInertia','惯量比上限']]
export function dualFields(s:MotionStudy){
  const f:[HeaderKey,string][]=[]
  if(s.mode==='倾斜单轴')f.push(['angle','倾角 °'])
  if(s.drive!=='单列驱动')f.push(['span','双列跨距 mm'],['offset','重心偏移 mm'])
  if(s.drive==='双伺服同步')f.push(['share','单侧最大负担 %'])
  if(s.drive==='机械联动')f.push(['syncRpm','同步轴上限 rpm'],['syncTorque','同步轴扭矩 N·m'])
  return f
}
export const basicFields:[InputKey,string][]=[['stroke','有效行程 mm'],['speed','目标速度 mm/s'],['accel','加速度 m/s²'],['decel','减速度 m/s²'],['mass','本级附加 kg']]
export const forceFields:[InputKey,string][]=[['friction','摩擦系数'],['external','正向阻力 N'],['radial','减速机径向力 N'],['axial','减速机轴向力 N']]
const positiveParams=new Set(['ratio','lead','efficiency','pitch','teeth','inertia','rated','peak','rpm','ratedRpm','speed','accel','power','force'])
export function parameterIssue(p:Product){
  const issue=screwIssue(p)
  if(issue)return issue
  if(p.kind==='gear'&&p.params.ratio!=null&&p.params.ratio<1)return '的减速比不能小于 1。'
  if(p.kind==='screw'&&p.params.shaft===0)return '的丝杠直径应大于 0，未知请留空。'
  if(p.kind==='belt'){
    const {pitch,teeth}=p.params
    if(teeth!=null&&(!Number.isInteger(teeth)||teeth<1))return '的带轮齿数须为正整数。'
    if(!p.params.lead&&(pitch==null)!==(teeth==null))return '请同时填写齿距和带轮齿数，或直接填写每转行程。'
  }
  for(const [key,n] of Object.entries(p.params)){
    if(!Object.hasOwn(paramLabels,key)||!Number.isFinite(n)||n<0||n>1e12)return '的参数应为有效非负数，未知请留空。'
    if(n===0&&positiveParams.has(key))return '的'+paramLabel(p,key as Param)+'应大于 0，未知请留空。'
  }
  if((p.params.efficiency??1)>1)return '的传动效率不能超过 1。'
  return ''
}
export function validProduct(p:Product){
  return p&&typeof p.brand==='string'&&p.brand.trim()&&p.brand.length<=100&&typeof p.model==='string'&&p.model.trim()&&p.model.length<=100
    &&typeof p.series==='string'&&p.series.length<=100&&typeof p.source==='string'&&p.source.length<=1000&&Object.hasOwn(group,p.kind)
    &&p.params&&typeof p.params==='object'&&!Array.isArray(p.params)&&!parameterIssue(p)
}
export function readLibrary(key:string):Product[]{
  try{
    const data=JSON.parse(localStorage.getItem(key)??'[]')
    return Array.isArray(data)?data.filter(validProduct).slice(0,60):[]
  }catch{return []}
}
