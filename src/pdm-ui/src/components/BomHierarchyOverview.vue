<script setup lang="ts">
import { History } from '@lucide/vue'
import BomStructureToggle from './BomStructureToggle.vue'
import { bomMasterApplyPermission } from '../authorizationRelations'
import { canAccessBomRows, canReadGeneralReleases, projectCenterPermissions } from '../projectCenterAccess'
import { compareProjectChildren } from '../projectOrder'
import { computed, h, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import { ElMessageBox } from 'element-plus'
import U9BomSyncPreview from './U9BomSyncPreview.vue'
import U9SyncBlockerDrawer from './U9SyncBlockerDrawer.vue'
import { applyMasterBomHeaders, executeProjectBomU9Sync, listBom, listBomVersions, listProjectBomHeaders, listReleasePackages, listU9SyncBlockers, listProjectBomU9History, previewProjectBomU9Sync, retryProjectBomHeaderAutomatic } from '../api'
import type { MasterBomApplicationItem, U9SyncBlocker, U9BomHistoryRow } from '../api'
import type { BomHeaderKind, BomItem, BomKind, BomVersion, ProjectBomHeader, ProjectSummary, ReleasePackageSummary, ReleaseScope } from '../types'
import { useUserDisplayName } from '../userDisplay'
import { userErrorMessage } from '../userErrorMessage'
import { PdmApiError, readBomHierarchyOverview, type BomHierarchyMetric } from '../api'

const displayUserName = useUserDisplayName()
const emit = defineEmits<{ openBom: [projectId: string, kind: Exclude<BomKind, 'Unclassified'>] }>()

type VisibleBomKind = Exclude<BomKind, 'Unclassified'>
type ProjectDetail = {
  categories?: BomHierarchyMetric[]
  current: Record<VisibleBomKind, BomItem[]>
  versions: BomVersion[]
  releases: ReleasePackageSummary[]
  headers: ProjectBomHeader[]
}

const props = withDefaults(defineProps<{
  project: ProjectSummary
  projects: ProjectSummary[]
  token: string
  editable?: boolean
  active?: boolean
}>(), { active: true })

function canEditRow(project: ProjectSummary, kind: BomHeaderKind) {
  return !!props.editable && !!project.effectiveProjectPermissions?.includes('bom.edit')
    && (kind === 'Master' || canAccessBomRows(projectCenterPermissions(project, []), kind, 'update'))
}

// editable 取自当前专业明细的编辑授权。主 BOM 取号按每个实际项目的有效授权判断。
const masterReadPermissions = ['project.view', 'project.content.view', 'project.tab.bom.view']
const masterApplyPermissions = [...masterReadPermissions, 'project.content.write', bomMasterApplyPermission]
function canApplyMaster(project: ProjectSummary) {
  return project.canReadContent && project.stage !== '已停用' && masterApplyPermissions.every(code => project.effectiveProjectPermissions?.includes(code))
}

// 项目列保留层级标识与项目号；窄屏和旧列宽偏好下仍要能读完整料号、操作和状态。
const overviewMinimums = [260, 80, 108, 108, 58, 72, 74, 58, 136, 120, 72, 104]
const overviewMinWidth = overviewMinimums.reduce((sum, width) => sum + width, 0)

const categoryOrder: VisibleBomKind[] = ['Standard', 'NonStandard', 'Electrical']
const categoryLabels: Record<VisibleBomKind, string> = {
  Standard: '标准件BOM',
  NonStandard: '非标件BOM',
  Electrical: '电气件BOM',
}
const longLeadScopes: Record<VisibleBomKind, ReleaseScope> = {
  Standard: 'StandardLongLead',
  NonStandard: 'NonStandardLongLead',
  Electrical: 'ElectricalLongLead',
}
const detailCache = ref<Record<string, ProjectDetail>>({})
const detailErrors = ref<Record<string, string>>({})
const expandedProjects = ref<Record<string, boolean>>({})
const loading = ref(false)
const overviewRoot = ref<HTMLElement>()
const checkedU9Rows = new Map<string, { at: number; fingerprint: string }>()
let checkingU9 = false
let rescanU9 = false
let disposed = false
let visibleU9Timer: ReturnType<typeof setTimeout> | undefined
const error = ref('')
const syncingRowKey = ref('')
const deniedU9Rows = new Set<string>()
const retryingApplicationId = ref('')
const applyingMaster = ref<{ projectId: string; batch: boolean }>()
const masterResults = ref<Record<string, MasterBomApplicationItem>>({})
const applicationBusy = computed(() => !!applyingMaster.value || !!retryingApplicationId.value || loading.value || !props.token || !props.active)
let applicationScope = 0

function automaticText(header?: ProjectBomHeader) {
  if (header?.materialCode && !header.applicationId && header.approvalStatus === 'Approved' && header.automaticStatus === 'Completed') return '已关联原料号'
  if (header?.automaticStatus) return ({ NotRequested: '待BOM发布', ApprovalQueued: '自动审批排队', Running: '自动处理中', Rejected: '申请已退回', Completed: '已自动批准', Failed: '失败待重试', WaitingRetry: '待重试', Queued: '已批准待同步', Paused: '等待 U9C 恢复' })[header.automaticStatus]
  return header?.applicationStatus === 'Approved' ? '已自动批准' : header?.applicationStatus === 'Rejected' ? '自动处理失败' : header?.applicationId ? '待确认状态' : '待BOM发布'
}

async function retryAutomatic(header: ProjectBomHeader) {
  if (!header.canRetryAutomatic || !header.applicationId || applicationBusy.value) return
  const scope = applicationScope
  retryingApplicationId.value = header.applicationId
  try {
    try {
      await ElMessageBox.confirm(`${header.materialName ?? '当前BOM'}：${header.automaticMessage ?? '自动流程未完成'}。重试将复用原申请及料品，执行自动批准并排队同步U9C，可能写入U9C正式料号。是否确认？`, '重试料号自动处理', { type: 'warning', confirmButtonText: '确认重试', cancelButtonText: '取消' })
    } catch { return }
    if (disposed || scope !== applicationScope || !props.active) return
    const updated = await retryProjectBomHeaderAutomatic(header.projectId, header.kind, header.applicationId, header.applicationRowVersion ?? 0, props.token)
    if (disposed || scope !== applicationScope) return
    const detail = detailCache.value[header.projectId]
    if (detail) detail.headers = detail.headers.map(item => item.kind === updated.kind ? updated : item)
    if (header.kind === 'Master') delete masterResults.value[header.projectId]
    ElMessage.success(updated.automaticMessage ?? '已提交原申请重试，请刷新查看进度')
  } catch (reason) {
    if (disposed || scope !== applicationScope) return
    ElMessage.error(reason instanceof Error ? reason.message : '料号自动处理重试失败')
    const detail = detailCache.value[header.projectId]
    if (detail) {
      try { detail.headers = await listProjectBomHeaders(header.projectId, props.token) } catch { /* 保留原失败状态。 */ }
    }
  } finally { if (scope === applicationScope) retryingApplicationId.value = '' }
}
type U9BomViewState = 'checking' | 'synced' | 'empty' | 'approval-pending' | 'waiting-components' | 'create-pending' | 'modify-pending' | 'review' | 'blocked' | 'failed' | 'historical'
const u9BomStates = ref<Record<string, U9BomViewState>>({})
const u9Reasons = ref<Record<string, string>>({})
const historicalNotice = '已关联 U9C 历史料号。后续新增明细经审批发布后同步，原历史明细的变更需复核。'
let u9Scope = 0
function u9Failure(reason: unknown) {
  return reason instanceof Error && /[\u3400-\u9fff]/.test(reason.message)
    ? userErrorMessage(reason.message) : '无法确认 U9C 状态，请检查接口后刷新。'
}
/** 各BOM流被 U9C 拦下的子件（取自"已发布版本"，与U9C同步使用的口径一致）。 */
const u9Blockers = ref<Record<string, U9SyncBlocker[]>>({})
const u9BlockerDrawerOpen = ref(false)
const u9BlockerDrawerBlockers = ref<U9SyncBlocker[]>([])
const blockerCategoryByKind: Record<VisibleBomKind, string> = { Standard: '标准件', NonStandard: '非标件', Electrical: '电气件' }
let automaticPoll: ReturnType<typeof setInterval> | undefined
let pollingAutomatic = false
let automaticPollCount = 0
onMounted(() => {
  automaticPoll = setInterval(async () => {
    if (document.hidden || pollingAutomatic || applicationBusy.value) return
    const checkBoms = ++automaticPollCount % 6 === 0
    const targets = Object.entries(detailCache.value).filter(([, detail]) => checkBoms ||
      detail.headers.some(header => ['ApprovalQueued', 'Running', 'Queued', 'Failed', 'WaitingRetry'].includes(header.automaticStatus ?? '')))
    if (!targets.length) return
    pollingAutomatic = true
    try {
      await loadOverview(true)
    } catch { /* 网络恢复后继续获取后台状态，不触发业务重试。 */ }
    finally { pollingAutomatic = false }
  }, 5000)
})
onUnmounted(() => { disposed = true; clearInterval(automaticPoll); clearTimeout(visibleU9Timer) })

const rootProjectId = computed(() => props.project.rootProjectId || props.project.parentProjectId || props.project.id)
const isMainProject = computed(() => !props.project.parentProjectId && props.project.id === rootProjectId.value)
const hierarchyProjects = computed(() => props.projects
  .filter(project => isMainProject.value
    ? (project.rootProjectId || project.parentProjectId || project.id) === rootProjectId.value
    : project.id === props.project.id)
  .filter(project => project.canReadContent && (!props.project.organizationId || !project.organizationId || props.project.organizationId === project.organizationId)
    && ((project.permissionSchemaVersion ?? 0) < 2 || masterReadPermissions.every(code => project.effectiveProjectPermissions?.includes(code))))
  .sort(compareProjectChildren))
const hierarchySignature = computed(() => JSON.stringify(hierarchyProjects.value.map(project => ({
  id: project.id,
  code: project.code,
  name: project.name,
  stage: project.stage,
  parentProjectId: project.parentProjectId,
  rootProjectId: project.rootProjectId,
  childSequence: project.childSequence,
  bomItemCategoryCode: project.bomItemCategoryCode,
  organizationId: project.organizationId,
  permissions: project.effectiveProjectPermissions,
  permissionSchemaVersion: project.permissionSchemaVersion,
}))))
const projectById = computed(() => new Map(hierarchyProjects.value.map(project => [project.id, project])))
const childrenByParent = computed(() => {
  const result = new Map<string, ProjectSummary[]>()
  for (const project of hierarchyProjects.value) {
    if (!project.parentProjectId || !projectById.value.has(project.parentProjectId)) continue
    const children = result.get(project.parentProjectId) ?? []
    children.push(project)
    result.set(project.parentProjectId, children)
  }
  return result
})
const historyOpen = ref(false)
const historyLoading = ref(false)
const historyError = ref('')
const historyProjectId = ref('')
const historyRows = ref<U9BomHistoryRow[]>([])
const historyProjects = computed(() => hierarchyProjects.value.filter(project =>
  categoryOrder.some(kind => canAccessBomRows(projectCenterPermissions(project, []), kind))))
const historyProject = computed(() => historyProjects.value.find(item => item.id === historyProjectId.value))
const historyStatus = { Unknown: '待复核', Verified: '已核实', Failed: '处理异常', NotConfigured: '未配置', Unverified: '缺少回执', Pending: '处理中' }
let historyRequest = 0
async function loadHistory(projectId: string) {
  const request = ++historyRequest
  historyProjectId.value = projectId
  historyRows.value = []
  historyError.value = ''
  if (!historyProject.value || !props.token) return
  historyOpen.value = true
  historyLoading.value = true
  try {
    const rows = await listProjectBomU9History(projectId, props.token)
    if (request === historyRequest) historyRows.value = rows
  } catch (reason) {
    if (request === historyRequest) historyError.value = reason instanceof PdmApiError && reason.status === 403
      ? '无权查看该项目的同步记录。' : '无法读取同步回执，请稍后重试。'
  } finally { if (request === historyRequest) historyLoading.value = false }
}
function closeHistory() {
  historyRequest++
  historyOpen.value = false
  historyLoading.value = false
  historyRows.value = []
}
watch(() => [props.active, props.project.id, props.project.organizationId, props.token,
  hierarchyProjects.value.map(p => p.id + p.effectiveProjectPermissions?.join(',')).join('|')].join('/'), () => {
  closeHistory()
  u9BlockerDrawerOpen.value = false
  u9Scope++
  u9Reasons.value = {}
  checkedU9Rows.clear()
  deniedU9Rows.clear()
  u9Blockers.value = {}
  u9BomStates.value = {}
})
const rootProjects = computed(() => hierarchyProjects.value.filter(project => !project.parentProjectId || !projectById.value.has(project.parentProjectId)))
const orderedProjects = computed(() => {
  const result: Array<{ project: ProjectSummary; depth: number }> = []
  const visit = (project: ProjectSummary, depth: number) => {
    result.push({ project, depth })
    for (const child of childrenByParent.value.get(project.id) ?? []) visit(child, depth + 1)
  }
  for (const root of rootProjects.value) visit(root, 0)
  return result
})
const rootHasChildren = computed(() => hierarchyProjects.value.some(project => project.parentProjectId === rootProjectId.value))

function isProjectExpanded(project: ProjectSummary) {
  return expandedProjects.value[project.id] ?? true
}

function toggleProject(project: ProjectSummary) {
  const expanded = isProjectExpanded(project)
  expandedProjects.value[project.id] = !expanded
  if (!expanded) scheduleVisibleU9Check()
}

function toggleProjectRow(event: MouseEvent, project: ProjectSummary) {
  if (event.target instanceof Element && event.target.closest('button, a, input, select, textarea, [role="button"]')) return
  toggleProject(project)
}

function toggleAllCategories() {
  const expand = !hasExpandedCategories.value
  expandedProjects.value = expand ? {} : Object.fromEntries(hierarchyProjects.value.map(project => [project.id, false]))
  if (expand) scheduleVisibleU9Check()
}

function includedRows(items: BomItem[]) {
  return items.filter(item => !item.manuallyExcluded && !item.pendingClassification)
}

function effectiveRows(items: BomItem[]) {
  return items.filter(item => !item.manuallyExcluded && !item.pendingRemoval)
}

function latestReleased(detail: ProjectDetail | undefined, kind: VisibleBomKind) {
  return detail?.versions
    .filter(version => version.kind === kind && version.state === 'Released')
    .sort((left, right) => right.versionNumber - left.versionNumber)[0]
}

function publishedLongLeadPackages(detail: ProjectDetail | undefined, kind: VisibleBomKind) {
  return (detail?.releases ?? []).filter(pack => pack.scope === longLeadScopes[kind] && pack.state === '已发布')
}

function releaseStatusLabel(released: BomVersion | undefined, longLeadPublished: boolean) {
  if (released) return '正式发布'
  return longLeadPublished ? '长交期发布' : '未发布'
}

function unresolvedItems(detail: ProjectDetail | undefined, kind: VisibleBomKind) {
  return (detail?.current[kind] ?? []).filter(item => !item.manuallyExcluded
    && (item.pendingRemoval || item.pendingClassification || item.manualUnmatched || !item.complete))
}

function projectTypeLabel(project: ProjectSummary) {
  return project.bomItemCategoryCode === '0301' ? '产线 0301' : project.bomItemCategoryCode === '0302' ? '设备 0302' : '类型待维护'
}

function headerCategoryLabel(project: ProjectSummary, kind: BomHeaderKind) {
  return kind === 'Master' ? projectTypeLabel(project) : '0201'
}

const applicationLabels = {
  Queued: '已提交', Linked: '已关联历史料号', Existing: '已有料号', Processing: '处理中', RetryRequired: '待重试',
  NeedsReview: '待人工核对', VerificationFailed: '历史料号查询失败', Skipped: '已跳过', Failed: '申请失败',
} satisfies Record<MasterBomApplicationItem['status'], string>

function masterPresentation(project: ProjectSummary, header?: ProjectBomHeader) {
  const canManage = canApplyMaster(project) && (project.id !== props.project.id || canApplyMaster(props.project))
  const rejectedDraft = header?.applicationStatus === 'Rejected' && header.approvalStatus === 'Draft' && !!header.materialId
  const existing = !!header?.materialCode
  const failed = header?.automaticStatus === 'Failed' || header?.automaticStatus === 'WaitingRetry' || header?.canRetryAutomatic
  const processing = ['ApprovalQueued', 'Running', 'Queued', 'Paused'].includes(header?.automaticStatus ?? '')
  const unrequested = !header?.applicationId && !header?.applicationStatus
    && (!header?.materialId || header.approvalStatus === 'Draft' && header.automaticStatus === 'NotRequested')
  if (!existing && !processing && !failed && header?.materialId && !header.applicationId && !header.applicationStatus && !unrequested) {
    return { canManage, canApply: false, pending: false, label: '待核对料品', flow: '待核对料品', title: '已关联的料品尚未取得正式料号，请核对原料品。' }
  }
  if (existing || failed || processing || !unrequested && !rejectedDraft) {
    return {
      canManage, canApply: false, pending: !existing && !failed && header?.applicationStatus !== 'Rejected',
      label: header?.materialCode || (failed || header?.automaticStatus === 'Paused' ? automaticText(header) : header?.applicationStatus === 'Rejected' ? '已退回' : '处理中'),
      flow: automaticText(header), title: headerCodeTitle(header),
    }
  }
  if (project.bomItemCategoryCode !== '0302' && (project.parentProjectId || project.bomItemCategoryCode !== '0301')) {
    return { canManage, canApply: false, pending: false, label: '待配置分类', flow: '待配置分类', title: '请先配置项目主BOM料号分类。' }
  }
  const result = masterResults.value[project.id]
  const pending = result?.status === 'Queued' || result?.status === 'Processing' || result?.status === 'Existing'
  const label = result ? applicationLabels[result.status] : rejectedDraft ? '已退回' : '待申请'
  const title = result?.message ? userErrorMessage(result.message)
    : canManage ? '申请一级料号时自动核对历史料号。' : '请联系有权限的项目人员申请一级料号。'
  return {
    canManage, canApply: canManage && !pending && result?.status !== 'Linked' && result?.status !== 'RetryRequired', pending,
    label, flow: label, title, needsReview: result?.status === 'NeedsReview',
  }
}

const overviewRows = computed(() => orderedProjects.value.flatMap(({ project, depth }) => {
  const detail = detailCache.value[project.id]
  const masterHeader = detail?.headers.find(header => header.kind === 'Master')
  const master = masterPresentation(project, masterHeader)
  const permissions = projectCenterPermissions(project, [])
  const categoryRows = categoryOrder.filter(kind => canAccessBomRows(permissions, kind)).map(kind => {
    const summary = detail?.categories?.find(item => item.kind === kind)
    const released = latestReleased(detail, kind)
    const longLeadPublished = publishedLongLeadPackages(detail, kind).length > 0
    const currentItems = includedRows(detail?.current[kind] ?? [])
    const unresolvedCount = unresolvedItems(detail, kind).length
    const header = detail?.headers.find(item => item.kind === kind)
    return {
      key: `${project.id}-${kind}`,
      project,
      depth: depth + 1,
      kind,
      headerKind: kind as BomHeaderKind,
      label: categoryLabels[kind],
      isMaster: false,
      canExpand: false,
      master: undefined,
      itemCount: summary?.itemCount ?? currentItems.length,
      unresolvedCount: summary?.unresolvedCount ?? unresolvedCount,
      version: summary?.version || released?.label || '工作区',
      releaseStatus: summary ? summary.version ? '正式发布' : summary.longLeadPublished ? '长交期发布' : '未发布' : releaseStatusLabel(released, longLeadPublished),
      releasedAt: [summary?.releasedAt, summary?.longLeadPublishedAt, released?.releasedAt, ...publishedLongLeadPackages(detail, kind).map(pack => pack.publishedAt)]
        .filter((value): value is string => !!value && Number.isFinite(Date.parse(value)))
        .sort((left, right) => Date.parse(right) - Date.parse(left))[0],
      header,
      parentHeader: masterHeader,
      parentLabel: master.label,
    }
  })
  const releasedDates = categoryRows.map(row => row.releasedAt).filter((value): value is string => !!value)
  const activeCategoryRows = categoryRows.filter(row => (detail?.categories?.find(item => item.kind === row.kind)?.effectiveCount ?? effectiveRows(detail?.current[row.kind] ?? []).length) > 0)
  const directChildren = childrenByParent.value.get(project.id) ?? []
  const masterItemCount = activeCategoryRows.length + directChildren.length
  const masterUnresolvedCount = activeCategoryRows.filter(row => !row.header?.materialCode).length
    + directChildren.filter(child => !detailCache.value[child.id]?.headers.find(header => header.kind === 'Master')?.materialCode).length
  const allCategoriesFormallyReleased = activeCategoryRows.length > 0
    && activeCategoryRows.every(row => row.releaseStatus === '正式发布')
  const allCategoriesReleased = activeCategoryRows.length > 0
    && activeCategoryRows.every(row => row.releaseStatus !== '未发布')
  return [{
    key: `${project.id}-Master`,
    project,
    depth,
    kind: null,
    headerKind: 'Master' as BomHeaderKind,
    label: '项目主BOM',
    isMaster: true,
    canExpand: categoryRows.length > 0 && !detailErrors.value[project.id],
    master,
    itemCount: masterItemCount,
    unresolvedCount: masterUnresolvedCount,
    version: '三类汇总',
    releaseStatus: allCategoriesFormallyReleased ? '正式发布' : allCategoriesReleased ? '长交期发布' : '未发布',
    releasedAt: releasedDates.sort((left, right) => new Date(right).getTime() - new Date(left).getTime())[0],
    header: masterHeader,
    parentHeader: undefined,
    parentLabel: undefined,
  }, ...categoryRows]
}))
const visibleOverviewRows = computed(() => overviewRows.value.filter(row => row.isMaster
  || (!detailErrors.value[row.project.id] && isProjectExpanded(row.project))))
const expandableRows = computed(() => overviewRows.value.filter(row => row.canExpand))
const hasExpandedCategories = computed(() => expandableRows.value.some(row => isProjectExpanded(row.project)))

function isHeaderEligible(row: (typeof overviewRows.value)[number]) {
  return !rootHasChildren.value || row.project.id !== rootProjectId.value || row.headerKind === 'Master'
}
const masterRows = computed(() => overviewRows.value.filter(row => row.master && detailCache.value[row.project.id]))
const masterSummary = computed(() => {
  if (error.value || !masterRows.value.length) return ''
  const missing = masterRows.value.filter(row => !row.header?.materialCode && !row.master?.pending).length
  const paused = masterRows.value.filter(row => row.master?.pending && row.header?.automaticStatus === 'Paused').length
  const pending = masterRows.value.filter(row => row.master?.pending).length - paused
  const summary = [
    missing && `缺少 ${missing} 个一级料号`,
    pending && `${pending} 个一级料号处理中`,
    paused && `${paused} 个一级料号等待 U9C 恢复`,
    masterRows.value.some(row => row.master?.needsReview) && '有历史料号需人工核对',
  ].filter(Boolean).join('，')
  return summary || (Object.keys(detailErrors.value).length ? '已读取项目的一级料号已齐全' : '一级料号已齐全')
})
const showBatchApplication = computed(() => masterRows.value.some(row => row.project.id === props.project.id && row.master?.canManage))
const canApplyBatch = computed(() => showBatchApplication.value && masterRows.value.some(row => row.master?.canApply))

async function applyMaster(projectId?: string) {
  if (applicationBusy.value || error.value) return
  const batch = !projectId
  if (batch ? !canApplyBatch.value : !masterRows.value.some(row => row.project.id === projectId && row.master?.canApply)) return
  const scope = applicationScope
  const target = projectId ?? props.project.id
  applyingMaster.value = { projectId: target, batch }
  try {
    const { items, automaticProcessingPaused } = await applyMasterBomHeaders(target, batch && isMainProject.value, props.token)
    if (scope !== applicationScope || disposed) return
    const counts = new Map<MasterBomApplicationItem['status'], number>()
    for (const item of items) {
      if (!projectById.value.has(item.projectId) || !batch && item.projectId !== target) continue
      masterResults.value[item.projectId] = item
      counts.set(item.status, (counts.get(item.status) ?? 0) + 1)
    }
    const message = [...counts].map(([status, count]) => `${applicationLabels[status]} ${count} 项`).join('，')
      + (automaticProcessingPaused && counts.has('Queued') ? '，等待 U9C 恢复' : '')
    if (counts.has('NeedsReview') || counts.has('VerificationFailed') || counts.has('Failed') || counts.has('RetryRequired') || counts.has('Skipped'))
      ElMessage.warning(`${message}。请查看各项目的自动流程。`)
    else if (message) ElMessage.success(message)
    else ElMessage.info('没有可申请的一级料号。')
  } catch (reason) {
    if (scope !== applicationScope || disposed) return
    ElMessage.error(reason instanceof PdmApiError && reason.status === 403 ? '当前账号没有该项目的一级料号申请权限。'
      : reason instanceof PdmApiError && reason.status === 404 ? '服务暂不支持申请一级料号，请联系管理员更新服务。'
      : reason instanceof Error ? reason.message : '一级料号申请结果未确认，请刷新后核对。')
  } finally {
    if (scope === applicationScope && !disposed) {
      // 即使请求中断也先核对持久化状态，避免重复提交。
      overviewLoadedAt = 0
      await loadOverview(true)
      if (scope === applicationScope) applyingMaster.value = undefined
    }
  }
}

function u9BomStateText(row: (typeof overviewRows.value)[number]) {
  if (!isHeaderEligible(row)) return '不纳入'
  if (!row.header?.materialCode) return '待料品回写'
  const state = u9BomStates.value[row.key]
  if (state === 'blocked') {
    const blockers = u9Blockers.value[row.key] ?? []
    if (blockers.some(item => item.kind === 'Configuration')) return 'U9未配置'
    return `${blockers.every(item => item.reason.includes('料号')) ? '待补料号' : '待核对'}（${blockers.length}）`
  }
  if (state === 'checking') return '检查中…'
  if (state === 'historical') return '已关联历史料号'
  if (state === 'synced') return '已同步'
  if (state === 'empty') return '空BOM'
  if (state === 'approval-pending') return '待BOM审核'
  if (state === 'waiting-components') return '待首个正式子件'
  if (state === 'create-pending') return '待自动创建'
  if (state === 'review') return '待人工复核'
  if (state === 'modify-pending') return '待同步子件'
  if (deniedU9Rows.has(row.key)) return '无检查权限'
  if (state === 'failed') return '检查失败'
  return canEditRow(row.project, row.headerKind) ? (row.releaseStatus === '正式发布' ? '检查同步' : '检查BOM状态') : '未检查'
}

/** 查到该BOM流在"已发布版本"里缺 U9C 正式料号的子件；查不到就按普通失败处理。 */
async function findU9Blockers(projectId: string, kind: BomHeaderKind) {
  const blockers = await listU9SyncBlockers(projectId, props.token).catch(() => [] as U9SyncBlocker[])
  return blockers.filter(item => item.kind === 'Configuration' || item.category === blockerCategoryByKind[kind as VisibleBomKind])
}

/** 提醒用右侧抽屉 + 表格清单展示，不再用弹窗塞一大段文字。 */
function showU9Blockers(blockers: U9SyncBlocker[]) {
  u9BlockerDrawerBlockers.value = blockers
  u9BlockerDrawerOpen.value = true
}

function viewStateFromPreview(preview: Awaited<ReturnType<typeof previewProjectBomU9Sync>>): U9BomViewState {
  if (preview.state === 'ReviewRequired') return 'review'
  if (preview.state === 'HistoricalReadOnly') return 'historical'
  if (preview.state === 'Empty') return 'empty'
  if (preview.state === 'AwaitingApproval') return 'approval-pending'
  if (preview.state === 'UpToDate') return 'synced'
  if (preview.state === 'CreateRequired') return preview.componentCount === 0 ? 'waiting-components' : 'create-pending'
  if (preview.state === 'ModifyRequired' && preview.writePreview) return 'modify-pending'
  throw new Error('未取得完整的 U9C 核对结果，请刷新重试。')
}

function scheduleVisibleU9Check() {
  if (disposed || props.active === false) return
  clearTimeout(visibleU9Timer)
  visibleU9Timer = setTimeout(() => { void refreshU9BomStates(true) }, 150)
}

async function refreshU9BomStates(viewportOnly = false) {
  if (disposed || props.active === false || document.hidden) return
  if (checkingU9) { rescanU9 ||= viewportOnly; return }
  const viewport = overviewRoot.value?.querySelector('.bom-overview__table-wrap')?.getBoundingClientRect()
  const visibleKeys = new Set(viewportOnly && viewport && viewport.width > 0 ? [...overviewRoot.value!.querySelectorAll<HTMLElement>('[data-overview-key]')].filter(element => {
    const rect = element.getBoundingClientRect()
    return rect.height > 0 && rect.bottom > Math.max(0, viewport.top) && rect.top < Math.min(window.innerHeight, viewport.bottom)
  }).map(element => element.dataset.overviewKey) : [])
  const fingerprint = (row: (typeof overviewRows.value)[number]) => JSON.stringify([row.header?.materialCode, row.header?.rowVersion, row.version, row.releasedAt, row.itemCount, row.unresolvedCount])
  const rows = visibleOverviewRows.value.filter(row => isHeaderEligible(row) && row.header?.materialCode && canEditRow(row.project, row.headerKind) && !deniedU9Rows.has(row.key)
    && (!viewportOnly || visibleKeys.has(row.key) && (!checkedU9Rows.has(row.key) || Date.now() - checkedU9Rows.get(row.key)!.at > 30000 || checkedU9Rows.get(row.key)!.fingerprint !== fingerprint(row))))
  if (!rows.length) return
  checkingU9 = true
  const scope = u9Scope
  try {
  const updates: Array<readonly [string, U9BomViewState]> = []
  let cursor = 0
  const check = async () => {
    while (cursor < rows.length && props.active !== false && !document.hidden && scope === u9Scope && !disposed) {
      const row = rows[cursor++]!
      const update = await (async () => {
    try {
      const preview = await previewProjectBomU9Sync(row.project.id, row.headerKind, props.token)
      if (scope !== u9Scope) return
      u9Reasons.value[row.key] = preview.state === 'HistoricalReadOnly' ? preview.message || historicalNotice
        : preview.state === 'ReviewRequired' ? preview.message || '请先核对上次写入结果。' : ''
      u9Blockers.value = { ...u9Blockers.value, [row.key]: [] }
      return [row.key, viewStateFromPreview(preview)] as const
    } catch (error) {
      if (scope !== u9Scope) return
      u9Reasons.value[row.key] = u9Failure(error)
      if (error instanceof Error && 'status' in error && (error.status === 401 || error.status === 403)) {
        deniedU9Rows.add(row.key)
        return [row.key, 'failed'] as const
      }
      if (error instanceof PdmApiError && (!error.status || error.status >= 500)) return [row.key, 'failed'] as const
      const blockers = await findU9Blockers(row.project.id, row.headerKind)
      if (scope !== u9Scope) return
      if (blockers.length) {
        u9Blockers.value = { ...u9Blockers.value, [row.key]: blockers }
        return [row.key, 'blocked'] as const
      }
      return [row.key, 'failed'] as const
    }
      })()
      if (!update || scope !== u9Scope) return
      updates.push(update)
      checkedU9Rows.set(row.key, { at: Date.now(), fingerprint: fingerprint(row) })
    }
  }
  await Promise.all(Array.from({ length: Math.min(3, rows.length) }, check))
  if (scope !== u9Scope) return
  u9BomStates.value = { ...u9BomStates.value, ...Object.fromEntries(updates) }
  } finally { checkingU9 = false; if (rescanU9) { rescanU9 = false; scheduleVisibleU9Check() } }
}

async function syncU9Bom(row: (typeof overviewRows.value)[number]) {
  if (!canEditRow(row.project, row.headerKind) || !isHeaderEligible(row) || !row.header?.materialCode || syncingRowKey.value || deniedU9Rows.has(row.key) || u9BomStates.value[row.key] === 'historical') return
  const scope = u9Scope
  syncingRowKey.value = row.key
  try {
    const preview = await previewProjectBomU9Sync(row.project.id, row.headerKind, props.token)
    if (scope !== u9Scope || disposed) return
    u9Reasons.value[row.key] = ''
    u9Blockers.value = { ...u9Blockers.value, [row.key]: [] }
    if (preview.state === 'HistoricalReadOnly') {
      u9BomStates.value[row.key] = 'historical'
      u9Reasons.value[row.key] = preview.message || historicalNotice
      ElMessage.info(u9Reasons.value[row.key])
      return
    }
    if (preview.state === 'Empty') {
      u9BomStates.value = { ...u9BomStates.value, [row.key]: 'empty' }
      ElMessage.info('当前BOM没有正式子件，无需在U9C创建空BOM')
      return
    }
    if (preview.state === 'UpToDate' || preview.state === 'AwaitingApproval') {
      if (preview.state === 'AwaitingApproval') {
        u9BomStates.value = { ...u9BomStates.value, [row.key]: 'approval-pending' }
        ElMessage.info('U9C A1 BOM档案已创建；当前BOM尚未审核发布，未写入工作区子件')
        return
      }
      u9BomStates.value = { ...u9BomStates.value, [row.key]: 'synced' }
      ElMessage.success('U9C BOM已存在，PLM当前没有需要同步的子件变更')
      return
    }
    const review = preview.state === 'ReviewRequired'
    if (review) {
      u9BomStates.value[row.key] = 'review'
      const reason = preview.message || '请先核对上次写入结果。'
      u9Reasons.value[row.key] = reason
      const title = `U9C BOM 待人工复核 · ${preview.itemCode} / A1`
      const detail = `${reason} 可在「U9C BOM」表头的同步记录中查看回执与明细。`
      try {
        if (!preview.writePreview) {
          await ElMessageBox.alert(detail, title, { type: 'warning', confirmButtonText: '知道了' })
          return
        }
        await ElMessageBox.confirm(detail, title, { type: 'warning', confirmButtonText: '查看预览', cancelButtonText: '取消' })
      } catch { return }
      if (scope !== u9Scope || disposed) return
    }
    if (!preview.writePreview || !review && !['CreateRequired', 'ModifyRequired'].includes(preview.state))
      throw new Error('缺少可核实的同步预览，请刷新后重试。')
    const creating = preview.state === 'CreateRequired' || review && preview.writePreview.operation === 0
    if (!review) u9BomStates.value[row.key] = creating ? 'create-pending' : 'modify-pending'
    const headerOnly = creating && preview.componentCount === 0
    if (headerOnly) {
      u9BomStates.value = { ...u9BomStates.value, [row.key]: 'waiting-components' }
      ElMessage.info('BOM料号已就绪；U9C不接受零子件BOM，BOM审核产生首个正式子件后系统会自动创建A1 BOM，无需二次操作。')
      return
    }
    const operation = creating ? '创建BOM并同步子件' : '同步审核通过的子件'
    const required = preview.writePreview.requiredConfirmation
    try {
      await ElMessageBox.confirm(
        h(U9BomSyncPreview, { itemCode: preview.itemCode, componentCount: preview.componentCount, preview: preview.writePreview }),
        `确认${operation}`,
        { confirmButtonText: '确认同步', cancelButtonText: '取消', customClass: 'u9-bom-sync-confirm' },
      )
    } catch {
      return
    }
    if (scope !== u9Scope || disposed) return
    await executeProjectBomU9Sync(
      row.project.id, row.headerKind, preview.writePreview.requestSha256,
      required, props.token,
    )
    if (scope !== u9Scope || disposed) return
    u9BomStates.value = { ...u9BomStates.value, [row.key]: 'synced' }
    ElMessage.success(`U9C BOM${operation}成功，自动回查通过`)
  } catch (reason) {
    if (scope !== u9Scope || disposed) return
    u9Reasons.value[row.key] = u9Failure(reason)
    if (reason instanceof Error && 'status' in reason && (reason.status === 401 || reason.status === 403)) {
      deniedU9Rows.add(row.key)
      u9BomStates.value = { ...u9BomStates.value, [row.key]: 'failed' }
      ElMessage.error('当前账号没有检查此项目U9C同步状态的权限，请联系项目管理员。')
      return
    }
    const blockers = reason instanceof PdmApiError && (!reason.status || reason.status >= 500) ? [] : await findU9Blockers(row.project.id, row.headerKind)
    if (scope !== u9Scope || disposed) return
    if (blockers.length) {
      u9Blockers.value = { ...u9Blockers.value, [row.key]: blockers }
      u9BomStates.value = { ...u9BomStates.value, [row.key]: 'blocked' }
      showU9Blockers(blockers)
      return
    }
    u9BomStates.value = { ...u9BomStates.value, [row.key]: 'failed' }
    ElMessage.error(u9Reasons.value[row.key])
  } finally {
    syncingRowKey.value = ''
  }
}

function headerCodeText(header?: ProjectBomHeader, eligible = true) {
  if (header?.automaticStatus === 'Paused' && !header.materialCode) return automaticText(header)
  if (!eligible && !header?.materialId) return '不申请'
  if (!header?.materialId) return '待BOM发布'
  if (header.materialCode) return header.materialCode
  if (header.automaticStatus === 'Failed' || header.automaticStatus === 'WaitingRetry') return automaticText(header)
  if (header.applicationStatus === 'Rejected') return '自动处理失败'
  if (header.applicationStatus === 'Approved')
    return header.automaticStatus === 'Running' ? '自动同步中' : '等待料号同步'
  return header.automaticStatus === 'Running' ? '自动处理中' : '待自动处理'
}

function headerCodeTitle(header?: ProjectBomHeader) {
  if (header?.automaticMessage) return header.automaticMessage
  if (!header?.materialId) return '历史项目请先同步 U9C 既有料号，确认无旧料号后才允许发布时新建。'
  if (header.materialCode) return `U9C正式料号：${header.materialCode}`
  const applicant = header.requestedBy ? `触发人：${displayUserName(header.requestedBy)}` : '自动流程触发人待补充'
  const requestedAt = header.requestedAt ? `，申请时间：${formatDate(header.requestedAt)}` : ''
  return `${applicant}${requestedAt}；系统自动分配、同步并回查成功后显示U9C正式料号`
}

async function fetchProjectDetail(project: ProjectSummary): Promise<ProjectDetail> {
  const projectId = project.id
  const permissions = projectCenterPermissions(project, [])
  async function fromModule<T>(module: string, request: Promise<T>): Promise<T> {
    try { return await request }
    catch (reason) { throw new Error(`${module}：${reason instanceof Error ? reason.message : '读取失败'}`) }
  }
  const [standard, nonStandard, electrical, versions, headers, releases] = await Promise.all([
    canAccessBomRows(permissions, 'Standard') ? fromModule('标准件BOM', listBom(projectId, 'Standard', props.token)) : [],
    canAccessBomRows(permissions, 'NonStandard') ? fromModule('非标件BOM', listBom(projectId, 'NonStandard', props.token)) : [],
    canAccessBomRows(permissions, 'Electrical') ? fromModule('电气件BOM', listBom(projectId, 'Electrical', props.token)) : [],
    fromModule('BOM版本', listBomVersions(projectId, props.token)),
    fromModule('BOM表头', listProjectBomHeaders(projectId, props.token)),
    canReadGeneralReleases(permissions) ? fromModule('发布记录', listReleasePackages(projectId, props.token)) : [],
  ])
  return { current: { Standard: standard, NonStandard: nonStandard, Electrical: electrical }, versions, headers, releases }
}

let overviewLoadGeneration = 0
let overviewLoadedAt = 0
async function loadOverview(force = false) {
  const generation = ++overviewLoadGeneration
  if (!props.token || props.active === false) return
  const projectsToLoad = hierarchyProjects.value.filter(project => force || !detailCache.value[project.id])
  if (!projectsToLoad.length) return
  loading.value = true
  error.value = ''
  try {
    let loaded: PromiseSettledResult<ProjectDetail>[]
    let legacy = false
    try {
      const summaries = await readBomHierarchyOverview(props.project.id, props.token)
      const byProject = new Map(summaries.map(item => [item.projectId, item]))
      loaded = projectsToLoad.map(project => {
        const summary = byProject.get(project.id)
        return summary && !summary.error ? { status: 'fulfilled', value: { categories: summary.categories, headers: summary.headers, current: { Standard: [], NonStandard: [], Electrical: [] }, versions: [], releases: [] } }
          : { status: 'rejected', reason: new Error(summary?.error || '当前项目没有BOM内容查看权限。') }
      })
    } catch (cause) {
      if (!(cause instanceof PdmApiError && cause.status === 404)) throw cause
      legacy = true
      loaded = await Promise.allSettled(projectsToLoad.map(project => fetchProjectDetail(project)))
    }
    if (generation !== overviewLoadGeneration) return
    const nextDetails = { ...detailCache.value }
    const nextErrors = { ...detailErrors.value }
    loaded.forEach((result, index) => {
      const project = projectsToLoad[index]
      if (result.status === 'fulfilled') {
        nextDetails[project.id] = result.value
        delete nextErrors[project.id]
      } else {
        delete nextDetails[project.id]
        nextErrors[project.id] = result.reason instanceof Error ? userErrorMessage(result.reason.message) : '读取失败'
      }
    })
    detailCache.value = nextDetails
    detailErrors.value = nextErrors
    overviewLoadedAt = Date.now()
    if (legacy) await refreshU9BomStates()
    else void nextTick().then(scheduleVisibleU9Check)
  } catch (reason) {
    if (generation === overviewLoadGeneration) error.value = reason instanceof Error ? userErrorMessage(reason.message) : 'BOM层级状态加载失败'
  } finally {
    if (generation === overviewLoadGeneration) loading.value = false
  }
}

function refreshOverview() {
  if (applicationBusy.value || syncingRowKey.value) return
  masterResults.value = {}
  void loadOverview(true).then(() => refreshU9BomStates())
}

function formatDate(value?: string) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString('zh-CN', { hour12: false })
}

watch([rootProjectId, () => props.token, () => props.projects.map(project => `${project.id}:${project.effectiveProjectPermissions?.join(',')}`).join('|')], () => {
  expandedProjects.value = {}
  deniedU9Rows.clear()
  checkedU9Rows.clear()
})

watch([rootProjectId, hierarchySignature, () => props.token, () => props.project.id, () => props.project.organizationId], () => {
  applicationScope++
  applyingMaster.value = undefined
  retryingApplicationId.value = ''
  masterResults.value = {}
  loading.value = false
  error.value = ''
  detailCache.value = {}
  detailErrors.value = {}
  void loadOverview(true)
}, { immediate: true })
watch(() => props.active, (active, previous) => {
  if (!active) { clearTimeout(visibleU9Timer); rescanU9 = false }
  if (active && previous === false && (!Object.keys(detailCache.value).length || Date.now() - overviewLoadedAt > 30000)) void loadOverview(true)
  else if (active) scheduleVisibleU9Check()
})
</script>

<template>
  <section ref="overviewRoot" class="bom-overview" aria-label="BOM多级总览">
    <div v-if="error" class="bom-overview__error" role="alert">{{ error }}</div>
    <div v-if="Object.keys(detailErrors).length" class="bom-overview__error" role="alert">部分项目BOM读取失败：{{ hierarchyProjects.filter(project => detailErrors[project.id]).map(project => project.code).join('、') }}。其他项目仍可查看，请刷新重试。</div>
    <div class="bom-overview__generation">
      <span role="status">{{ masterSummary }}</span>
      <button v-if="showBatchApplication" type="button" data-pdm-primary
        :title="isMainProject ? '申请当前主项目及有权限的子项目的一级料号，跳过已有料号和处理中的项目。' : '仅申请当前子项目的一级料号。'"
        :disabled="applicationBusy || !!error || !canApplyBatch" @click="applyMaster()">{{ applyingMaster?.batch ? '正在申请…' : '申请料号' }}</button>
      <button type="button" class="pdm-secondary-action pdm-capsule-action" :aria-label="hasExpandedCategories ? '折叠全部三类BOM' : '展开全部三类BOM'"
        :aria-expanded="hasExpandedCategories" :disabled="expandableRows.length === 0"
        @click="toggleAllCategories">{{ hasExpandedCategories ? '折叠' : '展开' }}</button>
      <button type="button" class="pdm-secondary-action" aria-label="刷新多级BOM" :disabled="applicationBusy || !!syncingRowKey" @click="refreshOverview">刷新</button>
    </div>

    <div class="bom-overview__table-wrap" @scroll.passive="scheduleVisibleU9Check">
      <table data-pdm-column-layout="custom" :data-pdm-min-width="overviewMinWidth"
        :data-pdm-column-minimums="overviewMinimums.join(',')" :style="{ minWidth: overviewMinWidth + 'px' }">
        <thead>
          <tr><th>层级 / BOM</th><th>料号分类</th><th>本级BOM料号</th><th>上级BOM料号</th><th>物料数</th><th>PLM版本</th><th>发布状态</th><th>待处理</th><th>最近发布</th><th>自动流程</th><th>U9C料品</th>
            <th>
              <span class="bom-overview__history-heading">
                U9C BOM
                <button v-if="historyProjects.length" type="button" class="bom-overview__history-trigger"
                  aria-label="查看同步记录" title="查看同步记录" :disabled="!token"
                  @click.stop="loadHistory(historyProjects.find(item => item.id === project.id)?.id ?? historyProjects[0]!.id)">
                  <History :size="14" aria-hidden="true" />
                </button>
              </span>
            </th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in visibleOverviewRows" :key="row.key" :data-overview-key="row.key"
            :class="{ 'is-master-row': row.isMaster, 'is-expandable-row': row.canExpand }"
            :data-bom-type="row.isMaster ? (row.project.parentProjectId ? 'ChildProject' : 'MainProject') : row.kind"
            @click="row.canExpand && toggleProjectRow($event, row.project)">
            <td v-if="detailErrors[row.project.id]" colspan="12" class="bom-overview__project-error" :style="{ paddingLeft: `${row.depth * 18 + 8}px` }">{{ row.project.code }} · {{ row.project.name }}：{{ detailErrors[row.project.id] }}</td>
            <template v-else>
            <td :title="`${row.project.code} · ${row.project.name}`">
              <span class="bom-overview__project" :style="{ paddingLeft: `${row.depth * 18}px` }">
                <BomStructureToggle v-if="row.canExpand"
                  class="bom-overview__toggle" :expanded="isProjectExpanded(row.project)"
                  :aria-label="`${isProjectExpanded(row.project) ? '折叠' : '展开'}${row.project.code}的三类BOM`"
                  @click.stop="toggleProject(row.project)" />
                <i v-if="!row.isMaster">↳</i><strong v-if="row.isMaster">{{ row.project.code }}</strong><span v-if="row.isMaster">{{ row.project.name }} · 项目主BOM</span><button v-else type="button" class="bom-overview__link" :aria-label="`进入${row.project.code}的${row.label}`" :title="`进入${row.project.code}的${row.label}`" @click="emit('openBom', row.project.id, row.kind as VisibleBomKind)">{{ row.label }}</button></span>
            </td>
            <td>{{ headerCategoryLabel(row.project, row.headerKind) }}</td>
            <td>
              <button v-if="row.master?.canApply && detailCache[row.project.id]" type="button" data-pdm-primary
                :aria-label="`为${row.project.code}申请料号`" :title="row.master.title" :disabled="applicationBusy || !!error"
                @click="applyMaster(row.project.id)">{{ applyingMaster && !applyingMaster.batch && applyingMaster.projectId === row.project.id ? '正在申请…' : '申请料号' }}</button>
              <span v-else v-stocked-material.highlight="row.header?.materialCode" :class="row.header?.materialCode ? '' : isHeaderEligible(row) ? 'is-warning' : 'is-muted'"
                :title="row.master?.title ?? (isHeaderEligible(row) ? headerCodeTitle(row.header) : '主项目已有子项目，本级三类BOM不申请料号')">{{ row.master?.label ?? headerCodeText(row.header, isHeaderEligible(row)) }}</span>
            </td>
            <td><span v-stocked-material.highlight="row.parentHeader?.materialCode" :class="row.parentHeader?.materialCode ? '' : row.parentHeader?.materialId ? 'is-warning' : 'is-muted'">{{ row.parentHeader ? row.parentLabel : '—' }}</span></td>
            <td>{{ row.itemCount }}</td>
            <td>{{ row.version }}</td>
            <td><span :class="row.releaseStatus === '正式发布' ? 'is-success' : row.releaseStatus === '未发布' ? 'is-warning' : 'is-muted'">{{ row.releaseStatus }}</span></td>
            <td><span :class="row.unresolvedCount ? 'is-warning' : 'is-success'">{{ row.unresolvedCount ? `${row.unresolvedCount} 项` : '正常' }}</span></td>
            <td :title="formatDate(row.releasedAt)">{{ formatDate(row.releasedAt) }}</td>
            <td :title="row.master?.title ?? (isHeaderEligible(row) ? headerCodeTitle(row.header) : '主项目已有子项目，本级三类BOM不生成料号')">
              <button v-if="(row.master?.canManage ?? canEditRow(row.project, row.headerKind)) && row.header?.canRetryAutomatic" type="button" class="bom-overview__sync is-warning" :disabled="applicationBusy || !!error" :aria-label="`重试 ${row.project.code} ${row.headerKind} 料号自动处理`" @click="retryAutomatic(row.header)">{{ retryingApplicationId === row.header.applicationId ? '正在重试…' : automaticText(row.header) }}</button>
              <span v-else :class="row.header?.materialCode ? 'is-success' : row.header?.applicationId ? 'is-warning' : 'is-muted'">{{ row.master?.flow ?? (!isHeaderEligible(row) && !row.header?.materialId ? '不生成' : automaticText(row.header)) }}</span>
            </td>
            <td :title="row.master?.title ?? headerCodeTitle(row.header)"><span :class="row.header?.materialCode ? 'is-success' : row.header?.materialId ? 'is-warning' : 'is-muted'">{{ !isHeaderEligible(row) && !row.header?.materialId ? '不生成' : row.header?.materialCode ? '已回写' : row.header?.automaticStatus === 'Failed' || row.header?.automaticStatus === 'WaitingRetry' ? '未同步' : row.header?.materialId ? '待同步' : '待生成' }}</span></td>
            <td :title="u9Reasons[row.key]">
              <span v-if="row.header?.materialCode && u9BomStates[row.key] === 'historical'" class="is-muted">{{ u9BomStateText(row) }}</span>
              <button v-else-if="row.header?.materialCode && u9BomStates[row.key] === 'failed'" type="button" class="bom-overview__reason"
                @click="ElMessage.error(u9Reasons[row.key])">{{ u9BomStateText(row) }}<small>{{ u9Reasons[row.key] }}</small></button>
              <button v-else-if="canEditRow(row.project, row.headerKind) && isHeaderEligible(row) && row.header?.materialCode" type="button" class="bom-overview__sync" :class="{ 'is-warning': ['blocked', 'review'].includes(u9BomStates[row.key] ?? '') }" :title="u9BomStates[row.key] === 'review' ? u9Reasons[row.key] : undefined" :disabled="!!syncingRowKey" @click="syncU9Bom(row)">{{ syncingRowKey === row.key ? '检查中…' : u9BomStateText(row) }}</button>
              <span v-else :class="row.header?.materialCode ? 'is-muted' : 'is-warning'">{{ u9BomStateText(row) }}</span>
            </td>
            </template>
          </tr>
          <tr v-if="!loading && overviewRows.length === 0"><td colspan="12" class="bom-overview__empty">当前范围没有可显示的BOM层级状态。</td></tr>
          <tr v-if="loading"><td colspan="12" class="bom-overview__empty">正在加载BOM层级状态…</td></tr>
        </tbody>
      </table>
    </div>
    <el-drawer v-if="historyOpen" :model-value="historyOpen" title="U9C 同步记录" size="min(760px, 96vw)" append-to-body @close="closeHistory">
      <div class="bom-history">
        <div class="pdm-toolbar">
          <span>{{ historyProject?.organizationName || '当前公司' }}</span>
          <el-select :model-value="historyProjectId" filterable aria-label="查看项目" @change="loadHistory">
            <el-option v-for="item in historyProjects" :key="item.id" :label="item.code + ' · ' + item.name" :value="item.id" />
          </el-select>
          <button type="button" class="pdm-secondary-action" :disabled="historyLoading" @click="loadHistory(historyProjectId)">刷新</button>
        </div>
        <p>仅读取 PLM 保存的回执，不会向 U9C 写入数据。待复核的操作请先核对实际数量和行号。</p>
        <p v-if="historyError" role="alert">{{ historyError }}</p>
        <p v-else-if="historyLoading" role="status">正在读取同步回执…</p>
        <p v-else-if="!historyRows.length">当前可见范围暂无同步记录。</p>
        <section v-for="(entry, index) in historyRows" :key="index" class="bom-history__entry">
          <header><strong>{{ entry.kind === 'Configuration' ? 'U9C 设置' : entry.kind === 'Master' ? '主BOM' : categoryLabels[entry.kind] }}</strong>
            <span v-if="entry.itemCode">{{ entry.itemCode }} · {{ entry.version }} · 组织 {{ entry.organization }}</span>
            <span :class="entry.status === 'Verified' ? 'is-success' : 'is-warning'">{{ historyStatus[entry.status] }}</span>
          </header>
          <p v-if="entry.verifiedAt">上次回查 {{ formatDate(entry.verifiedAt) }}</p>
          <p v-if="entry.packageNumbers.length">发布包 {{ entry.packageNumbers.join('、') }}</p>
          <p>{{ entry.message }}</p>
          <details v-for="group in [{ label: '待核对变更', items: entry.pendingChanges }, { label: '上次核实明细', items: entry.managedRows }].filter(g => g.items.length)"
            :key="group.label" :open="group.items === entry.pendingChanges">
            <summary>{{ group.label }}（{{ group.items.length }}）</summary>
            <table><thead><tr><th>项次</th><th>料号</th><th>数量</th><th>单位编码</th></tr></thead>
              <tbody><tr v-for="item in group.items" :key="item.sequence"><td>{{ item.sequence }}</td><td>{{ item.itemCode }}</td>
                <td>{{ item.isDelete ? '删除' : item.quantity }}</td><td>{{ item.unit }}</td></tr></tbody>
            </table>
          </details>
        </section>
      </div>
    </el-drawer>
    <U9SyncBlockerDrawer v-model="u9BlockerDrawerOpen" :blockers="u9BlockerDrawerBlockers" />
  </section>
</template>

<style scoped>
.bom-overview__reason { border:0; padding:0; background:transparent; color:var(--pdm-danger); cursor:help; max-width:100%; font:inherit }
.bom-overview__reason small { display:block; font-size:var(--pdm-font-size-caption); overflow:hidden; text-overflow:ellipsis; white-space:nowrap }
.bom-overview__generation { flex-wrap:wrap }
.bom-overview__history-heading { display: inline-flex; align-items: center; gap: 4px; }
.bom-overview__history-trigger {
  display: inline-grid; place-items: center; inline-size: 22px; block-size: 22px; padding: 0;
  border: 0; border-radius: 50%; background: transparent; color: var(--pdm-muted); cursor: pointer;
}
.bom-overview__history-trigger:hover:not(:disabled) { background: var(--pdm-surface-muted); color: var(--pdm-text); }
.bom-overview__history-trigger:focus-visible { outline: 2px solid var(--pdm-blue); outline-offset: -2px; }
.bom-overview__history-trigger:disabled { opacity: .5; cursor: default; }
.bom-history { font-size: var(--pdm-font-size-body); overflow-wrap: anywhere; }
.bom-history p { margin: 6px 0; color: var(--pdm-text-soft); }
.bom-history .el-select { flex: 1; min-width: 150px; }
.bom-history__entry { padding-block: 12px; border-top: 1px solid var(--pdm-border); }
.bom-history__entry header { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
.bom-history__entry header span:last-child { margin-left: auto; }
.bom-history__entry summary { cursor: pointer; line-height: 28px; }
.bom-history__entry table { width: 100%; border-collapse: collapse; }
.bom-history__entry td, .bom-history__entry th { text-align: center; padding: 6px; border-bottom: 1px solid var(--pdm-border-soft); }
/* 项目层级需要比普通字段更宽；用户手动调整后沿用保存的列宽。 */
.bom-overview__table-wrap table:not(.pdm-columns-resized) > thead > tr > th:first-child { width: 20% !important; }
.bom-overview__project strong { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.bom-overview__table-wrap tr[data-bom-type] { --bom-row-background: var(--pdm-surface); --bom-name-color: var(--pdm-text); }
.bom-overview__table-wrap tr[data-bom-type="MainProject"],
.bom-overview__table-wrap tr[data-bom-type="ChildProject"] { --bom-row-background: var(--pdm-surface-muted); --bom-name-color: var(--pdm-text); }
.bom-overview__table-wrap tr.is-master-row > td,
.bom-overview__table-wrap tr.is-master-row > td span,
.bom-overview__table-wrap tr.is-master-row > td button { color: var(--pdm-text); }
.bom-overview__table-wrap tr[data-bom-type] > td { background: var(--bom-row-background) !important; }
.bom-overview__table-wrap tr.is-expandable-row { cursor: pointer; }
.bom-overview__table-wrap tr.is-expandable-row:hover > td { background: var(--pdm-table-header) !important; }
.bom-overview__table-wrap tr[data-bom-type] .bom-overview__project,
.bom-overview__table-wrap tr[data-bom-type] .bom-overview__project span,
.bom-overview__table-wrap tr[data-bom-type] .bom-overview__link { color: var(--bom-name-color); }
.bom-overview__table-wrap tr.is-master-row > td:first-child { box-shadow: inset 5px 0 0 var(--shell-brand); }
.bom-overview__table-wrap tr.is-master-row > td:last-child { box-shadow: inset -5px 0 0 var(--shell-brand); }
.bom-overview { flex: 1 1 0; min-height: 0 !important; overflow: hidden; }
.bom-overview__table-wrap table { table-layout: auto !important; }
.bom-overview__table-wrap tr,.bom-overview__table-wrap th,.bom-overview__table-wrap td { box-sizing: border-box; height: 30px !important; min-height: 30px !important; max-height: 30px !important; white-space: nowrap; }
.bom-overview__table-wrap td:first-child { overflow: visible; }
.bom-overview__project { width: max-content; white-space: nowrap; }
.bom-overview__project span { flex: 0 0 auto; }
.bom-overview__link { flex: 0 0 auto; }
.bom-overview__toggle{display:inline-flex;flex:0 0 16px;width:var(--pdm-symbol-small);height:var(--pdm-symbol-small);align-items:center;justify-content:center;padding:0;border:0;background:transparent; color:var(--pdm-text);font:inherit;cursor:pointer}.bom-overview__toggle:focus-visible{outline:2px solid var(--pdm-blue);outline-offset:1px}
.bom-overview__link{min-width:0;overflow:hidden;padding:0;border:0;background:transparent; color:var(--pdm-text);font:inherit;text-overflow:ellipsis;white-space:nowrap;cursor:pointer}.bom-overview__link:hover{text-decoration:underline}.bom-overview__link:focus-visible{outline:2px solid var(--pdm-blue);outline-offset:2px}
.bom-overview__project-error{color:var(--pdm-danger)}
.bom-overview{display:flex;min-height:560px;min-width:0;flex-direction:column;padding:0;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface)}.bom-overview__error{margin:10px;padding:8px 10px;border-radius:5px;background:var(--pdm-danger-soft);color:var(--pdm-danger)}.bom-overview__generation{display:flex;min-height:38px;align-items:center;justify-content:flex-end;gap:10px;padding:5px 8px;border-bottom:1px solid var(--pdm-border);color:var(--pdm-muted)}.bom-overview__table-wrap{min-height:0;flex:1;overflow:auto;border-radius:6px}.bom-overview__table-wrap table{width:100%;table-layout:fixed;border-collapse:collapse;white-space:nowrap}.bom-overview__table-wrap th,.bom-overview__table-wrap td{overflow:hidden;padding:8px;border-bottom:1px solid var(--pdm-border);text-align:left;text-overflow:ellipsis}.bom-overview__table-wrap th{position:sticky;top:0;z-index:1;background:var(--pdm-table-header)}.bom-overview__table-wrap th:nth-child(1){width:205px}.bom-overview__table-wrap th:nth-child(2){width:85px}.bom-overview__table-wrap th:nth-child(3),.bom-overview__table-wrap th:nth-child(4){width:112px}.bom-overview__table-wrap th:nth-child(5){width:58px}.bom-overview__table-wrap th:nth-child(6){width:80px}.bom-overview__table-wrap th:nth-child(7){width:82px}.bom-overview__table-wrap th:nth-child(8){width:68px}.bom-overview__table-wrap th:nth-child(9){width:118px}.bom-overview__table-wrap th:nth-child(10){width:145px}.bom-overview__table-wrap th:nth-child(11){width:72px}.bom-overview__table-wrap th:nth-child(12){width:92px}.bom-overview__table-wrap tr.is-master-row td{background:var(--pdm-table-header);font-weight:600}.bom-overview__project{display:flex;min-width:0;align-items:center;gap:6px}.bom-overview__project i{color:var(--pdm-muted);font-style:normal}.bom-overview__project strong{flex:0 1 auto}.bom-overview__project span{overflow:hidden;color:var(--pdm-muted);text-overflow:ellipsis}.bom-overview__sync{border:0;background:transparent; color:var(--pdm-text);cursor:pointer;font:inherit}.bom-overview__sync:disabled{cursor:wait;opacity:.6}.is-warning{color:var(--pdm-orange)}.is-success{color:var(--pdm-green)}.is-muted{color:var(--pdm-muted)}.bom-overview__empty{padding:24px;text-align:center;color:var(--pdm-muted)}
.bom-overview__table-wrap tbody td { padding-top:0; padding-bottom:0; }
</style>
