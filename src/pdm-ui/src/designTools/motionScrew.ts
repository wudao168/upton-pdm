import type { AxisResult, Check } from './motion'
import type { Param, Product } from './motionCatalog'
import { screwGeometry } from './motionScrewSpecs'

// HIWIN Ballscrews, p.35 (M29–M32). 支撑编号同时用于方案快照，不能按界面次序重新分配。
export const screwSupports = [
  { id:1, label:'固定－支撑', speed:0.689, load:0.5 },
  { id:2, label:'固定－固定', speed:1, load:1 },
  { id:3, label:'固定－自由', speed:0.157, load:0.0625 },
  { id:4, label:'支撑－支撑', speed:0.441, load:0.25 },
] as const

export const screwLabels = {
  supportSpan:'丝杠长度 mm', supportType:'支撑方式', rootDiameter:'螺纹底径 mm', compressionSpan:'受压长度 mm',
} as const
export type ScrewField = keyof typeof screwLabels
export const screwFields = Object.keys(screwLabels) as ScrewField[]
export const screwCheckLabels = ['丝杠临界转速', '丝杠轴向承载力'] as const
export const isScrewCheck = (check:Check)=>screwCheckLabels.some(label=>check.label===label)
export const screwChecks = (axis:AxisResult)=>axis.checks.filter(isScrewCheck)
export const supportOf = (value?:number)=>screwSupports.find(s=>s.id===(value??screwSupports[0].id))
export const isScrewField = (key:Param):key is ScrewField=>Object.hasOwn(screwLabels,key)

export function screwIssue(p: Product) {
  const b=p.params
  for (const key of screwFields) {
    const value=b[key]
    if (value===undefined) continue
    if (p.kind!=='screw') return '仅滚珠丝杠可填写丝杠支撑参数。'
    if (key==='supportType') {
      if (!Number.isInteger(value) || !supportOf(value)) return '请选择有效的丝杠支撑方式。'
    } else if (!Number.isFinite(value) || value<0.01 || value>1e6) {
      return '的'+screwLabels[key].replace(' mm','')+'应在 0.01 到 1000000 mm 之间。'
    }
  }
  if (p.kind==='screw' && b.rootDiameter!=null && b.shaft!=null && b.rootDiameter>b.shaft)
    return '的螺纹底径不能大于丝杠直径。'
  return ''
}

// 轴身按实心钢制丝杠初筛。未核实的尺寸只用于试算，不能据此判定满足。
// https://hiwin.com/wp-content/uploads/2026/08/HIWIN-Ballscrew-Catalog-1.pdf#page=35
// THK A15-30, 式 (6) 另限轴身拉压应力。https://tech.thk.com/en/products/pdf/en_a15_030.pdf#page=1
const speedFactor = 2.71e8, speedAllowance = 0.8
const loadFactor = 40720, kgfToN = 9.8, bucklingAllowance = 0.5
const allowableStress = 147 // MPa
export function screwLimits(p:Product,speedNeed:number,forceNeed:number,stroke:number) {
  if(p.kind!=='screw') return
  const {shaft,supportType}=p.params
  const {rootDiameter,supportSpan,compressionSpan,rootSource,autoLength}=screwGeometry(p.params,stroke)
  const support=supportOf(supportType)
  // 只有公称直径时，承载和限速的上界只能用于排除明显超限，不能据此放行。
  const diameter=rootDiameter??shaft
  if(!support || !diameter || !supportSpan || !compressionSpan || screwIssue(p)) return
  const criticalRpm=speedFactor*support.speed*diameter/supportSpan**2
  const safeRpm=speedAllowance*criticalRpm
  const buckling=bucklingAllowance*kgfToN*loadFactor*support.load*diameter**4/compressionSpan**2
  const stressLimit=allowableStress*Math.PI*diameter**2/4
  const axialLimit=Math.min(buckling,stressLimit)
  // 反算满足本次工况的最小底径，便于按样本复核。力已含整机安全系数。
  const minimumRoot=diameter*Math.max(speedNeed/safeRpm,(forceNeed/buckling)**0.25,Math.sqrt(forceNeed/stressLimit))
  const speedBasis=!rootDiameter?'上界':rootSource||autoLength?'参考':''
  const forceBasis=!rootDiameter?'上界':rootSource||(autoLength&&p.params.compressionSpan==null)?'参考':''
  return {support:support.label,diameter,supportSpan,compressionSpan,rootSource,autoLength,
    speedBasis,forceBasis,estimated:!!speedBasis,
    criticalRpm,safeRpm,buckling,stressLimit,axialLimit,speedNeed,forceNeed,minimumRoot}
}
export type ScrewLimits=NonNullable<ReturnType<typeof screwLimits>>

export function screwReferenceNote(s:ScrewLimits) {
  const notes=[]
  if (s.speedBasis==='上界') notes.push('无匹配底径，按公称直径估算上界')
  if (s.rootSource) notes.push('底径参考 '+s.rootSource)
  if (s.autoLength) notes.push('跨距按行程估算')
  return notes.length ? notes.join('，')+'，请按型号样本和装配图核实。' : ''
}
