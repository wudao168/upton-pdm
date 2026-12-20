import { describe, expect, it } from 'vitest'
import { copy, newMotion, type AutoBrands, type UnitKey } from '../src/designTools/motion'
import { catalog, demo, type Product } from '../src/designTools/motionCatalog'
import { autoBrandSummary, availableBrands } from '../src/designTools/motionFields'
import { analyze, recommend } from '../src/designTools/motionSizing'

const unlimited = { motor: '', gear: '', actuator: '' }
const selected = { motor: '汇川', gear: '精锐', actuator: '上银' }
const personal = { motor: '个人电机', gear: '个人减速机', actuator: '个人模组' }
const unitKeys: UnitKey[] = ['motor', 'gear', 'actuator']

function custom(i: number, brand: string): Product {
  return { ...copy(demo[i]), brand, model: '个人规格 ' + i }
}

function checkGroup(group: ReturnType<typeof recommend>[number], scope: AutoBrands) {
  expect(group.length).toBeGreaterThan(0)
  expect(group.length).toBeLessThanOrEqual(3)
  for (const option of group) {
    expect(option.result.verdict).not.toBe('超限')
    for (const key of unitKeys) {
      if (scope[key]) expect(option.choice[key]?.brand).toBe(scope[key])
    }
  }
}

describe('自动选型品牌范围', () => {
  it('锋桦和云雀可独立指定并组合匹配，保留实际传动类型和缺参数提示', () => {
    const s = newMotion()
    const active = Object.values(s.axes)
    expect(availableBrands(s, [], 'gear', active)).toContain('锋桦')
    expect(availableBrands(s, [], 'motor', active)).not.toContain('锋桦')
    for (const axis of active) {
      expect(availableBrands(s, [], 'actuator', [axis])).toEqual(expect.arrayContaining(['舍勒', '云雀']))
    }
    s.autoBrands.gear = '锋桦'
    recommend(s).forEach(group => checkGroup(group, s.autoBrands))
    s.autoBrands.actuator = '云雀'
    for (const gear of ['', '锋桦']) {
      s.autoBrands.gear = gear
      const groups = recommend(s)
      for (const group of groups) {
        checkGroup(group, s.autoBrands)
        for (const {axis, choice, result} of group) {
          expect(choice.actuator.kind).toBe(s.axes[axis].kind)
          expect(result.verdict).toBe('待核实')
          expect(result.checks.some(c => c.need.includes('滑台移动质量'))).toBe(true)
        }
      }
    }
  })

  it('舍勒按个人库型号匹配，参数未录入时不借用其他品牌', () => {
    const s = newMotion(false)
    s.autoBrands.actuator = '舍勒'
    expect(recommend(s)).toEqual([[]])
    const actuator = custom(6, '舍勒')
    const group = recommend(s, [actuator])[0]
    checkGroup(group, s.autoBrands)
    expect(group[0].choice.actuator).toEqual(actuator)
  })

  it('匹配耗时基准，所有轴统一应用不限、仅电机和三项品牌范围', () => {
    const s = newMotion()
    const steps = s.steps
    const measured = process.env.MOTION_BRAND_BENCH === '1'
    const scopes = [unlimited, { ...unlimited, motor: selected.motor }, selected]
    for (const n of measured ? [6, 60] : [6]) {
      s.profile = n === 60 ? 'S 曲线' : '梯形'
      s.steps = Array.from({ length: n }, (_, i) => copy(steps[i % steps.length]))
      for (const autoBrands of scopes) {
        const study = { ...s, autoBrands }
        const times: number[] = []
        let result: ReturnType<typeof recommend> = []
        for (let i = 0; i < (measured ? 4 : 1); i++) {
          const started = performance.now()
          result = recommend(study)
          times.push(+(performance.now() - started).toFixed(2))
        }
        if (measured) console.log(JSON.stringify({
          count: catalog.length, mode: s.mode, profile: s.profile, n, autoBrands,
          warmup: times[0], ms: times.slice(1), median: times.slice(1).sort((a, b) => a - b)[1],
          matches: result.map(group => group.length),
          first: result.map(group => group[0]?.choice).map(c => [c?.motor.brand, c?.gear?.brand, c?.actuator.brand]),
        }))
        expect(result).toHaveLength(3)
        result.forEach((group, i) => {
          checkGroup(group, autoBrands)
          expect(group.every(o => o.axis === (['X', 'Y', 'Z'] as const)[i])).toBe(true)
        })
        expect(result[2].some(o => !o.choice.gear)).toBe(!autoBrands.gear)
      }
    }
  }, 60000)

  it('新建方案各自独立，旧版无品牌字段时与显式不限一致', () => {
    const s = newMotion(false)
    expect(s.autoBrands).toEqual(unlimited)
    expect(newMotion().autoBrands).not.toBe(s.autoBrands)
    const legacy = copy(s)
    Reflect.deleteProperty(legacy, 'autoBrands')
    const before = copy(legacy)
    const result = recommend(legacy)
    expect(result[0].length).toBeGreaterThan(0)
    expect(result).toEqual(recommend(s))
    expect(legacy).toEqual(before)
  })

  it('单独指定减速机品牌后，即使直连可用也只返回指定品牌', () => {
    const s = newMotion()
    s.autoBrands.gear = selected.gear
    const groups = recommend(s)
    expect(groups).toHaveLength(3)
    for (const group of groups) checkGroup(group, s.autoBrands)
  })

  it('仅限制电缸品牌，同步带和丝杠按各轴类型匹配', () => {
    const s = newMotion()
    s.autoBrands.actuator = 'Festo'
    const groups = recommend(s)
    expect(groups).toHaveLength(3)
    for (const group of groups) {
      checkGroup(group, s.autoBrands)
      for (const o of group) expect(o.choice.actuator.kind).toBe(s.axes[o.axis].kind)
    }
  })

  it('个人库与当前自定义均可使用，当前手工参数优先，其他品牌即使同型号也不混入', () => {
    const s = newMotion(false)
    const current = custom(1, personal.motor)
    const other = custom(1, '另一品牌')
    const reducer = custom(4, personal.gear)
    const actuator = custom(6, personal.actuator)
    const library = [current, reducer, actuator, other]
    s.autoBrands = { ...personal }
    const original = copy(library)
    const [group] = recommend(s, library)
    checkGroup(group, personal)
    expect(group).toHaveLength(1)
    expect(group[0].choice).toEqual({ motor: current, gear: reducer, actuator })
    s.axes.X.motor = copy(current)
    s.axes.X.motor.params.cost = 4321
    expect(recommend(s, library)[0][0].choice.motor.params.cost).toBe(4321)
    expect(recommend(s, [reducer, actuator])[0][0].choice.motor.params.cost).toBe(4321)
    s.autoBrands.motor = other.brand
    expect(recommend(s, library)[0][0].choice.motor).toEqual(other)
    expect(library).toEqual(original)
  })

  it.each(unitKeys)('品牌无型号时 %s 不回退到现有型号或直连', key => {
    const s = newMotion()
    s.autoBrands[key] = '尚未录入的品牌'
    expect(recommend(s)).toEqual([[], [], []])
  })

  it('选中品牌全部超限时不跨品牌推荐，也不放宽其他条件', () => {
    const s = newMotion(false)
    const weak = custom(1, personal.motor)
    weak.params.peak = .001
    weak.params.rated = .0005
    s.autoBrands.motor = weak.brand
    const library = [weak, custom(1, '合格但未选品牌')]
    expect(recommend(s, library)).toEqual([[]])
    s.autoBrands.motor = ''
    expect(recommend(s, library)[0].length).toBeGreaterThan(0)
  })

  it('指定品牌仅有同步带时保留匹配的 X、Y 轴，Z 轴丝杠无候选', () => {
    const s = newMotion()
    const belt = custom(6, personal.actuator)
    s.autoBrands.actuator = belt.brand
    const groups = recommend(s, [belt])
    checkGroup(groups[0], s.autoBrands)
    checkGroup(groups[1], s.autoBrands)
    expect(groups[2]).toEqual([])
  })

  it('品牌列表包含参与选型的个人库和当前型号，保留缺失的历史选项且同品牌仅显示一次', () => {
    const s = newMotion()
    const { X, Y, Z } = s.axes
    Y.actuator = custom(6, '当前品牌')
    s.autoBrands.actuator = '历史品牌'
    const library = [custom(6, '带式品牌'), custom(5, '丝杠品牌'), custom(5, '当前品牌'), custom(0, '电机专用品牌')]
    const options = availableBrands(s, library, 'actuator', [X, Y, Z])
    expect(options).toEqual(expect.arrayContaining(['上银', 'Festo', '带式品牌', '丝杠品牌', '当前品牌', '历史品牌']))
    expect(new Set(options).size).toBe(options.length)
    expect(options).not.toContain('电机专用品牌')
    expect(options).not.toContain(demo[0].brand)
    expect(availableBrands(s, library, 'actuator', [X, Y])).not.toContain('丝杠品牌')
    expect(autoBrandSummary(s)).toContain('丝杠 / 同步带 历史品牌')
  })

  it('切到指定选型或已有方案校核时不应用自动品牌条件，切回后恢复', () => {
    const s = newMotion(false)
    s.autoBrands = { ...personal }
    s.method = '指定选型'
    s.maxInertia = 100
    const a = s.axes.X
    a.lockMotor = a.lockGear = a.lockActuator = true
    a.gear = null
    const [group] = recommend(s)
    expect(group).toHaveLength(1)
    expect(group[0].choice).toEqual({ motor: a.motor, gear: null, actuator: a.actuator })
    expect(autoBrandSummary(s)).toBe('')
    s.method = '已有方案校核'
    expect(recommend(s)).toEqual([])
    expect(analyze(s)).toEqual(analyze({ ...s, autoBrands: unlimited }))
    s.method = '自动选型'
    expect(recommend(s)).toEqual([[]])
    expect(s.autoBrands).toEqual(personal)
  })
})
