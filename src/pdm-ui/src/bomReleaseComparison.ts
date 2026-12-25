import type { BomItem, BomVersion, ReleasePackageSummary } from './types'
import { bomVersionLabel, packageRevisionLabel } from './drawingRevision'
import { u9UnitName } from './u9Units'

export interface BomComparisonSnapshot {
  id: string
  label: string
  packageNumber?: string
  releasedAt: string
  versionNumber: number
  items: BomItem[]
  release?: ReleasePackageSummary
}

export function releaseComparisonSnapshots(kind: BomVersion['kind'], versions: BomVersion[], packages: ReleasePackageSummary[]): BomComparisonSnapshot[] {
  const scopes = kind === 'Standard' ? ['StandardLongLead', 'StandardFormal', 'StandardSupplement']
    : kind === 'NonStandard' ? ['NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement']
      : ['ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement']
  const published = packages.filter(item => ['已发布', 'Published'].includes(item.state) && scopes.includes(item.scope))
  const versionsById = new Map(versions.filter(item => item.kind === kind).map(item => [item.id, item]))
  const coveredVersions = new Set<string>()
  const snapshots = published.map(item => {
    const versionId = kind === 'Standard' ? item.standardBomVersionId : kind === 'NonStandard' ? item.nonStandardBomVersionId : item.electricalBomVersionId
    if (versionId) coveredVersions.add(versionId)
    const version = versionId ? versionsById.get(versionId) : undefined
    return {
      id: `package:${item.id}`, label: version ? bomVersionLabel(version.label) : item.number, packageNumber: item.number,
      releasedAt: item.publishedAt || item.createdAt || '', versionNumber: version?.versionNumber ?? 0,
      items: kind === 'Standard' ? item.standardBomSnapshot : kind === 'NonStandard' ? item.nonStandardBomSnapshot : item.electricalBomSnapshot,
      release: item,
    }
  })
  // 历史正式版本可能没有关联发布包记录，仍使用其冻结版本，绝不回退到当前工作区。
  return [...snapshots, ...versions.filter(item => item.kind === kind && item.state === 'Released' && !coveredVersions.has(item.id))
    .map(item => ({ id: `version:${item.id}`, label: bomVersionLabel(item.label), releasedAt: item.releasedAt || item.createdAt, versionNumber: item.versionNumber, items: item.items }))]
    .sort(compareSnapshotTime)
}

export function compareSnapshotTime(a: BomComparisonSnapshot, b: BomComparisonSnapshot) {
  const time = (Date.parse(a.releasedAt) || 0) - (Date.parse(b.releasedAt) || 0)
  return time || a.versionNumber - b.versionNumber || a.id.localeCompare(b.id)
}

export type BomSnapshotDifference = 'base' | 'same' | 'added' | 'removed' | 'missing' | 'outside-scope' | 'changed'
export interface BomSnapshotCell {
  item?: BomItem
  status: BomSnapshotDifference
  changes: BomFieldChange[]
}
export interface BomFieldChange { field: keyof BomItem; label: string; before: string; after: string }
export interface BomSnapshotComparisonRow { key: string; material: BomItem; cells: BomSnapshotCell[]; hasDifference: boolean }

const fields: Array<[keyof BomItem, string]> = [
  ['quantity', '数量'], ['unit', '单位'], ['name', '名称'], ['specification', '型号'],
  ['brand', '品牌'], ['material', '材质'], ['surfaceTreatment', '表面处理'], ['heatTreatment', '热处理'],
  ['weight', '重量'], ['remark', '备注'], ['isWearPart', '易损件'], ['impactStage', '关键阶段'],
  ['engineeringKitCode', '套件料号'], ['engineeringKitVersionNumber', '套件版本'],
]
const normalized = (value: unknown) => value == null || value === false || String(value).trim() === '' ? ''
  : typeof value === 'number' ? String(Number(value.toFixed(4))) : String(value).trim()
function display(field: keyof BomItem, value: unknown) {
  if (field === 'isWearPart') return value ? '是' : '否'
  if (field === 'impactStage') return value === 'Assembly' ? '装配' : value === 'Commissioning' ? '调试' : '—'
  if (field === 'unit') return u9UnitName(normalized(value).replace(/^\d{1,2}$/, code => code.padStart(3, '0'))) || '—'
  return normalized(value) || '—'
}

export function snapshotQuantityKind(snapshot: BomComparisonSnapshot) {
  return snapshot.release?.scope.endsWith('LongLead') ? '本次下发' : '单套数量'
}

function isPartialSnapshot(snapshot: BomComparisonSnapshot) {
  return snapshotQuantityKind(snapshot) === '本次下发' || !!snapshot.release?.rootDocumentId
}

export function snapshotScopeLabel(snapshot: BomComparisonSnapshot) {
  if (snapshotQuantityKind(snapshot) === '本次下发') return '长交期包'
  return snapshot.release?.rootDocumentId ? '按总装范围' : ''
}

export function snapshotDrawingRevision(item: BomItem | undefined, snapshot: BomComparisonSnapshot) {
  if (!item?.sourceDocumentId) return ''
  if (snapshot.release?.versionBindings?.some(binding => binding.documentId === item.sourceDocumentId)) {
    const revision = packageRevisionLabel(item, snapshot.release)
    return /^(?:S|E)-/i.test(revision) ? '待核对' : revision
  }
  return item.revision || '待核对'
}

export function indexSnapshotMaterials(snapshot: BomComparisonSnapshot) {
  const result = new Map<string, BomItem>()
  snapshot.items.filter(item => !item.manuallyExcluded && !item.pendingClassification && !item.releaseExcluded).forEach((item, index) => {
    const code = item.drawingNumber.trim().toLocaleUpperCase()
    const key = code ? `code:${code}` : item.sourceDocumentId ? `document:${item.sourceDocumentId}:${item.sourceConfiguration || ''}`
      : item.id ? `id:${item.id}` : `manual:${item.name}:${item.specification || ''}:${item.brand || ''}:${index}`
    const existing = result.get(key)
    result.set(key, existing ? { ...existing, quantity: Number((existing.quantity + item.quantity).toFixed(4)) } : item)
  })
  return result
}

export function compareReleaseSnapshots(snapshots: BomComparisonSnapshot[], baselineId = snapshots[0]?.id,
  indexed = snapshots.map(indexSnapshotMaterials)) {
  const baselineIndex = Math.max(0, snapshots.findIndex(snapshot => snapshot.id === baselineId))
  const baseline = snapshots[baselineIndex]
  const counts = snapshots.map(() => ({ added: 0, changed: 0, removed: 0 }))
  const rows: BomSnapshotComparisonRow[] = []
  if (!baseline) return { rows, counts }
  const baselineIsPartial = isPartialSnapshot(baseline)
  const baselineRoot = baseline.release?.rootDocumentId?.toLowerCase() ?? ''
  const baselineQuantityKind = snapshotQuantityKind(baseline)
  const columns = snapshots.map(snapshot => {
    const sameRoot = (snapshot.release?.rootDocumentId?.toLowerCase() ?? '') === baselineRoot
    const quantityKind = snapshotQuantityKind(snapshot)
    // 同一总装的两份正式快照覆盖同一范围，可以判断增删。
    const sameCompleteScope = sameRoot && quantityKind === '单套数量' && baselineQuantityKind === '单套数量'
    return { canAssessRemoval: sameCompleteScope, canAssessAddition: sameCompleteScope || !baselineIsPartial,
      compareQuantity: sameRoot && quantityKind === baselineQuantityKind }
  })
  const materials = new Map<string, BomItem>(indexed[baselineIndex])
  for (const items of indexed) {
    for (const [key, item] of items) if (!materials.has(key)) materials.set(key, item)
  }
  for (const [key, material] of materials) {
    const base = indexed[baselineIndex]?.get(key)
    let hasDifference = false
    const cells = indexed.map((items, index): BomSnapshotCell => {
      const item = items.get(key)
      const column = columns[index]!
      if (index === baselineIndex) return { item, status: item ? 'base' : 'missing', changes: [] }
      if (!item && (!base || !column.canAssessRemoval)) return { status: 'missing', changes: [] }
      if (!base && !column.canAssessAddition) return { item, status: 'outside-scope', changes: [] }
      if (!item) {
        counts[index]!.removed++
        hasDifference = true
        return { status: 'removed', changes: [] }
      }
      if (!base) {
        counts[index]!.added++
        hasDifference = true
        return { item, status: 'added', changes: [] }
      }
      const changes: BomFieldChange[] = []
      for (const [field, label] of fields) {
        // 长交期快照保存实际下发量，正式版本保存单套数量。
        if (field === 'quantity' && !column.compareQuantity || base[field] === item[field]) continue
        const before = display(field, base[field])
        const after = display(field, item[field])
        if (before !== after) changes.push({ field, label, before, after })
      }
      if (changes.length) {
        counts[index]!.changed++
        hasDifference = true
      }
      return { item, status: changes.length ? 'changed' : 'same', changes }
    })
    rows.push({ key, material, cells, hasDifference })
  }
  const order = new Intl.Collator('zh-CN', { numeric: true })
  rows.sort((a, b) => order.compare(a.material.drawingNumber, b.material.drawingNumber) || a.key.localeCompare(b.key))
  return { rows, counts }
}
