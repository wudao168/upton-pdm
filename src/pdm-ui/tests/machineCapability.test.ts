import { describe, expect, it } from 'vitest'
import { analyzeMachine, freshMachine } from '../src/designTools/machineCapability'
import { calculatorPdfTitle } from '../src/designTools/calculatorPdfTitle'

function example() {
  const study = freshMachine('验收人员')
  study.values = Array.from({ length: 10 }, (_, index) => index % 2 === 0 ? '9' : '11')
  study.lower = '4'
  study.upper = '17'
  return study
}

describe('机器能力分析', () => {
  const sd = Math.sqrt(10 / 9)

  it('用样本标准差和最近规格计算双侧能力', () => {
    const study = example()
    study.machine.specification = 'both'
    const result = analyzeMachine(study).result!
    expect(result.mean).toBe(10)
    expect(result.sd).toBeCloseTo(sd)
    expect(result.cm).toBeCloseTo(13 / (6 * sd))
    expect(result.cmk).toBeCloseTo(6 / (3 * sd))
    expect(result.pass).toBe(true)
    expect(result.conclusion).toContain('不足 50 件')
    study.sigma = '2'
    study.machine.cmkMin = '6'
    expect(analyzeMachine(study).result?.pass).toBe(false)
  })

  it('单侧仅判定 Cmk，均值超规格时保留负数', () => {
    const study = example()
    expect(analyzeMachine(study).result?.cm).toBeUndefined()
    expect(analyzeMachine(study).result?.cmk).toBeCloseTo(7 / (3 * sd))
    study.machine.specification = 'lower'
    expect(analyzeMachine(study).result?.cmk).toBeCloseTo(6 / (3 * sd))
    study.lower = '12'
    expect(analyzeMachine(study).result?.cmk).toBeCloseTo(-2 / (3 * sd))
    expect(analyzeMachine(study).result?.pass).toBe(false)
  })

  it('验证缺失读数、倒置规格和零变差，保留可配置的比较边界', () => {
    const study = example()
    study.machine.cmkMin = String(analyzeMachine(study).result?.cmk)
    expect(analyzeMachine(study).result?.pass).toBe(true)
    study.strict = true
    expect(analyzeMachine(study).result?.pass).toBe(false)
    study.values[2] = ''
    expect(analyzeMachine(study).error).toContain('第 3 件')
    study.values.fill('10')
    expect(analyzeMachine(study).error).toContain('无变差')
    study.machine.specification = 'both'
    study.upper = '3'
    expect(analyzeMachine(study).error).toContain('规格上限须大于规格下限')
  })

  it('用业务日期和净化后的业务字段命名 PDF', () => {
    expect(calculatorPdfTitle('machine', { project: '', detail: '外径/一', date: '2026-12-10' }))
      .toBe('无项目号_Cm-Cmk分析_外径-一_2026-12-10')
  })
})
