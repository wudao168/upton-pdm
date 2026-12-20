import { beltVerification } from './motionFixtures'
import { describe,expect,it } from 'vitest'
import { catalog } from '../src/designTools/motionCatalog'
import { copy,setMode,makeSteps } from '../src/designTools/motion'
import { analyze } from '../src/designTools/motionSizing'
import { newVerification } from '../src/designTools/motionVerification'
import { missingPresetValues,motionEntryGuide } from '../src/designTools/motionEntry'

describe('已有方案的录入引导',()=>{
  it('跨轴提示指向实际承载的上级电机，补齐后自动指向下一个缺项',()=>{
    const s=newVerification(),y=s.axes.Y
    const motor=catalog.find(p=>p.model==='MS1H4-75B30CB-A331R')!
    y.motor=copy(motor)
    expect(y.motor.params).toMatchObject({mass:2.18,shaft:19,flange:80})
    const out=analyze(s)
    delete y.motor.params.mass
    const r=analyze(s)
    const guide=motionEntryGuide(s,r)
    expect(guide.locate('X','质量与惯量依据')).toMatchObject({axis:'Y',key:'mass',unit:'motor'})
    expect(guide.all.filter(f=>f.key==='mass'&&f.unit==='motor'&&f.axis==='Y')).toHaveLength(1)
    expect(guide.locate('Z','升降防坠')).toBeUndefined()
    expect(out.byAxis.X.mass-r.byAxis.X.mass).toBeCloseTo(2.18)
    expect(motionEntryGuide(s,out).locate('X','质量与惯量依据')).toBeUndefined()
    y.motor=copy(motor)
    delete y.actuator.params.mass
    expect(motionEntryGuide(s,analyze(s)).locate('X','质量与惯量依据')).toMatchObject({unit:'actuator',axis:'Y',key:'mass'})
  })
  it('限值只作提示，原始需求向上取整，不用需求值替代厂家能力',()=>{
    const s=newVerification()
    delete s.axes.Z.actuator.params.shaft
    const original=copy(s),r=analyze(s),guide=motionEntryGuide(s,r)
    const z=guide.fields.Z
    expect(z.actuator.rpm?.hint).toBe('≥ 3000')
    expect(Object.keys(z.gear)).toHaveLength(0)
    expect(guide.locate('Z','丝杠轴身校核')).toMatchObject({unit:'actuator',key:'shaft'})
    expect(s).toEqual(original)
    expect(Number(z.actuator.buckling?.hint.replace('≥ ',''))).toBeGreaterThanOrEqual(r.byAxis.Z.force*s.safety)
    s.axes.Z.actuator.params.buckling=1
    const updated=analyze(s)
    expect(motionEntryGuide(s,updated).fields.Z.actuator.buckling).toBeUndefined()
    expect(updated.byAxis.Z.checks.find(x=>x.label==='轴向抗压稳定性')?.state).toBe('超限')
  })
  it('计算未就绪也能识别传动必填项，直连和停用轴不提示减速机要求',()=>{
    const s=beltVerification(), {X,Z}=s.axes
    delete Z.actuator.params.lead
    delete X.gear!.params.ratio
    expect(motionEntryGuide(s).fields.X.gear.ratio?.required).toBe(true)
    expect(motionEntryGuide(s).fields.Z.actuator.lead?.required).toBe(true)
    setMode(s,'水平单轴')
    s.steps=makeSteps(s,false)
    X.gear=null
    expect(motionEntryGuide(s).all).toHaveLength(0)
  })
  it('汇川中惯量型号和抱闸版本独立，按型号补齐仅包含空值',()=>{
    const m=copy(catalog.find(p=>p.model==='MS1H4-40B30CB-A334R')!)
    expect(m.params).toMatchObject({flange:60,shaft:14,brake:1.5})
    m.params.brake=0
    m.params.mass=2.53
    delete m.params.shaft
    delete m.params.flange
    expect(missingPresetValues(m,catalog)?.keys.sort()).toEqual(['flange','shaft'])
    const historical={...m,brand:'西门子',model:'1FL6034 · 带抱闸'}
    expect(missingPresetValues(historical,catalog)).toBeUndefined()
    expect(missingPresetValues({...m,model:'MS1H4-40B30CB'},catalog)).toBeUndefined()
    m.brand='自定义品牌'
    expect(missingPresetValues(m,catalog)).toBeUndefined()
  })
})
