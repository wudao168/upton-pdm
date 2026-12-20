import { maxPumpGroups, newHelium, newPumpGroup, purgeDefaults, type HeliumResult, type PumpGroup } from './helium'

const defaultUnits = {pressureUnit:'Pa',fillUnit:'bar 绝压',leakUnit:'Pa·m³/s'}

export function newPlan(example=false) {
  const plan = newHelium(example)
  if(!example) Object.assign(plan,{length:'',width:'',height:'',occupied:'0',partVolume:'',limit:'',leak:''})
  return {...plan,...defaultUnits,backingName:'',
    holdingName:'',detectorName:'',partName:'',recoverName:'',power:'',cost:'',notes:''}
}
export type Plan = ReturnType<typeof newPlan>
export type Key = Exclude<keyof Plan,'revision'|'pumpGroups'>
export type Snapshot = {study:Plan; result:HeliumResult}
type LegacyPlan = Omit<Plan,'pumpGroups'|'mainConnection'> & PumpGroup & {groups:string}

export function clonePlan(s:Plan):Plan {
  return {...s,pumpGroups:s.pumpGroups.map(group=>({...group}))}
}
export function restorePlan(data:Plan|LegacyPlan):Plan {
  // 早期记录缺少单位时，仍按当时的原始计量单位读取。
  const savedUnits={
    pressureUnit:data.pressureUnit||'mbar',fillUnit:data.fillUnit||'bar 绝压',leakUnit:data.leakUnit||'mbar·L/s',
  }
  // 历史方案没有独立清扫段，工件与箱体共用原复压时长。
  const valves={
    purgeTime:data.purgeTime??'0',purgeFlow:data.purgeFlow??purgeDefaults.purgeFlow,
    partVentTime:data.partVentTime??data.ventTime,
  }
  if ('pumpGroups' in data) {
    if (data.revision!==2 || !Array.isArray(data.pumpGroups)) throw new Error()
    return clonePlan({...data,...savedUnits,...valves})
  }
  const {groups,sv,svName,svSpeed,svUltimate,wau,wauName,wauSpeed,maxDelta,curve,...rest}=data
  const n=Number(groups)
  if (data.revision!==1 || !Number.isInteger(n) || n<1 || n>maxPumpGroups) throw new Error()
  // V1 多泵只给出一条共用主管。迁移时不凭空增加支管容积或阻力。
  const {mainPipe,mainDiameter,mainLength,mainBends,mainExtra}=rest
  const group={...newPumpGroup(),sv,svName:svName??'',svSpeed,svUltimate,wau,wauName:wauName??'',
    wauSpeed,maxDelta,curve:curve??'',mainPipe,mainDiameter,mainLength,mainBends,mainExtra}
  if(n>1) Object.assign(group,{mainLength:'0',mainBends:'0',mainExtra:'0'})
  return {...newPlan(),...rest,...savedUnits,...valves,revision:2,mainConnection:n>1?'共用主抽阀':'分别接箱',
    pumpGroups:Array.from({length:n},()=>({...group}))}
}
export const pressureUnits = ['mbar','Pa','kPa','MPa']
export const leakUnits = ['mbar·L/s','Pa·m³/s','sccm']
export const fillUnits = ['bar 绝压','kPa 绝压','MPa 绝压','kPa 表压','MPa 表压']
export const pressureFactor = (s:Plan) => ({Pa:100,kPa:.1,MPa:.0001}[s.pressureUnit] ?? 1)
export const leakFactor = (s:Plan) => ({'Pa·m³/s':.1,sccm:60000/1013.25}[s.leakUnit] ?? 1)
export const format = (value:number,digits=2) => {
  if (!Number.isFinite(value)) return '—'
  const a = Math.abs(value)
  return a && (a < 0.01 || a >= 1e5) ? value.toExponential(digits) : String(+value.toFixed(digits))
}
export function units(s:Plan,unit:string) {
  let factor=1,offset=0,label=unit
  if(unit==='pressure'){factor=pressureFactor(s);label=s.pressureUnit}
  if(unit==='leak'){factor=leakFactor(s);label=s.leakUnit}
  if(unit==='fill'){
    label=s.fillUnit
    factor=label.startsWith('MPa')?.1:label.startsWith('kPa')?100:1
    if(label.endsWith('表压'))offset=Number(s.startPressure)/1000
  }
  return {factor,offset,label}
}
export function converted(s:Plan,value:string,unit:string,reverse=false){
  const {factor,offset}=units(s,unit)
  if(!value.trim() || !Number.isFinite(+value) || factor===1 && offset===0)return value
  const v=reverse? +value/factor+offset : (+value-offset)*factor
  return Number.isFinite(v)?String(+v.toPrecision(12)):''
}
type DeviceKey='detector'|'backing'|'holding'|'partPump'|'recoverPump'
export function model(s:PumpGroup,k:'sv'|'wau'):string
export function model(s:Plan,k:DeviceKey):string
export function model(s:Plan|PumpGroup,k:DeviceKey|'sv'|'wau'){
  const fields:Record<string,unknown>=s
  const key=k==='partPump'?'part':k==='recoverPump'?'recover':k
  const value=String(fields[k])
  return ['其他','自定义'].includes(value)?String(fields[`${key}Name`]||value):value
}
export const pumpName=(g:PumpGroup)=>[g.wau!=='无'?model(g,'wau'):'',model(g,'sv')].filter(Boolean).join(' + ')
export function pumps(s:Plan) {
  const counts=new Map<string,number>()
  for(const g of s.pumpGroups){
    const name=pumpName(g)
    counts.set(name,(counts.get(name)??0)+1)
  }
  return Array.from(counts,([name,n])=>name+' × '+n).join('、')
}
// RUTA 目录第 21 页，400 V / 50 Hz 成套机组装机功率，非运行耗电量。
export function installedPower(s:Plan) {
  let sum=0
  for(const g of s.pumpGroups){
    if(g.sv!=='SV 300 B'||!['WAU 1001','WAU 2001'].includes(g.wau)) return ''
    sum+=g.wau==='WAU 1001'?9.5:13
  }
  return sum?String(sum):''
}
const lineDescription=(g:Pick<PumpGroup,'mainPipe'|'mainDiameter'|'mainLength'|'mainBends'|'mainExtra'>)=>
  g.mainPipe+' / Ø'+g.mainDiameter+' × '+g.mainLength+' m，'+g.mainBends+' 弯，附加 '+g.mainExtra+' m'
export function overview(snapshot:Snapshot,display=snapshot.study){
  const {study:s,result:r}=snapshot
  const rows=(value:(g:PumpGroup,i:number)=>string)=>s.pumpGroups.map((g,i)=>
    (s.pumpGroups.length>1?'第 '+(i+1)+' 组 · ':'')+value(g,i)).join('\n')
  return [
    ['箱体有效容积',format(r.freeVolume),'L'],['主抽接法',s.mainConnection,''],
    ['主抽泵组',rows(pumpName),''],['主抽支管',rows(lineDescription),''],
    ['公共主管',s.mainConnection==='共用主抽阀'?lineDescription(s):'—',''],
    ['各组终点箱口抽速',rows((_,i)=>format(r.branches[i].speed)),'L/s'],
    ['检漏仪',model(s,'detector')+' · '+s.mode,''],['仪器前级',model(s,'backing'),''],
    ['维持泵',s.holding==='无'?'无':model(s,'holding')+' · '+s.connection,''],
    ...resultEntries(snapshot,display)
  ]
}
export function resultEntries({study:s,result:r}:Snapshot,display=s){
  const valid=(value:number)=>r.compatible?format(value):'—'
  const factor=leakFactor(display)
  return [
    ['箱体抽空',r.reached?format(r.pumpTime):'未达到','s'],['检测窗口',s.measureTime,'s'],
    ['响应 T95',valid(r.t95),'s'],['整机节拍',r.reached&&r.compatible?format(r.cycle):'未完成','s'],
    ['清扫耗氮',format(r.nitrogenLitres),'L/箱'],
    ['回收后工件绝压',r.afterRecovery===null?'—':format(r.afterRecovery*pressureFactor(display)),display.pressureUnit],
    ['目标节拍',s.targetCycle,'s'],['箱口抽速',format(r.effectiveSpeed),'L/s'],['主抽等效流导',format(r.conductance),'L/s'],
    ['主抽管路损失',format(r.lossPercent),'%'],['检漏支路氦抽速',valid(r.heEffective),'L/s'],['仪器分流比',valid(100*r.split),'%'],
    ['分流补偿系数',valid(1/r.split),'×'],['末端净氦信号',valid(r.signal*factor),display.leakUnit],['估算检出下限',valid(r.detectionLimit*factor),display.leakUnit],
    ['分流补偿后净信号',valid(r.signal/r.split*factor),display.leakUnit],['判定上限',converted(display,s.limit,'leak'),display.leakUnit],
    ['单件充氦',valid(r.consumption),'L（同温常压）'],['单件回收',valid(r.recovered),'L（同温常压）'],
    ['单件净耗氦',valid(r.netConsumption),'L（同温常压）'],['主抽参考功率',installedPower(s)||'—','kW'],['总装机功率',s.power||'—','kW'],['设备成本',s.cost||'—','元'],['分析结论',r.verdict,''],
  ]
}
