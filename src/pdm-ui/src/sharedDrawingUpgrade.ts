import { drawingRevisionLabel, isWorkRevision } from './drawingRevision'
import { releaseInstanceIds } from './frozenBomChanges'
import { isMaterialCopy } from './materialCopy'
import type { BomItem, DrawingReviewCandidate, ReleasePackageSummary } from './types'

type Binding = NonNullable<ReleasePackageSummary['versionBindings']>[number]
export interface SharedDrawingUpgrade {
  key: string
  items: BomItem[]
  changes: { item: BomItem; drawing: string; before: string; after: string }[]
}

function formalVersion(binding?: Binding) {
  return binding?.targetRevision || (binding && drawingRevisionLabel(binding.revision).replace(/-D$/, ''))
}

// 图纸候选由服务端按模型汇总，只带首行配置。原件和副本仍按各自配置核对。
// 累计 BOM 快照里未勾选的物料并未随包重新下发。
export function sharedDrawingUpgrades(items: BomItem[], candidates: DrawingReviewCandidate[], history: ReleasePackageSummary[]) {
  const groups = new Map<string, SharedDrawingUpgrade>()
  if (!items.some(isMaterialCopy)) return groups
  const byModel = new Map<string, BomItem[]>()
  for (const item of items) {
    if (!item.sourceDocumentId || item.kind && item.kind !== 'NonStandard' || item.manuallyExcluded || item.pendingRemoval
      || item.pendingClassification || item.manualUnmatched || item.releaseConfirmation || item.releaseExcluded) continue
    const key = item.sourceDocumentId
    const rows = byModel.get(key) ?? []
    rows.push(item)
    byModel.set(key, rows)
  }
  const published = history.filter(p => ['已发布', 'Published'].includes(p.state)
    && ['NonStandardWithDrawing', 'NonStandardSupplement', 'LegacyCombined'].includes(p.scope))
    .sort((a, b) => (b.publishedAt || b.createdAt || '').localeCompare(a.publishedAt || a.createdAt || ''))
  const deliveries = new Map<string, Map<string, Binding>>()
  const origins = new Map<string, Map<string, Binding>>()
  for (const release of published) {
    const drawings = new Map(release.versionBindings?.filter(b => b.publish).map(b => [b.documentId, b]))
    origins.set(release.id, drawings)
    if (!drawings.size) continue
    for (const id of release.selectedBomItemIds ?? []) {
      if (!deliveries.has(id)) deliveries.set(id, drawings)
    }
  }
  const byDrawing = new Map<string, DrawingReviewCandidate[]>()
  for (const candidate of candidates) {
    if (!candidate.drawingDocumentId || candidate.isReferenceOnly || !candidate.modelDocumentId) continue
    const drawings = byDrawing.get(candidate.modelDocumentId) ?? []
    drawings.push(candidate)
    byDrawing.set(candidate.modelDocumentId, drawings)
  }
  for (const [key, rows] of byModel) {
    const copies = rows.filter(isMaterialCopy)
    if (!copies.length) continue
    const originals = rows.filter(item => !isMaterialCopy(item))
    const group: SharedDrawingUpgrade = { key, items: [], changes: [] }
    const affected = new Set<BomItem>()
    for (const candidate of byDrawing.get(key) ?? []) {
      const documentId = candidate.drawingDocumentId!
      const revision = candidate.drawingRevision?.trim() ?? ''
      const promotion = isWorkRevision(revision) && candidate.hasUnreleasedDrawingChanges !== false
        || !revision && candidate.hasUnreleasedDrawingChanges
      const target = revision ? drawingRevisionLabel(revision).replace(/-D$/, '') : '待确认'
      const lastVersion = (item: BomItem) => {
        for (const id of releaseInstanceIds(item)) {
          const latest = deliveries.get(id)?.get(documentId)
          if (latest) return formalVersion(latest)
        }
        return formalVersion(origins.get(item.copiedFromReleasePackageId ?? '')?.get(documentId))
      }
      const previous = /^([A-Z])-W\d+$/i.exec(revision)?.[1]
      const linked = promotion ? copies : copies.filter(copy => {
        const former = lastVersion(copy)
        return former && /^[A-Z]$/.test(former) && /^[A-Z]$/.test(target) && former < target
      })
      if (!linked.length) continue
      const configs = new Set(linked.map(copy => copy.sourceConfiguration))
      const required = promotion ? originals : originals.filter(item => configs.has(item.sourceConfiguration))
      for (const item of [...required, ...linked]) {
        affected.add(item)
        const before = lastVersion(item) || previous || (promotion ? '待确认' : target)
        group.changes.push({ item, drawing: candidate.drawingNumber, before, after: target })
      }
    }
    if (!affected.size) continue
    group.items = [...affected]
    for (const item of group.items) for (const id of releaseInstanceIds(item)) groups.set(id, group)
  }
  return groups
}

export function selectedDrawingUpgrades(groups: Map<string, SharedDrawingUpgrade>, selected: string[]) {
  const ids = new Set(selected)
  const active = new Set(selected.map(id => groups.get(id)).filter((g): g is SharedDrawingUpgrade => !!g))
  const incomplete = [...active].some(group => {
    const originals = new Set(group.items.filter(item => !isMaterialCopy(item)).map(item => item.sourceConfiguration))
    return group.items.some(item => !originals.has(item.sourceConfiguration)
      || !releaseInstanceIds(item).length || !releaseInstanceIds(item).every(id => ids.has(id)))
  })
  return { active: [...active], incomplete }
}
