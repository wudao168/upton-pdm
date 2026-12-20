import { createClientUuid } from '../clientId'

export const heliumApi = '/api/design-tools/helium'
// 50 Hz 抽速（m³/h）和关闭气镇时的极限总压（mbar）。
// TRIVAC C 说明书 GA01800 及 TRIVAC L 说明书 300956027 表 1，取抽速而非名义抽速。
type RotaryTable = Record<string, readonly [speed:number, ultimate:number]>
const twoStage = {
  D8C:[8.11,0.003],D16C:[17.01,0.003],D30C:[32.24,0.003],D40L:[42,0.003],D63L:[60,0.003],
} as const satisfies RotaryTable
// SOGEVAC B/D 技术表。
const singleStage = {
  'SV 40 B':[38.5,0.5],'SV 65 B':[54,0.5],'SV 100 B':[87.5,0.5],'SV 120 B':[110,0.5],
  'SV 220 B':[180,0.08],'SV 300 B':[240,0.08],'SV 320 B':[284,0.08],'SV 630 BF':[640,0.08],
} as const satisfies RotaryTable
const rotary:RotaryTable={...twoStage,...singleStage}
export const isTwoStagePump=(name:string)=>Object.hasOwn(twoStage,name)
export const svModels = [...Object.keys(rotary),'自定义']
export const wauModels = ['无','WAU 251','WAU 501','WAU 1001','WAU 2001','自定义']
export const backingModels = [...Object.keys(twoStage),'自定义']
export const holdingModels = ['无', ...backingModels]
export const detectorModels = ['INFICON LDS3000','普发 ASI 35','其他']
export const pipeSizes = ['KF16','KF25','KF40','KF50','ISO63','ISO80','ISO100','ISO160','ISO200','ISO250','ISO320','自定义']
export const shapes = ['矩形','圆柱','直接输入']
export const partModels = ['手动时长', ...svModels]
export const recoverModels = ['手动时长','自定义']
export const connectionOptions = ['箱侧并抽','前级保压']
export const mainConnections = ['分别接箱','共用主抽阀']
export const maxPumpGroups = 100
const defaultLine = () => ({mainPipe:'ISO63',mainDiameter:'63',mainLength:'1',mainBends:'2',mainExtra:'0'})
// 每组为 1 台旋片泵串联 0 或 1 台罗茨泵。曲线为单组的“压力,抽速”，不含外部管路。
export function newPumpGroup() {
  return {
    sv:'SV 220 B',svName:'',svSpeed:String(singleStage['SV 220 B'][0]),svUltimate:String(singleStage['SV 220 B'][1]),
    wau:'WAU 501',wauName:'',wauSpeed:'505',maxDelta:'80',curve:'',...defaultLine(),
  }
}
export type PumpGroup = ReturnType<typeof newPumpGroup>
export type PumpBranch = {speed:number,pumpSpeed:number,bypass:boolean}
export const purgeDefaults={purgeTime:'2',purgeFlow:'10',partVentTime:'2'}
const defaultPartPump='SV 40 B'
const defaultBox={length:'600',width:'500',height:'300'}
const rectangularLitres=(length:number,width:number,height:number)=>length*width*height/1e6
// 压力 mbar 绝压，时间 s，容积 L，漏率 mbar·L/s。泵额定抽速 m³/h，仪器及有效抽速 L/s。
export function newHelium(example = false) {
  const today = new Date()
  return {
    id:createClientUuid(), revision:2, date:new Date(+today - today.getTimezoneOffset()*60000).toISOString().slice(0,10),
    projectId:'',project:'',projectName:'',customer:'',product:'',company:'',tester:'',item:example?'示例 · 单箱氦检':'方案1',
    // 真空箱内尺寸 mm，工装和工件占位容积 L，工件内容积 L，设计节拍 s
    shape:'矩形',...defaultBox,diameter:'500',occupied:'10',quantity:'1',partVolume:'5',targetCycle:'60',
    chamberVolume:String(rectangularLitres(+defaultBox.length,+defaultBox.width,+defaultBox.height)),
    startPressure:'1013.25',targetPressure:'0.1',gasLoad:'0.01',timeout:'120',
    mainConnection:mainConnections[0],pumpGroups:[newPumpGroup()],
    detector:'INFICON LDS3000',mode:'ULTRA 1000 Hz',heSpeed:'5',maxInlet:'0.2',minLeak:'5e-12',maxFore:'18',response:'0.3',
    backing:'D16C',backingSpeed:String(twoStage.D16C[0]),backingUltimate:String(twoStage.D16C[1]),
    holding:'无',holdingSpeed:'0',holdingUltimate:'0',connection:'箱侧并抽',
    // 主管、检测支管、仪器前级、维持泵管路。内径 mm，长度 m，90°弯头数
    ...defaultLine(),
    testPipe:'KF16',testDiameter:'16',testLength:'0.5',testBends:'1',testExtra:'0',
    forePipe:'KF16',foreDiameter:'16',foreLength:'1',foreBends:'1',foreExtra:'0',
    holdPipe:'KF25',holdDiameter:'25',holdLength:'1',holdBends:'1',holdExtra:'0',
    // 工件预抽终压 mbar，充气绝压 bar，氦体积分数、回收率 %，漏率按纯氦等效
    partTarget:'10',fillPressure:'3',concentration:'100',recovery:'80',leak:'1e-6',limit:'5e-6',background:'1e-9',noise:'1e-10',
    partPump:defaultPartPump,partSpeed:String(rotary[defaultPartPump][0]),recoverPump:'手动时长',recoverSpeed:'12',
    // 各工序设定时间 s。箱抽空按模拟计算
    sequence:'并行预抽',loadTime:'3',partTime:'3',stabilizeTime:'3',fillTime:'2',measureTime:'10',recoverTime:'5',ventTime:'2',unloadTime:'3',
    ...purgeDefaults,
  }
}
export type HeliumStudy = ReturnType<typeof newHelium>
export type HeliumStage = {name:string,start:number,end:number,duration:number}
export type HeliumSample = {
  branches:PumpBranch[],
  time:number, stage:number, pressure:number, partPressure:number, inletPressure:number, forePressure:number,
  speed:number, pumpSpeed:number, heliumPercent:number, signal:number, thresholdSignal:number, background:number, bypass:boolean, main:boolean, detector:boolean,
  holding:boolean, charging:boolean, recovering:boolean, purging:boolean, venting:boolean, partVenting:boolean, partVacuum:boolean, roots:boolean
}
export type HeliumResult = {
  branches:PumpBranch[],
  samples:HeliumSample[], stages:HeliumStage[], warnings:string[], sources:string[],
  volume:number, freeVolume:number, pumpTime:number, cycle:number, t95:number,
  effectiveSpeed:number, conductance:number, lossPercent:number, heEffective:number, split:number, finalPressure:number, forePressure:number,
  consumption:number, recovered:number, netConsumption:number, signal:number, detectionLimit:number,
  nitrogenLitres:number, afterRecovery:number|null,
  reached:boolean, detectable:boolean, compatible:boolean, withinCycle:boolean, verdict:string
}
// RUVAC WAU（名义抽速、最大连续压差），适用于 3000 rpm、前级与罗茨名义抽速比不小于 1:10。
const roots:Record<string,[number,number]> = {
  'WAU 251':[253,80],'WAU 501':[505,80],'WAU 1001':[1000,80],'WAU 2001':[2050,50],
}
// [氦抽速，入口连续压强上限，仪器最小可检漏率，前级压力校核值]。
// LDS3000 操作说明 jinc54en1-15 §5.3。前级校核值取对应转速 GROSS 接口上限。
// ASI 35 样本 PL0009PEN 与说明 127801OEN。粗检口抽速依赖前级和管路。
type ModeTable = Record<string,[number,number,number,number]>
const detectorData:Record<string, ModeTable> = {
  'INFICON LDS3000':{
    'ULTRA 1000 Hz':[5,0.2,5e-12,18], 'FINE 1000 Hz':[1.8,0.9,1e-11,18], 'GROSS 1000 Hz':[0,18,1e-9,18],
    'ULTRA 1500 Hz':[6,0.2,1e-11,15], 'FINE 1500 Hz':[2.5,0.4,5e-11,15], 'GROSS 1500 Hz':[0,15,2e-8,15],
  },
  '普发 ASI 35':{'高灵敏度':[6,0.2,5e-12,18],'标准':[1.8,1,1e-10,18],'粗检':[0,18,3.5e-8,18]},
}
export function detectorModes(s:HeliumStudy) {
  return Object.hasOwn(detectorData,s.detector) ? Object.keys(detectorData[s.detector]) : ['自定义']
}
export const grossMode = (s:HeliumStudy) => s.mode.startsWith('GROSS') || s.mode==='粗检'
type PipeId = 'main'|'test'|'fore'|'hold'
type Preset = 'detector'|'mode'|'backing'|'holding'|'partPump'|'recoverPump'|`${PipeId}Pipe`
function pipeDiameter(name:string,current:string) {
  return /^(KF|ISO)\d+$/.test(name) ? name.replace(/^\D+/,'') : current
}
export function applyPumpPreset(g:PumpGroup,field:'sv'|'wau'|'mainPipe') {
  if(field==='mainPipe') g.mainDiameter=pipeDiameter(g.mainPipe,g.mainDiameter)
  if(field==='sv' && Object.hasOwn(rotary,g.sv)){
    g.svSpeed=String(rotary[g.sv][0])
    g.svUltimate=String(rotary[g.sv][1])
  }
  if(field==='wau' && (g.wau==='无' || Object.hasOwn(roots,g.wau))){
    g.wauSpeed=String(roots[g.wau]?.[0]??0)
    g.maxDelta=String(roots[g.wau]?.[1]??0)
  }
}
export function applyHeliumPreset(s:HeliumStudy, field:Preset) {
  const name=s[field]
  switch(field){
    case 'backing':
    case 'holding': {
      const data=Object.hasOwn(rotary,name)?rotary[name]:undefined
      if (data || name==='无') {
        s[`${field}Speed`]=String(data?.[0]??0)
        s[`${field}Ultimate`]=String(data?.[1]??0)
      }
      break
    }
    case 'partPump':
      if (Object.hasOwn(rotary,name)) s.partSpeed=String(rotary[name][0])
      break
    case 'recoverPump': break
    case 'detector':
    case 'mode': {
      if(field==='detector') s.mode=detectorModes(s)[0]
      if(!detectorModes(s).includes(s.mode) || !Object.hasOwn(detectorData,s.detector)) return
      const [speed,inlet,minimum,fore]=detectorData[s.detector][s.mode]
      s.heSpeed=String(speed)
      s.maxInlet=String(inlet)
      s.minLeak=String(minimum)
      s.maxFore=String(fore)
      break
    }
    default: {
      const key=`${field.slice(0,-4) as PipeId}Diameter` as const
      s[key]=pipeDiameter(name,s[key])
    }
  }
}
function number(text:string, label:string, min=0,max=1e9,integer=false) {
  const value=+text
  if (!/^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?$/i.test(text.trim()) ||
      !(value>=min && value<=max) || (integer && !Number.isInteger(value))) {
    throw new Error(`请填写有效的${label}（${min}～${max}${integer?'，整数':''}）。`)
  }
  return value
}
const fraction=(x:number)=>Math.min(1,Math.max(0,x))
const lerp=(a:number,b:number,t:number)=>a+(b-a)*t
const series=(a:number,b:number)=>a*b/(a+b)
const perSecond=(m3h:number)=>m3h/3.6
function readCurve(text:string) {
  const rows=text.trim().split(/\r?\n|[;；]/).filter(r=>r.trim())
  if (!rows.length) return
  if (rows.length<2 || rows.length>300) throw new Error('抽速曲线请填写 2～300 行，每行一组绝压和抽速。')
  const points=rows.map((row,i)=>{
    const cols=row.trim().split(/\s*[,，]\s*|\s+/)
    if(cols.length!==2) throw new Error(`抽速曲线第 ${i+1} 行请按“绝压,抽速”填写。`)
    return {p:number(cols[0],`第 ${i+1} 行压力`,1e-10,1e5),v:perSecond(number(cols[1],`第 ${i+1} 行抽速`,0,1e6))}
  }).sort((a,b)=>a.p-b.p)
  if(points.some((point,i)=>i && point.p===points[i-1].p)) throw new Error('抽速曲线的压力点不能重复。')
  const speed=(p:number)=>{
    if(p<points[0].p) return 0
    if(p>=points[points.length-1].p) return points[points.length-1].v
    let lo=0,hi=points.length-1
    while(hi-lo>1){
      const mid=(lo+hi)>>1
      if(p>=points[mid].p)lo=mid
      else hi=mid
    }
    const a=points[lo],b=points[hi]
    return lerp(a.v,b.v,Math.log(p/a.p)/Math.log(b.p/a.p))
  }
  return {speed,points}
}
type Pipe = { volume:number, length:number, conductance:(pressure:number,helium?:boolean)=>number }
type PipeFields<T extends PipeId> = Record<`${T}${'Diameter'|'Length'|'Extra'|'Bends'}`,string>
function pipe<T extends PipeId>(s:PipeFields<T>,id:T,warnings:string[],omitEmpty=false):Pipe {
  const label={main:'sv' in s?'主抽支管':'公共主管',test:'检测管',fore:'前级管',hold:'维持泵管'}[id]
  const d=number(s[`${id}Diameter`],label+'内径',0.1,5000)/10
  const l=number(s[`${id}Length`],label+'长度',0,1000)*100
  const added=number(s[`${id}Extra`],label+'附加长度',0,1000)*100
  const bends=number(s[`${id}Bends`],label+'弯头数',0,100,true)
  // 圆管内径和长度均按 cm。每个 90° 弯头以 1.33D 近似折算，附加长度不参与容积。
  const length=l+added+1.33*d*bends
  const area=Math.PI*d*d/4
  if(length<10*d && (length>0 || !omitEmpty)) warnings.push(label+'较短，管道流导按短管近似估算。')
  const molecularScale=12.1*d**3,viscousScale=135*d**4
  function conductance(p:number,helium=false){
    // Leybold Fundamentals of Vacuum Technology (1.26)，20℃ 空气。
    // 过渡区按平均压力插值，氦按黏度比、分子量比修正。附加孔口端部阻力，粗抽区限流。
    const dp=d*p
    const molecular=molecularScale*(1+192*dp)/(1+237*dp)*(helium?2.69:1)
    const viscous=viscousScale*p*(helium?0.92:1)
    const aperture=area*(helium?2.69:1)*(11.6+8.4*dp/(dp+0.6))
    return 1/(length/(viscous+molecular)+1/aperture)
  }
  return {volume:area*l/1000,length,conductance}
}

function singlePump(s:PumpGroup,study:HeliumStudy,warnings:string[],sources:string[],curves:Map<string,ReturnType<typeof readCurve>>) {
  if(!s.sv.trim() || !s.wau.trim()) throw new Error('请指定旋片泵和罗茨泵，不安装罗茨泵请选择“无”。')
  const sv=perSecond(number(s.svSpeed,'旋片泵抽速',1e-4,1e6))
  const ultimate=number(s.svUltimate,'旋片泵极限总压',0,1e3)
  const boost=s.wau!=='无'
  const wau=boost ? perSecond(number(s.wauSpeed,'罗茨泵名义抽速',1e-4,1e6)):0
  const dp=boost ? number(s.maxDelta,'罗茨允许压差',1e-4,1e3):0
  if(!curves.has(s.curve)) curves.set(s.curve,readCurve(s.curve))
  const curve=curves.get(s.curve)
  const ratio=wau/sv
  const supported=!boost || (ratio<=10 && ratio>1)
  if(boost && s.sv==='SV 300 B' && ((s.wau==='WAU 2001'&&+s.mainDiameter<160)||(s.wau==='WAU 1001'&&+s.mainDiameter<100)))
    warnings.push('主抽支管内径小于 RUTA 样本进气口公称尺寸，请核对变径段流导及接口。')
  if(!supported) warnings.push('罗茨与前级泵的抽速比超出本模型适用范围（大于 1 且不超过 10），请复核泵组曲线和允许压差。')
  // 抽速锚点仅用于近似相应的 RUTA 机组，不能替代不同工况下的完整曲线。
  const ruta=!curve && s.sv==='SV 300 B' && +s.svSpeed===240 && ultimate===0.08 &&
    ((s.wau==='WAU 1001' && +s.wauSpeed===1000) || (s.wau==='WAU 2001' && +s.wauSpeed===2050))
  const floor=boost ? ultimate/2:ultimate
  const anchor=ruta ? perSecond(s.wau==='WAU 1001'?730:1445) : wau*0.8
  if(curve){
    const {points}=curve
    if(+study.startPressure>points[points.length-1].p) warnings.push('高压段超出输入曲线，以最高压力点的抽速估算。')
    if(+study.targetPressure<=points[0].p) warnings.push('曲线最低压力点未低于箱体目标压力，低压段不作外推。')
    sources.push('主抽采用用户输入的单组抽速曲线，按压力对数插值。旁通仅按输入的泵参数示意。')
  } else {
    sources.push(ruta?'莱宝 RUTA WAU + SV 300 B 50 Hz 目录，0.1 mbar 抽速锚点与压差包络估算。':
      '主抽按额定抽速及极限总压估算，未使用完整泵组实测曲线。')
    if(boost) sources.push('罗茨旁通按压差限流估算，组合极限总压按旋片泵的 1/2 试算，请以实际泵组校准。')
  }
  let bypass=false
  function speedAt(p:number){
    const base=sv*Math.max(0,1-ultimate/p)
    // 以入口流量守恒求前级压力，达到压差上限时由旁通限制增压能力。
    const boosted=ruta ? anchor*Math.min(1.1,Math.max(0,(1-floor/p)/(1-floor/0.1))) : anchor*Math.max(0,1-floor/p)
    const cap=sv*Math.max(0,1+(dp-ultimate)/p)
    bypass=boost && boosted>cap
    return curve ? curve.speed(p) : boost ? Math.max(base,Math.min(boosted,cap)) : base
  }
  return {supported,boost,speedAt,lower:curve?.points[0].p??0,get bypass(){return bypass}}
}

// 支管和公共段均以入口压力为自变量，求下游压力比 r。
// C((1+r)p/2)·(1-r) = r·S(rp)。Illinois 割线法求压力平衡，平滑段无需固定次数二分。
function pumpedLine(line:Pipe,downstream:(p:number)=>number,lower=0) {
  let conductance=0, downstreamSpeed=0,ratio=1,slope=0
  function speedAt(p:number) {
    let lo=lower/p,hi=1
    // 相邻的等比压力步通常有近似的分压比。先复用上一解和局部斜率；
    // 收敛仍以本步的流量平衡为准，跨旁通拐点或曲线边界时回退到有界求根。
    if(slope>0 && ratio>lo && ratio<1){
      let previousRatio=0,previousResidual=0
      for(let i=0;i<4;i++){
        conductance=line.conductance((1+ratio)*p/2)
        downstreamSpeed=downstream(p*ratio)
        const flow=ratio*downstreamSpeed
        const drop=(1-ratio)*conductance
        const residual=flow-drop
        if(Math.abs(residual)<1e-8*Math.max(flow,drop,1e-8)) return Math.min(flow,drop)
        if(i>0) slope=(residual-previousResidual)/(ratio-previousRatio)
        if(!(slope>0)) break
        const next=ratio-residual/slope
        if(!(next>lo && next<1) || next===ratio) break
        previousResidual=residual
        previousRatio=ratio
        ratio=next
      }
    }
    ratio=1
    conductance=line.conductance(p)
    downstreamSpeed=downstream(p)
    if(!downstreamSpeed || lo>=1) return 0
    let yHi=downstreamSpeed
    let yLo=-(1-lo)*line.conductance((1+lo)*p/2)
    if(lower>0) {
      const atFloor=downstream(lower)
      yLo+=lo*atFloor
      if(yLo>=0){
        ratio=lo
        conductance=line.conductance((p+lower)/2)
        downstreamSpeed=atFloor
        return conductance*(1-lo)
      }
    }
    let previous=0
    for(let i=0;i<30;i++){
      ratio=lo-(hi-lo)*yLo/(yHi-yLo)
      conductance=line.conductance((1+ratio)*p/2)
      downstreamSpeed=downstream(Math.max(lower,p*ratio))
      const flow=ratio*downstreamSpeed
      const drop=(1-ratio)*conductance
      const y=flow-drop
      if(Math.abs(y)<1e-8*Math.max(flow,drop,1e-8) || hi-lo<1e-12) {
        slope=(yHi-yLo)/(hi-lo)
        break
      }
      if(y>0){
        hi=ratio
        yHi=y
        if(previous===1)yLo*=0.5
        previous=1
      } else {
        lo=ratio
        yLo=y
        if(previous===-1)yHi*=0.5
        previous=-1
      }
    }
    return Math.min(downstreamSpeed*ratio,(1-ratio)*conductance)
  }
  return {speedAt,get conductance(){return conductance},get downstreamSpeed(){return downstreamSpeed}}
}

function pumpPath(group:PumpGroup,study:HeliumStudy,warnings:string[],sources:string[],curves:Map<string,ReturnType<typeof readCurve>>) {
  const pump=singlePump(group,study,warnings,sources,curves)
  const shared=study.mainConnection==='共用主抽阀'
  const branch=pipe(group,'main',warnings,shared)
  // 共用阀且无支管时，直接接在汇流点，尤其避免旧版多组方案重复扣除主管流导。
  const line=shared && !branch.length ? undefined : pumpedLine(branch,pump.speedAt,pump.lower)
  let speed=0
  return {
    pump,branch,line,count:0,
    at(p:number){
      speed=line?line.speedAt(p):pump.speedAt(p)
      return speed
    },
    sample(scale:number):PumpBranch {
      return {speed:speed*scale,pumpSpeed:line?.downstreamSpeed??speed,bypass:pump.bypass}
    },
  }
}

function pumpingTrain(s:HeliumStudy,warnings:string[],sources:string[]) {
  if(!Array.isArray(s.pumpGroups) || !s.pumpGroups.length || s.pumpGroups.length>maxPumpGroups)
    throw new Error(`主抽泵组应为 1～${maxPumpGroups} 组。`)
  if(!mainConnections.includes(s.mainConnection)) throw new Error('请选择主抽泵组接法。')
  const common=s.mainConnection==='共用主抽阀' ? pipe(s,'main',warnings) : undefined
  const curves=new Map<string,ReturnType<typeof readCurve>>()
  const unique=new Map<string,ReturnType<typeof pumpPath>>()
  // 只在本次计算合并同参数组，保留界面原顺序和物理支管数量。
  const ordered=s.pumpGroups.map((group,i)=>{
    const key=JSON.stringify([group.sv,group.svSpeed,group.svUltimate,group.wau,group.wauSpeed,group.maxDelta,
      group.curve,group.mainDiameter,group.mainLength,group.mainBends,group.mainExtra])
    let path=unique.get(key)
    if(!path){
      const notes:string[]=[]
      try {
        path=pumpPath(group,s,notes,sources,curves)
      } catch(e) {
        const message=e instanceof Error && /[\u4e00-\u9fff]/.test(e.message) ? e.message:'请补全泵组参数。'
        throw new Error(`第 ${i+1} 组，${message}`)
      }
      for(const msg of notes) warnings.push(`第 ${i+1} 组，${msg}`)
      unique.set(key,path)
    }
    path.count++
    return path
  })
  const paths=[...unique.values()]
  const supported=paths.every(path=>path.pump.supported)
  const boost=paths.some(path=>path.pump.boost)
  const volume=ordered.reduce((sum,path)=>sum+path.branch.volume,common?.volume??0)
  const bank=(p:number)=>{
    let speed=0
    for(const path of paths) speed+=path.at(p)*path.count
    return speed
  }
  const trunk=common ? pumpedLine(common,bank) : undefined
  return {supported,boost,volume,atPressure(p:number) {
    const speed=trunk?trunk.speedAt(p):bank(p)
    const scale=trunk ? (trunk.downstreamSpeed?speed/trunk.downstreamSpeed:0) : 1
    let total=0
    for(const path of paths) total+=path.line ? path.line.conductance*path.count : Infinity
    const conductance=trunk ? 1/(1/trunk.conductance+1/total):total
    const branches=ordered.map(path=>path.sample(scale))
    let pumpSpeed=0,bypass=false
    for(const branch of branches){
      pumpSpeed+=branch.pumpSpeed
      bypass ||= branch.bypass
    }
    return {speed,pumpSpeed,bypass,branches,conductance}
  }}
}

type Point = {time:number,pressure:number,branches:PumpBranch[],speed:number,pumpSpeed:number,bypass:boolean}
function pumpDown(train:ReturnType<typeof pumpingTrain>,volume:number,start:number,target:number,gas:number,timeout:number) {
  let time=0,p=start,cutover=0
  let state=train.atPressure(start)
  const points:Point[]=[]
  // 等比目标压力步长。气载接近平衡时缩小步长，避免跨过不能达到的平衡压力。
  for(let i=0;i<1600;i++){
    points.push({time,pressure:p,...state})
    if(p<=target || time>=timeout) break
    const net=state.speed*p-gas
    if(net<=0) break
    let next=Math.max(target,p*0.975)
    let nextState=train.atPressure(next)
    let out=nextState.speed*next-gas
    for(let j=0;j<25 && out<0.8*net;j++){
      next=(p+next)/2
      nextState=train.atPressure(next)
      out=nextState.speed*next-gas
    }
    if(out<=0 || next===p) break
    const seconds=volume*(p-next)*0.5*(1/net+1/out)
    const dt=Math.min(timeout-time,seconds)
    if(state.bypass) cutover=time+dt
    p=dt<seconds ? lerp(p,next,dt/seconds) : next
    state=dt<seconds ? train.atPressure(p) : nextState
    time+=dt
  }
  const reached=p<=target
  if(!reached) time=timeout
  const end=state
  if(points[points.length-1].time!==time) points.push({time,pressure:p,...end})
  if(!reached && end.bypass) cutover=time
  return {points,reached,time,p,cutover,end}
}

function speedAtLine(speed:number,line:Pipe,p:number,he=false) {
  return series(speed,line.conductance(p,he))
}
// 容积置换与仪器滤波串联，两级一阶环节单位阶跃响应。
function responseModel(tau:number,delay:number,fill:number) {
  const equal=Math.abs(tau-delay)<1e-5*Math.max(tau,delay)
  const step=(t:number)=>{
    if(t<=0) return 0
    if(delay===0) return -Math.expm1(-t/tau)
    if(equal) return 1-(1+t/tau)*Math.exp(-t/tau)
    return 1-(tau*Math.exp(-t/tau)-delay*Math.exp(-t/delay))/(tau-delay)
  }
  let a=0,b=8*(tau+delay)
  for(let i=0;i<35;i++){
    const t=(a+b)/2
    if(step(t)>0.95) b=t
    else a=t
  }
  // 充氦期间漏率随充气压差线性增加，以 16 点中点求积获得斜坡响应。
  function ramp(t:number) {
    if(t<=0) return 0
    if(!fill) return step(t)
    const span=Math.min(t,fill)
    let sum=0
    for(let i=0;i<16;i++) sum+=step(t-span*(i+0.5)/16)
    return sum/16*(span/fill)
  }
  return {t95:b,ramp}
}

function geometry(s:HeliumStudy) {
  const mm=(txt:string,label:string)=>number(txt,label,1,1e5)
  const height=()=>mm(s.height,'箱内高度')
  if (s.shape==='矩形') return rectangularLitres(mm(s.length,'箱内长度'),mm(s.width,'箱内宽度'),height())
  if (s.shape==='圆柱') return Math.PI/4*mm(s.diameter,'箱内径')**2*height()/1e6
  if (s.shape==='直接输入') return number(s.chamberVolume,'箱体容积',0.001,1e9)
  throw new Error('请选择真空箱形状。')
}
function instrument(s:HeliumStudy,p:number,warnings:string[],sources:string[]) {
  if(!s.detector.trim() || !s.mode.trim()) throw new Error('请填写检漏仪和检测模式。')
  if(Object.hasOwn(detectorData,s.detector) && !detectorModes(s).includes(s.mode)) throw new Error('请重新选择检漏仪检测模式。')
  if(!connectionOptions.includes(s.connection)) throw new Error('请选择维持泵接法。')
  const test=pipe(s,'test',warnings),fore=pipe(s,'fore',warnings)
  const hold=s.holding==='无'?undefined:pipe(s,'hold',warnings)
  const parallel=!!hold && s.connection==='箱侧并抽'
  const backing=perSecond(number(s.backingSpeed,'仪器前级泵抽速',1e-4,1e6))
  const base=number(s.backingUltimate,'前级泵极限总压',0,1000)
  const support=hold ? perSecond(number(s.holdingSpeed,'维持泵抽速',1e-4,1e6)):0
  const holdBase=hold ? number(s.holdingUltimate,'维持泵极限总压',0,1000):0
  const gross=grossMode(s)
  const speed=gross?0:number(s.heSpeed,'仪器氦抽速',1e-6,1e5)
  const maxInlet=number(s.maxInlet,'仪器入口压力上限',1e-9,1e4)
  const maxFore=number(s.maxFore,'仪器前级压力上限',1e-9,1e4)
  const back=(pressure:number,he=false)=>speedAtLine(backing,fore,pressure,he)
  const extra=(pressure:number,he=false)=>hold?speedAtLine(support,hold,pressure,he):0
  const grossSpeed=(pressure:number,he=false)=>back(pressure,he)+(parallel?0:extra(pressure,he))
  const heEffective=speedAtLine(gross?grossSpeed(p,true):speed,test,p,true)
  const held=parallel ? extra(p,true)*Math.max(0,1-holdBase/p) : 0
  const split=heEffective/(held+heEffective)
  const air=speedAtLine(gross?grossSpeed(p):speed,test,p)
  const chamberSupport=parallel?extra(p):0
  if(s.detector===detectorModels[1] && (+s.foreLength>2 || s.forePipe!=='KF16'))
    warnings.push('ASI 35 前级接口为 DN16 ISO-KF，建议核对转接件及前级管长（不超过 2 m）。')
  const foreBase=hold && !parallel ? Math.min(base,holdBase) : base
  function forePressure(q:number){
    if(!q) return foreBase
    let lo=foreBase,hi=base+q/back(base)
    for(let i=0;i<32;i++) {
      const mid=(lo+hi)/2
      const out=back(mid)*Math.max(0,mid-base)+(parallel?0:extra(mid)*Math.max(0,mid-holdBase))
      if(out>q) hi=mid
      else lo=mid
    }
    return hi
  }
  const carry=gross?foreBase:0
  const pressureAt=(pressure:number)=>forePressure(air*Math.max(0,pressure-carry))
  const atPort=(pressure:number)=>Math.max(0,pressure-air*Math.max(0,pressure-carry)/test.conductance(p))
  sources.push('检测段按切换压力估算流导，空气抽速以仪器氦抽速近似，前级压力按气载平衡估算。')
  if(gross) sources.push('粗检模式按前级泵及前级管路折算抽速。')
  if(s.detector===detectorModels[0]) sources.push('LDS3000 操作说明 §5.3，前级校核值参考同转速 GROSS 口上限。')
  if(s.detector===detectorModels[1]) sources.push('普发 ASI 35 样本 PL0009PEN，使用前请核对仪器版本、接口与前级要求。')
  if(parallel && holdBase>=p) warnings.push('维持泵极限总压不低于接入压力，箱侧并抽按无贡献估算。')
  return {test,parallel,split,heEffective,held,maxInlet,maxFore,foreBase,air,carry,
    chamberSupport,holdBase,pressureAt,atPort,holdVolume:parallel?hold!.volume:0}
}

// 清扫时检漏支路隔离，氮气进箱、主泵排气。按 V·dp/dt = Q - S(p)·p 分步估算。
function sweepChamber(train:ReturnType<typeof pumpingTrain>,volume:number,initial:number,ambient:number,load:number,duration:number) {
  let p=initial, state=train.atPressure(p)
  const points:Point[]=[{time:0,pressure:p,...state}]
  // 起始段取密集时间点。每步按本步抽速的解析解推进，跨过平衡点时用流量平衡限幅。
  const count=40
  for(let i=1;i<=count;i++){
    const time=duration*(i/count)**2
    const dt=time-points[i-1].time
    const net=load-p*state.speed
    if(Math.abs(net)>1e-8*load){
      const elapsed=state.speed ? -Math.expm1(-state.speed*dt/volume)/state.speed : dt/volume
      let next=Math.min(ambient,p+net*elapsed)
      let nextState=train.atPressure(next)
      if((load-next*nextState.speed)*net<0){
        let a=p,b=next
        for(let k=0;k<32;k++){
          next=(a+b)/2
          nextState=train.atPressure(next)
          const residual=load-next*nextState.speed
          if(Math.abs(residual)<=1e-8*load) break
          if(residual*net>0) a=next
          else b=next
        }
      }
      if(next>=ambient) throw new Error('氮气清扫时箱压达到初始绝压，请调低流量、缩短清扫时间或核对主抽能力。')
      p=next
      state=nextState
    }
    points.push({time,pressure:p,...state})
  }
  return points
}

const stageNames=['装夹关箱','工件预抽','箱体粗抽','罗茨增压','大漏检查与本底稳定','工件充氦','检漏判定','氦气回收','氮气清扫','箱体复压','工件复压','开箱下料']
function calculate(s:HeliumStudy):HeliumResult {
  const warnings:string[]=[],sources:string[]=[]
  const volume=geometry(s)
  const occupied=number(s.occupied,'工件和工装总占位容积')
  if(volume-occupied<0.001) throw new Error('占位容积必须小于箱体容积，剩余空间至少为 0.001 L。')
  const qty=number(s.quantity,'同测件数',1,10000,true)
  const onePart=number(s.partVolume,'单件内容积',0.001,1e7)
  const start=number(s.startPressure,'初始绝压',0.001,2000)
  const target=number(s.targetPressure,'目标绝压',1e-9,2000)
  const gas=number(s.gasLoad,'箱体总气载',0,1e6)
  const timeout=number(s.timeout,'抽空超时时间',0.001,86400)
  if(target>=start) throw new Error('箱体目标绝压必须小于初始绝压。')
  const partTarget=number(s.partTarget,'工件预抽终压',1e-9,2000)
  const fill=number(s.fillPressure,'工件充气绝压',0.001,1000)*1000
  if(partTarget>=start || partTarget>=fill) throw new Error('工件预抽终压必须小于初始绝压和充气绝压。')
  const concentration=number(s.concentration,'充入气体氦浓度',0.001,100)/100
  const recovery=number(s.recovery,'回收率',0,100)/100
  const leak=number(s.leak,'整箱模拟漏率',0,1e5)
  const limit=number(s.limit,'整箱允许漏率',1e-20,1e5)
  const minLeak=number(s.minLeak,'仪器最小可检漏率',1e-20,1e5)
  const background=number(s.background,'仪器本底',0,1e5)
  const noise=number(s.noise,'本底噪声',0,1e5)
  const delay=number(s.response,'仪器等效时间常数',0,3600)
  const targetCycle=number(s.targetCycle,'设计节拍',0.001,1e6)
  const duration=(txt:string,name:string,min=0)=>number(txt,name,min,86400)
  const stable=duration(s.stabilizeTime,'稳定时间')
  const load=duration(s.loadTime,'装夹时间'),unload=duration(s.unloadTime,'下料时间')
  const charging=duration(s.fillTime,'充氦时间')
  const measure=duration(s.measureTime,'检测时间',0.001)
  const vent=duration(s.ventTime,'箱体复压时间')
  const purge=duration(s.purgeTime,'氮气清扫时间')
  const purgeFlow=purge?number(s.purgeFlow,'氮气流量',1e-6,1e6):0
  const afterRecovery=fill-recovery*(fill-partTarget)
  const partVent=afterRecovery<start?duration(s.partVentTime,'工件复压时间'):0
  const partFloor=Object.hasOwn(rotary,s.partPump)?rotary[s.partPump][1]:0
  if(s.partPump!=='手动时长' && partTarget<=partFloor) throw new Error('预抽泵的参考极限总压不满足工件预抽终压。')
  const pre=s.partPump==='手动时长'?duration(s.partTime,'工件预抽时间'):
    onePart*qty*Math.log((start-partFloor)/(partTarget-partFloor))/perSecond(number(s.partSpeed,'工件预抽泵抽速',1e-4,1e6))
  // 等温理想气体，进气量折算为同温、1013.25 mbar 等效升。残余空气稀释工件氦浓度。
  const mixture=onePart*(fill-partTarget)/1013.25
  const actual=concentration*(fill-partTarget)/fill
  const recover=s.recoverPump==='手动时长'?duration(s.recoverTime,'回收时间'):
    qty*mixture*recovery/perSecond(number(s.recoverSpeed,'回收机参考流量',1e-4,1e6))
  if(!Number.isFinite(pre) || pre>86400 || recover>86400) throw new Error('预抽或回收超过一天，请核对容积、压力与泵流量。')
  const train=pumpingTrain(s,warnings,sources)
  const freeVolume=volume-occupied+train.volume
  const down=pumpDown(train,freeVolume,start,target,gas,timeout)
  const pumpTime=down.time,reached=down.reached
  const effectiveSpeed=down.end.speed,conductance=down.end.conductance
  const lossPercent=down.end.pumpSpeed>0 ? 100*fraction(1-effectiveSpeed/down.end.pumpSpeed) : 0
  if(reached && down.end.branches.some(b=>!b.speed))
    warnings.push('部分泵组在切换点无有效抽速，按止回隔离估算，请复核极限压力、曲线范围和防返流措施。')
  if(!reached) warnings.push('抽空超时或到达平衡压力，未达到接入条件，后续检漏工序未执行。')
  if(lossPercent>30) warnings.push('切换点主抽管路抽速损失超过 30%，可对比扩径或缩短管路的效果。')
  const inst=instrument(s,down.p,warnings,sources)
  const {heEffective,split}=inst
  const testVolume=volume-occupied+inst.test.volume+inst.holdVolume
  const {t95,ramp}=responseModel(testVolume/(heEffective+inst.held),delay,charging)
  const grossBlocked=grossMode(s) && inst.foreBase>=down.p
  const withinInlet=down.p<=inst.maxInlet
  const withinFore=inst.pressureAt(down.p)<=inst.maxFore && !grossBlocked
  const canOpen=reached && withinInlet && withinFore
  if(reached && !withinInlet) warnings.push('接入前箱压高于仪器连续入口上限，检漏阀保持关闭。')
  if(reached && !withinFore) warnings.push('估算前级压力超限或前级抽空能力不足，检漏阀保持关闭。')
  // 检测时主泵隔离。气载、示漏气体及箱侧维持泵参与气体平衡，仪器前级支路不直接抽箱。
  function testPressure(t:number){
    const activeHold=inst.holdBase<down.p?inst.chamberSupport:0
    const rate=inst.air+activeHold
    const eq=(gas+inst.air*inst.carry+activeHold*inst.holdBase)/rate
    const rateV=rate/testVolume
    const constant=eq+(down.p-eq)*Math.exp(-rateV*t)
    const dt=Math.max(0,t-stable)
    const rampUp=Math.min(charging,dt)
    const steady=-Math.expm1(-rateV*(dt-rampUp))
    const gain=charging && rampUp ? (rampUp+Math.expm1(-rateV*rampUp)/rateV)/charging : 0
    return Math.max(0,constant+leak/rate*(gain+(1-gain)*steady))
  }
  const endTest=stable+charging+measure
  const maxPressure=Math.max(down.p,testPressure(endTest))
  const dynamicFault=canOpen && (inst.atPort(maxPressure)>inst.maxInlet || inst.pressureAt(maxPressure)>inst.maxFore)
  let stop=endTest
  if(dynamicFault){
    let a=0,b=endTest
    for(let i=0;i<40;i++){
      const m=(a+b)/2,p=testPressure(m)
      if(inst.atPort(p)>inst.maxInlet || inst.pressureAt(p)>inst.maxFore) b=m
      else a=m
    }
    stop=b
    warnings.push('检测段存在大漏或气载过大，估算入口或前级压力超限，仿真中止。')
  }
  const passed=canOpen && !dynamicFault
  const compatible=passed && train.supported
  const forePressure=reached ? inst.pressureAt(canOpen?Math.max(down.p,testPressure(stop)):down.p) : inst.foreBase
  const gain=actual*split*ramp(charging+measure)
  const detectionLimit=Math.max(minLeak,3*noise)/Math.max(1e-30,gain)
  const signal=passed?leak*gain:0
  const detectable=compatible && limit>=detectionLimit
  if(passed && measure<t95) warnings.push('检测时间短于系统 T95，信号尚未充分稳定，请按标准漏孔实测校准。')
  if(passed && limit<detectionLimit) warnings.push('计入噪声、氦浓度、分流和响应后，检出限高于工艺允许漏率。')
  if(passed && background>limit*gain) warnings.push('本底高于允许漏率对应的净信号，请确认扣本底及稳定性。')
  if(passed && leak<detectionLimit) warnings.push('模拟漏孔低于当前估算检出下限，不可据此认定工件无泄漏。')
  const rough=train.boost?down.cutover:down.time
  const serial=s.sequence==='先抽工件'
  const preRun=serial||reached?pre:Math.min(pre,pumpTime)
  const pumpStart=load+(serial?pre:0)
  const spans=[load,preRun,rough,down.time-rough,canOpen?Math.min(stable,stop):0,
    canOpen?Math.min(charging,Math.max(0,stop-stable)):0,canOpen?Math.max(0,stop-stable-charging):0,
    passed?recover:0,passed?purge:0,passed?vent:0,passed?partVent:0,passed?unload:0]
  let cycle=0,restoreStart=0
  const stages=spans.map((duration,i)=>{
    if(i===9) restoreStart=cycle
    const start=i===2?pumpStart:i===3?pumpStart+rough:i===10?restoreStart:cycle
    const end=start+duration
    cycle=Math.max(cycle,end)
    return {name:stageNames[i],duration,start,end}
  })
  const withinCycle=passed && cycle<=targetCycle
  if(passed && !withinCycle) warnings.push('预计周期超过设计节拍，请对比各工序时长。')
  const consumption=mixture*concentration*(passed?1:canOpen && stop>stable ? fraction((stop-stable)/(charging||1)) : 0)
  const recovered=passed ? consumption*recovery:0
  const netConsumption=consumption-recovered
  const verdict=!reached?'抽空未达标':!compatible?'工况需复核':!detectable?'检出能力不足':
    leak>limit?'模拟超漏':leak<detectionLimit?'低于检出下限':!withinCycle?'节拍超时':measure<t95?'响应需复核':'试算满足'
  if(!serial && preRun>pumpTime) sources.push('等待工件预抽期间，按主抽限流维持箱体目标压力估算。')
  sources.push('按稳定本底扣除。净信号考虑氦稀释、分流和一阶响应，整箱检出限取仪器下限与 3 倍噪声的较大者再折算。')
  sources.push('用氦量为每件同温 1013.25 mbar 等效升。泵和流导采用工程估算，需用实机抽空曲线和标准漏孔校准。')

  const samples:HeliumSample[]=[]
  const idle=s.pumpGroups.map(()=>({speed:0,pumpSpeed:0,bypass:false}))
  const finish=canOpen?testPressure(stop):down.p
  const nitrogenLitres=stages[8].duration*purgeFlow/60
  const sweep=stages[8].duration?sweepChamber(train,freeVolume,finish,start,gas+1013.25*purgeFlow/60,purge):[]
  const ventStart=sweep.at(-1)?.pressure??finish
  if(sweep.length) sources.push('回收后隔离检漏仪，氮气进箱并由主泵抽排。氮气按同温 1013.25 mbar 折算，沿用空气抽速和流导估算。清扫效果需实测本底确认。')
  if(passed) sources.push(afterRecovery<start
    ? '工件回收后为负压，工件与箱体分别复压至初始绝压，按较长时间计入节拍。'
    : '工件回收后无负压，工件复压阀关闭。余压按箱体复压时段另行卸压估算。')
  const progressAt=(stage:HeliumStage,time:number)=>stage.duration?fraction((time-stage.start)/stage.duration):1
  function add(stage:number,time:number,point?:Point) {
    const span=stages[stage]
    const progress=progressAt(span,time)
    const detector=stage>=4 && stage<=6
    const pressure=point?.pressure ?? (stage<2?start:detector?testPressure(time-stages[4].start):
      stage===7?finish:lerp(ventStart,start,progressAt(stages[9],time)))
    let partPressure=start, heliumPercent=0
    const partVacuum=stage>=1 && stage<=3 && time<load+preRun
    if(stage>=1 && stage<=4) partPressure=pre?start*(partTarget/start)**fraction((time-load)/pre):partTarget
    else if(stage>=5 && stage<=8){
      partPressure=stage===5?lerp(partTarget,fill,progress):stage===6?fill:stage===7?lerp(fill,afterRecovery,progress):afterRecovery
      heliumPercent=100*(stage===5?concentration*(1-partTarget/partPressure):actual)
    } else if(stage===9 || stage===10){
      partPressure=lerp(afterRecovery,start,progressAt(stages[afterRecovery<start?10:9],time))
      // 负压时补气稀释残余氦，正压时均匀排气不改变浓度。
      heliumPercent=100*actual*Math.min(1,afterRecovery/partPressure)
    }
    const response=detector?actual*split*ramp(time-stages[5].start):0
    samples.push({
      time,stage,pressure,partPressure,heliumPercent,
      inletPressure:detector?inst.atPort(pressure):0,
      forePressure:detector?inst.pressureAt(pressure):inst.foreBase,
      speed:point?.speed??(detector?heEffective+inst.held:0),pumpSpeed:point?.pumpSpeed??0,
      signal:leak*response,thresholdSignal:limit*response,background,
      main:!!point,roots:!!point && train.boost,bypass:!!point?.bypass,branches:point?.branches??idle,
      detector,holding:s.holding!=='无' && (detector||!inst.parallel),
      charging:stage===5,recovering:stage===7 && recovery>0,purging:stage===8 && time<span.end,
      venting:stage===9 && time<stages[9].end,
      partVenting:(stage===9 || stage===10) && time<stages[10].end,partVacuum,
    })
  }
  for(let i=0;i<stages.length;i++){
    const stage=stages[i]
    if(i===1 && serial && pre>0){
      for(let j=0;j<=24;j++)add(1,load+pre*j/24)
    } else if(i===2){
      for(const pt of down.points) add(pt.time<rough || rough===pumpTime?2:3,stage.start+pt.time,pt)
      if(!serial && preRun>pumpTime){
        const speed=gas/down.p
        const branches=down.end.branches.map(b=>({...b,speed:b.speed*speed/effectiveSpeed,bypass:false}))
        const hold={time:pumpTime,pressure:down.p,speed,pumpSpeed:down.end.pumpSpeed,bypass:false,branches}
        for(let j=0;j<=16;j++) add(1,stage.start+lerp(pumpTime,preRun,j/16),hold)
      }
    } else if(i===8){
      for(const pt of sweep) add(i,stage.start+pt.time,pt)
    } else if(i===9){
      // 两个阀同时起步，按先后关阀时刻分段采样，避免曲线越过其中一个终点。
      const part=stages[10]
      const first=Math.min(stage.end,part.end),last=Math.max(stage.end,part.end)
      const interval=(index:number,a:number,b:number)=>{
        if(b>a) for(let j=0;j<=24;j++) add(index,j===24?b:lerp(a,b,j/24))
      }
      interval(9,stage.start,first)
      interval(stage.end>part.end?9:10,first,last)
    } else if(i!==1 && i!==3 && i!==10 && stage.duration>0){
      const count=i===6?120:i>=4&&i<=8?30:12
      for(let j=0;j<=count;j++) add(i,lerp(stage.start,stage.end,j/count))
    }
  }
  if(passed && !unload) add(11,cycle)
  return {samples,stages,warnings:[...new Set(warnings)],sources:[...new Set(sources)],branches:down.end.branches,
    volume,freeVolume,pumpTime,cycle,t95,effectiveSpeed,conductance,
    lossPercent,heEffective,split,finalPressure:down.p,forePressure,consumption,recovered,netConsumption,
    nitrogenLitres,afterRecovery:passed?afterRecovery:null,signal,detectionLimit,reached,detectable,compatible,withinCycle,verdict}
}

export function analyzeHelium(s:HeliumStudy):{result?:HeliumResult,error:string} {
  try {
    return {result:calculate(s),error:''}
  } catch(e) {
    return {error:e instanceof Error && /[\u4e00-\u9fff]/.test(e.message)?e.message:'请核对箱体、设备和工艺参数后重试。'}
  }
}

export function sampleAt(result:HeliumResult,seconds:number):HeliumSample {
  const {samples}=result
  const time=Math.max(0,Math.min(result.cycle,seconds))
  let lo=0,hi=samples.length
  while(lo+1<hi){
    const mid=(lo+hi)>>1
    if(samples[mid].time<=time) lo=mid
    else hi=mid
  }
  const a=samples[lo],b=samples[hi]
  if(!b || a.time===time) return a
  const t=(time-a.time)/(b.time-a.time)
  const frame={...a,time}
  for(const key of ['pressure','partPressure','heliumPercent','inletPressure','forePressure','speed','pumpSpeed','signal','thresholdSignal'] as const)
    frame[key]=lerp(a[key],b[key],t)
  if(a.main && b.main) frame.branches=a.branches.map((branch,i)=>({
    speed:lerp(branch.speed,b.branches[i].speed,t),
    pumpSpeed:lerp(branch.pumpSpeed,b.branches[i].pumpSpeed,t),bypass:branch.bypass,
  }))
  return frame
}
