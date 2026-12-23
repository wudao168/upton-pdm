import type { DrawingReviewBadge, DrawingReviewCandidate, DrawingReviewPackage, ReleasePackageSummary } from './types'

export function drawingReviewCandidateBadge(candidate: DrawingReviewCandidate, packages: DrawingReviewPackage[]): DrawingReviewBadge {
  if (candidate.isReferenceOnly) return { label: '装配引用', tone: 'neutral' }
  const review = packages.find(value => ['InReview', 'PendingSupervisorApproval', 'ChangesRequested', 'WritingProperties', 'Approved'].includes(value.state)
    && value.items.some(item => candidate.drawingDocumentId ? item.drawingDocumentId === candidate.drawingDocumentId : item.modelDocumentId === candidate.modelDocumentId))
  const item = review?.items.find(value => candidate.drawingDocumentId ? value.drawingDocumentId === candidate.drawingDocumentId : value.modelDocumentId === candidate.modelDocumentId)
  const state = review?.state === 'WritingProperties' || review?.state === 'Approved' ? 'Marked' : item?.drawingState
  if (state === 'ChangesRequested') return { label: '已退回（待修改）', tone: 'danger' }
  if (candidate.state === 'InReview' && state === 'Approved' && review?.state === 'InReview')
    return { label: '已审核', tone: 'neutral' }
  if (candidate.state === 'InReview' && state) return { label: drawingReviewTargetStateLabel(state), tone: drawingReviewTargetStateTone(state) }
  return { label: ({ Ready: '待发起审核', InReview: '待审核', ApprovedCurrent: '已批准', Unavailable: '不可发起' } as const)[candidate.state], tone: drawingReviewCandidateStateTone(candidate.state) }
}

export function drawingReviewTreeBadges(candidates: DrawingReviewCandidate[], packages: DrawingReviewPackage[]): Record<string, DrawingReviewBadge> {
  const badges: Record<string, DrawingReviewBadge> = {}
  const priority: Record<string, number> = { '装配引用': 0, '已批准': 0, '不可发起': 1, '待发起审核': 2, '已审核': 3, '待批准': 3, '待审核': 4, '已退回（待修改）': 5 }
  for (const candidate of candidates) {
    const badge = drawingReviewCandidateBadge(candidate, packages)
    for (const id of [candidate.drawingDocumentId, candidate.modelDocumentId]) {
      if (id && (!badges[id] || priority[badge.label]! > priority[badges[id]!.label]!)) badges[id] = badge
    }
  }
  return badges
}

export function uniqueDrawingReviewCandidates(candidates: DrawingReviewCandidate[]) {
  return candidates.filter((candidate, index) => !candidate.isReferenceOnly && candidates.findIndex(other =>
    candidate.drawingDocumentId ? other.drawingDocumentId === candidate.drawingDocumentId : other.candidateId === candidate.candidateId) === index)
}

export function uniqueDrawingReviewItems(items: DrawingReviewPackage['items']) {
  return items.filter((item, index) => items.findIndex(other => item.drawingDocumentId
    ? other.drawingDocumentId === item.drawingDocumentId && other.drawingVersionId === item.drawingVersionId
    : other.id === item.id) === index)
}

const packageStateLabels: Record<DrawingReviewPackage['state'], string> = {
  InReview: '待审核',
  PendingSupervisorApproval: '待批准',
  ChangesRequested: '已退回（待修改）',
  WritingProperties: '已批准',
  Approved: '已批准',
  Stale: '版本冲突',
  Withdrawn: '已撤销',
}

const targetStateLabels: Record<DrawingReviewPackage['items'][number]['drawingState'], string> = {
  Pending: '待审核',
  ChangesRequested: '已退回（待修改）',
  Approved: '待批准',
  Marked: '已批准',
  NotRequired: '无需审核',
}

export function drawingReviewPackageStateLabel(state: DrawingReviewPackage['state']) {
  return packageStateLabels[state]
}

export function drawingReviewTargetStateLabel(state: DrawingReviewPackage['items'][number]['drawingState']) {
  return targetStateLabels[state]
}

export function drawingReviewAssignedReviewerPool(packageValue: DrawingReviewPackage | undefined) {
  return packageValue?.assignedReviewers ?? (packageValue?.assignedReviewer ? [packageValue.assignedReviewer] : [])
}

export type DrawingReviewTone = 'neutral' | 'pending' | 'warning' | 'success' | 'danger'

/** 阶段配色：待发起审核=灰、待审核=橙、待批准=蓝、已批准=绿、已退回=红。 */
export function drawingReviewTargetStateTone(state: DrawingReviewPackage['items'][number]['drawingState']): DrawingReviewTone {
  return ({ Pending: 'warning', ChangesRequested: 'danger', Approved: 'pending', Marked: 'success', NotRequired: 'neutral' } as const)[state]
}

export function drawingReviewCandidateStateTone(state: string): DrawingReviewTone {
  return ({ Ready: 'neutral', InReview: 'warning', ApprovedCurrent: 'success', Unavailable: 'neutral' } as Record<string, DrawingReviewTone>)[state] ?? 'neutral'
}

export function drawingReviewPackageStateTone(state: DrawingReviewPackage['state']): DrawingReviewTone {
  return ({
    InReview: 'warning',
    PendingSupervisorApproval: 'pending',
    ChangesRequested: 'danger',
    WritingProperties: 'success',
    Approved: 'success',
    Stale: 'danger',
    Withdrawn: 'neutral',
  } as const)[state]
}

export function drawingReviewAssignedReviewerLabel(
  packageValue: DrawingReviewPackage | undefined,
  displayUserName: (username?: string | null, emptyText?: string) => string,
) {
  if (!packageValue) return ''
  const usernames = drawingReviewAssignedReviewerPool(packageValue)
  const names = packageValue.assignedReviewerNames
    ?? (packageValue.assignedReviewerName ? [packageValue.assignedReviewerName] : [])
  if (!usernames.length) return '审核权限人员均可处理'
  return usernames.map((username, index) => names[index] || displayUserName(username)).join('、')
}

export function drawingsForMaterial(candidates: DrawingReviewCandidate[], ids: string[], modelId?: string | null) {
  const matches = candidates.filter(c => (c.bomItemId && ids.includes(c.bomItemId))
    || (modelId && c.modelDocumentId === modelId))
  return [...new Map(matches.map(c => [c.drawingDocumentId || c.candidateId, c])).values()]
}

export function indexReleaseDrawingReviews(packages: ReleasePackageSummary[]) {
  const byDrawing = new Map<string, Array<{ release: ReleasePackageSummary; item: NonNullable<ReleasePackageSummary['drawingReview']>['items'][number] }>>()
  const ordered = packages.filter(packageValue => packageValue.drawingReview && packageValue.state !== '草稿')
    .sort((left, right) => (right.createdAt ?? '').localeCompare(left.createdAt ?? ''))
  for (const release of ordered) {
    for (const item of release.drawingReview!.items) {
      if (!byDrawing.has(item.documentId)) byDrawing.set(item.documentId, [])
      byDrawing.get(item.documentId)!.push({ release, item })
    }
  }
  return byDrawing
}

export function releaseDrawingApprovalForMaterial(index: ReturnType<typeof indexReleaseDrawingReviews>, candidates: DrawingReviewCandidate[], ids: string[]) {
  if (!candidates.length || !ids.length) return
  const reviews = candidates.flatMap(candidate => {
    const matches = candidate.drawingDocumentId ? index.get(candidate.drawingDocumentId) : undefined
    const review = matches?.find(({ release, item }) => item.bomItemIds.some(id => ids.includes(id))
      && (candidate.drawingVersionId === item.versionId || release.state === '已发布'
        && candidate.drawingReleasedPackageId === release.id && candidate.drawingReleasedFromVersionId === item.versionId))
    return review ? [{ ...review, drawingNumber: candidate.drawingNumber }] : []
  })
  if (reviews.length !== candidates.length) return
  const title = reviews.map(({ release, item, drawingNumber }) => `${drawingNumber} · ${release.number} · ${item.status === 'Confirmed' ? '图纸已确认' : item.status === 'Issue' ? '图纸有待处理问题' : '图纸待确认'} · ${release.state}`).join('\n')
  if (reviews.some(({ release, item }) => item.status === 'Issue' || release.state === '已退回'))
    return { label: '图纸审核已退回', title, tone: 'danger' as const }
  if (reviews.every(({ release }) => release.state === '已发布'))
    return { label: '2D已批准', title, tone: 'success' as const }
  if (reviews.every(({ release, item }) => (!item.required || item.status === 'Confirmed') && ['发布中', '发布失败', '已发布'].includes(release.state))) {
    if (reviews.some(({ release }) => release.state === '发布失败'))
      return { label: '已审核 · 发布失败', title, tone: 'danger' as const }
    return { label: '已审核 · 发布中', title, tone: 'success' as const }
  }
  return { label: '发布图纸审核中', title, tone: 'warning' as const }
}
