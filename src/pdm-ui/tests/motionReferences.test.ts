import { describe,expect,it } from 'vitest'
import { copy,makeSteps,setMode } from '../src/designTools/motion'
import { motionEntryGuide,motionReference } from '../src/designTools/motionEntry'
import { analyze } from '../src/designTools/motionSizing'
import { motionRisks } from '../src/designTools/motionRisk'
import { newVerification,openVerification,verificationSnapshot } from '../src/designTools/motionVerification'
import { beltVerification,ratedSpeedVerification } from './motionFixtures'

const guideFor=(s:ReturnType<typeof newVerification>)=>motionEntryGuide(s,analyze(s))

describe('运动校核自动参考和手填分流',()=>{
  it('三轴丝杠对照型号和尺寸不写入实物参数，未确认不放行',()=>{
    const s=ratedSpeedVerification(),before=copy(s),r=analyze(s)
    const g=motionEntryGuide(s,r)
    expect(g.automatic).toHaveLength(18)
    expect(g.manual).toHaveLength(0)
    expect(g.estimates).toHaveLength(9)
    expect(g.automatic.filter(f=>f.reference?.confirmable)).toHaveLength(9)
    expect(g.automatic.filter(f=>f.reference?.insufficient).map(f=>f.label)).toEqual(['X 轴滚珠丝杠许用转速 rpm'])
    const pending=motionRisks(s,r)
    expect(pending.filter(c=>!g.locate(c.axis,c.label)).map(c=>c.label)).toEqual(['单侧驱动','升降防坠'])
    expect(pending.filter(c=>c.state==='待核实'&&!g.referenceOnly(c.axis,c.label))).toHaveLength(11)
    for (const axis of r.axes) {
      for (const label of ['轴向抗压稳定性','周期制动回馈估算','丝杠许用转速']) {
        const check=r.byAxis[axis].checks.find(c=>c.label===label)!
        expect(g.checkState(axis,check)).toBe(axis==='X'&&label==='丝杠许用转速'?'参考不足':'参考')
      }
    }
    for(const [axis,dynamic] of [['X',43400],['Y',14700],['Z',15400]] as const){
      const p=g.fields[axis].actuator
      expect(p.dynamic?.reference).toMatchObject({value:dynamic,confirmable:true})
      expect(p.buckling?.reference?.value).toBeCloseTo(r.byAxis[axis].screw!.axialLimit,1)
      expect(p.buckling?.reference?.confirmable).toBe(false)
      expect(g.fields[axis].motor.regen?.reference).toMatchObject({basis:'工况需求',confirmable:false})
      expect(g.fields[axis].motor.regen?.reference?.value).toBeGreaterThanOrEqual(r.byAxis[axis].regen)
      expect(p.supportSpan?.reference?.value).toBe(s.axes[axis].stroke+100)
      expect(p.rootDiameter?.reference?.value).toBe(r.byAxis[axis].screw!.diameter)
    }
    expect(g.fields.X.actuator.rpm?.reference).toMatchObject({value:2611.94,insufficient:true,confirmable:false})
    expect(g.fields.Y.actuator.rpm?.reference).toMatchObject({value:3294.11,insufficient:false})
    expect(g.fields.Z.actuator.rpm?.reference).toMatchObject({basis:'轴身估算',value:21410.44,confirmable:false})
    expect(g.limitText('X','丝杠许用转速','缺参数')).toContain('参考不足 2611.94 rpm')
    expect(g.limitText('X','周期制动回馈估算','缺参数')).toBe('需求 ≥ 24.277 J · 工况需求')
    expect(s).toEqual(before)
    expect(openVerification(verificationSnapshot(s))).toEqual(before)
  })
  it('手填限值包括零值都优先，清空恢复联动，实物超限不被参考覆盖',()=>{
    const s=ratedSpeedVerification(),p=s.axes.X.actuator.params
    s.axes.X.motor.params.regen=1
    p.buckling=1
    p.rpm=2800
    p.dynamic=0
    p.inShaft=14
    const g=guideFor(s)
    expect(g.fields.X.actuator.rpm).toBeUndefined()
    const checks=analyze(s).byAxis.X.checks
    for (const label of ['丝杠许用转速','轴向抗压稳定性','周期制动回馈估算']) {
      expect(g.checkState('X',checks.find(c=>c.label===label)!)).toBe('超限')
    }
    delete s.axes.X.motor.params.regen
    delete p.buckling
    expect(guideFor(s).fields.X.motor.regen?.reference?.value).toBe(24.277)
    expect(g.fields.X.actuator.dynamic).toBeUndefined()
    expect(g.fields.X.actuator.inShaft).toBeUndefined()
    expect(analyze(s).byAxis.X.checks.find(c=>c.label==='丝杠许用转速')).toMatchObject({state:'超限',limit:'2800 rpm'})
    const restored=openVerification(verificationSnapshot(s))
    expect(restored.axes.X.actuator.params).toMatchObject({rpm:2800,dynamic:0,inShaft:14})
    delete p.rpm
    delete p.dynamic
    p.shaft=20
    expect(guideFor(s).fields.X.actuator.dynamic?.reference?.value).toBe(14700)
    expect(guideFor(s).fields.X.actuator.rpm?.reference?.value).toBeCloseTo(analyze(s).byAxis.X.screw!.safeRpm,1)
    p.lead=5
    expect(guideFor(s).fields.X.actuator.dynamic?.reference?.value).toBe(8700)
    expect(guideFor(s).fields.Y.actuator.dynamic?.reference?.value).toBe(14700)
  })
  it('非标规格、不同底径和自选电缸不混用螺母能力，仍有明确的手填提示',()=>{
    const s=ratedSpeedVerification(),a=s.axes.X.actuator
    a.params.shaft=23.1
    const r=analyze(s)
    const life=r.byAxis.X.checks.find(check=>check.label==='丝杠额定寿命')!
    expect(motionReference(s,'X',life,motionEntryGuide(s,r))).toMatchObject({
      source:'工况需求',value:expect.stringMatching(/^动额定载荷 ≥ .+ N$/),
    })
    const x=guideFor(s).fields.X.actuator
    for(const key of ['dynamic','rootDiameter'] as const){
      expect(x[key]).toBeDefined()
      expect(x[key]?.reference).toBeUndefined()
    }
    expect(x.rpm?.reference).toMatchObject({value:3000,basis:'工况需求'})
    expect(x.buckling?.reference).toMatchObject({value:44.619,basis:'工况需求'})
    a.params.shaft=25
    a.params.rootDiameter=19
    expect(guideFor(s).fields.X.actuator.dynamic?.reference).toBeUndefined()
    a.params.rootDiameter=20.2
    a.model='实际模组'
    expect(guideFor(s).fields.X.actuator.dynamic?.reference).toBeUndefined()
    expect(guideFor(s).fields.X.actuator.rpm?.reference).toMatchObject({basis:'轴身估算',confirmable:false})
  })
  it('仅减速机接口参考电机输出，停用轴不参与',()=>{
    const s=beltVerification()
    setMode(s,'水平单轴')
    s.steps=makeSteps(s,false)
    const a=s.axes.X
    a.motor.params.flange=80
    a.motor.params.shaft=19
    a.gear!.params.flange=60
    const g=guideFor(s)
    expect(g.fields.X.gear.inShaft?.reference?.value).toBe(19)
    expect(g.fields.X.actuator.inFlange).toBeUndefined()
    expect(g.fields.X.actuator.inShaft?.reference).toBeUndefined()
    expect(g.automatic.every(f=>f.axis==='X')).toBe(true)
    expect(g.fields.X.actuator.dynamic).toBeUndefined()
    a.gear=null
    expect(guideFor(s).fields.X.gear.inShaft).toBeUndefined()
  })
})
