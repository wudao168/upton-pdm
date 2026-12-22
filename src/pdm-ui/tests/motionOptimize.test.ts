import { describe, expect, it } from 'vitest'
import { copy, demoUnit, isLimitFailure, makeSteps, setMode } from '../src/designTools/motion'
import { catalog } from '../src/designTools/motionCatalog'
import { optimizeMotion } from '../src/designTools/motionOptimize'
import { analyze } from '../src/designTools/motionSizing'
import { motionRisks } from '../src/designTools/motionRisk'
import { adviseAxes,applyAdvice,axisControls,newVerification } from '../src/designTools/motionVerification'
import { compareGearRatios } from '../src/designTools/motionGearRatio'
import { motionRequirements } from '../src/designTools/motionRequirements'
import { ratedSpeedVerification } from './motionFixtures'

describe('工况优化', () => {
  it('仅预览，按样本限速调整 X 轴，保留动作和其余轴参数', () => {
    const s = ratedSpeedVerification(), original = copy(s)
    const option = optimizeMotion(s)
    expect(s).toEqual(original)
    expect(option.beforeIssues).toMatchObject([{ axis:'X', label:'丝杠许用转速', reference:true }])
    expect(option.issues).toEqual([])
    expect(option.changes.map(c => c.axis)).toEqual(['X'])
    const [change] = option.changes
    expect(change.after.speed).toBeCloseTo(435.3233, 3)
    expect(change.after.accel).toBe(change.before.accel)
    expect(option.cycle).toBeGreaterThan(option.beforeCycle)
    expect(option.cycle).toBeLessThan(s.target)
    expect(option.deadline).toBeUndefined()
    Object.assign(s.axes.X, change.after)
    const full = analyze(s)
    expect(full.samples.length).toBeGreaterThan(0)
    expect(full.cycle).toBe(option.cycle)
    expect(s.steps).toEqual(original.steps)
    expect(s.axes.X.actuator).toEqual(original.axes.X.actuator)
    expect(optimizeMotion(s).changes).toEqual([])
  })

  it('节拍偏长时试算提速，优先清除已知超限并在现有目标内少改动', () => {
    const s = ratedSpeedVerification()
    s.target = 8
    s.axes.X.actuator.params.rpm = 2700
    const option = optimizeMotion(s)
    expect(option.beforeIssues.some(i => !i.reference && i.axis === 'X')).toBe(true)
    expect(option.issues).toEqual([])
    expect(option.cycle).toBeLessThanOrEqual(s.target)
    expect(option.cycle).toBeGreaterThan(7.5)
    for (const {axis,after} of option.changes) Object.assign(s.axes[axis],after)
    expect(analyze(s).verdict).not.toBe('超限')
    expect(s.axes.X.actuator.params.rpm).toBe(2700)
  })

  it('等待时间长于目标时保留超时，缺驱动限值的轴只降载', () => {
    const s = ratedSpeedVerification()
    setMode(s,'水平单轴')
    s.steps = makeSteps(s,false)
    s.steps[0].wait = 20
    s.target = 6
    const a = s.axes.X
    delete a.motor.params.rpm
    delete a.motor.params.peak
    const option = optimizeMotion(s)
    expect(option.target).toBe(6)
    expect(option.cycle).toBeGreaterThan(20)
    expect(option.changes[0].after.speed).toBeLessThan(a.speed)
    expect(option.changes[0].after.accel).toBeLessThanOrEqual(a.accel)
    expect(s.steps[0].wait).toBe(20)
    expect(option.deadline?.wait).toBeGreaterThanOrEqual(20)
    expect(option.deadline?.axes).toEqual([])
    expect(option.deadline?.message).toContain('已占满目标节拍')
  })

  it('节拍仍超标时识别限制动作的轴及其输入和输出限速，给出分开的部件初筛条件', () => {
    const s = newVerification()
    setMode(s,'水平单轴')
    s.steps = makeSteps(s,false)
    s.axes.X.gear = demoUnit('gear')
    s.target = 2.8
    const original=copy(s)
    const option=optimizeMotion(s)
    const axis=option.deadline?.axes[0]!
    expect(option.cycle).toBeGreaterThan(s.target)
    expect(axis).toMatchObject({axis:'X',critical:2,step:'负载去程',budget:1.2})
    expect(axis.limits.join('／')).toContain('减速机输入转速 6000 rpm')
    expect(axis.limits.join('／')).toContain('丝杠许用转速 2611.94 rpm')
    expect(axis.suggestions).toMatchObject([
      {label:'减速比',value:expect.stringContaining('≤ 1.241∶1'),detail:expect.stringContaining('已选传动')},
      {label:'电机需求（每台）',value:expect.stringContaining('峰值扭矩 ≥'),detail:expect.stringContaining('输出侧限速')},
    ])
    expect(s).toEqual(original)
  })

  it('并行动作区分当前瓶颈轴和达到目标后需跟上速度的轴', () => {
    const s=newVerification()
    setMode(s,'XY 两轴')
    s.steps=makeSteps(s,false)
    s.target=3
    const deadline=optimizeMotion(s).deadline!
    expect(deadline.axes.map(a=>[a.axis,a.critical])).toEqual([['X',2],['Y',0]])
    expect(deadline.axes.every(a=>a.duration>a.budget)).toBe(true)
  })

  it('试算减速比和电机时固定丝杠，应用后重算与预览一致', () => {
    const s=newVerification()
    setMode(s,'水平单轴')
    s.steps=makeSteps(s,false)
    s.target=2.8
    s.payload=40
    const x=s.axes.X
    x.gear=demoUnit('gear')
    x.gear.params.ratio=5
    x.motor=copy(catalog.find(p=>p.kind==='motor'&&p.model==='MS1H1-05B30CB-A330R')!)
    x.actuator.params.lead=25
    x.actuator.params.rpm=3000
    x.actuator.params.dynamic=12345
    const original=copy(s)
    const result=optimizeMotion(s)
    const c=result.combination!
    expect(result.cycle).toBeGreaterThan(s.target)
    expect(c.cycle).toBeCloseTo(s.target,8)
    expect(c.issues).toEqual([])
    expect(c.axes.map(a=>a.axis)).toEqual(['X'])
    const [row]=c.axes
    expect(row.after.gear?.params.ratio).toBeLessThan(5)
    expect(row.after).not.toHaveProperty('actuator')
    expect(row.after.motor?.model).not.toBe(x.motor.model)
    expect(row.after.motor).toEqual(catalog.find(p=>p.model===row.after.motor?.model))
    expect(c.review.map(row=>row.axis)).toEqual(['X'])
    expect(c.review[0].checks).toContainEqual(expect.objectContaining({
      label:'丝杠临界转速',value:expect.stringMatching(/参考 .* rpm/),source:'丝杠轴身估算',
    }))
    expect(c.assumptions.join('；')).toContain('供电')
    expect(s).toEqual(original)
    Object.assign(s.axes.X,copy(row.after))
    const applied=analyze(s)
    expect(s.axes.X.actuator).toEqual(original.axes.X.actuator)
    expect(applied.cycle).toBe(c.cycle)
    expect(c.review[0].checks.map(check=>check.label)).toEqual(applied.byAxis.X.checks
      .filter(check=>check.state==='待核实').map(check=>check.label))
    expect(c.pending).toBe(c.review[0].checks.length)
    expect(s.axes.Y).toEqual(original.axes.Y)
    expect(s.axes.Z).toEqual(original.axes.Z)
    expect(s.steps).toEqual(original.steps)
    s.target=c.cycle-1e-10
    const roundoff=analyze(s)
    expect(roundoff.verdict).not.toBe('超限')
    expect(motionRisks(s,roundoff).some(item=>item.label==='整机节拍')).toBe(false)
    s.target=c.cycle-.001
    expect(analyze(s).verdict).toBe('超限')
  })

  it('固定传动限制节拍时仍显示差距，丝杠和同步带都不会被组合替换', () => {
    const s=newVerification()
    setMode(s,'水平单轴')
    s.steps=makeSteps(s,false)
    s.target=1
    const x=s.axes.X
    for(const kind of ['screw','belt'] as const){
      x.kind=kind
      x.actuator=demoUnit(kind)
      if(kind==='screw')x.actuator.params.rpm=1500
      const selected=copy(x.actuator)
      const combination=optimizeMotion(s).combination!
      if(kind==='screw')expect(combination.cycle).toBeGreaterThan(s.target)
      for(const row of combination.axes){
        expect(row.after).not.toHaveProperty('actuator')
        Object.assign(s.axes[row.axis],row.after)
      }
      expect(x.actuator).toEqual(selected)
    }
  })

  it('无法达到目标的组合保留实际节拍及对应轴的超限需求和限值', () => {
    const s=newVerification()
    s.target=1
    const c=optimizeMotion(s).combination!
    expect(c.cycle).toBeGreaterThan(s.target)
    expect(c.issues).toContainEqual(expect.objectContaining({
      axis:'X',reference:false,label:'电机峰值扭矩',need:expect.stringContaining('N·m'),limit:expect.stringContaining('N·m'),
    }))
    expect(c.review.map(row=>row.axis)).toEqual(['X','Y','Z'])
    for (const {axis,after} of c.axes) Object.assign(s.axes[axis],after)
    const final=analyze(s)
    for (const row of c.review) expect(row.checks.map(check=>check.label)).toEqual(final.byAxis[row.axis].checks
      .filter(check=>check.state!=='满足'&&!isLimitFailure(check)).map(check=>check.label))
    expect(c.issues).toContainEqual(expect.objectContaining({label:'丝杠轴向承载力',reference:true}))
  })
})

describe('留空减速比试算',()=>{
  it('保持原电机、已选丝杠和动作，按相同手动工况比较电机需求及已知限值',()=>{
    const study=newVerification()
    setMode(study,'水平单轴')
    study.steps=makeSteps(study,false)
    study.target=10
    study.axes.X.gear={...demoUnit('gear'),params:{}}
    study.axes.X.motor.params.rpm=2700
    const before=copy(study), controls=axisControls(false)
    const view=compareGearRatios({study,controls})
    expect(view.axes.map(row=>row.axis)).toEqual(['X'])
    const rows=view.axes[0].rows
    expect(rows.map(row=>row.ratio)).toEqual([3,5,7,10,15])
    for(const {ratio,performance} of rows){
      const actual=copy(study)
      actual.axes.X.gear!.params.ratio=ratio
      const result=analyze(actual)
      const [motor]=motionRequirements(actual,result,'X')
      const value=(label:string)=>motor.items.find(item=>item.label===label)!.value
      expect(performance).toMatchObject({
        cycle:result.cycle,peak:value('峰值扭矩'),rated:value('额定扭矩'),
        rpm:value('最高转速'),power:value('额定功率参考'),state:'已知限值超限',
      })
      expect(performance?.details.some(detail=>detail.includes('最高转速超限'))).toBe(true)
    }
    expect(study).toEqual(before)
  })

  it('跨轴按对照速比计算整机节拍，确认一轴后沿用其速比重算另一轴',()=>{
    const study=newVerification()
    setMode(study,'XY 两轴')
    study.steps=makeSteps(study,false)
    study.axes.X.gear={...demoUnit('gear'),params:{}}
    study.axes.Y.kind='belt'
    study.axes.Y.actuator={...demoUnit('belt'),params:{pitch:5,teeth:24,carriage:1}}
    study.axes.Y.gear={...demoUnit('gear'),params:{}}
    const controls=axisControls()
    const comparison=compareGearRatios({study,controls})
    expect(comparison.axes.map(row=>row.axis)).toEqual(['X','Y'])
    expect(comparison.axes[0].rows.find(row=>row.ratio===5)?.performance?.cycle)
      .toBe(comparison.axes[1].rows.find(row=>row.ratio===5)?.performance?.cycle)
    study.axes.X.gear.params.ratio=3
    const [other]=compareGearRatios({study,controls}).axes
    expect(other.axis).toBe('Y')
    const [candidate]=other.rows
    const verified=copy(study)
    verified.axes.Y.gear!.params.ratio=candidate.ratio
    applyAdvice(verified,adviseAxes(verified,controls))
    expect(candidate.performance?.cycle).toBe(analyze(verified).cycle)
    expect(study.axes.Y.actuator.params).toEqual({pitch:5,teeth:24,carriage:1})
  })
})
