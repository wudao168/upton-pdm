import { fmt, fresh, maxSamples, numeric, summarizeReadings, type SavedGage, type Study } from '../gageStudy'

export const machineSpecifications = {
  both: '规格上下限',
  upper: '仅规格上限',
  lower: '仅规格下限',
} as const

export type MachineOptions = {
  specification: keyof typeof machineSpecifications
  cmMin: string
  cmkMin: string
}

export type MachineStudy = Study & { machine: MachineOptions }

export function freshMachine(author: string, company?: string): MachineStudy {
  return {
    ...fresh(author, company),
    item: '',
    unit: '',
    machine: { specification: 'upper', cmMin: '1.67', cmkMin: '1.67' },
  }
}

export function analyzeMachine(study: Study & { machine?: MachineOptions }) {
  const { machine } = study
  const error = (message: string) => ({ error: message, result: undefined })
  if (!machine || !Object.hasOwn(machineSpecifications, machine.specification)) return error('请选择有效的规格方式。')
  const spec = machine.specification
  const both = spec === 'both'
  const lower = spec === 'upper' ? undefined : numeric(study.lower)
  const upper = spec === 'lower' ? undefined : numeric(study.upper)
  if (lower !== undefined && !Number.isFinite(lower)) return error('请填写有效的规格下限。')
  if (upper !== undefined && !Number.isFinite(upper)) return error('请填写有效的规格上限。')
  if (lower !== undefined && upper !== undefined && upper <= lower) return error('规格上限须大于规格下限。')

  const multiplier = numeric(study.sigma)
  const cmMin = numeric(machine.cmMin)
  const cmkMin = numeric(machine.cmkMin)
  if (!(Number.isFinite(multiplier) && multiplier > 0 && Number.isFinite(cmkMin) && cmkMin > 0)
    || both && !(Number.isFinite(cmMin) && cmMin > 0)) return error('研究变差倍数和判定下限须为正数。')

  const values = study.values.map(numeric)
  const n = values.length
  if (n < 10 || n > maxSamples) return error('样本数须在 10～1000 件之间。')
  const missing = values.findIndex(value => !Number.isFinite(value))
  if (missing >= 0) return error('请填写第 ' + (missing + 1) + ' 件样本的有效读数。')

  const { origin, offset, mean, sd } = summarizeReadings(values)
  if (sd === 0) return error('样本读数无变差，请核对读数和量具分辨力。')
  const spread = multiplier * sd
  const tolerance = upper !== undefined && lower !== undefined ? upper - lower : undefined
  const cm = tolerance === undefined ? undefined : tolerance / spread
  const candidates = [
    ...(upper === undefined ? [] : [((upper - origin) - offset) / (spread / 2)]),
    ...(lower === undefined ? [] : [(offset - (lower - origin)) / (spread / 2)]),
  ]
  const cmk = Math.min(...candidates)
  if (!(spread > 0 && Number.isFinite(spread) && Number.isFinite(mean))
    || !candidates.every(Number.isFinite) || cm !== undefined && !Number.isFinite(cm)) {
    return error('数值超出计算范围，请更换计量单位。')
  }

  const meets = (value: number, minimum: number) => study.strict ? value > minimum : value >= minimum
  const passCm = cm === undefined ? undefined : meets(cm, cmMin)
  const passCmk = meets(cmk, cmkMin)
  const pass = passCm !== false && passCmk
  const stats = [
    ['样本数', String(n)], ['规格方式', machineSpecifications[spec]],
    ['均值', fmt(mean)], ['样本标准差', fmt(sd)],
    ['最小值', fmt(Math.min(...values))], ['最大值', fmt(Math.max(...values))],
    ['研究变差', fmt(multiplier) + 'σ = ' + fmt(spread)], ['总公差', tolerance === undefined ? '—' : fmt(tolerance)],
  ]
  const upperFormula = '(规格上限 − 均值) / (m × s / 2)'
  const lowerFormula = '(均值 − 规格下限) / (m × s / 2)'
  const cmkFormula = both ? 'min(' + upperFormula + ', ' + lowerFormula + ')' : spec === 'upper' ? upperFormula : lowerFormula
  const formulas = [
    ...(cm === undefined ? [] : ['Cm = (规格上限 − 规格下限) / (m × s) ≈ ' + cm.toFixed(3)]),
    'Cmk = ' + cmkFormula + ' ≈ ' + cmk.toFixed(3),
  ]
  const conclusion = (both ? '' : '单侧规格按 Cmk 判定。') + (pass ? '能力指数达标。'
    : (passCm === false ? 'Cm 未达到判定要求。' : '') + (!passCmk ? 'Cmk 未达到判定要求。' : ''))
    + (n < 50 ? '不足 50 件，结果仅供初步参考。' : '')

  return { error: '', result: { values, n, mean, sd, lower, upper, cm, cmk, passCm, passCmk, pass, stats, formulas,
    sign: study.strict ? '>' : '≥', conclusion } }
}

export function readSavedMachine(record: SavedGage) {
  const study = JSON.parse(record.content) as MachineStudy
  if (study.revision !== 1 || study.id !== record.summary.id || !analyzeMachine(study).result) {
    throw new Error('机器能力报告数据无效。')
  }
  return study
}
