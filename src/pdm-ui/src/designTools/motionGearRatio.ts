import { activeAxes, cycleExceedsTarget, type Axis, type MotionStudy } from './motion'
import { issuesOf } from './motionCombination'
import { demandError, isDemand } from './motionDemand'
import { commonGearRatios } from './motionPresets'
import { motionRequirements } from './motionRequirements'
import { studyResult } from './motionSizing'
import { adviseAxes, applyAdvice, pendingGearAxes, type Controls } from './motionVerification'

const ratios = commonGearRatios.filter(ratio => [3, 5, 7, 10, 15].includes(ratio))
const otherAxisRatio = 5

export type GearRatioTrialInput = { study:MotionStudy; controls:Controls }
type Performance = {
  cycle:number; power:string; peak:string; rated:string; rpm:string
  state:'试算达到'|'节拍超时'|'已知限值超限'|'参考不足'|'未设目标'|'未设置位移'
  details:string[]
}
type RatioRow = {ratio:number; performance?:Performance; error?:string}
export type GearRatioComparison = {
  target:number; otherRatio:number; error?:string
  axes:{axis:Axis; rows:RatioRow[]}[]
}

export function compareGearRatios({study,controls}:GearRatioTrialInput):GearRatioComparison {
  const pending=pendingGearAxes(study), axes=activeAxes(study)
  // 每轴单独替换候选速比。已确认的其他轴保持原速比，尚未确认的轴使用统一对照值。
  const baseline={...study,axes:{...study.axes}}
  for(const axis of pending){
    const a=study.axes[axis], gear=a.gear!
    baseline.axes[axis]={...a,gear:{...gear,params:{...gear.params,ratio:otherAxisRatio}}}
  }
  function evaluate(axis?:Axis,ratio=otherAxisRatio){
    const input={...baseline,axes:{...baseline.axes}}
    for(const key of axes)input.axes[key]={...baseline.axes[key]}
    if(axis){
      const gear=input.axes[axis].gear!
      input.axes[axis].gear={...gear,params:{...gear.params,ratio}}
    }
    const advice=adviseAxes(input,controls)
    for(const key of axes){
      const error=advice[key]?.error
      if(error)return {error:key+' 轴 · '+error}
    }
    applyAdvice(input,advice)
    const error=isDemand(input)?demandError(input):''
    if(error)return {error}
    const {result,error:invalid}=studyResult(input,false)
    if(!result)return {error:invalid}
    return {input,result,issues:issuesOf(input,result)}
  }
  const reference=evaluate()
  const comparison:GearRatioComparison={target:study.target,otherRatio:otherAxisRatio,axes:pending.map(axis=>({
    axis,rows:ratios.map((ratio):RatioRow=>{
      const {input,result,issues,error}=ratio===otherAxisRatio?reference:evaluate(axis,ratio)
      if(!input||!result||!issues)return {ratio,error}
      const [motor]=motionRequirements(input,result,axis,controls[axis].referenceRpm)
      const value=(label:string)=>motor.items.find(item=>item.label===label)!.value
      const late=cycleExceedsTarget(result.cycle,study.target)
      const exceeded=issues.some(issue=>!issue.reference)
      const state=!result.byAxis[axis].speed?'未设置位移':late?'节拍超时':exceeded?'已知限值超限':
        issues.length?'参考不足':study.target?'试算达到':'未设目标'
      return {ratio,performance:{
        cycle:result.cycle,power:value('额定功率参考'),peak:value('峰值扭矩'),rated:value('额定扭矩'),rpm:value('最高转速'),state,
        details:issues.map(issue=>issue.axis+' 轴 · '+issue.label+(issue.reference?'参考不足':'超限')
          +(issue.need&&issue.limit?'（需求 '+issue.need+' / 限值 '+issue.limit+'）':'')),
      }}
    }),
  }))}
  const all=comparison.axes.flatMap(axis=>axis.rows)
  const error=all[0]?.error
  if(error&&all.every(row=>row.error===error))comparison.error=error
  return comparison
}
