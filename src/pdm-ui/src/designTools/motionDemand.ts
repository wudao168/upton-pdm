import { isScrewField,screwFields,screwIssue,screwChecks,screwReferenceNote } from './motionScrew'
import { activeAxes, allAxes, demoUnit, fmt, newMotion, unrestrictedBrands, validate,
  type Axis, type AxisInput, type MotionResult, type MotionStudy, type UnitKey } from './motion'
import type { Kind, Param, Product } from './motionCatalog'
import { paramLabel, transmission, unitLabels } from './motionFields'
import { leadOf } from './motionSizing'

// 复用原有快照结构。旧记录缺少此标记，仍按实际保存的部件校核。
const source = '运动需求计算 · 传动假设 v1'
export const isDemand = (s: MotionStudy) => s.method === '指定选型' && s.axes.X.motor.source === source
export const calculationLabel = (s: MotionStudy) => isDemand(s) ? '需求计算' : '已有方案校核'
const assumptions: Record<Kind,Param[]> = {
  motor: ['ratedRpm','inertia','mass'],
  gear: ['ratio','efficiency','inertia','mass'],
  screw: ['shaft','lead',...screwFields,'efficiency','carriage','mass','inertia'],
  belt: ['pitch','teeth','efficiency','carriage','mass','inertia']
}
// 同步带允许只知道每转行程。此时不从示例补入齿距、齿数，以免覆盖真实输入。
function directLead(p: Product) {
  return p.kind === 'belt' && p.params.lead != null && !(p.params.pitch && p.params.teeth)
}
function assumptionKeys(p: Product): Param[] {
  return directLead(p) ? ['lead', ...assumptions.belt.filter(k => k !== 'pitch' && k !== 'teeth')] : assumptions[p.kind]
}
function assumed(p: Product): Product {
  const kind = p.kind
  const params: Product['params'] = {}
  for (const key of assumptionKeys(p)) if (p.params[key] != null) params[key] = p.params[key]
  const model = kind === 'belt' || kind === 'screw' ? transmission[kind] : unitLabels[kind]
  return { kind, brand:'未指定', model, series:'', source, params }
}
export function assumedUnit(kind: Kind) {
  return assumed(demoUnit(kind))
}
type Parts = Pick<AxisInput,UnitKey>
function assumptionsFor(a: AxisInput): Parts {
  return { motor:assumed(a.motor), gear:a.gear ? assumed(a.gear) : null, actuator:assumed(a.actuator) }
}
export function newDemand(example=true) {
  const s = newMotion(example)
  s.method = '指定选型'
  for (const k of allAxes) Object.assign(s.axes[k], assumptionsFor(s.axes[k]))
  return s
}
export function restoreMotion(s: MotionStudy) {
  s.autoBrands ??= unrestrictedBrands()
  validate(s)
  if (!isDemand(s)) s.method = '已有方案校核'
  return s
}
export function manualUnit(p: Product): Product {
  const params={...p.params}
  // 传动几何和质量估值可供试算。实际额定转速由用户录入。
  delete params.ratedRpm
  return { ...p, brand:'', model:'', source:'手动填写', params }
}
// 两种方式共用动作及负载。分别保留用户修改过的传动假设和手选部件，切换或暂时隐藏轴时不覆盖。
export function calculationModes() {
  const manual: Partial<Record<Axis,Parts>> = {}
  const demand: Partial<Record<Axis,Parts>> = {}
  const parked=new Set<Axis>()
  const gearBackup: Partial<Record<Axis,Product>> = {}
  function change(s: MotionStudy, toDemand: boolean) {
    const enabled = activeAxes(s)
    const defaults = newDemand(false)
    for (const k of allAxes) {
      const a = s.axes[k]
      const fromAssumptions = a.motor.source === source
      const {motor, gear, actuator} = a
      if (!parked.has(k)) {
        if (fromAssumptions) demand[k] = {motor, gear, actuator}
        else manual[k] = {motor, gear, actuator}
      }
      if (!enabled.includes(k)) {
        // 隐藏轴在快照中也要通过校验，临时保留未完成输入，在本页重新启用时恢复。
        if (!parked.has(k) && (!fromAssumptions || axisError(a,k))) {
          const fallback = defaults.axes[k]
          Object.assign(a,assumptionsFor(fallback),{kind:fallback.kind})
          parked.add(k)
        }
        continue
      }
      parked.delete(k)
      if (!demand[k]) {
        // 打开历史型号后首次试算，沿用其已知的传动参数，缺项使用相同类型的可编辑估值。
        const base = defaults.axes[k]
        const merge=(p:Product, fallback:Product)=> {
          const unit=assumed(p)
          const defaults = assumed(fallback).params
          for (const field of assumptionKeys(p)) if (defaults[field] != null) unit.params[field] ??= defaults[field]
          return unit
        }
        demand[k] = {motor:merge(motor,base.motor),gear:gear?merge(gear,base.gear??demoUnit('gear')):null,
          actuator:merge(actuator,demoUnit(a.kind))}
      }
      const d = demand[k]!
      if (toDemand) {
        Object.assign(a, d, {kind:d.actuator.kind})
      } else {
        const b = manual[k] ??= {motor:manualUnit(d.motor), gear:d.gear ? manualUnit(d.gear) : null, actuator:manualUnit(d.actuator)}
        Object.assign(a, b, {kind:b.actuator.kind})
      }
    }
    s.method = toDemand ? '指定选型' : '已有方案校核'
  }
  function toggleGear(s: MotionStudy, k: Axis) {
    const a = s.axes[k]
    if (a.gear) { gearBackup[k] = a.gear; a.gear = null }
    else a.gear = gearBackup[k] ?? assumedUnit('gear')
  }
  return { change, toggleGear }
}
export function demandFields(a: AxisInput) {
  return (['actuator','gear','motor'] as const).flatMap(key => {
    const p = a[key]
    if (!p) return []
    return assumptionKeys(p).filter(key=>!isScrewField(key)).map(field => {
      const label = field==='ratedRpm' ? '参考转速 rpm' : field==='efficiency' ? (key==='gear'?'减速机':'传动件')+'效率'
        : ['mass','inertia'].includes(field) ? (key==='actuator'?'传动件':unitLabels[key])+paramLabel(p,field)
        : paramLabel(p,field)
      return {p,field,label,optional:field==='shaft',advanced:!['shaft','lead','teeth','pitch','ratio','ratedRpm','efficiency'].includes(field)}
    })
  })
}
export function demandError(s: MotionStudy) {
  for (const k of activeAxes(s)) {
    const error=axisError(s.axes[k],k)
    if (error) return error
  }
  return ''
}
function axisError(a:AxisInput,k:Axis) {
    const b = a.actuator.params
    const issue=screwIssue(a.actuator)
    if(issue)return k+' 轴丝杠'+issue
    for (const {p,field,label,optional} of demandFields(a)) {
      const n = p.params[field]
      if(optional && n==null) continue
      if (n == null || !Number.isFinite(n) || n < 0 || n > 1e12 ||
          (n===0 && !['mass','carriage'].includes(field)) ||
          (field==='teeth' && !Number.isInteger(n)) || (field==='efficiency' && n>1) ||
          (field==='ratio' && n<1)) return '请检查 '+k+' 轴的'+label+'。'+(field==='teeth'?'齿数应为正整数。':field==='ratio'?'减速比不能小于 1。':'')
    }
    if (b.mass! < b.carriage!) return k+' 轴传动总质量应包含滑台质量。'
  return ''
}
export function geometryHint(a: AxisInput) {
  const rpm = a.motor.params.ratedRpm, ratio = a.gear ? a.gear.params.ratio : 1
  if (!rpm || !ratio || rpm<=0 || ratio<1 || !(a.speed>0) || ![rpm,ratio,a.speed].every(Number.isFinite)) return ''
  const travel = 60*a.speed*ratio/rpm
  const pitch = a.actuator.params.pitch
  const limit = a.kind==='belt' ? pitch && pitch>0 && Number.isFinite(pitch) ? '带轮至少 '+Math.ceil(travel/pitch)+' 齿' : '' :
    '丝杠导程至少 '+fmt(Math.ceil(travel*1000)/1000,3)+' mm'
  return limit && Number.isFinite(travel) ? '仅按目标线速度和参考转速换算，'+limit+'。'+(a.kind==='belt'?'另核最小轮齿数、啮合和带宽。':'另核临界转速和支撑方式。') : ''
}
export function demandNotes(s:MotionStudy, r:MotionResult) {
  const notes = [...r.warnings]
  for (const k of r.axes) {
    const o = r.byAxis[k], a = s.axes[k]
    if (o.screw) {
      for(const check of screwChecks(o)) if(check.state==='超限')
        notes.push(k+' 轴'+check.label+'超限，需求 '+check.need+'，限值 '+check.limit+'。')
      if(o.screw.estimated) notes.push(k+' 轴'+screwReferenceNote(o.screw))
    } else if(a.kind==='screw') notes.push(k+' 轴请补充丝杠直径或底径及有效长度，复核临界转速和轴向承载力。')
    if (!o.speed) notes.push(k+' 轴未设置位移，请补充动作后选型。')
    if (o.rpm > a.motor.params.ratedRpm!+1e-7) notes.push(k+' 轴转速超过参考值，请复核高速段扭矩或修改传动参数。')
    if (o.inertia > a.motor.params.inertia!*s.maxInertia) notes.push(k+' 轴假定转子惯量偏小，请按惯量下限选取后复算扭矩。')
    if (k==='X' && s.drive==='机械联动')
      for (const c of o.checks) if (c.label.startsWith('同步轴') && c.state!=='满足')
        notes.push(c.label+'需求 '+c.need+'，'+(c.state==='超限'?'超过设定上限。':'请核对许用值。'))
  }
  return notes
}
export function transmissionText(a:AxisInput) {
  const diameter = a.kind==='screw' && a.actuator.params.shaft ? ' Ø'+fmt(a.actuator.params.shaft,4)+' mm' : ''
  return transmission[a.kind]+diameter+' · '+fmt(leadOf(a)!,4)+' mm/转 · '+(a.gear ? fmt(a.gear.params.ratio!,4)+'∶1' : '直连')
}
