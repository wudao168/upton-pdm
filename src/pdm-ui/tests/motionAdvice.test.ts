import { describe, expect, it } from 'vitest'
import { copy, newMotion, profiles, ramp, type AxisInput } from '../src/designTools/motion'
import { motionAdvice } from '../src/designTools/motionAdvice'
import { catalog } from '../src/designTools/motionCatalog'
import { fullStrokeTime, motionFromTime } from '../src/designTools/motionTime'
import { analyze } from '../src/designTools/motionSizing'

function belt(): AxisInput {
  const a = newMotion(false).axes.X
  a.stroke = 900
  Object.assign(a.motor.params, { ratedRpm: 3000, rpm: 6000 })
  Object.assign(a.gear!.params, { ratio: 5, rpm: 6000 })
  Object.assign(a.actuator.params, { pitch: 5, teeth: 24, lead: 200, speed: 3000, rpm: 1500, accel: 20 })
  return a
}

describe('运动速度和加减速度建议', () => {
  for (const profile of profiles) {
    const smooth = profile === 'S 曲线'
    const factor = smooth ? Math.PI / 2 : 1

    it(profile + ' 自动模式按带轮节距和齿数计算，三段等时且不改原始参数', () => {
      const a = belt(), before = copy(a)
      const result = motionAdvice(a, profile)
      expect(result.error).toBeUndefined()
      expect(result.values?.speed).toBe(1200)
      expect(result.values?.accel).toBeCloseTo(3.2 * factor, 10)
      expect(result.values?.decel).toBe(result.values?.accel)
      expect(result.time).toBeCloseTo(1.125, 10)
      const r = ramp({ ...a, ...result.values }, 0, a.stroke, smooth)
      expect(r.t1).toBeCloseTo(r.flat, 10)
      expect(r.t2).toBeCloseTo(r.flat, 10)
      expect(a).toEqual(before)
    })

    it(profile + ' 目标单程时间优先，超限由校核结果如实反馈', () => {
      const s = newMotion(false)
      s.profile = profile
      const a = s.axes.X = belt()
      a.actuator.params.speed = 500
      a.actuator.params.accel = 1
      const result = motionAdvice(a, profile, { time: .45 })
      expect(result.values).toEqual(motionFromTime(900, profile, .45).values)
      expect(result.time).toBeCloseTo(.45, 10)
      expect(result.note).toContain('未按部件上限降速')
      Object.assign(a, result.values)
      const exceeded = analyze(s).byAxis.X.checks.filter(c => c.state === '超限').map(c => c.label)
      expect(exceeded).toContain('最高转速')
      expect(exceeded).not.toContain('线速度')
      expect(exceeded).not.toContain('峰值加速度')
    })

    it(profile + ' 无时间目标时旧电缸额定速度和加速度不限制三段等时建议', () => {
      const a = belt()
      a.actuator.params.accel = .8
      const result = motionAdvice(a, profile, { time: null })
      expect(result.values?.speed).toBe(1200)
      expect(result.values?.accel).toBeCloseTo(3.2 * factor, 10)
      expect(result.values?.decel).toBe(result.values?.accel)
      expect(result.note).toContain('三段等时')
    })

    it(profile + ' 手填速度与单程时间同时给定，区分可达、未达速度及时间不足', () => {
      const a = belt()
      a.speed = 900
      const suggest = (time: number) => motionAdvice(a, profile, { time, autoSpeed: false })
      const result = suggest(1.6)
      expect(result.values?.speed).toBe(900)
      expect(result.values?.accel).toBeCloseTo(1.5 * factor, 10)
      expect(result.time).toBeCloseTo(1.6, 10)
      const slow = suggest(3)
      expect(slow.values?.speed).toBe(900)
      expect(slow.time).toBeCloseTo(3, 10)
      expect(slow.note).toContain('600 mm/s')
      expect(suggest(1).error).toContain('速度不足')
      expect(suggest(.8).values).toBeUndefined()
    })

    it(profile + ' 手动加减速度不对称时反算速度与正算一致，兼顾三角形运动边界', () => {
      const a = belt()
      a.accel = 1.5
      a.decel = .75
      const suggest = (time?: number) => motionAdvice(a, profile, { time, autoAccel: false })
      const automatic = suggest()
      const triangular = ramp({ ...a, speed: 1200 }, 0, a.stroke, smooth)
      expect(automatic.values).toEqual({ speed: triangular.v, accel: 1.5, decel: .75 })
      expect(automatic.note).toContain('短行程')
      expect(suggest(triangular.duration).time).toBeCloseTo(triangular.duration, 9)
      expect(suggest(triangular.duration * .9).error).toContain('至少')
      const target = suggest(2.7)
      expect(target.values).toMatchObject({ accel: 1.5, decel: .75 })
      expect(fullStrokeTime({ ...a, ...target.values }, profile)).toBeCloseTo(2.7, 10)
    })
  }

  it('没有额定转速时明确参考值，允许改动，额定转速有值时优先使用', () => {
    const a = newMotion().axes.Z
    a.gear = null
    a.actuator.params.lead = 10
    delete a.motor.params.ratedRpm
    const fallback = motionAdvice(a, '梯形')
    expect(fallback.note).toContain('参考转速 3000 rpm')
    expect(fallback.values?.speed).toBe(500)
    expect(motionAdvice(a, '梯形', { referenceRpm: 1800 }).values?.speed).toBe(300)
    expect(motionAdvice(a, '梯形', { referenceRpm: 0 }).values).toBeUndefined()
    a.motor.params.ratedRpm = 2400
    expect(motionAdvice(a, '梯形', { referenceRpm: 1800 }).values?.speed).toBe(400)
  })

  it('按电机、减速机输入端及丝杠许用转速取低值', () => {
    const a = belt()
    a.motor.params.rpm = 1000
    expect(motionAdvice(a, '梯形').values?.speed).toBe(400)
    a.gear!.params.rpm = 900
    expect(motionAdvice(a, '梯形').values?.speed).toBe(360)
    const screw = newMotion().axes.Z
    screw.actuator.params.rpm = 1800
    expect(motionAdvice(screw, '梯形').values?.speed).toBe(300)
  })

  it.each(['上银', 'Festo'])('%s 带式目录及仅保留节距和每转位移的旧记录计算一致', brand => {
    const products = catalog.filter(p => p.brand === brand && p.kind === 'belt')
    expect(products.length).toBeGreaterThan(0)
    for (const product of products) {
      const a = belt()
      a.actuator = copy(product)
      a.stroke = product.params.stroke!
      const current = motionAdvice(a, '梯形')
      expect(current.values).toBeDefined()
      delete a.actuator.params.teeth
      expect(motionAdvice(a, '梯形').values).toEqual(current.values)
      delete a.actuator.params.lead
      expect(motionAdvice(a, '梯形').values).toBeUndefined()
    }
  })

  it('手动速度不被旧电缸限值截断，全手动只正算', () => {
    const a = belt()
    a.speed = 2000
    a.actuator.params.accel = 1
    const auto = motionAdvice(a, '梯形', { autoSpeed: false })
    expect(auto.values).toEqual({ speed: 2000, accel: expect.closeTo(80 / 9), decel: expect.closeTo(80 / 9) })
    const manual = motionAdvice(a, '梯形', { autoSpeed: false, autoAccel: false, time: 2 })
    expect(manual.values).toEqual({ speed: 2000, accel: a.accel, decel: a.decel })
    expect(manual.note).toContain('与目标')
  })

  it('行程及已填传动参数不合法时不把零当缺失，也不使用过期的每转位移', () => {
    for (const time of [0, -1, NaN, Infinity, 86401]) {
      expect(motionAdvice(belt(), '梯形', { time }).error).toContain('单程时间')
    }
    const mutations: ((a: AxisInput) => void)[] = [
      a => { a.stroke = 0 }, a => { a.motor.params.ratedRpm = 0 }, a => { a.gear!.params.ratio = .5 },
      a => { delete a.gear!.params.ratio }, a => { a.gear!.params.rpm = 0 },
      a => { a.actuator.params.teeth = 1.5 }, a => { delete a.actuator.params.pitch },
    ]
    for (const mutate of mutations) {
      const a = belt()
      mutate(a)
      const result = motionAdvice(a, '梯形')
      expect(result.error).toMatch(/[一-龥]/)
      expect(result.values).toBeUndefined()
    }
    const a = belt()
    a.accel = a.speed = 0
    expect(motionAdvice(a, '梯形', { autoSpeed: false }).values).toBeUndefined()
    expect(motionAdvice(a, '梯形', { autoAccel: false }).values).toBeUndefined()
    expect(motionAdvice(a, '梯形').values).toBeDefined()
  })
})
