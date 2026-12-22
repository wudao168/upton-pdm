import { activeAxes, type Axis, type Check, type MotionStudy, type MotionResult, type UnitKey } from './motion'
import { motorPresetGroups, type Param, type Product } from './motionCatalog'
import { paramLabel, transmission, unitLabels } from './motionFields'
import { bound, requiredDynamic } from './motionRequirements'
import { screwCheckLabels } from './motionScrew'
import { axisReferences, type FieldReference } from './motionReferences'

const motorSamples=motorPresetGroups.flatMap(group=>group.options.map(option=>option.product))

export type EntryField = {
  axis:Axis; unit:UnitKey; key:Param; label:string; hint:string; required:boolean; title:string; reference?:FieldReference
}
export type EntryGroup = Partial<Record<Param,EntryField>>
type AxisFields = Record<UnitKey,EntryGroup>
export function fieldPrompt(f:EntryField) {
  if(f.reference)return referenceText(f)+' · '+f.reference.basis+'。'+f.reference.detail
  return f.required?'计算必填':'需按实际部件资料填写'
}
export function referenceText(f:EntryField, withUnit=false) {
  const ref=f.reference!
  const unit=withUnit?' '+f.title.split(' ').slice(1).join(' '):''
  if(ref.basis==='工况需求')return '需求 ≥ '+ref.value+unit
  return (ref.insufficient?'参考不足 ':'参考 ')+ref.value+unit
}
export function referenceWarning(f:EntryField) {
  const ref=f.reference
  if(!ref?.insufficient)return ''
  const [name,unit]=f.title.split(' ')
  return ref.basis+' 的'+name+'参考值为 '+ref.value+' '+unit+'，低于工况要求 '+f.hint.replace('≥ ','')+' '+unit+'。'
}
const empty = ():AxisFields=>({motor:{},gear:{},actuator:{}})
const referenceNotes:Record<string,string>={
  周期制动回馈估算:'按单台驱动的每周期机械回馈能量给出容量需求参考',
  丝杠许用转速:'根据运动速度与导程给出所需转速，补齐轴身尺寸后可估算限速',
  轴向抗压稳定性:'按工况峰值轴向力给出所需抗压能力，补齐轴身尺寸后可估算抗压限值',
}

// 限值直接沿用校核时的原始需求。不要把达标所需的最小值写成产品的实际额定能力。
const limits:Record<string,[UnitKey,Param]>={
  电机峰值扭矩:['motor','peak'], 周期有效扭矩:['motor','rated'], 最高转速:['motor','rpm'],
  连续过载时长:['motor','peakTime'], 周期制动回馈估算:['motor','regen'], 静态保持扭矩:['motor','brake'],
  减速机输入转速:['gear','rpm'], 减速机峰值扭矩:['gear','peak'], 减速机等效扭矩初筛:['gear','rated'],
  输出径向力:['gear','radial'], 输出轴向力:['gear','axial'],
  丝杠许用转速:['actuator','rpm'],
  轴向抗压稳定性:['actuator','buckling'], 同步带有效拉力:['actuator','tension'],
}

export function motionEntryGuide(s:MotionStudy,r?:MotionResult) {
  const fields={X:empty(),Y:empty(),Z:empty()}
  const links=new Map<string,EntryField[]>()
  const axes=activeAxes(s)
  const all:EntryField[]=[]
  const references=new Map(axes.map(k=>[k,r && axisReferences(s.axes[k],r.byAxis[k])]))
  for(const axis of axes){
    const a=s.axes[axis], b=a.actuator.params
    function add(reason:string,unit:UnitKey,key:Param,hint='按样本填',target:Axis=axis,required=false) {
      const p=s.axes[target][unit]
      if(!p||p.params[key]!=null) return
      const group=fields[target][unit]
      if(!group[key]){
        const title=paramLabel(p,key)
        const label=target+' 轴'+(unit==='actuator'?transmission[s.axes[target].kind]:unitLabels[unit])+title
        const reference=references.get(target)?.[unit][key] ?? (
          Object.hasOwn(referenceNotes,reason) && hint.startsWith('≥ ')
            ? {value:Number(hint.slice(2)),confirmable:false,basis:'工况需求',detail:referenceNotes[reason]}
            : undefined
        )
        group[key]={axis:target,unit,key,label,title,hint,required,reference}
        all.push(group[key])
      }
      // 保留各项校核关联的字段，同时维持录入页定位首个缺项的行为。
      if(reason){
        const linked=links.get(axis+reason)
        if(linked)linked.push(group[key])
        else links.set(axis+reason,[group[key]])
      }
    }
    add('','gear','ratio','必填',axis,true)
    if(a.kind==='screw') add('','actuator','lead','必填',axis,true)
    else if(!b.lead && !(b.pitch&&b.teeth)){
      if(b.pitch||b.teeth) add('','actuator',b.pitch?'teeth':'pitch','配套填写',axis,true)
      else add('','actuator','lead','或填齿距和齿数',axis,true)
    }
    const x=r?.byAxis[axis]
    if(!x || !r) continue
    for(const c of x.checks){
      if(c.state!=='待核实')continue
      const name=c.label
      const pair=limits[name]
      if(pair){
        const hint=c.required && c.required>0 ? bound(c.required) :
          c.required===0 && Object.hasOwn(referenceNotes,name) ? '≥ 0' : '按样本填'
        add(name,...pair,hint)
      }else if(name==='质量与惯量依据'){
        for(const k of axes.slice(axes.indexOf(axis)+1)){
          for(const unit of ['motor','gear','actuator'] as const) add(name,unit,'mass','按样本填',k)
        }
        add(name,'actuator','carriage')
        for(const unit of ['actuator','gear'] as const){
          add(name,unit,'efficiency')
          add(name,unit,'inertia')
        }
        add(name,'motor','inertia')
      }else if(name==='负载惯量比') add(name,'motor','inertia')
      else if(name==='转速与扭矩包络') add(name,'motor','ratedRpm')
      else if(name==='电机与减速机法兰'||name==='电机输出轴径'){
        const flange=name.endsWith('法兰')
        add(name,'motor',flange?'flange':'shaft')
        add(name,'gear',flange?'inFlange':'inShaft')
      }else if(name==='丝杠额定寿命' && x.cubic>0){
        const needed=requiredDynamic(s,r,axis)
        const ref=references.get(axis)?.actuator.dynamic
        if(ref)ref.insufficient=ref.value<needed
        add(name,'actuator','dynamic',bound(needed))
      }
      else if(name==='丝杠轴身校核'||name===screwCheckLabels[0]||name===screwCheckLabels[1]){
        if(b.rootDiameter==null && b.shaft==null) add(name,'actuator','shaft','选或填')
        add(name,'actuator','rootDiameter','按样本核对')
        if(name!==screwCheckLabels[1]||b.compressionSpan==null)add(name,'actuator','supportSpan','按图纸核对')
      }
    }
  }
  const manual=all.filter(f=>!f.reference)
  const automatic=all.filter(f=>f.reference)
  const estimates=automatic.filter(f=>!f.reference?.confirmable)
  const linkedFields=(axis:Axis|'整机',label:string)=>links.get(axis+label)??[]
  const locate=(axis:Axis|'整机',label:string)=>linkedFields(axis,label)[0]
  function referenceOnly(axis:Axis|'整机',label:string) {
    const ref=locate(axis,label)?.reference
    return !!ref&&!ref.confirmable
  }
  function checkState(axis:Axis,check:Check) {
    if(check.state!=='待核实'||!referenceOnly(axis,check.label))return check.state
    return locate(axis,check.label)?.reference?.insufficient?'参考不足':'参考'
  }
  function limitText(axis:Axis|'整机',label:string,limit:string){
    const field=locate(axis,label)
    if(!field || (limit!=='缺参数' && limit!=='待核实'))return limit
    const ref=field.reference
    const unit=field.title.split(' ').slice(1).join(' ')
    if(ref)return referenceText(field,true)+' · '+ref.basis
    return '需手填'+(/^[≥≤]/.test(field.hint)?' · '+field.hint+' '+unit:'')
  }
  return {fields,all,manual,automatic,estimates,linkedFields,locate,limitText,referenceOnly,checkState}
}
export type EntryGuide=ReturnType<typeof motionEntryGuide>

export function motionReference(s:MotionStudy,axis:Axis|'整机',check:Check,guide?:EntryGuide) {
  if(check.referenceBasis)return {value:check.limit,source:'丝杠轴身估算',insufficient:check.state==='超限'}
  const fields=guide?.linkedFields(axis,check.label)??[]
  for(const field of fields){
    if(field.unit!=='motor')continue
    const motor=s.axes[field.axis].motor
    const sample=motorSamples.find(p=>p.brand===motor.brand&&p.model===motor.model)
    const value=sample?.params[field.key]
    if(sample&&value!=null)return {value:field.title.replace(' ',' '+value+' '),source:sample.model+' 样本'}
  }
  const field=fields.find(f=>f.reference&&f.reference.basis!=='工况需求')
  if(field?.reference)return {value:(field.key==='dynamic'?'动额定载荷 ':'')+referenceText(field,true).replace(/^参考(?:不足)? /,''),
    source:field.reference.basis,insufficient:field.reference.insufficient}
  const load=fields.find(f=>f.key==='dynamic'&&f.hint.startsWith('≥ '))
  if(load)return {value:'动额定载荷 '+load.hint+' N',source:'工况需求'}
  const demand=fields.find(f=>f.reference?.basis==='工况需求')
  if(demand)return {value:referenceText(demand,true).replace(/^需求 /,''),source:'工况需求'}
  return {value:check.need,source:check.required!=null||check.label==='同步带寿命'?'工况需求':'工况说明'}
}

// 已保存的旧型号只有在用户主动补齐时才合入新样本，保留每个手填值（包括零）。
export function missingPresetValues(p:Product,presets:Product[]) {
  if(p.kind!=='motor'||!p.brand||!p.model||!p.series)return
  const preset=presets.find(v=>v.kind===p.kind&&v.brand===p.brand&&v.series===p.series&&v.model===p.model)
  if(!preset)return
  const keys=(Object.keys(preset.params) as Param[]).filter(key=>p.params[key]==null)
  if(!keys.length)return
  return {preset,keys}
}
