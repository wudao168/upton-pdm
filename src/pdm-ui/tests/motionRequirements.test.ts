import { describe, expect, it } from 'vitest'
import { changeStroke, copy, makeSteps, newMotion, setMode, type Axis, type MotionStudy } from '../src/designTools/motion'
import { analyze } from '../src/designTools/motionSizing'
import { motionRequirements } from '../src/designTools/motionRequirements'

function horizontal() {
  const s = newMotion(false)
  const x = s.axes.X
  s.payload = 8.5
  s.safety = 1.3
  s.maxInertia = 10
  x.friction = 0
  x.motor.params.ratedRpm = 3000
  x.motor.params.inertia = .00012
  Object.assign(x.actuator.params, { pitch: 5, teeth: 24, carriage: 1.5, efficiency: 1, accuracy: .05, inertia: .00015 })
  Object.assign(x.gear!.params, { ratio: 5, efficiency: 1, inertia: .000015 })
  return s
}

function requirements(s: MotionStudy, axis: Axis = 'X') {
  const result = analyze(s)
  const groups = motionRequirements(s, result, axis)
  const rows = groups.flatMap(group => group.items)
  const get = (label: string) => {
    const row = rows.find(row => row.label === label)
    if (!row) throw new Error('缺少参数项 ' + label)
    return row
  }
  const number = (label: string) => Number.parseFloat(get(label).value.replace(/^[≥≤≈]\s*/, ''))
  return { result, x: result.byAxis[axis], groups, rows, get, number }
}

describe('按工况输出部件参数需求', () => {
  it('直连同步带按转子及折算惯量计算单台扭矩，额定功率参考与机械峰值分开', () => {
    const s = horizontal()
    s.axes.X.gear = null
    const original = copy(s)
    const { x, result, groups, get, number } = requirements(s)
    expect(groups.map(g => g.part)).toEqual(['电机', '同步带', '减速机'])
    expect(get('减速比').value).toContain('直连')
    expect(groups[2].items.map(item=>item.label)).toEqual(['减速比','输入转速','额定输出扭矩','峰值输出扭矩'])
    const radius = .12 / (2 * Math.PI)
    const reflected = .00015 + 10 * radius ** 2
    const peak = (reflected + .00012) * 4 / radius
    const rms = peak * Math.sqrt(4 * .3 / result.cycle)
    expect(x.peak).toBeCloseTo(peak, 9)
    expect(x.rms).toBeCloseTo(rms, 9)
    expect(number('峰值扭矩')).toBeGreaterThanOrEqual(peak * 1.3)
    expect(number('峰值扭矩')).toBeCloseTo(peak * 1.3, 2)
    expect(number('额定扭矩')).toBeCloseTo(rms * 1.3, 2)
    expect(number('最高转速')).toBe(600)
    expect(number('额定功率参考')).toBeCloseTo(rms * 1.3 * 3000 * Math.PI / 30, 2)
    expect(number('额定功率参考')).not.toBeCloseTo(x.power, 1)
    expect(get('额定扭矩').detail).toContain('安全系数 1.3')
    expect(number('转子惯量下限')).toBeCloseTo(reflected / 10, 6)
    expect(get('转子惯量下限').value).toContain('kg·m²')
    expect(number('周期回馈能量')).toBeCloseTo(x.regen, 3)
    expect(s).toEqual(original)
  })

  it('带轮采用节距乘齿数，减速机扭矩在输出侧计算', () => {
    const s = horizontal()
    s.axes.X.actuator.params.lead = 200
    s.axes.X.radial = 40
    s.axes.X.axial = 30
    const { result, get, number, rows } = requirements(s)
    expect(number('每转位移')).toBe(120)
    expect(number('带轮节径')).toBeCloseTo(120 / Math.PI, 3)
    expect(number('带轮转速')).toBe(600)
    expect(number('输入转速')).toBe(3000)
    expect(get('减速比').value).toBe('5∶1')
    expect(number('有效拉力')).toBe(52)
    expect(rows.some(row => row.label === '单列载荷')).toBe(false)
    expect(rows.some(row => row.label === '回差上限')).toBe(false)
    expect(number('输出径向力')).toBe(52)
    expect(number('输出轴向力')).toBe(39)
    const radius = .12 / (2 * Math.PI)
    const peak = 1.3 * (40 * radius + .00015 * 4 / radius)
    expect(number('峰值输出扭矩')).toBeCloseTo(peak, 2)
    expect(number('额定输出扭矩')).toBeCloseTo(peak * Math.sqrt(4 * .3 / result.cycle), 2)
  })

  it('升降丝杠按静载估算保持扭矩，反求额定动载荷后可达到目标寿命', () => {
    const s = newMotion(false)
    setMode(s, '垂直单轴')
    s.steps = makeSteps(s, false)
    s.payload = 8
    s.life = 10000
    const z = s.axes.Z
    z.gear = null
    z.actuator.params.lead = 10
    delete z.actuator.params.dynamic
    const { number, x, groups, result } = requirements(s, 'Z')
    expect(groups[1].part).toBe('丝杠')
    expect(number('丝杠导程')).toBe(10)
    expect(number('丝杠转速')).toBe(2100)
    expect(number('单列推力')).toBeCloseTo(x.mass * (9.80665 + z.accel) * s.safety, 2)
    expect(number('静态保持扭矩')).toBeCloseTo(x.mass * 9.80665 * .01 / (2 * Math.PI) * s.safety, 2)
    const rated = number('动额定载荷')
    const hours = 1e6 * 10 * result.cycle * (rated / s.safety) ** 3 / (3600 * x.cubic)
    expect(hours).toBeGreaterThanOrEqual(s.life)
    expect(hours - s.life).toBeLessThan(.1)
    s.life = 0
    expect(requirements(s, 'Z').rows.some(row => row.label === '动额定载荷')).toBe(false)
  })

  it('双伺服按设定比例每台只分摊一次，机械联动按单列可能承担全部推力', () => {
    const s = horizontal()
    setMode(s, '双列同步轴')
    s.drive = '双伺服同步'
    s.share = 65
    const dual = requirements(s)
    expect(dual.number('有效拉力')).toBeCloseTo(dual.x.mass * 4 * .65 * s.safety, 2)
    expect(dual.get('额定扭矩').detail).toContain('65%')
    expect(dual.number('峰值扭矩')).toBeCloseTo(dual.x.peak * s.safety, 2)
    s.drive = '机械联动'
    const coupled = requirements(s)
    expect(coupled.number('有效拉力')).toBeCloseTo(coupled.x.mass * 4 * s.safety, 2)
  })

  it('短行程按实际峰值计算，纯停留不以零转速或零扭矩推荐', () => {
    const s = horizontal()
    changeStroke(s, 'X', 40)
    const short = requirements(s)
    expect(short.number('带速')).toBe(400)
    expect(short.number('最高转速')).toBe(1000)
    expect(short.get('带速').detail).toContain('短行程')
    s.steps.forEach(step => { step.target.X = 0 })
    const idle = requirements(s)
    for (const label of ['额定扭矩', '峰值扭矩', '最高转速', '额定功率参考', '有效拉力', '带速', '输入转速', '额定输出扭矩']) {
      expect(idle.get(label).value).toBe('待补动作')
    }
    expect(motionRequirements(s, idle.result, 'Y')).toEqual([])
  })

  it('缺失传动惯量、上级部件质量或参考转速时不虚构下限，转子惯量不参与其自身下限推导', () => {
    const s = newMotion()
    delete s.axes.X.motor.params.ratedRpm
    delete s.axes.X.motor.params.inertia
    const initial = requirements(s)
    expect(initial.get('额定功率参考').value).toBe('待补参考转速')
    expect(initial.number('转子惯量下限')).toBeGreaterThan(0)
    delete s.axes.Z.motor.params.mass
    expect(requirements(s).get('转子惯量下限').value).toBe('待补参数')
    const h = horizontal()
    delete h.axes.X.gear!.params.inertia
    expect(requirements(h).get('转子惯量下限').value).toBe('待补参数')
  })
})
