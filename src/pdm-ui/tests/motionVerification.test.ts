import { beltVerification } from './motionFixtures'
import { describe, expect, it } from 'vitest'
import { motionEntryGuide, motionReference } from '../src/designTools/motionEntry'
import { peakRequirement } from '../src/designTools/motionRequirements'
import { motionRisks } from '../src/designTools/motionRisk'
import { axisCheckVerdict, copy, machineCheckVerdict } from '../src/designTools/motion'
import { calculationModes, demandError, demandFields } from '../src/designTools/motionDemand'
import { readMotionDefault,writeMotionDefault } from '../src/designTools/motionDefault'
import { analyze, leadOf, studyResult } from '../src/designTools/motionSizing'
import { adviseAxes, applyAdvice, axisControls, newVerification, openVerification, verificationControls, verificationSnapshot } from '../src/designTools/motionVerification'

describe('按实物参数校核', () => {
  it('按账号和公司恢复个人默认的工况、动作与自动计算设置，使用新建信息', () => {
    const scope=JSON.stringify(['motion-tester','company-a'])
    const s=newVerification(), controls=verificationControls()
    Object.assign(s,{projectId:'original-project',project:'P123',projectName:'原项目',customer:'客户甲',
      product:'测试件',tester:'原编制人',company:'原公司',date:'2025-01-01',item:'搬运方案'})
    s.axes.Y.mass=18
    s.steps[0]={...s.steps[0],name:'准备取件',loaded:true,wait:0.7}
    controls.Y.time=2.1
    applyAdvice(s,adviseAxes(s,controls))
    writeMotionDefault(scope,s,controls)
    s.axes.Y.mass=21
    s.steps[0].name='临时改动'
    controls.Y.time=null

    const preferred=readMotionDefault(scope)!
    expect(preferred.study).toMatchObject({item:'搬运方案',projectId:'',project:'',projectName:'',customer:'',
      product:'',tester:'',company:'',axes:{Y:{mass:18}}})
    expect(preferred.study.id).not.toBe(s.id)
    expect(preferred.study.date).not.toBe(s.date)
    expect(preferred.study.steps[0]).toMatchObject({name:'准备取件',loaded:true,wait:0.7,target:{X:0,Y:0,Z:0}})
    expect(preferred.controls.Y).toMatchObject({time:2.1,autoSpeed:true,autoAccel:true})
    expect(readMotionDefault(JSON.stringify(['motion-tester','company-b']))).toBeUndefined()
    expect(readMotionDefault(JSON.stringify(['other-user','company-a']))).toBeUndefined()

    writeMotionDefault(scope,s,controls)
    expect(readMotionDefault(scope)?.study.axes.Y.mass).toBe(21)
    localStorage.setItem('pdm:motion-default:v1:'+scope,'{')
    expect(readMotionDefault(scope)).toBeUndefined()
    localStorage.removeItem('pdm:motion-default:v1:'+scope)
  })
  it('整机与各轴按明确限值判定，参考不足只作为估算提示', () => {
    const s=newVerification()
    const actual=()=>analyze(s)
    const check=(label:string)=>actual().byAxis.X.checks.find(item=>item.label===label)!
    expect(machineCheckVerdict(s,actual())).toBe('通过')
    expect(actual().axes.map(axis=>axisCheckVerdict(actual().byAxis[axis].checks))).toEqual(['通过','通过','通过'])

    s.target=4
    expect(axisCheckVerdict(actual().byAxis.X.checks)).toBe('通过')
    expect(machineCheckVerdict(s,actual())).toBe('未通过 · 节拍超出目标')

    s.target=10
    s.axes.X.actuator.params.supportSpan=3000
    const estimated=check('丝杠临界转速')
    expect(estimated).toMatchObject({state:'超限',referenceBasis:'参考'})
    expect(motionReference(s,'X',estimated)).toMatchObject({source:'丝杠轴身估算',insufficient:true})
    expect(machineCheckVerdict(s,actual())).toBe('通过')

    s.axes.X.actuator.params.rootDiameter=20.2
    expect(check('丝杠临界转速').referenceBasis).toBeUndefined()
    expect(axisCheckVerdict(actual().byAxis.X.checks)).toBe('未通过')
    expect(machineCheckVerdict(s,actual())).toBe('未通过')
  })
  it('新建龙门按当前页的三轴工况试算，保留 X 轴手填值及 Y/Z 轴自动计算', () => {
    const s = newVerification()
    expect(s).toMatchObject({ method:'已有方案校核', mode:'双列 XYZ', drive:'单侧驱动', profile:'梯形',
      payload:5, tool:5, safety:1.3, target:10, span:800, offset:0 })
    expect(s.steps).toHaveLength(6)
    const r = analyze(s)
    expect(r.cycle).toBeCloseTo(8.702022, 6)
    const defaults=verificationControls()
    expect(defaults).toMatchObject({X:{autoSpeed:false,autoAccel:false},Y:{autoSpeed:true,autoAccel:true},Z:{autoSpeed:true,autoAccel:true}})
    const before=copy(s)
    applyAdvice(s,adviseAxes(s,defaults))
    expect(s).toEqual(before)
    expect(r.verdict).toBe('待核实')
    expect(motionRisks(s,r).filter(x => x.state === '待核实')).toHaveLength(20)
    expect(motionEntryGuide(s,r).all).toHaveLength(18)
    const expected = [
      ['X',900,25,25,20.2,'MS1H4-40B30CB-A331R',0.1615],
      ['Y',550,15,20,16.4,'MS1H4-75B30CB-A331R',0.2359],
      ['Z',200,5,16,12.9,'MS1H4-40B30CB-A334R',0.6243],
    ] as const
    for(const [k,stroke,mass,shaft,diameter,model,peak] of expected){
      const a=s.axes[k]
      expect(a).toMatchObject({kind:'screw',stroke,mass,precision:.1,gear:null,speed:k==='X'?435.32333:500,
        motor:{brand:'汇川',model},actuator:{params:{shaft,lead:10}}})
      expect(a.accel).toBeCloseTo(k==='X'?.55555556:500/stroke,10)
      expect(a.decel).toBeCloseTo(a.accel,10)
      expect(a.actuator.params.rootDiameter).toBeUndefined()
      expect(a.actuator.params.supportSpan).toBeUndefined()
      expect(r.byAxis[k].screw).toMatchObject({diameter,supportSpan:stroke+100,estimated:true})
      expect(peakRequirement(s,r,k)).toBe('≥ '+peak+' N·m')
    }
    expect(openVerification(verificationSnapshot(s))).toEqual(s)
    s.axes.X.motor.params.power=99
    s.axes.Y.actuator.params.lead=5
    expect(s.axes.Y.motor.params.power).toBe(750)
    const fresh=newVerification()
    expect(fresh.axes.X.motor.params.power).toBe(400)
    expect(fresh.axes.Y.actuator.params.lead).toBe(10)
  })
  it('清空和历史复开不套用龙门示例',()=>{
    const s=newVerification(false)
    expect(s).toMatchObject({mode:'水平单轴',payload:0,tool:0,axes:{X:{motor:{brand:'',model:''}}}})
    const previous=beltVerification()
    const baseline=analyze(previous)
    Object.assign(previous.axes.X.actuator.params,{stroke:1,speed:1,accel:.1,force:1,load:1,accuracy:9,momentX:1,inShaft:3})
    previous.axes.X.armY=500
    const restored=openVerification(verificationSnapshot(previous))
    expect(restored).toEqual(previous)
    expect(analyze(restored).byAxis.X.checks).toEqual(baseline.byAxis.X.checks)
  })
  it('同步带工况给出各轴速度，加减速度和需求，缺少能力值时仍可校核', () => {
    const s = beltVerification()
    expect(s.method).toBe('已有方案校核')
    expect(s.axes.X.speed).toBe(1200)
    expect(s.axes.X.accel).toBeCloseTo(3.2,12)
    expect(s.axes.X.decel).toBeCloseTo(3.2,12)
    expect(s.axes.Z.speed).toBe(500)
    const r=analyze(s)
    expect(r.axes).toEqual(['X','Y','Z'])
    for (const axis of r.axes) {
      expect(r.byAxis[axis].peak).toBeGreaterThan(0)
      expect(r.byAxis[axis].checks.some(c=>c.state==='待核实')).toBe(true)
    }
  })
  it('只在提交副本上标注品牌型号缺项，重新打开保留实填数据', () => {
    const s = beltVerification()
    s.axes.X.motor.brand='现场品牌'
    s.axes.Z.actuator.model='实物型号'
    const before=copy(s)
    const snap=verificationSnapshot(s)
    expect(snap.axes.X.motor).toMatchObject({brand:'现场品牌',model:'（型号未填）'})
    expect(snap.axes.Z.actuator).toMatchObject({brand:'（品牌未填）',model:'实物型号'})
    expect(s).toEqual(before)
    const reopened=openVerification(copy(snap))
    applyAdvice(reopened,adviseAxes(reopened,axisControls(false)))
    expect(reopened).toEqual(before)
  })
  it('指定单程时间后按目标计算，转速和峰值扭矩超限时给出风险', () => {
    const s=beltVerification(), controls=axisControls()
    controls.X.time=1.5
    Object.assign(s.axes.X.motor.params,{rpm:100,peak:.05})
    applyAdvice(s,adviseAxes(s,controls))
    expect(s.axes.X).toMatchObject({speed:900,accel:1.8,decel:1.8})
    const out=analyze(s).byAxis.X
    expect(out.verdict).toBe('超限')
    expect(out.peakPercent).toBeGreaterThan(100)
    expect(out.rpm).toBeGreaterThan(100)
  })
  it('同步带直接输入每转行程后，首次切换保留实物行程，不补入示例带轮参数', () => {
    const s=beltVerification(), modes=calculationModes(), x=s.axes.X
    delete x.actuator.params.pitch
    delete x.actuator.params.teeth
    x.actuator.params.lead=100
    modes.change(s,true)
    expect(demandError(s)).toBe('')
    expect(leadOf(x)).toBe(100)
    expect(demandFields(x).map(f=>f.field)).toContain('lead')
    expect(x.actuator.params.pitch).toBeUndefined()
    applyAdvice(s,adviseAxes(s,axisControls()))
    expect(x.speed).toBe(1000)
    x.actuator.params.lead=90
    modes.change(s,false)
    expect(leadOf(x)).toBe(100)
    expect(studyResult(s).error).toBe('')
  })
})
