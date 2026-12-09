export type CalculatorPdfFields = {
  project: string
  product?: string
  detail: string
  date: string
}

function filenamePart(value: string, maxLength: number) {
  const clean = value.trim().replace(/[<>:"/\\|?*\u0000-\u001f]/g, '-')
  return clean.slice(0, maxLength).replace(/[\uD800-\uDBFF]$/, '').replace(/[ .]+$/, '')
}

export function calculatorPdfTitle(type: 'cycle-time' | 'gage', fields: CalculatorPdfFields) {
  return [
    filenamePart(fields.project, 55) || '无项目号',
    type === 'cycle-time' ? '节拍计算' : 'Cg-Cgk分析',
    filenamePart(fields.product ?? '', 70),
    filenamePart(fields.detail, 70),
    fields.date,
  ].filter(Boolean).join('_')
}
