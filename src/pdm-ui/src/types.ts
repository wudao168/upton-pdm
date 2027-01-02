import type { ProjectPhaseOwnerKey } from './projectPersonnelRoles'

export type { ProjectPhaseOwnerKey } from './projectPersonnelRoles'
export type DocumentKind = 'Assembly' | 'Part' | 'Drawing'
export type ReferenceStatus = 'Normal' | 'Suppressed' | 'Hidden' | 'Lightweight' | 'Virtual' | 'Missing' | 'Unregistered' | 'Unarchived'
export type DocumentFilter = 'all' | 'model' | 'drawing' | 'issue'
export type VersionAlignmentStatus = 'Synced' | 'StructureStale' | 'VersionConflict' | 'NotSnapshotted'
export type PreviewMode = 'model' | 'drawing'
export type SolidWorksOpenMode = 'LatestReadOnly' | 'LatestReleased' | 'LatestEdit' | 'SpecificReadOnly' | 'PropertyWriteback'
export type ProjectPhaseOwners = Partial<Record<ProjectPhaseOwnerKey, string>>
export type ProjectPhaseOwnerUpdateScope = ProjectPhaseOwnerKey | 'selected'

export interface ProjectSummary {
  productFilters?: import('./projectProducts').ProductFilterRow[]
  permissionSchemaVersion?: number
  id: string
  code: string
  name: string
  owner: string
  stage: string
  vaultName: string
  vaultLocation: string
  releaseLocation: string
  projectAlias?: string
  organizationId?: string
  organizationName?: string
  projectTypeCode?: string
  equipmentTypeCode?: number
  customerCode?: string
  customerName?: string
  customerProjectSequence?: number
  deviceModel?: string
  createdAt?: string
  signedDate?: string
  isSpecialInitiation?: boolean
  sourceApplicationId?: string
  sourceApplicationNumber?: string
  deliveryDate?: string
  historicalUpdatedDate?: string
  historicalRemarks?: string
  quantity: number
  parentProjectId?: string
  rootProjectId?: string
  childSequence?: number
  bomItemCategoryCode?: '0301' | '0302'
  serialNumbers: string[]
  responsibleUsers: string[]
  executionUnitId?: string
  executionUnitName?: string
  primaryProjectManager?: string
  collaborativeProjectManagers: string[]
  designLead?: string
  designLeads?: string[]
  designers: string[]
  phaseOwners?: ProjectPhaseOwners
  documentCount?: number
  modelDocumentCount?: number
  drawingDocumentCount?: number
  hasUnreceivedNonStandardRelease?: boolean
  latestPurchasedBomPublishedAt?: string
  hasReleaseAttention?: boolean
  latestPublishedAt?: string
  businessStatus?: string
  rootDocumentCheckedOutBy?: string
  canAssignExecutionUnit: boolean
  canManageMainStaffing: boolean
  canReassignPrimaryManager?: boolean
  canAssignDesigners: boolean
  canManagePhaseOwners?: boolean
  canAssignChildProjectManager?: boolean
  canAssignCustomProjectPositions?: boolean
  canReadContent: boolean
  effectiveProjectPermissions?: string[]
}

export interface HistoricalProjectImportRow {
  isSubproject?: boolean
  code: string
  name: string
  projectAlias?: string
  deviceModel: string
  serialNumbers: string[]
  customerName: string
  signedDate?: string
  deliveryDate?: string
  historicalUpdatedDate?: string
  historicalRemarks?: string
}

export interface HistoricalProjectImportResult {
  created: boolean
  rows: HistoricalProjectImportRow[]
}

export interface ProjectPermissionSettings {
  rules: Record<string, string[]>
  customPositions?: ProjectPositionDefinition[]
  positions?: ProjectPositionDefinition[]
  permissions?: PermissionDefinition[]
  schemaVersion?: number
}
export interface ProjectPositionDefinition { key: string; name: string; description: string; scope: 'self' | 'subtree'; isSystem: boolean; isActive: boolean; sortOrder: number; projectCount?: number }

export interface ProjectCopyOptionsInput {
  sourceProjectId: string
  copyModels: boolean
  copyDrawings: boolean
  copyBom: boolean
  copyValidationItems: boolean
  folderIds: string[] | null
  plannedOutsideReviewToken?: string | null
  designReviewToken?: string | null
  plannedOutsideConfirmations?: Array<{ sourceBomItemId: string; quantity: number }>
}

export interface ProjectCopyFolderOption {
  id: string
  name: string
  path: string
  templateKey: string
  fileCount: number
  totalBytes: number
  defaultSelected: boolean
}

export interface ProjectCopyPlannedOutsideRow {
  sourceBomItemId: string
  materialCode: string
  materialName: string
  bomKind?: BomClassification | 'Mechanical'
  sequence?: number
  specification?: string | null
  sourceConfiguration?: string | null
  currentQuantity: number
  unitCode: string
  designQuantity: number | null
  requiresReview: boolean
  releases: BomPlannedOutsideRelease[]
}

export interface ProjectCopyPreview {
  sourceProjectId: string
  targetProjectId: string
  modelCount: number
  drawingCount: number
  bomItemCount: number
  validationItemCount: number
  projectFileCount: number
  totalBytes: number
  folders: ProjectCopyFolderOption[]
  blockingReasons: string[]
  warnings: string[]
  canExecute: boolean
  designSources?: string[]
  designReviewToken?: string | null
  requiresDesignConfirmation?: boolean
  plannedOutsideRows?: ProjectCopyPlannedOutsideRow[]
  plannedOutsideReviewToken?: string | null
}

export interface ProjectCopyResult {
  sourceProjectId: string
  targetProjectId: string
  documentCount: number
  bomItemCount: number
  validationItemCount: number
  projectFileCount: number
  totalBytes: number
}

export type ProjectPlanStage = string
export interface ProjectPlanStageDefinition {
  code: string; name: string
  participatesInDelivery?: boolean | null
  durationRatio?: number
  progressRatio?: number
  independentDurationDays?: number
}
export type ProjectPlanTaskStatus = 'NotStarted' | 'InProgress' | 'Completed'

export interface ProjectPlanTemplateTask {
  startOffsetDays?: number
  fixedDurationDays?: number | null
  id: string
  name: string
  stage: ProjectPlanStage
  durationRatio: number
  predecessorSortOrders: number[]
  defaultAssigneeRole?: string
  weight: number
  isMilestone: boolean
  isRequired: boolean
  sortOrder: number
  workflowKey?: string | null
}

export interface ProjectPlanTemplate {
  stages?: ProjectPlanStageDefinition[]
  id: string
  name: string
  projectTypeCode?: string
  isActive: boolean
  tasks: ProjectPlanTemplateTask[]
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion?: number
  scope?: 'System' | 'Personal'
  ownerUsername?: string | null
  baseSystemTemplateId?: string | null
}

export interface ProjectPlanTask {
  templateTaskId?: string | null
  sourceTaskId?: string | null
  id: string
  name: string
  stage: ProjectPlanStage
  assignee?: string
  durationDays: number
  plannedStart: string
  plannedFinish: string
  baselineStart?: string
  baselineFinish?: string
  actualStart?: string
  actualFinish?: string
  completionPercent: number
  status: ProjectPlanTaskStatus
  predecessorTaskIds: string[]
  weight: number
  isMilestone: boolean
  isRequired: boolean
  sortOrder: number
  workflowKey?: string | null
  isCustom?: boolean
}

export interface ProjectPlanHoliday { date: string; name: string; isOffDay: boolean }

export interface AuxiliaryPlanDetails { name: string; owner?: string | null; notes?: string | null }
export interface ProjectPlan {
  auxiliary?: AuxiliaryPlanDetails | null
  workNoticeMessage?: string | null
  closePendingWork?: boolean
  holidayOverrides?: ProjectPlanHoliday[]
  changeRequest?: {
    id: string; tasks: Array<{ taskId: string; plannedStart: string; plannedFinish: string; assignee?: string | null }>
    reason: string; submittedBy: string; submittedAt: string; approvalAssignee: string
    status: 'Pending' | 'Approved' | 'Rejected'; comment?: string; decidedBy?: string; decidedAt?: string
  } | null
  changeDraftSource?: ProjectPlan | null
  followsParentPlan?: boolean
  parentPlanId?: string | null
  parentPlanRowVersion?: number | null
  parentBaselineVersion?: number | null
  childSyncResults?: Array<{ projectId: string; projectCode: string; result: string; differences: string[] }>
  stageSchedules?: Array<{ stage: string; startDate: string; durationDays: number }>
  stages?: ProjectPlanStageDefinition[]
  approvalStatus?: 'Draft' | 'Pending' | 'Rejected' | 'Approved'
  approvalAssignee?: string
  submittedBy?: string
  submittedAt?: string
  approvedBy?: string
  approvedAt?: string
  approvalComment?: string
  id: string
  projectId: string
  templateId: string
  templateName: string
  currentStage: ProjectPlanStage
  manualStage?: ProjectPlanStage
  manualStageReason?: string
  plannedStart: string
  plannedFinish: string
  forecastFinish: string
  baselineVersion: number
  tasks: ProjectPlanTask[]
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export interface ProjectWorkImpact {
  projects: { id: string; code: string; name: string; currentStop?: ProjectPlanStage | null; planTasks: number; oplTasks: number; approvalTasks: number; recordTasks: number }[]
  restrictedProjectCount: number
  rowVersion: number
}

export interface ProjectWorkControl {
  stage?: ProjectPlanStage | null
  effectiveStage?: ProjectPlanStage | null
  reason?: string | null
  impact: ProjectWorkImpact
  notice?: string | null
}

export interface ProjectPlanVersion {
  id: string
  planId: string
  versionNumber: number
  changeReason: string
  snapshot: ProjectPlan
  createdBy: string
  createdAt: string
}

export interface ProjectPlanPortfolioItem {
  projectId: string
  projectCode: string
  projectName: string
  isRoot: boolean
  hasPlan: boolean
  currentStage?: ProjectPlanStage
  completionPercent: number
  plannedStart?: string
  plannedFinish?: string
  forecastFinish?: string
  isLagging: boolean
  isAtRisk: boolean
  plan?: ProjectPlan
  scheduleDifferences?: string[] | null
  batchEditBlockedReason?: string | null
}

export interface ProjectPlanPortfolio {
  auxiliaryPlans?: ProjectPlanPortfolioItem[]
  rootProjectId: string
  currentStage: ProjectPlanStage
  completionPercent: number
  laggingProjectCount: number
  riskProjectCount: number
  plannedStart?: string
  plannedFinish?: string
  projects: ProjectPlanPortfolioItem[]
}

export interface SaveProjectPlanTemplateInput {
  stages?: ProjectPlanStageDefinition[]
  name: string
  projectTypeCode?: string
  isActive: boolean
  tasks: ProjectPlanTemplateTask[]
  expectedRowVersion?: number
  scope?: 'System' | 'Personal'
  baseSystemTemplateId?: string | null
  projectId?: string
}

export interface CreateProjectInput {
  children?: CreateSubprojectInput[]
  organizationId: string
  projectTypeCode: string
  equipmentTypeCode: number
  customerId: string
  name: string
  projectAlias?: string
  signedDate: string | null
  quantity: number
  bomItemCategoryCode: '0301' | '0302'
}

export interface CreateSubprojectInput {
  name: string
  projectAlias?: string
  quantity: number
  equipmentTypeCode?: number
}

export interface ProjectDetailsSnapshot {
  code: string
  name: string
  projectAlias: string
  signedDate: string | null
  quantity: number
}

export interface UpdateProjectInput {
  organizationId?: string
  projectTypeCode?: string
  equipmentTypeCode?: number
  customerId?: string
  name: string
  projectAlias?: string
  signedDate: string | null
  quantity: number
  expected?: ProjectDetailsSnapshot
  children?: Array<{ projectId: string; name: string; projectAlias: string; quantity: number; expected: ProjectDetailsSnapshot }>
  newChildren?: { items: CreateSubprojectInput[]; previewCodes: string[] }
}

export interface ProjectOrganization {
  id: string
  name: string
  projectCompanyCode: string
  modelCompanyCode: string
  crmCompanyName: string
  currentProjectSequence: number
  currentSerialSequence: number
  isActive?: boolean
}

export interface ProjectTypeDefinition { code: string; name: string; isActive?: boolean }
export interface EquipmentTypeDefinition { code: number; name: string; isActive?: boolean }
export interface ProjectNumberingOptions {
  organizations: ProjectOrganization[]
  projectTypes: ProjectTypeDefinition[]
  equipmentTypes: EquipmentTypeDefinition[]
}
export interface PdmCustomer { id: string; code: string; name: string; isActive: boolean; sourceSystem?: string; lastSyncedAt?: string | null }
export interface CrmIntegrationSettings {
  baseUrl: string
  username: string
  passwordConfigured: boolean
  autoSyncEnabled: boolean
  autoSyncIntervalMinutes: number
  lastSyncAt?: string | null
  lastSyncCount: number
  lastAutoSyncAttemptAt?: string | null
  lastAutoSyncError?: string | null
}
export interface UpdateCrmIntegrationInput { baseUrl: string; username: string; password?: string; autoSyncEnabled: boolean; autoSyncIntervalMinutes: number }
export interface CrmConnectionTestResult { customerCount: number; skippedCount: number; testedAt: string }
export interface CrmCustomerSyncResult {
  customerCount: number
  skippedCount: number
  syncedAt: string
  settings: CrmIntegrationSettings
  customers: PdmCustomer[]
}
export interface PdmUser {
  canBeDesigner?: boolean
  username: string
  displayName: string
  role: string
  roles?: string[]
  isActive: boolean
  companyId?: string | null
  crossCompanyView?: boolean
  accessibleCompanyIds?: string[]
}
export interface ManagedPdmUser extends PdmUser {
  canDeactivate: boolean
  deactivateReason?: string | null
  canDelete: boolean
  deleteReason?: string | null
  deleteMemberships?: { unitId: string; name: string }[] | null
  canCheckDelete?: boolean
}
export interface UserManagementAccountAccess {
  username: string
  canViewAccount: boolean
  canEditAccount: boolean
  canResetPassword: boolean
  canEditMemberships: boolean
  canClearMemberships?: boolean
  roleNames?: string[]
}
export interface CompanyPasswordChangeSchedule {
  version: number
  accountCount: number
  pendingCount: number
}
export interface UserManagementAccess {
  passwordChangeSchedule?: CompanyPasswordChangeSchedule
  companyId: string
  canCreateAccount: boolean
  manageableCompanyIds: string[]
  adjustableScopeCompanyIds: string[]
  assignableRoleCodes: string[]
  accounts: UserManagementAccountAccess[]
}
export interface SavePdmUserInput {
  username: string
  displayName: string
  role: string
  roles: string[]
  isActive: boolean
  companyId: string
  crossCompanyView: boolean
  accessibleCompanyIds: string[]
  password?: string
}
export interface PdmUserProfile {
  username: string
  displayName: string
  nickname?: string | null
  gender: 'male' | 'female' | 'unspecified'
  landline?: string | null
  mobilePhone?: string | null
  email?: string | null
  theme?: string | null
}
export interface PasswordResetTask { id: string; username: string; displayName: string; requestedAt: string }
export interface BomPropertyMapping {
  pdmPropertyKey: string
  pdmPropertyName: string
  solidWorksProperty: string
  source: 'SolidWorks' | 'Assembly' | 'Pdm'
  mappingEditable: boolean
}
export interface DrawingQrPolicy {
  enabled: boolean
  sourceProperty: string
  ruleVersion: string
  sizeMillimeters: number
  marginMillimeters: number
  everySheet: boolean
}
export interface PdmSystemSettings {
  vaultRoot: string
  releaseRoot: string
  materialAttachmentRoot: string
  checkoutHeartbeatSeconds: number
  checkoutLeaseMinutes: number
  checkoutOfflineGraceMinutes: number
  checkoutReminderHours: number
  checkoutStrongReminderHours: number
  checkoutOverdueHours: number
  checkoutOverdueReleaseGraceHours?: number
  checkoutForceReleaseHours: number
  checkoutAutoReleaseEnabled?: boolean
  checkoutIdleReleaseMinutes?: number
  checkoutReleaseCountdownSeconds?: number
  bomDrawingNumberProperty: string
  bomNameProperty: string
  bomDescriptionProperty: string
  bomMaterialProperty: string
  bomSpecificationProperty: string
  bomUnitProperty: string
  bomBrandProperty: string
  bomSurfaceTreatmentProperty: string
  bomWeightProperty: string
  bomPropertyMappings: BomPropertyMapping[]
  validationRules: BomValidationRules
  approvalWorkflows?: ReleaseApprovalSettings
  materialCodeApproval?: MaterialCodeApprovalSettings
  releaseChangeReasonTypes?: string[]
  releaseChangeReasonLabels?: Record<string, string>
  releaseAssessmentReasonTypes?: string[]
  formalSupplementPolicies?: FormalSupplementPolicies
  drawingQrPolicy?: DrawingQrPolicy
  pdfTitleBlockFill?: { enabledFields: string[]; drawingLabels?: Record<string, string> | null }
  previewConversion?: PreviewConversionSettings
}
/** 图纸转换（2D转PDF、3D转STEP）的执行位置：Local=API服务器本机，Remote=独立转图电脑上的转图代理。 */
export type PreviewConversionMode = 'Local' | 'Remote'
export interface PreviewConversionSettings { localExecutionAllowed?: boolean | null; mode: PreviewConversionMode; agentUrl: string; agentToken: string; timeoutMinutes: number; servers?: { name: string; agentUrl: string; agentToken: string; timeoutMinutes: number; companyId?: string | null; disabled?: boolean }[] }
export interface PreviewServer { name: string; agentUrl: string; hasToken: boolean; timeoutMinutes: number; disabled: boolean }
export type PreviewServerInput = Omit<PreviewServer, 'hasToken'> & { originalUrl?: string; agentToken?: string }
export interface PreviewServerStatus {
  agentUrl: string
  connected: boolean
  workerReady: boolean
  checkedAt: string
  message: string
}
export interface PreviewAgentProbeResult { ok: boolean; message: string; machine?: string | null; workerExists?: boolean | null; workerPath?: string | null }
export interface MaterialCodeApprovalSettings { version: number; approverRoleCodes: string[] }
export interface FormalSupplementPolicy { maximumCount?: number | null; validDays?: number | null }
export interface FormalSupplementPolicies { standard: FormalSupplementPolicy; electrical: FormalSupplementPolicy }
export type ApprovalStage = 'ProcessReview' | 'Approval' | 'MechanicalEngineer' | 'MainDesigner' | 'MechanicalSupervisor' | 'HardwareEngineer' | 'HardwareSupervisor' | 'StandardizationSupervisor' | `ExpenseReview${1|2|3|4|5|6|7|8|9|10|11|12|13|14|15|16|17|18|19|20}` | `BonusReview:${string}`
export type ApprovalAssigneeSource = 'Submitter' | 'ProjectDesignLead' | 'FixedUser' | 'PrimaryUnitManager' | 'ParentUnitManager' | 'FixedUnitManager' | 'Role' | 'DepartmentMembers' | 'ParallelDepartments' | 'ProjectExecutionUnitManager'
export interface ApprovalWorkflowStepTemplate { parallelDepartments?: { unitId: string; requireAll: boolean }[]; stage: ApprovalStage; name: string; assigneeSource: ApprovalAssigneeSource; selfReviewRoleCodes?: string[] | null; fixedAssignee?: string | null; fixedUnitId?: string | null; roleCodes?: string[] | null; requireAllApprovers?: boolean; emptyFallbackUser?: string | null; conditionRole?: string | null; unlessRole?: boolean; amountGreaterThan?: number | null; conditions?: import('./approvalConditions').ConditionSet | null; copyOnApproval?: ApprovalCopyRule | null; policy?: import('./approvalParticipants').ApprovalNodePolicy | null }
export interface ApprovalFlowBranch { id: string; name: string; conditions: import('./approvalConditions').ConditionSet | null; nodes: ApprovalFlowNode[] }
export interface ApprovalFlowNode { id: string; kind: 'Approval' | 'Condition'; name: string; stage?: ApprovalStage | null; branches?: ApprovalFlowBranch[] | null }
export interface ApprovalWorkflowTemplate { code: string; name: string; version: number; steps: ApprovalWorkflowStepTemplate[]; emergencyRoleCodes?: string[] | null; layout?: ApprovalFlowNode[] | null; expenseDepartmentId?: string | null; expenseDepartmentIds?: Record<string,string> | null }
export interface ApprovalCopyRecipient { source: 'Role' | 'Department' | 'User' | 'Manager' | 'Submitter' | 'FixedManager' | 'SubmitterDepartment' | 'ParentDepartment' | 'SubmitterDivision' | 'ProjectRole' | 'ProjectMembers'; target: string; roleCode?: string | null; includeSubdepartments?: boolean }
export interface ApprovalCopyRule { source: 'Role' | 'Department' | 'User' | 'Manager' | 'Submitter'; target: string; message: string; recipients?: ApprovalCopyRecipient[] | null }
export interface ReleaseReviewTiming { drawingSeconds: number; itemSeconds: number; nodeSeconds: number; sheetSeconds: number; idleSeconds: number }
export interface ReleaseApprovalSettings { reviewTiming?: ReleaseReviewTiming; mechanical: ApprovalWorkflowTemplate; standard?: ApprovalWorkflowTemplate; nonStandard?: ApprovalWorkflowTemplate; electrical: ApprovalWorkflowTemplate; electricalDrawing?: ApprovalWorkflowTemplate; plannedOutsidePurchase?: ApprovalWorkflowTemplate; validationPlan?: ApprovalWorkflowTemplate; materialCodeApplication?: ApprovalWorkflowTemplate; expenseProcurement?: ApprovalWorkflowTemplate; expenseSupplyChain?: ApprovalWorkflowTemplate; expense?: ApprovalWorkflowTemplate; emergencySubstituteRoleCode: string }
export type BomValidationField = 'drawingNumber' | 'name' | 'unit' | 'specification' | 'brand' | 'material' | 'surfaceTreatment' | 'weight' | 'quantity' | 'revision' | 'remark'
export interface BomValidationRules {
  standard: BomValidationField[]
  nonStandard: BomValidationField[]
  electrical: BomValidationField[]
}
export type OrganizationUnitKind = 'BusinessDivision' | 'Department' | 'Team'
export interface OrganizationUnit {
  id: string
  organizationId: string
  parentUnitId?: string
  code: string
  name: string
  kind: OrganizationUnitKind
  canArchiveStandardLibrary?: boolean
  canManufacture: boolean
  isActive: boolean
  sortOrder: number
}
export interface OrganizationMembership { unitId: string; username: string; isPrimary: boolean }
export interface OrganizationUnitManagers { unitId: string; primaryManager: string; collaborativeManagers: string[] }
export interface OrganizationUnitDeletionReadiness {
  unitId: string
  unitName: string
  canDelete: boolean
  blockers: { code: string; label: string; count: number }[]
}
export interface OrganizationDirectory {
  organizations: ProjectOrganization[]
  units: OrganizationUnit[]
  memberships: OrganizationMembership[]
  managers: OrganizationUnitManagers[]
  users: PdmUser[]
}

export interface PermissionDefinition {
  code: string
  name: string
  module: string
  description?: string | null
  sensitive: boolean
  isReadOnly?: boolean
  action?: 'view' | 'create' | 'edit' | 'delete' | 'notify' | 'other'
  scope?: 'system' | 'project' | 'company'
  projectAuthorization?: 'role' | 'position' | 'budget'
  dependencies?: string[]
  hidden?: boolean
}

export interface RolePermissionSettings {
  role: string
  name: string
  description: string
  baseRole: string
  isSystem: boolean
  isSystemAdministrator: boolean
  permissions: string[]
  userCount: number
}

export interface RolePermissionDirectory {
  permissions: PermissionDefinition[]
  roles: RolePermissionSettings[]
}
export interface CreateRoleInput { name: string; description: string; sourceRoleCode: string }
export interface SaveProjectOrganizationInput { id?: string; name: string; projectCompanyCode: string; modelCompanyCode: string; isActive: boolean }
export interface SaveOrganizationUnitInput { id?: string; organizationId: string; parentUnitId?: string; code: string; name: string; kind: OrganizationUnitKind; canArchiveStandardLibrary?: boolean; canManufacture: boolean; isActive: boolean; sortOrder: number }
export type MainProjectStaffingUpdate = MainProjectStaffingInput | 'claim-self'
export interface MainProjectStaffingInput { primaryProjectManager: string; collaborativeProjectManagers: string[]; designLeads: string[] }
export interface DocumentNode {
  drawingVersion?: string
  drawingVersionNumber?: number | null
  publishedVersion?: string
  structureIndexPending?: boolean
  isVirtualGroup?: boolean
  /** Unique assembly occurrence. Tree selection and rendering must use this value. */
  id: string
  /** Stable occurrence path from the reference snapshot. */
  instancePath?: string
  /** PLM document identity. Different occurrences of one part intentionally share this value. */
  documentId?: string
  drawingNumber: string
  name: string
  fileName: string
  kind: DocumentKind
  configuration: string
  quantity: number
  /** Latest immutable document revision from the document record. */
  version: string
  /** Revision actually used by the structure; for the root this is the selected root version. */
  snapshotVersion?: string
  versionAlignment?: VersionAlignmentStatus
  checkedOutBy?: string
  lifecycleState?: string | number
  status: ReferenceStatus
  children: DocumentNode[]
}

export type WorkspaceLocalStateCode = 'NotDownloaded' | 'ReadOnlyCache' | 'Editable' | 'Modified' | 'NeedsUpdate' | 'IntegrityMismatch' | 'PermissionMismatch' | 'UnexpectedWritable' | 'IdentityConflict'
export interface WorkspaceLocalFileState {
  documentId: string
  fileName: string
  fullPath: string
  localState: WorkspaceLocalStateCode
  localStateLabel: string
  localRevision: string
  latestRevision: string
  message: string
  isReadOnly: boolean
  lastWriteTimeUtc?: string
}
export interface WorkspaceLocalStateSnapshot {
  projectId: string
  projectCode: string
  projectDirectory?: string
  projectDirectoryExists?: boolean
  error?: string
  items: WorkspaceLocalFileState[]
}

export interface DocumentWhereUsed {
  documentId: string
  parentDocumentId: string
  projectId: string
  projectCode: string
  projectName: string
  parentDrawingNumber: string
  parentName: string
  parentFileName: string
  parentKind: string | number
  parentState: string | number
  parentRevision: { display: string }
  instancePath: string
  configuration: string
  quantity: number
}

export interface DocumentModelDrawingRelation {
  modelDocumentId: string
  drawingDocumentId: string
}

export type ProjectFolderPurpose = 'Root' | 'MechanicalRoot' | 'ElectricalRoot' | 'ProjectContainer' | 'Release' | 'Standard'
export type FolderPrincipalType = 'Role' | 'User'
export interface FolderPermissionRule { id?: string; principalType: FolderPrincipalType; principalKey: string; access: number }
export interface ProjectFolder {
  id: string
  rootProjectId: string
  parentFolderId?: string
  targetProjectId?: string
  folderKey: string
  templateKey: string
  name: string
  purpose: ProjectFolderPurpose
  sortOrder: number
  isSystem: boolean
  inheritPermissions: boolean
  effectiveAccess: number
  canUploadElectricalDrawings?: boolean
  permissions: FolderPermissionRule[]
}
export interface ProjectFolderTemplateNode {
  folderKey: string
  parentKey?: string
  name: string
  purpose: ProjectFolderPurpose
  sortOrder: number
  isSystem: boolean
  inheritPermissions: boolean
  permissions: FolderPermissionRule[]
}
export interface ManagedDocument {
  drawingVersion?: string
  drawingVersionNumber?: number | null
  publishedVersion?: string
  id: string
  projectId: string
  folderId?: string
  drawingNumber: string
  name: string
  fileName: string
  kind: DocumentKind
  state: string | number
  revision: string
  rowVersion?: number
  storedVersionCount?: number
  checkedOutBy?: string
  checkedOutAt?: string
  checkoutSessionId?: string
  checkoutMachine?: string
  checkoutLastHeartbeatAt?: string
  checkoutLeaseExpiresAt?: string
  checkoutReleaseRequestedBy?: string
  checkoutReleaseRequestedAt?: string
  updatedAt?: string
  deletedAt?: string
  deletedBy?: string
  deleteReason?: string
  purgedAt?: string
}

export interface ControlledDocumentRecycleReadiness {
  document: ManagedDocument
  canRecycle: boolean
  blockers: string[]
  storedVersionCount: number
  whereUsedCount: number
  restoreDeadline?: string
}

export interface ControlledDocumentRecycleBatchResult {
  recycledDocumentIds: string[]
  failures: Array<{ documentId: string; reason: string }>
}

export interface ProjectContentResetSnapshotSummary {
  id: string
  projectId: string
  projectCode: string
  includedProjectIds: string[]
  reason: string
  counts: Record<string, number>
  createdBy: string
  createdAt: string
  expiresAt: string
  restoredBy?: string
  restoredAt?: string
  purgedAt?: string
}

export interface ProjectContentResetReadiness {
  project: ProjectSummary
  includeChildren: boolean
  includedProjects: ProjectSummary[]
  canReset: boolean
  canForceReset: boolean
  blockers: string[]
  counts: Record<string, number>
  restorableSnapshots: ProjectContentResetSnapshotSummary[]
}

export interface ProjectFileVersion {
  downloadOnly?: boolean
  id: string
  projectFileId: string
  versionNumber: number
  fileName: string
  fileLength: number
  sha256: string
  uploadedBy: string
  uploadedAt: string
  comment?: string
}

export interface ProjectFile {
  id: string
  rootProjectId: string
  folderId: string
  fileName: string
  description?: string | null
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  deletedAt?: string
  deletedBy?: string
  currentVersion?: ProjectFileVersion
}

export interface PublishedElectricalDrawings {
  projectId: string
  folderId: string
  releaseNumber: string
  files: ProjectFile[]
}

export type ProjectGalleryMediaKind = 'image' | 'video'
export type ProjectGalleryBatchAction = 'pin' | 'unpin' | 'recycle'

export interface ProjectGallerySelection {
  fileIds?: string[]
  allMatching?: boolean
  excludedIds?: string[]
  kind?: ProjectGalleryMediaKind
  selectionAsOf?: string
  operationId?: string
}

export interface ProjectGalleryBatchResult {
  matched: number
  changed: number
  skipped: number
}

export interface ProjectGalleryItem {
  id: string
  versionId: string
  fileName: string
  description?: string | null
  kind: ProjectGalleryMediaKind
  contentType: string
  fileLength: number
  uploadedAt: string
  folderPath: string
  hasThumbnail?: boolean | null
  canRename?: boolean
  canDelete?: boolean
  isPinned?: boolean
  canPin?: boolean
}

export interface ProjectGalleryPage {
  folderId: string | null
  folderName: string | null
  items: ProjectGalleryItem[]
  page: number
  pageSize: number
  total: number
  mediaExpiresAt?: string
  canUpload?: boolean
  acceptedUploadExtensions?: string[]
  maxUploadBytes?: number
  canPin?: boolean
  canBatchRecycle?: boolean
  selectionAsOf?: string
}

export interface EditLockSummary {
  documentId: string
  projectId: string
  projectCode: string
  projectName: string
  drawingNumber: string
  documentName: string
  fileName: string
  checkedOutBy: string
  checkedOutAt: string
  checkoutMachine?: string
  lastHeartbeatAt: string
  leaseExpiresAt: string
  connectionState: 'Active' | 'OfflineGrace' | 'Offline' | 0 | 1 | 2
  attentionLevel: 'Normal' | 'Reminder' | 'StrongReminder' | 'Overdue' | 'Reclaimable' | 0 | 1 | 2 | 3 | 4
  releaseRequestedBy?: string
  releaseRequestedAt?: string
  releaseRequestReason?: string
  ownedByCurrentUser: boolean
  canRequestRelease: boolean
  canForceRelease: boolean
  sessionId?: string
  canEmergencyRelease?: boolean
}

export interface BomConfigurationQuantityChange {
  members: Array<{ mainBomItemId: string; allocationId?: string }>
  quantity: number
  expectedQuantity: number
  confirmed: boolean
  confirmationToken?: string
}
export interface BomQuantityDifference { bomItemId?: string; materialCode: string; materialName: string; before: number; after: number; isAccessory: boolean; unit?: string }
export interface BomPlannedOutsideRelease {
  releasePackageId: string
  packageNumber: string
  publishedAt: string
  reason: string
  publishedQuantity: number | null
  unitCode: string
}

export interface BomItem {
  copiedFromBomItemId?: string
  copiedFromReleasePackageId?: string
  configurationQuantities?: BomConfigurationQuantityChange[]
  isSummaryQuantity?: boolean
  masterFilledFields?: number
  consolidatedSourceIds?: string[]
  files?: import('./bomFiles').BomFileReference[] | null
  nameplateContent?: import('./projectNameplate').NameplateContent | null
  displayRevision?: string
  isPublishedInBom?: boolean
  historicalBaselineUnchanged?: boolean
  bomPublishedVersion?: string
  relationOptionId?: string
  maintainedItem?: BomItem
  summaryItemIds?: string[]
  summaryFingerprint?: string
  editedFields?: string[]
  quantityAllocations?: Record<string, number>
  id?: string
  releaseTrackingId?: string
  kind?: BomClassification
  sequence: number
  drawingNumber: string
  name: string
  quantity: number
  unit: string
  material?: string
  specification?: string
  remark?: string
  brand?: string
  surfaceTreatment?: string
  heatTreatment?: string
  weight?: string
  inventoryReplacementMaterialCode?: string
  inventoryReplacementOriginalMaterialCode?: string
  inventoryReplacementOriginalMaterialCodes?: string[]
  isWearPart?: boolean
  impactStage?: 'Assembly' | 'Commissioning'
  revision: string
  complete: boolean
  sourceDocumentId?: string
  sourceConfiguration?: string
  sourceInstancePath?: string
  parentDrawingNumber?: string
  isHistoricalRestricted?: boolean
  historicalRestrictionLabel?: string | null
  sourceQuantityState?: { history?: { code?: string; unit?: string; total: number; mother: string; importedAt: string; version: string } | null } | null
  source?: 'U9History' | 'Auto' | 'Manual' | 'MaterialRelation' | 'EngineeringKit' | 'Summary' | 'MaterialCopy'
  relationMainBomItemId?: string
  relationAllocations?: MaterialRelationAllocation[]
  engineeringKitRelationAllocations?: MaterialRelationAllocation[]
  engineeringKitReferenceId?: string
  engineeringKitId?: string
  engineeringKitRevisionId?: string
  engineeringKitCode?: string
  engineeringKitVersionNumber?: number
  engineeringKitComponentId?: string
  engineeringKitComponentOptional?: boolean
  manuallyOverridden?: boolean
  pendingRemoval?: boolean
  pendingClassification?: boolean
  manualUnmatched?: boolean
  manuallyRetained?: boolean
  manuallyExcluded?: boolean
  releaseExcluded?: boolean
  releaseReviewTokens?: Record<string, string>
  releaseConfirmation?: { token: string; actor: string; confirmedAt: string; reason: string }
  releaseExclusionReason?: string
  reconciliationStatus?: string
  reconciliationNote?: string
  reconciliationUpdatedBy?: string
  reconciliationUpdatedAt?: string
  deletedAt?: string
  deletedBy?: string
  deleteReason?: string
  propertyWritebackStatus?: 'PendingSave' | 'Pending' | 'InProgress' | 'Succeeded' | 'Conflict' | 'Failed' | 'Superseded'
}

export type BomKind = 'Standard' | 'NonStandard' | 'Unclassified' | 'Electrical'
export type BomClassification = BomKind | 'Virtual' | 'ComponentDrawing'

export type EngineeringKitRevisionState = 'Draft' | 'Released'

export interface EngineeringKitComponent {
  id: string
  revisionId: string
  materialId: string
  materialCode: string
  materialName: string
  quantity: number
  unit: string
  isOptional: boolean
  sortOrder: number
  specification?: string | null
  brand?: string | null
  remark?: string | null
}

export interface EngineeringKitRevision {
  id: string
  kitId: string
  versionNumber: number
  state: EngineeringKitRevisionState
  changeNote?: string
  components: EngineeringKitComponent[]
  createdBy: string
  createdAt: string
  publishedBy?: string
  publishedAt?: string
  standardLibraryCategoryId?: string | null
}

export interface EngineeringKit {
  selectionAdvice?: string | null
  referencePrice?: number | null
  isRecommended?: boolean
  coverImageAttachmentId?: string | null
  isActive?: boolean
  referenceCount?: number
  model3DAttachmentCount?: number
  documentAttachmentCount?: number
  id: string
  code?: string
  model?: string
  name: string
  brand: string
  description?: string
  currentReleasedRevisionId?: string
  revisions: EngineeringKitRevision[]
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
  modelMode?: 'Auto' | 'Manual'
  standardName?: string | null
  standardCode?: string | null
  categoryName?: string | null
  categoryCode?: string | null
  standardLibraryCategoryId?: string | null
}

export interface EngineeringKitExpansionLine {
  kitComponentId: string
  materialId: string
  materialCode: string
  materialName: string
  quantity: number
  unit: string
  material?: string
  specification?: string
  remark?: string
  brand?: string
  surfaceTreatment?: string
  weight?: string
  isOptional: boolean
}

export interface EngineeringKitExpansion {
  referenceId: string
  kitId: string
  revisionId: string
  kitCode: string
  kitName: string
  versionNumber: number
  kitQuantity: number
  lines: EngineeringKitExpansionLine[]
}
export interface BatchUpdateBomItemsInput {
  itemIds: string[]
  fields: string[]
  targetKind?: BomClassification
  unit?: string
  drawingNumber?: string
  name?: string
  specification?: string
  remark?: string
  brand?: string
  material?: string
  surfaceTreatment?: string
  heatTreatment?: string
  weight?: string
  quantity?: number
  revision?: string
  parentDrawingNumber?: string
  complete?: boolean
  impactStage?: 'Assembly' | 'Commissioning' | null
  isWearPart?: boolean
}

export interface BomSourceReclassificationItemPreview {
  itemId: string
  currentKind: BomClassification
  targetKind: 'Standard' | 'NonStandard'
  currentDrawingNumber: string
  sourceDrawingNumber: string
  resultDrawingNumber: string
  currentName: string
  sourceName: string
  changedFields: string[]
  officialMaterialCodeProtected: boolean
}

export interface BomSourceReclassificationPreview {
  targetKind: 'Standard' | 'NonStandard'
  itemCount: number
  changedItemCount: number
  items: BomSourceReclassificationItemPreview[]
}

export interface BomEmptyDeclaration { kind: BomKind; declaredEmpty: boolean; updatedBy?: string; updatedAt?: string }
export interface BomSourceQuantityDifference {
  itemId: string
  materialCode: string
  name: string
  previousQuantity?: number | null
  sourceQuantity: number
  manualQuantity?: number | null
  effectiveQuantity: number
  releasedQuantity?: number | null
  decision?: 'pending' | 'retain' | 'follow' | null
  reason?: string | null
  expectedToken: string
  canFollow: boolean
}

export interface BomGenerationResult {
  quantityDifferences?: BomSourceQuantityDifference[]
  deferredMessage?: string | null
  standardItems: BomItem[]
  nonStandardItems: BomItem[]
  electricalItems: BomItem[]
  unclassifiedItems: BomItem[]
  virtualItems: BomItem[]
  componentDrawingItems: BomItem[]
  virtualCount: number
  unclassifiedCount: number
  pendingRemovalCount: number
  manualUnmatchedCount: number
  applied: boolean
}

export type BomVersionState = 'Draft' | 'InReview' | 'Released' | 'Obsolete'
/** 属性回写产生的版本：只写入属性，零件几何未变更，用于把版本变化与真实修改区分开。 */
export interface CadPropertyWritebackVersion {
  documentId: string
  versionId: string
  revision: string
}

export interface BomVersion {
  id: string
  projectId: string
  kind: Exclude<BomKind, 'Unclassified'>
  versionNumber: number
  wholeSetMultiplier?: number
  isMultiplierOverridden?: boolean
  label: string
  state: BomVersionState
  baseVersionId?: string
  changeNumber?: string
  changeReason?: string
  effectiveSerialFrom?: string
  effectiveSerialTo?: string
  items: BomItem[]
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  releasedAt?: string
  validationRequiredFields?: BomValidationField[]
}

/** 图纸转出明细：发布包内每个待转出图档的目标格式与结果。 */
export interface ReleasePreviewItemResult {
  releasePackageId: string
  releasePackageNumber: string
  documentId: string
  drawingNumber: string
  fileName: string
  kind: DocumentKind
  format: 'Step' | 'Pdf'
  succeeded: boolean
  fileLength: number
  error?: string | null
}

export interface ManufacturingBomBaseline {
  id: string
  projectId: string
  sequence: number
  label: string
  standardBomVersionId: string
  nonStandardBomVersionId: string
  electricalBomVersionId: string
  changeNumber: string
  changeReason: string
  effectiveSerialFrom: string
  effectiveSerialTo?: string
  releasePackageId: string
  createdBy: string
  createdAt: string
}

export interface ApprovalStep {
  participants?: import('./approvalParticipants').ApprovalParticipants | null
  id: string
  stage: string
  assignee: string
  status: 'approved' | 'rejected' | 'current' | 'waiting' | 'skipped' | 'auto-skipped' | 'done'
  detail: string
  decision?: string | number
  decisionBy?: string
  comment?: string
  stepOrder?: number
  emergencySubstitute?: boolean
  emergencyReason?: string
}

export interface UserNotification {
  workKind?: 'todo' | 'approval' | 'rework' | 'lock' | 'exception' | null
  workCount?: number | null
  members?: UserNotification[]
  id: string
  recipient: string
  category: string
  title: string
  content: string
  projectId?: string
  releasePackageId?: string
  sourceKey: string
  createdAt: string
  readAt?: string
  dueDate?: string
  resolvedAt?: string | null
  isSenderReceipt?: boolean
}

export interface ApprovalTransferCandidate {
  username: string
  displayName: string
}

export interface ReleaseItemComment {
  id: string
  releasePackageId: string
  bomItemId: string
  materialKey: string
  materialCode: string
  materialName: string
  specification?: string
  sourceInstancePath?: string
  comment: string
  createdBy: string
  createdAt: string
}

export type ReleaseScope = 'LegacyCombined' | 'StandardLongLead' | 'StandardFormal' | 'StandardSupplement' | 'ElectricalFormal' | 'ElectricalSupplement' | 'NonStandardWithDrawing' | 'NonStandardLongLead' | 'NonStandardSupplement' | 'ElectricalLongLead' | 'Nameplate' | 'PlannedOutsidePurchase'
export type ReleasePackageAction = 'create' | 'edit' | 'delete' | 'submit' | 'withdraw'
export type DrawingPriority = 'Normal' | 'Priority' | 'Urgent'
export interface DrawingDeliveryOverride { priority: DrawingPriority; requiredOn: string }
export interface ProductionDrawingModelFile {
  documentId: string; versionId?: string | null; drawingNumber: string; name: string; revision: string; stepReady: boolean
}
export interface ProductionDrawingBomQuantity {
  materialKey: string; sourceBomItemIds: string[]; singleSetQuantity: number; wholeSetMultiplier: number
  totalQuantity: number; priorReleasedQuantity: number; netIssueQuantity: number
}
export interface ProductionDrawingItem {
  deliveryId?: string | null
  materialCopyBomItemId?: string | null
  qrContent?: string | null
  projectId: string; projectCode: string; projectName: string
  publishedBy?: string | null; division?: string | null; projectManager?: string | null
  documentId: string; versionId: string; releasePackageId: string; releasePackageNumber: string
  drawingNumber: string; model: string; name: string; revision: string; publishedAt: string
  priority: DrawingPriority; requiredOn?: string | null; isCurrent: boolean; pdfReady: boolean
  legacyUnverified: boolean; supersededAt?: string | null
  modelFiles?: ProductionDrawingModelFile[]
  bomItems?: BomItem[]
  bomQuantities?: ProductionDrawingBomQuantity[]
}

export interface CreateReleasePackageInput {
  setRequest?: import('./bomSetConfigurations').BomSetRequest
  releaseSets?: number
  expectedPublishedSets?: number
  relatedOplIssueIds?: string[]
  confirmedRemovedBomItemIds?: string[]
  rootDocumentId?: string
  changeReason: string
  scope: Exclude<ReleaseScope, 'LegacyCombined'>
  selectedBomItemIds: string[]
  selectedBomItemQuantities?: Record<string, number>
  wholeSetMultiplier: number
  drawingPriority?: DrawingPriority
  drawingRequiredOn?: string | null
  drawingDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
  bomItemDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
}

export interface UpdateReleasePackageDraftInput {
  electricalDraftEditBase?: string | null
  releaseSets?: number
  expectedPublishedSets?: number
  relatedOplIssueIds?: string[]
  confirmedRemovedBomItemIds?: string[]
  changeReason: string
  selectedBomItemIds: string[]
  selectedBomItemQuantities?: Record<string, number>
  wholeSetMultiplier?: number
  drawingPriority?: DrawingPriority
  drawingRequiredOn?: string | null
  drawingDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
  bomItemDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
}

export type OutsideKind = Exclude<BomKind, 'Unclassified'>
export interface OutsidePurchaseInput {
  reasonCode: string
  detail: string
  costDepartment: string
  items: Array<{
    bomItemId?: string
    materialId?: string
    kind: OutsideKind
    quantity: number
  }>
}
export type OutsidePurchaseItem = OutsidePurchaseInput['items'][number] & {
  materialCode: string
  materialName: string
  unit: string
  model?: string | null
  brand?: string | null
}
export interface OutsidePurchase extends OutsidePurchaseInput {
  createdBy: string
  items: OutsidePurchaseItem[]
}

export interface ReleaseSetSelection {
  configuration?: {
    configurationId: string
    name: string
    revision: number
    rows: import('./bomSetConfigurations').BomSetPreviewRow[]
  } | null
  demandQuantities?: Record<string, number> | null
  demandSets: number
  publishedSets: number
  releaseSets: number
}

export interface ReleasePackageSummary {
  electricalDraftEditBase?: string | null
  setSelection?: ReleaseSetSelection | null
  plannedOutsidePurchase?: OutsidePurchase | null
  drawingReview?: ReleaseDrawingReview | null
  relatedOplIssueIds?: string[]
  confirmedRemovedBomItemIds?: string[]
  includedInAssessment?: boolean
  drawingDocumentCount?: number
  rootDocumentId?: string | null
  id: string
  number: string
  state: string
  steps: ApprovalStep[]
  publishedPath?: string
  publishError?: string
  executionPhase?: string
  /** 转图（发布预览生成）状态：与发布解耦，后台单独重试。 */
  previewState?: string | null
  previewError?: string | null
  previewAttempts?: number
  canResumePreviewRetry?: boolean
  previewUpdatedAt?: string | null
  changeNumber?: string
  changeReason?: string
  effectiveSerialFrom?: string
  effectiveSerialTo?: string
  standardBomRevision?: string
  nonStandardBomRevision?: string
  electricalBomRevision?: string
  standardBomVersionId?: string
  nonStandardBomVersionId?: string
  electricalBomVersionId?: string
  standardBomSnapshot: BomItem[]
  nonStandardBomSnapshot: BomItem[]
  electricalBomSnapshot: BomItem[]
  createdAt?: string
  publishedAt?: string
  scope: ReleaseScope
  workflowCode?: string
  workflowVersion: number
  selectedBomItemIds: string[]
  versionBindings?: Array<{ documentId: string; versionId: string; revision: string; sha256: string; publish: boolean; fileName?: string; requiresPromotion?: boolean; previousReleasedRevision?: string; targetRevision?: string }> | null
  createsManufacturingBaseline: boolean
  locksDocuments: boolean
  wholeSetMultiplier?: number
  drawingPriority?: DrawingPriority
  drawingRequiredOn?: string | null
  drawingDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
  bomItemDeliveryOverrides?: Record<string, DrawingDeliveryOverride>
  changeReasonSelections?: ReleaseChangeReasonSelection[]
  formalSupplementPolicySnapshotted?: boolean
  formalSupplementMaximumCount?: number | null
  formalSupplementValidDays?: number | null
}

export interface ReleaseDrawingReview {
  roundId?: string
  nodeDriven?: boolean
  revision: number
  archivedItems?: ReleaseDrawingReview['items']
  preservedConfirmations?: Record<string, string[]>
  items: Array<{
    documentId: string; versionId: string; sha256: string; fileName: string; token: string; bomItemIds: string[]
    required: boolean; status: 'Pending' | 'Confirmed' | 'Issue'
    preview?: { sourceSha256: string; format: string | number } | null
    notes: Array<{ status: string; comment: string; actor: string; actorName: string; at: string; versionId: string; approvalTaskId?: string; roundId?: string; token?: string }>
  }>
}

export type ReleaseChangeCategory = 'All' | 'Standard' | 'NonStandard' | 'Electrical'

export interface ReleaseChangeOverviewGroup {
  category: ReleaseChangeCategory
  count: number
  reasons: Array<{ reason: string; count: number }>
}

export interface ProjectMemberTodo {
  id: string
  projectId: string
  projectCode: string
  projectName: string
  source: string
  title: string
  status: string
  dueDate?: string
}

export interface ProjectMemberWorkloadRow {
  memberId: string
  name: string
  count: number
  canViewDetails: boolean
  todos: ProjectMemberTodo[]
}

export interface ReleaseChangeReasonSelection {
  categoryCode: string
  reasonCode: string
  category: string
  reason: string
  detail?: string | null
}

export type DrawingReviewPackageState = 'InReview' | 'PendingSupervisorApproval' | 'ChangesRequested' | 'WritingProperties' | 'Approved' | 'Stale' | 'Withdrawn'
export type DrawingReviewCandidateState = 'Ready' | 'InReview' | 'ApprovedCurrent' | 'Unavailable'
export type DrawingReviewTarget = 'Model3D' | 'Drawing2D'
export type DrawingReviewTargetState = 'Pending' | 'ChangesRequested' | 'Approved' | 'Marked' | 'NotRequired'
export type DrawingReviewDecision = 'Approve' | 'RequestChanges' | 'Revoke'

/** 批量审批条目：kind=target 走逐张审核结论，kind=supervisor 走主管批准/退回。 */
export interface DrawingReviewBatchEntry {
  kind: 'target' | 'supervisor'
  packageId: string
  itemId: string
  decision: DrawingReviewDecision
  comment: string
}
export type DrawingReviewMarkupSeverity = 'Note' | 'Blocking'
export type DrawingReviewMarkupState = 'Open' | 'Resolved'

export type DrawingReviewBadgeTone = 'neutral' | 'pending' | 'warning' | 'success' | 'danger'

export interface DrawingReviewBadge {
  label: string
  tone: DrawingReviewBadgeTone
}

export interface DrawingReviewMarkup {
  id: string
  packageId: string
  itemId: string
  target: DrawingReviewTarget
  viewName?: string | null
  normalizedX?: number | null
  normalizedY?: number | null
  text: string
  severity: DrawingReviewMarkupSeverity
  state: DrawingReviewMarkupState
  createdBy: string
  createdAt: string
  resolvedBy?: string | null
  resolvedAt?: string | null
}

export interface DrawingReviewItem {
  id: string
  packageId: string
  bomItemId: string
  drawingNumber: string
  name: string
  configuration?: string | null
  modelDocumentId: string
  modelVersionId: string
  modelRevision: string
  modelSha256: string
  modelCreatedBy: string
  drawingDocumentId?: string | null
  drawingVersionId?: string | null
  drawingRevision?: string | null
  drawingSha256?: string | null
  drawingCreatedBy?: string | null
  modelState: DrawingReviewTargetState
  modelReviewer?: string | null
  modelReviewerName?: string | null
  modelReviewedAt?: string | null
  modelComment?: string | null
  drawingState: DrawingReviewTargetState
  drawingReviewer?: string | null
  drawingReviewerName?: string | null
  drawingReviewedAt?: string | null
  drawingComment?: string | null
  modelWritebackId?: string | null
  drawingWritebackId?: string | null
  modelResultVersionId?: string | null
  drawingResultVersionId?: string | null
  effectiveModelVersionId: string
  effectiveDrawingVersionId?: string | null
}

export interface DrawingReviewPackage {
  id: string
  projectId: string
  number: string
  state: DrawingReviewPackageState
  createdBy: string
  createdAt: string
  assignedReviewer?: string | null
  assignedReviewerName?: string | null
  assignedReviewers?: string[] | null
  assignedReviewerNames?: string[] | null
  supervisor?: string | null
  supervisorName?: string | null
  supervisorReviewedBy?: string | null
  supervisorReviewedByName?: string | null
  supervisorReviewedAt?: string | null
  supervisorComment?: string | null
  approvedAt?: string | null
  withdrawnBy?: string | null
  withdrawnAt?: string | null
  withdrawalReason?: string | null
  items: DrawingReviewItem[]
  markups: DrawingReviewMarkup[]
}

export interface DrawingReviewCandidate {
  candidateId: string
  bomItemId?: string | null
  modelDocumentId?: string | null
  drawingDocumentId?: string | null
  drawingVersionId?: string | null
  drawingReleasedFromVersionId?: string | null
  drawingReleasedPackageId?: string | null
  drawingNumber: string
  name: string
  configuration?: string | null
  bomKinds: BomKind[]
  modelRevision: string
  drawingRevision?: string | null
  currentDrawingApproved?: boolean
  hasUnreleasedDrawingChanges?: boolean
  state: DrawingReviewCandidateState
  reason?: string | null
  selectable: boolean
  isReferenceOnly?: boolean
}

export interface AddDrawingReviewMarkupInput {
  itemId: string
  target: DrawingReviewTarget
  viewName?: string
  normalizedX?: number
  normalizedY?: number
  text: string
  severity: DrawingReviewMarkupSeverity
}

export interface AuditEntry {
  id: string
  occurredAt: string
  actor: string
  action: string
  entityType: string
  entityId: string
  detail: string
  relatedProjectNoteId?: string
  /** 记录页聚合主项目与子项目审计时使用的归属项目。 */
  projectId?: string
}

// 电气图纸待办只接收显示摘要，不可作为审批任务提交。
export interface ElectricalReviewProgress {
  stage: string
  status: ApprovalStep['status']
  names: string[]
  signedByMe: boolean
  myTurn: boolean
  requireAll: boolean
  signedCount: number
  memberCount: number
}

export interface ElectricalApprovalDetail {
  setSelection?: ReleaseSetSelection | null
  approvalProgress?: ElectricalReviewProgress[] | null
  taskId: string
  projectId: string
  projectCode: string
  projectName: string
  packageNumber: string
  stage: 'HardwareSupervisor' | 'StandardizationSupervisor'
  stepName: string
  submitterName?: string
  createdAt: string
  scope: Extract<ReleaseScope, `Electrical${string}`> | 'ElectricalDrawing'
  changeReason?: string | null
  wholeSetMultiplier?: number
  drawingRequiredOn?: string | null
  drawingPriority?: string
  confirmedRemovedBomItemIds?: string[]
  removedItems?: BomItem[]
  items: BomItem[]
  requireOpinion?: boolean
  drawingFiles?: ElectricalDrawingReleaseFile[]
}

export interface ElectricalDrawingReleaseFile {
  versionId: string
  versionNumber: number
  fileName: string
}

export interface MyApprovalTask {
  initiatorName?: string | null
  assignedKind?: 'program' | 'expense' | 'bonus' | 'material' | 'release' | 'validation' | 'quality' | null
  electricalApproval?: boolean
  electricalDrawingApproval?: boolean
  canDecide?: boolean
  qualityAcceptance?: boolean
  id: string
  projectId: string
  projectCode: string
  projectName: string
  kind?: 'release' | 'validationPlan'
  releasePackageId?: string
  releasePackageNumber?: string
  validationPlanId?: string
  validationPlanRevision?: number
  stepName?: string
  stage: string | number
  packageState: string | number
  createdAt: string
}

export interface DocumentVersionSummary {
  drawingVersion?: string
  drawingVersionNumber?: number | null
  publishedVersion?: string
  id: string
  documentId: string
  revision: { display: string }
  status: 'Work' | 'Released' | 0 | 1
  fileLength: number
  sha256: string
  createdBy: string
  createdAt: string
  changeNote: string
  sourceDescription?: string
  sourceVersionId?: string | null
  releasePackageId?: string
  preview?: {
    format: 'Step' | 'Pdf' | 0 | 1
    storageRelativePath: string
    fileLength: number
    sha256: string
    sourceSha256: string
  } | null
}

export interface VersionChange {
  kind: string | number
  name?: string
  instancePath?: string
  drawingNumber?: string
  field?: string
  previousValue?: string | null
  currentValue?: string | null
}

export interface DocumentVersionComparison {
  documentId: string
  left: DocumentVersionSummary
  right: DocumentVersionSummary
  propertyChanges: VersionChange[]
  referenceChanges: VersionChange[]
  bomChanges: VersionChange[]
}

export type MaterialKind = 'Electrical' | 'Standard' | 'NonStandard' | 'Product' | 'Unclassified'
export type MaterialSupplyMode = 'Purchase' | 'Manufacture' | 'Outsource'
export type MaterialApprovalStatus = 'Draft' | 'Approved'
export type MaterialSyncStatus = 'NotQueued' | 'PreviewReady' | 'Pending' | 'Succeeded' | 'Failed' | 'NeedsReview' | 'Superseded'
export type MaterialDataSource = 'Pdm' | 'U9C'
export type MaterialMasterOwner = 'Pdm' | 'U9C'
export type MaterialAttachmentKind = 'Model3D' | 'Document' | 'CoverImage' | 'Drawing2D'

export interface MaterialAttachment {
  versionNumber?: number
  isEnabled?: boolean
  enabledBy?: string | null
  enabledAt?: string | null
  id: string
  materialId: string
  kind: MaterialAttachmentKind
  originalFileName: string
  fileLength: number
  sha256: string
  uploadedBy: string
  uploadedAt: string
}

export interface PdmMaterial {
  drawing2DAttachmentCount?: number
  enabledDrawing2DVersion?: number | null
  enabledModel3DVersion?: number | null
  id: string
  materialCode: string
  name: string
  kind: MaterialKind
  supplyMode: MaterialSupplyMode
  unitCode: string
  specification?: string | null
  material?: string | null
  remark?: string | null
  brand?: string | null
  surfaceTreatment?: string | null
  purchaseLink?: string | null
  selectionAdvice?: string | null
  referencePrice?: number | null
  model3DLink?: string | null
  documentLink?: string | null
  isRecommended?: boolean
  weight?: number | null
  weightUnit?: string | null
  sourceBomItemId?: string | null
  approvalStatus: MaterialApprovalStatus
  approvedBy?: string | null
  approvedAt?: string | null
  u9CategoryCode?: string | null
  u9ItemId?: string | null
  u9ItemCode?: string | null
  syncStatus: MaterialSyncStatus
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
  categoryCode?: string | null
  isArchived: boolean
  archivedBy?: string | null
  archivedAt?: string | null
  u9SyncConfirmed: boolean
  sourceSystem: MaterialDataSource
  masterOwner: MaterialMasterOwner
  lastU9SyncedAt?: string | null
  u9ReconciliationMessage?: string | null
  u9ReconciledAt?: string | null
  u9IsEffective?: boolean | null
  referenceCount: number
  model3DAttachmentCount: number
  documentAttachmentCount: number
  coverImageAttachmentId?: string | null
}

export interface MaterialPage {
  items: PdmMaterial[]
  total: number
  page: number
  pageSize: number
  brandOptions?: string[] | null
}

export interface MaterialImportRowPreview {
  rowNumber: number
  categoryCode: string
  name: string
  unitCode: string
  specification: string
  errors: string[]
}

export interface MaterialImportPreview {
  totalCount: number
  validCount: number
  errorCount: number
  rows: MaterialImportRowPreview[]
}

export interface MaterialImportResult {
  importedCount: number
  materials: PdmMaterial[]
}

export interface BomHeaderMaterialDirectoryItem {
  materialId: string
  projectId: string
  projectCode: string
  subprojectCode: string
  projectName: string
  kind: BomHeaderKind
  materialCode: string
  materialName: string
  automaticStatus: string
  automaticMessage: string
  isArchived: boolean
  canInspectRemoval: boolean
}

export type BomHeaderRemovalTarget = Pick<BomHeaderMaterialDirectoryItem, 'projectId' | 'kind' | 'materialId'>

export interface BomHeaderRemovalPreview {
  materialCode: string
  stamp: string | null
  canRemove: boolean
  action: 'DeleteBoth' | 'DeleteLocal' | 'UnlinkOnly' | 'Blocked'
  plmChecks: string[]
  u9Checks: string[]
  blockers: string[]
}

export type MaterialDuplicateField = 'Name' | 'Specification' | 'Brand'

export interface MaterialDuplicateRule {
  categoryCode: string
  fields: MaterialDuplicateField[]
}

export interface StandardLibraryCategory {
  code?: string | null
  iconKey?: string | null
  id: string
  name: string
  parentId?: string | null
  sortOrder: number
  isActive: boolean
  isHidden?: boolean
  isHiddenInNavigation?: boolean
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export interface StandardLibraryImportRow { materialCode: string; status: 'Imported' | 'Existing' | 'Failed'; message: string; name?: string | null; specification?: string | null; brand?: string | null }
export interface StandardLibraryImportResult { rows: StandardLibraryImportRow[]; importedCount: number; existingCount: number; failedCount: number }

export type MaterialRelationSelectionMode = 'Single' | 'Multiple'
export type MaterialRelationQuantityMode = 'PerMainQuantity' | 'Fixed'
export type MaterialRelationRevisionState = 'Draft' | 'Published' | 'Superseded'
export type MaterialRelationReviewDecision = 'Selected' | 'NoAccessory' | 0 | 1

export interface MaterialRelationOption {
  id: string
  materialId: string
  materialCode: string
  materialName: string
  materialKind: MaterialKind
  unitCode: string
  quantityMode: MaterialRelationQuantityMode
  quantityPerSet: number
  isDefault: boolean
  sortOrder: number
  selectionAdvice?: string | null
  specification?: string | null
  brand?: string | null
}

export interface MaterialRelationGroup {
  id: string
  name: string
  isRequired: boolean
  selectionMode: MaterialRelationSelectionMode
  minSelection: number
  maxSelection?: number | null
  autoSelectUnique: boolean
  sortOrder: number
  options: MaterialRelationOption[]
}

export interface MaterialRelationMainMaterial {
  isEngineeringKit?: boolean
  materialId: string
  materialCode: string
  materialName: string
  specification?: string | null
  brand?: string | null
  remark?: string | null
  standardLibraryCategories?: StandardLibraryCategory[]
}

export interface MaterialRelationRevision {
  mainMaterials?: MaterialRelationMainMaterial[]
  id: string
  version: number
  state: MaterialRelationRevisionState
  changeNote?: string | null
  createdBy: string
  createdAt: string
  publishedBy?: string | null
  publishedAt?: string | null
  rowVersion: number
  groups: MaterialRelationGroup[]
}

export interface MaterialRelationTemplate {
  mainMaterials?: MaterialRelationMainMaterial[]
  publishedMainMaterials?: MaterialRelationMainMaterial[]
  standardLibraryCategories?: StandardLibraryCategory[]
  id: string
  mainMaterialId: string
  mainMaterialCode: string
  mainMaterialName: string
  name: string
  isArchived: boolean
  publishedRevision?: MaterialRelationRevision | null
  draftRevision?: MaterialRelationRevision | null
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export interface SaveMaterialRelationTemplateInput {
  mainMaterialId: string
  mainMaterialIds?: string[]
  name: string
  changeNote?: string | null
  expectedRevisionRowVersion?: number | null
  groups: Array<{
    name: string
    isRequired: boolean
    selectionMode: MaterialRelationSelectionMode
    minSelection: number
    maxSelection?: number | null
    autoSelectUnique: boolean
    sortOrder: number
    options: Array<{
      materialId: string
      quantityMode: MaterialRelationQuantityMode
      quantityPerSet: number
      isDefault: boolean
      sortOrder: number
      selectionAdvice?: string | null
    }>
  }>
}

export interface MaterialRelationGroupCheck {
  autoSelectUnique?: boolean
  suggestedOptionId?: string | null
  groupId: string
  groupName: string
  isRequired: boolean
  selectionMode: MaterialRelationSelectionMode
  maxSelection?: number | null
  isComplete: boolean
  status: string
  expectedQuantity: number
  actualQuantity: number
  selectedOptionIds: string[]
  accessoryBomItemIds?: Record<string,string>
  reviewDecision?: MaterialRelationReviewDecision | null
  reviewReason?: string | null
  reviewedBy?: string | null
  reviewedAt?: string | null
  options: MaterialRelationOption[]
}

export interface MaterialRelationMainCheck {
  selectionVersion?: string
  isArchived?: boolean
  mainBomItemId: string
  bomSequence?: number
  mainMaterialCode: string
  mainMaterialName: string
  mainQuantity: number
  templateId: string
  revisionId: string
  revisionVersion: number
  isComplete: boolean
  groups: MaterialRelationGroupCheck[]
  allocations?: MaterialRelationAllocation[]
}

export interface MaterialRelationAllocation {
  id: string
  name: string
  quantity: number
  revisionId: string
  revisionVersion: number
  groups: Array<{ groupId: string; groupName: string; optionIds: string[]; confirmNoAccessory: boolean; noAccessoryReason?: string | null;
    options?: Array<{optionId:string;materialCode:string;materialName:string;unitCode:string;quantityMode:'PerMainQuantity'|'Fixed'|number;quantityPerSet:number;quantity:number}> }>
}

export interface MaterialRelationCompleteness {
  integrityIssues?: string[]
  projectId: string
  isComplete: boolean
  mainMaterialCount: number
  incompleteGroupCount: number
  mainMaterials: MaterialRelationMainCheck[]
  publishedMainCodes?: string[] | null
}

export interface StandardLibraryExcelRow {
  input: {
    line: number
    category: string
    name: string
    materialCode: string
    model: string
    brand: string
    remark: string
    selectionAdvice: string
  }
  status: 'New' | 'Update' | 'Unchanged' | 'Failed' | 'Saved'
  message: string
}

export interface StandardLibraryExcelPreview {
  id: string
  rows: StandardLibraryExcelRow[]
}

export interface StandardLibraryMaterial {
  libraryRemark?: string | null
  purchaseCost?: PurchaseCostDetail | null
  relation?: MaterialRelationTemplate | null
  kit?: EngineeringKit | null
  material: PdmMaterial
  categories: StandardLibraryCategory[]
  coverImage?: MaterialAttachment | null
}

export interface StandardLibraryMaterialPage {
  items: StandardLibraryMaterial[]
  total: number
  page: number
  pageSize: number
  canViewPurchaseCost?: boolean
}

export interface PurchaseCostDetail {
  amount?: number | null
  currency: string
  status: string
  originalUnitPrice?: number | null
  originalUnit?: string | null
  purchaseDocument?: string | null
  purchasedAt?: string | null
  synchronizedAt?: string | null
}

export type BomHeaderKind = 'Master' | 'Standard' | 'NonStandard' | 'Electrical'

export interface ProjectBomHeader {
  projectId: string
  kind: BomHeaderKind
  parentKind?: BomHeaderKind | null
  materialId?: string | null
  materialCode?: string | null
  materialName?: string | null
  categoryCode?: string | null
  approvalStatus?: MaterialApprovalStatus | null
  rowVersion: number
  applicationStatus?: MaterialCodeApplicationStatus | null
  applicationId?: string | null
  requestedBy?: string | null
  requestedAt?: string | null
  automaticStatus?: 'NotRequested' | 'ApprovalQueued' | 'Running' | 'Rejected' | 'Completed' | 'Failed' | 'WaitingRetry' | 'Queued' | 'Paused'
  automaticMessage?: string | null
  canRetryAutomatic?: boolean
  applicationRowVersion?: number
}

export type MaterialCodeApplicationStatus = 'Pending' | 'Approved' | 'Rejected' | 'Withdrawn'
export type MaterialCodeWorkflowState = 'PendingApproval' | 'PendingMaterialSync' | 'MaterialSyncFailed' | 'PendingBomSync' | 'BomSyncFailed' | 'Completed' | 'Rejected' | 'Withdrawn'
export interface MaterialCodeApplication {
  approvalWorkflow?: MaterialCodeApprovalSnapshot | null
  canDecide?: boolean | null
  canEmergencyDecide?: boolean
  id: string
  projectId: string
  bomItemId?: string | null
  bomHeaderKind?: BomHeaderKind | null
  applicationType: 'StandardBomItem' | 'BomHeader'
  sourceBomKind?: 'Standard' | 'Electrical'
  status: MaterialCodeApplicationStatus
  requestedBy: string
  requestedAt: string
  decidedBy?: string | null
  decidedAt?: string | null
  decisionComment?: string | null
  materialId?: string | null
  materialCode?: string | null
  rowVersion: number
  bomItemName?: string | null
  applicationName?: string | null
  projectCode?: string | null
  projectName?: string | null
  categoryCode?: string | null
  requestedMaterialCode?: string | null
  specification?: string | null
  brand?: string | null
  remark?: string | null
  workflowState: MaterialCodeWorkflowState
  syncTaskId?: string | null
  syncStatus?: MaterialSyncStatus | null
  syncError?: string | null
  workflowMessage?: string | null
}
export type MaterialCodeResolutionStatus = 'Matched' | 'NoMatch' | 'Ambiguous' | 'ApplicationPending' | 'ApplicationApproved' | 'Verified' | 'ValidationFailed' | 'CodeNotFound' | 'ApplicationBlocked'
export interface MaterialCodeResolution {
  bomItemId: string
  status: MaterialCodeResolutionStatus
  hasArchivedDuplicate?: boolean
  material?: PdmMaterial | null
  candidates: PdmMaterial[]
  application?: MaterialCodeApplication | null
  issues: string[]
}

export type ApprovalU9AutomationStage = 'NotRequested' | 'ItemSyncFailed' | 'WaitingForDependencies' | 'BomSyncFailed' | 'Completed'
export type ProjectBomU9AutomaticState = 'WaitingForDependencies' | 'AwaitingApproval' | 'Empty' | 'UpToDate' | 'Created' | 'Modified'
export interface ApprovalU9BomOutcome {
  projectId: string
  projectCode: string
  kind: BomHeaderKind
  state?: ProjectBomU9AutomaticState | null
  message: string
  failed: boolean
}
export interface ApprovalU9AutomationResult {
  stage: ApprovalU9AutomationStage
  message: string
  itemSync?: MaterialSyncExecutionResult | null
  boms: ApprovalU9BomOutcome[]
}

export interface MaterialCodeDecisionResult {
  application: MaterialCodeApplication
  material?: PdmMaterial | null
  task?: MaterialSyncTask | null
  automation?: ApprovalU9AutomationResult | null
}

export interface SaveMaterialInput {
  materialCode: string
  name: string
  kind: MaterialKind
  supplyMode: MaterialSupplyMode
  unitCode: string
  specification?: string | null
  material?: string | null
  remark?: string | null
  brand?: string | null
  surfaceTreatment?: string | null
  purchaseLink?: string | null
  selectionAdvice?: string | null
  referencePrice?: number | null
  model3DLink?: string | null
  documentLink?: string | null
  isRecommended?: boolean
  weight?: number | null
  weightUnit?: string | null
  expectedRowVersion?: number | null
  categoryCode?: string | null
}

export interface MaterialCategory {
  code: string
  name: string
  parentCode?: string | null
  u9CategoryId?: string | null
  pdmKind?: MaterialKind | null
  defaultSupplyMode: MaterialSupplyMode
  allowCreate: boolean
  isVisible: boolean
  isActive: boolean
  numberPrefix: string
  sequenceLength: number
  counterScope: string
  sortOrder: number
  updatedBy: string
  updatedAt: string
  rowVersion: number
  currentSequence: number
}

export interface MaterialNumberingSettings {
  startSequence: number
  sequenceLength: number
}

export interface MaterialApprovalRule {
  categoryCode: string
  requiresApproval: boolean
}

export interface MaterialRemovalResult {
  material: PdmMaterial
  deleted: boolean
  archived: boolean
}

export interface MaterialRemovalReadiness {
  materialId: string
  materialCode: string
  pdmReferenceCount: number
  isPdmMaster: boolean
  localDeletePreconditionsPassed: boolean
  u9ReferenceCheckAvailable: boolean
  synchronizedDeleteAvailable: boolean
  decision: string
}

export interface MaterialSyncTask {
  id: string
  materialId: string
  materialKind?: MaterialKind | null
  operation: 'Create' | 'Update' | 'SetAvailability'
  status: MaterialSyncStatus
  correlationId: string
  payloadJson: string
  payloadSha256: string
  attemptCount: number
  nextAttemptAt?: string | null
  lastError?: string | null
  responsePreview?: string | null
  u9ItemId?: string | null
  u9ItemCode?: string | null
  materialCode?: string | null
  materialName?: string | null
  specification?: string | null
  brand?: string | null
  remark?: string | null
  categoryCode?: string | null
  projectId?: string | null
  projectCode?: string | null
  projectName?: string | null
  bomHeaderKind?: BomHeaderKind | null
  requestedBy?: string | null
  requestedAt?: string | null
  completedBy?: string | null
  createdAt: string
  updatedAt: string
}

export interface MaterialSyncExecutionResult {
  material: PdmMaterial
  task: MaterialSyncTask
  created: boolean
  alreadyExisted: boolean
  updated: boolean
  automation?: ApprovalU9AutomationResult | null
  applications?: MaterialCodeApplication[]
  completed?: boolean
  message?: string
}

export type MaterialSyncBatchStatus = 'Queued' | 'Running' | 'Succeeded' | 'PartiallySucceeded' | 'Failed'
export type MaterialSyncBatchItemStatus = 'Queued' | 'Running' | 'Succeeded' | 'Waiting' | 'Failed'

export interface MaterialSyncBatchItem {
  id: string
  batchId: string
  taskId: string
  ordinal: number
  status: MaterialSyncBatchItemStatus
  message?: string | null
  startedAt?: string | null
  completedAt?: string | null
}

export interface MaterialSyncBatch {
  id: string
  status: MaterialSyncBatchStatus
  requestedBy: string
  requestedRole: string
  totalCount: number
  completedCount: number
  succeededCount: number
  waitingCount: number
  failedCount: number
  currentTaskId?: string | null
  currentMaterialCode?: string | null
  lastError?: string | null
  createdAt: string
  startedAt?: string | null
  completedAt?: string | null
  items: MaterialSyncBatchItem[]
}

export interface U9MaterialIntegrationSettings {
  baseUrl: string
  enterpriseCode: string
  organizationCode: string
  userCode: string
  clientId: string
  clientSecretConfigured: boolean
  itemCreatePath: string
  itemQueryPath: string
  itemModifyPath: string
  itemDeletePath: string
  customerQueryPath: string
  bomCreatePath: string
  bomQueryPath: string
  bomModifyPath: string
  bomDeletePath: string
  bomBatchUnapprovePath: string
  bomBipQueryPagePath: string
  unitCodeMappings: Record<string, string>
  writeEnabled: boolean
  updatedBy?: string | null
  updatedAt?: string | null
}

export interface U9ConnectionTestResult {
  baseUrl: string
  enterpriseCode: string
  organizationCode: string
  userCode: string
  clientId: string
  testedAt: string
}

export interface U9ItemQueryResult {
  responseCode: number
  responseMessage?: string | null
  items: Array<{
    u9ItemId?: string | null
    u9ItemCode?: string | null
    u9ItemName?: string | null
    u9Specification?: string | null
    u9CategoryCode?: string | null
    u9CategoryName?: string | null
    u9UnitCode?: string | null
    u9ItemFormAttribute?: number | null
    u9Brand?: string | null
    u9Description?: string | null
    u9Material?: string | null
    u9SurfaceTreatment?: string | null
    u9Weight?: number | null
    u9WeightUnitCode?: string | null
    u9PurchaseLink?: string | null
  }>
}

export interface U9BomComponentReference {
  sequence?: number | null
  itemId?: string | null
  itemCode?: string | null
  itemName?: string | null
  itemVersionCode?: string | null
  usageQty?: number | null
  issueUomCode?: string | null
  issueUomName?: string | null
  parentQty?: number | null
  componentType?: number | null
  isEffective?: boolean | null
  effectiveDate?: string | null
  disableDate?: string | null
  remark?: string | null
  projectMapNum?: string | null
  issueStyle?: number | null
  supplyStyle?: number | null
  isPhantomPart?: boolean | null
  isDelete?: boolean | null
}

export interface U9BomReference {
  itemId?: string | null
  itemCode?: string | null
  itemName?: string | null
  bomVersionCode?: string | null
  organizationCode?: string | null
  organizationName?: string | null
  alternateType?: number | null
  lot?: number | null
  productUomCode?: string | null
  productUomName?: string | null
  effectiveDate?: string | null
  disableDate?: string | null
  status?: number | null
  bomSort?: number | null
  bomType?: number | null
  projectMapNum?: string | null
  explain?: string | null
  ecoCode?: string | null
  isCostRoll?: boolean | null
  itemSource?: number | null
  sysState?: number | null
  components: U9BomComponentReference[]
  otherId?: string | null
}

export interface U9BomQueryInput {
  itemCode: string
  bomVersionCode?: string | null
  lot?: number | null
  productUomCode?: string | null
}

export interface U9BomQueryExecution {
  queryPath: string
  requestPreview: string
  queriedAt: string
  result: {
    responseCode: number
    responseMessage?: string | null
    boms: U9BomReference[]
  }
}

export type U9BomWriteOperation = 0 | 1 | 2

export interface U9BomComponentInput {
  sequence: number
  itemCode: string
  usageQty: number
  issueUomCode: string
  parentQty: number
  itemVersionCode?: string | null
  isEffective?: boolean
  effectiveDate?: string | null
  disableDate?: string | null
  remark?: string | null
  componentType?: number
  issueStyle?: number
  supplyStyle?: number
  isPhantomPart?: boolean
  isDelete?: boolean
}

export interface U9BomWriteInput {
  operation: U9BomWriteOperation
  itemCode: string
  bomVersionCode: string
  productUomCode: string
  lot: number
  components: U9BomComponentInput[]
  effectiveDate?: string | null
  disableDate?: string | null
  bomSort?: number
  bomType?: number
  projectMapNum?: string | null
  explain?: string | null
}

export interface U9BomWritePreview {
  componentChanges?: Array<{ sequence: number; itemCode: string; change: string; previousQuantity: number; quantity: number }>
  modifiedComponentCount?: number
  hierarchyEffectiveDate?: string | null
  deletedComponentCount?: number
  operation: U9BomWriteOperation
  path: string
  requestPreview: string
  requestSha256: string
  baselineSha256: string
  requiredConfirmation: string
  addedComponentCount: number
  retainedHistoricalComponentCount: number
  quantityReconciliations: Array<{
    itemCode: string
    issueUomCode: string
    parentQty: number
    plmApprovedTotal: number
    u9ExistingTotal: number
    uploadDelta: number
  }>
  generatedAt: string
}

export interface U9BomWriteExecution {
  preview: U9BomWritePreview
  writeResult: { responseCode: number; responseMessage?: string | null; rows: Array<{ isSuccess: boolean; errorMessage?: string | null }> }
  verification: { responseCode: number; responseMessage?: string | null; boms: U9BomReference[] }
  executedAt: string
}

export type ProjectBomU9SyncState = 'Empty' | 'CreateRequired' | 'AwaitingApproval' | 'ModifyRequired' | 'UpToDate' | 'HistoricalReadOnly' | 'ReviewRequired'

export interface ProjectBomU9SyncPreview {
  projectId: string
  kind: BomHeaderKind
  itemCode: string
  componentCount: number
  state: ProjectBomU9SyncState
  message?: string | null
  writePreview?: U9BomWritePreview | null
}

export interface ProjectBomU9SyncExecution {
  preview: ProjectBomU9SyncPreview
  execution: U9BomWriteExecution
}

export interface U9MaterialSampleItem {
  u9ItemId: string
  materialCode: string
  name: string
  categoryCode: string
  categoryName: string
  kind: MaterialKind
  supplyMode: MaterialSupplyMode
  unitCode: string
  specification?: string | null
  brand?: string | null
  material?: string | null
  surfaceTreatment?: string | null
  remark?: string | null
  weight?: number | null
  weightUnit?: string | null
  purchaseLink?: string | null
  existsInPdm: boolean
  canImport: boolean
  decision: string
}

export interface U9MaterialSamplePreview {
  categoryCodes: string[]
  limitPerCategory: number
  items: U9MaterialSampleItem[]
  queriedAt: string
}

export interface U9MaterialSampleImportResult {
  preview: U9MaterialSamplePreview
  createdCount: number
  refreshedCount: number
  skippedCount: number
  materials: PdmMaterial[]
  importedAt: string
}

export interface U9MaterialCodeSyncRow {
  materialCode: string
  status: 'Imported' | 'Reconciled' | 'Skipped'
  categoryCode?: string | null
  message?: string | null
}

export interface U9MaterialFullSyncCategory {
  code: string
  name: string
}

export interface U9MaterialSyncOption extends U9MaterialFullSyncCategory {
  parentCode?: string | null
  allowCreate: boolean
  isVisible: boolean
  isActive: boolean
  pdmKind?: string | null
  selectable: boolean
  selected: boolean
  u9Count?: number | null
  plmCount: number
  differenceCount?: number | null
  checkedAt?: string | null
}

export interface U9MaterialFullSyncCategoryResult {
  reusedCount?: number
  categoryCode: string
  categoryName: string
  discoveredCount: number
  createdCount: number
  refreshedCount: number
  skippedCount: number
  maximumSequence: number
  succeeded: boolean
  error?: string | null
  inactivatedCount: number
  conflictCount: number
  referencePageSize?: number | null
  detailBatchSize?: number | null
}

export interface U9MaterialFullSyncRun {
  progress?: {
    isFull: boolean
    resuming: boolean
    lastFullAt?: string | null
    categoryCode?: string | null
    stage: string
    processed: number
    total?: number | null
    reused: number
    updatedAt: string
    remainingSeconds?: number | null
  } | null
  id: string
  triggerKind: string
  status: 'Running' | 'Succeeded' | 'PartiallySucceeded' | 'Failed' | 'Interrupted'
  categoryCodes: string[]
  categoryResults: U9MaterialFullSyncCategoryResult[]
  categoryCount: number
  completedCategoryCount: number
  discoveredCount: number
  createdCount: number
  refreshedCount: number
  skippedCount: number
  failedCategoryCount: number
  lastError?: string | null
  startedAt: string
  completedAt?: string | null
}

export interface U9MaterialFullSyncSettings {
  autoSyncEnabled: boolean
  scheduleTime: string
  syncIntervalHours: number
  referencePageSize: number
  detailBatchSize: number
  categoryCodes?: string[]
}

export interface U9MaterialFullSyncStatusResponse {
  canExportDifferences?: boolean
  fullIntervalHours?: number
  idleMinutes?: number
  settings: U9MaterialFullSyncSettings
  lastSuccessAt?: string | null
  nextRunAt?: string | null
  categories: U9MaterialFullSyncCategory[]
  categoryOptions?: U9MaterialSyncOption[]
  latestRun?: U9MaterialFullSyncRun | null
}

export interface U9InventoryRow {
  similarityPercent?: number | null
  similarityReason?: string | null
  organizationCode: string
  warehouseCode: string
  warehouseName: string
  materialCode: string
  itemName: string
  brand?: string | null
  specification?: string | null
  projectCode?: string | null
  projectName?: string | null
  subproject?: string | null
  stockQuantity: number
  availableQuantity: number
  reservedQuantity: number
  unavailableQuantity: number
  binCode?: string | null
  binName?: string | null
  storageType?: string | null
  refreshedAt: string
}

export interface U9InventoryPage {
  items: U9InventoryRow[]
  total: number
  page: number
  pageSize: number
  warehouseNames: string[]
  brandNames: string[]
  projectCodes: string[]
  subprojectOptions: Array<{ projectCode: string; subproject: string }>
  lastSuccessfulRefreshAt?: string | null
}

export interface U9InventorySyncSettings {
  autoSyncEnabled: boolean
  syncIntervalMinutes: number
  queryPath: string
  updatedBy?: string | null
  updatedAt?: string | null
}

export interface U9InventorySyncRun {
  id: string
  triggerKind: string
  status: 'Running' | 'Succeeded' | 'Failed' | 'Interrupted'
  sourceRowCount: number
  storedRowCount: number
  materialCount: number
  lastError?: string | null
  startedAt: string
  completedAt?: string | null
}

export interface U9InventorySyncStatusResponse {
  settings: U9InventorySyncSettings
  nextRunAt?: string | null
  lastSuccessAt?: string | null
  latestRun?: U9InventorySyncRun | null
}

export interface U9InventoryFilters {
  query?: string
  similarSpecification?: string
  materialCode?: string
  itemName?: string
  specification?: string
  brand?: string
  warehouse?: string
  projectCode?: string
  subproject?: string
  positiveStockOnly?: boolean
  page?: number
  pageSize?: number
}

export interface ProcurementDocumentDetail {
  kind: '请购' | '采购'
  documentNumber: string
  lineNumber: number
  lineStatus: string
  rawLineStatus: number
  isCanceled: boolean
  quantity: number
  arrivedQuantity: number
  remark?: string | null
  businessDate?: string | null
  deliveryDate?: string | null
  latestDeliveryDate?: string | null
  matchKind: string
}

export interface WarehouseMovementDetail {
  kind: 'RCV' | 'ISSUE' | 'MISC' | 'TRANSFER' | 'STOCKIN'
  lineId?: string | null
  documentNumber: string
  lineNumber: number
  date: string
  quantity: number
  unit?: string | null
}

export interface ProcurementReturnLine {
  organizationCode: string
  poLineId: string
  poNumber: string
  lineNumber: number
  purchaseQuantity: number
  receivedQuantity: number
  returnedQuantity: number
  confirmedReplacementQuantity: number
  status: 'None' | 'Pending' | 'Refund' | 'Exchange' | 'NoReturn'
  evidenceKey: string
  reviewId: string | null
  note: string | null
  canReview: boolean
}

export type ProcurementReturnInput = Pick<ProcurementReturnLine,
  'organizationCode' | 'poLineId' | 'evidenceKey' | 'reviewId' | 'returnedQuantity' | 'confirmedReplacementQuantity'> & {
  materialCode: string
  status: Exclude<ProcurementReturnLine['status'], 'None'>
  note: string
}

export interface ProjectProcurementTrackingItem {
  isPurchase?: boolean
  purchaseDemand?: number | null
  purchaseExcess?: number | null
  purchaseGap?: number | null
  effectivePurchaseQuantity?: number | null
  effectiveArrivedQuantity?: number | null
  returnReviewRequired?: boolean
  isReturnLinePending?: boolean | null
  returnLines?: ProcurementReturnLine[] | null
  isDemandCanceled?: boolean
  files?: import('./bomFiles').BomFileReference[]
  filesFromCurrentBom?: boolean
  sequence: number
  projectCode: string
  subprojectCode?: string | null
  materialCode: string
  materialName: string
  impactStage?: 'Assembly' | 'Commissioning' | null
  assemblyStartDate?: string | null
  commissioningStartDate?: string | null
  specification?: string | null
  remark?: string | null
  brand?: string | null
  quantity: number | null
  bomKind: string
  releasePackageNumber?: string | null
  purchaseRequisitionNumbers: string[]
  purchaseRequisitionStatus: string
  purchaseRequisitionCreatedAt?: string | null
  purchaseRequisitionDeliveryDate?: string | null
  purchaseOrderNumbers: string[]
  purchaseOrderStatus: string
  buyerName?: string | null
  purchaseQuantity: number
  arrivedQuantity: number
  purchaseRemark?: string | null
  purchaseDeliveryDate?: string | null
  latestDeliveryDate?: string | null
  requestedQuantity: number | null
  approvedQuantity: number | null
  hasDeliveryDelay?: boolean
  warehouseMovements?: WarehouseMovementDetail[]
  isWarehouseMovementRow?: boolean
  isFullyReceived?: boolean
  details: ProcurementDocumentDetail[]
  manufacturing?: ProcurementManufacturing | null
}

export interface ProcurementManufacturing {
  flowStatus?: import('./productionTracking').ProductionPackageFlow
  releasePackageId: string; lineId: string; revision: string; publishedAt: string; receivedAt?: string | null
  status: string; assignedQuantity: number; submittedQuantity: number; qualifiedQuantity: number; issuedQuantity: number; concededQuantity?: number
  requiredOn?: string | null; forecastOn?: string | null; responsible?: string | null; suppliers?: string | null; latestNote?: string | null
  qualifiedAt?: string | null; issuedAt?: string | null; batches: ProcurementManufacturingBatch[]
}
export interface ProcurementExternalProgress {
  holds?: { stage: string; quantity: number }[]
  pendingDelivery: number; pendingReceipt: number; pendingInspection: number; pendingResubmit: number
  pendingReentry: number; pendingReinspection: number; scrapped: number
  node?: string | null; nodeLate: boolean; issues?: number | null; lastContact?: string | null; nextContact?: string | null
  reworkPromise?: string | null
  rounds: { number: number; rework: number; returned: number; delivered: number; received: number; inspected: number
    promise?: string | null; lastContact?: string | null; nextContact?: string | null }[]
}
export interface ProcurementManufacturingBatch {
  external?: ProcurementExternalProgress | null
  id: string; route: string; quantity: number; status: string; supplier?: string | null; assignee?: string | null
  promisedOn?: string | null; deliveredQuantity: number; submittedQuantity: number; qualifiedQuantity: number; issuedQuantity: number; concededQuantity?: number
  history: import('./productionTracking').ProductionMovement[]
}

export interface ProjectProcurementTrackingResult {
  manufacturingVersion?: string | null
  canConfirmReturns?: boolean
  projectId: string
  projectCode: string
  subprojectCode?: string | null
  items: ProjectProcurementTrackingItem[]
  lastSuccessfulRefreshAt?: string | null
  lastRefreshError?: string | null
  procurementSyncStatus?: string | null
  snapshotPredatesRelease?: boolean
  hasPublishedBom: boolean
  manufacturingReadAt?: string | null
}

export interface U9ProcurementSyncSettings {
  autoSyncEnabled: boolean
  syncIntervalMinutes: number
  queryPath: string
  updatedBy?: string | null
  updatedAt?: string | null
}

export interface U9ProcurementProgress {
  reviewCompleted?: boolean
  requestCount?: number | null
  completedRows?: { requisitions: number; orders: number; receipts: number; issues: number; omittedShipmentLines: number; savedBatches: number } | null
  mode?: string
  resuming?: boolean
  fullCheckHours?: number | null
  reusedRows?: number
  loadedRows?: number
  reusedPages?: number
  fallbackPages?: number
  checkpointPages?: number
  deferredBatches?: number
  splitPages?: number
  recoveredPages?: number
  splitRequests?: number
  skippedRows?: number
  reusedSplitRows?: number
  pageGaps?: { stage: string; scope: string; batch: number; page: number; reason: string; pendingRows: number | null; skippedPositions: number[] }[]
  failedPage?: { scope: string; page: number; elapsedMs: number; batch: number; batches: number; action: string } | null
  projectCount?: number | null
  pages: number
  rows: number
  retries: number
  renewals: number
  elapsedMs: number
  idleMs: number
  stage: string
  stages: { name: string; elapsedMs: number; pages: number; rows: number }[]
  pending: { scope: string; page: number; elapsedMs: number; batch?: number; batches?: number; action?: string }[]
}

export interface U9ProcurementSyncRun {
  progress?: U9ProcurementProgress | null
  id: string
  canResume?: boolean
  triggerKind: string
  status: 'Running' | 'Succeeded' | 'Failed' | 'Interrupted'
  sourceRowCount: number
  storedRowCount: number
  projectCount: number
  lastError?: string | null
  startedAt: string
  completedAt?: string | null
}

export interface U9ProcurementSyncStatusResponse {
  recentRuns?: U9ProcurementSyncRun[]
  nextActiveAt?: string | null
  nextOrdinaryAt?: string | null
  settings: U9ProcurementSyncSettings
  lastSuccessAt?: string | null
  latestRun?: U9ProcurementSyncRun | null
}

export interface UpdateU9MaterialIntegrationInput {
  baseUrl: string
  enterpriseCode: string
  organizationCode: string
  userCode: string
  clientId: string
  clientSecret?: string | null
  itemCreatePath: string
  itemQueryPath: string
  itemModifyPath: string
  itemDeletePath: string
  customerQueryPath: string
  bomCreatePath: string
  bomQueryPath: string
  bomModifyPath: string
  bomDeletePath: string
  bomBatchUnapprovePath: string
  bomBipQueryPagePath: string
  unitCodeMappings: Record<string, string>
  writeEnabled: boolean
}

export type ProgramTemplateChecklistKind = 'PlcFunctionBlock' | 'PlcProgram' | 'HmiTemplate'
export type ProgramTemplateRevisionState = 'Draft' | 'PendingReview' | 'PendingApproval' | 'Rejected' | 'Published' | 'Superseded' | 'Archived'
export type ProgramTemplateParameterDirection = 'Input' | 'Output' | 'InOut'
export type ProgramTemplateAttachmentKind = 'Package' | 'TestEvidence'
export type ProgramTemplateApprovalStage = 'Review' | 'Approval'
export type ProgramTemplateApprovalDecision = 'Approved' | 'Rejected'
export type ProgramTemplateVersionBump = 'Major' | 'Minor' | 'Patch'

export interface ProgramTemplateParameter {
  id: string
  direction: ProgramTemplateParameterDirection
  sortOrder: number
  name: string
  dataType: string
  defaultValue?: string | null
  unit?: string | null
  description?: string | null
}

export interface ProgramTemplateRevision {
  id: string
  version: string
  attemptNumber: number
  state: ProgramTemplateRevisionState
  name: string
  category: string
  description: string
  vendor: string
  platform: string
  softwareVersion: string
  applicableSeries: string
  tags: string[]
  changeNote: string
  packageFileName?: string | null
  packageFileLength?: number | null
  packageSha256?: string | null
  evidenceFileName?: string | null
  evidenceFileLength?: number | null
  evidenceSha256?: string | null
  createdBy: string
  createdAt: string
  submittedAt?: string | null
  publishedAt?: string | null
  rowVersion: number
  parameters: ProgramTemplateParameter[]
  approvalTasks?: ProgramTemplateApprovalTask[] | null
}

export interface ProgramTemplateApprovalTask {
  stage: ProgramTemplateApprovalStage
  assignee?: string | null
  assigneeRoleCode?: string | null
  decision?: ProgramTemplateApprovalDecision | null
  decisionBy?: string | null
  comment?: string | null
  createdAt: string
  decidedAt?: string | null
}

export interface ProgramTemplate {
  id: string
  code: string
  assetType: string
  originCompanyId?: string | null
  originCompanyName?: string | null
  currentPublishedRevisionId?: string | null
  isArchived: boolean
  createdBy: string
  createdAt: string
  revisions: ProgramTemplateRevision[]
}

export interface ProgramTemplateTask {
  id: string
  templateId: string
  templateCode: string
  revisionId: string
  templateName: string
  version: string
  stage: ProgramTemplateApprovalStage
  state: ProgramTemplateRevisionState
  requiredChecklist: string[]
  createdAt: string
  rowVersion: number
}

export interface ProgramTemplateTypeOption {
  key: string
  name: string
  codePrefix: string
  checklistKind: ProgramTemplateChecklistKind
}

export interface ProgramTemplateOptionCatalog {
  categories: string[]
  vendors: string[]
  platforms: string[]
  types?: ProgramTemplateTypeOption[] | null
}

export interface ProgramTemplateParameterInput {
  direction: ProgramTemplateParameterDirection
  sortOrder: number
  name: string
  dataType: string
  defaultValue?: string | null
  unit?: string | null
  description?: string | null
}

export interface ProgramTemplateDraftInput {
  assetType: string
  name: string
  category: string
  description: string
  vendor: string
  platform: string
  softwareVersion: string
  applicableSeries: string
  tags: string[]
  changeNote: string
  parameters: ProgramTemplateParameterInput[]
}

export interface ValidationCheckGroup {
  id: string
  name: string
  categoryCount: number
  rowVersion: number
}

export interface ValidationCheckCategory {
  id: string
  name: string
  groupId?: string | null
  sortOrder: number
  isActive: boolean
  note?: string | null
  itemCount: number
  referenceCount: number
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export interface ValidationCheckItem {
  id: string
  categoryId: string
  content: string
  defaultInformationSource: string
  sortOrder: number
  isActive: boolean
  note?: string | null
  referenceCount: number
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export interface ValidationCheckCatalog {
  groups: ValidationCheckGroup[]
  categories: ValidationCheckCategory[]
  items: ValidationCheckItem[]
}

export interface ProjectValidationPlanItem {
  id: string
  sourceAdoptionId?: string | null
  catalogCategoryId?: string | null
  catalogItemId?: string | null
  categoryName: string
  validationContent: string
  validationStandard?: string | null
  informationSource?: string | null
  validationDate?: string | null
  result?: string | null
  reviewer?: string | null
  responsiblePerson?: string | null
  remark?: string | null
  sortOrder: number
}

export interface BomValidationRequirement {
  catalogItemId: string
  categoryName: string
  content: string
  informationSource: string
  materials: { materialId: string; materialCode: string; name: string }[]
}

export interface ProjectValidationPlan {
  bomRequirements?: BomValidationRequirement[]
  bomSyncPending?: boolean
  archivePending?: boolean
  id: string
  projectId: string
  revisionNumber: number
  state: 'Draft' | 'PendingApproval' | 'Effective' | 'Rejected' | 'Superseded' | number
  preparedBy?: string | null
  validationDate?: string | null
  items: ProjectValidationPlanItem[]
  approvalTasks: ValidationPlanApprovalTask[]
  attachments: ValidationPlanAttachment[]
  workflowCode?: string | null
  workflowVersion?: number | null
  submittedBy?: string | null
  submittedAt?: string | null
  effectiveBy?: string | null
  effectiveAt?: string | null
  createdBy: string
  createdAt: string
  updatedBy: string
  updatedAt: string
  rowVersion: number
}

export type ProjectValidationPlanSummary = Pick<ProjectValidationPlan,
  'id' | 'projectId' | 'revisionNumber' | 'state' | 'preparedBy' | 'validationDate' | 'approvalTasks' | 'attachments' | 'updatedAt' | 'rowVersion'> & {
  itemCount: number
}

export interface ValidationPlanApprovalTask {
  participants?: import('./approvalParticipants').ApprovalParticipants | null
  id: string
  planId: string
  stepOrder: number
  stage: ApprovalStage | number
  stepName: string
  assignee: string
  decision?: 'Approved' | 'Rejected' | number | null
  decisionBy?: string | null
  decisionComment?: string | null
  createdAt: string
  decidedAt?: string | null
}

export interface ValidationPlanAttachment {
  id: string
  planId: string
  kind: 'PlanDocument' | 'Evidence' | number
  originalFileName: string
  fileVersion: number
  storageRelativePath: string
  fileLength: number
  sha256: string
  uploadedBy: string
  uploadedAt: string
}

export interface ValidationPlanRecognitionCandidate {
  planItemId: string
  categoryName: string
  validationContent: string
  matchConfidence: number
  matchStatus: 'Matched' | 'Review' | 'Unmatched'
  recognizedResult?: string | null
  recognizedValidationDate?: string | null
  recognizedResponsiblePerson?: string | null
  recognizedRemark?: string | null
  sourceText: string
}

export interface ValidationPlanRecognitionDraft {
  planId: string
  attachmentId: string
  originalFileName: string
  recognizedAt: string
  ocrText: string
  candidates: ValidationPlanRecognitionCandidate[]
}

export interface ValidationPlanExecutionItem {
  id: string
  executionRecordId: string
  planItemId: string
  matchConfidence: number
  sourceText: string
  recognizedResult?: string | null
  recognizedValidationDate?: string | null
  recognizedResponsiblePerson?: string | null
  recognizedRemark?: string | null
  result?: string | null
  validationDate?: string | null
  responsiblePerson?: string | null
  remark?: string | null
}

export interface ValidationPlanExecutionRecord {
  id: string
  planId: string
  sourceAttachmentId: string
  sourceFileName: string
  ocrText: string
  items: ValidationPlanExecutionItem[]
  confirmedBy: string
  confirmedAt: string
}

export interface ConfirmValidationPlanExecutionInput {
  sourceAttachmentId: string
  ocrText: string
  items: Array<{
    planItemId: string
    matchConfidence: number
    sourceText: string
    recognizedResult?: string | null
    recognizedValidationDate?: string | null
    recognizedResponsiblePerson?: string | null
    recognizedRemark?: string | null
    result?: string | null
    validationDate?: string | null
    responsiblePerson?: string | null
    remark?: string | null
  }>
}

export interface ValidationPlanApprovalTaskSummary {
  initiatorName?: string | null
  assignedKind?: 'validation' | 'quality' | null
  qualityAcceptance?: boolean
  id: string
  planId: string
  projectId: string
  projectCode: string
  projectName: string
  revisionNumber: number
  stage: ApprovalStage | number
  stepName: string
  createdAt: string
}

export interface SaveValidationCheckCategoryInput {
  name: string
  groupId?: string | null
  sortOrder: number
  isActive: boolean
  note?: string | null
  expectedRowVersion?: number | null
}

export interface SaveValidationCheckItemInput {
  categoryId: string
  content: string
  defaultInformationSource?: string | null
  sortOrder: number
  isActive: boolean
  note?: string | null
  expectedRowVersion?: number | null
}

export interface SaveProjectValidationPlanInput {
  preparedBy?: string | null
  validationDate?: string | null
  items: Array<{
    id?: string | null
    catalogItemId?: string | null
    validationContent?: string | null
    validationStandard?: string | null
    informationSource?: string | null
    validationDate?: string | null
    result?: string | null
    reviewer?: string | null
    responsiblePerson?: string | null
    remark?: string | null
    sortOrder: number
  }>
  expectedRowVersion?: number | null
}

export interface AppendProjectValidationPlanItemsInput {
  items: SaveProjectValidationPlanInput['items']
  expectedRowVersion: number
}

export interface UpdateProjectValidationPlanStandardsInput {
  items: Array<{ itemId: string; validationStandard?: string | null }>
  expectedRowVersion: number
}

export interface MaterialCodeApprovalSnapshot {
  code: string
  version: number
  emergencyRoleCodes: string[]
  nodes: Array<{ id: string; order: number; name: string; stage: string | number; assignees: string[]; policy?: import('./approvalParticipants').ApprovalNodePolicy | null; noteHistory?: import('./approvalParticipants').ApprovalNoteRevision[];
    decision?: 'Approved' | 'Rejected' | number | null; decisionBy?: string | null; comment?: string | null; decidedAt?: string | null; isEmergencySubstitute: boolean }>
}
