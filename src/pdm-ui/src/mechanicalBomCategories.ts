import type { BomClassification } from './types'

export type MechanicalCategory = Exclude<BomClassification, 'Electrical' | 'Unclassified'>

export const mechanicalCategoryLabels = {
  Standard: '标准件',
  NonStandard: '非标件',
  Virtual: '虚拟件',
  ComponentDrawing: '部件图',
} as const satisfies Record<MechanicalCategory, string>

export const mechanicalCategoryHints = {
  Standard: '标准件按整件计量，装配体下级不再单独计量',
  NonStandard: '非标件按整件计量，装配体下级不再单独计量',
  Virtual: '虚拟件及其全部下级均不计量',
  ComponentDrawing: '部件图自身不计量，继续展开下级',
} as const satisfies Record<MechanicalCategory, string>

export function categoryLabel(kind?: BomClassification | null) {
  if (kind === 'Electrical') return '电气件'
  return kind && kind !== 'Unclassified' ? mechanicalCategoryLabels[kind] : '待分类'
}
