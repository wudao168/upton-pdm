import { sessionExpiredEvent } from '../plmProtocol'
import { activeCompanyKey, clearPlmStorage, legacyPlmKey, readPlmStorage, sessionKey } from '../plmStorage'
import { initializeTablePreferences, clearTablePreferencesSession } from '../plmTablePreferences'
import { confirmBomRelease as confirmBomReleaseRequest } from '../api'
import { saveBomMultiplier as saveBomMultiplierApi } from '../api'
import { listProjectFolders, listReleasePackages } from '../api'
import { releasePreviewUnfinished } from '../releasePreviewState'
import { emergencyReleaseEditLock as emergencyReleaseEditLockRequest } from '../api'
import { heartbeatSession, logoutSession } from '../api'
import { deactivateUser as deactivateUserRequest, deleteUser as deleteUserRequest } from '../api'
import { inboxRefreshNotice, readInboxList, readMaterialNotificationPermission } from '../api'
import { deleteOrganizationUnit as deleteOrganizationUnitRequest } from '../organizationUnitDeletionApi'
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { batchDeleteBomItems as batchDeleteBomItemsRequest, batchRestoreBomItems as batchRestoreBomItemsRequest, permanentlyDeleteManualBomItems as permanentlyDeleteManualBomItemsRequest, restoreBomItemsFromSource as restoreBomItemsFromSourceRequest, setBomReleaseExclusion as setBomReleaseExclusionRequest } from '../api'
import { loadBomSummary, type BomWorkingRows } from '../api'
import { canAccessBomRows, canReadGeneralReleases, canViewProjectTab, projectCenterPermissions } from '../projectCenterAccess'
import { copyProjectContent as copyProjectContentRequest, previewProjectCopy as previewProjectCopyRequest } from '../api'
import { transferApproval } from '../api'
import { useNotificationPopups } from '../notificationReminders'
import { dismissNotificationPopup } from '../api'
import { completeUserTodo, listStockAlertsForDay, listUserNotificationInbox, markAllUserNotificationsRead as markAllUserNotificationsReadRequest, markStockAlertsRead as markStockAlertsReadRequest, markUserNotificationRead as markUserNotificationReadRequest } from '../api'
import { isStockAlert, stockAlertDay, updateStockAlertGroups, type StockAlertGroup } from '../stockAlertNotifications'
import { abandonDrawingReviewWritebacks as abandonDrawingReviewWritebacksRequest, addDrawingReviewMarkup as addDrawingReviewMarkupRequest, createDrawingReview as createDrawingReviewRequest, decideDrawingReviewSupervisor as decideDrawingReviewSupervisorRequest, decideDrawingReviewTarget as decideDrawingReviewTargetRequest, listDrawingReviewCandidates, listDrawingReviewers, listDrawingReviews, resolveDrawingReviewMarkup as resolveDrawingReviewMarkupRequest, resubmitDrawingReviewItem as resubmitDrawingReviewItemRequest, withdrawDrawingReview as withdrawDrawingReviewRequest } from '../api'
import { batchUpdateBomItems as batchUpdateBomItemsRequest, changeMyPassword as changeMyPasswordRequest, checkHealth, compareDocumentVersions, createProject as createProjectRequest, createRole as createRoleRequest, createSubproject as createSubprojectRequest, createReleasePackage, createUser as createUserRequest, decideApproval, deleteProject as deleteProjectRequest, deleteReleasePackageDraft as deleteReleasePackageDraftRequest, deleteRole as deleteRoleRequest, emergencyDecideApproval, exportBom, exportWearPartBom, forceReleaseEditLock as forceReleaseEditLockRequest, generateMechanicalBom, getBomValidationRules, getCrmIntegrationSettings, getMyProfile, getOrganizationDirectory, getProjectNumberingOptions, getRolePermissionDirectory, getStorageStatus, getSystemSettings, importBom, listAudit, listBomBaselines, listBomVersions, listCustomers, listDocumentVersions, listDocumentWhereUsed, listEditLocks, listEquipmentTypes, listFolderTemplate, listMaterialCodeApplications, listMaterialSyncTasks, listMyApprovalTasks, listPasswordResetTasks, listProgramTemplateTasks, listProjects, loadProjectDocumentWorkspace, loadProjectWorkspace, loadBomSourceData, login as apiLogin, obsoleteDocument as obsoleteDocumentRequest, PdmApiError, postDesktopMessage, readDocumentVersionFile, readProjectRecordAudits, requestEditLockRelease as requestEditLockReleaseRequest, resetRequestedPassword as resetRequestedPasswordRequest, resetUserPassword as resetUserPasswordRequest, resolveBomItem as resolveBomItemRequest, restoreDocumentVersion, resumeSession as apiResumeSession, retryLongLeadU9 as retryLongLeadU9Request, listU9SyncBlockers as listU9SyncBlockersRequest, retryReleasePreview as retryReleasePreviewRequest, saveBom, saveEquipmentType as saveEquipmentTypeRequest, saveFolderTemplate as saveFolderTemplateRequest, saveOrganizationUnit as saveOrganizationUnitRequest, saveProjectOrganization as saveProjectOrganizationRequest, setBomEmptyDeclaration as setBomEmptyDeclarationRequest, submitReleasePackage, syncCrmCustomers as syncCrmCustomersRequest, testCrmIntegration as testCrmIntegrationRequest, updateChildProjectDesigners as updateChildProjectDesignersRequest, updateChildProjectManager as updateChildProjectManagerRequest, updateCrmIntegrationSettings as updateCrmIntegrationSettingsRequest, updateMainProjectStaffing as updateMainProjectStaffingRequest, updateMyProfile as updateMyProfileRequest, updateOrganizationCounters as updateOrganizationCountersRequest, updateOrganizationMemberships as updateOrganizationMembershipsRequest, updateOrganizationUnitManagers as updateOrganizationUnitManagersRequest, updateProject as updateProjectRequest, updateProjectExecutionUnit as updateProjectExecutionUnitRequest, updateProjectFolderPermissions as updateProjectFolderPermissionsRequest, updateProjectPhaseOwners as updateProjectPhaseOwnersRequest, updateReleasePackageDraft as updateReleasePackageDraftRequest, updateRolePermissions as updateRolePermissionsRequest, updateSystemSettings as updateSystemSettingsRequest, updateUser as updateUserRequest, uploadReleaseFile, withdrawReleasePackage } from '../api'
import { setEquipmentTypesActive as setEquipmentTypesActiveRequest } from '../api'
import type { AuthSession, ProjectWorkspaceData } from '../api'
import type { AuditEntry, BatchUpdateBomItemsInput, BomEmptyDeclaration, BomGenerationResult, BomItem, BomKind, BomVersion, CreateProjectInput, CreateReleasePackageInput, CreateRoleInput, CreateSubprojectInput, CrmConnectionTestResult, CrmCustomerSyncResult, CrmIntegrationSettings, DocumentFilter, DocumentModelDrawingRelation, DocumentNode, DocumentVersionComparison, DocumentVersionSummary, DocumentWhereUsed, EditLockSummary, EquipmentTypeDefinition, FolderPermissionRule, MainProjectStaffingUpdate, ManagedDocument, ManufacturingBomBaseline, MaterialCodeApplication, MaterialSyncTask, MyApprovalTask, OrganizationDirectory, PasswordResetTask, PdmCustomer, PdmSystemSettings, PdmUser, PdmUserProfile, ProgramTemplateTask, ProjectFolder, ProjectFolderTemplateNode, ProjectNumberingOptions, ProjectPhaseOwners, ProjectSummary, ReleasePackageSummary, RolePermissionDirectory, SaveOrganizationUnitInput, SavePdmUserInput, SaveProjectOrganizationInput, SolidWorksOpenMode, UpdateCrmIntegrationInput, UpdateProjectInput, UpdateReleasePackageDraftInput } from '../types'
import type { AddDrawingReviewMarkupInput, ApprovalTransferCandidate, DrawingReviewCandidate, DrawingReviewDecision, DrawingReviewPackage, DrawingReviewTarget } from '../types'
import type { UserNotification } from '../types'
import type { ProjectCopyOptionsInput } from '../types'

const legacySessionKey = legacyPlmKey(sessionKey)
const fallbackBomPropertyMappings: PdmSystemSettings['bomPropertyMappings'] = [
  { pdmPropertyKey: 'projectNumber', pdmPropertyName: '项目号', solidWorksProperty: '项目号', source: 'Pdm', mappingEditable: true },
  { pdmPropertyKey: 'projectName', pdmPropertyName: '项目名称', solidWorksProperty: '项目名称', source: 'Pdm', mappingEditable: true },
  { pdmPropertyKey: 'kind', pdmPropertyName: '物料分类', solidWorksProperty: '物料分类', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'wearPart', pdmPropertyName: '易损件', solidWorksProperty: '易损件', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'unit', pdmPropertyName: '单位', solidWorksProperty: '单位', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'drawingNumber', pdmPropertyName: '物料编码', solidWorksProperty: '物料编码', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'name', pdmPropertyName: '物料名称', solidWorksProperty: '物料名称', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'specification', pdmPropertyName: '型号', solidWorksProperty: '型号', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'remark', pdmPropertyName: '备注信息', solidWorksProperty: '备注信息', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'brand', pdmPropertyName: '品牌', solidWorksProperty: '品牌', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'material', pdmPropertyName: '材质', solidWorksProperty: '材质', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'surfaceTreatment', pdmPropertyName: '表面处理', solidWorksProperty: '表面处理', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'weight', pdmPropertyName: '重量', solidWorksProperty: '重量', source: 'SolidWorks', mappingEditable: true },
  { pdmPropertyKey: 'quantity', pdmPropertyName: '数量', solidWorksProperty: '', source: 'Assembly', mappingEditable: false },
  { pdmPropertyKey: 'revision', pdmPropertyName: '版本', solidWorksProperty: '', source: 'Pdm', mappingEditable: false },
]
function bomPropertyMappingsFromLegacy(settings: PdmSystemSettings) {
  const values: Record<string, string> = {
    kind: '物料分类',
    wearPart: '易损件',
    unit: settings.bomUnitProperty,
    drawingNumber: settings.bomDrawingNumberProperty,
    name: settings.bomNameProperty,
    specification: settings.bomSpecificationProperty,
    remark: settings.bomDescriptionProperty,
    brand: settings.bomBrandProperty,
    material: settings.bomMaterialProperty,
    surfaceTreatment: settings.bomSurfaceTreatmentProperty,
    weight: settings.bomWeightProperty,
  }
  return fallbackBomPropertyMappings.map(mapping => ({
    ...mapping,
    solidWorksProperty: mapping.mappingEditable ? values[mapping.pdmPropertyKey] ?? mapping.solidWorksProperty : mapping.solidWorksProperty,
  }))
}
const defaultSystemSettings: PdmSystemSettings = { vaultRoot: '', releaseRoot: '', materialAttachmentRoot: '', checkoutHeartbeatSeconds: 60, checkoutLeaseMinutes: 5, checkoutOfflineGraceMinutes: 30, checkoutReminderHours: 4, checkoutStrongReminderHours: 8, checkoutOverdueHours: 24, checkoutOverdueReleaseGraceHours: 12, checkoutForceReleaseHours: 48, checkoutAutoReleaseEnabled: true, checkoutIdleReleaseMinutes: 30, checkoutReleaseCountdownSeconds: 60, bomDrawingNumberProperty: '物料编码', bomNameProperty: '物料名称', bomDescriptionProperty: '备注信息', bomMaterialProperty: '材质', bomSpecificationProperty: '型号', bomUnitProperty: '单位', bomBrandProperty: '品牌', bomSurfaceTreatmentProperty: '表面处理', bomWeightProperty: '重量', bomPropertyMappings: fallbackBomPropertyMappings.map(mapping => ({ ...mapping })), validationRules: { standard: ['drawingNumber', 'name', 'unit', 'specification', 'quantity', 'revision'], nonStandard: ['drawingNumber', 'name', 'unit', 'material', 'quantity', 'revision'], electrical: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'], }, approvalWorkflows: { mechanical: { code: 'mechanical-release', name: '机械发布审批', version: 1, steps: [{ stage: 'MechanicalEngineer', name: '机械工程师自检', assigneeSource: 'Submitter' }, { stage: 'MainDesigner', name: '主设计审核', assigneeSource: 'ProjectDesignLead' }, { stage: 'MechanicalSupervisor', name: '机械主管批准', assigneeSource: 'PrimaryUnitManager' }] }, electrical: { code: 'electrical-release', name: '电气发布审批', version: 1, steps: [{ stage: 'HardwareEngineer', name: '硬件工程师自检', assigneeSource: 'Submitter' }, { stage: 'HardwareSupervisor', name: '硬件主管审核', assigneeSource: 'PrimaryUnitManager' }, { stage: 'StandardizationSupervisor', name: '标准化主管批准', assigneeSource: 'ParentUnitManager' }] }, emergencySubstituteRoleCode: 'BusinessUnitManager' }, releaseChangeReasonTypes: ['正式补充', '物料问题 / 交期不满足', '物料问题 / 物料下单晚', '物料问题 / 买错物料', '物料问题 / 物料漏买', '图纸问题 / 图纸漏下', '图纸问题 / 图纸错误', '设计问题 / 设计变更', '设计问题 / 设计错误', '客户原因 / 客户需求变更', '客户原因 / 客户信息输入错误', '客户原因 / 客户未及时确认', '客户原因 / 客户未及时提供产品', '其他'], formalSupplementPolicies: { standard: { maximumCount: 2, validDays: null }, electrical: { maximumCount: 2, validDays: null } } }
const defaultCrmIntegrationSettings: CrmIntegrationSettings = { baseUrl: '', username: '', passwordConfigured: false, autoSyncEnabled: false, autoSyncIntervalMinutes: 60, lastSyncAt: null, lastSyncCount: 0, lastAutoSyncAttemptAt: null, lastAutoSyncError: null }

const emptyProject: ProjectSummary = {
  id: '',
  code: '',
  name: '',
  owner: '',
  stage: '',
  vaultName: '',
  vaultLocation: '',
  releaseLocation: '',
  quantity: 1,
  serialNumbers: [],
  responsibleUsers: [],
  collaborativeProjectManagers: [],
  designers: [],
  canAssignExecutionUnit: false,
  canManageMainStaffing: false,
  canAssignDesigners: false,
  canReadContent: false,
}

const emptyRoot: DocumentNode = {
  id: '',
  drawingNumber: '',
  name: '',
  fileName: '',
  kind: 'Assembly',
  configuration: '',
  quantity: 1,
  version: '—',
  status: 'Normal',
  children: [],
}

function findNode(root: DocumentNode, id: string): DocumentNode | undefined {
  if (root.id === id) return root
  for (const child of root.children) {
    const match = findNode(child, id)
    if (match) return match
  }
  return undefined
}

function findNodeByDocumentId(root: DocumentNode, documentId: string): DocumentNode | undefined {
  if (root.documentId === documentId) return root
  for (const child of root.children) {
    const match = findNodeByDocumentId(child, documentId)
    if (match) return match
  }
  return undefined
}

function isIssue(node: DocumentNode) {
  if (node.isVirtualGroup) return false
  return node.status === 'Missing'
    || node.status === 'Unregistered'
    || node.status === 'Unarchived'
    || (node.versionAlignment !== undefined && node.versionAlignment !== 'Synced')
}

function matchesQuery(node: DocumentNode, query: string) {
  const normalized = query.trim().toLocaleLowerCase('zh-CN')
  if (!normalized) return true
  const ownText = `${node.drawingNumber} ${node.name} ${node.fileName}`.toLocaleLowerCase('zh-CN')
  return ownText.includes(normalized)
}

function filterNode(node: DocumentNode, query: string, filter: Exclude<DocumentFilter, 'drawing'>): DocumentNode | undefined {
  const children = node.children.map((child) => filterNode(child, query, filter)).filter((child): child is DocumentNode => Boolean(child))
  const matchesKind = filter === 'all'
    || (filter === 'model' && node.kind !== 'Drawing')
    || (filter === 'issue' && isIssue(node))
  if ((matchesKind && matchesQuery(node, query)) || children.length > 0) return { ...node, children }
  return undefined
}

function managedDocumentNode(document: ManagedDocument): DocumentNode {
  return {
    id: `document-${document.id}`,
    documentId: document.id,
    drawingNumber: document.drawingNumber,
    name: document.name,
    fileName: document.fileName,
    kind: document.kind,
    configuration: document.kind === 'Drawing' ? '工程图' : '默认',
    quantity: 1,
    version: document.storedVersionCount === 0 ? '—' : document.revision,
    drawingVersion: document.drawingVersion,
    drawingVersionNumber: document.drawingVersionNumber,
    publishedVersion: document.publishedVersion,
    checkedOutBy: document.checkedOutBy,
    lifecycleState: document.state,
    status: document.storedVersionCount === 0 ? 'Unarchived' : 'Normal',
    children: [],
  }
}

export function buildDocumentDisplayRoot(
  referenceRoot: DocumentNode,
  documents: ManagedDocument[],
  projectId: string,
): DocumentNode {
  const referenced = new Set<string>()
  const collect = (node: DocumentNode) => {
    if (node.documentId) referenced.add(node.documentId)
    node.children.forEach(collect)
  }
  collect(referenceRoot)
  if (referenceRoot.documentId || referenceRoot.children.length > 0) {
    const standalone = documents.filter(document => document.projectId === projectId && !referenced.has(document.id))
      .map(managedDocumentNode)
      .sort((left, right) => left.drawingNumber.localeCompare(right.drawingNumber, 'zh-CN', { numeric: true }))
    if (standalone.length === 0) return referenceRoot
    const independent: DocumentNode = { ...emptyRoot, id: `independent-${projectId}`, name: '独立图档 / 待纳入结构', children: standalone }
    return { ...emptyRoot, id: `project-${projectId}`, name: '项目图档',
      children: [...(referenceRoot.documentId ? [referenceRoot] : referenceRoot.children), independent] }
  }

  const models = documents
    .filter(document => document.projectId === projectId && document.kind !== 'Drawing')
    .map(managedDocumentNode)
    .sort((left, right) => left.drawingNumber.localeCompare(right.drawingNumber, 'zh-CN', { numeric: true }))
  if (models.length === 0) return referenceRoot

  return {
    ...referenceRoot,
    name: '三维图档（尚未建立装配引用结构）',
    children: models,
  }
}

function firstMatchingNode(root: DocumentNode | undefined, predicate: (node: DocumentNode) => boolean): DocumentNode | undefined {
  if (!root) return undefined
  if (predicate(root)) return root
  for (const child of root.children) {
    const match = firstMatchingNode(child, predicate)
    if (match) return match
  }
  return undefined
}

function countUniqueIssues(root: DocumentNode) {
  const keys = new Set<string>()
  const visit = (node: DocumentNode) => {
    if (isIssue(node)) keys.add(node.documentId ?? node.id)
    node.children.forEach(visit)
  }
  visit(root)
  return keys.size
}

export function countUniqueDocumentKinds(root: DocumentNode, additionalNodes: DocumentNode[] = []) {
  const documents = new Map<string, DocumentNode['kind']>()
  const visit = (node: DocumentNode) => {
    const fallbackName = node.fileName.trim().toLocaleLowerCase('zh-CN')
    const key = node.documentId || (fallbackName ? `file:${fallbackName}` : '')
    if (key && !documents.has(key)) documents.set(key, node.kind)
    node.children.forEach(visit)
  }
  visit(root)
  additionalNodes.forEach(visit)
  const drawing = [...documents.values()].filter(kind => kind === 'Drawing').length
  const model = documents.size - drawing
  return { all: documents.size, model, drawing }
}

function messageFrom(error: unknown): string {
  return error instanceof Error ? error.message : 'PLM数据加载失败。'
}

function withLoadContext<T>(label: string, request: Promise<T>): Promise<T> {
  return request.catch(error => {
    const message = `${label}：${messageFrom(error)}`
    throw error instanceof PdmApiError ? new PdmApiError(message, error.status) : new Error(message)
  })
}

export function usePdmWorkspace() {
  const projects = ref<ProjectSummary[]>([])
  const projectNumberingOptions = ref<ProjectNumberingOptions>({ organizations: [], projectTypes: [], equipmentTypes: [] })
  const customers = ref<PdmCustomer[]>([])
  const crmIntegrationSettings = ref<CrmIntegrationSettings>({ ...defaultCrmIntegrationSettings })
  const users = ref<PdmUser[]>([])
  const organizationDirectory = ref<OrganizationDirectory>({ organizations: [], units: [], memberships: [], managers: [], users: [] })
  const rolePermissionDirectory = ref<RolePermissionDirectory>({ permissions: [], roles: [] })
  const systemSettings = ref<PdmSystemSettings>({ ...defaultSystemSettings })
  const equipmentTypes = ref<EquipmentTypeDefinition[]>([])
  const project = ref<ProjectSummary>(emptyProject)
  const projectFolders = ref<ProjectFolder[]>([])
  const managedDocuments = ref<ManagedDocument[]>([])
  const documentRelations = ref<DocumentModelDrawingRelation[]>([])
  const folderTemplate = ref<ProjectFolderTemplateNode[]>([])
  const root = ref<DocumentNode>(emptyRoot)
  const standardBom = ref<BomItem[]>([])
  const nonStandardBom = ref<BomItem[]>([])
  const unclassifiedBom = ref<BomItem[]>([])
  const bomSourceData = ref<BomItem[]>([])
  const mechanicalBom = computed(() => [...standardBom.value, ...nonStandardBom.value].filter(item => !item.manuallyExcluded))
  const electricalBom = ref<BomItem[]>([])
  const bomEmptyDeclarations = ref<BomEmptyDeclaration[]>([])
  const bomVersions = ref<BomVersion[]>([])
  const bomBaselines = ref<ManufacturingBomBaseline[]>([])
  const drawingReviews = ref<DrawingReviewPackage[]>([])
  const drawingReviewCandidates = ref<DrawingReviewCandidate[]>([])
  const drawingReviewReviewers = ref<ApprovalTransferCandidate[]>([])
  const materialCodeApplications = ref<MaterialCodeApplication[]>([])
  const releasePackages = ref<ReleasePackageSummary[]>([])
  const releasePackage = computed(() => releasePackages.value[0] ?? null)
  const selectedId = ref('')
  const searchQuery = ref('')
  const documentFilter = ref<DocumentFilter>('all')
  const serviceOnline = ref(false)
  const authInitialized = ref(false)
  const authenticated = ref(false)
  const currentUser = ref('')
  const currentUsername = ref('')
  const currentRole = ref('')
  const currentRoles = ref<string[]>([])
  const currentPermissions = ref<string[]>([])
  const primaryCompanyId = ref('')
  const activeCompanyId = ref('')
  const activeCompanyName = ref('')
  const crossCompanyView = ref(false)
  const accessibleCompanies = ref<AuthSession['accessibleCompanies']>([])
  const currentProfile = ref<PdmUserProfile | null>(null)
  let profileSaveRevision = 0
  let profileSavesPending = 0
  let profileSaveQueue: Promise<void> = Promise.resolve()
  const loginPending = ref(false)
  const loginError = ref('')
  const initialPasswordChangeRequired = ref(false)
  const loading = ref(false)
  const loadError = ref('')
  const moduleErrors = ref<ProjectWorkspaceData['moduleErrors']>([])
  const ready = ref(false)
  const hasDocuments = ref(false)
  const versionDrawerOpen = ref(false)
  const versionDocument = ref<DocumentNode | null>(null)
  let versionReadSequence = 0
  let versionCompareSequence = 0
  const whereUsedDrawerOpen = ref(false)
  const whereUsed = ref<DocumentWhereUsed[]>([])
  const whereUsedLoading = ref(false)
  const whereUsedError = ref('')
  const versions = ref<DocumentVersionSummary[]>([])
  const leftVersionId = ref('')
  const rightVersionId = ref('')
  const versionComparison = ref<DocumentVersionComparison | null>(null)
  const versionLoading = ref(false)
  const versionError = ref('')
  const approvalDialogOpen = ref(false)
  const operationPending = ref(false)
  const operationError = ref('')
  const bomSaveRetryable = ref(false)
  const uploadProgress = ref(0)
  const auditEntries = ref<AuditEntry[]>([])
  const myApprovalTasks = ref<MyApprovalTask[]>([])
  const notifications = ref<UserNotification[]>([])
  const planTodos = ref<import('../taskNotifications').PlanTodoGroup[]>([])
  const stockAlertGroups = ref<StockAlertGroup[] | null>(null)
  let stockAlertRevision = 0
  const notificationPopups = useNotificationPopups()
  let desktopNotificationBackground = false
  const materialCodeApprovalTasks = ref<MaterialCodeApplication[]>([])
  const materialSyncTasks = ref<MaterialSyncTask[]>([])
  const canReceiveMaterialNotifications = ref(false)
  const programTemplateTasks = ref<ProgramTemplateTask[]>([])
  const editLocks = ref<EditLockSummary[]>([])
  const passwordResetTasks = ref<PasswordResetTask[]>([])
  const projectAuditEntries = ref<AuditEntry[]>([])
  const projectAuditProjects = ref<ProjectSummary[]>([])
  const projectAuditError = ref('')
  const storageStatus = ref<{ vaultAvailable: boolean; releaseAvailable: boolean } | null>(null)
  let accessToken = ''
  let projectSummaryTimer: number | undefined
  let releaseStatusTimer: number | undefined
  let approvalInboxTimer: number | undefined
  let inboxRead: { token: string; company: string } | undefined
  const inboxFailures = ref<string[]>([])
  const extraInboxFailures = ref<string[]>([])
  const approvalInboxNotice = computed(() => inboxRefreshNotice([...inboxFailures.value, ...extraInboxFailures.value]))
  let releaseStatusLoading = false
  let releaseStatusLastCheckAt = 0
  let projectDocumentTimer: number | undefined
  let sessionRenewTimer: number | undefined
  let sessionHeartbeatTimer: number | undefined
  let persistentSession: AuthSession | null = null
  let sessionRenewal: Promise<boolean> | null = null
  let projectDocumentRefreshPending = false
  let projectDocumentRefreshSequence = 0
  let reloadRequestSequence = 0
  let drawingReviewReadSequence = 0
  let projectAuditReadSequence = 0
  let projectAuditFailedIds = new Set<string>()
  let confirmedBomDeleteSequence = 0
  const loadedProjectTabs = reactive(new Set<string>())
  const projectTabLoadedAt = new Map<string, number>()
  const pendingProjectTabs = new Map<string, Promise<boolean>>()
  const projectTabReadVersions = new Map<string, number>()
  let activeProjectTab = 'overview'
  let projectPageActive = true
  let globalLoadErrors: string[] = []

  const managedDocumentNodes = computed(() => managedDocuments.value.map(managedDocumentNode))
  const currentProjectManagedDocuments = computed(() => managedDocuments.value.filter(document => document.projectId === project.value.id))
  const drawingNodes = computed(() => currentProjectManagedDocuments.value.map(managedDocumentNode).filter(node => node.kind === 'Drawing'))
  const documentDisplayRoot = computed(() => buildDocumentDisplayRoot(root.value, managedDocuments.value, project.value.id))
  const selectedNode = computed(() => documentFilter.value === 'drawing' && !selectedId.value ? emptyRoot : findNode(documentDisplayRoot.value, selectedId.value)
    ?? managedDocumentNodes.value.find(node => node.id === selectedId.value)
    ?? documentDisplayRoot.value)
  const allBomItems = computed(() => [...standardBom.value, ...nonStandardBom.value, ...unclassifiedBom.value, ...electricalBom.value])
  function bomItemForNode(node: DocumentNode) {
    if (!node.documentId && !node.drawingNumber) return undefined
    const items = allBomItems.value.filter(item => !item.manuallyExcluded)
    const documentId = node.documentId
    const configuration = node.configuration?.trim()
    return items.find(item => documentId && item.sourceDocumentId === documentId && (!item.sourceConfiguration || item.sourceConfiguration === configuration))
      ?? items.find(item => documentId && item.sourceDocumentId === documentId)
      ?? items.find(item => item.drawingNumber.localeCompare(node.drawingNumber, undefined, { sensitivity: 'accent' }) === 0)
  }
  const selectedBomItem = computed(() => bomItemForNode(selectedNode.value))
  const readableDocumentIds = computed(() => new Set(managedDocuments.value.map(document => document.id)))
  const selectedDocumentId = computed(() => selectedNode.value.documentId)
  const filteredTree = computed<DocumentNode | undefined>(() => {
    if (documentFilter.value === 'drawing') return undefined
    const displayRoot = documentDisplayRoot.value
    if (documentFilter.value === 'all' && !searchQuery.value.trim()) return displayRoot
    return filterNode(displayRoot, searchQuery.value, documentFilter.value)
  })
  const filteredDrawings = computed(() => drawingNodes.value.filter(node => matchesQuery(node, searchQuery.value)))
  const documentFilterCounts = computed(() => {
    const unresolvedIssues = countUniqueIssues(documentDisplayRoot.value)
    return { ...countUniqueDocumentKinds(documentDisplayRoot.value, drawingNodes.value), issue: unresolvedIssues }
  })
  const relatedNodes = computed(() => {
    const documentId = selectedNode.value.documentId
    if (!documentId) return []
    const relatedIds = new Set<string>()
    for (const relation of documentRelations.value) {
      if (relation.modelDocumentId === documentId) relatedIds.add(relation.drawingDocumentId)
      if (relation.drawingDocumentId === documentId) relatedIds.add(relation.modelDocumentId)
    }
    return [...relatedIds].map(id => findNodeByDocumentId(documentDisplayRoot.value, id)
      ?? managedDocumentNodes.value.find(node => node.documentId === id))
      .filter((node): node is DocumentNode => Boolean(node))
  })
  const warningCount = computed(() => ready.value && hasDocuments.value ? documentFilterCounts.value.issue : 0)
  const normalCount = computed(() => ready.value && hasDocuments.value
    ? Math.max(0, documentFilterCounts.value.all - warningCount.value)
    : 0)
  const hasRole = (role: string) => currentRoles.value.includes(role)
  const hasPermission = (code: string) => currentPermissions.value.includes(code)

  function selectNode(node: DocumentNode) {
    selectedId.value = node.id
    if (node.documentId) postDesktopMessage('document-selected', { documentId: node.documentId, fileName: node.fileName })
  }

  function setDocumentFilter(filter: DocumentFilter) {
    if (filter === 'drawing') {
      documentFilter.value = filter
      if (selectedNode.value.kind !== 'Drawing') {
        selectedId.value = ''
        postDesktopMessage('preview-host-hide')
      }
      return
    }
    documentFilter.value = filter
    const current = selectedNode.value
    const compatible = filter === 'all'
      || (filter === 'model' && current.kind !== 'Drawing')
      || (filter === 'issue' && isIssue(current))
    if (compatible) return

    const resolveCandidate = () => {
      const related = relatedNodes.value.find(node => filter === 'model' && node.kind !== 'Drawing')
      return filter === 'issue'
          ? firstMatchingNode(filteredTree.value, isIssue)
          : filter === 'model'
            ? (related && matchesQuery(related, searchQuery.value) ? related : firstMatchingNode(filteredTree.value, node => node.kind !== 'Drawing'))
            : current
    }
    let candidate = resolveCandidate()
    if (!candidate && searchQuery.value.trim()) {
      searchQuery.value = ''
      candidate = resolveCandidate()
    }
    if (candidate) selectNode(candidate)
  }

  function selectRelatedNode(node: DocumentNode) {
    documentFilter.value = node.kind === 'Drawing' ? 'drawing' : 'model'
    selectNode(node)
  }

  function clearProjectWorkspace() {
    sourceDataRequestedProjectId.value = ''
    leaveBomSourceData()
    moduleErrors.value = []
    project.value = emptyProject
    projectFolders.value = []
    managedDocuments.value = []
    documentRelations.value = []
    root.value = emptyRoot
    hasDocuments.value = false
    standardBom.value = []
    nonStandardBom.value = []
    unclassifiedBom.value = []
    bomSourceData.value = []
    electricalBom.value = []
    bomEmptyDeclarations.value = []
    bomVersions.value = []
    bomBaselines.value = []
    drawingReviews.value = []
    drawingReviewCandidates.value = []
    drawingReviewReviewers.value = []
    materialCodeApplications.value = []
    releasePackages.value = []
    selectedId.value = ''
    searchQuery.value = ''
    documentFilter.value = 'all'
    projectAuditEntries.value = []
    projectAuditProjects.value = []
    projectAuditError.value = ''
    projectAuditFailedIds.clear()
  }

  function selectDocument(documentId: string) {
    const node = findNodeByDocumentId(root.value, documentId)
      ?? managedDocumentNodes.value.find(candidate => candidate.documentId === documentId)
    if (node) selectNode(node)
    return Boolean(node)
  }

  function closeVersionComparison() {
    versionReadSequence += 1
    versionCompareSequence += 1
    versionDocument.value = null
    versionDrawerOpen.value = false
  }

  async function openVersionDrawer(left?: string, right?: string) {
    const sequence = ++versionReadSequence
    const token = accessToken
    versionCompareSequence += 1
    versionDocument.value = selectedNode.value
    versionDrawerOpen.value = true
    versionLoading.value = true
    versionError.value = ''
    versionComparison.value = null
    const documentId = versionDocument.value.documentId
    if (!documentId) {
      versions.value = []
      versionError.value = '该引用尚未登记到PLM，暂无版本记录。'
      versionLoading.value = false
      return
    }
    try {
      const loaded = await listDocumentVersions(documentId, token)
      if (sequence !== versionReadSequence || token !== accessToken) return
      versions.value = loaded
      if ([left, right].some(id => id && !loaded.some(version => version.id === id))) {
        throw new Error('所选版本不属于当前图档或已无法访问，请重新选择版本。')
      }
      leftVersionId.value = left && versions.value.some(version => version.id === left) ? left : versions.value.slice(-1)[0]?.id ?? ''
      rightVersionId.value = right && versions.value.some(version => version.id === right) ? right : versions.value[0]?.id ?? ''
      await compareVersions()
    } catch (error) {
      if (sequence !== versionReadSequence || token !== accessToken) return
      versionError.value = messageFrom(error)
    } finally {
      if (sequence === versionReadSequence && token === accessToken) versionLoading.value = false
    }
  }

  async function compareVersions() {
    const sequence = ++versionCompareSequence
    const token = accessToken
    const documentId = versionDocument.value?.documentId
    if (!documentId || !leftVersionId.value || !rightVersionId.value || leftVersionId.value === rightVersionId.value) {
      versionComparison.value = null
      versionLoading.value = false
      return
    }
    versionLoading.value = true
    versionError.value = ''
    try {
      const comparison = await compareDocumentVersions(documentId, leftVersionId.value, rightVersionId.value, token)
      if (sequence === versionCompareSequence && token === accessToken) versionComparison.value = comparison
    } catch (error) {
      if (sequence !== versionCompareSequence || token !== accessToken) return
      versionError.value = messageFrom(error)
    } finally {
      if (sequence === versionCompareSequence && token === accessToken) versionLoading.value = false
    }
  }

  async function downloadVersionFile(versionId: string) {
    // 历史版本原始文件是SolidWorks二进制，浏览器无法渲染，因此这里只提供带原文件名的下载；
    // 真正的只读预览走 /versions/{versionId}/preview（仅已生成STP/PDF的版本可用）。
    const node = versionDocument.value
    const documentId = node?.documentId
    if (!documentId) throw new Error('该引用尚未登记到PLM。')
    const blob = await readDocumentVersionFile(documentId, versionId, accessToken, true)
    const url = URL.createObjectURL(blob)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `${node.drawingNumber}-${versions.value.find(version => version.id === versionId)?.revision.display ?? 'history'}-${node.fileName}`
    anchor.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
  }

  let pendingVersionRestore: { documentId: string; versionId: string; changeNote: string; operationId: string; expectedVersionId: string; checkoutSessionId?: string; token: string } | undefined
  async function restoreVersion(versionId: string, changeNote: string) {
    const documentId = versionDocument.value?.documentId
    if (!documentId) throw new Error('该引用尚未登记到PLM。')
    if (selectedDocumentId.value !== documentId) throw new Error('当前选中的图档已改变，请重新打开目标图档的历史版本。')
    if (!pendingVersionRestore || pendingVersionRestore.documentId !== documentId
      || pendingVersionRestore.versionId !== versionId || pendingVersionRestore.changeNote !== changeNote || pendingVersionRestore.token !== accessToken) {
      const expectedVersionId = versions.value[0]?.id
      if (!expectedVersionId) throw new Error('无法确认当前最新版本，请刷新版本记录后重试。')
      const bytes = new Uint8Array(16)
      globalThis.crypto.getRandomValues(bytes)
      const operationId = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('')
      pendingVersionRestore = { documentId, versionId, changeNote, operationId, expectedVersionId, token: accessToken,
        checkoutSessionId: managedDocuments.value.find(document => document.id === documentId)?.checkoutSessionId }
    }
    try {
      const { operationId, expectedVersionId, checkoutSessionId } = pendingVersionRestore
      await restoreDocumentVersion(documentId, versionId, { changeNote, operationId, expectedVersionId, checkoutSessionId }, accessToken)
    } catch (error) {
      if (error instanceof PdmApiError && error.status >= 400 && error.status < 500) pendingVersionRestore = undefined
      throw error
    }
    await Promise.all([reload(), openVersionDrawer(undefined, undefined)])
    pendingVersionRestore = undefined
  }

  function openDocument(node = selectedNode.value, mode: SolidWorksOpenMode = 'LatestReadOnly', versionId?: string) {
    if (!node.documentId) return
    postDesktopMessage('open-document', { projectId: project.value.id, documentId: node.documentId, fileName: node.fileName, mode, versionId })
  }

  function previewDocument(node = selectedNode.value, versionId?: string, revision?: string) {
    if (!node.documentId) return
    const bomItem = bomItemForNode(node)
    const lifecycleState = typeof node.lifecycleState === 'number'
      ? ['工作中', '审批中', '已发布', '已作废'][node.lifecycleState] ?? String(node.lifecycleState)
      : ({ Work: '工作中', InReview: '审批中', Released: '已发布', Obsolete: '已作废' } as Record<string, string>)[node.lifecycleState ?? ''] ?? node.lifecycleState ?? '工作中'
    postDesktopMessage('preview-document', {
      documentId: node.documentId,
      versionId,
      fileName: node.fileName,
      revision: revision ?? node.version,
      drawingNumber: bomItem?.drawingNumber ?? node.drawingNumber,
      name: bomItem?.name ?? node.name,
      specification: bomItem?.specification ?? '',
      material: bomItem?.material ?? '',
      brand: bomItem?.brand ?? '',
      surfaceTreatment: bomItem?.surfaceTreatment ?? '',
      status: versionId ? '图纸审核冻结版本' : lifecycleState,
    })
  }

  function submitApproval() {
    if (releasePackage.value) approvalDialogOpen.value = true
  }

  const sourceDataRequestedProjectId = ref('')
  const bomSourceDataError = ref('')
  let sourceRead: object | undefined
  const bomAccess = computed(() => projectCenterPermissions(project.value, currentPermissions.value))
  const canReadSource = computed(() => project.value.canReadContent && canAccessBomRows(bomAccess.value, 'Standard'))
  function leaveBomSourceData() {
    sourceRead = undefined
    bomSourceDataError.value = ''
  }
  watch([() => project.value.id, currentUsername, activeCompanyId, canReadSource], () => {
    leaveBomSourceData()
    sourceDataRequestedProjectId.value = ''
    bomSourceData.value = []
  }, { flush: 'sync' })

  function sourceReadFailure(status?: number, message = '') {
    if (status === 401 || status === 403) return '当前账号无法查看该项目的图档源数据，请重新登录或联系管理员核对权限。'
    if (status === 400 && /^(?:图档“[^\r\n]+”|来源图档)（修订 [^\r\n]+）的计量单位(?:“\d{1,16}”)?待核实，已保留原工作 BOM。/.test(message)
        && !/[\r\n]/.test(message)) return message
    return '图档源数据读取失败，请检查网络后重新读取。'
  }

  // 工作区刷新也会批量读取来源。来源读取失败不应隐藏其余已核对的工作 BOM。
  function acceptWorkspaceSource(data: ProjectWorkspaceData, requested: boolean) {
    if (!requested) return
    const failure = data.moduleErrors.find(error => error.tab === 'bom' && error.module === 'BOM源数据')
    if (failure) data.moduleErrors = data.moduleErrors.filter(error => error !== failure)
    if (!canReadSource.value || data.project.id !== project.value.id || !data.project.canReadContent
        || !canAccessBomRows(projectCenterPermissions(data.project, currentPermissions.value), 'Standard')) return
    sourceRead = undefined
    bomSourceData.value = failure ? [] : data.bomSourceData
    sourceDataRequestedProjectId.value = failure ? '' : data.project.id
    bomSourceDataError.value = failure ? sourceReadFailure(failure.status, failure.message) : ''
  }

  async function ensureBomSourceData() {
    const requestedId = project.value.id
    if (!requestedId || !accessToken || !canReadSource.value || sourceDataRequestedProjectId.value === requestedId || sourceRead) return
    const request = sourceRead = {}
    const token = accessToken
    bomSourceDataError.value = ''
    try {
      const items = await loadBomSourceData(requestedId, token)
      if (sourceRead !== request || accessToken !== token) return
      bomSourceData.value = canAccessBomRows(bomAccess.value, 'Electrical') ? items : items.filter(item => item.kind !== 'Electrical')
      sourceDataRequestedProjectId.value = requestedId
    } catch (error) {
      if (sourceRead !== request || accessToken !== token) return
      bomSourceDataError.value = error instanceof PdmApiError ? sourceReadFailure(error.status, error.message) : sourceReadFailure()
    } finally {
      if (sourceRead === request) sourceRead = undefined
    }
  }

  async function updateBomMultiplier(kind: BomKind, multiplier: number, expectedMultiplier: number) {
    operationPending.value = true
    operationError.value = ''
    try {
      const draft = await saveBomMultiplierApi(project.value.id, kind, multiplier, expectedMultiplier, accessToken)
      bomVersions.value = [draft, ...bomVersions.value.filter(version => version.id !== draft.id)]
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function saveBomItems(kind: BomKind, items: BomItem[], editBase?: string) {
    const projectId = project.value.id
    const token = accessToken
    operationPending.value = true
    operationError.value = ''
    try {
      bomSaveRetryable.value = false
      const result = await saveBom(projectId, kind, items, token, editBase).catch((error: unknown) => {
        // Database writes with an unknown outcome can also return 503. Only a clear refusal
        // of the save itself may be retried, never a timeout or a failed post-save refresh.
        if (project.value.id === projectId && token === accessToken && error instanceof PdmApiError
          && error.status === 503 && !error.code) {
          bomSaveRetryable.value = /^(?:BOM\s*)?(?:保存)?服务(?:暂时?|临时)(?:不可用|无法使用)[，,。；\s]+请(?:稍后|稍等后)?(?:再试|重试)[。！!]?$/.test(error.message.trim())
        }
        throw error
      })
      if (project.value.id !== projectId || token !== accessToken) return
      const saved = result.items
      if (kind === 'Standard') standardBom.value = saved
      else if (kind === 'NonStandard') nonStandardBom.value = saved
      else electricalBom.value = saved
      bomEmptyDeclarations.value = bomEmptyDeclarations.value.map(item => item.kind === kind ? { ...item, declaredEmpty: false } : item)
      if (result.draftVersion === undefined) await refreshBomVersionData()
      else if (result.draftVersion) {
        const draft = result.draftVersion
        bomVersions.value = [draft, ...bomVersions.value.filter(version => version.id !== draft.id)]
      }
      if (result.relatedQuantitiesChanged) {
        const all = await Promise.all((['Standard', 'NonStandard', 'Electrical'] as const).map(category =>
          canAccessBomRows(bomAccess.value, category) ? loadBomSummary(projectId, category, token) : Promise.resolve([])))
        if (project.value.id !== projectId || token !== accessToken) return
        ;[standardBom.value, nonStandardBom.value, electricalBom.value] = all
        await refreshBomVersionData()
      }
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function importBomFile(kind: BomKind, file: File, confirmation: import('../api').BomImportConfirmation) {
    const targetId = project.value.id
    const session = accessToken
    operationPending.value = true
    operationError.value = ''
    try {
      const imported = await importBom(targetId, kind, file, session, confirmation)
      if (targetId !== project.value.id || session !== accessToken) return
      if (kind === 'Standard') standardBom.value = imported
      else if (kind === 'NonStandard') nonStandardBom.value = imported
      else electricalBom.value = imported
      await refreshBomVersionData()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function exportBomFile(kind: BomKind) {
    if (!canAccessBomRows(bomAccess.value, kind, 'export')) return
    const { blob, fileName } = await exportBom(project.value.id, kind, accessToken)
    const url = URL.createObjectURL(blob)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = fileName
    anchor.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 10_000)
  }

  async function exportWearPartBomFile(includeDrawings: boolean) {
    operationPending.value = true
    try {
      const { blob, fileName, hasDrawings } = await exportWearPartBom(project.value.id, includeDrawings, accessToken)
      const url = URL.createObjectURL(blob)
      const anchor = document.createElement('a')
      anchor.href = url
      anchor.download = fileName
      anchor.click()
      window.setTimeout(() => URL.revokeObjectURL(url), 10_000)
      return hasDrawings
    } finally {
      operationPending.value = false
    }
  }

  async function previewBomFromDrawings(): Promise<BomGenerationResult> {
    operationPending.value = true
    try {
      return await generateMechanicalBom(project.value.id, accessToken)
    } finally {
      operationPending.value = false
    }
  }

  async function resolveBomItem(itemId: string, action: 'classify' | 'retain' | 'remove' | 'merge-source', targetKind?: BomKind) {
    operationPending.value = true
    try {
      await resolveBomItemRequest(project.value.id, itemId, action, targetKind, accessToken)
      await reload()
    } finally {
      operationPending.value = false
    }
  }

  async function retainBomItems(itemIds: string[]) {
    operationPending.value = true
    try {
      for (const itemId of [...new Set(itemIds)])
        await resolveBomItemRequest(project.value.id, itemId, 'retain', undefined, accessToken)
      await reload()
    } finally {
      operationPending.value = false
    }
  }

  async function batchUpdateBomItems(input: BatchUpdateBomItemsInput) {
    operationPending.value = true
    operationError.value = ''
    try {
      await batchUpdateBomItemsRequest(project.value.id, input, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function refreshCurrentBom() {
    try {
      return await ensureProjectTab('bom', true, true)
    } catch (error) {
      if (error instanceof PdmApiError && error.status === 401) handleSessionExpired()
      throw error
    }
  }

  async function refreshAfterBomRecycle(projectId: string, result: string) {
    if (project.value.id !== projectId) return
    try {
      await refreshCurrentBom()
    } catch (error) {
      throw new Error(result + '。' + messageFrom(error))
    }
  }

  function applyConfirmedBomDeletes(itemIds: string[], returnedItems: BomItem[]) {
    const requestedIds = new Set(itemIds)
    const deleted = new Map(returnedItems.flatMap(item =>
      item.id && requestedIds.has(item.id) && item.manuallyExcluded ? [[item.id, item] as const] : []))
    if (!deleted.size) return

    ++confirmedBomDeleteSequence
    for (const category of [standardBom, nonStandardBom, unclassifiedBom, electricalBom]) {
      let changed = false
      const updated = category.value.map(item => {
        if (item.manuallyExcluded || !item.id) return item
        const ids = item.summaryItemIds?.length ? item.summaryItemIds : [item.id]
        const confirmation = deleted.get(ids[0]!)
        // An aggregate with surviving instances needs the refreshed server projection.
        if (!confirmation || !ids.every(id => deleted.has(id))) return item
        changed = true
        return { ...item, manuallyExcluded: true, pendingRemoval: false, pendingClassification: false,
          manualUnmatched: false, manuallyRetained: false,
          reconciliationStatus: confirmation.reconciliationStatus,
          reconciliationNote: confirmation.reconciliationNote,
          reconciliationUpdatedBy: confirmation.reconciliationUpdatedBy,
          reconciliationUpdatedAt: confirmation.reconciliationUpdatedAt,
          deletedAt: confirmation.deletedAt, deletedBy: confirmation.deletedBy, deleteReason: confirmation.deleteReason }
      })
      if (changed) category.value = updated
    }
  }

  // Capture the displayed working sets, including hidden rows. Never re-read a fresh
  // version before submitting an old selection. Only selected categories are checked.
  function recycleEditBases() {
    return {
      Standard: (standardBom.value as BomWorkingRows).editBase,
      NonStandard: (nonStandardBom.value as BomWorkingRows).editBase,
      Electrical: (electricalBom.value as BomWorkingRows).editBase,
      Unclassified: (unclassifiedBom.value as BomWorkingRows).editBase,
    }
  }

  async function batchDeleteBomItems(itemIds: string[], reason: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      const projectId = project.value.id, token = accessToken
      const updated = await batchDeleteBomItemsRequest(projectId, itemIds, reason, token, recycleEditBases())
      if (project.value.id !== projectId || token !== accessToken) return
      applyConfirmedBomDeletes(itemIds, updated)
      await refreshAfterBomRecycle(projectId, '所选物料已移入回收站')
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function batchRestoreBomItems(itemIds: string[], mode: 'Original' | 'AsManual') {
    operationPending.value = true
    operationError.value = ''
    try {
      const projectId = project.value.id
      await batchRestoreBomItemsRequest(projectId, itemIds, mode, accessToken, recycleEditBases())
      await refreshAfterBomRecycle(projectId, '所选物料已恢复')
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function permanentlyDeleteManualBomItems(itemIds: string[]) {
    operationPending.value = true
    operationError.value = ''
    try {
      const projectId = project.value.id
      await permanentlyDeleteManualBomItemsRequest(projectId, itemIds, accessToken, recycleEditBases())
      await refreshAfterBomRecycle(projectId, '所选物料已彻底删除')
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function confirmBomRelease(tokens: Record<string, string>, confirmed: boolean, reason: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await confirmBomReleaseRequest(project.value.id, tokens, confirmed, reason, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally { operationPending.value = false }
  }

  async function setBomReleaseExclusion(itemIds: string[], excluded: boolean, reason: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await setBomReleaseExclusionRequest(project.value.id, itemIds, excluded, reason, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function restoreBomItemsFromSource(itemIds: string[]) {
    operationPending.value = true
    operationError.value = ''
    try {
      await restoreBomItemsFromSourceRequest(project.value.id, itemIds, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function setBomCategoryEmpty(kind: BomKind, declaredEmpty: boolean) {
    operationPending.value = true
    try {
      const saved = await setBomEmptyDeclarationRequest(project.value.id, kind, declaredEmpty, accessToken)
      bomEmptyDeclarations.value = [...bomEmptyDeclarations.value.filter(item => item.kind !== kind), saved]
    } finally {
      operationPending.value = false
    }
  }

  async function refreshBomVersionData() {
    if (!project.value.id) return
    const [loadedVersions, loadedBaselines] = await Promise.all([
      listBomVersions(project.value.id, accessToken),
      canReadGeneralReleases(bomAccess.value) ? listBomBaselines(project.value.id, accessToken) : Promise.resolve([]),
    ])
    bomVersions.value = loadedVersions.filter(version => canAccessBomRows(bomAccess.value, version.kind))
    bomBaselines.value = loadedBaselines
  }

  function replaceDrawingReview(updated: DrawingReviewPackage) {
    const index = drawingReviews.value.findIndex(item => item.id === updated.id)
    drawingReviews.value = index < 0
      ? [updated, ...drawingReviews.value]
      : drawingReviews.value.map(item => item.id === updated.id ? updated : item)
  }

  function projectReadScope() {
    const id = project.value.id
    const token = accessToken
    const company = activeCompanyId.value
    const generation = reloadRequestSequence
    return { id, token, current: () => id === project.value.id && token === accessToken && company === activeCompanyId.value && generation === reloadRequestSequence }
  }

  async function refreshDrawingReviews(reuseLoadedList = false) {
    const scope = projectReadScope()
    if (!scope.id) return
    const sequence = ++drawingReviewReadSequence
    try {
      const [reviews, candidates, reviewers] = await Promise.all([
        reuseLoadedList ? Promise.resolve(undefined) : listDrawingReviews(scope.id, scope.token),
        listDrawingReviewCandidates(scope.id, scope.token),
        hasPermission('drawing-review.submit') ? listDrawingReviewers(scope.id, scope.token) : Promise.resolve([]),
      ])
      if (!scope.current() || sequence !== drawingReviewReadSequence) return
      if (reviews) drawingReviews.value = reviews
      drawingReviewCandidates.value = candidates
      drawingReviewReviewers.value = reviewers
    } catch (error) {
      if (scope.current() && sequence === drawingReviewReadSequence) throw error
    }
  }

  async function updateDrawingReview(request: (id: string, token: string) => Promise<DrawingReviewPackage>, refreshCandidates = false) {
    const scope = projectReadScope()
    operationPending.value = true
    operationError.value = ''
    try {
      const updated = await request(scope.id, scope.token)
      if (!scope.current() || updated.projectId !== scope.id) return
      replaceDrawingReview(updated)
      const sequence = ++drawingReviewReadSequence
      if (refreshCandidates) {
        const candidates = await listDrawingReviewCandidates(scope.id, scope.token)
        if (scope.current() && sequence === drawingReviewReadSequence) drawingReviewCandidates.value = candidates
      }
    } catch (error) {
      if (scope.current()) operationError.value = messageFrom(error)
      throw error
    } finally { operationPending.value = false }
  }

  function createDrawingReview(modelDocumentIds: string[] | null, assignedReviewers: string[]) {
    return updateDrawingReview((id, token) => createDrawingReviewRequest(id, modelDocumentIds, assignedReviewers, token), true)
  }

  function withdrawDrawingReview(packageId: string, reason: string) {
    return updateDrawingReview((_, token) => withdrawDrawingReviewRequest(packageId, reason, token), true)
  }

  function abandonDrawingReviewWritebacks(packageId: string, reason: string) {
    return updateDrawingReview((_, token) => abandonDrawingReviewWritebacksRequest(packageId, reason, token), true)
  }

  function addDrawingReviewMarkup(packageId: string, input: AddDrawingReviewMarkupInput) {
    return updateDrawingReview((_, token) => addDrawingReviewMarkupRequest(packageId, input, token))
  }

  function resolveDrawingReviewMarkup(packageId: string, markupId: string) {
    return updateDrawingReview((_, token) => resolveDrawingReviewMarkupRequest(packageId, markupId, token))
  }

  function decideDrawingReviewTarget(packageId: string, itemId: string, target: DrawingReviewTarget, decision: DrawingReviewDecision, comment: string) {
    return updateDrawingReview((_, token) => decideDrawingReviewTargetRequest(packageId, itemId, target, decision, comment, token), true)
  }

  function decideDrawingReviewSupervisor(packageId: string, decision: DrawingReviewDecision, comment: string) {
    return updateDrawingReview((_, token) => decideDrawingReviewSupervisorRequest(packageId, decision, comment, token))
  }

  function resubmitDrawingReviewItem(packageId: string, itemId: string) {
    return updateDrawingReview((_, token) => resubmitDrawingReviewItemRequest(packageId, itemId, token), true)
  }

  async function createPackage(input: CreateReleasePackageInput) {
    operationPending.value = true
    operationError.value = ''
    try {
      await createReleasePackage(project.value.id, input, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function emergencyDecideApprovalTask(taskId: string, decision: 'Approved' | 'Rejected', reason: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await emergencyDecideApproval(taskId, decision, reason, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally { operationPending.value = false }
  }

  async function updatePackageDraft(releasePackageId: string, input: UpdateReleasePackageDraftInput) {
    operationPending.value = true
    operationError.value = ''
    try {
      await updateReleasePackageDraftRequest(releasePackageId, input, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally { operationPending.value = false }
  }

  async function deletePackageDraft(releasePackageId: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await deleteReleasePackageDraftRequest(releasePackageId, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally { operationPending.value = false }
  }

  async function uploadPackageFile(releasePackageId: string, file: File) {
    const targetPackage = releasePackages.value.find(item => item.id === releasePackageId)
    if (!targetPackage) throw new Error('发布包不存在，请刷新后重试。')
    operationPending.value = true
    operationError.value = ''
    uploadProgress.value = 0
    try {
      await uploadReleaseFile(project.value.id, targetPackage.number, file, accessToken, value => { uploadProgress.value = value })
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function submitPackage(releasePackageId: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      const id = project.value.id
      const token = accessToken
      const submitted = await submitReleasePackage(releasePackageId, token)
      if (project.value.id !== id || token !== accessToken) return
      releasePackages.value = releasePackages.value.map(item => item.id === submitted.id ? submitted : item)
      void refreshApprovalInbox()
      if (submitted.scope === 'PlannedOutsidePurchase') return
      try {
        const versions = await listBomVersions(id, token)
        if (project.value.id === id && token === accessToken) bomVersions.value = versions
      } catch {
        if (project.value.id === id && token === accessToken) {
          loadedProjectTabs.delete('bom')
          operationError.value = '发布包已提交审批，BOM版本状态刷新失败，请刷新页面查看。'
        }
      }
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function withdrawPackage(releasePackageId: string, comment: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await withdrawReleasePackage(releasePackageId, comment, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function retryLongLeadU9(releasePackageId: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      const result = await retryLongLeadU9Request(releasePackageId, accessToken)
      await reload()
      return result
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  /** 发布前提醒：列出发布后无法自动同步到U9C的BOM子件（不拦截发布）。 */
  async function listU9SyncBlockers(releasePackageId: string) {
    if (!canReadGeneralReleases(bomAccess.value)) return []
    return listU9SyncBlockersRequest(project.value.id, accessToken, releasePackageId)
  }

  /** 转图与发布解耦：手动把该发布包的转图事项重新排队到后台，处理完会有站内消息反馈。 */
  async function refreshReleaseStatus() {
    if (!projectPageActive || document.hidden) return
    const projectId = project.value?.id
    if (!projectId || !accessToken || operationPending.value || releaseStatusLoading || !canViewProjectTab(bomAccess.value, 'release')) return
    const active = releasePackages.value.some(item => item.state === '发布中' || ['Pending', 'WaitingForServer', 'Running'].includes(item.previewState ?? ''))
    // 暂停任务低频静默核对，其他人员重试成功后也能停止闪烁；不刷新整页或重置表格。
    if (!active && (!releasePackages.value.some(releasePreviewUnfinished) || Date.now() - releaseStatusLastCheckAt < 60000)) return
    releaseStatusLoading = true
    releaseStatusLastCheckAt = Date.now()
    try {
      const previous = releasePackages.value
      const permissions = bomAccess.value
      const packages = await listReleasePackages(projectId, accessToken, permissions)
      if (releasePackages.value === previous && project.value?.id === projectId && permissions === bomAccess.value
          && JSON.stringify(releasePackages.value) !== JSON.stringify(packages)) releasePackages.value = packages
    } catch {
      // 保留已有状态，下轮继续读取，避免临时网络失败挡住项目页面。
    } finally { releaseStatusLoading = false }
  }
  async function retryReleasePreview(releasePackageId: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      const result = await retryReleasePreviewRequest(releasePackageId, accessToken)
      await reload()
      return result
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function openWhereUsed() {
    whereUsedDrawerOpen.value = true
    whereUsedLoading.value = true
    whereUsedError.value = ''
    whereUsed.value = []
    try {
      const documentId = selectedDocumentId.value
      if (!documentId) throw new Error('该引用尚未登记到PLM。')
      whereUsed.value = await listDocumentWhereUsed(documentId, accessToken)
    } catch (error) {
      whereUsedError.value = messageFrom(error)
    } finally {
      whereUsedLoading.value = false
    }
  }

  async function obsoleteSelectedDocument(comment: string) {
    const documentId = selectedDocumentId.value
    if (!documentId) throw new Error('该引用尚未登记到PLM。')
    operationPending.value = true
    try {
      await obsoleteDocumentRequest(documentId, comment, accessToken)
      await reload()
    } finally {
      operationPending.value = false
    }
  }

  async function decideApprovalTask(taskId: string, decision: 'Approved' | 'Rejected', comment: string, businessNote?: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await decideApproval(taskId, decision, comment, accessToken, businessNote)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function transferApprovalTask(taskId: string, targetUsername: string, comment: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await transferApproval(taskId, targetUsername, comment, accessToken)
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function loadAuditEntries() {
    auditEntries.value = await listAudit(accessToken)
  }

  async function completeTodo(todo: UserNotification) {
    const token = accessToken, company = activeCompanyId.value
    await completeUserTodo(todo, token)
    if (token !== accessToken || company !== activeCompanyId.value) return
    notifications.value = notifications.value.filter(n => n.id !== todo.id || n.createdAt !== todo.createdAt)
    await readApprovalInbox(false, true)
  }

  async function markNotificationRead(notificationId: string) {
    const token = accessToken, company = activeCompanyId.value
    const notice = notifications.value.find(item => item.id === notificationId)
    await markUserNotificationReadRequest(notificationId, token)
    if (token !== accessToken || company !== activeCompanyId.value) return
    notificationPopups.markRead(new Set([notificationId]))
    notifications.value = notifications.value.map(item => item.id === notificationId
      ? { ...item, readAt: item.readAt || new Date().toISOString() }
      : item)
    if (notice && !notice.readAt && stockAlertGroups.value && isStockAlert(notice)) {
      const day = stockAlertDay(notice.createdAt)
      try {
        const records = await readStockAlertDay(day)
        if (token === accessToken && company === activeCompanyId.value) updateStockAlertGroup(day, records)
      } catch { /* 下次消息刷新会重新读取该组计数。 */ }
    }
  }

  async function markAllNotificationsRead() {
    const scope = { token: accessToken, company: activeCompanyId.value }
    await markAllUserNotificationsReadRequest(scope.token)
    if (accessToken !== scope.token || activeCompanyId.value !== scope.company) return
    notificationPopups.markRead()
    const readAt = new Date().toISOString()
    notifications.value = notifications.value.map(item => ({ ...item, readAt: item.readAt || readAt }))
    stockAlertRevision++
    if (stockAlertGroups.value) stockAlertGroups.value = stockAlertGroups.value.map(group => ({ ...group, unreadCount: 0 }))
  }

  async function readStockAlertDay(day: string) {
    const token = accessToken, company = activeCompanyId.value
    const notices = await listStockAlertsForDay(day, token)
    return token === accessToken && company === activeCompanyId.value ? notices : []
  }

  async function markStockAlertDayRead(day: string, through: string, materialKey?: string) {
    const token = accessToken, company = activeCompanyId.value
    const notices = await markStockAlertsReadRequest(day, through, materialKey, token)
    if (token !== accessToken || company !== activeCompanyId.value) return []
    const read = new Map(notices.filter(notice => notice.readAt).map(notice => [notice.id, notice.readAt]))
    notifications.value = notifications.value.map(notice => read.has(notice.id) ? { ...notice, readAt: read.get(notice.id) } : notice)
    notificationPopups.markRead(new Set(read.keys()))
    updateStockAlertGroup(day, notices)
    return notices
  }

  function updateStockAlertGroup(day: string, notices: UserNotification[]) {
    if (!stockAlertGroups.value || !notices.length) return
    stockAlertRevision++
    stockAlertGroups.value = updateStockAlertGroups(stockAlertGroups.value, day, notices)
  }

  async function requestEditLocks() {
    try {
      return await listEditLocks(accessToken)
    } catch (error) {
      if (error instanceof PdmApiError && error.status === 404) return []
      throw error
    }
  }

  function resetApprovalInbox() {
    inboxRead = undefined
    inboxFailures.value = []
    extraInboxFailures.value = []
    myApprovalTasks.value = []
    notifications.value = []
    planTodos.value = []
    stockAlertGroups.value = null
    stockAlertRevision++
    notificationPopups.reset()
    materialCodeApprovalTasks.value = []
    materialSyncTasks.value = []
    canReceiveMaterialNotifications.value = false
    programTemplateTasks.value = []
    editLocks.value = []
    passwordResetTasks.value = []
  }

  function loadMyApprovalTasks() { return readApprovalInbox(true) }
  function refreshApprovalInbox() { return readApprovalInbox(false) }

  function refreshNotificationReminders() {
    return readApprovalInbox(false, true)
  }

  async function closeNotificationPopup(id: string) {
    const token = accessToken, company = activeCompanyId.value
    await dismissNotificationPopup(id, company, token)
    if (token === accessToken && company === activeCompanyId.value) notificationPopups.dismiss(id)
  }

  async function readApprovalInbox(full: boolean, replacePending = false) {
    if (!authenticated.value || !accessToken) return false
    const scope = { token: accessToken, company: activeCompanyId.value }
    if (!full && !replacePending && inboxRead?.token === scope.token && inboxRead.company === scope.company) return false
    inboxRead = scope
    const current = () => inboxRead === scope && authenticated.value && accessToken === scope.token && activeCompanyId.value === scope.company
    const failures: string[] = [], extraFailures: string[] = []
    const unavailable = (label: string) => failures.push(label)
    async function update<T>(target: { value: T[] }, request: Promise<T[]>) {
      const rows = await request
      if (current()) target.value = rows
    }
    function read<T>(target: { value: T[] }, label: string, request: Promise<T[]>, errors = failures) {
      return update(target, readInboxList(label, request, target.value, name => errors.push(name)))
    }
    try {
      const readingStockAlertRevision = stockAlertRevision
      const eligibility = requestMaterialNotificationEligibility(scope.token, current, unavailable)
      await Promise.all([
        update(myApprovalTasks, listMyApprovalTasks(scope.token, myApprovalTasks.value, unavailable)),
        read(notifications, '系统消息', listUserNotificationInbox(scope.token).then(snapshot => {
          if (current()) planTodos.value = snapshot.planTodos ?? []
          if (current() && readingStockAlertRevision === stockAlertRevision) stockAlertGroups.value = snapshot.stockAlertGroups ?? null
          if (current() && !document.hidden && !desktopNotificationBackground) {
            notificationPopups.receive(snapshot)
          }
          return snapshot.notifications
        }, error => {
          if (current() && error instanceof PdmApiError && [401, 403, 404].includes(error.status)) {
            planTodos.value = []
            notificationPopups.reset()
          }
          throw error
        })),
        read(materialCodeApprovalTasks, '料号审批待办', requestMaterialCodeApprovalTasks(eligibility, scope.token)),
        read(materialSyncTasks, '料品同步任务', eligibility.then(enabled => enabled ? listMaterialSyncTasks(scope.token, true) : [])),
        ...(full ? [
          read(programTemplateTasks, '程序模板待办', listProgramTemplateTasks(scope.token), extraFailures),
          read(editLocks, '编辑锁', listEditLocks(scope.token), extraFailures),
          read(passwordResetTasks, '密码重置待办', requestPasswordResetTasks(), extraFailures),
        ] : []),
      ])
      if (!current()) return false
      inboxFailures.value = failures
      if (full) extraInboxFailures.value = extraFailures
      return true
    } catch (error) {
      if (current() && error instanceof PdmApiError && error.status === 401) resetApprovalInbox()
      else if (current()) inboxFailures.value = ['审批待办']
      return false
    } finally {
      if (inboxRead === scope) inboxRead = undefined
    }
  }

  const approvalInboxIntervalMs = 30_000
  function scheduleApprovalInboxPolling() {
    if (approvalInboxTimer !== undefined) window.clearInterval(approvalInboxTimer)
    approvalInboxTimer = document.hidden ? undefined : window.setInterval(() => {
      if (!document.hidden) void refreshApprovalInbox()
    }, approvalInboxIntervalMs)
  }
  function approvalInboxVisibilityChanged() {
    scheduleApprovalInboxPolling()
    if (!document.hidden) void refreshApprovalInbox()
  }

  async function requestMaterialCodeApprovalTasks(eligibility: Promise<boolean>, token: string) {
    if (!hasPermission('project.view') || !await eligibility) return []
    const applications = await listMaterialCodeApplications(token, undefined, 'Pending')
    return applications.filter(application => application.canDecide === true || application.canEmergencyDecide
      || application.canDecide == null && hasPermission('approval.decide'))
  }

  async function requestMaterialNotificationEligibility(token: string, current: () => boolean, unavailable: (label: string) => void) {
    let enabled = false
    if (hasPermission('material.view')) {
      try { enabled = (await readMaterialNotificationPermission(token)).enabled }
      catch (error) {
        if (error instanceof PdmApiError && error.status === 401) throw error
        if (!(error instanceof PdmApiError && [403, 404].includes(error.status))) unavailable('料品消息权限')
      }
    }
    if (!current()) return false
    canReceiveMaterialNotifications.value = enabled
    if (!enabled) { materialCodeApprovalTasks.value = []; materialSyncTasks.value = [] }
    return enabled
  }

  async function requestPasswordResetTasks() {
    if (!['Administrator', 'platform_admin', 'developer'].some(hasRole)) return []
    try {
      return await listPasswordResetTasks(accessToken)
    } catch {
      return []
    }
  }

  async function resetRequestedPassword(taskId: string) {
    operationPending.value = true
    try {
      await resetRequestedPasswordRequest(taskId, accessToken)
      passwordResetTasks.value = await requestPasswordResetTasks()
    } finally { operationPending.value = false }
  }

  async function requestEditLockRelease(documentId: string, reason: string) {
    operationPending.value = true
    try { await requestEditLockReleaseRequest(documentId, reason, accessToken); editLocks.value = await requestEditLocks() }
    finally { operationPending.value = false }
  }

  async function refreshReleasedEditLock(documentId: string, token: string, company: string, expected?: { sessionId: string; checkedOutAt: string }) {
    if (accessToken !== token || activeCompanyId.value !== company) return
    editLocks.value = editLocks.value.filter(lock => lock.documentId !== documentId
      || (expected && (lock.sessionId !== expected.sessionId || lock.checkedOutAt !== expected.checkedOutAt)))
    try {
      const locks = await requestEditLocks()
      if (accessToken === token && activeCompanyId.value === company) editLocks.value = locks
    } catch {
      // 已释放的权限从本地列表移除，其他记录在下一次刷新时同步。
    }
  }

  async function forceReleaseEditLock(documentId: string, reason: string, expected?: { sessionId: string; checkedOutAt: string }) {
    const token = accessToken, company = activeCompanyId.value
    operationPending.value = true
    try {
      await forceReleaseEditLockRequest(documentId, reason, token, expected)
      await refreshReleasedEditLock(documentId, token, company, expected)
    }
    finally { operationPending.value = false }
  }

  async function emergencyReleaseEditLock(documentId: string, sessionId: string, checkedOutAt: string, reason: string) {
    const token = accessToken, company = activeCompanyId.value
    operationPending.value = true
    try {
      await emergencyReleaseEditLockRequest(documentId, sessionId, checkedOutAt, reason, token)
      await refreshReleasedEditLock(documentId, token, company, { sessionId, checkedOutAt })
    }
    finally { operationPending.value = false }
  }

  async function loadProjectAuditEntries(mode: 'full' | 'retry' = 'full') {
    const scope = projectReadScope()
    if (!scope.id) return
    const sequence = ++projectAuditReadSequence
    const byId = new Map(projects.value.map(item => [item.id, item]))
    const active = byId.get(scope.id) ?? project.value
    const rootProjectId = active.rootProjectId ?? active.parentProjectId ?? active.id
    const belongsToRoot = (candidate: ProjectSummary) => {
      if (candidate.id === rootProjectId || candidate.rootProjectId === rootProjectId) return true
      const seen = new Set<string>()
      let parentProjectId = candidate.parentProjectId
      while (parentProjectId && !seen.has(parentProjectId)) {
        if (parentProjectId === rootProjectId) return true
        seen.add(parentProjectId)
        parentProjectId = byId.get(parentProjectId)?.parentProjectId
      }
      return false
    }
    const scopedProjects = projects.value.filter(belongsToRoot)
    if (!scopedProjects.some(item => item.id === active.id)) scopedProjects.unshift(active)
    const retry = mode === 'retry' && projectAuditFailedIds.size > 0
    const ids = scopedProjects.map(item => item.id).filter(id => !retry || projectAuditFailedIds.has(id))
    const results = await readProjectRecordAudits(scope.id, ids, scope.token)
    if (!scope.current() || sequence !== projectAuditReadSequence) return
    const byProject = new Map<string, AuditEntry[]>()
    if (retry) for (const entry of projectAuditEntries.value) {
      if (!entry.projectId) continue
      const entries = byProject.get(entry.projectId) ?? []
      entries.push(entry)
      byProject.set(entry.projectId, entries)
    }
    for (const result of results) byProject.set(result.projectId, result.status === 200
      ? result.entries.map(entry => ({ ...entry, projectId: result.projectId })) : [])
    projectAuditProjects.value = scopedProjects
    projectAuditEntries.value = scopedProjects.flatMap(item => byProject.get(item.id) ?? [])
      .sort((left, right) => right.occurredAt.localeCompare(left.occurredAt))
    projectAuditFailedIds = new Set(results.filter(result => result.status !== 200 && result.status !== 404
      && (result.status !== 403 || result.projectId === scope.id)).map(result => result.projectId))
    const activeDenied = results.some(result => result.projectId === scope.id && result.status === 403)
    projectAuditError.value = activeDenied ? '当前账号没有查看此项目记录的权限。'
      : projectAuditFailedIds.size ? '项目记录未能全部读取，请重试。' : ''
    if (projectAuditError.value) throw new Error(projectAuditError.value)
  }

  async function loadStorageStatus() {
    storageStatus.value = await getStorageStatus(project.value.id, accessToken)
  }

  async function applySession(session: AuthSession) {
    if (currentUsername.value !== session.username || activeCompanyId.value !== (session.activeCompanyId ?? session.primaryCompanyId ?? '')) {
      authenticated.value = false
      desktopNotificationBackground = false
      resetApprovalInbox()
    } else if (JSON.stringify(currentPermissions.value) !== JSON.stringify(session.permissions ?? [])) resetApprovalInbox()
    persistentSession = session
    accessToken = session.accessToken
    postDesktopMessage('session-ready', {
      accessToken: session.accessToken, activeCompanyId: session.activeCompanyId ?? session.primaryCompanyId, username: session.username,
    })
    currentUser.value = (session.displayName?.trim() && session.displayName.trim().toLowerCase() !== session.username.toLowerCase() ? session.displayName.trim() : '姓名待补充')
    currentUsername.value = session.username
    currentRole.value = session.role
    currentRoles.value = session.roles?.length ? [...new Set(session.roles)] : [session.role]
    currentPermissions.value = session.permissions ?? []
    primaryCompanyId.value = session.primaryCompanyId ?? ''
    activeCompanyId.value = session.activeCompanyId ?? session.primaryCompanyId ?? ''
    activeCompanyName.value = session.activeCompanyName ?? ''
    crossCompanyView.value = session.crossCompanyView ?? false
    accessibleCompanies.value = session.accessibleCompanies ?? []
    if (activeCompanyId.value) window.localStorage.setItem(activeCompanyKey, activeCompanyId.value)
    if (currentProfile.value?.username !== session.username) {
      currentProfile.value = { username: session.username, displayName: (session.displayName?.trim() && session.displayName.trim().toLowerCase() !== session.username.toLowerCase() ? session.displayName.trim() : '姓名待补充'), gender: 'unspecified' }
    }
    saveSessionLocally(session)
    scheduleSessionRenewal(session)
    // 本机偏好同步初始化，远端列设置在后台更新，不阻塞登录或项目加载。
    void initializeTablePreferences(session.username, activeCompanyId.value, session.accessToken)
    if (accessToken !== session.accessToken || persistentSession?.username !== session.username) return
    authenticated.value = true
  }

  function clearSession() {
    initialPasswordChangeRequired.value = false
    closeVersionComparison()
    clearTablePreferencesSession()
    reloadRequestSequence += 1
    globalLoadErrors = []
    loading.value = false
    accessToken = ''
    desktopNotificationBackground = false
    postDesktopMessage('session-clear')
    authenticated.value = false
    currentUser.value = ''
    currentUsername.value = ''
    currentRole.value = ''
    currentRoles.value = []
    currentPermissions.value = []
    primaryCompanyId.value = ''
    activeCompanyId.value = ''
    activeCompanyName.value = ''
    crossCompanyView.value = false
    accessibleCompanies.value = []
    currentProfile.value = null
    ready.value = false
    projects.value = []
    projectNumberingOptions.value = { organizations: [], projectTypes: [], equipmentTypes: [] }
    customers.value = []
    crmIntegrationSettings.value = { ...defaultCrmIntegrationSettings }
    users.value = []
    organizationDirectory.value = { organizations: [], units: [], memberships: [], managers: [], users: [] }
    rolePermissionDirectory.value = { permissions: [], roles: [] }
    systemSettings.value = { ...defaultSystemSettings }
    equipmentTypes.value = []
    folderTemplate.value = []
    clearProjectWorkspace()
    resetApprovalInbox()
    persistentSession = null
    if (sessionRenewTimer !== undefined) window.clearTimeout(sessionRenewTimer)
    sessionRenewTimer = undefined
    clearPlmStorage(window.localStorage, sessionKey)
    clearPlmStorage(window.sessionStorage, sessionKey)
  }

  function saveSessionLocally(session: AuthSession) {
    const serialized = JSON.stringify(session)
    window.localStorage.setItem(sessionKey, serialized)
    window.localStorage.setItem(legacySessionKey, serialized)
    clearPlmStorage(window.sessionStorage, sessionKey)
  }

  function scheduleSessionRenewal(session: AuthSession) {
    if (sessionRenewTimer !== undefined) window.clearTimeout(sessionRenewTimer)
    if (!session.resumeToken) return
    const delay = Math.max(5_000, new Date(session.expiresAt).getTime() - Date.now() - 5 * 60_000)
    sessionRenewTimer = window.setTimeout(() => void renewPersistentSession(), Math.min(delay, 2_147_000_000))
  }

  async function renewPersistentSession(): Promise<boolean> {
    if (sessionRenewal) return sessionRenewal
    if (!persistentSession?.resumeToken) return false
    const wasAuthenticated = authenticated.value
    sessionRenewal = (async () => {
      try {
        const session = await apiResumeSession(persistentSession!.resumeToken, persistentSession!.desktopHandoff)
        const permissionsChanged = JSON.stringify(currentPermissions.value) !== JSON.stringify(session.permissions ?? [])
        await applySession(session)
        authInitialized.value = true
        if (!wasAuthenticated || permissionsChanged) await reload()
        return true
      } catch (error) {
        if (error instanceof PdmApiError && (error.status === 401 || error.status === 400)) {
          clearSession()
          loginError.value = /[\u3400-\u9fff]/.test(error.message) ? error.message : '登录已失效，请重新登录。'
        } else if (persistentSession) {
          sessionRenewTimer = window.setTimeout(() => void renewPersistentSession(), 60_000)
        }
        return false
      } finally {
        sessionRenewal = null
      }
    })()
    return sessionRenewal
  }

  function switchCompany(companyId: string) {
    const company = accessibleCompanies.value.find(item => item.id === companyId)
    if (!company || companyId === activeCompanyId.value) return
    resetApprovalInbox()
    activeCompanyId.value = companyId
    activeCompanyName.value = company.name
    if (persistentSession) {
      persistentSession = { ...persistentSession, activeCompanyId: companyId, activeCompanyName: company.name }
      saveSessionLocally(persistentSession)
    }
    window.localStorage.setItem(activeCompanyKey, companyId)
    postDesktopMessage('session-ready', { accessToken, activeCompanyId: companyId, username: currentUsername.value })
    window.location.reload()
  }

  async function loadAdminSettings() {
    const username = currentUsername.value
    const companyId = activeCompanyId.value
    const sameScope = () => Boolean(accessToken) && currentUsername.value === username && activeCompanyId.value === companyId
    for (let attempt = 0; attempt < 2 && sameScope(); attempt++) {
      const token = accessToken
      try {
        const [crm, folders, roles] = await Promise.all([
          hasPermission('settings.customer.manage') ? getCrmIntegrationSettings(token) : { ...defaultCrmIntegrationSettings },
          hasPermission('settings.folder.manage') ? listFolderTemplate(token) : [],
          hasPermission('system.role.view') ? getRolePermissionDirectory(token) : { permissions: [], roles: [] },
        ])
        if (!sameScope()) return false
        if (accessToken !== token) continue
        crmIntegrationSettings.value = crm
        folderTemplate.value = folders
        rolePermissionDirectory.value = roles
        return true
      } catch (error) {
        if (!sameScope()) return false
        if (accessToken === token) throw error
      }
    }
    if (sameScope()) throw new Error('登录会话正在更新，请重试。')
    return false
  }

  async function reload(projectId?: string, refreshGlobal = true, tabs?: readonly string[]) {
    if (!accessToken) return
    const wasReady = ready.value
    const requestSequence = ++reloadRequestSequence
    const bomDeleteSequence = confirmedBomDeleteSequence
    loadedProjectTabs.clear()
    projectTabLoadedAt.clear()
    pendingProjectTabs.clear()
    const profileRevision = profileSaveRevision
    const profileWasSaving = profileSavesPending > 0
    loading.value = true
    loadError.value = ''
    try {
      const auxiliaryErrors: string[] = refreshGlobal ? [] : [...globalLoadErrors]
      async function optional<T>(label: string, request: Promise<T>, fallback: T): Promise<T> {
        try {
          return await request
        } catch (error) {
          if (error instanceof PdmApiError && error.status === 401) throw error
          auxiliaryErrors.push(`${label}：${messageFrom(error)}`)
          return fallback
        }
      }
      if (refreshGlobal) {
        const [loadedProjects, loadedOptions, loadedCustomers, loadedDirectory, loadedProfile, loadedValidationRules, loadedSettingsResult, loadedEquipmentTypes] = await Promise.all([
          withLoadContext('项目列表', listProjects(accessToken)),
          optional('项目编号选项', getProjectNumberingOptions(accessToken), projectNumberingOptions.value),
          optional('客户列表', listCustomers(accessToken), customers.value),
          optional('组织目录', getOrganizationDirectory(accessToken), organizationDirectory.value),
          optional('个人资料', getMyProfile(accessToken), currentProfile.value),
          optional('BOM校验规则', getBomValidationRules(accessToken).catch(error => {
            if (error instanceof PdmApiError && error.status !== 404) throw error
            return defaultSystemSettings.validationRules
          }), systemSettings.value.validationRules),
          hasPermission('settings.storage.manage') ? optional('系统设置', getSystemSettings(accessToken), null) : Promise.resolve(null),
          hasPermission('settings.storage.manage') ? optional('设备类型', listEquipmentTypes(accessToken), equipmentTypes.value) : Promise.resolve([]),
          loadMyApprovalTasks(),
        ])
        if (requestSequence !== reloadRequestSequence) return
        projects.value = loadedProjects
        projectNumberingOptions.value = loadedOptions
        customers.value = loadedCustomers
        organizationDirectory.value = loadedDirectory
        users.value = loadedDirectory.users
        if (!profileWasSaving && profileSavesPending === 0 && profileRevision === profileSaveRevision) currentProfile.value = loadedProfile
        systemSettings.value = { ...systemSettings.value, validationRules: loadedValidationRules }
        if (hasPermission('settings.storage.manage')) {
          const loadedSettings = loadedSettingsResult ?? systemSettings.value
          const mergedSettings = { ...systemSettings.value, ...loadedSettings }
          systemSettings.value = {
            ...systemSettings.value,
            ...loadedSettings,
            bomPropertyMappings: loadedSettings.bomPropertyMappings?.length ? loadedSettings.bomPropertyMappings : bomPropertyMappingsFromLegacy(mergedSettings),
            validationRules: loadedSettings.validationRules ?? loadedValidationRules,
          }
          equipmentTypes.value = loadedEquipmentTypes
        } else equipmentTypes.value = []
        globalLoadErrors = [...auxiliaryErrors]
      }
      const selectedProject = projects.value.find(candidate => candidate.id === projectId)
        ?? (project.value.id ? projects.value.find(candidate => candidate.id === project.value.id) : undefined)
      if (!selectedProject) {
        clearProjectWorkspace()
        loadError.value = auxiliaryErrors.join('；')
        ready.value = true
        serviceOnline.value = true
        return
      }

      const keepSelection = selectedProject.id === project.value.id
      const readSource = sourceDataRequestedProjectId.value === selectedProject.id && (!tabs || tabs.includes('bom'))
      const data = await loadProjectWorkspace(selectedProject.id, accessToken, readSource, currentPermissions.value, tabs)
      if (requestSequence !== reloadRequestSequence) return
      const previousSelectedId = keepSelection ? selectedId.value : ''
      if (!keepSelection || !data.project.canReadContent) {
        drawingReviewCandidates.value = []
        drawingReviewReviewers.value = []
        projectAuditEntries.value = []
        projectAuditProjects.value = []
        projectAuditError.value = ''
        projectAuditFailedIds.clear()
      }
      const keepCurrentBom = keepSelection && bomDeleteSequence !== confirmedBomDeleteSequence && data.project.canReadContent
        && canViewProjectTab(projectCenterPermissions(data.project, currentPermissions.value), 'bom')
      if (!keepCurrentBom) acceptWorkspaceSource(data, readSource)
      moduleErrors.value = keepCurrentBom ? [...moduleErrors.value.filter(error => error.tab === 'bom'), ...data.moduleErrors.filter(error => error.tab !== 'bom')] : data.moduleErrors
      for (const tab of tabs ?? ['documents', 'files', 'bom', 'release']) if (!(keepCurrentBom && tab === 'bom') && !data.moduleErrors.some(error => error.tab === tab)) { loadedProjectTabs.add(tab); projectTabLoadedAt.set(tab, Date.now()) }
      project.value = data.project
      if (!refreshGlobal) projects.value = projects.value.map(candidate => candidate.id === data.project.id ? { ...candidate, ...data.project } : candidate)
      projectFolders.value = data.folders
      managedDocuments.value = data.documents
      documentRelations.value = data.documentRelations
      root.value = data.root
      hasDocuments.value = data.hasDocuments
      if (!keepCurrentBom) {
        standardBom.value = data.standardBom
        nonStandardBom.value = data.nonStandardBom
        unclassifiedBom.value = data.unclassifiedBom
        electricalBom.value = data.electricalBom
        bomEmptyDeclarations.value = data.bomEmptyDeclarations
        bomVersions.value = data.bomVersions
      }
      bomBaselines.value = data.bomBaselines
      drawingReviews.value = data.drawingReviews
      materialCodeApplications.value = data.materialCodeApplications
      releasePackages.value = data.releasePackages ?? (data.releasePackage ? [data.releasePackage] : [])
      const selectedStillExists = previousSelectedId
        && (findNode(data.root, previousSelectedId)
          || data.documents.some(document => `document-${document.id}` === previousSelectedId))
      selectedId.value = selectedStillExists ? previousSelectedId : documentFilter.value === 'drawing' ? '' : data.root.id
      ready.value = true
      loadError.value = auxiliaryErrors.join('；')
      serviceOnline.value = true
    } catch (error) {
      if (requestSequence !== reloadRequestSequence) return
      ready.value = wasReady
      if (error instanceof PdmApiError && error.status === 401) {
        clearSession()
        loginError.value = '登录已失效，请重新登录。'
      } else {
        loadError.value = messageFrom(error)
      }
    } finally {
      if (requestSequence === reloadRequestSequence) loading.value = false
    }
  }

  async function refreshProjectSummaries() {
    if (!accessToken || loading.value) return
    try {
      const loadedProjects = await listProjects(accessToken)
      if (JSON.stringify(projects.value) !== JSON.stringify(loadedProjects)) projects.value = loadedProjects
      const current = loadedProjects.find(candidate => candidate.id === project.value.id)
      if (current) {
        project.value = {
          ...project.value,
          hasUnreceivedNonStandardRelease: current.hasUnreceivedNonStandardRelease,
          latestPurchasedBomPublishedAt: current.latestPurchasedBomPublishedAt,
          hasReleaseAttention: current.hasReleaseAttention,
          latestPublishedAt: current.latestPublishedAt,
          documentCount: current.documentCount,
          businessStatus: current.businessStatus,
          rootDocumentCheckedOutBy: current.rootDocumentCheckedOutBy,
        }
      }
    } catch (error) {
      if (error instanceof PdmApiError && error.status === 401) handleSessionExpired()
    }
  }

  async function refreshOpenProjectDocuments(force = false) {
    if (!projectPageActive || activeProjectTab !== 'documents' || document.hidden) return
    if (!accessToken || !ready.value || !project.value.id || loading.value || operationPending.value || (projectDocumentRefreshPending && !force)) return
    const projectId = project.value.id, token = accessToken, company = activeCompanyId.value
    const sequence = ++projectDocumentRefreshSequence
    projectDocumentRefreshPending = true
    try {
      const data = await loadProjectDocumentWorkspace(projectId, token)
      if (project.value.id !== projectId || accessToken !== token || activeCompanyId.value !== company || sequence !== projectDocumentRefreshSequence) return
      const previousSelectedId = selectedId.value
      projectTabLoadedAt.set('documents', Date.now())
      managedDocuments.value = data.documents
      documentRelations.value = data.documentRelations
      root.value = data.root
      hasDocuments.value = data.hasDocuments
      const selectedStillExists = previousSelectedId
        && (findNode(data.root, previousSelectedId)
          || data.documents.some(document => `document-${document.id}` === previousSelectedId))
      if (!selectedStillExists) selectedId.value = documentFilter.value === 'drawing' ? '' : data.root.id
    } catch (error) {
      if (accessToken === token && error instanceof PdmApiError && error.status === 401) handleSessionExpired()
    } finally {
      if (sequence === projectDocumentRefreshSequence) projectDocumentRefreshPending = false
    }
  }

  function refreshOpenProjectOnFocus() {
    // 即使没有打开项目，回到窗口时也需同步本人待办。与可见性事件复用进行中的读取。
    if (!document.hidden) void refreshApprovalInbox()
    if (!authenticated.value || !project.value.id || loading.value) return
    void refreshProjectSummaries()
    if (projectPageActive && activeProjectTab === 'documents') {
      void refreshOpenProjectDocuments()
      void refreshDrawingReviews().catch(error => {
        if (error instanceof PdmApiError && error.status === 401) handleSessionExpired()
        else operationError.value = '图纸审核状态读取失败，请刷新重试。'
      })
    }
  }

  async function createProject(input: CreateProjectInput) {
    operationPending.value = true
    operationError.value = ''
    try {
      const created = await createProjectRequest(input, accessToken)
      await reload()
      return created
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function createSubproject(parentProjectId: string, items: CreateSubprojectInput[]) {
    operationPending.value = true
    operationError.value = ''
    try {
      const created = await createSubprojectRequest(parentProjectId, items, accessToken)
      await reload()
      return created
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function deleteProject(projectId: string) {
    operationPending.value = true
    operationError.value = ''
    try {
      await deleteProjectRequest(projectId, accessToken)
      if (project.value.id === projectId) clearProjectWorkspace()
      await reload()
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  function previewProjectCopy(projectId: string, input: ProjectCopyOptionsInput) {
    return previewProjectCopyRequest(projectId, input, accessToken)
  }

  async function copyProjectContent(projectId: string, input: ProjectCopyOptionsInput) {
    operationPending.value = true
    operationError.value = ''
    try {
      const copied = await copyProjectContentRequest(projectId, input, accessToken)
      await reload()
      return copied
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function updateOrganizationCounters(organizationId: string, currentProjectSequence: number, currentSerialSequence: number) {
    operationPending.value = true
    operationError.value = ''
    try {
      projectNumberingOptions.value = await updateOrganizationCountersRequest(organizationId, currentProjectSequence, currentSerialSequence, accessToken)
      return projectNumberingOptions.value
    } catch (error) {
      operationError.value = messageFrom(error)
      throw error
    } finally {
      operationPending.value = false
    }
  }

  async function saveCrmIntegrationSettings(input: UpdateCrmIntegrationInput) {
    operationPending.value = true
    try {
      crmIntegrationSettings.value = await updateCrmIntegrationSettingsRequest(input, accessToken)
      return crmIntegrationSettings.value
    } finally {
      operationPending.value = false
    }
  }

  async function testCrmIntegration(): Promise<CrmConnectionTestResult> {
    operationPending.value = true
    try {
      return await testCrmIntegrationRequest(accessToken)
    } finally {
      operationPending.value = false
    }
  }

  async function syncCrmCustomers(): Promise<CrmCustomerSyncResult> {
    operationPending.value = true
    try {
      const result = await syncCrmCustomersRequest(accessToken)
      customers.value = result.customers
      crmIntegrationSettings.value = result.settings
      return result
    } finally {
      operationPending.value = false
    }
  }

  async function saveProjectOrganization(input: SaveProjectOrganizationInput) {
    operationPending.value = true
    try {
      const saved = await saveProjectOrganizationRequest(input, accessToken)
      await reload(project.value.id)
      return saved
    } finally { operationPending.value = false }
  }

  async function saveOrganizationUnit(input: SaveOrganizationUnitInput) {
    operationPending.value = true
    try {
      const saved = await saveOrganizationUnitRequest(input, accessToken)
      organizationDirectory.value = await getOrganizationDirectory(accessToken)
      users.value = organizationDirectory.value.users
      return saved
    } finally { operationPending.value = false }
  }

  async function deleteOrganizationUnit(unitId: string) {
    const token = accessToken
    const companyId = activeCompanyId.value
    if (!token || operationPending.value) throw new Error('当前暂不能删除组织，请稍后重试。')
    operationPending.value = true
    try {
      await deleteOrganizationUnitRequest(unitId, token)
      if (token === accessToken && companyId === activeCompanyId.value) {
        organizationDirectory.value = {
          ...organizationDirectory.value,
          units: organizationDirectory.value.units.filter(unit => unit.id !== unitId),
        }
      }
    } finally { operationPending.value = false }
  }

  async function updateOrganizationMemberships(username: string, unitIds: string[], primaryUnitId: string | null) {
    operationPending.value = true
    try {
      organizationDirectory.value = await updateOrganizationMembershipsRequest(username, unitIds, primaryUnitId, accessToken)
      users.value = organizationDirectory.value.users
      return organizationDirectory.value
    } finally { operationPending.value = false }
  }

  async function saveUser(input: SavePdmUserInput, creating: boolean) {
    operationPending.value = true
    try {
      const saved = creating ? await createUserRequest(input, accessToken) : await updateUserRequest(input, accessToken)
      organizationDirectory.value = await getOrganizationDirectory(accessToken)
      users.value = organizationDirectory.value.users
      return saved
    } finally { operationPending.value = false }
  }

  async function resetUserPassword(username: string) {
    operationPending.value = true
    try { return await resetUserPasswordRequest(username, accessToken) }
    finally { operationPending.value = false }
  }

  async function deactivateUser(username: string) {
    operationPending.value = true
    try {
      const saved = await deactivateUserRequest(username, accessToken)
      const updated = organizationDirectory.value.users.map(user => user.username === username ? { ...user, isActive: saved.isActive } : user)
      organizationDirectory.value = { ...organizationDirectory.value, users: updated }
      users.value = updated
    } finally { operationPending.value = false }
  }

  async function deleteUser(username: string, detachUnitIds?: string[]) {
    operationPending.value = true
    try {
      await deleteUserRequest(username, accessToken, detachUnitIds)
      const removed = username.toLowerCase()
      const updated = organizationDirectory.value.users.filter(user => user.username.toLowerCase() !== removed)
      const memberships = organizationDirectory.value.memberships.filter(item => item.username.toLowerCase() !== removed)
      organizationDirectory.value = { ...organizationDirectory.value, users: updated, memberships }
      users.value = updated
    } finally { operationPending.value = false }
  }

  async function updateOrganizationUnitManagers(unitId: string, primaryManager: string, collaborativeManagers: string[]) {
    operationPending.value = true
    try {
      organizationDirectory.value = await updateOrganizationUnitManagersRequest(unitId, primaryManager, collaborativeManagers, accessToken)
      return organizationDirectory.value
    } finally { operationPending.value = false }
  }

  async function updateProjectExecutionUnit(projectId: string, executionUnitId: string) {
    operationPending.value = true
    try {
      const saved = await updateProjectExecutionUnitRequest(projectId, executionUnitId, accessToken)
      await reload(project.value.id)
      return saved
    } finally { operationPending.value = false }
  }

  async function updateProject(projectId: string, input: UpdateProjectInput) {
    operationPending.value = true
    try {
      const saved = await updateProjectRequest(projectId, input, accessToken)
      await reload(project.value.id)
      return saved
    } finally { operationPending.value = false }
  }

  async function updateMainProjectStaffing(projectId: string, input: MainProjectStaffingUpdate) {
    operationPending.value = true
    try {
      const saved = await updateMainProjectStaffingRequest(projectId, input, accessToken)
      await reload(project.value.id)
      return saved
    } finally { operationPending.value = false }
  }

  async function updateChildProjectDesigners(projectId: string, designers: string[]) {
    operationPending.value = true
    try {
      const saved = await updateChildProjectDesignersRequest(projectId, designers, accessToken)
      projects.value = projects.value.map(item => item.id === saved.id ? { ...item, ...saved } : item)
      if (project.value.id === saved.id) project.value = { ...project.value, ...saved }
      return saved
    } finally { operationPending.value = false }
  }

  async function updateProjectPhaseOwners(projectId: string, phaseOwners: ProjectPhaseOwners, scope?: import('../types').ProjectPhaseOwnerUpdateScope) {
    operationPending.value = true
    try {
      const saved = await updateProjectPhaseOwnersRequest(projectId, phaseOwners, accessToken, scope)
      projects.value = projects.value.map(item => item.id === saved.id ? { ...item, phaseOwners: saved.phaseOwners } : item)
      if (project.value.id === saved.id) project.value = { ...project.value, phaseOwners: saved.phaseOwners }
      return projects.value.find(item => item.id === saved.id) ?? saved
    } finally { operationPending.value = false }
  }

  async function updateChildProjectManager(projectId: string, projectManager: string) {
    operationPending.value = true
    try {
      const saved = await updateChildProjectManagerRequest(projectId, projectManager, accessToken)
      await reload(project.value.id)
      return saved
    } finally { operationPending.value = false }
  }

  async function saveSystemSettings(settings: PdmSystemSettings) {
    operationPending.value = true
    try {
      const saved = await updateSystemSettingsRequest(settings, accessToken)
      systemSettings.value = {
        ...settings,
        ...saved,
        bomPropertyMappings: saved.bomPropertyMappings ?? settings.bomPropertyMappings,
        validationRules: saved.validationRules ?? settings.validationRules,
      }
      return systemSettings.value
    } finally {
      operationPending.value = false
    }
  }

  async function saveEquipmentType(input: EquipmentTypeDefinition) {
    operationPending.value = true
    try {
      const saved = await saveEquipmentTypeRequest(input, accessToken)
      const [loadedOptions, loadedEquipmentTypes] = await Promise.all([getProjectNumberingOptions(accessToken), listEquipmentTypes(accessToken)])
      projectNumberingOptions.value = loadedOptions
      equipmentTypes.value = loadedEquipmentTypes
      return saved
    } finally {
      operationPending.value = false
    }
  }

  async function setEquipmentTypesActive(codes: number[], isActive: boolean) {
    const token = accessToken
    operationPending.value = true
    try {
      const updated = await setEquipmentTypesActiveRequest(codes, isActive, token)
      if (token !== accessToken) return
      const byCode = new Map(equipmentTypes.value.map(item => [item.code, item]))
      for (const item of updated) byCode.set(item.code, item)
      equipmentTypes.value = [...byCode.values()].sort((a, b) => a.code - b.code)
      projectNumberingOptions.value = {
        ...projectNumberingOptions.value,
        equipmentTypes: equipmentTypes.value.filter(item => item.isActive !== false),
      }
    } finally {
      operationPending.value = false
    }
  }

  async function updateProjectFolderPermissions(folderId: string, permissions: FolderPermissionRule[]) {
    if (!project.value.id) throw new Error('请先进入项目。')
    operationPending.value = true
    try {
      projectFolders.value = await updateProjectFolderPermissionsRequest(project.value.id, folderId, permissions, accessToken)
      return projectFolders.value
    } finally { operationPending.value = false }
  }

  async function saveFolderTemplate(nodes: ProjectFolderTemplateNode[]) {
    const projectId = project.value.id
    const token = accessToken
    operationPending.value = true
    try {
      folderTemplate.value = await saveFolderTemplateRequest(nodes, accessToken)
      if (projectId && hasPermission('project.content.view')) {
        const folders = await listProjectFolders(projectId, token)
        if (project.value.id === projectId && accessToken === token) projectFolders.value = folders
      }
      return folderTemplate.value
    } finally { operationPending.value = false }
  }

  async function updateRolePermissions(role: string, permissions: string[]) {
    operationPending.value = true
    try {
      rolePermissionDirectory.value = await updateRolePermissionsRequest(role, permissions, accessToken)
      if (hasRole(role)) {
        resetApprovalInbox()
        currentPermissions.value = [...new Set(rolePermissionDirectory.value.roles
          .filter(item => hasRole(item.role))
          .flatMap(item => item.permissions))]
        const stored = restoreSession()
        if (stored) await applySession({ ...stored, permissions: currentPermissions.value })
        await loadMyApprovalTasks()
      }
      return rolePermissionDirectory.value
    } finally { operationPending.value = false }
  }

  async function createRole(input: CreateRoleInput) {
    operationPending.value = true
    try {
      rolePermissionDirectory.value = await createRoleRequest(input, accessToken)
      return rolePermissionDirectory.value
    } finally { operationPending.value = false }
  }

  async function deleteRole(role: string) {
    operationPending.value = true
    try {
      rolePermissionDirectory.value = await deleteRoleRequest(role, accessToken)
      return rolePermissionDirectory.value
    } finally { operationPending.value = false }
  }

  async function selectProject(projectId: string, tab = 'overview') {
    activeProjectTab = tab
    if (ready.value && project.value.id === projectId) { if (tab !== 'overview') await ensureProjectTab(tab); return }
    await reload(projectId, !ready.value || !projects.value.some(candidate => candidate.id === projectId), tab === 'overview' ? [] : projectTabModules(tab))
  }

  function projectTabModules(tab: string) {
    // BOM内可直接发起发布，必须同时读取历史，才能判断发布阶段与本次增补范围。
    if (tab === 'overview' || tab === 'release' || tab === 'bom') return ['bom', 'documents', 'release']
    if (tab === 'files') return [tab, 'documents']
    return [tab]
  }

  async function ensureProjectTab(tab: string, refresh: boolean | 'release' = false, preserveBomOnReadFailure = false) {
    if (!preserveBomOnReadFailure) activeProjectTab = tab
    // 审图后返回原单需要复核项目权限和发布状态，仍有效的图档树和 BOM 无需再次读取。
    const modules = projectTabModules(tab).filter(item => ['documents', 'files', 'bom', 'release'].includes(item)
      && (refresh === true || refresh === item || !loadedProjectTabs.has(item) || Date.now() - (projectTabLoadedAt.get(item) ?? 0) > 30000))
    if (!project.value.id || (!modules.length && !refresh)) return
    const id = project.value.id, generation = reloadRequestSequence, token = accessToken
    const bomDeleteSequence = confirmedBomDeleteSequence
    const key = `${id}:${modules.join(',')}`
    const existing = pendingProjectTabs.get(key)
    if (existing && !refresh) return await existing
    const version = (projectTabReadVersions.get(key) ?? 0) + 1
    projectTabReadVersions.set(key, version)
    const pending = (async () => {
      const readSource = sourceDataRequestedProjectId.value === id && modules.includes('bom')
      const data = await loadProjectWorkspace(id, token, readSource, currentPermissions.value, modules, refresh ? undefined : project.value)
      if (token !== accessToken || generation !== reloadRequestSequence || project.value.id !== id || projectTabReadVersions.get(key) !== version) return false
      if (modules.includes('bom') && bomDeleteSequence !== confirmedBomDeleteSequence && data.project.canReadContent
        && canViewProjectTab(projectCenterPermissions(data.project, currentPermissions.value), 'bom')) return false
      if (refresh) { project.value = data.project; projects.value = projects.value.map(item => item.id === id ? { ...item, ...data.project } : item) }
      if (!data.project.canReadContent) { loadedProjectTabs.clear(); modules.splice(0, modules.length, 'documents', 'files', 'bom', 'release') }
      acceptWorkspaceSource(data, readSource)
      const bomErrors = preserveBomOnReadFailure ? data.moduleErrors.filter(error => error.tab === 'bom' || error.tab === 'release') : []
      const retained = new Set<string>()
      for (const module of ['bom', 'release']) {
        const errors = bomErrors.filter(error => error.tab === module)
        if (loadedProjectTabs.has(module) && data.project.canReadContent && canViewProjectTab(projectCenterPermissions(data.project, currentPermissions.value), module)
          && errors.length && errors.every(error => error.status === undefined || error.status >= 500 || error.status === 408 || error.status === 429)) retained.add(module)
      }
      moduleErrors.value = [...moduleErrors.value.filter(error => !modules.includes(error.tab)), ...data.moduleErrors.filter(error => !retained.has(error.tab))]
      if (modules.includes('documents')) { managedDocuments.value = data.documents; documentRelations.value = data.documentRelations; root.value = data.root; hasDocuments.value = data.hasDocuments; drawingReviews.value = data.drawingReviews; if (!findNode(data.root, selectedId.value) && !data.documents.some(document => `document-${document.id}` === selectedId.value)) selectedId.value = documentFilter.value === 'drawing' ? '' : data.root.id }
      if (modules.includes('files')) projectFolders.value = data.folders
      if (modules.includes('bom') && !retained.has('bom')) { standardBom.value = data.standardBom; nonStandardBom.value = data.nonStandardBom; unclassifiedBom.value = data.unclassifiedBom; electricalBom.value = data.electricalBom; bomEmptyDeclarations.value = data.bomEmptyDeclarations; bomVersions.value = data.bomVersions }
      if (modules.includes('release') && !retained.has('release')) { bomBaselines.value = data.bomBaselines; materialCodeApplications.value = data.materialCodeApplications; releasePackages.value = data.releasePackages }
      for (const item of modules) {
        if (data.moduleErrors.some(error => error.tab === item)) {
          if (!retained.has(item)) loadedProjectTabs.delete(item)
          projectTabLoadedAt.delete(item)
        } else { loadedProjectTabs.add(item); projectTabLoadedAt.set(item, Date.now()) }
      }
      if (preserveBomOnReadFailure && (!data.project.canReadContent || !canViewProjectTab(projectCenterPermissions(data.project, currentPermissions.value), 'bom')))
        throw new Error('当前账号没有该项目的BOM查看权限。')
      if (bomErrors.length) throw new Error('BOM刷新失败，请重试。' + bomErrors.map(error => error.module + '：' + error.message).join('；'))
      return true
    })()
    pendingProjectTabs.set(key, pending)
    try { return await pending } finally { if (pendingProjectTabs.get(key) === pending) pendingProjectTabs.delete(key) }
  }

  function closeProject() {
    clearProjectWorkspace()
  }

  async function login(username: string, password: string, rememberCredentials = false, newPassword?: string) {
    loginPending.value = true
    loginError.value = ''
    try {
      const session = await apiLogin(username, password, newPassword)
      initialPasswordChangeRequired.value = false
      if (rememberCredentials) {
        postDesktopMessage('credentials-save', { username: username.trim(), password: newPassword ?? password })
      } else {
        postDesktopMessage('credentials-clear')
      }
      await applySession(session)
      await reload()
    } catch (error) {
      clearSession()
      const firstPasswordPrompt = error instanceof PdmApiError && error.code === 'initial_password_change_required'
      initialPasswordChangeRequired.value = firstPasswordPrompt || newPassword !== undefined
      loginError.value = error instanceof PdmApiError && error.status === 401
        ? '用户名或密码错误。'
        : firstPasswordPrompt ? '' : messageFrom(error)
    } finally {
      loginPending.value = false
    }
  }

  function cancelInitialPasswordChange() {
    initialPasswordChangeRequired.value = false
    loginError.value = ''
  }

  async function saveMyProfile(profile: Pick<PdmUserProfile, 'landline' | 'mobilePhone' | 'email' | 'gender' | 'nickname'> & { theme?: string }) {
    const revision = ++profileSaveRevision
    const username = currentUsername.value
    const token = accessToken
    profileSavesPending++
    const save = profileSaveQueue.then(async () => {
      if (!authenticated.value || currentUsername.value !== username || accessToken !== token) throw new Error('登录状态已变化，请重新保存个人设置。')
      const saved = await updateMyProfileRequest(profile, token)
      if (revision === profileSaveRevision && currentUsername.value === username && accessToken === token) currentProfile.value = saved
      return saved
    }).finally(() => { profileSavesPending-- })
    profileSaveQueue = save.then(() => undefined, () => undefined)
    return await save
  }

  async function changeMyPassword(currentPassword: string, password: string) {
    const session = await changeMyPasswordRequest(currentPassword, password, accessToken)
    const profile = currentProfile.value
    await applySession(session)
    currentProfile.value = profile
  }

  function logout() {
    if (accessToken) void logoutSession(accessToken).catch(() => { loginError.value = '已退出本页面；服务器暂未连接，原登录名额将在约5分钟后释放。' })
    clearSession()
    loginError.value = ''
    loadError.value = ''
  }

  function handleSessionExpired(event?: Event) {
    const detail = (event as CustomEvent<{ token?: string; final?: boolean; message?: string }> | undefined)?.detail
    const expiredToken = detail?.token
    if (expiredToken && expiredToken !== accessToken) return
    if (detail?.final) {
      clearSession()
      loginError.value = detail.message || '登录已失效，请重新登录。'
      return
    }
    if (persistentSession?.resumeToken) {
      void renewPersistentSession()
      return
    }
    if (authenticated.value) clearSession()
    loadError.value = ''
    loginError.value = '登录已过期，请重新登录。'
  }

  function parseSession(value: string | null): AuthSession | null {
    try {
      if (!value) return null
      const session = JSON.parse(value) as AuthSession
      if (!session.accessToken || (!session.resumeToken && new Date(session.expiresAt).getTime() <= Date.now())) return null
      return session
    } catch {
      return null
    }
  }

  function restoreSession(): AuthSession | null {
    try { return parseSession(readPlmStorage(window.localStorage, sessionKey) ?? readPlmStorage(window.sessionStorage, sessionKey)) }
    catch { return null }
  }

  async function syncBrowserSession(event: StorageEvent) {
    if (event.key !== sessionKey && event.key !== legacySessionKey) return
    if (!event.newValue) { if (authenticated.value) clearSession(); return }
    const session = parseSession(event.newValue)
    if (session && session.accessToken !== accessToken) await applySession(session)
  }

  function handleDesktopNotificationState(event: MessageEvent) {
    const message = event.data as {
      type?: string; payload?: { background?: boolean; companyId?: string; username?: string; closedIds?: string[] }
    } | undefined
    if (message?.type !== 'desktop-notification-state' || !message.payload) return
    const state = message.payload
    if (state.companyId !== activeCompanyId.value || state.username?.toLowerCase() !== currentUsername.value.toLowerCase()) return
    const wasInBackground = desktopNotificationBackground
    desktopNotificationBackground = Boolean(state.background)
    for (const id of state.closedIds ?? []) notificationPopups.dismiss(id)
    if (desktopNotificationBackground) notificationPopups.clear()
    else if (wasInBackground) void refreshNotificationReminders()
  }

  const refreshAuthorization = () => {
    resetApprovalInbox()
    void renewPersistentSession().then(() => reload())
  }
  onMounted(async () => {
    window.addEventListener('pdm-authorization-changed', refreshAuthorization)
    window.addEventListener('storage', syncBrowserSession)
    sessionHeartbeatTimer = window.setInterval(() => { if (authenticated.value && accessToken) void heartbeatSession(accessToken).catch(() => {}) }, 60_000)
    window.addEventListener(sessionExpiredEvent, handleSessionExpired)
    window.addEventListener('focus', refreshOpenProjectOnFocus)
    releaseStatusTimer = window.setInterval(() => void refreshReleaseStatus(), 5000)
    scheduleApprovalInboxPolling()
    document.addEventListener('visibilitychange', approvalInboxVisibilityChanged)
    window.chrome?.webview?.addEventListener('message', handleDesktopNotificationState)
    projectSummaryTimer = window.setInterval(() => void refreshProjectSummaries(), 60_000)
    projectDocumentTimer = window.setInterval(() => void refreshOpenProjectDocuments(), 300_000)

    const controller = new AbortController()
    const timer = window.setTimeout(() => controller.abort(), 1600)
    void checkHealth(controller.signal).then(online => { serviceOnline.value = online }).finally(() => window.clearTimeout(timer))

    window.chrome?.webview?.addEventListener('message', (event) => {
      const message = event.data as { type?: string; payload?: { online?: boolean } }
      if (message.type === 'service-status') serviceOnline.value = Boolean(message.payload?.online)
    })

    try {
      const session = restoreSession()
      if (session) {
        persistentSession = session
        const accessTokenIsValid = !session.desktopHandoff && new Date(session.expiresAt).getTime() > Date.now()
        if (accessTokenIsValid) {
          await applySession(session)
          authInitialized.value = true
          await reload()
          if (persistentSession?.resumeToken) void renewPersistentSession()
        } else if (session.resumeToken) {
          await renewPersistentSession()
        }
      }
    } finally {
      authInitialized.value = true
    }
  })

  onBeforeUnmount(() => {
    inboxRead = undefined
    closeVersionComparison()
    window.removeEventListener('pdm-authorization-changed', refreshAuthorization)
    window.removeEventListener('storage', syncBrowserSession)
    if (sessionHeartbeatTimer !== undefined) window.clearInterval(sessionHeartbeatTimer)
    window.removeEventListener(sessionExpiredEvent, handleSessionExpired)
    window.removeEventListener('focus', refreshOpenProjectOnFocus)
    if (releaseStatusTimer !== undefined) window.clearInterval(releaseStatusTimer)
    if (approvalInboxTimer !== undefined) window.clearInterval(approvalInboxTimer)
    document.removeEventListener('visibilitychange', approvalInboxVisibilityChanged)
    window.chrome?.webview?.removeEventListener?.('message', handleDesktopNotificationState)
    if (projectSummaryTimer !== undefined) window.clearInterval(projectSummaryTimer)
    if (projectDocumentTimer !== undefined) window.clearInterval(projectDocumentTimer)
    if (sessionRenewTimer !== undefined) window.clearTimeout(sessionRenewTimer)
  })

  return {
    ensureProjectTab,
    isProjectTabLoaded: (tab: string) => loadedProjectTabs.has(tab),
    setProjectPageActive: (active: boolean) => { projectPageActive = active },
    getAccessToken: () => accessToken,
    projects,
    projectNumberingOptions,
    customers,
    loadAdminSettings,
    crmIntegrationSettings,
    users,
    organizationDirectory,
    rolePermissionDirectory,
    systemSettings,
    equipmentTypes,
    project,
    projectFolders,
    managedDocuments,
    documentRelations,
    folderTemplate,
    root,
    releasePackages,
    releasePackage,
    standardBom,
    nonStandardBom,
    unclassifiedBom,
    bomSourceData,
    mechanicalBom,
    electricalBom,
    bomEmptyDeclarations,
    bomVersions,
    bomBaselines,
    drawingReviews,
    drawingReviewCandidates,
    drawingReviewReviewers,
    materialCodeApplications,
    selectedNode,
    selectedBomItem,
    readableDocumentIds,
    bomItemForNode,
    filteredTree,
    filteredDrawings,
    documentFilter,
    documentFilterCounts,
    relatedNodes,
    searchQuery,
    serviceOnline,
    authInitialized,
    authenticated,
    currentUser,
    currentUsername,
    currentRole,
    currentRoles,
    currentPermissions,
    primaryCompanyId,
    activeCompanyId,
    activeCompanyName,
    crossCompanyView,
    accessibleCompanies,
    currentProfile,
    hasRole,
    hasPermission,
    switchCompany,
    loginPending,
    loginError,
    initialPasswordChangeRequired,
    loading,
    loadError,
    moduleErrors,
    ready,
    hasDocuments,
    normalCount,
    warningCount,
    closeVersionComparison,
    versionDrawerOpen,
    versionDocument,
    whereUsedDrawerOpen,
    whereUsed,
    whereUsedLoading,
    whereUsedError,
    versions,
    leftVersionId,
    rightVersionId,
    versionComparison,
    versionLoading,
    versionError,
    approvalDialogOpen,
    operationPending,
    operationError,
    bomSaveRetryable,
    uploadProgress,
    auditEntries,
    myApprovalTasks,
    notifications,
    planTodos,
    notificationPopups,
    closeNotificationPopup,
    materialCodeApprovalTasks,
    materialSyncTasks,
    canReceiveMaterialNotifications,
    approvalInboxNotice,
    programTemplateTasks,
    editLocks,
    passwordResetTasks,
    projectAuditEntries,
    projectAuditProjects,
    projectAuditError,
    storageStatus,
    refreshProjectSummaries,
    createProject,
    createSubproject,
    deleteProject,
    previewProjectCopy,
    copyProjectContent,
    updateOrganizationCounters,
    saveCrmIntegrationSettings,
    testCrmIntegration,
    syncCrmCustomers,
    saveProjectOrganization,
    saveOrganizationUnit,
    deleteOrganizationUnit,
    updateOrganizationMemberships,
    saveUser,
    resetUserPassword,
    deactivateUser,
    deleteUser,
    updateOrganizationUnitManagers,
    updateProject,
    updateProjectExecutionUnit,
    updateMainProjectStaffing,
    updateChildProjectDesigners,
    updateProjectPhaseOwners,
    updateChildProjectManager,
    saveSystemSettings,
    saveEquipmentType,
    setEquipmentTypesActive,
    updateProjectFolderPermissions,
    saveFolderTemplate,
    updateRolePermissions,
    createRole,
    deleteRole,
    selectProject,
    closeProject,
    selectNode,
    setDocumentFilter,
    selectRelatedNode,
    selectDocument,
    openDocument,
    previewDocument,
    openVersionDrawer,
    compareVersions,
    downloadVersionFile,
    restoreVersion,
    submitApproval,
    saveBomItems,
    updateBomMultiplier,
    ensureBomSourceData,
    leaveBomSourceData,
    bomSourceDataError,
    bomSourceDataLoaded: computed(() => sourceDataRequestedProjectId.value === project.value.id),
    importBomFile,
    exportBomFile,
    exportWearPartBomFile,
    previewBomFromDrawings,
    resolveBomItem,
    retainBomItems,
    batchUpdateBomItems,
    refreshCurrentBom,
    batchDeleteBomItems,
    batchRestoreBomItems,
    permanentlyDeleteManualBomItems,
    setBomReleaseExclusion,
    confirmBomRelease,
    restoreBomItemsFromSource,
    setBomCategoryEmpty,
    refreshDrawingReviews,
    createDrawingReview,
    withdrawDrawingReview,
    abandonDrawingReviewWritebacks,
    addDrawingReviewMarkup,
    resolveDrawingReviewMarkup,
    decideDrawingReviewTarget,
    decideDrawingReviewSupervisor,
    resubmitDrawingReviewItem,
    createPackage,
    updatePackageDraft,
    deletePackageDraft,
    uploadPackageFile,
    submitPackage,
    withdrawPackage,
    retryLongLeadU9,
    retryReleasePreview,
    listU9SyncBlockers,
    openWhereUsed,
    obsoleteSelectedDocument,
    decideApprovalTask,
    transferApprovalTask,
    emergencyDecideApprovalTask,
    loadAuditEntries,
    loadMyApprovalTasks,
    refreshApprovalInbox,
    refreshPlanTodos: () => readApprovalInbox(false, true),
    refreshNotificationReminders,
    markNotificationRead, completeTodo,
    stockAlertGroups,
    readStockAlertDay,
    markStockAlertDayRead,
    markAllNotificationsRead,
    requestEditLockRelease,
    forceReleaseEditLock,
    emergencyReleaseEditLock,
    refreshOpenProjectDocuments,
    resetRequestedPassword,
    loadProjectAuditEntries,
    loadStorageStatus,
    login,
    cancelInitialPasswordChange,
    saveMyProfile,
    changeMyPassword,
    logout,
    reload,
  }
}
