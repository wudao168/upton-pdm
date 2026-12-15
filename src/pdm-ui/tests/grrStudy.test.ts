import { describe, expect, it } from 'vitest'
import { analyzeGrr, grrOperatorLabel, newGrrStudy, validateGrrReportDetails } from '../src/designTools/grrStudy'
import { calculatorPdfTitle } from '../src/designTools/calculatorPdfTitle'

function additiveStudy() {
  const study = newGrrStudy()
  study.operators = ['user-1', 'user-2', 'user-3']
  study.parts.forEach((part, index) => {
    part.values = [-.014, 0, .014].map(operator =>
      [-.012, 0, .012].map(replicate => (20 + (index - 4.5) * .03 + operator + replicate).toFixed(3)))
  })
  return study
}

describe('交叉 GRR', () => {
  it('分解 ANOVA 变差并按单侧规格上限计算 %公差', () => {
    const study = additiveStudy()
    study.spec = 'upper'
    study.upper = '20.25'
    const analysis = analyzeGrr(study)
    expect(analysis.filled).toBe(90)
    expect(analysis.result?.interactionIncluded).toBe(false)
    expect(analysis.result?.interactionP).toBeCloseTo(1)
    expect(analysis.result?.statistics[1]?.deviation).toBeCloseTo(Math.sqrt(.00864 / 78), 10)
    expect(analysis.result?.primary.study).toBeCloseTo(18.83, 1)
    expect(analysis.result?.primary.tolerance).toBeCloseTo(20.92, 1)
    expect(analysis.result?.ndc).toBe(7)

    study.rule.pass = '20'
    expect(analyzeGrr(study).result?.verdict).toBe('pass')
    study.rule.basis = 'tolerance'
    expect(analyzeGrr(study).result?.verdict).toBe('warn')
    study.rule.ndc = '8'
    expect(analyzeGrr(study).result?.verdict).toBe('ndc')
    study.rule.requireNdc = false
    expect(analyzeGrr(study).result?.verdict).toBe('warn')
    study.upper = '20'
    expect(analyzeGrr(study).result).toMatchObject({ primary: { tolerance: null }, verdict: 'pending' })
  })

  it('用平均极差计算方差分量并保留显著交互的 ANOVA 结果', () => {
    const study = additiveStudy()
    study.method = 'range'
    const estimate = analyzeGrr(study).result
    expect(estimate?.interactionP).toBeNull()
    expect(estimate?.statistics[1]?.deviation).toBeCloseTo(.024 / Math.sqrt(1.693 ** 2 + .8884 ** 2 / 30), 10)

    study.method = 'anova'
    study.parts.forEach((part, index) => part.values.forEach((group, operator) =>
      group.forEach((reading, trial) => { group[trial] = (Number(reading) + (index - 4.5) * (operator - 1) * .03).toFixed(3) })))
    const interaction = analyzeGrr(study).result
    expect(interaction?.interactionIncluded).toBe(true)
    expect(interaction?.statistics.find(row => row.label === '样件 × 测量员')?.deviation).toBeGreaterThan(.05)
  })

  it('拒绝不完整的交叉设计并标明所有读数一致的情形', () => {
    const study = additiveStudy()
    study.parts[0]!.values[0]![1] = ''
    expect(analyzeGrr(study).result).toBeUndefined()
    study.parts.forEach(part => part.values.forEach(group => group.fill('0')))
    expect(analyzeGrr(study).result).toMatchObject({ verdict: 'pending', ndc: null })
  })

  it('按读数组计算，允许姓名留空或重复并核对气密测试条件', () => {
    const study = additiveStudy()
    const named = analyzeGrr(study).result
    expect(named).toBeDefined()
    study.operators = ['', '', '']
    expect(grrOperatorLabel(study, 1)).toBe('测量员 2')
    expect(analyzeGrr(study).result).toEqual(named)
    expect(validateGrrReportDetails(study)).toBe('')

    study.operators = ['user-1', 'USER-1', 'user-3']
    expect(analyzeGrr(study).result).toEqual(named)
    expect(validateGrrReportDetails(study)).toBe('')

    study.operators = ['user-1', 'user-2', 'user-3']
    study.operatorNames = ['张伟', '李婷', '王敏']
    study.template = 'leak'
    expect(grrOperatorLabel(study, 1)).toBe('李婷')
    expect(analyzeGrr(study).result).toEqual(named)
    expect(validateGrrReportDetails(study)).toContain('测试压力')
    Object.assign(study.leak, { pressure: '120', fill: '2', stabilize: '1', test: '4' })
    expect(validateGrrReportDetails(study)).toBe('')
  })

  it('等待输入规格上限时继续显示研究变差和 ndc', () => {
    const study = additiveStudy()
    study.template = 'leak'
    study.spec = 'upper'
    study.rule.basis = 'tolerance'
    const pending = analyzeGrr(study).result
    expect(pending).toMatchObject({ primary: { tolerance: null }, ndc: 7, verdict: 'pending', warning: '请填写有效的规格上限。' })
    expect(pending?.primary.study).toBeCloseTo(18.83, 1)
    expect(validateGrrReportDetails(study)).toBe('请填写有效的规格上限。')

    study.rule.basis = 'study'
    study.rule.pass = '20'
    expect(analyzeGrr(study).result?.verdict).toBe('pass')
    study.upper = '20.25'
    expect(analyzeGrr(study).result?.primary.tolerance).toBeCloseTo(20.92, 1)
  })

  it('按项目、测量项目和测试日期生成 GRR 文件名', () => {
    expect(calculatorPdfTitle('grr', { project: '', product: '定位轴', detail: '泄漏率/mL', date: '2026-12-10' }))
      .toBe('无项目号_GRR分析_定位轴_泄漏率-mL_2026-12-10')
  })
})
