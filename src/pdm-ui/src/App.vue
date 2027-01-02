<script setup lang="ts">
import { getPending, checkMaterials, type MaterialPendingLine, type ProjectMaterials } from './unreleasedMaterials'
import { compareProjectsDescending } from './projectOrder'
import { readPlmStorage } from './plmStorage'
import { documentVersionSummary } from './drawingRevision'
import { drawingReviewTreeBadges } from './drawingReviewLabels'
import { executeDrawingReviewBatch } from './drawingReviewBatch'
import { clearGlobalStatus, ElMessage } from './statusMessage'
import { ElMessageBox, ElNotification } from 'element-plus'
import { computed, defineAsyncComponent, h, nextTick, type Component, onBeforeUnmount, onMounted, provide, ref, shallowRef, watch } from 'vue'
import AppHeader from './components/AppHeader.vue'
import QuickCommand from './components/QuickCommand.vue'
import DocumentTree from './components/DocumentTree.vue'
import { resetDocumentThumbnails } from './documentThumbnails'
import ReleaseDrawingWorkspace from './components/ReleaseDrawingWorkspace.vue'
import PreviewMarkupTools from './components/PreviewMarkupTools.vue'
import LoginView from './components/LoginView.vue'
import { pagePreferenceScopeKey, readPagePreference, writePagePreference } from './pagePreference'
import { refreshTablePreferences } from './plmTablePreferences'
import { clientVersionEvent, legacyClientVersionEvent } from './plmProtocol'
import { refreshMaterialStockPlans, setMaterialStockContext } from './materialStockPlans'
import { listEditLocks, listMaterialStockPlans, listReleaseDrawingReviews, requestJson } from './api'
import type { ProjectTab } from './components/ProjectWorkspaceHeader.vue'
import SideNav from './components/SideNav.vue'
import SystemVersionInfo from './components/SystemVersionInfo.vue'
import { canViewNavigation, designToolsPermission, type NavigationKey } from './navigationAccess'
import { currentMaterialSyncTasks } from './materialWorkflow'
import SquareLoader from './components/SquareLoader.vue'
import WorkspaceExplorerBar from './components/WorkspaceExplorerBar.vue'
import U9SyncBlockerDrawer from './components/U9SyncBlockerDrawer.vue'
import { postDesktopMessage } from './api'
import type { U9SyncBlocker } from './api'
import { usePdmWorkspace } from './composables/usePdmWorkspace'
import { useWorkHoursReminder } from './composables/useWorkHoursReminder'
import { assignedTaskForNotification, oplResponseIssueId, releaseDrawingReworkDocumentId } from './taskNotifications'
import { inboxCounts, projectTaskInbox, type TaskViewMode } from './taskInbox'
import { canAccessBomRows, canApproveReleaseNode, canPerformProjectOperation, canViewProjectTab, projectCenterAccessKey, projectCenterPermissions } from './projectCenterAccess'
import { findComponentBomMatches, type ComponentBomMatch } from './previewComponent'
import type { AddDrawingReviewMarkupInput, DocumentNode, DrawingReviewBatchEntry, DrawingReviewDecision, DrawingReviewPackage, DrawingReviewTarget, EditLockSummary, MyApprovalTask, PublishedElectricalDrawings, UserNotification, WorkspaceLocalFileState, WorkspaceLocalStateSnapshot } from './types'
import { useDirectoryDisplayName, userDisplayNameKey } from './userDisplay'
import { applyPdmTheme, isPdmTheme, watchPdmSystemTheme, type PdmTheme } from './themes'

async function confirmWorkspaceReload() {
  const confirmed = await ElMessageBox.confirm(
    '重新加载会丢失所有页面中未保存的修改。请先保存其他编辑，再重新加载。',
    '重新加载页面',
    { confirmButtonText: '重新加载', cancelButtonText: '取消', type: 'warning' },
  ).then(() => true, () => false)
  if (confirmed) window.location.reload()
}

function workspacePanel<T extends Component>(title: string, load: () => Promise<{ default: T }>): T {
  // Vite 会记住已插入的样式链接。样式失败后直接再次导入可能渲染出缺少样式的界面。
  let styleError: Error | undefined
  return defineAsyncComponent<T>({
    loader: () => styleError ? Promise.reject(styleError) : load(),
    timeout: 20_000,
    loadingComponent: () => h('span', { role: 'status' }, `正在加载${title}…`),
    onError(error, retry, fail, attempts) {
      if (/Unable to preload CSS/i.test(error.message)) styleError = error
      if (attempts === 1 && !styleError) window.setTimeout(retry, 500)
      else fail()
    },
    errorComponent: {
      inheritAttrs: false,
      setup: () => () => h('section', { class: 'pdm-panel pdm-workspace-state is-error', role: 'alert' }, [
        h('strong', `${title}加载失败`),
        h('p', window.chrome?.webview
          ? '请检查网络后重新加载。如界面已更新，请保存其他编辑，从托盘退出并重新打开客户端。'
          : '网络可能暂时中断，或界面版本已更新。请检查连接，保存其他编辑后重新加载。'),
        h('div', { class: 'pdm-state-actions' }, [
          h('button', { type: 'button', class: 'pdm-primary-action', onClick: confirmWorkspaceReload }, '重新加载页面'),
        ]),
      ]),
    },
  })
}

// 人员拼音索引、图纸审核和项目头部在对应工作区打开后加载。
const AuditLog = workspacePanel('项目记录', () => import('./components/AuditLog.vue'))
const DrawingReviewPanel = workspacePanel('图纸审核', () => import('./components/DrawingReviewPanel.vue'))
const ReleaseDrawingReviewPanel = workspacePanel('发布审核', () => import('./components/ReleaseDrawingReviewPanel.vue'))
const ProjectWorkspaceHeader = workspacePanel('项目中心', () => import('./components/ProjectWorkspaceHeader.vue'))
const BomManager = workspacePanel('BOM 维护', () => import('./components/BomManager.vue'))
const ProjectFileLibrary = defineAsyncComponent(() => import('./components/ProjectFileLibrary.vue'))
const ProjectGallery = defineAsyncComponent(() => import('./components/ProjectGallery.vue'))
const QualityManager = defineAsyncComponent(() => import('./components/QualityManager.vue'))
const ProjectInformation = defineAsyncComponent(() => import('./components/ProjectInformation.vue'))
const MaterialManagement = defineAsyncComponent(() => import('./components/MaterialManagement.vue'))
const StandardLibrary = defineAsyncComponent(() => import('./components/StandardLibrary.vue'))
const StockedMaterials = defineAsyncComponent(() => import('./components/StockedMaterials.vue'))
const StandardStructureLibrary = defineAsyncComponent(() => import('./components/StandardStructureLibrary.vue'))
const ElectricalApprovalTask = defineAsyncComponent(() => import('./components/ElectricalApprovalTask.vue'))
const AssignedBomRelease = defineAsyncComponent(() => import('./components/AssignedBomRelease.vue'))
const MyTasks = defineAsyncComponent(() => import('./components/MyTasks.vue'))
const PreviewWorkspace = defineAsyncComponent(() => import('./components/PreviewWorkspace.vue'))
const ProgramTemplateLibrary = defineAsyncComponent(() => import('./components/ProgramTemplateLibrary.vue'))
const ProjectManager = defineAsyncComponent(() => import('./components/ProjectManager.vue'))
const ProjectApplications = defineAsyncComponent(() => import('./components/ProjectApplications.vue'))
const WorkHoursManager = defineAsyncComponent(() => import('./components/WorkHoursManager.vue'))
const ProjectWorkbench = defineAsyncComponent(() => import('./components/ProjectWorkbench.vue'))
const ProjectReportPage = defineAsyncComponent(() => import('./components/ProjectReportWorkspace.vue'))
const ProjectCalendar = defineAsyncComponent(() => import('./components/ProjectCalendar.vue'))
const ProjectPlanManager = defineAsyncComponent(() => import('./components/ProjectPlanManager.vue'))
const ProjectBudgetManager = defineAsyncComponent(() => import('./components/ProjectBudgetManager.vue'))
const ExpenseRequests = defineAsyncComponent(() => import('./components/ExpenseRequests.vue'))
const ProjectBonusManager = defineAsyncComponent(() => import('./components/ProjectBonusManager.vue'))
const ProjectOplManager = defineAsyncComponent(() => import('./components/ProjectOplManager.vue'))
const ProcurementTracking = defineAsyncComponent(() => import('./components/ProcurementTracking.vue'))
const WorkshopLayout = defineAsyncComponent(() => import('./components/WorkshopLayout.vue'))
const ProductionWorkbench = defineAsyncComponent(() => import('./components/ProductionWorkbench.vue'))
const SparePartWorkbench = defineAsyncComponent(() => import('./components/SparePartWorkbench.vue'))
const PurchaseAnalysis = defineAsyncComponent(() => import('./components/PurchaseAnalysis.vue'))
const AiAssistant = defineAsyncComponent(() => import('./components/AiAssistant.vue'))
const DesignTools = defineAsyncComponent(() => import('./components/DesignTools.vue'))
const QualityReviewWorkbench = defineAsyncComponent(() => import('./components/QualityReviewWorkbench.vue'))
const ProjectRetrospective = defineAsyncComponent(() => import('./components/ProjectRetrospective.vue'))
const NotificationPopup = defineAsyncComponent(() => import('./components/NotificationPopup.vue'))
const SystemManagement = defineAsyncComponent(() => import('./components/SystemManagement.vue'))
const WorkbenchHome = defineAsyncComponent(() => import('./components/WorkbenchHome.vue'))

const workspace = usePdmWorkspace()
provide('historicalDetailCompany', computed(() =>
  ['bom.history-detail.sync', 'material.view', 'project.view', 'project.content.view'].every(code => workspace.hasPermission(code))
    ? workspace.activeCompanyId.value : ''))
provide('historicalBomCompany', computed(() =>
  ['material.bom-history.sync', 'material.view', 'project.view', 'project.content.view', 'bom.edit'].every(code => workspace.hasPermission(code))
    ? workspace.activeCompanyId.value : ''))
const notificationPopupItems = workspace.notificationPopups.messages
const workHoursSettingsRevision = ref(0)
const systemManagement = ref<{ canLeave(): boolean }>()
const workHoursReminder = useWorkHoursReminder(() => ({
  token: workspace.authenticated.value ? workspace.getAccessToken() : '',
  companyId: workspace.activeCompanyId.value,
  username: workspace.currentUsername.value,
}))
const currentProjectCenterPermissions = computed(() => projectCenterPermissions(workspace.project.value, workspace.currentPermissions.value))
provide(projectCenterAccessKey, currentProjectCenterPermissions)
watch([workspace.currentUsername, workspace.activeCompanyId, () => workspace.project.value.id], resetDocumentThumbnails, { flush: 'sync' })
const retrospectiveProject = computed(() => {
  const current = workspace.project.value
  const rootId = current.rootProjectId ?? current.parentProjectId
  if (rootId && rootId !== current.id) {
    return workspace.projects.value.find(project => project.id === rootId && !project.parentProjectId)
  }
  return current.parentProjectId ? undefined : current
})
const canViewTab = (tab: string) => workspace.hasPermission('project.view') && (tab === 'summary'
  ? workspace.project.value.canReadContent && !!retrospectiveProject.value?.canReadContent && canViewProjectTab(retrospectiveProject.value.effectiveProjectPermissions ?? [], tab)
  : canViewProjectTab(currentProjectCenterPermissions.value, tab))
const canProjectOperation = (action: string) => canPerformProjectOperation(currentProjectCenterPermissions.value, action)
const canResetProjectContent = computed(() => canProjectOperation('write') && currentProjectCenterPermissions.value.includes('project.content.reset'))
const canRestoreDocumentVersion = computed(() => {
  const project = workspace.project.value
  const documentId = workspace.selectedNode.value.documentId
  const ownerId = documentId && workspace.managedDocuments.value.find(document => document.id === documentId)?.projectId
  const owner = ownerId && ownerId !== project.id ? workspace.projects.value.find(item => item.id === ownerId) : project
  if (!owner?.canReadContent) return false
  const permissions = projectCenterPermissions(owner, workspace.currentPermissions.value)
  return canPerformProjectOperation(permissions, 'write') && (permissions.includes('document.restore')
    || (owner.permissionSchemaVersion ?? 0) < 2 && workspace.hasPermission('document.edit'))
})
const releasePreviewIssues = ref<Record<string, boolean>>({})
watch(() => workspace.currentUsername.value, () => { releasePreviewIssues.value = {} })
async function refreshCurrentBom() {
  if (!workspace.project.value.id) return
  try {
    if (await workspace.refreshCurrentBom()) ElMessage.success('当前BOM已刷新')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'BOM刷新失败，请重试。')
  }
}
const displayUserName = useDirectoryDisplayName(() => workspace.users.value === workspace.organizationDirectory.value.users
  ? workspace.users.value : [...workspace.users.value, ...workspace.organizationDirectory.value.users])
provide('historicalBomExportContext', computed(() => ({
  company: workspace.activeCompanyName.value || workspace.accessibleCompanies.value.find(c => c.id === workspace.activeCompanyId.value)?.name || '当前公司',
  exportedBy: displayUserName(workspace.currentUsername.value),
})))
provide(userDisplayNameKey, (username, emptyText) => {
  const name = displayUserName(username, emptyText)
  if (name === '姓名待补充' && username?.trim() && username.trim().toLowerCase() === workspace.currentUsername.value.toLowerCase())
    return workspace.currentUser.value || name
  return name
})
type NavKey = NavigationKey
type ActiveView = NavKey | 'workspace'
const commandItems = computed(() => [
  ...(workspace.hasPermission('project.view') ? workspace.projects.value.map(p => ({ id: p.id, code: p.code, isMainProject: !p.parentProjectId, label: p.code + ' · ' + p.name, kind: '项目', detail: p.customerName || '' })) : []),
  ...(canViewTab('documents') ? workspace.managedDocuments.value.map(d => ({ id: d.id, label: d.drawingNumber + ' · ' + d.name, kind: '图档', detail: '当前项目' })) : []),
  ...(canViewTab('release') ? workspace.releasePackages.value.map(p => ({ id: p.id, label: p.number, kind: '发布包', detail: p.state })) : []),
])
async function chooseCommand(item: { id: string; kind: string }) {
  if (item.kind === '项目') await openManagedProject(item.id)
  else if (item.kind === '发布包') await openReleasePackage(workspace.project.value.id, item.id)
  else if (item.kind === '图档' && canViewTab('documents')) {
    await openProjectTab('documents')
    if (projectTab.value === 'documents' && workspace.selectDocument(item.id)) activeView.value = 'workspace'
  }
}
const defaultView: NavKey = 'tasks'
const activeView = ref<ActiveView>(defaultView)
const projectNavigationTabs = [
  { key: 'project-workbench', label: '项目明细' },
  { key: 'project-calendar', label: '项目日历' },
  { key: 'projects', label: '立项信息' },
  { key: 'project-applications', label: '立项申请' },
] satisfies Array<{ key: NavKey; label: string }>
const standardNavigationTabs = computed(() => [
  { key: 'standard-library' as const, label: '标准物料' },
  { key: 'standard-structure' as const, label: '标准结构' },
  { key: 'stocked-materials' as const, label: '常备件' },
].filter(tab => canNavigate(tab.key)))
const lastProjectNavigation = ref<NavKey>('project-workbench')
const requestedApplicationId = ref('')
const expenseApprovalProjectId = ref('')
const bonusApprovalProjectId = ref('')
const expenseApprovalRequestId = ref('')
const lastStandardNavigation = ref<NavKey>('standard-library')
const activeNavigationTabs = computed(() => {
  if (projectNavigationTabs.some(tab => tab.key === activeView.value)) return projectNavigationTabs.filter(tab => canNavigate(tab.key))
  if (standardNavigationTabs.value.some(tab => tab.key === activeView.value)) return standardNavigationTabs.value
  return []
})
const activeNav = computed<NavKey>(() => {
  if (activeView.value === 'workspace') return 'project-center'
  if (projectNavigationTabs.some(tab => tab.key === activeView.value)) return 'project-workbench'
  if (standardNavigationTabs.value.some(tab => tab.key === activeView.value)) return 'standard-library'
  return activeView.value
})
const desktopAvailable = Boolean(window.chrome?.webview)
const workspaceLocalSnapshot = ref<WorkspaceLocalStateSnapshot>()
const workspaceLocalRefreshing = ref(false)
const workspaceLocalStates = computed<Record<string, WorkspaceLocalFileState>>(() => Object.fromEntries((workspaceLocalSnapshot.value?.items ?? []).map(item => [item.documentId, item])))
const selectedWorkspaceLocalState = computed(() => workspace.selectedNode.value.documentId ? workspaceLocalStates.value[workspace.selectedNode.value.documentId] : undefined)
const canNavigate = (key: ActiveView) => canViewNavigation(key, workspace.hasPermission)
const canManageSystem = computed(() => canNavigate('admin'))
const visibleNavigationKeys = computed(() => {
  const keys: NavKey[] = ['project-center', 'ai-assistant', 'design-tools', 'quality-review', 'work-hours', 'tasks', 'workshop-layout', 'production-drawings', 'production-external', 'spare-parts', 'project-reports', 'purchase-analysis', 'standard-library', 'program-templates', 'materials', 'admin']
  return [...(projectNavigationTabs.some(tab => canNavigate(tab.key)) ? ['project-workbench'] : []), ...keys.filter(canNavigate)]
})
const requestedPlanTaskId = ref<string>()
const requestedPlanBaseline = ref<{ projectId: string; planId: string }>()
const requestedPlanTodo = ref<import('./taskNotifications').PlanTodoItem>()
async function openPlanTodo(item: import('./taskNotifications').PlanTodoItem) {
  if (await openManagedProject(item.projectId, 'project-plan', 'single')) {
    messageDrawerOpen.value = false
    requestedPlanTaskId.value = undefined
    requestedPlanTodo.value = item
  } else void workspace.refreshPlanTodos()
}
const showSingleProjectPlan = ref(false)
const requestedOplIssueId = ref<string>()
const projectTab = ref<ProjectTab>('overview')
const requestedFormArchive = ref<{ projectId: string; folderId: string; fileId: string }>()
const requestedProjectFolder = shallowRef<{ projectId: string; folderId: string } | PublishedElectricalDrawings>()
const canOpenGalleryFolder = computed(() => canViewTab('files') && currentProjectCenterPermissions.value.includes('project.file.view'))
function openGalleryFolder(folderId: string) {
  const projectId = workspace.project.value.id
  if (!projectId || !canOpenGalleryFolder.value) return
  requestedProjectFolder.value = { projectId, folderId }
  void openProjectTab('files')
}
function openFormArchive(folderId: string, fileId: string) {
  const projectId = workspace.project.value?.id
  if (!projectId) return
  requestedFormArchive.value = { projectId, folderId, fileId }
  void openProjectTab('files')
}
async function openPublishedDrawings(drawings: PublishedElectricalDrawings) {
  if (drawings.projectId !== workspace.project.value.id || projectTab.value !== 'release' || !canOpenGalleryFolder.value) return
  requestedProjectFolder.value = drawings
  if (!await openProjectTab('files') && requestedProjectFolder.value === drawings) requestedProjectFolder.value = undefined
}
async function openQualityIssue(projectId: string, issueId: string) {
  if (await openManagedProject(projectId, 'opl')) requestedOplIssueId.value = issueId
}
const qualityThemesOpen = ref(false)
const qualityThemeRevision = ref(0)
const canOpenCompanyReview = computed(() => workspace.hasPermission('quality.review.view'))
function openCompanyReview() { if (canOpenCompanyReview.value) qualityThemesOpen.value = true }
watch([activeView, projectTab, () => workspace.project.value.id], clearGlobalStatus, { flush: 'sync' })
const mountedBomProjectId = ref('')
const mountedInformationProjectId = ref('')
const informationPanel = ref<{ refresh: () => Promise<void>; refreshIfStale: () => Promise<void> } | null>(null)
const projectTabPending = ref(false)
let projectTabNavigationSequence = 0
const mountedDocumentsProjectId = ref('')
const materialRequestedTab = ref('materials')
const requestedProgramTemplateId = ref('')
// 默认展开审核栏，与网页端/客户端保持一致；用户手动折叠后按用户选择。
const drawingReviewPanelCollapsed = ref(false)
const drawingReviewPackageId = ref('')
const requestedReleasePackageId = ref('')
const requestedValidationPlanProjectId = ref('')
const requestedQualityAcceptance = ref(false)
const requestedQualitySection = ref('quality')
const requestedBomKind = ref<'Overview' | 'Source' | 'WearPart' | 'Release' | import('./types').BomKind>()
const requestedComponentBom = shallowRef<{ projectId: string; matches: ComponentBomMatch[] }>()
const canLocateComponentBom = computed(() => workspace.project.value.canReadContent && canViewTab('bom')
  && (canAccessBomRows(currentProjectCenterPermissions.value, 'Standard') || canAccessBomRows(currentProjectCenterPermissions.value, 'Electrical')))
const assignedBomRelease = ref<MyApprovalTask>()
const assignedReleaseOnly = ref(false)
const projectAssignedBomRelease = computed(() => projectTab.value === 'release'
  && assignedBomRelease.value?.projectId === workspace.project.value.id ? assignedBomRelease.value : undefined)
const productionArea = ref<'self' | 'external'>('self')
watch(activeView, view => {
  if (view === 'production-drawings' || view === 'production-external')
    productionArea.value = view === 'production-external' ? 'external' : 'self'
}, { immediate: true })
const productionActive = computed(() => activeView.value === 'production-drawings' || activeView.value === 'production-external')
const visitedViews = ref(new Set<ActiveView>())
// 这些页面自行按当前账号读取数据，不依赖项目工作区的全局初始化。
const independentViews = new Set<ActiveView>(['project-reports', 'design-tools', 'ai-assistant', 'purchase-analysis', 'quality-review', 'workshop-layout', 'spare-parts', 'work-hours', 'standard-library', 'stocked-materials', 'program-templates', 'production-drawings', 'production-external'])
const activePageReady = computed(() => workspace.ready.value || (workspace.authenticated.value
  && (activeView.value === 'workspace' && !!assignedBomRelease.value || independentViews.has(activeView.value) && canNavigate(activeView.value))))
watch(activeView, (view, previous) => {
  workspace.setProjectPageActive(view === 'workspace' && !assignedReleaseOnly.value)
  if (view === 'workspace' && !assignedReleaseOnly.value && previous !== view && workspace.ready.value && !bomHasUnsavedChanges.value)
    void workspace.ensureProjectTab(projectTab.value).then(() => projectTab.value === 'information' ? informationPanel.value?.refreshIfStale() : undefined).catch(cause => console.error('页面恢复读取失败', cause))
}, { immediate: true })
watch(() => workspace.project.value.id, (id, previous) => {
  if (id !== previous) { mountedBomProjectId.value = ''; mountedDocumentsProjectId.value = ''; mountedInformationProjectId.value = '' }
}, { flush: 'sync' })
const navigationContextKey = computed(() => JSON.stringify([workspace.currentUsername.value, workspace.activeCompanyId.value]))
watch([navigationContextKey, canOpenCompanyReview], () => { qualityThemesOpen.value = false })
watch([workspace.authenticated, workspace.ready, navigationContextKey], ([authenticated, ready, context], previous) => {
  if (!authenticated || previous?.[2] !== context) setMaterialStockContext(authenticated ? context : '')
  if (authenticated && ready) void refreshMaterialStockPlans(() => listMaterialStockPlans(workspace.getAccessToken()))
}, { immediate: true })
const stockPlanRefreshTimer = window.setInterval(() => {
  if (workspace.authenticated.value && workspace.ready.value) void refreshMaterialStockPlans(() => listMaterialStockPlans(workspace.getAccessToken()))
}, 5 * 60 * 1000)
onBeforeUnmount(() => window.clearInterval(stockPlanRefreshTimer))
provide(pagePreferenceScopeKey, navigationContextKey)
watch([activeView, projectTab, workspace.ready, () => workspace.project.value?.id], () => {
  if (workspace.authenticated.value && workspace.ready.value) void refreshTablePreferences(30_000)
})
watch([activeView, workspace.ready, workspace.authenticated, navigationContextKey], ([view, ready, authenticated, context], previous) => {
  if (!authenticated || previous && previous[3] !== context) {
    visitedViews.value = new Set()
    materialRequestedTab.value = 'materials'
    requestedProgramTemplateId.value = ''
    lastProjectNavigation.value = 'project-workbench'
    lastStandardNavigation.value = 'standard-library'
  }
  if (authenticated && (ready || independentViews.has(view) && canNavigate(view))) {
    visitedViews.value.add(view)
    if (projectNavigationTabs.some(tab => tab.key === view)) lastProjectNavigation.value = view as NavKey
    if (standardNavigationTabs.value.some(tab => tab.key === view)) lastStandardNavigation.value = view as NavKey
  }
}, { immediate: true, flush: 'sync' })
// 记录BOM面板当前视图，用于让顶部“BOM / 发布”页签与实际内容保持一致。
const activeBomKind = ref<string>()
const UnreleasedMaterials = defineAsyncComponent(() => import('./components/UnreleasedMaterials.vue'))
const pendingMaterials = shallowRef<ProjectMaterials>()
const pendingDetails = ref(false)
const pendingFilterRequest = shallowRef<{ projectId: string; kind: string; key?: string }>()
let pendingLoad = 0
async function refreshMaterials(explicit = false) {
  const request = ++pendingLoad
  const project = workspace.project.value
  const token = workspace.getAccessToken()
  if (!token || !project.id || !canViewTab('bom') || !project.canReadContent) {
    pendingMaterials.value = undefined
    return
  }
  try {
    const view = await getPending(project.id, token)
    if (request === pendingLoad && project.id === workspace.project.value.id && token === workspace.getAccessToken()) {
      pendingMaterials.value = view
      if (explicit) void workspace.refreshPlanTodos()
      return view
    }
  } catch {
    if (request === pendingLoad) {
      pendingMaterials.value = undefined
      if (explicit) ElMessage.warning('待发布物料读取失败，请核对项目权限后重试。')
    }
  }
}
watch([navigationContextKey, () => workspace.project.value.id, () => canViewTab('bom')], () => {
  ++pendingLoad
  pendingMaterials.value = pendingFilterRequest.value = undefined
  pendingDetails.value = false
}, { flush: 'sync' })
watch([activeView, navigationContextKey, workspace.ready, () => workspace.project.value.id, () => canViewTab('bom'),
  workspace.standardBom, workspace.nonStandardBom, workspace.electricalBom, workspace.releasePackages, workspace.bomVersions],
(_, __, invalidate) => {
  if (activeView.value !== 'workspace' || !workspace.ready.value || !canViewTab('bom')) return
  const timer = window.setTimeout(() => { void refreshMaterials() }, 220)
  invalidate(() => window.clearTimeout(timer))
}, { immediate: true })
async function locateMaterial(projectId: string, line?: MaterialPendingLine) {
  pendingDetails.value = false
  if (!(await openManagedProject(projectId, 'bom'))) return
  const token = workspace.getAccessToken()
  const context = navigationContextKey.value
  const current = await getPending(projectId, token).catch(() => undefined)
  if (context !== navigationContextKey.value || projectId !== workspace.project.value.id || projectTab.value !== 'bom') return
  if (!current) { ElMessage.warning('读取待发布清单失败，请刷新后重试。'); return }
  pendingMaterials.value = current
  const target = line ? current.rows.find(r => r.key === line.key) : current.rows[0]
  if (!target) { ElMessage.info('待发布物料已处理或状态已变化。'); return }
  pendingFilterRequest.value = { projectId, kind: target.kind, key: line?.key }
  if (!line && new Set(current.rows.map(r => r.kind)).size > 1) pendingDetails.value = true
}
// 三类BOM明细编辑权限按专业拆分（标准件/非标件→机械权限，电气→电气权限），可在角色权限设置中配置。
const bomEditable = computed(() => activeBomKind.value === 'Electrical'
  ? workspace.project.value.effectiveProjectPermissions?.includes('bom.electrical.edit') === true
  : workspace.project.value.effectiveProjectPermissions?.includes('bom.mechanical.edit') === true)
const restoreNote = ref('从历史版本恢复生成新的工作版本')
const bomHasUnsavedChanges = ref(false)
const projectTabRefreshVersion = ref(0)
const projectCenterOpening = ref(false)
let projectCenterOpenSequence = 0
const switchingProjectId = ref('')
const projectTabMemoryKey = 'upton-plm-project-tabs'
const projectCenterMemoryKey = 'upton-plm-project-center'
const activeNavigationMemoryKey = 'upton-plm-active-navigation'
const sidebarCollapsedMemoryKey = 'upton-plm-sidebar-collapsed'
const sidebarCollapsed = ref(readPlmStorage(window.localStorage, sidebarCollapsedMemoryKey) === 'true')
type SystemReleaseHistoryEntry = {
  Version?: string
  ReleasedAt?: string
  ReleaseNote?: string
  DesktopVersion?: string
  SolidWorksAddinVersion?: string
}

const desktopUiVersion = desktopAvailable ? new URLSearchParams(window.location.search).get('configuration')?.trim() ?? '' : ''
const productVersion = ref('')
let uiVersionTimer: number | undefined
let notifiedUiVersion = ''
const productReleasedAt = ref('')
const productReleaseNote = ref('')
const productReleaseHistory = ref<SystemReleaseHistoryEntry[]>([])
const desktopClientVersion = ref('')
const publishedDesktopVersion = ref('')
const solidWorksAddinVersion = ref('')
const messageDrawerOpen = ref(false)
const electricalTaskId = ref('')
function clearAssignedBomRelease() {
  assignedBomRelease.value = undefined
  assignedReleaseOnly.value = false
}
const electricalTask = computed(() => workspace.myApprovalTasks.value.find(task => (task.electricalApproval || task.assignedKind) && task.id === electricalTaskId.value))
watch([navigationContextKey, workspace.authenticated], () => { electricalTaskId.value = ''; clearAssignedBomRelease() })
watch(activeView, view => { if (view !== 'workspace') clearAssignedBomRelease() })
watch(electricalTask, task => {
  if (!task && electricalTaskId.value) {
    electricalTaskId.value = ''
    ElMessage.info('该审批已处理或不再分配给你。')
  }
})
async function finishElectricalApproval(invalid = false, message?: string) {
  electricalTaskId.value = ''
  if (invalid) ElMessage.info('该审批已处理或不再分配给你，请查看最新待办。')
  else ElMessage.success(message || '审批已保存。')
  await workspace.loadMyApprovalTasks()
}
async function finishAssignedBomRelease(invalid = false, message?: string) {
  const task = assignedBomRelease.value
  const scopedOnly = assignedReleaseOnly.value
  const user = workspace.currentUsername.value
  const company = workspace.activeCompanyId.value
  clearAssignedBomRelease()
  if ((scopedOnly || invalid) && canNavigate('tasks')) {
    // 返回待办本身会刷新列表，导航清除旧提示后再展示本次办理结果。
    await handleNavigation('tasks')
    if (activeView.value !== 'tasks') return
  } else {
    await workspace.loadMyApprovalTasks()
    if (!invalid && task && activeView.value === 'workspace' && workspace.project.value.id === task.projectId) {
      await openProjectTab('release', undefined, true)
      requestedReleasePackageId.value = task.releasePackageId ?? ''
    }
  }
  if (user !== workspace.currentUsername.value || company !== workspace.activeCompanyId.value) return
  if (invalid) ElMessage.info('该审批已处理或不再分配给你，请查看最新待办。')
  else ElMessage.success(message || '审批已保存。')
}
const savedTheme = readPlmStorage(window.localStorage, 'plm_theme')
const theme = ref<PdmTheme>(isPdmTheme(savedTheme) ? savedTheme : 'g')
const stopSystemThemeWatch = watchPdmSystemTheme(() => theme.value)
const materialApprovalNotices = computed(() => workspace.canReceiveMaterialNotifications.value ? workspace.materialCodeApprovalTasks.value : [])
const taskInbox = computed(() => projectTaskInbox({
  tasks: workspace.myApprovalTasks.value,
  syncTasks: currentMaterialSyncTasks(workspace.materialSyncTasks.value, workspace.materialCodeApprovalTasks.value),
  notifications: workspace.notifications.value,
  stockAlertGroups: workspace.stockAlertGroups.value,
  materialCodeTasks: materialApprovalNotices.value,
  programTemplateTasks: workspace.programTemplateTasks.value,
}))
const taskInboxView = ref<TaskViewMode>('type')
const taskInboxCount = computed(() => inboxCounts(taskInbox.value, workspace.passwordResetTasks.value.length, workspace.planTodos.value.length).all)
const shortageRequest = ref(0)
watch(workspace.activeCompanyId, () => { shortageRequest.value = 0 })
const notificationCount = computed(() => taskInbox.value.notificationRows.filter(row =>
  row.kind === 'notification' && !row.notification.readAt).length)
const materialNoticeCount = ref(0)
const canManageProjectPlan = computed(() => workspace.project.value.effectiveProjectPermissions?.includes('project.plan.edit') === true)
const bonusProjectPermissions = computed(() => {
  const current = workspace.project.value
  const rootId = current.rootProjectId ?? current.parentProjectId
  return rootId ? workspace.projects.value.find(project => project.id === rootId)?.effectiveProjectPermissions ?? [] : current.effectiveProjectPermissions
})
const canManageProjectPlanTemplates = computed(() => workspace.hasPermission('project.plan-template.manage'))
function updateMaterialNoticeCount(counts: { syncTasks: number; codeApprovals: number }) {
  materialNoticeCount.value = workspace.canReceiveMaterialNotifications.value ? counts.syncTasks + counts.codeApprovals : 0
}
watch([workspace.materialSyncTasks, workspace.materialCodeApprovalTasks, workspace.canReceiveMaterialNotifications], ([syncTasks, codeApprovals]) => {
  updateMaterialNoticeCount({
    syncTasks: currentMaterialSyncTasks(syncTasks, codeApprovals).length,
    codeApprovals: codeApprovals.filter(application => application.applicationType !== 'BomHeader').length,
  })
}, { immediate: true })
const systemOrganizationId = computed(() => workspace.activeCompanyId.value)
const companyName = computed(() => workspace.activeCompanyName.value || workspace.accessibleCompanies.value.find(item => item.id === workspace.activeCompanyId.value)?.name || '昆山阿普顿自动化系统有限公司')
const activeProjectDocumentStatus = computed(() => {
  const owner = workspace.root.value.checkedOutBy?.trim()
  if (!owner) return '正常'
  const currentUsername = workspace.currentUsername.value.trim()
  if (owner.localeCompare(currentUsername, undefined, { sensitivity: 'accent' }) === 0) return '可编辑'
  return `${displayUserName(owner)}编辑中`
})

function workspaceDocuments(root: DocumentNode | undefined, drawings: DocumentNode[]) {
  const byDocumentId = new Map<string, { documentId: string; fileName: string; latestRevision: string; checkedOutBy: string }>()
  const visit = (node: DocumentNode | undefined) => {
    if (!node) return
    if (node.documentId && !byDocumentId.has(node.documentId)) byDocumentId.set(node.documentId, {
      documentId: node.documentId,
      fileName: node.fileName,
      latestRevision: node.version,
      checkedOutBy: node.checkedOutBy ?? '',
    })
    node.children.forEach(visit)
  }
  visit(root)
  drawings.forEach(visit)
  return [...byDocumentId.values()]
}

function requestWorkspaceLocalState() {
  if (!desktopAvailable || !workspace.project.value.id || !workspace.project.value.code) return
  workspaceLocalRefreshing.value = true
  postDesktopMessage('workspace-local-state-request', {
    projectId: workspace.project.value.id,
    projectCode: workspace.project.value.code,
    currentUsername: workspace.currentUsername.value,
    documents: workspaceDocuments(workspace.root.value, workspace.filteredDrawings.value),
  })
}

async function loadServerVersion() {
  try {
    const response = await fetch('/client-bootstrap.json', { cache: 'no-store' })
    if (!response.ok) return
    const configuration = await response.json() as {
      ConfigurationVersion?: string
      ReleasedAt?: string
      ReleaseNote?: string
      ReleaseHistory?: SystemReleaseHistoryEntry[]
      Desktop?: { Version?: string }
      SolidWorksAddin?: { Version?: string }
    }
    productVersion.value = configuration.ConfigurationVersion?.trim() ?? ''
    productReleasedAt.value = configuration.ReleasedAt?.trim() ?? ''
    productReleaseNote.value = configuration.ReleaseNote?.trim() ?? ''
    productReleaseHistory.value = Array.isArray(configuration.ReleaseHistory) ? configuration.ReleaseHistory : []
    publishedDesktopVersion.value = configuration.Desktop?.Version?.trim() ?? ''
    solidWorksAddinVersion.value = configuration.SolidWorksAddin?.Version?.trim() ?? ''
    if (desktopUiVersion && productVersion.value && desktopUiVersion !== productVersion.value
      && workspace.authenticated.value && !document.hidden && notifiedUiVersion !== productVersion.value) {
      notifiedUiVersion = productVersion.value
      ElNotification.info({
        title: '服务器界面版本已更新',
        message: '保存当前操作后，从托盘正常退出并重新打开客户端，即可使用新版界面。',
        position: 'bottom-right',
        duration: 9000,
      })
    }
  } catch {
    productVersion.value = ''
    productReleasedAt.value = ''
    productReleaseNote.value = ''
    productReleaseHistory.value = []
    publishedDesktopVersion.value = ''
    solidWorksAddinVersion.value = ''
  }
}

function checkDesktopUiVersion() {
  if (desktopUiVersion && workspace.authenticated.value && !document.hidden) void loadServerVersion()
}

function handleClientVersion(event: Event) {
  const detail = (event as CustomEvent<{ version?: string }>).detail
  desktopClientVersion.value = detail?.version?.trim() ?? ''
}

function handleWorkspaceLocalState(event: Event) {
  const snapshot = (event as CustomEvent<WorkspaceLocalStateSnapshot>).detail
  if (!snapshot || snapshot.projectId !== workspace.project.value.id) return
  workspaceLocalSnapshot.value = snapshot
  workspaceLocalRefreshing.value = false
}

function openWorkspaceFolder(node = workspace.selectedNode.value) {
  if (!desktopAvailable) return
  postDesktopMessage('workspace-open-folder', {
    projectId: workspace.project.value.id,
    projectCode: workspace.project.value.code,
    documentId: node.documentId,
  })
}

function handleWorkspaceSolidWorksStatus(event: Event) {
  const state = (event as CustomEvent<{ state?: string }>).detail?.state
  if (state === 'ready' || state === 'error') window.setTimeout(requestWorkspaceLocalState, 500)
}

const releaseBlockerDrawerOpen = ref(false)
const releaseBlockerDrawerBlockers = ref<U9SyncBlocker[]>([])
let releaseBlockerResolve: ((confirmed: boolean) => void) | undefined

/** 发布前提醒：料号未就绪的子件发布后无法自动同步到U9C，用右侧抽屉列清单让发布人决定。 */
function askReleaseBlockerConfirmation(blockers: U9SyncBlocker[]) {
  releaseBlockerDrawerBlockers.value = blockers
  releaseBlockerDrawerOpen.value = true
  return new Promise<boolean>(resolve => { releaseBlockerResolve = resolve })
}

function settleReleaseBlockerConfirmation(confirmed: boolean) {
  const resolve = releaseBlockerResolve
  releaseBlockerResolve = undefined
  releaseBlockerDrawerBlockers.value = []
  releaseBlockerDrawerOpen.value = false
  resolve?.(confirmed)
}

// 抽屉被点了关闭/遮罩关闭时，按"取消"处理，避免提交动作悬着。
watch(releaseBlockerDrawerOpen, open => {
  if (!open && releaseBlockerResolve) settleReleaseBlockerConfirmation(false)
})

async function submitReleasePackage(releasePackageId: string) {
  const draft = workspace.releasePackages.value.find(p => p.id === releasePackageId)
  const projectId = workspace.project.value.id
  if (draft && /^(Standard|NonStandard|Electrical(?!Drawing)|LegacyCombined)/.test(draft.scope)
      && !await checkMaterials(projectId, workspace.getAccessToken(), draft)) return
  if (projectId !== workspace.project.value.id) return
  let blockers: U9SyncBlocker[]
  try { blockers = await workspace.listU9SyncBlockers(releasePackageId) }
  catch {
    const confirmed = await ElMessageBox.confirm('本次发布包的 U9 状态未能核实。可继续内部审批，依赖 U9 的下发须等待核实。', 'U9 核对失败',
      { confirmButtonText: '继续内部审批', cancelButtonText: '返回核对', type: 'warning' }).then(() => true, () => false)
    if (!confirmed) return
    blockers = []
  }
  if (blockers.length && !(await askReleaseBlockerConfirmation(blockers))) return
  await runOperation(() => workspace.submitPackage(releasePackageId), '发布包已提交审批')
}

function packageContainsDocument(review: DrawingReviewPackage, documentId: string | undefined) {
  return Boolean(documentId && review.items.some(item => item.drawingDocumentId === documentId))
}

/** 主管批准按审核单去重；审核和退回仍逐张处理。 */
async function decideDrawingReviewBatch(entries: DrawingReviewBatchEntry[]) {
  await executeDrawingReviewBatch(entries,
    entry => workspace.decideDrawingReviewSupervisor(entry.packageId, entry.decision, entry.comment),
    entry => workspace.decideDrawingReviewTarget(entry.packageId, entry.itemId, 'Drawing2D', entry.decision, entry.comment))
}

const selectedDrawingReviewPackage = computed(() => workspace.drawingReviews.value.find(item => item.id === drawingReviewPackageId.value)
  ?? workspace.drawingReviews.value.find(item => packageContainsDocument(item, workspace.selectedNode.value.documentId))
  ?? workspace.drawingReviews.value[0])
const drawingReviewStates = computed(() => drawingReviewTreeBadges(workspace.drawingReviewCandidates.value, workspace.drawingReviews.value))
const canManageDrawingReviewWithdrawal = computed(() => workspace.project.value.effectiveProjectPermissions?.includes("drawing-review.manage") === true)
function canAddProjectManagerNote(projectId: string) {
  const current = workspace.project.value
  const target = projectId === current.id ? current : workspace.projects.value.find(project => project.id === projectId)
  const permissions = target?.effectiveProjectPermissions ?? []
  return permissions.includes('project.record.manage') && permissions.includes('project.content.write')
}
const drawingReviewReviewerOptions = computed(() => {
  return workspace.drawingReviewReviewers.value
    .map(user => ({ username: user.username, label: user.displayName }))
    .sort((left, right) => left.label.localeCompare(right.label, 'zh-CN'))
})
const drawingReviewDefaultReviewers = computed(() => {
  const project = workspace.project.value
  const root = project.parentProjectId
    ? workspace.projects.value.find(item => item.id === (project.rootProjectId ?? project.parentProjectId)) ?? project
    : project
  return root.designLeads?.length ? root.designLeads : root.designLead ? [root.designLead] : []
})
const canDecideDrawingReview = computed(() => {
  const reviewProjectId = selectedDrawingReviewPackage.value?.projectId ?? workspace.project.value.id
  const reviewProject = reviewProjectId === workspace.project.value.id
    ? workspace.project.value
    : workspace.projects.value.find(project => project.id === reviewProjectId)
  return reviewProject?.effectiveProjectPermissions?.includes('drawing-review.decide') === true
})
const releaseDocumentReviewInline = ref(false)
const releaseDocumentReviewActive = ref(false), requestedDocumentReleaseId = ref('')
const requestedReviewDrawingId = ref('')
const canOpenReleaseDrawings = computed(() => workspace.project.value.canReadContent && canViewTab('documents')
  && workspace.project.value.effectiveProjectPermissions?.includes('release.view') === true)
const canReturnToRelease = computed(() => !!requestedDocumentReleaseId.value && canOpenReleaseDrawings.value && canViewTab('release'))
watch(releaseDocumentReviewActive, active => { if(active)drawingReviewPanelCollapsed.value=false })
function clearDocumentReleaseRequest() {
  requestedDocumentReleaseId.value = ''
  requestedReviewDrawingId.value = ''
}
watch([() => workspace.project.value.id, navigationContextKey, workspace.authenticated], () => {
  releaseDocumentReviewActive.value = false
  requestedReleasePackageId.value = ''
  clearDocumentReleaseRequest()
}, { flush: 'sync' })
watch(projectTab, tab => {
  if (tab !== 'documents') clearDocumentReleaseRequest()
  if (tab !== 'release') requestedReleasePackageId.value = ''
}, { flush: 'sync' })
const workspaceReleasePending = ref(false)
const workspaceEditLock = ref<EditLockSummary>()
let workspaceEditLockRequest: AbortController | undefined
let workspaceEditLockTimer = 0
const workspaceReleaseDocumentId = computed(() => {
  if (!desktopAvailable || !workspace.authenticated.value || activeView.value !== 'workspace' || projectTab.value !== 'documents' || releaseDocumentReviewActive.value) return ''
  const documentId = workspace.selectedNode.value.documentId
  return documentId && workspace.readableDocumentIds.value.has(documentId) ? documentId : ''
})
const selectedWorkspaceLock = computed(() => {
  const lock = workspaceEditLock.value
  return lock?.documentId === workspaceReleaseDocumentId.value && lock.projectId === workspace.project.value.id ? lock : undefined
})
const workspaceReleaseAvailable = computed(() => {
  const lock = selectedWorkspaceLock.value
  return !!lock?.sessionId && !!lock.checkedOutAt && (canReleaseOffline(lock) || lock.canEmergencyRelease === true)
})
function canReleaseOffline(lock: EditLockSummary) {
  return lock.canForceRelease && !lock.ownedByCurrentUser
}
async function refreshWorkspaceEditLock() {
  const documentId = workspaceReleaseDocumentId.value
  if (!documentId || document.hidden || workspaceEditLockRequest || workspace.operationPending.value) return
  const projectId = workspace.project.value.id, context = navigationContextKey.value
  const request = new AbortController()
  workspaceEditLockRequest = request
  try {
    const locks = await listEditLocks(workspace.getAccessToken(), documentId, request.signal)
    if (!request.signal.aborted && documentId === workspaceReleaseDocumentId.value && projectId === workspace.project.value.id && context === navigationContextKey.value) {
      workspaceEditLock.value = locks.find(lock => lock.documentId === documentId && lock.projectId === projectId)
    }
  } catch {
    if (!request.signal.aborted) workspaceEditLock.value = undefined
  } finally {
    if (workspaceEditLockRequest === request) workspaceEditLockRequest = undefined
  }
}
watch([workspaceReleaseDocumentId, () => workspace.project.value.id, navigationContextKey], () => {
  workspaceEditLockRequest?.abort()
  workspaceEditLockRequest = undefined
  workspaceEditLock.value = undefined
  void refreshWorkspaceEditLock()
})
async function openDocumentReleaseReview(id: string, documentId = '') {
  if (!canOpenReleaseDrawings.value) {
    ElMessage.warning('当前账号没有该项目的图档或发布查看权限。')
    return
  }
  if (bomHasUnsavedChanges.value) {
    ElMessage.warning('当前BOM有未保存修改，请先保存或撤销修改后再打开图档。')
    return
  }
  requestedReviewDrawingId.value = documentId
  requestedDocumentReleaseId.value = id
  await openProjectTab('documents')
}
async function returnToRelease() {
  if (!canReturnToRelease.value || projectTabPending.value || projectTab.value !== 'documents') return
  const id = requestedDocumentReleaseId.value
  clearAssignedBomRelease()
  await openProjectTab('release', undefined, { releaseId: id })
}
const drawingReviewOverlayState = computed(() => ({
  // 图档统一使用页面内的发布包审核栏，原生预览区域为右栏让出空间。
  visible: false,
  collapsed: drawingReviewPanelCollapsed.value,
  packageId: drawingReviewPackageId.value,
  packages: workspace.drawingReviews.value,
  candidates: workspace.drawingReviewCandidates.value,
  reviewerOptions: drawingReviewReviewerOptions.value,
  defaultReviewers: drawingReviewDefaultReviewers.value,
  selectedDocumentId: workspace.selectedNode.value.documentId,
  currentUsername: workspace.currentUsername.value,
  companyId: workspace.activeCompanyId.value,
  pending: workspace.operationPending.value,
  canSubmit: workspace.hasPermission('drawing-review.submit'),
  canManageWithdraw: canManageDrawingReviewWithdrawal.value,
  canAnnotate: workspace.hasPermission('drawing-review.annotate'),
  canDecide: canDecideDrawingReview.value,
  allowSelfReview: workspace.hasPermission('drawing-review.self-review'),
  theme: theme.value,
}))

watch([() => workspace.drawingReviews.value, () => workspace.selectedNode.value.documentId], ([reviews, documentId]) => {
  if (!reviews.length) {
    drawingReviewPackageId.value = ''
    return
  }
  const current = reviews.find(item => item.id === drawingReviewPackageId.value)
  const matching = reviews.find(item => packageContainsDocument(item, documentId))
  if (!current || (documentId && !packageContainsDocument(current, documentId) && matching)) drawingReviewPackageId.value = matching?.id ?? reviews[0].id
}, { immediate: true, deep: true })
watch(drawingReviewOverlayState, state => {
  if (desktopAvailable) postDesktopMessage('review-overlay-state', state)
}, { immediate: true, deep: true, flush: 'post' })

function setSystemOrganizationId(organizationId: string) {
  workspace.switchCompany(organizationId)
}

function selectTheme(value: PdmTheme) {
  theme.value = value
  window.localStorage.setItem('plm_theme', value)
  // 主题跟账号同步：写入个人资料，换电脑登录后沿用同一主题。
  const profile = workspace.currentProfile.value
  if (workspace.authenticated.value && profile) {
    void workspace.saveMyProfile({
      nickname: profile.nickname ?? '',
      gender: profile.gender,
      landline: profile.landline ?? '',
      mobilePhone: profile.mobilePhone ?? '',
      email: profile.email ?? '',
      theme: value,
    }).catch(() => undefined)
  }
}

watch(() => workspace.currentProfile.value?.theme, value => {
  if (!isPdmTheme(value)) return
  if (value === theme.value) return
  theme.value = value
  window.localStorage.setItem('plm_theme', value)
}, { immediate: true })

watch(theme, value => {
  applyPdmTheme(value)
  if (desktopAvailable) postDesktopMessage('theme-change', { theme: value })
}, { immediate: true })

function toggleSidebar() {
  sidebarCollapsed.value = !sidebarCollapsed.value
  window.localStorage.setItem(sidebarCollapsedMemoryKey, String(sidebarCollapsed.value))
}

function navigationMemoryKey(key: string) {
  return `${key}:${JSON.stringify([workspace.currentUsername.value, workspace.activeCompanyId.value])}`
}

function readWindowNavigation(): NavKey | null {
  try {
    const saved = readPlmStorage(window.sessionStorage, navigationMemoryKey(activeNavigationMemoryKey))
    return saved && saved !== 'workspace' && canNavigate(saved as NavKey) ? saved as NavKey : null
  } catch { return null }
}

function rememberWindowNavigation(view: ActiveView) {
  try {
    window.sessionStorage.setItem(navigationMemoryKey(activeNavigationMemoryKey), view === 'workspace' ? 'project-center' : view)
  } catch { /* 浏览器禁用会话存储时仍可正常切换页面。 */ }
}

function readRememberedProjectTab(projectId: string): ProjectTab {
  const page = readRememberedProjectCenterPage()
  if (page?.projectId === projectId) return page.tab
  try {
    const tabs = JSON.parse(readPlmStorage(window.sessionStorage, navigationMemoryKey(projectTabMemoryKey)) ?? '{}') as Record<string, ProjectTab>
    return supportedProjectTabs.includes(tabs[projectId]) ? tabs[projectId] : 'overview'
  } catch {
    return 'overview'
  }
}

function rememberProjectTab(projectId: string, tab: ProjectTab) {
  try {
    const tabs = JSON.parse(readPlmStorage(window.sessionStorage, navigationMemoryKey(projectTabMemoryKey)) ?? '{}') as Record<string, ProjectTab>
    window.sessionStorage.setItem(navigationMemoryKey(projectTabMemoryKey), JSON.stringify({ ...tabs, [projectId]: tab }))
  } catch {
    // Session storage may be unavailable in restricted WebView environments.
  }
  writePagePreference(navigationMemoryKey(projectCenterMemoryKey), JSON.stringify({
    projectId,
    tab,
    username: workspace.currentUsername.value,
    companyId: workspace.activeCompanyId.value,
  }))
}

function readRememberedProjectCenterPage() {
  try {
    const saved = readPagePreference(navigationMemoryKey(projectCenterMemoryKey)) ?? readPlmStorage(window.localStorage, projectCenterMemoryKey)
    const page = JSON.parse(saved ?? 'null') as { projectId?: string; tab?: ProjectTab; username?: string; companyId?: string } | null
    if (page?.projectId
      && page.tab
      && page.username === workspace.currentUsername.value
      && page.companyId === workspace.activeCompanyId.value
      && supportedProjectTabs.includes(page.tab)) return { projectId: page.projectId, tab: page.tab }
  } catch {
    // Ignore stale or unavailable local storage and use the first accessible project.
  }
  return null
}

async function openProjectTab(tab: ProjectTab, planView?: 'single', refresh: boolean | { releaseId: string } = false, previousReviews = workspace.drawingReviews.value, recordRead: 'full' | 'retry' = 'full') {
  const allowedTabs = supportedProjectTabs.filter(candidate => canViewTab(candidate) && (workspace.project.value.canReadContent || candidate === 'overview' || candidate === 'records'))
  if (!canNavigate('workspace') || !allowedTabs.length) { await handleNavigation('tasks'); return }
  if (!allowedTabs.includes(tab)) tab = allowedTabs[0]!
  if (!canViewTab(tab)) {
    tab = supportedProjectTabs.find(candidate => canViewTab(candidate) && (workspace.project.value.canReadContent || candidate === 'overview' || candidate === 'records')) ?? 'overview'
  }
  // 发布页与BOM页共用同一个面板：发布页签让面板切到发布视图，BOM页签切回普通BOM视图。
  const releaseRequested = tab === 'release'
  let panelTab: ProjectTab = releaseRequested ? 'bom' : tab
  if (projectTab.value === 'bom' && panelTab !== 'bom' && bomHasUnsavedChanges.value) {
    ElMessage.warning('当前BOM有未保存修改，请先保存或撤销修改后再离开。')
    return
  }
  if (!workspace.project.value.canReadContent && panelTab !== 'overview' && panelTab !== 'records') panelTab = 'overview'
  const nextTab: ProjectTab = releaseRequested && panelTab === 'bom' ? 'release' : panelTab
  const sequence = ++projectTabNavigationSequence
  const targetProjectId = workspace.project.value.id
  const revision = navigationRevision
  const context = navigationContextKey.value
  const current = () => sequence === projectTabNavigationSequence && revision === navigationRevision
    && context === navigationContextKey.value && targetProjectId === workspace.project.value.id && projectTab.value === nextTab
  showSingleProjectPlan.value = nextTab === 'project-plan' && planView === 'single'
  projectTab.value = nextTab
  projectTabPending.value = true
  try {
    const loaded = await workspace.ensureProjectTab(nextTab, typeof refresh === 'object' ? 'release' : refresh)
    if (!current() || (typeof refresh === 'object' && loaded === false)) return
    if (refresh && panelTab === 'information') await informationPanel.value?.refresh()
  }
  catch (cause) { console.error('页面资料读取失败', cause); if (sequence === projectTabNavigationSequence) ElMessage.error('页面资料读取失败，请刷新后重试。'); return }
  finally { if (sequence === projectTabNavigationSequence) projectTabPending.value = false }
  if (!current()) return
  if (refresh === true) projectTabRefreshVersion.value++
  if (panelTab === 'information') mountedInformationProjectId.value = workspace.project.value.id
  if (panelTab === 'information') await informationPanel.value?.refreshIfStale()
  if (!current()) return
  if (panelTab === 'bom') mountedBomProjectId.value = workspace.project.value.id
  if (panelTab === 'documents') mountedDocumentsProjectId.value = workspace.project.value.id
  projectTab.value = nextTab
  if (releaseRequested && nextTab === 'release') {
    if (typeof refresh === 'object') {
      const target = workspace.releasePackages.value.find(item => item.id === refresh.releaseId)
      if (target && canViewTab('release')) {
        requestedBomKind.value = undefined
        requestedReleasePackageId.value = target.id
      } else if (!workspace.moduleErrors.value.some(error => error.tab === 'release')) {
        ElMessage.warning('原发布单已删除或当前账号无权查看，请核对发布记录。')
      }
    }
    if (!requestedReleasePackageId.value) requestedBomKind.value = 'Release'
  }
  else if (panelTab === 'bom' && activeBomKind.value === 'Release') requestedBomKind.value = 'Source'
  if (workspace.project.value.id) rememberProjectTab(workspace.project.value.id, nextTab)
  try {
    if (panelTab === 'documents') {
      const loaded = previousReviews !== workspace.drawingReviews.value && !workspace.moduleErrors.value.some(error => error.tab === 'documents')
      await workspace.refreshDrawingReviews(loaded)
    }
    if (panelTab === 'records') await workspace.loadProjectAuditEntries(recordRead)
  } catch {
    if (current() && panelTab === 'documents') ElMessage.error('图纸审核状态读取失败，请刷新重试。')
    return false
  }
  await nextTick()
  if (!current()) return false
  const failed = workspace.moduleErrors.value.some(error => error.tab === nextTab || (nextTab === 'files' && error.tab === 'documents') || (nextTab === 'release' && error.tab === 'bom') || (nextTab === 'bom' && error.tab === 'release'))
  if (!failed && nextTab !== 'files') window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', {
    detail: { projectId: targetProjectId, tab: nextTab, releaseLoaded: nextTab === 'release' && !!refresh },
  }))
  return !failed
}

async function openProjectTabFromHeader(tab: ProjectTab, hasUpdates = false) {
  if (projectSwitchPromise) await projectSwitchPromise
  const project = workspace.project.value
  if (tab !== 'release') clearAssignedBomRelease()
  if (tab === 'project-plan' && project.parentProjectId) {
    await openManagedProject(project.rootProjectId ?? project.parentProjectId, tab)
    return
  }
  if (hasUpdates && (projectTab.value === 'bom' || projectTab.value === 'release') && bomHasUnsavedChanges.value) {
    ElMessage.warning('当前BOM有未保存修改，请先保存或撤销修改后再查看更新。')
    return
  }
  await openProjectTab(tab, undefined, hasUpdates)
}

// BOM面板切换视图时同步顶部页签：发布视图高亮“发布”，切回其它视图高亮“BOM”。
function handleBomKindChange(kind: string) {
  activeBomKind.value = kind
  if (kind === 'Source') void workspace.ensureBomSourceData()
  else workspace.leaveBomSourceData()
  if (kind === 'Release') {
    if (projectTab.value === 'bom') projectTab.value = 'release'
    return
  }
  if (projectTab.value === 'release' && !requestedReleasePackageId.value) projectTab.value = 'bom'
}

function openProjectList() {
  if (!canNavigate('projects')) return
  activeView.value = 'projects'
}

function handleSidebarNavigation(key: NavKey) {
  if (key === 'project-workbench') key = canNavigate(lastProjectNavigation.value) ? lastProjectNavigation.value : projectNavigationTabs.find(tab => canNavigate(tab.key))?.key ?? 'tasks'
  else if (key === 'standard-library') key = lastStandardNavigation.value
  return handleNavigation(key)
}

function handleNavigationTabChange(name: string | number) {
  const tab = activeNavigationTabs.value.find(tab => tab.key === name)
  if (tab) void handleNavigation(tab.key)
}

async function handleNavigation(key: NavKey) {
  if (!canNavigate(key)) return
  if (key !== 'admin' && activeView.value === 'admin' && systemManagement.value?.canLeave() === false) return
  initializeWindowNavigation()
  if (key === 'project-center' && activeView.value === 'project-center' && projectCenterOpening.value) return
  navigationRevision += 1
  if (key === 'project-center') return openProjectCenter()
  if (key === 'projects') return openProjectList()
  activeView.value = key
  if (key === 'tasks') await workspace.loadMyApprovalTasks()
  if (key === 'admin' && workspace.hasPermission('audit.view')) await workspace.loadAuditEntries()
}

async function openMaterialApprovals() {
  if (!canNavigate('materials')) return
  if (visitedViews.value.has('materials') && materialRequestedTab.value === 'code-approvals') {
    materialRequestedTab.value = ''
    await nextTick()
  }
  materialRequestedTab.value = 'code-approvals'
  activeView.value = 'materials'
}

function canOpenApplicationProject(projectId: string, tab: 'budget' | 'files') {
  const project = workspace.projects.value.find(item => item.id === projectId)
  if (!project?.canReadContent || !canNavigate('project-center')) return false
  const grants = projectCenterPermissions(project, workspace.currentPermissions.value)
  return canViewProjectTab(grants, tab) && (tab !== 'files' || grants.includes('project.file.view'))
}

async function openApplicationProject(projectId: string, tab: 'budget' | 'files') {
  if (!canOpenApplicationProject(projectId, tab) || !await openManagedProject(projectId, tab)) return false
  if (tab === 'files') {
    const folder = workspace.projectFolders.value.find(item => item.isSystem && item.templateKey === 'presales')
    if (folder) requestedProjectFolder.value = { projectId, folderId: folder.id }
    else ElMessage.warning('未找到可访问的售前资料目录，请核对项目文件权限。')
  }
  return true
}

async function openManagedProject(projectId: string, requestedTab?: ProjectTab, planView?: 'single', releasePackageId = '') {
  if (!canNavigate('project-center')) return false
  if (workspace.project.value.id && workspace.project.value.id !== projectId && projectTab.value === 'bom' && bomHasUnsavedChanges.value) {
    ElMessage.warning('当前BOM有未保存修改，请先保存或撤销修改后再切换项目。')
    return false
  }
  const revision = ++navigationRevision
  try {
    const previousReviews = workspace.drawingReviews.value
    await workspace.selectProject(projectId, requestedTab ?? readRememberedProjectTab(projectId))
    if (revision !== navigationRevision) return false
    if (!workspace.ready.value || workspace.project.value.id !== projectId) {
      throw new Error(workspace.loadError.value || '项目数据未能加载，请重试')
    }
    if (releasePackageId) {
      requestedBomKind.value = undefined
      requestedReleasePackageId.value = releasePackageId
    }
    activeView.value = 'workspace'
    return await openProjectTab(requestedTab ?? readRememberedProjectTab(projectId), planView, false, previousReviews) === true
  } catch (error) {
    if (revision !== navigationRevision) return false
    ElMessage.error(error instanceof Error ? error.message : '项目加载失败')
    return false
  }
}

async function openReleasePackage(projectId: string, releasePackageId: string, drawingId = '') {
  const task = workspace.myApprovalTasks.value.find(item => (item.electricalApproval || item.assignedKind) && item.projectId === projectId && item.releasePackageId === releasePackageId)
  clearAssignedBomRelease()
  if (task?.electricalDrawingApproval) {
    electricalTaskId.value = task.id
    return
  }
  if (task && (task.assignedKind === 'release' || task.electricalApproval)) {
    const project = workspace.projects.value.find(item => item.id === projectId)
    const canOpenProjectRelease = project?.canReadContent && canNavigate('project-center')
      && canViewProjectTab(projectCenterPermissions(project, workspace.currentPermissions.value), 'release')
    if (canOpenProjectRelease && !await openManagedProject(projectId, 'release')) return
    assignedBomRelease.value = task
    assignedReleaseOnly.value = !canOpenProjectRelease
    activeView.value = 'workspace'
    return
  }
  requestedReleasePackageId.value = ''
  if (drawingId) try {
    const review = (await listReleaseDrawingReviews(projectId, workspace.getAccessToken())).find(item => item.id === releasePackageId)
    if (review && ['审批中','工艺审核','待批准'].includes(review.state)) {
      if (await openManagedProject(projectId, 'documents')) {
        requestedReviewDrawingId.value = drawingId
        requestedDocumentReleaseId.value = releasePackageId
      }
      return
    }
  } catch { /* 图档不可访问或原流程单据，沿用原发布入口及权限校验 */ }
  await openManagedProject(projectId, 'release', undefined, releasePackageId)
}

async function openInboxApproval(id: string) {
  const task = workspace.myApprovalTasks.value.find(item => item.id === id)
  if (task?.releasePackageId && (task.assignedKind === 'release' || task.electricalApproval))
    await openReleasePackage(task.projectId, task.releasePackageId)
  else if (task) electricalTaskId.value = task.id
}

const releaseLinkParams = new URLSearchParams(window.location.search)
const releaseLinkProject = releaseLinkParams.get('projectId') ?? ''
const releaseLinkPackage = releaseLinkParams.get('releasePackageId') ?? ''
const validReleaseLink = [releaseLinkProject, releaseLinkPackage].every(value => /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value))
let releaseLinkOpened = false

async function openValidationPlan(projectId: string, qualityAcceptance = false, section = 'quality') {
  requestedQualityAcceptance.value = qualityAcceptance
  requestedQualitySection.value = section
  requestedValidationPlanProjectId.value = ''
  if (await openManagedProject(projectId, 'validation-plan')) requestedValidationPlanProjectId.value = projectId
}

async function openHierarchyBom(projectId: string, kind: Exclude<import('./types').BomKind, 'Unclassified'>) {
  requestedBomKind.value = undefined
  if (await openManagedProject(projectId, 'bom')) requestedBomKind.value = kind
}

async function openOverviewBom(kind?: import('./types').BomKind) {
  const projectId = workspace.project.value.id
  requestedBomKind.value = undefined
  const request = openProjectTab('bom')
  const sequence = projectTabNavigationSequence
  if (await request && sequence === projectTabNavigationSequence && projectId === workspace.project.value.id && projectTab.value === 'bom' && kind) {
    requestedBomKind.value = kind === 'Unclassified' ? 'Source' : kind
  }
}

async function openComponentBom(node: import('./types').DocumentNode, occurrence: string, assemblyDocumentId: string) {
  if (!canLocateComponentBom.value || !node.documentId || !workspace.readableDocumentIds.value.has(node.documentId)) return
  const projectId = workspace.project.value.id
  requestedBomKind.value = undefined
  const request = openProjectTab('bom')
  const sequence = projectTabNavigationSequence
  if (!await request || sequence !== projectTabNavigationSequence || projectId !== workspace.project.value.id
    || projectTab.value !== 'bom' || !canLocateComponentBom.value) return

  const kinds = ['Standard', 'NonStandard', 'Electrical', 'Unclassified'] as const
  const sources = [workspace.standardBom.value, workspace.nonStandardBom.value, workspace.electricalBom.value, workspace.unclassifiedBom.value]
  const rows = kinds.flatMap((kind, index) => !canAccessBomRows(currentProjectCenterPermissions.value, kind) ? []
    : sources[index]!.flatMap(item => item.id ? [{ kind, item: { ...item, id: item.id } }] : []))
  const matches = findComponentBomMatches(rows, node, occurrence, assemblyDocumentId)
  if (!matches.length) {
    ElMessage.warning('当前项目可查看的工作 BOM 中没有匹配所选零件的行。')
    return
  }
  requestedComponentBom.value = { projectId, matches }
}

async function openProjectActivity(item: import('./projectActivity').ProjectActivity) {
  if (item.releasePackageId) await openReleasePackage(item.projectId, item.releasePackageId)
  else await openManagedProject(item.projectId, item.target === 'project-plan' ? 'project-plan' : 'overview')
}

async function openNotificationPopup(notification: UserNotification) {
  await openReminderNotification(notification)
}

const closingPopupIds = ref<string[]>([])
const failedPopupCloseId = ref('')
const drawingConversionRequest = ref(0)
watch([workspace.currentUsername, workspace.activeCompanyId], () => { failedPopupCloseId.value = '' })
async function closeNotificationPopup(id: string) {
  if (closingPopupIds.value.includes(id)) return
  const account = workspace.currentUsername.value, company = workspace.activeCompanyId.value
  closingPopupIds.value = [...closingPopupIds.value, id]
  if (failedPopupCloseId.value === id) failedPopupCloseId.value = ''
  try {
    await workspace.closeNotificationPopup(id)
  } catch {
    if (account === workspace.currentUsername.value && company === workspace.activeCompanyId.value) failedPopupCloseId.value = id
  } finally {
    closingPopupIds.value = closingPopupIds.value.filter(closingId => closingId !== id)
  }
}

async function openReminderNotification(notification: UserNotification) {
  try {
    await openNotification(notification, true)
  } catch (error) {
    messageDrawerOpen.value = true
    ElMessage.error(error instanceof Error ? error.message : '打开消息失败，请从消息列表重试。')
  }
}

async function handleDesktopNotificationOpen(event: MessageEvent) {
  const message = event.data as { type?: string; payload?: { id?: string; companyId?: string; username?: string } } | undefined
  if (message?.type !== 'desktop-notification-open' || !message.payload?.id) return
  const { id, companyId, username } = message.payload
  const sameAccount = () => workspace.authenticated.value && workspace.activeCompanyId.value === companyId
    && workspace.currentUsername.value.toLowerCase() === username?.toLowerCase()
  if (!sameAccount()) return

  const refreshed = await workspace.loadMyApprovalTasks()
  if (!sameAccount()) return
  const notification = refreshed ? workspace.notificationPopups.messages.value.find(item => item.id === id)
    ?? workspace.notifications.value.find(item => item.id === id) : undefined
  if (notification) await openReminderNotification(notification)
  else messageDrawerOpen.value = true
}

async function openNotification(notification: UserNotification, showMessageFallback = false) {
  if (notification.sourceKey.startsWith('preview-host:') && workspace.hasPermission('settings.storage.manage')) {
    await handleNavigation('admin')
    if (activeView.value === 'admin') {
      drawingConversionRequest.value++
      messageDrawerOpen.value = false
      await workspace.markNotificationRead(notification.id)
    }
    return
  }
  if (notification.category.startsWith('BomUnreleased') && notification.projectId) {
    messageDrawerOpen.value = false
    await locateMaterial(notification.projectId)
    return
  }
  if (notification.category === 'BudgetAdjustmentPending' && notification.projectId) {
    if (await openManagedProject(notification.projectId, 'budget')) messageDrawerOpen.value = false
    return
  }
  if (notification.category === 'StockShortage') {
    shortageRequest.value++
    await handleNavigation('stocked-materials')
    return
  }
  if (notification.category === 'MaterialSyncBlocked') {
    await openMaterialApprovals()
    return
  }
  const assigned = assignedTaskForNotification(notification, workspace.myApprovalTasks.value)
  if (assigned) { await openInboxApproval(assigned.id); return }
  if (notification.category === 'QualityReviewPending') {
    if (notification.projectId) await openManagedProject(notification.projectId, 'summary')
    else await handleNavigation('quality-review')
    await workspace.markNotificationRead(notification.id)
    return
  }
  const oplIssueId = oplResponseIssueId(notification)
  if (oplIssueId && notification.projectId) {
    if (await openManagedProject(notification.projectId, 'opl')) requestedOplIssueId.value = oplIssueId
    return
  }
  if (notification.category.startsWith('ProjectBonus') && notification.projectId) {
    bonusApprovalProjectId.value = notification.projectId
    if (notification.category !== 'ProjectBonusPending') await workspace.markNotificationRead(notification.id)
    return
  }
  if (['ProjectAssigned', 'ProjectStaffingPending'].includes(notification.category) && notification.projectId) {
    if (notification.category === 'ProjectAssigned') await workspace.markNotificationRead(notification.id)
    await openManagedProject(notification.projectId, 'information')
    return
  }
  if (notification.category.startsWith('ExpenseApproval') && notification.projectId) {
    expenseApprovalProjectId.value = notification.projectId
    expenseApprovalRequestId.value = notification.sourceKey.split(':')[1] || ''
    if (notification.category !== 'ExpenseApprovalPending') await workspace.markNotificationRead(notification.id)
    return
  }
  if (notification.category === 'ReleaseApprovalPending' && notification.releasePackageId) {
    await Promise.all(workspace.notifications.value.filter(item => !item.readAt && item.category === notification.category
      && item.projectId === notification.projectId && item.releasePackageId === notification.releasePackageId)
      .map(item => workspace.markNotificationRead(item.id)))
  } else if (!notification.workKind || notification.category === 'ProjectTodo') await workspace.markNotificationRead(notification.id)
  if (notification.category === 'stocked-material') {
    await handleNavigation('stocked-materials')
    return
  }
  if (notification.category === 'work-hours' || notification.category === 'work-hours-correction') {
    await handleNavigation('work-hours')
    return
  }
  if (notification.category === 'project-application') {
    requestedApplicationId.value = ''
    await nextTick()
    requestedApplicationId.value = notification.sourceKey.split(':')[1] || ''
    await handleNavigation('project-applications')
    return
  }
  if (notification.category.startsWith('EditLock') && notification.projectId) {
    const opened = await openManagedProject(notification.projectId, 'documents')
    if (opened && notification.category === 'EditLockHandoff') {
      const sourceDocumentId = notification.sourceKey.split(':')[1]?.replaceAll('-', '').toLowerCase()
      const document = workspace.managedDocuments.value.find(item => item.id.replaceAll('-', '').toLowerCase() === sourceDocumentId)
      if (document) workspace.selectDocument(document.id)
    }
    return
  }
  if (notification.category === 'MaterialCodeApplicationRejected') {
    openMaterialApprovals()
    return
  }
  if (notification.category === 'WorkflowValidationPlan' && notification.projectId) {
    await openManagedProject(notification.projectId, 'validation-plan')
    return
  }
  if (notification.category === 'WorkflowMaterialCode') {
    openMaterialApprovals()
    return
  }
  if (notification.category === 'MaterialMasterRejected') {
    await handleNavigation('materials')
    return
  }
  if ((notification.category === 'project-plan' || notification.category === 'project-plan-approval') && notification.projectId) {
    const planId = /^project-plan-baseline:([a-f0-9]{32}):/i.exec(notification.sourceKey)?.[1]
    requestedPlanBaseline.value = planId ? { projectId: notification.projectId, planId: planId.toLowerCase() } : undefined
    if (!await openManagedProject(notification.projectId, 'project-plan')) requestedPlanBaseline.value = undefined
    return
  }
  if (notification.category === 'ProjectTodo' && !notification.projectId) {
    await ElMessageBox.alert(notification.content, notification.title, { confirmButtonText: '关闭' })
    return
  }
  if (notification.category === 'ProjectTodo' && notification.projectId) {
    await openManagedProject(notification.projectId, 'overview')
    return
  }
  if (notification.category.startsWith('DrawingReview') && notification.projectId) {
    if (await openManagedProject(notification.projectId, 'documents')) drawingReviewPanelCollapsed.value = false
    return
  }
  if (notification.projectId && notification.releasePackageId) {
    await openReleasePackage(notification.projectId, notification.releasePackageId, releaseDrawingReworkDocumentId(notification))
    return
  }
  if (showMessageFallback) messageDrawerOpen.value = true
}

async function openProgramTemplate(templateId: string) {
  if (!canNavigate('program-templates')) return
  if (visitedViews.value.has('program-templates') && requestedProgramTemplateId.value === templateId) {
    requestedProgramTemplateId.value = ''
    await nextTick()
  }
  requestedProgramTemplateId.value = templateId
  activeView.value = 'program-templates'
}

type VersionComparisonRequest = { documentId: string; leftVersionId?: string; rightVersionId?: string }
type ProjectNavigationRequest = { projectId: string; tab: ProjectTab } | VersionComparisonRequest
const supportedProjectTabs: ProjectTab[] = ['overview', 'information', 'project-plan', 'opl', 'summary', 'budget', 'files', 'validation-plan', 'documents', 'bom', 'release', 'procurement', 'gallery', 'records']
let pendingProjectNavigation: ProjectNavigationRequest | null = null
let projectNavigationInProgress = false
const startupNavigation = window.performance.getEntriesByType?.('navigation')[0] as PerformanceNavigationTiming | undefined
const legacyStartupNavigation = startupNavigation ? undefined : window.performance.navigation
let restoreRememberedView = startupNavigation
  ? startupNavigation.type === 'reload' || startupNavigation.type === 'back_forward'
  : !!legacyStartupNavigation && (legacyStartupNavigation.type === legacyStartupNavigation.TYPE_RELOAD
    || legacyStartupNavigation.type === legacyStartupNavigation.TYPE_BACK_FORWARD)
let initializedNavigationContext = ''
let navigationRevision = 0
let projectSwitchPromise: Promise<boolean> | null = null

function initializeWindowNavigation() {
  initializedNavigationContext = navigationContextKey.value
  restoreRememberedView = true
}

async function openProjectCenter() {
  if (!canNavigate('project-center')) { await handleNavigation('tasks'); return }
  if (activeView.value === 'project-center' && projectCenterOpening.value) return
  if (!workspace.ready.value) {
    activeView.value = 'project-center'
    return
  }
  if (workspace.project.value.id) {
    activeView.value = 'workspace'
    return
  }

  const opening = ++projectCenterOpenSequence
  projectCenterOpening.value = true
  activeView.value = 'project-center'
  try {
    const remembered = readRememberedProjectCenterPage()
    const username = workspace.currentUsername.value.trim().toLocaleLowerCase()
    const isResponsible = (project: (typeof workspace.projects.value)[number]) => [
      project.owner,
      project.primaryProjectManager,
      project.designLead,
      ...(project.responsibleUsers ?? []),
      ...(project.collaborativeProjectManagers ?? []),
      ...(project.designLeads ?? []),
      ...(project.designers ?? []),
    ].some(value => value?.trim().toLocaleLowerCase() === username)
    const byRecency = (left: (typeof workspace.projects.value)[number], right: (typeof workspace.projects.value)[number]) =>
      (right.signedDate ?? '').localeCompare(left.signedDate ?? '')
      || compareProjectsDescending(left, right)
    const target = workspace.projects.value.find(project => project.id === remembered?.projectId)
      ?? [...workspace.projects.value].filter(isResponsible).sort(byRecency)[0]
      ?? [...workspace.projects.value].sort(byRecency)[0]
    if (!target) {
      activeView.value = 'projects'
      return
    }
    const opened = await openManagedProject(target.id, target.id === remembered?.projectId ? remembered.tab : 'overview')
    if (!opened && opening === projectCenterOpenSequence && activeView.value === 'project-center') activeView.value = 'projects'
  } finally {
    if (opening === projectCenterOpenSequence) projectCenterOpening.value = false
  }
}

async function applyPendingProjectNavigation() {
  if (!pendingProjectNavigation
    || projectNavigationInProgress
    || !workspace.authenticated.value
    || !workspace.ready.value) return

  initializeWindowNavigation()
  const request = pendingProjectNavigation
  pendingProjectNavigation = null
  projectNavigationInProgress = true
  try {
    if ('documentId' in request) await openRequestedVersionComparison(request)
    else await openManagedProject(request.projectId, request.tab)
  } finally {
    projectNavigationInProgress = false
    if (pendingProjectNavigation) void applyPendingProjectNavigation()
  }
}

async function openRequestedVersionComparison(request: VersionComparisonRequest) {
  const context = navigationContextKey.value
  const revision = navigationRevision
  try {
    const documentId = encodeURIComponent(request.documentId)
    const document = await requestJson<{ id: string; projectId: string }>(
      `/api/documents/${documentId}`, {}, workspace.getAccessToken())
    if (!workspace.authenticated.value || navigationContextKey.value !== context || navigationRevision !== revision || pendingProjectNavigation) return
    if (!document?.projectId || document.id?.toLowerCase() !== request.documentId.toLowerCase())
      throw new Error('图档归属或编号无法确认。')
    if (!await openManagedProject(document.projectId, 'documents') || projectTab.value !== 'documents') return
    if (!workspace.authenticated.value || navigationContextKey.value !== context || pendingProjectNavigation) return
    if (!workspace.selectDocument(document.id)) throw new Error('该图档不在当前项目的可查看图档中。')
    await workspace.openVersionDrawer(request.leftVersionId, request.rightVersionId)
  } catch (error) {
    if (!workspace.authenticated.value || navigationContextKey.value !== context) return
    console.error('桌面请求的图档版本对比读取失败', error)
    ElMessage.error('无法打开此图档的版本对比，请检查图档是否存在及当前账号的查看权限。')
  }
}

function handleProjectNavigation(event: Event) {
  const detail = (event as CustomEvent<{ projectId?: string; tab?: string }>).detail
  if (!detail?.projectId) return
  const tab = supportedProjectTabs.includes(detail.tab as ProjectTab) ? detail.tab as ProjectTab : 'documents'
  pendingProjectNavigation = { projectId: detail.projectId, tab }
  void applyPendingProjectNavigation()
}

function handleVersionComparisonNavigation(event: Event) {
  const detail = (event as CustomEvent<VersionComparisonRequest | undefined>).detail
  if (!detail || typeof detail.documentId !== 'string' || !detail.documentId.trim()) return
  workspace.closeVersionComparison()
  pendingProjectNavigation = { documentId: detail.documentId.trim(), leftVersionId: detail.leftVersionId, rightVersionId: detail.rightVersionId }
  void applyPendingProjectNavigation()
}

watch([workspace.authenticated, workspace.ready, navigationContextKey], ([authenticated, ready, context], previous) => {
  if (!authenticated) {
    initializedNavigationContext = ''
    activeView.value = defaultView
    projectTab.value = 'overview'
    return
  }
  if (previous?.[0] && previous[2] !== context) {
    navigationRevision += 1
    activeView.value = defaultView
  }
  if (initializedNavigationContext !== context
    && !(validReleaseLink && !releaseLinkOpened)
    && !pendingProjectNavigation && !projectNavigationInProgress) {
    const remembered = restoreRememberedView ? readWindowNavigation() : null
    if (ready || remembered && independentViews.has(remembered)) {
      initializeWindowNavigation()
      if (remembered && remembered !== defaultView) {
        void handleNavigation(remembered)
        return
      }
      activeView.value = defaultView
      rememberWindowNavigation(defaultView)
    }
  }
  if (!ready) return
  void (async () => {
    if (validReleaseLink && !releaseLinkOpened) {
      releaseLinkOpened = true
      initializeWindowNavigation()
      await openReleasePackage(releaseLinkProject, releaseLinkPackage)
      return
    }
    if (projectNavigationInProgress) return
    await applyPendingProjectNavigation()
    if (activeView.value === 'project-center') await openProjectCenter()
  })()
}, { immediate: true })

watch(activeView, view => {
  if (workspace.authenticated.value && initializedNavigationContext === navigationContextKey.value
    && !(view === 'workspace' && assignedReleaseOnly.value)) rememberWindowNavigation(view)
})

watch([workspace.currentPermissions, currentProjectCenterPermissions, canManageSystem, activeView, workspace.ready, workspace.loading], () => {
  if (!workspace.authenticated.value) return
  for (const view of visitedViews.value) if (!canNavigate(view)) visitedViews.value.delete(view)
  if (activeView.value === 'workspace' && assignedBomRelease.value && assignedReleaseOnly.value) return
  if (activeView.value === 'workspace' && !canViewTab(projectTab.value)) visitedViews.value.delete('workspace')
  if (!workspace.ready.value || workspace.loading.value) return
  if (!canNavigate(activeView.value)) {
    mountedBomProjectId.value = ''; mountedDocumentsProjectId.value = ''
    void handleNavigation('tasks')
    return
  }
  if (activeView.value === 'workspace' && !canViewTab(projectTab.value)) {
    const allowed = supportedProjectTabs.find(tab => canViewTab(tab) && (workspace.project.value.canReadContent || tab === 'overview' || tab === 'records'))
    mountedBomProjectId.value = ''; mountedDocumentsProjectId.value = ''
    if (allowed) projectTab.value = allowed
    else void handleNavigation('tasks')
  }
  if (canNavigate(activeView.value)) visitedViews.value.add(activeView.value)
}, { flush: 'sync' })

async function refreshDocumentTree() {
  if (workspace.loading.value || !workspace.project.value.id) return
  await workspace.reload(workspace.project.value.id)
  if (workspace.ready.value && !workspace.loadError.value) {
    requestWorkspaceLocalState()
    ElMessage.success('设计树和本地工作区已刷新')
  }
}
watch([() => workspace.project.value.id, () => workspace.root.value], () => requestWorkspaceLocalState(), { flush: 'post' })
onMounted(() => {
  if (desktopUiVersion) {
    document.addEventListener('visibilitychange', checkDesktopUiVersion)
    uiVersionTimer = window.setInterval(checkDesktopUiVersion, 120_000)
  }
  window.addEventListener('pdm-refresh-current-bom', refreshCurrentBom)
  window.addEventListener('pdm-open-project', handleProjectNavigation)
  window.addEventListener('pdm-open-version-compare', handleVersionComparisonNavigation)
  window.addEventListener('pdm-workspace-local-state', handleWorkspaceLocalState)
  window.addEventListener('pdm-solidworks-status', handleWorkspaceSolidWorksStatus)
  window.addEventListener(clientVersionEvent, handleClientVersion)
  window.addEventListener(legacyClientVersionEvent, handleClientVersion)
  window.chrome?.webview?.addEventListener('message', handleReviewOverlayAction)
  window.chrome?.webview?.addEventListener('message', handleDesktopNotificationOpen)
  if (desktopAvailable) postDesktopMessage('client-version-request', clientVersionEvent)
  if (desktopAvailable) {
    void refreshWorkspaceEditLock()
    workspaceEditLockTimer = window.setInterval(refreshWorkspaceEditLock, 15_000)
  }
  requestWorkspaceLocalState()
})
watch(() => workspace.authenticated.value, checkDesktopUiVersion)
onBeforeUnmount(() => {
  document.removeEventListener('visibilitychange', checkDesktopUiVersion)
  window.clearInterval(uiVersionTimer)
  window.removeEventListener('pdm-refresh-current-bom', refreshCurrentBom)
  window.removeEventListener('pdm-open-project', handleProjectNavigation)
  window.removeEventListener('pdm-open-version-compare', handleVersionComparisonNavigation)
  window.removeEventListener('pdm-workspace-local-state', handleWorkspaceLocalState)
  window.removeEventListener('pdm-solidworks-status', handleWorkspaceSolidWorksStatus)
  window.removeEventListener(clientVersionEvent, handleClientVersion)
  window.removeEventListener(legacyClientVersionEvent, handleClientVersion)
  window.chrome?.webview?.removeEventListener?.('message', handleReviewOverlayAction)
  window.chrome?.webview?.removeEventListener?.('message', handleDesktopNotificationOpen)
  window.clearInterval(workspaceEditLockTimer)
  workspaceEditLockRequest?.abort()
  stopSystemThemeWatch()
  if (document.documentElement.dataset.pdmTheme === theme.value) delete document.documentElement.dataset.pdmTheme
})

async function login(username: string, password: string, rememberCredentials: boolean, newPassword?: string) {
  await workspace.login(username, password, rememberCredentials, newPassword)
}

async function switchProject(projectId: string) {
  if (switchingProjectId.value || projectId === workspace.project.value.id) return
  switchingProjectId.value = projectId
  const requestedTab = projectTab.value
  const pendingSwitch = openManagedProject(projectId, requestedTab)
  projectSwitchPromise = pendingSwitch
  try {
    await pendingSwitch
  } finally {
    if (projectSwitchPromise === pendingSwitch) projectSwitchPromise = null
    switchingProjectId.value = ''
  }
}

async function openVersionDocument(documentId: string) {
  if (!workspace.selectDocument(documentId)) {
    ElMessage.warning('该图档不在当前引用树中，暂不能发起版本对比')
    return
  }
  await workspace.openVersionDrawer()
}

async function runOperation(action: () => Promise<unknown>, success: string) {
  try { await action(); ElMessage.success(success) }
  catch (error) { ElMessage.error(error instanceof Error ? error.message : '操作失败') }
}

async function exportWearPartBom(includeDrawings: boolean) {
  try {
    const hasDrawings = await workspace.exportWearPartBomFile(includeDrawings)
    if (includeDrawings && !hasDrawings) {
      ElMessage.info('没有可打包的 2D PDF，已导出 Excel。具体原因见「图纸清单」。')
    } else {
      ElMessage.success(hasDrawings ? '易损件 BOM 和 2D PDF 已打包导出' : '易损件 BOM 已导出')
    }
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '易损件 BOM 导出失败')
  }
}

async function refreshInboxManually() {
  const refreshed = await workspace.loadMyApprovalTasks()
  if (workspace.approvalInboxNotice.value) ElMessage.warning(workspace.approvalInboxNotice.value)
  else if (refreshed) ElMessage.success('待办任务已刷新')
}

function versionStatus(status: 'Work' | 'Released' | 0 | 1) {
  return status === 'Released' || status === 1 ? '正式版' : '工作版'
}

function propertyChangeKind(kind: string | number) {
  return typeof kind === 'string' ? kind : ['新增', '删除', '修改'][kind] ?? String(kind)
}

function referenceChangeKind(kind: string | number) {
  return typeof kind === 'string' ? kind : ['新增零件', '删除零件', '替换文件', '移动', '配置变化', '数量变化', '状态变化'][kind] ?? String(kind)
}

function bomChangeKind(kind: string | number) {
  return typeof kind === 'string' ? kind : ['物料新增', '物料删除', '数量变化', '材料变化', '规格变化', '版本变化'][kind] ?? String(kind)
}

async function restoreSelectedVersion() {
  if (!canRestoreDocumentVersion.value || !workspace.leftVersionId.value) return
  try {
    await workspace.restoreVersion(workspace.leftVersionId.value, restoreNote.value)
    ElMessage.success('已从历史版本创建新的工作版本，当前文件未被覆盖')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '历史版本恢复失败')
  }
}

async function withdrawCurrentPackage(releasePackageId: string) {
  const release = workspace.releasePackages.value.find(item => item.id === releasePackageId)
  const outside = release?.scope === 'PlannedOutsidePurchase'
  const failed = release?.state === '发布失败'
  try {
    const { value } = await ElMessageBox.prompt(outside ? '请填写撤回原因。撤回后计划外购买恢复为草稿，不影响设备 BOM 和图档。' : failed ? '请填写退回原因。发布包将恢复为草稿，可重新编辑并审批；原失败原因和审批记录保留在操作记录中。' : '请填写撤回原因。撤回后发布包回到草稿，相关图档恢复为工作中。', failed ? '退回草稿' : '撤回审批', {
      confirmButtonText: '确认撤回', cancelButtonText: '取消', inputPattern: /\S+/, inputErrorMessage: '撤回原因不能为空', type: 'warning',
    })
    await workspace.withdrawPackage(releasePackageId, value)
    ElMessage.success(outside ? '计划外购买已撤回，可重新编辑草稿。' : failed ? '发布包已退回草稿，可修改后重新审批' : '审批已撤回，相关图档已恢复为工作中')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : failed ? '退回草稿失败' : '撤回审批失败')
  }
}

async function obsoleteSelectedDocument() {
  try {
    const { value } = await ElMessageBox.prompt('作废后该图档不能再获取编辑权限。请填写可追溯的作废原因。', '作废图档', {
      confirmButtonText: '确认作废', cancelButtonText: '取消', inputPattern: /\S+/, inputErrorMessage: '作废原因不能为空', type: 'warning',
    })
    await workspace.obsoleteSelectedDocument(value)
    ElMessage.success('图档已受控作废')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '作废图档失败')
  }
}

async function releaseSelectedWorkspacePermission() {
  const lock = selectedWorkspaceLock.value
  if (!lock?.sessionId || !workspaceReleaseAvailable.value || workspaceReleasePending.value || workspace.operationPending.value) return
  const { documentId, projectId, sessionId, checkedOutAt, fileName } = lock
  const offline = canReleaseOffline(lock)
  const context = navigationContextKey.value
  workspaceReleasePending.value = true
  try {
    const { value } = await ElMessageBox.prompt(`释放 ${fileName} 的编辑权限。未存档的修改保留在原编辑人电脑，请填写释放原因。`, '释放权限', {
      confirmButtonText: '确认释放', confirmButtonClass: 'pdm-danger-action', cancelButtonText: '取消', inputType: 'textarea', type: 'warning',
      inputValidator: reason => !reason?.trim() ? '释放原因不能为空' : reason.trim().length > 500 ? '释放原因不能超过 500 字' : true,
    })
    const currentLock = selectedWorkspaceLock.value
    if (context !== navigationContextKey.value || currentLock?.sessionId !== sessionId || currentLock.checkedOutAt !== checkedOutAt
      || currentLock.documentId !== documentId || currentLock.projectId !== projectId
      || (offline ? !canReleaseOffline(currentLock) : !currentLock.canEmergencyRelease)) {
      ElMessage.warning('图档或编辑权限状态已变化，请核对后重试。')
      return
    }
    if (offline) await workspace.forceReleaseEditLock(documentId, value.trim(), { sessionId, checkedOutAt })
    else await workspace.emergencyReleaseEditLock(documentId, sessionId, checkedOutAt, value.trim())
    if (context === navigationContextKey.value && projectId === workspace.project.value.id) {
      workspaceEditLockRequest?.abort()
      workspaceEditLockRequest = undefined
      if (selectedWorkspaceLock.value?.documentId === documentId && selectedWorkspaceLock.value.sessionId === sessionId) workspaceEditLock.value = undefined
      await workspace.refreshOpenProjectDocuments(true)
    }
    ElMessage.success('图档编辑权限已释放')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error && /[\u3400-\u9fff]/.test(error.message) ? error.message : '释放图档编辑权限失败，请刷新图档后核对。')
  } finally {
    workspaceReleasePending.value = false
    void refreshWorkspaceEditLock()
  }
}

function selectDrawingReviewDocument(documentId: string) {
  const document = workspace.managedDocuments.value.find(item => item.id === documentId)
  if (document) workspace.setDocumentFilter(document.kind === 'Drawing' ? 'drawing' : 'model')
  if (!workspace.selectDocument(documentId)) ElMessage.warning('审核图档不在当前项目设计树中')
}

async function createDrawingReviewFromDocuments(modelDocumentIds: string[] | null, assignedReviewers: string[]) {
  await workspace.createDrawingReview(modelDocumentIds, assignedReviewers)
  drawingReviewPackageId.value = workspace.drawingReviews.value[0]?.id ?? ''
}

function handleReviewOverlayAction(event: MessageEvent) {
  const message = event.data as {
    type?: string
    payload?: {
      action?: string
      packageId?: string
      documentId?: string
      markupId?: string
      itemId?: string
      input?: AddDrawingReviewMarkupInput
      target?: DrawingReviewTarget
      decision?: DrawingReviewDecision
      comment?: string
      reason?: string
      modelDocumentIds?: string[] | null
      assignedReviewers?: string[]
      entries?: Array<{ packageId: string; itemId: string }>
      decisionEntries?: DrawingReviewBatchEntry[]
      collapsed?: boolean
    }
  } | undefined
  if (message?.type !== 'review-overlay-action' || !message.payload?.action) return
  const payload = message.payload
  switch (payload.action) {
    case 'state-ready':
      postDesktopMessage('review-overlay-state', drawingReviewOverlayState.value)
      break
    case 'decide-batch':
      if (payload.decisionEntries?.length) void runOperation(() => decideDrawingReviewBatch(payload.decisionEntries!), '批量审批已提交')
      break
    case 'resubmit-batch':
      if (payload.entries?.length) void runOperation(async () => {
        for (const entry of payload.entries!) await workspace.resubmitDrawingReviewItem(entry.packageId, entry.itemId)
      }, '退回图纸已重新提交审核')
      break
    case 'update-package':
      drawingReviewPackageId.value = payload.packageId ?? ''
      break
    case 'collapse':
      drawingReviewPanelCollapsed.value = payload.collapsed ?? true
      break
    case 'create':
      if (payload.modelDocumentIds === null || payload.modelDocumentIds?.length) void runOperation(() => createDrawingReviewFromDocuments(payload.modelDocumentIds ?? null, payload.assignedReviewers ?? []), '图纸审核单已创建，等待审核')
      break
    case 'refresh':
      void runOperation(workspace.refreshDrawingReviews, '图纸审核状态已刷新')
      break
    case 'refresh-candidates':
      void runOperation(workspace.refreshDrawingReviews, '审核范围已刷新')
      break
    case 'withdraw':
      if (payload.packageId && payload.reason) void runOperation(() => workspace.withdrawDrawingReview(payload.packageId!, payload.reason!), '图纸审核已撤销，编辑锁已释放')
      break
    case 'abandon-writebacks':
      if (payload.packageId && payload.reason) void runOperation(() => workspace.abandonDrawingReviewWritebacks(payload.packageId!, payload.reason!), '已放弃写入审核标记，审核单完成、图档编辑锁已释放')
      break
    case 'select-document':
      if (payload.documentId) selectDrawingReviewDocument(payload.documentId)
      break
    case 'add-markup':
      if (payload.packageId && payload.input) void runOperation(() => workspace.addDrawingReviewMarkup(payload.packageId!, payload.input!), '图纸批注已保存')
      break
    case 'resolve-markup':
      if (payload.packageId && payload.markupId) void runOperation(() => workspace.resolveDrawingReviewMarkup(payload.packageId!, payload.markupId!), '图纸批注已关闭')
      break
    case 'decide':
      if (payload.packageId && payload.itemId && payload.target && payload.decision) {
        void runOperation(
          () => workspace.decideDrawingReviewTarget(payload.packageId!, payload.itemId!, payload.target!, payload.decision!, payload.comment ?? ''),
          payload.decision === 'Approve' ? '审核结果已记录' : '图纸已退回待修改',
        )
      }
      break
    case 'decide-supervisor':
      if (payload.packageId && payload.decision) void runOperation(
        () => workspace.decideDrawingReviewSupervisor(payload.packageId!, payload.decision!, payload.comment ?? ''),
        payload.decision === 'Approve' ? '已批准' : '图纸已退回待修改',
      )
      break
  }
}

watch([projectTab, () => workspace.project.value.id], () => {
  drawingReviewPanelCollapsed.value = true
}, { flush: 'sync', immediate: true })

watch(activeView, (view, previousView) => {
  if (previousView === 'workspace' && view !== 'workspace' && projectTab.value === 'documents') {
    postDesktopMessage('preview-host-hide')
  }
}, { flush: 'sync' })

async function openWhereUsedParent(projectId: string, parentDocumentId: string) {
  workspace.whereUsedDrawerOpen.value = false
  await openManagedProject(projectId, 'documents')
  if (!workspace.selectDocument(parentDocumentId)) ElMessage.warning('父装配体不在当前设计树中')
}
const adminSettingsReady = ref(false)
const adminSettingsPending = ref(false)
const adminSettingsError = ref('')
async function loadAdminSettings() {
  if (adminSettingsPending.value) return
  adminSettingsPending.value = true
  adminSettingsError.value = ''
  try {
    adminSettingsReady.value = await workspace.loadAdminSettings()
  } catch {
    adminSettingsError.value = '系统设置读取失败，请重试。'
  } finally {
    adminSettingsPending.value = false
  }
}
watch([activeView, canManageSystem, workspace.authenticated], ([view, allowed, signedIn]) => {
  if (!signedIn) adminSettingsReady.value = false
  if (view === 'admin' && allowed && signedIn) void loadAdminSettings()
}, { immediate: true })

</script>

<template>
  <el-dialog :model-value="!!electricalTask" :title="electricalTask?.electricalDrawingApproval ? '电气图纸审批' : electricalTask?.electricalApproval ? '电气 BOM 审批' : '待办审批'"
    :width="electricalTask?.electricalDrawingApproval ? 'min(1680px, calc(100vw - 24px))' : 'min(1020px, 96vw)'" destroy-on-close
    :close-on-click-modal="false" :close-on-press-escape="false" :show-close="false">
    <ElectricalApprovalTask v-if="electricalTask" :key="electricalTask.id" :task="electricalTask" :token="workspace.getAccessToken()"
      @back="electricalTaskId = ''" @done="finishElectricalApproval(false, $event)" @invalid="finishElectricalApproval(true)" />
  </el-dialog>
  <el-dialog :model-value="!!bonusApprovalProjectId" title="项目奖金" width="94%" destroy-on-close :close-on-click-modal="false" @update:model-value="(value: boolean) => { if (!value) bonusApprovalProjectId = '' }"><ProjectBonusManager v-if="bonusApprovalProjectId" :project-id="bonusApprovalProjectId" :token="workspace.getAccessToken()" @updated="workspace.loadMyApprovalTasks" /></el-dialog>
  <el-dialog :model-value="!!expenseApprovalProjectId" title="费用申请审批" width="94%" destroy-on-close :close-on-click-modal="false" @update:model-value="(value: boolean) => { if (!value) expenseApprovalProjectId = '' }">
    <ExpenseRequests v-if="expenseApprovalProjectId" :key="expenseApprovalProjectId" :project-id="expenseApprovalProjectId" :requested-id="expenseApprovalRequestId" :token="workspace.getAccessToken()" @updated="workspace.loadMyApprovalTasks" />
  </el-dialog>
  <div class="pdm-app-shell" :class="`theme-${theme}`" :data-pdm-preference-scope="navigationContextKey" :data-project-print-allowed="canProjectOperation('print')">
    <div v-if="!workspace.authInitialized.value" class="pdm-session-restoring" role="status" aria-label="正在恢复登录状态">
      <span class="pdm-session-restoring__spinner" aria-hidden="true" />
      <span>正在恢复登录状态…</span>
    </div>
    <LoginView
      v-else-if="!workspace.authenticated.value"
      compact
      class="pdm-login-page"
      aria-label="未登录主页"
      :pending="workspace.loginPending.value"
      :error="workspace.loginError.value"
      :online="workspace.serviceOnline.value"
      :initial-password-change-required="workspace.initialPasswordChangeRequired.value"
      @submit="login"
      @cancel-initial-password-change="workspace.cancelInitialPasswordChange"
    />
    <div v-else class="pdm-app-body" :class="{ 'is-sidebar-collapsed': sidebarCollapsed }">
      <SideNav
        :active="activeNav"
        :visible-keys="visibleNavigationKeys"
        :approval-count="taskInboxCount"
        :material-count="materialNoticeCount"
        :work-hours-count="workHoursReminder.count.value"
        :can-manage-system="canManageSystem"
        :can-view-materials="workspace.hasPermission('material.view')"
        :collapsed="sidebarCollapsed"
        :token="workspace.getAccessToken()"
        @navigate="handleSidebarNavigation"
      />
      <section class="pdm-shell-content">
        <AppHeader
          :activity-token="workspace.getAccessToken()"
          :can-bind-ding-talk="workspace.hasPermission('account.dingtalk.bind')"
          @open-activity="openProjectActivity"
          :can-open-calendar="canNavigate('project-calendar')"
          @open-calendar="handleNavigation('project-calendar')"
          :online="workspace.serviceOnline.value"
          :user-name="workspace.currentUser.value"
          :username="workspace.currentUsername.value"
          :role="workspace.currentRole.value"
          :roles="workspace.currentRoles.value"
          :company-name="companyName"
          :active-company-id="workspace.activeCompanyId.value"
          :accessible-companies="workspace.accessibleCompanies.value"
          :notification-count="notificationCount"
        :theme="theme"
        :sidebar-collapsed="sidebarCollapsed"
          :profile="workspace.currentProfile.value"
          :on-save-profile="workspace.saveMyProfile"
          :on-change-password="workspace.changeMyPassword"
          :desktop-available="desktopAvailable"
          @logout="workspace.logout"
          @notifications="messageDrawerOpen = true"
          @notification-reminders-changed="workspace.refreshNotificationReminders"
        @company="workspace.switchCompany"
        @theme="selectTheme"
        @toggle-sidebar="toggleSidebar"
        >
          <template #quick-actions><QuickCommand v-if="workspace.authenticated.value" :token="workspace.getAccessToken()" :company-id="workspace.activeCompanyId.value" :can-search-projects="canNavigate('project-center')" :can-search-materials="workspace.hasPermission('material.view')" :items="commandItems" @choose="chooseCommand" /></template>
        </AppHeader>
        <el-drawer v-model="messageDrawerOpen" class="pdm-message-drawer" title="消息" size="920px" append-to-body>
          <MyTasks v-if="messageDrawerOpen" messages-first :inbox="taskInbox" :on-complete-todo="workspace.completeTodo" :plan-todos="workspace.planTodos.value" @open-plan-task="openPlanTodo"
            :display-modes="false"
            :tasks="workspace.myApprovalTasks.value"
            :notifications="workspace.notifications.value"
            :stock-alert-groups="workspace.stockAlertGroups.value"
            :on-load-stock-alert-day="workspace.readStockAlertDay"
            :on-mark-stock-alert-day-read="workspace.markStockAlertDayRead"
            :material-code-tasks="materialApprovalNotices"
            :program-template-tasks="workspace.programTemplateTasks.value"
            :locks="workspace.editLocks.value"
            :password-reset-tasks="workspace.passwordResetTasks.value"
            :pending="workspace.operationPending.value"
            :on-request-release="workspace.requestEditLockRelease"
            :on-force-release="workspace.forceReleaseEditLock" :on-emergency-release="workspace.emergencyReleaseEditLock"
            :on-reset-password="workspace.resetRequestedPassword"
            :on-mark-all-notifications-read="workspace.markAllNotificationsRead"
            @refresh="refreshInboxManually"
            @assigned="id => { messageDrawerOpen = false; openInboxApproval(id) }"
            @open="(projectId, releasePackageId) => { messageDrawerOpen = false; openReleasePackage(projectId, releasePackageId) }"
            @open-validation-plan="(projectId, qualityAcceptance) => { messageDrawerOpen = false; openValidationPlan(projectId, qualityAcceptance) }"
            @open-notification="async notification => { messageDrawerOpen = false; await openNotification(notification) }"
            @open-stocked-materials="() => { messageDrawerOpen = false; handleNavigation('stocked-materials') }"
            @open-material-approvals="() => { messageDrawerOpen = false; openMaterialApprovals() }"
            @open-program-template="templateId => { messageDrawerOpen = false; openProgramTemplate(templateId) }"
          />
        </el-drawer>
        <NotificationPopup
          v-if="notificationPopupItems.length" :notifications="notificationPopupItems"
          :closing-ids="closingPopupIds" :failed-close-id="failedPopupCloseId"
          @open="openNotificationPopup" @dismiss="closeNotificationPopup"
        />
        <main :key="navigationContextKey" class="pdm-main" :class="{ 'is-project-workspace': activeView === 'workspace' }">
        <section v-if="workspace.loading.value && !activePageReady" class="pdm-panel pdm-workspace-state pdm-loading-page" aria-live="polite">
          <SquareLoader label="正在加载权限内项目和待办任务" />
          <div class="pdm-loading-copy"><h1>正在读取PLM数据</h1>
          <p>正在加载权限内项目和待办任务…</p></div>
        </section>
        <section v-else-if="workspace.loadError.value && !activePageReady" class="pdm-panel pdm-workspace-state is-error" role="alert">
          <h1>数据加载失败</h1>
          <p>{{ workspace.loadError.value }}</p>
          <div class="pdm-state-actions">
            <button type="button" class="pdm-primary-action" @click="workspace.reload()">重新加载</button>
            <button type="button" class="pdm-secondary-action" @click="workspace.logout">重新登录</button>
          </div>
        </section>
        <template v-else-if="activePageReady">
        <section v-if="workspace.loadError.value" class="pdm-panel pdm-module-error" role="alert">
          <strong>部分数据刷新失败</strong><span>{{ workspace.loadError.value }}</span>
          <button type="button" @click="workspace.reload()">重试</button>
        </section>
        <section v-if="activeView === 'tasks' && workspace.approvalInboxNotice.value" class="pdm-panel pdm-module-error" role="status">
          <strong>待办刷新提醒</strong><span>{{ workspace.approvalInboxNotice.value }}</span>
          <button type="button" @click="refreshInboxManually">重试</button>
        </section>
        <section v-if="activeView === 'project-center'" class="pdm-panel pdm-workspace-state pdm-loading-page" aria-live="polite" aria-label="正在打开项目中心">
          <SquareLoader label="正在打开最近项目" />
          <div class="pdm-loading-copy"><h1>正在打开项目中心</h1>
          <p>{{ projectCenterOpening ? '正在读取最近打开或负责的项目…' : '正在准备项目数据…' }}</p></div>
        </section>
        <el-tabs v-if="activeNavigationTabs.length" :key="activeNav" :model-value="activeView" class="pdm-settings-tabs pdm-navigation-tabs" @tab-change="handleNavigationTabChange">
          <el-tab-pane v-for="tab in activeNavigationTabs" :key="tab.key" :name="tab.key" :label="tab.label" />
        </el-tabs>
        <div v-if="visitedViews.has('projects')" v-show="activeView === 'projects'" class="pdm-navigation-page" data-navigation-page="projects">
        <ProjectManager
          :token="workspace.getAccessToken()"
          :projects="workspace.projects.value"
          :numbering-options="workspace.projectNumberingOptions.value"
          :customers="workspace.customers.value"
          :users="workspace.users.value"
          :organization-directory="workspace.organizationDirectory.value"
          :current-username="workspace.currentUsername.value"
          :administrator="workspace.hasPermission('settings.storage.manage')"
          :can-create="workspace.hasPermission('project.create')"
          :can-import-history="workspace.hasPermission('project.history.import')"
          :active-company-id="workspace.activeCompanyId.value"
          :active-company-name="workspace.activeCompanyName.value"
          :can-edit="workspace.hasPermission('project.edit')"
          :can-delete="workspace.hasPermission('project.delete')"
          :can-create-subproject="workspace.hasPermission('project.child.create')"
          :pending="workspace.operationPending.value"
          :on-create="workspace.createProject"
          :on-create-subproject="workspace.createSubproject"
          :on-update-project="workspace.updateProject"
          :on-delete-project="workspace.deleteProject"
          :on-update-execution-unit="workspace.updateProjectExecutionUnit"
          :on-update-main-staffing="workspace.updateMainProjectStaffing"
          :on-update-designers="workspace.updateChildProjectDesigners"
          :on-update-child-manager="workspace.updateChildProjectManager"
          @open="openManagedProject"
          @imported="workspace.refreshProjectSummaries"
        />
        </div>
        <div v-if="visitedViews.has('project-applications')" v-show="activeView === 'project-applications'" class="pdm-navigation-page" data-navigation-page="project-applications">
          <ProjectApplications :key="workspace.activeCompanyId.value" :token="workspace.getAccessToken()" :current-username="workspace.currentUsername.value"
            :active="activeView === 'project-applications'" :requested-id="requestedApplicationId" :can-open-project="canOpenApplicationProject" :open-project="openApplicationProject" @open="openManagedProject" @changed="async () => { await workspace.refreshProjectSummaries(); await workspace.loadMyApprovalTasks() }" />
        </div>
        <div v-if="visitedViews.has('project-calendar')" v-show="activeView === 'project-calendar'" class="pdm-navigation-page" data-navigation-page="project-calendar">
        <ProjectCalendar @todos-changed="workspace.loadMyApprovalTasks" @open-notification="openNotification"
          :users="workspace.users.value"
          :token="workspace.getAccessToken()"
          :current-username="workspace.currentUsername.value"
          :company-id="workspace.activeCompanyId.value"
          @open="(projectId, tab, taskId) => { requestedPlanTaskId = taskId; tab === 'quality-records' ? openValidationPlan(projectId, true, 'customer') : tab === 'validation-plan' ? openValidationPlan(projectId, true) : openManagedProject(projectId, tab) }"
        />
        </div>
        <div v-if="visitedViews.has('project-reports')" v-show="activeView === 'project-reports'" class="pdm-navigation-page" data-navigation-page="project-reports">
          <ProjectReportPage @locate="locateMaterial"
            :company-name="companyName"
            :active="activeView === 'project-reports'"
            :token="workspace.getAccessToken()"
            :company-id="workspace.activeCompanyId.value"
            :current-username="workspace.currentUsername.value"
            @open="(projectId, tab) => tab === 'quality-records' ? openValidationPlan(projectId, true, 'customer') : openManagedProject(projectId, tab)"
          />
        </div>
        <div v-if="visitedViews.has('project-workbench')" v-show="activeView === 'project-workbench'" class="pdm-navigation-page" data-navigation-page="project-workbench">
        <ProjectWorkbench
          :active="activeView === 'project-workbench'"
          :organization-units="workspace.organizationDirectory.value.units"
          :organization-directory="workspace.organizationDirectory.value"
          :can-view-all-workbench="workspace.hasPermission('workbench.all')"
          :users="workspace.users.value"
          :projects="workspace.projects.value"
          :token="workspace.getAccessToken()"
          :current-username="workspace.currentUsername.value"
          :company-id="workspace.activeCompanyId.value"
          :can-use-manager-view="workspace.hasPermission('workbench.view.manager')"
          :prefer-managed-projects="workspace.hasRole('ProjectManager')"
          :show-company-review-entry="canOpenCompanyReview"
          :company-review-revision="qualityThemeRevision"
          @open-release="openReleasePackage"
          @open-company-review="openCompanyReview"
          @open="(projectId, tab, taskId) => { requestedPlanTaskId = taskId; tab === 'quality-records' ? openValidationPlan(projectId, true, 'customer') : tab === 'validation-plan' ? openValidationPlan(projectId, true) : openManagedProject(projectId, tab) }"
        />
        </div>
        <div v-if="activeView === 'ai-assistant' && canNavigate('ai-assistant')" class="pdm-navigation-page" data-navigation-page="ai-assistant">
          <AiAssistant :key="navigationContextKey" :token="workspace.getAccessToken()" @open-source="source => source.projectId ? openManagedProject(source.projectId, source.kind === 'bom' ? 'bom' : 'overview') : handleNavigation('materials')" />
        </div>
        <div v-if="activeView === 'purchase-analysis' && canNavigate('purchase-analysis')" class="pdm-navigation-page" data-navigation-page="purchase-analysis">
          <PurchaseAnalysis :key="navigationContextKey" :token="workspace.getAccessToken()" />
        </div>
        <div v-if="visitedViews.has('design-tools') && canNavigate('design-tools')" v-show="activeView === 'design-tools'" class="pdm-navigation-page" data-navigation-page="design-tools">
          <DesignTools :key="navigationContextKey" :scope="navigationContextKey" :token="workspace.getAccessToken()" :author="workspace.currentUser.value"
            :active="activeView === 'design-tools'"
            :company-name="companyName" :projects="workspace.projects.value" :customers="workspace.customers.value" />
        </div>
        <div v-if="activeView === 'quality-review' && canNavigate('quality-review')" class="pdm-navigation-page" data-navigation-page="quality-review">
          <QualityReviewWorkbench :show-company-review-entry="canOpenCompanyReview" :company-review-revision="qualityThemeRevision" @open-company-review="openCompanyReview" :key="navigationContextKey" :token="workspace.getAccessToken()" :company-id="workspace.activeCompanyId.value" @open-issue="openQualityIssue" @updated="workspace.refreshApprovalInbox()" />
        </div>
        <div v-if="activeView === 'workshop-layout' && canNavigate('workshop-layout')" class="pdm-navigation-page" data-navigation-page="workshop-layout">
          <WorkshopLayout :key="navigationContextKey" :token="workspace.getAccessToken()" />
        </div>
        <div v-if="activeView === 'spare-parts' && canNavigate('spare-parts')" class="pdm-navigation-page" data-navigation-page="spare-parts">
          <SparePartWorkbench :key="navigationContextKey" :token="workspace.getAccessToken()" />
        </div>
        <div v-if="visitedViews.has('production-drawings') || visitedViews.has('production-external')" v-show="productionActive" class="pdm-navigation-page" :data-navigation-page="productionArea === 'external' ? 'production-external' : 'production-drawings'">
        <ProductionWorkbench :area="productionArea" :active="productionActive" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value" :permissions="workspace.currentPermissions.value" />
        </div>
        <div v-if="visitedViews.has('work-hours')" v-show="activeView === 'work-hours'" class="pdm-navigation-page" data-navigation-page="work-hours">
          <WorkHoursManager :token="workspace.getAccessToken()" :company-id="workspace.activeCompanyId.value" :active="activeView === 'work-hours'" :settings-revision="workHoursSettingsRevision" :can-view-report="workspace.hasPermission('work-hours.report.view')" @changed="workHoursReminder.refresh" />
        </div>
        <div v-if="visitedViews.has('tasks')" v-show="activeView === 'tasks'" class="pdm-navigation-page" data-navigation-page="tasks">
        <MyTasks :key="workspace.currentUsername.value + workspace.activeCompanyId.value" v-model:view-mode="taskInboxView" :inbox="taskInbox" :on-complete-todo="workspace.completeTodo" :plan-todos="workspace.planTodos.value" @open-plan-task="openPlanTodo"
          @assigned="openInboxApproval"
          :tasks="workspace.myApprovalTasks.value" :notifications="workspace.notifications.value" :material-code-tasks="materialApprovalNotices" :program-template-tasks="workspace.programTemplateTasks.value" :locks="workspace.editLocks.value" :password-reset-tasks="workspace.passwordResetTasks.value" :pending="workspace.operationPending.value" :on-request-release="workspace.requestEditLockRelease" :on-force-release="workspace.forceReleaseEditLock" :on-emergency-release="workspace.emergencyReleaseEditLock" :on-reset-password="workspace.resetRequestedPassword" :on-mark-all-notifications-read="workspace.markAllNotificationsRead"
          :stock-alert-groups="workspace.stockAlertGroups.value" :on-load-stock-alert-day="workspace.readStockAlertDay" :on-mark-stock-alert-day-read="workspace.markStockAlertDayRead"
          @refresh="refreshInboxManually" @open="openReleasePackage" @open-validation-plan="openValidationPlan" @open-notification="openNotification" @open-stocked-materials="handleNavigation('stocked-materials')" @open-material-approvals="openMaterialApprovals" @open-program-template="openProgramTemplate" />
        </div>
        <div v-if="visitedViews.has('program-templates')" v-show="activeView === 'program-templates'" class="pdm-navigation-page" data-navigation-page="program-templates">
        <ProgramTemplateLibrary
          :token="workspace.getAccessToken()"
          :username="workspace.currentUsername.value"
          :permissions="workspace.currentPermissions.value"
          :requested-template-id="requestedProgramTemplateId"
          @tasks-changed="workspace.loadMyApprovalTasks"
        />
        </div>
        <div v-if="visitedViews.has('materials')" v-show="activeView === 'materials'" class="pdm-navigation-page" data-navigation-page="materials">
        <MaterialManagement
          :can-manage-validation="workspace.hasPermission('material.validation-links.manage') && workspace.hasPermission('material.view')"
          :can-receive-notices="workspace.canReceiveMaterialNotifications.value"
          :token="workspace.getAccessToken()"
          :can-edit="workspace.hasPermission('material.manage')"
          :can-create="workspace.hasPermission('material.apply') || workspace.hasPermission('material.manage')"
          :can-approve="workspace.hasPermission('material.manage')"
          :can-decide-material-code="workspace.hasPermission('approval.decide')"
          :can-approve-material-node="workspace.hasPermission('material.code.approve')"
          :can-manage-integration="workspace.hasPermission('settings.storage.manage')"
          :can-view-relations="workspace.hasPermission('material-relation.view')"
          :can-change-relation-activity="workspace.hasPermission('material-relation.activity')"
          :can-delete-relation-drafts="workspace.hasPermission('material-relation.delete')"
          :can-delete-kit-drafts="workspace.hasPermission('engineering-kit.delete') && workspace.hasPermission('standard-library.view')"
          :can-manage-relations="workspace.hasPermission('material-relation.manage')"
          :can-publish-relations="workspace.hasPermission('material-relation.publish')"
          :can-manage-kits="workspace.hasPermission('standard-library.manage')"
          :can-view-kits="workspace.hasPermission('standard-library.view') || workspace.hasPermission('standard-library.manage')"
          :can-view-bom-headers="workspace.hasPermission('project.view')"
          :active="activeView === 'materials'"
          :requested-tab="materialRequestedTab"
          @notice-counts-change="updateMaterialNoticeCount"
        />
        </div>
        <div v-if="visitedViews.has('standard-library')" v-show="activeView === 'standard-library'" class="pdm-navigation-page" data-navigation-page="standard-library">
        <StandardLibrary
          :can-manage-validation="workspace.hasPermission('material.validation-links.manage') && workspace.hasPermission('material.view')"
          :token="workspace.getAccessToken()"
          :active="activeView === 'standard-library'"
          :can-manage="workspace.hasPermission('standard-library.manage')"
          :can-edit="workspace.hasPermission('material.manage')"
        />
        </div>
        <div v-if="visitedViews.has('stocked-materials')" v-show="activeView === 'stocked-materials'" class="pdm-navigation-page" data-navigation-page="stocked-materials">
          <StockedMaterials :shortage-request="shortageRequest" :key="workspace.activeCompanyId.value" :token="workspace.getAccessToken()" :active="activeView === 'stocked-materials'" :can-manage="workspace.hasPermission('stock.manage')" :include-inactive-categories="workspace.hasPermission('standard-library.manage')" />
        </div>
        <div v-if="visitedViews.has('standard-structure')" v-show="activeView === 'standard-structure'" data-navigation-page="standard-structure" class="pdm-navigation-page">
          <StandardStructureLibrary :token="workspace.getAccessToken()" :projects="workspace.projects.value" :can-reference="workspace.hasPermission('bom.mechanical.edit')" :active="activeView === 'standard-structure'" />
        </div>
        <div v-if="canManageSystem && visitedViews.has('admin')" v-show="activeView === 'admin'" class="pdm-navigation-page" data-navigation-page="admin">
        <div v-if="adminSettingsPending" role="status">正在读取系统设置…</div>
        <div v-else-if="adminSettingsError" role="alert">{{ adminSettingsError }} <button type="button" @click="loadAdminSettings">重试</button></div>
        <SystemManagement v-if="adminSettingsReady" v-show="!adminSettingsPending && !adminSettingsError"
          ref="systemManagement"
          :active="activeView === 'admin'"
          :drawing-conversion-request="drawingConversionRequest"
          :token="workspace.getAccessToken()"
          :customers="workspace.customers.value"
          :crm-integration-settings="workspace.crmIntegrationSettings.value"
          :settings="workspace.systemSettings.value"
          :equipment-types="workspace.equipmentTypes.value"
          :numbering-options="workspace.projectNumberingOptions.value"
          :organization-directory="workspace.organizationDirectory.value"
          :role-permission-directory="workspace.rolePermissionDirectory.value"
          :active-organization-id="systemOrganizationId"
          :company-id="workspace.activeCompanyId.value"
          :permissions="workspace.currentPermissions.value"
          :current-username="workspace.currentUsername.value"
          :project-id="workspace.project.value.id"
          :administrator="workspace.hasPermission('settings.storage.manage')"
          :platform-administrator="workspace.hasPermission('system.platform.manage')"
          :audit-entries="workspace.auditEntries.value"
          :folder-template="workspace.folderTemplate.value"
          :pending="workspace.operationPending.value"
          :on-save-crm-integration-settings="workspace.saveCrmIntegrationSettings"
          :on-test-crm-integration="workspace.testCrmIntegration"
          :on-sync-crm-customers="workspace.syncCrmCustomers"
          :on-save-settings="workspace.saveSystemSettings"
          :on-save-equipment-type="workspace.saveEquipmentType"
          :on-set-equipment-types-active="workspace.setEquipmentTypesActive"
          :on-update-counters="workspace.updateOrganizationCounters"
          :on-save-organization="workspace.saveProjectOrganization"
          :on-save-unit="workspace.saveOrganizationUnit"
          :on-delete-unit="workspace.deleteOrganizationUnit"
          :on-update-memberships="workspace.updateOrganizationMemberships"
          :on-update-managers="workspace.updateOrganizationUnitManagers"
          :on-save-user="workspace.saveUser"
          :on-reset-user-password="workspace.resetUserPassword"
          :on-deactivate-user="workspace.deactivateUser"
          :on-delete-user="workspace.deleteUser"
          :on-save-folder-template="workspace.saveFolderTemplate"
          :on-update-role-permissions="workspace.updateRolePermissions"
          :on-create-role="workspace.createRole"
          :on-delete-role="workspace.deleteRole"
          @update-active-organization-id="setSystemOrganizationId"
          @work-hours-settings-changed="workHoursSettingsRevision++; workHoursReminder.refresh()"
          @notification-reminders-changed="workspace.refreshNotificationReminders"
          @refresh-audit="runOperation(workspace.loadAuditEntries, '全局审计已刷新')"
        >
          <template #version>
            <SystemVersionInfo
              :version="productVersion"
              :released-at="productReleasedAt"
              :release-note="productReleaseNote"
              :release-history="productReleaseHistory"
              :desktop-version="desktopClientVersion"
              :desktop-ui-version="desktopUiVersion"
              :published-desktop-version="publishedDesktopVersion"
              :solid-works-addin-version="solidWorksAddinVersion"
              @refresh="loadServerVersion"
            />
          </template>
        </SystemManagement>
        </div>
        <section v-if="activeView === 'workspace' && assignedBomRelease && assignedReleaseOnly" class="pdm-project-workspace" aria-label="项目中心 · 发布">
          <AssignedBomRelease :key="assignedBomRelease.id" :task="assignedBomRelease" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value" show-project-heading
            @back="handleNavigation('tasks')" @done="finishAssignedBomRelease(false, $event)" @invalid="finishAssignedBomRelease(true)" />
        </section>
        <section v-else-if="visitedViews.has('workspace')" v-show="activeView === 'workspace'" data-navigation-page="workspace" class="pdm-project-workspace">
          <el-dialog v-if="pendingMaterials" v-model="pendingDetails" title="未发布物料" width="min(1360px,96vw)" append-to-body destroy-on-close>
            <UnreleasedMaterials :project="pendingMaterials" :token="workspace.getAccessToken()" @locate="locateMaterial" @refresh="refreshMaterials(true)" />
          </el-dialog>
          <ProjectWorkspaceHeader :active="activeView === 'workspace'" :reading-active-tab="workspace.loading.value || projectTabPending" :key="projectTabRefreshVersion" :project="workspace.project.value" :projects="workspace.projects.value" :active-tab="projectTab" :can-view-summary="canViewTab('summary')"
            :project-types="workspace.projectNumberingOptions.value.projectTypes" :customers="workspace.customers.value"
            :organization-units="workspace.organizationDirectory.value.units" :company-id="workspace.activeCompanyId.value"
            :release-packages="workspace.releasePackages.value" :release-preview-issues="releasePreviewIssues" :active-project-document-status="activeProjectDocumentStatus" :active-document-counts="workspace.isProjectTabLoaded('documents') ? workspace.documentFilterCounts.value : undefined" :current-username="workspace.currentUsername.value" :switching-project-id="switchingProjectId" :token="workspace.getAccessToken()" :can-copy-content="workspace.hasPermission('project.create')" :can-reset-content="canResetProjectContent" :pending="workspace.operationPending.value" :on-preview-project-copy="workspace.previewProjectCopy" :on-copy-project-content="workspace.copyProjectContent" :on-content-reset-complete="() => workspace.reload(workspace.project.value!.id)" @back="openProjectList" @switch="switchProject" @tab="openProjectTabFromHeader">
            <AssignedBomRelease v-if="projectAssignedBomRelease" :key="projectAssignedBomRelease.id"
              :task="projectAssignedBomRelease" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value"
              @back="handleNavigation('tasks')" @done="finishAssignedBomRelease(false, $event)" @invalid="finishAssignedBomRelease(true)" />
            <section v-else-if="workspace.moduleErrors.value.some(error => projectTab === 'overview' || error.tab === projectTab || (projectTab === 'release' && error.tab === 'bom') || (projectTab === 'bom' && error.tab === 'release') || (projectTab === 'files' && error.tab === 'documents'))" class="pdm-panel pdm-module-error" role="alert">
              <strong>项目模块读取失败</strong>
              <span v-for="error in workspace.moduleErrors.value.filter(error => projectTab === 'overview' || error.tab === projectTab || (projectTab === 'release' && error.tab === 'bom') || (projectTab === 'bom' && error.tab === 'release') || (projectTab === 'files' && error.tab === 'documents'))" :key="error.module">{{ error.module }}：{{ error.message }}</span>
              <button type="button" @click="workspace.reload(workspace.project.value.id)">重试读取</button>
            </section>
            <div v-if="canViewTab(projectTab)" v-show="!projectAssignedBomRelease" class="pdm-project-tab-content">
            <SquareLoader v-if="projectTabPending" overlay show-label label="正在读取页面资料…" />
            <BomManager @set-configurations-saved="refreshMaterials(true)" :pending-materials="pendingMaterials" :pending-filter-request="pendingFilterRequest" :on-pending-details="() => pendingDetails = true" :can-use-material-master="['material.view', 'bom.edit', 'standard-library.view'].some(code => workspace.hasPermission(code))"
              :bom-save-retryable="workspace.bomSaveRetryable.value"
              :approval-tasks="workspace.myApprovalTasks.value" @electrical-task-done="finishElectricalApproval(false, $event)"
              @outside-saved="release => workspace.releasePackages.value = [release, ...workspace.releasePackages.value.filter(item => item.id !== release.id)]"
              :requested-component-bom="requestedComponentBom" @component-bom-handled="requestedComponentBom = undefined" @view-published-drawings="openPublishedDrawings" @release-review-documents="openDocumentReleaseReview" :can-add-spare-parts="workspace.hasPermission('spare-parts.maintain')" :active="activeView === 'workspace' && projectTab === 'bom'" :release-page-active="activeView === 'workspace' && projectTab === 'release' && assignedBomRelease?.projectId !== workspace.project.value.id" @release-preview-attention="(projectId, hasIssue) => { releasePreviewIssues[projectId] = hasIssue }" @release-confirmation="workspace.confirmBomRelease" :drawing-reviews="workspace.drawingReviews.value" :drawing-review-candidates="workspace.drawingReviewCandidates.value" :requested-bom-kind="requestedBomKind" @open-bom="openHierarchyBom" @kind-change="handleBomKindChange" @bom-request-handled="requestedBomKind = undefined" v-if="mountedBomProjectId === workspace.project.value.id && !workspace.moduleErrors.value.some(error => error.tab === 'bom' || ((projectTab === 'release' || projectTab === 'bom') && error.tab === 'release'))" v-show="projectTab === 'bom' || (projectTab === 'release' && assignedBomRelease?.projectId !== workspace.project.value.id)" :source-data="workspace.bomSourceData.value" :source-data-error="workspace.bomSourceDataError.value" :source-data-loaded="workspace.bomSourceDataLoaded.value" :standard="workspace.standardBom.value" :non-standard="workspace.nonStandardBom.value" :unclassified="workspace.unclassifiedBom.value" :electrical="workspace.electricalBom.value" :reference-root="workspace.root.value" :documents="workspace.managedDocuments.value" :document-relations="workspace.documentRelations.value" :validation-rules="workspace.systemSettings.value.validationRules" :release-change-reason-types="workspace.systemSettings.value.releaseChangeReasonTypes" :change-reason-labels="workspace.systemSettings.value.releaseChangeReasonLabels" :formal-supplement-policies="workspace.systemSettings.value.formalSupplementPolicies" :declarations="workspace.bomEmptyDeclarations.value" :versions="workspace.bomVersions.value" :baselines="workspace.bomBaselines.value" :release-packages="workspace.releasePackages.value" :username="workspace.currentUsername.value" :upload-progress="workspace.uploadProgress.value" :operation-error="workspace.operationError.value" :can-manage-release="workspace.project.value.effectiveProjectPermissions?.includes('release.manage') === true" :can-manage-mechanical-release="workspace.project.value.effectiveProjectPermissions?.includes('release.manage') === true && workspace.project.value.effectiveProjectPermissions?.includes('release.mechanical') === true" :can-decide-approval="canApproveReleaseNode(currentProjectCenterPermissions)" :can-emergency-decide="workspace.hasPermission('approval.emergency-substitute')" :requested-release-package-id="requestedReleasePackageId" :pending="workspace.operationPending.value" :editable="bomEditable" :token="workspace.getAccessToken()" :project-id="workspace.project.value.id" :project="workspace.project.value" :projects="workspace.projects.value" :preview-reconciliation="workspace.previewBomFromDrawings" @dirty-change="bomHasUnsavedChanges = $event" @save-multiplier="(kind, multiplier, expected) => runOperation(() => workspace.updateBomMultiplier(kind, multiplier, expected), 'BOM需求数量已保存')" @save="(kind, items, editBase) => runOperation(() => workspace.saveBomItems(kind, items, editBase), items.some(item => item.copiedFromBomItemId) ? 'BOM已保存。复制件独立维护，不回写原图。' : 'BOM已保存')" @import="(kind, file, confirmation) => runOperation(() => workspace.importBomFile(kind, file, confirmation), 'BOM已导入并保存')" @export="kind => runOperation(() => workspace.exportBomFile(kind), 'BOM已导出')" @export-wear-parts="exportWearPartBom" @resolve="(itemId, action, targetKind) => runOperation(() => workspace.resolveBomItem(itemId, action, targetKind), '待处理项已更新，保存BOM后再写回SolidWorks')" @batch-retain="itemIds => runOperation(() => workspace.retainBomItems(itemIds), '所选待处理BOM项已确认保留')" @batch-update="(input) => runOperation(() => workspace.batchUpdateBomItems(input), 'BOM属性已更新，保存BOM后再写回SolidWorks')" @batch-delete="(itemIds, reason) => runOperation(() => workspace.batchDeleteBomItems(itemIds, reason), '所选BOM物料已移入回收站')" @batch-restore="(itemIds, mode) => runOperation(() => workspace.batchRestoreBomItems(itemIds, mode), mode === 'AsManual' ? '所选物料已转为人工物料并恢复' : '所选BOM物料已恢复')" @batch-permanently-delete-manual="itemIds => runOperation(() => workspace.permanentlyDeleteManualBomItems(itemIds), '所选人工来源BOM物料已彻底删除')" @release-exclusion="(itemIds, excluded, reason) => runOperation(() => workspace.setBomReleaseExclusion(itemIds, excluded, reason), excluded ? '所选物料已设为不发布' : '所选物料已恢复发布')" @restore-source="(itemIds) => runOperation(() => workspace.restoreBomItemsFromSource(itemIds), '所选BOM属性已恢复为最新图档源数据；分类与排序保持不变')" @release-create="(input) => runOperation(() => workspace.createPackage(input), '发布草稿已创建，范围与审批模板已固化')" @release-update-draft="(releasePackageId, input) => runOperation(() => workspace.updatePackageDraft(releasePackageId, input), '发布草稿已更新')" @release-delete-draft="releasePackageId => runOperation(() => workspace.deletePackageDraft(releasePackageId), '发布草稿已删除')" @release-upload="(releasePackageId, file) => runOperation(() => workspace.uploadPackageFile(releasePackageId, file), '发包文件已上传并通过SHA-256校验')" @release-submit="releasePackageId => submitReleasePackage(releasePackageId)" @release-withdraw="withdrawCurrentPackage" @release-retry-u9="releasePackageId => runOperation(() => workspace.retryLongLeadU9(releasePackageId), 'BOM料号申请已补建，正式料号齐全后将自动续传U9C')" @release-retry-preview="releasePackageId => runOperation(() => workspace.retryReleasePreview(releasePackageId), '已重新排队，后台将从发布单当前环节继续处理')" @release-decide="(taskId, decision, comment, note) => runOperation(() => workspace.decideApprovalTask(taskId, decision, comment, note), decision === 'Approved' ? '审批已流转' : '发布包已退回')" @release-transfer="(taskId, targetUsername, comment) => runOperation(() => workspace.transferApprovalTask(taskId, targetUsername, comment), '审批已转交')" @release-emergency-decide="(taskId, decision, reason) => runOperation(() => workspace.emergencyDecideApprovalTask(taskId, decision, reason), decision === 'Approved' ? '当前节点已紧急代批并继续流转' : '当前节点已紧急代退回')" @release-request-handled="requestedReleasePackageId = ''" @material-code-changed="workspace.reload(workspace.project.value.id)" />
            <WorkbenchHome
              :active="activeView === 'workspace' && projectTab === 'overview'"
              v-if="projectTab === 'overview'"
              :project="workspace.project.value"
              :projects="workspace.projects.value"
              :users="workspace.users.value"
              :selected="workspace.selectedNode.value"
              :current-username="workspace.currentUsername.value"
              :has-documents="workspace.hasDocuments.value"
              :model-count="workspace.documentFilterCounts.value.model"
              :drawing-count="workspace.documentFilterCounts.value.drawing"
              :bom-pending-count="workspace.unclassifiedBom.value.length"
              :pending-bom-items="[...workspace.standardBom.value.map(item => ({ ...item, kind: 'Standard' as const })), ...workspace.nonStandardBom.value.map(item => ({ ...item, kind: 'NonStandard' as const })), ...workspace.electricalBom.value.map(item => ({ ...item, kind: 'Electrical' as const })), ...workspace.unclassifiedBom.value.map(item => ({ ...item, kind: 'Unclassified' as const }))].filter(item => !item.manuallyExcluded && (item.kind === 'Unclassified' || item.pendingClassification || item.pendingRemoval || item.manualUnmatched))"
              :standard-count="workspace.standardBom.value.filter(item => !item.manuallyExcluded && !item.pendingClassification).length"
              :non-standard-count="workspace.nonStandardBom.value.filter(item => !item.manuallyExcluded && !item.pendingClassification).length"
              :electrical-count="workspace.electricalBom.value.length"
              :standard-item-ids="workspace.standardBom.value.flatMap(item => item.id && !item.manuallyExcluded && !item.pendingClassification ? [item.id] : [])"
              :non-standard-item-ids="workspace.nonStandardBom.value.flatMap(item => item.id && !item.manuallyExcluded && !item.pendingClassification ? [item.id] : [])"
              :electrical-item-ids="workspace.electricalBom.value.flatMap(item => item.id && !item.manuallyExcluded ? [item.id] : [])"
              :drawing-reviews="workspace.drawingReviews.value"
              :material-applications="workspace.materialCodeApplications.value"
              :release-packages="workspace.releasePackages.value"
              :release-package="workspace.releasePackage.value"
              :pending="workspace.operationPending.value"
              :token="workspace.getAccessToken()"
              :can-add-manager-note="canAddProjectManagerNote"
              @documents="openProjectTab('documents')"
              @bom="openOverviewBom"
              @opl="openProjectTab('opl')"
              @project-plan="taskId => { requestedPlanTaskId = taskId; openProjectTab('project-plan') }"
              @validation-plan="openProjectTab('validation-plan')"
              @release="openProjectTab('release')"
            />
            <ProjectFileLibrary :company-id="workspace.activeCompanyId.value" :requested-archive="requestedFormArchive" @archive-located="requestedFormArchive = undefined" :requested-folder="requestedProjectFolder" @folder-located="requestedProjectFolder = undefined" :form-permissions="bonusProjectPermissions ?? []" v-if="projectTab === 'files' && !workspace.moduleErrors.value.some(error => error.tab === 'files' || error.module === '图档工作区')" :project-id="workspace.project.value.id" :project-permissions="workspace.project.value.permissionSchemaVersion === 2 ? workspace.project.value.effectiveProjectPermissions ?? [] : undefined" :token="workspace.getAccessToken()" :folders="workspace.projectFolders.value" :documents="workspace.managedDocuments.value" :users="workspace.users.value" :roles="workspace.rolePermissionDirectory.value.roles" :administrator="workspace.hasPermission('settings.folder.manage')" :can-recycle-documents="workspace.hasPermission('document.recycle')" :pending="workspace.operationPending.value" :on-update-permissions="workspace.updateProjectFolderPermissions" :on-reload="() => workspace.reload(workspace.project.value.id)" />
            <ProjectBudgetManager v-else-if="projectTab === 'budget'" @adjusted="workspace.refreshApprovalInbox()" :project="workspace.project.value" :bonus-permissions="bonusProjectPermissions" :token="workspace.getAccessToken()" />
            <ProjectRetrospective v-else-if="projectTab === 'summary' && retrospectiveProject" :key="retrospectiveProject.id" :project-id="retrospectiveProject.id" :project-code="retrospectiveProject.code" :token="workspace.getAccessToken()" @updated="workspace.refreshApprovalInbox()" />
            <ProjectOplManager :current-username="workspace.currentUsername.value" :company-id="workspace.activeCompanyId.value" :show-company-review-entry="canOpenCompanyReview" :company-review-revision="qualityThemeRevision" @open-company-review="openCompanyReview" v-else-if="projectTab === 'opl'" :key="workspace.project.value.id" :project="workspace.project.value" :projects="workspace.projects.value" :token="workspace.getAccessToken()" :requested-issue-id="requestedOplIssueId" @issue-request-handled="requestedOplIssueId = undefined" @saved="workspace.refreshApprovalInbox()" @open-release="openReleasePackage" />
            <ProjectInformation ref="informationPanel" v-if="mountedInformationProjectId === workspace.project.value.id" v-show="projectTab === 'information'"
              :project="workspace.project.value" :projects="workspace.projects.value" :token="workspace.getAccessToken()" :users="workspace.users.value"
              :current-username="workspace.currentUsername.value" :directory="workspace.organizationDirectory.value" :customers="workspace.customers.value"
              :pending="workspace.operationPending.value" :on-update-execution-unit="workspace.updateProjectExecutionUnit"
              :on-update-main-staffing="workspace.updateMainProjectStaffing" :on-update-child-manager="workspace.updateChildProjectManager" :on-update-designers="workspace.updateChildProjectDesigners" :on-update-phase-owners="workspace.updateProjectPhaseOwners"
              :can-edit-application-order-date="workspace.hasPermission('project.application.approve')"
              :can-view-applications="canNavigate('project-applications')"
              @open-application="async id => { requestedApplicationId = id; await handleNavigation('project-applications') }" />
            <ProjectPlanManager :requested-baseline="requestedPlanBaseline" @baseline-handled="requestedPlanBaseline = undefined" :requested-todo="requestedPlanTodo" @todo-handled="requestedPlanTodo = undefined" @plan-changed="workspace.refreshPlanTodos()" :requested-task-id="requestedPlanTaskId" :single-plan="showSingleProjectPlan" @task-request-handled="requestedPlanTaskId = undefined" v-if="projectTab === 'project-plan'" :project="workspace.project.value" :projects="workspace.projects.value" :company-name="companyName" :token="workspace.getAccessToken()" :current-username="workspace.currentUsername.value" :current-role="workspace.currentRole.value" :developer="workspace.hasRole('developer')" :can-edit="canManageProjectPlan" :can-manage-system-templates="canManageProjectPlanTemplates" @switch-project="projectId => openManagedProject(projectId, 'project-plan')" />
            <QualityManager :show-company-review-entry="canOpenCompanyReview" :company-review-revision="qualityThemeRevision" @open-company-review="openCompanyReview" @open-issue="openQualityIssue" :form-permissions="bonusProjectPermissions ?? []" @locate-archive="openFormArchive" v-if="projectTab === 'validation-plan'" :project-id="workspace.project.value.id" :project-code="workspace.project.value.code" :project-name="workspace.project.value.name" :projects="workspace.projects.value" :token="workspace.getAccessToken()" :current-username="workspace.currentUsername.value" :current-display-name="workspace.currentUser.value" :can-grr="workspace.hasPermission(designToolsPermission) && workspace.project.value.organizationId === workspace.activeCompanyId.value" :can-edit="workspace.project.value.effectiveProjectPermissions?.includes('validation-plan.edit') === true" :can-manage-catalog="workspace.hasPermission('validation-catalog.manage')" :can-decide-approval="workspace.hasPermission('approval.decide') || workspace.hasPermission('validation-plan.edit')" :requested-project-id="requestedValidationPlanProjectId" :requested-quality-acceptance="requestedQualityAcceptance" :requested-section="requestedQualitySection" @request-handled="requestedValidationPlanProjectId = ''" />
            <section v-if="mountedDocumentsProjectId === workspace.project.value.id && !workspace.moduleErrors.value.some(error => error.module === '图档工作区')" v-show="projectTab === 'documents'" class="pdm-document-workspace">
              <ReleaseDrawingWorkspace :key="workspace.project.value.id" :project-id="workspace.project.value.id" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value" :permissions="workspace.project.value.effectiveProjectPermissions ?? []" :requested-id="requestedDocumentReleaseId" :requested-drawing-id="requestedReviewDrawingId" :visible="projectTab === 'documents'" @active="releaseDocumentReviewActive = $event" @inline="releaseDocumentReviewInline = $event" @updated="value => { workspace.releasePackages.value = workspace.releasePackages.value.map(p => p.id === value.id ? value : p); workspace.refreshApprovalInbox() }" v-slot="releaseReview">
              <WorkspaceExplorerBar :project="workspace.project.value" :selected="releaseReview.selectedNode ?? workspace.selectedNode.value" :local-state="selectedWorkspaceLocalState" :desktop-available="desktopAvailable" :can-release-edit-permission="!releaseReview.selected && workspaceReleaseAvailable" :release-pending="workspaceReleasePending || workspace.operationPending.value" @open-folder="openWorkspaceFolder" @release-edit-permission="releaseSelectedWorkspacePermission">
                <button v-if="canReturnToRelease" type="button" class="pdm-secondary-action" :disabled="projectTabPending" @click="returnToRelease">返回发布</button>
              </WorkspaceExplorerBar>
              <div class="pdm-workspace" :class="{ 'has-release-review': releaseReview.selected }">
                <DocumentTree :query="releaseReview.selected ? releaseReview.query : workspace.searchQuery.value" @update:query="value => releaseReview.selected ? releaseReview.setQuery(value) : workspace.searchQuery.value=value"
                  :filter="releaseReview.selected ? releaseReview.filter : workspace.documentFilter.value" @update:filter="value => releaseReview.selected ? releaseReview.setFilter(value) : workspace.setDocumentFilter(value)"
                  :root="releaseReview.selected ? releaseReview.root : workspace.hasDocuments.value ? workspace.filteredTree.value : undefined" :drawings="releaseReview.selected ? releaseReview.filteredNodes : workspace.filteredDrawings.value"
                  :selected-id="releaseReview.selected ? releaseReview.drawingId : workspace.selectedNode.value.id" :all-count="releaseReview.selected ? releaseReview.nodes.length : workspace.documentFilterCounts.value.all"
                  :model-count="releaseReview.selected ? 0 : workspace.documentFilterCounts.value.model" :drawing-count="releaseReview.selected ? releaseReview.nodes.length : workspace.documentFilterCounts.value.drawing"
                  :warning-count="releaseReview.selected ? Object.values(releaseReview.badges).filter(b=>b.tone==='danger').length : workspace.warningCount.value" :can-edit="!releaseReview.selected && workspace.hasPermission('document.edit')"
                  :review-states="releaseReview.selected ? releaseReview.badges : drawingReviewStates" :local-states="releaseReview.selected ? {} : workspaceLocalStates" :refreshing="workspace.loading.value || workspaceLocalRefreshing || releaseReview.loading"
                  @select="node => releaseReview.selected ? releaseReview.selectDocument(node.documentId ?? '') : workspace.selectNode(node)" @refresh="() => { releaseReview.reload(); if(!releaseReview.selected) refreshDocumentTree() }"
                  @open="workspace.openDocument" @open-folder="openWorkspaceFolder" @versions="node => node.documentId && openVersionDocument(node.documentId)">
                </DocumentTree>
                <section class="pdm-stage">
                  <div class="pdm-preview-layout" :class="{ 'is-desktop-preview': false }">
                    <PreviewWorkspace :can-locate-component-bom="canLocateComponentBom" @locate-component-bom="openComponentBom" :can-annotate="workspace.hasPermission('drawing-review.annotate')" :native-only-review="!!releaseReview.selected" :inline-review-panel="true" :empty-project="!releaseReview.selected && !workspace.hasDocuments.value" :selected="releaseReview.selectedNode ?? workspace.selectedNode.value" :related="workspace.relatedNodes.value" :bom-item="releaseReview.selected ? releaseReview.selectedBom : workspace.selectedBomItem.value" :readable-document-ids="workspace.readableDocumentIds.value" :bom-item-for-node="workspace.bomItemForNode" :current-username="workspace.currentUsername.value" :can-manage-lifecycle="workspace.project.value.effectiveProjectPermissions?.includes('document.obsolete') === true" :can-edit-documents="workspace.hasPermission('document.edit')" :desktop-available="desktopAvailable && canProjectOperation('download')" :access-token="workspace.getAccessToken()" :project-id="workspace.project.value.id" :active="activeView === 'workspace' && projectTab === 'documents'" :obscured="workspace.versionDrawerOpen.value || workspace.whereUsedDrawerOpen.value" :review-panel-collapsed="drawingReviewPanelCollapsed" :review-version-id="releaseReview.reviewItem?.versionId" :review-revision="releaseReview.selected ? releaseReview.selectedNode?.version : undefined" :review-editable="false" :can-writeback-review-properties="false" @open="workspace.openDocument" @preview="workspace.previewDocument" @preview-ready="releaseReview.receiveNativePreview" @related="workspace.selectRelatedNode" @more="workspace.openVersionDrawer()" @where-used="workspace.openWhereUsed" @obsolete="obsoleteSelectedDocument">
                      <template #default="{markup}">
                      <DrawingReviewPanel panel-title="发布图纸审核" v-model:collapsed="drawingReviewPanelCollapsed"
                        package-id="" :packages="[]" :current-username="workspace.currentUsername.value"
                        :pending="false" :can-submit="false" :can-annotate="false" :can-decide="false" :desktop-available="desktopAvailable">

                  <template #scope><div v-if="workspace.project.value.effectiveProjectPermissions?.includes('release.view')" class="pdm-tree-review-scope">
                    <label><select :value="releaseReview.selectedId" aria-label="选择图档发布审核" @change="releaseReview.selectPackage(($event.target as HTMLSelectElement).value)"><option value="">浏览全部图档</option><option v-for="item in releaseReview.packages" :key="item.id" :value="item.id">{{ item.number }} · {{ item.steps.find(step => step.status === 'current' && step.id !== 'production-release')?.stage || item.state }}</option></select></label>
                    <p v-if="releaseReview.error" role="alert">{{ releaseReview.error }}</p>
                  </div><div v-if="markup.visible" class="pdm-release-review-markup"><PreviewMarkupTools :disabled="markup.disabled" :saving="markup.saving" :dirty="markup.dirty" @command="markup.command" @save="markup.save"/></div></template>
<template #content>
                          <ReleaseDrawingReviewPanel v-if="releaseReview.selected" :key="releaseReview.selected.id" :release="releaseReview.selected" :history="releaseReview.history" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value" :editable="releaseReview.editable" :emergency="releaseReview.emergency" embedded :selected-document-id="releaseReview.drawingId" :external-preview-ready="releaseReview.previewReady" @select-document="releaseReview.selectDocument" @updated="releaseReview.receive" />
                          <p v-else class="pdm-release-review-empty">{{ releaseReview.loading ? '正在读取发布包…' : releaseReview.packages.length ? '请在上方选择发布包进行审核。' : '暂无可审核的发布包，请从非标件BOM发起发布。' }}</p>
                        </template>
                      </DrawingReviewPanel>
                      </template>

                    </PreviewWorkspace>
                  </div>
                </section>
              </div>
              </ReleaseDrawingWorkspace>
            </section>
            <ProcurementTracking v-if="projectTab === 'procurement'" :project-id="workspace.project.value.id" :token="workspace.getAccessToken()" :username="workspace.currentUsername.value" />
            <ProjectGallery v-if="projectTab === 'gallery' && canViewTab('gallery') && workspace.project.value.canReadContent"
              :key="workspace.project.value.id" :project-id="workspace.project.value.id" :token="workspace.getAccessToken()"
              :can-open-folder="canOpenGalleryFolder" @open-folder="openGalleryFolder" />
            <AuditLog v-else-if="projectTab === 'records'" :entries="workspace.projectAuditEntries.value" :projects="workspace.projectAuditProjects.value" :users="workspace.users.value" :project-id="workspace.project.value.id" :token="workspace.getAccessToken()" :can-add-manager-note="canAddProjectManagerNote" :load-error="workspace.projectAuditError.value" project-records-only hide-heading @refresh="openProjectTab('records')" @retry="openProjectTab('records', undefined, false, undefined, 'retry')" />
            </div>
          </ProjectWorkspaceHeader>
        </section>
        </template>
        </main>
      </section>
    </div>

    <el-drawer v-if="workspace.authenticated.value" v-model="workspace.versionDrawerOpen.value" title="图档历史版本对比" size="680px">
      <div v-if="workspace.versionDocument.value" class="pdm-version-summary">
        <strong>{{ workspace.versionDocument.value.drawingNumber }} · {{ documentVersionSummary(workspace.versionDocument.value) }}</strong>
        <span>{{ workspace.versionDocument.value.fileName }} · 历史版本永久不可变</span>
      </div>
      <div v-if="workspace.versionLoading.value" class="pdm-empty-info">正在读取版本与快照差异…</div>
      <p v-else-if="workspace.versionError.value" class="pdm-empty-info">{{ workspace.versionError.value }}</p>
      <p v-else-if="workspace.versions.value.length === 0" class="pdm-empty-info">该图档尚无版本记录。</p>
      <template v-else>
        <div class="pdm-version-selectors">
          <label>左侧版本<el-select v-model="workspace.leftVersionId.value" @change="workspace.compareVersions"><el-option v-for="version in workspace.versions.value" :key="version.id" :label="`${documentVersionSummary(version)} · ${displayUserName(version.createdBy)} · ${new Date(version.createdAt).toLocaleString()}`" :value="version.id" /></el-select></label>
          <label>右侧版本<el-select v-model="workspace.rightVersionId.value" @change="workspace.compareVersions"><el-option v-for="version in workspace.versions.value" :key="version.id" :label="`${version.revision.display} · ${displayUserName(version.createdBy)} · ${new Date(version.createdAt).toLocaleString()}`" :value="version.id" /></el-select></label>
        </div>
        <div class="pdm-version-actions"><button v-if="desktopAvailable && canProjectOperation('download')" type="button" class="pdm-secondary-action" :disabled="!workspace.leftVersionId.value" @click="workspace.openDocument(workspace.selectedNode.value, 'SpecificReadOnly', workspace.leftVersionId.value)">只读打开左版</button><button v-if="canProjectOperation('download')" type="button" class="pdm-secondary-action" @click="workspace.downloadVersionFile(workspace.leftVersionId.value)">下载左版原始文件</button></div>
        <div v-if="workspace.versionComparison.value" class="pdm-diff-sections">
          <section><h3>版本信息</h3><p>左：{{ documentVersionSummary(workspace.versionComparison.value.left) }} · {{ versionStatus(workspace.versionComparison.value.left.status) }} · {{ displayUserName(workspace.versionComparison.value.left.createdBy) }} · {{ new Date(workspace.versionComparison.value.left.createdAt).toLocaleString() }} · {{ workspace.versionComparison.value.left.changeNote }}</p><p>右：{{ documentVersionSummary(workspace.versionComparison.value.right) }} · {{ versionStatus(workspace.versionComparison.value.right.status) }} · {{ displayUserName(workspace.versionComparison.value.right.createdBy) }} · {{ new Date(workspace.versionComparison.value.right.createdAt).toLocaleString() }} · {{ workspace.versionComparison.value.right.changeNote }}</p></section>
          <section><h3>属性差异（{{ workspace.versionComparison.value.propertyChanges.length }}）</h3><ul><li v-for="(change, index) in workspace.versionComparison.value.propertyChanges" :key="`p-${index}`">【{{ propertyChangeKind(change.kind) }}】{{ change.name }}：{{ change.previousValue ?? '无' }} → {{ change.currentValue ?? '无' }}</li></ul><p v-if="!workspace.versionComparison.value.propertyChanges.length">无变化</p></section>
          <section><h3>引用树差异（{{ workspace.versionComparison.value.referenceChanges.length }}）</h3><ul><li v-for="(change, index) in workspace.versionComparison.value.referenceChanges" :key="`r-${index}`">【{{ referenceChangeKind(change.kind) }}】{{ change.instancePath }}：{{ change.previousValue ?? '无' }} → {{ change.currentValue ?? '无' }}</li></ul><p v-if="!workspace.versionComparison.value.referenceChanges.length">无变化</p></section>
          <section><h3>BOM差异（{{ workspace.versionComparison.value.bomChanges.length }}）</h3><ul><li v-for="(change, index) in workspace.versionComparison.value.bomChanges" :key="`b-${index}`">【{{ bomChangeKind(change.kind) }}】{{ change.drawingNumber }} · {{ change.field }}：{{ change.previousValue ?? '无' }} → {{ change.currentValue ?? '无' }}</li></ul><p v-if="!workspace.versionComparison.value.bomChanges.length">无变化</p></section>
        </div>
        <div v-if="canRestoreDocumentVersion" class="pdm-version-restore"><el-input v-model="restoreNote" maxlength="500" placeholder="填写恢复说明" /><button type="button" class="pdm-primary-action" @click="restoreSelectedVersion">以左版为基线创建新工作版</button><small>不会覆盖当前文件，也不会修改历史版本。</small></div>
      </template>
    </el-drawer>

    <el-drawer v-if="workspace.authenticated.value" v-model="workspace.whereUsedDrawerOpen.value" title="使用位置" size="680px">
      <div class="pdm-version-summary">
        <strong>{{ workspace.selectedNode.value.drawingNumber }} · {{ workspace.selectedNode.value.name }}</strong>
        <span>按当前各项目最新引用快照计算，不读取用户本地临时装配。</span>
      </div>
      <div v-if="workspace.whereUsedLoading.value" class="pdm-empty-info">正在计算反向引用…</div>
      <p v-else-if="workspace.whereUsedError.value" class="pdm-empty-info">{{ workspace.whereUsedError.value }}</p>
      <p v-else-if="workspace.whereUsed.value.length === 0" class="pdm-empty-info">当前受控结构中没有装配体引用该图档。</p>
      <table v-else class="pdm-data-table pdm-where-used-table">
        <thead><tr><th>项目</th><th>父装配体</th><th>版本/状态</th><th>配置/数量</th><th></th></tr></thead>
        <tbody><tr v-for="usage in workspace.whereUsed.value" :key="`${usage.projectId}:${usage.parentDocumentId}:${usage.instancePath}`"><td>{{ usage.projectCode }}<small>{{ usage.projectName }}</small></td><td>{{ usage.parentDrawingNumber }}<small>{{ usage.parentName }}</small></td><td>{{ usage.parentRevision.display }} / {{ usage.parentState }}</td><td>{{ usage.configuration || '默认' }} / {{ usage.quantity }}</td><td><button type="button" class="pdm-link-button" @click="openWhereUsedParent(usage.projectId, usage.parentDocumentId)">定位</button></td></tr></tbody>
      </table>
    </el-drawer>

    <el-dialog v-if="workspace.authenticated.value && canOpenCompanyReview" v-model="qualityThemesOpen" title="公司共性问题目录" width="min(1100px, 94vw)" append-to-body :close-on-click-modal="false" destroy-on-close>
      <QualityReviewWorkbench v-if="qualityThemesOpen" :token="workspace.getAccessToken()" :company-id="workspace.activeCompanyId.value" themes-only @updated="qualityThemeRevision++" />
    </el-dialog>
    <U9SyncBlockerDrawer
      v-model="releaseBlockerDrawerOpen"
      :blockers="releaseBlockerDrawerBlockers"
      title="发布前核对 · U9C 同步"
      decision
      @decide="settleReleaseBlockerConfirmation"
    />
  </div>
</template>

<style scoped>
.pdm-navigation-tabs{flex:0 0 auto}
.pdm-navigation-tabs :deep(> .el-tabs__content){display:none}
.pdm-navigation-page{display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;height:100%;overflow:hidden}
</style>

<style>
@media print { html:has([data-project-print-allowed="false"]) body { display: none !important; } }
</style>
