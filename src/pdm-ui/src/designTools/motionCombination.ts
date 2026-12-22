import { copy, angleOf, fmt, isLimitFailure, titleOf, type Axis, type AxisInput, type AxisResult, type MotionResult, type MotionStudy } from './motion'
import { catalog, motorPresetGroups, type Product } from './motionCatalog'
import { speedCeiling } from './motionDeadline'
import { motionEntryGuide, motionReference } from './motionEntry'
import { axisReferences } from './motionReferences'
import { requiredDynamic } from './motionRequirements'
import { analyze, leadOf } from './motionSizing'

type Settings = Pick<AxisInput,'speed'|'accel'|'decel'>
type AxisTarget = Settings & {axis:Axis}
type Parts = Pick<AxisInput,'motor'|'gear'>
type AxisCombination = {axis:Axis; after:Settings & Partial<Parts>; description:string[]}
export type MotionIssue = {axis:Axis; label:string; reference:boolean; ratio:number; need?:string; limit?:string}
type AxisReview = {axis:Axis; checks:({label:string}&ReturnType<typeof motionReference>)[]}
export type MotionCombination = {
  cycle:number; axes:AxisCombination[]; issues:MotionIssue[]
  pending:number; review:AxisReview[]; assumptions:string[]
}

function combinationReview(s:MotionStudy,r:MotionResult):AxisReview[] {
  const guide=motionEntryGuide(s,r)
  return r.axes.map(axis=>{
    const checks=r.byAxis[axis].checks.filter(c=>c.state!=='满足'&&!isLimitFailure(c))
      .map(c=>({label:c.label,...motionReference(s,axis,c,guide)}))
    return {axis,checks}
  })
}

export function issuesOf(s:MotionStudy,r:MotionResult,axes=r.axes):MotionIssue[] {
  return axes.flatMap(axis=>{
    const a=s.axes[axis], x=r.byAxis[axis]
    const issues:MotionIssue[]=x.checks.filter(c=>c.state==='超限')
      .map(c=>({axis,label:c.label,reference:!isLimitFailure(c),ratio:c.ratio??2,need:c.need,limit:c.limit}))
    const refs=axisReferences(a,x).actuator
    function add(label:string,need:number,limit:number,unit:string){
      if(need>limit+1e-8)issues.push({axis,label,reference:true,ratio:need/limit,
        need:fmt(need,3)+' '+unit,limit:fmt(limit,3)+' '+unit})
    }
    if(a.actuator.params.rpm==null&&refs.rpm?.insufficient)
      add('丝杠许用转速',x.screw!.speedNeed,refs.rpm.value,'rpm')
    if(a.actuator.params.buckling==null&&refs.buckling?.insufficient)
      add('轴向抗压稳定性',x.screw!.forceNeed,refs.buckling.value,'N')
    if(a.actuator.params.dynamic==null&&refs.dynamic&&x.cubic>0)
      add('丝杠额定寿命',requiredDynamic(s,r,axis),refs.dynamic.value,'N')
    return issues
  })
}

const motors=catalog.filter(p=>p.kind==='motor'&&p.params.rpm&&p.params.rated&&p.params.peak)
const motorLabels=new Map(motorPresetGroups.flatMap(g=>g.options).map(({product,label})=>[product.model,label]))
const reducers=catalog.filter(p=>p.kind==='gear'&&p.params.ratio&&p.params.rpm&&p.params.rated&&p.params.peak)
const rankBy=(a:number[],b:number[])=>{
  for(let i=0;i<a.length;i++)if(Math.abs(a[i]-b[i])>1e-8)return a[i]-b[i]
  return 0
}
const editCount=(a:AxisInput,b:Parts)=>Number(a.motor!==b.motor)+Number(a.gear!==b.gear)
const excess=(value:number,limit?:number)=>limit==null?0:Math.max(0,value/Math.max(limit,1e-9)-1)

function gearOptions(a:AxisInput) {
  const known=new Map<number,Product[]>()
  for(const gear of reducers) {
    const ratio=gear.params.ratio!
    const group=known.get(ratio)??[]
    const affinity=(p:Product)=>Number(p.brand===a.gear?.brand)*2+Number(p.series===a.gear?.series)
    group.push(gear)
    group.sort((x,y)=>affinity(y)-affinity(x)||(x.params.mass??Infinity)-(y.params.mass??Infinity))
    if(group.length>2)group.pop()
    known.set(ratio,group)
  }
  return [...new Set([a.gear,null,...[...known.values()].flat()])]
}

function selectParts(s:MotionStudy,axis:Axis,goal:AxisResult):Parts[] {
  const a=s.axes[axis], byChange=new Map<number,{parts:Parts; rank:number}[]>()
  const motorOptions=[a.motor,...motors.filter(p=>p.model!==a.motor.model||p.brand!==a.motor.brand)]
    .filter(p=>p===a.motor||angleOf(s,axis)===0||!!p.params.brake)
  const gears=gearOptions(a)
  const output=60*goal.speed/leadOf(a)!
  for(const gear of gears) {
    const ratio=gear?.params.ratio??1, rpm=output*ratio
    const factor=(a.gear?.params.ratio??1)/ratio
    for(const motor of motorOptions) {
      if(gear&&(gear!==a.gear||motor!==a.motor)&&motor.params.flange&&gear.params.inFlange&&motor.params.flange!==gear.params.inFlange)continue
      if(gear&&(gear!==a.gear||motor!==a.motor)&&motor.params.shaft&&gear.params.inShaft&&motor.params.shaft!==gear.params.inShaft)continue
      const parts={motor,gear}
      const mask=Number(motor!==a.motor)+2*Number(gear!==a.gear)
      const rank=excess(rpm,motor.params.rpm)+excess(rpm,gear?.params.rpm)
        +excess(goal.peak*s.safety*factor,motor.params.peak)+excess(goal.rms*s.safety*factor,motor.params.rated)
        +(motor!==a.motor?(motor.params.power??1e5)/1e7:0)
      const bucket=byChange.get(mask)??[]
      if(bucket.length<3||rank<bucket[2].rank) {
        bucket.push({parts,rank});bucket.sort((x,y)=>x.rank-y.rank);if(bucket.length>3)bucket.pop()
        byChange.set(mask,bucket)
      }
    }
  }
  const options=[...byChange.values()].flat().sort((a,b)=>a.rank-b.rank)
  return [{motor:a.motor,gear:a.gear},...options
    .filter(x=>editCount(a,x.parts)>0).map(x=>x.parts)]
}

function compactAxis(axis:Axis,before:AxisInput,after:AxisInput):AxisCombination|undefined {
  const {speed,accel,decel}=after
  if(!editCount(before,after)&&speed===before.speed&&accel===before.accel&&decel===before.decel)return
  const change:Settings&Partial<Parts>={speed,accel,decel}
  if(after.gear!==before.gear)change.gear=after.gear
  if(after.motor!==before.motor)change.motor=after.motor
  const m=after.motor.params
  const data=(n:number|undefined,digits:number)=>n==null?'待核实':fmt(n,digits)
  const motor=after.motor.brand==='汇川' ? motorLabels.get(after.motor.model) : undefined
  return {axis,after:change,description:[
    '减速比 '+(after.gear?fmt(after.gear.params.ratio!,4)+'∶1 · '+titleOf(after.gear):'直连 1∶1'),
    (after.kind==='screw'?'已选丝杠导程 ':'已选同步带每转位移 ')+fmt(leadOf(after)!,4)+' mm/转'
      +(after.kind==='screw'&&after.actuator.params.shaft?' · 公称直径 '+fmt(after.actuator.params.shaft)+' mm':''),
    '电机 '+(motor?'汇川 '+motor:titleOf(after.motor))+'，最高 '+data(m.rpm,0)+' rpm，额定／峰值 '+data(m.rated,3)+' / '+data(m.peak,3)+' N·m',
  ]}
}

// 目标动作沿用原序列。逐轴筛选后复算全组合，包含其他轴部件更换产生的载荷变化。
export function trialCombination(input:MotionStudy,targets:AxisTarget[]):MotionCombination|undefined {
  if(!targets.length)return
  const s=copy(input), before={...s.axes}
  for(const {axis,speed,accel,decel} of targets)s.axes[axis]={...before[axis],speed,accel,decel}
  const run=()=>analyze(s,{sampleCurves:false})
  const goal=run()
  for(const {axis} of [...targets].sort((a,b)=>b.axis.localeCompare(a.axis))) {
    const initial=s.axes[axis], desired=goal.byAxis[axis]
    let chosen=initial, best=[Infinity]
    for(const parts of selectParts(s,axis,desired)) {
      const trial={...initial,...parts}
      s.axes[axis]=trial
      const cap=speedCeiling(s,axis,desired)
      trial.speed=Math.max(1e-6,Math.min(initial.speed,Math.floor(cap*1e6)/1e6))
      let result:MotionResult
      try { result=run() } catch { continue }
      const x=result.byAxis[axis], issues=issuesOf(s,result,[axis])
      const count=issues.filter(i=>!i.reference).length
      const over=issues.reduce((sum,i)=>sum+Math.max(0,i.ratio-1),0)
      const missing=Number(!trial.motor.params.rpm||!trial.motor.params.rated||!trial.motor.params.peak)
        +Number(!!trial.gear&&(!trial.gear.params.rpm||!trial.gear.params.rated||!trial.gear.params.peak))
      const score=[count,issues.length,over,missing,Math.max(0,result.cycle-s.target),
        editCount(before[axis],parts),x.checks.filter(c=>c.state==='待核实').length]
      if(rankBy(score,best)<0){best=score;chosen=trial}
    }
    s.axes[axis]=chosen
  }
  const axes=goal.axes.flatMap(axis=>compactAxis(axis,before[axis],s.axes[axis])??[])
  if(!axes.length)return
  const result=run()
  const issues=issuesOf(s,result)
  const review=combinationReview(s,result)
  const assumptions=axes.flatMap(row=>[
    ...(row.after.motor?[row.axis+' 轴电机变更，请核对供电、驱动器和安装接口。']:[]),
  ])
  return {cycle:result.cycle,axes,issues,assumptions,review,
    pending:review.reduce((n,row)=>n+row.checks.length,0)}
}
