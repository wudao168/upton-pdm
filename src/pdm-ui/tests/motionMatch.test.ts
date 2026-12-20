import { describe, expect, it } from 'vitest'
import { catalog, demo, type Product } from '../src/designTools/motionCatalog'
import { copy, newMotion } from '../src/designTools/motion'
import { analyze, recommend } from '../src/designTools/motionSizing'

function custom(i: number, model: string): Product {
  return { ...copy(demo[i]), brand: '测试库', model }
}

describe('运动选型搜索', () => {
  it('双列 XYZ 汇川目录校验前三名、同分顺序及末端质量传递', () => {
    const standard = newMotion()
    const stress = copy(standard)
    stress.profile = 'S 曲线'
    stress.steps = Array.from({ length: 60 }, (_, i) => copy(standard.steps[i % standard.steps.length]))
    // 两个水平轴均为直连，同分时依次比较清单顺序。升降轴使用带抱闸款。
    const horizontal = (stroke: number) =>
      ['MS1H3-85B15CB-A331R', 'MS1H3-85B15CB-A334R', 'MS1H3-85B15CD-A331R']
        .map(model => ['HM040B S · ' + stroke + ' mm', undefined, model, 4000850])
    const expected = [
      horizontal(1000), horizontal(600),
      [200, 400, 600].map(stroke =>
        ['HM040S S · 导程 10 · ' + stroke + ' mm', undefined, 'MS1H4-20B30CB-A334R', 5000200]),
    ]
    for (const s of [standard, stress]) {
      const start = performance.now()
      const choices = recommend(s)
      const elapsed = Math.round(performance.now() - start)
      console.log(s.mode, s.profile, s.steps.length, '步', catalog.length, '个规格', elapsed, 'ms')
      expect(choices.map(group => group.map(o =>
        [o.choice.actuator.model, o.choice.gear?.model, o.choice.motor.model, o.score]))).toEqual(expected)
      expect(choices[2].every(o=>o.result.checks.some(c=>c.label==='丝杠轴身校核'&&c.state==='待核实'))).toBe(true)
      expect(choices.flat().every(o => o.result.verdict !== '超限')).toBe(true)
    }
  }, 30000)

  it('已有方案跳过搜索，指定直连和锁定部件禁止替换，超限时保留空组', () => {
    const s = newMotion(false)
    const a = s.axes.X
    s.method = '已有方案校核'
    expect(recommend(s)).toEqual([])
    s.method = '指定选型'
    s.maxInertia = 100
    a.lockActuator = a.lockMotor = a.lockGear = true
    a.gear = null
    const original = copy(s)
    const [result] = recommend(s)
    expect(result).toHaveLength(1)
    expect(result[0].choice).toEqual({ motor: a.motor, actuator: a.actuator, gear: null })
    expect(s).toEqual(original)
    a.motor.params.peak = .001
    expect(recommend(s)).toEqual([[]])
  })

  it('优先保留已有同名型号的手工参数，未核实规格可参与候选', () => {
    const s = newMotion(false)
    s.method = '指定选型'
    const a = s.axes.X
    a.lockActuator = a.lockGear = true
    a.motor = custom(1, '自定义伺服')
    const duplicate = copy(a.motor)
    duplicate.params.peak = .001
    const list = recommend(s, [duplicate, custom(2, '其他伺服')])[0]
    expect(list[0].choice.motor).toEqual(a.motor)
    expect(list.filter(o => o.choice.motor.model === a.motor.model)).toHaveLength(1)
    a.lockMotor = true
    delete a.motor.params.inertia
    const [option] = recommend(s)[0]
    expect(option.result.verdict).toBe('待核实')
    expect(option.choice.motor.params.inertia).toBeUndefined()
  })

  it.each(['水平单轴', '倾斜单轴'] as const)('%s 自建规格与逐项校核结果一致', mode => {
    const s = newMotion(false)
    s.method = '指定选型'
    s.mode = mode
    const a = s.axes.X
    a.lockGear = a.lockActuator = true
    a.external = mode === '倾斜单轴' ? 12 : 0
    const motors = [custom(1, '甲'), custom(0, '乙'), custom(0, '丙'), custom(1, '丁'), custom(1, '戊')]
    delete motors[0].params.regen
    motors[1].params.peak = .0001
    motors[2].params.rpm = 1
    const expected = [...motors, ...catalog.filter(p => p.kind === 'motor')].flatMap(motor => {
      const trial = copy(s)
      trial.axes.X.motor = motor
      const r = analyze(trial).byAxis.X
      return r.verdict === '超限' ? [] : [{ model: motor.model, score:
        r.checks.filter(c => c.state === '待核实').length * 1e6 + motor.params.power! + 1 }]
    }).sort((x, y) => x.score - y.score).slice(0, 3)
    expect(recommend(s, motors)[0].map(o => ({ model: o.choice.motor.model, score: o.score }))).toEqual(expected)
  })
})
