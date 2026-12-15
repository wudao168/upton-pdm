import { createClientUuid } from '../clientId'
import type { GageSummary } from '../gageStudy'

export const grrApi = '/api/design-tools/grr'
export const grrMax = { parts: 25, operators: 10, trials: 10 }
export const methods = { anova: '交叉 ANOVA', range: '均值–极差法' } as const
export const bases = { study: '%研究变差', tolerance: '%公差' } as const
export const grrMetricLabels = { study: 'GR&R（%研究变差）', tolerance: 'GR&R（%公差）', ndc: 'ndc' } as const
export const totalGrrLabel = '总 GR&R'
export const specifications = { none: '不填写公差', width: '总公差', limits: '规格上下限', upper: '仅规格上限' } as const
export const leakFields = [
  ['pressure', '测试压力'],
  ['fill', '充气时间（秒）'],
  ['stabilize', '稳压时间（秒）'],
  ['test', '检测时间（秒）'],
  ['exhaust', '排气时间（秒）'],
] as const
export const grrFields = [
  ['projectName', '项目名称'], ['customer', '客户名称'], ['code', '产品编号'],
  ['product', '产品名称'], ['item', '测量项目'], ['unit', '测量单位'],
  ['device', '设备名称'], ['serial', '设备编号'],
] as const
export const defaultRule = (basis: keyof typeof bases = 'study') => ({
  basis, pass: '10', warn: '30',
  passInclusive: false, warnInclusive: true, ndc: '5', requireNdc: true,
})
export type GrrPerson = { id: string; name: string }
export type GrrPart = { label: string; values: string[][] }
export const blankPart = (index: number, operators: number, trials: number): GrrPart => ({
  label: String(index + 1).padStart(2, '0'),
  values: Array.from({ length: operators }, () => Array<string>(trials).fill('')),
})
export function newGrrStudy() {
  const date = new Date()
  return {
    revision: 1, id: createClientUuid(),
    date: new Date(+date - date.getTimezoneOffset() * 60000).toISOString().slice(0, 10),
    projectId: '', project: '', projectName: '', customer: '', code: '',
    product: '', item: '', unit: '', device: '', serial: '', company: '', tester: '',
    method: 'anova' as keyof typeof methods, alpha: '0.05',
    spec: 'none' as keyof typeof specifications, lower: '', upper: '', width: '', sigma: '6',
    rule: defaultRule(), preset: 'standard' as 'standard' | 'custom',
    template: 'general' as 'general' | 'leak',
    leak: { pressure: '', pressureUnit: 'kPa', fill: '', stabilize: '', test: '', exhaust: '' },
    trials: 3, operators: Array<string>(3).fill(''), operatorNames: Array<string>(3).fill(''),
    parts: Array.from({ length: 10 }, (_, index) => blankPart(index, 3, 3)),
    decision: '', note: '',
  }
}
export type GrrStudy = ReturnType<typeof newGrrStudy>
export type SavedGrr = { summary: GageSummary; content: string }
export const grrProjectSavedEvent = 'pdm-grr-project-saved'

export function grrOperatorLabel(study: GrrStudy, index: number, numbered = false) {
  if (!study.operators[index]) return '测量员 ' + (index + 1)
  const name = study.operatorNames[index]?.trim() || '姓名待补充'
  return numbered ? (index + 1) + '. ' + name : name
}

const mean = (values: number[]) => values.reduce((sum, value) => sum + value, 0) / values.length
const range = (values: number[]) => Math.max(...values) - Math.min(...values)
const squares = (values: number[], center: number) => values.reduce((sum, value) => sum + (value - center) ** 2, 0)
const parse = (text: string) => /^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?$/i.test(text.trim()) ? Number(text) : NaN
export const validGrrReading = (text: string) => text.trim().length <= 40 && Number.isFinite(parse(text))

// Second moment of the mean normal-sample range, using Harter's d2 and d3 constants (sample sizes 2–25).
const d2 = [1.128, 1.693, 2.059, 2.326, 2.534, 2.704, 2.847, 2.970, 3.078, 3.173, 3.258, 3.336, 3.407, 3.472, 3.532, 3.588, 3.640, 3.689, 3.735, 3.778, 3.819, 3.858, 3.895, 3.931]
const d3 = [.8525, .8884, .8798, .8641, .8480, .8332, .8198, .8078, .7971, .7873, .7785, .7704, .7630, .7562, .7499, .7441, .7386, .7335, .7287, .7242, .7199, .7159, .7121, .7084]
const rangeFactorSquared = (size: number, groups: number) => d2[size - 2]! ** 2 + d3[size - 2]! ** 2 / groups

function logGamma(value: number) {
  const coefficients = [676.5203681218851, -1259.1392167224028, 771.3234287776531, -176.6150291621406,
    12.507343278686905, -.13857109526572012, 9.984369578019572e-6, 1.5056327351493116e-7]
  const z = value - 1
  const series = coefficients.reduce((sum, coefficient, i) => sum + coefficient / (z + i + 1), .9999999999998099)
  const t = z + 7.5
  return .9189385332046727 + (z + .5) * Math.log(t) - t + Math.log(series)
}

function betaFraction(x: number, a: number, b: number) {
  const protect = (value: number) => Math.abs(value) < 1e-30 ? 1e-30 : value
  let c = 1
  let d = 1 / protect(1 - (a + b) * x / (a + 1))
  let result = d
  for (let i = 1; i <= 200; i++) {
    const even = 2 * i
    const numerator = i * (b - i) * x / ((a + even - 1) * (a + even))
    d = 1 / protect(1 + numerator * d)
    c = protect(1 + numerator / c)
    result *= d * c
    const next = -(a + i) * (a + b + i) * x / ((a + even) * (a + even + 1))
    d = 1 / protect(1 + next * d)
    c = protect(1 + next / c)
    const delta = d * c
    result *= delta
    if (Math.abs(delta - 1) < 1e-12) break
  }
  return result
}

function fTail(statistic: number, numeratorDf: number, denominatorDf: number) {
  const a = denominatorDf / 2
  const b = numeratorDf / 2
  const x = denominatorDf / (denominatorDf + numeratorDf * statistic)
  if (x === 0 || x === 1) return x
  const factor = Math.exp(logGamma(a + b) - logGamma(a) - logGamma(b) + a * Math.log(x) + b * Math.log1p(-x))
  const tail = x < (a + 1) / (a + b + 2)
    ? factor * betaFraction(x, a, b) / a
    : 1 - factor * betaFraction(1 - x, b, a) / b
  return Math.max(0, Math.min(1, tail))
}

export function grrTolerance(study: GrrStudy, center: number) {
  if (study.spec === 'upper') {
    const distance = parse(study.upper) - center
    return distance > 0 ? distance * 2 : null
  }
  if (study.spec === 'width') return parse(study.width)
  if (study.spec === 'limits') return parse(study.upper) - parse(study.lower)
  return null
}

function validateCalculationSettings(study: GrrStudy) {
  const { rule } = study
  const pass = parse(rule.pass), warn = parse(rule.warn)
  const sigma = parse(study.sigma), alpha = parse(study.alpha), ndc = parse(rule.ndc)
  if (!Number.isFinite(sigma) || sigma <= 0) return '研究变差倍数须大于 0。'
  if (study.method === 'anova' && !(alpha > 0 && alpha < 1)) return '交互显著性水平须大于 0 且小于 1。'
  if (!Number.isFinite(warn) || !(pass >= 0 && warn > pass)) return '判定阈值须为非负数，且有条件接受上限须大于可接受上限。'
  if (!Number.isSafeInteger(ndc) || ndc < 1) return 'ndc 最低值须为大于等于 1 的整数。'
  return ''
}

function validateSpecification(study: GrrStudy) {
  if (study.spec === 'upper' && !Number.isFinite(parse(study.upper))) return '请填写有效的规格上限。'
  if (study.spec !== 'none' && study.spec !== 'upper') {
    const tolerance = grrTolerance(study, 0)
    if (!tolerance || !Number.isFinite(tolerance) || tolerance < 0) return '请填写有效公差，规格上限须大于下限。'
  }
  if (study.rule.basis === 'tolerance' && study.spec === 'none') return '使用 %公差 判定时，请填写有效公差。'
  return ''
}

export function validateGrrReportDetails(study: GrrStudy) {
  const specificationError = validateSpecification(study)
  if (specificationError) return specificationError
  if (study.template === 'leak') {
    if (!study.leak.pressureUnit.trim()) return '请选择或填写压力单位。'
    for (const [key, label] of leakFields) {
      const raw = study.leak[key]
      const value = parse(raw)
      if ((raw.trim() || key !== 'exhaust') && (!Number.isFinite(value)
        || (key === 'test' ? value <= 0 : key !== 'pressure' && value < 0))) return '请填写有效的' + label + '。'
    }
  }
  return ''
}

export function analyzeGrr(study: GrrStudy) {
  const error = validateCalculationSettings(study)
  const parts = study.parts.length, operators = study.operators.length, trials = study.trials
  const shapeValid = parts >= 2 && parts <= grrMax.parts && operators >= 2 && operators <= grrMax.operators
    && Number.isInteger(trials) && trials >= 2 && trials <= grrMax.trials
  const raw = study.parts.map(part => part.values.map(values => values.map(parse)))
  const filled = raw.reduce((sum, row) => sum + row.reduce((count, cell) => count + cell.filter(Number.isFinite).length, 0), 0)
  const fail = (message: string) => ({ error: message, filled, result: undefined })
  if (error) return fail(error)
  if (!shapeValid || raw.some(row => row.length !== operators || row.some(values => values.length !== trials))) return fail('请核对样件数、测量人数和每位测量员的重复次数。')
  const labels = study.parts.map(part => part.label.trim().toLowerCase())
  if (labels.some(label => !label) || new Set(labels).size !== parts) return fail('请填写互不重复的样件编号。')
  if (filled !== parts * operators * trials) return fail('请补全测量数据，所有读数须为有效数字。')

  // Center readings before forming squared deviations to retain precision when the tolerance is small.
  const origin = raw[0]![0]![0]!
  const data = raw.map(row => row.map(cell => cell.map(value => value - origin)))
  const cells = data.map(row => row.map(mean))
  const partMeans = cells.map(mean)
  const operatorMeans = Array.from({ length: operators }, (_, operator) => mean(cells.map(row => row[operator]!)))
  const center = mean(partMeans)
  let repeatability: number, operatorVariance: number, partVariance: number, interaction = 0
  let interactionP: number | null = null
  let interactionIncluded = false
  if (study.method === 'anova') {
    const partMs = operators * trials * squares(partMeans, center) / (parts - 1)
    const operatorMs = parts * trials * squares(operatorMeans, center) / (operators - 1)
    let interactionSs = 0, residualSs = 0
    data.forEach((row, i) => row.forEach((cell, j) => {
      const cellMean = cells[i]![j]!
      interactionSs += trials * (cellMean - partMeans[i]! - operatorMeans[j]! + center) ** 2
      residualSs += squares(cell, cellMean)
    }))
    const interactionDf = (parts - 1) * (operators - 1)
    const residualDf = parts * operators * (trials - 1)
    const interactionMs = interactionSs / interactionDf
    const residualMs = residualSs / residualDf
    interactionP = residualMs > 0 ? fTail(interactionMs / residualMs, interactionDf, residualDf) : interactionMs > 0 ? 0 : 1
    interactionIncluded = interactionP < parse(study.alpha)
    repeatability = interactionIncluded ? residualMs : (interactionSs + residualSs) / (interactionDf + residualDf)
    const divisor = interactionIncluded ? interactionMs : repeatability
    operatorVariance = Math.max(0, (operatorMs - divisor) / (parts * trials))
    partVariance = Math.max(0, (partMs - divisor) / (operators * trials))
    if (interactionIncluded) interaction = Math.max(0, (interactionMs - residualMs) / trials)
  } else {
    repeatability = mean(data.flatMap(row => row.map(range))) ** 2 / rangeFactorSquared(trials, parts * operators)
    operatorVariance = Math.max(0, range(operatorMeans) ** 2 / rangeFactorSquared(operators, 1) - repeatability / (parts * trials))
    partVariance = range(partMeans) ** 2 / rangeFactorSquared(parts, 1)
  }
  const reproducibility = operatorVariance + interaction
  const gage = repeatability + reproducibility
  const total = gage + partVariance
  if (!Number.isFinite(total) || !Number.isFinite(center + origin)) return fail('读数范围过大，无法可靠计算变差。请核查读数和单位。')
  const specificationWarning = validateSpecification(study)
  const tolerance = specificationWarning ? null : grrTolerance(study, origin + center)
  const sigma = parse(study.sigma)
  const rows = [
    [totalGrrLabel, gage], ['重复性', repeatability], ['再现性', reproducibility],
    ...(interactionIncluded ? [['测量员', operatorVariance], ['样件 × 测量员', interaction]] as const : []),
    ['样件间变差', partVariance], ['总变差', total],
  ] as const
  const statistics = rows.map(([label, variance]) => ({
    label, deviation: Math.sqrt(variance), contribution: total > 0 ? (100 * variance / total) : null,
    study: total > 0 ? 100 * Math.sqrt(variance / total) : null,
    tolerance: tolerance && Number.isFinite(tolerance) ? 100 * sigma * Math.sqrt(variance) / tolerance : null,
  }))
  const primary = statistics[0]!
  const ndc = gage > 0 ? Math.min(Number.MAX_SAFE_INTEGER, Math.max(1, Math.floor(Math.SQRT2 * Math.sqrt(partVariance / gage)))) : null
  const value = primary[study.rule.basis]
  const limit = (threshold: string, inclusive: boolean) => value !== null && (inclusive ? value <= parse(threshold) : value < parse(threshold))
  const measurementWarning = total === 0 ? '所有读数相同，无法估计区分能力。'
    : gage === 0 ? '未检出量具变差，请核查读数分辨率和试验设置。'
      : study.spec === 'upper' && !specificationWarning && tolerance === null ? '读数均值达到或超过规格上限，无法计算单侧 %公差。' : ''
  const ndcLow = ndc !== null && ndc < parse(study.rule.ndc)
  const grade: 'pending' | 'pass' | 'warn' | 'fail' = total === 0 || gage === 0 || value === null || !Number.isFinite(value) ? 'pending'
    : limit(study.rule.pass, study.rule.passInclusive) ? 'pass'
      : limit(study.rule.warn, study.rule.warnInclusive) ? 'warn' : 'fail'
  const verdict: keyof typeof grrVerdicts = study.rule.requireNdc && ndcLow && (grade === 'pass' || grade === 'warn') ? 'ndc' : grade
  return { error: '', filled, result: {
    statistics, primary, ndc, verdict, interactionIncluded, interactionP, warning: specificationWarning || measurementWarning, ndcLow,
    means: cells.map(row => row.map(value => value + origin)),
  } }
}

export const grrVerdicts = { pending: '无法判定', pass: '可接受', warn: '有条件接受', fail: '不可接受', ndc: '区分能力不足' } as const
export type GrrResult = NonNullable<ReturnType<typeof analyzeGrr>['result']>
