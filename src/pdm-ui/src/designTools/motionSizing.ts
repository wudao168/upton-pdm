import { screwLimits,screwCheckLabels } from './motionScrew'
import { catalog, type Product } from './motionCatalog'
import { isDemo } from './motionFields'
export {isDemo}
import { activeAxes,angleOf,copy,countMotors,countUnits,cycleExceedsTarget,fmt,isDual,motionAt,schedule,startOf,titleOf,validate,
  type Axis,type AxisInput,type AxisResult,type Check,type Frame,type MotionResult,type MotionStudy,type State,type UnitKey } from './motion'

const g=9.80665,tau=2*Math.PI
const nz=(n:number|undefined)=>n!=null&&n>0
export const leadOf=(a:AxisInput)=>{
  const p=a.actuator.params
  return a.kind==='belt'&&p.pitch&&p.teeth?p.pitch*p.teeth:p.lead
}
export function quantity(s:MotionStudy,k:Axis,u:UnitKey){return u==='actuator'?countUnits(s,k):countMotors(s,k)}
export function components(a:AxisInput){return (['motor','gear','actuator'] as const).flatMap(key=>{
  const product=a[key]
  return product?[{key,product}]:[]
})}
function weights(s:MotionStudy,k:Axis,a:AxisInput){
  const axes=activeAxes(s),i=axes.indexOf(k)
  const missing:string[]=[]
  let upper=0,yMoving=0
  for(const j of axes.slice(i+1)){
    const b=s.axes[j]
    upper+=b.mass
    if(j==='Y')yMoving+=b.mass+(b.actuator.params.carriage??0)
    if(j==='Z')yMoving+=b.mass
    for(const {key,product:p} of components(b)){
      if(p.params.mass==null)missing.push(j+' 轴 '+titleOf(p)+' 总质量')
      const mass=(p.params.mass??0)*quantity(s,j,key)
      upper+=mass
      if(j==='Z')yMoving+=mass
    }
  }
  if(a.actuator.params.carriage==null)missing.push('滑台移动质量')
  const slide=(a.actuator.params.carriage??0)*countUnits(s,k)
  return {upper,slide,structure:a.mass,base:upper+slide+a.mass+s.tool,yMoving:yMoving+s.tool,missing}
}
type Stage=MotionResult['stages'][number]
function pathPoints(stage:Stage,k:Axis,smooth:boolean,steps:number){
  const r=stage.ramps[k],end=stage.end-stage.start
  const result:{t:number;dt:number;position:number;speed:number;accel:number}[]=[]
  let t=0
  for(const [i,duration] of [r.t1,r.flat,r.t2,Math.max(0,end-r.duration)].entries()){
    if(!duration)continue
    const n=smooth&&(i===0||i===2)?steps:1
    for(let j=0;j<n;j++){
      const dt=duration/n
      result.push({t,dt,...motionAt(r,t+dt/2,smooth)})
      t+=dt
    }
  }
  return result
}
type Path=ReturnType<typeof pathPoints>[]
const prepare=(s:MotionStudy,k:Axis,stages:Stage[]):Path=>stages.map(st=>pathPoints(st,k,s.profile==='S 曲线',24))
// 预筛和完整校核使用相同的传动参数，避免每个超限组合都遍历整个动作序列。
function transmissionData(s:MotionStudy,k:Axis,a:AxisInput,stages:Stage[]){
  const w=weights(s,k,a),units=countUnits(s,k),motors=countMotors(s,k)
  const share=motors===2?s.share/100:1
  const mass=w.base+(stages.some(st=>st.loaded)?s.payload:0)
  const lead=leadOf(a)
  if(!nz(lead))throw new Error(k+' 轴请填写'+(a.kind==='belt'?'同步带每转行程或完整的齿距、带轮齿数。':'丝杠导程。'))
  const radius=lead!/1000/tau,b=a.actuator.params
  const jOut=(b.inertia??0)*units/motors
  const outputInertia=mass*share*radius**2+jOut
  return {w,units,motors,share,mass,lead:lead!,radius,jOut,outputInertia}
}
function reducerData(t:ReturnType<typeof transmissionData>,gear:Product|null){
  const r=gear?.params,ratio=r?.ratio??1
  const inertia=t.outputInertia/ratio**2+(r?.inertia??0)
  return {ratio,inertia}
}
function evaluate(s:MotionStudy,k:Axis,a:AxisInput,stages:Stage[],path:Path,
  t=transmissionData(s,k,a,stages),reducer=reducerData(t,a.gear)){
  const {units,motors,share,mass,lead,radius,jOut}=t
  const w={...t.w,missing:[...t.w.missing]}
  const dual=k==='X'&&isDual(s)
  const m=a.motor.params,b=a.actuator.params,r=a.gear?.params
  if(r&&!nz(r.ratio))throw new Error(k+' 轴请填写减速比，或勾选直连。')
  const {ratio,inertia}=reducer
  const eta=b.efficiency??(a.kind==='belt'?.95:.90),gearEta=r?.efficiency??(r ? .95 : 1)
  const jIn=(m.inertia??0)+(r?.inertia??0)
  const angle=angleOf(s,k)*Math.PI/180,sin=Math.sin(angle),cos=Math.cos(angle)
  const incl=angle>0,dualAxis=dual&&activeAxes(s).includes('Y')
  const warnings:string[]=[],checks:Check[]=[]
  const margin=s.safety
  function check(label:string,need:number,limit:number|undefined,unit:string,scale=1,basis=''){
    const n=need*scale
    const ok=limit!=null
    const exceeded=ok && n>limit!+1e-10
    checks.push({label,required:n,need:fmt(n,3)+' '+unit,limit:ok?(basis?basis+' ':'')+fmt(limit,3)+' '+unit:'缺参数',
      state:exceeded?'超限':!ok||basis?'待核实':'满足',
      ratio:ok&&limit!>0&&(!basis||exceeded)?n/limit!:undefined,
      ...(basis?{referenceBasis:basis}:{})})
  }
  function pending(label:string,need:string,limit='待核实'){checks.push({label,need,limit,state:'待核实'})}
  const abs=(v:number)=>Math.abs(v)
  const driveTorque=(v:number,acc:number,kg:number)=>{
    const direction=Math.sign(v||acc)
    const force=kg*(acc+g*sin+direction*a.friction*g*cos)+a.external
    const transmit=(torque:number,eff:number)=>torque*direction<0?torque*eff:torque/eff
    const output=transmit(force*radius*share,eta)+jOut*acc/radius
    const torque=transmit(output/ratio,gearEta)+jIn*acc*ratio/radius
    const rpm=v/lead!*ratio*60
    return {torque,output,force,rpm,power:torque*rpm*tau/60}
  }
  const assessLife=a.kind==='screw'&&s.life>0
  let peak=0,speed=0,sq=0,outPeak=0,outSq=0,force=0,regen=0,cubic=0,power=0
  let longest=0,over=0,atPeak=0,lift=false
  const reactions=[0,0],cycle=stages.at(-1)!.end
  const process=(kg:number,v:number,acc:number,dt:number)=>{
    const f=driveTorque(v,acc,kg)
    const thrust=abs(f.force)*(units===2?(motors===2?share:1):1)
    force=Math.max(force,thrust)
    if(abs(f.torque)>peak){peak=abs(f.torque);atPeak=abs(f.rpm)}
    outPeak=Math.max(outPeak,abs(f.output))
    power=Math.max(power,abs(f.power))
    if(dt){
      sq+=f.torque**2*dt;outSq+=f.output**2*dt
      regen+=Math.max(0,-f.power)*dt
      if(assessLife)cubic+=abs(v)*dt*thrust**3
      if(m.rated&&abs(f.torque)*margin>m.rated)over+=dt
      else over=0
      longest=Math.max(longest,over)
    }
  }
  stages.forEach((st,i)=>{
    const kg=w.base+(st.loaded?s.payload:0),ramp=st.ramps[k]
    speed=Math.max(speed,ramp.v)
    if(dual){
      for(const pos of [st.ramps.Y.from,st.ramps.Y.to]){
        const shift=dualAxis?(pos-s.axes.Y.stroke/2)*(w.yMoving+(st.loaded?s.payload:0)):0
        const delta=(s.offset*kg+shift)/s.span
        for(const j of [0,1]){
          const support=kg/2+(j===0?-delta:delta)
          if(support<0)lift=true
          reactions[j]=Math.max(reactions[j],support*g)
        }
      }
    }
    for(const p of path[i])process(kg,p.speed,p.accel,p.dt)
    if(ramp.v){
      const sign=Math.sign(ramp.to-ramp.from),v=sign*ramp.v
      if(s.profile==='梯形'){process(kg,v,sign*a.accel,0);process(kg,v,-sign*a.decel,0)}
      else {process(kg,v/2,sign*a.accel,0);process(kg,v/2,-sign*a.decel,0)}
      process(kg,v,0,0)
    }
  })
  const rpm=speed/lead!*ratio*60,rms=Math.sqrt(sq/cycle),outRms=Math.sqrt(outSq/cycle)
  const hold=abs((mass*g*sin+a.external)*radius*share/ratio)
  for(const p of components(a))if(isDemo(p.product)){warnings.push('含教学参数，禁止作为采购依据。');break}
  if(!b.efficiency)w.missing.push((a.kind==='screw'?'丝杠':'同步带')+'效率按 '+fmt(eta)+' 估算')
  if(r&&!r.efficiency)w.missing.push('减速机效率按 0.95 估算')
  if(b.inertia==null||m.inertia==null||r&&r.inertia==null)w.missing.push('未提供的旋转惯量暂按零计')
  if(w.missing.length)pending('质量与惯量依据',w.missing.join('、'))
  check('电机峰值扭矩',peak,m.peak,'N·m',margin)
  check('周期有效扭矩',rms,m.rated,'N·m',margin)
  check('最高转速',rpm,m.rpm,'rpm')
  if(longest>0)check('连续过载时长',longest,m.peakTime,'s')
  if(m.inertia)check('负载惯量比',inertia/m.inertia,s.maxInertia,'倍')
  else pending('负载惯量比','缺电机转子惯量')
  if(regen>1e-6)check('周期制动回馈估算',regen,m.regen,'J')
  if(incl){check('静态保持扭矩',hold,m.brake,'N·m',margin);warnings.push('升降或倾斜轴须复核抱闸、失电防坠和制动工况。')}
  if(!m.ratedRpm||rpm>m.ratedRpm||peak*margin>(m.rated??0))pending('转速与扭矩包络','峰值点约 '+fmt(atPeak,0)+' rpm','核对厂家曲线')
  if(r){
    check('减速机输入转速',rpm,r.rpm,'rpm')
    check('减速机峰值扭矩',outPeak,r.peak,'N·m',margin)
    check('减速机等效扭矩初筛',outRms,r.rated,'N·m',margin)
    if(a.radial)check('输出径向力',a.radial,r.radial,'N',margin)
    if(a.axial)check('输出轴向力',a.axial,r.axial,'N',margin)
  }
  function fit(name:string,out:number|undefined,input:number|undefined){
    if(!out||!input)pending(name,'尺寸缺失')
    else checks.push({label:name,need:fmt(out)+' mm',limit:fmt(input)+' mm',state:out===input?'满足':'待核实'})
  }
  if(r){fit('电机与减速机法兰',m.flange,r.inFlange);fit('电机输出轴径',m.shaft,r.inShaft)}
  // 安装朝向未知，按单列峰值轴向力绝对值作为最不利压向力。厂家限值仍独立校核。
  const screw=screwLimits(a.actuator,rpm/ratio,force*margin,a.stroke)
  if(a.kind==='screw'){
    if(screw){
      check(screwCheckLabels[0],screw.speedNeed,screw.safeRpm,'rpm',1,screw.speedBasis)
      check(screwCheckLabels[1],screw.forceNeed,screw.axialLimit,'N',1,screw.forceBasis)
    } else pending('丝杠轴身校核','缺少可用于估算的丝杠直径或有效长度')
    check('丝杠许用转速',rpm/ratio,b.rpm,'rpm')
    check('轴向抗压稳定性',force,b.buckling,'N',margin)
    if(assessLife&&b.dynamic&&cubic>0){
      const life=1e6*lead!*cycle/3600*(b.dynamic/margin)**3/cubic
      check('丝杠额定寿命估算',s.life,life,'h')
    }else if(s.life)pending('丝杠额定寿命','缺动额定载荷或有效运动')
  }else{
    check('同步带有效拉力',force,b.tension,'N',margin)
    if(s.life)pending('同步带寿命',fmt(s.life)+' h','核对厂家工况')
  }
  if(dual){
    if(lift)warnings.push('偏载导致一侧支反力为负，请复核支撑和抗倾覆能力。')
    if(s.drive==='机械联动'){
      check('同步轴转速',rpm/ratio,s.syncRpm||undefined,'rpm')
      check('同步轴传递扭矩',outPeak,s.syncTorque||undefined,'N·m',margin)
      warnings.push('机械联动按单列可能承担全部推力保守估算，需核对同步轴的跨距与扭转刚度。')
    }else if(motors===2)warnings.push('双驱按两台分别可能承担 '+s.share+'% 的最不利工况校核，需核对回零找正及同步偏差。')
    else warnings.push('单侧驱动按全部推力校核，请复核导轨承载及横梁刚度。')
  }
  if(stages.some(st=>st.ramps[k].v>0&&st.ramps[k].v<a.speed-1e-7))warnings.push('短行程未达到设定速度，已按实际峰值计算。')
  const cost=components(a).reduce<number|null>((sum,{key,product})=>sum==null||product.params.cost==null?null:sum+quantity(s,k,key)*product.params.cost,0)
  const verdict=checks.some(c=>c.state==='超限')?'超限':checks.some(c=>c.state==='待核实')||warnings.some(w=>!w.startsWith('短行程'))?'待核实':'满足'
  const result:AxisResult={...w,screw,mass,peak,rpm,power,rms,speed,force,inertia,hold,regen,share,sideLoads:dual?reactions:[],units,motors,
    outPeak,outRms,atPeak,cubic,
    peakPercent:m.peak?100*peak*margin/m.peak:null,checks,verdict,warnings,cost,motor:a.motor,gear:a.gear,actuator:a.actuator}
  const state=(st:Stage,t:number):State=>{
    // 末帧按保持状态计算，避免累计时间相减的舍入误差让加速度停留在减速段。
    const p=motionAt(st.ramps[k],t===st.end-st.start?st.ramps[k].duration:t,s.profile==='S 曲线')
    const {torque,rpm,power}=driveTorque(p.speed,p.accel,w.base+(st.loaded?s.payload:0))
    return {...p,torque,rpm,power}
  }
  return {result,state}
}

function plan(s:MotionStudy){
  validate(s)
  const stages=schedule(s),cycle=stages.at(-1)!.end,axes=activeAxes(s)
  if(!cycle||cycle>86400)throw new Error('请设置有效位移或停留时间，完整动作总时长应在一天内。')
  return {stages,cycle,axes}
}
export function analyze(s:MotionStudy,{sampleCurves=true}={}):MotionResult{
  const {axes,cycle,stages}=plan(s)
  const results={} as Record<Axis,ReturnType<typeof evaluate>>,byAxis={} as MotionResult['byAxis']
  const warnings:string[]=[]
  for(const k of axes){
    const e=evaluate(s,k,s.axes[k],stages,prepare(s,k,stages))
    results[k]=e;byAxis[k]=e.result
    for(const w of e.result.warnings)if(!warnings.includes(w))warnings.push(w)
  }
  const samples:Frame[]=[]
  if(sampleCurves)stages.forEach((st,i)=>{
    const duration=st.end-st.start
    const times=new Set([0,duration])
    for(const k of axes){
      const r=st.ramps[k]
      for(const p of [r.t1,r.t1+r.flat,r.duration]){
        if(p>0)times.add(Math.max(0,p-Math.min(1e-7,p*.0001)))
        times.add(Math.min(duration,p))
      }
      for(let j=1;j<10;j++){
        times.add(Math.min(duration,r.t1*j/10))
        times.add(Math.min(duration,r.t1+r.flat+r.t2*j/10))
      }
    }
    for(const t of [...times].sort((a,b)=>a-b)){
      const state=(k:Axis)=>results[k]?.state(st,t)??{position:0,speed:0,accel:0,power:0,torque:0,rpm:0}
      samples.push({stage:i,time:st.start+t,axes:{X:state('X'),Y:state('Y'),Z:state('Z')}})
    }
  })
  if(axes.some(k=>s.steps.at(-1)!.target[k]!==startOf(s)[k]))warnings.push('末步未回到起点，结果仅覆盖本次序列，未计入额外返回行程。')
  const cost=axes.reduce<number|null>((total,k)=>total==null||byAxis[k].cost==null?null:total+byAxis[k].cost!,0)
  const late=cycleExceedsTarget(cycle,s.target)
  if(late)warnings.push('动作总时长超过目标节拍。')
  return {stages,axes,samples,cycle,byAxis,cost,warnings,verdict:axes.some(k=>byAxis[k].verdict==='超限')||late?'超限':
    axes.every(k=>byAxis[k].verdict==='满足')&&!warnings.length?'满足':'待核实'}
}
export function studyResult(study:MotionStudy,sampleCurves=true){
  try{return {result:analyze(study,{sampleCurves}),error:''}}
  catch(e){return {result:undefined,error:e instanceof Error&&/^[XYZ ]*[\u3400-\u9fff]/.test(e.message)?e.message:'参数不完整，请检查运动轴、部件与动作序列。'}}
}
export const locks={actuator:'lockActuator',motor:'lockMotor',gear:'lockGear'} as const
export type Option={axis:Axis;choice:Pick<AxisInput,UnitKey>;result:AxisResult;score:number}
export function recommend(input:MotionStudy,library:Product[]=[]){
  const s=copy(input)
  if(s.method==='已有方案校核')return []
  const {stages,axes}=plan(s)
  const filters=s.method==='自动选型'?s.autoBrands:undefined
  const groups:Option[][]=[]
  const all=[...library,...catalog]
  const exceeds=(need:number,limit?:number)=>limit!=null&&need>limit+1e-10
  const scoreOf=(pending:number,motor:Product,gear:Product|null)=>pending*1e6+(motor.params.power??100000)+(gear?1:0)
  const count=3
  // 从末端向基座搜索。每轴只建立一次动作采样，复用上级已选组件与工况。
  for(const k of [...axes].reverse()){
    const a=s.axes[k],path=prepare(s,k,stages)
    function pool(key:UnitKey,kind:Product['kind']){
      if(s.method==='指定选型'&&a[locks[key]])return a[key]?[a[key]!]:[]
      const own=a[key],seen=new Set<string>()
      return (own&&!isDemo(own)?[own,...all]:all).filter(p=>{
        if(p.kind!==kind||filters?.[key]&&p.brand!==filters[key])return false
        const id=JSON.stringify([p.brand,p.model])
        if(seen.has(id))return false
        seen.add(id)
        return true
      })
    }
    const motors=pool('motor','motor'),gears:(Product|null)[]=pool('gear','gear')
    // 指定减速机品牌时必须匹配实体减速机，不能用直连绕过筛选。
    if(!filters?.gear&&(s.method!=='指定选型'||!a.lockGear||!a.gear))gears.unshift(null)
    const choices:Option[]=[]
    const speed=Math.max(...stages.map(st=>st.ramps[k].v))
    const incline=angleOf(s,k)>0
    const noMotor={...a.motor,params:{}}
    for(const actuator of pool('actuator',a.kind)){
      const b=actuator.params,lead=leadOf({...a,actuator})
      // 旧目录匹配仍需确认空间行程，避免推荐无法容纳行程的规格。
      if(!lead||exceeds(a.stroke,b.stroke))continue
      const t=transmissionData(s,k,{...a,actuator},stages)
      for(const gear of gears){
        const g=gear?.params
        if(g&&!g.ratio)continue
        const reducer=reducerData(t,gear)
        const {ratio,inertia}=reducer
        const rpm=speed/lead*ratio*60
        if(exceeds(rpm,g?.rpm))continue
        const viable=motors.filter(({params:m})=>!exceeds(rpm,m.rpm)&&(!m.inertia||!exceeds(inertia/m.inertia,s.maxInertia)))
        if(!viable.length)continue
        // 空电机没有扭矩、惯量、转速等限值。用同一套校核做一次公共计算，
        // 传动件或减速机超限时，换任何电机均无法通过。
        const {result:shared}=evaluate(s,k,{...a,actuator,gear,motor:noMotor},stages,path,t,reducer)
        if(shared.verdict==='超限')continue
        // 排序下界只计入与电机无关的待核实项。其它项目留到完整校核，不以缺值排除产品。
        let fixed=0
        for(const check of shared.checks)if(check.state==='待核实'){
          switch(check.label){
            case '同步带有效拉力':case '同步带寿命':
            case '丝杠轴身校核':case '丝杠临界转速':case '丝杠轴向承载力':
            case '丝杠许用转速':case '轴向抗压稳定性':case '丝杠额定寿命':fixed++;break
            case '质量与惯量依据':if(!b.efficiency||b.inertia==null||g&&(!g.efficiency||g.inertia==null))fixed++;break
            case '电机与减速机法兰':if(!g?.inFlange)fixed++;break
            case '电机输出轴径':if(!g?.inShaft)fixed++;break
          }
        }
        // 水平无外力时仅减速段会回馈。增加非负转子惯量只会增加该段的回馈量。
        const braking=!incline&&a.external===0&&shared.regen>1e-6
        for(const motor of viable){
          const m=motor.params
          if(incline&&exceeds(shared.hold*s.safety,m.brake))continue
          const minimum=fixed+Number(!m.ratedRpm||rpm>m.ratedRpm)+Number(braking&&m.regen==null)
          if(choices.length===count&&scoreOf(minimum,motor,gear)>=choices[count-1].score)continue
          const choice={motor,gear,actuator}
          const {result:r}=evaluate(s,k,{...a,...choice},stages,path,t,reducer)
          if(r.verdict==='超限')continue
          const score=scoreOf(r.checks.filter(c=>c.state==='待核实').length,motor,gear)
          if(choices.length===count&&score>=choices[count-1].score)continue
          choices.push({axis:k,choice,result:r,score})
          choices.sort((a,b)=>a.score-b.score)
          if(choices.length>count)choices.pop()
        }
      }
    }
    groups.push(choices)
    if(choices.length)Object.assign(a,choices[0].choice)
  }
  return groups.reverse()
}
