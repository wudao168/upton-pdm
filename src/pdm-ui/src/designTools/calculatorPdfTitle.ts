export type CalculatorPdfFields = {
  project: string
  product?: string
  detail: string
  date: string
}
const reportNames = { 'cycle-time': '节拍计算', gage: 'Cg-Cgk分析', machine: 'Cm-Cmk分析', grr: 'GRR分析' } as const
export type CalculatorReportType = keyof typeof reportNames

function filenamePart(value: string, maxLength: number) {
  const clean = value.trim().replace(/[<>:"/\\|?*\u0000-\u001f]/g, '-')
  return clean.slice(0, maxLength).replace(/[\uD800-\uDBFF]$/, '').replace(/[ .]+$/, '')
}

export function calculatorPdfTitle(type: CalculatorReportType, fields: CalculatorPdfFields) {
  return [
    filenamePart(fields.project, 55) || '无项目号',
    reportNames[type],
    filenamePart(fields.product ?? '', 70),
    filenamePart(fields.detail, 70),
    fields.date,
  ].filter(Boolean).join('_')
}
