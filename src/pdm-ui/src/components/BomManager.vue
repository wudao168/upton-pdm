<script setup lang="ts">
import { resolveBomSourceQuantity } from '../api'
import type { BomSourceQuantityDifference } from '../types'
import BomStructureToggle from './BomStructureToggle.vue'
import { drawingsForMaterial, indexReleaseDrawingReviews, releaseDrawingApprovalForMaterial } from '../drawingReviewLabels'
import { bomMaterialKey, readBomEntryOptions, saveBomEntryOptions } from '../bomEntryOptions'
import type { BomEntryOptions, BomTreatmentField } from '../bomEntryOptions'
import BomEntryOptionsEditor from './BomEntryOptionsEditor.vue'
import { previousReleaseBaseline, releaseQuantity } from '../frozenBomChanges'
import ColumnSettingsList from './ColumnSettingsList.vue'
import { orderColumns, useColumnSettings } from '../columnSettings'
import { buildBomConfigurationGroups, type ConfigurationRow } from '../bomConfigurationGroups'
import { releaseLockHint, useBomReleaseLocks } from '../composables/useBomReleaseLocks'
import { recoverRelationAllocations } from '../materialRelationDrafts'
import BomSetConfigurations from './BomSetConfigurations.vue'
import type { BomSetConfigurationSheet, BomSetConfigurationInput, BomSetRequest, BomSetPreview, BomSetPreviewRow } from '../bomSetConfigurations'
import { bomQuantityColumns, bomQuantityText, bomReleaseProgress, hasReviewQuantity, indexBomQuantities, type BomQuantities } from '../bomQuantities'
import BomQuantitySummary from './BomQuantitySummary.vue'
import BomQuantityReferenceCell from './BomQuantityReferenceCell.vue'
import { previewBomConfigurationQuantity, requestJson } from '../api'
import type { BomConfigurationQuantityChange, BomPlannedOutsideRelease, BomQuantityDifference } from '../types'
import SearchField from './SearchField.vue'
import PersonName from './PersonName.vue'
import { useUserDisplayName } from '../userDisplay'
import ObjectInspector from './ObjectInspector.vue'
import BomFieldIssueTooltip from './BomFieldIssueTooltip.vue'
import { canAccessBomRows, canPerformElectricalReleaseAction, canPerformProjectOperation, projectCenterPermissions, useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, download: projectDownload, export: projectExport, canViewTab, generalReleases, electricalReleases, electricalDrawingReleases } = useProjectCenterAccess()
import { vQuantity } from '../quantityInput'
import { bomRevisionLabel, packageRevisionLabel, drawingRevisionHint } from '../drawingRevision'
import { readTablePreference, tablePreferenceVersion, writeTablePreference } from '../plmTablePreferences'
import { materialStockPlan, materialStockTooltip } from '../materialStockPlans'
import RawDrawerPanel from './RawDrawerPanel.vue'
import PanelActions from './PanelActions.vue'
import MoreActions from './MoreActions.vue'

import { createClientUuid } from '../clientId'
import { matchApprovedMaterials, listProductionDrawings, readProductionDrawingPreview, queryU9Material } from '../api'
import PdfDrawingViewer from './PdfDrawingViewer.vue'
import BomBrandEditor from './BomBrandEditor.vue'
import { minimumWindowedRows, useTableRowWindow } from '../composables/useTableRowWindow'
import BomFilesDialog from './BomFilesDialog.vue'
import BomMaterialCopyDialog from './BomMaterialCopyDialog.vue'
import { copyKey, isMaterialCopy, productionDrawingForRow } from '../materialCopy'
import { bomFilesLabel } from '../bomFiles'
import type { BomFileReference } from '../bomFiles'
import BomReleaseComparison from './BomReleaseComparison.vue'
import { compareSnapshotTime, releaseComparisonSnapshots, snapshotScopeLabel } from '../bomReleaseComparison'
import { bomRemovalHistory } from '../bomRemovalHistory'
import type { ComponentBomMatch } from '../previewComponent'
import BomInventoryRecommendations from './BomInventoryRecommendations.vue'
import { inventoryBomSignature } from '../bomInventoryRecommendations'
import type { InventoryBomRow } from '../bomInventoryRecommendations'
import { clearGlobalStatus, ElMessage } from '../statusMessage'
import { recordClientDiagnostic } from '../clientDiagnostics'
import { userErrorMessage } from '../userErrorMessage'
import { ElDropdown, ElDropdownItem, ElDropdownMenu, ElMessageBox, ElPopover } from 'element-plus'
import { ChevronDown } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowReactive, shallowRef, watch } from 'vue'
import type { ComputedRef } from 'vue'
import { type BomWorkingRows, applyForBomMaterialCodes, applyMaterialRelations, downloadDocumentPreviewFile, expandEngineeringKit, getMaterialRelationCompleteness, linkBomMaterial, linkBomMaterials, listCadPropertyWritebackVersions, listDocumentVersions, listDrawingReviewCandidates, listEngineeringKits, listMaterialPage, previewBomSourceReclassification, reclassifyBomItemsFromSource, resolveBomMaterialCodes, validateBomMaterialCodes, withdrawMaterialCodeApplication } from '../api'
import type { CadPropertyWritebackVersion, DocumentVersionSummary } from '../types'
import type { EngineeringKitExpansion } from '../types'
import type { BatchUpdateBomItemsInput, BomClassification, BomEmptyDeclaration, BomGenerationResult, BomItem, BomKind, BomSourceReclassificationPreview, BomValidationField, BomValidationRules, BomVersion, CreateReleasePackageInput, DocumentModelDrawingRelation, DocumentNode, DrawingReviewCandidate, DrawingReviewPackage, EngineeringKit, FormalSupplementPolicies, ManagedDocument, ManufacturingBomBaseline, MaterialCodeResolution, MaterialRelationCompleteness, MaterialRelationGroupCheck, PdmMaterial, ProjectSummary, ReleasePackageAction, ReleasePackageSummary, ReleaseScope, UpdateReleasePackageDraftInput } from '../types'
import { u9UnitName, u9UnitOptions, requiresWholeQuantity } from '../u9Units'
import { hasHistoricalBaseline, historicalRestriction, historicalRestrictionMessage, isUnpublishedHistoricalRecord } from '../historicalBomRestrictions'
import HistoricalBomDetails from './HistoricalBomDetails.vue'
import BomImportPreview from './BomImportPreview.vue'
import BomHierarchyOverview from './BomHierarchyOverview.vue'
import BomClassificationCheck from './BomClassificationCheck.vue'
import { categoryLabel, mechanicalCategoryHints, mechanicalCategoryLabels, type MechanicalCategory } from '../mechanicalBomCategories'
import ReleaseCenter from './ReleaseCenter.vue'
import OutsidePurchaseEditor from './OutsidePurchaseEditor.vue'
import { outsidePurchaseKinds, canEditOutsidePurchase, incompleteOutsidePurchase, outsideReasons } from '../outsidePurchase'
import ReleaseSurface from './ReleaseSurface.vue'
import ReleasePackageHistory from './ReleasePackageHistory.vue'
import ElectricalDrawingReleasePanel from './ElectricalDrawingReleasePanel.vue'
import ReleaseOverview from './ReleaseOverview.vue'
import { canFinalizePackage } from '../useBomFinalizations'
import ProjectReleaseChangeOverview from './ProjectReleaseChangeOverview.vue'

type BomView = 'Overview' | 'Source' | 'WearPart' | 'Release' | BomKind
type BomDisplayMode = 'Summary' | 'Structure'
type BomKindFilter = 'All' | BomClassification
type BomComparisonFilter = 'All' | 'Released' | 'Added' | 'VersionUpdated' | 'PropertyUpdated' | 'Modified' | 'Removed'
type BomComparisonStatus = Exclude<BomComparisonFilter, 'All' | 'Removed'> | 'Confirmed'
type EditableBomField = 'kind' | 'drawingNumber' | 'name' | 'specification' | 'remark' | 'brand' | 'material' | 'surfaceTreatment' | 'heatTreatment' | 'quantity'
type EditableBomRow = ConfigurationRow & { _clientKey?: string; _quickEntry?: boolean; _kitReferenceIds?: string[]; _sourceItemIds?: string[]; _sourceKinds?: BomClassification[]; _sourceTypes?: NonNullable<BomItem['source']>[] }
type BomRowEntry = { row: EditableBomRow; index: number; depth: number; hasChildren: boolean; expanded: boolean; structureKey: string; kitGroup?: boolean; relationGroup?: boolean; childCount?: number }
type RelationAllocationDraft = { id: string; name: string; quantity: number }
type PendingMaterialLink = { kind: BomKind; materialId: string; materialCode: string; sequence: number; clientKey: string; itemIds?: string[] }
type MaterialMatchResult = { candidates: PdmMaterial[]; duplicateDetected: boolean }
type BomComparisonChange = { field: string; label: string; previous: string; current: string }
type BomComparisonEntry = { status: BomComparisonStatus; current: EditableBomRow; previous?: BomItem; changes: BomComparisonChange[] }
type BomIssueBasis = 'source' | 'drawingName' | 'materialMaster' | 'unknown'
type BomIssueComparison = { field: string; basis: BomIssueBasis; basisLabel: string; sourceLabel: string; source: string; currentLabel: string; current: string }
type ReconciliationChangeType = 'Added' | 'Quantity' | 'Attribute' | 'Classification' | 'Manual' | 'Removed'
type ReconciliationDetail = { key: string; groupKey: string; type: ReconciliationChangeType; item: string; field: string; current: string; source: string; proposed: string; action: string; instances: number }
type SummaryParentAssembly = Pick<DocumentNode, 'id' | 'drawingNumber' | 'name'>
type BomDrawingLink = { kind: '2D' | '3D'; document: ManagedDocument }
type BomDrawingSlot = { kind: '2D' | '3D'; title: string; document?: ManagedDocument; released?: boolean }
type DrawingApprovalStatus = { label: string; title: string; tone: 'neutral' | 'warning' | 'success' | 'danger' }
type BomColumnKey = 'kind' | 'wearPart' | 'impact' | 'unit' | 'drawingNumber' | 'name' | 'parentDrawingNumber' | 'specification' | 'remark' | 'brand' | 'material' | 'surfaceTreatment' | 'heatTreatment' | 'weight' | 'quantity' | 'quantityReference' | 'drawing' | 'revision' | 'issue' | 'dataStatus' | 'attachments' | keyof BomQuantities | 'pendingQuantity'
type ConfigurableBomView = 'Standard' | 'NonStandard' | 'Electrical' | 'WearPart'
type BomColumnDefinition = { key: BomColumnKey; label: string; quantityField?: keyof BomQuantities }
const quantityColumns: BomColumnDefinition[] = bomQuantityColumns.map(({ key, label }) => ({
  key: key === 'quantity' ? 'pendingQuantity' : key, quantityField: key, label,
}))

const quantityReferenceLabel = '累计已发  单套总/源'
const bomColumnDefinitions: BomColumnDefinition[] = [
  { key: 'kind', label: '物料分类' }, { key: 'wearPart', label: '易损件' }, { key: 'impact', label: '关键' }, { key: 'unit', label: '单位' },
  { key: 'drawingNumber', label: '物料编码' }, { key: 'name', label: '物料名称' }, { key: 'parentDrawingNumber', label: '上级物料编码' }, { key: 'specification', label: '型号' }, { key: 'revision', label: '发布版本' },
  { key: 'remark', label: '备注信息' }, { key: 'brand', label: '品牌' }, { key: 'material', label: '材质' }, { key: 'surfaceTreatment', label: '表面处理' }, { key: 'heatTreatment', label: '热处理' },
  { key: 'weight', label: '重量' }, { key: 'quantity', label: '数量' }, { key: 'quantityReference', label: quantityReferenceLabel }, ...quantityColumns, { key: 'attachments', label: '图纸附件' }, { key: 'drawing', label: '图纸' },
  { key: 'issue', label: '状态' }, { key: 'dataStatus', label: '资料状态' },
]

const props = withDefaults(defineProps<{
  active?: boolean
  releasePageActive?: boolean
  sourceDataLoaded?: boolean
  sourceDataError?: string
  sourceData?: BomItem[]
  standard: BomItem[]
  nonStandard: BomItem[]
  unclassified?: BomItem[]
  electrical: BomItem[]
  referenceRoot?: DocumentNode
  documents?: ManagedDocument[]
  documentRelations?: DocumentModelDrawingRelation[]
  drawingReviewCandidates?: DrawingReviewCandidate[]
  drawingReviews?: DrawingReviewPackage[]
  validationRules?: BomValidationRules
  releaseChangeReasonTypes?: string[]
  changeReasonLabels?: Record<string, string>
  formalSupplementPolicies?: FormalSupplementPolicies
  declarations: BomEmptyDeclaration[]
  versions?: BomVersion[]
  baselines?: ManufacturingBomBaseline[]
  pending: boolean
  editable?: boolean
  token?: string
  projectId?: string
  project?: ProjectSummary
  projects?: ProjectSummary[]
  releasePackages?: ReleasePackageSummary[]
  username?: string
  uploadProgress?: number
  operationError?: string
  bomSaveRetryable?: boolean
  canManageRelease?: boolean
  canAddSpareParts?: boolean
  canUseMaterialMaster?: boolean
  canManageMechanicalRelease?: boolean
  canDecideApproval?: boolean
  canEmergencyDecide?: boolean
  requestedReleasePackageId?: string
  approvalTasks?: import('../types').MyApprovalTask[]
  pendingMaterials?: import('../unreleasedMaterials').ProjectMaterials
  pendingFilterRequest?: { projectId: string; kind: string; key?: string }
  onPendingDetails?: () => void
  requestedBomKind?: BomView
  requestedComponentBom?: { projectId: string; matches: ComponentBomMatch[] }
  previewReconciliation?: () => Promise<BomGenerationResult>
}>(), {
  editable: false,
  active: true,
  releasePageActive: false,
  sourceDataLoaded: true,
  sourceData: () => [],
  unclassified: () => [],
  documents: () => [],
  documentRelations: () => [],
  drawingReviewCandidates: () => [],
  drawingReviews: () => [],
  versions: () => [],
  baselines: () => [],
  token: '',
  projectId: '',
  projects: () => [],
  releasePackages: () => [],
  username: '',
  uploadProgress: 0,
  operationError: '',
  canManageRelease: false,
  canManageMechanicalRelease: false,
  canDecideApproval: false,
  canEmergencyDecide: false,
  requestedReleasePackageId: '',
  validationRules: () => ({
    standard: ['drawingNumber', 'name', 'unit', 'specification', 'quantity', 'revision'],
    nonStandard: ['name', 'unit', 'material', 'quantity', 'revision'],
    electrical: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'],
  }),
  releaseChangeReasonTypes: () => ['正式补充', '物料问题 / 交期不满足', '物料问题 / 物料下单晚', '物料问题 / 买错物料', '物料问题 / 物料漏买', '图纸问题 / 图纸漏下', '图纸问题 / 图纸错误', '设计问题 / 设计变更', '设计问题 / 设计错误', '客户原因 / 客户需求变更', '客户原因 / 客户信息输入错误', '客户原因 / 客户未及时确认', '客户原因 / 客户未及时提供产品', '其他'],
  formalSupplementPolicies: () => ({ standard: { maximumCount: 2, validDays: null }, electrical: { maximumCount: 2, validDays: null } }),
})
const emit = defineEmits<{
  setConfigurationsSaved: []
  componentBomHandled: []
  releaseReviewDocuments: [releasePackageId: string, documentId?: string]
  electricalTaskDone: [message?: string]
  viewPublishedDrawings: [drawings: import('../types').PublishedElectricalDrawings]
  releasePreviewAttention: [projectId: string, hasIssue: boolean]
  save: [kind: BomKind, items: BomItem[], editBase?: string]
  saveMultiplier: [kind: BomKind, multiplier: number, expectedMultiplier: number]
  import: [kind: BomKind, file: File, confirmation: import('../api').BomImportConfirmation]
  export: [kind: BomKind]
  exportWearParts: [includeDrawings: boolean]
  generate: [discardUnsavedChanges: boolean]
  resolve: [itemId: string, action: 'classify' | 'retain' | 'remove' | 'merge-source', targetKind?: BomKind]
  batchRetain: [itemIds: string[]]
  batchUpdate: [input: BatchUpdateBomItemsInput]
  batchDelete: [itemIds: string[], reason: string]
  batchRestore: [itemIds: string[], mode: 'Original' | 'AsManual']
  batchPermanentlyDeleteManual: [itemIds: string[]]
  releaseExclusion: [itemIds: string[], excluded: boolean, reason: string]
  releaseConfirmation: [tokens: Record<string, string>, confirmed: boolean, reason: string]
  restoreSource: [itemIds: string[]]
  outsideSaved: [release: ReleasePackageSummary]
  releaseCreate: [input: CreateReleasePackageInput]
  releaseUpdateDraft: [releasePackageId: string, input: UpdateReleasePackageDraftInput]
  releaseDeleteDraft: [releasePackageId: string]
  releaseUpload: [releasePackageId: string, file: File]
  releaseSubmit: [releasePackageId: string]
  releaseWithdraw: [releasePackageId: string]
  releaseRetryU9: [releasePackageId: string]
  releaseRetryPreview: [releasePackageId: string]
  releaseDecide: [taskId: string, decision: 'Approved' | 'Rejected', comment: string, businessNote?: string]
  releaseTransfer: [taskId: string, targetUsername: string, comment: string]
  releaseEmergencyDecide: [taskId: string, decision: 'Approved' | 'Rejected', reason: string]
  releaseRequestHandled: []
  openBom: [projectId: string, kind: Exclude<BomKind, 'Unclassified'>]
  kindChange: [kind: BomView]
  bomRequestHandled: []
  materialCodeChanged: []
  materialRelationsApplied: []
  dirtyChange: [dirty: boolean]
}>()
const panelActive = computed(() => props.active || props.releasePageActive)
const kind = ref<BomView>('Source')
const bomPermissions = computed(() => props.project ? projectCenterPermissions(props.project, []) : [])
const mechanicalVisible = computed(() => canAccessBomRows(bomPermissions.value, 'Standard'))
const canCheckClassification = computed(() => mechanicalVisible.value && props.project?.canReadContent !== false
  && canPerformProjectOperation(bomPermissions.value, 'view'))
const electricalVisible = computed(() => canAccessBomRows(bomPermissions.value, 'Electrical'))
function canViewBom(view: BomView) {
  if (view === 'Overview' || view === 'Release') return true
  if (view === 'WearPart') return mechanicalVisible.value || electricalVisible.value
  return view === 'Electrical' ? electricalVisible.value : mechanicalVisible.value
}
function canExportKind(view: BomView) {
  if (!projectExport.value) return false
  if (view === 'WearPart') return canAccessBomRows(bomPermissions.value, 'Standard', 'export')
    || canAccessBomRows(bomPermissions.value, 'Electrical', 'export')
  return (view === 'Standard' || view === 'NonStandard' || view === 'Electrical') && canAccessBomRows(bomPermissions.value, view, 'export')
}
const supportsMaterialCodes = computed(() => kind.value === 'Standard' || kind.value === 'Electrical')
const releaseLabels = { Standard:'标准件', NonStandard:'非标件', Electrical:'电气件', Drawing:'电气图纸', Outside:'计划外购买记录' } as const
type ReleaseCategory = keyof typeof releaseLabels
const releaseCategory = ref<ReleaseCategory>('Standard')
const releaseDrawerOpen = ref(false)
type SetBatch = { request: BomSetRequest; preview: BomSetPreview; name: string }
const setBatch = ref<SetBatch>()
const setSheet = ref<BomSetConfigurationSheet>()
const setMode = ref<'edit' | 'release'>('release')
const setPreview = ref<BomSetPreview>()
const setError = ref('')
const setPending = ref(false)
let setOperation = 0
function closeSetSheet() {
  ++setOperation
  setSheet.value = undefined
  setPreview.value = undefined
  setError.value = ''
  setPending.value = false
}
watch([() => props.projectId, () => props.token, panelActive, kind], closeSetSheet)
async function runSetAction<T>(path: string, input: object | undefined, done: (result: T) => void) {
  if (setPending.value || !usesMergedBomStatus()) return
  if (hasStagedEdits.value) { ElMessage.warning('请先保存 BOM 再维护配置或按套发布。'); return }
  const operation = ++setOperation
  setPending.value = true
  setError.value = ''
  try {
    const result = await requestJson<T>('/api/projects/' + props.projectId + '/boms/' + kind.value + '/' + path,
      input ? { method: path === 'set-configurations' ? 'PUT' : 'POST', body: JSON.stringify(input) } : {}, props.token)
    if (operation === setOperation) done(result)
  } catch (error) {
    if (operation !== setOperation) return
    setError.value = userErrorMessage(error instanceof Error ? error.message : '单套配置操作未完成，请刷新后重试。')
    if (!input) {
      ElMessage.error(setError.value)
      closeSetSheet()
    }
  } finally {
    if (operation === setOperation) setPending.value = false
  }
}
function switchSetMode(mode: 'edit' | 'release') {
  setMode.value = mode
  setPreview.value = undefined
  setError.value = ''
  lockMultiplierEdit()
}
function openSetSheet() {
  if (selectedVersion.value || props.pending || setPending.value) return
  switchSetMode('release')
  return runSetAction<BomSetConfigurationSheet>('set-configurations', undefined, sheet => { setSheet.value = sheet })
}
function saveSetSheet(input: BomSetConfigurationInput) {
  if (setMode.value !== 'edit' || !canEditCurrentView.value || multiplierLocked.value || props.pending) return
  return runSetAction<BomSetConfigurationSheet>('set-configurations', input, sheet => {
    setSheet.value = sheet
    switchSetMode('release')
    refreshQuantities()
    emit('setConfigurationsSaved')
    ElMessage.success('单套配置已保存')
  })
}
function previewBatch(request: BomSetRequest) {
  if (setMode.value !== 'release' || !canManageReleaseAction('create') || props.pending) return
  setPreview.value = undefined
  return runSetAction<BomSetPreview>('set-release-preview', request, preview => { setPreview.value = preview })
}
function prepareSetRelease(request: BomSetRequest) {
  if (setMode.value !== 'release' || !canManageReleaseAction('create') || props.pending) return
  const preview = setPreview.value
  const config = setSheet.value?.configurations.find(row => row.id === request.configurationId)
  if (!config || !preview || preview.previewKey !== request.previewKey || setPending.value || preview.rows.some(hasReviewQuantity)) return
  closeSetSheet()
  void openReleaseDrawer('', { request, preview, name: config.name })
}
const drawingRevision = ref(0)
const drawingSelection = ref('latest')
const drawingSelectionEpoch = ref(0)
const outsideMode = computed(() => releaseCategory.value === 'Outside')
const releaseKind = computed<BomView>(() => {
  if (!releaseDrawerOpen.value) return kind.value
  const category = releaseCategory.value
  return category === 'Outside' || category === 'Drawing' ? 'Release' : category
})
const releaseTitle = computed(() => outsideMode.value || newOutsidePurchaseOpen.value ? '计划外购买' : releaseKind.value === 'NonStandard' ? '非标件BOM与图纸发布'
  : releaseCategory.value === 'Drawing' ? '电气图纸审批发布' : releaseLabels[releaseCategory.value] + 'BOM审批发布')
function canManageReleaseInView(view: BomView) {
  if (view === 'Electrical') return props.canManageRelease && canAccessBomRows(bomPermissions.value, 'Electrical', 'update')
  return view === 'Standard' || view === 'NonStandard' ? props.canManageMechanicalRelease : props.canManageRelease
}
const canManageCurrentRelease = computed(() => projectWritable.value && canManageReleaseInView(releaseKind.value))
function canManageReleaseAction(action: ReleasePackageAction) {
  return canManageReleaseInKind(releaseKind.value, action)
}
function canManageReleaseInKind(view: BomView, action: ReleasePackageAction) {
  if (!projectWritable.value) return false
  if (action === 'create' && !canViewBom(view)) return false
  if (view === 'Electrical' && canPerformElectricalReleaseAction(bomPermissions.value, action)) return true
  return canManageReleaseInView(view)
    && (props.project?.permissionSchemaVersion !== 2 || props.project.effectiveProjectPermissions?.includes(`release.${action}`) === true)
}
const releaseActionAccess = computed(() => {
  const view = releaseKind.value
  return (action: ReleasePackageAction) => canManageReleaseInKind(view, action)
})
const currentDrawingReviewCandidates = ref<DrawingReviewCandidate[]>([])
let drawingReviewRequest = 0
watch(() => props.drawingReviewCandidates, candidates => { currentDrawingReviewCandidates.value = [...candidates] }, { immediate: true })
async function refreshCurrentDrawingReviewCandidates() {
  const projectId = props.projectId
  const token = props.token
  const request = ++drawingReviewRequest
  if (!projectId || !token) return
  try {
    const candidates = await listDrawingReviewCandidates(projectId, token)
    if (request === drawingReviewRequest && projectId === props.projectId && token === props.token)
      currentDrawingReviewCandidates.value = candidates
  } catch {
    // Keep the last known status; release submission still has a server-side drawing-review gate.
  }
}
watch([() => props.projectId, () => props.token, () => props.nonStandard], ([projectId, token], previous) => {
  const contextChanged = projectId !== previous?.[0] || token !== previous?.[1]
  if (contextChanged && previous?.[0]) currentDrawingReviewCandidates.value = []
  if (contextChanged || kind.value === 'NonStandard') void refreshCurrentDrawingReviewCandidates()
}, { immediate: true })
// 属性回写产生的版本只写入属性、零件几何未变，对比发布时据此把它与真实修改区分开。
const propertyWritebackVersions = ref<CadPropertyWritebackVersion[]>([])
const propertyWritebackRevisions = computed(() => new Set(propertyWritebackVersions.value
  .map(item => `${item.documentId}|${item.revision}`.toLocaleLowerCase())))
async function refreshPropertyWritebackVersions() {
  const projectId = props.projectId
  const token = props.token
  if (!projectId || !token) return
  try {
    propertyWritebackVersions.value = await listCadPropertyWritebackVersions(projectId, token)
  } catch {
    propertyWritebackVersions.value = []
  }
}
watch([() => props.projectId, () => props.token], () => { void refreshPropertyWritebackVersions() }, { immediate: true })
watch(kind, value => {
  clearGlobalStatus()
  if (value === 'NonStandard') void refreshCurrentDrawingReviewCandidates()
}, { flush: 'sync' })
const displayMode = ref<BomDisplayMode>('Summary')
const exportDialogOpen = ref(false)
const includeWearPartDrawings = ref(true)
const expandedStructurePaths = ref(new Set<string>())
const selectedVersionId = ref('current')
const selectedFileRow = ref<BomItem | null>(null)
const fileOverrides = ref<Record<string, BomFileReference[]>>({})
function standardFileLabel(row: BomItem) {
  return bomFilesLabel(selectedVersionId.value === 'current' && fileOverrides.value[row.drawingNumber]
    ? { ...row, files: fileOverrides.value[row.drawingNumber] } : row)
}
function standardFileTitle(row: EditableBomRow) {
  if (row._previewNew) return '请先保存BOM后再查看或维护附件'
  if (!row.drawingNumber?.trim()) return '请先完成料号核对后再维护附件'
  const files = selectedVersionId.value === 'current' ? fileOverrides.value[row.drawingNumber] ?? row.files : row.files
  return (files?.length ? `共${files.length}个附件：${files.map(file => file.fileName).join('、')}。` : '') + '点击查看图纸附件列表'
}
function bomFilesChanged(files: BomFileReference[]) {
  if (selectedFileRow.value) fileOverrides.value[selectedFileRow.value.drawingNumber] = files
}
watch(() => props.projectId, () => { selectedFileRow.value = null; fileOverrides.value = {} })
watch(() => props.standard, () => { fileOverrides.value = {} })
watch(selectedVersionId, () => { selectedFileRow.value = null })
const selectedComparisonIds = ref<string[]>([])
const appliedComparisonIds = ref<string[]>([])
const releasePickerOpen = ref(false)
const publishedComparisonSnapshots = computed(() => kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical'
  ? releaseComparisonSnapshots(kind.value, props.versions, props.releasePackages) : [])
const comparisonPickerOptions = computed(() => publishedComparisonSnapshots.value.slice().sort((a, b) => compareSnapshotTime(b, a)))
const appliedComparisonSnapshots = computed(() => publishedComparisonSnapshots.value.filter(item => appliedComparisonIds.value.includes(item.id)))
const releaseComparisonActive = computed(() => appliedComparisonSnapshots.value.length > 0)
function applyComparisonChoices() {
  if (!selectedComparisonIds.value.length) return
  appliedComparisonIds.value = [...selectedComparisonIds.value]
  releasePickerOpen.value = false
}
function closeReleaseComparison() {
  appliedComparisonIds.value = []
  releasePickerOpen.value = false
}
function selectSingleVersion() {
  versionSelectionTouched.value = true
  closeReleaseComparison()
}
watch(() => publishedComparisonSnapshots.value.map(item => item.id), ids => {
  selectedComparisonIds.value = selectedComparisonIds.value.filter(id => ids.includes(id))
  appliedComparisonIds.value = appliedComparisonIds.value.filter(id => ids.includes(id))
})
const versionSelectionTouched = ref(false)
const selectedBaselineId = ref('')
const releaseInfoOpen = ref(false)
const releaseInfoTrigger = ref<HTMLButtonElement>()
const comparisonOpen = ref(false)
const comparisonFilter = ref<BomComparisonFilter>('All')
const removedScope = ref<'Current' | 'History'>('Current')
const removalHistory = computed(() => kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical'
  ? bomRemovalHistory(kind.value, props.versions, props.releasePackages) : [])
const removalHistoryByKey = computed(() => new Map(removalHistory.value.map(entry => [entry.key, entry])))
const issueDetailRow = ref<EditableBomRow | null>(null)
const issueMasterFillUndo = shallowRef<{
  comparisons: BomIssueComparison[]
  values: (readonly [MasterFillField | 'name', string])[]
  targets: { row: EditableBomRow; before: Partial<Pick<EditableBomRow, MasterFillField | 'name'>> }[]
  editKeys: Set<string>
} | null>(null)
const fieldTooltip = ref<InstanceType<typeof BomFieldIssueTooltip> | null>(null)
const rows = ref<EditableBomRow[]>([])
const fileInput = ref<HTMLInputElement>()
const inspection = ref<EditableBomRow>(), inspectionOpen = ref(false)
const inspectionFields = computed(() => inspection.value ? ['drawingNumber','name','specification','brand','material','quantity','remark'].map((key, index) => ({ label: ['料号','名称','型号','品牌','材质','数量','备注'][index]!, value: String(inspection.value![key as keyof EditableBomRow] ?? '—') })) : [])
function inspectBomRow(row: EditableBomRow) { inspection.value = row; inspectionOpen.value = true }
watch([() => props.projectId, kind, selectedVersionId], () => { inspectionOpen.value = false; inspection.value = undefined })
const selectedIds = ref<string[]>([])
const batchOpen = ref(false)
const reclassifyPreviewOpen = ref(false)
const reclassifyPending = ref(false)
const classificationDisabled = computed(() => props.pending || reclassifyPending.value || !selectedIds.value.length)
const reclassifyPreview = ref<BomSourceReclassificationPreview | null>(null)
const reclassifyItemIds = ref<string[]>([])
let reclassifyStillValid: (() => boolean) | undefined
const recycleBinOpen = ref(false)
const recycleBinSelectedIds = ref<string[]>([])
const batchValidation = ref('')
const editingCell = ref<{ itemId: string; field: EditableBomField; initialValue: string | number | BomClassification } | null>(null)
// The input owns keystrokes; only opening/committing an edit should render the BOM table.
let inlineValue: string | number | BomClassification = ''
const entryOptions = ref<BomEntryOptions>()
const canManageEntryOptions = ref(false)
const entryOptionsOpen = ref(false)
const entryOptionsSaving = ref(false)
const entryOptionsError = ref('')
const materialRules = computed(() => new Map(entryOptions.value?.materialRules?.map(rule => [bomMaterialKey(rule.material), rule])))
const materialNotes = computed(() => new Map([...materialRules.value].map(([name, rule]) => [name, rule.note])))
function treatmentOptions(field: BomTreatmentField, material?: string): readonly string[] {
  const preferred = materialRules.value.get(bomMaterialKey(material))?.[field]
  return preferred?.length ? preferred : (entryOptions.value?.[field] ?? [])
}

watch([() => props.projectId, () => props.token, kind], async ([projectId, token, view], _, onCleanup) => {
  entryOptions.value = undefined
  canManageEntryOptions.value = false
  entryOptionsOpen.value = false
  if (!projectId || !token || view !== 'NonStandard') return

  let active = true
  onCleanup(() => { active = false })
  try {
    const result = await readBomEntryOptions(projectId, token)
    if (!active) return
    entryOptions.value = result.options
    canManageEntryOptions.value = result.canManage
  } catch (error) {
    if (active) console.warn('BOM属性候选项读取失败', error)
  }
}, { immediate: true })

function openEntryOptions() {
  if (!entryOptions.value || !canManageEntryOptions.value) return
  entryOptionsError.value = ''
  entryOptionsOpen.value = true
}

async function saveEntryOptions(options: BomEntryOptions) {
  const { projectId, token } = props
  if (!projectId || !token || !canManageEntryOptions.value || entryOptionsSaving.value) return
  entryOptionsSaving.value = true
  entryOptionsError.value = ''
  try {
    const saved = await saveBomEntryOptions(projectId, token, options)
    if (projectId !== props.projectId || token !== props.token || kind.value !== 'NonStandard') return
    entryOptions.value = saved
    entryOptionsOpen.value = false
    ElMessage.success('BOM属性候选项已保存')
  } catch (error) {
    if (projectId === props.projectId && token === props.token && entryOptionsOpen.value)
      entryOptionsError.value = error instanceof Error && /[\u3400-\u9fff]/.test(error.message)
        ? error.message : 'BOM属性候选项保存失败，请重试。'
  } finally {
    entryOptionsSaving.value = false
  }
}

type InlineMaterialMatch = {
  status: 'pending' | 'duplicate' | 'failed'
  field: MaterialLookupField
  value: string
  snapshot: BomItem
  candidates: PdmMaterial[]
}
const inlineMaterialMatches = shallowReactive(new Map<string, InlineMaterialMatch>())
const matchedDraftSignatures = shallowReactive(new WeakMap<BomItem, string>())
let draftMaterialLookups = new WeakMap<BomItem, { key: string; pending: boolean }>()
const materialMatchRequests = new Map<string, Promise<MaterialMatchResult>>()
const draftKitRequests = new Map<BomItem, { field: 'drawingNumber' | 'specification'; value: string; quantity: number }>()
const draftKitModels = new WeakMap<BomItem, string>()
let kitReferenceDraft: { row: BomItem; isCurrent: () => boolean } | undefined
const stagedEditKeys = ref(new Set<string>())
const reorderedIds = ref<string[]>([])
const configurationQuantityChanges = ref<Record<string, BomConfigurationQuantityChange>>({})
const configurationQuantityPreview = ref<BomItem[] | null>(null)
const configurationQuantityEditing = ref<{key:string;value:number|string;row:EditableBomRow}|null>(null)
const configurationQuantityConfirmation = ref<{changes:BomQuantityDifference[];name:string;before:number;after:number}|null>(null)
let configurationQuantityResolver: ((confirmed:boolean)=>void)|null = null
let configurationQuantityRequest = 0
const searchQuery = ref('')
const kindFilter = ref<BomKindFilter>('All')
const assemblyScope = ref('')
const independentAssemblies = computed(() => {
  const root = props.referenceRoot
  if (!root) return []
  return (root.documentId ? [root] : root.children).filter(node => !!node.documentId && node.kind !== 'Drawing')
})
watch(independentAssemblies, roots => {
  if (assemblyScope.value && !roots.some(root => root.documentId === assemblyScope.value)) assemblyScope.value = ''
})
const brandFilter = ref('')
const materialFilter = ref('')
const showPendingOnly = ref(false)
const exceptionFilter = ref('')
const showExceptionsOnly = computed(() => !!exceptionFilter.value)
const bomPage = ref(1)
const pendingFilter = ref('')
const currentPending = computed(() => props.pendingMaterials?.rows.filter(row => row.kind === kind.value) ?? [])
const pendingIds = computed(() => new Set(currentPending.value.filter(row => pendingFilter.value === '*' || row.key === pendingFilter.value).flatMap(row => row.itemIds)))
function togglePending() {
  const enabled = !!pendingFilter.value
  clearFilters()
  if (!enabled) pendingFilter.value = '*'
  bomPage.value = 1
}
const bomPageSize = ref(50)
const pendingInventoryReferences = new Map<string, { itemIds: string[]; sequence: number; material: PdmMaterial }>()
let inventoryReferenceLinking = false
async function completePendingInventoryReferences() {
  if (inventoryReferenceLinking || !props.projectId || !props.token || !pendingInventoryReferences.size) return
  const projectId = props.projectId, token = props.token
  inventoryReferenceLinking = true
  try {
    for (const [key, pending] of pendingInventoryReferences) {
      if (projectId !== props.projectId) break
      const target = rows.value.find(row => pending.itemIds.length
        ? operationItemIds(row).some(id => pending.itemIds.includes(id))
        : row.sequence === pending.sequence)
      if (!target || target.drawingNumber !== pending.material.materialCode
        || target.specification !== (pending.material.specification ?? '')) continue
      const ids = operationItemIds(target)
      if (!ids.length) continue
      await linkBomMaterials(projectId, ids, pending.material.id, token)
      if (pendingInventoryReferences.get(key) === pending) pendingInventoryReferences.delete(key)
    }
  } catch (error) {
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : 'BOM已保存，但料品引用更新失败，请重新保存BOM后重试。'))
  } finally { inventoryReferenceLinking = false }
}
const inventoryRecommendationsOpen = ref(false)
const inventoryRecommendationInitialKey = ref('')
const inventoryRecommendationCounts = ref<Record<string, { signature: string; count: number }>>({})
const inventoryRecommendationRows = ref<InventoryBomRow[]>([])
function openInventoryRecommendations(initialRow?: EditableBomRow) {
  if (!canEditCurrentView.value || !supportsMaterialCodes.value || props.pending || !props.token || !props.projectId) return
  inventoryRecommendationRows.value = rows.value.filter(row => !row._quickEntry && !row.manuallyExcluded && !row.pendingRemoval)
    .map(row => ({ key: rowSelectionKey(row) ?? `row:${row.sequence}`, signature: inventoryBomSignature(row),
      sequence: row.sequence, drawingNumber: row.drawingNumber, name: row.name, specification: row.specification,
      brand: row.brand, quantity: row.quantity, unit: row.unit,
      disabledReason: row.engineeringKitReferenceId ? '套件子料请通过套件维护' : undefined }))
  inventoryRecommendationInitialKey.value = initialRow ? rowSelectionKey(initialRow) ?? '' : ''
  inventoryRecommendationsOpen.value = true
}
function inventoryRecommendationCount(row: EditableBomRow) {
  const count = inventoryRecommendationCounts.value[rowSelectionKey(row) ?? `row:${row.sequence}`]
  return count?.signature === inventoryBomSignature(row) ? count.count : 0
}
function storeInventoryRecommendationCounts(counts: Array<{ key: string; signature: string; count: number }>) {
  inventoryRecommendationCounts.value = Object.fromEntries(counts.map(item => [item.key, item]))
}
function applyInventoryRecommendation(original: InventoryBomRow, material: PdmMaterial) {
  if (!canEditCurrentView.value || !supportsMaterialCodes.value || props.pending || material.kind !== kind.value
    || material.isArchived || material.approvalStatus !== 'Approved') return
  const row = rows.value.find(item => (rowSelectionKey(item) ?? `row:${item.sequence}`) === original.key)
  if (!row || row.engineeringKitReferenceId || inventoryBomSignature(row) !== original.signature) {
    ElMessage.warning('该BOM行已变化，请关闭库存推荐后重新扫描。')
    return
  }
  if (rejectReleaseLocked([row])) return
  const priorCodes = inventoryReplacementOriginalCodes(row)
  const sourceCode = row.drawingNumber.trim()
  const values = { drawingNumber: material.materialCode, name: material.name, unit: material.unitCode,
    specification: material.specification ?? '', brand: material.brand ?? '', material: material.material ?? '',
    surfaceTreatment: material.surfaceTreatment ?? '', weight: material.weight == null ? '' : String(material.weight),
    inventoryReplacementMaterialCode: material.materialCode,
    inventoryReplacementOriginalMaterialCode: (priorCodes.length === 1 ? priorCodes[0] : sourceCode) || undefined }
  const itemIds = operationItemIds(row)
  pendingInventoryReferences.set(original.key, { itemIds, sequence: row.sequence, material })
  Object.assign(row, values)
  markStagedEdits(row, Object.keys(values))
  row.inventoryReplacementOriginalMaterialCodes = priorCodes.length > 1 ? priorCodes : undefined
  const key = rowSelectionKey(row)
  if (key) unconfirmedDuplicateDraftRows.delete(key)
  ElMessage.success(`已暂存 ${original.drawingNumber || original.name} → ${material.materialCode}，请点击“保存BOM”提交。`)
}
const materialReferenceOpen = ref(false)
const materialReferenceQuery = ref('')
const materialReferenceBrandInput = ref('')
const materialReferenceLoading = ref(false)
const materialReferenceReason = ref('')
const materialReferenceError = ref('')
const materialReferenceResults = ref<PdmMaterial[]>([])
const materialReferenceBrandOptions = ref<string[]>([])
const materialReferenceTotal = ref(0)
const materialReferencePage = ref(1)
const materialReferencePageSize = ref(20)
const materialReferenceMode = ref<'material' | 'kit'>('material')
let materialReferenceSearch: AbortController | undefined
let materialReferenceFilters = { query: '', brand: '' }
let materialResolutionCandidates: PdmMaterial[] = []
const kitReferenceLoading = ref(false)
const kitReferenceApplying = ref(false)
const kitReferenceQuery = ref('')
const kitReferenceItems = ref<EngineeringKit[]>([])
const selectedKitId = ref('')
const kitReferenceQuantity = ref(1)
const selectedOptionalKitComponentIds = ref<string[]>([])
const duplicateMaterialChoiceOpen = ref(false)
const duplicateMaterialChoiceCandidates = ref<PdmMaterial[]>([])
const duplicateMaterialChoiceReason = ref('')
const pendingMaterialLink = ref<PendingMaterialLink | null>(null)
const materialCodeResolutions = ref<Record<string, MaterialCodeResolution>>({})
const materialApplicationIssues = shallowReactive(new Map<string, { identity?: string; label: string; reason: string; code?: string }>())
const materialCodeApplying = ref(false)
let materialApplicationScope = 0
const materialCodeResolving = ref(false)
const withdrawingMaterialCodeApplicationId = ref<string | null>(null)
const relationCompleteness = ref<MaterialRelationCompleteness | null>(null)
const publishedRelationCodes = computed(() => new Set((relationCompleteness.value?.publishedMainCodes ?? []).map(materialLookupValue)))
type PendingRelationOpen = {
  projectId: string
  token: string
  kind: BomView
  materialCode: string
  sourceIds: ReadonlySet<string>
  existingIds: ReadonlySet<string>
  allocationId?: string
}
let pendingRelationOpen: PendingRelationOpen | undefined
const relationDialogOpen = ref(false)
const downloadingDrawingIds = ref(new Set<string>())
const bomColumnSettingsOpen = ref(false)
const visibleBomColumnKeys = ref<BomColumnKey[]>([])
const bomColumnOrder = ref<BomColumnKey[]>([])
const bomColumnSettings = useColumnSettings(visibleBomColumnKeys, bomColumnOrder)
const { draftVisible, draftOrder } = bomColumnSettings
const relationLoading = ref(false)
const relationApplying = ref(false)
const selectedRelationMainId = ref('')
const relationReminderPendingAfterSave = ref(false)
const relationChoices = ref<Record<string, string[]>>({})
const relationNoAccessoryConfirmed = ref<Record<string, boolean>>({})
const relationNoAccessoryReasons = ref<Record<string, string>>({})
const relationAllocations = ref<Record<string, RelationAllocationDraft[]>>({})
const selectedRelationAllocations = ref<Record<string, string>>({})
const selectedRelationBatchIds = ref<string[]>([])
const savedRelationDrafts = ref<Record<string, string>>({})
const selectedRelationAllocation = computed(() => allocationsFor(selectedRelationMainId.value)
  .find(item => item.id === selectedRelationAllocations.value[selectedRelationMainId.value]) ?? allocationsFor(selectedRelationMainId.value)[0])
const resolvedMaterialSignatures = new Map<string, string>()
watch([() => props.token, () => props.projectId], () => {
  resolvedMaterialSignatures.clear()
  materialCodeResolutions.value = {}
  materialApplicationIssues.clear()
  materialCodeApplying.value = false
  materialApplicationScope += 1
}, { flush: 'sync' })
const autoLinkedDraftRows = new Set<string>()
const unconfirmedDuplicateDraftRows = shallowReactive(new Map<string, MaterialLookupField>())
const outsideEditing = ref(false)
const outsideSaving = ref(false)
const newOutsidePurchaseReason = ref('')
const outsideKinds = computed(() => projectWritable.value ? outsidePurchaseKinds(bomPermissions.value) : [])
const canStartOutsidePurchase = computed(() => !!props.projectId && !!props.token && generalReleases.value && !!outsideKinds.value.length)
const newOutsidePurchaseOpen = computed(() => canStartOutsidePurchase.value && !!newOutsidePurchaseReason.value)
const outsideHistory = computed(() => props.releasePackages.filter(item => item.scope === 'PlannedOutsidePurchase')
  .sort((a, b) => (b.createdAt ?? '').localeCompare(a.createdAt ?? '')))
const drawerHistory = computed(() => outsideMode.value ? outsideHistory.value : categoryReleasePackages.value)
const canManageOutside = computed(() => !selectedReleasePackageId.value ? !!outsideKinds.value.length
  : !incompleteOutsidePurchase(selectedReleasePackage.value)
    && canEditOutsidePurchase(selectedReleasePackage.value?.plannedOutsidePurchase, props.username, outsideKinds.value))

const releaseBusy = computed(() => !!props.pending || outsideSaving.value)
const showOutsideEditor = computed(() => outsideMode.value && outsideEditing.value && canManageOutside.value
  && selectedReleasePackage.value?.state === '草稿')
const releaseTabSelections = new Map<ReleaseCategory, {
  packageId: string
  previousId: string
  drawingId: string
  batch?: SetBatch
  itemIds?: string[]
  outsideReason: string
}>()
watch(canStartOutsidePurchase, allowed => {
  if (allowed) return
  newOutsidePurchaseReason.value = ''
  for (const selection of releaseTabSelections.values()) selection.outsideReason = ''
}, { flush: 'sync' })
const releaseTabs = computed(() => {
  const tabs: ReleaseCategory[] = []
  if (generalReleases.value) tabs.push('Standard', 'NonStandard')
  if (generalReleases.value || electricalReleases.value) tabs.push('Electrical')
  if (electricalDrawingReleases.value) tabs.push('Drawing')
  if (generalReleases.value && outsideHistory.value.length) tabs.push('Outside')
  return tabs
})
const historyProps = computed(() => ({
  records: drawerHistory.value, selected: selectedReleasePackageId.value, outside: outsideMode.value,
  busy: releaseBusy.value, canCreate: !outsideMode.value && (canStartOutsidePurchase.value
    || canViewBom(releaseKind.value) && canManageReleaseAction('create')),
}))

function switchReleaseTab(category: ReleaseCategory, id?: string) {
  if (releaseBusy.value || !releaseTabs.value.includes(category)) return
  showReleaseTab(category, id)
}
function showReleaseTab(category: ReleaseCategory, id?: string) {
  if (releaseDrawerOpen.value) {
    if (category === releaseCategory.value && id === undefined) return
    releaseTabSelections.set(releaseCategory.value, {
      packageId: selectedReleasePackageId.value,
      previousId: previousReleaseId.value,
      drawingId: drawingSelection.value,
      batch: setBatch.value,
      itemIds: releaseInitialBomItemIds.value,
      outsideReason: newOutsidePurchaseReason.value,
    })
  }
  ++releaseDrawerRequest
  releaseCategory.value = category
  releaseDrawerOpen.value = true
  const remembered = id === undefined ? releaseTabSelections.get(category) : undefined
  drawingSelection.value = category === 'Drawing' ? id ?? remembered?.drawingId ?? 'latest' : 'latest'
  if (remembered && (!remembered.packageId || drawerHistory.value.some(item => item.id === remembered.packageId))) {
    selectedReleasePackageId.value = remembered.packageId
    previousReleaseId.value = remembered.previousId
    setBatch.value = remembered.batch
    releaseInitialBomItemIds.value = remembered.itemIds
    outsideEditing.value = false
    newOutsidePurchaseReason.value = remembered.outsideReason
    return
  }
  selectReleasePackage(category === 'Drawing' ? '' : id ?? drawerHistory.value[0]?.id ?? '')
}
function startOutsidePurchase(reason: string) {
  if (releaseBusy.value || !releaseDrawerOpen.value || !canStartOutsidePurchase.value || selectedReleasePackageId.value
    || outsideMode.value || releaseCategory.value === 'Drawing' || !Object.prototype.hasOwnProperty.call(outsideReasons, reason)) return
  newOutsidePurchaseReason.value = reason
}
function cancelOutsidePurchase() {
  if (newOutsidePurchaseOpen.value) newOutsidePurchaseReason.value = ''
  else cancelReleaseEdit()
}
function openElectricalRecord(id: string) {
  if (releaseBusy.value) return
  drawingSelectionEpoch.value++
  switchReleaseTab('Drawing', id)
}
const previousReleaseId = ref('')
function cancelReleaseEdit() {
  outsideEditing.value = false
  if (selectedReleasePackageId.value) return
  const previous = drawerHistory.value.find(item => item.id === previousReleaseId.value) ?? drawerHistory.value[0]
  if (previous) selectReleasePackage(previous.id)
  else releaseDrawerOpen.value = false
}
function openReleaseFromOverview(id: string, origin?: Exclude<BomKind, 'Unclassified'>) {
  const release = props.releasePackages.find(item => item.id === id)
  if (!release) return
  const category = release.scope === 'PlannedOutsidePurchase' ? 'Outside'
    : release.scope === 'LegacyCombined'
      ? origin && canFinalizePackage(release, origin) ? origin
        : releaseTabs.value.find(tab => tab !== 'Outside' && tab !== 'Drawing' && canFinalizePackage(release, tab))
      : bomKindForReleaseScope(release.scope)
  if (category) switchReleaseTab(category, id)
}
async function acceptOutsideDraft(release: ReleasePackageSummary, submit: boolean) {
  const context = props.projectId
  if (newOutsidePurchaseOpen.value) {
    newOutsidePurchaseReason.value = ''
    showReleaseTab('Outside', release.id)
  } else {
    selectReleasePackage(release.id)
  }
  emit('outsideSaved', release)
  await nextTick()
  if (submit && props.projectId === context && selectedReleasePackage.value?.id === release.id && canManageOutside.value)
    emit('releaseSubmit', release.id)
}
watch([() => props.projectId, () => props.token], () => {
  ++releaseDrawerRequest
  releaseDrawerOpen.value = outsideEditing.value = outsideSaving.value = false
  selectReleasePackage('')
  previousReleaseId.value = ''
  drawingSelection.value = 'latest'
})
const selectedReleasePackageId = ref('')
const releaseInitialBomItemIds = ref<string[]>()
let releaseDrawerRequest = 0
const reconciliationDrawerOpen = ref(false)
const reconciliationPreviewLoading = ref(false)
const reconciliationPreviewError = ref('')
const reconciliationPreview = ref<BomGenerationResult | null>(null)
const reconciliationFilter = ref<ReconciliationChangeType | 'All'>('All')
const draggedRowIndex = ref<number | null>(null)
const draggedRowIndexes = ref<number[]>([])
const dragOverRowIndex = ref<number | null>(null)
const dragOverGroupKey = ref<string | null>(null)
const dragOverPosition = ref<'before' | 'after' | null>(null)
const quickEntryRow = ref<EditableBomRow | null>(null)
const bomTable = ref<HTMLTableElement | null>(null)
const insertedRowKeys = ref(new Set<string>())
const expandedBomGroups = ref(new Set<string>())
let nextClientKey = 0
let discardDraftsOnNextSourceRefresh = false
let promotingQuickEntry = false
let saveRequested: false | 'manual' | 'automatic' = false
let autoSaveState: 'ready' | 'retry' | 'paused' = 'ready'
let rowEditBase: string | undefined
function workingRows(): BomWorkingRows {
  return kind.value === 'Standard' ? props.standard : kind.value === 'NonStandard' ? props.nonStandard : props.electrical
}
function emitWorkingSave(category: BomKind, items: BomItem[]) {
  if (rowEditBase === undefined) emit('save', category, items)
  else emit('save', category, items, rowEditBase)
}
watch([() => props.projectId, () => props.token, kind], () => {
  if (autoSaveState === 'retry') autoSaveState = 'paused'
  pendingMaterialLink.value = null
})
const autoSaveIntervals = [1, 3, 5, 10, 15, 30, 0]
const defaultAutoSaveMinutes = 5
const autoSaveMinutes = ref(defaultAutoSaveMinutes)
const automaticSavePending = ref(false)
let restoreSourceRefreshIds = new Set<string>()
let acknowledgedPublishedRows = new Set<string>()
let duplicateMaterialChoiceResolver: ((material: PdmMaterial | null) => void) | null = null

const stagedEditCount = computed(() => {
  const representativeById = new Map(rows.value.flatMap(row => {
    const key = rowSelectionKey(row) ?? `row:${row.sequence}`
    return [key, ...(row.summaryItemIds ?? row._sourceItemIds ?? [])].map(id => [id, key] as const)
  }))
  const itemIds = [...stagedEditKeys.value].map(key => key.slice(0, key.lastIndexOf(':')))
  itemIds.push(...Object.values(configurationQuantityChanges.value).flatMap(change => change.members.map(member => member.mainBomItemId)))
  const changed = new Set(itemIds.map(id => representativeById.get(id) ?? id))
  for (const id of reorderedIds.value) changed.add(id)
  for (const row of rows.value) {
    if (row.id || !row._clientKey || row.source !== 'Manual') continue
    if (hasQuickEntryInformation(row) || row.engineeringKitReferenceId) changed.add(row._clientKey)
    else changed.delete(row._clientKey)
  }
  return changed.size
})
const hasStagedEdits = computed(() => stagedEditCount.value > 0)
const relationReviewComplete = computed(() => !hasStagedEdits.value && !relationLoading.value && relationCompleteness.value !== null
  && currentRelationChecks.value.every(main => main.isComplete && !relationDraftChanged(main.mainBomItemId)))
const relationCurrentIncompleteCount = computed(() => currentRelationChecks.value
  .reduce((count, main) => count + main.groups.filter(group => !group.isComplete).length, 0))
const relationReviewTitle = computed(() => hasStagedEdits.value ? 'BOM已修改，请保存后重新核对'
  : relationLoading.value ? '正在检查关联物料核对状态'
    : relationCompleteness.value && currentRelationChecks.value.length === 0 ? '当前BOM暂无已发布关联配置'
      : relationReviewComplete.value ? '已核对'
        : relationCompleteness.value ? `${relationCurrentIncompleteCount.value}项待核对` : '尚未核对，请打开关联物料进行核对')
let relationLoadSequence = 0

function createBatchDraft() {
  return {
    kindEnabled: false, targetKind: 'Standard' as BomClassification,
    unitEnabled: false, unit: '001', drawingNumberEnabled: false, drawingNumber: '', nameEnabled: false, name: '',
    specificationEnabled: false, specification: '', remarkEnabled: false, remark: '', brandEnabled: false, brand: '',
    materialEnabled: false, material: '', surfaceTreatmentEnabled: false, surfaceTreatment: '', weightEnabled: false, weight: '',
    wearPartEnabled: false, isWearPart: false,
    impactEnabled: false, impactStage: '' as '' | 'Assembly' | 'Commissioning',
    quantityEnabled: false, quantity: 1, revisionEnabled: false, revision: '',
  }
}
const batchDraft = ref(createBatchDraft())

function exportBom(view: BomView) {
  if (props.pending || !canExportKind(view)) return
  if (view !== 'WearPart') {
    if (view === 'Standard' || view === 'NonStandard' || view === 'Electrical') emit('export', view)
    return
  }
  includeWearPartDrawings.value = true
  exportDialogOpen.value = true
}

function confirmWearPartExport() {
  if (props.pending) return
  exportDialogOpen.value = false
  if (canExportKind('WearPart')) emit('exportWearParts', includeWearPartDrawings.value)
}
function refreshCurrentBom() { window.dispatchEvent(new Event('pdm-refresh-current-bom')) }

const sourceDataRows = computed(() => mechanicalVisible.value ? props.sourceData : [])
const sourceDisplayRows = computed(() => aggregateSourceRows(sourceDataRows.value, false))
function distinctMaterialCount(items: BomItem[]) {
  const codedAttributeKeys = buildCodedAttributeKeys(items)
  return new Set(items.map((row, index) => {
    const aggregationKey = summaryAggregationKey(row, codedAttributeKeys)
    if (aggregationKey) return aggregationKey
    return row.id ? `id:${row.id.toLocaleLowerCase()}` : `row:${index}`
  })).size
}
const sourceDataTotalCount = computed(() => sourceDisplayRows.value.length)
const standardRows = computed(() => (mechanicalVisible.value ? props.standard : []).filter(item => !item.manuallyExcluded && !item.pendingClassification))
const nonStandardRows = computed(() => (mechanicalVisible.value ? props.nonStandard : []).filter(item => !item.manuallyExcluded && !item.pendingClassification))
const electricalRows = computed(() => (electricalVisible.value ? props.electrical : []).filter(item => !item.manuallyExcluded))
const standardSummaryRows = computed(() => aggregateSourceRows(standardRows.value))
const nonStandardSummaryRows = computed(() => aggregateSourceRows(nonStandardRows.value))
const electricalSummaryRows = computed(() => aggregateSourceRows(electricalRows.value))
const wearPartRows = computed(() => [
  ...standardRows.value,
  ...nonStandardRows.value,
  ...electricalRows.value,
  ...(mechanicalVisible.value ? props.unclassified : []).filter(item => !item.manuallyExcluded),
].filter(item => item.isWearPart && !item.pendingRemoval))
const wearPartSummaryRows = computed(() => aggregateSourceRows(wearPartRows.value))
const wearPartTotalQuantity = computed(() => wearPartRows.value.reduce((total, item) => total + Number(item.quantity || 0), 0))
const wearPartManualCount = computed(() => wearPartRows.value.filter(item => item.source === 'Manual').length)
const maintainedKindById = computed(() => new Map(
  [
    ...sourceDataRows.value.filter(item => (item.kind === 'Virtual' || item.kind === 'ComponentDrawing') && !item.pendingClassification).map(item => [item.id, item.kind!] as const),
    ...standardRows.value.flatMap(item => (item.summaryItemIds ?? [item.id]).map(id => [id, 'Standard'] as const)),
    ...nonStandardRows.value.flatMap(item => (item.summaryItemIds ?? [item.id]).map(id => [id, 'NonStandard'] as const)),
    ...electricalRows.value.flatMap(item => (item.summaryItemIds ?? [item.id]).map(id => [id, 'Electrical'] as const)),
  ].filter((entry): entry is readonly [string, Exclude<BomClassification, 'Unclassified'>] => !!entry[0]),
))
const categoryVersions = computed(() => kind.value === 'Source' || kind.value === 'Overview' || kind.value === 'WearPart' ? [] : props.versions
  .filter(version => version.kind === kind.value)
  .sort((left, right) => right.versionNumber - left.versionNumber))
const activeDraftVersion = computed(() => categoryVersions.value.find(version => version.state === 'Draft'))
const currentBomMultiplier = computed(() => categoryVersions.value[0]?.isMultiplierOverridden || categoryVersions.value[0]?.state === 'InReview'
  ? categoryVersions.value[0].wholeSetMultiplier ?? 1 : props.project?.quantity ?? categoryVersions.value[0]?.wholeSetMultiplier ?? 1)
const multiplierEditEnabled = ref(false), multiplierConfirmationPending = ref(false)
const multiplierInput = ref<HTMLInputElement>()
const multiplierContext = () => JSON.stringify([props.projectId, kind.value, selectedVersionId.value, categoryVersions.value[0]?.id, currentBomMultiplier.value, setOperation])
const demandSets = computed(() => setSheet.value?.demandSets ?? currentBomMultiplier.value)
const canEditMultiplier = computed(() => !!setSheet.value && setMode.value === 'release' && !setPending.value
  && !multiplierLocked.value && !props.pending && canEditCurrentView.value && !hasStagedEdits.value)
watch(selectedVersionId, closeSetSheet)
watch(currentBomMultiplier, () => {
  // 套数保存后，服务端会重新计算默认配置、需求套数及配置是否过期。
  if (!setSheet.value || setMode.value !== 'release') return
  if (props.pending || setPending.value || hasStagedEdits.value) return closeSetSheet()
  void openSetSheet()
}, { flush: 'post' })
async function requestMultiplierEdit() {
  if (!canEditMultiplier.value || multiplierEditEnabled.value || multiplierConfirmationPending.value) return
  const context = multiplierContext()
  multiplierConfirmationPending.value = true
  try {
    await ElMessageBox.confirm('修改需求数量会影响后续发布总数量。请核对需求套数，确认后修改，离开输入框时保存。', '修改需求数量确认', {
      type: 'warning', confirmButtonText: '确认修改', cancelButtonText: '取消', closeOnClickModal: false,
    })
    if (canEditMultiplier.value && context === multiplierContext()) {
      const input = multiplierInput.value
      if (!input) return
      input.setCustomValidity('')
      multiplierEditEnabled.value = true
      await nextTick()
      input.focus({ preventScroll: true })
    }
  } catch { /* 取消确认时保持只读，不修改倍率。 */ }
  finally { multiplierConfirmationPending.value = false }
}
function lockMultiplierEdit() {
  multiplierEditEnabled.value = false
  if (multiplierInput.value) multiplierInput.value.value = String(demandSets.value)
}
function saveMultiplier(event: Event) {
  const input = event.target as HTMLInputElement
  if (!canEditMultiplier.value || !multiplierEditEnabled.value) { lockMultiplierEdit(); return }
  multiplierEditEnabled.value = false
  const multiplier = Number(input.value)
  if (!Number.isInteger(multiplier) || multiplier < 1 || multiplier > 1000) {
    input.setCustomValidity('需求数量须为 1 至 1000 的整数。')
    input.reportValidity()
  } else {
    input.setCustomValidity('')
    if (multiplier !== demandSets.value) {
      setPreview.value = undefined
      emit('saveMultiplier', kind.value as BomKind, multiplier, demandSets.value)
    }
  }
  input.value = String(demandSets.value)
}
const selectedVersion = computed(() => selectedVersionId.value === 'current' ? undefined : categoryVersions.value.find(version => version.id === selectedVersionId.value))
function drawingsNotApplicable(row: BomItem) {
  return selectedVersion.value?.state !== 'Released' && isUnpublishedHistoricalRecord(row)
}
function rowPublishedVersion(row: BomItem): string {
  const historical = selectedVersion.value
  if (historical?.state === 'Released') {
    const release = props.releasePackages.find(item => ['已发布', 'Published'].includes(item.state)
      && (historical.kind === 'Standard' ? item.standardBomVersionId : historical.kind === 'NonStandard' ? item.nonStandardBomVersionId : item.electricalBomVersionId) === historical.id)
    const frozen = { ...row, kind: historical.kind }
    if (release) return packageRevisionLabel(frozen, { ...release,
      standardBomRevision: release.standardBomRevision || (historical.kind === 'Standard' ? historical.label : undefined),
      electricalBomRevision: release.electricalBomRevision || (historical.kind === 'Electrical' ? historical.label : undefined) })
    if (historical.kind === 'Standard' || historical.kind === 'Electrical') return bomRevisionLabel({ ...frozen, displayRevision: undefined }, [], [historical])
    return row.sourceDocumentId && /^(?:[A-Z]-)?W[1-9]\d*$/i.test(row.revision) ? '历史版次待核对' : bomRevisionLabel(row)
  }
  if (isUnpublishedHistoricalRecord(row)) return '历史基线'
  return bomRevisionLabel({ ...row, kind: row.kind ?? (kind.value === 'Standard' || kind.value === 'Electrical' ? kind.value : undefined) }, props.releasePackages, props.versions)
}
const currentCategoryRows = computed(() => kind.value === 'Standard' ? standardRows.value
  : kind.value === 'NonStandard' ? nonStandardRows.value
    : kind.value === 'Electrical' ? electricalRows.value
      : kind.value === 'WearPart' ? wearPartRows.value : [])
const relationCheckByMainId = computed(() => new Map((relationCompleteness.value?.mainMaterials ?? [])
  .map(main => [main.mainBomItemId, main] as const)))
const relationMainRows = computed(() => {
  if (kind.value !== 'Standard' && kind.value !== 'Electrical') return []
  const checks = relationCompleteness.value?.mainMaterials
  if (!checks?.length) return []
  const sources = new Map<string, EditableBomRow>()
  for (const row of currentCategoryRows.value) {
    if (!row.id || row.pendingRemoval) continue
    for (const id of operationItemIds(row)) if (!sources.has(id)) sources.set(id, row)
    if (row.engineeringKitReferenceId && !sources.has(row.engineeringKitReferenceId)) sources.set(row.engineeringKitReferenceId, row)
  }
  return checks.flatMap(check => {
    const source = sources.get(check.mainBomItemId)
    return source ? [{ ...source, id: check.mainBomItemId, drawingNumber: check.mainMaterialCode,
      name: check.mainMaterialName, quantity: check.mainQuantity, sequence: check.bomSequence ?? source.sequence }] : []
  })
})
const pendingRelationsOnly = ref(false)
const unresolvedRelations = computed(() => relationMainRows.value.filter(main => relationMainStatus(main.id) !== '已核对'))
const visibleRelationMains = computed(() => pendingRelationsOnly.value ? unresolvedRelations.value : relationMainRows.value)
function nextPendingMain() {
  const pending = unresolvedRelations.value
  const index = pending.findIndex(main=>main.id === selectedRelationMainId.value)
  selectedRelationMainId.value = pending[(index + 1) % Math.max(1,pending.length)]?.id ?? selectedRelationMainId.value
  if (!pending.length) pendingRelationsOnly.value = false
}
watch(pendingRelationsOnly, only => {
  selectedRelationBatchIds.value = []
  if (only && !unresolvedRelations.value.some(main=>main.id===selectedRelationMainId.value)) nextPendingMain()
})
const currentRelationChecks = computed(() => relationMainRows.value
  .map(item => relationCheckByMainId.value.get(item.id ?? ''))
  .filter((item): item is MaterialRelationCompleteness['mainMaterials'][number] => !!item))
const selectedRelationMainRow = computed(() => relationMainRows.value.find(item => item.id === selectedRelationMainId.value))
const selectedRelationMainCheck = computed(() => relationCheckByMainId.value.get(selectedRelationMainId.value))
function relationBatchSignature(main: MaterialRelationCompleteness['mainMaterials'][number]) {
  return JSON.stringify([main.templateId, main.revisionId, main.revisionVersion, main.groups.map(group => [group.groupId, group.groupName, group.isRequired,
    group.selectionMode, group.maxSelection, group.options.map(option => [option.id, option.materialId, option.materialCode,
      option.materialName, option.specification, option.brand, option.materialKind, option.unitCode, option.quantityMode, option.quantityPerSet, option.isDefault]).sort()]).sort()])
}
function canBatchSelectRelationMain(mainId: string) {
  if (relationCheckByMainId.value.get(mainId)?.isArchived) return false
  if (!selectedRelationBatchIds.value.length || selectedRelationBatchIds.value.includes(mainId)) return true
  const first = relationCheckByMainId.value.get(selectedRelationBatchIds.value[0]!)
  const target = relationCheckByMainId.value.get(mainId)
  return !!first && !!target && relationBatchSignature(first) === relationBatchSignature(target)
}
const compatibleRelationMainIds = computed(() => selectedRelationMainCheck.value ? currentRelationChecks.value
  .filter(main => (!pendingRelationsOnly.value || relationMainStatus(main.mainBomItemId) !== '已核对') && !main.isArchived && relationBatchSignature(main) === relationBatchSignature(selectedRelationMainCheck.value!)).map(main => main.mainBomItemId) : [])
const allCompatibleRelationMainsSelected = computed(() => compatibleRelationMainIds.value.length > 0
  && compatibleRelationMainIds.value.every(id => selectedRelationBatchIds.value.includes(id)))
function toggleRelationBatchMain(mainId: string, checked: boolean) {
  if (!checked) { selectedRelationBatchIds.value = selectedRelationBatchIds.value.filter(id => id !== mainId); return }
  if (!canBatchSelectRelationMain(mainId)) { ElMessage.warning('只能同时勾选关联配置、候选物料及数量规则完全一致的主料。'); return }
  selectedRelationBatchIds.value = [...new Set([...selectedRelationBatchIds.value, mainId])]
}
const rawSourceRows = computed(() => kind.value === 'Source'
  ? (assemblyScope.value ? sourceDataRows.value.filter(item =>
    item.sourceInstancePath?.startsWith(`roots/${assemblyScope.value.replaceAll('-', '').toLowerCase()}/`)) : sourceDataRows.value)
  : (selectedVersion.value?.items.filter(item => !item.manuallyExcluded && !item.pendingClassification) ?? currentCategoryRows.value))
const activeSummaryRows = computed(() => {
  if (kind.value !== 'Source' && !selectedVersion.value) {
    if (kind.value === 'Standard') return standardSummaryRows.value
    if (kind.value === 'NonStandard') return nonStandardSummaryRows.value
    if (kind.value === 'Electrical') return electricalSummaryRows.value
    if (kind.value === 'WearPart') return wearPartSummaryRows.value
  }
  return aggregateSourceRows(rawSourceRows.value)
})
const restrictedRowCount = computed(() => activeSummaryRows.value.filter(row => historicalRestriction(row)).length)
const summaryRowCount = computed(() => kind.value !== 'Source' ? activeSummaryRows.value.length
  : assemblyScope.value ? aggregateSourceRows(rawSourceRows.value, false).length : sourceDataTotalCount.value)
const sourceRows = computed(() => kind.value !== 'Source' || displayMode.value === 'Summary' ? activeSummaryRows.value : rawSourceRows.value)
// 与当前工作版的同一汇总行比较，不能用单个来源数量或上次发布值代替。
const savedRowsById = computed(() => new Map(sourceRows.value.map(row => [row.id, row] as const)))
const isSourceView = computed(() => kind.value === 'Source')
const isOverviewView = computed(() => kind.value === 'Overview')
const isWearPartView = computed(() => kind.value === 'WearPart')
const isReleaseView = computed(() => kind.value === 'Release')
const showReleaseChangeOverview = computed(() => !!props.project?.canReadContent && canViewTab('release')
  && props.project.effectiveProjectPermissions?.includes('release.view') === true)
const releaseHeadingLayout = shallowRef<{ height: number; offset: number }>()
const publishedSupplementCount = computed(() => props.releasePackages.filter(release => release.scope.endsWith('Supplement')
  && ['已发布', 'Published'].includes(release.state)).length)
const canClassifySourceView = computed(() => isSourceView.value && hasBomOperation('update'))
function hasBomOperation(action: string) {
  if (!props.editable || !projectWritable.value || !canViewBom(kind.value)) return false
  if (props.project?.permissionSchemaVersion !== 2) return true
  return props.project.effectiveProjectPermissions?.includes(`bom.${kind.value === 'Electrical' ? 'electrical' : 'mechanical'}.row.${action}`) === true
}
// 二次确认和异步预览不能跨项目、账号、工作版本或授权上下文继续提交。
function captureBomOperation(action: string) {
  const project = props.projectId, session = props.token, user = props.username
  const view = kind.value, version = selectedVersionId.value
  return () => project === props.projectId && session === props.token && user === props.username
    && props.active && view === kind.value && version === selectedVersionId.value && !props.pending && hasBomOperation(action)
}
const canOperateCurrentView = computed(() => !releaseComparisonActive.value && comparisonFilter.value !== 'Removed' && props.editable && !isSourceView.value && !isOverviewView.value && !isWearPartView.value && selectedVersionId.value === 'current')
const canEditCurrentView = computed(() => canOperateCurrentView.value && hasBomOperation('update'))
const canShowQuickEntry = computed(() => canOperateCurrentView.value && hasBomOperation('create') && !!props.projectId && comparisonFilter.value === 'All')
const canSelectSpareParts = computed(() => props.canAddSpareParts && !releaseComparisonActive.value && !isSourceView.value
  && !isOverviewView.value && !isWearPartView.value && comparisonFilter.value !== 'Removed'
  && ['Standard', 'NonStandard', 'Electrical'].includes(kind.value))
const canCopyMaterial = computed(() => kind.value === 'NonStandard' && canOperateCurrentView.value && hasBomOperation('create'))
const canSelectCurrentView = computed(() => canClassifySourceView.value || canEditCurrentView.value || canSelectSpareParts.value || canCopyMaterial.value)
const latestReleasedVersion = computed(() => categoryVersions.value.find(version => version.state === 'Released'))
const draftVersionLabel = computed(() => activeDraftVersion.value ? displayVersionLabel(activeDraftVersion.value.label) : '修改后创建下一工作版')
const hasHistoryForKind = (category: BomView) => hasHistoricalBaseline(category === 'Standard' ? props.standard
  : category === 'NonStandard' ? props.nonStandard : category === 'Electrical' ? props.electrical : [], category)
const releasedVersionLabel = computed(() => latestReleasedVersion.value ? displayVersionLabel(latestReleasedVersion.value.label)
  : hasHistoryForKind(kind.value) ? '历史基线' : '尚未发布')
const publishedStandardLongLeadPackages = computed(() => {
  const releasedAt = latestReleasedVersion.value?.releasedAt
  return props.releasePackages
    .filter(item => item.scope === 'StandardLongLead'
      && item.state === '已发布'
      && !!item.publishedAt
      && (!releasedAt || item.publishedAt > releasedAt))
    .sort((left, right) => (left.publishedAt ?? left.createdAt ?? '').localeCompare(right.publishedAt ?? right.createdAt ?? ''))
})
const publishedStandardBaselineItems = computed(() => {
  const merged = new Map<string, BomItem>()
  const add = (item: BomItem) => {
    const key = comparisonMaterialKey(item, 'Summary')
    const existing = merged.get(key)
    merged.set(key, existing
      ? { ...item, quantity: Number(existing.quantity) + Number(item.quantity), summaryItemIds: [...new Set([
        ...existing.summaryItemIds ?? (existing.id ? [existing.id] : []), ...item.summaryItemIds ?? (item.id ? [item.id] : [])])] }
      : { ...item })
  }
  latestReleasedVersion.value?.items.forEach(add)
  publishedStandardLongLeadPackages.value.flatMap(item => item.standardBomSnapshot).forEach(add)
  return [...merged.values()].sort((left, right) => left.sequence - right.sequence)
})
const publishedStandardBaselineLabel = computed(() => {
  const released = latestReleasedVersion.value
  const longLeadCount = publishedStandardLongLeadPackages.value.length
  if (released)
    return longLeadCount ? `${displayVersionLabel(released.label)} + 长交期发布（${longLeadCount}次）` : displayVersionLabel(released.label)
  if (longLeadCount === 1) return publishedStandardLongLeadPackages.value[0]?.number
  return longLeadCount > 1 ? `累计长交期发布（${longLeadCount}次）` : undefined
})
const latestPublishedComparisonPackage = computed(() => props.releasePackages
  .filter(item => item.state === '已发布' && releasePackageMatchesKind(item, kind.value))
  .sort((left, right) => (right.publishedAt ?? right.createdAt ?? '').localeCompare(left.publishedAt ?? left.createdAt ?? ''))[0])
const comparisonBaseVersion = computed(() => {
  if (kind.value === 'Source') return undefined
  if (selectedVersionId.value === 'current') return latestReleasedVersion.value
  const selected = selectedVersion.value
  if (!selected) return latestReleasedVersion.value
  return categoryVersions.value.find(version => version.state === 'Released' && version.versionNumber < selected.versionNumber)
})
const comparisonBaseline = computed(() => {
  if (selectedVersionId.value !== 'current') {
    const version = comparisonBaseVersion.value
    return version ? { label: displayVersionLabel(version.label), items: version.items } : undefined
  }
  if (kind.value === 'Standard' && publishedStandardBaselineItems.value.length)
    return { label: publishedStandardBaselineLabel.value ?? '标准件已发布基线', items: publishedStandardBaselineItems.value }
  if (latestReleasedVersion.value) return { label: displayVersionLabel(latestReleasedVersion.value.label), items: latestReleasedVersion.value.items }
  const releasePackage = latestPublishedComparisonPackage.value
  if (!releasePackage) return undefined
  const items = kind.value === 'Standard' ? releasePackage.standardBomSnapshot
    : kind.value === 'NonStandard' ? releasePackage.nonStandardBomSnapshot
      : kind.value === 'Electrical' ? releasePackage.electricalBomSnapshot : []
  return { label: releasePackage.number, items }
})
const comparisonBaseRows = computed(() => {
  const items = comparisonBaseline.value?.items.filter(item => !item.manuallyExcluded && !item.pendingClassification) ?? []
  return displayMode.value === 'Summary' ? aggregateSourceRows(items) : items
})
const quantityDisplayRows = computed<EditableBomRow[]>(() => {
  const preview = configurationQuantityPreview.value
  return preview ? aggregateSourceRows(preview.filter(row => row.kind === kind.value).map(row => {
    const local = rows.value.find(item=>operationItemIds(item).includes(row.id ?? ''))
    if(!local)return {...row,_previewNew:!rows.value.some(item=>operationItemIds(item).includes(row.id??''))}
    const next={...row,files:local.files,sequence:local.sequence}
    for(const field of ['drawingNumber','name','specification','brand','material','remark','surfaceTreatment','unit'] as const)Object.assign(next,{[field]:local[field]})
    return next
  })).concat(rows.value.filter(row=>!row.id)) : rows.value
})
const comparison = computed(() => compareBomRows(quantityDisplayRows.value.filter(row => !row._quickEntry), comparisonBaseRows.value, displayMode.value))
const selectedBaseline = computed(() => props.baselines.find(baseline => baseline.id === selectedBaselineId.value) ?? props.baselines[0])
const unresolvedCount = computed(() => distinctMaterialCount(
  [...props.standard, ...props.nonStandard, ...props.unclassified, ...props.electrical]
    .filter(item => !item.manuallyExcluded && (item.pendingClassification || item.pendingRemoval || item.manualUnmatched)),
))
const maintainedMechanicalRows = computed(() => [...props.standard, ...props.nonStandard, ...props.unclassified])
const maintainedMechanicalById = computed(() => {
  const sourceById = new Map(sourceDataRows.value.map(item => [item.id, item]))
  return new Map(maintainedMechanicalRows.value.flatMap(item =>
    (item.summaryItemIds ?? (item.id ? [item.id] : [])).map(id => [id, {
      ...(sourceById.get(id)?.maintainedItem ?? item), id, quantity: sourceById.get(id)?.maintainedItem?.quantity ?? sourceById.get(id)?.quantity ?? item.quantity,
    }] as const)))
})
const sourceDataIds = computed(() => new Set(sourceDataRows.value.map(item => item.id).filter(Boolean)))
const reconciliationReminderKeys = computed(() => {
  const keys = new Set<string>()
  sourceDataRows.value.forEach((source, index) => {
    const maintained = source.id ? maintainedMechanicalById.value.get(source.id) : undefined
    if (!maintained || (source.reconciliationStatus === 'ManualOverrideMismatch' && Boolean(reconciliationIssueLabel(source))))
      keys.add(reconciliationGroupKey(source, index))
  })
  maintainedMechanicalRows.value.filter(item => item.source === 'Auto'
    && !!item.sourceDocumentId
    && !item.manuallyExcluded
    && !item.pendingRemoval
    && !item.manualUnmatched
    && !!item.id
    && !sourceDataIds.value.has(item.id)).forEach((item, index) => keys.add(reconciliationGroupKey(item, index)))
  return keys
})
const quantityMismatchKeys = computed(() => {
  const keys = new Set<string>()
  maintainedMechanicalRows.value
    .filter(item => !item.manuallyExcluded && !item.pendingRemoval && !item.manualUnmatched && !item.isSummaryQuantity && item.source !== 'Summary')
    .forEach((item, index) => {
      const source = rawSourceRowFor(item)
      if (!source || Number(source.quantity) === Number(item.quantity)) return
      keys.add(reconciliationGroupKey(source, index))
    })
  return keys
})
const reconciliationPendingKeys = computed(() => new Set([...reconciliationReminderKeys.value, ...quantityMismatchKeys.value]))
const reconciliationReminderCount = computed(() => reconciliationPendingKeys.value.size)
const reconciliationReminderInstanceCount = computed(() => {
  if (!reconciliationReminderCount.value) return 0
  const sourceInstances = sourceDataRows.value.filter((item, index) => reconciliationPendingKeys.value.has(reconciliationGroupKey(item, index))).length
  const missingInstances = maintainedMechanicalRows.value.filter((item, index) => !item.manuallyExcluded
    && !sourceDataIds.value.has(item.id)
    && reconciliationPendingKeys.value.has(reconciliationGroupKey(item, index))).length
  return sourceInstances + missingInstances
})
const reconcileActionTitle = '只读查看最新图档源数据与当前机械BOM工作区的差异；不会自动修改机械BOM'
const filterOptionRows = computed(() => comparisonFilter.value === 'Removed'
  ? removedScope.value === 'History' ? removalHistory.value.map(entry => entry.item) : comparison.value.removed : rows.value)
const brandOptions = computed(() => distinctFilterOptions(filterOptionRows.value.map(item => item.brand)))
const materialOptions = computed(() => distinctFilterOptions(filterOptionRows.value.map(item => item.material)))
const normalizedBomSearch = computed(() => searchQuery.value.trim().toLocaleLowerCase())
function rowMatchesSearchFilters(row: EditableBomRow) {
  const query = normalizedBomSearch.value
  if (query && ![row.name, row.drawingNumber, row.specification, row.sourceInstancePath].join(' ').toLocaleLowerCase().includes(query)) return false
  if (kindFilter.value !== 'All' && (rowKind(row) ?? 'Unclassified') !== kindFilter.value) return false
  if (brandFilter.value && row.brand?.trim() !== brandFilter.value) return false
  if (materialFilter.value && row.material?.trim() !== materialFilter.value) return false
  if (showPendingOnly.value && !rowNeedsProcessing(row)) return false
  return true
}
function matchesBomScope(row: EditableBomRow) {
  if (!rowMatchesSearchFilters(row) || comparisonFilter.value === 'Removed') return false
  return comparisonFilter.value === 'All' || comparisonRowStatus(row) === comparisonFilter.value
}

function bomExceptionTypes(row: EditableBomRow) {
  const types = new Set<string>()
  if (row._configurationPending) types.add('待选配')
  if (!selectedVersion.value && !row._kitReferenceIds?.length && !row._configurationOutside) {
    const matched = materialResolution(row)?.material
    if (!row.drawingNumber?.trim()) types.add('缺少料号')
    if (row.reconciliationStatus === 'DuplicateSourcePending') types.add('重复物料')
    if (matched?.isArchived) types.add('已停用物料')
    else if (matched && matched.u9SyncConfirmed === false) types.add('U9 未同步')
    if (operationItemIds(row).some(id => relationCheckByMainId.value.get(id)?.isComplete === false)) types.add('待选配')
  }
  // 套件标题借用子料字段，资料异常按实际子料判断。
  if (row._kitReferenceIds?.length || row._configurationOutside) return types
  for (const status of bomRowStatuses(row)) {
    if (status.informational) continue
    if (status.exceptionTypes?.length) status.exceptionTypes.forEach(type => types.add(type))
    else types.add(status.label)
  }
  for (const [key, issue] of fieldIssues(row)) {
    if (key === 'drawingNumber' && types.has('料号不存在')) continue
    const field = validationFieldLabel(key as BomValidationField) || '物料分类'
    types.add(issue.tone === 'missing' ? '缺少' + field : field + '不一致')
  }
  if (hasDrawingNameModelMismatch(row) && !hasActiveStandardMaster(row, materialResolution(row)?.material)) types.add('图纸名称与型号不一致')
  return types
}

const exceptionIndex = computed(() => {
  const byRow = new Map<EditableBomRow, Set<string>>()
  const counts = new Map<string, number>()
  function collect(row: EditableBomRow) {
    if (!matchesBomScope(row) || byRow.has(row)) return
    const types = bomExceptionTypes(row)
    if (!types.size) return
    byRow.set(row, types)
    for (const type of types) counts.set(type, (counts.get(type) ?? 0) + 1)
  }
  if (displayMode.value === 'Structure') rows.value.forEach(collect)
  else {
    const { displayRows, groups, consumed } = summaryMaterials.value
    for (const row of displayRows) if (!consumed.has(row)) collect(row)
    for (const group of groups) {
      collect(group.row)
      group.children.forEach(collect)
    }
  }
  return { byRow, counts }
})
const exceptionOptions = computed(() => {
  const types = [...exceptionIndex.value.counts]
  const selected = exceptionFilter.value
  if (selected && selected !== '*' && !exceptionIndex.value.counts.has(selected)) types.push([selected, 0])
  return types.sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0], 'zh-CN'))
})

function rowMatchesFilters(row: EditableBomRow) {
  if (pendingFilter.value && !operationItemIds(row).some(id => pendingIds.value.has(id))) return false
  if (!showExceptionsOnly.value) return matchesBomScope(row)
  const types = exceptionIndex.value.byRow.get(row)
  return !!types && (exceptionFilter.value === '*' || types.has(exceptionFilter.value))
}
const filteredRows = computed(() => rows.value.flatMap((row, index) => rowMatchesFilters(row) ? [{ row, index }] : []))

function normalizedStructurePath(row: BomItem) {
  return row.sourceInstancePath?.trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '') ?? ''
}

const structureRows = computed<BomRowEntry[]>(() => {
  const nodes = rows.value.map((row, index) => ({
    row,
    index,
    path: normalizedStructurePath(row),
    structureKey: normalizedStructurePath(row) || `row:${rowSelectionKey(row) ?? index}`,
    parentKey: '',
  }))
  const paths = new Set(nodes.flatMap(node => node.path ? [node.path] : []))
  const nodesByKey = new Map(nodes.map(node => [node.structureKey, node]))
  nodes.forEach(node => {
    if (!node.path) return
    let parentPath = node.path.includes('/') ? node.path.slice(0, node.path.lastIndexOf('/')) : ''
    while (parentPath && !paths.has(parentPath)) parentPath = parentPath.includes('/') ? parentPath.slice(0, parentPath.lastIndexOf('/')) : ''
    node.parentKey = parentPath
  })
  const children = new Map<string, typeof nodes>()
  nodes.forEach(node => children.set(node.parentKey, [...(children.get(node.parentKey) ?? []), node]))
  children.forEach(items => items.sort((left, right) => left.row.sequence - right.row.sequence || left.path.localeCompare(right.path, 'zh-CN', { numeric: true })))
  const matched = new Set(nodes.filter(node => rowMatchesFilters(node.row)).map(node => node.structureKey))
  const included = new Set(matched)
  if (filtersActive.value) {
    matched.forEach(key => {
      let parentKey = nodesByKey.get(key)?.parentKey ?? ''
      while (parentKey) {
        included.add(parentKey)
        parentKey = nodesByKey.get(parentKey)?.parentKey ?? ''
      }
    })
  }
  const result: BomRowEntry[] = []
  const visit = (node: (typeof nodes)[number], depth: number) => {
    if (filtersActive.value && !included.has(node.structureKey)) return
    const childRows = children.get(node.structureKey) ?? []
    const expanded = filtersActive.value
      ? childRows.some(child => included.has(child.structureKey))
      : expandedStructurePaths.value.has(node.structureKey)
    result.push({ row: node.row, index: node.index, depth, hasChildren: childRows.length > 0, expanded, structureKey: node.structureKey })
    if (expanded) childRows.forEach(child => visit(child, depth + 1))
  }
  ;(children.get('') ?? []).forEach(node => visit(node, 0))
  return result
})
// 筛选和数量统计共用同一批配置行，包含折叠的子料。
const summaryMaterials = computed(() => {
  const displayRows = quantityDisplayRows.value
  const currentIds = new Set(displayRows.flatMap(operationItemIds))
  const otherRows = selectedVersionId.value === 'current' ? (configurationQuantityPreview.value ?? [...props.standard,...props.nonStandard,...props.electrical]).filter(row=>row.kind!==kind.value && row.id && !currentIds.has(row.id)) : []
  const groups = buildBomConfigurationGroups([...displayRows,...otherRows], relationCompleteness.value?.mainMaterials ?? [], kitGroupRow, row => row.isPublishedInBom === false ? '未发布' : rowPublishedVersion(row))
    .filter(group=>[...group.consumed].some(row=>operationItemIds(row).some(id=>currentIds.has(id))))
  const consumed = new Set(groups.flatMap(group => [...group.consumed]))
  for (const group of groups) {
    group.row._configurationOutside = !group.kit && !operationItemIds(group.row).some(id=>currentIds.has(id))
    const allChildren=group.children.length
    group.children = group.children.filter(row=>operationItemIds(row).some(id=>currentIds.has(id)))
    group.row._configurationOtherChildren=allChildren-group.children.length
    const published=group.row.isPublishedInBom===true || group.row.displayRevision && group.row.displayRevision!=='未发布'
    group.row._configurationChanged=!!published && (!!configurationQuantityChanges.value[group.key]
      || [group.row,...group.children].some(row=>row.isPublishedInBom===false || comparison.value.entries.get(comparisonRowReference(row))?.status==='Modified'))
  }
  return { displayRows, groups, consumed }
})

// A parent row represents exactly one publication state and one accessory recipe.
const summaryTreeRows = computed<BomRowEntry[]>(() => {
  if (comparisonFilter.value === 'Removed' && removedScope.value === 'History' && !isSourceView.value) return removalHistory.value
    .filter(entry => rowMatchesSearchFilters(entry.item))
    .map(entry => ({ row: entry.item, index: -1, depth: 0, hasChildren: false, expanded: false, structureKey: entry.key }))
  if(comparisonFilter.value==='Removed' && !isSourceView.value)return comparison.value.removed.filter(rowMatchesSearchFilters)
    .map(row=>({row,index:-1,depth:0,hasChildren:false,expanded:false,structureKey:'removed:'+comparisonRowReference(row)}))
  if(isSourceView.value)return filteredRows.value.map(({row,index})=>({row,index,depth:0,hasChildren:false,expanded:false,structureKey:rowSelectionKey(row)??'row:'+index}))
  const { displayRows, groups, consumed } = summaryMaterials.value
  const childrenByRoot = new Map<BomRowEntry, BomRowEntry[]>()
  const entries: BomRowEntry[] = []
  for (const group of groups) {
    const visibleChildren = showExceptionsOnly.value || pendingFilter.value ? group.children.filter(rowMatchesFilters) : group.children
    const matchesParent = rowMatchesFilters(group.row)
    if (!matchesParent && (showExceptionsOnly.value ? !visibleChildren.length : !group.children.some(rowMatchesFilters))) continue
    const key = 'configuration:' + group.key
    const expanded = visibleChildren.length > 0 && (filtersActive.value || expandedBomGroups.value.has(key))
    const root: BomRowEntry = { row: group.row, index: -1, depth: 0, hasChildren: visibleChildren.length > 0, expanded,
      structureKey: key, kitGroup: group.kit, relationGroup: !group.kit, childCount: group.children.length }
    entries.push(root)
    if (expanded) childrenByRoot.set(root, visibleChildren.map((row, index) => ({
      row, index: -1, depth: 1, hasChildren: false, expanded: false, structureKey: key + ':child:' + index,
    })))
  }
  const originalIndexes = new Map<BomItem['id'], number>()
  if (configurationQuantityPreview.value) rows.value.forEach((row, index) => {
    if (!originalIndexes.has(row.id)) originalIndexes.set(row.id, index)
  })
  displayRows.forEach((row, index) => {
    if (!consumed.has(row) && rowMatchesFilters(row)) entries.push({
      row, index: configurationQuantityPreview.value ? originalIndexes.get(row.id) ?? -1 : index, depth: 0,
      hasChildren: false, expanded: false, structureKey: rowSelectionKey(row) ?? 'row:' + index,
    })
  })
  entries.sort((left, right) => left.row.sequence - right.row.sequence)
  return childrenByRoot.size ? entries.flatMap(root => [root, ...(childrenByRoot.get(root) ?? [])]) : entries
})
function finishConfigurationQuantityConfirmation(confirmed:boolean) {
  configurationQuantityConfirmation.value=null
  const resolve=configurationQuantityResolver;configurationQuantityResolver=null;resolve?.(confirmed)
}
const configurationRowIndexes = computed(() => {
  const mains = new Map<string, number[]>(), kits = new Map<string, number[]>()
  function add(index: Map<string, number[]>, id: string, position: number) {
    const positions = index.get(id)
    if (positions) positions.push(position)
    else index.set(id, [position])
  }
  rows.value.forEach((item, position) => {
    for (const id of operationItemIds(item)) add(mains, id, position)
    if (item.engineeringKitReferenceId) add(kits, item.engineeringKitReferenceId, position)
  })
  return { mains, kits }
})
function configurationSelectionKeys(row: EditableBomRow) {
  const positions = new Set<number>(), references = new Set(row._kitReferenceIds)
  if (row.engineeringKitReferenceId) references.add(row.engineeringKitReferenceId)
  for (const member of row._quantityMembers ?? []) {
    for (const position of configurationRowIndexes.value.mains.get(member.mainBomItemId) ?? []) {
      positions.add(position)
      const refId = rows.value[position]!.engineeringKitReferenceId
      if (refId) references.add(refId)
    }
  }
  for (const id of references) {
    for (const position of configurationRowIndexes.value.kits.get(id) ?? []) positions.add(position)
  }
  return [...new Set([...positions].sort((a, b) => a - b).flatMap(position => {
    const key = rowSelectionKey(rows.value[position]!)
    return key ? [key] : []
  }))]
}
function canSelectConfiguration(row:EditableBomRow) {
  return !row._configurationOutside && configurationSelectionKeys(row).length>0
}
function selectConfiguration(row:EditableBomRow,checked:boolean) {
  const keys=configurationSelectionKeys(row)
  selectedIds.value=checked?[...new Set([...selectedIds.value,...keys])]:selectedIds.value.filter(id=>!keys.includes(id))
}
function changeConfigurationSelection(row:EditableBomRow,event:Event) {selectConfiguration(row,(event.target as HTMLInputElement).checked)}
async function editConfigurationMain(row:EditableBomRow) {selectConfiguration(row,true);await withUnlockedSelection(openBatchEditor)}
async function commitConfigurationQuantity() {
  const edit=configurationQuantityEditing.value
  if(!edit)return
  configurationQuantityEditing.value=null
  const row=edit.row, quantity=Number(edit.value), key=row._configurationKey
  if (rejectReleaseLocked([row])) return
  if(String(edit.value).trim()===''){ElMessage.warning('请输入汇总数量，原数量保持不变。');return}
  if(!key || quantity===row.quantity)return
  if(!Number.isFinite(quantity)||quantity<0 || (row.engineeringKitReferenceId || requiresWholeQuantity(row.unit)) && !Number.isInteger(quantity)){
    ElMessage.warning('数量必须大于或等于0；计件物料和整套数量必须填写整数。');return
  }
  if(!props.projectId || !props.token)return
  const request=++configurationQuantityRequest, project=props.projectId
  const previous=configurationQuantityChanges.value[key]
  const members=row._quantityMembers ?? []
  const draftReferences=[...new Set(members.filter(member=>rows.value.some(item=>!item.id && item.engineeringKitReferenceId===member.mainBomItemId)).map(member=>member.mainBomItemId))]
  const draftRows=rows.value.filter(item=>!item.id && draftReferences.includes(item.engineeringKitReferenceId ?? ''))
  const draftQuantity=draftReferences.reduce((sum,reference)=>sum+kitGroupRow(draftRows.find(item=>item.engineeringKitReferenceId===reference)!).quantity,0)
  const savedMembers=previous?.members ?? members.filter(member=>!draftReferences.includes(member.mainBomItemId))
  const savedCurrent=previous?.quantity ?? row.quantity-draftQuantity
  const savedTarget=draftRows.length?Math.min(quantity,savedCurrent):quantity
  const draftTarget=draftRows.length?Math.max(0,quantity-savedCurrent):0
  const command:BomConfigurationQuantityChange={members:savedMembers,quantity:savedTarget,expectedQuantity:previous?.expectedQuantity ?? savedCurrent,confirmed:true}
  const next={...configurationQuantityChanges.value}
  if(savedMembers.length && (previous || savedTarget!==savedCurrent))next[key]=command
  if(previous && !draftRows.length && quantity===previous.expectedQuantity)delete next[key]
  const retainedReference=draftTarget>0?draftReferences[0]:undefined
  const localChanges=draftRows.map(item=>{
    const sets=kitGroupRow(item).quantity
    const target=item.engineeringKitReferenceId===retainedReference?Number((item.quantity/sets*draftTarget).toFixed(4)):0
    return {row:item,target}
  })
  try {
    const preview=Object.keys(next).length?await previewBomConfigurationQuantity(project,Object.values(next),props.token):{items:null,changes:[],confirmationToken:undefined}
    if(request!==configurationQuantityRequest || props.projectId!==project)return
    const localDifferences=localChanges.filter(change=>change.row.quantity!==change.target).map(change=>({materialCode:change.row.drawingNumber,materialName:change.row.name,
      before:change.row.quantity,after:change.target,isAccessory:false,unit:change.row.unit}))
    configurationQuantityConfirmation.value={changes:[...preview.changes,...localDifferences],name:[row.drawingNumber,row.name,row._configurationName].filter(Boolean).join(' · '),before:row.quantity,after:quantity}
    const confirmed=await new Promise<boolean>(resolve=>{configurationQuantityResolver=resolve})
    if(!confirmed || props.projectId!==project)return
    for(const change of localChanges)if(change.target>0){change.row.quantity=change.target;markStagedEdits(change.row,['quantity'])}
    const removed=new Set(localChanges.filter(change=>change.target===0).map(change=>change.row))
    const removedKeys=new Set([...removed].map(rowSelectionKey))
    rows.value=rows.value.filter(item=>!removed.has(item))
    stagedEditKeys.value=new Set([...stagedEditKeys.value].filter(value=>!removedKeys.has(value.slice(0,value.lastIndexOf(':')))))
    if(localChanges.length)resequence()
    configurationQuantityChanges.value=Object.fromEntries(Object.entries(next).map(([key,command])=>[key,{...command,...(preview.confirmationToken?{confirmationToken:preview.confirmationToken}:{})}]))
    configurationQuantityPreview.value=preview.items
  } catch(error) {
    if(error && typeof error==='object' && 'status' in error && error.status===409){configurationQuantityChanges.value={};configurationQuantityPreview.value=null;emit('materialRelationsApplied')}
    ElMessage.error(userErrorMessage(error instanceof Error?error.message:'配件数量核对失败，请重试。'))
  }
}
onBeforeUnmount(()=>finishConfigurationQuantityConfirmation(false))
function clickBomGroupRow(event: MouseEvent, hasChildren: boolean, key: string) {
  if (displayMode.value !== 'Summary' || !hasChildren) return
  if (event.target instanceof Element && event.target.closest('button,input,select,textarea,a')) return
  toggleBomGroup(key)
}
function toggleBomGroup(key: string) {
  const next = new Set(expandedBomGroups.value)
  if (next.has(key)) next.delete(key); else next.add(key)
  expandedBomGroups.value = next
}
function kitGroupRow(source: BomItem): EditableBomRow {
  const kit = kitReferenceItems.value.find(item => item.id === source.engineeringKitId || item.code === source.engineeringKitCode)
  const revision = kit?.revisions.find(item => item.id === source.engineeringKitRevisionId)
  const component = revision?.components.find(item => item.id === source.engineeringKitComponentId)
  const quantity = component?.quantity ? source.quantity / component.quantity : relationCheckByMainId.value.get(source.engineeringKitReferenceId ?? '')?.mainQuantity ?? 0
  return { ...source, drawingNumber: source.engineeringKitCode ?? '', name: kit?.name ?? '套件资料待加载',
    specification: kit?.model ?? '', brand: kit?.brand ?? '', remark: kit?.description ?? '', quantity,
    relationAllocations: source.engineeringKitRelationAllocations }
}
const displayedBomColumns = computed(() => orderColumns(bomColumnDefinitions, bomColumnOrder.value)
  .filter(column => isBomColumnVisible(column.key) && (!column.quantityField || hasCurrentQuantities.value)
    && (column.key !== 'impact' || !isSourceView.value && !isWearPartView.value)))
function groupParentValue(row: EditableBomRow, key: BomColumnKey, kit: boolean, childCount: number) {
  if (key === 'kind') return kit ? '料品套件' : row._quantityMembers ? rowKindLabel(row) : '配套主料'
  if (key === 'revision') {
    const members = kit ? rows.value.filter(item => row._kitReferenceIds?.includes(item.engineeringKitReferenceId ?? '')
      || item.engineeringKitReferenceId === row.engineeringKitReferenceId) : [row]
    return [...new Set(members.map(rowPublishedVersion))].join('、') || '未发布'
  }
  if (key === 'quantity') return kit ? (row.quantity > 0 ? formatQuantity(row.quantity) + ' 套' : '—') : formatQuantity(row.quantity)
  if (key === 'issue' && !kit && historicalRestriction(row)) return historicalRestrictionMessage(row)
  if (key === 'issue' && row._configurationName) {
    const origin = !kit && !row._configurationOutside && !isWearPartView.value ? inventoryReplacementNote(row) : ''
    return row._configurationName
      + (row._configurationChanged?' · 有修改，待重新发布':'')
      + (row._configurationOutside ? ' · 主物料在其他分类' : '')
      + (row._configurationChildrenSeparate?' · 子料配套另列':'')
      + (row._configurationOtherChildren?' · 其他分类配件 '+row._configurationOtherChildren+' 项':'')
      + (row.bomPublishedVersion && row.bomPublishedVersion!==row.displayRevision?' · '+(row.bomPublishedVersion.startsWith('待核对:')?'发布版本待核对':'BOM '+row.bomPublishedVersion):'')
      + (row._configurationKitComponent ? ' · 套件子料 '+row.engineeringKitCode : kit ? ' · 套件 V' + String(row.engineeringKitVersionNumber ?? 1).padStart(2, '0') : '')
      + (origin ? ' · ' + origin : '')
  }
  if (key === 'issue') return kit ? childCount + ' 项子料及配套 · 套件 V' + String(row.engineeringKitVersionNumber ?? 1).padStart(2, '0') : '主物料在其他分类 · 配套 ' + childCount + ' 项'
  return ['drawingNumber', 'name', 'specification', 'brand', 'remark'].includes(key) ? String(row[key as keyof BomItem] ?? '—') : '—'
}
let kitMetadataRequest = 0
watch(() => [props.projectId, props.token, props.active, ...props.standard, ...props.nonStandard, ...props.electrical], async () => {
  const request = ++kitMetadataRequest
  if (props.active === false || !props.token || ![...props.standard, ...props.nonStandard, ...props.electrical].some(row => row.engineeringKitId || row.engineeringKitCode)) return
  try {
    const kits = await listEngineeringKits(props.token, true)
    if (request === kitMetadataRequest) kitReferenceItems.value = kits
  } catch { /* Keep the BOM available; missing kit metadata remains explicit in the parent row. */ }
}, { immediate: true })
const displayEntries = computed<BomRowEntry[]>(() => comparisonFilter.value !== 'Removed' && displayMode.value === 'Structure' ? structureRows.value : summaryTreeRows.value)
const bomPageCount = computed(() => Math.max(1, Math.ceil(displayEntries.value.length / bomPageSize.value)))
const pagedRows = computed<BomRowEntry[]>(() => {
  const start = (bomPage.value - 1) * bomPageSize.value
  const entries = displayEntries.value.slice(start, start + bomPageSize.value)
  return displayMode.value === 'Summary' && quickEntryRow.value && canShowQuickEntry.value && !showExceptionsOnly.value
    ? [{ row: quickEntryRow.value, index: rows.value.length, depth: 0, hasChildren: false, expanded: false, structureKey: rowSelectionKey(quickEntryRow.value) ?? `row:${rows.value.length}` }, ...entries]
    : entries
})
const bomViewport = ref<HTMLElement | null>(null)
const windowFlatPage = computed(() => pagedRows.value.length > minimumWindowedRows && displayMode.value === 'Summary'
  && pagedRows.value.every(entry => !entry.depth && !entry.hasChildren && !entry.kitGroup && !entry.relationGroup
    && (entry.row._quickEntry || entry.row.id && !entry.row._configurationChild)))
const windowSummaryPage = computed(() => windowFlatPage.value || displayMode.value === 'Summary'
  && pagedRows.value.length > minimumWindowedRows && pagedRows.value.some(entry => entry.kitGroup || entry.relationGroup))
const rowWindow = useTableRowWindow(bomViewport, bomTable, pagedRows, windowSummaryPage)
watch([bomPage, bomPageSize, kind], rowWindow.resume)
const componentBomChoices = shallowRef<ComponentBomMatch[]>([])
const componentBomHighlight = ref('')
const sourceComponentTarget = shallowRef<ComponentBomMatch>()
const componentBomLabels: Record<BomKind, string> = { Standard: '标准件', NonStandard: '非标件', Unclassified: '源数据', Electrical: '电气件' }
let componentBomResize: ResizeObserver | undefined

function stopComponentBomAutoScroll() {
  componentBomResize?.disconnect()
  componentBomResize = undefined
}

watch([componentBomHighlight, bomViewport, bomTable], ([key, host, table]) => {
  stopComponentBomAutoScroll()
  if (!key || !host || !table) return
  const reveal = () => {
    const row = table.querySelector('tr[data-component-bom-current]')
    if (!row) return
    const bounds = row.getBoundingClientRect()
    const viewport = host.getBoundingClientRect()
    if (bounds.top < viewport.top || bounds.bottom > viewport.top + host.clientHeight)
      host.scrollTop += bounds.top - viewport.top - (host.clientHeight - bounds.height) / 2
  }
  reveal()
  if (typeof ResizeObserver === 'undefined') return
  componentBomResize = new ResizeObserver(reveal)
  componentBomResize.observe(host)
  componentBomResize.observe(table)
}, { flush: 'post' })
onBeforeUnmount(stopComponentBomAutoScroll)

watch([() => props.active, () => props.projectId, kind, selectedVersionId], () => {
  componentBomHighlight.value = ''
  componentBomChoices.value = []
  if (!props.active || kind.value !== 'Source') sourceComponentTarget.value = undefined
})
watch(() => props.requestedComponentBom, async request => {
  if (!request) return
  await nextTick()
  if (props.requestedComponentBom !== request) return
  emit('componentBomHandled')
  if (!props.active || request.projectId !== props.projectId) return
  if (request.matches.length === 1) void locateComponentBomRow(request.matches[0]!)
  else componentBomChoices.value = request.matches
}, { immediate: true, flush: 'post' })
watch([sourceComponentTarget, () => props.sourceDataLoaded, () => props.sourceDataError], ([target, loaded, error]) => {
  if (!props.active || kind.value !== 'Source' || !target || (!loaded && !error)) return
  sourceComponentTarget.value = undefined
  if (!error) void revealComponentBomRow(target)
}, { flush: 'post' })

async function locateComponentBomRow(target: ComponentBomMatch) {
  componentBomChoices.value = []
  const projectId = props.projectId
  const view = target.kind === 'Unclassified' ? 'Source' : target.kind
  await requestKind(view)
  if (!props.active || projectId !== props.projectId || kind.value !== view) return
  if (view === 'Source') {
    sourceComponentTarget.value = target
    return
  }
  await revealComponentBomRow(target)
}

async function revealComponentBomRow({ item }: ComponentBomMatch) {
  const projectId = props.projectId
  const view = kind.value
  closeReleaseComparison()
  selectedVersionId.value = 'current'
  if (view === 'Source') {
    assemblyScope.value = ''
    displayMode.value = 'Structure'
  }
  clearFilters()
  await nextTick()
  if (!props.active || projectId !== props.projectId || kind.value !== view) return
  if (view === 'Source') {
    const source = rows.value.find(row => row.id === item.id) ?? item
    const parts = normalizedStructurePath(source).split('/')
    expandedStructurePaths.value = new Set([...expandedStructurePaths.value, ...parts.map((_, i) => parts.slice(0, i).join('/'))])
  }
  const matches = (row: EditableBomRow) => row.id === item.id || operationItemIds(row).includes(item.id)
  if (displayMode.value === 'Summary') {
    const groups = summaryMaterials.value.groups.filter(group => group.children.some(matches))
    if (groups.length) expandedBomGroups.value = new Set([...expandedBomGroups.value, ...groups.map(group => 'configuration:' + group.key)])
  }
  const entries = displayEntries.value
  const index = [entries.findIndex(entry => entry.row.id === item.id && !entry.hasChildren),
    entries.findIndex(entry => entry.row.id === item.id),
    entries.findIndex(entry => matches(entry.row))].find(position => position >= 0) ?? -1
  if (index < 0) {
    ElMessage.warning('工作 BOM 已更新，当前列表中找不到对应行，请返回图档重新定位。')
    return
  }
  const entry = entries[index]!
  componentBomHighlight.value = entry.structureKey
  bomPage.value = Math.floor(index / bomPageSize.value) + 1
}

const flatPageScope = computed(() => [props.projectId, props.token, kind.value, selectedVersionId.value] as const)
type FlatPageKeys = { page: number; scope: typeof flatPageScope.value; keys: Map<string, symbol> }
const flatPageKeys = computed<FlatPageKeys>(previous => {
  const page = bomPage.value
  const scope = flatPageScope.value
  const keys = new Map<string, symbol>()
  if (windowFlatPage.value) {
    const ids = new Set(pagedRows.value.flatMap(({ row }) => row.id ? [row.id] : []))
    const prior = previous?.scope === scope ? previous.keys : undefined
    // Keep existing identities during sorting/filtering. Only retired, unfocused page rows can be rebound.
    const reusable = prior && previous?.page !== page && !bomTable.value?.contains(document.activeElement)
      ? [...prior].filter(([id]) => !ids.has(id)).map(([, key]) => key) : []
    let slot = 0
    for (const id of ids) keys.set(id, prior?.get(id) ?? reusable[slot++] ?? Symbol())
  }
  return { page, scope, keys }
})
const selectableIds = computed(() => pagedRows.value.flatMap(({ row, kitGroup, relationGroup }) => {
  if(row._configurationChild)return []
  if (kitGroup || relationGroup) return canSelectConfiguration(row)?configurationSelectionKeys(row):[]
  const key = rowSelectionKey(row)
  return key ? [key] : []
}))
const selectedRows = computed(() => {
  const keys = new Set(selectedIds.value)
  return rows.value.filter(row => keys.has(rowSelectionKey(row) ?? ''))
})
function quantityTotalKey(row: BomItem, codedAttributeKeys?: Map<string, string>) {
  return summaryAggregationKey(row, codedAttributeKeys) || comparisonMaterialKey(row, 'Summary')
}

function buildQuantityTotals(items: BomItem[]) {
  const totals = new Map<string, number>()
  const codedAttributeKeys = buildCodedAttributeKeys(items)
  items.forEach(row => {
    const key = quantityTotalKey(row, codedAttributeKeys)
    if (!key) return
    totals.set(key, (totals.get(key) ?? 0) + Number(row.quantity))
  })
  return totals
}

const bomQuantityTotals = computed(() => buildQuantityTotals(quantityDisplayRows.value.filter(row => !row._quickEntry)))
const sourceQuantityTotals = computed(() => buildQuantityTotals(sourceDataRows.value))
const publishedQuantityItems = computed(() => {
  if (usesMergedBomStatus()) {
    const release = selectedVersion.value?.state === 'Released' ? props.releasePackages.find(item => item.state === '已发布'
      && [item.standardBomVersionId, item.nonStandardBomVersionId, item.electricalBomVersionId].includes(selectedVersion.value!.id))
      : selectedVersionId.value === 'current' ? previousReleaseBaseline(kind.value, null, props.releasePackages, true) : undefined
    const totals = release?.setSelection?.demandQuantities
    if (release && totals) {
      const items = kind.value === 'Standard' ? release.standardBomSnapshot
        : kind.value === 'NonStandard' ? release.nonStandardBomSnapshot : release.electricalBomSnapshot
      const early = selectedVersionId.value === 'current' && kind.value === 'Standard'
        ? publishedStandardLongLeadPackages.value.flatMap(item => item.standardBomSnapshot) : []
      return [...items.map(row => ({ ...row, quantity: totals[row.id ?? ''] ?? row.quantity })), ...early]
    }
  }
  if (selectedVersion.value?.state === 'Released') return selectedVersion.value.items
  if (selectedVersionId.value !== 'current' || kind.value !== 'Standard')
    return comparisonBaseline.value?.items ?? []
  return publishedStandardBaselineItems.value
})
const publishedQuantityTotals = computed(() => buildQuantityTotals(
  publishedQuantityItems.value.filter(item => !item.manuallyExcluded && !item.pendingClassification),
))
const bomQuantityKeys = computed(() => buildCodedAttributeKeys(rows.value.filter(row => !row._quickEntry)))
const sourceQuantityKeys = computed(() => buildCodedAttributeKeys(sourceDataRows.value))
const publishedQuantityKeys = computed(() => buildCodedAttributeKeys(
  publishedQuantityItems.value.filter(item => !item.manuallyExcluded && !item.pendingClassification),
))
const rawSourceIdsByMaterial = computed(() => {
  const grouped = new Map<string, string[]>()
  for (const item of rawSourceRows.value) {
    if (!item.id) continue
    const key = quantityAggregationKey(item)
    if (!key) continue
    const ids = grouped.get(key)
    if (ids) ids.push(item.id)
    else grouped.set(key, [item.id])
  }
  return grouped
})

function operationItemIds(row: EditableBomRow) {
  if (isMaterialCopy(row)) return row.summaryItemIds?.length ? row.summaryItemIds : row.id ? [row.id] : []
  if (displayMode.value === 'Structure') return row.id ? [row.id] : []
  if (row.summaryItemIds?.length) return row.summaryItemIds
  if (row._sourceItemIds?.length) return row._sourceItemIds
  // 新增行没有已有实例，不能按同料号借用其他行的ID和修改标记。
  if (!row.id) return []
  const materialKey = quantityAggregationKey(row)
  if (!materialKey) return row.id ? [row.id] : []
  return rawSourceIdsByMaterial.value.get(materialKey) ?? []
}
const selectedPersistedIds = computed(() => [...new Set(selectedRows.value.flatMap(operationItemIds))])
const hasSelectedCopy = computed(() => selectedRows.value.some(isMaterialCopy))
const publishedNonStandardById = computed(() => {
  const baseline = previousReleaseBaseline('NonStandard', null, props.releasePackages)
  const frozen = baseline?.nonStandardBomSnapshot ?? (props.releasePackages.length ? [] :
    categoryVersions.value.find(version => version.kind === 'NonStandard' && version.state === 'Released')?.items ?? [])
  const byId = new Map<string, BomItem>()
  for (const item of frozen) {
    for (const id of [item.id, item.releaseTrackingId, ...item.summaryItemIds ?? []]) if (id) byId.set(id, item)
  }
  return byId
})
function publishedNonStandardItem(row: EditableBomRow) {
  for (const id of [row.id, row.releaseTrackingId, ...operationItemIds(row)]) {
    const item = id && publishedNonStandardById.value.get(id)
    if (item && isMaterialCopy(item) === isMaterialCopy(row)) return item
  }
}
const copySource = computed(() => {
  if (!canCopyMaterial.value || selectedRows.value.length !== 1) return
  const row = selectedRows.value[0]
  if (!row?.id || !row.sourceDocumentId || isMaterialCopy(row) || row.pendingRemoval || row.manuallyExcluded
    || row.releaseExcluded || row.pendingClassification || row.manualUnmatched || row.engineeringKitReferenceId || row.nameplateContent) return
  const document = props.documents.find(document => document.id === row.sourceDocumentId)
  if (document && document.kind !== 'Part') return
  const frozen = publishedNonStandardItem(row)
  if (!frozen || !frozen.drawingNumber?.trim() || frozen.sourceDocumentId !== row.sourceDocumentId
    || frozen.sourceConfiguration !== row.sourceConfiguration
    || frozen.drawingNumber.trim().toUpperCase() !== row.drawingNumber.trim().toUpperCase()) return
  if (!drawingsFor(row).some(candidate => candidate.drawingDocumentId)
    && !props.documentRelations.some(link => link.modelDocumentId === row.sourceDocumentId)) return
  return { ...frozen, id: row.id }
})
const copyDisabledReason = computed(() => {
  if (!props.token || !props.projectId) return '请先登录并打开项目'
  if (props.pending || automaticSavePending.value || hasStagedEdits.value || editingCell.value) return '请先完成并保存当前编辑'
  if (selectedRows.value.length === 1 && rowLock(selectedRows.value[0]!)) return releaseLockHint(rowLock(selectedRows.value[0]!))
  if (hasSelectedCopy.value) return '请从已发布的原件复制新物料'
  if (!copySource.value) return '请选择一条已正式发布且已关联图纸的非标件原件'
  return ''
})
const copyingMaterial = ref(false)
const newlyCopiedId = ref('')
watch([() => props.projectId, () => props.token, kind], () => {
  copyingMaterial.value = false
  newlyCopiedId.value = ''
})
watch(copySource, source => { if (!source) copyingMaterial.value = false })
function onMaterialCopied(item: BomItem) {
  copyingMaterial.value = false
  newlyCopiedId.value = item.id ?? ''
  selectedIds.value = []
  ElMessage.success('已新增复制件。同版不同工艺的物料可一起增补发布。')
  emit('materialCodeChanged')
}
function copyCellLocked(row: EditableBomRow, field: BomColumnKey) {
  if (!isMaterialCopy(row)) return false
  if (['kind', 'drawingNumber', 'brand', 'wearPart', 'impact'].includes(field)) return true
  return ['name', 'specification', 'material', 'surfaceTreatment', 'heatTreatment', 'remark'].includes(field)
    && Boolean(row.drawingNumber.trim() || row.isPublishedInBom || publishedNonStandardItem(row))
}
function copyCellValue(row: BomItem, key: BomColumnKey) {
  if (key === 'kind') return rowKindLabel(row)
  if (key === 'drawingNumber') return row.drawingNumber || '待分配料号'
  return displayValue(row[key as EditableBomField])
}
const addingSpareParts = ref(false)
const sparePartMessage = ref('')
watch([() => props.projectId, kind, selectedVersionId], () => { sparePartMessage.value = '' })
async function addSelectedSpareParts() {
  if (!canSelectSpareParts.value || addingSpareParts.value || !props.projectId || !props.token) return
  const projectId = props.projectId
  const versionId = selectedVersion.value?.id
  const itemIds = versionId ? [...new Set(selectedRows.value.flatMap(row => row.summaryItemIds ?? (row.id ? [row.id] : [])))] : selectedPersistedIds.value
  if (!itemIds.length) { sparePartMessage.value = '请先保存 BOM 并选择零件，无需发布。'; return }
  addingSpareParts.value = true
  sparePartMessage.value = ''
  try {
    const result = await requestJson<{ added: number }>('/api/spare-parts/from-bom', { method: 'POST',
      body: JSON.stringify({ projectId, kind: kind.value, versionId, itemIds }) }, props.token)
    if (props.projectId === projectId) sparePartMessage.value = result.added ? '已加入 ' + result.added + ' 项备件。' : '所选物料已加入备品备件。'
  } catch (error) {
    if (props.projectId === projectId) sparePartMessage.value = error instanceof Error && /[\u4e00-\u9fff]/.test(error.message)
      ? error.message : '加入备件失败，请刷新后重试。'
  } finally { addingSpareParts.value = false }
}
// 需要申请正式料号的行：没有料号、料号不在料品主档里，或主档记录已归档/未批准（型号品牌不一致应改用“引用物料”）。
const selectedStandardItemsNeedingMaterialCode = computed(() => supportsMaterialCodes.value
  ? selectedRows.value.filter(item => {
      const resolution = materialResolution(item)
      const status = resolution?.status
      if (status === 'ApplicationPending' || status === 'ApplicationApproved'
        || materialApplicationProblems(item).some(problem => problem.label !== '料号申请受阻')) return false
      const masterStateIssue = Boolean(resolution?.issues?.length)
        && (resolution!.issues ?? []).every(issue => issue === '料品主档已归档' || issue === '料品主档尚未批准')
      return Boolean(item.id) && (!item.drawingNumber.trim() || status === 'CodeNotFound' || (status === 'ValidationFailed' && masterStateIssue))
    })
  : [])
const hasSelectedDraftRows = computed(() => selectedRows.value.some(item => !item.id))
const hasSelectedKitRows = computed(() => selectedRows.value.some(item => !!item.engineeringKitReferenceId))
const selectedKitReferenceIds = computed(() => [...new Set(selectedRows.value.flatMap(item => item.engineeringKitReferenceId ? [item.engineeringKitReferenceId] : []))])
const canSetNoPublish = computed(() => selectedRows.value.length > 0
  && !hasStagedEdits.value
  && !hasSelectedDraftRows.value
  && selectedRows.value.every(item => !item.releaseExcluded && !item.releaseConfirmation && !!item.releaseReviewTokens))
const canRestorePublish = computed(() => selectedRows.value.length > 0
  && !hasStagedEdits.value
  && !hasSelectedDraftRows.value
  && selectedRows.value.every(item => !!item.releaseConfirmation))
const selectedPublishConfirmed = computed(() => selectedRows.value.length > 0 && selectedRows.value.every(item => !!item.releaseConfirmation))
const mixedPublishConfirmation = computed(() => selectedRows.value.some(item => !!item.releaseConfirmation)
  && selectedRows.value.some(item => !item.releaseConfirmation))
const canRestoreLegacyExclusion = computed(() => selectedRows.value.length > 0
  && !hasStagedEdits.value && !hasSelectedDraftRows.value
  && selectedRows.value.every(item => item.releaseExcluded))
const filteredKitReferenceItems = computed(() => {
  const query = kitReferenceQuery.value.trim().toLocaleLowerCase()
  return query ? kitReferenceItems.value.filter(item => `${item.code ?? ''} ${item.model ?? ''} ${item.name} ${item.brand ?? ''} ${item.description ?? ''}`.toLocaleLowerCase().includes(query)) : kitReferenceItems.value
})
const selectedEngineeringKit = computed(() => kitReferenceItems.value.find(item => item.id === selectedKitId.value))
const selectedEngineeringKitRevision = computed(() => selectedEngineeringKit.value?.revisions.find(item => item.id === selectedEngineeringKit.value?.currentReleasedRevisionId))
const recycleBinRows = computed(() => [
  mechanicalVisible.value ? props.standard : [], mechanicalVisible.value ? props.nonStandard : [],
  mechanicalVisible.value ? props.unclassified : [], electricalVisible.value ? props.electrical : []]
  .flatMap((items, index) => isSourceView.value || isOverviewView.value || ['Standard', 'NonStandard', 'Unclassified', 'Electrical'][index] === kind.value
    ? aggregateSourceRows(items.filter(item => item.id && item.manuallyExcluded)) : [])
  .sort((left, right) => (right.deletedAt ?? '').localeCompare(left.deletedAt ?? '') || left.sequence - right.sequence))
function recycleOperationIds(ids: string[]) {
  const selected = new Set(ids)
  return recycleBinRows.value.filter(item => item.id && selected.has(item.id))
    .flatMap(item => item.summaryItemIds ?? item._sourceItemIds ?? (item.id ? [item.id] : []))
}
const recycleBinAllSelected = computed(() => recycleBinRows.value.length > 0 && recycleBinRows.value.every(item => item.id && recycleBinSelectedIds.value.includes(item.id)))
const recycleBinManualSelectedIds = computed(() => {
  const manualIds = new Set(recycleBinRows.value.flatMap(item => !item.sourceDocumentId && item.id ? [item.id] : []))
  return recycleBinSelectedIds.value.filter(itemId => manualIds.has(itemId))
})
const allRowsSelected = computed(() => selectableIds.value.length > 0 && selectableIds.value.every(id => selectedIds.value.includes(id)))
const batchFieldCount = computed(() => Object.entries(batchDraft.value).filter(([key, value]) => key.endsWith('Enabled') && value).length)
const retainableSelectedRows = computed(() => selectedRows.value.filter(row => row.id && (row.pendingRemoval || row.manualUnmatched)))
const hasRetainableSelection = computed(() => retainableSelectedRows.value.length > 0)
const canRetainSelected = computed(() => selectedRows.value.length > 0 && retainableSelectedRows.value.length === selectedRows.value.length)
const canConfirmDeleteSelected = computed(() => selectedRows.value.length > 0 && selectedRows.value.every(row => row.pendingRemoval || row.manualUnmatched))
const canRestoreSourceSelected = computed(() => selectedRows.value.length > 0
  && (kind.value === 'Standard' || kind.value === 'NonStandard')
  && selectedRows.value.every(row => row.sourceDocumentId && !isMaterialCopy(row)))
const filtersActive = computed(() => !!pendingFilter.value || !!searchQuery.value.trim() || kindFilter.value !== 'All' || !!brandFilter.value || !!materialFilter.value || showPendingOnly.value || showExceptionsOnly.value || comparisonFilter.value !== 'All')
const allowedReleaseScopes = computed<Array<Exclude<ReleaseScope, 'LegacyCombined'>>>(() => releaseKind.value === 'Standard'
  ? ['StandardLongLead', 'StandardFormal', 'StandardSupplement']
  : releaseKind.value === 'NonStandard' ? ['NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement']
    : releaseKind.value === 'Electrical' ? ['ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement'] : [])
const hasCurrentReleaseBaseline = computed(() => hasHistoryForKind(releaseKind.value)
  || !!previousReleaseBaseline(releaseKind.value, null, props.releasePackages))
const shouldShowDrawingApprovalStatus = computed(() => releaseKind.value === 'NonStandard' && !hasCurrentReleaseBaseline.value)
// 首次渲染就使用实际发布类型，避免已建立基准时误发长交期或正式发布的物料校验请求。
const preferredReleaseScope = computed<Exclude<ReleaseScope, 'LegacyCombined'> | undefined>(() => {
  if (setBatch.value) return setBatch.value.preview.scope as Exclude<ReleaseScope, 'LegacyCombined'>
  const [longLead, formal, supplement] = allowedReleaseScopes.value
  if (hasCurrentReleaseBaseline.value) return supplement
  return props.releasePackages.some(item => item.scope === longLead && item.state === '已发布') ? formal : longLead
})
const publishedLongLeadItems = computed(() => props.releasePackages
  .filter(item => item.scope === (releaseKind.value === 'NonStandard' ? 'NonStandardLongLead' : releaseKind.value === 'Electrical' ? 'ElectricalLongLead' : 'StandardLongLead') && item.state === '已发布')
  .flatMap(item => releaseKind.value === 'NonStandard' ? item.nonStandardBomSnapshot : releaseKind.value === 'Electrical' ? item.electricalBomSnapshot : item.standardBomSnapshot))
const materialReferencePageCount = computed(() => Math.max(1, Math.ceil(materialReferenceTotal.value / materialReferencePageSize.value)))
const categoryReleasePackages = computed(() => props.releasePackages
  .filter(item => {
    const view = releaseKind.value
    if (item.scope === 'LegacyCombined') return (view === 'Standard' || view === 'NonStandard' || view === 'Electrical') && canFinalizePackage(item, view)
    return allowedReleaseScopes.value.includes(item.scope) || view === 'NonStandard' && item.scope === 'Nameplate'
  })
  .sort((left, right) => (right.createdAt ?? '').localeCompare(left.createdAt ?? '')))
const selectedReleasePackage = computed(() => props.releasePackages.find(item => item.id === selectedReleasePackageId.value) ?? null)
const activeReleasePackages = computed(() => categoryReleasePackages.value.filter(item => item.state !== '已发布'))
const latestPublishedPackage = computed(() => categoryReleasePackages.value.find(item => item.state === '已发布'))
const selectedReleaseVersionId = computed(() => {
  const release = selectedReleasePackage.value
  if (!release) return undefined
  if (release.scope.startsWith('Electrical')) return release.electricalBomVersionId
  if (release.scope.startsWith('NonStandard') || release.scope === 'Nameplate') return release.nonStandardBomVersionId
  return release.standardBomVersionId
})
const selectedReleaseVersion = computed(() => props.versions.find(version => version.id === selectedReleaseVersionId.value))
const releaseVersions = computed(() => releaseKind.value === kind.value ? categoryVersions.value :
  props.versions.filter(item => item.kind === releaseKind.value).sort((a,b) => b.versionNumber - a.versionNumber))
const releaseMultiplier = computed(() => {
  const latest = releaseVersions.value[0]
  return latest?.isMultiplierOverridden || latest?.state === 'InReview' ? latest.wholeSetMultiplier ?? 1
    : props.project?.quantity ?? latest?.wholeSetMultiplier ?? 1
})
const previousReleaseVersion = computed(() => {
  const selected = selectedReleaseVersion.value
  if (!selected) return releaseVersions.value.find(version => version.state === 'Released')
  return releaseVersions.value.find(version => version.state === 'Released' && version.versionNumber < selected.versionNumber)
})
const previousReleaseBaselinePackage = computed(() => previousReleaseBaseline(releaseKind.value, selectedReleasePackage.value, props.releasePackages, true))
const previousReleaseVersionItems = computed(() => {
  const release = previousReleaseBaselinePackage.value
  return release ? releaseKind.value === 'Standard' ? release.standardBomSnapshot : releaseKind.value === 'NonStandard'
    ? release.nonStandardBomSnapshot : release.electricalBomSnapshot : previousReleaseVersion.value?.items ?? []
})
const previousReleaseVersionMultiplier = computed(() => previousReleaseBaselinePackage.value?.wholeSetMultiplier
  ?? previousReleaseVersion.value?.wholeSetMultiplier ?? 1)
// 工作区是汇总行，发布基线是结构实例；保留结构基线供审批，同时提供同粒度的比较行。
const previousReleaseSummaryItems = computed(() => aggregateSourceRows(previousReleaseVersionItems.value)
  .map(item => ({ ...item, summaryItemIds: item.summaryItemIds ?? item._sourceItemIds })))

async function openReleaseDrawer(releasePackageId = '', batch?: SetBatch) {
  releaseInfoOpen.value = false
  if (kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical') releaseCategory.value = kind.value
  else return
  if (!releaseTabs.value.includes(releaseCategory.value)) return
  const request = ++releaseDrawerRequest
  const { projectId, token } = props
  const bomKind = kind.value
  if (!releasePackageId && !batch && selectedRows.value.length && selectedRows.value.every(row => historicalRestriction(row))) {
    ElMessage.warning('所选物料均为已归档物料或虚拟件，仅保留历史基线，禁止采购和正式发布。')
    return
  }
  const itemIds = !releasePackageId && selectedIds.value.length ? [...selectedPersistedIds.value] : undefined
  if (bomKind === 'NonStandard') await refreshCurrentDrawingReviewCandidates()
  if (request !== releaseDrawerRequest || projectId !== props.projectId || token !== props.token || bomKind !== kind.value) return
  selectReleasePackage(releasePackageId)
  setBatch.value = batch
  releaseInitialBomItemIds.value = batch ? undefined : itemIds
  releaseDrawerOpen.value = true
}

function bomKindForReleaseScope(scope: string) {
  if (scope.startsWith('Standard')) return 'Standard' as const
  if (scope.startsWith('NonStandard') || scope === 'Nameplate') return 'NonStandard' as const
  if (scope.startsWith('Electrical')) return 'Electrical' as const
  return undefined
}


const materialResolutionByRow = new WeakMap<BomItem, ComputedRef<MaterialCodeResolution | undefined>>()
function materialResolution(row: BomItem) {
  let cached = materialResolutionByRow.get(row)
  if (!cached) {
    cached = computed(() => computeMaterialResolution(row))
    materialResolutionByRow.set(row, cached)
  }
  return cached.value
}

function computeMaterialResolution(row: BomItem) {
  const draftKey = (row as EditableBomRow)._clientKey
  if (!row.id && draftKey) {
    const resolution = materialCodeResolutions.value[draftKey]
    return resolvedMaterialSignatures.get(draftKey) === materialCodeSignature(row) ? resolution : undefined
  }
  const resolutions = operationItemIds(row as EditableBomRow)
    .map(itemId => materialCodeResolutions.value[itemId])
    .filter((resolution): resolution is MaterialCodeResolution => Boolean(resolution))
  return resolutions.find(resolution => resolution.status === 'CodeNotFound' || resolution.status === 'ValidationFailed')
    ?? resolutions.find(resolution => resolution.status === 'ApplicationPending')
    ?? resolutions.find(resolution => resolution.status === 'ApplicationApproved')
    ?? resolutions.find(resolution => resolution.status === 'Ambiguous')
    ?? resolutions.find(resolution => resolution.status === 'NoMatch')
    ?? resolutions.find(resolution => resolution.status === 'Matched')
    ?? resolutions[0]
}

function materialCodeApplicationInProgress(row: BomItem) {
  const resolution = materialResolution(row)
  return resolution?.status === 'ApplicationPending'
    || resolution?.status === 'ApplicationApproved' && resolution.application?.workflowState !== 'Completed'
}

function withdrawableMaterialCodeApplication(row: EditableBomRow) {
  if (!canEditRow(row)) return null
  const itemIds = operationItemIds(row)
  return itemIds.map(itemId => materialCodeResolutions.value[itemId]?.application)
    .find(application => application?.status === 'Pending'
      && application.projectId === props.projectId
      && application.requestedBy.toLocaleLowerCase() === props.username.toLocaleLowerCase()
      && !!application.bomItemId && itemIds.includes(application.bomItemId)) ?? null
}

async function withdrawMaterialCodeRequest(row: EditableBomRow) {
  const application = withdrawableMaterialCodeApplication(row)
  if (!application || !props.token || withdrawingMaterialCodeApplicationId.value) return
  const valid = captureBomOperation('update')
  const { id, rowVersion } = application
  const token = props.token
  withdrawingMaterialCodeApplicationId.value = application.id
  try {
    try {
      await ElMessageBox.confirm(`确认撤回“${row.name}”的料号申请？共用此申请的BOM行也需重新申请。`, '撤回料号申请', {
        type: 'warning', confirmButtonText: '撤回', cancelButtonText: '取消',
      })
    } catch { return }
    const current = withdrawableMaterialCodeApplication(row)
    if (!valid() || current?.id !== id || current.rowVersion !== rowVersion) return
    await withdrawMaterialCodeApplication(id, rowVersion, token)
    if (!valid()) return
    for (const [itemId, resolution] of Object.entries(materialCodeResolutions.value)) {
      if (resolution.application?.id === application.id) delete materialCodeResolutions.value[itemId]
    }
    ElMessage.success('料号申请已撤回，可重新申请。')
    await resolveMissingStandardMaterialCodes('refresh')
    emit('materialCodeChanged')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '撤回料号申请失败')
  } finally {
    withdrawingMaterialCodeApplicationId.value = null
  }
}

function materialCodeSignature(row: BomItem) {
  return [row.drawingNumber, row.name, row.brand, row.specification, row.summaryFingerprint, ...(row.summaryItemIds ?? [])]
    .map(value => value?.trim().toLocaleLowerCase() ?? '').join('|')
}

async function resolveMissingStandardMaterialCodes(mode: 'background' | 'refresh' | 'apply' = 'background') {
  const category = kind.value
  if (!props.token || !props.projectId || (category !== 'Standard' && category !== 'Electrical') || materialCodeResolving.value) return
  // 打开、刷新、撤回申请只更新核对结果。仅主动核对可改工作版及关联主档。
  const force = mode !== 'background'
  const applyMatches = mode === 'apply' && canEditCurrentView.value
  const checkRows = canEditCurrentView.value
    ? [...rawSourceRows.value, ...rows.value.filter(row => !row.id && !row._quickEntry && !row.manuallyExcluded)]
    : rawSourceRows.value
  let targets = checkRows.filter(row => row.id || (row as EditableBomRow)._clientKey
    && (row.drawingNumber.trim() || force && materialCodeIdentityFields.some(field => hasValidationValue(row, field)))).filter(row => {
    return force || resolvedMaterialSignatures.get(rowSelectionKey(row as EditableBomRow)!) !== materialCodeSignature(row)
  })
  if (applyMatches && targets.some(rowLock)) {
    const unlocked = await confirmUnlocked(targets, rowLock)
    if (!unlocked) return
    targets = unlocked
  }
  if (targets.length === 0) {
    if (mode === 'apply') {
      selectedIds.value = []
      ElMessage.info('BOM料号已核对：没有需要重新核对的行')
    }
    return
  }
  const scope = flatPageScope.value
  const source = rawSourceRows.value
  const isCurrent = () => scope === flatPageScope.value && source === rawSourceRows.value
  materialCodeResolving.value = true
  try {
    const persisted = targets.filter(row => row.id)
    const edited = applyMatches && stagedEditKeys.value.size ? rows.value.flatMap(row => {
      if (!row.id || row._quickEntry || row._configurationChild || row.manuallyExcluded || rowLock(row)) return []
      const ids = operationItemIds(row)
      return ids.some(id => ['drawingNumber', ...materialCodeIdentityFields].some(field => stagedEditKeys.value.has(`${id}:${field}`)))
        ? [{ row, ids }] : []
    }) : []
    const editedIds = new Set(edited.flatMap(item => item.ids))
    const persistedIds = [...new Set(persisted.flatMap(row => row.summaryItemIds?.length ? row.summaryItemIds : [row.id!]))]
      .filter(id => !editedIds.has(id))
    const checkedCodes = new Map(persisted.flatMap(row => (row.summaryItemIds?.length ? row.summaryItemIds : [row.id!])
      .map(id => [id, row.drawingNumber] as const)))
    const checkedIdentities = new Map(persisted.flatMap(row => (row.summaryItemIds?.length ? row.summaryItemIds : [row.id!])
      .map(id => [id, materialApplicationIdentity(row)] as const)))
    const localOverrides = [...targets.filter(row => !row.id).map(row => ({ row, ids: [rowSelectionKey(row as EditableBomRow)!] })), ...edited]
      .map(item => ({ ...item, id: createClientUuid(), signature: materialCodeSignature(item.row) }))
    const [savedResolutions, draftResolutions] = await Promise.all([
      persistedIds.length ? resolveBomMaterialCodes(props.projectId, persistedIds, props.token, applyMatches) : Promise.resolve([]),
      localOverrides.length ? validateBomMaterialCodes(props.projectId, localOverrides.map(({ row, id }) => ({ ...row, id })), props.token, category) : Promise.resolve([]),
    ])
    if (!isCurrent()) return
    const resolutions = [...savedResolutions]
    const draftResults = new Map(draftResolutions.map(result => [result.bomItemId, result]))
    for (const { row, ids, id, signature } of localOverrides) {
      const result = draftResults.get(id)
      if (result && materialCodeSignature(row) === signature && rows.value.includes(row)) {
        for (const key of ids) {
          checkedCodes.set(key, row.drawingNumber)
          checkedIdentities.set(key, materialApplicationIdentity(row))
          resolutions.push({ ...result, bomItemId: key })
          resolvedMaterialSignatures.set(key, signature)
        }
      }
    }
    const byId = new Map(resolutions.map(result => [result.bomItemId, result]))
    for (const result of resolutions) {
      materialCodeResolutions.value[result.bomItemId] = result
      const id = result.bomItemId
      const identity = checkedIdentities.get(id)
      const code = checkedCodes.get(id)
      const reason = result.issues?.join('；')
      if (code && result.material?.isArchived) {
        materialApplicationIssues.set(id, { label: '料品已停用', code,
          reason: `料号 ${result.material.materialCode} 已停用，请启用后复用或改用有效料号。` })
      } else if (identity !== undefined && (result.status === 'Ambiguous' || result.status === 'ApplicationBlocked')) {
        const candidates = result.candidates.map(item => item.materialCode).join('、')
        materialApplicationIssues.set(id, { identity, label: result.hasArchivedDuplicate ? '料品已停用' : '料品重复', code,
          reason: reason || `查到多个可用料号：${candidates}。请核对后引用正确料品。` })
      } else materialApplicationIssues.delete(id)
    }
    for (const row of persisted) {
      const ids = row.summaryItemIds?.length ? row.summaryItemIds : [row.id!]
      if (ids.every(id => byId.has(id) && !editedIds.has(id))) resolvedMaterialSignatures.set(row.id!, materialCodeSignature(row))
    }
    if (applyMatches && canEditCurrentView.value) {
      // 汇总行必须由本次核对覆盖所有来源，且核对期间料号未被编辑。
      const changes = new Set(stagedEditKeys.value)
      for (const row of rows.value) {
        if (row._configurationChild || row.manuallyExcluded || row._quickEntry || rowLock(row) || isInlineEditing(row, 'drawingNumber')) continue
        const ids = row.id ? operationItemIds(row) : [rowSelectionKey(row)!]
        const first = byId.get(ids[0])
        if (!first || !ids.every(id => checkedCodes.get(id) === row.drawingNumber)) continue
        if (checkedIdentities.get(ids[0]) !== materialApplicationIdentity(row)) continue
        if (row.drawingNumber.trim()) {
          if (!ids.every(id => byId.get(id)?.status === 'CodeNotFound')) continue
          row.drawingNumber = ''
        } else {
          const code = first.material?.materialCode
          if (!code || !ids.every(id => {
            const result = byId.get(id)
            return result?.status === 'Matched' && result.material?.materialCode === code
          })) continue
          row.drawingNumber = code
        }
        updateStagedEdits(changes, row, ['drawingNumber'])
      }
      stagedEditKeys.value = changes
      // 已确认的唯一匹配会更新服务端来源和汇总指纹，按最新工作版核销差异。
      if (savedResolutions.some(result => result.status === 'Matched' && result.material?.u9SyncConfirmed))
        emit('materialCodeChanged')
    }
    if (mode === 'apply') reportMaterialCodeResolution(resolutions)
  } catch (error) {
    if (!isCurrent()) return
    recordClientDiagnostic('error', '自动核对BOM料号', error)
    ElMessage.error(error instanceof Error ? userErrorMessage(error.message) : '自动核对BOM料号失败，请重试。')
  } finally {
    materialCodeResolving.value = false
    if (!isCurrent()) void resolveMissingStandardMaterialCodes()
  }
}

/** 核对料号后给出可见结论并清空勾选，后续操作由用户手工选择物料。 */
function reportMaterialCodeResolution(resolutions: MaterialCodeResolution[]) {
  selectedIds.value = []
  if (resolutions.length === 0) {
    ElMessage.info('BOM料号已核对：没有需要处理的行')
    return
  }
  const problems = resolutions.filter(item => item.status !== 'Verified' && item.status !== 'Matched'
    && item.status !== 'ApplicationPending' && item.status !== 'ApplicationApproved')
  if (problems.length === 0) {
    const pending = resolutions.filter(item => item.status === 'ApplicationPending').length
    const syncing = resolutions.filter(item => item.status === 'ApplicationApproved' && item.application?.workflowState !== 'Completed').length
    if (pending || syncing) {
      const details = [pending && `${pending} 行料号申请中`, syncing && `${syncing} 行尚未同步 U9C，暂不能发布`].filter(Boolean)
      ElMessage.info(`已核对 ${resolutions.length} 行，${details.join('，')}。`)
      return
    }
    ElMessage.success(`已核对 ${resolutions.length} 行BOM料号，全部通过料品主档型号、品牌校验。`)
    return
  }
  const reasons = new Map<string, number>()
  for (const item of problems) {
    const label = item.material?.isArchived || item.hasArchivedDuplicate ? '料品已停用'
      : item.status === 'CodeNotFound' ? '料号不存在于料品主档'
      : item.status === 'Ambiguous' || item.status === 'ApplicationBlocked' ? '料品重复'
        : item.status === 'NoMatch' ? '未匹配到料品主档'
          : item.issues?.length ? item.issues.join('、') : '料品主档校验失败'
    reasons.set(label, (reasons.get(label) ?? 0) + 1)
  }
  const summary = [...reasons.entries()].map(([label, count]) => `${label} ${count} 项`).join('；')
  ElMessage.warning(`已核对 ${resolutions.length} 行：通过 ${resolutions.length - problems.length} 项，需人工维护 ${problems.length} 项（${summary}）。`
    + '请在 BOM 状态列查看原因。重复料品请核对后引用，停用料品请启用后复用或改用有效料号。')
}

function materialApplicationIdentity(row: BomItem) {
  return JSON.stringify([row.name, row.specification, row.brand].map(materialLookupValue))
}

function materialApplicationProblems(row: EditableBomRow) {
  if (selectedVersionId.value !== 'current') return []
  const identity = materialApplicationIdentity(row)
  const ids = row.id ? operationItemIds(row) : row._clientKey ? [row._clientKey] : []
  return ids.flatMap(id => {
    const issue = materialApplicationIssues.get(id)
    return issue && (issue.identity === undefined || issue.identity === identity)
      && (issue.code === undefined || materialLookupValue(issue.code) === materialLookupValue(row.drawingNumber)) ? [issue] : []
  })
}

async function applyForMaterialCodes(itemIds: string[]) {
  if (!props.token || !props.projectId || !itemIds.length || materialCodeApplying.value) return
  const itemById = new Map(rawSourceRows.value.flatMap(item => item.id ? [[item.id, item] as const] : []))
  const invalidItems = itemIds.flatMap(itemId => {
    const item = itemById.get(itemId)
    if (!item) return []
    const missing = materialCodeIdentityFields.filter(field => !hasValidationValue(item, field)).map(validationFieldLabel)
    return missing.length ? [{ item, missing }] : []
  })
  if (invalidItems.length) {
    for (const { item, missing } of invalidItems)
      materialApplicationIssues.set(item.id!, { identity: materialApplicationIdentity(item), label: '料号申请受阻', reason: `申请料号前请补全${missing.join('、')}。` })
    const details = invalidItems.slice(0, 5)
      .map(({ item, missing }) => `第 ${item.sequence} 行缺少${missing.join('、')}`)
      .join('；')
    const suffix = invalidItems.length > 5 ? `；另有 ${invalidItems.length - 5} 行未完善` : ''
    ElMessage.error(`BOM料号申请前必须补全物料名称、型号、品牌；${details}${suffix}`)
    return
  }
  const scope = materialApplicationScope
  const identities = new Map(itemIds.flatMap(id => {
    const item = itemById.get(id)
    return item ? [[id, materialApplicationIdentity(item)] as const] : []
  }))
  materialCodeApplying.value = true
  try {
    const resolutions = await applyForBomMaterialCodes(props.projectId, itemIds, props.token)
    if (scope !== materialApplicationScope) return
    let linked = false
    let blocked = 0
    for (const resolution of resolutions) {
      const id = resolution.bomItemId
      if (resolution.status === 'ApplicationBlocked') {
        const identity = identities.get(id)
        if (identity !== undefined) materialApplicationIssues.set(id, { identity, label: '料号申请受阻', reason: resolution.issues?.join('；') || '该物料的料号申请未通过校验。' })
        blocked += 1
        continue
      }
      materialApplicationIssues.delete(id)
      materialCodeResolutions.value[resolution.bomItemId] = resolution
      if (resolution.status === 'Matched' && resolution.material) linked = true
    }
    const pendingResolutions = resolutions.filter(item => item.status === 'ApplicationPending')
    const pendingCount = pendingResolutions.length
    const pendingApplicationCount = new Set(pendingResolutions.map(item => item.application?.id).filter(Boolean)).size
    const ambiguousCount = resolutions.filter(item => item.status === 'Ambiguous').length
    if (pendingCount) ElMessage.success(pendingApplicationCount > 0 && pendingApplicationCount < pendingCount
      ? `${pendingCount} 项同型号物料已合并为 ${pendingApplicationCount} 个料号申请，等待任意标准化角色处理`
      : `已提交 ${pendingCount} 项料号申请，等待任意标准化角色处理`)
    if (ambiguousCount) ElMessage.warning(`${ambiguousCount} 项存在多个同品牌同型号料品，请先核对后引用`)
    if (blocked) ElMessage.warning(`${blocked} 行料号申请未通过，请在 BOM 状态列查看原因。`)
    if (linked) emit('materialCodeChanged')
  } catch (error) {
    if (scope === materialApplicationScope) ElMessage.error(error instanceof Error ? userErrorMessage(error.message) : '提交料号申请失败，请重试。')
  } finally {
    if (scope === materialApplicationScope) materialCodeApplying.value = false
  }
}

function openMaterialCandidates(row: BomItem) {
  if (!row.id) return
  const resolution = materialResolution(row)
  selectedIds.value = [row.id]
  const candidates = (resolution?.status === 'Ambiguous' ? resolution.candidates : [])
    .filter(item => !item.isArchived && item.approvalStatus === 'Approved' && item.kind === kind.value
      && (!row.brand || item.brand?.toLocaleLowerCase().includes(row.brand.trim().toLocaleLowerCase())))
  void showMaterialReference(row.specification ?? '', row.brand ?? '',
    `同品牌“${row.brand || '未填写'}”、同型号“${row.specification || '未填写'}”匹配到多个正式料号，请选择本BOM应引用的料号。`, candidates)
}

function selectReleasePackage(releasePackageId: string) {
  newOutsidePurchaseReason.value = ''
  setBatch.value = undefined
  if (!releasePackageId) {
    previousReleaseId.value = selectedReleasePackageId.value
    if (releaseCategory.value === 'NonStandard' && releaseDrawerOpen.value)
      void refreshCurrentDrawingReviewCandidates()
  }
  outsideEditing.value = false
  releaseInitialBomItemIds.value = undefined
  selectedReleasePackageId.value = releasePackageId
}

function versionStateLabel(state: BomVersion['state']) {
  return ({ Draft: '工作中', InReview: '待审批', Released: '已发布', Obsolete: '已作废' } as Record<BomVersion['state'], string>)[state]
}

function distinctFilterOptions(values: Array<string | null | undefined>) {
  return [...new Set(values.map(value => value?.trim()).filter((value): value is string => !!value))]
    .sort((left, right) => left.localeCompare(right, 'zh-CN'))
}

function displayVersionLabel(label?: string) {
  return label?.replace(/-B(?=\d+$)/, '-V') ?? '—'
}

function compactVersionLabel(label: string) {
  return label.match(/(?:^|-)(V\d+)$/)?.[1] ?? label
}

function formatBomVersionDate(version: BomVersion) {
  const date = new Date(version.releasedAt ?? version.updatedAt ?? version.createdAt)
  if (Number.isNaN(date.getTime())) return '—'
  const pad = (value: number) => String(value).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`
}

function versionLabel(versionId: string) {
  return displayVersionLabel(props.versions.find(version => version.id === versionId)?.label)
}

function baselineChangeLabel(baseline: ManufacturingBomBaseline) {
  const releasePackage = props.releasePackages.find(item => item.id === baseline.releasePackageId)
  return baseline.changeNumber && baseline.changeNumber !== releasePackage?.number ? ` · ${baseline.changeNumber}` : ''
}

const comparisonFields: Array<{ field: keyof BomItem; label: string }> = [
  { field: 'drawingNumber', label: '物料编码' },
  { field: 'kind', label: '物料分类' }, { field: 'unit', label: '单位' }, { field: 'name', label: '物料名称' },
  { field: 'parentDrawingNumber', label: '上级物料编码' }, { field: 'specification', label: '型号' }, { field: 'remark', label: '备注' },
  { field: 'brand', label: '品牌' }, { field: 'material', label: '材质' }, { field: 'surfaceTreatment', label: '表面处理' },
  { field: 'heatTreatment', label: '热处理' },
  { field: 'weight', label: '重量' }, { field: 'quantity', label: '数量' }, { field: 'revision', label: '版本' },
]

function comparisonValue(value: unknown) {
  if (value === null || value === undefined || String(value).trim() === '') return '—'
  return typeof value === 'number' ? String(Number(value.toFixed(4))) : String(value).trim()
}

function comparisonMaterialKey(item: BomItem, mode: BomDisplayMode) {
  if (isMaterialCopy(item)) return copyKey(item)
  const materialKey = quantityAggregationKey(item)
  if (materialKey) return `material:${materialKey}|kit:${normalizedAggregationValue(item.engineeringKitReferenceId)}|main:${normalizedAggregationValue(item.relationMainBomItemId)}`
  if (item.sourceDocumentId) {
    const sourceParts = ['document', item.sourceDocumentId, item.sourceConfiguration]
    if (mode === 'Structure') sourceParts.push(item.sourceInstancePath)
    return sourceParts.map(value => normalizedAggregationValue(value)).join('|')
  }
  if (item.id) return `id:${item.id.toLocaleLowerCase()}`
  return ['manual', item.name, item.specification, item.unit].map(value => normalizedAggregationValue(value)).join('|')
}

function indexedComparisonRows<T extends BomItem>(items: T[], mode: BomDisplayMode) {
  const occurrences = new Map<string, number>()
  return items.map(item => {
    const baseKey = comparisonMaterialKey(item, mode)
    const occurrence = (occurrences.get(baseKey) ?? 0) + 1
    occurrences.set(baseKey, occurrence)
    return { item, key: `${baseKey}#${occurrence}` }
  })
}

function comparisonRowReference(row: EditableBomRow) {
  return row.id ? `id:${row.id.toLocaleLowerCase()}` : row._clientKey ? `draft:${row._clientKey}` : `sequence:${row.sequence}`
}

function compareBomRows(current: EditableBomRow[], previous: BomItem[], mode: BomDisplayMode) {
  const currentRows = indexedComparisonRows(current, mode)
  const previousRows = indexedComparisonRows(previous, mode)
  const previousByKey = new Map(previousRows.map(entry => [entry.key, entry.item]))
  const remaining = new Set(previous)
  const entries = new Map<string, BomComparisonEntry>()
  const added: EditableBomRow[] = []
  const versionUpdated: EditableBomRow[] = []
  const propertyUpdated: EditableBomRow[] = []
  const modified: EditableBomRow[] = []
  const released: EditableBomRow[] = []
  currentRows.forEach(({ item, key }) => {
    const sourceIds = [item.id, item.releaseTrackingId, ...item.summaryItemIds ?? [], ...item._sourceItemIds ?? []].filter(Boolean)
    const sameSource = [...remaining].find(candidate => [candidate.id, candidate.releaseTrackingId, ...candidate.summaryItemIds ?? []]
      .some(id => !!id && sourceIds.includes(id)))
    // 编码可能在存档或料号维护时变化；先匹配同一来源，不能把原行误报成删后新增。
    const sourceMatches = item.sourceDocumentId && !isMaterialCopy(item) ? [...remaining].filter(candidate =>
      !isMaterialCopy(candidate) && candidate.sourceDocumentId === item.sourceDocumentId
      && normalizedAggregationValue(candidate.sourceConfiguration) === normalizedAggregationValue(item.sourceConfiguration)
      && (mode !== 'Structure' || candidate.sourceInstancePath === item.sourceInstancePath)) : []
    const keyed = previousByKey.get(key)
    const old = sameSource ?? sourceMatches.find(candidate => candidate.id === item.id)
      ?? (sourceMatches.length === 1 ? sourceMatches[0] : undefined)
      ?? (keyed && remaining.has(keyed) && !item._clientKey && (!item.id || !keyed.id) ? keyed : undefined)
    if (!old) {
      added.push(item)
      entries.set(comparisonRowReference(item), { status: 'Added', current: item, changes: [] })
      return
    }
    remaining.delete(old)
    if (item.releaseConfirmation) {
      entries.set(comparisonRowReference(item), { status: 'Confirmed', current: item, previous: old, changes: [] })
      return
    }
    const changes = comparisonFields.flatMap(({ field, label }) => {
      const previousValue = comparisonValue(old[field])
      const currentValue = comparisonValue(item[field])
      if (field === 'drawingNumber' && (!old.drawingNumber?.trim() || !item.drawingNumber?.trim()
        || normalizedAggregationValue(old.drawingNumber) === normalizedAggregationValue(item.drawingNumber))) return []
      return previousValue === currentValue ? [] : [{ field: String(field), label, previous: previousValue, current: currentValue }]
    })
    if (changes.length) {
      // 只有“版本”变化、其它字段完全一致时归为版本更新，避免零件升版把整张BOM都算成修改。
      if (changes.every(change => change.field === 'revision')
        && !(item.sourceDocumentId && /(?:^|-)W\d+$/i.test(item.revision ?? ''))) {
        versionUpdated.push(item)
        entries.set(comparisonRowReference(item), { status: 'VersionUpdated', current: item, previous: old, changes })
      } else if (isPropertyWritebackRow(item, changes)) {
        // 该版本由属性回写产生（只写属性、几何未变），属性值差异不算真实修改。
        propertyUpdated.push(item)
        entries.set(comparisonRowReference(item), { status: 'PropertyUpdated', current: item, previous: old, changes })
      } else {
        modified.push(item)
        entries.set(comparisonRowReference(item), { status: 'Modified', current: item, previous: old, changes })
      }
    } else {
      released.push(item)
      entries.set(comparisonRowReference(item), { status: 'Released', current: item, previous: old, changes: [] })
    }
  })
  const removed = [...remaining]
  return { added, removed, versionUpdated, propertyUpdated, modified, released, entries }
}

/** 该行当前版本是否由属性回写产生；数量或物料分类变化仍按真实修改处理。 */
function isPropertyWritebackRow(row: EditableBomRow, changes: BomComparisonChange[]) {
  if (!row.sourceDocumentId || !row.revision) return false
  if (changes.some(change => ['quantity', 'kind', 'drawingNumber'].includes(change.field))) return false
  return propertyWritebackRevisions.value.has(`${row.sourceDocumentId}|${row.revision}`.toLocaleLowerCase())
}

function comparisonEntry(row: EditableBomRow) {
  if (!comparisonOpen.value || !comparisonBaseline.value || row._quickEntry) return undefined
  return comparison.value.entries.get(comparisonRowReference(row))
}

function comparisonRowStatus(row: EditableBomRow) {
  return comparisonEntry(row)?.status
}

/** 该行在最近发布版里存在（含只升版、只更新属性的行），删除或重生成时需要提示来自发布版。 */
function isFromReleasedBaseline(row: EditableBomRow) {
  return ['Released', 'Confirmed', 'VersionUpdated', 'PropertyUpdated', 'Modified'].includes(comparisonRowStatus(row) ?? '')
}

const displayUserName = useUserDisplayName()

function comparisonRowTitle(row: EditableBomRow) {
  if (row.releaseConfirmation) return `本次无需发布：${row.releaseConfirmation.reason}；确认人：${displayUserName(row.releaseConfirmation.actor)}；新修改后重新提示。`
  const entry = comparisonEntry(row)
  if (!entry) return undefined
  if (entry.status === 'Released') return '已发布基线：与最近发布版一致'
  if (entry.status === 'Added') return '新增：最近发布版中不存在该物料'
  const detail = entry.changes.map(change => `${change.label} ${change.previous} → ${change.current}`).join('；')
  if (entry.status === 'VersionUpdated') return `版本更新（内容未变）：${detail}`
  if (entry.status === 'PropertyUpdated') return `属性更新（属性回写产生，几何未变）：${detail}`
  return `已修改：${detail}`
}

function releasePackageMatchesKind(releasePackage: ReleasePackageSummary, bomKind: BomView) {
  return bomKind === 'Standard'
    ? ['StandardLongLead', 'StandardFormal', 'StandardSupplement'].includes(releasePackage.scope)
    : bomKind === 'NonStandard' ? ['NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement'].includes(releasePackage.scope)
      : bomKind === 'Electrical' ? ['ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement'].includes(releasePackage.scope) : false
}

function hasManualClassificationMismatch(row: BomItem) {
  return row.source === 'Auto'
    && row.reconciliationStatus === 'ManuallyClassified'
    && row.propertyWritebackStatus !== 'Succeeded'
}

function rawMismatchFields(row: BomItem) {
  const value = row.reconciliationNote?.match(/不一致[：:]\s*([^。]+)/)?.[1]?.trim()
  return value?.split(/[、，,]/).map(item => item.trim()).filter(Boolean) ?? []
}

function mismatchFields(row: BomItem) {
  const rawFields = rawMismatchFields(row)
  if (!rawFields.length) return rawFields
  const current = issueCurrentRow(row as EditableBomRow)
  const code = materialLookupValue(current.drawingNumber)
  const usesMaster = row.kind === 'Standard' || row.kind === 'Electrical'
  const material = code && usesMaster ? materialResolution(current)?.material : undefined
  const matchingMaster = material && materialLookupValue(material.materialCode) === code ? material : undefined

  const fields = rawFields.filter(field => {
    if (field === '物料编码') {
      if (!code) return false
      // 停用期间留下的历史提示，以本次核对的主档可用性及当前编码重新判断。
      return !usesMaster || !matchingMaster || matchingMaster.isArchived || matchingMaster.approvalStatus !== 'Approved'
    }
    if ((field !== '品牌' && field !== '型号') || !usesMaster) return true
    const key = field === '品牌' ? 'brand' : 'specification'
    const currentValue = current[key]
    if (matchingMaster && hasActiveStandardMaster(current, matchingMaster)) {
      const masterValue = materialLookupValue(matchingMaster[key])
      return !!masterValue && masterValue !== materialLookupValue(currentValue)
    }
    const source = rawSourceRowFor(current)
    const sourceValue = source?.[key]
    if (sourceValue?.trim() && normalizedComparisonValue(sourceValue) !== normalizedComparisonValue(currentValue)) return true
    if (matchingMaster && materialLookupValue(matchingMaster[key]) !== materialLookupValue(currentValue)) return true
    // 旧记录可能把未找到主档误记为对比不一致。仅保留有独立图档依据的历史提示。
    return Boolean(row.reconciliationNote?.includes('图档源数据不一致')
      && (!source || (field === '型号' && hasDrawingNameModelMismatch(current))))
  })
  const comparedFields = row.kind === 'Standard'
    ? new Set(['物料分类', '物料编码', '型号', '品牌', '数量'])
    : row.kind === 'NonStandard'
      ? new Set(['物料分类', '型号', '材质', '表面处理', '数量'])
      : null
  return comparedFields ? fields.filter(field => comparedFields.has(field)) : fields
}

function isClassificationOnlyMismatch(row: BomItem) {
  const fields = mismatchFields(row)
  return row.reconciliationStatus === 'ManualOverrideMismatch'
    && fields.length === 1
    && fields[0] === '物料分类'
}

function materialCodeMissingLabel(row: BomItem) {
  const current = issueCurrentRow(row as EditableBomRow)
  const effectiveKind = rowKind(current)
  if (effectiveKind !== 'Standard' && effectiveKind !== 'Electrical') return ''
  if (!current.drawingNumber?.trim()) return ''
  const resolution = materialResolution(current)
  return resolution?.status === 'CodeNotFound'
    || resolution?.issues.some(issue => issue.includes('料号不存在于料品主档')) ? '料号不存在' : ''
}

function reconciliationIssueLabel(row: BomItem) {
  if (row.propertyWritebackStatus === 'Failed') return '写回失败'
  if (row.propertyWritebackStatus === 'Conflict') return '写回冲突'
  if (row.pendingClassification || row.reconciliationStatus === 'PendingClassification') return '待分类'
  if (row.pendingRemoval || row.reconciliationStatus === 'PendingRemoval') return '源数据已删除'
  if (row.reconciliationStatus === 'DuplicateSourcePending' || row.reconciliationStatus === 'DuplicateSourceRetained') return '源数据重复待处理'
  if (row.manualUnmatched || row.reconciliationStatus === 'ManualUnmatched') return '人工项无来源'
  const missingCode = materialCodeMissingLabel(row)
  if (missingCode) return missingCode
  if (hasManualClassificationMismatch(row)) return '分类不一致'
  if (row.reconciliationStatus !== 'ManualOverrideMismatch' || isClassificationOnlyMismatch(row)) return ''
  const rawFields = rawMismatchFields(row)
  const fields = mismatchFields(row)
  if (rawFields.length && !fields.length) return ''
  if (!fields.length) return '属性不一致'
  if (fields.length <= 2) return `${fields.join('、')}不一致`
  return `${fields[0]}等${fields.length}项不一致`
}

function reconciliationIssueTone(row: BomItem) {
  return row.propertyWritebackStatus === 'Failed' || row.propertyWritebackStatus === 'Conflict' ? 'is-critical' : 'is-warning'
}

function reconciliationDisplayNote(row: BomItem) {
  const note = row.reconciliationNote
  const actor = row.reconciliationUpdatedBy?.trim() || row.deletedBy?.trim()
  // 历史对账说明把经办人写在操作前缀中，只替换该处，保留用户填写的原因。
  if (!actor || !note || !/^(?:[^。；]*已由|源图档关系已解除，由)/u.test(note)) return note
  return note.replace(`由${actor}`, () => `由${displayUserName(actor)}`)
}

function reconciliationDescription(row: BomItem) {
  const missingCode = materialCodeMissingLabel(row)
  if (missingCode === '料号不存在') return `料号“${row.drawingNumber}”不存在于料品主档，无法核对型号和品牌；请引用已有料品或申请料号。`
  const fields = mismatchFields(row)
  if (isClassificationOnlyMismatch(row)) return 'BOM分类已确认；其余图档属性与源数据一致。'
  if (row.reconciliationStatus === 'ManualOverrideMismatch' && fields.length) {
    const summary = issueBasisSummary(row)
    const parts: string[] = []
    if (summary.drawingNameFields.length) parts.push('设计树图纸名称与BOM型号不一致（型号）')
    if (summary.sourceFields.length) parts.push(`BOM维护值与最新图档源数据不一致：${summary.sourceFields.join('、')}`)
    if (summary.masterFields.length) {
      parts.push(summary.master.issues.length
        ? `核对${summary.masterFields.join('、')}时发现${summary.master.issues.join('、')}`
        : `BOM维护值与料品主档不一致：${summary.masterFields.join('、')}`)
    }
    if (parts.length) return parts.join('。') + '。'
    return summary.master.known
      ? `当前值已与图档源数据一致；${fields.join('、')}的提示为历史记录，可重新执行“对比源数据”刷新。`
      : `BOM维护值与最新图档源数据不一致：${fields.join('、')}。`
  }
  return reconciliationDisplayNote(row)
    ?? (row.pendingClassification ? '图档源数据未填写有效物料分类。'
      : row.pendingRemoval ? '最新图档源数据中已不存在，等待确认处理。'
        : row.manualUnmatched ? 'BOM中存在，但最新图档源数据中无对应项。'
          : row.manuallyExcluded ? '当前图档仍存在，已人工排除出BOM。'
            : row.source === 'Auto' ? '来源：图档源数据。' : '来源：人工新增。')
}

const modelDocumentsById = computed(() => new Map(props.documents
  .filter(document => document.kind === 'Assembly' || document.kind === 'Part')
  .map(document => [document.id, document])))

function drawingNameFor(row: BomItem) {
  if (!row.sourceDocumentId) return ''
  const fileName = modelDocumentsById.value.get(row.sourceDocumentId)?.fileName?.trim() ?? ''
  return fileName.replace(/\.[^./\\]+$/, '')
}

function shouldShowReconciliation(row: BomItem) {
  return Boolean(reconciliationIssueLabel(row))
}

function normalizedComparisonValue(value: string | undefined) {
  return value?.trim().replace(/\s+/g, ' ').toLocaleLowerCase('zh-CN') ?? ''
}

function hasDrawingNameModelMismatch(row: BomItem) {
  if (isMaterialCopy(row)) return false
  const drawingName = drawingNameFor(row)
  return !!drawingName && normalizedComparisonValue(drawingName) !== normalizedComparisonValue(row.specification)
}

function masterFieldTitle(row: BomItem, key: BomColumnKey, fallback = '') {
  const flag = key === 'name' ? 1 : key === 'specification' ? 2 : key === 'brand' ? 4 : 0
  if (!flag) return undefined
  const value = key === 'name' ? row.name : key === 'specification' ? row.specification : row.brand
  return value && ((row.masterFilledFields ?? 0) & flag) ? value + ' · 来源：料品主档' : value || fallback
}

function drawingNameMismatchTitle(row: BomItem) {
  return `设计树图纸名称：${drawingNameFor(row) || '未获取'}；BOM型号：${row.specification?.trim() || '未填写'}`
}

function hasActiveStandardMaster(row: BomItem, material: PdmMaterial | null | undefined) {
  const code = materialLookupValue(row.drawingNumber)
  return rowKind(row) === 'Standard' && !!code && material?.approvalStatus === 'Approved' && !material.isArchived
    && materialLookupValue(material.materialCode) === code
}

function issueCurrentRow(row: EditableBomRow) {
  if (!isSourceView.value || !row.id) return row
  return maintainedMechanicalById.value.get(row.id) ?? row
}

function materialMasterState(row: BomItem) {
  const resolution = materialResolution(row)
  const material = resolution?.material ?? null
  return {
    known: Boolean(resolution),
    material,
    issues: (resolution?.issues ?? []).filter(issue => {
      if (!material || materialLookupValue(material.materialCode) !== materialLookupValue(row.drawingNumber)) return true
      const field = issue.includes('型号') ? 'specification' : issue.includes('品牌') ? 'brand' : null
      return !field || !row[field]?.trim() || materialLookupValue(row[field]) !== materialLookupValue(material[field])
    }),
    missing: Boolean(resolution) && row.kind === 'Standard' && (!material || material.isArchived || material.approvalStatus !== 'Approved'),
  }
}

function issueFieldValue(row: BomItem, field: string) {
  const value = field === '物料分类' ? rowKindLabel(row)
    : field === '物料编码' ? row.drawingNumber
      : field === '型号' ? row.specification
        : field === '品牌' ? row.brand
          : field === '物料名称' ? row.name
            : field === '材质' ? row.material
              : field === '表面处理' ? row.surfaceTreatment
                : field === '数量' ? quantityDisplay(row)
                  : ''
  return value?.trim() ?? ''
}

function issueComparisons(row: EditableBomRow): BomIssueComparison[] {
  const current = issueCurrentRow(row)
  const source = rawSourceRowFor(current)
  const master = materialMasterState(current)
  const comparisons: BomIssueComparison[] = []
  const push = (comparison: BomIssueComparison) => {
    if (!comparisons.some(item => item.field === comparison.field && item.basis === comparison.basis)) comparisons.push(comparison)
  }
  for (const field of mismatchFields(current)) {
    const currentValue = issueFieldValue(current, field)
    const sourceValue = source ? issueFieldValue(source, field) : ''
    if (field === '型号' && hasDrawingNameModelMismatch(current)) {
      push({
        field, basis: 'drawingName', basisLabel: '设计树图纸名称', sourceLabel: '设计树图纸名称',
        source: drawingNameFor(current) || '未获取', currentLabel: 'BOM型号', current: currentValue || '未填写',
      })
    } else if (sourceValue && normalizedComparisonValue(sourceValue) !== normalizedComparisonValue(currentValue)) {
      push({
        field, basis: 'source', basisLabel: '图档源数据', sourceLabel: `图档源${field}`,
        source: sourceValue, currentLabel: `BOM${field}`, current: currentValue || '未填写',
      })
    }
    if (field !== '物料编码' && field !== '型号' && field !== '品牌') continue
    if (master.missing && field === '物料编码') {
      push({
        field, basis: 'materialMaster', basisLabel: '料品主档', sourceLabel: '料品主档',
        source: master.issues.join('、') || '未维护该料号', currentLabel: `BOM${field}`, current: currentValue || '未填写',
      })
      continue
    }
    if (!master.material || materialLookupValue(master.material.materialCode) !== materialLookupValue(current.drawingNumber)) continue
    const masterValue = field === '型号' ? master.material?.specification?.trim() ?? ''
      : field === '品牌' ? master.material?.brand?.trim() ?? ''
        : master.material?.materialCode?.trim() ?? ''
    if (masterValue && normalizedComparisonValue(masterValue) !== normalizedComparisonValue(currentValue)) {
      push({
        field, basis: 'materialMaster', basisLabel: '料品主档', sourceLabel: `料品主档${field}`,
        source: masterValue, currentLabel: `BOM${field}`, current: currentValue || '未填写',
      })
    }
  }
  return comparisons
}

function issueBasisSummary(row: BomItem) {
  const comparisons = issueComparisons(row as EditableBomRow)
  const fieldsOf = (basis: BomIssueBasis) => [...new Set(comparisons.filter(item => item.basis === basis).map(item => item.field))]
  const master = materialMasterState(row)
  const fields = mismatchFields(row)
  const drawingNameFields = fieldsOf('drawingName')
  const sourceFields = fieldsOf('source')
  const masterFields = fieldsOf('materialMaster')
  return {
    comparisons, fields, drawingNameFields, sourceFields, masterFields, master,
  }
}

type MasterFillField = 'specification' | 'brand'
function masterFieldDifference(row: BomItem, material: PdmMaterial | null | undefined, field: MasterFillField) {
  if (!material || !row.drawingNumber.trim() || materialLookupValue(material.materialCode) !== materialLookupValue(row.drawingNumber)) return ''
  const value = material[field]?.trim() ?? ''
  return materialLookupValue(row[field]) !== materialLookupValue(value) ? value : ''
}

function issueMasterValueToFill(field: MasterFillField) {
  const row = issueDetailRow.value
  if (!row || kind.value !== 'Standard' || !canEditRow(row) || props.pending || row.engineeringKitReferenceId) return ''
  if (field === 'brand' && row.brand?.trim()) return ''
  const value = masterFieldDifference(row, materialMasterState(row).material, field)
  if (!value) return ''
  const targets = operationItemIds(row)
  if (!targets.length || (field === 'brand' && rows.value.some(item => targets.includes(item.id ?? '') && item.brand?.trim()))) return ''
  return value
}
const issueBrandToFill = computed(() => issueMasterValueToFill('brand'))
const issueSpecificationToFill = computed(() => issueMasterValueToFill('specification'))
const issueNameFromMaster = computed(() => {
  const row = issueDetailRow.value
  if (!row || (!issueSpecificationToFill.value && !issueBrandToFill.value)) return ''
  const name = materialMasterState(row).material?.name?.trim() ?? ''
  return name !== row.name?.trim() ? name : ''
})

const canFillOnlyBlanks = computed(() => {
  const row = issueDetailRow.value
  return row && ((issueBrandToFill.value && !row.brand?.trim()) || (issueSpecificationToFill.value && !row.specification?.trim()) || (issueNameFromMaster.value && !row.name?.trim()))
})
async function fillIssueMasterInformation(onlyEmpty = false) {
  const row = issueDetailRow.value
  const specification = issueSpecificationToFill.value
  const brand = issueBrandToFill.value
  const name = issueNameFromMaster.value
  if (!row || (!specification && !brand) || !await ensurePublishedRowsAcknowledged([row], '填入主档信息')) return
  if (row !== issueDetailRow.value || specification !== issueMasterValueToFill('specification')
    || brand !== issueMasterValueToFill('brand') || name !== issueNameFromMaster.value) return

  const input: BatchUpdateBomItemsInput = { itemIds: operationItemIds(row), fields: [] }
  const values = ([['specification', specification], ['brand', brand], ['name', name]] as const).filter(([, value]) => value)
  const targets = batchInputRows(input.itemIds)
  if (!targets.length) return
  const applicable = onlyEmpty ? values.filter(([field]) => targets.every(target => !target[field]?.trim())) : values
  if (!applicable.length) { ElMessage.warning('来源实例已有内容，未覆盖原值。'); return }
  for (const [field, value] of applicable) setAutofillField(input, field, value)
  const editKeys = new Set<string>()
  for (const target of targets) addStagedEdits(editKeys, target, input.fields)
  issueMasterFillUndo.value = {
    comparisons: detailComparisons.value,
    values: applicable,
    targets: targets.map(target => ({ row: target, before: Object.fromEntries(applicable.map(([field]) => [field, target[field]])) })),
    editKeys,
  }
  applyBatchInputToRows(input, targets)
}

const canUndoIssueMasterFill = computed(() => {
  const fill = issueMasterFillUndo.value
  if (!fill || !canEditCurrentView.value || props.pending) return false
  const currentRows = new Set(rows.value)
  const currentKeys = new Set<string>()
  const fields = fill.values.map(([field]) => field)
  for (const { row } of fill.targets) {
    if (!currentRows.has(row) || fill.values.some(([field, value]) => row[field] !== value)) return false
    addStagedEdits(currentKeys, row, fields)
  }
  return currentKeys.size === fill.editKeys.size && [...currentKeys].every(key => fill.editKeys.has(key))
})

function undoIssueMasterFill() {
  const fill = issueMasterFillUndo.value
  if (!fill || !canUndoIssueMasterFill.value) return
  const staged = new Set(stagedEditKeys.value)
  for (const { row, before } of fill.targets) {
    Object.assign(row, before)
    updateStagedEdits(staged, row, Object.keys(before))
  }
  stagedEditKeys.value = staged
  issueMasterFillUndo.value = null
}

function openIssueDetails(row: EditableBomRow) {
  fieldTooltip.value?.hide()
  if (bomRowStatuses(row).length || plannedOutsideStatuses(row).length) {
    issueMasterFillUndo.value = null
    issueDetailRow.value = row
  }
}

function closeIssueDetails() {
  issueDetailRow.value = null
  issueMasterFillUndo.value = null
}

function rowKindLabel(row: BomItem) {
  return categoryLabel(rowKind(row))
}

function rowIsClassified(row: BomItem) {
  const effectiveKind = rowKind(row)
  return effectiveKind !== undefined && effectiveKind !== 'Unclassified'
}

function rowKind(row: BomItem): BomClassification | undefined {
  const { _sourceItemIds: sourceItemIds, _sourceKinds: sourceKinds } = row as EditableBomRow
  if (kind.value === 'Source' && sourceItemIds?.length) {
    const maintainedKinds = sourceItemIds.flatMap(id => {
      const maintainedKind = maintainedKindById.value.get(id)
      return maintainedKind ? [maintainedKind] : []
    })
    if (maintainedKinds.length === sourceItemIds.length && new Set(maintainedKinds).size === 1) return maintainedKinds[0]
    if (maintainedKinds.length > 0 || row.pendingClassification || !sourceKinds?.length || new Set(sourceKinds).size !== 1) return undefined
    return sourceKinds[0] === 'Unclassified' ? undefined : sourceKinds[0]
  }
  if (kind.value === 'Source' && row.id) {
    const maintainedKind = maintainedKindById.value.get(row.id)
    if (maintainedKind) return maintainedKind
  }
  if (row.pendingClassification) return undefined
  return row.kind ?? (kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical' ? kind.value : undefined)
}

function rowNeedsClassification(row: BomItem) {
  return isSourceView.value ? !rowIsClassified(row) : !!row.pendingClassification
}

function rowNeedsProcessing(row: BomItem) {
  return rowNeedsClassification(row) || !!row.pendingRemoval || !!row.manualUnmatched
}

function legacyValidationFields(bomKind: BomKind): BomValidationField[] {
  const core: BomValidationField[] = ['drawingNumber', 'name', 'unit', 'quantity', 'revision']
  if (bomKind === 'Standard') return [...core, 'specification']
  if (bomKind === 'NonStandard') return [...core, 'material']
  return core
}

const materialCodeIdentityFields = ['name', 'specification', 'brand'] as const

function requiredValidationFields(row: BomItem): readonly BomValidationField[] {
  const effectiveKind = rowKind(row)
  if (!effectiveKind || effectiveKind === 'Unclassified') return []
  if (effectiveKind === 'Virtual' || effectiveKind === 'ComponentDrawing') return []
  const snapshot = selectedVersion.value?.validationRequiredFields
  const requiredFields = selectedVersion.value
    ? snapshot?.length ? snapshot : legacyValidationFields(effectiveKind)
    : effectiveKind === 'Standard'
        ? props.validationRules.standard
        : effectiveKind === 'NonStandard'
          ? props.validationRules.nonStandard
          : props.validationRules.electrical
  return effectiveKind === 'NonStandard' ? requiredFields.filter(field => field !== 'drawingNumber') : requiredFields
}

function missingRequiredFields(row: BomItem) {
  if (!rowKind(row) || rowKind(row) === 'Unclassified') return ['分类']
  return requiredValidationFields(row)
    .filter(field => !hasValidationValue(row, field))
    .map(validationFieldLabel)
}

type FieldIssue = { tone: 'missing' | 'mismatch'; message: string; comparison?: BomIssueComparison }
const fieldIssueCache = new WeakMap<BomItem, ComputedRef<Map<BomColumnKey, FieldIssue>>>()
const emptyFieldIssues = new Map<BomColumnKey, FieldIssue>()
const validationColumns = new Set<BomColumnKey>(['kind', 'drawingNumber', 'name', 'unit', 'specification', 'brand', 'material', 'surfaceTreatment', 'weight', 'quantity', 'revision', 'remark', 'heatTreatment'])
const columnByLabel = new Map([...validationColumns].map(key => [
  key === 'kind' ? '物料分类' : key === 'heatTreatment' ? '热处理' : validationFieldLabel(key as BomValidationField), key,
]))

function fieldIssues(row: EditableBomRow) {
  if (row._quickEntry) return emptyFieldIssues
  if (kind.value !== 'Standard' && kind.value !== 'NonStandard' && kind.value !== 'Electrical') return emptyFieldIssues
  let cached = fieldIssueCache.get(row)
  if (!cached) {
    cached = computed(() => collectFieldIssues(row))
    fieldIssueCache.set(row, cached)
  }
  return cached.value
}

function collectFieldIssues(row: EditableBomRow) {
  const issues = new Map<BomColumnKey, FieldIssue>()
  const required = new Set(requiredValidationFields(row))
  const materialCheck = !selectedVersion.value && (rowKind(row) === 'Standard' || rowKind(row) === 'Electrical')
  const code = materialCheck ? materialLookupValue(row.drawingNumber) : ''
  const resolution = code ? materialResolution(row) : undefined
  const material = resolution?.material
  const master = material && materialLookupValue(material.materialCode) === code ? material : undefined
  if (master?.brand?.trim()) required.add('brand')
  required.delete('drawingNumber')
  for (const key of required) {
    if (!hasValidationValue(row, key)) issues.set(key, { tone: 'missing', message: `请填写${validationFieldLabel(key)}。` })
  }
  if (selectedVersion.value) return issues
  if (row.reconciliationStatus === 'ManualOverrideMismatch' && !isClassificationOnlyMismatch(row)) {
    for (const comparison of issueComparisons(row)) {
      const key = columnByLabel.get(comparison.field)
      if (key && !issues.has(key)) issues.set(key, { tone: 'mismatch', message: `${comparison.field}与${comparison.basisLabel}不一致`, comparison })
    }
    for (const field of mismatchFields(row)) {
      const key = columnByLabel.get(field)
      if (key && !issues.has(key)) issues.set(key, { tone: 'mismatch', message: `上次核对提示${field}不一致，请查看详情或重新核对。` })
    }
  }
  if (!code) return issues
  if (resolution?.status === 'CodeNotFound' || resolution?.issues.some(issue => issue.includes('料号不存在于料品主档'))) {
    issues.set('drawingNumber', { tone: 'mismatch', message: `料号“${row.drawingNumber}”不存在于料品主档。` })
  }
  if (!master) return issues
  for (const key of ['specification', 'brand'] as const) {
    if (!row[key]?.trim() || !master[key]?.trim() || materialLookupValue(master[key]) === materialLookupValue(row[key])) continue
    const field = validationFieldLabel(key)
    issues.set(key, { tone: 'mismatch', message: `${field}与料品主档不一致`, comparison: {
      field, basis: 'materialMaster', basisLabel: '料品主档', sourceLabel: `料品主档${field}`, source: master[key]!,
      currentLabel: `BOM${field}`, current: row[key]!,
    } })
  }
  return issues
}

function hideFieldTooltip() {
  fieldTooltip.value?.hide()
}
watch(pagedRows, hideFieldTooltip)

function fieldErrorAttributes(row: EditableBomRow, key: BomColumnKey) {
  const issue = fieldIssues(row).get(key)
  if (!issue) return
  const show = (event: Event) => fieldTooltip.value?.show(event.currentTarget as HTMLElement, () => {
    const current = fieldIssues(row).get(key)
    if (!current) return ''
    const comparison = current.comparison
    const lines = [current.message]
    if (comparison) lines.push(`${comparison.currentLabel}：${comparison.current}`, `${comparison.sourceLabel}：${comparison.source}`)
    if (key === 'specification' && comparison?.basis !== 'drawingName' && hasDrawingNameModelMismatch(row)) {
      lines.push(`设计树图纸名称与BOM型号不一致：${drawingNameFor(row)}`)
    }
    return lines.join('\n')
  })
  return { 'data-field-issue': issue.tone, 'aria-description': issue.message, onMouseenter: show, onMouseleave: hideFieldTooltip, onFocusin: show, onFocusout: hideFieldTooltip }
}

function fieldCellAttributes(row: EditableBomRow, key: BomColumnKey) {
  const error = fieldErrorAttributes(row, key)
  const stock = key === 'drawingNumber' || key === 'name' ? materialStockPlan(row.drawingNumber) : null
  return stock ? { ...error, class: 'pdm-stocked-material', title: materialStockTooltip(stock) } : error
}

const detailFieldIssues = computed(() => issueDetailRow.value ? [...fieldIssues(issueDetailRow.value)] : [])
const detailComparisons = computed(() => {
  const row = issueDetailRow.value
  if (!row) return []
  const values = issueComparisons(row)
  for (const [, issue] of detailFieldIssues.value) {
    if (issue.comparison && !values.some(v => v.basis === issue.comparison!.basis && v.field === issue.comparison!.field)) values.push(issue.comparison)
  }
  for (const [field, source] of [['型号', issueSpecificationToFill.value], ['品牌', issueBrandToFill.value], ['物料名称', issueNameFromMaster.value]] as const) {
    if (!source || values.some(item => item.basis === 'materialMaster' && item.field === field)) continue
    values.push({ basis: 'materialMaster', basisLabel: '料品主档', field, sourceLabel: '料品主档' + field, source,
      currentLabel: 'BOM' + field, current: issueFieldValue(row, field) || '未填写' })
  }
  const retained = issueMasterFillUndo.value?.comparisons
  if (!retained?.length) return values

  const currentRow = issueCurrentRow(row)
  const key = (item: BomIssueComparison) => item.basis + ':' + item.field
  const comparisons = new Map(retained.map(item => [key(item), {
    ...item, current: issueFieldValue(currentRow, item.field) || '未填写',
  }]))
  for (const item of values) comparisons.set(key(item), item)
  return [...comparisons.values()]
})

function changedText(value: string, other: string) {
  let start = 0, end = 0
  const limit = Math.min(value.length, other.length)
  while (start < limit && value[start] === other[start]) start++
  while (end < limit - start && value[value.length - end - 1] === other[other.length - end - 1]) end++
  return { prefix: value.slice(0, start), change: value.slice(start, value.length - end), suffix: value.slice(value.length - end) }
}

const comparisonSections = computed(() => {
  const sections = new Map<BomIssueBasis, BomIssueComparison[]>()
  for (const item of detailComparisons.value) {
    if (!sections.has(item.basis)) sections.set(item.basis, [])
    sections.get(item.basis)!.push(item)
  }
  return [...sections].sort(([a], [b]) => Number(b === 'materialMaster') - Number(a === 'materialMaster'))
    .map(([basis, items]) => ({ basis, label: items[0]!.basisLabel, rows: items.map(item => ({
      ...item, parts: changedText(item.current, item.source),
    })) }))
})

function materialMasterIssues(row: BomItem) {
  if (!props.token || !props.projectId || !supportsMaterialCodes.value) return []
  if (materialCodeApplicationInProgress(row)) {
    const resolution = materialResolution(row)
    if (resolution?.status === 'ApplicationPending') return ['料号申请中']
    return [resolution?.application?.workflowState === 'MaterialSyncFailed' ? 'U9C 同步失败' : '待同步 U9C']
  }
  if (kind.value !== 'Standard' || rowKind(row) !== 'Standard') return []
  if (!row.drawingNumber.trim()) return []
  const resolution = materialResolution(row)
  if (!resolution) return materialCodeResolving.value ? ['料品主档校验中'] : ['待校验料品主档']
  return resolution.status === 'Verified' ? [] : resolution.issues?.length ? materialMasterState(row).issues : ['料品主档校验失败']
}

const dataStatusIssuesByRow = new WeakMap<BomItem, ComputedRef<string[]>>()
function dataStatusIssues(row: BomItem) {
  let cached = dataStatusIssuesByRow.get(row)
  if (!cached) {
    cached = computed(() => [...missingRequiredFields(row), ...materialMasterIssues(row)])
    dataStatusIssuesByRow.set(row, cached)
  }
  return cached.value
}

function hasValidationValue(row: BomItem, field: BomValidationField) {
  if (field === 'quantity') return Number(row.quantity) > 0
  const value = field === 'drawingNumber' ? row.drawingNumber
    : field === 'name' ? row.name
      : field === 'unit' ? row.unit
        : field === 'specification' ? row.specification
          : field === 'brand' ? row.brand
            : field === 'material' ? row.material
              : field === 'surfaceTreatment' ? row.surfaceTreatment
                : field === 'weight' ? row.weight
                  : field === 'revision' ? row.revision
                    : row.remark
  return Boolean(value?.trim())
}

function validationFieldLabel(field: BomValidationField) {
  return ({ drawingNumber: '物料编码', name: '物料名称', unit: '单位', specification: '型号', brand: '品牌', material: '材质', surfaceTreatment: '表面处理', weight: '重量', quantity: '数量', revision: '版本', remark: '备注' } as Record<BomValidationField, string>)[field]
}

function isInventoryReplacement(row: BomItem) {
  return !!row.inventoryReplacementMaterialCode?.trim() && row.inventoryReplacementMaterialCode.trim().toUpperCase() === row.drawingNumber.trim().toUpperCase()
}

function inventoryReplacementOriginalCodes(row: BomItem): string[] {
  if (!isInventoryReplacement(row)) return []
  const codes = row.inventoryReplacementOriginalMaterialCodes?.length
    ? row.inventoryReplacementOriginalMaterialCodes
    : [row.inventoryReplacementOriginalMaterialCode ?? '']
  const current = materialLookupValue(row.drawingNumber)
  return codes.map(code => code.trim()).filter(code => code && materialLookupValue(code) !== current)
}

function inventoryReplacementNote(row: BomItem) {
  const codes = inventoryReplacementOriginalCodes(row)
  return codes.length ? `原料号 ${codes.join('、')}` : ''
}

function dataStatusLabel(row: BomItem) {
  if (historicalRestriction(row)) return historicalRestriction(row)
  if (isInventoryReplacement(row)) return '库存'
  if (row.releaseConfirmation) return '本次无需发布'
  if (isSourceView.value && rowNeedsClassification(row)) return '待归类'
  const masterIssues = materialMasterIssues(row)
  if (masterIssues.length) return `${row.releaseExcluded ? '不发布 · ' : ''}待人工维护：${masterIssues.join('、')}`
  const missing = missingRequiredFields(row)
  const status = missing.length === 0 ? '已完善' : `缺少${missing.join('、')}`
  return row.releaseExcluded ? `不发布 · ${status}` : status
}

type BomRowStatus = { label: string; description: string; informational?: boolean; exceptionTypes?: string[]; tone?: 'is-warning' | 'is-critical' }
type PlannedOutsideRow = { bomItemId: string; releases: BomPlannedOutsideRelease[] }

function usesMergedBomStatus(view = kind.value) {
  return view === 'Standard' || view === 'NonStandard' || view === 'Electrical'
}

const plannedOutsideByItem = ref(new Map<string, BomPlannedOutsideRelease[]>())
const plannedOutsideStatusUnavailable = ref(false)
const publishedReleaseStamp = computed(() => props.releasePackages.filter(item => item.state === '已发布')
  .map(item => `${item.id}:${item.publishedAt ?? ''}`).join('|'))
const canShowPlannedOutsideStatus = computed(() => props.active && usesMergedBomStatus() && selectedVersionId.value === 'current')

watch([() => props.projectId, () => props.token, canShowPlannedOutsideStatus,
  () => props.standard, () => props.nonStandard, () => props.electrical, publishedReleaseStamp],
async ([projectId, token, visible, standard, nonStandard, electrical], previous, onCleanup) => {
  if (previous[0] !== projectId || previous[1] !== token) {
    plannedOutsideByItem.value = new Map()
    plannedOutsideStatusUnavailable.value = false
  }
  if (!visible || !projectId || !token || !(standard.length || nonStandard.length || electrical.length)) return

  let active = true
  onCleanup(() => { active = false })
  try {
    const rows = await requestJson<PlannedOutsideRow[]>(`/api/projects/${projectId}/boms/planned-outside`, {}, token)
    if (active) {
      plannedOutsideByItem.value = new Map(rows.map(row => [row.bomItemId, row.releases]))
      plannedOutsideStatusUnavailable.value = false
    }
  } catch {
    if (active) plannedOutsideStatusUnavailable.value = true
  }
}, { immediate: true })

const releaseLocks = useBomReleaseLocks(props, computed(() => props.active && selectedVersionId.value === 'current'
  && !isReleaseView.value && !isOverviewView.value && !releaseComparisonActive.value && comparisonFilter.value !== 'Removed'))
const lockStatusUnavailable = releaseLocks.unavailable
// 只读取当前可见的分类。按物料发布与工作版共用一次查询，历史版本仍展示自己的冻结基线。
const quantityKind = computed(() => {
  const view = releaseKind.value
  if (!(props.active || (props.releasePageActive && isReleaseView.value))
    || !props.projectId || !props.token || props.project?.canReadContent === false
    || !canViewBom(view) || (view !== 'Standard' && view !== 'NonStandard' && view !== 'Electrical')) return
  if (releaseDrawerOpen.value && view !== kind.value && (setBatch.value || selectedReleasePackage.value && !['草稿', '已退回', '发布失败'].includes(selectedReleasePackage.value.state))) return
  if (!releaseDrawerOpen.value && (selectedVersionId.value !== 'current' || releaseComparisonActive.value || comparisonFilter.value === 'Removed')) return
  return view
})
const quantitySource = computed(() => quantityKind.value === 'Standard' ? props.standard
  : quantityKind.value === 'NonStandard' ? props.nonStandard : quantityKind.value === 'Electrical' ? props.electrical : undefined)
const quantityRows = shallowRef<BomSetPreviewRow[]>()
const quantityError = ref('')
const quantityRevision = ref(0)
function refreshQuantities() { quantityRevision.value++ }
const quantityReleaseStamp = computed(() => props.releasePackages
  .filter(pkg => quantityKind.value && (pkg.scope.startsWith(quantityKind.value) || pkg.scope === 'LegacyCombined'))
  .map(pkg => [pkg.id, pkg.state, pkg.publishedAt].join(':')).join('|'))
watch([quantityKind, () => props.projectId, () => props.token, quantitySource, releaseMultiplier, quantityReleaseStamp,
  () => props.project?.effectiveProjectPermissions?.join('|'), quantityRevision],
async ([category, projectId, token], _, onCleanup) => {
  quantityRows.value = undefined
  quantityError.value = ''
  if (!category || !projectId || !token) return
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  try {
    const data = await requestJson<BomSetPreviewRow[]>(`/api/projects/${projectId}/boms/${category}/set-quantities`,
      { signal: controller.signal }, token)
    if (controller.signal.aborted) return
    if (!Array.isArray(data) || data.some(row => !Array.isArray(row.sourceBomItemIds)
      || ![row.targetQuantity, row.publishedQuantity, row.quantity, row.inReviewQuantity ?? 0].every(Number.isFinite)))
      throw new Error('物料数量不完整')
    quantityRows.value = data
  } catch {
    if (!controller.signal.aborted) quantityError.value = '未能核对物料数量，请确认查看权限后重试。'
  }
}, { immediate: true })
const hasCurrentQuantities = computed(() => quantityKind.value === kind.value && !!quantityRows.value
  && selectedVersionId.value === 'current' && !releaseComparisonActive.value && comparisonFilter.value !== 'Removed')
const quantitiesBySource = computed(() => indexBomQuantities(quantityRows.value ?? []))
function rowQuantities(row: EditableBomRow) {
  return row._quickEntry || row._configurationOutside ? undefined : quantitiesBySource.value(row)
}
function quantityValue(row: EditableBomRow, key: keyof BomQuantities) {
  const line = rowQuantities(row)
  return line ? line[key] ?? 0 : '—'
}
const unmatchedQuantityHint = '当前行未计入已保存的物料需求。'
function quantityDetailsTitle(line: BomQuantities | undefined) {
  return line ? '同料号、同单位合计 · ' + bomQuantityText(line) : unmatchedQuantityHint
}
// 套件父行的数量和移除会联动整个实例。子料上的常规操作仍只检查子料自身。
const lockedKitReferences = computed(() => {
  const refs = new Map<string, NonNullable<ReturnType<typeof releaseLocks.lookup>>>()
  for (const row of rows.value) {
    if (!row.engineeringKitReferenceId) continue
    const lock = releaseLocks.lookup(row)
    if (lock) refs.set(row.engineeringKitReferenceId, lock)
  }
  return refs
})
function rowLock(row: EditableBomRow) {
  for (const refId of row._kitReferenceIds ?? []) {
    const lock = lockedKitReferences.value.get(refId)
    if (lock) return lock
  }
  return releaseLocks.lookup(row)
}
const multiplierLocked = computed(() => releaseLocks.hasKind(kind.value))
watch([() => props.projectId, kind, selectedVersionId, () => categoryVersions.value[0]?.id, currentBomMultiplier, canEditMultiplier], lockMultiplierEdit)
function canEditRow(row: EditableBomRow) {
  return canEditCurrentView.value && !rowLock(row)
}
function rejectReleaseLocked(targets: EditableBomRow[]) {
  const locked = targets.find(rowLock)
  if (!locked) return false
  ElMessage.warning(releaseLockHint(rowLock(locked)))
  return true
}

// 锁定的是来源实例。汇总行只要包含任一在审来源，整行不可改写。
async function confirmUnlocked<T>(targets: T[], isLocked: (row: T) => unknown) {
  const unlocked = targets.filter(row => !isLocked(row))
  const count = targets.length - unlocked.length
  if (!count) return unlocked
  if (!unlocked.length) {
    ElMessage.warning(`所选 ${count} 条物料均在审批或发布中，暂不可修改。`)
    return
  }
  const scope = flatPageScope.value
  try {
    await ElMessageBox.confirm(
      `共 ${targets.length} 条物料，${count} 条正在审批或发布，${unlocked.length} 条未锁定。锁定物料将保持不变。`,
      '部分物料已锁定', { type: 'warning', confirmButtonText: '仅处理未锁定物料', cancelButtonText: '取消', closeOnClickModal: false },
    )
  } catch { return }
  if (scope !== flatPageScope.value || !props.active || props.pending || unlocked.some(isLocked)) {
    ElMessage.warning('项目或锁定状态已变化，请重新核对。')
    return
  }
  return unlocked
}
async function withUnlockedSelection(action: () => unknown) {
  const selected = selectedRows.value
  if (selected.some(rowLock)) {
    const unlocked = await confirmUnlocked(selected, rowLock)
    if (!unlocked || selected !== selectedRows.value) return
    selectedIds.value = unlocked.flatMap(row => rowSelectionKey(row) ?? [])
  }
  return action()
}
const stagedReleaseConflict = computed(() => {
  if (!hasStagedEdits.value) return false
  const changedIds = new Set([...stagedEditKeys.value].map(key => key.slice(0, key.lastIndexOf(':'))))
  return rows.value.some(row => rowLock(row) && operationItemIds(row).some(id => changedIds.has(id)))
    || [...changedIds].some(releaseLocks.lockedId)
    || Object.values(configurationQuantityChanges.value).some(change =>
      change.members.some(member => releaseLocks.lockedId(member.mainBomItemId) || lockedKitReferences.value.has(member.mainBomItemId)))
})
const stagedConflictMessage = '部分未保存的物料正在审批或发布，修改已保留。请待解锁后保存，或撤销修改。'

function collectPlannedOutsideStatuses(row: EditableBomRow) {
  if (!canShowPlannedOutsideStatus.value || row._quickEntry || !plannedOutsideByItem.value.size) return []
  const ids = new Set([row.id, ...(row.summaryItemIds ?? row._sourceItemIds ?? [])])
  const releases = new Map<string, BomPlannedOutsideRelease>()
  for (const id of ids) {
    if (!id) continue
    for (const release of plannedOutsideByItem.value.get(id) ?? []) {
      const key = `${release.releasePackageId}|${release.unitCode}`
      const group = releases.get(key)
      if (!group) releases.set(key, { ...release })
      else group.publishedQuantity = group.publishedQuantity == null || release.publishedQuantity == null
        ? null : group.publishedQuantity + release.publishedQuantity
    }
  }
  return [...releases.values()].sort((left, right) => Date.parse(right.publishedAt) - Date.parse(left.publishedAt))
    .map(release => {
      const unit = u9UnitName(release.unitCode)
      const quantity = release.publishedQuantity
      const quantityLabel = quantity == null ? '数量待核对'
        : `${quantity > 0 ? '+' : ''}${quantity.toLocaleString('zh-CN', { maximumFractionDigits: 8 })}${unit ? ` ${unit}` : ''}`
      const label = `计划外 · ${release.reason} ${quantityLabel}`
      const date = new Date(release.publishedAt).toLocaleString('zh-CN', { hour12: false })
      return { label, reason: release.reason, quantityLabel, description: `${label} · ${release.packageNumber} · ${date}` }
    })
}

const plannedOutsideRowCache = new WeakMap<EditableBomRow, ComputedRef<ReturnType<typeof collectPlannedOutsideStatuses>>>()

function plannedOutsideStatuses(row: EditableBomRow) {
  let status = plannedOutsideRowCache.get(row)
  if (!status) {
    status = computed(() => collectPlannedOutsideStatuses(row))
    plannedOutsideRowCache.set(row, status)
  }
  return status.value
}

const bomRowStatusCache = new WeakMap<EditableBomRow, ComputedRef<BomRowStatus[]>>()

function bomRowStatuses(row: EditableBomRow) {
  let status = bomRowStatusCache.get(row)
  if (!status) {
    status = computed(() => collectBomRowStatuses(row))
    bomRowStatusCache.set(row, status)
  }
  return status.value
}

function collectBomRowStatuses(row: EditableBomRow): BomRowStatus[] {
  if (row._quickEntry) return []
  const statuses: BomRowStatus[] = []
  const restricted = historicalRestriction(row)
  if (restricted) {
    statuses.push({ label: restricted, description: historicalRestrictionMessage(row), tone: 'is-warning',
      exceptionTypes: ['历史受限', ...restricted.split('、')] })
  }
  const materialProblems = materialApplicationProblems(row)
  for (const label of new Set(materialProblems.map(problem => problem.label))) {
    const reasons = materialProblems.filter(problem => problem.label === label).map(problem => problem.reason)
    statuses.push({ label, description: [...new Set(reasons)].join('；'), tone: 'is-critical' })
  }
  const reconciliation = reconciliationIssueLabel(row)
  const tone = reconciliationIssueTone(row)
  if (reconciliation && tone === 'is-critical') {
    statuses.push({ label: reconciliation, description: reconciliationDescription(row), tone })
  }
  if (reconciliation && tone !== 'is-critical') {
    statuses.push({ label: reconciliation, description: reconciliationDescription(row), tone,
      exceptionTypes: reconciliation.endsWith('不一致') ? mismatchFields(row).map(field => field + '不一致') : undefined })
  }
  if (!usesMergedBomStatus()) return statuses

  const differences = [...fieldIssues(row)].filter(([, issue]) => issue.tone === 'mismatch')
  const unknownCode = reconciliation === '料号不存在'
  if (!reconciliation && differences.length) {
    const fields = differences.map(([field]) => validationFieldLabel(field as BomValidationField) || '物料分类')
    const label = fields.join('、') + '不一致'
    statuses.push({ label, exceptionTypes: fields.map(field => field + '不一致'), description: differences.map(([, issue]) => issue.message).join('；'), tone: 'is-warning' })
  }

  const checks = materialMasterIssues(row).filter(issue => {
    if (issue === '料品主档校验中' || issue === '待校验料品主档') return false
    if (unknownCode && issue.includes('料号不存在')) return false
    if (issue === '图档品牌缺失' || issue === '图档型号缺失') return false
    if (reconciliation === '物料编码不一致' && (issue === '料品主档已归档' || issue === '料品主档尚未批准')) return false
    if (!issue.includes('与料品主档不一致')) return true
    return !differences.some(([, difference]) => difference.message === issue
      || (difference.comparison?.basis === 'materialMaster' && issue.includes(difference.comparison.field)))
  })
  for (const description of new Set(checks)) {
    const sync = description === '待同步 U9C' || description === 'U9C 同步失败'
    statuses.push({ label: description, description: sync
      ? `料号已批准，${description}。请在料品同步列表核对，同步成功后才能发布。` : description, tone: 'is-warning' })
  }

  const missing = missingRequiredFields(row)
  if (missing.length) {
    const description = '缺少' + missing.join('、')
    const label = missing[0] === '物料编码' ? '待补料号' : '缺少' + missing[0]
    statuses.push({ label, description, exceptionTypes: missing.map(field => field === '物料编码' ? '待补料号' : '缺少' + field) })
  }
  if (!missing.includes('品牌') && fieldIssues(row).get('brand')?.tone === 'missing') {
    statuses.push({ label: '缺少品牌', description: '料品主档有品牌，可在详情确认填入。' })
  }
  if (row.releaseConfirmation) {
    statuses.push({ informational: true, label: '本次无需发布', description: '本次无需发布：' + row.releaseConfirmation.reason })
  } else if (row.releaseExcluded) {
    statuses.push({ informational: true, label: '不发布', description: '不发布：' + (row.releaseExclusionReason || '未记录原因') })
  }
  if (isInventoryReplacement(row)) {
    statuses.push({ informational: true, label: '库存替换', description: '已确认库存替换' })
  }
  return statuses
}

const detailStatuses = computed(() => issueDetailRow.value ? bomRowStatuses(issueDetailRow.value) : [])
const detailPlannedOutside = computed(() => issueDetailRow.value ? plannedOutsideStatuses(issueDetailRow.value) : [])

function displayValue(value: string | number | null | undefined) {
  return value === null || value === undefined || String(value).trim() === '' ? '—' : String(value)
}

function quantityAggregationKey(row: BomItem) {
  const materialCode = row.drawingNumber?.trim().toLocaleLowerCase()
  if (!materialCode) return ''
  return `${materialCode}|${row.unit?.trim().toLocaleLowerCase() ?? ''}`
}

function bomSourceLabel(row: EditableBomRow) {
  if (isMaterialCopy(row)) return '复制为新物料'
  const sources = row._sourceTypes?.length ? row._sourceTypes : [row.source ?? 'Manual']
  return sources.map(source => source === 'U9History' ? 'U9 历史同步' : source === 'Auto' ? '图档自动提取' : source === 'EngineeringKit' ? '套件展开' : source === 'MaterialRelation' ? '关联物料' : '手动添加').join('、')
}

function normalizedAggregationValue(value: string | null | undefined) {
  return value?.trim().toLocaleLowerCase() ?? ''
}

// 同一来源文档、同配置、属性完全一致的实例，即使某一行还没填物料编码，也应归入同一料号。
function partAttributeKey(row: BomItem) {
  if (isMaterialCopy(row)) return copyKey(row)
  if (!row.sourceDocumentId) return ''
  return [
    'document', row.sourceDocumentId, row.sourceConfiguration,
    row.kind, row.unit, row.name, row.specification, row.brand,
    row.material, row.surfaceTreatment, row.heatTreatment, row.weight === null || row.weight === undefined ? '' : String(row.weight), row.remark, row.revision,
  ].map(value => normalizedAggregationValue(value)).join('|')
}

function buildCodedAttributeKeys(items: BomItem[]) {
  const keys = new Map<string, string>()
  items.forEach(item => {
    const materialKey = quantityAggregationKey(item)
    if (!materialKey) return
    const attributeKey = partAttributeKey(item)
    if (attributeKey && !keys.has(attributeKey)) keys.set(attributeKey, `material:${materialKey}`)
  })
  return keys
}

function summaryAggregationKey(row: BomItem, codedAttributeKeys?: Map<string, string>) {
  if (isMaterialCopy(row)) return copyKey(row)
  const materialKey = quantityAggregationKey(row)
  if (materialKey) return `material:${materialKey}`
  const attributeKey = partAttributeKey(row)
  if (!attributeKey) return ''
  return codedAttributeKeys?.get(attributeKey) ?? attributeKey
}

function aggregateSourceRows(items: BomItem[], separatePublication = true): EditableBomRow[] {
  if (items.length && items.every(item => item.summaryItemIds)) return items.map(item => ({
    ...item, _sourceItemIds: item.summaryItemIds, _sourceKinds: item.kind ? [item.kind] : [], _sourceTypes: [item.source ?? 'Manual'],
  }))
  const grouped = new Map<string, EditableBomRow>()
  const codedAttributeKeys = buildCodedAttributeKeys(items)
  items.forEach((item, index) => {
    // 与服务端相同，保留历史行身份，防止同号普通行合并后丢失受限状态。
    const aggregationKey = item.sourceQuantityState?.history ? '' : summaryAggregationKey(item, codedAttributeKeys)
    // 套件引用与普通行分别维护；发布快照也必须保留相同分组，不能将 2 + 1 合为 3 后逐行对比。
    const key = aggregationKey ? `${aggregationKey}|publication:${bomRevisionLabel(item, props.releasePackages, props.versions)}|bom:${separatePublication ? item.isPublishedInBom : ""}:${separatePublication ? item.bomPublishedVersion ?? "" : ""}|kit:${normalizedAggregationValue(item.engineeringKitReferenceId)}|main:${normalizedAggregationValue(item.relationMainBomItemId)}|configured:${item.relationAllocations?.length && !item.engineeringKitReferenceId ? item.id : ""}`
      : (item.id ? `id:${item.id.toLocaleLowerCase()}` : `row:${index}`)
    const existing = grouped.get(key)
    if (!existing) {
      grouped.set(key, {
        ...item,
        _sourceItemIds: item.id ? [item.id] : [],
        _sourceKinds: item.kind ? [item.kind] : [],
        _sourceTypes: [item.source ?? 'Manual'],
      })
      return
    }
    existing.quantity = Number(existing.quantity) + Number(item.quantity)
    if (!existing.drawingNumber?.trim() && item.drawingNumber?.trim()) existing.drawingNumber = item.drawingNumber
    if (item.id && !existing._sourceItemIds?.includes(item.id)) existing._sourceItemIds = [...(existing._sourceItemIds ?? []), item.id]
    if (item.kind && !existing._sourceKinds?.includes(item.kind)) existing._sourceKinds = [...(existing._sourceKinds ?? []), item.kind]
    if (!existing._sourceTypes?.includes(item.source ?? 'Manual')) existing._sourceTypes = [...(existing._sourceTypes ?? []), item.source ?? 'Manual']
    existing.pendingClassification ||= item.pendingClassification
    existing.pendingRemoval ||= item.pendingRemoval
    existing.manualUnmatched ||= item.manualUnmatched
    existing.releaseExcluded ||= item.releaseExcluded
    existing.releaseReviewTokens = { ...existing.releaseReviewTokens, ...item.releaseReviewTokens }
    if (!item.releaseConfirmation) existing.releaseConfirmation = undefined
    existing.isWearPart ||= item.isWearPart
    if (item.impactStage === 'Assembly' || (!existing.impactStage && item.impactStage)) existing.impactStage = item.impactStage
    if (!existing.releaseExclusionReason && item.releaseExclusionReason) existing.releaseExclusionReason = item.releaseExclusionReason
    existing.complete &&= item.complete
  })
  return [...grouped.values()]
}

function reconciliationGroupKey(row: BomItem, fallbackIndex = 0) {
  if (isMaterialCopy(row)) return copyKey(row)
  if (row.sourceDocumentId) return ['document', row.sourceDocumentId, row.sourceConfiguration].map(value => normalizedAggregationValue(value)).join('|')
  const materialKey = quantityAggregationKey(row)
  if (materialKey) return `material:${materialKey}`
  return row.id ? `id:${row.id.toLocaleLowerCase()}` : `row:${fallbackIndex}`
}

function groupReconciliationItems(items: BomItem[]) {
  const groups = new Map<string, BomItem[]>()
  items.filter(item => !item.manuallyExcluded).forEach((item, index) => {
    const key = reconciliationGroupKey(item, index)
    groups.set(key, [...(groups.get(key) ?? []), item])
  })
  return groups
}

function reconciliationKindLabel(value: BomClassification | undefined) {
  return value === 'Standard' ? '标准件BOM' : value === 'NonStandard' ? '非标件BOM' : value === 'Electrical' ? '电气件BOM' : value === 'ComponentDrawing' ? '部件图（仅源数据）' : value === 'Virtual' ? '虚拟件（仅源数据）' : '待分类'
}

function reconciliationGroupKind(items: BomItem[]) {
  return items.find(item => item.kind)?.kind ?? (items.some(item => item.pendingClassification) ? 'Unclassified' : undefined)
}

function reconciliationGroupValue(items: BomItem[], field: keyof BomItem) {
  if (field === 'quantity') return items.length ? formatQuantity(items.reduce((sum, item) => sum + Number(item.quantity || 0), 0)) : ''
  const values = [...new Set(items.map(item => displayValue(item[field] as string | number | undefined)).filter(value => value !== '—'))]
  return values.length > 1 ? '多个值' : values[0] ?? ''
}

function reconciliationItemLabel(items: BomItem[]) {
  const row = items[0]
  if (!row) return '未识别物料'
  const code = row.drawingNumber?.trim()
  const name = row.name?.trim() || row.specification?.trim()
  return [code, name].filter(Boolean).join(' · ') || row.sourceDocumentId || '未编码物料'
}

const reconciliationFieldDefinitions: Array<{ field: keyof BomItem; label: string }> = [
  { field: 'drawingNumber', label: '物料编码' },
  { field: 'name', label: '物料名称' },
  { field: 'unit', label: '单位' },
  { field: 'specification', label: '型号' },
  { field: 'remark', label: '备注信息' },
  { field: 'brand', label: '品牌' },
  { field: 'material', label: '材质' },
  { field: 'surfaceTreatment', label: '表面处理' },
  { field: 'heatTreatment', label: '热处理' },
  { field: 'revision', label: '版本' },
  { field: 'parentDrawingNumber', label: '上级物料编码' },
]

function buildReconciliationDetails(preview: BomGenerationResult) {
  const currentItems = [
    ...maintainedMechanicalRows.value,
    ...sourceDataRows.value.filter(item => item.kind === 'Virtual' || item.kind === 'ComponentDrawing'),
  ]
  const proposedItems = [...preview.standardItems, ...preview.nonStandardItems, ...preview.unclassifiedItems, ...preview.virtualItems, ...preview.componentDrawingItems]
  const currentGroups = groupReconciliationItems(currentItems)
  const sourceGroups = groupReconciliationItems(sourceDataRows.value)
  const proposedGroups = groupReconciliationItems(proposedItems)
  const keys = new Set([...currentGroups.keys(), ...sourceGroups.keys(), ...proposedGroups.keys()])
  const details: ReconciliationDetail[] = []
  const push = (groupKey: string, type: ReconciliationChangeType, items: BomItem[], field: string, current: string, source: string, proposed: string, action: string) => {
    details.push({ key: `${groupKey}:${type}:${field}`, groupKey, type, item: reconciliationItemLabel(items), field, current: current || '—', source: source || '—', proposed: proposed || '—', action, instances: Math.max(1, items.length) })
  }

  keys.forEach(groupKey => {
    const current = currentGroups.get(groupKey) ?? []
    const source = sourceGroups.get(groupKey) ?? []
    const proposed = proposedGroups.get(groupKey) ?? []
    const displayItems = proposed.length ? proposed : current.length ? current : source
    const proposedKind = reconciliationGroupKind(proposed)
    const currentKind = reconciliationGroupKind(current)
    const sourceKind = reconciliationGroupKind(source)
    const instances = source.length ? source : displayItems

    if (!current.length && proposed.length) {
      push(groupKey, 'Added', instances, '整行', '', reconciliationKindLabel(sourceKind), reconciliationKindLabel(proposedKind), `提醒人工确认是否加入${reconciliationKindLabel(proposedKind)}`)
      return
    }
    if (!proposed.length || proposed.some(item => item.pendingRemoval || item.manualUnmatched)) {
      push(groupKey, 'Removed', instances, '来源状态', reconciliationKindLabel(currentKind), source.length ? '仍存在' : '最新源数据中不存在', '待处理', '提醒人工处理，不自动删除')
      return
    }
    if (currentKind !== proposedKind)
      push(groupKey, 'Classification', instances, '物料分类', reconciliationKindLabel(currentKind), reconciliationKindLabel(sourceKind), reconciliationKindLabel(proposedKind), '提醒人工核对分类')

    const currentQuantity = reconciliationGroupValue(current, 'quantity')
    const sourceQuantity = reconciliationGroupValue(source, 'quantity')
    const proposedQuantity = reconciliationGroupValue(proposed, 'quantity')
    if (currentQuantity !== proposedQuantity)
      push(groupKey, 'Quantity', instances, '数量', currentQuantity, sourceQuantity, proposedQuantity, '提醒人工核对数量')

    reconciliationFieldDefinitions.forEach(({ field, label }) => {
      const currentValue = reconciliationGroupValue(current, field)
      const sourceValue = reconciliationGroupValue(source, field)
      const proposedValue = reconciliationGroupValue(proposed, field)
      if (currentValue !== proposedValue) {
        push(groupKey, 'Attribute', instances, label, currentValue, sourceValue, proposedValue, '提醒人工核对属性')
        return
      }
      const manualFields = proposedKind === 'Standard'
        ? ['drawingNumber', 'specification', 'brand']
        : proposedKind === 'NonStandard' ? ['specification', 'material', 'surfaceTreatment'] : []
      if (manualFields.includes(field) && sourceValue && currentValue !== sourceValue)
        push(groupKey, 'Manual', instances, label, currentValue, sourceValue, proposedValue, '仅提示差异，不自动覆盖')
    })
  })
  return details
}

const reconciliationDetails = computed(() => reconciliationPreview.value ? buildReconciliationDetails(reconciliationPreview.value) : [])
const filteredReconciliationDetails = computed(() => reconciliationFilter.value === 'All'
  ? reconciliationDetails.value
  : reconciliationDetails.value.filter(item => item.type === reconciliationFilter.value))
const reconciliationSummary = computed(() => {
  const count = (type: ReconciliationChangeType) => new Set(reconciliationDetails.value.filter(item => item.type === type).map(item => item.groupKey)).size
  return {
    total: new Set(reconciliationDetails.value.map(item => item.groupKey)).size,
    instances: new Set(reconciliationDetails.value.flatMap(item => Array.from({ length: item.instances }, (_, index) => `${item.groupKey}:${index}`))).size,
    added: count('Added'), quantity: count('Quantity'), attribute: count('Attribute'), classification: count('Classification'), manual: count('Manual'), removed: count('Removed'),
  }
})

function toggleStructureRow(structureKey: string) {
  const next = new Set(expandedStructurePaths.value)
  if (next.has(structureKey)) next.delete(structureKey)
  else next.add(structureKey)
  expandedStructurePaths.value = next
}

function displayModeStorageKey(projectId: string) {
  return `pdm:bom-display:${projectId || 'default'}`
}

function restoreDisplayMode(projectId: string) {
  if (typeof window === 'undefined') return
  window.localStorage.setItem(displayModeStorageKey(projectId),'Summary')
  displayMode.value = 'Summary'
}

function formatQuantity(value: number) {
  return Number(value.toFixed(4)).toString()
}

function quantityDisplay(row: BomItem) {
  return formatQuantity(Number(row.quantity))
}

function quantityTitle(row: BomItem) {
  return displayMode.value === 'Summary' && operationItemIds(row as EditableBomRow).length > 1
    ? `当前汇总数量：${quantityDisplay(row)}；输入新的汇总总数量`
    : `当前数量：${quantityDisplay(row)}`
}

function normalizedReferenceValue(value?: string) {
  return value?.trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '').toLocaleLowerCase('zh-CN') ?? ''
}

// Build once per reference-data change, not once per cell on every selection update.
const parentAssemblyIndex = computed(() => {
  const root = props.referenceRoot
  const byPath = new Map<string, Map<string, DocumentNode>>()
  const byDocument = new Map<string, Map<string, DocumentNode>>()
  const byConfiguration = new Map<string, Map<string, DocumentNode>>()
  const byDrawingNumber = new Map<string, SummaryParentAssembly>()
  const addParent = (index: Map<string, Map<string, DocumentNode>>, key: string, parent: DocumentNode) => {
    let parents = index.get(key)
    if (!parents) index.set(key, parents = new Map())
    parents.set(parent.id, parent)
  }
  const visit = (node: DocumentNode, parentAssembly?: DocumentNode) => {
    if (node.kind === 'Assembly') {
      const key = normalizedReferenceValue(node.drawingNumber)
      if (!byDrawingNumber.has(key)) byDrawingNumber.set(key, node)
    }
    const nextParentAssembly = node.kind === 'Assembly' ? node : parentAssembly
    if (node !== root && parentAssembly) {
      addParent(byPath, normalizedReferenceValue(node.instancePath), parentAssembly)
      if (node.documentId) {
        addParent(byDocument, node.documentId, parentAssembly)
        addParent(byConfiguration, JSON.stringify([node.documentId, normalizedReferenceValue(node.configuration)]), parentAssembly)
      }
    }
    node.children.forEach(child => visit(child, nextParentAssembly))
  }
  if (root) visit(root)
  props.documents.forEach(document => {
    if (document.kind !== 'Assembly') return
    const key = normalizedReferenceValue(document.drawingNumber)
    if (!byDrawingNumber.has(key)) byDrawingNumber.set(key, document)
  })
  return { byPath, byDocument, byConfiguration, byDrawingNumber }
})

function summaryQuantityParentAssembly(item: BomItem): SummaryParentAssembly | undefined {
  if (isMaterialCopy(item)) return
  const root = props.referenceRoot
  const sourceItem = rawSourceRowFor(item) ?? item
  const sourcePath = normalizedReferenceValue(sourceItem.sourceInstancePath)
  const sourceDocumentId = sourceItem.sourceDocumentId?.trim()
  const sourceConfiguration = normalizedReferenceValue(sourceItem.sourceConfiguration)
  const index = parentAssemblyIndex.value
  const pathMatches = sourcePath ? index.byPath.get(sourcePath) : undefined

  const pathParent = pathMatches?.size === 1 ? pathMatches.values().next().value : undefined
  if (pathParent) return pathParent

  const parentDrawingNumber = sourceItem.parentDrawingNumber?.trim() || item.parentDrawingNumber?.trim()
  if (parentDrawingNumber) {
    const key = normalizedReferenceValue(parentDrawingNumber)
    const document = index.byDrawingNumber.get(key)
    if (document) return document
  }

  const documentMatches = sourceDocumentId
    ? sourceConfiguration
      ? index.byConfiguration.get(JSON.stringify([sourceDocumentId, sourceConfiguration]))
      : index.byDocument.get(sourceDocumentId)
    : undefined
  const documentParent = documentMatches?.size === 1 ? documentMatches.values().next().value : undefined
  return documentParent ?? (root?.kind === 'Assembly' ? root : undefined)
}

function parentDrawingNumberDisplay(item: BomItem) {
  return item.parentDrawingNumber?.trim() || summaryQuantityParentAssembly(item)?.drawingNumber?.trim() || '—'
}

const sourceRowIndex = computed(() => {
  const byId = new Map<string, BomItem>()
  const byDocument = new Map<string, BomItem[]>()
  sourceDataRows.value.forEach(item => {
    if (item.id && !byId.has(item.id)) byId.set(item.id, item)
    if (!item.sourceDocumentId) return
    let items = byDocument.get(item.sourceDocumentId)
    if (!items) byDocument.set(item.sourceDocumentId, items = [])
    items.push(item)
  })
  return { byId, byDocument }
})
const sourceReferenceCollator = new Intl.Collator(undefined, { sensitivity: 'accent' })

function rawSourceRowFor(row: BomItem) {
  if (isMaterialCopy(row)) return
  const index = sourceRowIndex.value
  return (row.id ? index.byId.get(row.id) : undefined)
    ?? (row.sourceDocumentId ? index.byDocument.get(row.sourceDocumentId)?.find(item => {
      if (item.sourceInstancePath && row.sourceInstancePath)
        return sourceReferenceCollator.compare(item.sourceInstancePath, row.sourceInstancePath) === 0
      return sourceReferenceCollator.compare(item.sourceConfiguration ?? '', row.sourceConfiguration ?? '') === 0
    }) : undefined)
}

function bomQuantityTotal(row: BomItem) {
  if (isSourceView.value) return undefined
  return bomQuantityTotals.value.get(quantityTotalKey(row, bomQuantityKeys.value)) ?? Number(row.quantity)
}

function publishedQuantityTotal(row: BomItem) {
  return publishedQuantityTotals.value.get(quantityTotalKey(row, publishedQuantityKeys.value))
}

function sourceQuantityTotal(row: BomItem) {
  const source = rawSourceRowFor(row)
  if (!source) return undefined
  return sourceQuantityTotals.value.get(quantityTotalKey(source, sourceQuantityKeys.value)) ?? Number(source.quantity)
}

function quantityReferenceDisplay(value: number | undefined) {
  return value === undefined ? '—' : formatQuantity(value)
}

function isManualBomEntry(row: BomItem) {
  return row.source === 'Manual' && !isMaterialCopy(row) && !row.sourceDocumentId && !row.sourceInstancePath
}

function sourceQuantityMissingReason(row: BomItem) {
  if (isMaterialCopy(row)) return '复制物料单独计算，源数据保留在原物料。'
  if (isManualBomEntry(row)) return '手工新增，未关联图档源数据。'
  if (!row.sourceDocumentId && !row.sourceInstancePath) {
    if (row.source === 'MaterialRelation' || row.source === 'EngineeringKit') return '由配套或套件带入，未关联图档源数据。'
  }
  if (props.sourceDataError) return '图档源数据读取失败，请刷新后核对。'
  if (!props.sourceDataLoaded) return '正在读取图档源数据。'
  return '当前图档源数据未找到对应物料实例。'
}

function quantityReference(row: EditableBomRow) {
  if (row._quickEntry || isWearPartView.value) return
  // 累计已发与悬停明细复用同一行。历史视图或未匹配到当前需求时仅展示原发布基线。
  const detail = hasCurrentQuantities.value ? rowQuantities(row) : undefined
  const published = detail?.publishedQuantity ?? publishedQuantityTotal(row) ?? 0
  const progress = historicalRestriction(row) || row.releaseExcluded || row.manuallyExcluded || row.pendingClassification ? undefined : bomReleaseProgress(detail)
  const origin = row.sourceQuantityState?.history
  const total = origin ? Number(row.quantity) : bomQuantityTotal(row)
  const source = origin?.total ?? sourceQuantityTotal(row)
  const sourceSummary = source === undefined ? `—（${sourceQuantityMissingReason(row)}）` : quantityReferenceDisplay(source)
  const sourceMismatch = total !== undefined && source !== undefined && releaseQuantity(total) !== releaseQuantity(source)
  const summary = origin ? '历史基线 ' + origin.mother + ' / ' + origin.version + ' · U9 原始总量 ' + origin.total + '，不乘套数。' : '当前BOM单套合计：' + quantityReferenceDisplay(total) + '；源数据合计：' + sourceSummary
  const status = origin && progress === 'complete' ? '历史需求已覆盖' : progress === 'complete' ? '已全部发布' : progress === 'pending' ? '仍有待发布数量' : ''
  const title = [
    detail ? quantityDetailsTitle(detail) + '\n' + summary : '已发布基线总量（含冻结倍率）：' + quantityReferenceDisplay(published) + '；' + summary,
    historicalRestrictionMessage(row),
    !detail && hasCurrentQuantities.value && !origin ? unmatchedQuantityHint : '',
    [status, sourceMismatch ? origin ? '维护总量与历史基线不一致' : '单套总量与源数据不一致' : ''].filter(Boolean).join(' · '),
  ].filter(Boolean).join('\n')
  return {
    title,
    published: quantityReferenceDisplay(published),
    total: quantityReferenceDisplay(total),
    source: quantityReferenceDisplay(source),
    progress,
    sourceMismatch,
    manual: source === undefined && isManualBomEntry(row),
  }
}

function documentIsReleased(document: ManagedDocument) {
  return document.state === 'Released' || document.state === 2
}

function drawingsFor(row: BomItem) {
  return drawingsForMaterial(currentDrawingReviewCandidates.value, operationItemIds(row), row.sourceDocumentId)
}

const releaseDrawingReviewIndex = computed(() => indexReleaseDrawingReviews(props.releasePackages))

function drawingProgress(candidates: DrawingReviewCandidate[]): DrawingApprovalStatus | undefined {
  if (candidates.length < 2) return
  const approved = candidates.filter(c => c.state === 'ApprovedCurrent' || c.currentDrawingApproved).length
  return { label: '已批准 ' + approved + '/' + candidates.length,
    title: candidates.map(c => c.drawingNumber + ' · ' + (c.reason || (c.currentDrawingApproved ? '已批准' : '待审核'))).join('\n'),
    tone: candidates.some(c => c.state === 'Unavailable') ? 'danger' : approved === candidates.length ? 'success' : 'warning' }
}

function drawingApprovalStatus(row: BomItem): DrawingApprovalStatus {
  const candidates = drawingsFor(row)
  const releaseApproval = releaseDrawingApprovalForMaterial(releaseDrawingReviewIndex.value, candidates, operationItemIds(row))
  if (releaseApproval) return releaseApproval
  const progress = drawingProgress(candidates)
  if (progress) return progress
  const candidate = candidates[0]
  if (candidate?.state === 'ApprovedCurrent' || candidate?.currentDrawingApproved)
    return { label: '已批准', title: '图纸审批已批准', tone: 'success' }
  if (candidate?.state === 'InReview') return { label: '待审核', title: candidate.reason || '图纸正在审核', tone: 'warning' }
  if (candidate?.state === 'Unavailable') return { label: '不可审核', title: candidate.reason || '图纸当前不可审核', tone: 'danger' }
  return { label: '待发起', title: candidate?.reason || '图纸尚未发起审核', tone: 'neutral' }
}

function currentDrawingStatus(row: BomItem): DrawingApprovalStatus {
  const candidates = drawingsFor(row)
  const releaseApproval = releaseDrawingApprovalForMaterial(releaseDrawingReviewIndex.value, candidates, operationItemIds(row))
  if (releaseApproval) return releaseApproval
  const progress = drawingProgress(candidates)
  if (progress) return progress
  const candidate = candidates[0]
  const hasDrawing = Boolean(candidate?.drawingDocumentId) || drawingSlots(row).some(slot => slot.kind === '2D' && slot.document)
  if (!hasDrawing) return { label: '无2D图纸', title: candidate?.reason || '尚未关联2D工程图', tone: 'danger' }
  if (candidate?.state === 'ApprovedCurrent') return { label: '2D已批准', title: '当前版本2D图纸已审批通过', tone: 'success' }
  if (candidate?.state === 'InReview') return { label: '2D审核中', title: candidate.reason || '当前版本2D图纸正在审核', tone: 'warning' }
  return { label: '有2D待审核', title: candidate?.reason || '已关联2D图纸，当前版本尚未确认审批通过', tone: 'neutral' }
}

/** 图纸列的两个位置：2D工程图、3D模型；已发布的可以下载，缺失或未发布的置灰显示。 */
function drawingSlots(row: BomItem): BomDrawingSlot[] {
  const slots: BomDrawingSlot[] = [
    { kind: '2D', title: '尚未关联2D工程图' },
    { kind: '3D', title: '尚未关联3D模型' },
  ]
  if (!row.sourceDocumentId || (isMaterialCopy(row) && selectedVersion.value?.state !== 'Released'
    && !row.isPublishedInBom && !publishedNonStandardItem(row))) return slots
  const sourceDocument = props.documents.find(document => document.id === row.sourceDocumentId)
  if (!sourceDocument) return slots
  const modelDocumentId = sourceDocument.kind === 'Drawing'
    ? props.documentRelations.find(relation => relation.drawingDocumentId === sourceDocument.id)?.modelDocumentId
    : sourceDocument.id
  const drawingIds = new Set(sourceDocument.kind === 'Drawing' ? [sourceDocument.id]
    : props.documentRelations.filter(r => r.modelDocumentId === sourceDocument.id).map(r => r.drawingDocumentId))
  const drawings = props.documents.filter(d => d.kind === 'Drawing' && drawingIds.has(d.id))
  const model = props.documents.find(document => document.id === modelDocumentId && document.kind !== 'Drawing')
  if (drawings.length > 1) slots.unshift(...drawings.slice(1).map(() => ({ kind: '2D' as const, title: '尚未发布' })))
  return slots.map((slot, index) => {
    const document = slot.kind === '2D' ? drawings[index] : model
    if (!document) return slot
    return documentIsReleased(document) || selectedVersion.value?.state === 'Released'
      ? { ...slot, document, released: true }
      : { ...slot, document, title: `${document.drawingNumber} 尚未发布，暂不能下载` }
  })
}

function normalizedPreviewFormat(value: 'Step' | 'Pdf' | 0 | 1) {
  return value === 'Pdf' || value === 1 ? 'Pdf' : 'Step'
}

function previewFileName(link: BomDrawingLink) {
  const baseName = link.document.fileName.replace(/\.[^.]+$/, '') || link.document.drawingNumber || link.document.name
  return `${baseName}.${link.kind === '2D' ? 'pdf' : 'step'}`
}

// 增补包只绑定实际变更项；所选BOM中的未变更图档沿此前正式发布绑定取用。
const historicalDrawingPackages = computed(() => {
  const selected = selectedVersion.value
  if (!selected) return []
  const packageVersion = (release: ReleasePackageSummary) => {
    const id = kind.value === 'NonStandard' ? release.nonStandardBomVersionId : kind.value === 'Standard' ? release.standardBomVersionId : release.electricalBomVersionId
    const label = kind.value === 'NonStandard' ? release.nonStandardBomRevision : kind.value === 'Standard' ? release.standardBomRevision : release.electricalBomRevision
    return categoryVersions.value.find(version => id ? version.id === id : version.label === label)
  }
  const packages = props.releasePackages.filter(release => release.state === '已发布'
    && (releasePackageMatchesKind(release, kind.value) || release.scope === 'LegacyCombined'))
    .map(release => ({ release, version: packageVersion(release) }))
  if (!packages.some(entry => entry.version?.id === selected.id)) return []
  return packages.filter(entry => entry.version && entry.version.versionNumber <= selected.versionNumber)
    .sort((left, right) => right.version!.versionNumber - left.version!.versionNumber
      || (right.release.publishedAt ?? '').localeCompare(left.release.publishedAt ?? ''))
    .map(entry => entry.release)
})

function historicalDrawingVersion(documentId: string, versions: DocumentVersionSummary[], packages: ReleasePackageSummary[]) {
  const released = versions.filter(version => version.status === 'Released' || version.status === 1)
  for (const release of packages) {
    const binding = release.versionBindings?.find(value => value.documentId === documentId)
    if (binding) return released.find(version => version.id === binding.versionId
      || (version.releasePackageId === release.id && version.sourceVersionId === binding.versionId))
    // 历史包没有冻结绑定时，只使用明确归属于该包的正式版本，不按日期或图号猜测。
    if (!release.versionBindings) {
      const version = released.find(value => value.releasePackageId === release.id)
      if (version) return version
    }
  }
}

const drawingPreviewUrl = ref('')
const drawingPreviewTitle = ref('')
const drawingPreviewFileName = ref('')
const drawingPreviewOpen = ref(false)
function clearDrawingPreview() {
  if (drawingPreviewUrl.value) URL.revokeObjectURL(drawingPreviewUrl.value)
  drawingPreviewUrl.value = ''
}
onBeforeUnmount(clearDrawingPreview)

async function downloadDrawing(link: BomDrawingLink, row?: BomItem) {
  if (!props.token || downloadingDrawingIds.value.has(link.document.id)) return
  const selection = selectedVersionId.value
  const historical = selection !== 'current'
  const bomLabel = selectedVersion.value?.label ?? ''
  const packages = historicalDrawingPackages.value
  downloadingDrawingIds.value = new Set(downloadingDrawingIds.value).add(link.document.id)
  try {
    if (link.kind === '2D') {
      const available = (await listProductionDrawings(props.token, true, props.project?.id || props.projectId || link.document.projectId))
        .filter(item => item.documentId === link.document.id && (!row || productionDrawingForRow(item, row)))
      if (selection !== selectedVersionId.value) return
      const item = historical ? packages.map(release => available.find(item => item.releasePackageId === release.id)).find(Boolean)
        : available.find(item => item.isCurrent) ?? available[0]
      if (!item) { ElMessage.warning('所选BOM未找到对应发布包的正式2D图纸，请在发布记录中核对。'); return }
      if (!item.pdfReady) { ElMessage.warning('对应发布包的PDF尚未就绪，请在发布记录中核对。'); return }
      const blob = await readProductionDrawingPreview(item, props.token)
      if (selection !== selectedVersionId.value) return
      clearDrawingPreview()
      drawingPreviewUrl.value = URL.createObjectURL(new Blob([blob], { type: 'application/pdf' }))
      const quantity = item.bomQuantities?.length === 1 ? ` · 本次下发${item.bomQuantities[0].netIssueQuantity}` : ''
      const number = row && isMaterialCopy(row) && row.drawingNumber ? row.drawingNumber : item.drawingNumber
      drawingPreviewTitle.value = `2D图纸预览 · ${number} · ${item.revision} · ${item.releasePackageNumber}${quantity}${row ? ` · ${historical ? '所选' : '当前'}BOM数量${row.quantity}` : ''}`
      drawingPreviewFileName.value = `${item.releasePackageNumber}-${number}.pdf`
      drawingPreviewOpen.value = true
      return
    }
    const versions = await listDocumentVersions(link.document.id, props.token)
    const expectedFormat = 'Step'
    if (selection !== selectedVersionId.value) return
    const version = historical ? historicalDrawingVersion(link.document.id, versions, packages)
      : versions.find(candidate => candidate.status === 'Released' || candidate.status === 1)
    if (!version) {
      ElMessage.warning(historical ? `${bomLabel}未找到该${link.kind}图纸的历史发布绑定，请在发布记录中核对。` : `${link.kind}图纸尚无正式发布版本。`)
      return
    }
    if (!version.preview || normalizedPreviewFormat(version.preview.format) !== expectedFormat) {
      ElMessage.warning(`${historical ? `${bomLabel}对应的` : ''}${link.kind}图纸${version.revision.display}版预览尚未生成，请在对应发布记录中重试转图。`)
      return
    }
    const fileName = historical ? previewFileName(link).replace(/\.(pdf|step)$/, `-${version.revision.display}.$1`) : previewFileName(link)
    await downloadDocumentPreviewFile(link.document.id, version.id, fileName, props.token)
  } catch (error) {
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : `${link.kind}图纸读取失败。`))
  } finally {
    const next = new Set(downloadingDrawingIds.value)
    next.delete(link.document.id)
    downloadingDrawingIds.value = next
  }
}

function saveCurrentBom() {
  if (stagedReleaseConflict.value) { ElMessage.warning(stagedConflictMessage); return }
  if (props.pending || automaticSavePending.value) return
  if (releaseComparisonActive.value) { ElMessage.warning('当前为发布包只读对比，请返回BOM后再保存。'); return }
  if (rows.value.some(row => draftKitRequests.has(row))) {
    ElMessage.warning('套件正在识别展开，请完成后再保存BOM。')
    return
  }
  if (rows.value.some(row => !row.id && /^UKIT-/i.test(row.drawingNumber.trim()))) {
    ElMessage.warning('套件料号尚未展开，请完成识别后再保存；仅可引用已发布套件。')
    return
  }
  if (rows.value.some(row => draftKitModels.get(row) === String(row.specification ?? '').trim().toUpperCase())) {
    ElMessage.warning('套件型号尚未展开，请完成套件选择或重新识别后再保存BOM。')
    return
  }
  pruneInlineMaterialMatches()
  if (inlineMaterialMatches.size) {
    ElMessage.warning('请先完成行内料品匹配；匹配失败可重试或确认保留手工输入，重复候选须确认选择。')
    return
  }
  if (kind.value !== 'Standard' && kind.value !== 'NonStandard' && kind.value !== 'Electrical') return
  const fractional = quantityDisplayRows.value.find(row => !row._quickEntry && !row.manuallyExcluded && !row.pendingRemoval
    && requiresWholeQuantity(row.unit) && !Number.isInteger(Number(row.quantity)))
  if (fractional) { ElMessage.error(`物料“${fractional.drawingNumber || fractional.name}”为计件数量，必须填写整数。`); return }
  if (kind.value === 'NonStandard' && props.validationRules.nonStandard.includes('material')) {
    const missingMaterialRows = rows.value
      .filter(row => Number(row.quantity) > 0 && !hasValidationValue(row, 'material'))
      .map(row => row.sequence)
    if (missingMaterialRows.length > 0) {
      ElMessage.error(`非标件BOM保存前必须补全材质；第 ${missingMaterialRows.join('、')} 行缺少材质`)
      return
    }
  }
  const unconfirmed = rows.value.find(row => {
    const key = rowSelectionKey(row)
    return key && unconfirmedDuplicateDraftRows.has(key)
  })
  if (unconfirmed) {
    ElMessage.error(`“${unconfirmed.specification || unconfirmed.name || unconfirmed.drawingNumber || '当前物料'}”存在重复料品，请完成多选一确认后再保存`)
    return
  }
  for (const row of [...rows.value]) mergeDuplicateDraft(row)
  discardDraftsOnNextSourceRefresh = true
  saveRequested = 'manual'
  const rawById = new Map(rawSourceRows.value.flatMap(item => item.id ? [[item.id, item] as const] : []))
  if (rawSourceRows.value.some(item => item.summaryItemIds)) {
    const fieldsById = new Map<string, string[]>()
    for (const key of stagedEditKeys.value) {
      const separator = key.lastIndexOf(':')
      const id = key.slice(0, separator)
      fieldsById.set(id, [...(fieldsById.get(id) ?? []), key.slice(separator + 1)])
    }
    const compact = rows.value.map((row, index) => ({ ...row, sequence: index + 1,
      editedFields: [...new Set(operationItemIds(row).flatMap(id => fieldsById.get(id) ?? []))].filter(field => field !== 'engineeringKitReference'),
    }))
    relationReminderPendingAfterSave.value = true
    const kept = new Set(compact.flatMap(row => row.summaryItemIds ?? []))
    const removedKits = rawSourceRows.value.filter(row => row.summaryItemIds && row.engineeringKitReferenceId
      && !row.summaryItemIds.some(id => kept.has(id)))
      .map(row => ({ ...row, editedFields: ['removeEngineeringKit'] }))
    if(compact[0] && Object.keys(configurationQuantityChanges.value).length)compact[0].configurationQuantities = Object.values(configurationQuantityChanges.value)
    emitWorkingSave(kind.value, [...compact, ...removedKits])
    return true
  }
  const expanded = rows.value.flatMap<BomItem>(row => {
    const { _clientKey, _quickEntry, _sourceItemIds, _sourceKinds, _sourceTypes, ...displayItem } = row
    if (!_sourceItemIds?.length) return [{ ...displayItem, complete: dataStatusIssues(row).length === 0 }]
        const quantityChanged = _sourceItemIds.some(id=>stagedEditKeys.value.has(`${id}:quantity`))
    return (quantityChanged && _sourceItemIds.length > 1 && !row.engineeringKitReferenceId && !row.relationMainBomItemId && !row.relationAllocations?.length ? _sourceItemIds.slice(0,1) : _sourceItemIds).flatMap(id => {
      const original = rawById.get(id)
      if (!original) return []
      const item = {
        ...original,
        quantity: quantityChanged ? Number(row.quantity) : Number(original.quantity),
        isSummaryQuantity: quantityChanged || original.isSummaryQuantity || original.source === 'Summary',
        consolidatedSourceIds: quantityChanged ? _sourceItemIds : undefined,
      }
      // A summary row represents multiple instances; only edited fields may overwrite them.
      for (const field of ['kind', 'drawingNumber', 'name', 'unit', 'material', 'specification', 'remark', 'brand',
        'surfaceTreatment', 'heatTreatment', 'weight', 'isWearPart', 'impactStage', 'inventoryReplacementMaterialCode', 'inventoryReplacementOriginalMaterialCode', 'revision', 'parentDrawingNumber'] as const) {
        if (stagedEditKeys.value.has(`${id}:${field}`)) Object.assign(item, { [field]: displayItem[field] })
      }
      return [{ ...item, complete: dataStatusIssues(item).length === 0 }]
    })
  }).map((item, index) => ({ ...item, sequence: index + 1 }))
  relationReminderPendingAfterSave.value = true
  if(expanded[0] && Object.keys(configurationQuantityChanges.value).length)expanded[0].configurationQuantities = Object.values(configurationQuantityChanges.value)
  emitWorkingSave(kind.value, expanded)
  return true
}

function autoSaveStorageKey() {
  return `pdm-bom-auto-save-minutes:${props.username.trim().toLowerCase()}`
}

function changeAutoSaveMinutes(event: Event) {
  const interval = Number((event.target as HTMLSelectElement).value)
  if (!autoSaveIntervals.includes(interval)) return
  autoSaveMinutes.value = interval
  try { window.localStorage.setItem(autoSaveStorageKey(), String(interval)) } catch { /* 本次打开期间仍可使用所选间隔。 */ }
}

function autoSaveCurrentBom() {
  if (autoSaveState === 'paused' || stagedReleaseConflict.value) return
  if (!props.active || !canEditCurrentView.value || props.pending || saveRequested || issueDetailRow.value
    || editingCell.value || draggedRowIndex.value !== null || configurationQuantityEditing.value
    || materialCodeResolving.value || inlineMaterialMatches.size || !hasStagedEdits.value) return
  const focusedEditor = document.activeElement?.matches('input, select, textarea, [contenteditable="true"]')
    && bomViewport.value?.contains(document.activeElement)
  const openDialog = Array.from(document.querySelectorAll('[role="dialog"][aria-modal="true"]')).some(dialog => dialog.getClientRects().length > 0)
  if (focusedEditor || openDialog || rows.value.some(row => {
    const key = rowSelectionKey(row)
    return draftMaterialLookups.get(row)?.pending || (key && unconfirmedDuplicateDraftRows.has(key))
      || (!row.id && !hasQuickEntryInformation(row))
  })) return
  if (saveCurrentBom()) {
    saveRequested = 'automatic'
    automaticSavePending.value = true
    void nextTick(() => { if (!props.pending) automaticSavePending.value = false })
  }
}

function discardStagedEdits() {
  pendingMaterialLink.value = null
  pendingInventoryReferences.clear()
  stagedEditKeys.value = new Set()
  saveRequested = false
  refreshRows(false)
  ElMessage.success('未保存的BOM修改已撤销')
}

async function requestKind(nextKind: BomView) {
  if (automaticSavePending.value || !canViewBom(nextKind)) return
  if (nextKind !== 'Source') displayMode.value = 'Summary'
  if (nextKind === kind.value) {
    if (nextKind === 'Source') emit('kindChange', nextKind)
    return
  }
  if (hasStagedEdits.value) {
    try {
      await ElMessageBox.confirm(
        `当前BOM有 ${stagedEditCount.value} 条物料未保存，切换分类将放弃这些修改。是否继续？`,
        '放弃未保存修改？',
        { confirmButtonText: '放弃修改并切换', cancelButtonText: '取消', type: 'warning', closeOnClickModal: false },
      )
    } catch (error) {
      if (error === 'cancel' || error === 'close') return
      throw error
    }
    stagedEditKeys.value = new Set()
    saveRequested = false
    refreshRows(false)
  }
  if (!canViewBom(nextKind)) return
  kind.value = nextKind
  emit('kindChange', nextKind)
}

async function openHierarchyBom(projectId: string, targetKind: Exclude<BomKind, 'Unclassified'>) {
  if (projectId === props.projectId) await requestKind(targetKind)
  else emit('openBom', projectId, targetKind)
}

const quantityResolving = ref(false)
function canResolveSourceQuantity() {
  return !quantityResolving.value && !hasStagedEdits.value && !props.pending && isSourceView.value
    && !!props.projectId && !!props.token && hasBomOperation('update')
}
async function decideSourceQuantity(diff: BomSourceQuantityDifference, action: 'quantity-retain' | 'quantity-follow' | 'quantity-pending') {
  if (!canResolveSourceQuantity() || !props.projectId || !props.token) return
  const projectId = props.projectId, token = props.token
  const current = () => props.projectId === projectId && props.token === token && reconciliationDrawerOpen.value
    && reconciliationPreview.value?.quantityDifferences?.includes(diff)
  let reason = ''
  quantityResolving.value = true
  try {
    if (action === 'quantity-retain') {
      const answer = await ElMessageBox.prompt(`${diff.materialCode || diff.name} 图档用量为 ${diff.sourceQuantity}，保留人工数量 ${diff.manualQuantity}。`,
        '保留并注明原因', { inputType: 'textarea', inputPlaceholder: '请填写保留原因', inputValue: diff.reason || '',
          inputValidator: value => !!value?.trim() && value.trim().length <= 200 || '请填写 1 至 200 字的保留原因',
          confirmButtonText: '确认保留', cancelButtonText: '取消' })
      reason = answer.value.trim()
    } else if (action === 'quantity-follow') {
      await ElMessageBox.confirm(diff.sourceQuantity === 0
        ? `${diff.materialCode || diff.name} 的图档数量为 0。确认将该行移入回收站？已发布版本保持不变。`
        : `确认将 ${diff.materialCode || diff.name} 的人工数量从 ${diff.manualQuantity} 改为本次图档用量 ${diff.sourceQuantity}？`,
        '跟随来源', { type: 'warning', confirmButtonText: diff.sourceQuantity === 0 ? '移入回收站' : '确认调整', cancelButtonText: '取消' })
    } else {
      await ElMessageBox.confirm('标记待确认后保留当前数量，清除原保留原因。', '待确认', { confirmButtonText: '确认', cancelButtonText: '取消' })
    }
    if (!current() || props.pending || hasStagedEdits.value || !hasBomOperation('update')) return
    await resolveBomSourceQuantity(projectId, diff.itemId, action, diff.expectedToken, reason, token)
    if (props.projectId !== projectId || props.token !== token) return
    emit('materialRelationsApplied')
    ElMessage.success('数量处理结果已保存。')
    if (current()) await requestGenerate()
  } catch (error) {
    if (!current() || error === 'cancel' || error === 'close') return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '数量处理失败，请重新核对。'))
    if (error && typeof error === 'object' && 'status' in error && error.status === 409) await requestGenerate()
  } finally { quantityResolving.value = false }
}

async function requestGenerate() {
  if (!props.previewReconciliation) {
    emit('generate', false)
    return
  }
  reconciliationDrawerOpen.value = true
  reconciliationPreviewLoading.value = true
  reconciliationPreviewError.value = ''
  reconciliationPreview.value = null
  reconciliationFilter.value = 'All'
  try {
    reconciliationPreview.value = await props.previewReconciliation()
  } catch (error) {
    reconciliationPreviewError.value = error instanceof Error ? error.message : '机械BOM对账预览失败'
  } finally {
    reconciliationPreviewLoading.value = false
  }
}


type U9BomDifference = { row: EditableBomRow; field: 'name' | 'specification' | 'brand' | 'material' | 'surfaceTreatment' | 'remark' | 'weight' | 'unit'; label: string; before: string; after: string; selected: boolean }
const u9BomDifferences = ref<U9BomDifference[]>([])
const u9BomPreviewOpen = ref(false)
const u9BomReading = ref(false)
async function previewU9BomDifferences() {
  if (!props.token || !canEditCurrentView.value || !selectedRows.value.length) return
  if (hasStagedEdits.value) { ElMessage.warning('请先保存或撤销当前修改，再核对U9属性。'); return }
  u9BomReading.value = true
  try {
    const differences: U9BomDifference[] = []
    const codes = [...new Set(selectedRows.value.map(row => row.drawingNumber.trim()).filter(Boolean))]
    for (const code of codes) {
      const result = await queryU9Material(code, props.token)
      if (result.responseCode !== 0) throw new Error(result.responseMessage || `U9查询失败：${code}`)
      const matches = result.items.filter(item => item.u9ItemCode?.trim() === code)
      if (matches.length !== 1) throw new Error(`${code} 在U9未找到唯一料品，请先核对料号关联。`)
      const item = matches[0]!
      const fields = [
        ['name', '名称', item.u9ItemName], ['specification', '型号', item.u9Specification],
        ['brand', '品牌', item.u9Brand], ['material', '材质', item.u9Material],
        ['surfaceTreatment', '表面处理', item.u9SurfaceTreatment], ['remark', '备注', item.u9Description],
        ['weight', '重量', item.u9Weight == null ? undefined : String(item.u9Weight)],
        ['unit', '单位', item.u9UnitCode ? u9UnitName(item.u9UnitCode) : undefined],
      ] as const
      for (const row of selectedRows.value.filter(row => row.drawingNumber.trim() === code)) {
        for (const [field, label, value] of fields) {
          if (value == null) continue
          const before = String(row[field] ?? '').trim()
          const after = String(value).trim()
          if (before !== after) differences.push({ row, field, label, before, after, selected: false })
        }
      }
    }
    u9BomDifferences.value = differences
    if (!differences.length) { ElMessage.success('所选料号的BOM属性与U9一致。'); return }
    u9BomPreviewOpen.value = true
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : 'U9属性核对失败') }
  finally { u9BomReading.value = false }
}
function confirmU9BomDifferences() {
  if (!canEditCurrentView.value || props.pending) return
  const selected = u9BomDifferences.value.filter(item => item.selected)
  if (!selected.length || rejectReleaseLocked(selected.map(item => item.row))) return
  for (const item of selected) {
    item.row[item.field] = item.after
    markStagedEdits(item.row, [item.field])
  }
  u9BomPreviewOpen.value = false
  saveCurrentBom()
}
function markStagedEdits(row: EditableBomRow, fields: string[]) {
  const next = new Set(stagedEditKeys.value)
  updateStagedEdits(next, row, fields)
  stagedEditKeys.value = next
}

function fieldDiffers(row: EditableBomRow, saved: BomItem, field: string) {
  if (field === 'engineeringKitReference') return true
  if (field === 'quantity') return Number(row.quantity) !== Number(saved.quantity)
  if (field === 'isWearPart') return !!row.isWearPart !== !!saved.isWearPart
  const key = field as keyof BomItem
  return (row[key] ?? '') !== (saved[key] ?? '')
}

function updateStagedEdits(next: Set<string>, row: EditableBomRow, fields: string[]) {
  const saved = row.id && savedRowsById.value.get(row.id)
  if (!saved) return addStagedEdits(next, row, fields)
  const ids = operationItemIds(row)
  for (const field of fields) {
    const changed = fieldDiffers(row, saved, field)
    for (const id of ids) {
      const key = `${id}:${field}`
      if (changed) next.add(key)
      else next.delete(key)
    }
  }
}

function addStagedEdits(next: Set<string>, row: EditableBomRow, fields: string[]) {
  const persistedIds = operationItemIds(row)
  const targets = persistedIds.length ? persistedIds : [row._clientKey ?? `row:${row.sequence}`]
  targets.forEach(itemId => fields.forEach(field => next.add(`${itemId}:${field}`)))
}

function setWearPart(row: EditableBomRow, event: Event) {
  if (!canEditCurrentView.value || isSourceView.value || isWearPartView.value) return
  row.isWearPart = (event.target as HTMLSelectElement).value === 'true'
  markStagedEdits(row, ['isWearPart'])
}

function impactStageLabel(value: BomItem['impactStage']) {
  return value === 'Assembly' ? '装配' : value === 'Commissioning' ? '调试' : '—'
}

function setImpactStage(row: EditableBomRow, event: Event) {
  if (!canEditCurrentView.value || isSourceView.value || isWearPartView.value) return
  const value = (event.target as HTMLSelectElement).value
  row.impactStage = value === 'Assembly' || value === 'Commissioning' ? value : undefined
  markStagedEdits(row, ['impactStage'])
}

function invalidateConfigurationQuantities(input:BatchUpdateBomItemsInput) {
  if(input.fields.some(field=>['drawingNumber','unit','kind'].includes(field)) && Object.values(configurationQuantityChanges.value).some(change=>change.members.some(member=>input.itemIds.includes(member.mainBomItemId)))) {
    configurationQuantityChanges.value={};configurationQuantityPreview.value=null
    ElMessage.warning('料号、分类或单位已变更，原数量联动已撤销；请保存并核对配置后，再修改数量。')
  }
}
function batchInputRows(itemIds: string[]) {
  const ids = new Set(itemIds)
  return rows.value.filter(row => operationItemIds(row).some(id => ids.has(id)))
}
function applyBatchInputToRows(input: BatchUpdateBomItemsInput, targets = batchInputRows(input.itemIds)) {
  invalidateConfigurationQuantities(input)
  targets.forEach(row => {
    input.fields.forEach(field => {
      if (field === 'unit' && input.unit !== undefined) row.unit = input.unit
      else if (field === 'drawingNumber' && input.drawingNumber !== undefined) row.drawingNumber = input.drawingNumber
      else if (field === 'name' && input.name !== undefined) row.name = input.name
      else if (field === 'specification' && input.specification !== undefined) row.specification = input.specification
      else if (field === 'remark' && input.remark !== undefined) row.remark = input.remark
      else if (field === 'brand' && input.brand !== undefined) row.brand = input.brand
      else if (field === 'material' && input.material !== undefined) row.material = input.material
      else if (field === 'surfaceTreatment' && input.surfaceTreatment !== undefined) row.surfaceTreatment = input.surfaceTreatment
      else if (field === 'heatTreatment' && input.heatTreatment !== undefined) row.heatTreatment = input.heatTreatment
      else if (field === 'weight' && input.weight !== undefined) row.weight = input.weight
      else if (field === 'isWearPart' && input.isWearPart !== undefined) row.isWearPart = input.isWearPart
      else if (field === 'impactStage') row.impactStage = input.impactStage ?? undefined
      else if (field === 'quantity' && input.quantity !== undefined) row.quantity = input.quantity
      else if (field === 'revision' && input.revision !== undefined) row.revision = input.revision
    })
    markStagedEdits(row, input.fields)
  })
}

function cancelMaterialReferenceSearch() {
  materialReferenceSearch?.abort()
  materialReferenceLoading.value = false
}

async function loadMaterialReferencePage(page: number) {
  const bomKind = kind.value
  if (!props.token || (bomKind !== 'Standard' && bomKind !== 'NonStandard' && bomKind !== 'Electrical')) return
  cancelMaterialReferenceSearch()
  materialReferenceError.value = ''
  const pageSize = materialReferencePageSize.value
  if (materialResolutionCandidates.length) {
    materialReferencePage.value = page
    materialReferenceTotal.value = materialResolutionCandidates.length
    materialReferenceResults.value = materialResolutionCandidates.slice((page - 1) * pageSize, page * pageSize)
    return
  }
  const controller = new AbortController()
  materialReferenceSearch = controller
  materialReferenceLoading.value = true
  try {
    const loaded = await listMaterialPage(props.token, {
      ...materialReferenceFilters, page, pageSize, sortBy: 'materialCode', sortOrder: 'asc',
      picker: { type: 'bomReference', kind: bomKind },
    }, controller.signal)
    if (controller.signal.aborted) return
    materialReferencePage.value = loaded.page
    materialReferenceResults.value = loaded.items
    materialReferenceTotal.value = loaded.total
    materialReferenceBrandOptions.value = loaded.brandOptions ?? []
  } catch (error) {
    if (controller.signal.aborted) return
    materialReferenceResults.value = []
    materialReferenceTotal.value = 0
    materialReferenceError.value = error instanceof Error ? error.message : '料品主档查询失败，请重试。'
  } finally {
    if (!controller.signal.aborted) materialReferenceLoading.value = false
  }
}

function searchMaterialReferences() {
  materialResolutionCandidates = []
  materialReferenceFilters = { query: materialReferenceQuery.value, brand: materialReferenceBrandInput.value }
  return loadMaterialReferencePage(1)
}

async function showMaterialReference(query: string, brand = '', reason = '', candidates: PdmMaterial[] = []) {
  materialReferenceMode.value = 'material'
  materialReferenceQuery.value = query
  materialReferenceBrandInput.value = brand
  materialReferenceFilters = { query, brand }
  materialReferenceReason.value = reason
  materialReferenceResults.value = []
  materialReferenceTotal.value = 0
  materialReferenceBrandOptions.value = [...new Set(candidates.map(item => item.brand?.trim()).filter((value): value is string => Boolean(value)))].sort()
  materialResolutionCandidates = [...candidates].sort((left, right) => left.materialCode.localeCompare(right.materialCode, 'zh-CN', { numeric: true }))
  materialReferencePageSize.value = 20
  materialReferencePage.value = 1
  materialReferenceOpen.value = true
  await loadMaterialReferencePage(1)
}

async function openMaterialReference() {
  if (selectedRows.value.length > 1 || isSourceView.value || !props.projectId || !props.token) return
  await showMaterialReference(selectedRows.value[0]?.drawingNumber ?? '')
}

function switchToMaterialReference() {
  if (materialReferenceMode.value === 'material') return
  void openMaterialReference()
}

watch([materialReferenceOpen, materialReferenceMode], ([open, mode]) => {
  if (!open || mode !== 'material') cancelMaterialReferenceSearch()
})
watch([() => props.projectId, () => props.token, kind], () => {
  materialReferenceOpen.value = false
  cancelMaterialReferenceSearch()
})
onBeforeUnmount(cancelMaterialReferenceSearch)

function referenceWeight(candidate: PdmMaterial, row?: EditableBomRow) {
  if (candidate.weight === null || candidate.weight === undefined) return ''
  if (row) {
    const previous = comparison.value.entries.get(comparisonRowReference(row))?.previous
    for (const item of [row, previous]) {
      if (!item?.weight || normalizedAggregationValue(item.drawingNumber) !== normalizedAggregationValue(candidate.materialCode)) continue
      const weight = item.weight.trim()
      if (/^[+-]?(?:\d+(?:\.\d+)?|\.\d+)$/.test(weight) && Number(weight) === candidate.weight) return item.weight
    }
  }
  return String(candidate.weight)
}

function referenceDifference(candidate:PdmMaterial) {
  const row=selectedRows.value[0]
  if (!row) return ''
  const differences = [
    ['料号', row.drawingNumber, candidate.materialCode],
    ['名称', row.name, candidate.name],
    ['型号', row.specification, candidate.specification],
    ['品牌', row.brand, candidate.brand],
    ['单位', u9UnitName(row.unit), u9UnitName(candidate.unitCode)],
    ['材质', row.material, candidate.material],
    ['表面处理', row.surfaceTreatment, candidate.surfaceTreatment],
    ['重量', row.weight, referenceWeight(candidate, row)], ['备注', row.remark, candidate.remark]
  ].filter(([,before,after])=>String(before ?? '').trim()!==String(after ?? '').trim())
  return differences.map(([label,before,after])=>`${label} ${comparisonValue(before)} → ${comparisonValue(after)}`).join('，')
}
// 图档版次与 BOM 发布状态独立，旧接口未返回发布标记时才从版本信息判断。
function isPublishedReference(row: EditableBomRow) {
  return row.isPublishedInBom ?? (Boolean(row.bomPublishedVersion) || isFromReleasedBaseline(row) || rowPublishedVersion(row) !== '未发布')
}

async function applyMaterialReference(material: PdmMaterial) {
  if (!props.projectId || !props.token || (kind.value !== 'Standard' && kind.value !== 'NonStandard' && kind.value !== 'Electrical')) return
  let target: EditableBomRow | undefined = selectedRows.value[0]
  if (selectedRows.value.length > 1 || !hasBomOperation(target?.id ? 'update' : 'create')) {
    ElMessage.warning('没有相应的新增或修改权限。'); return
  }
  const difference = referenceDifference(material)
  if (target?.id && difference) {
    const valid = captureBomOperation('update')
    const published = isPublishedReference(target)
    const impact = `${difference}。将更新 ${operationItemIds(target).length} 个来源实例的物料属性，数量保持不变。`
    const confirmed = await ElMessageBox.confirm(
      published ? `该物料已发布。${impact}此次只修改工作版，已发布快照保持不变，变更需重新发布后生效。` : impact,
      published ? '确认替换已发布物料' : '确认替换物料',
      {confirmButtonText:'确认替换',cancelButtonText:'取消',type:'warning'}).then(()=>true,()=>false)
    if (!confirmed || !valid() || selectedRows.value[0] !== target || referenceDifference(material) !== difference
      || isPublishedReference(target) !== published) return
  }
  if (!target) {
    target = addRow()
    if (!target) { ElMessage.warning('当前不能新增物料，请检查新增权限。'); return }
    const key = target ? rowSelectionKey(target) : undefined
    if (key) selectedIds.value = [key]
  }
  if (!target) return
  try {
    if (rejectReleaseLocked([target])) return
    if (isMaterialCopy(target)) { ElMessage.warning('非标件副本在终审后独立分配料号，不能手动关联料品。'); return }
    // Freeze the original members before the new code changes the grouping key.
    const itemIds = target.id ? [...operationItemIds(target)] : undefined
    const weight = referenceWeight(material, target.id ? target : undefined)
    target.drawingNumber = material.materialCode
    target.name = material.name
    target.unit = material.unitCode
    target.specification = material.specification ?? ''
    target.remark = material.remark ?? ''
    target.brand = material.brand ?? ''
    target.material = material.material ?? ''
    target.surfaceTreatment = material.surfaceTreatment ?? ''
    target.weight = weight
    markStagedEdits(target, ['drawingNumber', 'name', 'unit', 'specification', 'remark', 'brand', 'material', 'surfaceTreatment', 'weight'])
    const targetKey = rowSelectionKey(target)
    if (targetKey) unconfirmedDuplicateDraftRows.delete(targetKey)
    materialReferenceOpen.value = false
    if (!target.id) {
      const merged = mergeDuplicateDraft(target, true)
      if (merged !== target) { saveCurrentBom(); return }
    }
    pendingMaterialLink.value = { kind: kind.value, materialId: material.id, materialCode: material.materialCode, sequence: target.sequence, clientKey: target._clientKey ?? '', itemIds }
    saveCurrentBom()
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '料品引用失败')
  }
}

async function openKitReference() {
  kitReferenceDraft = undefined
  if (isSourceView.value || !props.projectId || !props.token) return
  materialReferenceMode.value = 'kit'
  materialReferenceOpen.value = true
  kitReferenceLoading.value = true
  kitReferenceQuery.value = ''
  selectedKitId.value = ''
  kitReferenceQuantity.value = 1
  selectedOptionalKitComponentIds.value = []
  try {
    kitReferenceItems.value = (await listEngineeringKits(props.token, true)).filter(kit => kit.isActive !== false)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '套件加载失败')
  } finally {
    kitReferenceLoading.value = false
  }
}

function selectEngineeringKit(kitId: string) {
  selectedKitId.value = kitId
  selectedOptionalKitComponentIds.value = []
}

async function confirmKitDuplicates(expansion: EngineeringKitExpansion, replacingRow?: BomItem) {
  const existingCodes = new Set(rows.value.filter(item => item !== replacingRow && !item.manuallyExcluded).map(item => item.drawingNumber.trim().toLocaleLowerCase()).filter(Boolean))
  const duplicates = expansion.lines.filter(item => existingCodes.has(item.materialCode.trim().toLocaleLowerCase()))
  if (duplicates.length) {
    await ElMessageBox.confirm(
      `套件展开后有 ${duplicates.length} 个料号已存在于当前BOM：${duplicates.map(item => item.materialCode).join('、')}。系统将保留独立套件来源，发布时按真实料号汇总。是否确认引用？`,
      '重复料号确认',
      { confirmButtonText: '确认引用', cancelButtonText: '取消', type: 'warning' },
    )
  }
}

function engineeringKitRows(expansion: EngineeringKitExpansion, targetKind: BomKind): EditableBomRow[] {
  return expansion.lines.map(line => withClientKey({
    kind: targetKind,
    sequence: rows.value.length + 1,
    drawingNumber: line.materialCode,
    name: line.materialName,
    quantity: line.quantity,
    unit: line.unit,
    material: line.material,
    specification: line.specification,
    remark: line.remark,
    brand: line.brand,
    surfaceTreatment: line.surfaceTreatment,
    weight: line.weight,
    revision: 'W1',
    complete: true,
    source: 'EngineeringKit',
    engineeringKitReferenceId: expansion.referenceId,
    engineeringKitId: expansion.kitId,
    engineeringKitRevisionId: expansion.revisionId,
    engineeringKitCode: expansion.kitCode,
    engineeringKitVersionNumber: expansion.versionNumber,
    engineeringKitComponentId: line.kitComponentId,
    engineeringKitComponentOptional: line.isOptional,
  }))
}

async function expandDraftKitCode(row: BomItem, field: 'drawingNumber' | 'specification' = 'drawingNumber') {
  if (!props.token || row.id || row.engineeringKitReferenceId || !canEditCurrentView.value || isSourceView.value) return false
  const value = String(row[field] ?? '').trim().toUpperCase()
  const quantity = Number(row.quantity)
  if (field === 'drawingNumber' && (!Number.isFinite(quantity) || quantity <= 0)) { ElMessage.warning('套件数量必须大于0。'); return true }
  if (materialReferenceOpen.value && materialReferenceMode.value === 'kit' && kitReferenceDraft?.row === row && kitReferenceDraft.isCurrent()) return true
  if (materialReferenceOpen.value && materialReferenceMode.value === 'kit' && kitReferenceDraft?.row === row && kitReferenceDraft.isCurrent()) return true
  const pending = draftKitRequests.get(row)
  if (pending?.field === field && pending.value === value && pending.quantity === quantity) return true
  const request = { field, value, quantity }
  const projectId = props.projectId, targetKind = kind.value, token = props.token
  draftKitRequests.set(row, request)
  const matchesRow = () => rows.value.includes(row) && props.projectId === projectId && props.token === token
    && kind.value === targetKind && canEditCurrentView.value && String(row[field] ?? '').trim().toUpperCase() === value && Object.is(Number(row.quantity), quantity)
  const isCurrent = () => draftKitRequests.get(row) === request && matchesRow()
  try {
    const kits = await listEngineeringKits(token, true)
    if (!isCurrent()) return true
    const matches = kits.filter(item => item.isActive !== false && (field === 'specification' ? item.model : item.code)?.trim().toUpperCase() === value
      && item.revisions.some(revision => revision.id === item.currentReleasedRevisionId && revision.state === 'Released'))
    if (!matches.length && kits.some(item => item.isActive === false && (field === 'specification' ? item.model : item.code)?.trim().toUpperCase() === value)) {
      ElMessage.warning('套件已停用，请恢复启用后再引用。'); return true
    }
    if (field === 'specification' && !matches.length) return false
    if (field === 'specification') draftKitModels.set(row, value)
    if (!Number.isFinite(quantity) || quantity <= 0) { ElMessage.warning('套件数量必须大于0。'); return true }
    if (!matches.length) { ElMessage.warning('未找到已发布的套件料号“' + value + '”，请核对料号和发布状态。'); return true }
    materialReferenceMode.value = 'kit'; materialReferenceOpen.value = true; kitReferenceLoading.value = false
    kitReferenceItems.value = matches; kitReferenceQuery.value = value; kitReferenceQuantity.value = quantity
    selectedKitId.value = matches.length === 1 ? matches[0]!.id : ''; selectedOptionalKitComponentIds.value = []
    kitReferenceDraft = { row, isCurrent: matchesRow }
  } catch (error) {
    if (error === 'cancel' || error === 'close' || !isCurrent()) return true
    if (field === 'specification' && draftKitModels.get(row) !== value) return false
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '套件识别展开失败，请重试。'))
  } finally {
    if (draftKitRequests.get(row) === request) draftKitRequests.delete(row)
  }
  return true
}

async function applyEngineeringKit() {
  const kit = selectedEngineeringKit.value, revision = selectedEngineeringKitRevision.value, draft = kitReferenceDraft
  const quantity = Number(kitReferenceQuantity.value), projectId = props.projectId, targetKind = kind.value, token = props.token
  if (!kit || !revision || !token || kitReferenceApplying.value) return
  if (!Number.isFinite(quantity) || quantity <= 0) { ElMessage.warning('套件数量必须大于0。'); return }
  const isCurrent = () => materialReferenceOpen.value && props.projectId === projectId && props.token === token
    && kind.value === targetKind && canEditCurrentView.value && selectedKitId.value === kit.id && Number(kitReferenceQuantity.value) === quantity
    && (!draft || draft.isCurrent())
  if (!isCurrent()) { ElMessage.warning('原BOM行已变化，请关闭后重新识别套件。'); return }
  kitReferenceApplying.value = true
  try {
    const expansion = await expandEngineeringKit(kit.id, { revisionId: revision.id, quantity, selectedOptionalComponentIds: selectedOptionalKitComponentIds.value }, token)
    if (!isCurrent()) return
    await confirmKitDuplicates(expansion, draft?.row)
    if (!isCurrent()) return
    const added = engineeringKitRows(expansion, targetKind as BomKind)
    if (!added.length) { ElMessage.warning('该套件没有可展开的明细，请核对已发布版本。'); return }
    const index = draft ? rows.value.indexOf(draft.row) : currentPageInsertionIndex()
    if (draft) {
      added.forEach(item => { item.parentDrawingNumber = draft.row.parentDrawingNumber; item.isWearPart = draft.row.isWearPart; item.impactStage = draft.row.impactStage })
      const key = rowSelectionKey(draft.row)
      if (key) {
        autoLinkedDraftRows.delete(key); unconfirmedDuplicateDraftRows.delete(key)
        stagedEditKeys.value = new Set([...stagedEditKeys.value].filter(item => !item.startsWith(key + ':')))
      }
    }
    rows.value.splice(index, draft ? 1 : 0, ...added)
    resequence()
    added.forEach(row => markStagedEdits(row, ['engineeringKitReference']))
    materialReferenceOpen.value = false; kitReferenceDraft = undefined
    revealInsertedRows(added)
    if (!draft) saveCurrentBom()
    await nextTick()
    ElMessage.success('已确认添加套件 ' + expansion.kitCode + ' / V' + String(expansion.versionNumber).padStart(2, '0') + '，展开 ' + added.length + ' 个真实料品' + (draft ? '，请保存BOM。' : '。'), { scope: 'page' })
  } catch (error) {
    if (error === 'cancel' || error === 'close' || !isCurrent()) return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '套件展开失败，请重试。'))
  } finally {
    kitReferenceApplying.value = false
  }
}

async function removeSelectedKitReferences() {
  if (!selectedKitReferenceIds.value.length) return
  const valid = captureBomOperation('update')
  const selected = selectedKitReferenceIds.value
  const references = new Set(selected.some(id => lockedKitReferences.value.has(id))
    ? await confirmUnlocked(selected, id => lockedKitReferences.value.has(id)) : selected)
  if (!references.size || !valid() || selected !== selectedKitReferenceIds.value) return
  try {
    await ElMessageBox.confirm(`将移除选中引用对应的 ${references.size} 个完整套件及其全部必选/可选子料，是否继续？`, '移除套件引用', { confirmButtonText: '确认移除', cancelButtonText: '取消', type: 'warning' })
  } catch { return }
  if (!valid() || !canEditCurrentView.value || selected !== selectedKitReferenceIds.value) return
  const removed = rows.value.filter(item => item.engineeringKitReferenceId && references.has(item.engineeringKitReferenceId))
  if (rejectReleaseLocked(removed)) return
  rows.value = rows.value.filter(item => !item.engineeringKitReferenceId || !references.has(item.engineeringKitReferenceId))
  resequence()
  selectedIds.value = []
  removed.forEach(row => markStagedEdits(row, ['engineeringKitReference']))
  saveCurrentBom()
}

function allocationsFor(mainId: string) { return relationAllocations.value[mainId] ?? [] }

function relationAllocationName(order: number) {
  let letters = ''
  while (order > 0) { order--; letters = String.fromCharCode(65 + order % 26) + letters; order = Math.floor(order / 26) }
  return `组合${letters}`
}

function normalizeRelationAllocationName(name: string) {
  const match = /^组合\s*(\d+)$/.exec(name.trim())
  const order = match ? Number(match[1]) : 0
  return Number.isSafeInteger(order) && order > 0 ? relationAllocationName(order) : name
}

function nextRelationAllocationName(mainId: string) {
  const names = new Set(allocationsFor(mainId).map(item => item.name))
  let order = 1
  while (names.has(relationAllocationName(order))) order++
  return relationAllocationName(order)
}

function relationChoiceKey(mainBomItemId: string, groupId: string, allocationId?: string) {
  return `${mainBomItemId}|${allocationId ?? selectedRelationAllocations.value[mainBomItemId] ?? allocationsFor(mainBomItemId)[0]?.id ?? mainBomItemId}|${groupId}`
}

function relationChoice(mainBomItemId: string, groupId: string, allocationId?: string) {
  return relationChoices.value[relationChoiceKey(mainBomItemId, groupId, allocationId)] ?? []
}

function relationNoAccessory(mainBomItemId: string, groupId: string, allocationId?: string) {
  return relationNoAccessoryConfirmed.value[relationChoiceKey(mainBomItemId, groupId, allocationId)] === true
}

function relationNoAccessoryReason(mainBomItemId: string, groupId: string, allocationId?: string) {
  return relationNoAccessoryReasons.value[relationChoiceKey(mainBomItemId, groupId, allocationId)] ?? ''
}


function isSingleRelationGroup(group: MaterialRelationGroupCheck) {
  return group.selectionMode === 'Single' || (group.selectionMode as unknown) === 0
}

function isPerMainRelationQuantity(value: unknown) {
  return value === 'PerMainQuantity' || value === 0
}

function updateRelationChoice(mainBomItemId: string, groupId: string, value: string | string[]) {
  if (relationApplying.value) return
  const key = relationChoiceKey(mainBomItemId, groupId)
  relationChoices.value = { ...relationChoices.value, [key]: Array.isArray(value) ? value : value ? [value] : [] }
  relationNoAccessoryReasons.value[key] = ''
  relationNoAccessoryConfirmed.value = { ...relationNoAccessoryConfirmed.value, [key]: false }
}

async function confirmRelationNoAccessory(mainBomItemId: string, groupId: string) {
  if (relationApplying.value) return
  try {
    const group = relationCheckByMainId.value.get(mainBomItemId)?.groups.find(item => item.groupId === groupId)
    if (!group) return
    const key = relationChoiceKey(mainBomItemId, groupId)
    let reason = ''
    if (group.isRequired) {
      const result = await ElMessageBox.prompt(`“${group.groupName}”为必配组，原因将显示在审批明细中。`, '确认无需配套', {
        inputType: 'textarea', inputPlaceholder:'请说明本次无需配套的具体原因', confirmButtonText:'确认无需配套', cancelButtonText:'取消',
        inputValidator: value => !!value?.trim() && value.trim().length <= 200 || '请填写 1 至 200 字的具体原因'
      })
      reason = result.value.trim()
    } else await ElMessageBox.confirm('确认本次该主物料无需配套吗？确认后会清空当前组已选的关联物料。', '二次确认', {
      type: 'warning', confirmButtonText: '确认无需配套', cancelButtonText: '取消', confirmButtonClass: 'pdm-danger-confirm',
    })
    relationNoAccessoryReasons.value[key] = reason
    relationChoices.value = { ...relationChoices.value, [key]: [] }
    relationNoAccessoryConfirmed.value = { ...relationNoAccessoryConfirmed.value, [key]: true }
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '无需配套确认失败')
  }
}

function reopenRelationGroup(mainBomItemId: string, groupId: string) {
  if (relationApplying.value) return
  relationNoAccessoryConfirmed.value = { ...relationNoAccessoryConfirmed.value, [relationChoiceKey(mainBomItemId, groupId)]: false }
}

function updateRelationMultiple(mainBomItemId: string, groupId: string, value: unknown) {
  updateRelationChoice(mainBomItemId, groupId, Array.isArray(value) ? value.map(String) : [])
}

function updateRelationSingle(mainBomItemId: string, groupId: string, value: unknown) {
  updateRelationChoice(mainBomItemId, groupId, value == null ? '' : String(value))
}

function initializeRelationChoices(result: MaterialRelationCompleteness) {
  const next: Record<string, string[]> = {}
  const nextNoAccessory: Record<string, boolean> = {}
  const nextReasons: Record<string, string> = {}
  const allocations: Record<string, RelationAllocationDraft[]> = {}
  for (const main of result.mainMaterials) {
    const saved = main.allocations?.length ? main.allocations : [{ id: main.mainBomItemId, name: '统一配置', quantity: main.mainQuantity,
      groups: main.groups.map(group => ({ groupId: group.groupId,
        optionIds: !main.isArchived && group.autoSelectUnique && group.suggestedOptionId && !group.selectedOptionIds.length
          && group.reviewDecision == null && group.options.some(option => option.id === group.suggestedOptionId)
          ? [group.suggestedOptionId] : group.selectedOptionIds,
        confirmNoAccessory: group.reviewDecision === 'NoAccessory' || group.reviewDecision === 1, noAccessoryReason: group.reviewReason })) }]
    allocations[main.mainBomItemId] = saved.map(item => ({ id: item.id, name: normalizeRelationAllocationName(item.name), quantity: item.quantity }))
    for (const allocation of saved) for (const group of allocation.groups) {
      const key = relationChoiceKey(main.mainBomItemId, group.groupId, allocation.id)
      next[key] = [...group.optionIds]
      nextNoAccessory[key] = group.confirmNoAccessory
      nextReasons[key] = group.noAccessoryReason ?? ''
    }
  }
  relationAllocations.value = allocations
  selectedRelationAllocations.value = Object.fromEntries(Object.entries(allocations).map(([main, items]) => [main, items[0]!.id]))
  selectedRelationBatchIds.value = []
  relationChoices.value = next
  relationNoAccessoryConfirmed.value = nextNoAccessory
  relationNoAccessoryReasons.value = nextReasons
  savedRelationDrafts.value = Object.fromEntries(result.mainMaterials.map(main => [main.mainBomItemId, relationDraftContent(main.mainBomItemId)]))
  for (const main of result.mainMaterials) {
    const source = [...props.standard, ...props.electrical].find(item => item.id === main.mainBomItemId
      || item.engineeringKitReferenceId === main.mainBomItemId)
    const recovered = recoverRelationAllocations(main, (source?.engineeringKitReferenceId === main.mainBomItemId
      ? source.engineeringKitRelationAllocations : source?.relationAllocations) ?? [])
    if (!recovered) continue
    relationAllocations.value[main.mainBomItemId] = recovered.map(item => ({ id: item.id,
      name: normalizeRelationAllocationName(item.name), quantity: item.quantity }))
    selectedRelationAllocations.value[main.mainBomItemId] = recovered[0]!.id
    for (const allocation of recovered) for (const group of allocation.groups) {
      const key = relationChoiceKey(main.mainBomItemId, group.groupId, allocation.id)
      relationChoices.value[key] = [...group.optionIds]
      relationNoAccessoryConfirmed.value[key] = group.confirmNoAccessory
      relationNoAccessoryReasons.value[key] = ''
    }
  }
}

async function loadRelationCompleteness(showError = true) {
  if (!projectWritable.value || relationApplying.value) return null
  if (!props.projectId || !props.token) return
  const sequence = ++relationLoadSequence
  relationLoading.value = true
  try {
    const result = await getMaterialRelationCompleteness(props.projectId, props.token)
    if (sequence !== relationLoadSequence) return null
    relationCompleteness.value = result
    initializeRelationChoices(result)
    return result
  } catch (error) {
    if (sequence !== relationLoadSequence) return null
    relationCompleteness.value = null
    if (showError) ElMessage.error(error instanceof Error ? error.message : '配套完整性加载失败')
    return null
  } finally { if (sequence === relationLoadSequence) relationLoading.value = false }
}

async function remindRelationsAfterBomSave() {
  const result = await loadRelationCompleteness(false)
  if (result?.incompleteGroupCount)
    ElMessage.warning(`BOM已保存；另有 ${result.incompleteGroupCount} 个关联物料组待核对，完成选配或确认无需配套后才能发布`)
}

const relationGroupId = ref('')
const visibleRelationGroups = computed(() => {
  const main = selectedRelationMainCheck.value
  if (!main) return []
  const current = main.groups.find(group => group.groupId === relationGroupId.value) ?? main.groups[0]
  return current ? [current] : []
})
watch([selectedRelationMainId, () => selectedRelationAllocation.value?.id], () => { relationGroupId.value = '' }, { flush: 'sync' })

function relationTarget(row: EditableBomRow) {
  if (rowLock(row)) return
  if (!projectWritable.value || !props.token || !props.projectId || selectedVersionId.value !== 'current'
    || row._configurationOutside || (kind.value !== 'Standard' && kind.value !== 'Electrical')) return
  return row._quantityMembers?.find(member => {
    const main = relationCheckByMainId.value.get(member.mainBomItemId)
    return main && !main.isArchived && main.groups.length
  })
}

function canSelectDraftRelations(row: EditableBomRow) {
  return !row.id && !row._quickEntry && !row._configurationChild && canEditCurrentView.value && hasBomOperation('create')
    && supportsMaterialCodes.value && publishedRelationCodes.value.has(materialLookupValue(row.drawingNumber))
}

function isCurrentRelationOpen(request: PendingRelationOpen) {
  return pendingRelationOpen === request && props.projectId === request.projectId && props.token === request.token
    && kind.value === request.kind && canEditCurrentView.value
}

async function saveBomAndOpenRelations(row: EditableBomRow, target?: { mainBomItemId: string; allocationId?: string }) {
  const { projectId, token } = props
  const requestedKind = kind.value
  if (!projectId || !token || props.pending || pendingRelationOpen || relationApplying.value
    || !(target ? canEditCurrentView.value : canSelectDraftRelations(row))) return
  const materialCode = materialLookupValue(row.drawingNumber)
  if (stagedEditCount.value > 1) {
    try {
      await ElMessageBox.confirm(`当前 BOM 有 ${stagedEditCount.value} 条物料未保存，保存后进入关联物料选配。是否继续？`,
        '保存后选配', { confirmButtonText: '保存并选配', cancelButtonText: '取消', type: 'warning' })
    } catch { return }
  }
  if (props.projectId !== projectId || props.token !== token || kind.value !== requestedKind
    || props.pending || pendingRelationOpen || !canEditCurrentView.value || materialLookupValue(row.drawingNumber) !== materialCode
    || (!target && (!rows.value.includes(row) || !canSelectDraftRelations(row)))) return
  const main = target ? row : mergeDuplicateDraft(row)
  pendingRelationOpen = {
    projectId, token, kind: requestedKind, materialCode,
    sourceIds: new Set(target ? [target.mainBomItemId] : operationItemIds(main)),
    existingIds: new Set(rawSourceRows.value.flatMap(operationItemIds)),
    allocationId: target?.allocationId,
  }
  if (!saveCurrentBom()) pendingRelationOpen = undefined
}

async function openRelationsAfterBomSave(request: PendingRelationOpen) {
  try {
    await nextTick()
    if (!isCurrentRelationOpen(request)) return
    const result = await loadRelationCompleteness()
    if (!result || !isCurrentRelationOpen(request)) return
    const candidates = currentRelationChecks.value.filter(main => !main.isArchived && main.groups.length
      && materialLookupValue(main.mainMaterialCode) === request.materialCode)
    const matches = candidates.filter(main => request.sourceIds.size ? request.sourceIds.has(main.mainBomItemId)
      : !request.existingIds.has(main.mainBomItemId))
    if (matches.length !== 1) {
      ElMessage.warning('BOM 已保存。请确认该主料的关联配置已发布，并从对应行进入选配。')
      return
    }
    const id = matches[0]!.mainBomItemId
    selectedRelationMainId.value = id
    if (request.allocationId && allocationsFor(id).some(item => item.id === request.allocationId))
      selectedRelationAllocations.value[id] = request.allocationId
    relationGroupId.value = ''
    relationDialogOpen.value = true
  } finally {
    if (pendingRelationOpen === request) pendingRelationOpen = undefined
  }
}

async function openMaterialRelations(row?: EditableBomRow) {
  const target = row && relationTarget(row)
  if (row && !target) return
  if (kind.value !== 'Standard' && kind.value !== 'Electrical') return
  if (hasStagedEdits.value) {
    if (row && target) await saveBomAndOpenRelations(row, target)
    else ElMessage.warning('请先保存当前BOM修改，再进行配套选型。')
    return
  }
  relationDialogOpen.value = true
  relationGroupId.value = ''
  if (!await loadRelationCompleteness()) return
  pendingRelationsOnly.value = !target && selectedIds.value.length === 0 && unresolvedRelations.value.length > 0
  if (pendingRelationsOnly.value) selectedRelationMainId.value = unresolvedRelations.value[0]!.id
  const availableIds = new Set(relationMainRows.value.map(item => item.id ?? ''))
  if (target) {
    const id = target.mainBomItemId
    if (!availableIds.has(id)) {
      relationDialogOpen.value = false
      ElMessage.warning('当前主料的关联配置已变化，请刷新 BOM 后重试。')
      return
    }
    selectedRelationMainId.value = id
    if (target.allocationId && allocationsFor(id).some(item => item.id === target.allocationId))
      selectedRelationAllocations.value[id] = target.allocationId
    return
  }
  const selectedBomItemId = selectedIds.value.find(id => availableIds.has(id))
  if (selectedBomItemId) selectedRelationMainId.value = selectedBomItemId
  else if (!availableIds.has(selectedRelationMainId.value))
    selectedRelationMainId.value = currentRelationChecks.value[0]?.mainBomItemId ?? relationMainRows.value[0]?.id ?? ''
}

function relationQuantityText(group: MaterialRelationGroupCheck, optionId: string, mainQuantity: number) {
  const option = group.options.find(item => item.id === optionId)
  if (!option) return ''
  const perMainQuantity = isPerMainRelationQuantity(option.quantityMode)
  const quantity = perMainQuantity ? option.quantityPerSet * mainQuantity : option.quantityPerSet
  return `${perMainQuantity ? `${option.quantityPerSet} × ${mainQuantity}` : '固定'} = ${quantity}`
}

const selectedRelationDraftChanged = computed(() => relationDraftChanged(selectedRelationMainId.value))

function relationGroupStatus(mainBomItemId: string, group: MaterialRelationGroupCheck, allocationId?: string) {
  // 服务端的分组状态汇总了所有组合，其他组合待核对不影响当前组合的选配。
  if (!group.isComplete && !group.status.endsWith('待核对') && !selectedRelationDraftChanged.value) return group.status
  if (relationChoice(mainBomItemId, group.groupId, allocationId).length) return '已选配'
  if (relationNoAccessory(mainBomItemId, group.groupId, allocationId)) return '已确认无需'
  return '待核对'
}

function relationGroupReviewed(mainBomItemId: string, group: MaterialRelationGroupCheck, allocationId?: string) {
  return ['已选配', '已确认无需'].includes(relationGroupStatus(mainBomItemId, group, allocationId))
}

const reviewedAllocationIds = computed(() => {
  const main = selectedRelationMainCheck.value
  const reviewed = new Set<string>()
  if (!main?.groups.length) return reviewed
  const id = main.mainBomItemId
  for (const allocation of allocationsFor(id)) {
    if (main.groups.every(group => relationGroupReviewed(id, group, allocation.id))) reviewed.add(allocation.id)
  }
  return reviewed
})

function relationMainReviewed(main: MaterialRelationCompleteness['mainMaterials'][number]) {
  return allocationTotalValid(main.mainBomItemId) && allocationsFor(main.mainBomItemId).every(allocation => main.groups.every(group =>
    relationChoice(main.mainBomItemId, group.groupId, allocation.id).length || relationNoAccessory(main.mainBomItemId, group.groupId, allocation.id)))
}

function allocationTotalValid(mainId: string) {
  const allocations = allocationsFor(mainId), main = relationCheckByMainId.value.get(mainId)
  return !!main && allocations.length > 0 && allocations.every(item => Number.isFinite(item.quantity) && item.quantity > 0
    && (!relationRequiresWhole(mainId) || Number.isInteger(item.quantity)))
    && Math.abs(allocations.reduce((sum, item) => sum + item.quantity, 0) - main.mainQuantity) < 0.00001
}

function allocationChoices(mainId: string, allocationId: string) {
  return (relationCheckByMainId.value.get(mainId)?.groups ?? []).map(group => ({ groupId: group.groupId,
    optionIds: [...relationChoice(mainId, group.groupId, allocationId)], confirmNoAccessory: relationNoAccessory(mainId, group.groupId, allocationId),
    noAccessoryReason: relationNoAccessoryReason(mainId, group.groupId, allocationId).trim() || null }))
}

function relationRequiresWhole(mainId: string) {
  const row = relationMainRows.value.find(item => item.id === mainId)
  return row?.engineeringKitReferenceId === mainId || requiresWholeQuantity(row?.unit)
}

function relationDraftContent(mainId: string) {
  return JSON.stringify(allocationsFor(mainId).map(item => ({ ...item, choices: allocationChoices(mainId, item.id) })))
}

function relationDraftChanged(mainId: string) {
  return savedRelationDrafts.value[mainId] !== undefined && savedRelationDrafts.value[mainId] !== relationDraftContent(mainId)
}

function copyAllocationChoices(mainId: string, fromId: string, targetMain: string, targetId: string) {
  for (const choice of allocationChoices(mainId, fromId)) {
    const key = relationChoiceKey(targetMain, choice.groupId, targetId)
    relationChoices.value[key] = [...choice.optionIds]
    relationNoAccessoryConfirmed.value[key] = choice.confirmNoAccessory
    relationNoAccessoryReasons.value[key] = choice.noAccessoryReason ?? ''
  }
}

function addRelationAllocation(copy = false) {
  if (relationApplying.value) return
  clearGlobalStatus()
  const mainId = selectedRelationMainId.value, current = selectedRelationAllocation.value
  if (relationRequiresWhole(mainId) && (!current || !Number.isInteger(current.quantity) || current.quantity < 2)) {
    ElMessage.warning('计件组合只能按整数拆分；数量为1时不能继续拆分或复制。'); return
  }
  if (!current || current.quantity <= 0.0001) { ElMessage.warning('当前组合数量不足以拆分，请先调整分配数量。'); return }
  const quantity = Number.isInteger(current.quantity) && current.quantity >= 2 ? 1 : Number((current.quantity / 2).toFixed(4))
  current.quantity = Number((current.quantity - quantity).toFixed(4))
  if (current.name === '统一配置') current.name = nextRelationAllocationName(mainId)
  const allocation = { id: createClientUuid(), name: nextRelationAllocationName(mainId), quantity }
  relationAllocations.value[mainId] = [...allocationsFor(mainId), allocation]
  if (copy) copyAllocationChoices(mainId, current.id, mainId, allocation.id)
  selectedRelationAllocations.value[mainId] = allocation.id
}

async function unifyRelationAllocations() {
  if (relationApplying.value) return
  const mainId = selectedRelationMainId.value, main = selectedRelationMainCheck.value, current = selectedRelationAllocation.value
  if (!main || !current || allocationsFor(mainId).length <= 1) return
  try { await ElMessageBox.confirm('将当前组合应用于该主料的全部数量，其他组合将被合并。是否继续？', '统一选配', { confirmButtonText: '统一选配', cancelButtonText: '取消' }) }
  catch { return }
  relationAllocations.value[mainId] = [{ ...current, name: '统一配置', quantity: main.mainQuantity }]
  selectedRelationAllocations.value[mainId] = current.id
}

function removeRelationAllocation() {
  if (relationApplying.value) return
  clearGlobalStatus()
  const mainId = selectedRelationMainId.value, current = selectedRelationAllocation.value
  const remaining = allocationsFor(mainId).filter(item => item.id !== current?.id)
  if (!current || !remaining.length) return
  remaining[0]!.quantity = Number((remaining[0]!.quantity + current.quantity).toFixed(4))
  relationAllocations.value[mainId] = remaining
  selectedRelationAllocations.value[mainId] = remaining[0]!.id
}

function applyRelationBatch() {
  const mainId = selectedRelationMainId.value, source = selectedRelationMainCheck.value
  if (!source || !allocationTotalValid(mainId)) { ElMessage.warning('请先完成当前主料的数量分配。'); return false }
  const targets = selectedRelationBatchIds.value.map(id => relationCheckByMainId.value.get(id)).filter(item => !!item)
  if (!targets.length || targets.length !== selectedRelationBatchIds.value.length
    || targets.some(item => relationBatchSignature(item) !== relationBatchSignature(source))) {
    ElMessage.warning('勾选主料须与右侧当前主料的关联配置、候选物料及数量规则完全一致，请重新选择。'); return false
  }
  const sourceAllocations = allocationsFor(mainId)
  const plans: Array<{ targetId: string; allocations: RelationAllocationDraft[] }> = []
  for (const target of targets) {
    if (target.mainBomItemId === mainId) continue
    let assigned = 0
    const allocations = sourceAllocations.map((item, index) => {
      const quantity = index === sourceAllocations.length - 1 ? Number((target.mainQuantity - assigned).toFixed(4))
        : Number((item.quantity * target.mainQuantity / source.mainQuantity).toFixed(4))
      assigned += quantity
      return { id: createClientUuid(), name: item.name, quantity }
    })
    if (allocations.some(item => item.quantity <= 0)) { ElMessage.warning('目标主料数量过小，无法按当前组合比例分配。'); return false }
    if (relationRequiresWhole(target.mainBomItemId) && allocations.some(item => !Number.isInteger(item.quantity))) {
      ElMessage.warning('批量应用会产生计件小数，请为该主料单独分配整数数量。'); return false
    }
    plans.push({ targetId: target.mainBomItemId, allocations })
  }
  for (const plan of plans) {
    relationAllocations.value[plan.targetId] = plan.allocations
    plan.allocations.forEach((item, index) => copyAllocationChoices(mainId, sourceAllocations[index]!.id, plan.targetId, item.id))
    selectedRelationAllocations.value[plan.targetId] = plan.allocations[0]!.id
  }
  return true
}

function relationMainStatus(mainBomItemId: string) {
  const main = relationCheckByMainId.value.get(mainBomItemId)
  return !main ? '未配置' : relationDraftChanged(mainBomItemId)
    ? relationMainReviewed(main) ? '待保存' : '待核对'
    : main.isComplete ? '已核对' : '待核对'
}

function toggleRelationOption(mainBomItemId: string, group: MaterialRelationGroupCheck, optionId: string) {
  if (relationApplying.value) return
  if (isSingleRelationGroup(group)) {
    updateRelationSingle(mainBomItemId, group.groupId, optionId)
    return
  }
  const selected = new Set(relationChoice(mainBomItemId, group.groupId))
  if (selected.has(optionId)) selected.delete(optionId)
  else selected.add(optionId)
  updateRelationMultiple(mainBomItemId, group.groupId, [...selected])
}

function relationBatchPreview(mains: MaterialRelationCompleteness['mainMaterials']) {
  const details:string[] = []
  for (const main of mains) {
    for (const group of main.groups) {
      const allocations=allocationsFor(main.mainBomItemId)
      for (const option of group.options) {
        const amount=(quantity:number) => isPerMainRelationQuantity(option.quantityMode) ? quantity*option.quantityPerSet : option.quantityPerSet
        const old=main.allocations?.length ? main.allocations.reduce((sum,item) => sum + (item.groups.some(g=>g.groupId===group.groupId && g.optionIds.includes(option.id)) ? amount(item.quantity) : 0),0)
          : group.selectedOptionIds.includes(option.id) ? amount(main.mainQuantity) : 0
        const next=allocations.reduce((sum,item)=>sum+(relationChoice(main.mainBomItemId,group.groupId,item.id).includes(option.id)?amount(item.quantity):0),0)
        if (old !== next) details.push(`第${main.bomSequence ?? '—'}行 ${main.mainMaterialCode} · ${option.materialName}（${option.materialCode}） ${+old.toFixed(4)} → ${+next.toFixed(4)}`)
      }
    }
  }
  return details
}

async function applySelectedRelations(advance = false) {
  if (!props.projectId || !props.token || relationApplying.value || !currentRelationChecks.value.length) return
  const projectId = props.projectId, token = props.token, savedKind = kind.value
  const batch = selectedRelationBatchIds.value.length > 0
  const original = batch ? JSON.stringify({allocations:relationAllocations.value, selected:selectedRelationAllocations.value, choices:relationChoices.value,confirmed:relationNoAccessoryConfirmed.value,reasons:relationNoAccessoryReasons.value}) : ''
  if (batch && !applyRelationBatch()) return
  const scope = currentRelationChecks.value.filter(main => !main.isArchived && (batch ? selectedRelationBatchIds.value.includes(main.mainBomItemId)
    : (!advance && relationDraftChanged(main.mainBomItemId)) || main.mainBomItemId === selectedRelationMainId.value))
  if (!scope.length) { ElMessage.warning('请先选择需要保存核对结果的主料。'); return }
  if (scope.some(main => !allocationTotalValid(main.mainBomItemId))) {
    ElMessage.warning('每个组合数量须大于0，计件数量须为整数，分配合计必须等于对应主料数量。'); return
  }
  const changed = scope.filter(main => !main.isComplete || relationDraftChanged(main.mainBomItemId))
  if (!changed.length) { if (advance) nextPendingMain(); return }
  if (batch) {
    const lines=relationBatchPreview(changed)
    const confirmed=await ElMessageBox.confirm(lines.join('\n') || '本次仅更新配套核对记录。', `确认选配 ${changed.length} 条主料`, {
      customClass:'bom-relation-impact', confirmButtonText:'确认保存',cancelButtonText:'返回核对'
    }).then(()=>true,()=>false)
    if (projectId !== props.projectId || token !== props.token || savedKind !== kind.value) return
    if (!confirmed) {
      const old=JSON.parse(original)
      relationAllocations.value=old.allocations; selectedRelationAllocations.value=old.selected
      relationChoices.value=old.choices; relationNoAccessoryConfirmed.value=old.confirmed; relationNoAccessoryReasons.value=old.reasons
      return
    }
  }
  const changedMains = await confirmUnlocked(changed, main => releaseLocks.lockedId(main.mainBomItemId))
  if (!changedMains) return
  relationApplying.value = true
  ++relationLoadSequence
  try {
    const payload = changedMains.map(main => {
      const allocations = allocationsFor(main.mainBomItemId)
      return allocations.length === 1 && allocations[0]!.name === '统一配置'
        ? { mainBomItemId: main.mainBomItemId, expectedSelectionVersion: main.selectionVersion, choices: allocationChoices(main.mainBomItemId, allocations[0]!.id) }
        : { mainBomItemId: main.mainBomItemId, expectedSelectionVersion: main.selectionVersion, choices: [], allocations: allocations.map(allocation => ({ ...allocation,
          choices: allocationChoices(main.mainBomItemId, allocation.id) })) }
    })
    const unsaved=currentRelationChecks.value.filter(main=>relationDraftChanged(main.mainBomItemId) && !changedMains.includes(main)).map(main=>({
      main, selected:selectedRelationAllocations.value[main.mainBomItemId], drafts:allocationsFor(main.mainBomItemId).map(item=>({item,choices:allocationChoices(main.mainBomItemId,item.id)}))
    }))
    const result = await applyMaterialRelations(projectId, payload, token)
    if (props.projectId !== projectId || props.token !== token || kind.value !== savedKind) return
    relationCompleteness.value = { ...result, publishedMainCodes: result.publishedMainCodes ?? relationCompleteness.value?.publishedMainCodes }
    initializeRelationChoices(relationCompleteness.value)
    for (const {main,selected,drafts} of unsaved) {
      const id=main.mainBomItemId, current=relationCheckByMainId.value.get(id)
      if (!current || current.revisionId!==main.revisionId) { ElMessage.warning('其他主料配置已变化，请重新核对。'); continue }
      current.selectionVersion=main.selectionVersion
      relationAllocations.value[id]=drafts.map(d=>d.item)
      if (selected) selectedRelationAllocations.value[id]=selected
      for (const draft of drafts) for (const choice of draft.choices) {
        const key=relationChoiceKey(id,choice.groupId,draft.item.id)
        relationChoices.value[key]=choice.optionIds
        relationNoAccessoryConfirmed.value[key]=choice.confirmNoAccessory
        relationNoAccessoryReasons.value[key]=choice.noAccessoryReason ?? ''
      }
    }
    if (advance || pendingRelationsOnly.value) nextPendingMain()
    if (!relationCheckByMainId.value.has(selectedRelationMainId.value))
      selectedRelationMainId.value = currentRelationChecks.value[0]?.mainBomItemId ?? relationMainRows.value[0]?.id ?? ''
    emit('materialRelationsApplied')
    emit('materialCodeChanged')
  } catch (error) {
    if (props.projectId !== projectId || props.token !== token || kind.value !== savedKind) return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '关联物料核对保存失败，请稍后重试。'))
  }
  finally { relationApplying.value = false }
}

async function submitReleaseWithRelationReminder(releasePackageId: string) {
  if (!canManageReleaseAction('submit')) return
  let result: MaterialRelationCompleteness | null = null
  if (props.projectId && props.token) {
    try {
      result = await getMaterialRelationCompleteness(props.projectId, props.token, releasePackageId)
    } catch (error) {
      ElMessage.error(`无法核对关联物料，已阻止提交审批。${userErrorMessage(error instanceof Error ? error.message : '关联物料读取失败')}请重试。`)
      return
    }
  }
  if (result && !result.isComplete) {
    const mains = result.mainMaterials.filter(main => !main.isComplete)
    const pending = mains.flatMap(main => {
      const groups = main.groups.filter(group => !group.isComplete)
      const label = `${main.bomSequence ? `第${main.bomSequence}行 ` : ''}${main.mainMaterialCode} ${main.mainMaterialName}`
      return groups.length ? groups.map(group => `${label} / ${group.groupName}：${group.status}`) : [`${label}：待核对`]
    })
    try {
      await ElMessageBox.alert(
        `还有 ${pending.length || result.incompleteGroupCount} 个关联物料组未处理，请在BOM“关联物料”中选择配件或确认“无需配套”，保存核对结果后再发布。\n${pending.join('\n')}`,
        '关联物料未处理，不能发布',
        { type: 'warning', confirmButtonText: '知道了', closeOnClickModal: false, customClass: 'pdm-bom-generation-confirm' },
      )
    } catch { /* 关闭提示仍保持发布拦截。 */ }
    return
  }
  if (canManageReleaseAction('submit')) emit('releaseSubmit', releasePackageId)
}

function clearFilters() {
  pendingFilter.value = ''
  searchQuery.value = ''
  kindFilter.value = 'All'
  brandFilter.value = ''
  materialFilter.value = ''
  showPendingOnly.value = false
  exceptionFilter.value = ''
  comparisonFilter.value = 'All'
}

function configurableBomView(): ConfigurableBomView | undefined {
  return kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical' || kind.value === 'WearPart' ? kind.value : undefined
}

function defaultBomColumnKeys(view: ConfigurableBomView): BomColumnKey[] {
  return bomColumnDefinitions.flatMap(column => {
    if (column.quantityField) return []
    if (column.key === 'dataStatus' && usesMergedBomStatus(view)) return []
    if (column.key === 'attachments' && view !== 'Standard') return []
    if (column.key === 'unit' || column.key === 'parentDrawingNumber') return []
    if (column.key === 'brand' && view === 'NonStandard') return []
    if (['material', 'weight', 'heatTreatment', 'surfaceTreatment'].includes(column.key)
      && (view === 'Standard' || view === 'Electrical')) return []
    if (column.key === 'impact' && view === 'WearPart') return []
    if (column.key === 'heatTreatment' && view !== 'NonStandard' && view !== 'WearPart') return []
    // 标准件/电气件不转 STEP/PDF，这两类BOM不显示图纸列。
    if (column.key === 'drawing' && (view === 'Standard' || view === 'Electrical')) return []
    return [column.key]
  })
}

function availableBomColumns(view = configurableBomView()) {
  // 源数据视图也不显示图纸列：标准件/电气件不转 STEP/PDF，源数据里看图档来源用图档页签即可。
  if (!view) return bomColumnDefinitions.filter(column => !column.quantityField && column.key !== 'impact' && column.key !== 'heatTreatment' && column.key !== 'drawing')
  return bomColumnDefinitions.filter(column => (column.key !== 'dataStatus' || !usesMergedBomStatus(view))
    && (!column.quantityField || view !== 'WearPart')
    && (column.key !== 'impact' || view !== 'WearPart')
    && (column.key !== 'attachments' || view === 'Standard')
    && (column.key !== 'drawing' || (view !== 'Standard' && view !== 'Electrical')))
    .map(column => {
      if (view === 'WearPart' && column.key === 'issue') return { ...column, label: '数据来源' }
      if (view === 'WearPart' && column.key === 'quantityReference') return { ...column, label: '发布状态' }
      return column
    })
}

function bomColumnStorageKey(view: ConfigurableBomView) {
  return `upton-plm:bom-columns:${props.username || 'anonymous'}:${view}`
}

function restoreBomColumns() {
  bomColumnOrder.value = []
  const view = configurableBomView()
  if (!view) {
    visibleBomColumnKeys.value = availableBomColumns().map(column => column.key)
    return
  }
  visibleBomColumnKeys.value = defaultBomColumnKeys(view)
  try {
    const saved = JSON.parse(readTablePreference(bomColumnStorageKey(view)) ?? 'null') as { visible?: string[]; order?: BomColumnKey[]; standardFiles?: boolean; quantityDetailsOptIn?: boolean } | null
    const allowed = new Set(availableBomColumns(view).map(column => column.key))
    function migrate(keys: string[]) {
      const renamed = keys.map(key => {
        if (key === 'dataStatus' && usesMergedBomStatus(view)) return 'issue'
        return key === 'standard2d' || key === 'standard3d' ? 'attachments' : key
      })
      return [...new Set(renamed.filter((key): key is BomColumnKey => allowed.has(key as BomColumnKey)))]
    }
    bomColumnOrder.value = migrate(saved?.order ?? [])
    const selected = migrate(saved?.visible ?? [])
    // 旧版自动带出全部数量明细。仅隐藏旧的整组默认值，保留已选的部分明细、列顺序和新版主动选择。
    const hideLegacyDetails = !saved?.quantityDetailsOptIn && quantityColumns.every(column => selected.includes(column.key))
    const visible = hideLegacyDetails ? selected.filter(key => !quantityColumns.some(column => column.key === key)) : selected
    if (visible.length) visibleBomColumnKeys.value = view === 'Standard' && !saved?.standardFiles ? [...new Set<BomColumnKey>([...visible, 'attachments'])] : visible
  } catch { /* 个人列设置不可读时使用当前BOM类型默认列。 */ }
}

function isBomColumnVisible(key: BomColumnKey) {
  if (key === 'dataStatus' && usesMergedBomStatus()) return false
  if (key === 'attachments') return kind.value === 'Standard' && visibleBomColumnKeys.value.includes(key)
  if (kind.value === 'Source') return !['impact', 'drawing', 'unit', 'parentDrawingNumber'].includes(key)
  return visibleBomColumnKeys.value.includes(key)
}

const bomColumnClasses: Partial<Record<BomColumnKey, string>> = { kind: 'is-kind', wearPart: 'is-wear-part', impact: 'is-impact', unit: 'is-unit', drawingNumber: 'is-code', name: 'is-name', parentDrawingNumber: 'is-parent-code', specification: 'is-model', revision: 'is-revision', remark: 'is-remark', brand: 'is-brand', material: 'is-material', surfaceTreatment: 'is-surface', heatTreatment: 'is-heat', weight: 'is-weight', quantity: 'is-quantity', quantityReference: 'is-quantity-reference', drawing: 'is-drawing-audit', issue: 'is-source', dataStatus: 'is-data-status' }
// 按实际可见列预算表格宽度，不把隐藏列计入比例。宽屏将余量优先给编码、名称和型号。
const bomColumnMinimums: Record<BomColumnKey, number> = {
  kind: 68, wearPart: 40, impact: 40, unit: 44, drawingNumber: 116, name: 136, parentDrawingNumber: 108,
  specification: 124, revision: 68, remark: 86, brand: 80, material: 72, surfaceTreatment: 68, heatTreatment: 56,
  weight: 52, quantity: 56, quantityReference: 88, attachments: 68, drawing: 68, issue: 92, dataStatus: 76,
  targetQuantity: 66, publishedQuantity: 76, inReviewQuantity: 76, pendingQuantity: 76,
}
const hasGroupedBomRows = computed(() => displayMode.value === 'Summary' && rows.value.some(row => row.engineeringKitReferenceId || row.relationMainBomItemId))
const hasPlannedOutsideStatusColumn = computed(() => canShowPlannedOutsideStatus.value && isBomColumnVisible('issue') && plannedOutsideByItem.value.size > 0)
const bomLeadingColumns = { select: 28, actions: 80, sequence: 36 }
// 固定布局的原生表格可能忽略 col 的混合百分比 calc 宽度，按滚动区实际宽度分配余量。
const bomAvailableWidth = ref(0)
watch(bomViewport, (host, _, cleanup) => {
  bomAvailableWidth.value = host?.clientWidth ?? 0
  if (!host || typeof ResizeObserver === 'undefined') return
  const observer = new ResizeObserver(() => { bomAvailableWidth.value = host.clientWidth })
  observer.observe(host)
  cleanup(() => observer.disconnect())
}, { flush: 'post' })
const bomColumnLayout = computed(() => {
  const columns = displayedBomColumns.value.map(({ key }) => {
    let width = bomColumnMinimums[key]
    if (key === 'quantityReference' && usesMergedBomStatus()) width = 120
    if (key === 'issue' && hasPlannedOutsideStatusColumn.value) width = 164
    if (key === 'revision' && (kind.value === 'Standard' || kind.value === 'Electrical')) width = 145
    if (key === 'drawingNumber' && hasGroupedBomRows.value) width = 160
    const fixed = ['wearPart', 'impact', 'unit', 'drawing', 'attachments', 'quantity', 'revision', 'weight'].includes(key)
    return { key, width, fixed }
  })
  const leading = Object.values(bomLeadingColumns).reduce((sum, value) => sum + value, 0)
  const minimum = columns.reduce((sum, column) => sum + column.width, leading)
  const flexible = columns.reduce((sum, column) => sum + (column.fixed ? 0 : column.width), 0)
  const widths = new Map<string, string>()
  for (const [key, value] of Object.entries(bomLeadingColumns)) widths.set(key, value + 'px')
  const extra = Math.max(0, bomAvailableWidth.value - minimum)
  for (const { key, width, fixed } of columns) {
    const share = fixed || !flexible ? 0 : width / flexible
    widths.set(key, (width + extra * share) + 'px')
  }
  // 已有手动列宽保留比例，只限制会截断表头的过窄列。
  const minimums = [...Object.values(bomLeadingColumns), ...columns.map(({ key, width }) =>
    key === 'drawingNumber' || key === 'quantityReference' ? width : key === 'revision' ? Math.min(128, width)
      : key === 'parentDrawingNumber' ? 88 : Math.min(68, width))]
  return { minimum, widths, minimums: minimums.join(','), schema: kind.value + ':' + columns.map(c => c.key).join(',') }
})
function bomColumnWidth(key: BomColumnKey | keyof typeof bomLeadingColumns) {
  return 'width: ' + bomColumnLayout.value.widths.get(key) + ' !important'
}

async function saveBomColumns() {
  const view = configurableBomView()
  if (!view || !draftVisible.value.length) {
    ElMessage.warning('请至少保留一列')
    return
  }
  bomColumnSettings.applyDraft()
  let synced: boolean
  try { synced = await writeTablePreference(bomColumnStorageKey(view), JSON.stringify({ visible: visibleBomColumnKeys.value, order: bomColumnOrder.value, standardFiles: true, releaseQuantities: true, quantityDetailsOptIn: true })) }
  catch { ElMessage.error('列设置同步失败，当前选择已保留在本机，请重试保存。'); return }
  bomColumnSettingsOpen.value = false
  if (synced) ElMessage.success('BOM列设置已保存到当前账号')
  else ElMessage.warning('列设置已保存在本机；服务器尚不支持账号同步，请升级后重新保存。')
}

function resetBomColumns() {
  const view = configurableBomView()
  if (view) bomColumnSettings.setDraft(defaultBomColumnKeys(view))
}

function visibleBomColumnCount() {
  return displayedBomColumns.value.length
}

async function restoreSelectedFromSource() {
  if (!canEditCurrentView.value || !canRestoreSourceSelected.value) return
  const selection = captureEditSelection()
  const itemIds = selectedPersistedIds.value
  const selectedItemIds = new Set(itemIds)
  const hasOtherStagedEdits = [...stagedEditKeys.value].some(key => {
    const separator = key.lastIndexOf(':')
    return separator > 0 && !selectedItemIds.has(key.slice(0, separator))
  })
  if (hasOtherStagedEdits) {
    ElMessage.warning('还有未选中物料的修改未保存，请先保存或撤销后再恢复源数据。')
    return
  }
  const labels = selectedRows.value.map(row => row.drawingNumber || row.name).slice(0, 5).join('、')
  const suffix = selectedRows.value.length > 5 ? `等 ${selectedRows.value.length} 条` : `${selectedRows.value.length} 条`
  try {
    await ElMessageBox.confirm(
      `将${labels}（${suffix}）恢复为最新图档源属性吗？物料分类与当前排序不会改变。`,
      '恢复源数据',
      { confirmButtonText: '确认恢复', cancelButtonText: '取消', type: 'warning' },
    )
    if (!selection.valid() || !canRestoreSourceSelected.value) return
    restoreSourceRefreshIds = selectedItemIds
    emit('restoreSource', itemIds)
    selectedIds.value = []
  } catch {
    // 用户取消时不修改BOM。
  }
}

function resequence() {
  rows.value.forEach((row, index) => { row.sequence = index + 1 })
}

// 只在用户拖动过的情况下比较顺序。空白插入行和服务器刷新不构成排序修改。
function trackRowOrder(ordered: EditableBomRow[]) {
  const saved = sourceRows.value.flatMap(row => row.id ? [row.id] : [])
  const current = ordered.flatMap(row => row.id ? [row.id] : [])
  reorderedIds.value = current.filter((id, index) => id !== saved[index])
}

function withClientKey(item: BomItem): EditableBomRow {
  return { ...item, _clientKey: item.id ? undefined : `draft-${++nextClientKey}` }
}

function createQuickEntryRow(): EditableBomRow {
  return { ...withClientKey({ sequence: rows.value.length + 1, drawingNumber: '', name: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' }), _quickEntry: true }
}

function hasQuickEntryInformation(row: EditableBomRow) {
  return [row.drawingNumber, row.name, row.specification, row.remark, row.brand, row.material, row.surfaceTreatment, row.heatTreatment, row.weight, row.isWearPart ? '易损件' : '']
    .some(value => String(value ?? '').trim().length > 0)
}

function resetQuickEntry() {
  quickEntryRow.value = canShowQuickEntry.value ? createQuickEntryRow() : null
}

function rowSelectionKey(item: EditableBomRow) {
  return item.id ?? item._clientKey
}

async function completePendingMaterialLink() {
  const pending = pendingMaterialLink.value
  if (!pending || kind.value !== pending.kind || !props.projectId || !props.token) return
  const saved = workingRows()
  const { editBase, createdIds } = saved
  if (editBase && !createdIds) return
  const matches = saved.filter(row => row.id && row.drawingNumber.trim().toLocaleLowerCase() === pending.materialCode.trim().toLocaleLowerCase())
  const matchingIds = new Set(matches.flatMap(rowOrderIds))
  const ids = pending.itemIds ?? (createdIds
    ? createdIds.filter(id => matchingIds.has(id))
    : matches.filter(row => row.sequence === pending.sequence).flatMap(row => row.id ? [row.id] : []))
  if (!ids.length && !createdIds) return
  pendingMaterialLink.value = null
  if (!ids.length || (!pending.itemIds && ids.length !== 1) || ids.some(id => !matchingIds.has(id))) {
    ElMessage.warning(`已保存，但无法确认料号 ${pending.materialCode} 的对应行，请刷新核对关联，勿重复新增。`)
    return
  }
  try {
    if (pending.itemIds) await linkBomMaterials(props.projectId, ids, pending.materialId, props.token)
    else await linkBomMaterial(props.projectId, ids[0]!, pending.materialId, props.token)
    ElMessage.success(`已引用料品 ${pending.materialCode}`)
  } catch {
    ElMessage.error(`BOM已保存，料号 ${pending.materialCode} 关联失败，请刷新后选中该行重试替换物料。`)
  }
}

function refreshRows(preserveDrafts: boolean) {
  reorderedIds.value = []
  if(!preserveDrafts) {
    configurationQuantityChanges.value={};configurationQuantityPreview.value=null;configurationQuantityEditing.value=null
    ++configurationQuantityRequest;finishConfigurationQuantityConfirmation(false)
  }
  inventoryRecommendationsOpen.value = false
  inventoryRecommendationCounts.value = {}
  inlineMaterialMatches.clear()
  editingCell.value = null
  const drafts = preserveDrafts
    ? rows.value.flatMap((row, index) => row.id ? [] : [{ row, index }])
    : []
  // A background refresh must not silently rebase an outstanding edit.
  if (!drafts.length) {
    rowEditBase = workingRows().editBase
    autoSaveState = 'ready'
  }
  const refreshed = sourceRows.value.map(withClientKey)
  drafts.forEach(({ row, index }) => refreshed.splice(Math.min(index, refreshed.length), 0, row))
  rows.value = refreshed
  if (drafts.length) resequence()
  resetQuickEntry()
  const available = new Set(rows.value.flatMap(item => {
    const key = rowSelectionKey(item)
    return key ? [key] : []
  }))
  selectedIds.value = selectedIds.value.filter(id => available.has(id))
  if (newlyCopiedId.value && available.has(newlyCopiedId.value)) {
    const id = newlyCopiedId.value
    newlyCopiedId.value = ''
    const item = rows.value.find(row => row.id === id)!
    void revealComponentBomRow({ kind: 'NonStandard', item: { ...item, id } }).then(() => {
      if (canSelectCurrentView.value && rows.value.includes(item)) selectedIds.value = [id]
    })
  }
  for (const key of unconfirmedDuplicateDraftRows.keys()) if (!available.has(key)) unconfirmedDuplicateDraftRows.delete(key)
}

watch(quickEntryRow, row => {
  if (!row || !row._quickEntry || !hasQuickEntryInformation(row) || promotingQuickEntry) return
  promotingQuickEntry = true
  row._quickEntry = false
  rows.value.splice(currentPageInsertionIndex(), 0, row)
  resequence()
  quickEntryRow.value = createQuickEntryRow()
  revealInsertedRows([row])
  promotingQuickEntry = false
}, { deep: true })

watch(kind, () => {
  selectedComparisonIds.value = []; appliedComparisonIds.value = []; releasePickerOpen.value = false
  releaseInfoOpen.value = false
  pendingInventoryReferences.clear()
  if (kind.value !== 'Source') displayMode.value = 'Summary'
  if (pendingMaterialLink.value && pendingMaterialLink.value.kind !== kind.value) pendingMaterialLink.value = null
  relationDialogOpen.value = false
  bomColumnSettingsOpen.value = false
  restoreBomColumns()
  selectedRelationMainId.value = ''
  clearFilters()
  versionSelectionTouched.value = false
  selectedVersionId.value = 'current'
  comparisonOpen.value = kind.value !== 'Source' && kind.value !== 'Overview' && kind.value !== 'WearPart' && !!comparisonBaseline.value
  acknowledgedPublishedRows = new Set()
  expandedStructurePaths.value = new Set()
  discardDraftsOnNextSourceRefresh = false
  refreshRows(false)
  if (!isOverviewView.value) void resolveMissingStandardMaterialCodes()
}, { immediate: true })
watch(() => props.username, restoreBomColumns)
watch(tablePreferenceVersion, () => { if (!bomColumnSettingsOpen.value) restoreBomColumns() })
watch([canEditCurrentView, () => props.pending, () => props.token], () => { inventoryRecommendationsOpen.value = false })
watch(() => props.projectId, projectId => {
  selectedComparisonIds.value = []; appliedComparisonIds.value = []; releasePickerOpen.value = false
  releaseInfoOpen.value = false
  pendingInventoryReferences.clear()
  restoreDisplayMode(projectId)
  expandedStructurePaths.value = new Set()
  expandedBomGroups.value = new Set()
  refreshRows(false)
}, { immediate: true })
watch(assemblyScope, () => {
  if (kind.value === 'Source') refreshRows(false)
})
watch(displayMode, mode => {
  if (typeof window !== 'undefined') window.localStorage.setItem(displayModeStorageKey(props.projectId), mode)
  selectedIds.value = []
  bomPage.value = 1
  expandedStructurePaths.value = new Set()
  refreshRows(false)
})
watch(categoryVersions, versions => {
  if (kind.value === 'Source' || kind.value === 'Overview' || versionSelectionTouched.value) return
  selectedVersionId.value = 'current'
  comparisonOpen.value = versions.some(version => version.state === 'Released') || !!latestPublishedComparisonPackage.value
}, { deep: true })
watch(selectedVersionId, () => {
  drawingPreviewOpen.value = false
  clearDrawingPreview()
  clearFilters()
  comparisonOpen.value = selectedVersionId.value === 'current' && !!comparisonBaseline.value
  acknowledgedPublishedRows = new Set()
  discardDraftsOnNextSourceRefresh = false
  refreshRows(false)
})
watch(() => props.baselines, baselines => {
  if (!selectedBaselineId.value && baselines.length) selectedBaselineId.value = baselines[0].id
}, { immediate: true })
watch([() => props.sourceData, () => props.standard, () => props.nonStandard, () => props.unclassified, () => props.electrical], () => {
  inventoryRecommendationsOpen.value = false
  const restoringSource = restoreSourceRefreshIds.size > 0
  const discardingDrafts = discardDraftsOnNextSourceRefresh
  if ((hasStagedEdits.value || editingCell.value) && !saveRequested && !restoringSource && !discardingDrafts) {
    // Keep local field edits, but never keep deleted instances or stale summary fingerprints.
    const previousById = new Map(rows.value.flatMap(row => operationItemIds(row).map(id => [id, row] as const)))
    const retainedKeys = new Set<string>()
    const refreshed = sourceRows.value.map(source => {
      const previous = operationItemIds(source).map(id => previousById.get(id)).find(Boolean)
      if (!previous) return withClientKey(source)
      const edits: Record<string, unknown> = {}
      for (const key of stagedEditKeys.value) {
        const separator = key.lastIndexOf(':')
        if (operationItemIds(source).includes(key.slice(0, separator))) {
          const field = key.slice(separator + 1) as keyof EditableBomRow
          if (!fieldDiffers(previous, source, field)) continue
          retainedKeys.add(key)
          edits[field] = previous[field]
        }
      }
      if (editingCell.value && editingCell.value.itemId === previous.id) {
        const field = editingCell.value.field
        edits[field] = previous[field]
      }
      Object.assign(previous, source, edits)
      return previous
    })
    if (reorderedIds.value.length) {
      // 保留用户对仍存在的行所做的排序，刷新新增的行留在服务端指定的位置。
      const remaining = new Set(refreshed)
      const ordered = rows.value.filter(row => row.id && remaining.has(row))
      const retained = new Set(ordered)
      let index = 0
      refreshed.forEach((row, slot) => {
        if (retained.has(row)) refreshed[slot] = ordered[index++]!
      })
      trackRowOrder(refreshed)
    }
    const drafts = rows.value.flatMap((row, index) => row.id ? [] : [{ row, index }])
    drafts.forEach(({ row, index }) => refreshed.splice(Math.min(index, refreshed.length), 0, row))
    rows.value = refreshed
    if (drafts.length || reorderedIds.value.length) resequence()
    stagedEditKeys.value = retainedKeys
    const availableKeys = new Set(rows.value.map(rowSelectionKey))
    selectedIds.value = selectedIds.value.filter(id => availableKeys.has(id))
    if (editingCell.value && !rows.value.some(row => row.id === editingCell.value?.itemId)) editingCell.value = null
    return
  }
  if (restoringSource) {
    stagedEditKeys.value = new Set([...stagedEditKeys.value].filter(key => {
      const separator = key.lastIndexOf(':')
      return separator <= 0 || !restoreSourceRefreshIds.has(key.slice(0, separator))
    }))
  }
  refreshRows(!discardingDrafts)
  if (saveRequested || discardingDrafts) {
    stagedEditKeys.value = new Set()
    saveRequested = false
  }
  discardDraftsOnNextSourceRefresh = false
  if (restoringSource) restoreSourceRefreshIds = new Set()
  if (discardingDrafts) void completePendingMaterialLink()
  void completePendingInventoryReferences()
  void resolveMissingStandardMaterialCodes()
}, { deep: true })
watch(() => props.pending, (pending, previous) => {
  if (!pending) automaticSavePending.value = false
  if(previous && !pending && props.operationError && /重新预览|配件.*已变化|主料数量已变化/.test(props.operationError)) {
    configurationQuantityChanges.value={};configurationQuantityPreview.value=null;emit('materialRelationsApplied')
  }
  if (previous && !pending && relationReminderPendingAfterSave.value) {
    relationReminderPendingAfterSave.value = false
    if (props.operationError) pendingRelationOpen = undefined
    else if (pendingRelationOpen) void openRelationsAfterBomSave(pendingRelationOpen)
    else void remindRelationsAfterBomSave()
  }
  if (previous && !pending) discardDraftsOnNextSourceRefresh = false
  if (previous && !pending && saveRequested && props.operationError) {
    autoSaveState = saveRequested === 'automatic' && props.bomSaveRetryable && autoSaveState === 'ready'
      ? 'retry' : 'paused'
    saveRequested = false
  }
  if (previous && !pending && props.operationError) {
    restoreSourceRefreshIds = new Set()
    void releaseLocks.refresh()
  }
})
watch([hasStagedEdits, automaticSavePending], ([dirty, saving]) => emit('dirtyChange', dirty || saving), { immediate: true })
watch(() => props.username, () => {
  let stored: string | null = null
  try { stored = window.localStorage.getItem(autoSaveStorageKey()) } catch { /* 使用默认间隔。 */ }
  const interval = stored === null ? defaultAutoSaveMinutes : Number(stored)
  autoSaveMinutes.value = autoSaveIntervals.includes(interval) ? interval : defaultAutoSaveMinutes
}, { immediate: true })
watch([autoSaveMinutes, () => props.active, () => props.projectId, () => props.token, canEditCurrentView, kind],
  ([minutes, active, projectId, token, canEdit, view], _previous, onCleanup) => {
    if (!minutes || !active || !projectId || !token || !canEdit || !['Standard', 'NonStandard', 'Electrical'].includes(view)) return
    const timer = window.setInterval(autoSaveCurrentBom, minutes * 60_000)
    onCleanup(() => window.clearInterval(timer))
  }, { immediate: true })
watch([comparisonFilter, releaseComparisonActive], ([filter, comparing]) => {
  if (filter === 'Removed' || comparing) exceptionFilter.value = ''
})
watch([searchQuery, kindFilter, assemblyScope, brandFilter, materialFilter, showPendingOnly, exceptionFilter, comparisonFilter, removedScope, bomPageSize], () => {
  selectedIds.value = []
  bomPage.value = 1
})
watch(() => displayEntries.value.length, () => {
  bomPage.value = Math.min(bomPage.value, bomPageCount.value)
})
// 发布总览不预选单据。离开当前入口或失去分类权限时不保留单据抽屉。
watch(isReleaseView, () => { releaseDrawerOpen.value = false }, { flush: 'sync' })
watch([panelActive, releaseTabs], ([active, tabs]) => {
  if (!active || !tabs.includes(releaseCategory.value)) releaseDrawerOpen.value = false
})
watch(releaseDrawerOpen, open => {
  if (open) return
  ++releaseDrawerRequest
  releaseTabSelections.clear()
  outsideEditing.value = outsideSaving.value = false
  selectReleasePackage('')
  previousReleaseId.value = ''
  drawingSelection.value = 'latest'
})
watch([() => props.requestedReleasePackageId, () => props.releasePackages], async ([releasePackageId]) => {
  if (!releasePackageId || !props.releasePackages.some(item => item.id === releasePackageId)) return
  await nextTick()
  if (props.requestedReleasePackageId !== releasePackageId) return
  await requestKind('Release')
  if (!isReleaseView.value || props.requestedReleasePackageId !== releasePackageId) return
  openReleaseFromOverview(releasePackageId)
  emit('releaseRequestHandled')
}, { immediate: true, flush: 'post' })
watch([() => props.projectId, () => props.projects.length], ([projectId, projectCount], previous) => {
  if (projectId && projectCount > 0 && (!previous || previous[0] !== projectId)) {
    kind.value = 'Overview'
    emit('kindChange', 'Overview')
    relationCompleteness.value = null
    relationChoices.value = {}
    relationNoAccessoryConfirmed.value = {}
    relationNoAccessoryReasons.value = {}
    relationReminderPendingAfterSave.value = false
    relationDialogOpen.value = false
    selectedRelationMainId.value = ''
  }
}, { immediate: true })
watch([mechanicalVisible, electricalVisible], () => {
  if (canViewBom(kind.value)) return
  exportDialogOpen.value = false
  recycleBinOpen.value = false
  kind.value = electricalVisible.value ? 'Electrical' : mechanicalVisible.value ? 'Source' : 'Overview'
  emit('kindChange', kind.value)
}, { immediate: true })
watch(() => props.pendingFilterRequest, async target => {
  if (!target || target.projectId !== props.projectId) return
  await nextTick()
  if (target !== props.pendingFilterRequest || target.projectId !== props.projectId) return
  await requestKind(target.kind as BomView)
  await nextTick()
  if (target !== props.pendingFilterRequest || target.projectId !== props.projectId || target.kind !== kind.value) return
  selectedVersionId.value = 'current'
  await nextTick()
  clearFilters()
  pendingFilter.value = target.key || '*'
  bomPage.value = 1
}, { immediate: true, flush: 'post' })
watch(() => props.requestedBomKind, targetKind => {
  if (!targetKind) return
  void requestKind(targetKind).then(() => emit('bomRequestHandled'))
}, { immediate: true })
watch(() => JSON.stringify([projectWritable.value, props.projectId, props.token, props.standard, props.nonStandard, props.electrical, props.unclassified]), () => {
  ++relationLoadSequence
  relationCompleteness.value = null
  relationLoading.value = false
  if (pendingRelationOpen && !isCurrentRelationOpen(pendingRelationOpen)) pendingRelationOpen = undefined
  if (props.projectId && props.token && !pendingRelationOpen) void loadRelationCompleteness(false)
}, { immediate: true })
watch(() => props.releasePackages, (packages, previousPackages) => {
  if (!releaseDrawerOpen.value || releaseCategory.value === 'Drawing' || newOutsidePurchaseOpen.value) return
  if (selectedReleasePackageId.value && packages.some(item => item.id === selectedReleasePackageId.value)) return
  if (!selectedReleasePackageId.value) {
    const previousIds = new Set(previousPackages?.map(item => item.id))
    if (!drawerHistory.value.some(item => !previousIds.has(item.id))) return
  }
  if (outsideMode.value && !selectedReleasePackageId.value && previousPackages?.length) return
  selectReleasePackage(drawerHistory.value[0]?.id ?? '')
}, { deep: true })
watch(selectedReleasePackageId, () => {
  if (!isReleaseView.value && selectedReleaseVersionId.value) {
    selectedVersionId.value = selectedReleaseVersionId.value
    comparisonOpen.value = true
  }
})

function warnBeforeUnload(event: BeforeUnloadEvent) {
  if (!hasStagedEdits.value) return
  event.preventDefault()
  event.returnValue = ''
}

onMounted(() => window.addEventListener('beforeunload', warnBeforeUnload))
onBeforeUnmount(() => window.removeEventListener('beforeunload', warnBeforeUnload))
function resetMaterialChoices() {
  draftMaterialLookups = new WeakMap()
  closeDuplicateMaterialChoice()
}
watch([() => props.projectId, () => props.token, kind, selectedVersionId, () => props.active], resetMaterialChoices)
onBeforeUnmount(resetMaterialChoices)
onBeforeUnmount(() => inlineMaterialMatches.clear())
onBeforeUnmount(() => draftKitRequests.clear())

function currentPageInsertionIndex() {
  const first = displayEntries.value[(bomPage.value - 1) * bomPageSize.value]
  if (!first) return rows.value.length
  if (first.index >= 0) return first.index
  const index = groupActionIndex(first.row)
  return index >= 0 ? index : rows.value.length
}

function revealInsertedRows(added: EditableBomRow[]) {
  const first = added[0], firstKey = first && rowSelectionKey(first)
  if (!firstKey) return
  insertedRowKeys.value = new Set(added.flatMap(row => rowSelectionKey(row) ? [rowSelectionKey(row)!] : []))
  const active = typeof document !== 'undefined' && document.activeElement instanceof HTMLInputElement && bomTable.value?.contains(document.activeElement)
    ? document.activeElement : null
  const label = active?.getAttribute('aria-label'), start = active?.selectionStart, end = active?.selectionEnd
  const locate = () => {
    const index = displayEntries.value.findIndex(entry => rowSelectionKey(entry.row) === firstKey
      || !!first?.engineeringKitReferenceId && entry.kitGroup && entry.row._kitReferenceIds?.includes(first.engineeringKitReferenceId))
    if (index >= 0) bomPage.value = Math.floor(index / bomPageSize.value) + 1
    return index
  }
  if (locate() < 0 && filtersActive.value) clearFilters()
  void nextTick(() => {
    locate()
    void nextTick(() => {
      const element = bomTable.value?.querySelector<HTMLElement>('tr[data-row-index="' + rows.value.findIndex(row => rowSelectionKey(row) === firstKey) + '"]')
      element?.scrollIntoView?.({ block: 'nearest', inline: 'nearest' })
      const input = label ? Array.from(element?.querySelectorAll<HTMLInputElement>('input') ?? []).find(item => item.getAttribute('aria-label') === label) : null
      input?.focus({ preventScroll: true })
      if (input && typeof start === 'number' && typeof end === 'number') input.setSelectionRange(start, end)
    })
  })
}

function mergeDuplicateDraft(row: EditableBomRow, matchedMaterial = false) {
  if (!rows.value.includes(row) || row.id || row._quickEntry || row.engineeringKitReferenceId || row.relationMainBomItemId || !row.drawingNumber.trim()) return row
  const quantity = Number(row.quantity)
  if (!Number.isFinite(quantity) || quantity <= 0 || Number(quantity.toFixed(4)) !== quantity) return row
  const target = rows.value.find(item => rowSelectionKey(item) !== rowSelectionKey(row) && !rowLock(item) && !item._quickEntry && !item.manuallyExcluded && !item.pendingRemoval
    && !item.engineeringKitReferenceId && !item.relationMainBomItemId
    && !item.relationAllocations?.length && !isMaterialCopy(item) && !isPublishedReference(item)
    && rowPublishedVersion(item) === '未发布'
    && (!row.parentDrawingNumber?.trim() || normalizedAggregationValue(item.parentDrawingNumber) === normalizedAggregationValue(row.parentDrawingNumber))
    && quantityAggregationKey(item) === quantityAggregationKey(row)
    && normalizedAggregationValue(item.revision) === normalizedAggregationValue(row.revision)
    && rowKind(item) === rowKind(row))
  if (!target) {
    // 已发布图档的同号增量独立维护，避免服务端按人工来源冲突排除原图档实例。
    if (matchedMaterial && kind.value !== 'Electrical') {
      const code = normalizedAggregationValue(row.drawingNumber)
      row.isSummaryQuantity = rows.value.some(item =>
        item.id && item.sourceDocumentId && !item.manuallyExcluded && !item.pendingRemoval
        && normalizedAggregationValue(item.drawingNumber) === code && isPublishedReference(item))
    }
    return row
  }
  target.quantity = Number((Number(target.quantity) + Number(row.quantity)).toFixed(4))
  markStagedEdits(target, ['quantity'])
  const key = rowSelectionKey(row)
  if (key) {
    stagedEditKeys.value = new Set([...stagedEditKeys.value].filter(item => !item.startsWith(key + ':')))
    autoLinkedDraftRows.delete(key); unconfirmedDuplicateDraftRows.delete(key)
    selectedIds.value = selectedIds.value.filter(id => id !== key)
  }
  rows.value = rows.value.filter(item => rowSelectionKey(item) !== key)
  resequence()
  revealInsertedRows([target])
  ElMessage.success(`已汇总到第 ${target.sequence} 行 ${target.drawingNumber}，当前数量 ${formatQuantity(target.quantity)}。`)
  return target
}

function addRow(afterIndex = rows.value.length - 1) {
  if (!hasBomOperation('create')) return
  const row = withClientKey({ sequence: afterIndex + 2, drawingNumber: '', name: '', quantity: 1, unit: '001', revision: 'W1', complete: false, source: 'Manual' })
  rows.value.splice(afterIndex + 1, 0, row)
  resequence()
  revealInsertedRows([row])
  // Return the same reactive instance used by duplicate detection and selection.
  return rows.value[afterIndex + 1]
}

function rowOrderIds(row:EditableBomRow) {
  return row.summaryItemIds?.length?row.summaryItemIds:row._sourceItemIds?.length?row._sourceItemIds:row.id?[row.id]:[]
}
const groupActionIndexes = computed(() => {
  const items=new Map<string,number>(),kits=new Map<string,number>()
  rows.value.forEach((row,index)=>{
    for(const id of [...rowOrderIds(row),...(row.id?[row.id]:[])])items.set(id,index)
    if(row.engineeringKitReferenceId && !kits.has(row.engineeringKitReferenceId))kits.set(row.engineeringKitReferenceId,index)
  })
  return {items,kits}
})
function groupActionIndex(row:EditableBomRow) {
  const indexes=(row._quantityMembers ?? []).flatMap(member=>{
    const index=groupActionIndexes.value.items.get(member.mainBomItemId) ?? groupActionIndexes.value.kits.get(member.mainBomItemId)
    return index===undefined?[]:[index]
  })
  return indexes.length?Math.min(...indexes):-1
}
function rowMoveIndexes(source:EditableBomRow) {
  const ids=new Set(source._quantityMembers?.map(member=>member.mainBomItemId) ?? rowOrderIds(source))
  const references=new Set(source._kitReferenceIds ?? [])
  if(source.engineeringKitReferenceId)references.add(source.engineeringKitReferenceId)
  const selected=new Set<EditableBomRow>(rows.value.includes(source)?[source]:[])
  const relationships=[...rows.value,...(configurationQuantityPreview.value?.filter(row=>row.kind!==kind.value)
    ?? [...(kind.value==='Standard'?[]:props.standard),...(kind.value==='NonStandard'?[]:props.nonStandard),...(kind.value==='Electrical'?[]:props.electrical)])]
  let changed=true
  while(changed){
    changed=false
    const track=(set:Set<string>,value?:string)=>{if(value && !set.has(value)){set.add(value);changed=true}}
    for(const row of relationships){
      const ownIds=[...rowOrderIds(row),...(row.id?[row.id]:[])]
      if(!selected.has(row) && !ownIds.some(id=>ids.has(id)) && !ids.has(row.relationMainBomItemId ?? '')
        && !ids.has(row.engineeringKitReferenceId ?? '') && !references.has(row.engineeringKitReferenceId ?? ''))continue
      if(!selected.has(row)){selected.add(row);changed=true}
      ownIds.forEach(id=>track(ids,id));track(ids,row.relationMainBomItemId)
      track(ids,row.engineeringKitReferenceId);track(references,row.engineeringKitReferenceId)
    }
  }
  return rows.value.flatMap((row,index)=>selected.has(row)?[index]:[])
}

let activeDragPointerId: number | null = null
let dragGhost: HTMLDivElement | null = null
let draggedRows:EditableBomRow[]=[]
let dropTargetRow:EditableBomRow|undefined

function resetRowDrag() {
  document.removeEventListener('pointermove', moveRowPointerDrag)
  document.removeEventListener('pointerup', finishRowPointerDrag)
  document.removeEventListener('pointercancel', cancelRowPointerDrag)
  dragGhost?.remove()
  dragGhost = null
  activeDragPointerId = null
  draggedRowIndex.value = null
  draggedRowIndexes.value = []
  dragOverRowIndex.value = null
  dragOverGroupKey.value = null
  dragOverPosition.value = null
  draggedRows=[]
  dropTargetRow=undefined
}

function startRowPointerDrag(index: number, event: PointerEvent, group?:EditableBomRow) {
  if (props.pending || !canEditCurrentView.value || event.button !== 0 || !rows.value[index]) return
  event.preventDefault()
  activeDragPointerId = event.pointerId
  draggedRowIndex.value = index
  draggedRowIndexes.value=displayMode.value==='Structure'?[index]:rowMoveIndexes(group ?? rows.value[index]!)
  draggedRows=draggedRowIndexes.value.map(index=>rows.value[index]!)
  if (rejectReleaseLocked(draggedRows)) { resetRowDrag(); return }
  const row = (event.currentTarget as HTMLElement).closest('tr')
  dragGhost = document.createElement('div')
  dragGhost.className = 'pdm-bom-drag-ghost'
  dragGhost.textContent = group?`移动整组 · ${group.drawingNumber} · ${group.name}（${draggedRows.length}行）`:`移动第 ${index + 1} 行 · ${rows.value[index]?.drawingNumber || '未编号'} · ${rows.value[index]?.name || '未命名'}`
  if (row) dragGhost.style.width = `${Math.min(row.getBoundingClientRect().width, 720)}px`
  document.body.appendChild(dragGhost)
  positionDragGhost(event)
  document.addEventListener('pointermove', moveRowPointerDrag, { passive: false })
  document.addEventListener('pointerup', finishRowPointerDrag)
  document.addEventListener('pointercancel', cancelRowPointerDrag)
}

function positionDragGhost(event: PointerEvent) {
  if (!dragGhost) return
  dragGhost.style.left = `${event.clientX + 14}px`
  dragGhost.style.top = `${event.clientY + 14}px`
}

function clearRowDropTarget() {
  dragOverRowIndex.value=null;dragOverGroupKey.value=null;dragOverPosition.value=null;dropTargetRow=undefined
}
function moveRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId !== event.pointerId || draggedRowIndex.value === null) return
  event.preventDefault()
  positionDragGhost(event)
  let targetRow = document.elementFromPoint(event.clientX, event.clientY)?.closest<HTMLTableRowElement>('tr[data-row-index],tr[data-group-row-index]')
  if(targetRow?.classList.contains('is-group-child')){
    let parent=targetRow.previousElementSibling
    while(parent?.classList.contains('is-group-child'))parent=parent.previousElementSibling
    targetRow=parent instanceof HTMLTableRowElement && parent.dataset.bomGroupKey?parent:undefined
  }
  if (!targetRow) {clearRowDropTarget();return}
  const index = Number(targetRow.dataset.groupRowIndex ?? targetRow.dataset.rowIndex)
  if (!Number.isInteger(index) || index<0 || !rows.value[index] || draggedRowIndexes.value.includes(index)) {
    clearRowDropTarget()
    return
  }
  if (displayMode.value === 'Structure' && structureParentKeyAtIndex(index) !== structureParentKeyAtIndex(draggedRowIndex.value)) {
    clearRowDropTarget()
    return
  }
  const bounds = targetRow.getBoundingClientRect()
  dragOverRowIndex.value = index
  dragOverGroupKey.value=targetRow.dataset.bomGroupKey ?? null
  dropTargetRow=rows.value[index]
  dragOverPosition.value = event.clientY < bounds.top + bounds.height / 2 ? 'before' : 'after'
}

function structureParentKeyAtIndex(index: number) {
  const path = normalizedStructurePath(rows.value[index]!)
  if (!path) return ''
  const paths = new Set(rows.value.map(normalizedStructurePath).filter(Boolean))
  let parentPath = path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : ''
  while (parentPath && !paths.has(parentPath)) parentPath = parentPath.includes('/') ? parentPath.slice(0, parentPath.lastIndexOf('/')) : ''
  return parentPath
}

async function applyRowDrop() {
  const moving=[...draggedRows]
  const targetRow=dropTargetRow
  const position = dragOverPosition.value
  resetRowDrag()
  if(props.pending || !canEditCurrentView.value || !moving.length || !targetRow || !position || moving.includes(targetRow)
    || !moving.every(row=>rows.value.includes(row)))return
  const original=[...rows.value], selected=new Set(moving)
  const index=original.indexOf(targetRow)
  if(index<0)return
  const insertion=original.slice(0,index+(position==='after'?1:0)).filter(row=>!selected.has(row)).length
  const remaining=original.filter(row=>!selected.has(row))
  const next=[...remaining.slice(0,insertion),...original.filter(row=>selected.has(row)),...remaining.slice(insertion)]
  if(next.every((row,index)=>row===original[index]))return
  if(!await ensurePublishedRowsAcknowledged(moving,'调整顺序'))return
  if(props.pending || !canEditCurrentView.value || rows.value.length!==original.length || !rows.value.every((row,index)=>row===original[index])){
    ElMessage.warning('BOM已变化，请重新拖动排序。');return
  }
  rows.value=next
  trackRowOrder(next)
  resequence()
}

function finishRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId !== event.pointerId) return
  void applyRowDrop()
}

function cancelRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId !== event.pointerId) return
  resetRowDrag()
}

onBeforeUnmount(resetRowDrag)

function removeDraftRow(index: number) {
  const row = rows.value[index]
  if (!row || row.id) return
  if (row._clientKey) stagedEditKeys.value = new Set([...stagedEditKeys.value].filter(key => !key.startsWith(row._clientKey + ':')))
  if (pendingMaterialLink.value?.clientKey === row._clientKey) pendingMaterialLink.value = null
  if (row._clientKey) selectedIds.value = selectedIds.value.filter(id => id !== row._clientKey)
  if (row._clientKey) unconfirmedDuplicateDraftRows.delete(row._clientKey)
  rows.value.splice(index, 1)
  resequence()
}

async function deleteItems(itemIds: string[]) {
  if (!hasBomOperation('delete')) return
  if (itemIds.length === 0 || (isSourceView.value && !canConfirmDeleteSelected.value)) return
  const valid = captureBomOperation('delete')
  const selection = selectedRows.value
  try {
    const deletingRows = rows.value.filter(row => row.id && itemIds.includes(row.id))
    const sourceCount = deletingRows.filter(row => row.sourceDocumentId).length
    const manualCount = deletingRows.length - sourceCount
    const publishedCount = deletingRows.filter(row => isFromReleasedBaseline(row)).length
    const response = await ElMessageBox.prompt(
      `共 ${deletingRows.length} 类物料：有源 ${sourceCount} 条、人工 ${manualCount} 条${publishedCount ? `，其中 ${publishedCount} 条来自最近发布版` : ''}。删除后统一移入回收站，可恢复且不会改动已发布版本。`,
      '移入BOM回收站',
      {
        confirmButtonText: '确认移入', cancelButtonText: '取消', type: 'warning',
        customClass: 'pdm-bom-recycle-prompt',
        inputPlaceholder: '请输入删除原因（选填）',
      },
    )
    if (!valid() || selection !== selectedRows.value || deletingRows.some(rowLock)) return
    emit('batchDelete', itemIds, (response.value ?? '').trim())
    selectedIds.value = []
  } catch {
    // 用户取消时不修改BOM。
  }
}

function toggleRecycleBinRow(itemId: string | undefined, event: Event) {
  if (!itemId) return
  const checked = (event.target as HTMLInputElement).checked
  recycleBinSelectedIds.value = checked
    ? [...new Set([...recycleBinSelectedIds.value, itemId])]
    : recycleBinSelectedIds.value.filter(id => id !== itemId)
}

function toggleRecycleBinAll(event: Event) {
  recycleBinSelectedIds.value = (event.target as HTMLInputElement).checked
    ? recycleBinRows.value.flatMap(item => item.id ? [item.id] : [])
    : []
}

function formatDeletedAt(value?: string) {
  if (!value || Number.isNaN(Date.parse(value))) return '时间未记录'
  return new Intl.DateTimeFormat('zh-CN', { dateStyle: 'short', timeStyle: 'short' }).format(new Date(value))
}

async function unlockedRecycleIds(itemIds: string[], action: 'delete' | 'restore') {
  const current = captureBomOperation(action)
  const original = recycleBinRows.value, selection = recycleBinSelectedIds.value
  const selected = new Set(itemIds)
  const entries = original.filter(row => row.id && selected.has(row.id))
  const allowed = await confirmUnlocked(entries, rowLock)
  const valid = () => current() && recycleBinOpen.value && selection === recycleBinSelectedIds.value
    && original === recycleBinRows.value && !allowed?.some(rowLock)
  return { ids: allowed?.map(row => row.id!) ?? [], valid }
}
async function restoreRecycleBin() {
  if (!hasBomOperation('restore')) return
  if (recycleBinSelectedIds.value.length === 0) return
  const { ids, valid } = await unlockedRecycleIds(recycleBinSelectedIds.value, 'restore')
  if (!ids.length || !valid()) return
  emit('batchRestore', recycleOperationIds(ids), 'Original')
  recycleBinSelectedIds.value = recycleBinSelectedIds.value.filter(id => !ids.includes(id))
}

async function permanentlyDeleteManualRecycleBin() {
  if (!hasBomOperation('delete')) return
  const { ids: itemIds, valid } = await unlockedRecycleIds(recycleBinManualSelectedIds.value, 'delete')
  if (!itemIds.length || !valid()) return
  try {
    await ElMessageBox.confirm(
      `将永久删除所选 ${itemIds.length} 条人工来源物料，删除后无法恢复。所选有图档来源的物料不会删除，仍保留在回收站。`,
      '确认彻底删除',
      { confirmButtonText: '彻底删除', cancelButtonText: '取消', type: 'error', closeOnClickModal: false },
    )
    if (!valid()) return
    emit('batchPermanentlyDeleteManual', recycleOperationIds(itemIds))
    recycleBinSelectedIds.value = recycleBinSelectedIds.value.filter(itemId => !itemIds.includes(itemId))
  } catch {
    // 用户取消时不修改BOM。
  }
}

function retainSelected() {
  if (!canRetainSelected.value || props.pending) return
  const itemIds = retainableSelectedRows.value.map(row => row.id!)
  if (itemIds.length === 1) emit('resolve', itemIds[0], 'retain')
  else emit('batchRetain', itemIds)
  selectedIds.value = []
}

function confirmManualRetain(row: BomItem) {
  if (!row.id || !row.manualUnmatched || !canEditCurrentView.value || props.pending) return
  emit('resolve', row.id, 'retain')
}

async function confirmManualDelete(row: BomItem) {
  if (!row.id || !row.manualUnmatched || !canEditCurrentView.value || props.pending) return
  await deleteItems([row.id])
}

function chooseClassification(targetKind: MechanicalCategory) {
  if (!classificationDisabled.value && canClassifySourceView.value) {
    void withUnlockedSelection(() => classifySelected(targetKind))
  }
}

async function classifySelected(targetKind: MechanicalCategory) {
  if (!canClassifySourceView.value || selectedIds.value.length === 0) return
  const current = captureBomOperation('update')
  const selection = selectedRows.value
  const valid = () => current() && canClassifySourceView.value && selectedRows.value === selection && !selection.some(rowLock)
  if (targetKind !== 'Virtual' && targetKind !== 'ComponentDrawing') {
    if (!props.projectId || !props.token) {
      emit('batchUpdate', { itemIds: selectedPersistedIds.value, fields: ['kind'], targetKind })
      selectedIds.value = []
      return
    }
    reclassifyPending.value = true
    try {
      reclassifyItemIds.value = [...selectedPersistedIds.value]
      const preview = await previewBomSourceReclassification(props.projectId, reclassifyItemIds.value, targetKind, props.token)
      if (!valid()) return
      reclassifyStillValid = valid
      reclassifyPreview.value = preview
      reclassifyPreviewOpen.value = true
    } catch (error) {
      ElMessage.error(error instanceof Error ? error.message : '重新归类预览失败。')
    } finally {
      reclassifyPending.value = false
    }
    return
  }
  if (selectedPersistedIds.value.length > selectedRows.value.length) {
    try {
      await ElMessageBox.confirm(
        `所选汇总物料对应 ${selectedPersistedIds.value.length} 个结构实例，将全部设为${categoryLabel(targetKind)}。${mechanicalCategoryHints[targetKind]}。是否继续？`,
        '确认同步归类',
        { confirmButtonText: '确认归类', cancelButtonText: '取消', type: 'warning' },
      )
    } catch {
      return
    }
  }
  if (!valid()) return
  emit('batchUpdate', { itemIds: selectedPersistedIds.value, fields: ['kind'], targetKind })
  selectedIds.value = []
}

// 确认框只授权打开时的工作行及其版本，不能把旧确认套用到刷新后的选择上。
function captureEditSelection() {
  const currentOperation = captureBomOperation('update')
  const selected = selectedRows.value, itemIds = selectedPersistedIds.value
  const tokens: Record<string, string> = {}
  for (const row of selected) Object.assign(tokens, row.releaseReviewTokens)
  function unchangedTokens() {
    const current: Record<string, string> = {}
    for (const row of selected) Object.assign(current, row.releaseReviewTokens)
    return Object.keys(tokens).length === Object.keys(current).length
      && Object.keys(tokens).every(id => current[id] === tokens[id])
  }
  const valid = () => currentOperation() && canEditCurrentView.value && selected === selectedRows.value
    && itemIds === selectedPersistedIds.value && !selected.some(rowLock) && unchangedTokens()
  return { valid, itemIds, tokens }
}

async function setSelectedReleaseExclusion(excluded: boolean) {
  const { valid, itemIds, tokens } = captureEditSelection()
  const allowed = () => valid() && (excluded ? canSetNoPublish.value : canRestorePublish.value)
  if (!itemIds.length || !allowed()) return
  try {
    if (excluded) {
      const response = await ElMessageBox.prompt(
        `确认所选 ${itemIds.length} 条物料的本次工作修改无需发布。原正式版保持有效；后续3D、2D或BOM有新修改时会重新提示。`,
        '确认本次无需发布',
        {
          confirmButtonText: '确认本次无需发布', cancelButtonText: '取消', type: 'warning',
          inputPlaceholder: '请输入本次无需发布的原因（选填）',
          inputValidator: value => !value || value.trim().length <= 500 ? true : '原因最多500字',
        },
      )
      if (!allowed()) return
      emit('releaseConfirmation', tokens, true, (response.value ?? '').trim())
    } else {
      await ElMessageBox.confirm(
        `撤销所选 ${itemIds.length} 条物料的本次无需发布确认，恢复本次修改的发布提示。`,
        '撤销确认',
        { confirmButtonText: '撤销确认', cancelButtonText: '取消', type: 'warning' },
      )
      if (!allowed()) return
      emit('releaseConfirmation', tokens, false, '')
    }
    selectedIds.value = []
  } catch {
    // 用户取消时不修改发布状态。
  }
}

async function restoreLegacyExclusion() {
  const { valid, itemIds } = captureEditSelection()
  if (!canRestoreLegacyExclusion.value || !valid()) return
  try {
    await ElMessageBox.confirm('撤销旧的不发布设置后，将重新提示当前修改是否需要发布。', '恢复旧的不发布设置', { confirmButtonText: '确认恢复', cancelButtonText: '取消' })
    if (!canRestoreLegacyExclusion.value || !valid()) return
    emit('releaseExclusion', itemIds, false, '')
    selectedIds.value = []
  } catch { /* 用户取消，不修改状态。 */ }
}

async function confirmManualMerge(row: EditableBomRow) {
  const projectId = props.projectId
  const view = kind.value
  const allowed = () => projectId === props.projectId && view === kind.value && !props.pending
    && row.reconciliationStatus === 'DuplicateSourcePending' && row.manualUnmatched
    && canEditRow(row) && hasBomOperation('delete')
  if (!row.id || !allowed()) return
  try {
    await ElMessageBox.confirm(
      `确认将“${row.drawingNumber || row.name}”合并到最新图档源数据吗？合并后数量和源属性以当前3D存档为准，人工备注、影响阶段和易损标记会保留，原人工行移入回收站。`,
      '合并到源数据',
      { confirmButtonText: '确认合并', cancelButtonText: '取消', type: 'warning' },
    )
    if (allowed()) emit('resolve', row.id, 'merge-source')
  } catch {
    // 用户取消时不修改BOM。
  }
}

async function confirmSourceReclassification() {
  if (!canClassifySourceView.value || !props.projectId || !props.token || !reclassifyPreview.value || reclassifyPending.value) return
  if (!reclassifyStillValid?.()) {
    reclassifyPreviewOpen.value = false
    ElMessage.warning('当前项目、权限或所选物料已变化，请重新选择物料并预览归类结果。')
    return
  }
  reclassifyPending.value = true
  try {
    await reclassifyBomItemsFromSource(props.projectId, reclassifyItemIds.value, reclassifyPreview.value.targetKind, props.token)
    if (!reclassifyStillValid()) return
    ElMessage.success(`已重新归类并同步源数据 ${reclassifyItemIds.value.length} 条。`)
    reclassifyPreviewOpen.value = false
    reclassifyPreview.value = null
    reclassifyItemIds.value = []
    selectedIds.value = []
    emit('materialCodeChanged')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '重新归类失败，本次操作未写入。')
  } finally {
    reclassifyPending.value = false
  }
}

const importFile = shallowRef<File>()
watch([kind, () => props.projectId, () => props.token], () => { importFile.value = undefined })
function selectImport() {
  if (hasStagedEdits.value) { ElMessage.warning('请先保存或撤销当前修改，再导入文件。'); return }
  fileInput.value?.click()
}

function importSelected(event: Event) {
  if (!hasBomOperation('import')) return
  const target = event.target as HTMLInputElement
  const file = target.files?.[0]
  if (file && (kind.value === 'Standard' || kind.value === 'NonStandard' || kind.value === 'Electrical')) importFile.value = file
  target.value = ''
}

function toggleRow(itemId: string | undefined, event: Event) {
  if (!itemId) return
  const checked = (event.target as HTMLInputElement).checked
  selectedIds.value = checked ? [...new Set([...selectedIds.value, itemId])] : selectedIds.value.filter(id => id !== itemId)
}

function toggleAllRows(event: Event) {
  const pageIds = new Set(selectableIds.value)
  selectedIds.value = (event.target as HTMLInputElement).checked
    ? [...new Set([...selectedIds.value, ...pageIds])]
    : selectedIds.value.filter(id => !pageIds.has(id))
}

async function ensurePublishedRowsAcknowledged(targetRows: EditableBomRow[], action: string) {
  if (rejectReleaseLocked(targetRows)) return false
  const publishedRows = targetRows.filter(row => isFromReleasedBaseline(row))
  const pendingRows = publishedRows.filter(row => !acknowledgedPublishedRows.has(comparisonRowReference(row)))
  if (!pendingRows.length) return true
  try {
    await ElMessageBox.confirm(
      `${action}将影响 ${pendingRows.length} 条最近发布版中的物料。修改只会进入当前工作版，不会改动已发布版本。是否继续？`,
      '已发布基线物料',
      { confirmButtonText: '继续操作', cancelButtonText: '取消', type: 'warning' },
    )
    pendingRows.forEach(row => acknowledgedPublishedRows.add(comparisonRowReference(row)))
    return true
  } catch {
    return false
  }
}

// 关闭后重开、跨项目或会话切换时，旧查询和确认不得应用到新的批量编辑。
let batchAttempt = 0
watch([() => props.projectId, () => props.token, () => props.username, () => props.active,
  kind, selectedVersionId, canEditCurrentView], () => {
  batchAttempt++
  batchOpen.value = false
}, { flush: 'sync' })

async function openBatchEditor() {
  if (hasSelectedCopy.value) return ElMessage.warning('复制的物料请直接点击表格中可编辑的字段修改。')
  if (selectedIds.value.length === 0 || hasSelectedDraftRows.value) return
  if (hasSelectedKitRows.value) return ElMessage.warning('套件展开行不能批量改写；请移除整个套件后重新引用。')
  const valid = captureBomOperation('update')
  const selected = selectedRows.value
  const attempt = ++batchAttempt
  if (!await ensurePublishedRowsAcknowledged(selected, '批量修改')
    || attempt !== batchAttempt || !valid() || !canEditCurrentView.value || selected !== selectedRows.value) return
  batchDraft.value = createBatchDraft()
  batchValidation.value = ''
  batchOpen.value = true
}

async function beginInlineEdit(row: EditableBomRow, field: EditableBomField) {
  if (!canEditCurrentView.value || props.pending || !row.id || copyCellLocked(row, field)) return
  if (row.engineeringKitReferenceId) return ElMessage.warning(`该行由 ${row.engineeringKitCode} 套件展开，不能单独改写。`)
  if (!await ensurePublishedRowsAcknowledged([row], `修改${editableFieldLabel(field)}`)) return
  const value = field === 'kind'
    ? row.pendingClassification ? '' : rowKind(row) ?? ''
    : field === 'quantity' ? row.quantity : row[field] ?? ''
  editingCell.value = { itemId: row.id, field, initialValue: value }
  inlineValue = value
  await nextTick()
  if (isInlineEditing(row, field)) bomTable.value?.querySelector<HTMLElement>('.pdm-bom-inline-editor[autofocus]')?.focus({ preventScroll: true })
}

function editableFieldLabel(field: EditableBomField) {
  return ({
    kind: '物料分类', drawingNumber: '物料编码', name: '物料名称', specification: '型号',
    remark: '备注信息', brand: '品牌', material: '材质', surfaceTreatment: '表面处理', heatTreatment: '热处理', quantity: '数量',
  } as Record<EditableBomField, string>)[field]
}

function isInlineEditing(row: BomItem, field: EditableBomField) {
  return !!row.id && editingCell.value?.itemId === row.id && editingCell.value?.field === field
}

function cancelInlineEdit() {
  editingCell.value = null
}

function commitInlineText(row: BomItem, value: string) {
  inlineValue = value
  void commitInlineEdit(row)
}

function commitDraftMaterialLookup(row: BomItem, field: MaterialLookupField, event: KeyboardEvent) {
  if (event.isComposing || event.repeat || (field === 'name' && !supportsMaterialCodes.value)) return
  event.preventDefault()
  void autofillDraftFromMaterialMaster(row, field, true)
}

function draftDuplicateField(row: BomItem) {
  const key = rowSelectionKey(row)
  return key ? unconfirmedDuplicateDraftRows.get(key) : undefined
}

function confirmDraftMaterialMatch(row: BomItem) {
  const field = draftDuplicateField(row)
  if (field) void autofillDraftFromMaterialMaster(row, field, true)
}

function commitDraftBrand(row: BomItem, value: string) {
  row.brand = value.trim()
  void autofillDraftFromMaterialMaster(row, 'brand')
}

function materialLookupValue(value: string | null | undefined) {
  return value?.trim().toLocaleLowerCase() ?? ''
}

function setAutofillField(input: BatchUpdateBomItemsInput, field: string, value: string | number | undefined) {
  if (!input.fields.includes(field)) input.fields.push(field)
  if (field === 'unit') input.unit = String(value ?? '')
  if (field === 'drawingNumber') input.drawingNumber = String(value ?? '')
  if (field === 'name') input.name = String(value ?? '')
  if (field === 'specification') input.specification = String(value ?? '')
  if (field === 'remark') input.remark = String(value ?? '')
  if (field === 'brand') input.brand = String(value ?? '')
  if (field === 'material') input.material = String(value ?? '')
  if (field === 'surfaceTreatment') input.surfaceTreatment = String(value ?? '')
  if (field === 'weight') input.weight = value === null || value === undefined ? '' : String(value)
}

type MaterialLookupField = 'drawingNumber' | 'specification' | 'brand' | 'name'

function closeDuplicateMaterialChoice(material: PdmMaterial | null = null) {
  duplicateMaterialChoiceOpen.value = false
  duplicateMaterialChoiceCandidates.value = []
  duplicateMaterialChoiceReason.value = ''
  const resolve = duplicateMaterialChoiceResolver
  duplicateMaterialChoiceResolver = null
  resolve?.(material)
}

function chooseDuplicateMaterial(candidates: PdmMaterial[], row: BomItem, field: MaterialLookupField, value: string) {
  if (duplicateMaterialChoiceOpen.value) return Promise.resolve(null)
  const fieldLabel = field === 'drawingNumber' ? '物料编码' : field === 'name' ? '物料名称' : field === 'brand' ? '型号和品牌' : '型号'
  const brand = field === 'brand' ? value.trim() : row.brand?.trim()
  duplicateMaterialChoiceCandidates.value = [...candidates].sort((left, right) => {
    const leftPreferred = brand && materialLookupValue(left.brand) === materialLookupValue(brand) ? 0 : 1
    const rightPreferred = brand && materialLookupValue(right.brand) === materialLookupValue(brand) ? 0 : 1
    return leftPreferred - rightPreferred || left.materialCode.localeCompare(right.materialCode, 'zh-CN', { numeric: true })
  })
  duplicateMaterialChoiceReason.value = `${fieldLabel}“${value.trim()}”检出 ${candidates.length} 个重复候选。系统不会自动默认，请确认本次要使用的料品。`
  duplicateMaterialChoiceOpen.value = true
  return new Promise<PdmMaterial | null>(resolve => { duplicateMaterialChoiceResolver = resolve })
}

function applyMaterialAutofill(input: BatchUpdateBomItemsInput, materialItem: PdmMaterial, editedField: MaterialLookupField, editedValue: string) {
  if (materialItem.kind === 'Standard' || materialItem.kind === 'NonStandard') {
    input.fields.push('kind')
    input.targetKind = materialItem.kind
  }
  setAutofillField(input, 'unit', materialItem.unitCode)
  setAutofillField(input, 'drawingNumber', editedField === 'drawingNumber' ? editedValue : materialItem.materialCode)
  setAutofillField(input, 'name', materialItem.name)
  setAutofillField(input, 'specification', editedField === 'specification' ? editedValue : materialItem.specification ?? '')
  setAutofillField(input, 'remark', materialItem.remark ?? '')
  setAutofillField(input, 'brand', editedField === 'brand' ? editedValue : materialItem.brand ?? '')
  setAutofillField(input, 'material', materialItem.material ?? '')
  setAutofillField(input, 'surfaceTreatment', materialItem.surfaceTreatment ?? '')
  setAutofillField(input, 'weight', materialItem.weight ?? '')
}

async function findApprovedMaterialMatches(row: BomItem, field: MaterialLookupField, value: string): Promise<MaterialMatchResult> {
  const query = field === 'brand' ? row.specification?.trim() ?? '' : value.trim()
  if (!props.token || !query) return { candidates: [], duplicateDetected: false }
  const lookupField = field === 'brand' ? 'specification' : field
  const targetKind = kind.value
  const key = JSON.stringify([props.token, lookupField, materialLookupValue(query), field === 'name' ? targetKind : ''])
  const existing = materialMatchRequests.get(key)
  if (existing) return existing
  const request = matchApprovedMaterials(props.token, lookupField, query).then(loaded => {
    const candidates = loaded.filter(item => !item.isArchived && item.approvalStatus === 'Approved'
      && materialLookupValue(lookupField === 'drawingNumber' ? item.materialCode : item[lookupField]) === materialLookupValue(query))
    const sameKind = field === 'name' ? candidates.filter(item => item.kind === targetKind) : candidates
    return { candidates: sameKind, duplicateDetected: sameKind.length > 1 }
  })
  materialMatchRequests.set(key, request)
  try { return await request }
  finally { if (materialMatchRequests.get(key) === request) materialMatchRequests.delete(key) }
}

function applyMaterialToDraft(row: BomItem, materialItem: PdmMaterial) {
  if (materialItem.kind === 'Standard' || materialItem.kind === 'NonStandard') row.kind = materialItem.kind
  row.unit = materialItem.unitCode
  row.drawingNumber = materialItem.materialCode
  row.name = materialItem.name
  row.specification = materialItem.specification ?? ''
  row.remark = materialItem.remark ?? ''
  row.brand = materialItem.brand ?? ''
  row.material = materialItem.material ?? ''
  row.surfaceTreatment = materialItem.surfaceTreatment ?? ''
  row.weight = materialItem.weight === null || materialItem.weight === undefined ? undefined : String(materialItem.weight)
  matchedDraftSignatures.set(row, materialCodeSignature(row))
  markStagedEdits(row, ['kind', 'unit', 'drawingNumber', 'name', 'specification', 'remark', 'brand', 'material', 'surfaceTreatment', 'weight'])
}

function reusableBomRow(row: BomItem, field: MaterialLookupField, value: string) {
  if (kind.value !== 'Standard' || (field !== 'specification' && field !== 'brand')) return undefined
  const specification = materialLookupValue(field === 'specification' ? value : row.specification)
  if (!specification) return undefined
  const brand = materialLookupValue(field === 'brand' ? value : row.brand)
  let matches = rows.value.filter(candidate => candidate !== row
    && !inlineMaterialMatches.has(candidate.id ?? '')
    && !candidate.manuallyExcluded
    && materialLookupValue(candidate.specification) === specification)
  if (brand) matches = matches.filter(candidate => materialLookupValue(candidate.brand) === brand)
  else if (new Set(matches.map(candidate => materialLookupValue(candidate.brand))).size > 1) return undefined
  if (matches.length !== 1) return undefined
  const codes = [...new Set(matches.map(candidate => materialLookupValue(candidate.drawingNumber)).filter(Boolean))]
  if (codes.length > 1) return undefined
  return matches.find(candidate => !!candidate.drawingNumber.trim()) ?? matches[0]
}

function applyBomRowAutofill(input: BatchUpdateBomItemsInput, match: BomItem, field: MaterialLookupField, value: string) {
  setAutofillField(input, 'unit', match.unit)
  if (match.drawingNumber.trim()) setAutofillField(input, 'drawingNumber', match.drawingNumber)
  setAutofillField(input, 'name', match.name)
  setAutofillField(input, 'specification', field === 'specification' ? value : match.specification ?? '')
  setAutofillField(input, 'remark', match.remark ?? '')
  setAutofillField(input, 'brand', field === 'brand' ? value : match.brand ?? '')
  setAutofillField(input, 'material', match.material ?? '')
  setAutofillField(input, 'surfaceTreatment', match.surfaceTreatment ?? '')
  setAutofillField(input, 'weight', match.weight ?? '')
}

function applyBomRowToDraft(row: BomItem, match: BomItem) {
  row.unit = match.unit
  row.drawingNumber = match.drawingNumber
  row.name = match.name
  row.specification = match.specification ?? ''
  row.remark = match.remark ?? ''
  row.brand = match.brand ?? ''
  row.material = match.material ?? ''
  row.surfaceTreatment = match.surfaceTreatment ?? ''
  row.weight = match.weight
  matchedDraftSignatures.set(row, materialCodeSignature(row))
}

async function autofillFromMaterialMaster(row: BomItem, input: BatchUpdateBomItemsInput, field: EditableBomField, value: string, valid: () => boolean) {
  if ((field !== 'drawingNumber' && field !== 'specification' && field !== 'brand') || !value.trim()) return true
  const reusable = reusableBomRow(row, field, value)
  if (reusable) {
    applyBomRowAutofill(input, reusable, field, value.trim())
    ElMessage.success(reusable.drawingNumber.trim()
      ? `已自动关联同型号料品 ${reusable.drawingNumber}`
      : '已自动关联同型号BOM物料，料号申请将共用一次')
    return true
  }
  try {
    const result = await findApprovedMaterialMatches(row, field, value)
    if (!valid()) return false
    if (result.duplicateDetected) {
      const selected = await chooseDuplicateMaterial(result.candidates, row, field, value)
      if (!valid()) return false
      if (!selected) {
        ElMessage.warning('未确认重复料品，本次修改已取消')
        return false
      }
      applyMaterialAutofill(input, selected, field, value.trim())
      ElMessage.success(`已确认料品 ${selected.materialCode}，并补齐其他信息`)
    } else if (result.candidates.length === 1) {
      applyMaterialAutofill(input, result.candidates[0], field, value.trim())
      ElMessage.success(`已按${field === 'drawingNumber' ? '物料编码' : field === 'brand' ? '型号和品牌' : '型号'}匹配料品 ${result.candidates[0].materialCode}，并自动补齐其他信息`)
    } else {
      ElMessage.warning(field === 'brand'
        ? '料品主档中未找到匹配的型号和品牌，已保留手工输入'
        : `料品主档中未找到${field === 'drawingNumber' ? '物料编码' : '型号'}“${value.trim()}”，已保留手工输入`)
    }
    return true
  } catch {
    if (!valid()) return false
    ElMessage.warning('料品主档查询失败，已保留手工输入。请核对料号后再保存。')
    return true
  }
}

function draftMaterialLookupKey(row: BomItem, field: MaterialLookupField) {
  return JSON.stringify([field, ...[row.drawingNumber, row.name, row.specification, row.brand].map(materialLookupValue)])
}

async function autofillDraftFromMaterialMaster(row: BomItem, field: MaterialLookupField, explicit = false) {
  const value = String(row[field] ?? '').trim()
  const rowKey = rowSelectionKey(row)
  if (!value) {
    if (draftDuplicateField(row) === field && rowKey) unconfirmedDuplicateDraftRows.delete(rowKey)
    return
  }
  if ((field === 'name' && row.drawingNumber.trim()) || duplicateMaterialChoiceOpen.value) return
  const key = draftMaterialLookupKey(row, field)
  const previous = draftMaterialLookups.get(row)
  if (previous?.key === key && (previous.pending || !explicit)) return
  if (!explicit && matchedDraftSignatures.get(row) === materialCodeSignature(row)) return

  // 先登记本次输入。回车后弹窗造成的失焦与原操作共享一次匹配结果。
  const request = { key, pending: true }
  draftMaterialLookups.set(row, request)
  const { projectId, token } = props
  const targetKind = kind.value, version = selectedVersionId.value
  const isCurrent = () => draftMaterialLookups.get(row) === request && rows.value.includes(row)
    && props.projectId === projectId && kind.value === targetKind && props.token === token
    && selectedVersionId.value === version && props.active && canEditRow(row)
    && draftMaterialLookupKey(row, field) === request.key
  try {
    const kitCode = field === 'drawingNumber' && /^UKIT-/i.test(value)
    if (kitCode || field === 'specification') {
      const handled = await expandDraftKitCode(row, kitCode ? 'drawingNumber' : 'specification')
      if (kitCode || handled !== false) {
        if (draftMaterialLookups.get(row) === request) draftMaterialLookups.delete(row)
        return
      }
    }
    if (!isCurrent()) return
    if ((field === 'specification' || field === 'brand') && rowKey && autoLinkedDraftRows.has(rowKey)) {
      row.drawingNumber = ''
      autoLinkedDraftRows.delete(rowKey)
      request.key = draftMaterialLookupKey(row, field)
    }
    if (field === 'drawingNumber' && rowKey) autoLinkedDraftRows.delete(rowKey)
    const reusable = reusableBomRow(row, field, value)
    if (reusable) {
      applyBomRowToDraft(row, reusable)
      if (rowKey) unconfirmedDuplicateDraftRows.delete(rowKey)
      request.key = draftMaterialLookupKey(row, field)
      mergeDuplicateDraft(row as EditableBomRow, true)
      ElMessage.success(reusable.drawingNumber.trim()
        ? `已自动关联同型号料品 ${reusable.drawingNumber}`
        : '已自动关联同型号BOM物料，料号申请将共用一次')
      return
    }
    const result = await findApprovedMaterialMatches(row, field, value)
    if (!isCurrent()) return
    if (result.duplicateDetected && rowKey) unconfirmedDuplicateDraftRows.set(rowKey, field)
    // 另一行也查到重复时，保留该行的确认入口，避免替换正在处理的弹窗。
    if (result.duplicateDetected && duplicateMaterialChoiceOpen.value) return
    const selected = result.duplicateDetected
      ? await chooseDuplicateMaterial(result.candidates, row, field, value) : result.candidates[0]
    if (!isCurrent()) return
    if (result.duplicateDetected && !selected) {
      ElMessage.warning('未确认重复料品，已保留本次手工输入')
      return
    }
    if (rowKey) unconfirmedDuplicateDraftRows.delete(rowKey)
    if (!selected) return
    applyMaterialToDraft(row, selected)
    request.key = draftMaterialLookupKey(row, field)
    if (rowKey) autoLinkedDraftRows.add(rowKey)
    mergeDuplicateDraft(row as EditableBomRow, true)
    ElMessage.success(`${result.duplicateDetected ? '已确认并关联' : '已自动关联'}料品 ${selected.materialCode}`)
  } catch (error) {
    if (isCurrent()) ElMessage.warning(error instanceof Error ? `${error.message}；已保留手工输入` : '料品主档查询失败；已保留手工输入')
  } finally {
    request.pending = false
  }
}

function currentInlineMaterialRow(row: BomItem) {
  return row.id ? rows.value.find(current => current.id === row.id) : undefined
}

function pruneInlineMaterialMatches() {
  const currentIds = new Set(rows.value.map(row => row.id))
  for (const id of inlineMaterialMatches.keys()) if (!currentIds.has(id)) inlineMaterialMatches.delete(id)
}
watch(() => rows.value.map(row => row.id), pruneInlineMaterialMatches)

function applyInlineMaterialMatch(displayRow: BomItem, match: InlineMaterialMatch, material: PdmMaterial | BomItem) {
  const row = currentInlineMaterialRow(displayRow)
  if (!row?.id || inlineMaterialMatches.get(row.id) !== match) return
  const input: BatchUpdateBomItemsInput = { itemIds: operationItemIds(row), fields: [] }
  if ('materialCode' in material) applyMaterialAutofill(input, material, match.field, match.value)
  else applyBomRowAutofill(input, material, match.field, match.value)
  // A slow response may fill untouched fields, but must never replace subsequent manual edits.
  input.fields = input.fields.filter(field => field !== 'kind'
    && row[field as keyof BomItem] === match.snapshot[field as keyof BomItem]
    && !(editingCell.value?.itemId === row.id && editingCell.value?.field === field))
  applyBatchInputToRows(input)
  inlineMaterialMatches.delete(row.id)
}

async function startInlineMaterialMatch(displayRow: BomItem, field: MaterialLookupField, value: string) {
  const row = currentInlineMaterialRow(displayRow)
  if (!row?.id) return
  const itemId = row.id
  const match: InlineMaterialMatch = { status: 'pending', field, value, snapshot: { ...row }, candidates: [] }
  inlineMaterialMatches.set(itemId, match)
  const isCurrent = () => inlineMaterialMatches.get(itemId) === match && !!currentInlineMaterialRow(row)
  const reusable = reusableBomRow(row, field, value)
  if (reusable) {
    applyInlineMaterialMatch(row, match, reusable)
    return
  }
  try {
    const result = await findApprovedMaterialMatches(row, field, value)
    if (!isCurrent()) return
    if (result.duplicateDetected) {
      inlineMaterialMatches.set(itemId, { ...match, status: 'duplicate', candidates: result.candidates })
    } else if (result.candidates.length === 1) {
      applyInlineMaterialMatch(row, match, result.candidates[0])
    } else {
      inlineMaterialMatches.delete(itemId)
      if (props.token) ElMessage.warning(`料品主档中未找到${field === 'drawingNumber' ? '物料编码' : '型号'}“${field === 'brand' ? row.specification : value}”，已保留手工输入`)
    }
  } catch {
    if (isCurrent()) inlineMaterialMatches.set(itemId, { ...match, status: 'failed' })
  }
}

async function confirmInlineMaterialMatch(displayRow: BomItem) {
  const row = currentInlineMaterialRow(displayRow)
  if (!row?.id) return
  const match = inlineMaterialMatches.get(row.id)
  if (!match) return
  if (match.status === 'failed') {
    void startInlineMaterialMatch(row, match.field, String(row[match.field] ?? ''))
    return
  }
  if (match.status !== 'duplicate') return
  const selected = await chooseDuplicateMaterial(match.candidates, row, match.field, match.value)
  if (selected) applyInlineMaterialMatch(row, match, selected)
}

async function commitInlineEdit(displayRow: BomItem) {
  const row = currentInlineMaterialRow(displayRow)
  const edit = editingCell.value
  if (!edit || !row?.id || edit.itemId !== row.id) return
  const value = inlineValue
  editingCell.value = null
  const unchanged = edit.field === 'quantity'
    ? Number(edit.initialValue) === Number(value)
    : String(edit.initialValue ?? '') === String(value ?? '')
  if (unchanged) return
  if (copyCellLocked(row, edit.field) || !canEditCurrentView.value) return
  if (isMaterialCopy(row) && edit.field !== 'remark' && !String(value).trim()) {
    ElMessage.warning(`请填写${editableFieldLabel(edit.field)}，无处理请填写“无”。`)
    return
  }
  if (edit.field === 'quantity') {
    if(String(value).trim()===''){ElMessage.warning('请输入汇总数量，原数量保持不变。');return}
    const targetQuantity = Number(value)
    if (isMaterialCopy(row) && (targetQuantity <= 0 || Number(targetQuantity.toFixed(4)) !== targetQuantity)) {
      ElMessage.warning('新物料单套数量必须大于 0，最多保留 4 位小数。')
      return
    }
    if (!Number.isFinite(targetQuantity) || targetQuantity < 0) {
      ElMessage.error('数量不能小于 0')
      return
    }
    if (requiresWholeQuantity(row.unit) && !Number.isInteger(targetQuantity)) { ElMessage.error('计件数量必须填写整数。'); return }
        if (targetQuantity === 0) {
      try {
        await ElMessageBox.confirm(
          `物料“${row.drawingNumber || row.name || '当前物料'}”的数量将改为 0，保存BOM时会自动删除该物料并移入回收站（可恢复）。是否继续？`,
          '二次确认：删除物料',
          { confirmButtonText: '确认删除并继续', cancelButtonText: '取消', type: 'warning', closeOnClickModal: false },
        )
      } catch (error) {
        if (error === 'cancel' || error === 'close') return
        throw error
      }
    }
  }
  const input: BatchUpdateBomItemsInput = { itemIds: operationItemIds(row as EditableBomRow), fields: [edit.field] }
  if (edit.field === 'kind') input.targetKind = value as BomClassification
  if (edit.field === 'drawingNumber') input.drawingNumber = String(value)
  if (edit.field === 'name') input.name = String(value)
  if (edit.field === 'specification') input.specification = String(value)
  if (edit.field === 'remark') input.remark = String(value)
  if (edit.field === 'brand') input.brand = String(value)
  if (edit.field === 'material') input.material = String(value)
  if (edit.field === 'surfaceTreatment') input.surfaceTreatment = String(value)
  if (edit.field === 'heatTreatment') input.heatTreatment = String(value)
  if (edit.field === 'quantity') input.quantity = Number(value)
  if (!isMaterialCopy(row) && ((edit.field === 'specification' && materialLookupValue(row.specification) !== materialLookupValue(String(value)))
    || (edit.field === 'brand' && materialLookupValue(row.brand) !== materialLookupValue(String(value))))) {
    setAutofillField(input, 'drawingNumber', '')
  }
  if (edit.field === 'kind') emit('batchUpdate', input)
  else {
    applyBatchInputToRows(input)
    if (!isMaterialCopy(row) && (edit.field === 'drawingNumber' || edit.field === 'specification' || edit.field === 'brand')) {
      inlineMaterialMatches.delete(row.id)
      if (String(value).trim() || (edit.field === 'brand' && row.specification?.trim())) void startInlineMaterialMatch(row, edit.field, String(value).trim())
    }
  }
}

async function submitBatchUpdate() {
  if (!batchOpen.value || !canEditCurrentView.value || !selectedRows.value.length) return
  const draft = batchDraft.value
  const attempt = ++batchAttempt
  const selected = selectedRows.value
  const current = captureBomOperation('update')
  if(draft.quantityEnabled && (draft.kindEnabled || selectedRows.value.some(row=>row.engineeringKitReferenceId || row.relationAllocations?.length || operationItemIds(row).some(id=>relationCheckByMainId.value.has(id))))) {
    batchValidation.value=draft.kindEnabled?'请先完成分类变更，再修改汇总数量。':'关联配置数量请在对应配置行修改，并确认配件同步变化。'
    return
  }
  const input: BatchUpdateBomItemsInput = { itemIds: selectedPersistedIds.value, fields: [] }
  if (draft.kindEnabled) { input.fields.push('kind'); input.targetKind = draft.targetKind }
  if (draft.unitEnabled) { input.fields.push('unit'); input.unit = draft.unit }
  if (draft.drawingNumberEnabled) { input.fields.push('drawingNumber'); input.drawingNumber = draft.drawingNumber }
  if (draft.nameEnabled) { input.fields.push('name'); input.name = draft.name }
  if (draft.specificationEnabled) { input.fields.push('specification'); input.specification = draft.specification }
  if (draft.remarkEnabled) { input.fields.push('remark'); input.remark = draft.remark }
  if (draft.brandEnabled) { input.fields.push('brand'); input.brand = draft.brand }
  if (draft.materialEnabled) { input.fields.push('material'); input.material = draft.material }
  if (draft.surfaceTreatmentEnabled) { input.fields.push('surfaceTreatment'); input.surfaceTreatment = draft.surfaceTreatment }
  if (draft.weightEnabled) { input.fields.push('weight'); input.weight = draft.weight }
  if (draft.wearPartEnabled) { input.fields.push('isWearPart'); input.isWearPart = draft.isWearPart }
  if (draft.impactEnabled) { input.fields.push('impactStage'); input.impactStage = draft.impactStage || null }
  if (draft.quantityEnabled) { input.fields.push('quantity'); input.quantity = draft.quantity }
  if (draft.revisionEnabled) { input.fields.push('revision'); input.revision = draft.revision }
  if (input.fields.length === 0) {
    batchValidation.value = '请勾选至少一个要批量修改的属性。'
    return
  }
  const lookupField: MaterialLookupField | undefined = draft.drawingNumberEnabled && draft.drawingNumber.trim()
    ? 'drawingNumber'
    : draft.brandEnabled && (draft.specificationEnabled ? draft.specification : selectedRows.value[0]?.specification ?? '').trim()
      ? 'brand'
      : draft.specificationEnabled && draft.specification.trim() ? 'specification' : undefined
  if (lookupField) {
    const lookupRow: BomItem = {
      ...selectedRows.value[0]!,
      specification: draft.specificationEnabled ? draft.specification : selectedRows.value[0]?.specification,
      brand: draft.brandEnabled ? draft.brand : selectedRows.value[0]?.brand,
    }
    const lookupValue = lookupField === 'drawingNumber' ? draft.drawingNumber : lookupField === 'brand' ? draft.brand : draft.specification
    const snapshot = JSON.stringify(draft)
    const valid = () => attempt === batchAttempt && batchOpen.value && current() && canEditCurrentView.value
      && selected === selectedRows.value && draft === batchDraft.value && snapshot === JSON.stringify(draft)
    if (!await autofillFromMaterialMaster(lookupRow, input, lookupField, lookupValue, valid) || !valid()) return
  }
  if (!current() || selected.some(rowLock)) return
  if (draft.kindEnabled) {invalidateConfigurationQuantities(input);emit('batchUpdate', input)}
  else applyBatchInputToRows(input)
  batchOpen.value = false
  selectedIds.value = []
}
</script>

<template>
  <section class="pdm-panel pdm-manager-panel pdm-bom-manager-panel" data-pdm-native-scroll aria-label="BOM维护">
    <BomMaterialCopyDialog v-if="copyingMaterial && copySource && projectId && token"
      :key="copySource.id" :source="copySource" :materials="nonStandardRows" :project-id="projectId" :token="token"
      :pending="!!copyDisabledReason" :multiplier="currentBomMultiplier"
      @close="copyingMaterial = false" @created="onMaterialCopied" />
    <el-dialog v-if="componentBomChoices.length" :model-value="true" title="选择要定位的 BOM 行" width="min(640px, 92vw)"
      @update:model-value="(value: boolean) => { if (!value) componentBomChoices = [] }">
      <div class="pdm-component-bom-choices">
        <button v-for="match in componentBomChoices" :key="match.kind + ':' + match.item.id" type="button"
          class="pdm-secondary-action" @click="locateComponentBomRow(match)">
          {{ [componentBomLabels[match.kind], '第 ' + match.item.sequence + ' 行', match.item.drawingNumber, match.item.name,
            match.item.sourceConfiguration, match.item.parentDrawingNumber && '上级 ' + match.item.parentDrawingNumber].filter(Boolean).join(' · ') }}
        </button>
      </div>
    </el-dialog>
    <ObjectInspector v-model="inspectionOpen" :title="inspection?.name || '物料详情'" :fields="inspectionFields" :issues="inspection ? dataStatusIssues(inspection) : []" />
    <BomImportPreview v-if="importFile && projectId && token && (kind === 'Standard' || kind === 'NonStandard' || kind === 'Electrical')"
      :file="importFile" :kind="kind" :project-id="projectId" :token="token"
      :allow-replace="hasBomOperation('delete')" :blocked="hasStagedEdits || pending"
      @close="importFile = undefined" @confirm="value => { if(importFile && !hasStagedEdits && hasBomOperation('import')) emit('import', kind as BomKind, importFile, value); importFile = undefined }" />
    <input ref="fileInput" class="pdm-visually-hidden" type="file" accept=".xlsx" @change="importSelected">
    <div v-if="!isReleaseView" class="pdm-bom-detail-toolbar">
      <div class="pdm-segmented" role="tablist">
        <button v-if="project && projects.length" type="button" role="tab" class="pdm-bom-overview-tab" :aria-selected="kind === 'Overview'" @click="requestKind('Overview')">多级总览</button>
        <button
          v-if="mechanicalVisible"
          type="button"
          role="tab"
          class="pdm-source-data-tab"
          :aria-selected="kind === 'Source'"
          :title="unresolvedCount ? `待处理 ${unresolvedCount} 项` : undefined"
          @click="requestKind('Source')"
        >
          源数据<span v-if="sourceDataLoaded"> {{ sourceDataTotalCount }}</span>
          <i v-if="unresolvedCount" class="pdm-tab-update-dot" aria-hidden="true" />
        </button>
        <button v-if="mechanicalVisible" type="button" role="tab" :aria-selected="kind === 'Standard'" @click="requestKind('Standard')">标准件 {{ standardSummaryRows.length }}</button>
        <button v-if="mechanicalVisible" type="button" role="tab" :aria-selected="kind === 'NonStandard'" @click="requestKind('NonStandard')">非标件 {{ nonStandardSummaryRows.length }}</button>
        <button v-if="electricalVisible" type="button" role="tab" :aria-selected="kind === 'Electrical'" @click="requestKind('Electrical')">电气件 {{ electricalSummaryRows.length }}</button>
        <button v-if="mechanicalVisible || electricalVisible" type="button" role="tab" class="pdm-wear-part-tab" :aria-selected="kind === 'WearPart'" @click="requestKind('WearPart')">易损件 {{ wearPartSummaryRows.length }}</button>
        <span v-if="unresolvedCount" class="pdm-bom-unresolved-count">待处理 {{ unresolvedCount }}</span>
      </div>
      <div v-if="!isOverviewView && !isReleaseView" class="pdm-bom-display-control pdm-tabs" role="group" aria-label="BOM显示方式">
        <small v-if="isSourceView && sourceDataLoaded">实例 {{ rawSourceRows.length }} · 汇总 {{ summaryRowCount }}</small><small v-else-if="!isSourceView">物料种类 {{ summaryRowCount }}<template v-if="restrictedRowCount"> · 历史受限 {{ restrictedRowCount }} 行</template></small>
      </div>
      <button v-if="(pendingMaterials?.rows.length || pendingFilter) && !isWearPartView" class="pdm-secondary-action" type="button" @click="onPendingDetails?.()">待发布 {{ pendingMaterials?.rows.length ?? 0 }}</button>
      <button v-if="(currentPending.length || pendingFilter) && !selectedVersion && !isReleaseView" type="button" class="pdm-secondary-action"
        :aria-pressed="!!pendingFilter" @click="togglePending">{{ pendingFilter ? '显示全部' : '只看待发布' }}</button>
      <div v-if="isSourceView" class="pdm-bom-detail-actions">
        <div class="pdm-manager-actions">
          <span v-if="editable && reconciliationReminderCount" class="pdm-bom-reconcile-hint" role="status" aria-live="polite">机械BOM待对账 {{ reconciliationReminderCount }} 类（{{ reconciliationReminderInstanceCount }} 个实例）</span>
          <BomClassificationCheck v-if="active && canCheckClassification && projectId && token" :project-id="projectId"
            :root-document-id="assemblyScope" :token="token" :pending="pending" />
          <button v-if="editable" type="button" class="pdm-secondary-action" :class="{ 'is-reconcile-needed': reconciliationReminderCount > 0 }" aria-label="对比源数据" :title="reconcileActionTitle" :disabled="pending || reconciliationPreviewLoading" @click="requestGenerate">{{ reconciliationPreviewLoading ? '生成中…' : '源数据' }}</button>
        </div>
      </div>
    </div>
    <BomHierarchyOverview :active="active && isOverviewView" v-if="project" v-show="isOverviewView" :project="project" :projects="projects" :token="token" :editable="editable" @open-bom="openHierarchyBom" />
    <div v-if="isSourceView && sourceDataError" role="alert" class="pdm-reconciliation-error">
      <div><strong>图档源数据暂不可用</strong><span>{{ sourceDataError }}</span></div>
      <button type="button" class="pdm-secondary-action" @click="emit('kindChange', 'Source')">重新读取</button>
    </div>
    <template v-else-if="!isOverviewView && !isReleaseView">
    <section v-if="isWearPartView" class="pdm-bom-release-strip pdm-wear-part-summary" aria-label="易损件BOM统计说明">
      <div><small>统计物料</small><strong>{{ wearPartSummaryRows.length }} 种</strong></div>
      <div><small>结构实例</small><strong>{{ wearPartRows.length }} 条</strong></div>
      <div><small>合计数量</small><strong>{{ formatQuantity(wearPartTotalQuantity) }}</strong></div>
      <div><small>手动添加</small><strong>{{ wearPartManualCount }} 条</strong></div>
      <div class="pdm-bom-release-strip-actions">
        <span class="pdm-wear-part-notice">自动汇总 · 不参与审批、版本、发布包及 U9C</span>

      <button type="button" class="pdm-secondary-action" v-if="canExportKind(kind)" @click="exportBom('WearPart')" :disabled="pending" title="导出易损件清单与图纸">导出</button></div>
    </section>
    <p v-if="canShowPlannedOutsideStatus && plannedOutsideStatusUnavailable" class="pdm-inline-warning" role="status">暂未读取到计划外发布记录，请刷新BOM后重试。</p>
    <section v-if="!isSourceView && !isWearPartView" class="pdm-bom-summary-actions" aria-label="BOM统计与操作">
      <div v-if="quantityKind === kind" class="pdm-bom-quantity-status">
        <BomQuantitySummary v-if="hasCurrentQuantities && quantityRows" :rows="quantityRows"
          :label="hasStagedEdits ? '已保存的分类合计' : '分类合计'" />
        <template v-else-if="quantityError">
          <span role="alert">{{ quantityError }}</span>
          <button type="button" class="pdm-secondary-action" @click="refreshQuantities">重试</button>
        </template>
        <span v-else-if="!quantityRows" role="status">正在核对物料数量…</span>
      </div>
      <div v-if="comparisonOpen && comparisonBaseline && !releaseComparisonActive" class="pdm-bom-comparison-summary">
        <span v-if="rows.some(row => row.releaseConfirmation)" class="pdm-muted">本次无需发布 {{ rows.filter(row => row.releaseConfirmation).length }}</span>
        <div class="pdm-bom-comparison-filters pdm-tabs" role="group" aria-label="筛选发布版差异">
          <button type="button" :class="{ 'is-active': comparisonFilter === 'All' }" @click="comparisonFilter = 'All'">全部 {{ comparison.entries.size }}</button>
          <button type="button" class="is-released" :class="{ 'is-active': comparisonFilter === 'Released' }" @click="comparisonFilter = 'Released'">已发布 {{ comparison.released.length }}</button>
          <button type="button" class="is-added" :class="{ 'is-active': comparisonFilter === 'Added' }" @click="comparisonFilter = 'Added'">新增 {{ comparison.added.length }}</button>
          <button type="button" class="is-version-updated" :class="{ 'is-active': comparisonFilter === 'VersionUpdated' }" @click="comparisonFilter = 'VersionUpdated'">版本更新 {{ comparison.versionUpdated.length }}</button>
          <button type="button" class="is-property-updated" :class="{ 'is-active': comparisonFilter === 'PropertyUpdated' }" @click="comparisonFilter = 'PropertyUpdated'" title="该版本由属性回写产生：只写入属性，零件几何未变更">属性更新 {{ comparison.propertyUpdated.length }}</button>
          <button type="button" class="is-modified" :class="{ 'is-active': comparisonFilter === 'Modified' }" @click="comparisonFilter = 'Modified'">修改 {{ comparison.modified.length }}</button>
          <button type="button" class="is-removed" :class="{ 'is-active': comparisonFilter === 'Removed' && removedScope === 'Current' }" :title="`与${comparisonBaseline?.label ?? '发布基线'}相比，本工作版已移除的物料；已发布的移除记录可在历史已移除中查看`" @click="comparisonFilter = 'Removed'; removedScope = 'Current'">已移除 {{ comparison.removed.length }}</button>
          <button type="button" class="is-history-removed" :class="{ 'is-active': comparisonFilter === 'Removed' && removedScope === 'History' }" title="查看历次发布已确认的移除记录及移除前总量" @click="comparisonFilter = 'Removed'; removedScope = 'History'">历史已移除 {{ removalHistory.length }}</button>
        </div>
        <small v-if="comparison.removed.length">已移除：{{ comparison.removed.map(item => item.drawingNumber || item.name).join('、') }}</small>
      </div>
      <div class="pdm-bom-release-info">
        <span class="pdm-bom-release-versions">
          <span :title="draftVersionLabel">工作版 {{ activeDraftVersion ? compactVersionLabel(draftVersionLabel) : '待创建' }}</span>
          <span aria-hidden="true">·</span>
          <span :title="releasedVersionLabel">发布版 {{ compactVersionLabel(releasedVersionLabel) }}</span>
        </span>
        <span v-if="activeReleasePackages.length" class="pdm-bom-release-in-flight">在途 {{ activeReleasePackages.length }}</span>
        <ElPopover v-model:visible="releaseInfoOpen" trigger="click" placement="bottom-end" width="min(360px, calc(100vw - 24px))" :persistent="false">
          <template #reference>
            <button ref="releaseInfoTrigger" type="button" class="pdm-secondary-action pdm-bom-release-info-trigger"
              aria-haspopup="dialog" :aria-expanded="releaseInfoOpen">发布信息 <span aria-hidden="true">▾</span></button>
          </template>
          <div class="pdm-bom-release-info-details" role="dialog" aria-label="BOM发布信息" @keydown.esc.stop="releaseInfoOpen = false; releaseInfoTrigger?.focus()">
            <dl>
              <dt>当前工作版</dt><dd>{{ draftVersionLabel }}</dd>
              <dt>BOM 发布版本</dt><dd>{{ releasedVersionLabel }}</dd>
              <dt v-if="activeReleasePackages.length">在途发布包</dt><dd v-if="activeReleasePackages.length">{{ activeReleasePackages.length }} 个</dd>
              <dt>发布历史</dt>
              <dd>
                <button v-if="categoryReleasePackages.length" type="button" class="pdm-secondary-action"
                  @click="openReleaseDrawer(latestPublishedPackage?.id ?? categoryReleasePackages[0]?.id)">查看发布历史</button>
                <span v-else>暂无发布记录</span>
              </dd>
            </dl>
            <label>制造基线
              <select v-if="selectedBaseline" :value="selectedBaseline.id" aria-label="选择制造BOM基线"
                @change="selectedBaselineId = ($event.target as HTMLSelectElement).value">
                <option v-for="baseline in baselines" :key="baseline.id" :value="baseline.id">{{ baseline.label }}{{ baselineChangeLabel(baseline) }}</option>
              </select>
              <span v-else>暂无制造基线</span>
            </label>
            <dl v-if="selectedBaseline">
              <dt>标准件</dt><dd>{{ versionLabel(selectedBaseline.standardBomVersionId) }}</dd>
              <dt>非标件</dt><dd>{{ versionLabel(selectedBaseline.nonStandardBomVersionId) }}</dd>
              <dt>电气件</dt><dd>{{ versionLabel(selectedBaseline.electricalBomVersionId) }}</dd>
            </dl>
          </div>
        </ElPopover>
      </div>
    </section>
    <div v-if="canSelectCurrentView || !isSourceView" class="pdm-bom-selection-toolbar pdm-toolbar" :style="!isSourceView && !isWearPartView && !releaseComparisonActive ? 'display: grid !important' : undefined" :class="{ 'is-release-comparison': releaseComparisonActive, 'is-category-bom': !isSourceView && !isWearPartView }">
      <div v-if="!isWearPartView && !releaseComparisonActive" class="pdm-bom-selection-actions pdm-toolbar__group">
        <ElDropdown v-if="canClassifySourceView" trigger="click" placement="bottom-start" :disabled="classificationDisabled" :persistent="false" @command="chooseClassification">
          <button type="button" class="pdm-secondary-action pdm-bom-classify" :disabled="classificationDisabled">
            归类<ChevronDown :size="14" aria-hidden="true" />
          </button>
          <template #dropdown>
            <ElDropdownMenu>
              <ElDropdownItem v-for="(label, category) in mechanicalCategoryLabels" :key="category" :command="category"
                :disabled="classificationDisabled" :title="mechanicalCategoryHints[category]">归{{ label }}</ElDropdownItem>
            </ElDropdownMenu>
          </template>
        </ElDropdown>
        <div v-else-if="canCopyMaterial || canEditCurrentView" class="pdm-bom-material-actions">
          <button v-if="canCopyMaterial" type="button" class="pdm-secondary-action pdm-bom-copy-action"
            :disabled="!!copyDisabledReason" :title="copyDisabledReason || '沿用原图，新增一条独立的非标件物料'"
            @click="copyingMaterial = true">复制为新物料</button>
          <template v-if="canEditCurrentView">
            <button type="button" class="pdm-secondary-action pdm-bom-material-code-toolbar-action" data-pdm-full-label
              :disabled="pending || selectedIds.length > 1 || hasSelectedCopy || !token || !projectId || !hasBomOperation(selectedRows[0]?.id ? 'update' : 'create')" @click="withUnlockedSelection(openMaterialReference)">{{ selectedRows[0]?.id ? '替换物料' : '新增物料' }}</button>
            <button v-if="supportsMaterialCodes" type="button" class="pdm-secondary-action pdm-bom-relation-action pdm-bom-material-code-toolbar-action" :class="{ 'is-warning': !relationReviewComplete, 'is-complete': relationReviewComplete }" :title="relationReviewTitle" :disabled="pending || !token || !projectId || selectedVersionId !== 'current'" @click="openMaterialRelations()">关联物料</button>
            <button v-if="supportsMaterialCodes" type="button" class="pdm-primary-action pdm-bom-material-code-toolbar-action pdm-bom-code-check-action" :disabled="pending || materialCodeResolving || !token || !projectId" @click="resolveMissingStandardMaterialCodes('apply')">核对料号</button>
            <button v-if="!hasSelectedKitRows && hasBomOperation('delete')" type="button" class="pdm-secondary-action is-danger" :disabled="pending || selectedIds.length === 0 || hasSelectedDraftRows" @click="withUnlockedSelection(() => deleteItems(selectedPersistedIds))">{{ canConfirmDeleteSelected ? (selectedIds.length > 1 ? '批量确认删除' : '确认删除') : (selectedIds.length > 1 ? '批量删除' : '删除') }}</button>
          </template>
        </div>
        <button v-if="canEditCurrentView && selectedIds.length > 1" type="button" class="pdm-secondary-action" :disabled="pending || hasSelectedDraftRows || hasSelectedCopy" :title="hasSelectedCopy ? '复制的物料请直接编辑表格中的可修改字段' : hasSelectedDraftRows ? '新增行请直接编辑表格字段' : ''" @click="withUnlockedSelection(openBatchEditor)">批量编辑</button>
        <template v-if="isSourceView"><button v-if="editable" type="button" class="pdm-secondary-action" :disabled="pending" title="查看全部删除记录并按权限恢复，包含未发布物料和历次发布前已删除的物料" @click="recycleBinOpen = true">回收站 {{ recycleBinRows.length }}</button></template>
        <span v-if="canSelectSpareParts && sparePartMessage" role="status">{{ sparePartMessage }}</span>
        <template v-if="!isSourceView">
          <div class="pdm-bom-operation-menu"><MoreActions><button v-if="activeReleasePackages.length" type="button" class="pdm-secondary-action" @click="openReleaseDrawer(activeReleasePackages[0]?.id)">处理审批 {{ activeReleasePackages.length }}</button><template v-if="canEditCurrentView"><button v-if="supportsMaterialCodes" type="button" class="pdm-secondary-action pdm-bom-material-code-toolbar-action" :disabled="pending || materialCodeApplying || selectedStandardItemsNeedingMaterialCode.length === 0" :title="selectedStandardItemsNeedingMaterialCode.length ? '为没有料号、或料号不存在于料品主档的行申请正式料号' : '请先选择需要申请料号的行（没有料号或料号不存在于料品主档）'" @click="withUnlockedSelection(() => applyForMaterialCodes([...new Set(selectedStandardItemsNeedingMaterialCode.flatMap(operationItemIds))]))">申请料号</button>
          <button v-if="hasRetainableSelection" type="button" class="pdm-secondary-action" :disabled="pending || !canRetainSelected" :title="!canRetainSelected ? '仅支持同时保留人工待确认或待确认删除的物料' : ''" @click="withUnlockedSelection(retainSelected)">{{ selectedIds.length > 1 ? '批量确认保留' : '确认保留' }}</button>
          <button type="button" class="pdm-secondary-action pdm-bom-no-publish-action" :disabled="pending || !(canSetNoPublish || canRestorePublish)" :title="mixedPublishConfirmation ? '所选条目确认状态不同，请分别选择后操作' : selectedPublishConfirmed ? '恢复参与后续发布' : '仅确认本次工作修改无需发布；新修改后重新提示'" @click="withUnlockedSelection(() => setSelectedReleaseExclusion(!selectedPublishConfirmed))">{{ selectedPublishConfirmed ? '恢复发布' : '暂不发布' }}</button>
          <button v-if="canRestoreLegacyExclusion" type="button" class="pdm-secondary-action" :disabled="pending" @click="withUnlockedSelection(restoreLegacyExclusion)">恢复旧的不发布设置</button>
          <button v-if="hasSelectedKitRows" type="button" class="pdm-secondary-action is-danger" :disabled="pending" @click="removeSelectedKitReferences">移除套件</button>
          <button v-if="kind === 'Standard' || kind === 'NonStandard'" type="button" class="pdm-secondary-action" :disabled="pending || !canRestoreSourceSelected" :title="selectedIds.length > 0 && !canRestoreSourceSelected ? '仅支持恢复有图档来源的标准件或非标件' : '恢复最新图档源属性，保留汇总数量、分类与排序'" @click="withUnlockedSelection(restoreSelectedFromSource)" aria-label="恢复至源">恢复至源</button></template><button v-if="editable" type="button" class="pdm-secondary-action" :disabled="pending" title="查看全部删除记录并按权限恢复，包含未发布物料和历次发布前已删除的物料" @click="recycleBinOpen = true">回收站 {{ recycleBinRows.length }}</button><button v-if="canSelectSpareParts" type="button" class="pdm-secondary-action" :disabled="pending || addingSpareParts || !selectedRows.length || hasSelectedDraftRows" title="已保存的零件无需发布即可加入备件" @click="addSelectedSpareParts">加入备件</button><HistoricalBomDetails v-if="projectId && token && canOperateCurrentView && hasBomOperation('import')" :token="token" :project-id="projectId" :disabled="pending || hasStagedEdits" @updated="refreshCurrentBom" /><button v-if="canOperateCurrentView && hasBomOperation('import')" type="button" class="pdm-secondary-action" @click="selectImport" title="导入XLSX">导入</button><button type="button" class="pdm-secondary-action" v-if="canExportKind(kind)" @click="exportBom(kind)" :disabled="pending" title="汇总导出 Excel">导出</button>
<button v-if="canEditCurrentView && supportsMaterialCodes" type="button" class="pdm-secondary-action pdm-bom-inventory-action" :disabled="pending || !token || !projectId || !rows.length" title="扫描当前子项目完整BOM的库存相似型号，不受筛选和分页影响" @click="openInventoryRecommendations()">库存推荐</button>
<button v-if="canEditCurrentView" type="button" class="pdm-secondary-action" :disabled="pending || u9BomReading || !selectedRows.length" @click="withUnlockedSelection(previewU9BomDifferences)">{{ u9BomReading ? '读取U9…' : '按U9校正' }}</button></MoreActions></div>
        <button v-if="kind === 'NonStandard' && canManageEntryOptions" type="button" class="pdm-secondary-action" :disabled="pending" @click="openEntryOptions">属性候选项</button>
        <span v-if="stagedReleaseConflict" class="pdm-bom-unsaved-count" role="status" :title="stagedConflictMessage">锁定行修改已保留</span>
        <span v-if="hasStagedEdits" class="pdm-bom-unsaved-count" role="status" aria-live="polite">未保存 {{ stagedEditCount }} 条物料</span>
        <button v-if="canEditCurrentView && hasStagedEdits" type="button" class="pdm-secondary-action pdm-bom-discard-action" :disabled="pending" @click="discardStagedEdits">撤销修改</button></template>
        <template v-if="usesMergedBomStatus() && comparisonFilter !== 'Removed'">
          <select v-model="exceptionFilter" class="pdm-bom-exception-filter" aria-label="筛选异常类型">
            <option value="">异常类型</option>
            <option value="*">全部异常 ({{ exceptionIndex.byRow.size }})</option>
            <option v-for="[type, count] in exceptionOptions" :key="type" :value="type">{{ type }} ({{ count }})</option>
          </select>
        </template>
        <label v-if="isSourceView" class="pdm-bom-pending-filter"><input v-model="showPendingOnly" type="checkbox" aria-label="仅显示待处理"><span>仅显示待处理</span></label>
        <span v-if="selectedIds.length" class="pdm-bom-selection-summary" role="status" aria-live="polite">已选择 {{ selectedIds.length }} 项</span>
        <div v-if="!isSourceView && (usesMergedBomStatus() || canEditCurrentView || canManageReleaseAction('create'))" class="pdm-bom-publish-actions">
          <select v-if="canEditCurrentView" :value="autoSaveMinutes" aria-label="BOM 自动保存间隔" :disabled="pending"
            @change="changeAutoSaveMinutes">
            <option v-for="minutes in autoSaveIntervals" :key="minutes" :value="minutes">{{ minutes ? `自动保存 ${minutes} 分钟` : '关闭自动保存' }}</option>
          </select>
          <button v-if="canEditCurrentView" type="button" class="pdm-primary-action pdm-bom-save-action" :disabled="pending" @click="saveCurrentBom">{{ pending ? '保存中…' : '保存BOM' }}</button>
          <button v-if="usesMergedBomStatus() && !selectedVersion && !hasHistoryForKind(kind)" type="button" class="pdm-secondary-action pdm-bom-set-action"
            :disabled="pending || setPending" @click="openSetSheet">{{ canManageReleaseAction('create') ? '按套发布' : '按套设置' }}</button>
          <button v-if="canManageReleaseAction('create') || canStartOutsidePurchase" type="button" class="pdm-primary-action"
            :title="canManageReleaseAction('create') ? '按物料发布' : '打开发布'" data-pdm-primary
            @click="withUnlockedSelection(() => openReleaseDrawer())">发布</button>
        </div>
      </div>
      <div v-show="!releaseComparisonActive" class="pdm-bom-filters pdm-toolbar__group" role="search" aria-label="筛选BOM物料">
        <SearchField><input v-model.trim="searchQuery" type="search" aria-label="搜索BOM物料" placeholder="搜索名称、编码或型号"></SearchField>
        <select v-if="isSourceView && independentAssemblies.length > 1" v-model="assemblyScope" aria-label="装配体统计范围">
          <option value="">项目汇总</option>
          <option v-for="assembly in independentAssemblies" :key="assembly.documentId" :value="assembly.documentId">{{ assembly.drawingNumber || assembly.fileName }}</option>
        </select>
        <select v-model="kindFilter" aria-label="筛选物料分类">
          <option value="All">全部分类</option>
          <template v-if="mechanicalVisible && kind !== 'Electrical'">
            <option v-for="(label, category) in mechanicalCategoryLabels" :key="category" :value="category">{{ label }}</option>
            <optgroup label="归类状态"><option value="Unclassified">待分类</option></optgroup>
          </template>
          <option v-if="electricalVisible && (kind === 'Electrical' || isWearPartView)" value="Electrical">电气件</option>
        </select>
        <select v-model="brandFilter" aria-label="筛选品牌"><option value="">全部品牌</option><option v-for="brand in brandOptions" :key="brand" :value="brand">{{ brand }}</option></select>
        <select v-model="materialFilter" aria-label="筛选材质"><option value="">全部材质</option><option v-for="material in materialOptions" :key="material" :value="material">{{ material }}</option></select>
        <button type="button" class="pdm-secondary-action" :disabled="!filtersActive" @click="clearFilters">清空筛选</button>
        <button v-if="!isSourceView && !isWearPartView" type="button" class="pdm-secondary-action" :disabled="pending" @click="refreshCurrentBom">刷新</button>
        <button v-if="configurableBomView()" type="button" class="pdm-secondary-action pdm-bom-column-settings-action"
          @click="bomColumnSettings.openDraft(); bomColumnSettingsOpen = true">列设置</button>
      </div>
      <div v-if="!isSourceView && !isWearPartView" class="pdm-bom-version-picker pdm-toolbar__group">
        <button v-if="releaseComparisonActive" type="button" class="pdm-secondary-action" @click="closeReleaseComparison">关闭对比</button>
        <ElPopover v-else v-model:visible="releasePickerOpen" trigger="click" placement="bottom-end" :width="440" :persistent="true" popper-class="pdm-bom-release-picker-popover">
          <template #reference><button type="button" class="pdm-secondary-action pdm-bom-release-picker-trigger" aria-label="选择发布包" aria-haspopup="dialog" :aria-expanded="releasePickerOpen">发布对比{{ selectedComparisonIds.length ? `（${selectedComparisonIds.length}）` : '' }} ▾</button></template>
          <div class="pdm-bom-release-picker-content" :role="releasePickerOpen ? 'dialog' : undefined" aria-label="选择发布包">
            <header><strong>选择发布包</strong><div class="pdm-bom-release-picker-actions"><button type="button" class="pdm-primary-action pdm-bom-start-release-comparison" :disabled="!selectedComparisonIds.length" @click="applyComparisonChoices">对比</button><span>已选 {{ selectedComparisonIds.length }} 项</span></div></header>
            <div class="pdm-bom-release-picker-options">
              <label v-for="item in comparisonPickerOptions" :key="item.id"><input v-model="selectedComparisonIds" type="checkbox" :aria-label="'对比 ' + (item.packageNumber || item.label)" :value="item.id"><span><strong>{{ item.label }}</strong><small>{{ item.packageNumber || '历史正式版本' }} · {{ item.releasedAt ? item.releasedAt.slice(0, 10) : '日期未记录' }}<template v-if="snapshotScopeLabel(item)"> · {{ snapshotScopeLabel(item) }}</template></small></span></label>
              <span v-if="!comparisonPickerOptions.length">暂无已发布的BOM版本或发布包</span>
            </div>
<button type="button" class="pdm-secondary-action" :disabled="!comparisonBaseline && !releaseComparisonActive" @click="comparisonOpen = !comparisonOpen; releasePickerOpen = false">{{ comparisonOpen ? '收起差异' : '对比最新发布版' }}</button>
        <details class="pdm-bom-single-version-in-picker"><summary>单版查看</summary>
        <label>
          <select v-model="selectedVersionId" aria-label="选择BOM版本" @change="selectSingleVersion">
            <option value="current">当前工作区{{ activeDraftVersion ? ` · ${displayVersionLabel(activeDraftVersion.label)} 工作中 · ${formatBomVersionDate(activeDraftVersion)}` : ' · 修改后创建下一工作版' }}</option>
            <option v-for="version in categoryVersions" :key="version.id" :value="version.id">{{ displayVersionLabel(version.label) }} · {{ versionStateLabel(version.state) }} · {{ formatBomVersionDate(version) }}</option>
          </select>
        </label>
        </details>
<span v-if="selectedVersion" class="pdm-bom-version-state" :class="`is-${selectedVersion.state.toLocaleLowerCase()}`">{{ versionStateLabel(selectedVersion.state) }} · 只读 · 冻结需求 {{ selectedVersion.wholeSetMultiplier ?? 1 }} 套</span>
        <span v-if="selectedVersion?.state === 'Released'" class="pdm-muted">2D／3D按此BOM的发布版本取用</span>
          </div>
        </ElPopover>
      </div>
    </div>
    <BomReleaseComparison v-if="releaseComparisonActive" :key="String(projectId) + ':' + kind" :snapshots="appliedComparisonSnapshots" />
    <div v-if="comparisonFilter === 'Removed' && !isSourceView && !releaseComparisonActive" class="pdm-bom-removal-scopes" role="group" aria-label="移除记录范围">
      <button type="button" class="pdm-secondary-action" :aria-pressed="removedScope === 'Current'" @click="removedScope = 'Current'">本轮移除 {{ comparison.removed.length }}</button>
      <button type="button" class="pdm-secondary-action" :aria-pressed="removedScope === 'History'" @click="removedScope = 'History'">历史已移除 {{ removalHistory.length }}</button>
      <span>{{ removedScope === 'History' ? '按历次发布记录只读展示；移除前总量包含当时的整套倍率，同一物料再次移除分别记录。' : '与当前发布基线对比；发布完成后，可在历史已移除中继续查看。' }}</span>
    </div>
    <span v-if="lockStatusUnavailable" role="status">暂未获取发布锁定状态，请刷新。保存时系统会重新校验。</span>
    <div v-show="!releaseComparisonActive" ref="bomViewport" class="pdm-table-scroll" :inert="automaticSavePending" @wheel.passive="stopComponentBomAutoScroll" @pointerdown="stopComponentBomAutoScroll" @keydown="stopComponentBomAutoScroll" @contextmenu="rowWindow.revealAll" @selectstart="rowWindow.onTextSelection" @focusin="rowWindow.rememberFocus" @focusout="rowWindow.forgetFocus">
      <table v-if="comparisonFilter === 'Removed' && !isSourceView" class="pdm-edit-table pdm-bom-removed-table pdm-fit-columns" :aria-label="removedScope === 'History' ? '历史已移除物料' : '本轮已移除物料'">
        <thead><tr><th>序号</th><th>物料编码</th><th>物料名称</th><th>型号</th><th>品牌</th><th>{{ removedScope === 'History' ? '移除前总量' : '基线数量' }}</th><th>单位</th><th>对比基线</th><th v-if="removedScope === 'History'">移除发布单</th><th v-if="removedScope === 'History'">移除时间</th></tr></thead>
        <tbody>
          <tr v-for="{ row, structureKey } in pagedRows" :key="structureKey">
            <td>{{ row.sequence }}</td><td :title="row.drawingNumber">{{ displayValue(row.drawingNumber) }}</td><td :title="masterFieldTitle(row, 'name')">{{ displayValue(row.name) }}</td>
            <td :title="masterFieldTitle(row, 'specification')">{{ displayValue(row.specification) }}</td><td>{{ displayValue(row.brand) }}</td><td>{{ formatQuantity(row.quantity) }}</td>
            <td>{{ u9UnitName(row.unit) }}</td><td>{{ removedScope === 'History' ? removalHistoryByKey.get(structureKey)?.baselineLabel : comparisonBaseline?.label ?? '—' }}</td>
            <td v-if="removedScope === 'History'">{{ removalHistoryByKey.get(structureKey)?.packageNumber || '历史正式版本（未关联发布单）' }}</td>
            <td v-if="removedScope === 'History'">{{ formatDeletedAt(removalHistoryByKey.get(structureKey)?.releasedAt) }}</td>
          </tr>
          <tr v-if="!pagedRows.length"><td :colspan="removedScope === 'History' ? 10 : 8" class="pdm-empty-info">{{ removedScope === 'History' ? (removalHistory.length ? '没有符合当前筛选条件的历史已移除物料。' : '暂无已发布的移除记录；未发布的删除记录请到回收站查看。') : comparison.removed.length ? '没有符合当前筛选条件的已移除物料。' : `与${comparisonBaseline?.label ?? '发布基线'}相比，当前没有本轮已移除物料；已发布的移除记录请切换到历史已移除，其他删除记录请到回收站查看。` }}</td></tr>
        </tbody>
      </table>
      <table v-else ref="bomTable" :key="bomColumnLayout.schema" class="pdm-edit-table pdm-bom-table pdm-fit-columns"
          :data-pdm-column-minimums="bomColumnLayout.minimums" :data-pdm-min-width="bomColumnLayout.minimum" :style="{ minWidth: bomColumnLayout.minimum + 'px !important' }" :class="{ 'is-current-bom': selectedVersionId === 'current', 'is-category-bom-table': kind === 'Standard' || kind === 'NonStandard' || kind === 'Electrical' }" :data-pdm-compact-columns="Object.values(bomLeadingColumns).join(',')">
        <colgroup>
          <col class="is-select" :style="bomColumnWidth('select')"><col class="is-row-actions" data-pdm-fixed-width="80" :style="bomColumnWidth('actions')"><col class="is-sequence" :style="bomColumnWidth('sequence')"><col v-for="column in displayedBomColumns" :key="column.key" :class="bomColumnClasses[column.key]" :style="bomColumnWidth(column.key)">
        </colgroup>
          <thead><tr><th><input type="checkbox" :aria-label="isSourceView ? '选择全部源数据物料' : '选择当前分类全部物料'" :checked="allRowsSelected" :disabled="!canSelectCurrentView || selectableIds.length === 0" @change="toggleAllRows"></th><th aria-label="行排序与插入操作"></th><th>序号</th><template v-for="column in displayedBomColumns" :key="column.key"><th v-if="column.key === 'kind'">物料分类</th><th v-else-if="column.key === 'wearPart'" aria-label="易损件" title="易损件，在正式BOM中明确选择是或否；图档来源行保存后会生成属性写回任务">易损</th><th v-else-if="column.key === 'impact'">关键</th><th v-else-if="column.key === 'unit'">单位</th><th v-else-if="column.key === 'drawingNumber'">物料编码</th><th v-else-if="column.key === 'name'">物料名称</th><th v-else-if="column.key === 'parentDrawingNumber'">上级物料编码</th><th v-else-if="column.key === 'specification'">型号</th><th v-else-if="column.key === 'revision'">发布版本</th><th v-else-if="column.key === 'remark'">备注信息</th><th v-else-if="column.key === 'brand'">品牌</th><th v-else-if="column.key === 'material'">材质</th><th v-else-if="column.key === 'surfaceTreatment'">表面处理</th><th v-else-if="column.key === 'heatTreatment'">热处理</th><th v-else-if="column.key === 'weight'">重量</th><th v-else-if="column.key === 'quantity'">{{ isSourceView ? '源数量' : column.label }}</th><th v-else-if="column.quantityField" title="按当前分类内相同料号及单位汇总，未取号物料按实例统计">{{ column.label }}</th><th v-else-if="column.key === 'quantityReference'" :title="isWearPartView ? '易损件统计视图不参与发布' : isSourceView ? '已发布冻结基线总量、当前 BOM 单套合计和源数据合计。悬停在数值上可查看详情。' : '绿色表示已全部发布，黄色表示仍有待发布数量，红色表示单套总量与源数据不一致。悬停在数值上可查看明细。'">{{ isWearPartView ? '发布状态' : isSourceView ? '发布  总/源' : column.label }}</th><th v-else-if="column.key === 'attachments'">图纸附件</th><th v-else-if="column.key === 'drawing'" class="pdm-bom-drawing-audit-header" :title="shouldShowDrawingApprovalStatus ? '非标件 BOM 首次正式或增补发布前显示图纸审批状态，发布后显示 2D/3D 图纸。' : undefined">{{ shouldShowDrawingApprovalStatus ? '图纸审批' : '图纸' }}</th><th v-else-if="column.key === 'issue'" class="pdm-bom-reconciliation-header">{{ isWearPartView ? '数据来源' : usesMergedBomStatus() ? '状态' : '信息' }}</th><th v-else-if="column.key === 'dataStatus'">资料状态</th></template></tr></thead>
        <tbody @keydown.esc="hideFieldTooltip">
          <template v-for="({ row, index, depth, hasChildren, expanded, structureKey, kitGroup, relationGroup, childCount }, pageIndex) in pagedRows" :key="kitGroup || relationGroup || row._configurationChild ? structureKey : (row.id && flatPageKeys.keys.get(row.id)) || row.id || row._clientKey">
          <tr v-if="windowSummaryPage && componentBomHighlight !== structureKey && (kitGroup || relationGroup || windowFlatPage && row.id) && !rowWindow.visible(pageIndex, kitGroup || relationGroup ? structureKey : index)"
              :data-row-index="kitGroup || relationGroup ? undefined : index" :data-bom-group-key="kitGroup || relationGroup ? structureKey : undefined"
              :data-group-row-index="kitGroup || relationGroup ? groupActionIndex(row) : undefined" :data-configuration="row._configurationName"
              class="pdm-bom-deferred-row" :class="{ 'pdm-bom-kit-group is-group-parent': kitGroup || relationGroup, 'pdm-bom-relation-group': relationGroup }">
            <td :colspan="3 + displayedBomColumns.length" tabindex="0" @focus="rowWindow.focusPlaceholder">
              <span v-if="isBomColumnVisible('drawingNumber')">{{ row.drawingNumber }}</span>
              <span v-if="isBomColumnVisible('name')">{{ row.name }}</span>
            </td>
          </tr>
          <tr v-else-if="kitGroup || relationGroup" :data-configuration="row._configurationName" :data-group-row-index="groupActionIndex(row)" :data-bom-group-key="structureKey" class="pdm-bom-kit-group is-group-parent" :class="{ 'pdm-bom-relation-group': relationGroup, 'is-row-dragging': draggedRowIndexes.includes(groupActionIndex(row)), 'is-drag-over-before': dragOverGroupKey===structureKey && dragOverPosition==='before', 'is-drag-over-after': dragOverGroupKey===structureKey && dragOverPosition==='after' }" @click="clickBomGroupRow($event, hasChildren, structureKey)">
            <td><input v-if="!row._configurationOutside && canSelectCurrentView" type="checkbox" :aria-label="kitGroup?'选择套件 '+row.drawingNumber:'选择配置主料 '+row.drawingNumber" :disabled="!canSelectConfiguration(row)" :title="row.engineeringKitReferenceId?'选择整套套件及其全部子料；套件内的配套主料同步选中':'选择该主物料，包含此主物料的全部组合；单独删除组合请将该组合数量改为0'" :checked="canSelectConfiguration(row) && configurationSelectionKeys(row).every(id=>selectedIds.includes(id))" @click.stop @change="changeConfigurationSelection(row,$event)"></td>
            <td><div v-if="canEditRow(row) && !row._configurationOutside && groupActionIndex(row)>=0" class="pdm-bom-row-actions" @click.stop>
              <span class="pdm-bom-row-drag-handle" :class="{ 'is-disabled': pending }" role="button" tabindex="0" :aria-label="'拖动'+(kitGroup?'套件 ':'关联配置 ')+row.drawingNumber+' '+row._configurationName" title="拖动整组排序，主料、子料及配件一起移动；同一主料共用的组合一同排序" @pointerdown="startRowPointerDrag(groupActionIndex(row),$event,row)">⠿</span>
              <button type="button" class="pdm-bom-row-action pdm-bom-insert-button" :aria-label="'在'+(kitGroup?'套件 ':'关联配置 ')+row.drawingNumber+' '+row._configurationName+'后插入物料'" title="在整组后插入独立物料" :disabled="pending || !hasBomOperation('create')" @click="addRow(groupActionIndex(row))">+</button>
            </div></td><td></td>
            <template v-for="column in displayedBomColumns" :key="column.key">
            <BomQuantityReferenceCell v-if="column.key === 'quantityReference' && !kitGroup && !row._configurationOutside && !isWearPartView"
              :reference="quantityReference(row)" />
            <td v-else v-bind="!kitGroup && !row._configurationOutside && row.id ? fieldErrorAttributes(row, column.key) : undefined" :class="{ 'pdm-bom-standard-files-cell': column.key === 'attachments' }" :title="groupParentValue(row, column.key, !!kitGroup, childCount ?? 0)">
              <span v-if="column.key === 'name' && rowLock(row)" class="pdm-bom-release-lock" :title="releaseLockHint(rowLock(row))">审批中</span>
              <div v-if="column.key === 'drawingNumber'" class="pdm-bom-code-content is-grouped"
                :class="{ 'is-relation-pending': relationGroup && row._configurationPending }">
                <span class="pdm-bom-structure-indent" :style="{ '--pdm-bom-depth': depth }">
                  <BomStructureToggle v-if="relationGroup && !kitGroup && !(hasChildren && hasStagedEdits) && relationTarget(row)"
                    :expanded="expanded" aria-haspopup="dialog"
                    :disabled="pending || relationApplying || relationLoading" :aria-label="`选择关联物料 ${row.drawingNumber}`"
                    :title="hasChildren ? '选择关联物料，点击行内空白处展开或收起明细' : '选择关联物料'"
                    @click.stop="openMaterialRelations(row)" />
                  <BomStructureToggle v-else :expanded="expanded" :disabled="!hasChildren"
                    :title="!hasChildren ? row._configurationOtherChildren ? '本页无配件明细，请在对应BOM分类查看配套' : row._configurationChildrenSeparate ? '子料已按各自配置另列' : '暂无已选配配件可展开' : (expanded?'收起':'展开')+' '+row.drawingNumber+' · '+row._configurationName+' · '+groupParentValue(row,'revision',!!kitGroup,childCount??0)"
                    :aria-label="`${expanded ? '折叠' : '展开'}${kitGroup ? '套件' : '配套'} ${row.drawingNumber}`"
                    @click.stop="toggleBomGroup(structureKey)" />
                </span>
                <span v-stocked-material.highlight="row.drawingNumber" class="pdm-bom-cell-value">{{ row.drawingNumber }}</span>
              </div>
              <span v-else-if="column.quantityField" class="pdm-bom-quantity" :title="kitGroup ? '套件按展开的实际物料统计' : quantityDetailsTitle(rowQuantities(row))">
                {{ kitGroup ? '—' : quantityValue(row, column.quantityField) }}
              </span>
              <input v-else-if="column.key === 'quantity' && configurationQuantityEditing?.key === structureKey" v-quantity="kitGroup || requiresWholeQuantity(row.unit)" v-model="configurationQuantityEditing.value" type="number" min="0" step="any" aria-label="配置汇总数量" @click.stop @blur="commitConfigurationQuantity" @keydown.enter.prevent="commitConfigurationQuantity" @keydown.esc.prevent="configurationQuantityEditing=null">
              <button v-else-if="column.key === 'quantity' && row._quantityMembers?.length && !row._configurationOutside && (canEditRow(row) && !row._configurationChild)" type="button" class="pdm-bom-cell-edit" :disabled="pending || !token || kitGroup && row.quantity <= 0 || !!row.relationMainBomItemId && !row.engineeringKitReferenceId" :title="row.relationMainBomItemId ? '数量由上级配套决定，请修改对应上级主料数量' : kitGroup ? '点击修改套数，核对子料和配件同步变化后确认保存' : row._configurationKitComponent ? '套件子料按整套联动，修改后整套数量须为整数' : '修改汇总数量并确认配件同步变化'" :aria-label="(kitGroup?'修改套件数量 ':'修改配置数量 ')+row.drawingNumber+' '+row._configurationName" @click.stop="configurationQuantityEditing={key:structureKey,value:row.quantity,row}">{{ groupParentValue(row,column.key,!!kitGroup,childCount??0) }}</button>
              <button v-else-if="column.key==='name' && !kitGroup && !row._configurationKitComponent && !row._configurationOutside && canEditRow(row)" type="button" v-stocked-material="row.drawingNumber" class="pdm-bom-cell-edit" :aria-label="'编辑配置主物料 '+row.drawingNumber" @click.stop="editConfigurationMain(row)">{{ groupParentValue(row,column.key,!!kitGroup,childCount??0) }}</button>
              <span v-else-if="(column.key === 'attachments' || column.key === 'drawing') && drawingsNotApplicable(row)">不适用</span>
              <button v-else-if="column.key === 'attachments' && !kitGroup && !row._configurationOutside && row.id" type="button" class="pdm-bom-files-link" :aria-label="`${row.drawingNumber} · 图纸附件`" :disabled="row._previewNew || !row.drawingNumber?.trim()" :title="standardFileTitle(row)" @click.stop="selectedFileRow = row">{{ standardFileLabel(row) }}</button>
              <span v-else v-stocked-material="column.key === 'name' || column.key === 'specification' ? row.drawingNumber : undefined" class="pdm-bom-cell-value" :title="masterFieldTitle(row, column.key)">{{ groupParentValue(row, column.key, !!kitGroup, childCount ?? 0) }}</span>
            </td>
            </template>
          </tr>
          <tr v-else :data-component-bom-current="componentBomHighlight === structureKey ? true : undefined" @click="clickBomGroupRow($event, hasChildren, structureKey)" :data-row-index="index" :title="comparisonRowTitle(row)" :class="{ 'is-group-parent': displayMode === 'Summary' && hasChildren, 'is-group-child': displayMode === 'Summary' && depth > 0, 'is-inspected': inspectionOpen && inspection === row, 'is-inserted-row': insertedRowKeys.has(rowSelectionKey(row) ?? ''), 'is-quick-entry': row._quickEntry, 'is-entry-pending': !row.id && !row._quickEntry && matchedDraftSignatures.get(row) !== materialCodeSignature(row), 'is-entry-matched': !row.id && matchedDraftSignatures.get(row) === materialCodeSignature(row), 'is-pending-removal': row.pendingRemoval, 'is-release-excluded': row.releaseExcluded, 'is-bom-unresolved': !row._quickEntry && (rowNeedsClassification(row) || row.manualUnmatched), 'is-data-exception': !row._quickEntry && dataStatusIssues(row).length > 0, 'is-reconciliation-issue': !row._quickEntry && shouldShowReconciliation(row), 'is-release-unchanged': comparisonRowStatus(row) === 'Released', 'is-release-added': comparisonRowStatus(row) === 'Added', 'is-release-version-updated': comparisonRowStatus(row) === 'VersionUpdated', 'is-release-property-updated': comparisonRowStatus(row) === 'PropertyUpdated', 'is-release-modified': comparisonRowStatus(row) === 'Modified', 'is-row-dragging': draggedRowIndex === index, 'is-drag-over-before': dragOverRowIndex === index && dragOverPosition === 'before', 'is-drag-over-after': dragOverRowIndex === index && dragOverPosition === 'after' }">
            <td><input v-if="!row._quickEntry && !row._configurationChild" type="checkbox" aria-label="选择物料" :checked="selectedIds.includes(rowSelectionKey(row) ?? '')" :disabled="!canSelectCurrentView || !rowSelectionKey(row)" @change="toggleRow(rowSelectionKey(row), $event)"></td>
            <td>
              <span v-if="isSourceView" class="pdm-bom-classification-indicator" :class="rowIsClassified(row) ? 'is-classified' : 'is-unclassified'" :aria-label="rowIsClassified(row) ? '已归类' : '未归类'" :title="rowIsClassified(row) ? '已归类' : '未归类'">{{ rowIsClassified(row) ? '✓' : '!' }}</span>
              <div v-else-if="(canEditRow(row) && !row._configurationChild) && !row._quickEntry" class="pdm-bom-row-actions">
                <span class="pdm-bom-row-drag-handle" :class="{ 'is-disabled': pending }" role="button" tabindex="0" :aria-label="`拖动第 ${index + 1} 行排序`" :title="displayMode === 'Structure' ? `按住拖动第 ${index + 1} 行，在当前层级内排序` : `按住拖动第 ${index + 1} 行`" @pointerdown="startRowPointerDrag(index, $event)">⠿</span>
                <button type="button" class="pdm-bom-row-action pdm-bom-insert-button" :aria-label="`在第 ${index + 1} 行下方插入物料`" :title="`在第 ${index + 1} 行下方插入物料`" :disabled="pending" @click="addRow(index)">+</button>
                <button v-if="!row.id" type="button" class="pdm-bom-row-action pdm-bom-delete-draft-button" :aria-label="`删除未保存的第 ${index + 1} 行`" :title="`删除未保存的第 ${index + 1} 行`" :disabled="pending" @click="removeDraftRow(index)">×</button>
              </div>
            </td>
            <td><button v-if="!row._quickEntry" type="button" class="pdm-inspect-link pdm-text-action pdm-bom-sequence-value" :aria-label="row._configurationChild ? `查看${row.drawingNumber}物料详情` : `查看第${index + 1}行物料详情`" @click="inspectBomRow(row)"><template v-if="row._configurationChild">—</template><span v-else class="pdm-bom-sequence-number">{{ index + 1 }}</span></button></td>
            <template v-for="column in displayedBomColumns" :key="column.key">
            <td v-if="validationColumns.has(column.key)" :data-bom-field="column.key"
              v-bind="fieldCellAttributes(row, column.key)"
              :class="{ 'pdm-bom-structure-code-cell': column.key === 'drawingNumber' && (displayMode === 'Structure' || depth > 0 || hasChildren), 'pdm-bom-model-cell': column.key === 'specification', 'pdm-bom-quantity-audit': column.key === 'quantity' }">
              <span v-if="column.key === 'name' && rowLock(row)" class="pdm-bom-release-lock" :title="releaseLockHint(rowLock(row))">审批中</span>
              <span v-if="copyCellLocked(row, column.key)" class="pdm-bom-cell-value"
                :title="copyCellValue(row, column.key) + ' · 复制件数量独立计算。如需更换已发布的材质或工艺，请重新复制原件。'">{{ copyCellValue(row, column.key) }}</span>
              <template v-else-if="column.key === 'kind'">
              <select v-if="isInlineEditing(row, 'kind')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑物料分类" autofocus @change="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
                <option v-if="row.pendingClassification" value="" disabled>请选择分类</option>
                <option v-for="(label, category) in mechanicalCategoryLabels" :key="category" :value="category" :title="mechanicalCategoryHints[category]">{{ label }}</option>
              </select>
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && kind !== 'Electrical' && canEditRow(row) && !row._configurationChild" type="button" class="pdm-bom-cell-edit pdm-bom-kind" :data-kind="rowKind(row)" :class="{ 'is-warning': row.pendingClassification }" title="点击编辑分类" aria-label="编辑物料分类" @click="beginInlineEdit(row, 'kind')">{{ rowKindLabel(row) }}</button>
              <span v-else class="pdm-bom-kind" :data-kind="rowKind(row)" :class="{ 'is-warning': rowNeedsClassification(row) }">{{ rowKindLabel(row) }}</span>
            </template>
              <template v-else-if="column.key === 'unit'"><span class="pdm-bom-cell-value">{{ u9UnitName(row.unit || '001') }}</span></template>
              <template v-else-if="column.key === 'drawingNumber'"><div class="pdm-bom-code-content" :class="{ 'is-grouped': displayMode === 'Structure' || depth > 0 || hasChildren || canSelectDraftRelations(row), 'is-draft-relation': canSelectDraftRelations(row) }">
              <span v-if="canSelectDraftRelations(row)" class="pdm-bom-structure-indent">
                <BomStructureToggle :expanded="false" aria-haspopup="dialog" :disabled="pending || relationApplying || relationLoading"
                  :aria-label="`选择关联物料 ${row.drawingNumber}`" title="保存 BOM 后为该物料选配"
                  @click.stop="saveBomAndOpenRelations(row)" />
              </span>
              <span v-else-if="displayMode === 'Structure' || depth > 0 || hasChildren" class="pdm-bom-structure-indent" :style="{ '--pdm-bom-depth': depth }">
                <BomStructureToggle v-if="hasChildren" :expanded="expanded"
                  :aria-label="`${expanded ? '折叠' : '展开'} ${row.drawingNumber || row.name}`"
                  @click="displayMode === 'Structure' ? toggleStructureRow(structureKey) : toggleBomGroup(structureKey)" />
                <span v-else class="pdm-bom-structure-spacer" aria-hidden="true"></span>
              </span>
              <input v-stocked-material.highlight="row.drawingNumber" v-if="isInlineEditing(row, 'drawingNumber')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑物料编码" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-else-if="supportsMaterialCodes && row.id && !materialCodeApplicationInProgress(row) && !row.drawingNumber.trim() && canEditRow(row) && materialResolution(row)?.status === 'Ambiguous'" type="button" class="pdm-material-code-action is-review" @click="openMaterialCandidates(row)">匹配到 {{ materialResolution(row)?.candidates.length }} 个，请选择</button>
              <template v-else-if="supportsMaterialCodes && row.id && materialCodeApplicationInProgress(row)">
                <span v-if="materialResolution(row)?.status === 'ApplicationApproved'" v-stocked-material.highlight="row.drawingNumber"
                  class="pdm-bom-cell-value pdm-bom-code-text" :title="row.drawingNumber">{{ displayValue(row.drawingNumber) }}</span>
                <button v-else-if="withdrawableMaterialCodeApplication(row)" type="button"
                  class="pdm-bom-code-request-action pdm-material-code-withdraw"
                  :aria-label="`撤回${row.name}的料号申请`" :disabled="pending || withdrawingMaterialCodeApplicationId !== null"
                  @click.stop="withdrawMaterialCodeRequest(row)">撤回</button>
              </template>
              <button v-else-if="supportsMaterialCodes && canEditRow(row) && row.id && !row.drawingNumber.trim()
                && ['NoMatch', 'CodeNotFound'].includes(materialResolution(row)?.status ?? '')"
                type="button" class="pdm-bom-code-request-action pdm-material-code-apply" aria-label="申请料号"
                :disabled="pending || materialCodeApplying" @click.stop="applyForMaterialCodes(operationItemIds(row))">申请</button>
              <span v-else-if="supportsMaterialCodes && row.id && !row.drawingNumber.trim() && materialCodeResolving" class="pdm-material-code-state">核对中…</span>
              <button v-stocked-material.highlight="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="row.drawingNumber || '点击编辑物料编码'" aria-label="编辑物料编码" @click="beginInlineEdit(row, 'drawingNumber')"><span class="pdm-bom-code-text">{{ displayValue(row.drawingNumber) }}</span></button>
              <input v-stocked-material.highlight="row.drawingNumber" v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.drawingNumber" required aria-label="物料编码" @blur="autofillDraftFromMaterialMaster(row, 'drawingNumber')" @keydown.enter="commitDraftMaterialLookup(row, 'drawingNumber', $event)">
              <span v-stocked-material.highlight="row.drawingNumber" v-else class="pdm-bom-cell-value" :title="row.drawingNumber">{{ displayValue(row.drawingNumber) }}</span>
            </div></template>
              <template v-else-if="column.key === 'name'">
              <input v-if="isInlineEditing(row, 'name')" v-stocked-material="row.drawingNumber" v-model="inlineValue" class="pdm-bom-inline-editor pdm-bom-name-input" aria-label="内联编辑物料名称" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit pdm-bom-name-value" :title="row.engineeringKitReferenceId ? `${row.engineeringKitCode} / V${String(row.engineeringKitVersionNumber).padStart(2, '0')} · ${row.engineeringKitComponentOptional ? '可选子料' : '必选子料'}` : masterFieldTitle(row, 'name', '点击编辑物料名称')" aria-label="编辑物料名称" @click="beginInlineEdit(row, 'name')"><span v-if="row.engineeringKitReferenceId" class="pdm-bom-kit-chip">{{ row.engineeringKitCode }}</span>{{ displayValue(row.name) }}</button>
              <input v-stocked-material="row.drawingNumber" v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.name" class="pdm-bom-name-input" required aria-label="物料名称" :title="masterFieldTitle(row, 'name')" @keydown.enter="commitDraftMaterialLookup(row, 'name', $event)">
              <span v-stocked-material="row.drawingNumber" v-else class="pdm-bom-cell-value pdm-bom-name-value" :title="masterFieldTitle(row, 'name')">{{ displayValue(row.name) }}</span>
            </template>
              <template v-else-if="column.key === 'specification'">
              <div v-if="inlineMaterialMatches.has(row.id ?? '')" class="pdm-bom-inline-match" role="status">
                <span v-if="inlineMaterialMatches.get(row.id ?? '')?.status === 'pending'">匹配中…</span>
                <template v-else>
                  <button type="button" @click="confirmInlineMaterialMatch(row)">{{ inlineMaterialMatches.get(row.id ?? '')?.status === 'duplicate' ? '确认料品' : '匹配失败，重试' }}</button>
                  <button v-if="inlineMaterialMatches.get(row.id ?? '')?.status === 'failed'" type="button" @click="inlineMaterialMatches.delete(row.id ?? '')">保留手工输入</button>
                </template>
              </div>
              <div v-else-if="canEditRow(row) && draftDuplicateField(row)" class="pdm-bom-inline-match" role="status">
                <button type="button" @click="confirmDraftMaterialMatch(row)">确认料品</button>
              </div>
              <div class="pdm-bom-model-value">
                <input v-if="isInlineEditing(row, 'specification')" v-stocked-material="row.drawingNumber" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑型号" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
                <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="masterFieldTitle(row, 'specification', '点击编辑型号')" aria-label="编辑型号" @click="beginInlineEdit(row, 'specification')">{{ displayValue(row.specification) }}</button>
                <input v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-stocked-material="row.drawingNumber" v-model.trim="row.specification" aria-label="型号" @blur="autofillDraftFromMaterialMaster(row, 'specification')" @keydown.enter="commitDraftMaterialLookup(row, 'specification', $event)">
                <span v-else v-stocked-material="row.drawingNumber" class="pdm-bom-cell-value" :title="masterFieldTitle(row, 'specification')">{{ displayValue(row.specification) }}</span>
                <button v-if="(canEditRow(row) && !row._configurationChild) && supportsMaterialCodes && inventoryRecommendationCount(row)" type="button" class="pdm-bom-inventory-count" :aria-label="`查看${row.drawingNumber || row.name}的库存候选`" @click="openInventoryRecommendations(row)">库存 {{ inventoryRecommendationCount(row) }}</button>
                <span v-if="hasDrawingNameModelMismatch(row) && !fieldIssues(row).has('specification')" class="pdm-bom-drawing-name-warning" aria-label="图纸名称与BOM型号不一致" :title="drawingNameMismatchTitle(row)">⚠</span>
              </div>
            </template>
              <template v-else-if="column.key === 'revision'">
              <span v-if="row._quickEntry" class="pdm-bom-cell-value" :title="drawingRevisionHint(row.revision, rowPublishedVersion(row))">{{ rowPublishedVersion(row) }}</span>
              <input v-else-if="!row.id && hasBomOperation('create') && !isSourceView && kind !== 'Standard' && kind !== 'Electrical'" v-model.trim="row.revision" required aria-label="版本">
              <span v-else class="pdm-bom-cell-value" :title="`${drawingRevisionHint(row.revision, rowPublishedVersion(row))}；存档版本：${row.revision}`">{{ rowPublishedVersion(row) }}</span>
            </template>
              <template v-else-if="column.key === 'remark'">
              <input v-if="isInlineEditing(row, 'remark')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑备注信息" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="row.remark || '点击编辑备注信息'" aria-label="编辑备注信息" @click="beginInlineEdit(row, 'remark')">{{ displayValue(row.remark) }}</button>
              <input v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.remark" aria-label="备注信息">
              <span v-else class="pdm-bom-cell-value" :title="row.remark">{{ displayValue(row.remark) }}</span>
            </template>
              <template v-else-if="column.key === 'brand'">
              <BomBrandEditor v-if="isInlineEditing(row, 'brand')" :value="String(inlineValue)" :token="token" @commit="value => commitInlineText(row, value)" @cancel="cancelInlineEdit" />
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && canEditRow(row) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :class="{ 'pdm-bom-brand-empty': !row.brand?.trim() }" :title="masterFieldTitle(row, 'brand', '点击编辑品牌')" aria-label="编辑品牌" @click="beginInlineEdit(row, 'brand')">{{ row.brand?.trim() || '填写' }}</button>
              <BomBrandEditor v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" :value="row.brand ?? ''" :token="token" persistent label="品牌" @update="value => row.brand = value" @commit="value => commitDraftBrand(row, value)" />
              <span v-else class="pdm-bom-cell-value" :title="masterFieldTitle(row, 'brand')">{{ displayValue(row.brand) }}</span>
            </template>
              <template v-else-if="column.key === 'material'">
              <input v-if="isInlineEditing(row, 'material')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑材质" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="row.material || '点击编辑材质'" aria-label="编辑材质" @click="beginInlineEdit(row, 'material')">{{ displayValue(row.material) }}</button>
              <BomBrandEditor v-else-if="kind === 'NonStandard' && canEditRow(row) && !row._configurationChild" :value="row.material ?? ''" :options="entryOptions?.material ?? []" :option-notes="materialNotes" persistent label="材质" @update="value => row.material = value" @commit="value => row.material = value.trim()" />
              <input v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.material" aria-label="材质">
              <span v-else class="pdm-bom-cell-value" :title="row.material">{{ displayValue(row.material) }}</span>
            </template>
              <template v-else-if="column.key === 'surfaceTreatment'">
              <input v-if="isInlineEditing(row, 'surfaceTreatment')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑表面处理" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="row.surfaceTreatment || '点击编辑表面处理'" aria-label="编辑表面处理" @click="beginInlineEdit(row, 'surfaceTreatment')">{{ displayValue(row.surfaceTreatment) }}</button>
              <BomBrandEditor v-else-if="kind === 'NonStandard' && canEditRow(row) && !row._configurationChild" :value="row.surfaceTreatment ?? ''" :options="treatmentOptions('surfaceTreatment', row.material)" persistent label="表面处理" @update="value => row.surfaceTreatment = value" @commit="value => row.surfaceTreatment = value.trim()" />
              <input v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.surfaceTreatment" aria-label="表面处理">
              <span v-else class="pdm-bom-cell-value" :title="row.surfaceTreatment">{{ displayValue(row.surfaceTreatment) }}</span>
            </template>
              <template v-else-if="column.key === 'heatTreatment'">
              <input v-if="isInlineEditing(row, 'heatTreatment')" v-model="inlineValue" class="pdm-bom-inline-editor" aria-label="内联编辑热处理" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-stocked-material="row.drawingNumber" v-else-if="row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="row.heatTreatment || '点击编辑热处理'" aria-label="编辑热处理" @click="beginInlineEdit(row, 'heatTreatment')">{{ displayValue(row.heatTreatment) }}</button>
              <BomBrandEditor v-else-if="kind === 'NonStandard' && canEditRow(row) && !row._configurationChild" :value="row.heatTreatment ?? ''" :options="treatmentOptions('heatTreatment', row.material)" persistent label="热处理" @update="value => row.heatTreatment = value" @commit="value => row.heatTreatment = value.trim()" />
              <input v-else-if="(canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.trim="row.heatTreatment" aria-label="热处理">
              <span v-else class="pdm-bom-cell-value" :title="row.heatTreatment">{{ displayValue(row.heatTreatment) }}</span>
            </template>
              <template v-else-if="column.key === 'weight'">
              <input v-if="!row.id && hasBomOperation('create') && !isSourceView" v-model.trim="row.weight" aria-label="重量">
              <span v-else class="pdm-bom-cell-value">{{ displayValue(row.weight) }}</span>
            </template>
              <template v-else-if="column.key === 'quantity'">
              <template v-if="row._quickEntry"></template>
              <input v-quantity="requiresWholeQuantity(row.unit)" v-if="isInlineEditing(row, 'quantity')" v-model.number="inlineValue" type="number" min="0.0001" step="any" class="pdm-bom-inline-editor pdm-bom-quantity-editor" aria-label="内联编辑数量" autofocus @blur="commitInlineEdit(row)" @keydown.enter.prevent="commitInlineEdit(row)" @keydown.esc.prevent="cancelInlineEdit">
              <button v-else-if="!row._quickEntry && row.id && (canEditRow(row) && !row._configurationChild) && !row._configurationChild" type="button" class="pdm-bom-cell-edit" :title="quantityTitle(row)" aria-label="编辑数量" @click="beginInlineEdit(row, 'quantity')">{{ quantityDisplay(row) }}</button>
              <input v-quantity="requiresWholeQuantity(row.unit)" v-else-if="!row._quickEntry && (canEditRow(row) && !row._configurationChild) && !isSourceView" v-model.number="row.quantity" type="number" min="0.0001" step="any" class="pdm-bom-quantity-editor" aria-label="数量">
              <span v-else-if="!row._quickEntry" class="pdm-bom-cell-value" :title="quantityTitle(row)">{{ quantityDisplay(row) }}</span>
            </template>
            </td>

            <td v-else-if="column.key === 'wearPart'" class="pdm-bom-wear-part-cell">
              <select v-if="canEditRow(row) && !row._configurationChild && !isMaterialCopy(row)" :aria-label="`选择${row.drawingNumber || row.name || '当前物料'}是否为易损件`" @change="setWearPart(row, $event)"><option value="false" :selected="row.isWearPart !== true">否</option><option value="true" :selected="row.isWearPart === true">是</option></select>
              <span v-else class="pdm-wear-part-state" :class="{ 'is-active': row.isWearPart }">{{ row.isWearPart ? '是' : '否' }}</span>
            </td>
            <td v-else-if="column.key === 'impact'" class="pdm-bom-impact-cell">
              <template v-if="!row._quickEntry">
                <select v-if="canEditRow(row) && !row._configurationChild && !isMaterialCopy(row)" :aria-label="`设置${row.drawingNumber || row.name || '当前物料'}影响阶段`" @change="setImpactStage(row, $event)"><option value="" :selected="!row.impactStage">—</option><option value="Assembly" :selected="row.impactStage === 'Assembly'">装配</option><option value="Commissioning" :selected="row.impactStage === 'Commissioning'">调试</option></select>
                <span v-else class="pdm-bom-cell-value">{{ impactStageLabel(row.impactStage) }}</span>
              </template>
            </td>

            <td v-else-if="column.key === 'parentDrawingNumber'">
              <input v-if="!row.id && hasBomOperation('create') && !isSourceView" v-model.trim="row.parentDrawingNumber" aria-label="上级物料编码" placeholder="">
              <span v-else class="pdm-bom-cell-value" :title="parentDrawingNumberDisplay(row)">{{ parentDrawingNumberDisplay(row) }}</span>
            </td>







            <td v-else-if="column.quantityField" class="pdm-bom-quantity" :title="row._quickEntry ? undefined : quantityDetailsTitle(rowQuantities(row))">
              {{ row._quickEntry ? '' : quantityValue(row, column.quantityField) }}
            </td>
            <BomQuantityReferenceCell v-else-if="column.key === 'quantityReference'" :reference="quantityReference(row)" :wear-part="isWearPartView" />
            <td v-else-if="column.key === 'attachments'" class="pdm-bom-standard-files-cell">
              <span v-if="drawingsNotApplicable(row)">不适用</span>
              <button v-else-if="!row._quickEntry && row.id" type="button" class="pdm-bom-files-link" :aria-label="`${row.drawingNumber} · 图纸附件`" :disabled="row._previewNew || !row.drawingNumber?.trim()" :title="standardFileTitle(row)" @click="selectedFileRow = row">{{ standardFileLabel(row) }}</button>
            </td>
            <td v-else-if="column.key === 'drawing'" class="pdm-bom-drawing-audit-cell">
              <span v-if="drawingsNotApplicable(row)">不适用</span>
              <div v-else-if="!row._quickEntry" class="pdm-bom-drawing-audit-content">
                <span v-if="kind === 'NonStandard' && !shouldShowDrawingApprovalStatus && selectedVersionId === 'current'" class="pdm-bom-drawing-review-status" :class="`is-${currentDrawingStatus(row).tone}`" :title="currentDrawingStatus(row).title">{{ currentDrawingStatus(row).label }}</span>
                <span v-if="shouldShowDrawingApprovalStatus" class="pdm-bom-drawing-review-status" :class="`is-${drawingApprovalStatus(row).tone}`" :title="drawingApprovalStatus(row).title">{{ drawingApprovalStatus(row).label }}</span>
                <div v-else class="pdm-bom-drawing-links">
                  <template v-for="slot in drawingSlots(row)" :key="slot.document?.id || slot.kind">
                    <button v-if="slot.document && slot.released && (slot.kind === '2D' || projectDownload)" type="button" class="pdm-bom-drawing-link" :aria-label="`${slot.kind === '2D' ? '预览' : '下载'}${slot.kind}图纸 ${slot.document.drawingNumber}`" :title="`${slot.kind === '2D' ? '预览' : '下载'}${slot.document.drawingNumber}的${slot.kind}发布图纸`" :disabled="downloadingDrawingIds.has(slot.document.id)" @click="downloadDrawing({ kind: slot.kind as '2D' | '3D', document: slot.document }, row)">{{ downloadingDrawingIds.has(slot.document.id) ? '…' : slot.kind }}</button>
                    <span v-else class="pdm-bom-drawing-link is-missing" :aria-label="`${slot.kind}图纸缺失`" :title="slot.title">{{ slot.kind }}</span>
                  </template>
                </div>
              </div>
            </td>
            <td v-else-if="column.key === 'issue'" class="pdm-bom-reconciliation-cell"
              :class="{ 'pdm-bom-info-with-original': !isWearPartView && inventoryReplacementNote(row) }">
              <span v-if="!isWearPartView && inventoryReplacementNote(row)" class="pdm-bom-inventory-original"
                :title="inventoryReplacementNote(row)">{{ inventoryReplacementNote(row) }}</span>
              <span v-if="row.engineeringKitCode" class="pdm-bom-kit-source" :title="`${row.engineeringKitCode} / V${String(row.engineeringKitVersionNumber ?? 1).padStart(2, '0')}`">{{ row.engineeringKitCode }}</span>
              <span v-if="isWearPartView" class="pdm-bom-cell-value" :title="historicalRestrictionMessage(row) || bomSourceLabel(row)">{{ historicalRestriction(row) || bomSourceLabel(row) }}</span>
              <span v-else-if="isMaterialCopy(row)" class="pdm-bom-cell-value" title="沿用原图尺寸，独立计量，同版可一起增补">复制件</span>
              <span v-else-if="row._quickEntry && usesMergedBomStatus()" class="pdm-bom-data-status">待录入</span>
              <div v-else-if="bomRowStatuses(row).length" class="pdm-bom-reconciliation" :title="bomRowStatuses(row)[0]!.description">
                <button v-if="!(row.manualUnmatched && (canEditRow(row) && !row._configurationChild))" type="button" class="pdm-bom-issue-button pdm-bom-source"
                  :title="bomRowStatuses(row)[0]!.description"
                  :class="bomRowStatuses(row)[0]!.tone"
                  :aria-label="'查看问题详情：' + bomRowStatuses(row)[0]!.label"
                  @click.stop="openIssueDetails(row)">{{ bomRowStatuses(row)[0]!.label }}</button>
                <div v-if="row.manualUnmatched && (canEditRow(row) && !row._configurationChild)" class="pdm-bom-reconciliation-actions">
                  <template v-if="row.reconciliationStatus === 'DuplicateSourcePending'">
                    <button v-if="hasBomOperation('delete')" type="button" class="is-retain" :disabled="pending" :aria-label="`合并人工BOM项到源数据 ${row.drawingNumber || row.name}`" @click="confirmManualMerge(row)">合并到源数据</button>
                    <button type="button" class="is-retain" :disabled="pending" :aria-label="`保留人工维护BOM项 ${row.drawingNumber || row.name}`" @click="confirmManualRetain(row)">保留人工维护</button>
                  </template>
                  <template v-else>
                    <button type="button" class="is-retain" :disabled="pending" :aria-label="`确认保留人工BOM项 ${row.drawingNumber || row.name}`" @click="confirmManualRetain(row)">保留</button>
                    <button v-if="hasBomOperation('delete')" type="button" class="is-delete" :disabled="pending" :aria-label="`确认删除人工BOM项 ${row.drawingNumber || row.name}`" @click="confirmManualDelete(row)">删除</button>
                  </template>
                </div>
              </div>
              <span v-else-if="!row._quickEntry && !row.engineeringKitCode && !inventoryReplacementNote(row) && !plannedOutsideStatuses(row).length" class="pdm-bom-cell-value">—</span>
              <button v-if="plannedOutsideStatuses(row)[0]" type="button" class="pdm-bom-issue-button pdm-bom-planned-outside"
                :title="plannedOutsideStatuses(row)[0]!.description" :aria-label="plannedOutsideStatuses(row)[0]!.label"
                @click.stop="openIssueDetails(row)">
                <span>计划外 · {{ plannedOutsideStatuses(row)[0]!.reason }}</span>
                <strong>{{ plannedOutsideStatuses(row)[0]!.quantityLabel }}</strong>
              </button>
            </td>
            <td v-else-if="column.key === 'dataStatus' && row._quickEntry" class="pdm-bom-data-status-cell"><span class="pdm-bom-data-status">待录入</span></td>
            <td v-else-if="column.key === 'dataStatus'" class="pdm-bom-data-status-cell" :class="dataStatusIssues(row).length ? 'is-incomplete' : row.releaseExcluded ? 'is-release-excluded' : 'is-complete'"><span class="pdm-bom-data-status" :class="dataStatusIssues(row).length ? 'is-incomplete' : row.releaseExcluded ? 'is-release-excluded' : 'is-complete'" :title="(isInventoryReplacement(row) ? '已确认库存替换；' : '') + (row.releaseConfirmation ? `本次无需发布：${row.releaseConfirmation.reason}；后续新修改会重新提示` : row.releaseExcluded ? `不发布：${row.releaseExclusionReason || '未记录原因'}` : dataStatusIssues(row).length ? `待完善：${dataStatusIssues(row).join('、')}` : '必填资料及料品主档校验均已通过')">{{ dataStatusLabel(row) }}</span></td>
          </template>
          </tr>
          </template>
          <tr v-if="isSourceView && !sourceDataLoaded"><td :colspan="3 + visibleBomColumnCount()" class="pdm-empty-info" role="status">正在读取图档源数据…</td></tr>
          <tr v-else-if="displayEntries.length === 0 && (!canShowQuickEntry || filtersActive)"><td :colspan="3 + visibleBomColumnCount()" class="pdm-empty-info">{{ rows.length ? '没有符合当前筛选条件的物料。' : isWearPartView ? '当前没有标记为易损件的物料。' : isSourceView ? '当前没有图档源数据。' : '当前BOM为空，系统自动按无此类物料处理；可新增物料或导入标准XLSX。' }}</td></tr>
        </tbody>
      </table>
    </div>
    <div v-if="displayEntries.length && !releaseComparisonActive" class="pdm-bom-pagination" aria-label="BOM明细分页"><span>{{ comparisonFilter === 'Removed' ? `共 ${displayEntries.length} 条` : displayMode === 'Structure' ? `结构实例 ${rawSourceRows.length} 条 · 当前层级 ${displayEntries.length} 条` : `共 ${filteredRows.length} 条` }}</span><select v-model.number="bomPageSize" aria-label="BOM明细每页条数"><option :value="30">30条/页</option><option :value="50">50条/页</option><option :value="100">100条/页</option><option :value="200">200条/页</option></select><button type="button" class="pdm-secondary-action" aria-label="BOM明细上一页" :disabled="bomPage <= 1" @click="bomPage -= 1">‹</button><span>{{ bomPage }} / {{ bomPageCount }}</span><button type="button" class="pdm-secondary-action" aria-label="BOM明细下一页" :disabled="bomPage >= bomPageCount" @click="bomPage += 1">›</button></div>

    <BomFieldIssueTooltip ref="fieldTooltip" :key="kind + ':' + bomPage" />
    <Transition name="pdm-drawer" appear><div v-if="issueDetailRow" class="pdm-dialog-backdrop pdm-bom-issue-backdrop" @click.self="closeIssueDetails">
      <RawDrawerPanel class="pdm-bom-issue-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-bom-issue-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title">
          <div><h3 id="pdm-bom-issue-title">{{ detailPlannedOutside.length ? 'BOM状态详情' : '问题详情' }}</h3><p>{{ issueDetailRow.drawingNumber || issueDetailRow.name || '当前物料' }}</p></div>

        </div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭问题详情" @click="closeIssueDetails">×</button></header></template>
        <div class="pdm-bom-issue-body">
          <div v-for="status in detailPlannedOutside" :key="status.description" class="pdm-bom-issue-summary">
            <p>{{ status.description }}</p>
          </div>
          <div v-for="section in comparisonSections" :key="section.basis" class="pdm-bom-issue-matrix"
            role="table" :aria-label="section.label + '与当前 BOM 对比'">
            <div role="row" class="pdm-bom-issue-columns">
              <span role="columnheader">字段</span>
              <span role="columnheader" class="pdm-bom-issue-basis">{{ section.label }}</span>
              <span role="columnheader">当前 BOM</span>
            </div>
            <div v-for="item in section.rows" :key="item.field" class="pdm-bom-issue-comparison" role="row">
              <strong role="rowheader">{{ item.field }}</strong>
              <div role="cell" :aria-label="item.sourceLabel + '：' + item.source">{{ item.source }}</div>
              <div role="cell" :aria-label="item.currentLabel + '：' + item.current">{{ item.parts.prefix }}<mark v-if="item.parts.change">{{ item.parts.change }}</mark>{{ item.parts.suffix }}</div>
            </div>
          </div>
          <div v-for="status in detailStatuses" :key="status.label + status.description" class="pdm-bom-issue-summary">
            <span :class="status.tone">{{ status.label }}</span>
            <p v-if="status.description !== status.label">{{ status.description }}</p>
          </div>
          <p v-if="issueNameFromMaster" class="pdm-bom-issue-notice">选择「填入主档信息」时，物料名称将更新为料品主档中的「{{ issueNameFromMaster }}」。</p>
          <p v-if="mismatchFields(issueDetailRow).length && !detailComparisons.length" class="pdm-bom-issue-stale">当前值与图档源数据一致，该提示可能为历史记录；可重新执行“对比源数据”刷新。</p>
          <div v-if="!usesMergedBomStatus() && !historicalRestriction(issueDetailRow)" class="pdm-bom-issue-notice">仅用于提醒，不限制保存、审批及后续操作。</div>
        </div>
        <PanelActions v-if="canUndoIssueMasterFill || issueSpecificationToFill || issueBrandToFill">
          <button v-if="canUndoIssueMasterFill" type="button" class="pdm-secondary-action" @click="undoIssueMasterFill">撤销填入</button>
          <template v-else>
            <button v-if="canFillOnlyBlanks" type="button" class="pdm-secondary-action" @click="fillIssueMasterInformation(true)">只填空白</button>
            <button type="button" class="pdm-primary-action" data-pdm-primary @click="fillIssueMasterInformation()">填入主档信息</button>
          </template>
        </PanelActions>
      </RawDrawerPanel>
    </div></Transition>

    <BomFilesDialog v-if="selectedFileRow && token && projectId" :key="`${projectId}:${selectedVersionId}:${selectedFileRow.id}`" :project-id="projectId" :row="selectedFileRow" :bom-version-id="selectedVersionId === 'current' ? undefined : selectedVersionId" :token="token" :can-edit="!!editable" @close="selectedFileRow = null" @changed="bomFilesChanged" />
    <el-dialog v-model="drawingPreviewOpen" :title="drawingPreviewTitle" width="90vw" top="5vh" append-to-body destroy-on-close @closed="clearDrawingPreview">
      <div style="margin-bottom:12px"><a v-if="drawingPreviewUrl && projectDownload" :href="drawingPreviewUrl" :download="drawingPreviewFileName" class="el-button el-button--primary">下载 PDF</a></div>
      <PdfDrawingViewer v-if="drawingPreviewOpen && drawingPreviewUrl" :url="drawingPreviewUrl" />
    </el-dialog>
    <el-dialog v-model="entryOptionsOpen" title="非标件BOM属性候选项" width="min(850px, calc(100vw - 32px))" append-to-body destroy-on-close :close-on-click-modal="false">
      <BomEntryOptionsEditor v-if="entryOptionsOpen && entryOptions" :options="entryOptions" :saving="entryOptionsSaving" :error="entryOptionsError" @save="saveEntryOptions" />
      <template #footer>
        <button type="button" class="pdm-secondary-action" :disabled="entryOptionsSaving" @click="entryOptionsOpen = false">取消</button>
        <button type="submit" form="bom-entry-options-form" data-pdm-primary :disabled="entryOptionsSaving">{{ entryOptionsSaving ? '保存中…' : '保存' }}</button>
      </template>
    </el-dialog>
    <el-dialog v-model="bomColumnSettingsOpen" title="BOM列设置" width="520px" append-to-body>
      <p class="pdm-bom-column-settings-note">可按账号和BOM类型选择显示列并调整顺序，保存后在不同客户端自动恢复。非标件、易损件默认显示热处理，标准件、电气件默认隐藏。<template v-if="usesMergedBomStatus()">数量明细默认隐藏，可单独勾选。悬停在「{{ quantityReferenceLabel }}」数值上也可查看。</template></p>
      <ColumnSettingsList v-model:visible="draftVisible" v-model:order="draftOrder" :columns="availableBomColumns()" />
      <template #footer>
        <el-button @click="resetBomColumns">恢复默认</el-button>
        <el-button @click="bomColumnSettingsOpen = false">取消</el-button>
        <el-button type="primary" @click="saveBomColumns">保存</el-button>
      </template>
    </el-dialog>

    <el-drawer v-model="relationDialogOpen" class="pdm-material-relation-drawer" title="BOM 关联物料核对" size="min(1360px, 96vw)" :close-on-click-modal="!pending" destroy-on-close>
      <div v-if="relationLoading" class="pdm-empty-info pdm-material-relation-loading">正在核对关联配置与 BOM…</div>
      <div v-else class="pdm-material-relation-workspace">
        <section class="pdm-material-relation-pane" aria-label="主物料明细">
          <header><strong>主物料明细</strong><label><input v-model="pendingRelationsOnly" type="checkbox">只看待处理 {{ unresolvedRelations.length }} / {{ relationMainRows.length }}</label></header>
          <p v-for="issue in relationCompleteness?.integrityIssues" :key="issue" role="alert">{{ issue }}</p>
          <div class="pdm-material-relation-table-wrap">
            <table class="pdm-edit-table pdm-material-relation-main-table">
              <thead><tr><th><input type="checkbox" aria-label="全选关联主料" title="仅勾选与右侧当前主料关联配置和候选物料完全一致的主料" :checked="allCompatibleRelationMainsSelected" :disabled="relationApplying || !compatibleRelationMainIds.length" @change="selectedRelationBatchIds = ($event.target as HTMLInputElement).checked ? [...compatibleRelationMainIds] : []"></th><th>物料编码</th><th>物料名称</th><th>型号</th><th>数量</th><th>状态</th></tr></thead>
              <tbody>
                <tr v-for="main in visibleRelationMains" :key="main.id" :class="{ 'is-selected': main.id === selectedRelationMainId }" tabindex="0" @click="!relationApplying && (selectedRelationMainId = main.id ?? '')" @keydown.enter="!relationApplying && (selectedRelationMainId = main.id ?? '')">
                  <td><input type="checkbox" :value="main.id" :checked="selectedRelationBatchIds.includes(main.id!)" :disabled="relationApplying || !canBatchSelectRelationMain(main.id!)" :title="canBatchSelectRelationMain(main.id!) ? '保存时自动应用当前选配' : '关联配置或候选物料不同，不能同时勾选'" :aria-label="`勾选主料 ${main.drawingNumber} 第${main.sequence}行`" @click.stop @change="toggleRelationBatchMain(main.id!, ($event.target as HTMLInputElement).checked)"></td><td :title="main.drawingNumber" v-stocked-material.highlight="main.drawingNumber">{{ main.drawingNumber || '—' }}</td><td :title="main.name" v-stocked-material="main.drawingNumber">{{ main.name || '—' }}</td><td :title="main.specification">{{ main.specification || '—' }}</td><td>{{ main.quantity }} {{ u9UnitName(main.unit) }}</td><td><span class="pdm-material-relation-status" :class="`is-${relationMainStatus(main.id ?? '')}`">{{ relationMainStatus(main.id ?? '') }}</span></td>
                </tr>
                <tr v-if="!relationMainRows.length"><td colspan="6" class="pdm-empty-info">当前 BOM 没有已发布关联配置的主物料。</td></tr>
              </tbody>
            </table>
          </div>
        </section>
        <section class="pdm-material-relation-pane" aria-label="关联物料明细">
          <header><strong>关联物料明细</strong><span v-if="selectedRelationMainCheck">配置 V{{ selectedRelationMainCheck.revisionVersion }}</span></header>
          <div class="pdm-toolbar pdm-relation-toolbar">
            <div v-if="selectedRelationAllocation && selectedRelationMainCheck && !selectedRelationMainCheck.isArchived" class="pdm-relation-toolbar__combinations">
              <button type="button" class="pdm-secondary-action" :disabled="relationApplying || allocationsFor(selectedRelationMainId).length === 1" @click="unifyRelationAllocations">统一选配</button>
              <button type="button" class="pdm-secondary-action" :disabled="relationApplying" @click="addRelationAllocation()">拆分组合</button>
              <button type="button" class="pdm-secondary-action" :disabled="relationApplying" @click="addRelationAllocation(true)">复制组合</button>
              <button type="button" class="pdm-secondary-action" :disabled="relationApplying || allocationsFor(selectedRelationMainId).length === 1" @click="removeRelationAllocation">删除组合</button>
            </div>
            <div class="pdm-relation-toolbar__actions">
              <button type="button" class="pdm-secondary-action" :disabled="relationApplying || relationLoading || !unresolvedRelations.length || !!selectedRelationBatchIds.length" @click="applySelectedRelations(true)">保存并下一项</button>
              <button type="button" class="pdm-secondary-action" @click="relationDialogOpen = false">关闭</button>
              <button type="button" class="pdm-primary-action" :disabled="relationApplying || relationLoading || !currentRelationChecks.length" @click="applySelectedRelations()">{{ relationApplying ? '正在保存…' : '保存结果' }}</button>
            </div>
          </div>
          <div v-if="!selectedRelationMainRow" class="pdm-material-relation-empty"><strong>请选择主物料</strong><span>选中左侧主物料后，这里显示对应的关联物料。</span></div>
          <div v-else-if="!selectedRelationMainCheck" class="pdm-material-relation-empty"><strong>暂无关联物料配置</strong><span>该主物料尚未发布关联配置。</span></div>
          <div v-else-if="selectedRelationMainCheck.isArchived" class="pdm-material-relation-groups">
            <p>此关联配置已停用。已有选配保留，并继续按原版本校验。</p>
            <section v-for="group in selectedRelationMainCheck.groups" :key="group.groupId" class="pdm-material-relation-group">
              <strong>{{ group.groupName }} · {{ group.isRequired ? '必配' : '可选' }}</strong>
                <span v-if="relationNoAccessory(selectedRelationMainId,group.groupId)">{{ relationNoAccessoryReason(selectedRelationMainId,group.groupId) || '无需配套' }}</span>
              <p>{{ group.options.filter(option => group.selectedOptionIds.includes(option.id)).map(option => option.materialName).join('、') || group.status }}</p>
            </section>
          </div>
          <div v-else :key="selectedRelationMainCheck.mainBomItemId" class="pdm-material-relation-groups">
            <div class="pdm-relation-allocation-editor" v-if="selectedRelationAllocation && selectedRelationMainCheck">
              <nav class="pdm-tabs relation-review-tabs" aria-label="主料配置组合">
                <button v-for="allocation in allocationsFor(selectedRelationMainId)" :key="allocation.id" type="button"
                  :class="{ 'is-active': allocation.id === selectedRelationAllocation.id }"
                  :aria-pressed="allocation.id === selectedRelationAllocation.id"
                  :title="reviewedAllocationIds.has(allocation.id) ? '已完成选配' : '待核对'"
                  @click="selectedRelationAllocations[selectedRelationMainId] = allocation.id" :disabled="relationApplying">
                  {{ allocation.name }} · {{ allocation.quantity }}
                  <i class="pdm-tab-update-dot" :class="{ 'is-reviewed': reviewedAllocationIds.has(allocation.id) }" aria-hidden="true" />
                </button>
              </nav>
              <div class="pdm-toolbar"><label>组合名称<input v-model.trim="selectedRelationAllocation.name" maxlength="80" aria-label="组合名称" :disabled="relationApplying"></label><label>分配数量<input v-quantity="relationRequiresWhole(selectedRelationMainId)" v-model.number="selectedRelationAllocation.quantity" type="number" min="0.0001" step="any" aria-label="组合分配数量" :disabled="relationApplying"></label><span :class="{ 'pdm-relation-allocation-warning': !allocationTotalValid(selectedRelationMainId) }">已分配 {{ formatQuantity(allocationsFor(selectedRelationMainId).reduce((sum, item) => sum + item.quantity, 0)) }} / 主料 {{ selectedRelationMainCheck.mainQuantity }}；配件按当前组合数量计算</span></div>
            </div>
            <nav v-if="selectedRelationMainCheck.groups.length > 1" class="pdm-tabs relation-review-tabs relation-group-tabs" aria-label="关联物料分组">
              <button v-for="item in selectedRelationMainCheck.groups" :key="item.groupId" type="button"
                :class="{ 'is-active': visibleRelationGroups[0]?.groupId === item.groupId }"
                :aria-pressed="visibleRelationGroups[0]?.groupId === item.groupId"
                :title="relationGroupStatus(selectedRelationMainId, item)"
                @click="relationGroupId = item.groupId">
                {{ item.groupName }}
                <i class="pdm-tab-update-dot" :class="{ 'is-reviewed': relationGroupReviewed(selectedRelationMainId, item) }" aria-hidden="true" />
              </button>
            </nav>
            <section v-for="group in visibleRelationGroups" :key="group.groupId" class="pdm-material-relation-group" :class="{ 'is-incomplete': !relationGroupReviewed(selectedRelationMainCheck.mainBomItemId, group) }">
              <div class="pdm-material-relation-group-title"><div><strong>{{ group.groupName }}</strong></div><div class="pdm-material-relation-group-actions"><div class="pdm-material-relation-no-accessory"><button type="button" class="pdm-secondary-action pdm-material-relation-group-button pdm-material-relation-review-button" :disabled="relationApplying || !relationNoAccessory(selectedRelationMainCheck.mainBomItemId, group.groupId)" @click="reopenRelationGroup(selectedRelationMainCheck.mainBomItemId, group.groupId)">重新核对</button></div><button type="button" class="pdm-material-relation-none-button pdm-material-relation-group-button" :disabled="relationApplying || relationNoAccessory(selectedRelationMainCheck.mainBomItemId, group.groupId)" @click="confirmRelationNoAccessory(selectedRelationMainCheck.mainBomItemId, group.groupId)">无需配套</button><button type="button" class="pdm-secondary-action pdm-material-relation-group-button" :disabled="relationApplying || !relationChoice(selectedRelationMainCheck.mainBomItemId, group.groupId).length" @click="updateRelationChoice(selectedRelationMainCheck.mainBomItemId, group.groupId, [])">清除选择</button></div></div>
              <p v-if="relationNoAccessory(selectedRelationMainCheck.mainBomItemId, group.groupId)" class="pdm-inline-info">
                已确认无需配套 · {{ relationNoAccessoryReason(selectedRelationMainCheck.mainBomItemId, group.groupId) || '可选组' }}
              </p>
              <div class="pdm-material-relation-option-list">
                <table class="pdm-edit-table" aria-label="关联物料候选列表">
                  <thead><tr><th>选择</th><th>名称</th><th>型号</th><th>品牌</th><th>选型建议</th><th>数量</th></tr></thead>
                  <tbody>
                    <tr v-for="option in group.options" :key="option.id" :class="{ 'is-selected': relationChoice(selectedRelationMainCheck.mainBomItemId, group.groupId).includes(option.id), 'is-preferred': option.isDefault }" @click="toggleRelationOption(selectedRelationMainCheck.mainBomItemId, group, option.id)">
                      <td><input :type="isSingleRelationGroup(group) ? 'radio' : 'checkbox'" :name="`relation-${selectedRelationMainCheck.mainBomItemId}-${group.groupId}`" :disabled="relationApplying" :checked="relationChoice(selectedRelationMainCheck.mainBomItemId, group.groupId).includes(option.id)" :aria-label="`选择关联物料 ${option.materialCode}`" @click.stop @change="toggleRelationOption(selectedRelationMainCheck.mainBomItemId, group, option.id)"></td>
                      <td v-stocked-material="option.materialCode" :title="option.materialName"><span v-if="option.isDefault" class="pdm-material-relation-preferred">优先</span>{{ option.materialName || '—' }}<small>{{ option.materialCode }}</small></td><td :title="option.specification || ''">{{ option.specification || '—' }}</td><td :title="option.brand || ''">{{ option.brand || '—' }}</td><td :title="option.selectionAdvice || ''">{{ option.selectionAdvice || '—' }}</td><td :title="relationQuantityText(group, option.id, selectedRelationAllocation?.quantity ?? selectedRelationMainCheck.mainQuantity)">{{ relationQuantityText(group, option.id, selectedRelationAllocation?.quantity ?? selectedRelationMainCheck.mainQuantity) }}</td>
                    </tr>
                  </tbody>
                </table>
              </div>
            </section>
          </div>
        </section>
      </div>
      <template #footer><span class="pdm-material-relation-help-text">当前 BOM 共 {{ relationMainRows.length }} 条已配置主物料；未处理项可保存BOM；选择配件或确认无需配套并保存核对结果后才能发布</span></template>
    </el-drawer>

    <BomInventoryRecommendations v-if="inventoryRecommendationsOpen && (kind === 'Standard' || kind === 'Electrical')"
      :token="token" :username="username" :kind="kind" :items="inventoryRecommendationRows" :initial-key="inventoryRecommendationInitialKey"
      @close="inventoryRecommendationsOpen = false" @replace="applyInventoryRecommendation" @scanned="storeInventoryRecommendationCounts" />

    <Transition name="pdm-drawer" appear><div v-if="materialReferenceOpen" class="pdm-dialog-backdrop" @click.self="materialReferenceOpen = false">
      <RawDrawerPanel class="pdm-bom-batch-dialog pdm-material-reference-dialog pdm-kit-reference-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-material-reference-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><div><h3 id="pdm-material-reference-title">{{ materialReferenceMode === 'kit' ? '确认添加套件' : '引用物料' }}</h3><p>{{ materialReferenceMode === 'material' ? (materialReferenceReason || '搜索料号、名称、型号或品牌。仅显示与当前 BOM 分类一致的已批准料品。') : '请核对已发布套件、套数及子料明细，确认后再加入当前BOM。' }}</p></div></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭物料引用" @click="materialReferenceOpen = false">×</button></header></template>
        <div class="pdm-reference-kind-switch pdm-tabs" aria-label="选择引用类型"><button type="button" class="pdm-secondary-action" :class="{ 'is-active': materialReferenceMode === 'material' }" @click="switchToMaterialReference">普通料品</button><button type="button" class="pdm-secondary-action" :class="{ 'is-active': materialReferenceMode === 'kit' }" @click="openKitReference">UKIT套件</button></div>
        <template v-if="materialReferenceMode === 'material'">
          <div class="pdm-material-reference-search"><input v-model.trim="materialReferenceBrandInput" list="pdm-material-reference-brands" aria-label="筛选引用料品品牌" placeholder="输入或选择品牌" @keydown.enter.prevent="searchMaterialReferences"><datalist id="pdm-material-reference-brands"><option v-for="brand in materialReferenceBrandOptions" :key="brand" :value="brand" /></datalist><SearchField><input v-model.trim="materialReferenceQuery" type="search" aria-label="搜索料品主档" maxlength="128" placeholder="料号/名称/型号/品牌" @keydown.enter.prevent="searchMaterialReferences"><template #action><button type="button" class="pdm-primary-action" :disabled="materialReferenceLoading" @click="searchMaterialReferences">{{ materialReferenceLoading ? '查询中…' : '查询' }}</button></template></SearchField></div>
          <p v-if="materialReferenceError" role="alert">{{ materialReferenceError }}</p>
          <div class="pdm-material-reference-table pdm-table-scroll" :aria-busy="materialReferenceLoading"><table class="pdm-edit-table"><thead><tr><th>物料编码</th><th>名称</th><th>分类</th><th>引用次数</th><th>规格</th><th>品牌</th><th>单位</th><th>材质 / 表面处理</th><th>备注</th><th>同步</th><th>操作</th></tr></thead><tbody><tr v-for="materialItem in materialReferenceResults" :key="materialItem.id"><td v-stocked-material.highlight="materialItem.materialCode">{{ materialItem.materialCode }}</td><td v-stocked-material="materialItem.materialCode">{{ materialItem.name }}</td><td>{{ materialItem.categoryCode }}</td><td>{{ materialItem.referenceCount ?? 0 }}</td><td>{{ materialItem.specification || '—' }}</td><td>{{ materialItem.brand || '—' }}</td><td>{{ u9UnitName(materialItem.unitCode) }}</td><td>{{ materialItem.material || '—' }} / {{ materialItem.surfaceTreatment || '—' }}</td><td>{{ materialItem.remark || '—' }}</td><td>{{ materialItem.syncStatus === 'Succeeded' ? '已同步' : '待同步' }}</td><td><button type="button" class="pdm-secondary-action" :disabled="materialReferenceLoading" :title="referenceDifference(materialItem)" @click="applyMaterialReference(materialItem)">引用</button></td></tr><tr v-if="!materialReferenceLoading && !materialReferenceError && materialReferenceResults.length === 0"><td colspan="11" class="pdm-empty-info">没有符合条件的已批准料品。</td></tr></tbody></table></div>
          <div v-if="materialReferenceTotal > 0" class="pdm-material-reference-pagination"><span>共 {{ materialReferenceTotal }} 条</span><select v-model.number="materialReferencePageSize" aria-label="料品引用每页条数" :disabled="materialReferenceLoading" @change="loadMaterialReferencePage(1)"><option :value="20">20条/页</option><option :value="50">50条/页</option><option :value="100">100条/页</option></select><button type="button" class="pdm-secondary-action" aria-label="料品引用上一页" :disabled="materialReferenceLoading || materialReferencePage <= 1" @click="loadMaterialReferencePage(materialReferencePage - 1)">‹</button><span>{{ materialReferencePage }} / {{ materialReferencePageCount }}</span><button type="button" class="pdm-secondary-action" aria-label="料品引用下一页" :disabled="materialReferenceLoading || materialReferencePage >= materialReferencePageCount" @click="loadMaterialReferencePage(materialReferencePage + 1)">›</button></div>
        </template>
        <template v-else>
          <div class="pdm-material-reference-search"><SearchField><input v-model.trim="kitReferenceQuery" type="search" aria-label="搜索套件" placeholder="搜索套件编码、型号或名称"></SearchField><label class="pdm-kit-quantity">套件数量<input v-quantity="true" v-model.number="kitReferenceQuantity" type="number" min="0.0001" step="any" aria-label="套件数量"></label></div>
          <div class="pdm-kit-reference-body"><div class="pdm-kit-reference-list pdm-table-scroll"><table class="pdm-edit-table"><thead><tr><th>套件编码</th><th>型号</th><th>名称</th><th>版本</th><th>物料数量</th></tr></thead><tbody><tr v-for="kitItem in filteredKitReferenceItems" :key="kitItem.id" :class="{ 'is-selected': selectedKitId === kitItem.id }" @click="selectEngineeringKit(kitItem.id)"><td><strong>{{ kitItem.code }}</strong></td><td :title="kitItem.model">{{ kitItem.model || '—' }}</td><td>{{ kitItem.name }}</td><td>V{{ String(kitItem.revisions.find(item => item.id === kitItem.currentReleasedRevisionId)?.versionNumber).padStart(2, '0') }}</td><td>{{ kitItem.revisions.find(item => item.id === kitItem.currentReleasedRevisionId)?.components.length ?? 0 }}</td></tr><tr v-if="!kitReferenceLoading && !filteredKitReferenceItems.length"><td colspan="5" class="pdm-empty-info">暂无已发布套件。</td></tr></tbody></table></div><div class="pdm-kit-component-options"><h4>{{ selectedEngineeringKit ? `${selectedEngineeringKit.code} · ${selectedEngineeringKit.name}` : '请选择套件' }}</h4><p v-if="selectedEngineeringKit">型号：{{ selectedEngineeringKit.model || '—' }}</p><p v-if="selectedEngineeringKitRevision">版本 V{{ String(selectedEngineeringKitRevision.versionNumber).padStart(2, '0') }} · 本次 {{ kitReferenceQuantity }} 套 · 展开 {{ selectedEngineeringKitRevision.components.length }} 项</p><div v-if="selectedEngineeringKitRevision" class="pdm-kit-preview-table pdm-table-scroll"><table class="pdm-edit-table" aria-label="套件展开明细"><thead><tr><th>物料编码</th><th>名称</th><th>型号</th><th>品牌</th><th>单位</th><th>每套数量</th><th>本次数量</th></tr></thead><tbody><tr v-for="component in selectedEngineeringKitRevision.components" :key="component.id"><td>{{ component.materialCode }}</td><td>{{ component.materialName }}</td><td>{{ component.specification || '—' }}</td><td>{{ component.brand || '—' }}</td><td>{{ u9UnitName(component.unit) }}</td><td>{{ formatQuantity(component.quantity) }}</td><td>{{ formatQuantity(component.quantity * kitReferenceQuantity) }}</td></tr></tbody></table></div></div></div>
          <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="materialReferenceOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="kitReferenceApplying || !selectedEngineeringKitRevision || kitReferenceQuantity <= 0" @click="applyEngineeringKit">{{ kitReferenceApplying ? '添加中…' : '确认添加到BOM' }}</button></footer></PanelActions>
        </template>
      </RawDrawerPanel>
    </div></Transition>



    <Teleport to="body">
      <Transition name="pdm-drawer" appear><div v-if="configurationQuantityConfirmation" class="pdm-dialog-backdrop" @click.self="finishConfigurationQuantityConfirmation(false)">
        <RawDrawerPanel class="pdm-bom-batch-dialog pdm-configuration-quantity-dialog" role="dialog" aria-modal="true" aria-label="确认主料与配件同步修改">
          <template #header><header><h3>确认主料与配件同步修改</h3><p>{{ configurationQuantityConfirmation.name }}：{{ configurationQuantityConfirmation.before }} → {{ configurationQuantityConfirmation.after }}</p><p>配件将按已选用量规则同步重算，固定数量保持原规则。涉及套件时，整套和相关子料也会同步调整。数量为0的配置及其配件将移除。确认后更新待保存数据；已发布快照保持不变，工作修改需重新发布。</p></header></template>
          <table class="pdm-edit-table"><thead><tr><th>物料编码</th><th>物料名称</th><th>单位</th><th>已存数量</th><th>目标数量</th></tr></thead><tbody><tr v-for="(change,index) in configurationQuantityConfirmation.changes" :key="change.bomItemId || change.materialCode+'-'+index"><td>{{ change.materialCode }}</td><td>{{ change.materialName }}</td><td>{{ change.unit?u9UnitName(change.unit):'—' }}</td><td>{{ change.before }}</td><td>{{ change.after }}</td></tr><tr v-if="!configurationQuantityConfirmation.changes.length"><td colspan="5">目标数量与已存数据一致，没有额外配件数量变化。</td></tr></tbody></table>
          <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="finishConfigurationQuantityConfirmation(false)">取消</button><button type="button" class="pdm-primary-action" @click="finishConfigurationQuantityConfirmation(true)">{{ configurationQuantityConfirmation.after===0?'确认移除配置及配件':'确认同步修改' }}</button></footer></PanelActions>
        </RawDrawerPanel>
      </div></Transition>
    </Teleport>

    <Teleport to="body">
      <Transition name="pdm-drawer" appear><div v-if="duplicateMaterialChoiceOpen" class="pdm-dialog-backdrop" @click.self="closeDuplicateMaterialChoice()">
        <RawDrawerPanel class="pdm-bom-batch-dialog pdm-material-reference-dialog pdm-duplicate-material-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-duplicate-material-title">
          <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><div><h3 id="pdm-duplicate-material-title">重复料品，请确认选择</h3><p>{{ duplicateMaterialChoiceReason }}</p></div></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭重复料品确认" @click="closeDuplicateMaterialChoice()">×</button></header></template>
          <div class="pdm-material-reference-table pdm-table-scroll"><table class="pdm-edit-table"><thead><tr><th>物料编码</th><th>名称</th><th>分类</th><th>规格</th><th>品牌</th><th>备注</th><th></th></tr></thead><tbody><tr v-for="materialItem in duplicateMaterialChoiceCandidates" :key="materialItem.id"><td v-stocked-material.highlight="materialItem.materialCode">{{ materialItem.materialCode }}</td><td v-stocked-material="materialItem.materialCode">{{ materialItem.name }}</td><td>{{ materialItem.categoryCode }}</td><td>{{ materialItem.specification || '—' }}</td><td>{{ materialItem.brand || '—' }}</td><td>{{ materialItem.remark || '—' }}</td><td><button type="button" class="pdm-primary-action" @click="closeDuplicateMaterialChoice(materialItem)">确认选择</button></td></tr></tbody></table></div>
          <PanelActions><footer><span>本次选择仅用于当前操作，下次遇到重复料品仍会再次确认。</span><button type="button" class="pdm-secondary-action" @click="closeDuplicateMaterialChoice()">取消</button></footer></PanelActions>
        </RawDrawerPanel>
      </div></Transition>
    </Teleport>

    <Transition name="pdm-drawer" appear><div v-if="exportDialogOpen" class="pdm-dialog-backdrop pdm-export-dialog-backdrop" @click.self="exportDialogOpen = false">
      <RawDrawerPanel class="pdm-bom-batch-dialog pdm-export-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-export-dialog-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><h3 id="pdm-export-dialog-title">导出易损件BOM</h3></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭导出易损件BOM" @click="exportDialogOpen = false">×</button></header></template>
        <div class="pdm-wear-part-export-option">
          <label><input v-model="includeWearPartDrawings" type="checkbox">附带 2D PDF 图纸</label>
          <small>有已发布图纸时下载 ZIP，缺图原因见 Excel 的「图纸清单」。</small>
        </div>
        <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="exportDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending" @click="confirmWearPartExport">确认导出</button></footer></PanelActions>
      </RawDrawerPanel>
    </div></Transition>

    <Transition name="pdm-drawer" appear><div v-if="reclassifyPreviewOpen && reclassifyPreview" class="pdm-dialog-backdrop" @click.self="!reclassifyPending && (reclassifyPreviewOpen = false)">
      <RawDrawerPanel class="pdm-bom-batch-dialog pdm-bom-reclassify-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-bom-reclassify-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title">
          <div><h3 id="pdm-bom-reclassify-title">重新归类并同步源数据</h3><p>目标为{{ categoryLabel(reclassifyPreview.targetKind) }}BOM，共 {{ reclassifyPreview.itemCount }} 个结构实例，{{ reclassifyPreview.changedItemCount }} 项属性存在变化。</p></div>

        </div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭重新归类预览" :disabled="reclassifyPending" @click="reclassifyPreviewOpen = false">×</button></header></template>
        <div class="pdm-bom-reclassify-notice">{{ mechanicalCategoryHints[reclassifyPreview.targetKind] }}。执行后会同时更新分类及最新设计树中的单位、物料编码、名称、型号、备注、品牌、材质、表面处理、重量、数量和版本。正式 PLM/U9 料号保持不变。</div>
        <div class="pdm-table-scroll pdm-bom-reclassify-table">
          <table class="pdm-edit-table"><thead><tr><th>当前分类</th><th>目标分类</th><th>当前编码</th><th>源编码</th><th>结果编码</th><th>当前名称</th><th>源名称</th><th>变化属性</th></tr></thead><tbody>
            <tr v-for="item in reclassifyPreview.items" :key="item.itemId"><td>{{ categoryLabel(item.currentKind) }}</td><td>{{ categoryLabel(item.targetKind) }}</td><td>{{ item.currentDrawingNumber || '—' }}</td><td>{{ item.sourceDrawingNumber || '—' }}</td><td><strong>{{ item.resultDrawingNumber || '—' }}</strong><small v-if="item.officialMaterialCodeProtected" class="pdm-bom-code-protected">正式料号已保护</small></td><td>{{ item.currentName || '—' }}</td><td>{{ item.sourceName || '—' }}</td><td>{{ item.changedFields.length ? item.changedFields.join('、') : '仅分类确认' }}</td></tr>
          </tbody></table>
        </div>
        <PanelActions><footer><span>服务端会再次校验全部实例；任意一项失败时整批不写入。</span><button type="button" class="pdm-secondary-action" :disabled="reclassifyPending" @click="reclassifyPreviewOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="reclassifyPending" @click="confirmSourceReclassification">{{ reclassifyPending ? '处理中…' : '确认重新归类并同步' }}</button></footer></PanelActions>
      </RawDrawerPanel>
    </div></Transition>

    <Transition name="pdm-drawer" appear><div v-if="u9BomPreviewOpen" class="pdm-dialog-backdrop" @click.self="u9BomPreviewOpen = false">
      <RawDrawerPanel class="pdm-bom-batch-dialog pdm-u9-bom-dialog" role="dialog" aria-modal="true" aria-label="按U9校正BOM属性">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title"><h3>按U9校正BOM属性</h3></div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div></header></template>
        <p>勾选后以U9值修正当前BOM中同料号的关联实例，并保存工作版。已发布版本保留，U9属性不变。</p>
        <div style="max-height:55vh;overflow:auto"><table class="pdm-reconciliation-table"><thead><tr><th>选择</th><th>料号 / 实例数</th><th>属性</th><th>BOM当前值</th><th>U9值</th></tr></thead><tbody>
          <tr v-for="(item, index) in u9BomDifferences" :key="index"><td><input v-model="item.selected" type="checkbox" :aria-label="`${item.row.drawingNumber} ${item.label}`" /></td><td>{{ item.row.drawingNumber }} / {{ operationItemIds(item.row).length || 1 }}</td><td>{{ item.label }}</td><td>{{ item.before || '空' }}</td><td>{{ item.after || '空' }}</td></tr>
        </tbody></table></div>
        <PanelActions><footer><button type="button" class="pdm-secondary-action" @click="u9BomPreviewOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending || !u9BomDifferences.some(item => item.selected)" @click="confirmU9BomDifferences">确认保存</button></footer></PanelActions>
      </RawDrawerPanel>
    </div></Transition>
    <Transition name="pdm-drawer" appear><div v-if="batchOpen" class="pdm-dialog-backdrop" @click.self="batchOpen = false">
      <RawDrawerPanel class="pdm-bom-batch-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-bom-batch-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title">
          <div><h3 id="pdm-bom-batch-title">批量编辑BOM属性</h3><p>已选 {{ selectedIds.length }} 项；只有左侧复选框勾选的属性会被修改。</p></div>

        </div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭批量编辑" @click="batchOpen = false">×</button></header></template>
        <div class="pdm-bom-batch-body">
          <div class="pdm-bom-batch-fields">
            <div v-if="kind !== 'Electrical'" class="pdm-bom-batch-field"><input v-model="batchDraft.kindEnabled" type="checkbox" aria-label="修改物料分类"><span>物料分类</span><select v-model="batchDraft.targetKind" :disabled="!batchDraft.kindEnabled"><option v-for="(label, category) in mechanicalCategoryLabels" :key="category" :value="category" :title="mechanicalCategoryHints[category]">{{ label }}</option></select></div>
            <div v-if="kind === 'Standard' || kind === 'NonStandard'" class="pdm-bom-batch-field"><input v-model="batchDraft.wearPartEnabled" type="checkbox" aria-label="修改易损件"><span>易损件</span><select v-model="batchDraft.isWearPart" :disabled="!batchDraft.wearPartEnabled" aria-label="易损件批量值"><option :value="false">否</option><option :value="true">是</option></select></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.unitEnabled" type="checkbox" aria-label="修改单位"><span>单位</span><select v-model="batchDraft.unit" :disabled="!batchDraft.unitEnabled"><option v-for="unit in u9UnitOptions" :key="unit.code" :value="unit.code">{{ unit.name }}</option></select></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.drawingNumberEnabled" type="checkbox" aria-label="修改物料编码"><span>物料编码</span><input v-model.trim="batchDraft.drawingNumber" :disabled="!batchDraft.drawingNumberEnabled" placeholder="允许多行使用同一料号"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.nameEnabled" type="checkbox" aria-label="修改物料名称"><span>物料名称</span><input v-model.trim="batchDraft.name" :disabled="!batchDraft.nameEnabled" placeholder="必填"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.specificationEnabled" type="checkbox" aria-label="修改型号"><span>型号</span><input v-model.trim="batchDraft.specification" :disabled="!batchDraft.specificationEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.remarkEnabled" type="checkbox" aria-label="修改备注信息"><span>备注信息</span><input v-model.trim="batchDraft.remark" :disabled="!batchDraft.remarkEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.brandEnabled" type="checkbox" aria-label="修改品牌"><span>品牌</span><input v-model.trim="batchDraft.brand" :disabled="!batchDraft.brandEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.materialEnabled" type="checkbox" aria-label="修改材质"><span>材质</span><input v-model.trim="batchDraft.material" :disabled="!batchDraft.materialEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.surfaceTreatmentEnabled" type="checkbox" aria-label="修改表面处理"><span>表面处理</span><input v-model.trim="batchDraft.surfaceTreatment" :disabled="!batchDraft.surfaceTreatmentEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.weightEnabled" type="checkbox" aria-label="修改重量"><span>重量</span><input v-model.trim="batchDraft.weight" :disabled="!batchDraft.weightEnabled" placeholder="勾选后留空即清空"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.impactEnabled" type="checkbox" aria-label="修改影响"><span>影响</span><select v-model="batchDraft.impactStage" :disabled="!batchDraft.impactEnabled"><option value="">不设置</option><option value="Assembly">装配</option><option value="Commissioning">调试</option></select></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.quantityEnabled" type="checkbox" aria-label="修改数量"><span>数量</span><input v-quantity="selectedRows.some(row => requiresWholeQuantity(row.unit))" v-model.number="batchDraft.quantity" type="number" min="0.0001" step="any" :disabled="!batchDraft.quantityEnabled"></div>
            <div class="pdm-bom-batch-field"><input v-model="batchDraft.revisionEnabled" type="checkbox" aria-label="修改版本"><span>版本</span><input v-model.trim="batchDraft.revision" :disabled="!batchDraft.revisionEnabled" placeholder="必填"></div>
          </div>
          <section class="pdm-bom-batch-preview">
            <header><strong>修改范围</strong><span>{{ selectedRows.length }} 条物料 · {{ batchFieldCount }} 个属性</span></header>
            <table><thead><tr><th>物料编码</th><th>物料名称</th><th>当前分类</th></tr></thead><tbody><tr v-for="row in selectedRows" :key="row.id"><td v-stocked-material.highlight="row.drawingNumber">{{ row.drawingNumber }}</td><td v-stocked-material="row.drawingNumber">{{ row.name }}</td><td>{{ rowKindLabel(row) }}</td></tr></tbody></table>
          </section>
        </div>
        <p v-if="batchValidation" class="pdm-dialog-error">{{ batchValidation }}</p>
        <PanelActions><footer><span>服务端会先校验全部数据；任意一条失败时，本次修改全部取消。</span><button type="button" class="pdm-secondary-action" @click="batchOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending" @click="withUnlockedSelection(submitBatchUpdate)">确认批量修改</button></footer></PanelActions>
      </RawDrawerPanel>
    </div></Transition>

    <Transition name="pdm-drawer" appear><div v-if="recycleBinOpen" class="pdm-dialog-backdrop" @click.self="recycleBinOpen = false">
      <RawDrawerPanel class="pdm-bom-batch-dialog pdm-bom-recycle-dialog" role="dialog" aria-modal="true" aria-labelledby="pdm-bom-recycle-title">
        <template #header="{ setActionTarget }"><header><div class="pdm-panel-topbar"><div class="pdm-panel-topbar-title">
          <div><h3 id="pdm-bom-recycle-title">BOM回收站</h3><p>工作区删除项长期保留；恢复不会修改已发布BOM版本和制造基线。</p></div>

        </div><div class="pdm-panel-header-actions" :ref="setActionTarget"></div></div><button type="button" class="pdm-icon-button" aria-label="关闭BOM回收站" @click="recycleBinOpen = false">×</button></header></template>
        <div class="pdm-bom-recycle-summary">
          <span>共 {{ recycleBinRows.length }} 条</span>
          <span>有源 {{ recycleBinRows.filter(item => item.sourceDocumentId).length }} 条</span>
          <span>人工 {{ recycleBinRows.filter(item => !item.sourceDocumentId).length }} 条</span>
        </div>
        <div class="pdm-bom-recycle-table-wrap">
          <table class="pdm-bom-recycle-table">
            <thead><tr><th><input type="checkbox" aria-label="选择回收站全部物料" :checked="recycleBinAllSelected" @change="toggleRecycleBinAll"></th><th>来源</th><th>原分类</th><th>物料编码</th><th>名称</th><th>删除人</th><th>删除时间</th><th>删除原因</th></tr></thead>
            <tbody>
              <tr v-for="item in recycleBinRows" :key="item.id"><td><input type="checkbox" aria-label="选择回收站物料" :checked="!!item.id && recycleBinSelectedIds.includes(item.id)" @change="toggleRecycleBinRow(item.id, $event)"></td><td><span class="pdm-bom-recycle-source" :class="item.sourceDocumentId ? 'is-source' : 'is-manual'">{{ item.sourceDocumentId ? '有源' : '人工' }}</span></td><td>{{ categoryLabel(item.kind) }}</td><td :title="item.drawingNumber" v-stocked-material.highlight="item.drawingNumber">{{ item.drawingNumber }}</td><td :title="item.name" v-stocked-material="item.drawingNumber"><span v-if="rowLock(item)" class="pdm-bom-release-lock" :title="releaseLockHint(rowLock(item))">审批中</span>{{ item.name }}</td>
                <td><PersonName :name="displayUserName(item.deletedBy?.trim() || item.reconciliationUpdatedBy)" /></td>
                <td>{{ formatDeletedAt(item.deletedAt || item.reconciliationUpdatedAt) }}</td>
                <td :title="item.deleteReason || reconciliationDisplayNote(item)">{{ item.deleteReason || reconciliationDisplayNote(item) || '历史排除数据' }}</td>
              </tr>
              <tr v-if="recycleBinRows.length === 0"><td colspan="8" class="pdm-empty-info">回收站为空。</td></tr>
            </tbody>
          </table>
        </div>
        <PanelActions><footer class="pdm-bom-recycle-footer">
          <div class="pdm-bom-recycle-help">
            <span><strong>恢复后保持删除前的数据来源：</strong>有源数据仍关联原图档；人工添加数据仍保持人工。</span>
            <span>彻底删除仅适用于人工来源项，删除后无法恢复。</span>
          </div>
          <button type="button" class="pdm-secondary-action is-danger" :disabled="pending || recycleBinManualSelectedIds.length === 0" @click="permanentlyDeleteManualRecycleBin">彻底删除人工项（{{ recycleBinManualSelectedIds.length }}）</button>
          <button type="button" class="pdm-primary-action" :disabled="pending || recycleBinSelectedIds.length === 0" @click="restoreRecycleBin">恢复选中</button>
        </footer></PanelActions>
      </RawDrawerPanel>
    </div></Transition>

    <el-drawer v-model="reconciliationDrawerOpen" class="pdm-bom-reconciliation-drawer" title="机械BOM对账明细" size="min(1180px, 94vw)" :close-on-click-modal="!pending">
      <section class="pdm-reconciliation-workspace" aria-label="机械BOM对账预览">
        <div class="pdm-reconciliation-scope">
          <div><small>只读输入</small><strong>最新归档设计树／图档源数据</strong></div>
          <span aria-hidden="true">→</span>
          <div><small>只读差异提醒</small><strong>当前机械BOM工作区</strong><em>仅核对，不自动更新</em></div>
          <div class="is-unaffected"><small>不受影响</small><strong>机械BOM · 电气件BOM · 已发布BOM版本</strong></div>
        </div>

        <div v-if="reconciliationPreviewLoading" class="pdm-reconciliation-loading" role="status" aria-live="polite">
          <strong>正在读取最新图档源数据并计算机械BOM差异…</strong>
          <span>数据量较大时可能需要几十秒，请勿重复点击。</span>
          <i aria-hidden="true"><b></b></i>
        </div>
        <div v-else-if="reconciliationPreviewError" class="pdm-reconciliation-error" role="alert">
          <div><strong>对账明细生成失败</strong><span>{{ reconciliationPreviewError }}</span></div>
          <button type="button" class="pdm-secondary-action" :disabled="pending" @click="requestGenerate">重试</button>
        </div>
        <template v-else-if="reconciliationPreview">
          <p v-if="reconciliationPreview.deferredMessage" role="status">{{ reconciliationPreview.deferredMessage }}</p>
          <div class="pdm-reconciliation-summary" aria-label="机械BOM变更汇总">
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'All' }" @click="reconciliationFilter = 'All'"><small>变更物料</small><strong>{{ reconciliationSummary.total }}</strong><em>{{ reconciliationSummary.instances }} 个实例</em></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Added' }" @click="reconciliationFilter = 'Added'"><small>新增</small><strong>{{ reconciliationSummary.added }}</strong></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Quantity' }" @click="reconciliationFilter = 'Quantity'"><small>数量变化</small><strong>{{ reconciliationSummary.quantity }}</strong></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Attribute' }" @click="reconciliationFilter = 'Attribute'"><small>属性变化</small><strong>{{ reconciliationSummary.attribute }}</strong></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Classification' }" @click="reconciliationFilter = 'Classification'"><small>分类变化</small><strong>{{ reconciliationSummary.classification }}</strong></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Manual' }" @click="reconciliationFilter = 'Manual'"><small>人工值保留</small><strong>{{ reconciliationSummary.manual }}</strong></button>
            <button type="button" :class="{ 'is-active': reconciliationFilter === 'Removed' }" @click="reconciliationFilter = 'Removed'"><small>待移除</small><strong>{{ reconciliationSummary.removed }}</strong></button>
          </div>
          <div class="pdm-reconciliation-note">预览不写入机械BOM。数量处理经确认后立即保存，其他差异请在对应BOM中处理。</div>
          <div v-if="reconciliationPreview.quantityDifferences?.length" class="pdm-source-quantity-differences">
            <strong>来源数量变化（单套）</strong>
            <table aria-label="来源数量变化">
              <thead><tr><th>物料</th><th>上次来源</th><th>本次来源</th><th>人工保留</th><th>本次有效</th><th>上次发布</th><th>处理结果</th><th>操作</th></tr></thead>
              <tbody><tr v-for="diff in reconciliationPreview.quantityDifferences" :key="diff.itemId">
                <td>{{ diff.materialCode || diff.name }}</td>
                <td>{{ diff.previousQuantity ?? '—' }}</td><td>{{ diff.sourceQuantity }}</td><td>{{ diff.manualQuantity ?? '—' }}</td>
                <td>{{ diff.effectiveQuantity }}</td><td>{{ diff.releasedQuantity ?? '—' }}</td>
                <td>{{ diff.decision === 'retain' ? '保留 · ' + diff.reason : diff.decision === 'follow' || diff.manualQuantity == null ? '跟随来源' : diff.manualQuantity === diff.sourceQuantity ? '数量一致' : '待确认' }}</td>
                <td>
                  <template v-if="diff.manualQuantity != null && diff.manualQuantity !== diff.sourceQuantity && hasBomOperation('update')">
                    <button type="button" class="pdm-text-action" :disabled="!canResolveSourceQuantity()" @click="decideSourceQuantity(diff, 'quantity-retain')">保留并注明原因</button>
                    <button v-if="diff.sourceQuantity > 0 || hasBomOperation('delete')" type="button" class="pdm-text-action"
                      :title="diff.canFollow ? '按本次图档数量调整' : '请在工作BOM核对多个分配行、套件或关联配件'"
                      :disabled="!canResolveSourceQuantity() || !diff.canFollow" @click="decideSourceQuantity(diff, 'quantity-follow')">跟随来源</button>
                    <button type="button" class="pdm-text-action" :disabled="!canResolveSourceQuantity() || diff.decision === 'pending'" @click="decideSourceQuantity(diff, 'quantity-pending')">待确认</button>
                  </template>
                  <template v-else>—</template>
                </td>
              </tr></tbody>
            </table>
          </div>
          <div class="pdm-reconciliation-table-wrap">
            <table class="pdm-reconciliation-table">
              <thead><tr><th>物料标识</th><th>字段</th><th>当前机械BOM</th><th>最新源数据</th><th>实例</th></tr></thead>
              <tbody>
                <tr v-for="detail in filteredReconciliationDetails" :key="detail.key">
                  <td :title="detail.item">{{ detail.item }}</td><td>{{ detail.field }}</td><td :title="detail.current">{{ detail.current }}</td><td :title="detail.source">{{ detail.source }}</td><td>{{ detail.instances }}</td>
                </tr>
                <tr v-if="filteredReconciliationDetails.length === 0"><td colspan="8" class="pdm-empty-info">{{ reconciliationDetails.length ? '当前筛选项没有变更。' : reconciliationPreview.quantityDifferences?.length ? '暂无其他字段差异。' : '当前机械BOM已与最新图档源数据一致。' }}</td></tr>
              </tbody>
            </table>
          </div>
        </template>
        <footer class="pdm-reconciliation-footer">
          <span>关闭预览不会提交修改，已确认的数量处理结果保留。</span>
        </footer>
      </section>
      <template #footer><button type="button" class="pdm-primary-action" @click="reconciliationDrawerOpen = false">关闭</button></template>
    </el-drawer>

    </template>
    <div v-if="isReleaseView && releaseTabs.includes('Outside')" class="release-overview-actions">
      <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="releaseBusy"
        @click="switchReleaseTab('Outside')">计划外购买记录</button>
    </div>
    <section v-if="isReleaseView" class="pdm-bom-release-overview" :class="{ 'has-change-overview': showReleaseChangeOverview }" aria-label="发布管理">
      <ReleaseOverview
        :username="username"
        :align-detail-heading="showReleaseChangeOverview"
        :release-packages="releasePackages"
        :versions="versions"
        :baselines="baselines"
        :pending="pending"
        :project-id="project?.id"
        :token="token"
        :can-manage-release="canManageRelease"
        @preview-attention="(projectId, hasIssue) => emit('releasePreviewAttention', projectId, hasIssue)"
        @heading-layout="releaseHeadingLayout = $event"
        :drawing-revision="drawingRevision"
        @open="openReleaseFromOverview" @open-category="switchReleaseTab" @open-electrical="openElectricalRecord"
        @view-published-drawings="emit('viewPublishedDrawings', $event)"
        @retry-preview="releasePackageId => emit('releaseRetryPreview', releasePackageId)"
      />
      <ProjectReleaseChangeOverview v-if="showReleaseChangeOverview" :project-id="projectId" :token="token"
        :style="releaseHeadingLayout && { '--release-detail-heading-height': `${releaseHeadingLayout.height}px`, '--release-detail-heading-offset': `${releaseHeadingLayout.offset}px` }"
        :active="panelActive" :refresh-version="publishedSupplementCount" />
    </section>
    <BomSetConfigurations v-if="setSheet" :sheet="setSheet" :mode="setMode" :pending="pending || setPending"
      :readonly="!canEditCurrentView || multiplierLocked || hasStagedEdits" :can-release="canManageReleaseAction('create')"
      :error="setError" :preview="setPreview" @mode="switchSetMode"
      @save="saveSetSheet" @close="closeSetSheet" @preview="previewBatch" @release="prepareSetRelease">
      <template #demand>
        <label class="pdm-bom-multiplier-control"
          :title="categoryVersions[0]?.isMultiplierOverridden ? '手动设置' : '项目默认'">
          <span>需求数量</span>
          <input ref="multiplierInput" class="pdm-bom-multiplier" type="number" min="1" max="1000" step="1"
            aria-label="BOM需求数量" :value="demandSets" :readonly="!multiplierEditEnabled"
            :disabled="!canEditMultiplier"
            :title="multiplierLocked ? '此类BOM含审批或发布中的物料，暂不可修改需求数量。' : canEditCurrentView ? multiplierEditEnabled ? '修改后离开输入框保存；按Esc取消' : '点击确认后修改需求数量' : undefined"
            @click="requestMultiplierEdit"
            @keydown.enter.prevent="multiplierEditEnabled ? ($event.target as HTMLInputElement).blur() : requestMultiplierEdit()"
            @keydown.esc.stop.prevent="lockMultiplierEdit" @blur="lockMultiplierEdit" @change="saveMultiplier">
          <span>套</span>
        </label>
      </template>
    </BomSetConfigurations>
    <ReleaseSurface v-if="releaseDrawerOpen" v-model="releaseDrawerOpen" :inline="false"
      :busy="releaseBusy" :title="releaseTitle">
      <template #tabs>
        <div class="release-category-header">
          <strong v-if="project?.code">{{ project.code }}</strong>
          <nav class="pdm-tabs release-category-tabs" aria-label="发布分类">
            <button v-for="tab in releaseTabs" :key="tab" type="button" :disabled="releaseBusy"
              :aria-pressed="releaseCategory === tab" :class="{ 'is-active': releaseCategory === tab }"
              @click="switchReleaseTab(tab)">{{ releaseLabels[tab] }}</button>
          </nav>
        </div>
      </template>
      <template #default>
        <ElectricalDrawingReleasePanel v-if="releaseCategory === 'Drawing' && electricalDrawingReleases && projectId && token"
          :key="drawingSelection + ':' + drawingSelectionEpoch" embedded :initial-release-id="drawingSelection" :approval-tasks="approvalTasks"
          :project-id="projectId" :token="token" @saving="outsideSaving = $event" @changed="drawingRevision++" @done="emit('electricalTaskDone', $event)"
          @view-published-drawings="drawings => { releaseDrawerOpen = false; emit('viewPublishedDrawings', drawings) }" />
        <OutsidePurchaseEditor v-else-if="showOutsideEditor"
          :key="[projectId, selectedReleasePackageId, outsideKinds.join(',')].join('/')"
          :project-id="projectId" :token="token" :kinds="outsideKinds" :pending="pending" :allow-master="!!canUseMaterialMaster"
          :can-cancel="releaseDrawerOpen"
          :initial-bom="{ Standard: standard, NonStandard: nonStandard, Electrical: electrical }"
          :release="selectedReleasePackage" @saved="acceptOutsideDraft" @cancel="cancelOutsidePurchase" @saving="outsideSaving = $event">
          <template #history><ReleasePackageHistory v-bind="historyProps" @select="id => switchReleaseTab('Outside', id)" /></template>
        </OutsidePurchaseEditor>
        <KeepAlive :max="12">
        <ReleaseCenter v-if="releaseTabs.includes(releaseCategory) && releaseCategory !== 'Drawing' && !showOutsideEditor"
          :outside-purchase-reason="newOutsidePurchaseOpen ? newOutsidePurchaseReason : undefined"
          :key="[projectId, releaseCategory, selectedReleasePackageId].join('/')" @edit-outside="outsideEditing = true"
          :can-start-outside="canStartOutsidePurchase && !outsideMode" @start-outside="startOutsidePurchase"
          :can-cancel-new="!!drawerHistory.length || releaseDrawerOpen" @cancel-new="cancelReleaseEdit"
          :legacy-kind="releaseCategory === 'Outside' ? undefined : releaseCategory"
          @review-documents="(id, documentId) => { releaseDrawerOpen = false; emit('releaseReviewDocuments', id, documentId) }"
          :release-package="selectedReleasePackage"
          :project-id="projectId"
          :standard-items="standardRows"
          :historical-baseline="hasHistoryForKind(releaseKind)"
          :bom-multiplier="releaseMultiplier" :set-batch="setBatch"
          :quantity-rows="quantityRows" :quantity-error="quantityError"
          :quantities-pending="!!quantityKind && !quantityRows && !quantityError" @retry-quantities="refreshQuantities"
          :reference-root="referenceRoot"
          :release-items="releaseKind === 'Standard' ? standardRows : releaseKind === 'NonStandard' ? nonStandardRows : electricalRows"
          :initial-bom-item-ids="releaseInitialBomItemIds"
          :username="username"
          :token="token"
          :pending="pending"
          :progress="uploadProgress"
          :error="operationError"
          :can-manage="outsideMode ? canManageOutside : canManageCurrentRelease"
          :can-manage-action="outsideMode ? undefined : releaseActionAccess"
          :can-decide="canDecideApproval"
          :can-emergency-decide="canEmergencyDecide"
          :allowed-scopes="allowedReleaseScopes"
          :preferred-scope="preferredReleaseScope"
          :change-reason-types="releaseChangeReasonTypes"
          :change-reason-labels="changeReasonLabels"
          :formal-supplement-policies="formalSupplementPolicies"
          :release-packages="releasePackages"
          :long-lead-published-items="publishedLongLeadItems"
          :previous-version-items="previousReleaseVersionItems"
          :previous-version-multiplier="previousReleaseVersionMultiplier"
          :previous-published-sets="previousReleaseBaselinePackage ? Math.max(1, previousReleaseBaselinePackage.wholeSetMultiplier ?? 1) : 0"
          :previous-summary-items="previousReleaseSummaryItems"
          :drawing-review-candidates="currentDrawingReviewCandidates"
          :drawing-reviews="drawingReviews"
          @create="emit('releaseCreate', $event)"
          @update-draft="(releasePackageId, input) => emit('releaseUpdateDraft', releasePackageId, input)"
          @delete-draft="releasePackageId => emit('releaseDeleteDraft', releasePackageId)"
          @upload="(releasePackageId, file) => emit('releaseUpload', releasePackageId, file)"
          @submit="id => outsideMode ? emit('releaseSubmit', id) : submitReleaseWithRelationReminder(id)"
          @withdraw="releasePackageId => emit('releaseWithdraw', releasePackageId)"
          @retry-u9="releasePackageId => emit('releaseRetryU9', releasePackageId)"
          @retry-preview="releasePackageId => emit('releaseRetryPreview', releasePackageId)"
          @decide="(taskId, decision, comment, note) => emit('releaseDecide', taskId, decision, comment, note)"
          @transfer="(taskId, targetUsername, comment) => emit('releaseTransfer', taskId, targetUsername, comment)"
          @emergency-decide="(taskId, decision, reason) => emit('releaseEmergencyDecide', taskId, decision, reason)"
        >
          <template #history><ReleasePackageHistory v-bind="historyProps" @select="selectReleasePackage" /></template>
          <template #outside-purchase="{ reason }">
            <OutsidePurchaseEditor :key="outsideKinds.join(',')" embedded can-cancel
              :project-id="projectId" :token="token" :kinds="outsideKinds" :pending="pending" :allow-master="!!canUseMaterialMaster"
              :initial-reason-code="reason" :initial-bom="{ Standard: standard, NonStandard: nonStandard, Electrical: electrical }"
              :release="null" @saved="acceptOutsideDraft" @cancel="cancelOutsidePurchase" @saving="outsideSaving = $event" />
          </template>
        </ReleaseCenter>
        <p v-else-if="!showOutsideEditor && releaseCategory !== 'Drawing'" class="pdm-empty-info">暂无可查看的发布类型。</p>
        </KeepAlive>
      </template>
    </ReleaseSurface>
  </section>
</template>

<style scoped>
.pdm-bom-release-overview.has-change-overview { display:grid; grid-template-columns:minmax(0,1fr) clamp(240px,26%,360px); gap:var(--pdm-container-gap); }
.release-overview-actions {display:flex;justify-content:flex-end;margin-bottom:var(--pdm-container-gap)}
.release-category-header,.release-category-tabs {display:flex;align-items:center;gap:10px;flex-wrap:wrap;min-width:0;}
.release-category-header strong {padding-right:10px;border-right:1px solid var(--pdm-border)}
.release-category-tabs button {white-space:nowrap}

@media(max-width:1100px) {
  .pdm-bom-release-overview.has-change-overview { display:flex; overflow:auto; }
  .pdm-bom-release-overview.has-change-overview > :first-child { flex:0 0 auto; min-height:400px; }
}
</style>

<style scoped>
.pdm-source-data-tab { position: relative; }
.pdm-bom-removal-scopes{display:flex;align-items:center;gap:10px;flex-wrap:wrap;padding:8px 10px;color:var(--pdm-muted);font-size:12px}.pdm-bom-removal-scopes button[aria-pressed=true]{background:var(--pdm-theme-accent-soft); color:var(--pdm-text);border-color:var(--pdm-theme-accent)}.pdm-bom-removed-table{min-width:1000px!important}.pdm-bom-removed-table td{overflow-wrap:anywhere}.pdm-bom-comparison-summary .is-history-removed{color:var(--pdm-danger)}
.pdm-bom-manager-panel .pdm-bom-comparison-filters>button{flex:0 0 auto!important;width:auto!important;min-width:max-content!important;white-space:nowrap}
.pdm-bom-manager-panel .pdm-bom-summary-actions .pdm-bom-comparison-filters{flex-wrap:wrap!important;overflow:visible!important;height:auto!important}
:root body .set-config .pdm-bom-multiplier-control {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  white-space: nowrap;
}
.pdm-bom-multiplier { appearance: textfield; }
.pdm-bom-classify { display: inline-flex; align-items: center; justify-content: center; gap: 4px; }
.pdm-bom-multiplier::-webkit-inner-spin-button,.pdm-bom-multiplier::-webkit-outer-spin-button{-webkit-appearance:none;margin:0}
@media(max-width:1200px){.pdm-bom-release-strip{flex-wrap:wrap}}
.pdm-bom-release-picker-actions{display:flex;align-items:center;gap:8px;white-space:nowrap}
.pdm-bom-release-picker-actions .pdm-bom-start-release-comparison{box-sizing:border-box;width:60px;min-width:60px;height:var(--pdm-button-default);padding:0 2px;font-size:12px}
@media(max-width:1200px){.pdm-bom-selection-toolbar:not(.is-release-comparison){grid-template-columns:minmax(0,1fr)}.pdm-bom-version-picker{flex-wrap:wrap}}
.pdm-bom-release-picker-content>header{display:flex;justify-content:space-between;align-items:center;margin-bottom:10px}.pdm-bom-release-picker-content small{display:block;color:var(--pdm-muted);font-size:11px;margin-top:4px}.pdm-bom-release-picker-options{max-height:320px;overflow:auto;margin-bottom:10px}.pdm-bom-release-picker-options>label{display:flex;gap:8px;align-items:center;padding:9px 5px;border-bottom:1px solid var(--pdm-border)}.pdm-bom-release-picker-options>label>span{min-width:0}.pdm-bom-release-picker-options strong{font-size:12px}.pdm-bom-release-picker-options input{accent-color:var(--pdm-theme-accent)}.pdm-bom-single-version-in-picker{margin-top:12px;border-top:1px solid var(--pdm-border);padding-top:8px}.pdm-bom-single-version-in-picker select{width:100%;margin-top:8px}.pdm-bom-selection-toolbar.is-release-comparison{display:flex;justify-content:flex-end}.pdm-bom-selection-toolbar .pdm-bom-version-picker .pdm-bom-release-picker-trigger{width:180px!important;min-width:180px!important;max-width:180px!important;flex:0 0 180px!important;white-space:nowrap!important;overflow:hidden;text-overflow:ellipsis;line-height:18px!important}.pdm-bom-release-picker-content{max-width:calc(100vw - 48px)}


.pdm-bom-kit-source{display:block; color:var(--pdm-text);font-size:11px;line-height:14px;white-space:nowrap}
/* 密集操作栏保留原宽度；页签、表格链接和符号按钮使用各自规格。 */
.pdm-bom-manager-panel :deep(:is(.pdm-manager-actions, .pdm-bom-selection-toolbar, .pdm-bom-release-strip-actions) button:not(.pdm-bom-classification-trigger)) {
  box-sizing: border-box;
  width: 60px !important;
  min-width: 60px !important;
  max-width: 60px !important;
  height: var(--pdm-button-default) !important;
  min-height: var(--pdm-button-default) !important;
  max-height: var(--pdm-button-default) !important;
  flex: 0 0 60px !important;
  padding: 0 2px !important;
  line-height: 13px !important;
  white-space: normal !important;
  overflow-wrap: anywhere;
}
.pdm-bom-manager-panel :deep(.pdm-bom-table) { min-width: 0; }
.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-row-actions) { width: 156px !important; }
.pdm-bom-manager-panel .pdm-bom-kind[data-kind="Standard"]{ color:var(--pdm-text)}
.pdm-bom-manager-panel .pdm-bom-kind[data-kind="NonStandard"]{ color:var(--pdm-text)}
.pdm-bom-manager-panel .pdm-bom-kind[data-kind="Electrical"]{color:var(--pdm-orange)}
.pdm-bom-manager-panel .pdm-bom-kind[data-kind="Virtual"]{color:var(--pdm-text-soft)}
.pdm-bom-manager-panel{font-size:12px}.pdm-bom-manager-panel :deep(button),.pdm-bom-manager-panel :deep(input),.pdm-bom-manager-panel :deep(select),.pdm-bom-manager-panel :deep(textarea),.pdm-bom-manager-panel :deep(table),.pdm-bom-manager-panel :deep(label),.pdm-bom-manager-panel :deep(small),.pdm-bom-manager-panel :deep(strong){font-size:12px}
.pdm-export-dialog-backdrop{align-items:center;justify-content:center;padding:12px}.pdm-export-dialog{width:min(440px,calc(100vw - 24px));height:auto;max-height:calc(100vh - 24px);border-radius:8px;animation:none}
@layer pdm-button-sizing {
  :global(:root body .pdm-export-dialog-backdrop > .pdm-custom-drawer.pdm-export-dialog) { height: auto !important; }
}
.pdm-wear-part-export-option{display:grid;gap:4px;padding:14px 18px}.pdm-wear-part-export-option label{display:flex;align-items:center;gap:6px}.pdm-wear-part-export-option small{color:var(--pdm-muted);font-size:var(--pdm-font-size-caption)}
.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation){font-size:12px}
.pdm-bom-manager-panel .pdm-bom-planned-outside {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 4px;
  color: var(--pdm-text);
}
.pdm-bom-planned-outside > span { overflow: hidden; text-overflow: ellipsis; }
.pdm-bom-planned-outside > strong { flex: 0 0 auto; }
.pdm-bom-manager-panel .pdm-bom-planned-outside:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.pdm-bom-issue-summary p { overflow-wrap: anywhere; }
.pdm-bom-manager-panel :deep(.pdm-bom-table tbody tr),.pdm-bom-manager-panel :deep(.pdm-bom-table tbody tr>td){box-sizing:border-box;height:30px;max-height:30px}.pdm-bom-manager-panel :deep(.pdm-bom-table tbody tr>td){padding-top:0;padding-bottom:0}.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation-header),.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation-cell){text-align:center}.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation-cell){overflow:hidden;vertical-align:middle;white-space:nowrap}.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation){min-width:0;overflow:hidden;text-align:center;white-space:nowrap;line-height:1.2}.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation .pdm-bom-source){display:block;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation .pdm-bom-source.is-critical){color:var(--pdm-danger);font-weight:600}
.pdm-bom-issue-button{display:block;width:100%;height:20px;min-height:20px;padding:1px 4px;overflow:hidden;border:0;border-radius:4px;background:transparent;font:inherit;line-height:18px;text-overflow:ellipsis;white-space:nowrap;cursor:pointer}.pdm-bom-issue-button:hover,.pdm-bom-issue-button:focus-visible{background:transparent;outline:none;text-decoration:underline;text-underline-offset:2px}.pdm-bom-issue-button.is-warning{color:var(--pdm-orange);font-weight:600}.pdm-bom-issue-button.is-critical{color:var(--pdm-danger);font-weight:600}.pdm-bom-issue-backdrop{align-items:center;justify-content:center;padding:16px}.pdm-bom-issue-dialog{display:flex;width:min(620px,calc(100vw - 32px));max-height:calc(100vh - 32px);flex-direction:column;overflow:hidden;border-radius:9px;background:var(--pdm-surface);box-shadow:0 20px 45px var(--pdm-shadow-strong)}.pdm-bom-issue-dialog>header{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;padding:16px 18px;border-bottom:1px solid var(--pdm-border)}.pdm-bom-issue-dialog h3,.pdm-bom-issue-dialog p{margin:0}.pdm-bom-issue-dialog header p{margin-top:4px;color:var(--pdm-muted)}.pdm-bom-issue-body{display:grid;grid-template-columns:minmax(0,1fr);align-content:start;gap:14px;overflow:auto;padding:18px}.pdm-bom-issue-summary{display:grid;gap:7px}.pdm-bom-issue-summary>span{width:fit-content;overflow-wrap:anywhere;padding:3px 8px;border-radius:999px;background:var(--pdm-orange-soft);color:var(--pdm-orange);font-weight:600}.pdm-bom-issue-summary>span.is-critical{background:var(--pdm-danger-soft);color:var(--pdm-danger)}.pdm-bom-issue-summary p{color:var(--pdm-text);line-height:1.4}
.pdm-bom-issue-matrix {
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 8px;
  overflow: hidden;
  font-size: var(--pdm-font-size-body);
  text-align: left;
}
.pdm-bom-issue-matrix > [role="row"] {
  display: grid;
  grid-template-columns: clamp(56px, 14%, 84px) repeat(2, minmax(0, 1fr));
}
.pdm-bom-issue-matrix > [role="row"] > * {
  padding: 12px 10px;
  overflow-wrap: anywhere;
  line-height: 1.55;
}
.pdm-bom-issue-columns {
  font-weight: 700;
  font-size: var(--pdm-font-size-heading);
  background: var(--pdm-surface-muted);
}
.pdm-bom-issue-columns .pdm-bom-issue-basis { color: var(--pdm-green); background: var(--pdm-green-soft); }
.pdm-bom-issue-columns > :last-child { color: var(--pdm-orange); background: var(--pdm-orange-soft); }
.pdm-bom-issue-comparison { border-top: 1px solid var(--pdm-border); font-weight: 600; }
.pdm-bom-issue-comparison strong { color: var(--pdm-text-soft); background: var(--pdm-surface-muted); }
.pdm-bom-issue-comparison [role="cell"] { user-select: text; }
.pdm-bom-issue-comparison > :nth-last-child(2) { background: color-mix(in srgb, var(--pdm-green-soft) 50%, var(--pdm-surface)); }
.pdm-bom-issue-matrix > [role="row"] > :last-child { border-left: 1px solid var(--pdm-border); }
.pdm-bom-issue-comparison mark {
  color: var(--pdm-orange);
  background: var(--pdm-orange-soft);
  font-weight: 700;
  border-radius: 3px;
}
.pdm-bom-selection-actions .pdm-bom-exception-filter {
  width: 160px;
  height: var(--pdm-button-default);
  text-align: center;
  text-overflow: ellipsis;
}
.pdm-bom-issue-notice{padding:9px 11px;border-radius:6px;background:var(--pdm-green-soft);color:var(--pdm-green)}.pdm-bom-issue-dialog>footer{display:flex;gap:8px;justify-content:flex-end;padding:12px 18px;border-top:1px solid var(--pdm-border)}
.pdm-bom-manager-panel :deep(.pdm-bom-drawing-audit-header),.pdm-bom-manager-panel :deep(.pdm-bom-drawing-audit-cell){text-align:center;vertical-align:middle}.pdm-bom-manager-panel :deep(.pdm-bom-drawing-audit-cell .pdm-bom-audit){width:100%;align-items:center;justify-content:center;text-align:center}
.pdm-bom-manager-panel :deep(.pdm-bom-table){width:100%;max-width:100%;table-layout:fixed}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-select){width:28px}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-row-actions){width:72px}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-sequence),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-unit),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-weight),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-revision){width:2.43902439%}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-kind),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-brand),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-material),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-surface),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-heat),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-quantity),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-drawing-audit),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-data-status){width:4.87804878%}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-code),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-name),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-parent-code){width:7.31707317%}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-model){width:14.63414634%}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-remark),.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-source){width:9.75609756%}
.pdm-bom-manager-panel :deep(.pdm-bom-table col:is(.is-sequence,.is-unit,.is-weight,.is-revision)){width:2.27272727%}.pdm-bom-manager-panel :deep(.pdm-bom-table col:is(.is-kind,.is-brand,.is-material,.is-surface,.is-heat,.is-quantity,.is-drawing-audit,.is-data-status)){width:4.54545455%}.pdm-bom-manager-panel :deep(.pdm-bom-table col:is(.is-name,.is-parent-code,.is-quantity-reference)){width:6.81818182%}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-code){width:120px}.pdm-bom-manager-panel :deep(.pdm-bom-table col.is-model){width:13.63636364%}.pdm-bom-manager-panel :deep(.pdm-bom-table col:is(.is-remark,.is-source)){width:9.09090909%}
.pdm-bom-wear-part-cell,.pdm-bom-impact-cell{text-align:center}.pdm-bom-wear-part-cell select,.pdm-bom-impact-cell select{box-sizing:border-box;width:100%;min-width:0;height:24px;padding:1px 2px;overflow:hidden;border:1px solid var(--pdm-border);border-radius:4px;appearance:none;background:var(--pdm-surface);background-image:none;color:var(--pdm-text);text-align:center;text-align-last:center;text-overflow:ellipsis;cursor:pointer}.pdm-wear-part-state{display:inline-flex;min-width:28px;justify-content:center;padding:2px 6px;border-radius:999px;background:var(--pdm-surface-muted);color:var(--pdm-muted)}.pdm-wear-part-state.is-active{background:var(--pdm-theme-accent-soft); color:var(--pdm-text);font-weight:600}
.pdm-bom-manager-panel :deep(.pdm-bom-quantity-audit),.pdm-bom-manager-panel :deep(.pdm-bom-quantity-reference){text-align:center;vertical-align:middle;white-space:nowrap}.pdm-bom-manager-panel :deep(.pdm-bom-quantity-reference){overflow:hidden;text-overflow:ellipsis}.pdm-bom-discard-action{border-color:var(--pdm-orange);background:var(--pdm-orange-soft);color:var(--pdm-orange)}
.pdm-bom-display-control{display:flex;align-items:center;gap:3px;margin-left:auto;padding:2px 3px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface);white-space:nowrap}.pdm-bom-display-control>span{padding:0 4px;color:var(--pdm-muted);font-size:11px}.pdm-bom-display-control button{min-width:42px;height:var(--pdm-tab-secondary);padding:0 8px;border:0;border-radius:4px;background:transparent;color:var(--pdm-muted);cursor:pointer}.pdm-bom-display-control button.is-active{background:var(--pdm-theme-accent-soft); color:var(--pdm-text);font-weight:600}.pdm-bom-display-control small{padding:0 5px;color:var(--pdm-muted);font-size:11px}.pdm-bom-structure-code-cell{white-space:nowrap}.pdm-bom-structure-indent{display:inline-flex;align-items:center;margin-left:calc(var(--pdm-bom-depth) * 15px);margin-right:3px;vertical-align:middle}.pdm-bom-structure-toggle,.pdm-bom-structure-spacer{display:inline-grid;width:var(--pdm-symbol-small);height:var(--pdm-symbol-small);place-items:center}.pdm-bom-structure-toggle{padding:0;border:0!important;background:transparent!important; color:var(--pdm-theme-accent) !important;width:var(--pdm-button-default);height:var(--pdm-button-default);font-size:1.05em;font-weight:700;line-height:1;box-shadow:none!important;border-radius:0;cursor:pointer}.pdm-bom-structure-toggle:hover{background:var(--pdm-theme-accent-soft)!important}.pdm-configuration-quantity-dialog{max-height:85vh;overflow:auto}.pdm-configuration-quantity-dialog header{display:block!important;padding:12px}.pdm-configuration-quantity-dialog header p{margin:6px 0;line-height:1.6}.pdm-configuration-quantity-dialog h3{margin:0 0 8px}.pdm-configuration-quantity-dialog footer{display:flex;justify-content:flex-end;gap:8px;padding:12px}.pdm-bom-structure-spacer::before{content:'·';color:var(--pdm-muted)}.pdm-bom-structure-instance{ color:var(--pdm-text);font-weight:600}.pdm-bom-structure-summary{padding:8px 10px;border-top:1px solid var(--pdm-border);color:var(--pdm-muted);font-size:11px;text-align:right}
.pdm-bom-model-value{display:flex;min-width:0;align-items:center;gap:3px}.pdm-bom-model-value>:not(.pdm-bom-drawing-name-warning){min-width:0;flex:1}.pdm-bom-drawing-name-warning{display:inline-flex;flex:0 0 auto;align-items:center;justify-content:center;color:var(--pdm-orange);font-size:12px;line-height:1;cursor:default}.pdm-bom-pagination{display:flex;align-items:center;justify-content:flex-end;gap:8px;padding:8px 10px;color:var(--pdm-muted);font-size:11px}.pdm-bom-pagination select{height:28px;padding:0 24px 0 8px;border:1px solid var(--pdm-border);border-radius:5px;background:var(--pdm-surface);color:var(--pdm-text)}.pdm-bom-pagination .pdm-secondary-action{width:var(--pdm-symbol-compact);min-width:var(--pdm-symbol-compact);height:var(--pdm-symbol-compact);min-height:var(--pdm-symbol-compact);padding:0}
.pdm-bom-manager-panel :deep(.pdm-bom-table:not(.is-category-bom-table) tbody tr.is-release-excluded>td){background:var(--pdm-surface-muted);color:var(--pdm-muted)}.pdm-bom-manager-panel :deep(.pdm-bom-table:not(.is-category-bom-table) tbody tr.is-release-excluded:hover>td){background:var(--pdm-border-soft)}.pdm-bom-manager-panel :deep(.pdm-bom-data-status.is-release-excluded){background:var(--pdm-border-soft);color:var(--pdm-text-soft)}.pdm-bom-no-publish-action{border-color:var(--pdm-text-soft);color:var(--pdm-text-soft)}
.pdm-bom-manager-panel :deep(.pdm-bom-table:not(.is-category-bom-table) tbody tr.is-release-unchanged>.pdm-bom-quantity-reference){background:var(--pdm-green-soft)}
.pdm-bom-comparison-filters{display:flex;align-items:center;gap:5px;flex-wrap:wrap}.pdm-bom-comparison-filters button{min-height:24px;padding:2px 8px;border:1px solid var(--pdm-border);border-radius:999px;background:var(--pdm-surface);color:var(--pdm-muted);font-size:11px;cursor:pointer}.pdm-bom-comparison-filters button.is-active{border-color:var(--pdm-blue);box-shadow:0 0 0 1px var(--pdm-blue);color:var(--pdm-text);font-weight:600}.pdm-bom-comparison-filters button.is-released{background:var(--pdm-green-soft);color:var(--pdm-green)}.pdm-bom-comparison-filters button.is-added{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-bom-comparison-filters button.is-version-updated{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-bom-comparison-filters button.is-modified{background:var(--pdm-orange-soft);color:var(--pdm-orange)}.pdm-bom-comparison-filters button.is-removed{background:var(--pdm-danger-soft);color:var(--pdm-danger)}
.pdm-bom-release-strip{display:flex;align-items:center;gap:12px;padding:8px 11px;border:1px solid var(--pdm-theme-accent-border);border-radius:7px;background:var(--pdm-theme-accent-soft);font-size:12px;white-space:nowrap}.pdm-bom-release-strip>div{display:flex;align-items:center;gap:5px;white-space:nowrap}.pdm-bom-release-strip small,.pdm-bom-release-strip strong{font-size:12px;line-height:1.2;white-space:nowrap}.pdm-bom-release-strip small{color:var(--pdm-muted)}.pdm-bom-release-strip strong.is-active{ color:var(--pdm-text)}.pdm-bom-release-strip-actions{display:flex!important;align-items:center;gap:6px;margin-left:auto}.pdm-bom-release-strip-actions button{box-sizing:border-box;width:auto;min-width:80px;height:var(--pdm-button-default);min-height:var(--pdm-button-default);padding:4px 10px;font-size:12px;line-height:18px;white-space:nowrap}.pdm-bom-release-history{overflow:auto}.pdm-bom-release-history header{position:sticky;top:0;z-index:1;display:flex;align-items:center;justify-content:space-between;gap:8px;margin-bottom:8px;background:var(--pdm-surface)}.pdm-bom-release-history>button{box-sizing:border-box;display:flex;align-items:center;width:100%;height:60px;min-height:60px;justify-content:space-between;gap:8px;padding:6px 10px;border:0;border-radius:0;outline:none;box-shadow:none;background:var(--pdm-surface);text-align:left;font-size:12px;line-height:14px;color:var(--pdm-text)}.pdm-bom-release-history>button:focus-visible{outline:2px solid var(--pdm-theme-accent);outline-offset:-2px}.pdm-bom-release-history>button:hover,.pdm-bom-release-history>button.is-active{background:var(--pdm-blue-soft)}.pdm-bom-release-history>button span{display:grid;flex:1;gap:3px;min-width:0;white-space:normal}.pdm-bom-release-history>button strong{font-size:12px;line-height:14px;overflow-wrap:anywhere}.pdm-bom-release-history>button small{font-size:12px;line-height:14px;white-space:normal;overflow-wrap:anywhere;color:var(--pdm-muted)}.pdm-bom-release-history>button em{flex:0 0 auto;font-size:12px;font-style:normal; color:var(--pdm-text);white-space:nowrap}.pdm-bom-release-history>p{margin:0;color:var(--pdm-muted)}@media(max-width:900px){.pdm-bom-release-strip{align-items:flex-start;flex-wrap:wrap}.pdm-bom-release-strip-actions{margin-left:0}}
.pdm-bom-release-strip{box-sizing:border-box;height:38px;min-height:38px;padding-block:4px;background:var(--pdm-surface)}
.pdm-wear-part-summary{border-color:var(--pdm-theme-accent-border);background:var(--pdm-theme-accent-soft)}.pdm-wear-part-notice{ color:var(--pdm-text);font-weight:600;white-space:nowrap}.pdm-wear-part-tab[aria-selected="true"]{ color:var(--pdm-text)}
.pdm-bom-manager-panel .pdm-bom-table > thead > tr > th {
  white-space: nowrap !important;
  overflow-wrap: normal;
  word-break: normal;
}
.pdm-bom-manager-panel .pdm-table-scroll:has(> .pdm-bom-table) {
  min-width: 0;
  overflow-x: auto;
}
.pdm-bom-release-lock {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 0 4px;
  margin-right: 4px;
  border-radius: 999px;
  background: var(--pdm-orange-soft);
  color: var(--pdm-orange);
  font-size: var(--pdm-font-size-caption);
  line-height: 18px;
  vertical-align: middle;
  white-space: nowrap;
  cursor: help;
}
.pdm-bom-release-lock::before {
  content: '';
  width: 9px;
  height: 7px;
  margin-top: 3px;
  background: currentColor;
  border-radius: 2px;
  box-shadow: 0 -5px 0 -2px var(--pdm-orange-soft), 0 -5px 0 -1px currentColor;
}
.pdm-bom-table .pdm-bom-release-lock + .pdm-bom-cell-value {
  display: inline-block;
  max-width: calc(100% - 60px);
  vertical-align: middle;
  overflow: hidden;
  text-overflow: ellipsis;
}
.pdm-bom-unsaved-count{padding:3px 7px;border:1px solid var(--pdm-warning-highlight);border-radius:999px;background:var(--pdm-orange-soft);color:var(--pdm-orange);font-weight:600;white-space:nowrap}
.pdm-source-quantity-differences{max-height:40%;overflow:auto;flex-shrink:0}
.pdm-source-quantity-differences table{width:100%;min-width:850px;border-collapse:collapse}
.pdm-source-quantity-differences td,.pdm-source-quantity-differences th{padding:6px 4px;border-bottom:1px solid var(--pdm-container-border,var(--pdm-border));overflow-wrap:anywhere}
.pdm-source-quantity-differences td:nth-child(7){max-width:180px}
.pdm-source-quantity-differences td:last-child{white-space:nowrap}
.pdm-reconciliation-workspace{display:flex;height:100%;min-height:0;flex-direction:column;gap:12px}.pdm-reconciliation-scope{display:grid;grid-template-columns:minmax(210px,1fr) auto minmax(260px,1.2fr) minmax(240px,1fr);align-items:stretch;gap:10px;padding:12px;border:1px solid var(--pdm-theme-accent-border);border-radius:8px;background:var(--pdm-theme-accent-soft)}.pdm-reconciliation-scope>div{display:grid;align-content:center;gap:3px;padding:9px 11px;border:1px solid color-mix(in srgb,var(--pdm-theme-accent) 24%,white);border-radius:6px;background:var(--pdm-surface)}.pdm-reconciliation-scope>span{align-self:center; color:var(--pdm-text);font-size:24px}.pdm-reconciliation-scope small{color:var(--pdm-muted)}.pdm-reconciliation-scope strong{color:var(--pdm-text)}.pdm-reconciliation-scope em{ color:var(--pdm-text);font-style:normal}.pdm-reconciliation-scope .is-unaffected{border-color:var(--pdm-border);background:var(--pdm-table-header)}.pdm-reconciliation-loading,.pdm-reconciliation-error{display:flex;min-height:96px;align-items:center;justify-content:center;gap:14px;padding:18px;border:1px solid var(--pdm-border);border-radius:8px;background:var(--pdm-table-header);text-align:center}.pdm-reconciliation-loading{flex-direction:column}.pdm-reconciliation-loading span,.pdm-reconciliation-error span{color:var(--pdm-muted)}.pdm-reconciliation-loading i{display:block;width:min(520px,75%);height:6px;overflow:hidden;border-radius:999px;background:var(--pdm-theme-accent-soft-strong)}.pdm-reconciliation-loading b{display:block;width:35%;height:100%;border-radius:inherit;background:var(--pdm-theme-accent);animation:pdm-reconciliation-progress 1.2s ease-in-out infinite}.pdm-reconciliation-error{justify-content:space-between;border-color:var(--pdm-danger-border);background:var(--pdm-danger-soft);text-align:left}.pdm-reconciliation-error>div{display:grid;gap:3px}.pdm-reconciliation-error strong{color:var(--pdm-danger)}@keyframes pdm-reconciliation-progress{0%{transform:translateX(-100%)}100%{transform:translateX(390%)}}
.pdm-reconciliation-summary{display:grid;grid-template-columns:repeat(7,minmax(88px,1fr));gap:7px}.pdm-reconciliation-summary button{display:grid;min-height:58px;place-items:center;padding:6px;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface);color:var(--pdm-text);cursor:pointer}.pdm-reconciliation-summary button.is-active{border-color:var(--pdm-theme-accent);box-shadow:0 0 0 1px var(--pdm-theme-accent)}.pdm-reconciliation-summary small{color:var(--pdm-muted)}.pdm-reconciliation-summary strong{font-size:18px!important}.pdm-reconciliation-summary em{color:var(--pdm-muted);font-size:11px;font-style:normal}.pdm-reconciliation-note{padding:8px 10px;border-left:3px solid var(--pdm-theme-accent);background:var(--pdm-theme-accent-soft);color:var(--pdm-muted);line-height:1.4}.pdm-reconciliation-table-wrap{min-height:0;flex:1;overflow:auto;border:1px solid var(--pdm-border);border-radius:8px}.pdm-reconciliation-table{width:100%;border-collapse:collapse;table-layout:fixed}.pdm-reconciliation-table th,.pdm-reconciliation-table td{padding:8px;border-bottom:1px solid var(--pdm-border);vertical-align:middle;text-align:center;white-space:normal;overflow-wrap:anywhere}.pdm-reconciliation-table th{position:sticky;top:0;z-index:1;background:var(--pdm-table-header)}.pdm-reconciliation-table th:nth-child(1){width:220px}.pdm-reconciliation-table th:nth-child(2){width:100px}.pdm-reconciliation-table th:nth-child(5){width:64px}.pdm-reconciliation-footer{display:flex;align-items:center;justify-content:flex-end;gap:8px;padding-top:10px;border-top:1px solid var(--pdm-border)}.pdm-reconciliation-footer>span{margin-right:auto;color:var(--pdm-muted)}
.pdm-bom-release-strip{width:100%;max-width:100%;min-width:0;height:auto;flex-wrap:nowrap;gap:6px}
.pdm-bom-release-strip>div:not(.pdm-bom-release-strip-actions){flex:1 1 0;min-width:0;overflow:hidden}
.pdm-bom-release-strip>div:not(.pdm-bom-release-strip-actions) small{flex-shrink:0}
.pdm-bom-release-strip>div:not(.pdm-bom-release-strip-actions) strong{min-width:0;overflow:hidden;text-overflow:ellipsis}
.pdm-bom-release-strip-actions{flex:0 1 auto;min-width:0;max-width:100%;flex-wrap:wrap;justify-content:flex-end;margin-left:auto}
.pdm-bom-release-strip-actions button{flex:0 0 70px;padding-inline:4px;overflow:hidden;text-overflow:ellipsis}
.pdm-bom-release-strip-actions>span{flex:0 1 auto;min-width:0;max-width:180px;overflow:hidden;text-overflow:ellipsis}
@media(max-width:900px){.pdm-reconciliation-scope{grid-template-columns:1fr}.pdm-reconciliation-scope>span{display:none}.pdm-reconciliation-summary{grid-template-columns:repeat(2,minmax(100px,1fr))}}
.pdm-bom-selection-toolbar{overflow-x:auto;grid-template-columns:auto minmax(260px,1fr) auto}
.pdm-bom-selection-toolbar button{box-sizing:border-box;flex:0 0 70px;width:auto;min-width:80px;max-width:none;height:var(--pdm-button-default);min-height:var(--pdm-button-default);max-height:var(--pdm-button-default);padding:0 4px;white-space:normal;line-height:12px}
.pdm-bom-selection-toolbar .pdm-bom-relation-action.is-complete,.pdm-bom-selection-toolbar .pdm-bom-relation-action.is-complete:hover:not(:disabled){background:var(--pdm-green);border-color:var(--pdm-green);color:var(--pdm-surface)}
.pdm-bom-selection-toolbar .pdm-bom-relation-action.is-warning,.pdm-bom-selection-toolbar .pdm-bom-relation-action.is-warning:hover:not(:disabled){background:var(--pdm-warning-highlight);border-color:var(--pdm-warning-highlight);color:var(--pdm-text)}
.pdm-bom-selection-toolbar .pdm-bom-code-check-action{background:var(--pdm-theme-accent);border-color:var(--pdm-theme-accent);color:var(--pdm-surface)}
.pdm-bom-selection-toolbar .pdm-bom-code-check-action:hover:not(:disabled){background:var(--pdm-theme-accent);border-color:var(--pdm-theme-accent)}
/* 三类 BOM 的状态底色贴合文字。 */
.pdm-bom-manager-panel :deep(.pdm-bom-table.is-category-bom-table :is(
  tr.is-release-excluded .pdm-bom-data-status,
  tr.is-group-child .pdm-bom-code-text
)) {
  padding-inline: 4px;
  border-radius: 3px;
}
.pdm-bom-manager-panel :deep(.pdm-bom-table.is-category-bom-table tr.is-release-excluded .pdm-bom-data-status) {
  background: var(--pdm-border-soft);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table.is-category-bom-table tr.is-group-child .pdm-bom-code-text) {
  background: var(--pdm-theme-accent-soft);
}

.pdm-component-bom-choices{display:grid;gap:6px}
.pdm-component-bom-choices .pdm-secondary-action{width:100%;justify-content:flex-start;text-align:left}
.pdm-bom-manager-panel .pdm-bom-table tbody tr[data-component-bom-current]>td{background:var(--pdm-theme-accent-soft);box-shadow:inset 0 -1px var(--shell-accent-border),inset 0 1px var(--shell-accent-border)}

/* 相对最近正式发布版的变更标记放在序号数字后。 */
.pdm-bom-manager-panel :deep(.pdm-bom-table:is(.is-current-bom, .is-category-bom-table) tbody tr:is(.is-release-added, .is-release-version-updated, .is-release-property-updated, .is-release-modified) .pdm-bom-sequence-number) {
  padding-inline: 4px;
  border-radius: 3px;
  background: var(--pdm-change-highlight);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table:is(.is-current-bom, .is-category-bom-table) tbody tr:is(.is-release-added, .is-release-version-updated, .is-release-property-updated, .is-release-modified):hover .pdm-bom-sequence-number) {
  background: var(--pdm-change-highlight-hover);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table:not(.is-current-bom, .is-category-bom-table) tbody tr:is(.is-release-added, .is-release-version-updated, .is-release-property-updated, .is-release-modified) > td) {
  background: var(--pdm-change-highlight);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table:not(.is-current-bom, .is-category-bom-table) tbody tr:is(.is-release-added, .is-release-version-updated, .is-release-property-updated, .is-release-modified):hover > td) {
  background: var(--pdm-change-highlight-hover);
}
.pdm-bom-comparison-filters button.is-property-updated{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}
.pdm-u9-bom-dialog>p{padding:0 16px}.pdm-u9-bom-dialog .pdm-reconciliation-table{table-layout:fixed;width:100%}.pdm-u9-bom-dialog .pdm-reconciliation-table th{width:auto}.pdm-u9-bom-dialog .pdm-reconciliation-table th:first-child{width:60px}.pdm-u9-bom-dialog footer{justify-content:flex-end;padding:12px 16px}.pdm-u9-bom-dialog footer button{width:auto;min-width:80px;max-width:none;height:var(--pdm-button-large);padding:0 12px;white-space:nowrap}
.pdm-bom-manager-panel :deep(.pdm-bom-table th),
.pdm-bom-manager-panel :deep(.pdm-bom-table td) { min-width: 0; overflow: hidden; text-overflow: ellipsis; padding-left: 2px; padding-right: 2px; }

.pdm-bom-manager-panel :deep(.pdm-bom-row-actions) { flex-wrap: nowrap; gap: 2px; }
.pdm-bom-manager-panel :deep(.pdm-bom-table tbody td input:not([type="checkbox"])),
.pdm-bom-manager-panel :deep(.pdm-bom-table tbody td select) { box-sizing:border-box; height:24px; min-height:0; max-height:24px; padding-top:0; padding-bottom:0; vertical-align:middle; }
.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation-actions) { display:flex; flex-wrap:nowrap; align-items:center; justify-content:center; gap:2px; height:26px; margin:0; overflow:hidden; }
.pdm-bom-manager-panel :deep(.pdm-bom-reconciliation-actions button) { flex:1 1 0; min-width:0; height:24px; min-height:0; max-height:24px; padding:0 2px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; line-height:22px; }

.pdm-bom-code-content.is-grouped {
  --bom-arrow-width: 20px;
  position:relative;display:flex;align-items:center;justify-content:center;min-width:0;min-height:var(--pdm-button-default);padding-inline:var(--bom-arrow-width);
}
.pdm-bom-code-content.is-grouped > .pdm-bom-structure-indent {
  position:absolute; left:0; top:50%; transform:translateY(-50%); margin:0;
}
.pdm-bom-code-content.is-grouped .pdm-bom-structure-toggle {
  width:var(--bom-arrow-width);
  height:var(--pdm-button-inline, 24px);
  display:inline-grid;
  place-items:center;
}
.pdm-bom-code-content.is-grouped>:not(.pdm-bom-structure-indent){display:block;width:100%;min-width:0;text-align:center}.pdm-bom-table tr.is-group-parent{cursor:pointer}.pdm-bom-table:not(.is-category-bom-table) tr.is-group-child>td{background:var(--pdm-theme-accent-soft)!important}
.pdm-bom-kit-group td{background:var(--pdm-table-header)}.pdm-bom-group-heading{display:flex;align-items:center;gap:var(--pdm-control-gap);width:100%;border:0;background:transparent;color:var(--pdm-text);text-align:left;cursor:pointer}.pdm-bom-group-heading:focus-visible{outline:2px solid var(--pdm-theme-accent)}.pdm-bom-group-heading>span:last-child{color:var(--pdm-text-soft)}
.pdm-kit-component-options{display:flex;flex-direction:column}.pdm-kit-preview-table{margin-top:12px;overflow:auto;flex:1;min-height:0}.pdm-kit-reference-dialog .pdm-kit-component-options .pdm-kit-preview-table table{min-width:640px!important;max-width:none!important}.pdm-kit-preview-table th,.pdm-kit-preview-table td{white-space:nowrap;padding:8px 6px}.pdm-bom-table tr.is-inserted-row>td{box-shadow:inset 0 1px 0 var(--pdm-theme-accent),inset 0 -1px 0 var(--pdm-theme-accent)}@media(max-width:1100px){.pdm-kit-reference-body{grid-template-columns:minmax(0,1fr);grid-template-rows:minmax(110px,.35fr) minmax(0,1fr)}}

.pdm-bom-quantity-status{grid-column:1/-1;display:flex;align-items:center;flex-wrap:wrap;gap:8px;font-size:var(--pdm-font-size-body)}
.pdm-bom-quantity-status [role=alert]{color:var(--pdm-danger)}
.pdm-bom-quantity{font-variant-numeric:tabular-nums;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.pdm-bom-summary-actions{container-type:inline-size;display:grid;grid-template-columns:minmax(0,1fr) auto;flex:0 0 auto;align-items:center;gap:var(--pdm-control-gap);min-width:0;padding:5px 8px;border-left:3px solid var(--pdm-theme-accent);background:var(--pdm-theme-accent-soft)}
.pdm-bom-summary-actions .pdm-bom-comparison-summary{min-width:0;flex-wrap:wrap;gap:var(--pdm-control-gap);margin:0;padding:0;border:0;background:transparent}
.pdm-bom-summary-actions .pdm-bom-comparison-filters{min-width:0;max-width:100%;flex-wrap:nowrap;overflow-x:auto}
.pdm-bom-release-info{grid-column:2;display:flex;align-items:center;gap:var(--pdm-control-gap);white-space:nowrap;font-size:var(--pdm-font-size-body)}
.pdm-bom-release-versions{display:flex;align-items:center;gap:4px;color:var(--pdm-text-soft)}
.pdm-bom-release-versions>span[title]{max-width:15ch;overflow:hidden;text-overflow:ellipsis}
.pdm-bom-release-in-flight{border-radius:999px;padding:2px 6px;background:var(--pdm-orange-soft);color:var(--pdm-orange)}
.pdm-bom-release-info-trigger{height:var(--pdm-button-default);min-width:80px;white-space:nowrap}
@container (max-width:880px){.pdm-bom-release-versions,.pdm-bom-release-in-flight{display:none}}
.pdm-bom-release-info-details{display:grid;gap:8px;font-size:var(--pdm-font-size-body);color:var(--pdm-text)}
.pdm-bom-release-info-details dl{display:grid;grid-template-columns:max-content minmax(0,1fr);align-items:center;gap:6px 10px;margin:0}
.pdm-bom-release-info-details dt,.pdm-bom-release-info-details label{color:var(--pdm-muted)}
.pdm-bom-release-info-details dd{margin:0;overflow-wrap:anywhere}
.pdm-bom-release-info-details button{min-width:80px;height:var(--pdm-button-default)}
.pdm-bom-release-info-details label{display:grid;gap:4px;padding-top:8px;border-top:1px solid var(--pdm-container-border,var(--pdm-border))}
.pdm-bom-release-info-details select{width:100%;min-width:0;height:var(--pdm-button-default);border:1px solid var(--pdm-container-border,var(--pdm-border));border-radius:999px;padding-inline:8px;background:var(--pdm-surface);color:var(--pdm-text);font:inherit}
.pdm-bom-filters{display:flex;flex-wrap:wrap;gap:var(--pdm-control-gap)}
.pdm-bom-filters>:is(input,select){box-sizing:border-box;flex:0 0 auto}
.pdm-bom-filters>input{width:150px;min-width:150px;max-width:150px}
.pdm-bom-filters>select{width:120px;min-width:120px;max-width:120px}
.pdm-bom-inventory-original {
  display: inline-block;
  max-inline-size: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  vertical-align: middle;
}
.pdm-bom-info-with-original > :is(.pdm-bom-cell-value, .pdm-bom-reconciliation, .pdm-bom-issue-button) {
  display: inline-block;
  inline-size: auto;
  max-inline-size: 48%;
  vertical-align: middle;
}
.pdm-bom-info-with-original:has(> :not(.pdm-bom-inventory-original)) > .pdm-bom-inventory-original {
  margin-inline-end: 4px;
  max-inline-size: 48%;
}
.pdm-bom-info-with-original:has(> .pdm-bom-cell-value ~ :is(.pdm-bom-reconciliation, .pdm-bom-issue-button))
  > :is(.pdm-bom-inventory-original, .pdm-bom-reconciliation, .pdm-bom-issue-button) {
  max-inline-size: 31%;
}
.pdm-relation-allocation-editor{display:grid;gap:8px;padding-bottom:8px;border-bottom:1px solid var(--pdm-border)}.pdm-relation-allocation-editor .pdm-toolbar{flex-wrap:wrap}.pdm-relation-allocation-editor label{display:flex;align-items:center;gap:8px}.pdm-relation-allocation-editor input{box-sizing:border-box;width:120px;height:var(--pdm-button-default);padding:4px 8px;border:1px solid var(--pdm-border);border-radius:5px;background:var(--pdm-surface);color:var(--pdm-text);font:inherit}.pdm-relation-allocation-warning{color:var(--pdm-danger)}.pdm-material-relation-main-table th:first-child,.pdm-material-relation-main-table td:first-child{width:24px}.pdm-bom-kit-group .pdm-bom-cell-value{text-align:center}

</style>
<style scoped>
.pdm-bom-column-settings-note{margin:0 0 12px;color:var(--pdm-muted);line-height:1.4}.pdm-bom-column-settings-list{display:grid;max-height:460px;grid-template-columns:repeat(2,minmax(0,1fr));gap:0;overflow:auto;border:1px solid var(--pdm-border);border-radius:8px}.pdm-bom-column-settings-list :deep(.el-checkbox){box-sizing:border-box;width:100%;min-height:36px;margin:0;padding:7px 12px;border-bottom:1px solid var(--pdm-surface-muted)}.pdm-bom-column-settings-list :deep(.el-checkbox:nth-child(odd)){border-right:1px solid var(--pdm-surface-muted)}
.pdm-bom-files-link{padding:0;border:0;background:transparent;box-shadow:none; color:var(--pdm-text);font:inherit;cursor:pointer}.pdm-bom-files-link:hover,.pdm-bom-files-link:focus-visible{outline:none;text-decoration:underline;text-underline-offset:2px}
.pdm-bom-drawing-links{display:flex;align-items:center;justify-content:center;gap:3px}.pdm-bom-drawing-link{min-width:25px;height:22px;padding:0 4px;border:1px solid var(--pdm-theme-accent-border);border-radius:4px;background:var(--pdm-theme-accent-soft); color:var(--pdm-text);font-size:11px;font-weight:600;line-height:20px;cursor:pointer}.pdm-bom-drawing-link:hover:not(:disabled){border-color:var(--pdm-theme-accent);background:var(--pdm-surface)}.pdm-bom-drawing-link:disabled{cursor:wait;opacity:.65}
.pdm-bom-drawing-link.is-missing{display:inline-block;border-color:var(--pdm-border);background:var(--pdm-surface-muted);color:var(--pdm-muted);cursor:default}
.pdm-bom-drawing-audit-content{display:flex;align-items:center;justify-content:center;gap:4px}
.pdm-bom-drawing-review-status{display:inline-block;max-width:100%;overflow:hidden;color:var(--pdm-muted);font-size:11px;font-weight:600;line-height:20px;text-overflow:ellipsis;white-space:nowrap}.pdm-bom-drawing-review-status.is-warning{color:var(--pdm-orange)}.pdm-bom-drawing-review-status.is-success{color:var(--pdm-green)}.pdm-bom-drawing-review-status.is-danger{color:var(--pdm-danger)}
.pdm-material-code-action{height:var(--pdm-button-compact);padding:0 7px;border:1px solid var(--shell-accent-border);border-radius:5px;background:var(--pdm-blue-soft); color:var(--pdm-text);font-size:11px;line-height:20px;white-space:nowrap;cursor:pointer}.pdm-material-code-action.is-review{border-color:var(--pdm-warning-highlight);background:var(--pdm-orange-soft);color:var(--pdm-orange)}.pdm-material-code-state{color:var(--pdm-muted);font-size:11px;white-space:nowrap}
.relation-review-tabs{min-width:0;max-width:100%;overflow-x:auto;flex-wrap:nowrap}
.relation-review-tabs button{position:relative;flex:none;white-space:nowrap}
.relation-review-tabs .pdm-tab-update-dot.is-reviewed { background: var(--pdm-green); }
.pdm-material-relation-groups{grid-template-columns:minmax(0,1fr)}
@layer pdm-button-sizing {
  :global(:root body .pdm-bom-table :is(.pdm-bom-wear-part-cell,.pdm-bom-impact-cell) select) {
    min-width:0!important;padding-inline:1px!important;
  }
  :global(:root body .pdm-bom-table button.pdm-bom-code-request-action) {
    display: inline-grid !important;
    place-items: center;
    box-sizing: border-box;
    width: 44px !important;
    min-width: 0 !important;
    max-width: 100% !important;
    height: 24px !important;
    margin: 0 auto;
    padding: 0 !important;
    border-radius: 999px !important;
    background: var(--pdm-code-request-fill, var(--pdm-bom-field-issue-fill)) !important;
    color: var(--pdm-code-request-color, var(--pdm-green)) !important;
    font: 500 var(--pdm-font-size-caption)/1 var(--pdm-font-ui) !important;
    white-space: nowrap;
  }
}

.pdm-bom-code-request-action {
  --pdm-code-request-color: var(--pdm-green);
  transition: background-color 120ms ease-out;
}
.pdm-bom-code-request-action.pdm-material-code-withdraw {
  --pdm-code-request-color: var(--pdm-orange);
}
.pdm-bom-code-request-action:enabled:hover {
  --pdm-code-request-fill: color-mix(in srgb, var(--pdm-project-attention-orange) 10%, var(--pdm-bom-field-issue-fill));
}
.pdm-bom-code-request-action:enabled:active {
  --pdm-code-request-fill: color-mix(in srgb, var(--pdm-project-attention-orange) 18%, var(--pdm-bom-field-issue-fill));
}
.pdm-bom-code-request-action:focus-visible { outline-offset: -2px; }
@media (prefers-reduced-motion: reduce) {
  .pdm-bom-code-request-action { transition: none; }
}
.pdm-duplicate-material-dialog .pdm-material-reference-table table{width:100%;min-width:0;table-layout:fixed}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td){min-width:0;overflow:hidden;text-overflow:ellipsis}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):nth-child(1){width:140px}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):nth-child(2){width:160px}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):nth-child(3){width:90px}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):nth-child(4){width:150px}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):nth-child(5){width:120px}.pdm-duplicate-material-dialog .pdm-material-reference-table :is(th,td):last-child{width:110px;min-width:110px}
.pdm-bom-relation-action.is-warning{border-color:var(--pdm-warning-highlight);background:var(--pdm-orange-soft);color:var(--pdm-orange)}.pdm-bom-relation-action.is-complete{border-color:var(--pdm-green-border);background:var(--pdm-green-soft);color:var(--pdm-green)}
:global(.pdm-material-relation-drawer .el-drawer__header){min-height:48px;margin-bottom:0;padding:0 16px;border-bottom:1px solid var(--pdm-border)}
:global(.pdm-material-relation-drawer .el-drawer__body){display:flex;min-height:0;flex-direction:column;padding:0;background:var(--pdm-table-header)}
:global(.pdm-material-relation-drawer .el-drawer__footer){padding:0;border-top:1px solid var(--pdm-border)}
:global(.pdm-danger-confirm){border-color:var(--pdm-danger)!important;background:var(--pdm-danger)!important;color:var(--pdm-surface)!important}
.pdm-material-relation-help{padding:9px 12px;border-bottom:1px solid var(--pdm-theme-accent-border);background:var(--pdm-theme-accent-soft); color:var(--pdm-text);line-height:1.4}
.pdm-material-relation-loading{display:grid;min-height:180px;place-content:center}
.pdm-material-relation-workspace{display:grid;min-height:0;flex:1;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:10px;padding:10px}
.pdm-material-relation-pane{display:flex;min-width:0;min-height:0;flex-direction:column;overflow:hidden;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface)}
.pdm-material-relation-pane>header{display:flex;min-height:42px;align-items:center;justify-content:space-between;gap:10px;padding:7px 10px;border-bottom:1px solid var(--pdm-border);background:var(--pdm-table-header)}
.pdm-material-relation-pane>header>div{display:grid;min-width:0;gap:2px}.pdm-material-relation-pane>header span{overflow:hidden;color:var(--pdm-muted);text-overflow:ellipsis;white-space:nowrap}
.pdm-material-relation-table-wrap,.pdm-material-relation-groups{min-height:0;overflow-y:auto;overflow-x:hidden}.pdm-material-relation-table-wrap{flex:1}
.pdm-material-relation-main-table{width:100%;table-layout:fixed}.pdm-material-relation-drawer .pdm-edit-table th,.pdm-material-relation-drawer .pdm-edit-table td{text-align:center;vertical-align:middle}.pdm-material-relation-main-table th:nth-child(1){width:22%}.pdm-material-relation-main-table th:nth-child(2){width:25%}.pdm-material-relation-main-table th:nth-child(3){width:24%}.pdm-material-relation-main-table th:nth-child(4){width:15%}.pdm-material-relation-main-table th:nth-child(5){width:14%}
.pdm-material-relation-main-table tbody tr{height:30px;cursor:pointer}.pdm-material-relation-main-table tbody tr.is-selected td{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-material-relation-main-table td{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.pdm-material-relation-status{display:inline-flex;padding:1px 5px;border-radius:999px;background:var(--pdm-surface-muted);color:var(--pdm-muted);white-space:nowrap}.pdm-material-relation-status.is-已核对{background:var(--pdm-green-soft);color:var(--pdm-green)}.pdm-material-relation-status.is-待核对{background:var(--pdm-orange-soft);color:var(--pdm-orange)}
.pdm-material-relation-empty{display:grid;min-height:180px;place-content:center;gap:7px;text-align:center}.pdm-material-relation-empty span{color:var(--pdm-muted)}
.pdm-material-relation-groups{display:grid;min-height:0;flex:1;grid-auto-rows:max-content;align-content:start;gap:10px;padding:10px}
.pdm-material-relation-group{display:grid;gap:8px;overflow:hidden;padding:10px;border:1px solid var(--pdm-border);border-radius:6px}.pdm-material-relation-group.is-incomplete{border-color:var(--pdm-warning-highlight);box-shadow:inset 3px 0 var(--pdm-warning-highlight)}
.pdm-material-relation-group-title{display:flex;align-items:center;justify-content:space-between;gap:8px}.pdm-material-relation-group-title>div:first-child{display:flex;min-width:0;align-items:center;gap:7px}.pdm-material-relation-group-title strong{flex:0 0 auto;white-space:nowrap}.pdm-material-relation-group-title span{min-width:0;overflow:hidden;color:var(--pdm-muted);font-size:11px;text-overflow:ellipsis;white-space:nowrap}.pdm-material-relation-group-actions{display:flex;min-width:0;flex:0 1 auto;align-items:center;gap:6px}.pdm-material-relation-group-title em{padding:1px 6px;border-radius:999px;background:var(--pdm-surface-muted);color:var(--pdm-text-soft);font-size:11px;font-style:normal;white-space:nowrap}
.pdm-material-relation-option-list{max-width:100%;max-height:260px;overflow-y:auto;overflow-x:hidden;scrollbar-gutter:stable;border:1px solid var(--pdm-border);border-radius:5px}.pdm-material-relation-option-list table{width:100%;min-width:0;table-layout:fixed}.pdm-material-relation-option-list thead th{position:sticky;top:0;z-index:2;background:var(--pdm-table-header)}.pdm-material-relation-option-list th:first-child{width:48px}.pdm-material-relation-option-list th:nth-child(2){width:22%}.pdm-material-relation-option-list th:nth-child(3){width:18%}.pdm-material-relation-option-list th:nth-child(4){width:14%}.pdm-material-relation-option-list th:nth-child(5){width:25%}.pdm-material-relation-option-list th:nth-child(6){width:13%}.pdm-material-relation-option-list tbody tr{height:30px;cursor:pointer}.pdm-material-relation-option-list tbody tr.is-selected td{background:var(--pdm-theme-accent-soft)}.pdm-material-relation-option-list tbody tr.is-preferred td{background:var(--pdm-green-soft);color:var(--pdm-green)}.pdm-material-relation-option-list tbody tr.is-selected.is-preferred td{background:var(--pdm-green-soft)}.pdm-material-relation-option-list td{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-material-relation-option-list td:first-child input{position:relative;z-index:1;display:block;box-sizing:border-box;width:16px!important;min-width:16px!important;max-width:16px!important;height:16px!important;min-height:16px!important;max-height:16px!important;margin:0 auto;padding:0}.pdm-material-relation-preferred{display:inline-flex;margin-right:4px;padding:0 4px;border-radius:4px;background:var(--pdm-green);color:var(--pdm-surface);font-size:11px;font-weight:600;line-height:16px;vertical-align:middle}
.pdm-material-relation-group-button{box-sizing:border-box;width:auto!important;min-width:80px!important;max-width:none!important;height:var(--pdm-button-default)!important;min-height:var(--pdm-button-default)!important;max-height:var(--pdm-button-default)!important;justify-content:center;padding:0 6px;white-space:nowrap}.pdm-material-relation-none-button{border:1px solid var(--pdm-danger);border-radius:5px;background:var(--pdm-danger);color:var(--pdm-surface);line-height:28px;cursor:pointer}.pdm-material-relation-none-button:hover,.pdm-material-relation-none-button:focus-visible{filter:brightness(.92);outline:2px solid color-mix(in srgb,var(--pdm-danger) 25%,transparent);outline-offset:1px}.pdm-material-relation-none-button:disabled{filter:none;opacity:.45;cursor:not-allowed}.pdm-material-relation-no-accessory{display:flex;min-width:0;align-items:center;gap:5px;color:var(--pdm-text-soft)}.pdm-material-relation-no-accessory>span{flex:0 0 auto}.pdm-material-relation-no-accessory input{box-sizing:border-box;width:110px;min-width:70px;height:30px;padding:3px 7px;border:1px solid var(--pdm-border);border-radius:5px;background:var(--pdm-surface);color:var(--pdm-text)}.pdm-material-relation-no-accessory input:disabled{background:var(--pdm-table-header);color:var(--pdm-muted)}
.pdm-material-relation-help-text { color: var(--pdm-muted); }
.pdm-material-relation-pane .pdm-relation-toolbar { padding: 10px 10px 0; gap: 6px; flex-wrap: wrap; }
.pdm-relation-toolbar__combinations,
.pdm-relation-toolbar__actions { display: flex; align-items: center; gap: 6px; }
.pdm-relation-toolbar__combinations { flex-wrap: wrap; }
.pdm-relation-toolbar__actions { margin-inline-start: auto; }
@media(max-width:900px){.pdm-material-relation-workspace{grid-template-columns:1fr;grid-template-rows:minmax(180px,.8fr) minmax(240px,1.2fr)}}
.pdm-bom-issue-stale{margin:0;padding:9px 11px;border-radius:6px;background:var(--pdm-surface-muted);color:var(--pdm-text-soft);line-height:1.4}
.pdm-bom-kit-chip{display:inline-block;margin-right:4px;padding:1px 4px;border-radius:4px;background:var(--pdm-theme-accent-soft-strong);color:var(--pdm-green);font-size:11px;font-weight:600;vertical-align:middle}.pdm-kit-reference-dialog{width:min(1180px,calc(100vw - 32px))}.pdm-reference-kind-switch{display:flex;gap:8px;padding:12px 18px 0}.pdm-reference-kind-switch .pdm-secondary-action.is-active{border-color:var(--pdm-theme-accent);background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-kit-reference-dialog .pdm-material-reference-search{justify-content:space-between}.pdm-kit-quantity{display:flex;align-items:center;gap:7px;color:var(--pdm-muted)}.pdm-kit-quantity input{width:100px}.pdm-kit-reference-body{display:grid;min-height:0;flex:1;grid-template-columns:minmax(280px,.8fr) minmax(0,1.4fr);gap:12px;padding:0 18px 16px}.pdm-kit-reference-list{min-height:0;border:1px solid var(--pdm-border);border-radius:7px}.pdm-kit-reference-list tr{cursor:pointer}.pdm-kit-reference-list tr.is-selected td{background:var(--pdm-theme-accent-soft); color:var(--pdm-text)}.pdm-kit-component-options{min-height:0;overflow:auto;padding:12px;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-table-header)}.pdm-kit-component-options h4,.pdm-kit-component-options p{margin:0}.pdm-kit-component-options p{margin-top:4px;color:var(--pdm-muted)}.pdm-kit-component-options>label{display:flex;margin-top:9px;padding:9px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface);align-items:flex-start;gap:9px}.pdm-kit-component-options>label.is-required{border-color:var(--pdm-green-border);background:var(--pdm-green-soft)}.pdm-kit-component-options>label span{display:grid;min-width:0;gap:3px}.pdm-kit-component-options>label small{color:var(--pdm-muted)}@media(max-width:760px){.pdm-kit-reference-body{grid-template-columns:1fr}}
.pdm-u9-bom-dialog>p{padding:0 16px}.pdm-u9-bom-dialog .pdm-reconciliation-table{table-layout:fixed;width:100%}.pdm-u9-bom-dialog .pdm-reconciliation-table th{width:auto}.pdm-u9-bom-dialog .pdm-reconciliation-table th:first-child{width:60px}.pdm-u9-bom-dialog footer{justify-content:flex-end;padding:12px 16px}.pdm-u9-bom-dialog footer button{width:auto;min-width:80px;max-width:none;height:var(--pdm-button-large);padding:0 12px;white-space:nowrap}
.pdm-bom-manager-panel :deep(.pdm-bom-table th),
.pdm-bom-manager-panel :deep(.pdm-bom-table td) { min-width: 0; overflow: hidden; text-overflow: ellipsis; padding-left: 2px; padding-right: 2px; }

.pdm-bom-manager-panel :deep(.pdm-bom-row-actions) { flex-wrap: nowrap; gap: 2px; }
.pdm-bom-manager-panel :deep(.pdm-bom-table tr:is(.is-quick-entry,.is-entry-pending)>td :is(input:not([type=checkbox],.el-input__inner),select,textarea):not(:disabled):not([readonly])){box-sizing:border-box;border:1px solid var(--pdm-border)!important;box-shadow:none!important}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr:is(.is-quick-entry,.is-entry-pending)>td :is(input:not([type=checkbox],.el-input__inner),select,textarea):focus){border-color:var(--pdm-theme-accent)!important}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr.is-quick-entry) {
  --pdm-bom-entry-border: color-mix(in srgb, var(--pdm-container-border, var(--pdm-border)) 78%, var(--pdm-text));
}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr.is-quick-entry > td :is(input:not([type=checkbox], .el-input__inner), select, textarea):not(:disabled, [readonly], :hover, :focus, [aria-invalid="true"]):not(.is-error *)) {
  --pdm-container-border: var(--pdm-bom-entry-border);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr.is-quick-entry > td .el-input:not(.is-disabled):not(.is-error *)) {
  --el-input-border-color: var(--pdm-bom-entry-border);
}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr.is-entry-matched>td :is(input:not([type=checkbox],.el-input__inner),select,textarea):not(:focus)){border-color:transparent!important;box-shadow:none!important}
.pdm-bom-manager-panel :deep(.pdm-bom-table tr.is-entry-matched>td :is(input:not([type=checkbox],.el-input__inner),select,textarea):focus){box-sizing:border-box;border:1px solid var(--pdm-theme-accent)!important;box-shadow:none!important}

.pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) {
  display: grid !important;
  grid-template-columns: minmax(0, 1fr) auto;
  padding-inline-end: 6px !important;
  overflow: visible;
}
.pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) > .pdm-bom-filters {
  grid-area: 1 / 1;
  align-items: center;
}
.pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) > .pdm-bom-version-picker { grid-area: 1 / 2; }
.pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) > .pdm-bom-selection-actions {
  grid-area: 2 / 1 / 3 / -1;
  min-width: 0;
  overflow-x: auto;
  padding-block: 3px;
}
.pdm-bom-material-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--pdm-control-gap);
}
.pdm-bom-material-actions:has(> .is-danger) {
  width: var(--pdm-bom-search-width);
}
.pdm-bom-selection-actions:focus-visible {
  outline: 2px solid var(--pdm-theme-accent);
  outline-offset: -2px;
}
@layer pdm-button-sizing {
  :root body .pdm-bom-selection-toolbar.is-category-bom > .pdm-bom-selection-actions {
    flex-wrap: wrap !important;
    height: auto !important;
  }
  :root body .pdm-bom-selection-toolbar.is-category-bom > .pdm-bom-selection-actions > * {
    flex-shrink: 0 !important;
  }
}
.pdm-bom-publish-actions {
  display: inline-flex;
  align-items: center;
  gap: var(--pdm-control-gap);
  margin-inline-start: auto;
  flex-wrap: wrap;
  max-width: 100%;
  justify-content: flex-end;
}
.pdm-bom-publish-actions > select {
  min-width: 132px;
  text-align: center;
}
:root body .pdm-bom-row-actions .pdm-bom-row-drag-handle {
  border: 0 !important;
  background: transparent !important;
  box-shadow: none !important;
  outline: none;
}
:root body .pdm-bom-row-actions .pdm-bom-row-drag-handle:not(.is-disabled):is(:hover, :active) {
  background: var(--pdm-theme-accent-soft) !important;
}
@media (max-width: 1100px) {
  .pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) { grid-template-columns: minmax(0, 1fr); }
  .pdm-bom-selection-toolbar.is-category-bom:not(.is-release-comparison) > .pdm-bom-version-picker { grid-area: 3 / 1; }
}

.pdm-bom-manager-panel .pdm-bom-summary-actions {
  min-height: 0 !important;
  padding-block: 2px !important;
  margin-block: 0 !important;
}
.pdm-bom-manager-panel .pdm-bom-summary-actions .pdm-bom-comparison-filters > button {
  height: 28px !important;
  min-height: 28px !important;
}
.pdm-bom-selection-toolbar.is-category-bom > .pdm-bom-version-picker { justify-self: end; }
/* 字段校验标记与料号操作共用浅黄底色。 */
.pdm-bom-manager-panel {
  --pdm-bom-field-issue-fill: color-mix(in srgb, #ffdf43 32%, var(--pdm-surface));
}
.pdm-bom-manager-panel :deep(.pdm-bom-table td:is([data-field-issue], :has(> .pdm-bom-brand-empty)) :is(
  .pdm-bom-cell-value:not(:has(> .pdm-bom-code-text)),
  .pdm-bom-cell-edit:not(:has(> .pdm-bom-code-text)),
  .pdm-bom-kind,
  .pdm-bom-code-text,
  .pdm-material-code-action,
  .pdm-material-code-state
)) {
  display: inline-block;
  box-sizing: border-box;
  inline-size: fit-content;
  min-inline-size: 0;
  max-inline-size: calc(100% - 4px);
  flex: 0 1 auto;
  margin-inline: auto;
  padding-inline: 4px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  vertical-align: middle;
  border-radius: 3px;
  background-color: var(--pdm-bom-field-issue-fill) !important;
}
</style>

<style>
.bom-relation-impact .el-message-box__message{white-space:pre-line;max-height:50vh;overflow:auto}
.pdm-material-relation-option-list td small{display:block;color:var(--pdm-muted)}
</style>
