import type { BomItem, BomVersion, ReleasePackageSummary, VersionAlignmentStatus } from './types'
import { u9UnitOptions } from './u9Units'
import { isMaterialCopy, sameBomInstance } from './materialCopy'

export function drawingRevisionLabel(revision?: string | null): string {
  const original = revision?.trim() || ''
  if (!original) return '—'
  const dirty = original.endsWith('*') ? '*' : ''
  const value = original.replace(/\*+$/, '').toUpperCase()
  const work = /^(?:([A-Z])-)?W[1-9]\d*$/.exec(value)
  if (!work) return /^[A-Z]$/.test(value) ? value + dirty : original
  const previous = work[1]
  if (previous === 'Z') return `版次已达 Z（待处理）${dirty}`
  const next = previous ? String.fromCharCode(previous.charCodeAt(0) + 1) : 'A'
  return `${next}-D${dirty}`
}

export function drawingRevisionHint(revision: string, label = drawingRevisionLabel(revision)): string {
  if (/^[A-Z]-D\*?$/.test(label)) {
    const previous = /^([A-Z])-W[1-9]\d*\*?$/i.exec(revision?.trim() ?? '')?.[1]?.toUpperCase()
    return previous ? `修订中；当前生产使用 ${previous} 版` : '设计中；尚未正式发布'
  }
  return /^[A-Z]\*?$/.test(label) ? '已发布' : label
}

type DrawingVersionInfo = { drawingVersion?: string; drawingVersionNumber?: number | null; publishedVersion?: string; version?: string }
export function documentDrawingVersion(value: DrawingVersionInfo): string {
  if (value.drawingVersionNumber && value.drawingVersionNumber > 0) return `V${value.drawingVersionNumber}`
  return value.drawingVersion || (value.version === '—' ? '未存档' : '待核对')
}
export function documentPublishedVersion(value: DrawingVersionInfo): string {
  return value.publishedVersion || '未发布'
}
export function documentVersionSummary(value: DrawingVersionInfo): string {
  return `图纸版本 ${documentDrawingVersion(value)} · 发布版本 ${documentPublishedVersion(value)}`
}

type RevisionItem = Pick<BomItem, 'kind' | 'revision' | 'sourceDocumentId' | 'displayRevision'> & Partial<Pick<BomItem, 'id' | 'drawingNumber' | 'unit' | 'summaryItemIds' | 'releaseTrackingId' | 'source' | 'copiedFromBomItemId' | 'isPublishedInBom'>>
export const isWorkRevision = (revision: string) => /^(?:[A-Z]-)?W[1-9]\d*$/i.test(revision)
const releasedLabel = (revision: string) => !revision?.trim() || isWorkRevision(revision) ? '未发布' : revision
export const bomVersionLabel = (value?: string | null) => value?.trim().replace(/-B(?=\d+$)/, '-V') || ''
export function packageRevisionLabel(item: RevisionItem, release: ReleasePackageSummary): string {
  const binding = item.sourceDocumentId ? release.versionBindings?.find(row => row.documentId === item.sourceDocumentId) : undefined
  const published = release.state === '已发布' || release.state === 'Published'
  const standard = item.kind === 'Standard' || release.scope.startsWith('Standard')
  const material = standard || item.kind === 'Electrical' || release.scope.startsWith('Electrical')
  const unavailable = material
    ? bomVersionLabel(standard ? release.standardBomRevision : release.electricalBomRevision) || (published ? 'BOM发布版本待核对' : '待发布')
    : '未发布'
  if (binding) {
    if (published && binding.publish) {
      const previous = /^(?:([A-Z])-)?W[1-9]\d*$/i.exec(binding.revision)
      return binding.targetRevision || (previous ? previous[1] ? String.fromCharCode(previous[1].toUpperCase().charCodeAt(0) + 1) : 'A' : binding.revision)
    }
    return isWorkRevision(binding.revision) ? binding.previousReleasedRevision || unavailable : releasedLabel(binding.revision)
  }
  if (!material && published && item.sourceDocumentId && isWorkRevision(item.revision)
    && ['NonStandardWithDrawing', 'NonStandardSupplement', 'LegacyCombined'].includes(release.scope)) return '历史版次待核对'
  return material && (isWorkRevision(item.revision) || !item.revision?.trim()) ? unavailable : releasedLabel(item.revision)
}

export function packageRevisionHint(item: RevisionItem, release: ReleasePackageSummary): string {
  const label = packageRevisionLabel(item, release)
  const standard = item.kind === 'Standard' || release.scope.startsWith('Standard')
  if ((standard || item.kind === 'Electrical' || release.scope.startsWith('Electrical'))
    && label === bomVersionLabel(standard ? release.standardBomRevision : release.electricalBomRevision))
    return `${standard ? '标准件' : '电气件'}BOM${['已发布', 'Published'].includes(release.state) ? '发布版本' : '拟发布版本'}：${label}；取自本次发布包冻结记录`
  return `${drawingRevisionHint(item.revision, label)}；存档版本：${item.revision?.trim() || '—'}`
}

// 累计快照也含本次未下发的原件或复制件。共用图纸时按本次选中实例核对版次。
function includedInDelivery(item: BomItem, release: ReleasePackageSummary) {
  return !release.selectedBomItemIds?.length || !!item.id && release.selectedBomItemIds.includes(item.id)
    || !!item.summaryItemIds?.some(id => release.selectedBomItemIds.includes(id))
}

export function bomRevisionLabel(item: RevisionItem, packages: ReleasePackageSummary[] = [], versions: BomVersion[] = []): string {
  if (isMaterialCopy(item)) {
    const release = packages.filter(row => ['已发布', 'Published'].includes(row.state)
      && row.nonStandardBomSnapshot?.some(frozen => sameBomInstance(frozen, item) && includedInDelivery(frozen, row)))
      .sort((a, b) => (b.publishedAt || '').localeCompare(a.publishedAt || ''))[0]
    if (release) return packageRevisionLabel(item, release)
    return item.isPublishedInBom || versions.some(version => version.kind === 'NonStandard' && version.state === 'Released'
      && version.items.some(frozen => sameBomInstance(frozen, item)))
      ? item.displayRevision || releasedLabel(item.revision) : '未发布'
  }
  const bomDisplay = !!item.displayRevision && /^(?:S|E)-/i.test(item.displayRevision)
    && (packages.some(row => ['已发布', 'Published'].includes(row.state)) || versions.some(row => row.state === 'Released'))
  if ((item.kind === 'Standard' || item.kind === 'Electrical') && (!item.displayRevision || ['未发布', '—'].includes(item.displayRevision) || bomDisplay)) {
    if (!item.sourceDocumentId && item.revision?.trim() && !isWorkRevision(item.revision)) return item.revision
    const unitKey = (unit = '') => /^\d+$/.test(unit.trim()) ? unit.trim().padStart(3, '0')
      : unit.trim() === '件' ? '001' : u9UnitOptions.find(row => row.name === unit.trim())?.code || unit.trim()
    const matches = (row: BomItem) => !row.manuallyExcluded && !row.releaseExcluded && !row.pendingClassification
      && row.drawingNumber.trim().toUpperCase() === item.drawingNumber?.trim().toUpperCase() && unitKey(row.unit) === unitKey(item.unit)
      && [item.id, item.releaseTrackingId, ...item.summaryItemIds ?? []].some(id => !!id
        && [row.id, row.releaseTrackingId, ...row.summaryItemIds ?? []].includes(id))
    const released = packages.filter(row => row.state === '已发布' || row.state === 'Published')
      .sort((a, b) => (Date.parse(b.publishedAt || b.createdAt || '') || 0) - (Date.parse(a.publishedAt || a.createdAt || '') || 0))
    for (const release of released) {
      const snapshot = item.kind === 'Standard' ? release.standardBomSnapshot : release.electricalBomSnapshot
      const frozen = snapshot.find(matches)
      if (!frozen) continue
      const versionId = item.kind === 'Standard' ? release.standardBomVersionId : release.electricalBomVersionId
      const versionLabel = versions.find(version => version.id === versionId && version.state === 'Released')?.label
      return packageRevisionLabel({ ...frozen, kind: item.kind }, { ...release,
        standardBomRevision: release.standardBomRevision || (item.kind === 'Standard' ? versionLabel : undefined),
        electricalBomRevision: release.electricalBomRevision || (item.kind === 'Electrical' ? versionLabel : undefined) })
    }
    const version = versions.filter(row => row.kind === item.kind && row.state === 'Released').sort((a, b) => b.versionNumber - a.versionNumber).find(row => row.items.some(matches))
    if (version) {
      const frozen = version.items.find(matches)!
      return !frozen.revision?.trim() || isWorkRevision(frozen.revision) ? bomVersionLabel(version.label) : frozen.revision
    }
    if (bomDisplay) return releasedLabel(item.revision)
  }
  if (item.displayRevision) return item.displayRevision
  if (item.sourceDocumentId) {
    const release = packages.filter(row => row.state === '已发布' || row.state === 'Published')
      .sort((a, b) => (Date.parse(b.publishedAt || '') || 0) - (Date.parse(a.publishedAt || '') || 0))
      .find(row => row.versionBindings?.some(binding => binding.documentId === item.sourceDocumentId && binding.publish)
        && (!row.nonStandardBomSnapshot?.some(frozen => isMaterialCopy(frozen) && frozen.sourceDocumentId === item.sourceDocumentId
          && includedInDelivery(frozen, row))
          || row.nonStandardBomSnapshot.some(frozen => sameBomInstance(frozen, item) && includedInDelivery(frozen, row))))
    if (release) return packageRevisionLabel(item, release)
    return '未发布'
  }
  return releasedLabel(item.revision)
}

export function classifyVersionAlignment(latest: string, structure: string): VersionAlignmentStatus {
  if (latest === '—') return 'VersionConflict'
  if (structure === '—') return 'NotSnapshotted'
  if (latest === structure) return 'Synced'

  const latestOrder = revisionOrder(latest)
  const structureOrder = revisionOrder(structure)
  if (!latestOrder || !structureOrder) return 'VersionConflict'
  if (latestOrder[0] > structureOrder[0] || (latestOrder[0] === structureOrder[0] && latestOrder[1] > structureOrder[1])) {
    return 'StructureStale'
  }
  return 'VersionConflict'
}

function revisionOrder(value: string): [number, number] | null {
  const normalized = value.trim().toUpperCase()
  const workOnly = /^W(\d+)$/.exec(normalized)
  if (workOnly) return [0, Number(workOnly[1])]

  const released = /^([A-Z]+)(?:-W(\d+))?$/.exec(normalized)
  if (!released) return null
  const base = [...released[1]].reduce((total, letter) => total * 26 + letter.charCodeAt(0) - 64, 0)
  return [base, Number(released[2] ?? 0)]
}
