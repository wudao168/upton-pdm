import type { ScrewLimits } from './motionScrew'
import { createClientUuid } from '../clientId'
import type { StudyHeader } from './useStudyRecord'
import { demo, type Product } from './motionCatalog'
import {parameterIssue} from './motionFields'

export const modes = ['水平单轴','垂直单轴','倾斜单轴','双列同步轴','XY 两轴','XZ 两轴','XYZ 三轴','双列 XY','双列 XYZ'] as const
export const drives = ['单列驱动','单侧驱动','机械联动','双伺服同步'] as const
export const methods = ['自动选型','指定选型','已有方案校核'] as const
export const profiles = ['梯形','S 曲线'] as const
export const allAxes = ['X','Y','Z'] as const
export type Axis = typeof allAxes[number]
export type UnitKey = 'motor'|'gear'|'actuator'
export type AutoBrands = Record<UnitKey,string>
export const unrestrictedBrands=():AutoBrands=>({motor:'',gear:'',actuator:''})
export type Pos = Record<Axis,number>
export type Action = {name:string;loaded:boolean;wait:number;target:Pos}
export type AxisInput = {
  kind:'belt'|'screw';stroke:number;speed:number;accel:number;decel:number;mass:number;friction:number;external:number
  armX:number;armY:number;armZ:number;precision:number;radial:number;axial:number
  motor:Product;gear:Product|null;actuator:Product;lockMotor:boolean;lockGear:boolean;lockActuator:boolean
}
export type MotionStudy = StudyHeader & {
  autoBrands:AutoBrands
  mode:typeof modes[number]; drive:typeof drives[number]; method:typeof methods[number];profile:typeof profiles[number]
  angle:number; payload:number;tool:number;span:number;offset:number;safety:number;maxInertia:number;life:number;target:number
  share:number;syncRpm:number;syncTorque:number;notes:string;axes:Record<Axis,AxisInput>;steps:Action[]
}
export type Check = {label:string;required?:number;need:string;limit:string;state:'满足'|'超限'|'待核实';ratio?:number;referenceBasis?:string}
export type AxisResult = Pick<AxisInput,UnitKey> & {
  screw?:ScrewLimits
  outPeak:number;outRms:number;atPeak:number;cubic:number
  mass:number;structure:number;upper:number;slide:number;peak:number;rpm:number;power:number;rms:number;speed:number
  force:number;inertia:number;hold:number;regen:number;share:number;sideLoads:number[];units:number;motors:number
  peakPercent:number|null;checks:Check[];verdict:string;warnings:string[];cost:number|null
}
export type State = {position:number;speed:number;accel:number;torque:number;rpm:number;power:number}
export type Frame = {time:number;stage:number;axes:Record<Axis,State>}
type Ramp = {from:number;to:number;v:number;t1:number;flat:number;t2:number;duration:number}
type Stage = {name:string;start:number;end:number;axes:Axis[];loaded:boolean;ramps:Record<Axis,Ramp>;wait:number}
export type MotionResult = {
  axes:Axis[];cycle:number;byAxis:Record<Axis,AxisResult>;stages:Stage[];samples:Frame[];cost:number|null;verdict:string;warnings:string[]
}
export const fmt=(v:number,digits=2)=>!Number.isFinite(v)?'—':v!==0&&Math.abs(v)<10**(-digits)?v.toExponential(2):String(+v.toFixed(digits))
export const cycleExceedsTarget=(cycle:number,target:number)=>target>0&&cycle>target+1e-8
export const isLimitFailure=(check:Check)=>check.state==='超限'&&!check.referenceBasis
export function axisCheckVerdict(checks:Check[]) {
  if(checks.some(isLimitFailure))return '未通过'
  return checks.some(check=>check.state==='满足')?'通过':'暂无明确限值'
}
export function machineCheckVerdict(study:MotionStudy,result:MotionResult) {
  if(result.axes.some(axis=>result.byAxis[axis].checks.some(isLimitFailure)))return '未通过'
  if(cycleExceedsTarget(result.cycle,study.target))return '未通过 · 节拍超出目标'
  return result.axes.every(axis=>axisCheckVerdict(result.byAxis[axis].checks)==='通过')?'通过':'暂无明确限值'
}
export const copy=<T>(v:T):T=>JSON.parse(JSON.stringify(v))
export const activeAxes=(s:MotionStudy):Axis[]=>s.mode==='垂直单轴'?['Z']:allAxes.filter(a=>a==='X'||s.mode.includes(a))
export const isDual=(s:MotionStudy)=>s.mode.startsWith('双列')
export const countUnits=(s:MotionStudy,k:Axis)=>k==='X'&&['机械联动','双伺服同步'].includes(s.drive)?2:1
export const countMotors=(s:MotionStudy,k:Axis)=>k==='X'&&s.drive==='双伺服同步'?2:1
export function titleOf(p:Product|null){
  if(!p)return '直连'
  return [p.brand,p.model].filter(Boolean).join(' ') || ({motor:'手填电机',gear:'手填减速机',belt:'手填同步带',screw:'手填丝杠'})[p.kind]
}
export const angleOf=(s:MotionStudy,a:Axis)=>a==='Z'?90:s.mode==='倾斜单轴'?s.angle:0
export const demoUnit=(kind:Product['kind'])=>copy(demo.find(p=>p.kind===kind)!)
export function newMotion(example=true):MotionStudy{
  const now=new Date()
  function input(k:Axis,stroke:number,speed:number,mass:number):AxisInput{
    const kind=k==='Z'?'screw':'belt'
    return {kind,stroke,speed,accel:k==='Z'?3:4,decel:k==='Z'?3:4,mass,friction:0.02,external:0,armX:0,armY:0,armZ:0,
      precision:0.1,radial:0,axial:0,motor:copy(demo[k==='X'?1:0]),gear:k==='Z'?null:copy(demo[4]),actuator:demoUnit(kind),
      lockMotor:false,lockGear:false,lockActuator:false}
  }
  const s:MotionStudy={
    id:createClientUuid(),revision:1,date:new Date(+now-now.getTimezoneOffset()*60000).toISOString().slice(0,10),
    projectId:'',project:'',projectName:'',customer:'',product:'',company:'',tester:'',item:example?'示例 · 龙门搬运':'方案1',
    mode:example?'双列 XYZ':'水平单轴',drive:example?'双伺服同步':'单列驱动',method:'自动选型',autoBrands:unrestrictedBrands(),profile:'梯形',
    payload:example?10:0,tool:example?2:0,span:800,offset:0,angle:30,share:60,syncRpm:0,syncTorque:0,
    safety:1.3,maxInertia:10,life:10000,target:10,notes:'',steps:[],axes:{X:input('X',900,1200,example?12:0),Y:input('Y',550,800,4),Z:input('Z',200,350,1)}
  }
  s.steps=makeSteps(s,example)
  return s
}
export const startOf=(s:MotionStudy):Pos=>({X:0,Y:0,Z:s.axes.Z.stroke})
export function makeSteps(s:MotionStudy,pick:boolean):Action[]{
  const start=startOf(s),end={...start}
  const axes=activeAxes(s)
  for(const k of axes)end[k]=k==='Z'?0:s.axes[k].stroke
  const row=(name:string,target:Pos,loaded:boolean,wait=0):Action=>({name,target:{...target},loaded,wait})
  if(!pick||!axes.includes('Z')||axes.length===1)return [row('负载去程',end,true,.2),row('负载返回',start,true,.2)]
  const high={...end,Z:start.Z}
  return [row('空载下降',{...start,Z:0},false,.3),row('取件上升',start,true),row('带载移送',high,true),
    row('下降放件',end,true,.3),row('空载上升',high,false),row('空载返回',start,false)]
}
export function setMode(s:MotionStudy,mode:MotionStudy['mode']){
  s.mode=mode
  s.drive=isDual(s)?s.drive==='单列驱动'?'双伺服同步':s.drive:'单列驱动'
  if(mode==='双列同步轴'&&s.drive==='单侧驱动')s.drive='机械联动'
}
export function changeStroke(s:MotionStudy,a:Axis,value:number){
  const old=s.axes[a].stroke
  if(old>0&&value>0)for(const step of s.steps)if(step.target[a]===old)step.target[a]=value
  s.axes[a].stroke=value
}
function requireNumber(v:number,label:string,min=0,max=1e12){
  if(!Number.isFinite(v)||v<min||v>max)throw new Error('请填写有效的'+label+'（'+min+' ～ '+max+'）。')
}
export function validate(s:MotionStudy){
  if(s.revision!==1||!modes.includes(s.mode)||!drives.includes(s.drive)||isDual(s)===(s.drive==='单列驱动')||
    !methods.includes(s.method)||!profiles.includes(s.profile))throw new Error('请检查组合形式、驱动方式与运动曲线。')
  for(const [v,n] of [[s.payload,'工件质量'],[s.tool,'夹具质量'],[s.target,'目标节拍'],[s.life,'目标寿命'],[s.syncRpm,'同步轴许用转速'],[s.syncTorque,'同步轴许用扭矩']] as const)requireNumber(v,n)
  requireNumber(s.angle,'倾角',0,90);requireNumber(s.offset,'偏心距',-1e6,1e6)
  requireNumber(s.span,'跨距',.01,1e6);requireNumber(s.share,'单侧负担',50,100)
  requireNumber(s.safety,'安全系数',1,100);requireNumber(s.maxInertia,'惯量比上限',.01)
  if(!s.steps.length||s.steps.length>60)throw new Error('请保留 1～60 个动作。')
  for(const k of allAxes){
    const a=s.axes[k]
    for(const [v,n] of [[a.stroke,'行程'],[a.speed,'速度'],[a.accel,'加速度'],[a.decel,'减速度'],[a.precision,'重复精度要求']] as const)
      requireNumber(v,k+' 轴'+n,.000001,1e6)
    for(const [v,n] of [[a.mass,'本级附加质量'],[a.friction,'摩擦系数'],[a.external,'外力'],[a.radial,'径向载荷'],[a.axial,'轴向载荷']] as const)
      requireNumber(v,k+' 轴'+n)
    for(const v of [a.armX,a.armY,a.armZ])requireNumber(v,k+' 轴力臂',-1e6,1e6)
    if(!['belt','screw'].includes(a.kind)||a.actuator.kind!==a.kind||a.motor.kind!=='motor'||(a.gear&&a.gear.kind!=='gear'))throw new Error(k+' 轴产品类型不匹配。')
    for(const u of [a.motor,a.gear,a.actuator]){
      if(!u)continue
      if(s.method!=='已有方案校核'&&(!u.model.trim()||!u.brand.trim()))throw new Error('请填写'+k+' 轴的品牌与型号。')
      if(u.brand.length>100||u.model.length>100||u.series.length>100||u.source.length>1000)
        throw new Error(k+' 轴品牌、型号、系列各不超过 100 字，参数来源不超过 1000 字。')
      const issue=parameterIssue(u)
      if(issue)throw new Error(k+' 轴 '+titleOf(u)+issue)
    }
  }
  s.steps.forEach((step,i)=>{
    if(!step.name.trim()||step.name.length>80)throw new Error('请填写第 '+(i+1)+' 个动作名称，最长 80 字。')
    requireNumber(step.wait,'第 '+(i+1)+' 步停留时间',0,86400)
    for(const k of allAxes)requireNumber(step.target[k],'第 '+(i+1)+' 步 '+k+' 目标位置',0,activeAxes(s).includes(k)?s.axes[k].stroke:1e6)
  })
}

// 每步各轴同时启程，先到的轴保持，到齐后停留。S 曲线用半余弦速度过渡，输入为峰值加速度。
export function ramp(a:AxisInput,from:number,to:number,smooth:boolean):Ramp{
  const distance=Math.abs(to-from)
  const k=(smooth?Math.PI/2:1)/1000
  const v=Math.min(a.speed,Math.sqrt(2*distance/(k/a.accel+k/a.decel)))
  const t1=v*k/a.accel,t2=v*k/a.decel
  const flat=v?Math.max(0,distance/v-(t1+t2)/2):0
  return {from,to,v,t1,flat,t2,duration:t1+flat+t2}
}
export function schedule(s:MotionStudy):Stage[]{
  const list=activeAxes(s)
  let time=0,prev=startOf(s)
  return s.steps.map(step=>{
    const path=(k:Axis)=>ramp(s.axes[k],prev[k],list.includes(k)?step.target[k]:prev[k],s.profile==='S 曲线')
    const ramps={X:path('X'),Y:path('Y'),Z:path('Z')}
    const axes=list.filter(k=>ramps[k].duration>0)
    const start=time
    time+=Math.max(0,...axes.map(k=>ramps[k].duration))+step.wait
    prev=step.target
    return {name:step.name,start,end:time,axes,ramps,wait:step.wait,loaded:step.loaded}
  })
}
function transition(t:number,duration:number,v:number,smooth:boolean){
  const u=t/duration
  if(smooth)return {d:v*duration*(u-Math.sin(Math.PI*u)/Math.PI)/2,s:v*(1-Math.cos(Math.PI*u))/2,a:v*Math.PI*Math.sin(Math.PI*u)/(2*duration)}
  return {d:v*t*u/2,s:v*u,a:v/duration}
}
export function motionAt(r:Ramp,t:number,smooth:boolean){
  const {v,from,to,t1,t2,flat,duration}=r
  if(t>=duration||!duration)return {position:to,speed:0,accel:0}
  const dir=Math.sign(to-from)
  if(t<t1){
    const p=transition(Math.max(0,t),t1,v,smooth)
    return {position:from+dir*p.d,speed:dir*p.s,accel:dir*p.a/1000}
  }
  if(t<t1+flat)return {position:from+dir*v*(t-t1/2),speed:dir*v,accel:0}
  const p=transition(duration-t,t2,v,smooth)
  return {position:to-dir*p.d,speed:dir*p.s,accel:-dir*p.a/1000}
}
export function sampleMotion(result:MotionResult,time:number):Frame{
  const list=result.samples
  if(time<=0)return list[0]
  if(time>=result.cycle)return list[list.length-1]
  let lo=0,hi=list.length-1
  while(hi-lo>1){const m=(lo+hi)>>1;if(list[m].time<=time)lo=m;else hi=m}
  const a=list[lo],b=list[hi],f=(time-a.time)/(b.time-a.time||1)
  const state=(k:Axis)=>{
    const u=a.axes[k],v=b.axes[k],mix=(key:keyof State)=>u[key]+f*(v[key]-u[key])
    return {position:mix('position'),speed:mix('speed'),accel:mix('accel'),torque:mix('torque'),rpm:mix('rpm'),power:mix('power')}
  }
  return {time,stage:a.stage,axes:{X:state('X'),Y:state('Y'),Z:state('Z')}}
}
