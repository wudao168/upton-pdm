import { activeAxes, allAxes, copy, newMotion, type Axis, type MotionStudy } from './motion'
import { defaultReferenceRpm, motionAdvice, type MotionAdvice } from './motionAdvice'
import { catalog } from './motionCatalog'
import { assumedUnit, calculationModes, manualUnit, newDemand, restoreMotion } from './motionDemand'
import { components } from './motionSizing'

export type AxisControl = {
  autoSpeed: boolean
  autoAccel: boolean
  time: number | null
  referenceRpm: number
}
export function axisControls(automatic=true) {
  const defaults = ():AxisControl=>({autoSpeed:automatic,autoAccel:automatic,time:null,referenceRpm:defaultReferenceRpm})
  return {X:defaults(),Y:defaults(),Z:defaults()}
}
export type Controls = ReturnType<typeof axisControls>
export type AdviceByAxis = Partial<Record<Axis,MotionAdvice>>

export function verificationControls(example=true):Controls {
  const settings=axisControls()
  if(example)Object.assign(settings.X,{autoSpeed:false,autoAccel:false})
  return settings
}

export function pendingGearAxes(study:MotionStudy) {
  return activeAxes(study).filter(axis=>{
    const gear=study.axes[axis].gear
    return gear!=null && gear.params.ratio==null
  })
}

export function adviseAxes(s:MotionStudy, settings:Controls):AdviceByAxis {
  const results:AdviceByAxis = {}
  for(const k of activeAxes(s)) results[k] = motionAdvice(s.axes[k],s.profile,settings[k])
  return results
}
export function applyAdvice(s:MotionStudy, advice:AdviceByAxis) {
  for(const k of activeAxes(s)){
    const values=advice[k]?.values
    if(values) Object.assign(s.axes[k],values)
  }
}
// 龙门示例复用目录中的完整订货号。底径、支撑跨距及 Y/Z 轴运动参数沿用自动计算。
const catalogMotor=(model:string)=>catalog.find(p=>p.kind==='motor' && p.model===model)!
const gantryAxes = {
  X: {mass:25, shaft:25, motor:catalogMotor('MS1H4-40B30CB-A331R')},
  Y: {mass:15, shaft:20, motor:catalogMotor('MS1H4-75B30CB-A331R')},
  Z: {mass:5, shaft:16, motor:catalogMotor('MS1H4-40B30CB-A334R')},
}
export function newVerification(example=true) {
  const s=example ? newMotion() : newDemand(false)
  if(example){
    s.method='已有方案校核'
    s.drive='单侧驱动'
    s.payload=5
    s.tool=5
    Object.assign(s.axes.X,{speed:435.32333,accel:.55555556,decel:.55555556})
    for(const k of allAxes){
      const a=s.axes[k], {mass,shaft,motor}=gantryAxes[k]
      a.mass=mass
      a.motor=copy(motor)
      a.gear=null
      a.kind='screw'
      a.actuator=manualUnit(assumedUnit(a.kind))
      Object.assign(a.actuator.params,{shaft,lead:10})
    }
  }else{
    calculationModes().change(s,false)
    for(const k of activeAxes(s)) {
      const gear=s.axes[k].gear
      if(gear)gear.params={}
    }
  }
  applyAdvice(s,adviseAxes(s,verificationControls(example)))
  return s
}

// 旧快照要求两个文字字段都有值。仅在提交副本上标明缺项，避免用虚构的厂商或编号作为校验条件。
const missingBrand='（品牌未填）', missingModel='（型号未填）'
export function verificationSnapshot(study:MotionStudy) {
  if(study.method!=='已有方案校核')return study
  const s=copy(study)
  for(const k of allAxes)for(const {product:p} of components(s.axes[k])){
    if(!p.brand.trim())p.brand=missingBrand
    if(!p.model.trim())p.model=missingModel
  }
  return s
}
export function openVerification(data:MotionStudy) {
  const s=restoreMotion(data)
  if(s.method==='已有方案校核')for(const k of allAxes)for(const {product:p} of components(s.axes[k])){
    if(p.brand===missingBrand)p.brand=''
    if(p.model===missingModel)p.model=''
  }
  return s
}
