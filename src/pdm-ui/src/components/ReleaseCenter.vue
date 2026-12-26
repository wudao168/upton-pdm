<script setup lang="ts">
import BomApprovalImpact from './BomApprovalImpact.vue'
import { listProductionBomImpact, type ProductionBomImpact } from '../api'
import ConversionDetails from './ConversionDetails.vue'
import { drawingsForMaterial } from '../drawingReviewLabels'
import { copyDescription, copyKey, duplicateCopyProcess, isMaterialCopy, sharedDrawingLabel } from '../materialCopy'
import { selectedDrawingUpgrades, sharedDrawingUpgrades, type SharedDrawingUpgrade } from '../sharedDrawingUpgrade'
import ReleaseSharedDrawingNotice from './ReleaseSharedDrawingNotice.vue'
import { changedRows, frozenBomChanges, frozenMaterialKey, frozenNetChange, frozenSummaryKey, itemKey, releaseInstanceIds, releaseQuantity } from '../frozenBomChanges'
import PersonName from './PersonName.vue'
import ApprovalNoteEditor from './ApprovalNoteEditor.vue'
import { canSignNode } from '../approvalParticipants'
import { drawingHasActiveReturn } from '../drawingReviewStatus'
import SearchField from './SearchField.vue'
import { releaseEarlyCredits, releaseMaterialKey, releaseUnitCode } from '../releaseEarlyCredits'
import { u9UnitName } from '../u9Units'
import { matchesUserSearch } from '../userSearch'
import { incompleteOutsidePurchase } from '../outsidePurchase'
import OutsidePurchaseDetails from './OutsidePurchaseDetails.vue'
import { isPlannedOutsideReason, otherReleaseReasonOptions, releaseReasonCategoryLabel } from '../releaseChangeReasons'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, export: projectExport, canExportBom, generalReleases, planReadable } = useProjectCenterAccess()
import NameplateContentPanel from './NameplateContentPanel.vue'
import { packageRevisionHint, packageRevisionLabel, bomVersionLabel } from '../drawingRevision'
import { vQuantity } from '../quantityInput'
import { getApprovalEmergencyCapability, requestJson } from '../api'
import RawDrawerPanel from './RawDrawerPanel.vue'
import ReleaseExecutionPanel from './ReleaseExecutionPanel.vue'
import ReleaseReviewProgress from './ReleaseReviewProgress.vue'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import ReleaseOplPicker from './ReleaseOplPicker.vue'
import { useId as usePanelFormId } from 'vue'
const panelFormId = usePanelFormId()

import PanelActions from './PanelActions.vue'
import { releaseFailureMessage, releasePublishingMessage } from '../releaseFailureMessage'
import { computed, ref, useId, watch } from 'vue'
import { addReleaseItemComment, downloadGeneratedFile, getBomInstances, getReleaseItemIssues, getProjectExportMetadata, listApprovalTransferCandidates, listReleaseItemComments, readProjectPlan } from '../api'
import { createProductionBomWorkbook } from '../productionBomWorkbook'
import { canRetryReleasePreview, requiresReleasePreview, releasePreviewNeedsAttention, releasePreviewStateLabel } from '../releasePreviewState'
import type { ApprovalTransferCandidate, BomItem, CreateReleasePackageInput, DrawingDeliveryOverride, DrawingPriority, DrawingReviewCandidate, DrawingReviewPackage, FormalSupplementPolicies, ProjectPlan, ReleaseItemComment, ReleasePackageAction, ReleasePackageSummary, ReleaseScope, UpdateReleasePackageDraftInput } from '../types'
import { useUserDisplayName } from '../userDisplay'
import type { DocumentNode } from '../types'

const displayUserName = useUserDisplayName()
const createFormId = `pdm-release-create-${useId()}`

const props = withDefaults(defineProps<{
  referenceRoot?: DocumentNode
  releasePackage: ReleasePackageSummary | null
  projectId?: string
  token?: string
  standardItems?: BomItem[]
  releaseItems?: BomItem[]
  initialBomItemIds?: string[]
  username: string
  pending: boolean
  progress: number
  error: string
  canCreateOutside?: boolean
  canManage: boolean
  canManageAction?: (action: ReleasePackageAction) => boolean
  canDecide: boolean
  assignedApprovalTaskId?: string
  canEmergencyDecide?: boolean
  allowedScopes?: Array<Exclude<ReleaseScope, 'LegacyCombined'>>
  preferredScope?: Exclude<ReleaseScope, 'LegacyCombined'>
  changeReasonTypes?: string[]
  changeReasonLabels?: Record<string, string>
  formalSupplementPolicies?: FormalSupplementPolicies
  releasePackages?: ReleasePackageSummary[]
  longLeadPublishedItems?: BomItem[]
  previousVersionItems?: BomItem[]
  previousVersionMultiplier?: number
  bomMultiplier?: number
  previousSummaryItems?: BomItem[]
  drawingReviewCandidates?: DrawingReviewCandidate[]
  drawingReviews?: DrawingReviewPackage[]
}>(), { projectId: '', standardItems: () => [], releaseItems: () => [], canEmergencyDecide: false, allowedScopes: () => [], formalSupplementPolicies: () => ({ standard: { maximumCount: 2, validDays: null }, electrical: { maximumCount: 2, validDays: null } }), releasePackages: () => [], longLeadPublishedItems: () => [], previousVersionItems: () => [], drawingReviewCandidates: () => [] })
const emit = defineEmits<{
  editOutside: []
  createOutside: []
  reviewDocuments: [releasePackageId: string, documentId?: string]
  create: [input: CreateReleasePackageInput]
  updateDraft: [releasePackageId: string, input: UpdateReleasePackageDraftInput]
  deleteDraft: [releasePackageId: string]
  upload: [releasePackageId: string, file: File]
  submit: [releasePackageId: string]
  withdraw: [releasePackageId: string]
  decide: [taskId: string, decision: 'Approved' | 'Rejected', comment: string, businessNote?: string]
  transfer: [taskId: string, targetUsername: string, comment: string]
  emergencyDecide: [taskId: string, decision: 'Approved' | 'Rejected', reason: string]
  retryU9: [releasePackageId: string]
  retryPreview: [releasePackageId: string]
}>()

const releaseTypes: { value: Exclude<ReleaseScope, 'LegacyCombined'>; label: string }[] = [
  { value: 'StandardLongLead', label: '标准件 · 长交期BOM发布' },
  { value: 'StandardFormal', label: '标准件 · 正式发布' },
  { value: 'StandardSupplement', label: '标准件 · 增补/变更' },
  { value: 'ElectricalFormal', label: '电气件BOM · 正式发布' },
  { value: 'ElectricalSupplement', label: '电气件BOM · 增补/变更' },
  { value: 'ElectricalLongLead', label: '电气件 · 长交期BOM发布' },
  { value: 'NonStandardLongLead', label: '非标件 · 长交期BOM发布' },
  { value: 'NonStandardWithDrawing', label: '非标件BOM + 图纸 · 正式发布' },
  { value: 'NonStandardSupplement', label: '非标件 · 增补/变更' },
]
const isLongLeadScope = (value: ReleaseScope) => value === 'StandardLongLead' || value === 'NonStandardLongLead' || value === 'ElectricalLongLead'
const isSupplementScope = (value: ReleaseScope) => value === 'StandardSupplement' || value === 'ElectricalSupplement' || value === 'NonStandardSupplement'
const isNonStandardScope = (value: ReleaseScope) => value === 'NonStandardWithDrawing' || value === 'NonStandardLongLead' || value === 'NonStandardSupplement'
const formalScopeForSupplement = (value: ReleaseScope): ReleaseScope =>
  value === 'StandardSupplement' ? 'StandardFormal'
  : value === 'ElectricalSupplement' ? 'ElectricalFormal'
  : 'NonStandardWithDrawing'
const hasPublishedFormalFor = (value: ReleaseScope) => props.releasePackages
  .some(previous => previous.scope === formalScopeForSupplement(value) && previous.state === '已发布')
const scopeLabels = { ...Object.fromEntries(releaseTypes.map(item => [item.value, item.label])), Nameplate: '铭牌内容发布', PlannedOutsidePurchase: '计划外购买' } as Record<string, string>
const outside = computed(() => props.releasePackage?.scope === 'PlannedOutsidePurchase')
const missingPurchase = computed(() => incompleteOutsidePurchase(props.releasePackage))
const workflowNames: Record<string, string> = {
  'planned-outside-purchase': '计划外购买审批',
  'mechanical-release': '机械发布审批',
  'standard-release': '标准件BOM审批',
  'nonstandard-release': '非标件BOM与图纸审批',
  'electrical-release': '电气发布审批',
}
const visibleReleaseTypes = computed(() => releaseTypes.filter(item =>
  (!props.allowedScopes.length || props.allowedScopes.includes(item.value))
  // 增补/变更仅在对应BOM完成首次正式发布后可选（与后端规则一致）。
  && !(isSupplementScope(item.value) && !hasPublishedFormalFor(item.value))
  && !((item.value === 'StandardLongLead' || item.value === 'StandardFormal')
    && props.releasePackages.some(previous => previous.scope === 'StandardFormal' && previous.state === '已发布'))
  && !((item.value === 'NonStandardLongLead' || item.value === 'NonStandardWithDrawing')
    && props.releasePackages.some(previous => previous.scope === 'NonStandardWithDrawing' && previous.state === '已发布'))
  && !((item.value === 'ElectricalLongLead' || item.value === 'ElectricalFormal')
    && props.releasePackages.some(previous => previous.scope === 'ElectricalFormal' && previous.state === '已发布'))))
const releaseNote = ref('')
const selectedChangeReasons = ref<string[]>([])
const otherChangeReason = ref('')
const defaultChangeReasonGroups = [
  { category: '正式补充', reasons: [{ label: '正式补充', value: '正式补充' }] },
  { category: '物料问题', reasons: ['交期不满足', '物料下单晚', '买错物料', '物料漏买'].map(reason => ({ label: reason, value: `物料问题 / ${reason}` })) },
  { category: '图纸问题', reasons: ['图纸漏下', '图纸错误'].map(reason => ({ label: reason, value: `图纸问题 / ${reason}` })) },
  { category: '设计问题', reasons: ['设计变更', '设计错误'].map(reason => ({ label: reason, value: `设计问题 / ${reason}` })) },
  { category: '客户原因', reasons: ['客户需求变更', '客户信息输入错误', '客户未及时确认', '客户未及时提供产品'].map(reason => ({ label: reason, value: `客户原因 / ${reason}` })) },
  { category: '其他', reasons: otherReleaseReasonOptions },
]
// 新增计划外购买使用独立清单。已保存的旧计划外草稿仍可按原值核对、维护。
const legacyOutsideDraft = computed(() => !!props.releasePackage && isSupplementScope(props.releasePackage.scope)
  && ((props.releasePackage.changeReason ?? '').split('；').some(reason => isPlannedOutsideReason(reason.trim()))
    || !!props.releasePackage.changeReasonSelections?.some(reason => reason.categoryCode === 'Other' || reason.category === '其他')))
const changeReasonGroups = computed(() => defaultChangeReasonGroups
  .filter(group => group.category !== '其他' || legacyOutsideDraft.value).map(group => ({ ...group,
  reasons: props.changeReasonTypes == null ? group.reasons : props.changeReasonTypes.filter(key => key === group.category || key.startsWith(group.category + ' / ')).map(value => ({ value, label: props.changeReasonLabels?.[value] || group.reasons.find(item => item.value === value)?.label || value.split(' / ').slice(1).join(' / ') })),
})))
const scope = ref<Exclude<ReleaseScope, 'LegacyCombined'>>(props.preferredScope ?? visibleReleaseTypes.value[0]?.value ?? 'StandardLongLead')
const drawingPriority = ref<DrawingPriority>('Normal')
const drawingRequiredOn = ref('')
const bomItemDeliveryOverrides = ref<Record<string, DrawingDeliveryOverride>>({})
// 三类 BOM 在长交期、正式发布和增补阶段均需记录逐项交付要求。
const deliveryScope = computed(() => true)
const projectPlan = ref<ProjectPlan | null>(null)
const datePlusDays = (days: number) => {
  const date = new Date()
  date.setHours(0, 0, 0, 0)
  date.setDate(date.getDate() + days)
  const year = date.getFullYear()
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return `${year}-${month}-${day}`
}
const assemblyStartDate = computed(() => {
  const taskStartDates = (projectPlan.value?.tasks ?? [])
    .filter(task => task.stage === 'Assembly' && task.plannedStart)
    .map(task => task.plannedStart)
    .sort()
  return taskStartDates[0]
    ?? projectPlan.value?.stageSchedules?.find(schedule => schedule.stage === 'Assembly')?.startDate
    ?? ''
})
const defaultDrawingRequiredOn = computed(() =>
  (scope.value === 'NonStandardWithDrawing' || isLongLeadScope(scope.value)) && assemblyStartDate.value
    ? assemblyStartDate.value
    : datePlusDays(10))
const usesAssemblyStartRequirementDate = computed(() =>
  deliveryScope.value
  && (scope.value === 'NonStandardWithDrawing' || isLongLeadScope(scope.value))
  && Boolean(assemblyStartDate.value)
  && drawingRequiredOn.value === assemblyStartDate.value)
const selectedDrawingCandidates = computed(() => {
  const selected = new Set(selectedScopedBomItemIds.value ?? [])
  return props.drawingReviewCandidates.filter(candidate => candidate.drawingDocumentId
    && candidate.bomItemId && selected.has(candidate.bomItemId))
    .filter((candidate, index, all) => all.findIndex(item => item.drawingDocumentId === candidate.drawingDocumentId) === index)
})
function itemDeliveryOverride(itemId: string) {
  return bomItemDeliveryOverrides.value[itemId] ?? { priority: drawingPriority.value, requiredOn: drawingRequiredOn.value }
}
function setBomItemDeliveryOverride(itemId: string, priority: DrawingPriority, requiredOn: string) {
  bomItemDeliveryOverrides.value = { ...bomItemDeliveryOverrides.value, [itemId]: { priority, requiredOn } }
}
const selectedBomItemDeliveryOverrides = computed(() => {
  const selected = new Set(selectedScopedBomItemIds.value ?? [])
  return Object.fromEntries(Object.entries(bomItemDeliveryOverrides.value).filter(([itemId]) => selected.has(itemId)))
})
const selectedDrawingDeliveryOverrides = computed(() => Object.fromEntries(selectedDrawingCandidates.value
  .map(candidate => candidate.drawingDocumentId && candidate.bomItemId
    ? [candidate.drawingDocumentId, itemDeliveryOverride(candidate.bomItemId)] : null)
  .filter((item): item is [string, DrawingDeliveryOverride] => item !== null)))
const deliveryItemLabel = (item: BomItem) => item.drawingNumber
  || (isMaterialCopy(item) ? `${item.name} · ${copyDescription(item)}` : item.name || '当前物料')
const wholeSetMultiplier = computed(() => isLongLeadScope(scope.value) ? 1
  : editingDraft.value || !props.releasePackage ? props.bomMultiplier ?? props.releasePackage?.wholeSetMultiplier ?? 1 : props.releasePackage.wholeSetMultiplier ?? 1)
const effectiveRootPath = computed(() => {
  const root = props.releasePackage?.rootDocumentId
  return root ? `roots/${root.replaceAll('-', '').toLowerCase()}/` : ''
})
// 历史草稿可能限定总装。复制件使用 material-copy 路径，根据该总装中的来源模型归属核对。
const rootModels = computed(() => new Set(props.releaseItems
  .filter(item => item.sourceDocumentId && item.sourceInstancePath?.toLowerCase().startsWith(effectiveRootPath.value))
  .map(item => item.sourceDocumentId)))
const selectedLongLeadKeys = ref<string[]>([])
const formalSelectionOverrides = ref<Record<string, boolean>>({})
const showUnavailableRows = ref(false)
const releaseItemIssues = ref<Record<string, string[]>>()
const releaseIssuesLoading = ref(false)
const releaseIssuesError = ref('')
const releaseIssuesRetry = ref(0)
const selectedSupplementKeys = ref<string[]>([])
const relatedOplIssueIds = ref<string[]>([])
const longLeadRequestedQuantities = ref<Record<string, number>>({})
const editingDraft = ref(false)
const canManageReleaseAction = (action: ReleasePackageAction) => projectWritable.value && (props.canManageAction?.(action) ?? props.canManage)
const canShowReleaseForm = computed(() => props.releasePackage
  ? editingDraft.value && canManageReleaseAction('edit') : canManageReleaseAction('create'))
const comment = ref('')
const approvalCommentError = ref('')
const businessNote = ref<string>()
const emergencyReason = ref('')
const transferOpen = ref(false)
const transferQuery = ref('')
const transferTarget = ref('')
const transferComment = ref('')
const transferCandidates = ref<ApprovalTransferCandidate[]>([])
const transferCandidatesLoading = ref(false)
const transferError = ref('')
const currentTask = computed(() => props.releasePackage?.steps.find(step => step.id !== 'production-release' && step.status === 'current'))
type ReviewHistory = { taskId: string; reviewer: string; startedAt: string; signedAt: string; elapsedMs: number; seen: number; total: number }
const reviewHistory = ref<ReviewHistory[]>([])
const reviewHistoryError = ref('')
let historyLoad = 0
watch([() => props.releasePackage?.id, () => props.token, () => currentTask.value?.id], () => {
  ++historyLoad
  reviewHistory.value = []
  reviewHistoryError.value = ''
})
async function readReviewHistory(event: Event) {
  const release = props.releasePackage
  if (!(event.currentTarget as HTMLDetailsElement)?.open || !release || !props.token || props.assignedApprovalTaskId
      || !release.steps.some(step => step.decisionBy || step.participants?.signatures.length)) return
  const run = ++historyLoad
  reviewHistoryError.value = ''
  try {
    const values = await requestJson<ReviewHistory[]>('/api/release-packages/' + release.id + '/review-history', {cache:'no-store'}, props.token)
    if (run === historyLoad) reviewHistory.value = values
  } catch {
    if (run === historyLoad) reviewHistoryError.value = '审核用时读取失败，请重新展开审批流程。'
  }
}
const returnedDrawings = computed(() => {
  const release = props.releasePackage
  const review = release?.drawingReview
  const task = currentTask.value
  if (!release || !review || !task || !['审批中', '工艺审核', '待批准'].includes(release.state)) return []
  return review.items.filter(item => drawingHasActiveReturn(item, review, release.steps))
})
const releaseWorkflowLabel = computed(() => {
  const releasePackage = props.releasePackage
  if (releasePackage?.scope === 'Nameplate') return '设计人员填写设备信息，硬件填写电源并确认发布'
  if (outside.value && !releasePackage?.workflowCode) return '计划外购买审批'
  if (!releasePackage?.workflowCode) return '旧版固定流程'
  const fallbackName = releasePackage.scope.startsWith('Electrical') ? '电气发布审批' : '机械发布审批'
  return `${workflowNames[releasePackage.workflowCode] ?? fallbackName} · 第${releasePackage.workflowVersion || 1}版`
})
const releaseStateLabel = computed(() => props.releasePackage?.state === '发布中'
  ? requiresReleasePreview(props.releasePackage) && ['Pending', 'WaitingForServer'].includes(props.releasePackage.previewState ?? '') ? '审批完成 · 等待转图' : '审批完成 · 后台发布中'
  : props.releasePackage?.state ?? '')
const releaseBomRevisionLabel = computed(() => {
  const releasePackage = props.releasePackage
  if (!releasePackage) return ''
  if (outside.value) return '不改变设备 BOM 版本'
  if (releasePackage.scope === 'Nameplate') return '铭牌内容 A 版 · 每个设备序列号 1 块'
  if (releasePackage.scope === 'StandardLongLead') {
    return `标准件：长交期批次 ${releasePackage.standardBomRevision || '未生成'} · 非标件：不适用 · 电气件：不适用`
  }
  if (releasePackage.scope === 'NonStandardLongLead') {
    return `标准件：不适用 · 非标件：长交期批次 ${releasePackage.nonStandardBomRevision || '未生成'} · 电气件：不适用`
  }
  if (releasePackage.scope === 'ElectricalLongLead') {
    return `标准件：不适用 · 非标件：不适用 · 电气件：长交期批次 ${releasePackage.electricalBomRevision || '未生成'}`
  }
  return `标准件：${bomVersionLabel(releasePackage.standardBomRevision) || '未发布'} · 非标件：${releasePackage.nonStandardBomRevision || '未发布'} · 电气件：${bomVersionLabel(releasePackage.electricalBomRevision) || '未发布'}`
})
const canPrepare = computed(() => !props.releasePackage || ['草稿', '已退回'].includes(props.releasePackage.state)
  || props.releasePackage.state === '发布失败' && !props.releasePackage.canResumePreviewRetry)
const isSupplement = computed(() => isSupplementScope(scope.value))
// 增补时为共图工艺、数量表头、勾选标记和交期保留可读宽度，窄屏在表内滚动。
const supplementWidths = computed(() => [66, 38, 98, 138, 134, 44, 66, 78, 44, 88, 98, ...(deliveryScope.value ? [60, 122] : [])])
const supplementMinimums = computed(() => [64, 36, 90, 112, 82, 40, 66, 78, 40, 84, 80, ...(deliveryScope.value ? [56, 116] : [])])
const releaseColumnWidths = computed(() => {
  const statusWeight = showUnavailableRows.value ? 2.75 : 1
  const weights = isSupplement.value ? supplementWidths.value
    : [1, 1, 2, 2, 2, 1, 1, 1, 1, statusWeight, ...(deliveryScope.value ? [1, 2] : [])]
  const total = weights.reduce((sum, weight) => sum + weight, 0)
  return weights.map(weight => `width: ${weight / total * 100}% !important`)
})
const isFormalSupplementReason = (releasePackage: ReleasePackageSummary) =>
  Boolean(releasePackage.changeReasonSelections?.some(item => item.categoryCode === 'FormalSupplement'))
  || (releasePackage.changeReason || '').split('；').some(reason => reason.trim() === '正式补充')
const formalSupplementAvailability = computed(() => {
  const standardPolicy = scope.value !== 'ElectricalSupplement'
  const formalScope: ReleaseScope = scope.value === 'StandardSupplement' ? 'StandardFormal'
    : scope.value === 'NonStandardSupplement' ? 'NonStandardWithDrawing' : 'ElectricalFormal'
  const supplementScope: ReleaseScope = scope.value
  const formal = props.releasePackages
    .filter(item => item.scope === formalScope && item.state === '已发布' && item.publishedAt)
    .sort((left, right) => new Date(left.publishedAt!).getTime() - new Date(right.publishedAt!).getTime())[0]
  if (!formal) return { allowed: false, status: '尚未完成首次正式发布', used: 0, active: 0, maximum: 0 as number | null, validUntil: '' }
  const configured = standardPolicy ? props.formalSupplementPolicies.standard : props.formalSupplementPolicies.electrical
  const maximum = formal.formalSupplementPolicySnapshotted ? formal.formalSupplementMaximumCount ?? null : configured.maximumCount ?? null
  const validDays = formal.formalSupplementPolicySnapshotted ? formal.formalSupplementValidDays ?? null : configured.validDays ?? null
  const relevant = props.releasePackages.filter(item => item.id !== props.releasePackage?.id && item.scope === supplementScope && isFormalSupplementReason(item))
  const used = relevant.filter(item => item.state === '已发布').length
  const active = relevant.filter(item => ['审批中', '工艺审核', '待批准', '发布中'].includes(item.state)).length
  const validUntilDate = validDays == null ? null : new Date(new Date(formal.publishedAt!).getTime() + validDays * 86400000)
  const expired = Boolean(validUntilDate && Date.now() > validUntilDate.getTime())
  const exhausted = maximum != null && used + active >= maximum
  const countText = maximum == null ? `已发布 ${used} 次，不限次数` : `已发布 ${used}/${maximum} 次${active ? `，在途 ${active} 次` : ''}`
  const timeText = validUntilDate ? `有效期至 ${validUntilDate.toLocaleString('zh-CN', { hour12: false })}` : '不限时间'
  const status = expired ? `${countText}；已超过${timeText.replace('有效期至 ', '')}` : exhausted ? `${countText}；次数已用完` : `${countText}；${timeText}`
  return { allowed: !expired && !exhausted, status, used, active, maximum, validUntil: validUntilDate?.toISOString() ?? '' }
})
const changeReasonText = computed(() => selectedChangeReasons.value.map(reason =>
  reason === '其他' ? `其他 / ${otherChangeReason.value.trim()}` : reason).join('；'))
const changeReasonSummary = computed(() => selectedChangeReasons.value.map(reason => {
  if (reason === '其他') return `计划外 / ${otherChangeReason.value.trim() || '请填写具体原因'}`
  const label = props.changeReasonLabels?.[reason] ?? otherReleaseReasonOptions.find(option => option.value === reason)?.label
  return label ? (reason.includes(' / ') ? releaseReasonCategoryLabel(reason.split(' / ')[0]!) + ' / ' : '') + label : reason
}).join('；'))
const hasPlannedOutsideReason = computed(() => selectedChangeReasons.value.some(isPlannedOutsideReason))
const hasMixedPlannedOutsideReasons = computed(() => hasPlannedOutsideReason.value && selectedChangeReasons.value.length > 1)
const plannedOutsideBatchMessage = '每个计划外发布包只选一个原因，请将其他原因另行发布。'

function changeReasonDisabled(reason: string) {
  if (selectedChangeReasons.value.includes(reason)) return false
  if (reason === '正式补充' && !formalSupplementAvailability.value.allowed) return true
  return hasPlannedOutsideReason.value || isPlannedOutsideReason(reason) && selectedChangeReasons.value.length > 0
}

const draftHasMixedPlannedOutsideReasons = computed(() => {
  if (outside.value) return false
  const reasons = props.releasePackage?.changeReasonSelections
  if (reasons?.length) return reasons.length > 1 && reasons.some(reason => reason.categoryCode === 'Other')
  const legacyReasons = props.releasePackage?.changeReason?.split('；').map(reason => reason.trim()).filter(Boolean) ?? []
  return legacyReasons.length > 1 && legacyReasons.some(isPlannedOutsideReason)
})
const drawingUpgrades = computed(() => (props.releasePackage?.scope ?? scope.value) === 'NonStandardSupplement'
  ? sharedDrawingUpgrades(props.releaseItems, props.drawingReviewCandidates, props.releasePackages)
  : new Map<string, SharedDrawingUpgrade>())
// 用首项连接同组料号，避免每两个料号之间都建立一次关联。
const linkedMaterials = computed(() => {
  const links = new Map<string, Set<string>>()
  const connect = (from: string, to: string) => {
    if (!links.has(from)) links.set(from, new Set())
    links.get(from)!.add(to)
  }
  for (const group of new Set(drawingUpgrades.value.values())) {
    const [first, ...others] = group.items.map(frozenMaterialKey)
    if (!first) continue
    for (const key of others) {
      connect(first, key)
      connect(key, first)
    }
  }
  return links
})
function upgradeFor(item: BomItem) {
  return drawingUpgrades.value.get(releaseInstanceIds(item)[0] ?? '')
}
const draftUpgrade = computed(() => selectedDrawingUpgrades(drawingUpgrades.value, props.releasePackage?.selectedBomItemIds ?? []))
const availableReleaseItems = computed(() => (props.releaseItems.length ? props.releaseItems
  : scope.value.startsWith('Standard') ? props.standardItems : [])
  .filter(row => !row.manuallyExcluded && !row.releaseExcluded && !row.pendingRemoval && !row.releaseConfirmation
    && (!isMaterialCopy(row) || scope.value === 'NonStandardSupplement')
    && (isLongLeadScope(scope.value) || !isNonStandardScope(scope.value)
      || !props.drawingReviewCandidates.some(candidate => candidate.isReferenceOnly && candidate.modelDocumentId === row.sourceDocumentId))
    && (!effectiveRootPath.value || row.sourceInstancePath?.toLowerCase().startsWith(effectiveRootPath.value)
      || isMaterialCopy(row) && !row.sourceInstancePath?.toLowerCase().startsWith('roots/') && rootModels.value.has(row.sourceDocumentId))
    && (!row.kind || row.kind === (scope.value.startsWith('Electrical') ? 'Electrical' : isNonStandardScope(scope.value) ? 'NonStandard' : 'Standard'))))
const releasePageSize = 50
const releaseTableMinWidth = computed(() => isSupplement.value ? supplementWidths.value.reduce((a, b) => a + b, 0) : 920)
const longLeadPage = ref(1)
const formalPage = ref(1)
const supplementPage = ref(1)
const frozenPage = ref(1)
const frozenShowFullBom = ref(false)
const frozenExporting = ref(false)
const frozenExportError = ref('')
const releaseItemComments = ref<ReleaseItemComment[]>([])
const itemCommentsLoading = ref(false)
const itemCommentsError = ref('')
const itemCommentOpen = ref(false)
const itemCommentTarget = ref<FrozenDisplayRow | null>(null)
const itemCommentText = ref('')
const itemCommentSaving = ref(false)
type FrozenDisplayRow = { key: string; materialKey: string; item: BomItem; sourceItems: BomItem[]; change?: string; details?: string[]; previousQuantity?: number; earlyCredit?: number; quantityDelta?: number }
const releaseInstances = ref<BomItem[]>([])
const releaseInstancesLoading = ref(false)
const releaseInstancesError = ref('')
const needsReleaseInstances = computed(() => (!props.releasePackage || editingDraft.value) && (isLongLeadScope(scope.value)
  || ['StandardFormal','NonStandardWithDrawing','ElectricalFormal'].includes(scope.value) && props.longLeadPublishedItems.length > 0)
  && availableReleaseItems.value.some(item => (item.summaryItemIds?.length ?? 0) > 1))
const instanceReleaseItems = computed(() => availableReleaseItems.value.flatMap(item => {
  if ((item.summaryItemIds?.length ?? 0) <= 1) return [item]
  const ids = new Set(item.summaryItemIds)
  const members = releaseInstances.value.filter(member => member.id && ids.has(member.id))
  return members.length === ids.size ? members : [item]
}))
const issueMaterialKey = releaseMaterialKey
const normalizeCommentMaterialKey = (key: string) => key.replace(/\|([^|]+)$/, (_, unit: string) => '|' + releaseUnitCode(unit)).toLocaleLowerCase()
const releaseUnitLabel = (item: BomItem) => u9UnitName(releaseUnitCode(item.unit))
const releaseItemGroupKey = (item: BomItem, index: number) => {
  if (isMaterialCopy(item)) return copyKey(item)
  const materialCode = item.drawingNumber?.trim().toLocaleLowerCase()
  return materialCode
    ? `material:${issueMaterialKey(item).toLocaleLowerCase()}`
    : [
        'item', item.sourceDocumentId, item.sourceConfiguration, item.kind, item.unit, item.name,
        item.specification, item.brand, item.material, item.surfaceTreatment, item.heatTreatment,
        item.weight, item.remark, item.revision, item.sourceDocumentId ? '' : item.id || index,
      ].map(value => String(value ?? '').trim().toLocaleLowerCase()).join('|')
}
const drawingsFor = (item: BomItem) => drawingsForMaterial(props.drawingReviewCandidates, releaseInstanceIds(item), item.sourceDocumentId)
const itemDrawingReviewReady = (item: BomItem) => {
  const drawings = drawingsFor(item)
  return item.kind !== 'NonStandard' || drawings.length > 0 && drawings.every(c => c.drawingDocumentId)
}
const releaseRowDrawingReviewReady = (row: { sourceItems: BomItem[] }) => row.sourceItems.length > 0 && row.sourceItems.every(itemDrawingReviewReady)
const drawingReviewStatusForItem = (item: BomItem) => {
  if (itemDrawingReviewReady(item)) return drawingsFor(item).length > 1 ? drawingsFor(item).length + ' 张随发布包审核' : '随发布包审核'
  return '缺少关联图纸'
}
const releaseRowDrawingReviewStatus = (row: { sourceItems: BomItem[] }) => {
  if (releaseRowDrawingReviewReady(row)) {
    const count = new Set(row.sourceItems.flatMap(drawingsFor).map(c => c.drawingDocumentId)).size
    return count > 1 ? count + ' 张随发布包审核' : '随发布包审核'
  }
  return [...new Set(row.sourceItems.map(drawingReviewStatusForItem))].join('；') || '图纸待发起审核'
}
const currentReleaseKeysByTrackingId = computed(() => new Map(
  instanceReleaseItems.value
    .flatMap((item, index) => [...new Set([item.releaseTrackingId, item.id, ...(item.summaryItemIds ?? [])].filter((id): id is string => Boolean(id)))]
      .map(id => [id, releaseItemGroupKey(item, index)] as const)),
))
const longLeadPublishedQuantities = computed(() => {
  const quantities = new Map<string, number>()
  props.longLeadPublishedItems.forEach((item, index) => {
    const mappedKey = item.releaseTrackingId
      ? currentReleaseKeysByTrackingId.value.get(item.releaseTrackingId) ?? releaseItemGroupKey(item, index)
      : releaseItemGroupKey(item, index)
    const oldKey = releaseItemGroupKey(item, index)
    const key = mappedKey.startsWith('material:') && mappedKey.endsWith(`|${issueMaterialKey(item).split('|').at(-1)?.toLocaleLowerCase()}`) ? mappedKey : oldKey
    quantities.set(key, (quantities.get(key) ?? 0) + Number(item.quantity))
  })
  return quantities
})
const longLeadReleaseRows = computed(() => {
  const grouped = new Map<string, { key: string; item: BomItem; sourceItems: BomItem[] }>()
  instanceReleaseItems.value.forEach((source, index) => {
    const item = { ...source, quantity: releaseQuantity(Number(source.quantity) * (props.bomMultiplier ?? 1)) }
    const key = releaseItemGroupKey(item, index)
    const existing = grouped.get(key)
    if (!existing) {
      grouped.set(key, { key, item: { ...item }, sourceItems: item.id ? [item] : [] })
      return
    }
    existing.item.quantity = Number(existing.item.quantity) + Number(item.quantity)
    if (item.id) existing.sourceItems.push(item)
  })
  return [...grouped.values()].map(row => ({
    ...row,
    item: {
      ...row.item,
      quantity: Math.max(0, releaseQuantity(Number(row.item.quantity) - (longLeadPublishedQuantities.value.get(row.key) ?? 0))),
    },
  })).filter(row => row.sourceItems.length > 0 && row.item.quantity > 0)
})
const eligibleLongLeadRows = computed(() => isLongLeadRelease.value && releaseCheckReady.value
  ? longLeadReleaseRows.value.filter(row => !releaseRowIssues.value.has(row.key)) : [])
const visibleLongLeadRows = computed(() => showUnavailableRows.value && releaseCheckReady.value
  ? longLeadReleaseRows.value : eligibleLongLeadRows.value)
const selectedLongLeadRows = computed(() => {
  const selected = new Set(selectedLongLeadKeys.value)
  return eligibleLongLeadRows.value.filter(row => selected.has(row.key))
})
const selectedBomItemQuantities = computed(() => {
  const quantities: Record<string, number> = {}
  selectedLongLeadRows.value.forEach(row => {
    let remaining = Number(longLeadRequestedQuantities.value[row.key])
    row.sourceItems.forEach(item => {
      if (!item.id || remaining <= 0) return
      const quantity = releaseQuantity(Math.min(Number(item.quantity), remaining))
      if (quantity > 0) quantities[item.id] = quantity
      remaining = releaseQuantity(remaining - quantity)
    })
  })
  return quantities
})
const selectedBomItemIds = computed(() => Object.keys(selectedBomItemQuantities.value))
const longLeadPageCount = computed(() => Math.max(1, Math.ceil(visibleLongLeadRows.value.length / releasePageSize)))
const pagedLongLeadItems = computed(() => {
  const start = (longLeadPage.value - 1) * releasePageSize
  return visibleLongLeadRows.value.slice(start, start + releasePageSize)
})
const formalReleaseRows = computed(() => {
  const grouped = new Map<string, { key: string; item: BomItem; sourceItems: BomItem[]; longLeadPublishedQuantity: number }>()
  instanceReleaseItems.value.forEach((item, index) => {
    const key = releaseItemGroupKey(item, index)
    const existing = grouped.get(key)
    if (!existing) {
      grouped.set(key, {
        key,
        item: { ...item },
        sourceItems: item.id ? [item] : [],
        longLeadPublishedQuantity: longLeadPublishedQuantities.value.get(key) ?? 0,
      })
      return
    }
    existing.item.quantity = Number(existing.item.quantity) + Number(item.quantity)
    if (item.id) existing.sourceItems.push(item)
  })
  return [...grouped.values()].map(row => ({
    ...row,
    remainingQuantity: Math.max(0, releaseQuantity(Number(row.item.quantity) * Number(wholeSetMultiplier.value) - row.longLeadPublishedQuantity)),
  }))
})
const isFormalRowFullyPublished = (row: { remainingQuantity: number }) => row.remainingQuantity <= 0
const fullyPublishedFormalRowCount = computed(() => formalReleaseRows.value.filter(isFormalRowFullyPublished).length)
const formalRowPublishQuantity = (row: { item: BomItem; longLeadPublishedQuantity: number }) =>
  Math.max(0, releaseQuantity(Number(row.item.quantity) * Number(wholeSetMultiplier.value) - row.longLeadPublishedQuantity))
const formalRowPublishTitle = (row: { item: BomItem; longLeadPublishedQuantity: number; remainingQuantity: number }) =>
  isFormalRowFullyPublished(row)
    ? `该物料已发布${row.longLeadPublishedQuantity}/${Number(row.item.quantity) * Number(wholeSetMultiplier.value)}，本次不再新增下发。`
    : `该物料已发布${row.longLeadPublishedQuantity}/${Number(row.item.quantity) * Number(wholeSetMultiplier.value)}，本次正式发布只新增下发${row.remainingQuantity}。`
let releaseInstanceRequest = 0
watch([scope, needsReleaseInstances, () => props.projectId, () => props.token, () => availableReleaseItems.value.map(item => `${releaseInstanceIds(item).join(',')}:${item.quantity}:${item.summaryFingerprint ?? ''}`).join(';')], async () => {
  const request = ++releaseInstanceRequest
  releaseInstancesError.value = ''
  releaseInstances.value = []
  releaseInstancesLoading.value = false
  if (!needsReleaseInstances.value) return
  if (!props.projectId || !props.token) { releaseInstancesError.value = '无法读取BOM结构实例，请重新打开发布页面。'; return }
  releaseInstancesLoading.value = true
  try {
    const kind = scope.value.startsWith('Electrical') ? 'Electrical' : isNonStandardScope(scope.value) ? 'NonStandard' : 'Standard'
    const items = await getBomInstances(props.projectId, kind, props.token)
    if (request !== releaseInstanceRequest) return
    const ids = new Set(items.map(item => item.id))
    if (availableReleaseItems.value.some(item => releaseInstanceIds(item).some(id => !ids.has(id))))
      throw new Error('BOM结构实例已变化，请刷新BOM后重试。')
    releaseInstances.value = items
  } catch (error) {
    if (request === releaseInstanceRequest) {
      console.error('BOM结构实例读取失败', error)
      releaseInstancesError.value = 'BOM结构实例读取未完成，请刷新BOM后重试。'
    }
  } finally {
    if (request === releaseInstanceRequest) releaseInstancesLoading.value = false
  }
}, {immediate:true})
const releaseRowIssues = computed(() => {
  const issues = new Map<string, string[]>()
  if (!checkReleaseItems.value || !releaseCheckReady.value) return issues
  const checks = releaseItemIssues.value
  const rows = isLongLeadRelease.value ? longLeadReleaseRows.value : formalReleaseRows.value
  for (const row of rows) {
    const ids = row.sourceItems.flatMap(releaseInstanceIds)
    const reasons = !ids.length ? ['缺少可发布的BOM实例'] : row.sourceItems.flatMap(item => {
      if (!props.projectId || !props.token) return item.complete ? [] : ['物料资料不完整']
      return releaseInstanceIds(item).flatMap(id => checks?.[id] ?? ['物料尚未完成发布校验，请刷新后重试'])
    })
    if (isNonStandardScope(scope.value) && !releaseRowDrawingReviewReady(row)) reasons.push('缺少关联图纸')
    if (reasons.length) issues.set(row.key, [...new Set(reasons)])
  }
  return issues
})
const releaseCheckReady = computed(() => !props.projectId || !props.token || Boolean(releaseItemIssues.value))
const eligibleFormalRows = computed(() => isFormalRelease.value && releaseCheckReady.value
  ? formalReleaseRows.value.filter(row => !releaseRowIssues.value.has(row.key)) : [])
const visibleFormalRows = computed(() => showUnavailableRows.value && releaseCheckReady.value
  ? formalReleaseRows.value : eligibleFormalRows.value)
const unavailableReleaseCount = computed(() => releaseCheckReady.value ? releaseRowIssues.value.size : 0)
const formalPageCount = computed(() => Math.max(1, Math.ceil(visibleFormalRows.value.length / releasePageSize)))
const pagedFormalReleaseRows = computed(() => {
  const start = (formalPage.value - 1) * releasePageSize
  return visibleFormalRows.value.slice(start, start + releasePageSize)
})
const retainedSupplementItems = computed(() => (props.releaseItems.length ? props.releaseItems : props.standardItems)
  .filter(item => !item.manuallyExcluded && !item.pendingRemoval && (item.releaseConfirmation || item.releaseExcluded)))
const previousSupplementItems = computed(() => (props.releaseItems.length ? props.releaseItems : props.standardItems).some(item => item.summaryItemIds?.length)
  ? props.previousSummaryItems ?? props.previousVersionItems : props.previousVersionItems)
const comparedSupplementRows = computed(() => changedRows([...availableReleaseItems.value, ...retainedSupplementItems.value],
  previousSupplementItems.value, Number(wholeSetMultiplier.value), props.previousVersionMultiplier ?? 1))
const supplementRows = computed(() => {
  const rows = comparedSupplementRows.value.filter(row => !row.item.releaseConfirmation && !row.item.releaseExcluded)
  if (scope.value !== 'NonStandardSupplement') return rows
  const changed = new Set(rows.map(row => row.item))
  for (const item of availableReleaseItems.value) {
    if (changed.has(item)) continue
    if (upgradeFor(item)) {
      rows.push({ item, change: '修改', details: ['共用图纸升版，物料按各自工艺生成生产图'] })
    } else if (drawingsFor(item).some(c => c.hasUnreleasedDrawingChanges)) {
      rows.push({ item, change: '修改', details: ['2D图纸较正式版有新存档或关联变化，纳入本次变更发布'] })
    }
  }
  return rows
})
const supplementRowKey = (row: { change: string; item: BomItem }) => `${row.change}|${row.item.id ?? itemKey(row.item)}`
type SupplementRow = (typeof supplementRows.value)[number]
const selectedChangeFilter = ref('全部')
const changeFilters = ['全部','新增','修改','增量','减量','删除','顺延']
const productionImpact = ref<ProductionBomImpact[]>([])
const impactState = ref('')
watch([scope,canShowReleaseForm,()=>props.projectId,()=>props.token],async ([mode,show,projectId,token],_,onCleanup)=>{
  let active=true
  onCleanup(()=>{active=false})
  productionImpact.value=[]
  impactState.value=''
  selectedChangeFilter.value='全部'
  if (!show || mode!=='NonStandardSupplement' || !projectId || !token) return
  impactState.value='核对生产执行量中…'
  try {
    const result = await listProductionBomImpact(projectId,token)
    if(active){productionImpact.value=result;impactState.value=''}
  } catch {
    if(active) impactState.value='生产执行量未核实，请核对权限或联系生产人员。'
  }
},{immediate:true})
const impactById=computed(()=>{
  const index=new Map<string, ProductionBomImpact[]>()
  for(const entry of productionImpact.value) for(const id of new Set([...entry.sourceBomItemIds,...entry.sourceTrackingIds])){
    const values=index.get(id) ?? []
    values.push(entry);index.set(id,values)
  }
  return index
})
function productionImpactText(row:SupplementRow) {
  if(scope.value!=='NonStandardSupplement' || impactState.value || !row.previousItem) return ''
  const ids=[...releaseInstanceIds(row.previousItem),row.previousItem.releaseTrackingId]
  const matched=new Set(ids.flatMap(id=>id ? impactById.value.get(id) ?? [] : []))
  if(!matched.size) return '未跟踪'
  let assigned=0,issued=0,frozen=0
  for(const entry of matched){assigned+=entry.assigned;issued+=entry.issued;frozen+=entry.frozen}
  return `已分配 ${assigned} · 已下发 ${issued} · 已冻结 ${frozen}${(assigned>0 || issued>0) && supplementDelta(row)<0?' · 请核对在制和采购余量':''}`
}
function supplementBefore(row:SupplementRow) {
  return releaseQuantity(Number(row.previousItem?.quantity ?? (row.change==='修改'?row.item.quantity:0)) * Number(props.previousVersionMultiplier ?? 1))
}
function supplementAfter(row:SupplementRow) {
  return row.change==='删除' ? 0 : releaseQuantity(Number(row.item.quantity)*Number(wholeSetMultiplier.value))
}
function supplementDelta(row:SupplementRow) {
  return Number((Number(supplementAfter(row))-Number(supplementBefore(row))).toFixed(4))
}
const changeSets = computed(() => {
  const sets = new Map(changeFilters.map(label=>[label,[] as SupplementRow[]]))
  const selected = new Set(selectedSupplementKeys.value)
  for (const row of supplementRows.value) {
    sets.get('全部')!.push(row)
    if (!selected.has(supplementRowKey(row))) { sets.get('顺延')!.push(row); continue }
    sets.get(row.change)?.push(row)
    const delta=supplementDelta(row)
    if (delta) sets.get(delta>0?'增量':'减量')!.push(row)
  }
  return sets
})
const filteredSupplementRows = computed(() => changeSets.value.get(selectedChangeFilter.value) ?? [])
const supplementPageCount = computed(() => Math.max(1, Math.ceil(filteredSupplementRows.value.length / releasePageSize)))
watch(selectedChangeFilter,()=>{supplementPage.value=1})
watch(supplementPageCount,count=>{if(supplementPage.value>count) supplementPage.value=count})
const pagedSupplementRows = computed(() => {
  const start = (supplementPage.value - 1) * releasePageSize
  return filteredSupplementRows.value.slice(start, start + releasePageSize)
})
// 每项变更均由本次选择决定；删除项必须单独明确勾选。
const supplementRowSelectable = (_row: { change: string }) => true
const supplementRowReady = (row: { change: string; item: BomItem }) => supplementRowSelectable(row)
  && (row.change === '删除' || scope.value !== 'NonStandardSupplement' || itemDrawingReviewReady(row.item))
const readySupplementKeys = computed(() => supplementRows.value.filter(row => row.change !== '删除' && supplementRowReady(row)).map(supplementRowKey))
const allSupplementSelected = computed(() => readySupplementKeys.value.length > 0
  && readySupplementKeys.value.every(key => selectedSupplementKeys.value.includes(key)))
function toggleAllSupplement(checked: boolean) {
  const removals = selectedSupplementKeys.value.filter(key=>key.startsWith('删除|'))
  selectedSupplementKeys.value = checked ? [...readySupplementKeys.value, ...removals] : removals
}
// 本次不纳入的新增/修改项（顺延到下一次变更）不参与发布范围校验。
const isDeferredSupplementRow = (row: { change: string; item: BomItem }) =>
  supplementRowSelectable(row) && !selectedSupplementKeys.value.includes(supplementRowKey(row))
const supplementProcess = computed(() => sharedDrawingLabel(availableReleaseItems.value))
const copyProcessProblem = computed(() => scope.value === 'NonStandardSupplement'
  ? duplicateCopyProcess(supplementRows.value.filter(row => row.change !== '删除' && !isDeferredSupplementRow(row)).map(row => row.item))
  : '')
const supplementMultiplierChanged = computed(() => isSupplement.value && Number(wholeSetMultiplier.value) !== (props.previousVersionMultiplier ?? 1))
const blockedMultiplierRows = computed(() => supplementMultiplierChanged.value ? comparedSupplementRows.value
  .filter(row => row.change !== '删除' && row.previousItem && (row.item.releaseConfirmation || row.item.releaseExcluded)) : [])
const hasUnconfirmedMultiplierChanges = computed(() => supplementMultiplierChanged.value
  && (supplementRows.value.some(isDeferredSupplementRow) || blockedMultiplierRows.value.length > 0))
const selectedSupplementBomItemIds = computed<string[] | undefined>(() => {
  const ids = [...new Set(supplementRows.value.filter(row => row.change !== '删除' && supplementRowSelectable(row)
    && selectedSupplementKeys.value.includes(supplementRowKey(row))).flatMap(row => releaseInstanceIds(row.item)))]
  return ids
})
const selectedUpgrade = computed(() => selectedDrawingUpgrades(drawingUpgrades.value, selectedSupplementBomItemIds.value ?? []))
const confirmedRemovedBomItemIds = computed(() => [...new Set(supplementRows.value.filter(row => row.change === '删除'
  && selectedSupplementKeys.value.includes(supplementRowKey(row))).flatMap(row => releaseInstanceIds(row.item)))])
const isLongLeadRelease = computed(() => isLongLeadScope(scope.value))
const isFormalRelease = computed(() => scope.value === 'StandardFormal' || scope.value === 'ElectricalFormal' || scope.value === 'NonStandardWithDrawing')
const checkReleaseItems = computed(() => isLongLeadRelease.value || isFormalRelease.value)
// 三类BOM的每个发布阶段都支持选择本次发布的部分物料，规则与标准件正式发布一致。
// 未勾选的新增/修改项顺延；未确认的删除项保留上一正式值。
const selectedScopedBomItemIds = computed<string[] | undefined>(() => isLongLeadRelease.value
  ? selectedBomItemIds.value
  : isFormalRelease.value ? selectedFormalBomItemIds.value : selectedSupplementBomItemIds.value)
const initialBomItemIds = computed(() => props.releasePackage || !props.initialBomItemIds
  ? undefined : new Set(props.initialBomItemIds))
const formalDraftIds = computed(() => props.releasePackage && editingDraft.value ? new Set(props.releasePackage.selectedBomItemIds) : undefined)
const selectedFormalRows = computed(() => eligibleFormalRows.value.filter(row => {
  const override = formalSelectionOverrides.value[row.key]
  if (override !== undefined) return override
  const ids = row.sourceItems.flatMap(releaseInstanceIds)
  if (formalDraftIds.value) return isFormalRowFullyPublished(row) || ids.every(id => formalDraftIds.value!.has(id))
  return !initialBomItemIds.value || ids.some(id => initialBomItemIds.value!.has(id))
}))
const selectedFormalKeys = computed(() => selectedFormalRows.value.map(row => row.key))
const selectedFormalBomItemIds = computed(() => [...new Set(selectedFormalRows.value.flatMap(row => row.sourceItems.flatMap(releaseInstanceIds)))])
const releaseIssueDraftId = computed(() => editingDraft.value ? props.releasePackage?.id : undefined)
const releaseItemFingerprint = computed(() => availableReleaseItems.value.map(item => [releaseInstanceIds(item), item.summaryFingerprint,
  item.revision, item.drawingNumber, item.name, item.specification, item.brand, item.unit, item.material, item.surfaceTreatment, item.heatTreatment,
  item.weight, item.remark, item.quantity, item.complete, item.pendingClassification, item.manualUnmatched].join(':')).join('\n'))
watch([scope, canShowReleaseForm, () => props.projectId, () => props.token, releaseIssueDraftId, releaseItemFingerprint, releaseIssuesRetry],
  async ([selectedScope, canShow, projectId, token, draftId], _previous, onCleanup) => {
    releaseItemIssues.value = undefined
    releaseIssuesLoading.value = false
    releaseIssuesError.value = ''
    if (!checkReleaseItems.value || !canShow || !projectId || !token) return
    let current = true
    onCleanup(() => { current = false })
    releaseIssuesLoading.value = true
    try {
      const kind = isNonStandardScope(selectedScope) ? 'NonStandard' : selectedScope.startsWith('Electrical') ? 'Electrical' : 'Standard'
      const result = await getReleaseItemIssues(projectId, kind, token, draftId, isLongLeadScope(selectedScope))
      if (current) releaseItemIssues.value = result
    } catch {
      if (current) releaseIssuesError.value = '未能完成发布条件校验，请重试。'
    } finally {
      if (current) releaseIssuesLoading.value = false
    }
  }, { immediate: true })
const releaseDetailRowCount = computed(() => {
  if (isLongLeadRelease.value) return visibleLongLeadRows.value.length
  if (isFormalRelease.value) return visibleFormalRows.value.length
  return filteredSupplementRows.value.length
})
const releaseDetailPage = computed(() => {
  if (isLongLeadRelease.value) return longLeadPage.value
  if (isFormalRelease.value) return formalPage.value
  return supplementPage.value
})
const releaseDetailPageCount = computed(() => {
  if (isLongLeadRelease.value) return longLeadPageCount.value
  if (isFormalRelease.value) return formalPageCount.value
  return supplementPageCount.value
})
const releaseDetailLegend = computed(() => {
  if (isLongLeadRelease.value) return `选择长交期${scope.value === 'NonStandardLongLead' ? '非标件' : scope.value === 'ElectricalLongLead' ? '电气件' : '标准件'}（已选 ${selectedLongLeadRows.value.length} 项）`
  if (isFormalRelease.value) return `正式发布内容（已选 ${selectedFormalKeys.value.length} / 可发布 ${eligibleFormalRows.value.length} 项 · 整套倍率 ×${wholeSetMultiplier.value}${fullyPublishedFormalRowCount.value ? ` · ${fullyPublishedFormalRowCount.value} 项已发布不再重复下发` : ''}）`
  const deferrableCount = supplementRows.value.filter(row => row.change !== '删除' && supplementRowSelectable(row)).length
  return deferrableCount
    ? `增补/变更内容（共 ${supplementRows.value.length} 项变更 · 新增/修改项已选 ${selectedSupplementKeys.value.filter(key => !key.startsWith('删除|')).length} / ${deferrableCount} 项 · 未勾选的新增/修改项顺延到下一次变更 · 删除项须逐项确认 · 整套倍率 ×${wholeSetMultiplier.value}）`
    : `增补/变更内容（共 ${supplementRows.value.length} 项变更 · 整套倍率 ×${wholeSetMultiplier.value}）`
})
const releaseDetailEmptyText = computed(() => {
  if (checkReleaseItems.value && releaseIssuesLoading.value) return '正在校验发布条件…'
  if (checkReleaseItems.value && releaseIssuesError.value) return releaseIssuesError.value
  if (isLongLeadRelease.value) return `当前没有剩余可发布数量的${scope.value === 'NonStandardLongLead' ? '非标件' : scope.value === 'ElectricalLongLead' ? '电气件' : '标准件'}。`
  if (isFormalRelease.value) return '当前没有可发布的物料。'
  return '与上一正式发布版相比，当前没有增补或变更内容。'
})
const hasInvalidLongLeadQuantity = computed(() => selectedLongLeadRows.value.some(row => {
  const requested = Number(longLeadRequestedQuantities.value[row.key])
  return !Number.isFinite(requested) || requested <= 0 || requested > Number(row.item.quantity)
}))
const hasInvalidWholeSetMultiplier = computed(() => !isLongLeadRelease.value
  && (!Number.isInteger(Number(wholeSetMultiplier.value)) || Number(wholeSetMultiplier.value) < 1 || Number(wholeSetMultiplier.value) > 1000))
const hasBlockedNonStandardDrawingReview = computed(() => scope.value === 'NonStandardSupplement'
  && supplementRows.value.some(row => row.change !== '删除' && !isDeferredSupplementRow(row) && !itemDrawingReviewReady(row.item)))
const drawingReviewBlockMessage = computed(() => hasBlockedNonStandardDrawingReview.value
  ? '当前范围存在未关联图纸的非标件，请补齐关联后创建草稿；无需提前发起2D审核。' : '')
const createDisabled = computed(() => props.pending
  || !!copyProcessProblem.value || selectedUpgrade.value.incomplete
  || deliveryScope.value && !drawingRequiredOn.value
  || isLongLeadRelease.value && selectedBomItemIds.value.length === 0
  || isLongLeadRelease.value && hasInvalidLongLeadQuantity.value
  || isFormalRelease.value && selectedFormalBomItemIds.value.length === 0
  || isSupplement.value && (selectedScopedBomItemIds.value?.length ?? 0) === 0 && confirmedRemovedBomItemIds.value.length === 0
  || isSupplement.value && supplementRows.value.length > 0 && !supplementRows.value.some(row => !isDeferredSupplementRow(row))
  || hasInvalidWholeSetMultiplier.value
  || hasUnconfirmedMultiplierChanges.value
  || needsReleaseInstances.value && (releaseInstancesLoading.value || Boolean(releaseInstancesError.value))
  || isSupplement.value && selectedChangeReasons.value.length === 0
  || isSupplement.value && hasMixedPlannedOutsideReasons.value
  || isSupplement.value && selectedChangeReasons.value.includes('其他') && !otherChangeReason.value.trim()
  || isSupplement.value && selectedChangeReasons.value.includes('正式补充') && !formalSupplementAvailability.value.allowed
  || hasBlockedNonStandardDrawingReview.value)
const requiresDrawingFiles = computed(() => props.releasePackage?.locksDocuments ?? (isNonStandardScope(scope.value) && !isLongLeadScope(scope.value)))
const isCurrentTaskAssignee = computed(() => Boolean(currentTask.value
  && canSignNode(currentTask.value, props.username)))
const electricalInboxApproval = computed(() => !!props.releasePackage?.steps.some(step => step.participants?.electricalApproval))
const canHandleCurrentTask = computed(() => props.assignedApprovalTaskId
  ? props.assignedApprovalTaskId === currentTask.value?.id
  : !electricalInboxApproval.value && projectWritable.value && props.canDecide && isCurrentTaskAssignee.value)
const filteredTransferCandidates = computed(() => {
  const query = transferQuery.value.trim().toLocaleLowerCase()
  if (!query) return transferCandidates.value
  return transferCandidates.value.filter(item => matchesUserSearch(item.displayName, query, item.username))
})
const frozenItems = computed(() => {
  if (!props.releasePackage || outside.value) return []
  if (props.assignedApprovalTaskId && props.releasePackage.scope === 'LegacyCombined')
    return [...props.releasePackage.standardBomSnapshot, ...props.releasePackage.nonStandardBomSnapshot, ...props.releasePackage.electricalBomSnapshot]
  if (props.releasePackage.scope.startsWith('Electrical')) return props.releasePackage.electricalBomSnapshot
  if (isNonStandardScope(props.releasePackage.scope)) return props.releasePackage.nonStandardBomSnapshot
  return props.releasePackage.standardBomSnapshot
})
const frozenProcess = computed(() => sharedDrawingLabel(frozenItems.value))
const frozenSummaryRows = computed<FrozenDisplayRow[]>(() => {
  const grouped = new Map<string, FrozenDisplayRow>()
  frozenItems.value.forEach((item, index) => {
    const materialKey = frozenMaterialKey(item)
    const summaryKey = frozenSummaryKey(item)
    const existing = grouped.get(summaryKey)
    if (!existing) {
      grouped.set(summaryKey, { key: summaryKey || `summary-${index}`, materialKey, item: { ...item }, sourceItems: [item] })
      return
    }
    existing.item.quantity = Number(existing.item.quantity) + Number(item.quantity)
    existing.sourceItems.push(item)
  })
  return [...grouped.values()].map(row => ({
    ...row,
    item: { ...row.item, quantity: Number(row.item.quantity) * (props.releasePackage?.wholeSetMultiplier ?? 1) },
  }))
})
const isFrozenSupplement = computed(() => Boolean(props.releasePackage && isSupplementScope(props.releasePackage.scope)))
const isFrozenFormal = computed(() => Boolean(props.releasePackage && ['StandardFormal', 'NonStandardWithDrawing', 'ElectricalFormal'].includes(props.releasePackage.scope)))
const supportsFrozenExport = computed(() => isFrozenSupplement.value || isFrozenFormal.value || Boolean(props.releasePackage && isLongLeadScope(props.releasePackage.scope)))
const canExportFrozen = computed(() => !props.assignedApprovalTaskId && projectExport.value && supportsFrozenExport.value
  && canExportBom(props.releasePackage?.scope.startsWith('Electrical') ? 'Electrical' : 'Standard'))
const showFrozenChanges = computed(() => !props.assignedApprovalTaskId && isFrozenSupplement.value && !frozenShowFullBom.value)
// 导出比较实际发布总量，分别使用两次发布的倍率，不读取当前工作区或分页行。
const frozenExportChanges = computed(() => props.releasePackage
  ? frozenBomChanges(props.releasePackage, frozenItems.value, props.previousVersionItems, props.previousVersionMultiplier ?? 1) : [])
const frozenEarlyCredits = computed(() => props.releasePackage ? releaseEarlyCredits(props.releasePackage, props.releasePackages) : new Map<string, number>())
const earlyCreditFor = (item: BomItem, removed = false) => removed ? 0 : frozenEarlyCredits.value.get(issueMaterialKey(item)) ?? 0
const frozenExportRowCount = computed(() => isFrozenSupplement.value ? frozenExportChanges.value.length : frozenSummaryRows.value.length)
async function exportFrozenBom() {
  const release = props.releasePackage
  const projectId = props.projectId
  if (frozenExporting.value || !release || !canExportFrozen.value || !frozenExportRowCount.value || !projectId || !props.token) return
  const materialHeaders = ['序号', '物料编码', '物料名称', '型号', '版本', '品牌', '材质', '表面处理', '热处理', '单位']
  const materialValues = (item: BomItem, index: number) => [index + 1, item.drawingNumber || '', item.name || '', item.specification || '',
    packageRevisionLabel(item, release), item.brand || '', item.material || '', item.surfaceTreatment || '', item.heatTreatment || '', u9UnitName(item.unit || '')]
  const supplement = isFrozenSupplement.value
  const formal = isFrozenFormal.value
  const headers = [...materialHeaders, ...(supplement ? ['需求净变更', '变更前总量', '首次提前抵扣', '变更后总量', '备注', '变更', '变更明细']
    : formal ? ['BOM总量', '前期已发布', '本次新增下发', '备注'] : ['数量', '备注'])]
  const rows = supplement ? frozenExportChanges.value.map((row, index) => {
    const before = Number(row.previousItem?.quantity ?? 0)
    const after = row.change === '删除' ? 0 : Number(row.item.quantity)
    const credit = earlyCreditFor(row.item, row.change === '删除')
    return [...materialValues(row.item, index), releaseQuantity(after - before - credit), before, credit, after, row.item.remark || '', row.change, row.details?.join('；')]
  }) : frozenSummaryRows.value.map((row, index) => [...materialValues(row.item, index),
    ...(formal ? [Number(row.item.quantity), priorQuantityForRow(row), newIssueQuantityForRow(row)] : [Number(row.item.quantity)]), row.item.remark || ''])
  frozenExporting.value = true
  frozenExportError.value = ''
  try {
    const metadata = await getProjectExportMetadata(projectId, props.token, release.id)
    if (props.releasePackage?.id !== release.id || props.projectId !== projectId || !canExportFrozen.value) return
    const workbook = createProductionBomWorkbook(
      headers, rows,
      { ...metadata, title: supplement ? '发布BOM变更清单' : '发布BOM清单', versionLabel: '发布包', version: release.number,
        notes: supplement ? '需求净变更＝变更后总量－变更前总量－首次提前抵扣；提前量仅在首次纳入正式基线时抵扣。负数表示减少需求，不代表已退料。'
          : formal ? '使用本发布包冻结BOM，数量包含整套倍率；本次新增下发为BOM总量减去前期长交期已发布数量，不足0时按0计算。'
            : '使用本长交期发布包冻结BOM，数量为本包实际发布数量。' },
    )
    await downloadGeneratedFile(workbook, `${release.number}-${supplement ? 'BOM变更' : 'BOM'}.xlsx`.replace(/[<>:"/\\|?*]/g, '_'))
  } catch (cause) {
    if (cause instanceof DOMException && cause.name === 'AbortError') return
    console.error('发布BOM导出失败', cause)
    if (props.releasePackage?.id === release.id && props.projectId === projectId) frozenExportError.value = '导出BOM失败，请检查网络后重试；若仍失败，请联系管理员。'
  } finally { frozenExporting.value = false }
}
const frozenChangeRows = computed<FrozenDisplayRow[]>(() => frozenExportChanges.value.map((row, index) => ({
  ...row,
  key: `change:${row.item.id || index}:${row.change}`,
  materialKey: frozenMaterialKey(row.item),
  item: { ...row.item, quantity: row.change === '删除' ? 0 : Number(row.item.quantity) },
  previousQuantity: Number(row.previousItem?.quantity ?? 0),
  earlyCredit: earlyCreditFor(row.item, row.change === '删除'),
  quantityDelta: frozenNetChange(row, earlyCreditFor(row.item, row.change === '删除')),
  sourceItems: (row.change === '删除' ? props.previousVersionItems : frozenItems.value)
    .filter(item => row.item.summaryItemIds?.some(id => releaseInstanceIds(item).includes(id))),
})))
const frozenDisplayRows = computed(() => showFrozenChanges.value ? frozenChangeRows.value : frozenSummaryRows.value)
function frozenDeliveryLabel(row: FrozenDisplayRow) {
  if (row.change === '删除') return '—'
  const release = props.releasePackage
  const labels = row.sourceItems.flatMap(item => {
    const drawingIds = drawingsFor(item).map(c => c.drawingDocumentId)
    const ids = releaseInstanceIds(item)
    return (ids.length ? ids : ['']).flatMap(id => (drawingIds.length ? drawingIds : [null]).map(drawingId => {
      const override = release?.bomItemDeliveryOverrides?.[id]
        ?? (drawingId ? release?.drawingDeliveryOverrides?.[drawingId] : undefined)
      const priority = override?.priority ?? release?.drawingPriority ?? 'Normal'
      return `${({ Normal: '普通', Priority: '优先', Urgent: '紧急' })[priority]} · ${override?.requiredOn || release?.drawingRequiredOn || '未设置'}`
    }))
  })
  return [...new Set(labels)].join('；') || `普通 · ${release?.drawingRequiredOn || '未设置'}`
}
const frozenPageCount = computed(() => Math.max(1, Math.ceil(frozenDisplayRows.value.length / releasePageSize)))
const showFormalIssueQuantities = isFrozenFormal
const formalPriorQuantities = frozenEarlyCredits
const priorQuantityForRow = (row: FrozenDisplayRow) => formalPriorQuantities.value.get(issueMaterialKey(row.item)) ?? 0
const newIssueQuantityForRow = (row: FrozenDisplayRow) => Math.max(0, Number(row.item.quantity) - priorQuantityForRow(row))
const frozenUnitTotals = computed(() => {
  const units = new Map<string, { target: number; added: number; reduced: number }>()
  const add = (unit: string, target: number, delta: number) => {
    const code = releaseUnitCode(unit), total = units.get(code) ?? { target: 0, added: 0, reduced: 0 }
    total.target = releaseQuantity(total.target + target)
    total.added = releaseQuantity(total.added + Math.max(0, delta))
    total.reduced = releaseQuantity(total.reduced + Math.max(0, -delta))
    units.set(code, total)
  }
  frozenSummaryRows.value.forEach(row => add(row.item.unit, Number(row.item.quantity), isFrozenSupplement.value ? 0
    : isFrozenFormal.value ? newIssueQuantityForRow(row) : Number(row.item.quantity)))
  if (isFrozenSupplement.value) frozenChangeRows.value.forEach(row => add(row.item.unit, 0, row.quantityDelta ?? 0))
  return [...units].map(([code, totals]) => ({ code, name: u9UnitName(code), ...totals }))
})
const pagedFrozenRows = computed(() => {
  const start = (frozenPage.value - 1) * releasePageSize
  return frozenDisplayRows.value.slice(start, start + releasePageSize)
})
const canEmergencyCurrent = ref(false)
const reviewProgress = ref<InstanceType<typeof ReleaseReviewProgress>>()
let emergencyCheck = 0
watch([() => currentTask.value?.id, () => props.token, () => props.canEmergencyDecide, electricalInboxApproval], async ([taskId]) => {
  const check = ++emergencyCheck
  canEmergencyCurrent.value = false
  if (electricalInboxApproval.value) return
  if (!taskId || !props.token || props.assignedApprovalTaskId) { canEmergencyCurrent.value = !props.assignedApprovalTaskId && props.canEmergencyDecide; return }
  try {
    const result = await getApprovalEmergencyCapability(taskId as string, props.token)
    if (check === emergencyCheck) canEmergencyCurrent.value = result.canDecide
  } catch { if (check === emergencyCheck) canEmergencyCurrent.value = props.canEmergencyDecide }
}, { immediate: true })
const canAddItemComment = computed(() => !props.assignedApprovalTaskId && !electricalInboxApproval.value && Boolean(currentTask.value && (canHandleCurrentTask.value || props.canEmergencyDecide)))
const selectedItemComments = computed(() => itemCommentTarget.value
  ? releaseItemComments.value.filter(item => normalizeCommentMaterialKey(item.materialKey) === itemCommentTarget.value!.materialKey)
  : [])
const frozenDiff = computed(() => {
  const rows = frozenExportChanges.value
  return {
    added: rows.filter(row => row.change === '新增').length,
    modified: rows.filter(row => row.change === '修改').length,
    removed: rows.filter(row => row.change === '删除').length,
  }
})

watch([visibleReleaseTypes, () => props.preferredScope], ([items, preferred]) => {
  const preferredItem = items.find(item => item.value === preferred)
  if (preferredItem) scope.value = preferredItem.value
  else if (items.length && !items.some(item => item.value === scope.value)) scope.value = items[0].value
}, { immediate: true })
async function loadProjectPlan() {
  if (!planReadable.value || !props.projectId || !props.token) {
    projectPlan.value = null
    return
  }
  try {
    projectPlan.value = await readProjectPlan(props.projectId, props.token)
  } catch {
    projectPlan.value = null
  }
}
watch([() => props.projectId, () => props.token, planReadable], () => { void loadProjectPlan() }, { immediate: true })
watch(() => props.releasePackage?.id, () => {
  relatedOplIssueIds.value = []
  frozenPage.value = 1
  frozenShowFullBom.value = false
  frozenExportError.value = ''
  editingDraft.value = false
  itemCommentOpen.value = false
  comment.value = ''
  approvalCommentError.value = ''
})
watch(showFrozenChanges, () => { frozenPage.value = 1 })
watch([() => props.releasePackage?.id, () => props.token, generalReleases], () => { void loadReleaseItemComments() }, { immediate: true })
watch(scope, () => {
  if (!editingDraft.value) relatedOplIssueIds.value = []
  longLeadPage.value = 1
  formalPage.value = 1
  supplementPage.value = 1
})
watch(() => props.projectId, () => { relatedOplIssueIds.value = [] })
watch([scope, defaultDrawingRequiredOn], ([nextScope, nextDefault], [previousScope, previousDefault]) => {
  if (!deliveryScope.value || props.releasePackage || editingDraft.value) return
  const isNewScope = nextScope !== previousScope
  const isUntouchedDefault = !drawingRequiredOn.value || drawingRequiredOn.value === previousDefault
  if (isNewScope || isUntouchedDefault) {
    drawingRequiredOn.value = nextDefault
    if (isNewScope) bomItemDeliveryOverrides.value = {}
  }
}, { immediate: true })
watch([() => availableReleaseItems.value.length, () => supplementRows.value.length, formalPageCount, longLeadPageCount], () => {
  if (!isLongLeadRelease.value) longLeadPage.value = 1
  else longLeadPage.value = Math.min(longLeadPage.value, longLeadPageCount.value)
  formalPage.value = Math.min(formalPage.value, formalPageCount.value)
  supplementPage.value = Math.min(supplementPage.value, supplementPageCount.value)
})
watch(eligibleLongLeadRows, rows => {
  if (!isLongLeadRelease.value || !releaseCheckReady.value) return
  const availableKeys = new Set(rows.map(row => row.key))
  selectedLongLeadKeys.value = selectedLongLeadKeys.value.filter(key => availableKeys.has(key))
  longLeadRequestedQuantities.value = Object.fromEntries(Object.entries(longLeadRequestedQuantities.value).filter(([key]) => availableKeys.has(key)))
})
watch([scope, releaseIssueDraftId, initialBomItemIds], () => {
  formalSelectionOverrides.value = {}
  showUnavailableRows.value = false
  formalPage.value = 1
}, { flush: 'sync' })
watch([scope, () => readySupplementKeys.value.join('\n')], ([mode],previous) => {
  if (initialBomItemIds.value) return
  const prior = previous?.[0]===mode ? new Set(previous[1]?.split('\n')) : new Set<string>()
  const chosen = new Set(selectedSupplementKeys.value)
  selectedSupplementKeys.value = isSupplement.value ? [
    ...readySupplementKeys.value.filter(key=>!prior.has(key)||chosen.has(key)),
    ...(previous?.[0]===mode ? supplementRows.value.filter(row=>row.change==='删除' && chosen.has(supplementRowKey(row))).map(supplementRowKey) : [])
  ] : []
}, { immediate: true, flush: 'sync' })

// 汇总行需等结构实例到齐，再按表格勾选的实例身份初始化一次，保留随后手动调整的选择。
const awaitingInitialInstances = computed(() => (needsReleaseInstances.value && !releaseInstances.value.length)
  || (scope.value === 'NonStandardSupplement' && !props.drawingReviewCandidates.length)
  || (checkReleaseItems.value && !releaseCheckReady.value))
let initialSelectionApplied = false
watch([scope, initialBomItemIds, awaitingInitialInstances], ([nextScope, ids, waiting], previous) => {
  if (!ids) {
    if (previous?.[1] && !props.releasePackage) {
      selectedLongLeadKeys.value = []
      longLeadRequestedQuantities.value = {}
      selectedSupplementKeys.value = isSupplement.value ? [...readySupplementKeys.value] : []
    }
    return
  }
  const newSelection = nextScope !== previous?.[0] || ids !== previous?.[1]
  if (newSelection) {
    initialSelectionApplied = false
    selectedLongLeadKeys.value = []
    longLeadRequestedQuantities.value = {}
    selectedSupplementKeys.value = []
  }
  if (waiting || initialSelectionApplied) return
  initialSelectionApplied = true
  const matchesItem = (item: BomItem) => releaseInstanceIds(item).some(id => ids.has(id))
  const pageFor = (index: number) => index < 0 ? 1 : Math.floor(index / releasePageSize) + 1
  if (isLongLeadRelease.value) {
    const rows = eligibleLongLeadRows.value
    const selectedRows = rows.filter(row => row.sourceItems.some(matchesItem))
    selectedLongLeadKeys.value = selectedRows.map(row => row.key)
    longLeadRequestedQuantities.value = Object.fromEntries(selectedRows.map(row => [row.key, Number(row.item.quantity)]))
    longLeadPage.value = pageFor(rows.findIndex(row => row === selectedRows[0]))
  } else if (isFormalRelease.value) {
    const rows = eligibleFormalRows.value
    const selectedRows = rows.filter(row => row.sourceItems.some(matchesItem))
    formalPage.value = pageFor(rows.findIndex(row => row === selectedRows[0]))
  } else {
    const rows = supplementRows.value
    const readyRows = rows.filter(row => row.change !== '删除' && supplementRowReady(row))
    const groups = supplementMaterialGroups(readyRows.filter(row => matchesItem(row.item)).map(row => row.item))
    const selectedRows = readyRows.filter(row => groups.has(frozenMaterialKey(row.item)))
    selectedSupplementKeys.value = selectedRows.map(supplementRowKey)
    supplementPage.value = pageFor(rows.findIndex(row => row === selectedRows[0]))
  }
}, { immediate: true })

function create() {
  if (!canShowReleaseForm.value || createDisabled.value) return
  const input: CreateReleasePackageInput = {
    changeReason: isSupplement.value ? changeReasonText.value : releaseNote.value,
    scope: scope.value,
    selectedBomItemIds: selectedScopedBomItemIds.value ?? [],
    confirmedRemovedBomItemIds: isSupplement.value ? confirmedRemovedBomItemIds.value : [],
    relatedOplIssueIds: isSupplement.value ? relatedOplIssueIds.value : [],
    selectedBomItemQuantities: isLongLeadRelease.value ? selectedBomItemQuantities.value : undefined,
    wholeSetMultiplier: isLongLeadRelease.value ? 1 : Number(wholeSetMultiplier.value),
    ...(deliveryScope.value ? {
      drawingPriority: drawingPriority.value,
      drawingRequiredOn: drawingRequiredOn.value,
      drawingDeliveryOverrides: selectedDrawingDeliveryOverrides.value,
      bomItemDeliveryOverrides: selectedBomItemDeliveryOverrides.value,
    } : {}),
  }
  if (editingDraft.value && props.releasePackage) {
    emit('updateDraft', props.releasePackage.id, {
      changeReason: input.changeReason,
      selectedBomItemIds: input.selectedBomItemIds,
      confirmedRemovedBomItemIds: input.confirmedRemovedBomItemIds,
      relatedOplIssueIds: input.relatedOplIssueIds,
      selectedBomItemQuantities: input.selectedBomItemQuantities,
      wholeSetMultiplier: input.wholeSetMultiplier,
      ...(deliveryScope.value ? {
        drawingPriority: input.drawingPriority,
        drawingRequiredOn: input.drawingRequiredOn,
        drawingDeliveryOverrides: input.drawingDeliveryOverrides,
        bomItemDeliveryOverrides: input.bomItemDeliveryOverrides,
      } : {}),
    })
    editingDraft.value = false
    return
  }
  emit('create', input)
}

function toggleLongLeadSelection(key: string, checked: boolean, maximum: number) {
  if (props.pending || checked && !eligibleLongLeadRows.value.some(row => row.key === key)) return
  if (checked) {
    if (!selectedLongLeadKeys.value.includes(key)) selectedLongLeadKeys.value = [...selectedLongLeadKeys.value, key]
    if (!(Number(longLeadRequestedQuantities.value[key]) > 0)) longLeadRequestedQuantities.value[key] = maximum
    return
  }
  selectedLongLeadKeys.value = selectedLongLeadKeys.value.filter(item => item !== key)
  delete longLeadRequestedQuantities.value[key]
}

function toggleFormalSelection(key: string, checked: boolean) {
  const row = eligibleFormalRows.value.find(candidate => candidate.key === key)
  if (!row || props.pending || isFormalRowFullyPublished(row)) return
  formalSelectionOverrides.value[key] = checked
}

function toggleUnavailableRows() {
  showUnavailableRows.value = !showUnavailableRows.value
  longLeadPage.value = 1
  formalPage.value = 1
}

// 以整组料号和共用图纸的交集扩展选中范围，不依赖当前页，也不默认确认删除项。
function supplementMaterialGroups(items: BomItem[]) {
  const keys = new Set(items.map(frozenMaterialKey))
  for (const key of keys) for (const related of linkedMaterials.value.get(key) ?? []) keys.add(related)
  return keys
}
function toggleSupplementSelection(row: { change: string; item: BomItem }, checked: boolean) {
  if (!supplementRowReady(row)) return
  if (row.change === '删除') {
    const key = supplementRowKey(row)
    selectedSupplementKeys.value = checked ? [...new Set([...selectedSupplementKeys.value, key])] : selectedSupplementKeys.value.filter(value => value !== key)
    return
  }
  // 服务端要求同一料号+单位整组选择，这里同步切换同组的新增项。
  const groups = checked ? supplementMaterialGroups([row.item]) : new Set([frozenMaterialKey(row.item)])
  const keys = supplementRows.value
    .filter(candidate => candidate.change !== '删除' && supplementRowReady(candidate) && groups.has(frozenMaterialKey(candidate.item)))
    .map(candidate => supplementRowKey(candidate))
  selectedSupplementKeys.value = checked
    ? [...new Set([...selectedSupplementKeys.value, ...keys])]
    : selectedSupplementKeys.value.filter(item => !keys.includes(item))
}

function startDraftEdit() {
  const releasePackage = props.releasePackage
  if (!canManageReleaseAction('edit') || !releasePackage || releasePackage.state !== '草稿' || releasePackage.scope === 'LegacyCombined') return
  relatedOplIssueIds.value = [...(releasePackage.relatedOplIssueIds ?? [])]
  scope.value = releasePackage.scope
  drawingPriority.value = releasePackage.drawingPriority ?? 'Normal'
  drawingRequiredOn.value = releasePackage.drawingRequiredOn ?? defaultDrawingRequiredOn.value
  const savedDeliveryOverrides = { ...releasePackage.bomItemDeliveryOverrides }
  for (const candidate of props.drawingReviewCandidates) {
    if (candidate.bomItemId && candidate.drawingDocumentId && !savedDeliveryOverrides[candidate.bomItemId]) {
      const legacy = releasePackage.drawingDeliveryOverrides?.[candidate.drawingDocumentId]
      if (legacy) savedDeliveryOverrides[candidate.bomItemId] = legacy
    }
  }
  bomItemDeliveryOverrides.value = savedDeliveryOverrides
  releaseNote.value = isSupplementScope(releasePackage.scope) ? '' : releasePackage.changeReason || ''
  selectedChangeReasons.value = []
  otherChangeReason.value = ''
  if (isSupplementScope(releasePackage.scope)) {
    if (releasePackage.changeReasonSelections?.length) {
      selectedChangeReasons.value = releasePackage.changeReasonSelections.map(item => {
        if (item.categoryCode === 'FormalSupplement') return '正式补充'
        if (item.categoryCode === 'Other' && item.reasonCode === 'Other') {
          otherChangeReason.value = item.detail || ''
          return '其他'
        }
        return `${item.category} / ${item.reasonCode.startsWith('custom-') ? item.reasonCode : item.reason}`
      })
    } else {
      selectedChangeReasons.value = (releasePackage.changeReason || '').split('；').filter(Boolean).map(reason => {
        if (otherReleaseReasonOptions.some(option => option.value === reason)) return reason
        if (reason.startsWith('其他 / ')) {
          otherChangeReason.value = reason.slice(5).trim()
          return '其他'
        }
        return reason
      })
    }
  }
  selectedLongLeadKeys.value = []
  longLeadRequestedQuantities.value = {}
  if (isLongLeadScope(releasePackage.scope)) {
    const selectedByKey = new Map<string, number>()
    const snapshot = releasePackage.scope === 'NonStandardLongLead' ? releasePackage.nonStandardBomSnapshot
      : releasePackage.scope === 'ElectricalLongLead' ? releasePackage.electricalBomSnapshot : releasePackage.standardBomSnapshot
    snapshot.forEach((item, index) => {
      const key = releaseItemGroupKey(item, index)
      selectedByKey.set(key, (selectedByKey.get(key) ?? 0) + Number(item.quantity))
    })
    longLeadReleaseRows.value.forEach(row => {
      const quantity = selectedByKey.get(row.key)
      if (!(quantity && quantity > 0)) return
      selectedLongLeadKeys.value.push(row.key)
      longLeadRequestedQuantities.value[row.key] = quantity
    })
  }
  if (!isLongLeadScope(releasePackage.scope) && (releasePackage.selectedBomItemIds.length > 0 || releasePackage.confirmedRemovedBomItemIds?.length)) {
    const selectedIds = new Set(releasePackage.selectedBomItemIds)
    if (isSupplementScope(releasePackage.scope)) {
      // 回填本次选中的新增和修改项。
      const linked = supplementMaterialGroups(supplementRows.value.filter(row => row.change !== '删除'
        && upgradeFor(row.item) && releaseInstanceIds(row.item).some(id => selectedIds.has(id))).map(row => row.item))
      selectedSupplementKeys.value = supplementRows.value
        .filter(row => row.change !== '删除' && supplementRowReady(row) && linked.has(frozenMaterialKey(row.item))
          || releaseInstanceIds(row.item).length > 0 && releaseInstanceIds(row.item)
            .every(id => row.change === '删除' ? releasePackage.confirmedRemovedBomItemIds?.includes(id) : selectedIds.has(id)))
        .map(row => supplementRowKey(row))
    }
  }
  editingDraft.value = true
}

function deleteDraft() {
  const releasePackage = props.releasePackage
  if (!canManageReleaseAction('delete') || !releasePackage || releasePackage.state !== '草稿') return
  if (!window.confirm(`确定删除草稿发布包 ${releasePackage.number}？该操作会清理草稿审批任务和暂存文件，并保留审计记录。`)) return
  emit('deleteDraft', releasePackage.id)
}

function moveReleaseDetailPage(offset: number) {
  const nextPage = Math.min(releaseDetailPageCount.value, Math.max(1, releaseDetailPage.value + offset))
  if (isLongLeadRelease.value) longLeadPage.value = nextPage
  else if (isFormalRelease.value) formalPage.value = nextPage
  else supplementPage.value = nextPage
}

function submitDecision(decision: 'Approved' | 'Rejected') {
  if (!currentTask.value || (decision === 'Approved' && !reviewProgress.value?.complete)) return
  const value = comment.value.trim()
  if (decision === 'Rejected' && !value) {
    approvalCommentError.value = '请填写退回原因。'
    return
  }
  approvalCommentError.value = ''
  if (!value && currentTask.value.participants?.policy?.requireOpinion) { approvalCommentError.value = '请填写审批意见。'; return }
  if (businessNote.value !== undefined && currentTask.value.participants?.policy?.editBusinessNote)
    emit('decide', currentTask.value.id, decision, value, businessNote.value)
  else emit('decide', currentTask.value.id, decision, value || '同意')
}

async function openTransfer() {
  if (!currentTask.value || transferCandidatesLoading.value) return
  transferOpen.value = true
  transferQuery.value = ''
  transferTarget.value = ''
  transferComment.value = ''
  transferError.value = ''
  transferCandidatesLoading.value = true
  try {
    transferCandidates.value = await listApprovalTransferCandidates(currentTask.value.id, props.token || '')
  } catch (error) {
    transferCandidates.value = []
    transferError.value = error instanceof Error ? error.message : '加载可转交人员失败。'
  } finally {
    transferCandidatesLoading.value = false
  }
}

function confirmTransfer() {
  if (!currentTask.value || !transferTarget.value) return
  emit('transfer', currentTask.value.id, transferTarget.value, transferComment.value.trim())
  transferOpen.value = false
}

function commentsForRow(row: FrozenDisplayRow) {
  return releaseItemComments.value.filter(item => normalizeCommentMaterialKey(item.materialKey) === row.materialKey)
}

function formatCommentTime(value: string) {
  const time = new Date(value)
  return Number.isNaN(time.getTime()) ? value : time.toLocaleString('zh-CN', { hour12: false })
}

async function loadReleaseItemComments() {
  const packageId = props.releasePackage?.id
  if (!generalReleases.value || !packageId || !props.token) {
    itemCommentOpen.value = false
    releaseItemComments.value = []
    itemCommentsError.value = ''
    itemCommentsLoading.value = false
    return
  }
  itemCommentsLoading.value = true
  itemCommentsError.value = ''
  try {
    const comments = await listReleaseItemComments(packageId, props.token)
    if (props.releasePackage?.id === packageId) releaseItemComments.value = comments
  } catch (error) {
    if (props.releasePackage?.id === packageId) {
      releaseItemComments.value = []
      console.error('加载物料批注失败', error)
      itemCommentsError.value = '暂时无法读取物料批注，请刷新发布记录后重试。'
    }
  } finally {
    if (props.releasePackage?.id === packageId) itemCommentsLoading.value = false
  }
}

function openItemComment(row: FrozenDisplayRow) {
  itemCommentTarget.value = row
  itemCommentText.value = ''
  itemCommentsError.value = ''
  itemCommentOpen.value = true
}

async function saveItemComment() {
  const packageId = props.releasePackage?.id
  const bomItemId = itemCommentTarget.value?.item.id
  const text = itemCommentText.value.trim()
  if (!packageId || !bomItemId || !props.token || !text || itemCommentSaving.value) return
  itemCommentSaving.value = true
  itemCommentsError.value = ''
  try {
    const saved = await addReleaseItemComment(packageId, bomItemId, text, props.token)
    releaseItemComments.value = [...releaseItemComments.value, saved]
    itemCommentText.value = ''
  } catch (error) {
    console.error('保存物料批注失败', error)
    itemCommentsError.value = '物料批注保存未完成，请检查网络后重试。'
  } finally {
    itemCommentSaving.value = false
  }
}
</script>

<template>
  <section class="release-center" data-pdm-native-scroll data-review-scope :class="{ 'pdm-panel pdm-manager-panel': !canShowReleaseForm }" aria-label="审批与生产发包">
    <div v-if="releasePackage" class="pdm-release-overview-strip">
      <p v-if="releasePackage && requiresReleasePreview(releasePackage) && (releasePackage.state === '发布失败' || releasePackage.previewState && releasePackage.previewState !== 'None')" class="pdm-release-preview-state" :class="{ 'is-attention': releasePreviewNeedsAttention(releasePackage) }" :role="releasePreviewNeedsAttention(releasePackage) ? 'alert' : 'status'">
        <strong v-if="releasePackage.state === '发布失败'">{{ releaseFailureMessage(releasePackage.publishError) }}</strong>
        <strong v-else-if="releasePackage.state === '发布中' && releasePackage.executionPhase">{{ releasePublishingMessage(releasePackage) }}</strong>
        <strong v-else>图纸转换（STEP/PDF）：{{ releasePreviewStateLabel(releasePackage) }}</strong>
        <ConversionDetails v-if="generalReleases && projectId && token && (releasePackage.state !== '发布失败' || releasePackage.previewAttempts || releasePackage.previewState === 'Succeeded')" :project-id="projectId" :package-id="releasePackage.id" :token="token" :can-manage="canManage && projectWritable" />
        <span v-if="releasePackage.previewError && releasePackage.previewState !== 'Running' && !releasePackage.executionPhase">{{ releaseFailureMessage(releasePackage.previewError) }}</span>
        <button v-if="canManage && canRetryReleasePreview(releasePackage)" type="button" class="pdm-secondary-action" :disabled="pending" @click="emit('retryPreview', releasePackage.id)">{{ releasePackage.state === '发布失败' ? '续跑发布' : '重试转图' }}</button>
        <small v-if="releasePreviewNeedsAttention(releasePackage) && !canManage">请联系项目经理处理。</small>
      </p>
      <ReleaseExecutionPanel v-if="generalReleases && releasePackage && token" :package-id="releasePackage.id" :token="token" :can-manage="canManage" :preview-applicable="requiresReleasePreview(releasePackage)" />
      <template v-if="!canShowReleaseForm">
        <section class="pdm-release-top-workflow" aria-label="发布审批流程与操作">
          <ReleaseApprovalProgress :steps="releasePackage.steps" :state="releasePackage.state" :username="username" />
          <details :key="releasePackage.id" class="pdm-release-details" aria-label="审批流程" @toggle="readReviewHistory">
            <summary>审批流程与记录</summary>
            <small v-if="reviewHistoryError" role="status">{{ reviewHistoryError }}</small>
          <div class="pdm-approval-chain">
            <article v-for="step in releasePackage.steps" :key="step.id" :class="`is-${step.status}`">
              <span>{{ step.status === 'approved' || step.status === 'done' ? '✓' : step.status === 'rejected' ? '×' : step.status === 'current' ? '●' : step.status === 'skipped' ? '—' : '○' }}</span>
              <div>
                <strong>{{ step.stage }}</strong>
                <small><PersonName :name="step.decisionBy ? displayUserName(step.decisionBy) : step.participants?.members.map(name => displayUserName(name)).join('、') || displayUserName(step.assignee)" /> · {{ step.detail }}</small>
                <em v-if="step.emergencySubstitute">紧急代批{{ step.emergencyReason ? `：${step.emergencyReason}` : '' }}</em>
                <em v-else-if="step.comment">{{ step.comment }}</em>
                <small v-for="log in reviewHistory.filter(entry => entry.taskId === step.id)" :key="log.taskId + log.signedAt">
                  {{ log.reviewer }} · {{ new Date(log.startedAt).toLocaleString('zh-CN') }} 至 {{ new Date(log.signedAt).toLocaleString('zh-CN') }}
                  · 有效审核 {{ Math.floor(log.elapsedMs / 1000) }} 秒 · 已核对 {{ log.seen }}/{{ log.total }} 项
                </small>
              </div>
            </article>
          </div>
          </details>

          <PanelActions><div v-if="releasePackage.state === '草稿' && (canManageReleaseAction('edit') || canManageReleaseAction('delete'))" class="pdm-manager-actions pdm-release-draft-management">
            <button v-if="canManageReleaseAction('edit')" type="button" class="pdm-secondary-action" :disabled="pending" @click="outside ? emit('editOutside') : startDraftEdit()">编辑草稿</button>
            <button v-if="canManageReleaseAction('delete')" type="button" class="pdm-secondary-action is-danger" :disabled="pending" @click="deleteDraft">删除草稿</button>
          </div></PanelActions>

          <div v-if="!missingPurchase && canManageReleaseAction('submit') && canPrepare" class="pdm-release-preparation">
            <h3>{{ outside ? '计划外购买' : '发布资料' }}</h3>
            <ReleaseSharedDrawingNotice v-if="!outside" :selection="draftUpgrade" draft />
            <p v-if="outside">提交后按计划外购买流程统一审批。</p>
            <p v-else-if="requiresDrawingFiles">非标件BOM已固化为XLSX；图纸发布预览由系统生成，审批通过后与BOM原子发布。</p>
            <p v-else>系统已按本次发布范围生成受控BOM XLSX，无需上传机械图纸。</p>
            <PanelActions><div class="pdm-manager-actions">
              <p v-if="draftHasMixedPlannedOutsideReasons" class="pdm-inline-warning" role="status">{{ plannedOutsideBatchMessage }}请先编辑草稿。</p>
              <button type="button" class="pdm-primary-action" :disabled="pending || draftHasMixedPlannedOutsideReasons || draftUpgrade.incomplete" @click="emit('submit', releasePackage.id)">{{ releasePackage.state === '已退回' ? '重新提交审批' : '提交审批' }}</button>
            </div></PanelActions>
            <progress v-if="pending && progress > 0" :value="progress" max="100">{{ progress }}%</progress>
          </div>

          <p v-if="electricalInboxApproval && !assignedApprovalTaskId && currentTask && isCurrentTaskAssignee" class="pdm-inline-info">请从“我的待办”打开本单审批。</p>
          <ApprovalNoteEditor v-if="releasePackage" v-model="businessNote" label="发布备注" :identity="releasePackage.id + (currentTask?.id ?? '')" :nodes="releasePackage.steps.map(step => step.participants)" :editable="!!(!assignedApprovalTaskId && !releasePackage.drawingReview && canHandleCurrentTask && currentTask?.participants?.policy?.editBusinessNote)" />
          <ReleaseReviewProgress v-if="!missingPurchase && currentTask && !releasePackage.drawingReview && (canHandleCurrentTask || canEmergencyCurrent)"
            ref="reviewProgress" :task-id="currentTask.id" :token="token" :assigned="!!assignedApprovalTaskId" :emergency="!canHandleCurrentTask" />
          <div v-if="!missingPurchase && canHandleCurrentTask && currentTask && !releasePackage.drawingReview" class="pdm-decision-box">
            <label>审批意见<textarea v-model="comment" rows="3" maxlength="1000" placeholder="通过可不填；退回必须填写原因" @input="approvalCommentError = ''" /><small v-if="approvalCommentError" class="pdm-inline-error">{{ approvalCommentError }}</small></label>
            <PanelActions><div class="pdm-manager-actions">
              <button type="button" class="pdm-secondary-action is-danger" :disabled="pending" @click="submitDecision('Rejected')">退回</button>
              <button v-if="!assignedApprovalTaskId && !currentTask.participants?.policy?.disableTransfer && (currentTask.participants?.members.length ?? 1) === 1" type="button" class="pdm-secondary-action" :disabled="pending" @click="openTransfer">转交</button>
              <button type="button" class="pdm-primary-action" :disabled="pending || !reviewProgress?.complete" @click="submitDecision('Approved')">通过</button>
            </div></PanelActions>
          </div>
          <div v-if="(outside || !canHandleCurrentTask || !!releasePackage.drawingReview) && canManageReleaseAction('withdraw') && ['审批中', '工艺审核', '待批准', '已退回', '发布失败'].includes(releasePackage.state)" class="pdm-decision-box pdm-withdraw-decision">
            <small v-if="outside">撤回后计划外购买恢复为草稿，可修改或删除。</small>
            <small v-else>{{ releasePackage.state === '发布失败' ? '退回草稿后可修改发布范围并重新审批，原失败原因和审批记录保留在操作记录中。' : releasePackage.state === '已退回' ? '退回后撤回：发布包恢复为草稿，可编辑草稿重新绑定当前BOM，或删除后重新创建。' : releasePackage.locksDocuments ? '撤回后图档与非标件BOM恢复为工作中。' : '撤回后当前BOM版本恢复为草稿。' }}</small>
            <PanelActions><div class="pdm-manager-actions">
              <button type="button" class="pdm-danger-action" :disabled="pending" @click="emit('withdraw', releasePackage.id)">{{ releasePackage.state === '发布失败' ? '退回草稿' : releasePackage.state === '已退回' ? '撤回为草稿' : '撤回审批' }}</button>
            </div></PanelActions>
          </div>
          <div v-if="!missingPurchase && canEmergencyCurrent && currentTask && !canHandleCurrentTask && !releasePackage.drawingReview" class="pdm-decision-box emergency-decision">
            <label>紧急代批原因<textarea v-model.trim="emergencyReason" rows="3" maxlength="1000" required placeholder="说明必须立即处理的业务原因；该内容会进入审计记录" /></label>
            <PanelActions><div class="pdm-manager-actions">
              <button type="button" class="pdm-secondary-action is-danger" :disabled="pending || !emergencyReason" @click="emit('emergencyDecide', currentTask.id, 'Rejected', emergencyReason)">紧急代退回</button>
              <button type="button" class="pdm-primary-action" :disabled="pending || !emergencyReason || !reviewProgress?.complete" @click="emit('emergencyDecide', currentTask.id, 'Approved', emergencyReason)">紧急代批当前节点</button>
            </div></PanelActions>
          </div>
          <div v-if="generalReleases && canManage && isLongLeadScope(releasePackage.scope) && releasePackage.state === '已发布'" class="pdm-decision-box pdm-long-lead-u9-retry">
            <small>自动补建当前及上级BOM料号申请；正式料号齐全后按BOM层级续传U9C。</small>
            <PanelActions><div class="pdm-manager-actions">
              <button type="button" class="pdm-secondary-action" :disabled="pending" @click="emit('retryU9', releasePackage.id)">{{ pending ? '处理中…' : '重试U9C' }}</button>
            </div></PanelActions>
          </div>
        </section>

        <details v-if="releasePackage.scope !== 'Nameplate'" :key="releasePackage.id" class="pdm-release-details" aria-label="发布包信息">
          <summary>发布包信息</summary>
          <div class="pdm-release-summary">
          <div><small>发布包</small><strong>{{ releasePackage.number }}</strong></div>
          <div><small>发布范围</small><strong>{{ scopeLabels[releasePackage.scope] || '旧版组合发布' }}</strong></div>
          <div><small>当前状态</small><strong>{{ releaseStateLabel }}</strong></div>
          <div><small>审批模板</small><strong>{{ releaseWorkflowLabel }}</strong></div>
          <div v-if="outside"><small>数量口径</small><strong>仅计额外购买数量</strong></div>
          <div v-else><small>{{ isLongLeadScope(releasePackage.scope) ? '数量口径' : '冻结整套倍率' }}</small><strong>{{ isLongLeadScope(releasePackage.scope) ? '按确认总量冻结，不再乘倍率' : '× ' + (releasePackage.wholeSetMultiplier ?? 1) }}</strong></div>
          <div><small>整包需求日期</small><strong>{{ releasePackage.drawingRequiredOn || '未设置' }}</strong></div>
          <div v-if="releasePackage.changeNumber && releasePackage.changeNumber !== releasePackage.number"><small>变更单号</small><strong>{{ releasePackage.changeNumber }}</strong></div>
          <div><small>BOM 发布版本</small><strong>{{ releaseBomRevisionLabel }}</strong></div>
          <div><small>制造基线</small><strong>{{ outside ? '不更新' : releasePackage.createsManufacturingBaseline ? '发布后生成新基线' : isLongLeadScope(releasePackage.scope) ? '不更新（长交期BOM输出）' : '三条正式流齐备后生成' }}</strong></div>
          <div><small>发布目录</small><strong>{{ releasePackage.publishedPath || '审批通过后自动投放' }}</strong></div>
          </div>
        </details>
      </template>
    </div>
    <p v-if="error" class="pdm-inline-error" role="alert">{{ error }}</p>
    <form v-if="canShowReleaseForm" :id="createFormId" class="pdm-form-grid pdm-release-create-form" @submit.prevent="create">
      <div class="pdm-release-create-header pdm-bom-release-pane" role="region" aria-label="发布参数">
        <div class="pdm-release-type-row">
          <label>发布类型
            <select v-model="scope" :disabled="editingDraft" aria-label="发布类型">
              <option v-for="item in visibleReleaseTypes" :key="item.value" :value="item.value">{{ item.label }}</option>
            </select>
          </label>
          <label v-if="!isLongLeadRelease" title="在BOM页面维护；发布包冻结创建时的BOM倍率。">整套倍率
            <output aria-label="发布采用的BOM整套倍率">×{{ wholeSetMultiplier }}</output>
          </label>
          <label v-if="deliveryScope">整包紧急程度
            <select v-model="drawingPriority" aria-label="整包紧急程度"><option value="Normal">普通</option><option value="Priority">优先</option><option value="Urgent">紧急</option></select>
          </label>
          <label v-if="deliveryScope"><span>整包需求日期 <small v-if="usesAssemblyStartRequirementDate" class="pdm-release-assembly-note">计划装配节点</small></span>
            <input v-model="drawingRequiredOn" type="date" required aria-label="整包需求日期">
          </label>
          <PanelActions><div class="pdm-release-draft-actions">
            <button v-if="editingDraft" type="button" class="pdm-secondary-action" :disabled="pending" @click="editingDraft = false">取消编辑</button>
            <button type="submit" :form="createFormId" class="pdm-primary-action" :disabled="createDisabled">{{ editingDraft ? '保存草稿' : '创建草稿' }}</button>
          </div></PanelActions>
          <label v-if="isSupplement">变更单号<input value="创建草稿后自动生成" readonly aria-label="变更单号由系统自动生成"></label>
        </div>
        <div class="pdm-release-parameter-slot">
          <p v-if="releaseInstancesLoading" class="pdm-inline-info" role="status">正在核对BOM结构实例及可发布数量…</p>
          <p v-if="releaseInstancesError" class="pdm-inline-warning" role="status">{{ releaseInstancesError }}</p>
          <p v-if="supplementMultiplierChanged" class="pdm-inline-warning" role="status">BOM整套倍率由 ×{{ previousVersionMultiplier ?? 1 }} 调整为 ×{{ wholeSetMultiplier }}，必须确认全部受影响的变更和删除项，不能将部分变更顺延。</p>
          <p v-if="blockedMultiplierRows.length" class="pdm-inline-warning" role="alert">{{ blockedMultiplierRows.length }} 项已发布物料当前设为不发布或本次无需发布。请先在BOM中恢复发布或撤销确认，再确认倍率变化涉及的全部物料。</p>
          <p v-if="drawingReviewBlockMessage" class="pdm-inline-warning" role="status">{{ drawingReviewBlockMessage }}</p>
          <label v-if="!isSupplement" class="pdm-release-reason">备注<textarea v-model.trim="releaseNote" rows="3" maxlength="500" placeholder="可填写本次发布备注（选填）"></textarea></label>
          <fieldset v-else class="release-change-reason-picker">
            <legend>变更原因（已选 {{ selectedChangeReasons.length }} 项）</legend>
            <p v-if="legacyOutsideDraft" class="pdm-inline-info" :class="{ 'pdm-inline-warning': hasMixedPlannedOutsideReasons }">{{ plannedOutsideBatchMessage }}</p>
            <div v-else class="pdm-inline-info">
              <span>维修、补订或客户备件等额外需求，请在「发布」页选择「计划外购买」。</span>
              <button v-if="canCreateOutside && !editingDraft" type="button" class="pdm-primary-action" :disabled="pending"
                @click="emit('createOutside')">计划外购买</button>
            </div>
            <div class="release-change-reason-groups">
              <section v-for="group in changeReasonGroups" :key="group.category" class="release-change-reason-group">
                <strong>{{ releaseReasonCategoryLabel(group.category) }}</strong>
                <div>
                  <label v-for="reason in group.reasons" :key="reason.value" :class="{ 'is-disabled': changeReasonDisabled(reason.value) }">
                    <input v-model="selectedChangeReasons" type="checkbox" :value="reason.value" :disabled="changeReasonDisabled(reason.value)" :aria-label="`变更原因 ${reason.value}`">
                    <span>{{ changeReasonLabels?.[reason.value] || reason.label }}</span>
                  </label>
                  <input v-if="group.category === '其他' && selectedChangeReasons.includes('其他')" v-model.trim="otherChangeReason" class="release-other-reason-input" maxlength="200" placeholder="请填写具体原因（必填）" aria-label="其他具体原因">
                </div>
                <small v-if="group.category === '正式补充'" :class="{ 'is-unavailable': !formalSupplementAvailability.allowed }">{{ formalSupplementAvailability.status }}</small>
              </section>
            </div>
            <p v-if="selectedChangeReasons.length" class="release-change-reason-summary"><strong>已选：</strong>{{ changeReasonSummary }}</p>
          </fieldset>
        </div>
        <ReleaseOplPicker v-if="isSupplement" v-model="relatedOplIssueIds" :project-id="projectId" :token="token" :disabled="pending" />
      </div>
      <div class="release-detail-picker pdm-bom-release-pane" role="region" :aria-labelledby="createFormId + '-details'">
        <div class="pdm-release-detail-heading">
          <h3 :id="createFormId + '-details'" class="pdm-release-detail-title">{{ releaseDetailLegend }}</h3>
          <button v-if="checkReleaseItems && unavailableReleaseCount" type="button" class="pdm-secondary-action pdm-formal-unavailable-toggle"
            :aria-pressed="showUnavailableRows" @click="toggleUnavailableRows">{{ showUnavailableRows ? '隐藏不可发布' : '显示不可发布' }}（{{ unavailableReleaseCount }}）</button>
          <button v-else-if="checkReleaseItems && releaseIssuesError" type="button" class="pdm-secondary-action"
            @click="releaseIssuesRetry++">重试校验</button>
        </div>
        <div v-if="isSupplement" class="pdm-inline-info">
          <nav class="pdm-tabs" aria-label="按本次变更筛选">
            <button v-for="label in changeFilters" :key="label" type="button" :aria-pressed="selectedChangeFilter===label" :class="{'is-active':selectedChangeFilter===label}" @click="selectedChangeFilter=label">{{ label }} {{ changeSets.get(label)?.length }}</button>
          </nav>
          <small>按行统计，增减量含整套倍率。删除须逐项确认，全选只影响新增和修改。未勾选的变更将顺延到下次发布。{{ impactState }}</small>
        </div>
        <ReleaseSharedDrawingNotice v-if="scope === 'NonStandardSupplement'" :selection="selectedUpgrade" />
        <p v-if="copyProcessProblem" role="alert" class="pdm-inline-error">{{ copyProcessProblem }}</p>
        <div class="pdm-table-scroll">
          <table class="pdm-edit-table" :data-pdm-min-width="releaseTableMinWidth" :data-pdm-column-minimums="isSupplement ? supplementMinimums.join(',') : undefined" :style="{ minWidth: releaseTableMinWidth + 'px' }" :class="{ 'is-supplement': isSupplement, 'has-delivery': deliveryScope }">
            <colgroup><col v-for="(width, index) in releaseColumnWidths" :key="index" :style="width"></colgroup>
            <thead><tr><th><input v-if="isSupplement" type="checkbox" aria-label="全选可发布变更" :checked="allSupplementSelected" :indeterminate="!allSupplementSelected && readySupplementKeys.some(key => selectedSupplementKeys.includes(key))" :disabled="pending || !readySupplementKeys.length" @change="toggleAllSupplement(($event.target as HTMLInputElement).checked)">标记</th><th>序号</th><th>物料编码</th><th>名称</th><th>型号</th><th>品牌</th><th :title="isFormalRelease ? 'BOM单套数量乘以整套倍率' : isSupplement ? 'BOM单套数量' : '剩余可发布数量'">{{ isFormalRelease ? 'BOM总量' : isSupplement ? '单套数量' : '可发布' }}</th><th :title="isSupplement ? '本行变更后的目标总量；创建草稿后核对完整基线与需求净变更' : '本次新增下发数量'">{{ isSupplement ? '变更行总量' : '本次下发' }}</th><th>备注</th><th>状态</th><th v-if="isSupplement" title="原值 → 新值">变更明细</th><th v-if="deliveryScope">紧急</th><th v-if="deliveryScope">需求时间</th></tr></thead>
            <tbody>
              <template v-if="isLongLeadRelease">
                <tr v-for="(row, index) in pagedLongLeadItems" :key="row.key">
                  <td class="is-release-centered"><input :checked="!releaseRowIssues.has(row.key) && selectedLongLeadKeys.includes(row.key)" type="checkbox" :aria-label="`选择长交期物料 ${row.item.drawingNumber || row.item.name}`" :disabled="pending || releaseRowIssues.has(row.key)" :title="releaseRowIssues.get(row.key)?.join('；')" @change="toggleLongLeadSelection(row.key, ($event.target as HTMLInputElement).checked, Number(row.item.quantity))"></td>
                  <td class="is-release-centered">{{ (longLeadPage - 1) * releasePageSize + index + 1 }}</td><td v-stocked-material.highlight="row.item.drawingNumber">{{ row.item.drawingNumber || '—' }}</td><td v-stocked-material="row.item.drawingNumber">{{ row.item.name || '—' }}<small class="pdm-release-unit">{{ releaseUnitLabel(row.item) }}</small></td><td>{{ row.item.specification || '—' }}</td><td class="is-release-centered">{{ row.item.brand || '—' }}</td><td class="is-release-centered">{{ releaseRowIssues.has(row.key) ? '—' : row.item.quantity }}</td><td class="is-release-centered"><input v-quantity v-if="!releaseRowIssues.has(row.key) && selectedLongLeadKeys.includes(row.key)" v-model.number="longLeadRequestedQuantities[row.key]" class="long-lead-quantity-input" type="number" min="0.000001" :max="row.item.quantity" step="any" :aria-label="`本次发布数量 ${row.item.drawingNumber}`"><span v-else>—</span></td><td :title="row.item.remark || undefined">{{ row.item.remark || '—' }}</td><td class="is-release-centered" :class="{ 'is-formal-unavailable': releaseRowIssues.has(row.key) }"><span v-if="releaseRowIssues.has(row.key)" class="release-status-tag is-blocked" :title="releaseRowIssues.get(row.key)?.join('；')">{{ releaseRowIssues.get(row.key)?.join('；') }}</span><span v-else class="release-status-tag">{{ scope === 'NonStandardLongLead' ? releaseRowDrawingReviewStatus(row) : '剩余可发布' }}</span></td>
                  <td><select :disabled="pending || releaseRowIssues.has(row.key)" :value="itemDeliveryOverride(row.item.id!).priority" :aria-label="`${deliveryItemLabel(row.item)}紧急程度`" @change="setBomItemDeliveryOverride(row.item.id!, ($event.target as HTMLSelectElement).value as DrawingPriority, itemDeliveryOverride(row.item.id!).requiredOn)"><option value="Normal">普通</option><option value="Priority">优先</option><option value="Urgent">紧急</option></select></td>
                  <td><input type="date" :disabled="pending || releaseRowIssues.has(row.key)" :value="itemDeliveryOverride(row.item.id!).requiredOn" :aria-label="`${deliveryItemLabel(row.item)}需求时间`" @change="setBomItemDeliveryOverride(row.item.id!, itemDeliveryOverride(row.item.id!).priority, ($event.target as HTMLInputElement).value)"></td>
                </tr>
              </template>
              <template v-else-if="isFormalRelease">
                <tr v-for="(row, index) in pagedFormalReleaseRows" :key="row.key" :class="{ 'is-release-unselected': !selectedFormalKeys.includes(row.key) }">
                  <td class="is-release-centered"><input :checked="selectedFormalKeys.includes(row.key)" type="checkbox" :disabled="pending || releaseRowIssues.has(row.key) || isFormalRowFullyPublished(row)" :title="releaseRowIssues.get(row.key)?.join('；') ?? (isFormalRowFullyPublished(row) ? formalRowPublishTitle(row) : undefined)" :aria-label="`本次发布物料 ${row.item.drawingNumber || row.item.name}`" @change="toggleFormalSelection(row.key, ($event.target as HTMLInputElement).checked)"></td><td class="is-release-centered">{{ (formalPage - 1) * releasePageSize + index + 1 }}</td><td v-stocked-material.highlight="row.item.drawingNumber">{{ row.item.drawingNumber || '—' }}</td><td v-stocked-material="row.item.drawingNumber">{{ row.item.name || '—' }}<small class="pdm-release-unit">{{ releaseUnitLabel(row.item) }}</small></td><td>{{ row.item.specification || '—' }}</td><td class="is-release-centered">{{ row.item.brand || '—' }}</td><td class="is-release-centered">{{ releaseQuantity(Number(row.item.quantity) * Number(wholeSetMultiplier)) }}</td><td class="is-release-centered" :class="{ 'is-release-multiplied': Number(wholeSetMultiplier) !== 1 && selectedFormalKeys.includes(row.key) }">{{ selectedFormalKeys.includes(row.key) ? formalRowPublishQuantity(row) : '—' }}</td><td :title="row.item.remark || undefined">{{ row.item.remark || '—' }}</td>
                  <td class="is-release-centered" :class="{ 'is-formal-unavailable': releaseRowIssues.has(row.key) }"><span v-if="releaseRowIssues.has(row.key)" class="release-status-tag is-blocked" :title="releaseRowIssues.get(row.key)?.join('；')">{{ releaseRowIssues.get(row.key)?.join('；') }}</span><span v-else-if="!selectedFormalKeys.includes(row.key)" class="release-status-tag">本次不发布</span><span v-else-if="scope === 'NonStandardWithDrawing'" class="release-status-tag">{{ releaseRowDrawingReviewStatus(row) }}</span><span v-else-if="row.longLeadPublishedQuantity > 0" class="long-lead-tag" :title="formalRowPublishTitle(row)">已发布 {{ row.longLeadPublishedQuantity }}/{{ releaseQuantity(Number(row.item.quantity) * Number(wholeSetMultiplier)) }}</span><span v-else class="release-status-tag">本次发布</span></td>
                  <td><select :disabled="pending || releaseRowIssues.has(row.key)" :value="itemDeliveryOverride(row.item.id!).priority" :aria-label="`${deliveryItemLabel(row.item)}紧急程度`" @change="setBomItemDeliveryOverride(row.item.id!, ($event.target as HTMLSelectElement).value as DrawingPriority, itemDeliveryOverride(row.item.id!).requiredOn)"><option value="Normal">普通</option><option value="Priority">优先</option><option value="Urgent">紧急</option></select></td>
                  <td><input type="date" :disabled="pending || releaseRowIssues.has(row.key)" :value="itemDeliveryOverride(row.item.id!).requiredOn" :aria-label="`${deliveryItemLabel(row.item)}需求时间`" @change="setBomItemDeliveryOverride(row.item.id!, itemDeliveryOverride(row.item.id!).priority, ($event.target as HTMLInputElement).value)"></td>
                </tr>
              </template>
              <template v-else>
                <tr v-for="(row, index) in pagedSupplementRows" :key="`${row.change}-${row.item.id}-${index}`" :class="{ 'is-release-unselected': supplementRowSelectable(row) && !selectedSupplementKeys.includes(supplementRowKey(row)) }">
                  <td class="is-release-centered"><input v-if="supplementRowSelectable(row)" :disabled="pending || !supplementRowReady(row)" :checked="selectedSupplementKeys.includes(supplementRowKey(row))" type="checkbox" :aria-label="`本次纳入 ${deliveryItemLabel(row.item)}`" :title="row.change === '删除' ? '明确确认本次删除；未勾选时保留上一正式值' : '取消勾选后顺延到下一次增补/变更'" @change="toggleSupplementSelection(row, ($event.target as HTMLInputElement).checked)"><input v-else type="checkbox" checked disabled :title="row.change === '修改' ? '已发布物料的修改随本次变更单一起发布，不能单独顺延' : '删除项必须明确确认后才生效'"><span :class="`release-change-tag is-${row.change}`">{{ row.change }}</span></td><td class="is-release-centered">{{ (supplementPage - 1) * releasePageSize + index + 1 }}</td><td v-stocked-material.highlight="row.item.drawingNumber">{{ row.item.drawingNumber || (isMaterialCopy(row.item) ? '待分配料号' : '—') }}</td><td v-stocked-material="row.item.drawingNumber">{{ row.item.name || '—' }}<small class="pdm-release-unit">{{ releaseUnitLabel(row.item) }}</small><small v-if="supplementProcess(row.item)" class="pdm-release-process" :title="supplementProcess(row.item)">{{ supplementProcess(row.item) }}</small></td><td>{{ row.item.specification || '—' }}</td><td class="is-release-centered">{{ row.item.brand || '—' }}</td><td class="is-release-centered">{{ row.item.quantity }}</td><td class="is-release-centered" :class="{ 'is-release-multiplied': row.change !== '删除' && Number(wholeSetMultiplier) !== 1 }">{{ row.change === '删除' || isDeferredSupplementRow(row) ? '—' : releaseQuantity(Number(row.item.quantity) * Number(wholeSetMultiplier)) }}</td><td :title="row.item.remark || undefined">{{ row.item.remark || '—' }}</td><td class="is-release-centered"><span v-if="supplementRowReady(row) && !selectedSupplementKeys.includes(supplementRowKey(row))" class="release-status-tag">本次不发布</span><span v-else class="release-status-tag" :class="{ 'is-blocked': scope === 'NonStandardSupplement' && row.change !== '删除' && !itemDrawingReviewReady(row.item) }">{{ scope === 'NonStandardSupplement' && row.change !== '删除' ? drawingReviewStatusForItem(row.item) : '待纳入变更' }}</span></td>
                  <td class="release-change-details" :title="row.details?.join('；')"><div>{{ supplementBefore(row) }} → {{ supplementAfter(row) }}（{{ supplementDelta(row)>0?'+':'' }}{{ supplementDelta(row) }}）</div><div v-if="productionImpactText(row)">{{ productionImpactText(row) }}</div><div v-for="detail in row.details" :key="detail">{{ detail }}</div></td>
                  <td><select :value="itemDeliveryOverride(row.item.id!).priority" :aria-label="`${deliveryItemLabel(row.item)}紧急程度`" @change="setBomItemDeliveryOverride(row.item.id!, ($event.target as HTMLSelectElement).value as DrawingPriority, itemDeliveryOverride(row.item.id!).requiredOn)"><option value="Normal">普通</option><option value="Priority">优先</option><option value="Urgent">紧急</option></select></td>
                  <td><input type="date" :value="itemDeliveryOverride(row.item.id!).requiredOn" :aria-label="`${deliveryItemLabel(row.item)}需求时间`" @change="setBomItemDeliveryOverride(row.item.id!, itemDeliveryOverride(row.item.id!).priority, ($event.target as HTMLInputElement).value)"></td>
                </tr>
              </template>
              <tr v-if="!releaseDetailRowCount"><td :colspan="(isSupplement ? 11 : 10) + (deliveryScope ? 2 : 0)" class="pdm-empty-info">{{ releaseDetailEmptyText }}</td></tr>
            </tbody>
          </table>
        </div>
        <nav class="release-detail-pagination" aria-label="发布明细分页">
          <span>共 {{ releaseDetailRowCount }} 条 · 50 条/页</span>
          <button type="button" :disabled="releaseDetailPage <= 1" aria-label="发布明细上一页" @click="moveReleaseDetailPage(-1)">‹</button>
          <strong>{{ releaseDetailPage }} / {{ releaseDetailPageCount }}</strong>
          <button type="button" :disabled="releaseDetailPage >= releaseDetailPageCount" aria-label="发布明细下一页" @click="moveReleaseDetailPage(1)">›</button>
        </nav>
      </div>
    </form>

    <template v-else-if="releasePackage">
      <section v-if="releasePackage.scope === 'Nameplate'" aria-label="发布的铭牌内容">
        <h3>铭牌机加件发布包 · {{ releasePackage.nonStandardBomSnapshot.length }} 块</h3>
        <details v-for="item in releasePackage.nonStandardBomSnapshot" :key="item.id" open><summary>序列号：{{ item.nameplateContent?.serialNumber }}</summary><NameplateContentPanel v-if="item.nameplateContent" :data-review-item="item.id" :content="item.nameplateContent" /></details>
      </section>
      <ReleaseOplPicker v-if="releasePackage.relatedOplIssueIds?.length" :model-value="releasePackage.relatedOplIssueIds" :project-id="projectId" :token="token" readonly />
      <p v-if="releasePackage.state === '发布中'" class="pdm-release-completion-status" role="status">
        审批已完成。{{ releasePublishingMessage(releasePackage) }}<template v-if="releasePackage.previewUpdatedAt"> 最近转图状态更新：{{ new Date(releasePackage.previewUpdatedAt).toLocaleString('zh-CN', { hour12: false }) }}</template>
      </p>
      <OutsidePurchaseDetails v-if="outside" :release="releasePackage" />
      <p v-else-if="releasePackage.changeReason" class="pdm-release-change-reason"><strong>{{ isSupplementScope(releasePackage.scope) ? '变更原因' : '备注' }}：</strong>{{ releasePackage.changeReason }}</p>

      <section v-if="releasePackage.drawingReview" class="pdm-decision-box">
        <template v-if="returnedDrawings.length">
          <p class="pdm-inline-warning" role="status">
            {{ returnedDrawings.length }} 张图纸待修改。请查看退回意见，修改后提交存档并生成新版本，系统会按本次发布的审批流程自动安排复审。
          </p>
          <ul aria-label="待修改图纸">
            <li v-for="drawing in returnedDrawings" :key="drawing.documentId">
              <button type="button" class="pdm-text-action" @click="emit('reviewDocuments', releasePackage.id, drawing.documentId)">{{ drawing.fileName }}</button>
            </li>
          </ul>
        </template>
        <p v-else>本次图纸与BOM在图档页审核。当前节点全部完成后自动流转，最后批准后系统继续发布。</p>
        <button type="button" class="pdm-primary-action" @click="emit('reviewDocuments', releasePackage.id)">图档审核</button>
        <button v-if="canHandleCurrentTask && currentTask && !currentTask.participants?.policy?.disableTransfer && (currentTask.participants?.members.length ?? 1) === 1" type="button" :disabled="pending" @click="openTransfer">转交</button>
      </section>
      <section v-if="!outside && releasePackage.scope !== 'Nameplate'" class="pdm-release-frozen-snapshot" aria-label="审批固化快照">
        <div class="pdm-release-frozen-summary">
          <BomApprovalImpact :release="releasePackage" :history="releasePackages" :items="frozenItems" :baseline="previousVersionItems" :previous-multiplier="previousVersionMultiplier" />
          <header>
            <div><strong>{{ showFrozenChanges ? '本次变更明细' : '审批固化快照' }}</strong><small>数量来自本发布包冻结BOM，已含倍率，不回读当前工作区；批注独立保存。</small><small v-if="showFrozenChanges">需求净变更＝变更后总量－变更前总量－首次提前抵扣；负数表示减少需求，不代表已退料。删除项目标为0。</small></div>
            <div class="pdm-frozen-view-actions">
              <span>{{ frozenDisplayRows.length }} 项<span v-if="!showFrozenChanges && frozenItems.length !== frozenDisplayRows.length"> · {{ frozenItems.length }} 个实例</span></span>
              <button v-if="canExportFrozen" type="button" class="pdm-secondary-action" :disabled="frozenExporting || !frozenExportRowCount || !projectId || !token" :title="isFrozenSupplement ? '导出全部变更；增加为正数，减少和删除为负数' : '导出本发布包的全部冻结BOM，不受分页和显示方式影响'" @click="exportFrozenBom">{{ frozenExporting ? '导出中…' : '导出BOM' }}</button>
              <button v-if="isFrozenSupplement && !assignedApprovalTaskId" type="button" class="pdm-secondary-action" @click="frozenShowFullBom = !frozenShowFullBom">{{ showFrozenChanges ? '查看完整BOM' : '仅看本次变更' }}</button>
            </div>
          </header>
          <div class="pdm-release-snapshot-stats">
            <p class="pdm-inline-info" aria-label="发布数量核对" :tabindex="frozenUnitTotals.length > 1 ? 0 : undefined"><span v-for="total in frozenUnitTotals" :key="total.code">单位 {{ total.name }}：完整目标 {{ total.target }}；新增需求 {{ total.added }}；减少需求 {{ total.reduced }}。 </span></p>
            <div class="pdm-release-diff-summary"><span class="is-added">新增 {{ frozenDiff.added }}</span><span class="is-modified">修改 {{ frozenDiff.modified }}</span><span class="is-removed">减少 {{ frozenDiff.removed }}</span><small>对比上一正式发布版</small></div>
          </div>
        </div>
        <p v-if="frozenExportError" class="pdm-inline-error" role="alert">{{ frozenExportError }}</p>
        <p v-if="itemCommentsError && !itemCommentOpen" class="pdm-inline-error pdm-item-comments-load-error">批注加载失败：{{ itemCommentsError }}</p>
        <div class="pdm-table-scroll">
          <table class="pdm-edit-table pdm-release-frozen-table" data-pdm-min-width="0">
            <colgroup><col v-for="column in 7" :key="column"><template v-if="showFrozenChanges"><col><col><col></template><col><template v-if="showFormalIssueQuantities"><col><col></template><col v-if="generalReleases"><template v-if="showFrozenChanges"><col><col></template><col></colgroup>
            <thead><tr><th>序号</th><th>物料编码</th><th>物料名称</th><th>型号</th><th>版本</th><th>品牌</th><th>备注</th><template v-if="showFrozenChanges"><th>变更前总量</th><th title="物料首次纳入正式基线时抵扣，后续不重复抵扣">首次提前抵扣</th><th title="变更后总量－变更前总量－首次提前抵扣；负数表示减少需求">需求净变更</th></template><th>{{ showFrozenChanges ? '变更后总量' : isLongLeadScope(releasePackage.scope) ? '本次下发' : 'BOM总量' }}</th><template v-if="showFormalIssueQuantities"><th>前期已发布</th><th>本次新增下发</th></template><th v-if="generalReleases">批注</th><template v-if="showFrozenChanges"><th>变更</th><th title="原值 → 新值">变更明细</th></template><th>紧急程度 / 需求日期</th></tr></thead>
            <tbody>
              <tr v-for="(row, index) in pagedFrozenRows" :key="row.key" :data-review-item="[row.item.id, ...row.sourceItems.flatMap(releaseInstanceIds)].join(' ')">
                <td class="is-release-centered">{{ (frozenPage - 1) * releasePageSize + index + 1 }}</td>
                <td class="is-release-centered" v-stocked-material.highlight="row.item.drawingNumber">{{ row.item.drawingNumber || (isMaterialCopy(row.item) ? '待分配料号' : '—') }}</td>
                <td class="pdm-frozen-item-name" v-stocked-material="row.item.drawingNumber">{{ row.item.name || '—' }}
                  <small v-if="frozenProcess(row.item)" class="pdm-release-process" :title="frozenProcess(row.item)">{{ frozenProcess(row.item) }}</small>
                </td>
                <td>{{ row.item.specification || '—' }}</td>
                <td class="is-release-centered" :title="packageRevisionHint(row.item, releasePackage)"><span class="pdm-frozen-cell-detail">{{ packageRevisionLabel(row.item, releasePackage) }}</span></td>
                <td class="is-release-centered" :title="row.item.brand || undefined"><span class="pdm-frozen-cell-detail">{{ row.item.brand || '—' }}</span></td>
                <td :title="row.item.remark || undefined"><span class="pdm-frozen-cell-detail">{{ row.item.remark || '—' }}</span></td>
                <template v-if="showFrozenChanges"><td class="is-release-centered">{{ row.previousQuantity }}</td><td class="is-release-centered">{{ row.earlyCredit }}</td><td class="is-release-centered">{{ (row.quantityDelta ?? 0) > 0 ? '+' : '' }}{{ row.quantityDelta }}</td></template>
                <td class="is-release-centered">{{ row.item.quantity }}</td>
                <template v-if="showFormalIssueQuantities"><td class="is-release-centered">{{ priorQuantityForRow(row) }}</td><td class="is-release-centered is-new-issue-quantity">{{ newIssueQuantityForRow(row) }}</td></template>
                <td v-if="generalReleases" class="is-release-centered"><span v-if="row.change === '删除'">—</span><button v-else type="button" class="pdm-item-comment-action" :class="{ 'has-comments': commentsForRow(row).length > 0 }" :aria-label="`查看或添加物料批注 ${row.item.drawingNumber || row.item.name}`" @click="openItemComment(row)">批注<span v-if="commentsForRow(row).length">（{{ commentsForRow(row).length }}）</span></button></td>
                <template v-if="showFrozenChanges"><td class="is-release-centered"><span class="release-change-tag" :class="`is-${row.change}`">{{ row.change }}</span></td><td class="pdm-frozen-change-details" :title="row.details?.join('；')"><span class="pdm-frozen-cell-detail">{{ row.details?.join('；') }}</span></td></template>
                <td class="is-release-centered pdm-release-delivery">{{ frozenDeliveryLabel(row) }}</td>
              </tr>
              <tr v-if="!frozenDisplayRows.length"><td :colspan="showFrozenChanges ? 15 : showFormalIssueQuantities ? 12 : 10" class="pdm-empty-info">{{ showFrozenChanges ? '与上一发布版相比，本次没有增补或变更内容。' : '该发布包没有BOM快照数据。' }}</td></tr>
            </tbody>
          </table>
        </div>
        <nav class="release-list-pagination" aria-label="审批固化快照分页">
          <span>共 {{ frozenDisplayRows.length }} 条 · 50 条/页</span>
          <button type="button" :disabled="frozenPage <= 1" aria-label="固化快照上一页" @click="frozenPage--">‹</button>
          <strong>{{ frozenPage }} / {{ frozenPageCount }}</strong>
          <button type="button" :disabled="frozenPage >= frozenPageCount" aria-label="固化快照下一页" @click="frozenPage++">›</button>
        </nav>
        <p v-if="isLongLeadScope(releasePackage.scope)" class="pdm-release-integration-note">发布后输出长交期BOM，并写入U9C待同步集成事件；不更新制造基线，也不发布图纸。</p>
        <p v-if="isFrozenFormal" class="pdm-release-integration-note">BOM按物料和单位汇总，保留总量、前期已发布量和本次新增下发量，仅下发剩余需求。</p>
      </section>

      <Transition name="pdm-drawer" appear><div v-if="itemCommentOpen && itemCommentTarget" class="pdm-dialog-backdrop pdm-item-comment-backdrop" role="presentation" @click.self="itemCommentOpen = false">
        <RawDrawerPanel class="pdm-item-comment-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-item-comment-title">
          <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><div><strong id="pdm-item-comment-title">物料审批批注</strong><small>{{ itemCommentTarget.item.drawingNumber || '无料号' }} · {{ itemCommentTarget.item.name }}</small></div></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭物料批注" @click="itemCommentOpen = false">×</button></header></template>
          <div class="pdm-item-comment-history" aria-label="物料批注历史">
            <article v-for="entry in selectedItemComments" :key="entry.id"><p>{{ entry.comment }}</p><small><PersonName :name="displayUserName(entry.createdBy)" /> · {{ formatCommentTime(entry.createdAt) }}</small></article>
            <p v-if="itemCommentsLoading">正在加载批注…</p>
            <p v-else-if="!selectedItemComments.length">暂无批注。</p>
          </div>
          <form :id="panelFormId + '-form-1'" v-if="canAddItemComment" @submit.prevent="saveItemComment">
            <label>新增批注<textarea v-model.trim="itemCommentText" rows="3" maxlength="1000" aria-label="物料审批批注" placeholder="批注只追加保存，不修改BOM内容" /></label>
            <p v-if="itemCommentsError" class="pdm-inline-error">{{ itemCommentsError }}</p>
            <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="itemCommentOpen = false">关闭</button><button type="submit" :form="panelFormId + '-form-1'" class="pdm-primary-action" :disabled="itemCommentSaving || !itemCommentText.trim()">{{ itemCommentSaving ? '保存中…' : '保存批注' }}</button></footer></PanelActions>
          </form>
          <PanelActions v-else><footer><small>审批已结束或当前账号不是本节点处理人，批注历史仅供查看。</small><button type="button" class="pdm-secondary-action" @click="itemCommentOpen = false">关闭</button></footer></PanelActions>
        </RawDrawerPanel>
      </div></Transition>

      <Transition name="pdm-drawer" appear><div v-if="transferOpen" class="pdm-dialog-backdrop pdm-approval-transfer-backdrop" role="presentation" @click.self="transferOpen = false">
        <RawDrawerPanel class="pdm-approval-transfer-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-approval-transfer-title">
          <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><strong id="pdm-approval-transfer-title">转交审批</strong></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭转交审批" @click="transferOpen = false">×</button></header></template>
          <label>选择人员<SearchField><input v-model.trim="transferQuery" type="search" placeholder="输入姓名或账号筛选" aria-label="筛选审批转交人员"></SearchField></label>
          <div class="pdm-approval-transfer-list" role="listbox" aria-label="审批转交人员">
            <button v-for="candidate in filteredTransferCandidates" :key="candidate.username" type="button" :class="{ 'is-selected': transferTarget === candidate.username }" role="option" :aria-selected="transferTarget === candidate.username" @click="transferTarget = candidate.username"><strong><PersonName :name="candidate.displayName" /></strong></button>
            <p v-if="transferCandidatesLoading">正在加载可转交人员…</p>
            <p v-else-if="transferError" class="pdm-inline-error">{{ transferError }}</p>
            <p v-else-if="!filteredTransferCandidates.length">没有符合条件的可转交人员。</p>
          </div>
          <label>转交说明<textarea v-model.trim="transferComment" rows="2" maxlength="500" placeholder="选填"></textarea></label>
          <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="transferOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending || !transferTarget" @click="confirmTransfer">确认转交</button></footer></PanelActions>
        </RawDrawerPanel>
      </div></Transition>
      <p v-if="releasePackage.publishError" class="pdm-inline-error">发布失败：{{ releaseFailureMessage(releasePackage.publishError) }}</p>
      <!-- 转图与发布解耦：发布已完成时转图单独显示状态，失败由后台自动重试，也可手动重试。 -->
    </template>
  </section>
</template>

<style scoped>
@media (max-width: 1000px) {
  /* 升版提示换行时由抽屉整体滚动，始终给勾选表留出可操作高度。 */
  .release-center .pdm-release-create-form:has(.shared-drawing) { grid-template-rows: auto minmax(400px, max-content); }
  .release-center .release-detail-picker:has(.shared-drawing) > .pdm-table-scroll { min-height: 180px; }
}
.pdm-release-details{flex-shrink:0;margin-bottom:4px}.pdm-release-details>summary{box-sizing:border-box;height:32px;padding:0 6px;color:var(--pdm-text-soft);font-weight:600;line-height:32px;cursor:pointer}.pdm-release-details[open]>summary{margin-bottom:6px}
.pdm-release-frozen-table .pdm-release-delivery{font-variant-numeric:tabular-nums}
.pdm-inline-info{margin:0 0 8px;padding:7px 10px;border:1px solid var(--pdm-green-border);border-radius:6px;background:var(--pdm-green-soft);color:var(--pdm-green);white-space:normal}
.pdm-release-preview-state{margin:0 0 8px;display:flex;flex-wrap:wrap;align-items:center;gap:8px;padding:6px 10px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface-muted);color:var(--pdm-text-soft);font-size:12px;white-space:normal}
.pdm-release-preview-state .is-error{color:var(--pdm-danger)}
.pdm-release-preview-state{position:sticky;top:0;z-index:2;flex:0 0 auto}
.pdm-release-preview-state.is-attention{border-color:var(--pdm-danger);background:var(--pdm-danger-soft);color:var(--pdm-danger)}
.release-detail-picker .pdm-edit-table td.release-change-details{white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.release-detail-picker .pdm-edit-table td.release-change-details>div{display:inline}
.release-detail-picker .pdm-edit-table td.release-change-details>div+div::before{content:'；'}
.release-detail-picker table.is-supplement{table-layout:fixed;width:100%}
.release-detail-picker table.is-supplement thead th{white-space:nowrap;overflow-wrap:normal}
.release-detail-picker table.is-supplement :is(th,td){padding-inline:4px}
.release-detail-picker table.is-supplement .release-change-tag{padding-inline:4px}
.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(1){width:5%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(2){width:4%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(3){width:9%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(4){width:10%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(5){width:10%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(6){width:6%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(7){width:7%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(8){width:8%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(9){width:9%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(10){width:9%}.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(11),.release-detail-picker table.has-delivery:not(.is-supplement) col:nth-child(12){width:11.5%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(1){width:4%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(2){width:3%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(3){width:8%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(4),.release-detail-picker table.has-delivery.is-supplement col:nth-child(5){width:8%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(6),.release-detail-picker table.has-delivery.is-supplement col:nth-child(7){width:5%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(8),.release-detail-picker table.has-delivery.is-supplement col:nth-child(10){width:6%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(9){width:7%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(11){width:17%}.release-detail-picker table.has-delivery.is-supplement col:nth-child(12),.release-detail-picker table.has-delivery.is-supplement col:nth-child(13){width:11.5%}.release-detail-picker table.has-delivery td>select,.release-detail-picker table.has-delivery td>input[type="date"]{width:100%;height:26px;box-sizing:border-box;padding:0 5px;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-surface);color:var(--pdm-text)}
.pdm-release-top-workflow{display:grid;gap:6px;margin-bottom:8px}.pdm-release-top-workflow .pdm-approval-chain,.pdm-release-summary{grid-template-columns:repeat(4,minmax(0,1fr));gap:6px}.pdm-release-top-workflow .pdm-approval-chain{margin:0}.pdm-release-top-workflow .pdm-approval-chain article,.pdm-release-summary>div{min-width:0;min-height:46px;box-sizing:border-box;align-content:center;gap:2px;padding:6px 8px;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface)}.pdm-release-top-workflow .pdm-approval-chain article{align-items:flex-start;gap:6px}.pdm-release-top-workflow .pdm-approval-chain article div{overflow:hidden}.pdm-release-top-workflow .pdm-approval-chain strong,.pdm-release-top-workflow .pdm-approval-chain small,.pdm-release-top-workflow .pdm-approval-chain em{display:block;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-release-top-workflow .pdm-release-draft-management{margin:0}.pdm-release-top-workflow .pdm-release-preparation{display:grid;grid-template-columns:auto minmax(0,1fr) auto;align-items:center;gap:8px;margin:0;padding:6px 8px}.pdm-release-top-workflow .pdm-release-preparation h3,.pdm-release-top-workflow .pdm-release-preparation p{margin:0}.pdm-release-top-workflow .pdm-release-preparation .pdm-manager-actions{flex-wrap:nowrap}.pdm-release-top-workflow .pdm-release-preparation progress{grid-column:1/-1;margin-top:0}.pdm-release-top-workflow .pdm-decision-box{grid-template-columns:minmax(0,1fr) auto;align-items:end;gap:8px;margin:0;padding:6px 8px}.pdm-release-top-workflow .pdm-decision-box textarea{min-height:30px;height:30px;box-sizing:border-box;resize:vertical}.pdm-release-top-workflow .pdm-withdraw-decision{align-items:center}.pdm-release-summary{grid-auto-rows:minmax(46px,auto);margin-bottom:8px}.pdm-release-summary small{font-size:11px}.pdm-release-summary strong{font-size:11px}@media(max-width:900px){.pdm-release-top-workflow .pdm-approval-chain,.pdm-release-summary{grid-template-columns:repeat(2,minmax(0,1fr))}.pdm-release-top-workflow .pdm-release-preparation,.pdm-release-top-workflow .pdm-decision-box{grid-template-columns:1fr}.pdm-release-top-workflow .pdm-release-preparation .pdm-manager-actions,.pdm-release-top-workflow .pdm-decision-box .pdm-manager-actions{justify-content:flex-end}}@media(max-width:560px){.pdm-release-top-workflow .pdm-approval-chain,.pdm-release-summary{grid-template-columns:1fr}}
.release-center select{height:34px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface);padding:0 9px;color:var(--pdm-text)}.pdm-release-create-header{grid-column:1/-1;display:grid;grid-template-rows:52px 82px;gap:8px;min-height:162px}.pdm-release-type-row{display:grid;grid-template-columns:minmax(0,1fr);gap:8px}.pdm-release-type-row label{min-width:0}.pdm-release-type-row select,.pdm-release-type-row input{width:100%;height:34px;box-sizing:border-box}.pdm-release-draft-actions{display:flex;gap:5px}.pdm-release-draft-actions button{height:var(--pdm-button-default);padding:0 10px;white-space:nowrap}.pdm-release-parameter-slot{min-height:82px;overflow:auto}.pdm-release-parameter-slot>.pdm-release-reason{height:auto;box-sizing:border-box}.pdm-release-parameter-slot>.pdm-release-reason textarea{height:60px;box-sizing:border-box;resize:none}.release-change-reason-picker{grid-column:1/-1;margin:0;padding:10px;border:1px solid var(--pdm-border);border-radius:7px}.release-change-reason-picker legend{padding:0 5px;font-weight:600}.pdm-release-detail-title{margin:0 0 8px;font-size:var(--pdm-font-size-heading);line-height:1.6}.release-detail-picker .pdm-table-scroll{border:1px solid var(--pdm-border);border-radius:5px}.release-detail-picker table{width:100%;min-width:0;table-layout:fixed}.release-detail-picker col:nth-child(1){width:6%}.release-detail-picker col:nth-child(2){width:5%}.release-detail-picker col:nth-child(3){width:12%}.release-detail-picker col:nth-child(4){width:13%}.release-detail-picker col:nth-child(5){width:15%}.release-detail-picker col:nth-child(6){width:8%}.release-detail-picker col:nth-child(7){width:9%}.release-detail-picker col:nth-child(8){width:10%}.release-detail-picker col:nth-child(9){width:12%}.release-detail-picker col:nth-child(10){width:10%}.release-detail-picker th,.release-detail-picker td{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;vertical-align:middle}.release-detail-picker td{height:32px}.release-detail-picker th,.release-detail-picker td.is-release-centered{text-align:center}.release-detail-picker th:nth-child(8),.release-detail-picker td:nth-child(8){background:var(--pdm-orange-soft)}.release-detail-picker td.is-release-multiplied{font-weight:600}.long-lead-quantity-input{width:100%;min-width:0;height:26px;box-sizing:border-box;text-align:center}.pdm-release-draft-management{justify-content:flex-end;margin-bottom:8px}.release-change-reason-picker{display:flex;height:100%;box-sizing:border-box;flex-wrap:wrap;align-content:flex-start;gap:8px 18px}.release-change-reason-picker label{display:flex;align-items:center;gap:5px}.long-lead-tag,.release-change-tag,.release-inclusion-tag,.release-status-tag{display:inline-flex;align-items:center;min-height:20px;padding:0 6px;border-radius:10px}.long-lead-tag,.release-change-tag{background:var(--pdm-orange-soft);color:var(--pdm-orange)}.release-inclusion-tag{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.release-status-tag{background:var(--pdm-surface-soft);color:var(--pdm-muted)}.release-change-tag.is-新增{background:var(--pdm-green-soft);color:var(--pdm-green)}.release-change-tag.is-修改{background:var(--pdm-orange-soft);color:var(--pdm-orange)}.release-change-tag.is-删除{background:var(--pdm-danger-soft);color:var(--pdm-danger)}.pdm-release-create-form .pdm-release-reason{grid-column:1/-1}.emergency-decision{border-color:var(--pdm-warning-highlight);background:var(--pdm-orange-soft)}.pdm-release-frozen-snapshot{margin:12px 0;border:1px solid var(--pdm-border);border-radius:7px;overflow:hidden}.pdm-release-frozen-summary>header small{color:var(--pdm-muted)}.pdm-frozen-view-actions{display:flex;align-items:center;justify-content:flex-end;gap:10px;white-space:nowrap}.pdm-release-diff-summary small{margin-left:auto;color:var(--pdm-muted)}.pdm-release-diff-summary .is-added{color:var(--pdm-green)}.pdm-release-diff-summary .is-modified{color:var(--pdm-orange)}.pdm-release-diff-summary .is-removed{color:var(--pdm-danger)}.pdm-release-frozen-snapshot .pdm-table-scroll{max-height:230px}.pdm-item-comments-load-error{margin:0;padding:7px 11px}.pdm-item-comment-action{border:0;background:transparent;color:var(--pdm-green);white-space:nowrap}.pdm-frozen-item-name{padding-left:7px}.pdm-release-integration-note{margin:0;padding:8px 11px;color:var(--pdm-green);background:var(--pdm-green-soft);border-top:1px solid var(--pdm-green-border)}.pdm-release-completion-status{margin:0 0 8px;padding:8px 11px;border:1px solid var(--pdm-green-border);border-radius:7px;background:var(--pdm-green-soft);color:var(--pdm-green);font-weight:600}
.release-detail-picker col:nth-child(8){width:11%}.release-detail-picker col:nth-child(9){width:11%}.release-detail-picker th:nth-child(8){white-space:normal;text-overflow:clip}
.release-detail-picker{display:flex;width:100%;min-width:0;min-height:0;box-sizing:border-box;flex-direction:column}.release-detail-picker .pdm-table-scroll{width:100%;height:clamp(220px,calc(100dvh - 440px),630px);max-width:100%;max-height:none;box-sizing:border-box;overflow:auto}.release-detail-pagination,.release-list-pagination{display:flex;align-items:center;justify-content:flex-end;gap:8px;padding-top:8px;color:var(--pdm-muted)}.release-detail-pagination span,.release-list-pagination span{margin-right:auto}.release-detail-pagination button,.release-list-pagination button{width:var(--pdm-symbol-compact);height:var(--pdm-symbol-compact);border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface);color:var(--pdm-text);cursor:pointer}.release-detail-pagination button:disabled,.release-list-pagination button:disabled{cursor:not-allowed;opacity:.45}.release-detail-pagination strong,.release-list-pagination strong{min-width:54px;text-align:center;color:var(--pdm-text)}
.pdm-release-frozen-snapshot{display:flex;min-width:0;min-height:0;flex-direction:column}.pdm-release-frozen-snapshot .pdm-table-scroll{width:100%;height:clamp(220px,calc(100dvh - 470px),620px);max-width:100%;max-height:none;box-sizing:border-box;overflow:auto}.pdm-release-frozen-snapshot .release-list-pagination{padding:8px 11px}
.pdm-release-frozen-table { width: 100%; min-width: 100%; table-layout: auto; }
.pdm-release-frozen-table :is(th, td) {
  box-sizing: border-box;
  height: 30px;
  padding: 0 6px;
  line-height: 18px;
  white-space: nowrap;
}
.pdm-frozen-cell-detail {
  display: inline-block;
  max-width: 160px;
  overflow: hidden;
  text-overflow: ellipsis;
  vertical-align: middle;
}
.pdm-item-comment-backdrop{z-index:3200}.pdm-item-comment-dialog{width:min(560px,calc(100vw - 32px));max-height:min(680px,calc(100vh - 32px));display:grid;grid-template-rows:auto minmax(120px,1fr) auto;gap:12px;padding:16px;border-radius:10px;background:var(--pdm-surface);box-shadow:0 18px 60px rgb(15 23 42 / 24%)}.pdm-item-comment-dialog>header,.pdm-item-comment-dialog>footer,.pdm-item-comment-dialog form>footer{display:flex;align-items:center;justify-content:space-between;gap:8px}.pdm-item-comment-dialog>header>div{display:grid;gap:3px}.pdm-item-comment-dialog>header small{color:var(--pdm-muted)}.pdm-item-comment-history{min-height:120px;overflow:auto;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface-soft)}.pdm-item-comment-history article{padding:10px 12px;border-bottom:1px solid var(--pdm-border);background:var(--pdm-surface)}.pdm-item-comment-history article:last-child{border-bottom:0}.pdm-item-comment-history p{margin:0;white-space:pre-wrap;overflow-wrap:anywhere}.pdm-item-comment-history small{display:block;margin-top:5px;color:var(--pdm-muted)}.pdm-item-comment-history>p{margin:0;padding:14px;color:var(--pdm-muted)}.pdm-item-comment-dialog form{display:grid;gap:8px}.pdm-item-comment-dialog form label{display:grid;gap:5px}.pdm-item-comment-dialog textarea{width:100%;box-sizing:border-box;resize:vertical}.pdm-item-comment-dialog form>footer{justify-content:flex-end}.pdm-item-comment-dialog>footer{justify-content:flex-end}.pdm-item-comment-dialog>footer small{margin-right:auto;color:var(--pdm-muted)}
.pdm-approval-transfer-backdrop{z-index:3100}.pdm-approval-transfer-dialog{width:min(520px,calc(100vw - 32px));max-height:min(620px,calc(100vh - 32px));display:grid;grid-template-rows:auto auto minmax(100px,1fr) auto auto;gap:12px;padding:16px;border-radius:10px;background:var(--pdm-surface);box-shadow:0 18px 60px rgb(15 23 42 / 24%)}.pdm-approval-transfer-dialog>header,.pdm-approval-transfer-dialog>footer{display:flex;align-items:center;justify-content:space-between;gap:8px}.pdm-approval-transfer-dialog>footer{justify-content:flex-end}.pdm-approval-transfer-dialog>label{display:grid;gap:5px}.pdm-approval-transfer-dialog input,.pdm-approval-transfer-dialog textarea{width:100%;box-sizing:border-box}.pdm-approval-transfer-list{min-height:100px;overflow:auto;border:1px solid var(--pdm-border);border-radius:7px}.pdm-approval-transfer-list>button{width:100%;display:flex;align-items:center;justify-content:space-between;gap:12px;padding:9px 11px;border:0;border-bottom:1px solid var(--pdm-border);background:var(--pdm-surface);color:var(--pdm-text);text-align:left}.pdm-approval-transfer-list>button.is-selected{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-approval-transfer-list>button small{color:var(--pdm-muted)}.pdm-approval-transfer-list>p{margin:0;padding:12px;color:var(--pdm-muted)}
.pdm-release-top-workflow .pdm-approval-chain article.is-current{border-color:var(--pdm-blue);background:var(--pdm-blue-soft)}
.pdm-release-top-workflow .pdm-approval-chain article.is-approved,.pdm-release-top-workflow .pdm-approval-chain article.is-done{border-color:var(--pdm-green);background:var(--pdm-green-soft);color:var(--pdm-green)}
.pdm-release-top-workflow .pdm-approval-chain article.is-rejected{border-color:var(--pdm-danger);background:var(--pdm-danger-soft);color:var(--pdm-danger)}
.pdm-release-top-workflow .pdm-approval-chain article.is-skipped{background:var(--pdm-surface-muted);color:var(--pdm-muted)}
.pdm-release-top-workflow .pdm-approval-chain small,.pdm-release-top-workflow .pdm-approval-chain em{overflow:visible;text-overflow:clip;white-space:normal;overflow-wrap:anywhere}
.pdm-release-top-workflow .pdm-decision-box label{display:grid;gap:4px}.pdm-release-top-workflow .pdm-decision-box .pdm-inline-error{margin:0;padding:5px 7px}
.pdm-release-create-header{grid-template-rows:52px minmax(168px,auto);min-height:240px}.pdm-release-parameter-slot{overflow:visible}.release-change-reason-picker{display:block;height:auto}.release-change-reason-groups{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:7px}.release-change-reason-group{display:grid;grid-template-columns:72px minmax(0,1fr);align-items:start;gap:5px 8px;padding:7px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface-soft)}.release-change-reason-group>strong{padding-top:2px;color:var(--pdm-text)}.release-change-reason-group>div{display:flex;align-items:center;flex-wrap:wrap;gap:5px 12px}.release-change-reason-group label{display:flex;align-items:center;gap:4px;white-space:nowrap}.release-change-reason-group label.is-disabled{color:var(--pdm-muted)}.release-change-reason-group>small{grid-column:2;color:var(--pdm-green)}.release-change-reason-group>small.is-unavailable{color:var(--pdm-danger)}.release-other-reason-input{flex:1 1 190px;min-width:150px;height:28px;border:1px solid var(--pdm-border);border-radius:5px;padding:0 7px}.release-change-reason-summary{margin:7px 0 0;color:var(--pdm-muted);white-space:normal;overflow-wrap:anywhere}.release-change-reason-summary strong{color:var(--pdm-text)}@media(max-width:1000px){.release-change-reason-groups{grid-template-columns:repeat(2,minmax(0,1fr))}}@media(max-width:650px){.release-change-reason-groups{grid-template-columns:1fr}}
.is-release-unselected{color:var(--pdm-muted);background:var(--pdm-surface-soft)}
.release-center .pdm-release-frozen-table th,.release-center .pdm-release-frozen-table td.is-release-centered{text-align:center}
.pdm-item-comment-action.has-comments{color:var(--pdm-danger)}
.pdm-release-frozen-table .is-new-issue-quantity{background:var(--pdm-orange-soft)}
.pdm-frozen-view-actions{flex-wrap:wrap}
/* 待办内嵌页和发布抽屉都要为可计时的快照行留出可见空间。 */
.release-center.pdm-manager-panel:has(> .pdm-release-frozen-snapshot) { overflow-y:auto }
.release-center.pdm-manager-panel > .pdm-release-frozen-snapshot { flex:1 0 220px; min-height:220px; margin-block:2px 6px }
.release-center.pdm-manager-panel > .pdm-release-frozen-snapshot > .pdm-table-scroll { flex:1 1 0; min-height:80px; height:auto }
.release-center.pdm-manager-panel > .pdm-release-frozen-snapshot > :not(.pdm-table-scroll) { flex-shrink:0 }
@media(max-width:900px){.release-center .pdm-release-frozen-snapshot{min-height:320px}}
.release-status-tag.is-blocked{background:var(--pdm-orange-soft);color:var(--pdm-orange);font-weight:600}
.pdm-release-parameter-slot>.pdm-inline-warning{margin:0 0 6px;padding:6px 8px;border-radius:5px;background:var(--pdm-orange-soft);color:var(--pdm-orange)}
.pdm-release-assembly-note{margin-left:5px;color:var(--pdm-green);font-size:11px;font-weight:600;line-height:1.2}
.release-detail-picker table.has-delivery td>select{appearance:none;-webkit-appearance:none;background-image:none;padding:0 2px;text-align:center;cursor:pointer}
.release-center .release-detail-picker :is(th,td),
.release-center .pdm-release-frozen-table :is(th,td){text-align:center;vertical-align:middle}
.release-center .release-detail-picker td :is(input,select){text-align:center}
.release-center .release-detail-picker :is(th,td),
.release-center .pdm-release-frozen-table :is(th,td){text-align:center;vertical-align:middle}
.release-center .release-detail-picker td :is(input,select){text-align:center}
.release-center .pdm-frozen-item-name{padding-left:0}
.release-center .pdm-release-process{display:block;font-size:var(--pdm-font-size-caption);line-height:1.4;color:var(--pdm-text-soft);white-space:normal;overflow-wrap:anywhere}

.pdm-release-overview-strip {
  display: flex;
  flex: 0 0 auto;
  flex-wrap: wrap;
  align-items: start;
  gap: 6px;
}
.pdm-release-overview-strip > * {
  flex: 1 1 150px;
  min-width: 0;
  margin: 0;
}
.pdm-release-overview-strip > .pdm-release-preview-state {
  position: static;
  flex-basis: 215px;
  min-height: 34px;
  box-sizing: border-box;
  padding: 3px 8px;
}
.pdm-release-overview-strip > .pdm-release-top-workflow > .pdm-release-details,
.pdm-release-overview-strip > .pdm-release-details {
  margin: 0;
  border: 1px solid var(--pdm-border);
  border-radius: 6px;
}
.pdm-release-overview-strip > .pdm-release-top-workflow > .pdm-release-details[open],
.pdm-release-overview-strip > .pdm-release-details[open] {
  padding: 0 8px 8px;
}
.pdm-release-overview-strip > :is(details[open], .is-attention),
.pdm-release-overview-strip > .pdm-release-top-workflow:has(> details[open], > :not(details)) {
  flex-basis: 100%;
}
.pdm-release-frozen-summary {
  display: grid;
  flex: 0 0 auto;
  gap: 2px;
  min-width: 0;
  padding: 1px 8px;
  border-bottom: 1px solid var(--pdm-border);
  background: var(--pdm-surface-soft);
}
.pdm-release-frozen-summary > header,
.pdm-release-frozen-summary > header > div:first-child,
.pdm-release-snapshot-stats {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 2px 8px;
  min-width: 0;
}
.pdm-release-frozen-summary > header > div:first-child {
  flex: 1 1 450px;
  justify-content: flex-start;
  align-items: baseline;
}
.pdm-release-snapshot-stats > .pdm-inline-info {
  flex: 1 1 300px;
  min-width: 0;
  margin: 0;
  padding: 2px 6px;
  overflow-x: auto;
  scrollbar-width: thin;
  white-space: nowrap;
}
.pdm-release-diff-summary {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 2px 8px;
}
.pdm-release-detail-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: var(--pdm-control-gap);
  margin-bottom: 8px;
}
.pdm-release-detail-heading .pdm-release-detail-title { margin: 0; }
.pdm-release-detail-heading .pdm-formal-unavailable-toggle {
  width: auto;
  min-width: 110px;
  max-width: none;
  padding-inline: 9px;
  white-space: nowrap;
}
.release-detail-picker td.is-formal-unavailable .release-status-tag {
  display: -webkit-inline-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
  overflow: hidden;
  padding-block: 3px;
  white-space: normal;
  overflow-wrap: anywhere;
}
</style>
