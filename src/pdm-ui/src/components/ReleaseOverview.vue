<script setup lang="ts">
import ElectricalDrawingReleasePanel from './ElectricalDrawingReleasePanel.vue'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import { listReleasePreviewItems } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import { useProjectCenterAccess } from '../projectCenterAccess'
import { canFinalizePackage, useBomFinalizations } from '../useBomFinalizations'
import { canRetryReleasePreview, requiresReleasePreview, releasePreviewNeedsAttention, releasePreviewStateLabel, releasePreviewStateTag } from '../releasePreviewState'
import { releaseFailureMessage, releasePublishingMessage } from '../releaseFailureMessage'
import { frozenBomChanges, frozenSummaryKey, previousReleaseBaseline, releaseInstanceIds } from '../frozenBomChanges'
import type { BomItem, BomVersion, ManufacturingBomBaseline, PublishedElectricalDrawings, ReleasePackageSummary, ReleaseScope } from '../types'

type ReleaseBomKind = 'Standard' | 'NonStandard' | 'Electrical'

const props = defineProps<{
  releasePackages: ReleasePackageSummary[]
  username?: string
  versions: BomVersion[]
  baselines: ManufacturingBomBaseline[]
  pending?: boolean
  projectId?: string
  token?: string
  canManageRelease?: boolean
  alignDetailHeading?: boolean
  drawingRevision?: number
}>()
const emit = defineEmits<{
  open: [releasePackageId: string, origin?: ReleaseBomKind]
  openCategory: [kind: ReleaseBomKind]
  openElectrical: [releaseId: string]
  retryPreview: [releasePackageId: string]
  previewAttention: [projectId: string, hasIssue: boolean]
  headingLayout: [layout: { height: number; offset: number }]
  viewPublishedDrawings: [drawings: PublishedElectricalDrawings]
}>()

const { generalReleases, electricalReleases, electricalDrawingReleases } = useProjectCenterAccess()
const { canFinalize, ready: finalizationReady, busy: finalizing, failed: finalizationFailed,
  isFinalized, finalize, refreshFinalizations } = useBomFinalizations(props)
const expandedHistory = ref<Partial<Record<ReleaseBomKind, boolean>>>({})
watch(() => props.projectId, () => { expandedHistory.value = {} })
const retryRequestedId = ref('')
let previewRequestId = 0
onBeforeUnmount(() => { previewRequestId++ })

function openRecord(release: ReleasePackageSummary, kind: ReleaseBomKind) {
  if (release.scope === 'LegacyCombined') emit('open', release.id, kind)
  else emit('open', release.id)
}

function requestConversionRetry(releasePackageId: string) {
  retryRequestedId.value = releasePackageId
  emit('retryPreview', releasePackageId)
}

const releasePercent = new Intl.NumberFormat('zh-CN', { style: 'percent', maximumFractionDigits: 1 })

function releaseSnapshot(release: ReleasePackageSummary, kind: ReleaseBomKind) {
  if (kind === 'Standard') return release.standardBomSnapshot
  if (kind === 'NonStandard') return release.nonStandardBomSnapshot
  return release.electricalBomSnapshot
}

function releaseRowKeys(snapshot: BomItem[], itemIds: string[]) {
  const selected = new Set(itemIds)
  const unmatched = new Set(selected)
  const rows = new Set<string>()
  for (const item of snapshot) {
    if (item.manuallyExcluded || item.releaseExcluded || item.pendingRemoval || item.releaseConfirmation) continue
    if (selected.size) {
      const ids = item.id ? [item.id, ...releaseInstanceIds(item)] : releaseInstanceIds(item)
      if (!ids.some(id => selected.has(id))) continue
      for (const id of ids) unmatched.delete(id)
    }
    rows.add(frozenSummaryKey(item))
  }
  return unmatched.size ? null : rows
}

function materialReleaseRows(kind: ReleaseBomKind, release: ReleasePackageSummary, history: ReleasePackageSummary[]) {
  const snapshot = releaseSnapshot(release, kind)
  const selected = release.selectedBomItemIds ?? []
  if (release.scope !== `${kind}Supplement`) return releaseRowKeys(snapshot, selected)?.size ?? null

  const removed = release.confirmedRemovedBomItemIds ?? []
  // Modern packages record the selected changes. The frozen snapshot also contains carried-over rows.
  if (selected.length && !removed.length) return releaseRowKeys(snapshot, selected)?.size ?? null

  const publishedAt = release.publishedAt || release.createdAt
  const previous = publishedAt ? previousReleaseBaseline(kind, { ...release, publishedAt }, history) : undefined
  if (!previous) return null
  return frozenBomChanges(release, snapshot, releaseSnapshot(previous, kind), previous.wholeSetMultiplier ?? 1, previous.setSelection?.demandQuantities).length
}

function drawingReleaseRows(release: ReleasePackageSummary) {
  if (release.scope === 'NonStandardLongLead') return { total: release.drawingDocumentCount ?? 0, changed: 0 }
  if (release.scope !== 'NonStandardWithDrawing' && release.scope !== 'NonStandardSupplement') return { total: 0, changed: 0 }

  const published = new Set<string>()
  const changed = new Set<string>()
  let uncertain = false
  for (const binding of release.versionBindings ?? []) {
    if (!binding.publish || !binding.documentId) continue
    published.add(binding.documentId)
    if (binding.requiresPromotion || (binding.requiresPromotion == null && binding.previousReleasedRevision && binding.targetRevision
      && binding.previousReleasedRevision !== binding.targetRevision)) changed.add(binding.documentId)
    else if (binding.requiresPromotion == null && (!binding.previousReleasedRevision || !binding.targetRevision)) uncertain = true
  }
  const total = Math.max(published.size, release.drawingDocumentCount ?? 0)
  return { total, changed: uncertain || total > published.size ? null : changed.size }
}

function releaseStreamMetrics(kind: ReleaseBomKind, published: ReleasePackageSummary[]) {
  const bomPackages = published.filter(item => item.scope !== 'Nameplate')
  let supplements = 0
  let supplementRows = 0
  let publishedRows = 0
  let drawingRows = 0
  let assessedMaterialRows = 0
  let assessedDrawingRows = 0
  let incompleteHistory = false
  let incompleteAssessment = false
  for (const release of bomPackages) {
    const supplement = release.scope === `${kind}Supplement`
    const assess = supplement && release.includedInAssessment
    const rows = materialReleaseRows(kind, release, bomPackages)
    const drawings = drawingReleaseRows(release)
    if (supplement) supplements++
    drawingRows += drawings.total
    if (rows == null) incompleteHistory = true
    else {
      publishedRows += rows
      if (supplement) supplementRows += rows
      if (assess) assessedMaterialRows += rows
    }
    if (assess) {
      if (drawings.changed == null) incompleteAssessment = true
      else assessedDrawingRows += drawings.changed
    }
  }
  const hasRatio = !incompleteHistory && publishedRows > 0
  const assessmentTotal = publishedRows + drawingRows
  const assessedTotal = assessedMaterialRows + assessedDrawingRows
  const hasAssessmentRatio = !incompleteHistory && !incompleteAssessment && assessmentTotal > 0
  return {
    published: bomPackages.length,
    supplements,
    ratio: hasRatio ? releasePercent.format(supplementRows / publishedRows) : '—',
    ratioTitle: incompleteHistory ? '部分历史发布缺少可核对的明细，暂无法计算。' : '增补变更条数 ÷ 各次实际发布的总条数，按发布批次累计。',
    assessmentRatio: hasAssessmentRatio ? releasePercent.format(assessedTotal / assessmentTotal) : '—',
    assessmentTitle: incompleteHistory || incompleteAssessment ? '部分历史发布缺少可核对的物料或图档明细。'
      : `考核变更 ${assessedMaterialRows} 条物料和 ${assessedDrawingRows} 份图档 ÷ 已发布 ${publishedRows} 条物料和 ${drawingRows} 份图档。`,
  }
}

const releaseStreams: { kind: ReleaseBomKind; label: string; scopes: ReleaseScope[] }[] = [
  { kind: 'Standard', label: '标准件BOM', scopes: ['StandardLongLead', 'StandardFormal', 'StandardSupplement'] },
  { kind: 'NonStandard', label: '非标件BOM + 图纸', scopes: ['NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement', 'Nameplate'] },
  { kind: 'Electrical', label: '电气件BOM', scopes: ['ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement'] },
]
const allStreams = releaseStreams.map(stream => computed(() => {
  const packages = props.releasePackages.filter(item => stream.scopes.includes(item.scope)
    || item.scope === 'LegacyCombined' && canFinalizePackage(item, stream.kind))
    .sort((left, right) => (right.createdAt ?? '').localeCompare(left.createdAt ?? ''))
  const publishedPackages = packages.filter(item => item.state === '已发布')
  const recentBomPackageIds = new Set(publishedPackages.filter(item => item.scope !== 'Nameplate').slice(0, 5).map(item => item.id))
  const versions = props.versions.filter(item => item.kind === stream.kind).sort((left, right) => right.versionNumber - left.versionNumber)
  return {
    ...stream,
    metrics: releaseStreamMetrics(stream.kind, publishedPackages),
    packages,
    active: packages.filter(item => item.state !== '已发布'),
    // 铭牌原来展示全部历史；合并后仍保留，不挤占最近五项BOM记录。
    hasOlder: publishedPackages.some(item => item.scope !== 'Nameplate' && !recentBomPackageIds.has(item.id)),
    published: publishedPackages.filter(item => expandedHistory.value[stream.kind] || item.scope === 'Nameplate'
      || recentBomPackageIds.has(item.id) || isFinalized(item, stream.kind) || releasePreviewNeedsAttention(item)),
    latest: packages.find(item => item.state === '已发布'),
    version: versions.find(item => item.state === 'Released'),
  }
}))

const streams = computed(() => generalReleases.value ? allStreams : electricalReleases.value ? allStreams.filter(stream => stream.value.kind === 'Electrical') : [])

// 按发布包汇总转图结果，进度以实际可用的转出文件计。
const previewPackages = computed(() => props.releasePackages
  .filter(item => item.state === '已发布' && requiresReleasePreview(item) && item.previewState && item.previewState !== 'None')
  .sort((left, right) => (right.publishedAt ?? right.createdAt ?? '').localeCompare(left.publishedAt ?? left.createdAt ?? '')))
const previewAttentionCount = computed(() => generalReleases.value ? props.releasePackages.filter(release => release.state === '已发布' && releasePreviewNeedsAttention(release)).length : 0)
const overviewGrid = ref<HTMLElement>()
watch([overviewGrid, () => props.alignDetailHeading, () => streams.value[0]?.value.kind, previewAttentionCount],
  ([grid, align], _, onCleanup) => {
    const panel = grid?.parentElement
    const heading = grid?.querySelector('header')
    if (!grid || !panel || !heading || !align) return
    const measure = () => {
      const height = heading.getBoundingClientRect().height
      if (height > 0) emit('headingLayout', { height, offset: grid.getBoundingClientRect().top - panel.getBoundingClientRect().top })
    }
    measure()
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(measure)
    observer.observe(heading)
    observer.observe(grid)
    onCleanup(() => observer.disconnect())
  }, { flush: 'post' })
async function loadPreviewItems() {
  const requestId = ++previewRequestId
  const projectId = props.projectId
  const token = props.token
  if (!generalReleases.value || !projectId || !token) return
  if (!previewPackages.value.length) { emit('previewAttention', projectId, false); return }
  try {
    const items = await listReleasePreviewItems(projectId, undefined, token)
    if (requestId !== previewRequestId) return
    emit('previewAttention', projectId, items.some(item => !item.succeeded))
  }
  catch (error) {
    if (requestId === previewRequestId) ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '图纸转出状态加载失败'))
  }
}

watch([() => props.projectId, () => props.token, generalReleases, () => props.releasePackages.map(item => `${item.id}:${item.state}:${item.previewState}:${item.previewUpdatedAt}`).sort().join('|')],
  () => void loadPreviewItems(), { immediate: true })

function scopeLabel(scope: ReleaseScope) {
  return ({
    StandardLongLead: '长交期BOM', StandardFormal: '正式', StandardSupplement: '增补/变更',
    Nameplate: '铭牌机加件', PlannedOutsidePurchase: '计划外购买',
    ElectricalLongLead: '长交期BOM', ElectricalFormal: '正式', ElectricalSupplement: '增补/变更', NonStandardLongLead: '长交期BOM', NonStandardWithDrawing: 'BOM+图纸', NonStandardSupplement: '增补/变更', LegacyCombined: '历史组合',
  } as Record<ReleaseScope, string>)[scope]
}

function visibleChangeNumber(release: ReleasePackageSummary) {
  // 长交期等发布没有独立变更单号，这里必须留空：状态行不允许出现占位符“—”。
  return release.changeNumber && release.changeNumber !== release.number ? release.changeNumber : ''
}

</script>

<template>
  <section class="pdm-release-overview" aria-label="发布总览">
    <p v-if="previewAttentionCount" class="pdm-release-preview-attention" role="alert">有 {{ previewAttentionCount }} 个非标件发布包的图纸转换未完成，请在对应发布包旁处理或重试。</p>
    <p v-if="finalizationFailed" role="alert">暂时无法读取定版记录。<button class="pdm-secondary-action" type="button" @click="refreshFinalizations">重新读取</button></p>
    <div ref="overviewGrid" class="pdm-release-overview-grid">
      <article v-for="streamRef in streams" :key="streamRef.value.kind" class="pdm-panel pdm-release-stream-card">
        <header class="pdm-release-overview-heading pdm-release-stream-heading">
          <div class="pdm-release-heading-text">
            <h3>
              <button type="button" class="pdm-link-button release-stream-link" :title="'打开' + streamRef.value.label + '发布记录'"
                @click="emit('openCategory', streamRef.value.kind)">{{ streamRef.value.label }}</button>
            </h3>
            <small>当前正式版 {{ streamRef.value.version?.label || '—' }}</small>
          </div>
          <dl class="pdm-release-stream-metrics" aria-label="发布统计">
            <div><dt>发布次数</dt><dd>{{ streamRef.value.metrics.published }} 次</dd></div>
            <div><dt>增补次数</dt><dd>{{ streamRef.value.metrics.supplements }} 次</dd></div>
            <div :title="streamRef.value.metrics.ratioTitle"><dt>增补占比</dt><dd>{{ streamRef.value.metrics.ratio }}</dd></div>
            <div :title="streamRef.value.metrics.assessmentTitle"><dt>修改率</dt><dd>{{ streamRef.value.metrics.assessmentRatio }}</dd></div>
          </dl>
          <span :class="streamRef.value.active.length ? 'is-active' : 'is-clear'">{{ streamRef.value.active.length ? `在途 ${streamRef.value.active.length}` : '无在途' }}</span>
        </header>
        <div v-if="streamRef.value.active.length" class="pdm-release-overview-active">
          <div v-for="(release, index) in streamRef.value.active" :key="release.id" class="pdm-release-pending-item">
          <div class="pdm-release-pending-heading">
            <strong v-if="index === 0">待处理</strong>
            <ReleaseApprovalProgress :steps="release.steps" :state="release.state" :username="username" compact="inline" />
          </div>
          <button type="button" class="pdm-release-package-row" @click="openRecord(release, streamRef.value.kind)">
            <span class="pdm-release-package-description"><span :title="release.number">{{ release.number }}</span><small :title="visibleChangeNumber(release)">{{ scopeLabel(release.scope) }}<template v-if="visibleChangeNumber(release)"> · {{ visibleChangeNumber(release) }}</template></small></span>
            <em class="pdm-release-package-status" :class="{ 'is-error': release.state === '发布失败' || release.previewState === 'Failed' }">{{ release.state === '发布中' && release.previewState === 'Failed' ? '转图失败' : release.state }}</em>
          </button>
          <small v-if="release.state === '发布失败'" class="pdm-release-failure-reason">失败原因：{{ releaseFailureMessage(release.publishError) }}</small>
          <small v-if="release.state === '发布中'" class="pdm-release-publishing-reason">{{ releasePublishingMessage(release) }}<template v-if="release.previewUpdatedAt"> 最近转图状态更新：{{ new Date(release.previewUpdatedAt).toLocaleString('zh-CN', { hour12: false }) }}</template></small>
          <button v-if="canManageRelease && canRetryReleasePreview(release)" type="button" class="pdm-secondary-action pdm-release-retry-conversion" :disabled="pending" @click="requestConversionRetry(release.id)">{{ pending && retryRequestedId === release.id ? '正在提交…' : release.state === '发布失败' ? '续跑发布' : '重试转图' }}</button>
          <small v-if="retryRequestedId === release.id" class="pdm-release-retry-feedback" role="status">{{ pending ? '正在提交重试请求…' : '已请求重试。当前状态每5秒自动读取；提交失败时请查看顶部提示。' }}</small>
          </div>
        </div>
        <div class="pdm-release-overview-history">
          <div class="pdm-final-history-header">
            <strong>{{ expandedHistory[streamRef.value.kind] ? '全部发布' : '最近发布' }}</strong>
            <button v-if="streamRef.value.hasOlder" type="button" class="pdm-secondary-action"
              @click="expandedHistory[streamRef.value.kind] = !expandedHistory[streamRef.value.kind]">
              {{ expandedHistory[streamRef.value.kind] ? '收起历史' : '全部记录' }}
            </button>
          </div>
          <div v-for="release in streamRef.value.published" :key="release.id" class="pdm-release-published-package" :data-release-package-id="release.id">
            <div class="pdm-final-release-row">
            <button type="button" class="pdm-release-package-row" @click="openRecord(release, streamRef.value.kind)"><span class="pdm-release-package-description"><span :title="release.number">{{ release.number }}</span><small :title="visibleChangeNumber(release)">{{ scopeLabel(release.scope) }}<template v-if="visibleChangeNumber(release)"> · {{ visibleChangeNumber(release) }}</template></small></span><span class="pdm-release-row-tail pdm-release-package-status"><span class="pdm-release-published-state">已发布</span><em v-if="releasePreviewStateTag(release)" :class="{ 'is-error': releasePreviewNeedsAttention(release) }" :title="releasePreviewStateTag(release)">{{ releasePreviewStateTag(release) }}</em></span></button>
              <strong v-if="isFinalized(release, streamRef.value.kind)" class="pdm-final-badge" title="项目复制采用此版本">已定版</strong>
              <button v-else-if="canFinalize(streamRef.value.kind) && finalizationReady && canFinalizePackage(release, streamRef.value.kind)"
                type="button" class="pdm-primary-action" :disabled="pending || finalizing"
                @click="finalize(release, streamRef.value.kind, streamRef.value.label)">设为定版</button>
            </div>
            <div v-if="releasePreviewNeedsAttention(release)" class="pdm-release-package-retry">
              <span>{{ releasePreviewStateLabel(release) }}</span>
              <small v-if="release.previewError">{{ releaseFailureMessage(release.previewError) }}</small>
              <button v-if="canManageRelease" type="button" class="pdm-secondary-action pdm-release-retry-conversion" :disabled="pending" @click.stop="requestConversionRetry(release.id)">{{ pending && retryRequestedId === release.id ? '正在提交…' : '重试转图' }}</button>
              <small v-if="retryRequestedId === release.id" role="status">{{ pending ? '正在提交重试请求…' : '已发起重试请求，请以最新状态及顶部处理提示为准。' }}</small>
            </div>
          </div>
          <p v-if="!streamRef.value.latest">尚无已发布记录。</p>
        </div>
      </article>
      <ElectricalDrawingReleasePanel v-if="electricalDrawingReleases && projectId && token" :key="drawingRevision" :project-id="projectId" :token="token"
        @open="emit('openElectrical', $event)" @view-published-drawings="emit('viewPublishedDrawings', $event)" />
    </div>
  </section>
</template>

<style scoped>
.pdm-final-history-header,.pdm-final-release-row { display:flex; align-items:center; justify-content:space-between; gap:6px; min-width:0; }
.pdm-final-release-row > .pdm-release-package-row { flex:1; }
.pdm-final-release-row > .pdm-primary-action,.pdm-final-badge { flex:0 0 80px; }
.pdm-final-badge { text-align:center; color:var(--pdm-theme-accent); font-size:var(--pdm-font-size-body); }
.pdm-release-overview-grid > :only-child { grid-area: 1 / 1 / -1 / -1; }
.pdm-release-preview-attention{flex:0 0 auto;margin:0;padding:10px 12px;border:1px solid var(--pdm-danger);border-radius:6px;background:var(--pdm-danger-soft);color:var(--pdm-danger)}
.pdm-release-published-package{display:grid;gap:4px;min-width:0}
.pdm-release-package-retry{display:flex;flex-wrap:wrap;align-items:center;gap:5px;padding:6px 8px;border-radius:5px;background:var(--pdm-danger-soft);color:var(--pdm-danger);font-size:12px}
.pdm-release-package-retry small{flex:1 1 100%;color:inherit;overflow-wrap:anywhere;white-space:normal}
.pdm-release-overview-active>div>button{width:100%}.pdm-release-overview-active button.pdm-release-retry-conversion{width:auto;margin-top:6px;border:1px solid var(--pdm-blue); color:var(--pdm-text)}.pdm-release-active-description{display:grid;gap:5px;min-width:0;overflow-wrap:anywhere}.pdm-release-publishing-reason{white-space:normal;font-size:12px;color:var(--pdm-text-soft)}.pdm-release-failure-reason{color:var(--pdm-danger);white-space:pre-wrap;font-size:12px}.pdm-release-overview-active em{flex-shrink:0}.pdm-release-overview-active em.is-error{color:var(--pdm-danger)}.pdm-release-published-state{padding:1px 6px;border-radius:999px;background:var(--pdm-green-soft);color:var(--pdm-green);font-size:11px}
.pdm-release-overview{display:flex;flex-direction:column;flex:1 1 auto;min-height:0;gap:var(--pdm-container-gap);overflow:hidden}
.pdm-release-overview-grid{flex:1 1 0;min-height:0;display:grid;grid-template-columns:repeat(2,minmax(0,1fr));grid-template-rows:repeat(2,minmax(0,1fr));gap:var(--pdm-container-gap)}
.pdm-release-stream-card{padding:0;min-height:0;overflow:auto}.pdm-release-stream-card>header{position:sticky;top:0;z-index:2}.pdm-release-stream-card header>span{padding:4px 8px;border-radius:999px}.pdm-release-stream-card .is-active{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-release-stream-card .is-clear{background:var(--pdm-green-soft);color:var(--pdm-green)}.pdm-release-overview-active,.pdm-release-overview-history{display:grid;gap:6px;padding:10px 12px}.pdm-release-overview-active{background:var(--pdm-theme-accent-soft);border-bottom:1px solid var(--pdm-border)}.pdm-release-overview-active button,.pdm-release-overview-history button{padding:7px;border:0;border-radius:5px;background:var(--pdm-surface);color:var(--pdm-text);text-align:left}.pdm-release-overview-active button{display:flex;justify-content:space-between;gap:8px}.pdm-release-overview-history button{display:grid;grid-template-columns:minmax(0,1fr) auto;align-items:center;gap:8px}.pdm-release-overview-history button>span:first-child{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-release-overview-active em{font-style:normal; color:var(--pdm-text)}.pdm-release-overview-history small,.pdm-release-overview-history p{color:var(--pdm-muted)}
.pdm-release-overview-history .pdm-release-row-tail{display:inline-flex;align-items:center;justify-content:flex-end;gap:6px;white-space:nowrap}.pdm-release-overview-history .pdm-release-row-tail small{white-space:nowrap}.pdm-release-overview-history .pdm-release-row-tail em{font-style:normal;padding:1px 6px;border-radius:999px;background:var(--pdm-surface-soft);color:var(--pdm-muted);font-size:11px;white-space:nowrap}.pdm-release-overview-history .pdm-release-row-tail em.is-error{background:var(--pdm-danger-soft);color:var(--pdm-danger)}
.pdm-release-stream-card .pdm-release-package-row{box-sizing:border-box;display:grid;grid-template-columns:minmax(0,6fr) minmax(0,1fr);align-items:center;gap:5px;width:100%;min-width:0;min-height:46px;padding:5px;border:0;border-radius:0;background:transparent;box-shadow:none;text-align:left;font-size:12px;line-height:18px;cursor:pointer}
.pdm-release-package-row .pdm-release-package-description{display:grid;grid-template-rows:18px 18px;min-width:0;gap:0}
.pdm-release-package-description>span,.pdm-release-package-description>small{display:block;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;line-height:18px}
.pdm-release-package-row .pdm-release-package-status{display:grid;justify-items:center;align-content:center;gap:0;min-width:0;margin:0;font-size:11px;font-style:normal;text-align:center;white-space:nowrap}
.pdm-release-package-status>*{box-sizing:border-box;max-width:100%;overflow:hidden;text-overflow:ellipsis}
.pdm-release-package-row .pdm-release-row-tail :is(span,em){padding:0 2px;font-size:11px;line-height:18px}
.pdm-release-stream-card .pdm-release-package-row:hover,.pdm-release-stream-card .pdm-release-package-row:focus-visible{background:var(--pdm-theme-accent-soft);outline:0}
.pdm-release-package-row:focus-visible .pdm-release-package-description>span{text-decoration:underline}
.pdm-release-failure-reason,.pdm-release-publishing-reason{display:block;padding:0 5px;overflow-wrap:anywhere}
@media (max-width:1000px) {
  .pdm-release-overview { overflow:auto; }
  .pdm-release-overview-grid { flex:1 0 auto; grid-template-columns:minmax(0,1fr); grid-template-rows:none; grid-auto-rows:280px; }
}
.pdm-release-overview-heading {
  box-sizing: border-box;
  height: 60px;
  flex: none;
  display: grid;
  grid-template-columns: minmax(0, 1fr) auto;
  align-items: center;
  gap: var(--pdm-control-gap, 8px);
  padding: 0 12px;
  border-bottom: 1px solid var(--pdm-border);
  background: var(--pdm-surface);
}
.pdm-release-overview-grid :deep(.pdm-release-heading-text) { min-width: 0; }
.pdm-release-overview-grid :deep(.pdm-release-heading-text h3) { margin: 0; }
.release-stream-link { max-width: 100%; display: block; padding: 0; color: inherit; font: inherit; overflow: hidden; text-overflow: ellipsis; }
.release-stream-link:is(:hover, :focus-visible) { color: var(--pdm-theme-accent); text-decoration: underline; }
.pdm-release-heading-text small { display: block; color: var(--pdm-muted); }
.pdm-release-overview-grid :deep(.pdm-release-heading-text :is(h3, small)) { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.pdm-release-stream-card { container: release-stream / inline-size; }
.pdm-release-pending-item { min-width: 0; }
.pdm-release-pending-heading {
  display: flex;
  align-items: center;
  gap: var(--pdm-control-gap, 8px);
  margin-block-end: 6px;
}
.pdm-release-pending-heading:empty { display: none; }
.pdm-release-overview-heading.pdm-release-stream-heading {
  grid-template-columns: minmax(0, 1fr) auto minmax(54px, auto);
}
.pdm-release-stream-heading > span { justify-self: end; white-space: nowrap; }
.pdm-release-stream-metrics { display: flex; margin: 0; text-align: center; white-space: nowrap; }
.pdm-release-stream-metrics > div { padding-inline: clamp(8px, 0.8vw, 12px); }
.pdm-release-stream-metrics > div + div { border-inline-start: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.pdm-release-stream-metrics dt { color: var(--pdm-muted); font-size: 11px; }
.pdm-release-stream-metrics dd { margin: 2px 0 0; font-weight: 600; font-variant-numeric: tabular-nums; }
@container release-stream (max-width: 480px) {
  .pdm-release-overview-heading.pdm-release-stream-heading { height: auto; min-height: 60px; grid-template-columns: minmax(0, 1fr) auto; padding-block: 8px; }
  .pdm-release-stream-metrics { grid-column: 1 / -1; grid-row: 2; display: grid; grid-template-columns: repeat(2, auto); justify-self: center; row-gap: 5px; }
  .pdm-release-stream-metrics > div:nth-child(odd) { border-inline-start: 0; }
}

</style>
