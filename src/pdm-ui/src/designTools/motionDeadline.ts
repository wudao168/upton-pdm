import { copy, fmt, type Axis, type AxisInput, type AxisResult, type MotionResult, type MotionStudy } from './motion'
import { commonGearRatios } from './motionPresets'
import { axisReferences } from './motionReferences'
import { bound, motionRequirements, type Requirement } from './motionRequirements'
import { analyze, leadOf } from './motionSizing'

type SpeedLimit = { label:string; check:string; rpm:number; inputSide:boolean; reference?:boolean }

export function motionSpeedLimits(s:MotionStudy, axis:Axis, x:AxisResult):SpeedLimit[] {
  const a=s.axes[axis], b=a.actuator.params, limits:SpeedLimit[]=[]
  function add(label:string,check:string,rpm:number|undefined,inputSide=false,reference=false) {
    if(rpm!=null&&rpm>0&&Number.isFinite(rpm))limits.push({label,check,rpm,inputSide,reference})
  }
  add('电机最高转速','最高转速',a.motor.params.rpm,true)
  add('减速机输入转速','减速机输入转速',a.gear?.params.rpm,true)
  if(a.kind==='screw') {
    const ref=axisReferences(a,x).actuator.rpm
    const sampleLimit=ref&&x.screw&&ref.value+0.01<x.screw.safeRpm ? ref.value : undefined
    add('丝杠许用转速','丝杠许用转速',b.rpm??sampleLimit,false,b.rpm==null)
    add('丝杠轴身许用转速','丝杠临界转速',x.screw?.safeRpm,false,!!x.screw?.speedBasis)
  }
  if(axis==='X'&&s.drive==='机械联动')add('同步轴许用转速','同步轴转速',s.syncRpm)
  return limits
}

const outputRpm=(limit:SpeedLimit, ratio:number)=>limit.rpm/(limit.inputSide?ratio:1)
const minRpm=(limits:SpeedLimit[])=>Math.min(...limits.map(limit=>limit.rpm))
export function speedCeiling(s:MotionStudy, axis:Axis, x:AxisResult) {
  const a=s.axes[axis], ratio=a.gear?.params.ratio??1
  return Math.min(...motionSpeedLimits(s,axis,x).map(limit=>outputRpm(limit,ratio)))*leadOf(a)!/60
}

type AxisDemand = Pick<AxisInput,'speed'|'accel'|'decel'> & {
  critical:number; step:string; duration:number; budget:number
}
type Bottleneck = {
  axis:Axis; critical:number; step:string; duration:number; budget:number
  speed:number; accel:number; decel:number
  limits:string[]; suggestions:Requirement[]
}
export type DeadlineAnalysis = {
  wait:number; moveBudget:number; axes:Bottleneck[]; message?:string
}

function axisSuggestions(s:MotionStudy, r:MotionResult, axis:Axis, speedLimits:SpeedLimit[]):Requirement[] {
  const a=s.axes[axis], x=r.byAxis[axis], ratio=a.gear?.params.ratio??1, lead=leadOf(a)!
  const neededOutput=60*x.speed/lead
  const inputCap=minRpm(speedLimits.filter(l=>l.inputSide))
  const outputCap=minRpm(speedLimits.filter(l=>!l.inputSide))
  const options:Requirement[]=[]
  const ratioMax=inputCap/neededOutput
  if(a.gear&&Number.isFinite(ratioMax)&&ratioMax<ratio-1e-8) {
    const standard=[1,...commonGearRatios].filter(v=>v<=ratioMax&&v<ratio).reduce((n,v)=>Math.max(n,v),0)
    if(ratioMax>=1) options.push({
      label:'减速比',
      value:bound(ratioMax,'',true)+'∶1'+(standard?'，初筛 '+(standard===1?'直连 1∶1':fmt(standard)+'∶1'):''),
      detail:'按输入转速反算，降低减速比会改变电机扭矩和惯量匹配。'
        +(neededOutput>outputCap+1e-8?'已选传动仍有限速。':''),
    })
    else options.push({label:'减速比',value:'现有电机直连转速仍不足',detail:'按固定传动规格核对所需电机转速。'})
  }
  const motor=motionRequirements(s,r,axis).find(g=>g.part==='电机')!.items
  const labels=['最高转速','额定扭矩','峰值扭矩']
  options.push({
    label:'电机需求（每台）',
    value:motor.filter(item=>labels.includes(item.label)).map(item=>item.label+' '+item.value).join(' · '),
    detail:'按当前传动与目标动作试算，扭矩含安全系数。峰值点约 '+fmt(x.atPeak,0)+' rpm，需核对转速与扭矩曲线。'
      +(neededOutput>outputCap+1e-8?'已选传动的输出侧限速低于目标需求。':''),
  })
  return options
}

export function analyzeDeadline(study:MotionStudy, optimized:MotionResult):DeadlineAnalysis {
  const wait=optimized.stages.reduce((sum,stage)=>sum+stage.wait,0)
  const moveBudget=study.target-wait
  const rows={wait,moveBudget,axes:[] as Bottleneck[]}
  if(moveBudget<=1e-8)return {...rows,message:'固定停留合计 '+fmt(wait,3)+' s，已占满目标节拍。请先复核动作中的等待时间。'}
  const durations=optimized.stages.map(stage=>Math.max(...optimized.axes.map(k=>stage.ramps[k].duration)))
  const ratio=moveBudget/durations.reduce((sum,time)=>sum+time,0)
  const demands=new Map<Axis,AxisDemand>()
  for(const [i,stage] of optimized.stages.entries()) {
    const budget=durations[i]*ratio
    for(const k of stage.axes) {
      const ramp=stage.ramps[k]
      if(ramp.duration<=budget+1e-8)continue
      const factor=ramp.duration/budget, a=study.axes[k]
      const previous=demands.get(k)
      // 同时启程且到齐后停留。运动预算按各步骤的当前运动时长分配，并保留原加减速比例。
      const longest=!previous||ramp.duration-budget>previous.duration-previous.budget
      demands.set(k,{
        critical:(previous?.critical??0)+Number(durations[i]-ramp.duration<=1e-8),
        step:longest?stage.name:previous.step,
        duration:longest?ramp.duration:previous.duration,
        budget:longest?budget:previous.budget,
        speed:Math.max(previous?.speed??a.speed,ramp.v*factor),
        accel:Math.max(previous?.accel??a.accel,a.accel*factor**2),
        decel:Math.max(previous?.decel??a.decel,a.decel*factor**2),
      })
    }
  }
  const probe=copy(study)
  for(const [axis,{speed,accel,decel}] of demands)Object.assign(probe.axes[axis],{speed,accel,decel})
  let required:MotionResult
  try { required=analyze(probe,{sampleCurves:false}) }
  catch { return {...rows,message:'目标分配后的速度或加减速超出计算范围，请复核目标节拍和动作要求。'} }
  if(required.cycle>study.target+1e-6)
    return {...rows,message:'按现有动作和停留条件分配的运动时间仍高于目标，请复核动作要求。'}
  rows.axes=[...demands].map(([axis,demand])=>{
    const a=study.axes[axis], x=required.byAxis[axis]
    const limits=motionSpeedLimits(study,axis,optimized.byAxis[axis])
    const outNeed=x.rpm/(a.gear?.params.ratio??1)
    const exceeded=limits.filter(l=>(l.inputSide?x.rpm:outNeed)>l.rpm+1e-8)
    const details=exceeded.map(l=>l.label+' '+fmt(l.rpm,3)+' rpm'+(l.reference?'（参考）':'')
      +'，目标需 '+fmt(l.inputSide?x.rpm:outNeed,3)+' rpm')
    const named=new Set(exceeded.map(l=>l.check))
    for(const check of x.checks)if(check.state==='超限'&&!named.has(check.label))
      details.push(check.label+' '+check.limit+'，目标需 '+check.need)
    if(!a.motor.params.rpm||!a.motor.params.rated||!a.motor.params.peak)
      details.push('电机最高转速、额定或峰值扭矩资料未齐')
    if(!details.length)details.push('当前设定速度 '+fmt(a.speed,3)+' mm/s、加减速 '+fmt(a.accel,3)+' / '+fmt(a.decel,3)
      +' m/s²，所需工况高于当前设定，已录入的部件限值未显示超限')
    return {...demand,axis,speed:x.speed,limits:details,suggestions:axisSuggestions(probe,required,axis,limits)}
  }).sort((a,b)=>Number(!!b.critical)-Number(!!a.critical)||(b.duration-b.budget)-(a.duration-a.budget))
  return rows
}
