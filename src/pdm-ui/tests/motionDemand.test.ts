import { describe, expect, it } from 'vitest'
import { geometryKey, mechanism } from '../src/components/motionMechanism'
import {
  activeAxes, allAxes, copy, makeSteps, methods, modes, newMotion, profiles, sampleMotion, setMode,
  startOf, unrestrictedBrands, validate, type MotionStudy,
} from '../src/designTools/motion'
import {
  assumedUnit, calculationLabel, calculationModes, demandError, demandFields, demandNotes,
  geometryHint, isDemand, newDemand, restoreMotion, transmissionText,
} from '../src/designTools/motionDemand'
import { analyze, components, leadOf, studyResult } from '../src/designTools/motionSizing'

describe('按工况计算运动需求', () => {
  it.each([false, true])('新建方案只保留传动假设，不预选型号或填入额定值（示例 %s）', example => {
    const s = newDemand(example)
    expect(isDemand(s)).toBe(true)
    expect(calculationLabel(s)).toBe('需求计算')
    expect(demandError(s)).toBe('')
    expect(s.revision).toBe(1)
    for (const k of allAxes) {
      const a = s.axes[k]
      for (const { product } of components(a)) {
        expect(product.brand).not.toBe('教学示例')
        for (const key of ['rated', 'peak', 'power', 'cost', 'force', 'load', 'stroke', 'rpm'])
          expect(product.params).not.toHaveProperty(key)
      }
      expect(demandFields(a).every(({ p, field, optional }) => optional ? field === 'shaft' && p.params[field] == null : Number.isFinite(p.params[field]))).toBe(true)
    }
    const snapshot = copy(s)
    const result = analyze(s)
    expect(result.cost).toBeNull()
    expect(s).toEqual(snapshot)
    expect(restoreMotion(snapshot)).toEqual(s)
  })

  it.each(methods)('旧版%s记录按原部件复开，保留自定义数据和数值结果', method => {
    const s = newMotion()
    s.method = method
    s.axes.X.motor.brand = '原厂'
    s.axes.X.motor.model = '历史实物'
    s.axes.X.motor.params.rated = 7.5
    const old = copy(s)
    Reflect.deleteProperty(old, 'autoBrands')
    const restored = restoreMotion(old)
    expect(isDemand(restored)).toBe(false)
    expect(calculationLabel(restored)).toBe('已有方案校核')
    expect(restored.autoBrands).toEqual(unrestrictedBrands())
    expect(restored.axes).toEqual(s.axes)
    expect(restored.steps).toEqual(s.steps)
    expect(analyze(restored).byAxis.X.peak).toBeCloseTo(analyze(s).byAxis.X.peak, 10)
  })

  it('需求与手工校核分开保存修改，切换不更改动作或目标节拍', () => {
    const s = newDemand(false), x = s.axes.X, selection = calculationModes()
    const { steps, target } = copy(s)
    x.actuator.params.teeth = 26
    selection.change(s, false)
    expect(isDemand(s)).toBe(false)
    expect(x.actuator.params.teeth).toBe(26)
    for (const { product } of components(x)) {
      expect(product.brand).toBe('')
      expect(product.model).toBe('')
      product.brand = '手动录入'
      product.model = product.kind
    }
    x.motor.params.peak = 38
    x.actuator.params.teeth = 42
    expect(() => validate(s)).not.toThrow()
    selection.change(s, true)
    expect(x.actuator.params.teeth).toBe(26)
    expect(x.motor.params.peak).toBeUndefined()
    selection.change(s, false)
    expect(x.actuator.params.teeth).toBe(42)
    expect(x.motor.params.peak).toBe(38)
    expect(s.steps).toEqual(steps)
    expect(s.target).toBe(target)
  })

  it('隐藏手工录入的轴不阻止当前轴计算，重新启用时保留原部件', () => {
    const s = newDemand(), m = calculationModes()
    m.change(s, false)
    s.axes.Y.motor.model = '未完成的输入'
    setMode(s, '水平单轴')
    s.steps = makeSteps(s, false)
    m.change(s, false)
    for (const { product } of components(s.axes.X)) {
      product.brand = '手动录入'
      product.model = product.kind
    }
    expect(studyResult(s).error).toBe('')
    setMode(s, 'XYZ 三轴')
    m.change(s, false)
    expect(s.axes.Y.motor.model).toBe('未完成的输入')
    expect(s.axes.Y.motor.brand).toBe('')
  })

  it('临时隐藏传动参数未填完的轴时能计算和复开，重新启用后恢复原输入并提示修正', () => {
    const s = newDemand(), y = s.axes.Y, m = calculationModes()
    y.kind = 'screw'
    y.actuator = assumedUnit('screw')
    y.actuator.params.lead = 15
    delete y.actuator.params.efficiency
    expect(demandError(s)).toContain('Y 轴')
    setMode(s, '水平单轴')
    s.steps = makeSteps(s, false)
    m.change(s, true)
    expect(demandError(s)).toBe('')
    expect(studyResult(s).error).toBe('')
    expect(restoreMotion(copy(s))).toEqual(s)
    setMode(s, 'XZ 两轴')
    m.change(s, true)
    setMode(s, 'XYZ 三轴')
    m.change(s, true)
    expect(y.kind).toBe('screw')
    expect(leadOf(y)).toBe(15)
    expect(demandError(s)).toContain('Y 轴')
    y.actuator.params.efficiency = .9
    expect(demandError(s)).toBe('')
    expect(studyResult(s).error).toBe('')
  })

  it('旧方案转为需求试算时沿用已知传动参数，补齐缺项，不改原有部件', () => {
    const s = restoreMotion(newMotion()), x = s.axes.X, m = calculationModes()
    x.actuator.params.teeth = 22
    delete x.actuator.params.accuracy
    const original = copy(x)
    m.change(s, true)
    expect(demandError(s)).toBe('')
    expect(x.actuator.params.teeth).toBe(22)
    expect(x.actuator.params.accuracy).toBeUndefined()
    expect(x.motor.params.peak).toBeUndefined()
    x.kind = 'screw'
    x.actuator = assumedUnit('screw')
    x.actuator.params.lead = 17
    m.change(s, false)
    expect(x).toEqual(original)
    m.change(s, true)
    expect(x.kind).toBe('screw')
    expect(leadOf(x)).toBe(17)
  })

  it('切换直连和减速机后，几何提示向上取整，恢复本轴原有减速比', () => {
    const s = newDemand(), x = s.axes.X, m = calculationModes()
    x.speed = 1001
    x.motor.params.ratedRpm = 3000
    x.gear!.params.ratio = 4
    x.actuator.params.pitch = 5
    expect(geometryHint(x)).toContain('17 齿')
    expect(transmissionText(x)).toContain('4∶1')
    m.toggleGear(s, 'X')
    expect(x.gear).toBeNull()
    expect(transmissionText(x)).toContain('直连')
    expect(geometryHint(x)).toContain('5 齿')
    expect(demandFields(x).some(f => f.field === 'ratio')).toBe(false)
    m.toggleGear(s, 'X')
    expect(x.gear?.params.ratio).toBe(4)
    expect(geometryHint(x)).toContain('17 齿')
    const z = s.axes.Z
    z.speed = 123.456
    z.motor.params.ratedRpm = 3000
    expect(geometryHint(z)).toContain('2.47 mm')
    expect(leadOf(z)).toBe(z.actuator.params.lead)
  })

  it('切换丝杠后仅使用导程，切回同步带按齿距和齿数计算', () => {
    const s = newDemand(false), x = s.axes.X
    for (const kind of ['screw', 'belt'] as const) {
      x.kind = kind
      x.actuator = assumedUnit(kind)
      const fields = demandFields(x).map(f => f.field)
      if (kind === 'screw') {
        expect(fields).toContain('lead')
        expect(fields).not.toContain('pitch')
        x.actuator.params.lead = 16
        expect(leadOf(x)).toBe(16)
      } else {
        expect(fields).not.toContain('lead')
        Object.assign(x.actuator.params, { pitch: 8, teeth: 22 })
        expect(leadOf(x)).toBe(176)
      }
      expect(demandError(s)).toBe('')
      expect(studyResult(s).error).toBe('')
    }
  })

  it('必填传动输入缺失时均有提示，修正后恢复计算', () => {
    const s = newDemand()
    for (const axis of activeAxes(s)) {
      for (const { p, field, optional } of demandFields(s.axes[axis])) {
        if (optional) continue
        const original = p.params[field]!
        delete p.params[field]
        expect(demandError(s)).toContain(axis + ' 轴')
        p.params[field] = original
        expect(demandError(s)).toBe('')
      }
    }
    const x = s.axes.X
    x.actuator.params.teeth = 2.5
    expect(demandError(s)).toContain('整数')
    x.actuator.params.teeth = 24
    x.actuator.params.mass = x.actuator.params.carriage! / 2
    expect(demandError(s)).toContain('滑台')
    x.actuator.params.mass = x.actuator.params.carriage!
    x.gear!.params.ratio = .5
    expect(demandError(s)).toContain('减速比')
    x.gear!.params.ratio = 1
    x.gear!.params.efficiency = 1.01
    expect(demandError(s)).toContain('效率')
    x.gear!.params.efficiency = 1
    expect(demandError(s)).toBe('')
    expect(studyResult(s).error).toBe('')
  })

  it('无效传动数据不输出误导性的传动尺寸，改回有效输入后恢复提示', () => {
    for (const value of [0, -1, NaN, Infinity]) {
      const x = newDemand(false).axes.X
      x.motor.params.ratedRpm = value
      expect(geometryHint(x)).toBe('')
      x.motor.params.ratedRpm = 3000
      x.gear!.params.ratio = value
      expect(geometryHint(x)).toBe('')
      x.gear!.params.ratio = 5
      x.actuator.params.pitch = value
      expect(geometryHint(x)).toBe('')
      x.actuator.params.pitch = 5
      expect(geometryHint(x)).toContain('24 齿')
    }
  })

  it('没有额定型号时也能生成三维机构并更新位姿，传动规格变化后重建', () => {
    const s = newDemand(), model = mechanism(s)
    try {
      const position = startOf(s)
      model.pose(position, false)
      expect(model.bounds.isEmpty()).toBe(false)
      expect(model.root.getObjectByName('Z-payload')).toBeDefined()
      model.pose({ ...position, X: s.axes.X.stroke, Z: 0 }, true)
      model.root.traverse(part => expect(part.matrixWorld.elements.every(Number.isFinite)).toBe(true))
      const key = geometryKey(s)
      s.axes.X.actuator.params.teeth = 28
      expect(geometryKey(s)).not.toEqual(key)
    } finally { model.dispose() }
  })

  it('对假设转速、转子惯量不足和未运动轴分别提示', () => {
    const s = newDemand()
    Object.assign(s.axes.X.motor.params, { ratedRpm: 100, inertia: 1e-9 })
    for (const step of s.steps) step.target.Y = 0
    const text = demandNotes(s, analyze(s)).join(' ')
    for (const issue of ['转速超过', '转子惯量', 'Y 轴未设置位移']) expect(text).toContain(issue)
  })

  it.each(modes)('%s 的两种速度曲线都能生成有限的三轴仿真数据', mode => {
    const s: MotionStudy = newDemand()
    setMode(s, mode)
    s.steps = makeSteps(s, true)
    for (const profile of profiles) {
      s.profile = profile
      const r = analyze(s)
      expect(r.axes).toEqual(activeAxes(s))
      expect(r.cycle).toBeGreaterThan(0)
      const last = sampleMotion(r, r.cycle)
      for (const k of r.axes) {
        expect(last.axes[k].position).toBeCloseTo(startOf(s)[k])
        expect(last.axes[k].speed).toBe(0)
        expect(r.samples.every(f => Object.values(f.axes[k]).every(Number.isFinite))).toBe(true)
      }
    }
  })
})
