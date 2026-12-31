import type { BomItem, ReleasePackageSummary } from './types'
import type { BomSetConfigurationSheet } from './bomSetConfigurations'
import { releaseMaterialKey } from './releaseEarlyCredits'
import { copyDescription, copyKey, isMaterialCopy, sameBomInstance } from './materialCopy'

export const releaseQuantity = (value: number) => Number(value.toFixed(8))
export const releaseInstanceIds = (item: BomItem): string[] => item.summaryItemIds?.length
  ? item.summaryItemIds : item.id ? [item.id] : []

type DemandMap = Readonly<Record<string, number>>
export function releaseItemTotal(item: BomItem, multiplier: number, totals?: DemandMap | null) {
  const ids = releaseInstanceIds(item)
  if (totals && ids.length && ids.every(id => totals[id] != null))
    return releaseQuantity(ids.reduce((sum, id) => sum + totals[id]!, 0))
  return releaseQuantity(Number(item.quantity) * (item.sourceQuantityState?.history ? 1 : multiplier))
}

/** 只重算已经发布的套数。配置内按同一料号和单位核算，整组在配置外时保留原按物料逻辑。 */
export function configuredSupplementTotals(sheet: BomSetConfigurationSheet, baseline: BomItem[],
  frozen: DemandMap | null | undefined, multiplier: number) {
  const totals: Record<string, number> = {}
  let published = false
  for (const config of sheet.configurations) {
    const sets = config.publishedSets ?? 0
    if (!sets) continue
    published = true
    for (const { bomItemId, quantity } of config.items)
      totals[bomItemId] = releaseQuantity((totals[bomItemId] ?? 0) + quantity * sets)
  }
  if (!published) return
  const materials = new Set(sheet.availableItems.filter(item => item.id && totals[item.id] != null).map(frozenMaterialKey))
  const previous = new Map(baseline.map(item => [item.id, item]))
  for (const item of sheet.availableItems) {
    const id = item.id
    if (!id || totals[id] != null) continue
    if (materials.has(frozenMaterialKey(item))) {
      totals[id] = 0
      continue
    }
    const old = previous.get(id)
    totals[id] = old && frozen?.[id] != null && old.quantity === item.quantity && frozenMaterialKey(old) === frozenMaterialKey(item)
      ? frozen[id] : releaseItemTotal(item, multiplier)
  }
  return { totals, materials }
}
export const itemKey = (item: BomItem) => `${(item.drawingNumber || `${item.name}|${item.specification}`).trim().toLocaleLowerCase()}|${item.unit?.trim().toLocaleLowerCase() ?? ''}`
const comparedFields: Array<{ key: keyof BomItem; label: string }> = [
  { key: 'kind', label: '分类' }, { key: 'unit', label: '单位' }, { key: 'drawingNumber', label: '物料编码' },
  { key: 'name', label: '名称' }, { key: 'specification', label: '型号' }, { key: 'remark', label: '备注' },
  { key: 'brand', label: '品牌' }, { key: 'material', label: '材质' }, { key: 'surfaceTreatment', label: '表面处理' },
  { key: 'heatTreatment', label: '热处理' }, { key: 'weight', label: '重量' }, { key: 'quantity', label: '数量' }, { key: 'revision', label: '版本' },
]
const fieldValue = (item: BomItem, key: keyof BomItem) => String(item[key] ?? '').trim()
const itemSignature = (item: BomItem) => JSON.stringify(comparedFields.map(field => fieldValue(item, field.key)))
function isFormalRevisionPromotion(previous: string, current: string) {
  const work = /^(?:([A-Z]+)-)?W1$/i.exec(previous)
  return Boolean(work && current.toUpperCase() === (work[1]?.toUpperCase() ?? 'A'))
}
export function changedRows(current: BomItem[], previous: BomItem[], multiplier = 1, previousMultiplier = 1,
  targets?: DemandMap, baseline?: DemandMap | null) {
  const remaining = new Set(previous)
  const matches = new Map<BomItem, BomItem>()
  const sameContext = (item: BomItem, old: BomItem) => (item.engineeringKitReferenceId ?? '') === (old.engineeringKitReferenceId ?? '')
    && (!(isMaterialCopy(item) || isMaterialCopy(old)) || sameBomInstance(item, old))
  // Reserve stable identities first, so repeated material codes cannot consume another instance's baseline.
  for (const item of current) {
    const match = [...remaining].find(old => Boolean(item.id) && old.id === item.id)
    if (match) { matches.set(item, match); remaining.delete(match) }
  }
  for (const item of current.filter(row => !matches.has(row))) {
    const match = [...remaining].find(old => Boolean(item.releaseTrackingId) && old.releaseTrackingId === item.releaseTrackingId)
    if (match) { matches.set(item, match); remaining.delete(match) }
  }
  // 汇总代表实例或料号可能在重新提取后改变，来源模型和配置仍能识别同一零件。
  for (const item of current.filter(row => !matches.has(row) && row.summaryItemIds?.length)) {
    const candidates = [...remaining].filter(old => sameContext(item, old) && Boolean(item.sourceDocumentId) && old.sourceDocumentId === item.sourceDocumentId
      && old.sourceConfiguration === item.sourceConfiguration && old.unit === item.unit)
    if (candidates.length === 1 && current.filter(row => !matches.has(row) && sameContext(item, row) && row.sourceDocumentId === item.sourceDocumentId
      && row.sourceConfiguration === item.sourceConfiguration && row.unit === item.unit).length === 1) {
      matches.set(item, candidates[0]!); remaining.delete(candidates[0]!)
    }
  }
  for (const item of current.filter(row => !matches.has(row))) {
    const match = [...remaining].find(old => sameContext(item, old) && Boolean(item.sourceDocumentId && item.sourceInstancePath)
      && old.sourceDocumentId === item.sourceDocumentId && old.sourceInstancePath === item.sourceInstancePath
      && old.sourceConfiguration === item.sourceConfiguration)
      ?? [...remaining].find(old => sameContext(item, old) && itemSignature(old) === itemSignature(item))
    if (match) { matches.set(item, match); remaining.delete(match) }
  }
  for (const item of current.filter(row => !matches.has(row))) {
    const candidates = [...remaining].filter(old => sameContext(item, old) && itemKey(old) === itemKey(item))
    if (candidates.length === 1 && current.filter(row => !matches.has(row) && sameContext(item, row) && itemKey(row) === itemKey(item)).length === 1) {
      matches.set(item, candidates[0]!); remaining.delete(candidates[0]!)
    }
  }
  const rows: Array<{ item: BomItem; previousItem?: BomItem; change: string; details: string[] }> = []
  for (const item of current) {
    const old = matches.get(item)
    const origin = item.sourceQuantityState?.history
    if (!old && origin && (!item.isHistoricalRestricted || item.historicalBaselineUnchanged === true)) {
      // 本行尚未进入 PLM 冻结快照。只对相同料号及单位抵扣原始总量，不能再乘项目套数。
      const original = { ...item, drawingNumber: origin.code ?? item.drawingNumber, unit: origin.unit ?? item.unit }
      const sameMaterial = releaseMaterialKey(original) === releaseMaterialKey(item)
      const before = sameMaterial ? Number(origin.total) : 0
      const after = releaseItemTotal(item, multiplier, targets)
      if (sameMaterial && before === after && item.historicalBaselineUnchanged !== false) continue
      const detail = !sameMaterial ? '历史基线的料号或单位已改变，原数量不抵扣'
        : before === after ? '历史基线物料属性已修改' : `历史基线数量：${before} → ${after}`
      rows.push({ item, previousItem: { ...original, quantity: before }, change: '修改', details: [detail] })
      continue
    }
    if (!old) { rows.push({ item, change: '新增', details: [isMaterialCopy(item) ? copyDescription(item) : '上一发布版不存在此项'] }); continue }
    const before = releaseItemTotal(old, previousMultiplier, baseline)
    const after = releaseItemTotal(item, multiplier, targets)
    const value = (row: BomItem, key: keyof BomItem, total: number) => key === 'quantity' ? String(total) : fieldValue(row, key)
    const details = comparedFields.filter(field => value(old, field.key, before) !== value(item, field.key, after)
      && !(field.key === 'revision' && isFormalRevisionPromotion(fieldValue(old, field.key), fieldValue(item, field.key))))
      .map(field => `${field.label}：${value(old, field.key, before) || '—'} → ${value(item, field.key, after) || '—'}`)
    if (!targets && !item.sourceQuantityState?.history && multiplier !== previousMultiplier) details.unshift(`整套倍率：×${previousMultiplier} → ×${multiplier}`)
    if (details.length) rows.push({ item, previousItem: old, change: '修改', details })
  }
  rows.push(...[...remaining].map(item => ({ item, previousItem: item, change: '删除', details: ['当前发布范围已移除此项'] })))
  return rows
}
export const frozenMaterialKey = (item: BomItem) => {
  const materialCode = item.drawingNumber?.trim().toLocaleLowerCase()
  return materialCode ? `material:${releaseMaterialKey(item).toLocaleLowerCase()}` : `item:${item.id?.toLocaleLowerCase() ?? ''}`
}
export const frozenSummaryKey = (item: BomItem) => {
  if (isMaterialCopy(item)) return copyKey(item)
  if (item.drawingNumber?.trim() || !item.sourceDocumentId) return frozenMaterialKey(item)
  return ['document', item.sourceDocumentId, item.sourceConfiguration, item.kind, item.unit,
    item.name, item.specification, item.brand, item.material, item.surfaceTreatment,
    item.weight, item.remark, item.revision]
    .map(value => String(value ?? '').trim().toLocaleLowerCase()).join('|')
}

function summarizeFrozenItems(items: BomItem[]) {
  const groups = new Map<string, BomItem>()
  for (const item of items) {
    const key = frozenSummaryKey(item)
    const existing = groups.get(key)
    if (existing) {
      existing.quantity = Number(existing.quantity) + Number(item.quantity)
      existing.summaryItemIds!.push(...releaseInstanceIds(item))
    } else groups.set(key, { ...item, summaryItemIds: [...releaseInstanceIds(item)] })
  }
  return [...groups.values()].map(item => ({ ...item, engineeringKitReferenceId: undefined }))
}
function frozenScopedChanges(rows: ReturnType<typeof changedRows>, items: BomItem[], previous: BomItem[], release: ReleasePackageSummary) {
  const selected = new Set(release.selectedBomItemIds ?? [])
  const removed = new Set(release.confirmedRemovedBomItemIds ?? [])
  const result = rows.filter(row => !row.item.releaseConfirmation && (!selected.size && !removed.size
    || releaseInstanceIds(row.item).some(id => selected.has(id))
    || releaseInstanceIds(row.previousItem ?? row.item).some(id => removed.has(id))))
  if (release.scope === 'NonStandardSupplement') {
    for (const item of items) {
      if (item.releaseConfirmation || !releaseInstanceIds(item).some(id => selected.has(id))
        || result.some(row => row.item === item || !!item.id && row.item.id === item.id)) continue
      result.push({ item, previousItem: previous.find(old => frozenSummaryKey(old) === frozenSummaryKey(item)),
        change: '修改', details: ['图纸纳入本次发布（以冻结版本为准）'] })
    }
  }
  return result
}

export function frozenBomChanges(release: ReleasePackageSummary, current: BomItem[], baseline: BomItem[], previousMultiplier: number,
  previousQuantities?: Record<string, number> | null) {
  let multiplier = release.wholeSetMultiplier ?? 1
  const quantities = release.setSelection?.demandQuantities
  if (quantities || previousQuantities) {
    const apply = (rows: BomItem[], totals: typeof quantities, factor: number) => rows.map(item => ({
      ...item, quantity: releaseItemTotal(item, factor, totals),
    }))
    current = apply(current, quantities, multiplier)
    baseline = apply(baseline, previousQuantities, previousMultiplier)
    multiplier = previousMultiplier = 1
  }
  const previousItems = summarizeFrozenItems(baseline)
  const previous = new Map(previousItems
    .map(item => [frozenSummaryKey(item), item]))
  const items = summarizeFrozenItems(current)
  const rows = items.flatMap(item => {
    const key = frozenSummaryKey(item)
    const old = previous.get(key)
    previous.delete(key)
    // 冻结行已通过服务端变化校验。同量的属性变更也要在审批、回看和导出中保留。
    const row = !old && item.sourceQuantityState?.history ? { ...item, historicalBaselineUnchanged: false } : item
    return changedRows([row], old ? [old] : [], multiplier, previousMultiplier)
  })
  return frozenScopedChanges([...rows, ...changedRows([], [...previous.values()], multiplier, previousMultiplier)], items, previousItems, release)
    .map(row => ({...row,
      item: {...row.item,quantity:releaseItemTotal(row.item, row.change === '删除' ? previousMultiplier : multiplier)},
      previousItem: row.previousItem ? {...row.previousItem,quantity:releaseItemTotal(row.previousItem, previousMultiplier)} : undefined,
    }))
}

export function frozenNetChange(row: ReturnType<typeof frozenBomChanges>[number], earlyCredit: number) {
  return releaseQuantity((row.change === '删除' ? 0 : row.item.quantity) - (row.previousItem?.quantity ?? 0) - earlyCredit)
}

export function previousReleaseBaseline(kind: string, selected: ReleasePackageSummary | null, history: ReleasePackageSummary[], includeLegacy = false) {
  const scopes = kind === 'Standard' ? ['StandardFormal','StandardSupplement']
    : kind === 'NonStandard' ? ['NonStandardWithDrawing','NonStandardSupplement'] : ['ElectricalFormal','ElectricalSupplement']
  const time = selected?.publishedAt
  return history.filter(item => item.state === '已发布' && (scopes.includes(item.scope) || includeLegacy && item.scope === 'LegacyCombined') && item.id !== selected?.id
    && (!selected?.rootDocumentId || !item.rootDocumentId || item.rootDocumentId === selected.rootDocumentId)
    && (!time || Date.parse(item.publishedAt || item.createdAt || '') < Date.parse(time)
      || Date.parse(item.publishedAt || item.createdAt || '') === Date.parse(time)
        && (!selected?.publishedAt || Date.parse(item.createdAt || '') < Date.parse(selected.createdAt || '')
          || item.createdAt === selected.createdAt && item.number.localeCompare(selected.number) < 0)))
    .sort((left,right) => Date.parse(right.publishedAt || '') - Date.parse(left.publishedAt || '')
      || Date.parse(right.createdAt || '') - Date.parse(left.createdAt || '') || right.number.localeCompare(left.number))[0]
}
