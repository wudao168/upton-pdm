import { fmt, type AxisInput, type AxisResult, type UnitKey } from './motion'
import type { Param } from './motionCatalog'
import { screwGeometry, screwSpanAllowance } from './motionScrewSpecs'

export type FieldReference = {
  value:number; basis:string; detail:string; confirmable:boolean; insufficient?:boolean
}
type References = Record<UnitKey,Partial<Record<Param, FieldReference>>>

// 与实际部件参数分开保存。装配要求、对照型号和轴身估算都不能替代厂家限值。
export function axisReferences(a:AxisInput, x:AxisResult):References {
  const refs:References={motor:{},gear:{},actuator:{}}
  if(a.gear){
    const p=a.motor
    const basis='电机输出'
    const name=p.model||basis
    const {flange,shaft}=p.params
    if(flange)refs.gear.inFlange={value:flange,basis,detail:name+'，核对止口、安装孔距和转接板',confirmable:true}
    if(shaft)refs.gear.inShaft={value:shaft,basis,detail:name+'，核对联轴器两端孔径和夹紧套',confirmable:true}
  }
  if(a.kind!=='screw')return refs
  const b=a.actuator.params,ref=refs.actuator
  const {sample,recommendedSpan}=screwGeometry(b,a.stroke)
  if(recommendedSpan)ref.supportSpan={value:recommendedSpan,basis:'行程估算',
    detail:'有效行程加 '+screwSpanAllowance+' mm，核对装配图最大支撑跨距',confirmable:true}
  if(sample)ref.rootDiameter={value:sample.root,basis:sample.model??sample.series,
    detail:'按公称直径和导程匹配，核对实际丝杠螺纹底径',confirmable:true}
  const screw=x.screw
  if(screw && screw.forceBasis!=='上界'){
    const value=Math.floor(screw.axialLimit*100)/100
    if(value>0)ref.buckling={value,basis:'轴身估算',confirmable:false,
      detail:screw.support+'，取屈曲与拉压许用力较小值，另核螺母和支撑轴承',insufficient:screw.forceNeed>screw.axialLimit}
  }
  // 自定义底径与对照样本不一致、或已指定实际部件时，仅沿用本轴的轴身计算。
  const matched=sample?.model && (b.rootDiameter==null || b.rootDiameter===sample.root) && !a.actuator.model ? sample : undefined
  if(matched?.dynamic)ref.dynamic={value:matched.dynamic,basis:matched.model!,confirmable:true,
    detail:'对照螺母基本动额定载荷，核实具体型号、循环数和预压'}
  if(screw && screw.speedBasis!=='上界'){
    const dn=matched?.dnRpm
    const rpm=Math.min(dn??Infinity,screw.safeRpm)
    const value=Math.floor(rpm*100)/100
    if(value>0)ref.rpm={value,basis:dn?matched!.model!:'轴身估算',confirmable:false,insufficient:screw.speedNeed>rpm,
      detail:dn?'DN 限速 '+fmt(dn)+' rpm 与轴身许用转速 '+fmt(screw.safeRpm)+' rpm 取低值'
        :screw.support+'，按底径与跨距计算的轴身许用转速'}
  }
  return refs
}
