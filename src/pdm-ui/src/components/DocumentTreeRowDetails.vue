<script setup lang="ts">
import { computed } from 'vue'
import { FolderTree } from '@lucide/vue'
import { documentDrawingVersion, documentPublishedVersion, documentVersionSummary } from '../drawingRevision'
import type { DocumentNode, DrawingReviewBadge, WorkspaceLocalFileState } from '../types'
import CadDocumentIcon from './CadDocumentIcon.vue'

const props = withDefaults(defineProps<{
  node: DocumentNode
  detailed?: boolean
  review?: DrawingReviewBadge
  local?: WorkspaceLocalFileState
}>(), { detailed: true })

const unavailableLabels: Partial<Record<DocumentNode['status'], string>> = { Missing: '图档缺失', Unregistered: '未入库', Unarchived: '未存档' }
const unavailable = computed(() => unavailableLabels[props.node.status])
const embedded = computed(() => props.node.status === 'Virtual')
const canShowVersion = computed(() => !unavailable.value && !embedded.value && !props.node.isVirtualGroup)
const publishedVersion = computed(() => documentPublishedVersion(props.node))
const published = computed(() => canShowVersion.value && publishedVersion.value !== '未发布'
  && publishedVersion.value !== '—' && props.node.version === publishedVersion.value)
const versionLabel = computed(() => canShowVersion.value ? documentDrawingVersion(props.node) : '—')
const versionTitle = computed(() => {
  const { node } = props
  if (embedded.value) return '内容嵌入父装配，随父装配存档。'
  if (!canShowVersion.value) return unavailable.value
  const version = `${documentVersionSummary(node)}；存档版本 ${node.version}${published.value ? '（已发布）' : '（当前版本未发布）'}`
  const reference = `结构实际版本 ${node.snapshotVersion ?? '—'}`
  switch (node.versionAlignment) {
    case 'StructureStale':
      return `${version}；${reference}；引用版本较旧：装配体仍引用此前确认的版本。需要采用新版时，请在插件中确认更新引用、保存并存档装配体。`
    case 'VersionConflict':
      return `${version}；${reference}；结构版本比最新受控版本更新，版本关系异常。`
    case 'NotSnapshotted':
      return `${version}；该图档尚未进入结构快照。`
    default:
      return version
  }
})

const localStatusTone: Partial<Record<WorkspaceLocalFileState['localState'], 'danger' | 'warning'>> = {
  NeedsUpdate: 'warning',
  PermissionMismatch: 'warning',
  UnexpectedWritable: 'warning',
  IntegrityMismatch: 'danger',
  IdentityConflict: 'danger',
}
const statuses = computed(() => {
  const { node, local, review } = props
  if (node.isVirtualGroup) return []
  const entries: { label: string; hint?: string; tone?: 'danger' | 'warning' }[] = []
  if (unavailable.value) entries.push({ label: unavailable.value, tone: 'danger' })
  if (node.versionAlignment === 'VersionConflict') entries.push({ label: '版本关系异常', tone: 'danger' })
  if (node.structureIndexPending) entries.push({ label: '结构待补全', hint: '原生文件已保存，结构或关联信息待补全。', tone: 'warning' })
  if (node.versionAlignment === 'NotSnapshotted') entries.push({ label: '未进入快照', tone: 'warning' })
  if (local) entries.push({ label: local.localStateLabel, hint: local.message, tone: localStatusTone[local.localState] })
  if (review) entries.push({ label: review.label, tone: review.tone === 'danger' || review.tone === 'warning' ? review.tone : undefined })
  if (embedded.value) entries.push({ label: '嵌入存储' })
  return entries
})
const marker = computed(() => statuses.value.find(status => status.tone === 'danger')
  ?? statuses.value.find(status => status.tone === 'warning'))
const detail = computed(() => {
  const { drawingNumber, name } = props.node
  const identity = name && name !== drawingNumber ? `${drawingNumber} · ${name}` : drawingNumber
  return [...new Set([identity, versionTitle.value,
    ...statuses.value.map(({ label, hint }) => hint ? `${label}：${hint}` : label),
  ].filter(Boolean))].join('\n')
})
</script>

<template>
  <span class="pdm-tree-row__content" :data-document-tree-detail="detailed ? detail : undefined">
    <slot name="leading" />
    <span class="pdm-tree-row__icon">
      <FolderTree v-if="node.isVirtualGroup" :size="17" aria-label="装配体汇总分组" />
      <CadDocumentIcon v-else :kind="node.kind" :size="17" />
      <span v-if="marker" class="pdm-tree-row__marker" :class="`is-${marker.tone}`" aria-hidden="true">{{ marker.tone === 'danger' ? '×' : '!' }}</span>
    </span>
    <span class="pdm-tree-row__label">
      <strong>{{ node.drawingNumber }}</strong>
      <span v-if="node.name !== node.drawingNumber" class="pdm-tree-row__name">{{ node.name }}</span>
    </span>
    <small v-if="node.quantity > 1" class="pdm-tree-row__quantity">×{{ node.quantity }}</small>
  </span>
  <span v-if="detailed && !node.isVirtualGroup" class="pdm-tree-drawing-version" :class="{ 'is-published': published }"
    :aria-label="published ? `${versionLabel}，已发布` : undefined">{{ versionLabel }}</span>
</template>
