import { beltVerification } from './motionFixtures'
import { describe,expect,it } from 'vitest'
import { copy, validate } from '../src/designTools/motion'
import { calculationModes,demandError,demandFields,transmissionText } from '../src/designTools/motionDemand'
import { paramLabel,paramsOf } from '../src/designTools/motionFields'
import { motorPresetGroups } from '../src/designTools/motionPresets'
import { analyze } from '../src/designTools/motionSizing'
import { adviseAxes, applyAdvice, axisControls, newVerification, openVerification, verificationSnapshot } from '../src/designTools/motionVerification'

describe('逐轴参数与校核', () => {
  it('同一款电机分别录入，可单独修改且不会改写预设，保留各轴速比、直连和丝杠参数', () => {
    const s = beltVerification(), {X,Y,Z} = s.axes
    const preset=motorPresetGroups[0].options[0].product
    const before=copy(preset)
    X.motor=copy(preset)
    Y.motor=copy(preset)
    Z.motor=copy(motorPresetGroups[1].options[0].product)
    Y.motor.params.rated=2
    X.gear!.params.ratio=4
    Y.gear!.params.ratio=6.5
    Z.gear=null
    Object.assign(Z.actuator.params,{shaft:20,inShaft:8,lead:12})
    applyAdvice(s,adviseAxes(s,axisControls()))
    expect(preset).toEqual(before)
    expect(X.motor).toEqual(before)
    expect(X.speed).toBe(1500)
    expect(Z.speed).toBe(600)
    expect(openVerification(verificationSnapshot(s))).toEqual(s)
    expect(paramsOf(Z.actuator)).toContain('shaft')
    expect(paramLabel(Z.actuator,'shaft')).toBe('丝杠直径 mm')
    expect(paramLabel(Z.actuator,'inShaft')).toBe('输入轴径 mm')
    expect(paramLabel(X.motor,'shaft')).toBe('输出轴径 mm')
  })
  it('丝杠公称直径不替代接口轴径或许用值，旧记录可以不填', () => {
    const s=newVerification(), z=s.axes.Z
    delete z.actuator.params.shaft
    z.motor.params.shaft=z.actuator.params.inShaft=8
    const original=analyze(s).byAxis.Z
    z.actuator.params.shaft=16
    const updated=analyze(s).byAxis.Z
    const independent=(axis:typeof updated)=>axis.checks.filter(c=>!['丝杠轴身校核','丝杠临界转速','丝杠轴向承载力'].includes(c.label))
    expect(independent(updated)).toEqual(independent(original))
    expect(updated.screw?.diameter).toBe(12.9)
    expect(original.screw).toBeUndefined()
    expect(transmissionText(z)).toContain('Ø16 mm')
    const modes=calculationModes()
    modes.change(s,true)
    expect(z.actuator.params.shaft).toBe(16)
    expect(demandFields(z).some(f=>f.field==='shaft'&&!f.advanced)).toBe(true)
    expect(demandError(s)).toBe('')
    z.actuator.params.shaft=0
    expect(demandError(s)).toContain('丝杠直径')
    delete z.actuator.params.shaft
    expect(demandError(s)).toBe('')
    modes.change(s,false)
    expect(z.actuator.params.shaft).toBe(16)
    z.actuator.params.shaft=0
    expect(()=>validate(s)).toThrow(/丝杠直径/)
  })
})
