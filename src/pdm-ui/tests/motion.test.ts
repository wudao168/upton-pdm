import {describe,expect,it} from 'vitest'
import {activeAxes,changeStroke,copy,demoUnit,makeSteps,modes,motionAt,newMotion,sampleMotion,schedule,setMode,startOf,validate} from '../src/designTools/motion'
import {analyze,leadOf,quantity,studyResult} from '../src/designTools/motionSizing'
import {readLibrary} from '../src/designTools/motionFields'
import {calculatorPdfTitle} from '../src/designTools/calculatorPdfTitle'

describe('运动选型计算',()=>{
  for(const mode of modes)it(mode+' 机构位置及动作时序',()=>{
    const s=newMotion()
    setMode(s,mode)
    s.steps=makeSteps(s,true)
    const r=analyze(s)
    expect(r.axes).toEqual(activeAxes(s))
    expect(r.stages.reduce((t,st)=>t+st.wait+Math.max(...r.axes.map(k=>st.ramps[k].duration)),0)).toBeCloseTo(r.cycle,8)
    for(const k of r.axes){
      const last=sampleMotion(r,r.cycle)
      expect(last.axes[k].position).toBeCloseTo(startOf(s)[k])
      expect(last.axes[k].speed).toBe(0)
      expect(r.samples.every(f=>Number.isFinite(f.axes[k].torque))).toBeTruthy()
      expect(r.byAxis[k].warnings.join()).toContain('教学')
    }
  })
  it('往返梯形和三角形，单位为 mm、s、m/s²',()=>{
    const s=newMotion(false)
    const r=analyze(s)
    expect(r.stages[0].ramps.X.duration).toBeCloseTo(1.05)
    expect(r.cycle).toBeCloseTo(2.50)
    expect(r.byAxis.X.rpm).toBeCloseTo(3000)
    changeStroke(s,'X',40)
    const ramp=schedule(s)[0].ramps.X
    expect(ramp.v).toBeCloseTo(400)
    expect(ramp.duration).toBeCloseTo(.2)
    expect(motionAt(ramp,.1,false).position).toBeCloseTo(20)
    expect(analyze(s).warnings.join()).toContain('短行程')
  })
  it('S 曲线两端平滑且短行程对称',()=>{
    const s=newMotion(false)
    s.profile='S 曲线'
    changeStroke(s,'X',100)
    const ramp=schedule(s)[0].ramps.X
    expect(motionAt(ramp,0,true).accel).toBe(0)
    expect(motionAt(ramp,ramp.t1/2,true).accel).toBeCloseTo(4)
    expect(motionAt(ramp,ramp.duration/2,true).position).toBeCloseTo(50)
    expect(motionAt(ramp,ramp.duration,true).speed).toBe(0)
  })
  it('无摩擦直连的推力、扭矩、有效值和回馈能量与匀加速理论值一致',()=>{
    const s=newMotion(false),a=s.axes.X
    s.payload=8.5
    a.friction=0
    a.gear=null
    a.actuator.params.efficiency=1
    const r=analyze(s),x=r.byAxis.X
    const radius=.12/(2*Math.PI),j=.00015+.00012+10*radius**2
    expect(x.mass).toBe(10)
    expect(x.force).toBeCloseTo(40)
    expect(x.peak).toBeCloseTo(j*4/radius,8)
    expect(x.rms).toBeCloseTo(x.peak*Math.sqrt(4*.3/r.cycle),8)
    expect(x.regen).toBeCloseTo(j*(1.2/radius)**2,8)
    expect(x.power).toBeCloseTo(x.peak*1.2/radius,8)
  })
  it('升降载荷不会在停留期间消失，制动器和丝杠寿命参与校核',()=>{
    const s=newMotion(false)
    setMode(s,'垂直单轴')
    s.steps=makeSteps(s,false)
    s.payload=8
    s.axes.Z.motor.params.brake=0
    const r=analyze(s),z=r.byAxis.Z
    expect(z.hold).toBeCloseTo(10*9.80665*.01/(2*Math.PI))
    expect(sampleMotion(r,r.cycle-.1).axes.Z.torque).toBeCloseTo(z.hold/.9)
    expect(z.checks.find(c=>c.label==='静态保持扭矩')?.state).toBe('超限')
    expect(z.checks.find(c=>c.label==='丝杠额定寿命估算')?.state).toBe('满足')
    s.axes.Z.actuator.params.dynamic=10
    expect(analyze(s).byAxis.Z.checks.find(c=>c.label==='丝杠额定寿命估算')?.state).toBe('超限')
  })
  it('多轴累计，支反力与双驱扭矩分别计算，机械联动只有一台电机',()=>{
    const s=newMotion(),r=analyze(s)
    expect(r.byAxis.X.mass).toBe(52.5)
    expect(r.byAxis.Y.mass).toBe(26)
    expect(r.byAxis.Z.mass).toBe(14)
    expect(quantity(s,'X','motor')).toBe(2)
    s.offset=200
    const offset=analyze(s).byAxis.X
    expect(offset.sideLoads[1]).toBeGreaterThan(offset.sideLoads[0])
    expect(offset.peak).toBe(r.byAxis.X.peak)
    s.share=80
    const dual=analyze(s).byAxis.X
    expect(dual.peak).toBeGreaterThan(offset.peak)
    expect(dual.sideLoads).toEqual(offset.sideLoads)
    s.drive='机械联动'
    expect(quantity(s,'X','actuator')).toBe(2)
    expect(quantity(s,'X','motor')).toBe(1)
    expect(analyze(s).cost).toBe(r.cost!-2400)
    s.drive='单侧驱动'
    expect(quantity(s,'X','actuator')).toBe(1)
  })
  it('未知质量、成本、寿命与接口保留空值',()=>{
    const s=newMotion()
    delete s.axes.Z.motor.params.mass
    delete s.axes.Z.actuator.params.cost
    const r=analyze(s)
    expect(r.cost).toBeNull()
    expect(r.byAxis.X.checks.find(c=>c.label==='质量与惯量依据')?.need).toContain('总质量')
    s.axes.X.gear!.params.inShaft=10
    expect(analyze(s).byAxis.X.checks.find(c=>c.label==='电机输出轴径')?.state).toBe('待核实')
  })
  it('型号、空值、传动、动作范围、任务时长校验',()=>{
    const s=newMotion(false)
    expect(leadOf(s.axes.X)).toBe(120)
    s.axes.X.actuator.params.teeth=20
    expect(leadOf(s.axes.X)).toBe(100)
    s.axes.X.motor.model='机'.repeat(101)
    expect(studyResult(s).error).toContain('型号')
    s.axes.X.motor=demoUnit('motor')
    s.steps[0].target.X=1001
    expect(studyResult(s).error).toContain('目标位置')
    s.steps[0].target.X=0
    s.steps[0].wait=s.steps[1].wait=0
    expect(studyResult(s).error).toContain('有效位移')
    s.steps[0].wait=.5
    s.axes.X.speed=NaN
    expect(()=>validate(s)).toThrow(/速度/)
    s.axes.X.speed=100
    s.axes.X.gear!.params.ratio=0
    expect(studyResult(s).result).toBeUndefined()
  })
  it('个人库与方案快照相互独立，跨账号不读取',()=>{
    const p=demoUnit('motor')
    p.brand='测试厂';p.series='MS';p.model='测试型号'
    const key='pdm:motion-products:v1:test'
    localStorage.setItem(key,JSON.stringify([p,{kind:'motor'},{...p,params:{inertia:0}},{...p,params:{efficiency:1.1}}]))
    const list=readLibrary(key)
    const s=newMotion()
    s.axes.X.motor=copy(list[0])
    expect(list).toHaveLength(1)
    expect(readLibrary(key+'2')).toHaveLength(0)
    list[0].params.power=123
    expect(s.axes.X.motor.params.power).toBe(400)
    expect(analyze(copy(s)).byAxis.X.motor.model).toBe('测试型号')
    localStorage.removeItem(key)
  })
  it('归档名采用选型日期、项目和方案，清理非法字符',()=>{
    expect(calculatorPdfTitle('motion',{project:'M/01',product:'搬运线',detail:'A/B',date:'2026-12-18'})).toBe('M-01_运动选型_搬运线_A-B_2026-12-18')
  })
})
