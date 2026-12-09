export const otherReleaseReasonLabels = {
  '其他 / custom-repair-replacement': '维修更换',
  '其他 / custom-loss-reorder': '丢失补订',
  '其他 / custom-scrap-remake': '报废补制',
  '其他': '其他',
} as const

export const otherReleaseReasonOptions = Object.entries(otherReleaseReasonLabels)
  .map(([value, label]) => ({ value, label }))

export function isPlannedOutsideReason(value: string) {
  return value === '其他' || value.startsWith('其他 / ')
}

export function releaseReasonCategoryLabel(category: string) {
  return category === '其他' ? '计划外' : category
}
