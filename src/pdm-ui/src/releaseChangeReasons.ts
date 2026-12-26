import type { ReleasePackageSummary } from './types'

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

type ReleaseReasons = Pick<ReleasePackageSummary, 'changeReason' | 'changeReasonSelections'>

// 新单保存原因编码及当时的名称。旧单仅有中文分号分隔的正文，具体原因里仍可能带有斜线。
function releaseReasonEntries(pack: ReleaseReasons) {
  if (pack.changeReasonSelections?.length) {
    return pack.changeReasonSelections.map(item => {
      if (item.categoryCode === 'FormalSupplement') return { key: '正式补充', label: '正式补充' }
      if (item.categoryCode === 'Other' && item.reasonCode === 'Other') return { key: '其他', label: item.detail || '' }
      const custom = item.reasonCode.startsWith('custom-')
      return {
        key: `${item.category} / ${custom ? item.reasonCode : item.reason}`,
        label: item.reason,
      }
    })
  }
  return (pack.changeReason ?? '').split('；').map(part => part.trim()).filter(Boolean).map(key => {
    if (key === '其他') return { key, label: '' }
    const label = key.includes(' / ') ? key.slice(key.indexOf(' / ') + 3).trim() : key
    return key.startsWith('其他 / ') && !label.startsWith('custom-') ? { key: '其他', label } : { key, label }
  })
}

export function releaseReasonDraft(pack: ReleaseReasons) {
  const entries = releaseReasonEntries(pack)
  return {
    selected: [...new Set(entries.map(entry => entry.key))],
    other: entries.find(entry => entry.key === '其他')?.label || '',
  }
}

export function releaseReasonLabel(key: string, label: string) {
  if (!label.startsWith('custom-')) return label
  return otherReleaseReasonOptions.find(option => option.value === key)?.label ?? '自定义原因'
}

export function groupedReleaseReasons(pack: ReleaseReasons, labels?: Record<string, string>) {
  const grouped = new Map<string, string[]>()
  for (const { key, label } of releaseReasonEntries(pack)) {
    const category = key === '正式补充' ? '发布性质' : isPlannedOutsideReason(key) ? '计划外'
      : key.includes(' / ') ? key.split(' / ')[0] : '原因'
    const frozenLabel = key.includes(' / custom-') && !label.startsWith('custom-') ? label : undefined
    const text = key === '其他' ? label || '其他' : releaseReasonLabel(key, frozenLabel || labels?.[key] || label)
    const values = grouped.get(category) ?? []
    values.push(text)
    grouped.set(category, values)
  }
  return [...grouped].map(([category, values]) => ({ category, text: values.join('、') }))
}
