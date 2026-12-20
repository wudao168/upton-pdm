import { describe, expect, it } from 'vitest'
import { changeStroke, copy, makeSteps, newMotion, setMode } from '../src/designTools/motion'
import { analyze } from '../src/designTools/motionSizing'
import { checkPart, motionRisks } from '../src/designTools/motionRisk'

describe('运动选型风险汇总', () => {
  it('按实际校核项区分电机、减速机、丝杠、同步带、机构及安装接口', () => {
    const groups = {
      电机: ['最高转速', '电机峰值扭矩', '周期有效扭矩', '静态保持扭矩', '连续过载时长', '负载惯量比', '周期制动回馈估算', '转速与扭矩包络'],
      减速机: ['减速机输入转速', '减速机峰值扭矩', '减速机等效扭矩初筛', '输出径向力', '输出轴向力'],
      丝杠: ['丝杠许用转速', '轴向抗压稳定性', '丝杠额定寿命估算', '丝杠额定寿命'],
      同步带: ['同步带有效拉力', '同步带寿命'],
      接口: ['电机与减速机法兰', '电机输出轴径'],
      机构: ['质量与惯量依据', '同步轴转速', '同步轴传递扭矩'],
      整机: ['整机节拍'],
    }
    for (const [part, labels] of Object.entries(groups)) {
      for (const label of labels) expect(checkPart(label)).toBe(part)
    }
  })

  it('保留校核值和倍数，超限优先，缺项不判为满足或超限', () => {
    const s = newMotion(false)
    const x = s.axes.X
    x.motor.params.rpm = 2000
    x.gear!.params.rpm = 1500
    x.actuator.params.tension = 1
    x.gear!.params.inShaft = 16
    delete x.motor.params.regen
    const r = analyze(s)
    const original = copy(r.byAxis.X.checks)
    const risks = motionRisks(s, r)
    expect(r.byAxis.X.checks).toEqual(original)
    expect(risks.filter(item => item.state === '超限').map(item => item.part)).toEqual(['电机', '减速机', '同步带'])
    expect(risks.slice(0, 3).every(item => item.state === '超限')).toBe(true)
    expect(risks[0]).toMatchObject({ label: '最高转速', axis: 'X', ratio: 1.5, need: '3000 rpm', limit: '2000 rpm' })
    expect(risks[1].ratio).toBe(2)
    expect(risks.find(item => item.label === '电机输出轴径')).toMatchObject({
      part: '接口', need: '14 mm', limit: '16 mm', state: '待核实',
    })
    expect(risks.find(item => item.label === '周期制动回馈估算')).toMatchObject({
      state: '待核实', limit: '缺参数', advice: expect.stringContaining('补录'),
    })
    expect(risks.every(item => item.advice.length > 0)).toBe(true)
  })

  it('同一项在不同轴分别保留，轴提示与整机汇总不重复，教学参数只提醒一次', () => {
    const s = newMotion()
    s.offset = 1000
    delete s.axes.X.actuator.params.tension
    delete s.axes.Y.actuator.params.tension
    const r = analyze(s)
    const x = r.byAxis.X
    x.checks.push(...copy(x.checks))
    x.warnings.push(...x.warnings)
    const risks = motionRisks(s, r)
    expect(risks.filter(item => item.label === '同步带有效拉力').map(item => item.axis)).toEqual(['X', 'Y'])
    expect(risks.filter(item => item.label === '教学参数')).toHaveLength(1)
    expect(risks.filter(item => item.label === '双驱同步')).toHaveLength(1)
    expect(risks.find(item => item.label === '支反力')).toMatchObject({ axis: 'X', state: '待核实' })
    expect(risks.find(item => item.label === '升降防坠')).toMatchObject({ axis: 'Z', state: '待核实' })
  })

  it('超节拍只计一次，等于目标或目标为零均不触发，未返回起点另行提示', () => {
    const s = newMotion(false)
    s.target = 2
    const r = analyze(s)
    const timing = motionRisks(s, r).filter(item => item.label === '整机节拍')
    expect(timing).toHaveLength(1)
    expect(timing[0]).toMatchObject({ axis: '整机', state: '超限', need: '2.5 s', limit: '2 s', ratio: 1.25 })
    for (const value of [r.cycle, 0]) {
      s.target = value
      expect(motionRisks(s, analyze(s)).some(item => item.label === '整机节拍')).toBe(false)
    }
    s.steps.pop()
    expect(motionRisks(s, analyze(s)).find(item => item.label === '循环返回')).toMatchObject({ axis: '整机', state: '待核实' })
  })

  it('短行程仅作动作提示，满足的项目即使接近限值也不自行新增风险', () => {
    const s = newMotion(false)
    changeStroke(s, 'X', 40)
    const r = analyze(s)
    expect(r.warnings.some(w => w.startsWith('短行程'))).toBe(true)
    r.byAxis.X.checks = [{ label: '同步带有效拉力', need: '40 N', limit: '40 N', ratio: 1, state: '满足' }]
    r.byAxis.X.warnings = r.warnings = r.warnings.filter(w => w.startsWith('短行程'))
    expect(motionRisks(s, r)).toEqual([])
  })

  it('保持扭矩为零时保留超限且不计算无穷倍数，缺失接口尺寸另列', () => {
    const s = newMotion(false)
    setMode(s, '垂直单轴')
    s.steps = makeSteps(s, false)
    s.axes.Z.motor.params.brake = 0
    s.axes.Z.gear = copy(s.axes.X.gear)
    delete s.axes.Z.gear!.params.inFlange
    const risks = motionRisks(s, analyze(s))
    const brake = risks.find(item => item.label === '静态保持扭矩')
    expect(brake).toMatchObject({ state: '超限', part: '电机', limit: '0 N·m' })
    expect(brake?.ratio).toBeUndefined()
    expect(risks.find(item => item.label === '电机与减速机法兰')).toMatchObject({ state: '待核实', part: '接口' })
  })
})
