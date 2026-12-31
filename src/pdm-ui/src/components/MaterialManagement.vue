<script setup lang="ts">
import { actionColumnTooltip } from '../tableActionTooltip'
import PersonName from './PersonName.vue'
import ApprovalNoteEditor from './ApprovalNoteEditor.vue'
import { userErrorMessage } from '../userErrorMessage'
import MaterialBrandSelect from './MaterialBrandSelect.vue'
import MaterialBrandLibrary from './MaterialBrandLibrary.vue'
const brandLibraryOpen = ref(false)
import SearchField from './SearchField.vue'
import ObjectInspector from './ObjectInspector.vue'
import MoreActions from './MoreActions.vue'
import { rememberedTab } from '../pagePreference'
import { projectHeaderHtml, projectHeaderCss } from '../exportFormat'
import { clearGlobalStatus, ElMessage } from '../statusMessage'
import { copyText } from '../copyText'
import { ElMessageBox } from 'element-plus'
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import MaterialEditorDialog from './MaterialEditorDialog.vue'
import { materialImageLimit } from '../materialImages'
import { formatMaterialReferencePrice } from '../materialPrice'
import MaterialInventory from './MaterialInventory.vue'
import BomHeaderMaterialDirectory from './BomHeaderMaterialDirectory.vue'
import MaterialRelationDirectory from './MaterialRelationDirectory.vue'
import { relationMains } from '../materialRelationMains'
import CategoryNavigation from './CategoryNavigation.vue'
import { buildCategoryTree, type CategoryTreeNode } from '../materialCategoryTree'
import EngineeringKitLibrary from './EngineeringKitLibrary.vue'
import {
  archiveMaterial,
  approveMaterial,
  changeApprovedMaterial,
  classifyU9Material,
  createMaterialSyncBatch,
  createMaterial,
  deleteMaterial,
  downloadMaterialAttachment,
  executeMaterialSyncTask,
  getMaterialSyncBatch,
  getMaterialRemovalReadiness,
  getMaterialNumberingSettings,
  getMaterialApprovalRules,
  getMaterialDuplicateRules,
  listMaterialCategories,
  listMaterialAttachments,
  listMaterialBrands,
  listMaterialCodeApplications,
  listMaterialPage,
  listPendingMasterMaterials,
  listMaterialInventory,
  listMaterialRelationTemplates,
  listMaterialSyncTasks,
  listMaterialSyncBatches,
  importMaterials,
  materialAttachmentObjectUrl,
  PdmApiError,
  previewMaterialImport,
  queryU9Material,
  refreshMaterialInventory,
  reactivateMaterial,
  reconcileMaterialMaster,
  rejectMaterial,
  decideMaterialCodeApplication,
  saveMaterialCategory,
  setMaterialCover,
  updateMaterial,
  updateMaterialApprovalRules,
  updateMaterialDuplicateRules,
  updateMaterialNumberingSettings,
  uploadMaterialAttachment,
} from '../api'
import type {
  MaterialAttachment,
  MaterialAttachmentKind,
  MaterialApprovalRule,
  MaterialCategory,
  MaterialCodeApplication,
  MaterialImportPreview,
  MaterialKind,
  MaterialDuplicateField,
  MaterialDuplicateRule,
  MaterialRemovalReadiness,
  MaterialRelationTemplate,
  MaterialSyncBatch,
  MaterialSupplyMode,
  MaterialSyncTask,
  PdmMaterial,
  SaveMaterialInput,
} from '../types'
import { downloadMaterialImportTemplate } from '../materialImportWorkbook'
import { u9UnitLabel, u9UnitOptions } from '../u9Units'
import { useUserDisplayName } from '../userDisplay'
import { currentMaterialSyncTasks } from '../materialWorkflow'

const displayUserName = useUserDisplayName()

const props = withDefaults(defineProps<{
  token: string
  canEdit: boolean
  canCreate?: boolean
  canApprove: boolean
  canDecideMaterialCode?: boolean
  canApproveMaterialNode?: boolean
  canManageIntegration: boolean
  canReceiveNotices?: boolean
  requestedTab?: string
  canViewRelations?: boolean
  canManageValidation?: boolean
  canManageRelations?: boolean
  canPublishRelations?: boolean
  canChangeRelationActivity?: boolean
  canDeleteRelationDrafts?: boolean
  canDeleteKitDrafts?: boolean
  canManageKits?: boolean
  canViewKits?: boolean
  canViewBomHeaders?: boolean
  active?: boolean
}>(), { canCreate: false, canDecideMaterialCode: false, canReceiveNotices: false, requestedTab: 'materials', canViewRelations: false, canManageRelations: false, canPublishRelations: false, canManageKits: false })
const emit = defineEmits<{ noticeCountsChange: [counts: { syncTasks: number; codeApprovals: number }] }>()
const canCreateMaterial = computed(() => props.canCreate || props.canEdit)

const activeTab = rememberedTab<string>('materials.tab', 'materials', ['materials','inventory','relations','kits','bom-headers','code-approvals','numbering-settings','rules'])
const canViewMaterialTab = (tab: string) => tab === 'relations' ? props.canViewRelations
  : tab === 'kits' ? props.canViewKits || props.canManageKits
  : tab === 'bom-headers' ? props.canViewBomHeaders
  : tab === 'numbering-settings' ? props.canManageIntegration
  : ['materials', 'inventory', 'code-approvals', 'rules'].includes(tab)
watch(() => [props.canViewRelations, props.canViewKits, props.canManageKits, props.canViewBomHeaders, props.canManageIntegration], () => {
  if (!canViewMaterialTab(activeTab.value)) activeTab.value = 'materials'
}, { flush: 'sync' })
const inventoryRequestedMaterialCode = ref('')
const inventoryRequestKey = ref(0)
const rowInventoryLoading = reactive<Record<string, boolean>>({})
const queryingInventory = ref(false)
const rowInventoryErrors = reactive<Record<string, string>>({})
const rowInventoryResults = reactive<Record<string, { quantity: number; detailCount: number; refreshedAt?: string | null }>>({})
const categoryNavCollapsed = ref(false)
const loading = ref(false)
const reactivatingMaterial = ref(false)
const saving = ref(false)
const syncingTaskId = ref<string | null>(null)
const queryingU9 = ref(false)
type U9ValidationStatus = 'Matched' | 'SpecificationMismatch' | 'NotFound'
interface U9ValidationResult {
  status: U9ValidationStatus
  message: string
  u9Specification?: string | null
  removalLabel: string
}
const u9ValidationResults = reactive<Record<string, U9ValidationResult>>({})
const materials = ref<PdmMaterial[]>([])
const materialTotal = ref(0)
const materialPageLoading = ref(false)
const materialPageFailed = ref(false)
const categories = ref<MaterialCategory[]>([])
const tasks = ref<MaterialSyncTask[]>([])
type SyncTaskSelectionTable = { clearSelection: () => void }
const syncTaskSelectionTables = ref<SyncTaskSelectionTable[]>([])
const selectedSyncTasks = ref<MaterialSyncTask[]>([])
const batchSyncingTasks = ref(false)
type MaterialCodeApprovalRow = Omit<MaterialCodeApplication, 'applicationType'> & {
  applicationType: MaterialCodeApplication['applicationType'] | 'MaterialMaster'
  groupedApplications?: MaterialCodeApplication[]
  masterMaterial?: PdmMaterial
}
type MaterialCodeWorkflowRow = {
  id: string
  approval?: MaterialCodeApprovalRow
  syncTask?: MaterialSyncTask
}
type MaterialCodeHistoryRow = MaterialCodeWorkflowRow & { completedAt: number }
const codeApplications = ref<MaterialCodeApplication[]>([])
const codeApplicationsLoading = ref(false)
const codeApplicationsLoaded = ref(false)
const pendingMasterMaterials = ref<PdmMaterial[]>([])
const masterApprovalMaterials = computed(() => {
  const applicationMaterials = new Set(codeApplications.value.map(item => item.materialId))
  return pendingMasterMaterials.value.filter(item => item.approvalStatus === 'Draft' && !item.isArchived
    && !applicationMaterials.has(item.id) && !item.sourceBomItemId)
})
const codeApprovalWorkTabs = [
  { name: 'pending', label: '当前处理', title: '料号审批与U9C同步' },
  { name: 'nonstandard', label: '非标件审批', title: '非标件料号审批与U9C同步' },
] as const
type CodeApprovalWorkTab = typeof codeApprovalWorkTabs[number]['name']
const codeApprovalView = ref<CodeApprovalWorkTab | 'history'>('pending')
watch([activeTab, codeApprovalView], clearGlobalStatus, { flush: 'sync' })
const workflowPageSize = 50
const pendingApprovalPage = ref(1)
const pendingSyncPage = ref(1)
const historyWorkflowPage = ref(1)
const decidingApplicationId = ref<string | null>(null)
const selectedCodeApplications = ref<MaterialCodeApprovalRow[]>([])
const batchDecidingApplications = ref(false)
type WorkflowResultLevel = 'success' | 'warning' | 'error'
const query = ref('')
const codeFilter = ref('')
const nameFilter = ref('')
const specificationFilter = ref('')
const brandFilter = ref('')
const brandFilterOptions = ref<string[]>([])
const brandFilterLoading = ref(false)
const showArchived = ref(false)
const appliedQuery = ref('')
const appliedCodeFilter = ref('')
const appliedNameFilter = ref('')
const appliedSpecificationFilter = ref('')
const appliedBrandFilter = ref('')
const appliedShowArchived = ref(false)
const pageSize = ref(50)
const currentPage = ref(1)
// 默认按创建时间由近到远（新→旧）排列，用户点击表头可切换或取消排序。
type MaterialSortBy = 'materialCode' | 'name' | 'specification' | 'brand' | 'createdBy' | 'createdAt'
const materialSortBy = ref<MaterialSortBy | undefined>('createdAt')
const createdAtOrder = ref<'asc' | 'desc' | undefined>('desc')
const editorOpen = ref(false)
const editorError = ref('')
const editingId = ref<string | null>(null)
const editorInitialTab = ref<'material' | 'relations'>('material')
const materialRelations = ref<MaterialRelationTemplate[]>([])
const editorAttachments = ref<MaterialAttachment[]>([])
const uploadingAttachmentKind = ref<MaterialAttachmentKind | null>(null)
const attachmentUploadProgress = ref(0)
const coverUrl = ref('')
const attachmentViewerOpen = ref(false)
const attachmentViewerLoading = ref(false)
const attachmentViewerMaterial = ref<PdmMaterial | null>(null)
const attachmentViewerKind = ref<MaterialAttachmentKind>('Model3D')
const attachmentViewerItems = ref<MaterialAttachment[]>([])
const selectedMaterials = ref<PdmMaterial[]>([])
const batchEditorOpen = ref(false)
const importDialogOpen = ref(false)
const importFileInput = ref<HTMLInputElement | null>(null)
const importFile = ref<File | null>(null)
const importPreview = ref<MaterialImportPreview | null>(null)
const importPreviewing = ref(false)
const importingMaterials = ref(false)
type BatchEditableField = 'supplyMode' | 'unitCode' | 'specification' | 'material' | 'brand' | 'surfaceTreatment' | 'remark'
const batchFields = ref<BatchEditableField[]>([])
const batchForm = reactive({
  supplyMode: 'Purchase' as MaterialSupplyMode,
  unitCode: '001',
  specification: '',
  material: '',
  brand: '',
  surfaceTreatment: '',
  remark: '',
})

function openMaterialImport() {
  importFile.value = null
  importPreview.value = null
  importDialogOpen.value = true
}

function downloadImportTemplate() {
  downloadMaterialImportTemplate(categories.value)
  ElMessage.success('料品批量导入模板已下载')
}

async function selectImportFile(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0] ?? null
  input.value = ''
  importFile.value = file
  importPreview.value = null
  if (!file) return
  if (!file.name.toLowerCase().endsWith('.xlsx')) return ElMessage.warning('请选择.xlsx格式的Excel文件')
  if (file.size > 10 * 1024 * 1024) return ElMessage.warning('Excel文件不能超过10MB')
  importPreviewing.value = true
  try {
    importPreview.value = await previewMaterialImport(file, props.token)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'Excel预检失败')
  } finally { importPreviewing.value = false }
}

async function confirmMaterialImport() {
  if (!importFile.value || !importPreview.value || importPreview.value.errorCount > 0) return
  try {
    await ElMessageBox.confirm(`确认导入 ${importPreview.value.validCount} 项料品？全部生成草稿，标准化审核通过后才会同步 U9C。`, '确认批量导入', { type: 'warning', confirmButtonText: '确认导入', cancelButtonText: '取消' })
    importingMaterials.value = true
    const result = await importMaterials(importFile.value, props.token)
    importDialogOpen.value = false
    ElMessage.success(`已生成 ${result.importedCount} 项料品草稿，可在「料号审批」查看待审核记录`)
    await load()
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '料品批量导入失败')
  } finally { importingMaterials.value = false }
}
const previewTask = ref<MaterialSyncTask | null>(null)
const previewOpen = ref(false)
const selectedMaterialCategoryCode = ref('')
const selectedCategoryCode = ref<string | null>(null)
const categoryCreating = ref(false)
const numberingStartSequence = ref(1000000)
const savingNumberingSettings = ref(false)
const approvalRules = ref<MaterialApprovalRule[]>([])
const duplicateRules = ref<MaterialDuplicateRule[]>([])
const savingMaterialRules = ref(false)
const duplicateFieldOptions: Array<{ value: MaterialDuplicateField; label: string }> = [
  { value: 'Name', label: '名称' },
  { value: 'Specification', label: '型号' },
  { value: 'Brand', label: '品牌' },
]
const categoryDraft = reactive<MaterialCategory>({
  code: '', name: '', parentCode: null, u9CategoryId: null, pdmKind: null, defaultSupplyMode: 'Purchase',
  allowCreate: false, isVisible: true, isActive: true, numberPrefix: '', sequenceLength: 7, counterScope: '',
  sortOrder: 0, updatedBy: '', updatedAt: '', rowVersion: 0,
  currentSequence: 0,
})
const applicationWorkflowCompleted = (application: MaterialCodeApplication) => application.status === 'Rejected' || application.status === 'Withdrawn'
  || application.status === 'Approved' && application.workflowState === 'Completed'
const approvedApplicationsAwaitingSync = computed(() => codeApplications.value
  .filter(application => application.status === 'Approved' && !applicationWorkflowCompleted(application)))
const applicationsForSyncTask = (task: MaterialSyncTask) => approvedApplicationsAwaitingSync.value
  .filter(application => application.materialId === task.materialId)
const currentSynchronizationTasks = computed(() => {
  return currentMaterialSyncTasks(tasks.value, codeApplications.value).sort((left, right) => {
    const leftCode = left.materialCode?.trim() ?? ''
    const rightCode = right.materialCode?.trim() ?? ''
    if (!leftCode || !rightCode) return leftCode ? -1 : rightCode ? 1 : 0
    return leftCode.localeCompare(rightCode, undefined, { numeric: true })
  })
})
const executableSyncStatuses = new Set<MaterialSyncTask['status']>(['PreviewReady', 'Failed', 'NeedsReview'])
const selectedExecutableSyncTasks = computed(() => {
  const selectedIds = new Set(selectedSyncTasks.value.map(task => task.id))
  return currentSynchronizationTasks.value.filter(task => selectedIds.has(task.id) && executableSyncStatuses.has(task.status))
})
const syncTaskNoticeCount = computed(() => currentSynchronizationTasks.value.length)
// A node grant only enables rows already authorized by the server. U9 synchronization is separate.
const showCodeDecisions = computed(() => props.canApproveMaterialNode || props.canDecideMaterialCode || props.canApprove)
const codeApprovalNoticeCount = computed(() => codeApplications.value.filter(application => application.status === 'Pending' && application.applicationType !== 'BomHeader' && (application.canDecide ?? props.canDecideMaterialCode)).length + (props.canApprove ? masterApprovalMaterials.value.length : 0))
const currentWorkCount = computed(() => currentCodeWorkflowRows.value.length)
const historyCodeApplicationRows = computed(() => codeApplications.value.filter(application => application.applicationType !== 'BomHeader' && applicationWorkflowCompleted(application)))
const historyCodeWorkflowRows = computed<MaterialCodeHistoryRow[]>(() => {
  const awaitingSync = new Set(approvedApplicationsAwaitingSync.value.map(application => application.materialId))
  const syncTasksByMaterial = new Map<string, { syncTask: MaterialSyncTask; completedAt: number }>()
  for (const task of tasks.value) {
    if (task.status !== 'Succeeded' || awaitingSync.has(task.materialId)) continue
    // The repository stamps UpdatedAt when the task transitions to Succeeded.
    const completedAt = workflowTimestamp(task.updatedAt)
    const previous = syncTasksByMaterial.get(task.materialId)
    if (!previous || completedAt > previous.completedAt) syncTasksByMaterial.set(task.materialId, { syncTask: task, completedAt })
  }
  const rows: MaterialCodeHistoryRow[] = historyCodeApplicationRows.value
    .map(approval => ({ approval, completedAt: workflowTimestamp(approval.decidedAt) }))
    .sort((left, right) => right.completedAt - left.completedAt)
    .map(({ approval, completedAt }) => {
      const sync = approval.status === 'Approved' && approval.materialId ? syncTasksByMaterial.get(approval.materialId) : undefined
      if (!sync) return { id: `approval:${approval.id}`, approval, completedAt }
      syncTasksByMaterial.delete(sync.syncTask.materialId)
      return { id: `approval:${approval.id}`, approval, syncTask: sync.syncTask, completedAt: Math.max(completedAt, sync.completedAt) }
    })
  for (const sync of syncTasksByMaterial.values()) rows.push({ id: `sync:${sync.syncTask.id}`, ...sync })
  return rows.sort((left, right) => right.completedAt - left.completedAt)
})
const historyWorkCount = computed(() => historyCodeWorkflowRows.value.length)
const pagedHistoryCodeWorkflowRows = computed(() => historyCodeWorkflowRows.value.slice(
  (historyWorkflowPage.value - 1) * workflowPageSize,
  historyWorkflowPage.value * workflowPageSize,
))
watch([syncTaskNoticeCount, codeApprovalNoticeCount, codeApplicationsLoaded, () => props.canReceiveNotices], ([syncTasks, codeApprovals, loaded, enabled]) => {
  if (!loaded) return
  emit('noticeCountsChange', { syncTasks: enabled ? syncTasks : 0, codeApprovals: enabled ? codeApprovals : 0 })
}, { immediate: true })

const emptyForm = (): SaveMaterialInput => ({
  materialCode: '', name: '', kind: 'Electrical', categoryCode: '', supplyMode: 'Purchase', unitCode: '001',
  specification: '', material: '', remark: '', brand: '', surfaceTreatment: '', purchaseLink: '', weight: null, weightUnit: 'kg',
  selectionAdvice: '', referencePrice: null, model3DLink: '', documentLink: '', isRecommended: false,
})
const form = reactive<SaveMaterialInput>(emptyForm())

const pagedMaterials = computed(() => materials.value)
const materialTable = ref<{ setScrollTop: (top: number) => void; clearSort: () => void; clearSelection: () => void; toggleRowSelection: (row: PdmMaterial, selected: boolean) => void } | null>(null)
const isPendingMaterial = (item: PdmMaterial) => item.approvalStatus === 'Draft' && !item.isArchived
const pageDrafts = computed(() => pagedMaterials.value.filter(isPendingMaterial))
function selectPageDrafts() {
  materialTable.value?.clearSelection()
  for (const item of pageDrafts.value) materialTable.value?.toggleRowSelection(item, true)
}
const materialRowClass = ({ row }: { row: PdmMaterial }) => [isPendingMaterial(row) ? 'is-pending-material' : '', inspectionOpen.value && inspection.value?.id === row.id ? 'is-inspected' : ''].filter(Boolean).join(' ')
function compareMaterials(left: PdmMaterial, right: PdmMaterial) {
  const sortBy = materialSortBy.value
  if (sortBy && createdAtOrder.value) {
    const value = (item: PdmMaterial) => sortBy === 'createdAt' ? Date.parse(item.createdAt) : item[sortBy] ?? ''
    const comparison = typeof value(left) === 'number'
      ? Number(value(left)) - Number(value(right))
      : String(value(left)).localeCompare(String(value(right)), 'zh-CN')
    return comparison * (createdAtOrder.value === 'asc' ? 1 : -1) || left.materialCode.localeCompare(right.materialCode)
  }
  return Number(isPendingMaterial(right)) - Number(isPendingMaterial(left))
    || (isPendingMaterial(left) && isPendingMaterial(right) ? Date.parse(right.createdAt) - Date.parse(left.createdAt) : 0)
    || Number(Boolean(right.isRecommended)) - Number(Boolean(left.isRecommended))
    || right.referenceCount - left.referenceCount || left.materialCode.localeCompare(right.materialCode)
}

const brandOptions = computed(() => [...new Set(materials.value.map(item => item.brand?.trim()).filter((brand): brand is string => Boolean(brand)))].sort((left, right) => left.localeCompare(right, 'zh-CN')))

let brandFilterLoadVersion = 0
async function loadBrandFilterOptions(query: string) {
  const version = ++brandFilterLoadVersion
  brandFilterLoading.value = true
  try {
    const brands = await listMaterialBrands(props.token, query)
    if (version === brandFilterLoadVersion) brandFilterOptions.value = brands
  } catch {
    if (version === brandFilterLoadVersion) {
      brandFilterOptions.value = []
      ElMessage.warning('品牌候选查询失败，请重新输入或打开筛选重试')
    }
  } finally {
    if (version === brandFilterLoadVersion) brandFilterLoading.value = false
  }
}
function openBrandFilter(visible: boolean) {
  if (visible) void loadBrandFilterOptions('')
}

type MaterialCategoryNode = CategoryTreeNode<MaterialCategory>
const categoryTree = computed(() => buildCategoryTree(categories.value))
const materialCategoryTree = computed(() => {
  return buildCategoryTree(categories.value.filter(category => category.isVisible && category.isActive))
})
type BrowseCategoryNode = { id: string; label: string; children: BrowseCategoryNode[] }
const materialCategoryNodes = computed(() => {
  const map = (items: MaterialCategoryNode[]): BrowseCategoryNode[] => items.map(item => ({ id: item.code, label: `${item.code} ${item.name}`, children: map(item.children) }))
  return map(materialCategoryTree.value)
})
const creatableCategories = computed(() => categories.value.filter(category => category.allowCreate && category.isVisible && category.isActive && category.pdmKind))
const defaultStandardApprovalCategoryCode = computed(() => creatableCategories.value.some(category => category.code === '0102')
  ? '0102'
  : creatableCategories.value[0]?.code ?? '')
const codeApplicationCategoryOverrides = reactive<Record<string, string>>({})

const syncLabels: Record<string, string> = {
  NotQueued: '未排队', PreviewReady: '待同步', Pending: '同步中', Succeeded: '已同步', Failed: '同步失败', NeedsReview: '待复核', Superseded: '已废止',
}
const workflowLabels: Record<string, string> = {
  PendingMaterialSync: '待同步料品', MaterialSyncFailed: '料品同步失败', PendingBomSync: '待同步A1 BOM', BomSyncFailed: 'A1 BOM同步失败',
}
const bomHeaderLabels: Record<string, string> = { Master: '项目主BOM', Standard: '标准件BOM', NonStandard: '非标件BOM', Electrical: '电气件BOM' }
const pendingCodeApplicationRows = computed<MaterialCodeApprovalRow[]>(() => [
  ...codeApplications.value.filter(application => application.status === 'Pending' && application.applicationType !== 'BomHeader'),
  ...masterApprovalMaterials.value.map(material => ({
    id: `master:${material.id}`, projectId: '', applicationType: 'MaterialMaster' as const, status: 'Pending' as const,
    requestedBy: material.createdBy, requestedAt: material.createdAt, rowVersion: material.rowVersion,
    materialId: material.id, materialCode: material.materialCode, categoryCode: material.categoryCode,
    applicationName: material.name, specification: material.specification, brand: material.brand, remark: material.remark,
    workflowState: 'PendingApproval' as const, masterMaterial: material,
  })),
])
const currentCodeWorkflowRows = computed<MaterialCodeWorkflowRow[]>(() => {
  const pendingRows = pendingCodeApplicationRows.value.map(approval => ({ id: `approval:${approval.id}`, approval }))
  const pendingMaterialIds = new Set(pendingCodeApplicationRows.value.map(approval => approval.materialId))
  const approvedByMaterial = new Map(approvedApplicationsAwaitingSync.value.map(approval => [approval.materialId, approval]))
  const syncRows = currentSynchronizationTasks.value
    .filter(task => !pendingMaterialIds.has(task.materialId))
    .map(task => ({ id: `sync:${task.id}`, approval: approvedByMaterial.get(task.materialId), syncTask: task }))
  return [...pendingRows, ...syncRows].sort((left, right) => {
    const leftPending = left.approval?.status === 'Pending' ? 0 : 1
    const rightPending = right.approval?.status === 'Pending' ? 0 : 1
    if (leftPending !== rightPending) return leftPending - rightPending
    return workflowRowMaterialCode(left).localeCompare(workflowRowMaterialCode(right), undefined, { numeric: true })
  })
})
const categoryKinds = computed(() => new Map(categories.value.map(category => [category.code, category.pdmKind])))
const currentCodeWorkflowRowsByTab = computed(() => {
  const rows: Record<CodeApprovalWorkTab, MaterialCodeWorkflowRow[]> = { pending: [], nonstandard: [] }
  for (const row of currentCodeWorkflowRows.value) {
    const category = row.syncTask?.categoryCode || row.approval?.categoryCode
    const kind = row.syncTask?.materialKind ?? row.approval?.masterMaterial?.kind ?? categoryKinds.value.get(category ?? '')
    rows[kind === 'NonStandard' ? 'nonstandard' : 'pending'].push(row)
  }
  return rows
})
const visibleCodeWorkflowRows = computed(() => codeApprovalView.value === 'history' ? [] : currentCodeWorkflowRowsByTab.value[codeApprovalView.value])
const pagedCurrentCodeWorkflowRows = computed(() => visibleCodeWorkflowRows.value.slice(
  (pendingApprovalPage.value - 1) * workflowPageSize,
  pendingApprovalPage.value * workflowPageSize,
))
watch(() => visibleCodeWorkflowRows.value.length, total => {
  pendingApprovalPage.value = Math.min(pendingApprovalPage.value, Math.max(1, Math.ceil(total / workflowPageSize)))
})
watch(() => historyCodeWorkflowRows.value.length, total => {
  historyWorkflowPage.value = Math.min(historyWorkflowPage.value, Math.max(1, Math.ceil(total / workflowPageSize)))
})
watch(() => currentSynchronizationTasks.value.length, total => {
  pendingSyncPage.value = Math.min(pendingSyncPage.value, Math.max(1, Math.ceil(total / workflowPageSize)))
})
const applicationsForApprovalRow = (application: MaterialCodeApprovalRow): MaterialCodeApprovalRow[] => application.groupedApplications ?? [application]
function approvalCategoryCode(application: MaterialCodeApprovalRow) {
  return codeApplicationCategoryOverrides[application.id] || application.categoryCode || defaultStandardApprovalCategoryCode.value
}
function setApprovalCategoryCode(application: MaterialCodeApprovalRow, categoryCode: string) {
  codeApplicationCategoryOverrides[application.id] = categoryCode
}
function workflowRowMaterialCode(row: MaterialCodeWorkflowRow) {
  return row.approval ? applicationMaterialCodeLabel(row.approval) : row.syncTask?.materialCode || ''
}
function workflowRowTypeLabel(row: MaterialCodeWorkflowRow) {
  if (row.approval) return applicationTypeLabel(row.approval)
  return row.syncTask?.bomHeaderKind ? 'BOM料号' : '普通料品'
}
function workflowRowSourceLabel(row: MaterialCodeWorkflowRow) {
  const approval = row.approval
  const task = row.syncTask
  if (approval?.masterMaterial) return '料品主档'
  const projectCode = approval?.projectCode || task?.projectCode
  const projectName = approval?.projectName || task?.projectName
  return projectCode ? `${projectCode} · ${projectName || '未命名项目'}` : task ? '料品主档' : approval?.projectId || '—'
}
function workflowRowTargetLabel(row: MaterialCodeWorkflowRow) {
  return row.approval ? applicationTargetLabel(row.approval) : row.syncTask?.bomHeaderKind ? bomHeaderLabels[row.syncTask.bomHeaderKind] : '—'
}
function workflowRowStatusLabel(row: MaterialCodeWorkflowRow) {
  if (row.syncTask) return syncTaskStatusLabel(row.syncTask)
  if (row.approval?.status === 'Pending') {
    const flow = row.approval.approvalWorkflow, node = flow?.nodes.find(item => item.decision == null)
    return node ? `${node.name}（${node.order}/${flow!.nodes.length}）` : '待审批'
  }
  if (row.approval?.status === 'Withdrawn') return '已撤回'
  return row.approval?.status === 'Rejected' ? '已退回' : '已批准'
}
function applicationApprovalHistory(application?: MaterialCodeApprovalRow) {
  return application?.approvalWorkflow?.nodes.map(node => `${node.order}. ${node.name}：${node.decision == null ? '待审批' : node.decision === 'Approved' || node.decision === 0 ? '已通过' : '已退回'}${node.decisionBy ? `（${displayUserName(node.decisionBy)}）` : ''}`).join('\n') || ''
}
const approvalNotes = ref<Record<string, string | undefined>>({})
const pendingNode = (application: MaterialCodeApprovalRow) => application.approvalWorkflow?.nodes.find(node => node.decision == null)
async function requiredApprovalOpinion(targets: MaterialCodeApprovalRow[]) {
  if (!targets.some(target => pendingNode(target)?.policy?.requireOpinion)) return ''
  const result = await ElMessageBox.prompt('当前节点要求填写同意意见。', '审批意见', {
    inputType: 'textarea', confirmButtonText: '确认', cancelButtonText: '取消',
    inputValidator: value => !!value?.trim() && value.trim().length <= 1000 || '请填写1至1000个字符的审批意见',
  })
  return result.value.trim()
}
async function emergencyCodeApplication(application: MaterialCodeApprovalRow, approved: boolean) {
  if (!application.canEmergencyDecide || decidingApplicationId.value) return
  try {
    const result = await ElMessageBox.prompt('请填写紧急代批原因，只处理当前节点。', '紧急代批', {
      inputType: 'textarea', inputValidator: value => value.trim().length > 0 && value.trim().length <= 500 || '请填写原因，最多500个字符',
      confirmButtonText: approved ? '代批当前节点' : '代退回', cancelButtonText: '取消',
    })
    decidingApplicationId.value = application.id
    await decideMaterialCodeApplication(application.id, application.rowVersion, approved, '', props.token,
      approved ? approvalCategoryCode(application) : undefined, true, result.value.trim())
    await load()
    ElMessage.success('当前料号审批节点已处理')
  } catch (error) {
    if (error instanceof PdmApiError && error.status === 409) await loadCodeApplications()
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '紧急代批失败，请刷新后重试')
  } finally { decidingApplicationId.value = null }
}
function workflowRowStatusType(row: MaterialCodeWorkflowRow) {
  if (row.syncTask) return syncTaskTagType(row.syncTask)
  return row.approval?.status === 'Pending' ? 'warning' : row.approval?.status === 'Rejected' || row.approval?.status === 'Withdrawn' ? 'danger' : 'success'
}
function workflowRowDescription(row: MaterialCodeWorkflowRow) {
  if (row.syncTask) return syncTaskError(row.syncTask) || '同步完成。'
  if (row.approval?.status === 'Pending') return '待审批后生成同步任务。'
  if (row.approval?.status === 'Withdrawn') {
    const comment = row.approval.decisionComment?.trim()
    return comment && comment !== '申请人撤回' ? comment : '申请人已撤回。'
  }
  if (row.approval?.status === 'Rejected') return row.approval.decisionComment || '已退回。'
  return '已批准，等待同步任务。'
}
function workflowTimestamp(value?: string | null) {
  const timestamp = Date.parse(value ?? '')
  return Number.isNaN(timestamp) ? Number.NEGATIVE_INFINITY : timestamp
}
function historyProcessorName(row: MaterialCodeHistoryRow) {
  const actor = row.syncTask && workflowTimestamp(row.syncTask.updatedAt) >= workflowTimestamp(row.approval?.decidedAt)
    ? row.syncTask.completedBy : row.approval?.decidedBy
  return actor?.startsWith('system:') ? '系统自动' : displayUserName(actor)
}
function setWorkflowSelection(rows: MaterialCodeWorkflowRow[]) {
  selectedCodeApplications.value = rows.flatMap(row => row.approval && canSelectCodeApplication(row.approval) ? applicationsForApprovalRow(row.approval) : [])
  selectedSyncTasks.value = rows.flatMap(row => row.syncTask && canSelectSyncTask(row.syncTask) ? [row.syncTask] : [])
}
function canSelectCodeWorkflowRow(row: MaterialCodeWorkflowRow) {
  return row.approval?.status === 'Pending'
    ? canSelectCodeApplication(row.approval)
    : !!row.syncTask && canSelectSyncTask(row.syncTask)
}
const applicationTypeLabel = (application: MaterialCodeApprovalRow) => application.groupedApplications
  ? `BOM料号（${application.groupedApplications.length}项）`
  : application.applicationType === 'MaterialMaster' ? '普通料品' : application.applicationType === 'BomHeader' ? 'BOM料号' : application.sourceBomKind === 'Electrical' ? '电气件料号' : '标准件料号'
const applicationTargetLabel = (application: MaterialCodeApprovalRow) => application.groupedApplications
  ? application.groupedApplications.map(item => item.bomHeaderKind ? bomHeaderLabels[item.bomHeaderKind] : 'BOM').join('、')
  : application.applicationType === 'MaterialMaster' ? '—' : application.bomHeaderKind ? bomHeaderLabels[application.bomHeaderKind] : application.sourceBomKind === 'Electrical' ? '电气件BOM物料' : '标准件BOM物料'
const applicationMaterialCodeLabel = (application: MaterialCodeApprovalRow) => application.groupedApplications
  ? '—'
  : application.materialCode || application.requestedMaterialCode || '—'
const positiveWeight = (item: PdmMaterial) => item.weight != null && item.weight > 0 ? item.weight : null
const weightLabel = (item: PdmMaterial) => {
  const weight = positiveWeight(item)
  return weight == null ? '—' : `${weight}${item.weightUnit ? ` ${item.weightUnit}` : ''}`
}
const dateTimeLabel = (value: string | number) => {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString('zh-CN', { hour12: false })
}
const materialCodePlaceholder = computed(() => {
  const category = categories.value.find(item => item.code === form.categoryCode)
  if (editingId.value) return ''
  return category ? `${category.numberPrefix} + ${category.sequenceLength}位流水（保存后生成）` : '选择开放分类后自动生成'
})
const selectedMaterial = computed(() => selectedMaterials.value.length === 1 ? selectedMaterials.value[0] : null)
const classificationKinds = {
  Electrical: '电气件', Standard: '标准件', NonStandard: '非标件', Product: '产品/组件',
} satisfies Record<Exclude<MaterialKind, 'Unclassified'>, string>
const classificationTarget = ref<PdmMaterial | null>(null)
const classificationKind = ref<Exclude<MaterialKind, 'Unclassified'>>()
const classifying = ref(false)

function openClassification(item: PdmMaterial) {
  classificationKind.value = undefined
  classificationTarget.value = item
}

async function saveClassification() {
  const item = classificationTarget.value, kind = classificationKind.value
  if (!props.canEdit || !item || !kind || classifying.value) return
  const token = props.token
  classifying.value = true
  try {
    await classifyU9Material(item.id, kind, item.rowVersion, token)
    if (token !== props.token || classificationTarget.value !== item) return
    classificationTarget.value = null
    ElMessage.success('PLM 业务分类已保存')
    await loadMaterialPage()
  } catch (error) {
    if (token === props.token) ElMessage.error(error instanceof Error ? error.message : '料品归类失败，请刷新后重试。')
  } finally {
    classifying.value = false
  }
}

watch([() => props.token, () => props.canEdit], () => { classificationTarget.value = null })
const editingMaterial = computed(() => materials.value.find(item => item.id === editingId.value) ?? null)
const relationByMaterialId = computed(() => new Map(materialRelations.value.filter(item => !item.isArchived)
  .flatMap(item => [...relationMains(item), ...relationMains(item, false)].map(main => [main.materialId, item] as const))))
const canEditSelected = computed(() => Boolean(selectedMaterial.value
  && !selectedMaterial.value.isArchived))
const canBatchEditSelected = computed(() => selectedMaterials.value.length > 1
  && selectedMaterials.value.every(item => !item.isArchived && !['Pending', 'NeedsReview'].includes(item.syncStatus)))
const editorU9FieldsLocked = computed(() => editingMaterial.value?.syncStatus === 'Pending')
const canApproveSelected = computed(() => Boolean(selectedMaterial.value
  && !selectedMaterial.value.isArchived
  && selectedMaterial.value.approvalStatus === 'Draft'))
const canArchiveSelected = computed(() => !reactivatingMaterial.value && Boolean(selectedMaterial.value && !selectedMaterial.value.isArchived && selectedMaterial.value.syncStatus !== 'Pending'))
const canReactivateSelected = computed(() => !reactivatingMaterial.value && Boolean(selectedMaterial.value?.isArchived && selectedMaterial.value.syncStatus !== 'Pending'))
const canDeleteSelected = computed(() => selectedMaterials.value.length > 0
  && selectedMaterials.value.every(item => item.sourceSystem !== 'U9C' && item.masterOwner !== 'U9C'))

function selectMaterialCategory(code = '') {
  selectedMaterialCategoryCode.value = code
  selectedMaterials.value = []
}

function openInventory(item?: PdmMaterial) {
  inventoryRequestedMaterialCode.value = item?.materialCode?.trim() ?? ''
  if (inventoryRequestedMaterialCode.value) inventoryRequestKey.value++
  activeTab.value = 'inventory'
}

function formatInventoryQuantity(value: number) {
  return Number(value || 0).toLocaleString('zh-CN', { maximumFractionDigits: 0 })
}

function rowInventoryTooltip(item: PdmMaterial) {
  if (rowInventoryErrors[item.id]) return `${rowInventoryErrors[item.id]}；点击可重试。`
  const result = rowInventoryResults[item.id]
  if (!result) return `查询 ${item.materialCode} 的U9C现存量`
  const refreshedAt = result.refreshedAt ? dateTimeLabel(result.refreshedAt) : '—'
  return `U9C现存量合计：${formatInventoryQuantity(result.quantity)}；库存明细：${result.detailCount}条；刷新时间：${refreshedAt}。点击可重新查询。`
}

async function queryRowInventory(item: PdmMaterial, showError = true) {
  if (!item.materialCode?.trim() || rowInventoryLoading[item.id]) return false
  delete rowInventoryErrors[item.id]
  rowInventoryLoading[item.id] = true
  try {
    const materialCode = item.materialCode.trim()
    const result = await refreshMaterialInventory(materialCode, props.token)
    const inventoryRows = [...result.items]
    for (let page = 2; inventoryRows.length < result.total; page++) {
      const next = await listMaterialInventory({ materialCode, positiveStockOnly: false, page, pageSize: 200 }, props.token)
      if (!next.items.length) break
      inventoryRows.push(...next.items)
    }
    rowInventoryResults[item.id] = {
      quantity: inventoryRows.reduce((sum, row) => sum + Number(row.stockQuantity || 0), 0),
      detailCount: result.total,
      refreshedAt: result.lastSuccessfulRefreshAt ?? inventoryRows[0]?.refreshedAt ?? null,
    }
    return true
  } catch (error) {
    rowInventoryErrors[item.id] = error instanceof Error ? error.message : 'U9C库存查询失败'
    if (showError) ElMessage.error(rowInventoryErrors[item.id])
    return false
  } finally {
    rowInventoryLoading[item.id] = false
  }
}

async function querySelectedInventory() {
  if (queryingInventory.value) return
  if (!selectedMaterials.value.length) { openInventory(); return }
  const selected = [...selectedMaterials.value]
  const targets = selected.filter(item => item.materialCode?.trim() && !item.materialCode.trim().startsWith('PDM-PENDING-'))
  queryingInventory.value = true
  let succeeded = 0
  try {
    for (const item of targets) if (await queryRowInventory(item, false)) succeeded++
    const failed = targets.length - succeeded
    const skipped = selected.length - targets.length
    const message = `库存查询完成：成功 ${succeeded}，失败 ${failed}${skipped ? `，跳过 ${skipped} 项未取得正式料号的草稿` : ''}；结果显示在当前库存列。`
    if (failed || skipped) ElMessage.warning(message)
    else ElMessage.success(message)
  } finally {
    queryingInventory.value = false
  }
}

function applyCategoryDefaults(categoryCode?: string | null) {
  const category = categories.value.find(item => item.code === categoryCode)
  if (!category) return
  if (category.pdmKind) form.kind = category.pdmKind
  form.supplyMode = category.defaultSupplyMode
}

function openCreate() {
  editorError.value = ''
  editingId.value = null
  editorInitialTab.value = 'material'
  editorAttachments.value = []
  Object.assign(form, emptyForm())
  replaceCoverUrl('')
  editorOpen.value = true
}

function openEdit(item: PdmMaterial, initialTab: 'material' | 'relations' = 'material') {
  if (item.isArchived) return
  editorError.value = ''
  editingId.value = item.id
  editorInitialTab.value = initialTab
  Object.assign(form, {
    materialCode: item.materialCode,
    name: item.name,
    categoryCode: item.categoryCode ?? item.u9CategoryCode ?? '',
    kind: item.kind,
    supplyMode: item.supplyMode,
    unitCode: item.unitCode,
    specification: item.specification ?? '',
    material: item.material ?? '',
    remark: item.remark ?? '',
    brand: item.brand ?? '',
    surfaceTreatment: item.surfaceTreatment ?? '',
    purchaseLink: item.purchaseLink ?? '',
    selectionAdvice: item.selectionAdvice ?? '',
    referencePrice: item.referencePrice ?? null,
    model3DLink: item.model3DLink ?? '',
    documentLink: item.documentLink ?? '',
    isRecommended: item.isRecommended ?? false,
    weight: positiveWeight(item),
    weightUnit: positiveWeight(item) == null ? '' : item.weightUnit ?? 'kg',
    expectedRowVersion: item.rowVersion,
  })
  editorOpen.value = true
  editorAttachments.value = []
  void loadEditorAttachments(item.id)
}

function openRelationDetail(item: PdmMaterial) {
  openEdit(item, 'relations')
}

function relationStatus(item: PdmMaterial) {
  const current = relationByMaterialId.value.get(item.id)
  if (current?.draftRevision && current.publishedRevision) return { label: '待生效修改', type: 'warning' as const }
  if (current?.draftRevision) return { label: '待发布生效', type: 'warning' as const }
  if (current?.publishedRevision) return { label: '已生效', type: 'success' as const }
  return { label: item.approvalStatus === 'Approved' ? '未配置' : '批准后配置', type: 'info' as const }
}

async function loadMaterialRelations() {
  if (!props.canViewRelations) {
    materialRelations.value = []
    return
  }
  try {
    materialRelations.value = await listMaterialRelationTemplates(props.token, props.canManageRelations || props.canPublishRelations)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '关联物料状态加载失败')
  }
}

async function handleRelationsChanged() {
  await loadMaterialRelations()
}

function attachmentCount(item: PdmMaterial, kind: MaterialAttachmentKind) {
  return kind === 'Model3D' ? item.model3DAttachmentCount ?? 0 : item.documentAttachmentCount ?? 0
}

async function loadEditorAttachments(materialId: string) {
  try {
    editorAttachments.value = await listMaterialAttachments(materialId, props.token)
    const material = materials.value.find(item => item.id === materialId)
    const coverId = material?.coverImageAttachmentId
    replaceCoverUrl(coverId ? await materialAttachmentObjectUrl(materialId, coverId, props.token) : '')
  } catch (error) {
    editorAttachments.value = []
    ElMessage.error(error instanceof Error ? error.message : '附件列表加载失败')
  }
}

function replaceCoverUrl(next: string) {
  if (coverUrl.value.startsWith('blob:')) URL.revokeObjectURL(coverUrl.value)
  coverUrl.value = next
}

const changingCover = ref(false)
async function handleAttachmentFiles(kind: MaterialAttachmentKind, event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  input.value = ''
  if (!editingId.value || files.length === 0 || uploadingAttachmentKind.value || changingCover.value) return
  if (kind === 'CoverImage' && editorAttachments.value.filter(item => item.kind === 'CoverImage').length + files.length > materialImageLimit) {
    ElMessage.warning(`每个料品最多上传${materialImageLimit}张图片，请减少本次选择的图片数量。`)
    return
  }
  const materialId = editingId.value
  uploadingAttachmentKind.value = kind
  attachmentUploadProgress.value = 0
  const failures: string[] = []
  let uploaded = 0
  try {
    for (let index = 0; index < files.length; index++) {
      const file = files[index]
      try {
        const attachment = await uploadMaterialAttachment(materialId, kind, file, props.token, percent => {
          attachmentUploadProgress.value = Math.round(((index + percent / 100) / files.length) * 100)
        })
        editorAttachments.value.unshift(attachment)
        if (kind === 'CoverImage') {
          const current = materials.value.find(item => item.id === materialId)
          if (!current) throw new Error('料品主档已刷新，请重新打开编辑器')
          if (!current.coverImageAttachmentId && !coverUrl.value) {
            const saved = await setMaterialCover(materialId, attachment.id, current.rowVersion, props.token)
            const materialIndex = materials.value.findIndex(item => item.id === materialId)
            if (materialIndex >= 0) Object.assign(materials.value[materialIndex], saved)
            form.expectedRowVersion = saved.rowVersion
            replaceCoverUrl(await materialAttachmentObjectUrl(materialId, attachment.id, props.token))
          }
        }
        uploaded++
      } catch (error) {
        failures.push(`${file.name}：${error instanceof Error ? error.message : '上传失败'}`)
      }
    }
    const material = materials.value.find(item => item.id === materialId)
    if (material && uploaded > 0) {
      if (kind === 'Model3D') material.model3DAttachmentCount = (material.model3DAttachmentCount ?? 0) + uploaded
      if (kind === 'Drawing2D') material.drawing2DAttachmentCount = (material.drawing2DAttachmentCount ?? 0) + uploaded
      if (kind === 'Document') material.documentAttachmentCount = (material.documentAttachmentCount ?? 0) + uploaded
    }
    if (uploaded > 0) ElMessage.success(`已上传 ${uploaded} 个${kind === 'CoverImage' ? '图片' : kind === 'Drawing2D' ? '2D图纸' : kind === 'Model3D' ? '3D' : '资料'}附件`)
    if (failures.length > 0) ElMessage.error(failures.join('；'))
  } finally {
    uploadingAttachmentKind.value = null
    attachmentUploadProgress.value = 0
  }
}

function editorAttachmentDeleted(attachment: MaterialAttachment) {
  editorAttachments.value = editorAttachments.value.filter(item => item.id !== attachment.id)
  const material = materials.value.find(item => item.id === attachment.materialId)
  if (!material) return
  const key = attachment.kind === 'Model3D' ? 'model3DAttachmentCount' : 'documentAttachmentCount'
  material[key] = editorAttachments.value.filter(item => item.kind === attachment.kind).length
}

async function changeCover(attachment: MaterialAttachment | null) {
  if (!editingId.value || changingCover.value || uploadingAttachmentKind.value || !props.canEdit) return
  changingCover.value = true
  try {
    const current = materials.value.find(item => item.id === editingId.value)
    if (!current) return
    const saved = await setMaterialCover(current.id, attachment?.id ?? null, current.rowVersion, props.token)
    const index = materials.value.findIndex(item => item.id === current.id)
    if (index >= 0) Object.assign(materials.value[index], saved)
    form.expectedRowVersion = saved.rowVersion
    replaceCoverUrl(attachment ? await materialAttachmentObjectUrl(current.id, attachment.id, props.token) : '')
    ElMessage.success(attachment ? '已设为封面' : '当前封面已清除，历史图片仍保留')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '封面设置失败')
  } finally { changingCover.value = false }
}

const attachmentViewerTitle = computed(() => {
  const kind = attachmentViewerKind.value === 'Model3D' ? '3D' : '资料'
  return `${attachmentViewerMaterial.value?.materialCode ?? ''} ${kind}附件`.trim()
})

async function openAttachmentViewer(material: PdmMaterial, kind: MaterialAttachmentKind) {
  attachmentViewerMaterial.value = material
  attachmentViewerKind.value = kind
  attachmentViewerItems.value = []
  attachmentViewerOpen.value = true
  attachmentViewerLoading.value = true
  try {
    attachmentViewerItems.value = await listMaterialAttachments(material.id, props.token, kind)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '附件列表加载失败')
  } finally {
    attachmentViewerLoading.value = false
  }
}

async function downloadAttachment(attachment: MaterialAttachment) {
  try {
    await downloadMaterialAttachment(attachment.materialId, attachment, props.token)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '附件下载失败')
  }
}

function fileSizeLabel(bytes: number) {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`
}

function openSelectedEdit() {
  if (selectedMaterial.value) openEdit(selectedMaterial.value)
}

function approveSelected() {
  if (selectedMaterial.value) void approve(selectedMaterial.value)
}

async function querySelected() {
  const targets = [...selectedMaterials.value]
  if (targets.length === 0) return
  queryingU9.value = true
  try {
    const counts: Record<U9ValidationStatus | 'Failed', number> = { Matched: 0, SpecificationMismatch: 0, NotFound: 0, Failed: 0 }
    for (const item of targets) counts[await queryU9(item, targets.length === 1)]++
    if (targets.length > 1) {
      const summary = `U9C批量校验完成：一致 ${counts.Matched}，未找到 ${counts.NotFound}，规格冲突 ${counts.SpecificationMismatch}，查询失败 ${counts.Failed}`
      if (counts.Failed) ElMessage.error(summary)
      else ElMessage.success(summary)
    }
  } finally {
    queryingU9.value = false
  }
}

function openBatchEdit() {
  batchFields.value = []
  Object.assign(batchForm, {
    supplyMode: 'Purchase', unitCode: '001', specification: '', material: '', brand: '', surfaceTreatment: '', remark: '',
  })
  batchEditorOpen.value = true
}

let materialLoadVersion = 0
let locatingNewMaterial = false
async function loadTabData(tab: string) {
  if (!canViewMaterialTab(tab)) { activeTab.value = 'materials'; return }
  if (tab === 'code-approvals') { await loadCodeApplications(); return }
  if (tab === 'relations') { await loadMaterialRelations(); return }
  if ((tab !== 'numbering-settings' && tab !== 'categories') || !props.canManageIntegration) return
  try {
    const [numberingSettings, loadedApprovalRules, loadedDuplicateRules] = await Promise.all([
      getMaterialNumberingSettings(props.token), getMaterialApprovalRules(props.token), getMaterialDuplicateRules(props.token),
    ])
    numberingStartSequence.value = numberingSettings.startSequence
    approvalRules.value = loadedApprovalRules
    duplicateRules.value = loadedDuplicateRules
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '取号设置加载失败') }
}

async function loadMainDirectory() {
  loading.value = true
  try {
    await Promise.all([
      loadMaterialPage(),
      listMaterialCategories(props.token, props.canManageIntegration).then(result => { categories.value = result }),
    ])
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '料品数据加载失败') }
  finally { loading.value = false }
  if (activeTab.value === 'materials') await loadMaterialRelations()
}

async function load() {
  await loadMainDirectory()
  await loadTabData(activeTab.value)
}
let materialPageController: AbortController | undefined
let materialPageRequest: Promise<void> | undefined
let materialPageRequestKey = ''
let synchronizationPoll: ReturnType<typeof setTimeout> | undefined
let synchronizationPolls = 0
let materialUnmounted = false
const needsSynchronizationPolling = computed(() => props.active !== false && activeTab.value === 'materials'
  && selectedMaterials.value.length === 0 && !editorOpen.value && !saving.value && !reactivatingMaterial.value
  && materials.value.some(item => item.syncStatus === 'PreviewReady' || item.syncStatus === 'Pending'))
function pollMaterialSynchronization() {
  if (materialUnmounted || !needsSynchronizationPolling.value || synchronizationPolls++ >= 120) return
  synchronizationPoll = setTimeout(async () => {
    await loadMaterialPage(true)
    pollMaterialSynchronization()
  }, 3000)
}
watch(needsSynchronizationPolling, pending => {
  clearTimeout(synchronizationPoll)
  synchronizationPolls = 0
  if (pending) pollMaterialSynchronization()
})
onBeforeUnmount(() => { materialUnmounted = true; clearTimeout(synchronizationPoll); materialLoadVersion++; brandFilterLoadVersion++; materialPageController?.abort() })

function loadMaterialPage(quiet = false): Promise<void> {
  if (locatingNewMaterial) return Promise.resolve()
  const input = {
    ordinaryOnly: true,
    query: appliedQuery.value,
    codeFilter: appliedCodeFilter.value,
    nameFilter: appliedNameFilter.value,
    specificationFilter: appliedSpecificationFilter.value,
    categoryCode: selectedMaterialCategoryCode.value,
    brand: appliedBrandFilter.value,
    includeArchived: appliedShowArchived.value,
    page: currentPage.value,
    pageSize: pageSize.value,
    sortBy: materialSortBy.value,
    sortOrder: createdAtOrder.value,
  }
  const key = JSON.stringify(input)
  if (materialPageRequest && materialPageRequestKey === key) return materialPageRequest
  materialPageRequestKey = key
  materialPageRequest = fetchMaterialPage(input, quiet)
  return materialPageRequest
}

async function fetchMaterialPage(input: Parameters<typeof listMaterialPage>[1], quiet = false) {
  const loadVersion = ++materialLoadVersion
  materialPageController?.abort()
  const controller = new AbortController()
  materialPageController = controller
  if (!quiet) materialPageLoading.value = true
  try {
    const result = await listMaterialPage(props.token, input, controller.signal)
    if (loadVersion !== materialLoadVersion) return
    if (quiet) {
      const pending = new Set(materials.value.filter(item => ['PreviewReady', 'Pending'].includes(item.syncStatus)).map(item => item.id))
      const failed = result.items.filter(item => pending.has(item.id) && ['Failed', 'NeedsReview'].includes(item.syncStatus))
      const succeeded = result.items.filter(item => pending.has(item.id) && item.syncStatus === 'Succeeded' && item.u9SyncConfirmed)
      if (failed.length) ElMessage.warning(`${failed.length} 项料品U9C同步未完成，PLM决定已保留；请查看同步失败原因并重试。`)
      else if (succeeded.length) ElMessage.success(`${succeeded.length} 项料品已同步U9C并回查确认`)
    }
    materials.value = result.items
    materialTotal.value = result.total
    selectedMaterials.value = []
    materialPageFailed.value = false
  } catch (error) {
    if (loadVersion !== materialLoadVersion || controller.signal.aborted) return
    if (quiet) { synchronizationPolls = 120; return }
    materialPageFailed.value = true
    ElMessage.error(error instanceof Error ? error.message : '料品主档查询失败')
  } finally {
    if (loadVersion === materialLoadVersion) {
      materialPageLoading.value = false
      materialPageRequest = undefined
    }
  }
}

function resetAndLoadMaterialPage() {
  if (locatingNewMaterial) return
  if (currentPage.value !== 1) currentPage.value = 1
  else void loadMaterialPage()
}

function searchMaterials() {
  appliedQuery.value = query.value.trim()
  appliedCodeFilter.value = codeFilter.value.trim()
  appliedNameFilter.value = nameFilter.value.trim()
  appliedSpecificationFilter.value = specificationFilter.value.trim()
  appliedBrandFilter.value = brandFilter.value
  appliedShowArchived.value = showArchived.value
  resetAndLoadMaterialPage()
}

const materialEmptyText = computed(() => {
  if (loading.value || materialPageLoading.value) return '正在加载料品…'
  if (materialPageFailed.value) return '料品列表加载失败，请点击刷新重试。'
  return appliedQuery.value || appliedCodeFilter.value || appliedNameFilter.value || appliedSpecificationFilter.value || appliedBrandFilter.value || selectedMaterialCategoryCode.value
    ? '没有符合筛选条件的料品'
    : '尚未创建PLM料品'
})

const materialSearchInProgress = computed(() => materialPageLoading.value && !loading.value
  && query.value.trim() === appliedQuery.value && codeFilter.value.trim() === appliedCodeFilter.value
  && nameFilter.value.trim() === appliedNameFilter.value
  && specificationFilter.value.trim() === appliedSpecificationFilter.value)

function sortMaterials({ prop, order }: { prop?: string; order: 'ascending' | 'descending' | null }) {
  const sortableColumns: MaterialSortBy[] = ['materialCode', 'name', 'specification', 'brand', 'createdBy', 'createdAt']
  materialSortBy.value = prop && sortableColumns.includes(prop as MaterialSortBy) && order ? prop as MaterialSortBy : undefined
  createdAtOrder.value = order ? order === 'ascending' ? 'asc' : 'desc' : undefined
  resetAndLoadMaterialPage()
}

watch(selectedMaterialCategoryCode, resetAndLoadMaterialPage)
watch(currentPage, () => { void loadMaterialPage() })
watch(pageSize, resetAndLoadMaterialPage)

async function loadCodeApplications() {
  codeApplicationsLoading.value = true
  try {
    const [applications, masters, syncTasks] = await Promise.all([
      listMaterialCodeApplications(props.token), listPendingMasterMaterials(props.token), listMaterialSyncTasks(props.token, true),
    ])
    codeApplications.value = applications
    pendingMasterMaterials.value = masters
    tasks.value = syncTasks
    codeApplicationsLoaded.value = true
    clearWorkflowSelection()
  }
  catch (error) { ElMessage.error(error instanceof Error ? error.message : '料号审批加载失败') }
  finally { codeApplicationsLoading.value = false }
}

watch(activeTab, value => { void loadTabData(value) })
watch(codeApprovalView, () => {
  pendingApprovalPage.value = 1
  clearWorkflowSelection()
})

function clearWorkflowSelection() {
  syncTaskSelectionTables.value[0]?.clearSelection()
  selectedCodeApplications.value = []
  selectedSyncTasks.value = []
}

function changePendingApprovalPage(page: number) {
  pendingApprovalPage.value = page
  clearWorkflowSelection()
}

function showWorkflowResult(level: WorkflowResultLevel, title: string, summary: string, details: string[] = []) {
  ElMessage[level]([title, summary, ...details].join(' '))
}

function showApprovalResult(
  approved: boolean,
  total: number,
  succeeded: number,
  failures: string[],
  automationWarnings: string[],
) {
  const action = approved ? '批准' : '退回'
  const summary = `共 ${total} 项，已${action} ${succeeded} 项，失败 ${failures.length} 项${automationWarnings.length ? `，后续待处理 ${automationWarnings.length} 项` : ''}。`
  const level: WorkflowResultLevel = failures.length > 0
    ? succeeded > 0 ? 'warning' : 'error'
    : automationWarnings.length > 0 ? 'warning' : 'success'
  showWorkflowResult(level, failures.length || automationWarnings.length ? `审批${succeeded ? '部分完成' : '失败'}` : '审批完成', summary, [
    ...automationWarnings.map(message => `待处理：${message}`),
    ...failures.map(message => `失败：${message}`),
  ])
}

async function decideCodeApplication(application: MaterialCodeApprovalRow, approved: boolean) {
  if (!canSelectCodeApplication(application) || !approved && !canRejectCodeApplication(application)) return
  const targets = applicationsForApprovalRow(application).filter(item => item.applicationType !== 'BomHeader')
  if (!targets.length) return
  let comment = ''
  if (approved) {
    try {
      await ElMessageBox.confirm('确认通过当前审批节点？全部节点通过后才分配料号并排队同步U9C。', '批准料品',
        { type: 'warning', confirmButtonText: '通过当前节点', cancelButtonText: '取消' })
    } catch { return }
  }
  if (!approved) {
    try {
      const result = await ElMessageBox.prompt(
        targets.length > 1 ? `将退回该项目的 ${targets.length} 项BOM料号申请，请填写统一原因。` : '请填写退回原因。',
        '退回料号申请',
        {
          inputType: 'textarea', confirmButtonText: '退回', cancelButtonText: '取消',
          inputValidator: value => {
            if (!value.trim()) return '请填写退回原因'
            return value.trim().length <= 1000 || '退回原因不能超过1000个字符'
          },
        },
      )
      comment = result.value.trim()
    } catch { return }
  }
  if (approved) { try { comment = await requiredApprovalOpinion(targets) } catch { return } }
  decidingApplicationId.value = application.id
  let succeeded = 0
  let refreshAfterConflict = false
  const failures: string[] = []
  const automationWarnings: string[] = []
  try {
    for (const [index, target] of targets.entries()) {
      try {
        ElMessage.info(approved
          ? `正在处理第 ${index + 1}/${targets.length} 项：处理当前审批节点，末节点通过后分配料号并排队同步U9C。`
          : `正在退回第 ${index + 1}/${targets.length} 项料号申请。`)
        const result = await processApprovalRow(target, approved, comment)
        succeeded++
        if (approved && (result.automation?.stage === 'ItemSyncFailed' || result.automation?.stage === 'BomSyncFailed'))
          automationWarnings.push(`${bomHeaderLabels[target.bomHeaderKind ?? ''] || target.applicationName || target.id}：${result.automation.message}`)
      } catch (error) {
        refreshAfterConflict ||= error instanceof PdmApiError && error.status === 409
        failures.push(`${bomHeaderLabels[target.bomHeaderKind ?? ''] || target.applicationName || target.id}：${error instanceof Error ? error.message : '处理失败'}`)
      }
    }
    if (succeeded) await load()
    else if (refreshAfterConflict) await loadCodeApplications()
    showApprovalResult(approved, targets.length, succeeded, failures, automationWarnings)
  } finally {
    decidingApplicationId.value = null
  }
}

function canSelectCodeApplication(application: MaterialCodeApprovalRow) {
  return applicationsForApprovalRow(application).every(item => item.status === 'Pending' && item.applicationType !== 'BomHeader')
    && (application.masterMaterial ? props.canApprove : (application.canDecide ?? props.canDecideMaterialCode))
    && !batchDecidingApplications.value && decidingApplicationId.value === null
}

function canRejectCodeApplication(application: MaterialCodeApprovalRow) {
  return application.masterMaterial ? props.canApprove : (application.canDecide ?? props.canDecideMaterialCode)
}

async function processApprovalRow(application: MaterialCodeApprovalRow, approved: boolean, comment: string) {
  if (!application.masterMaterial) {
    const note = approvalNotes.value[application.id]
    const category = approved ? approvalCategoryCode(application) : undefined
    if (note === undefined || !pendingNode(application)?.policy?.editBusinessNote)
      return decideMaterialCodeApplication(application.id, application.rowVersion, approved, comment, props.token, category)
    const result = await decideMaterialCodeApplication(application.id, application.rowVersion, approved, comment, props.token, category, false, undefined, note)
    delete approvalNotes.value[application.id]
    return result
  }
  if (!props.canApprove) throw new Error('当前账号没有普通料品审批权限。')
  if (!approved) {
    const rejected = await rejectMaterial(application.masterMaterial.id, application.rowVersion, comment, props.token)
    pendingMasterMaterials.value = pendingMasterMaterials.value.filter(item => item.id !== rejected.id)
    return { automation: null }
  }
  const result = await approveMaterial(application.masterMaterial.id, application.rowVersion, props.token)
  pendingMasterMaterials.value = pendingMasterMaterials.value.filter(item => item.id !== result.material.id)
  tasks.value = [result.task, ...tasks.value.filter(item => item.id !== result.task.id)]
  return { automation: null }
}

async function decideSelectedCodeApplications(approved: boolean) {
  const targets = [...new Map(selectedCodeApplications.value
    .filter(item => canSelectCodeApplication(item) && (approved || canRejectCodeApplication(item)))
    .flatMap(applicationsForApprovalRow)
    .filter(application => application.status === 'Pending' && application.applicationType !== 'BomHeader')
    .map(application => [application.id, application])).values()]
  if (targets.length === 0 || batchDecidingApplications.value || decidingApplicationId.value !== null) return

  let comment = ''
  try {
    if (approved) {
      await ElMessageBox.confirm(
        `确认批量批准已选择的 ${targets.length} 项料号申请？请先核对申请中的新品牌名称。批准后新品牌进入品牌库，料品进入原有同步流程。`,
        '批量批准料号申请',
        { type: 'warning', confirmButtonText: '批量批准', cancelButtonText: '取消' },
      )
    } else {
      const result = await ElMessageBox.prompt(
        `将批量退回已选择的 ${targets.length} 项料号申请，请填写统一退回原因。`,
        '批量退回料号申请',
        {
          inputType: 'textarea', confirmButtonText: '批量退回', cancelButtonText: '取消',
          inputValidator: value => {
            if (!value.trim()) return '请填写退回原因'
            return value.trim().length <= 1000 || '退回原因不能超过1000个字符'
          },
        },
      )
      comment = result.value.trim()
    }
  } catch { return }

  if (approved) { try { comment = await requiredApprovalOpinion(targets) } catch { return } }
  batchDecidingApplications.value = true
  let succeeded = 0
  let refreshAfterConflict = false
  const failures: string[] = []
  const automationWarnings: string[] = []
  try {
    for (const [index, application] of targets.entries()) {
      try {
        ElMessage.info(approved
          ? `正在批量处理第 ${index + 1}/${targets.length} 项：处理当前审批节点，末节点通过后分配料号并排队同步U9C。`
          : `正在批量退回第 ${index + 1}/${targets.length} 项料号申请。`)
        const result = await processApprovalRow(application, approved, comment)
        succeeded++
        if (approved && (result.automation?.stage === 'ItemSyncFailed' || result.automation?.stage === 'BomSyncFailed'))
          automationWarnings.push(`${application.projectCode || application.applicationName || application.id}：${result.automation.message}`)
      } catch (error) {
        refreshAfterConflict ||= error instanceof PdmApiError && error.status === 409
        failures.push(`${application.projectCode || application.applicationName || application.id}：${error instanceof Error ? error.message : '处理失败'}`)
      }
    }

    if (succeeded) await load()
    else if (refreshAfterConflict) await loadCodeApplications()
    showApprovalResult(approved, targets.length, succeeded, failures, automationWarnings)
  } finally {
    batchDecidingApplications.value = false
  }
}

function materialInput(item: PdmMaterial): SaveMaterialInput {
  return {
    materialCode: item.materialCode,
    name: item.name,
    kind: item.kind,
    categoryCode: item.categoryCode ?? item.u9CategoryCode ?? '',
    supplyMode: item.supplyMode,
    unitCode: item.unitCode,
    specification: item.specification ?? '',
    material: item.material ?? '',
    remark: item.remark ?? '',
    brand: item.brand ?? '',
    surfaceTreatment: item.surfaceTreatment ?? '',
    purchaseLink: item.purchaseLink ?? '',
    selectionAdvice: item.selectionAdvice ?? '',
    referencePrice: item.referencePrice ?? null,
    model3DLink: item.model3DLink ?? '',
    documentLink: item.documentLink ?? '',
    isRecommended: item.isRecommended ?? false,
    weight: positiveWeight(item),
    weightUnit: positiveWeight(item) == null ? '' : item.weightUnit ?? 'kg',
    expectedRowVersion: item.rowVersion,
  }
}

async function saveBatchEdit() {
  if (batchFields.value.length === 0) {
    ElMessage.warning('请先勾选至少一个要批量修改的字段')
    return
  }
  saving.value = true
  const failures: string[] = []
  let savedCount = 0
  try {
    for (const item of selectedMaterials.value) {
      try {
        const input = materialInput(item)
        for (const field of batchFields.value) input[field] = batchForm[field] as never
        const changeResult = item.approvalStatus === 'Approved'
          ? await changeApprovedMaterial(item.id, input, props.token)
          : null
        const saved = changeResult?.material ?? await updateMaterial(item.id, input, props.token)
        const index = materials.value.findIndex(value => value.id === saved.id)
        if (index >= 0) materials.value[index] = saved
        if (changeResult?.task) tasks.value.unshift(changeResult.task)
        savedCount++
      } catch (error) {
        failures.push(`${item.materialCode}：${error instanceof Error ? error.message : '修改失败'}`)
      }
    }
    if (savedCount) ElMessage.success(`已批量更新 ${savedCount} 个料品`)
    if (failures.length) ElMessage.error(`有 ${failures.length} 个料品未更新：${failures.join('；')}`)
    else batchEditorOpen.value = false
  } finally {
    saving.value = false
  }
}

async function saveMaterial() {
  editorError.value = ''
  if (!form.name.trim() || !form.unitCode.trim() || !form.categoryCode) {
    editorError.value = '物料名称、分类和计量单位不能为空'
    return
  }
  saving.value = true
  try {
    const wasCreating = !editingId.value
    const existing = editingId.value ? materials.value.find(item => item.id === editingId.value) : undefined
    const changeResult = editingId.value && existing?.approvalStatus === 'Approved'
      ? await changeApprovedMaterial(editingId.value, { ...form }, props.token)
      : null
    const saved = changeResult?.material ?? (editingId.value
      ? await updateMaterial(editingId.value, { ...form }, props.token)
      : await createMaterial({ ...form }, props.token))
    if (changeResult?.task) tasks.value.unshift(changeResult.task)
    const index = materials.value.findIndex(item => item.id === saved.id)
    if (index >= 0) materials.value[index] = saved
    else materials.value.push(saved)
    materials.value.sort(compareMaterials)
    if (wasCreating) {
      editingId.value = saved.id
      Object.assign(form, materialInput(saved))
      editorAttachments.value = []
      locatingNewMaterial = true
      materialSortBy.value = 'createdAt'
      createdAtOrder.value = 'desc'
      materialTable.value?.clearSort()
      ++materialLoadVersion
      const search = appliedQuery.value.trim().toLocaleLowerCase()
      const code = appliedCodeFilter.value.normalize('NFKC').toUpperCase()
      const hiddenByFilters = (selectedMaterialCategoryCode.value && !saved.categoryCode?.startsWith(selectedMaterialCategoryCode.value))
        || (appliedBrandFilter.value && saved.brand !== appliedBrandFilter.value)
        || (code && (/^\d{11}$/.test(code) ? saved.materialCode !== code : !saved.materialCode?.toUpperCase().includes(code)))
        || (appliedNameFilter.value && !saved.name.toUpperCase().includes(appliedNameFilter.value.toUpperCase()))
        || (appliedSpecificationFilter.value && saved.specification?.trim().toUpperCase() !== appliedSpecificationFilter.value.toUpperCase())
        || (search && ![saved.materialCode, saved.name, saved.specification, saved.material, saved.brand, saved.categoryCode,
          saved.u9CategoryCode, saved.surfaceTreatment, saved.purchaseLink, saved.remark].some(value => value?.toLocaleLowerCase().includes(search)))
      if (hiddenByFilters) {
        query.value = ''
        codeFilter.value = ''
        nameFilter.value = ''
        specificationFilter.value = ''
        brandFilter.value = ''
        appliedQuery.value = ''
        appliedCodeFilter.value = ''
        appliedNameFilter.value = ''
        appliedSpecificationFilter.value = ''
        appliedBrandFilter.value = ''
        selectedMaterialCategoryCode.value = ''
        ElMessage.info('已清除筛选条件，以显示新建料品')
      }
      currentPage.value = 1
      await nextTick()
      locatingNewMaterial = false
      await loadMaterialPage()
      await loadCodeApplications()
      await nextTick()
      materialTable.value?.setScrollTop(0)
    } else {
      editorOpen.value = false
    }
    ElMessage.success(changeResult?.task
      ? existing?.u9SyncConfirmed
        ? 'PLM料品已更新，正在自动同步U9C；结果可在同步状态中查看'
        : changeResult.task.status === 'NeedsReview' ? 'PLM料品已修正，U9C仍待复核，请在同步状态中核对后重试' : 'PLM料品已更新，旧请求已废止，正在自动同步U9C'
      : wasCreating
        ? saved.approvalStatus === 'Approved'
          ? '料品已按分类免审规则生效，并已进入U9C后台同步'
          : props.canEdit ? '料品草稿已创建，可以继续上传3D和资料' : '料品申请草稿已创建，待标准化审批后生效'
        : changeResult ? 'PLM专属字段已更新，不生成U9C任务' : '料品已更新')
  } catch (error) {
    editorError.value = error instanceof Error ? error.message : '料品保存失败'
  } finally {
    saving.value = false
  }
}

async function approve(item: PdmMaterial) {
  try {
    await ElMessageBox.confirm(
      `请核对料品 ${item.materialCode} 的品牌 ${item.brand || '未填写'}。批准后新品牌加入品牌库，料品进入原有同步流程。`,
      '批准料品',
      { type: 'warning', confirmButtonText: '通过当前节点', cancelButtonText: '取消' },
    )
    const result = await approveMaterial(item.id, item.rowVersion, props.token)
    materials.value[materials.value.findIndex(value => value.id === item.id)] = result.material
    materials.value.sort(compareMaterials)
    tasks.value.unshift(result.task)
    pendingMasterMaterials.value = pendingMasterMaterials.value.filter(material => material.id !== item.id)
    await loadMaterialPage()
    await loadCodeApplications()
    ElMessage.success('料品已批准，U9C请求预览已生成')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '料品批准失败')
  }
}

function selectCategory(category: MaterialCategory) {
  selectedCategoryCode.value = category.code
  categoryCreating.value = false
  Object.assign(categoryDraft, category)
}

function startCategory(parentCode: string | null = null) {
  categoryCreating.value = true
  selectedCategoryCode.value = null
  Object.assign(categoryDraft, {
    code: '', name: '', parentCode, u9CategoryId: null, pdmKind: null, defaultSupplyMode: 'Purchase', allowCreate: false,
    isVisible: true, isActive: true, numberPrefix: '', sequenceLength: 7, counterScope: '', sortOrder: categories.value.length + 1,
    updatedBy: '', updatedAt: '', rowVersion: 0,
    currentSequence: 0,
  })
}

async function saveCategory() {
  try {
    if (!categoryDraft.code.trim() || !categoryDraft.name.trim()) {
      ElMessage.warning('分类编码和名称不能为空')
      return
    }
    if (!categoryDraft.numberPrefix.trim()) categoryDraft.numberPrefix = categoryDraft.code.trim()
    if (!categoryDraft.counterScope.trim()) categoryDraft.counterScope = categoryDraft.code.trim()
    if (categoryDraft.allowCreate) categoryDraft.sequenceLength = 7
    const saved = await saveMaterialCategory({ ...categoryDraft }, props.token, categoryCreating.value)
    const index = categories.value.findIndex(item => item.code === saved.code)
    if (index >= 0) categories.value[index] = saved
    else categories.value.push(saved)
    selectCategory(saved)
    ElMessage.success(`分类 ${saved.code} 已保存`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '分类保存失败')
  }
}

async function saveNumberingSettings() {
  savingNumberingSettings.value = true
  try {
    const saved = await updateMaterialNumberingSettings(numberingStartSequence.value, props.token)
    numberingStartSequence.value = saved.startSequence
    ElMessage.success(`PLM全局起始流水已保存为 ${saved.startSequence}`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'PLM起始流水保存失败')
  } finally {
    savingNumberingSettings.value = false
  }
}

function updateApprovalRequirement(categoryCode: string, value: boolean | string | number) {
  const rule = approvalRules.value.find(item => item.categoryCode === categoryCode)
  if (rule) rule.requiresApproval = value === true
}

async function saveMaterialRules() {
  savingMaterialRules.value = true
  try {
    if (duplicateRules.value.some(rule => rule.fields.length === 0)) throw new Error('每个料品分类至少选择一个查重字段')
    const [savedDuplicateRules, savedApprovalRules] = await Promise.all([
      updateMaterialDuplicateRules(duplicateRules.value, props.token),
      updateMaterialApprovalRules(approvalRules.value, props.token),
    ])
    duplicateRules.value = savedDuplicateRules
    approvalRules.value = savedApprovalRules
    ElMessage.success('各分类查重与新增审核规则已保存')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '料品查重与新增审核规则保存失败')
  } finally {
    savingMaterialRules.value = false
  }
}

async function archiveSelected() {
  const item = selectedMaterial.value
  if (!item || reactivatingMaterial.value) return
  reactivatingMaterial.value = true
  try {
    await ElMessageBox.confirm(
      `停用后将禁止新BOM引用 ${item.materialCode}，历史BOM不受影响。已对接U9C的料品将自动同步停用；失败时保留PLM停用决定，并显示失败原因供重试。不会物理删除料品。`,
      '停用料品',
      { type: 'warning', confirmButtonText: '确认停用', cancelButtonText: '取消' },
    )
    const result = await archiveMaterial(item.id, item.rowVersion, props.token)
    if (!showArchived.value) materials.value = materials.value.filter(value => value.id !== result.id)
    else materials.value[materials.value.findIndex(value => value.id === result.id)] = result
    selectedMaterials.value = []
    ElMessage.success(result.syncStatus === 'PreviewReady' ? 'PLM料品已停用，U9C停用待同步；请查看同步结果' : 'PLM料品已停用')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '料品停用失败，请刷新后重试。'))
  }
  finally { reactivatingMaterial.value = false }
}

async function reactivateSelected() {
  const item = selectedMaterial.value
  if (!item || reactivatingMaterial.value) return
  const hasU9 = item.u9SyncConfirmed || item.sourceSystem === 'U9C' || item.masterOwner === 'U9C'
  reactivatingMaterial.value = true
  try {
    await ElMessageBox.confirm(
      `启用后 ${item.materialCode} 可重新用于新BOM引用。将保留原料号、审批状态和历史记录，不创建新料号。${hasU9 ? '按PLM决定自动同步启用U9C并回查确认；同步结果单独显示，失败可以重试。' : '本料品尚未确认同步到U9C，本次仅恢复PLM启用状态。'}`,
      '启用料品',
      { type: 'warning', confirmButtonText: '确认启用', cancelButtonText: '取消' },
    )
    const result = await reactivateMaterial(item.id, item.rowVersion, props.token)
    const index = materials.value.findIndex(value => value.id === result.id)
    if (index >= 0) materials.value[index] = result
    selectedMaterials.value = []
    ElMessage.success(hasU9 ? 'PLM料品已启用，U9C启用待同步；请查看同步结果' : 'PLM料品已启用')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '料品启用失败，请刷新并核对U9C状态后重试。'))
  }
  finally { reactivatingMaterial.value = false }
}

async function deleteSelected() {
  const targets = [...selectedMaterials.value]
  if (targets.length === 0) return
  try {
    await ElMessageBox.confirm(
      `将检查选中的 ${targets.length} 个料品。仅PLM主控且未被BOM引用的料品可删除；若U9C存在，将先请求U9C删除，U9C因业务引用拒绝时PLM保持不变，只有U9C删除成功并回查不存在后才删除PLM主档。`,
      '安全删除料品',
      { type: 'warning', confirmButtonText: '确认删除', cancelButtonText: '取消' },
    )
    const failures: string[] = []
    const failedTargets: PdmMaterial[] = []
    let deletedCount = 0
    for (const item of targets) {
      try {
        await deleteMaterial(item.id, item.rowVersion, props.token)
        materials.value = materials.value.filter(value => value.id !== item.id)
        tasks.value = tasks.value.filter(task => task.materialId !== item.id)
        deletedCount++
      } catch (error) {
        failedTargets.push(item)
        failures.push(`${item.materialCode}：${error instanceof Error ? error.message : '删除失败'}`)
      }
    }
    selectedMaterials.value = failedTargets
    if (deletedCount) ElMessage.success(`已安全删除 ${deletedCount} 个料品`)
    if (failures.length) ElMessage.error(`有 ${failures.length} 个料品未删除：${failures.join('；')}`)
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '料品删除失败')
  }
}

function removalStatus(readiness: MaterialRemovalReadiness, u9Exists: boolean) {
  if (!readiness.isPdmMaster) return { label: '保留历史关联', message: readiness.decision }
  if (readiness.pdmReferenceCount > 0) return { label: `PLM引用${readiness.pdmReferenceCount}`, message: readiness.decision }
  if (!u9Exists) return { label: '可安全删除', message: 'PLM未发现引用，且U9C实时查询未找到该料品。' }
  if (readiness.synchronizedDeleteAvailable) return { label: '可同步删除', message: readiness.decision }
  return { label: '同步删除未启用', message: readiness.decision }
}

function validationLabel(result: U9ValidationResult) {
  const status = result.status === 'Matched' ? '一致' : result.status === 'SpecificationMismatch' ? '规格冲突' : 'U9未找到'
  return `${status}·${result.removalLabel}`
}

async function queryU9(item: PdmMaterial, notify = true): Promise<U9ValidationStatus | 'Failed'> {
  try {
    const [result, readiness] = await Promise.all([
      queryU9Material(item.materialCode, props.token),
      getMaterialRemovalReadiness(item.id, props.token).catch(() => null),
    ])
    const normalizedCode = item.materialCode.trim().toLowerCase()
    const codeMatches = result.items.filter(value => value.u9ItemCode?.trim().toLowerCase() === normalizedCode)
    const removal = readiness
      ? removalStatus(readiness, codeMatches.length > 0)
      : item.sourceSystem === 'U9C' || item.masterOwner === 'U9C'
        ? { label: '保留历史关联', message: 'U9C历史来源物料保留原系统关联，请使用停用。' }
        : { label: '删除校验不可用', message: '未取得PLM引用状态，删除判定保持关闭。' }
    if (codeMatches.length === 0) {
      const message = `U9C未找到编码 ${item.materialCode} 的料品；删除检查：${removal.message}`
      u9ValidationResults[item.id] = { status: 'NotFound', message, removalLabel: removal.label }
      if (notify) ElMessage.warning(message)
      return 'NotFound'
    }

    const normalizeSpecification = (value?: string | null) => (value ?? '').trim().replace(/\s+/g, ' ').toLowerCase()
    const matched = codeMatches.find(value => normalizeSpecification(value.u9Specification) === normalizeSpecification(item.specification))
    if (matched) {
      const message = `U9C料品 ${matched.u9ItemCode} 编码及规格一致（ID：${matched.u9ItemId ?? '未返回'}）；删除检查：${removal.message}`
      u9ValidationResults[item.id] = { status: 'Matched', message, u9Specification: matched.u9Specification, removalLabel: removal.label }
      if (notify) ElMessage.success(message)
      return 'Matched'
    }

    const u9Specifications = [...new Set(codeMatches.map(value => value.u9Specification?.trim() || '空'))]
    const message = `编码 ${item.materialCode} 的规格冲突：PLM为“${item.specification?.trim() || '空'}”，U9C为“${u9Specifications.join('、')}”；删除检查：${removal.message}`
    u9ValidationResults[item.id] = {
      status: 'SpecificationMismatch',
      message,
      u9Specification: u9Specifications.join('、'),
      removalLabel: removal.label,
    }
    if (notify) ElMessage.error(message)
    return 'SpecificationMismatch'
  } catch (error) {
    const message = error instanceof Error ? error.message : 'U9C料品查询失败'
    if (notify) ElMessage.error(message)
    return 'Failed'
  }
}

function syncTaskWorkflowState(task: MaterialSyncTask) {
  const states = applicationsForSyncTask(task).map(application => application.workflowState)
  return states.find(state => state === 'MaterialSyncFailed' || state === 'BomSyncFailed')
    ?? states.find(state => state === 'PendingBomSync')
    ?? states.find(state => state === 'PendingMaterialSync')
}

function syncTaskStatusLabel(task: MaterialSyncTask) {
  if (task.status === 'NeedsReview') return '同步待复核'
  const state = syncTaskWorkflowState(task)
  return state ? workflowLabels[state] : syncLabels[task.status]
}

function syncTaskTagType(task: MaterialSyncTask) {
  const state = syncTaskWorkflowState(task)
  if (state === 'MaterialSyncFailed' || state === 'BomSyncFailed' || task.status === 'Failed') return 'danger'
  if (state === 'PendingMaterialSync' || state === 'PendingBomSync' || task.status === 'PreviewReady') return 'warning'
  return task.status === 'Succeeded' ? 'success' : 'info'
}

function syncTaskError(task: MaterialSyncTask) {
  return applicationsForSyncTask(task).find(application => application.syncError)?.syncError
    ?? applicationsForSyncTask(task).find(application => application.workflowMessage)?.workflowMessage
    ?? task.lastError
    ?? '—'
}

function syncTaskActionLabel(task: MaterialSyncTask) {
  return ['Failed', 'NeedsReview'].includes(task.status) ? '重试同步' : '同步'
}

const batchSyncActionLabel = computed(() => '批量同步到U9C')

async function executeTask(task: MaterialSyncTask) {
  const targetLabel = task.materialCode || task.materialName || '该料品'
  try {
    await ElMessageBox.confirm(
      task.operation !== 'Create' ? `确认将PLM已生效的变更同步至U9C料品 ${targetLabel}？仅处理当前任务的字段范围，回查确认后标记成功。`
        : task.status === 'NeedsReview' ? `确认按当前PLM数据回查 ${targetLabel}？字段一致后确认同步，不会重复创建或覆盖U9C已有料品。`
        : `确认将 ${targetLabel} 同步到U9C？已有同料号仅核对关联，不自动换号或覆盖U9；BOM申请还会继续创建或追加A1 BOM。`,
      '同步到 U9C',
      { type: 'warning', confirmButtonText: '确认同步', cancelButtonText: '取消' },
    )
    syncingTaskId.value = task.id
    ElMessage.info(`正在同步 ${task.materialCode || task.materialName || '该料品'} 到U9C。`)
    const result = await executeMaterialSyncTask(task.id, props.token)
    await load()
    showWorkflowResult(
      result.completed ? 'success' : 'warning',
      result.completed ? '同步完成' : '同步部分完成',
      result.message || (result.completed ? '料号审批与U9C同步流程已完成。' : 'U9C料品已同步，A1 BOM仍待后续条件满足。'),
    )
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    showWorkflowResult('error', '同步失败', error instanceof Error ? error.message : 'U9C料品同步失败')
    await load()
  } finally {
    syncingTaskId.value = null
  }
}

async function retryMaterialSynchronization(material: PdmMaterial) {
  try {
    const available = await listMaterialSyncTasks(props.token, true)
    const task = available.find(item => item.materialId === material.id && item.status !== 'Superseded')
    if (!task) { ElMessage.warning('未找到可重试任务，请刷新料品和审批同步列表后核对。'); return }
    await executeTask(task)
  } catch (error) {
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '同步任务读取失败，请重试。'))
  }
}

async function reconcileSelectedMaster(material: PdmMaterial) {
  if (reactivatingMaterial.value) return
  reactivatingMaterial.value = true
  try {
    await ElMessageBox.confirm(`按原料号核对U9C，并以PLM已批准资料校正差异。${material.u9ReconciliationMessage ?? ''} PLM启停决定、原料号及历史记录会保留；U9C拒绝时显示失败，可重试。`,
      '按PLM同步U9C', { confirmButtonText: '核对并同步', cancelButtonText: '取消', type: 'warning' })
    const result = await reconcileMaterialMaster(material.id, material.rowVersion, true, props.token)
    const index = materials.value.findIndex(item => item.id === result.material.id)
    if (index >= 0) materials.value[index] = result.material
    selectedMaterials.value = []
    ElMessage.success(result.task ? '对账完成，已按PLM资料排队同步U9C，请查看同步结果' : '对账完成，PLM资料已保留，两端当前一致')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '对账失败，PLM资料已保留，请稍后重试。'))
  }
  finally { reactivatingMaterial.value = false }
}

function canExecuteSyncTask(task: MaterialSyncTask) {
  return (task.operation !== 'Create' ? props.canEdit : props.canApprove || props.canDecideMaterialCode)
    && !batchSyncingTasks.value
    && syncingTaskId.value === null
    && currentSynchronizationTasks.value.some(item => item.id === task.id)
    && !['Pending', 'Superseded'].includes(task.status)
}

function canSelectSyncTask(task: MaterialSyncTask) {
  return canExecuteSyncTask(task) && executableSyncStatuses.has(task.status)
}

async function executeSelectedTasks() {
  const targets = selectedExecutableSyncTasks.value
  if (!(props.canApprove || props.canDecideMaterialCode) || targets.length === 0 || batchSyncingTasks.value || syncingTaskId.value !== null) return

  try {
    await ElMessageBox.confirm(
      `确认批量同步已选择的 ${targets.length} 个任务到U9C？系统会逐条处理，同料号仅核对关联，不自动换号或覆盖U9；单条失败不会中断其余任务。`,
      '批量同步到 U9C',
      { type: 'warning', confirmButtonText: '确认批量同步', cancelButtonText: '取消' },
    )
  } catch { return }

  batchSyncingTasks.value = true
  try {
    const batch = await createMaterialSyncBatch(targets.map(task => task.id), props.token)
    await monitorMaterialSyncBatch(batch)
  } catch (error) {
    showWorkflowResult('error', '同步批次提交失败', error instanceof Error ? error.message : 'U9C批量同步任务提交失败')
  } finally {
    batchSyncingTasks.value = false
    selectedSyncTasks.value = []
    syncTaskSelectionTables.value[0]?.clearSelection()
  }
}

async function monitorMaterialSyncBatch(initial: MaterialSyncBatch) {
  let batch = initial
  let displayedProgress = ''
  while (batch.status === 'Queued' || batch.status === 'Running') {
    const progress = batch.status === 'Queued'
      ? `批次已提交，等待后台执行（${batch.completedCount}/${batch.totalCount}）。`
      : `正在按料号升序同步第 ${Math.min(batch.completedCount + 1, batch.totalCount)}/${batch.totalCount} 项：${batch.currentMaterialCode || '正在读取任务'}。`
    if (progress !== displayedProgress) {
      ElMessage.info(progress)
      displayedProgress = progress
    }
    await new Promise(resolve => window.setTimeout(resolve, 1000))
    batch = await getMaterialSyncBatch(batch.id, props.token)
  }

  await load()
  const itemDetails = batch.items
    .filter(item => item.status === 'Waiting' || item.status === 'Failed')
    .map(item => `${item.status === 'Waiting' ? '待处理' : '失败'}：${item.message || item.taskId}`)
  const level: WorkflowResultLevel = batch.status === 'Succeeded' ? 'success'
    : batch.status === 'Failed' ? 'error' : 'warning'
  showWorkflowResult(
    level,
    batch.status === 'Succeeded' ? '同步完成' : batch.status === 'Failed' ? '同步失败' : '同步部分完成',
    `共 ${batch.totalCount} 项，完成 ${batch.succeededCount} 项，等待A1 BOM ${batch.waitingCount} 项，失败 ${batch.failedCount} 项。`,
    itemDetails,
  )
}

async function resumeMaterialSyncBatch() {
  if (!(props.canApprove || props.canDecideMaterialCode) || batchSyncingTasks.value) return
  try {
    const active = (await listMaterialSyncBatches(props.token))
      .find(batch => batch.status === 'Queued' || batch.status === 'Running')
    if (!active) return
    batchSyncingTasks.value = true
    await monitorMaterialSyncBatch(active)
  } catch (error) {
    showWorkflowResult('error', '同步状态读取失败', error instanceof Error ? error.message : 'U9C批量同步状态读取失败')
  } finally {
    batchSyncingTasks.value = false
  }
}

function showPreview(task: MaterialSyncTask) {
  previewTask.value = task
  previewOpen.value = true
}

const normalizeRequestedTab = (value: string) => value === 'tasks' ? 'code-approvals' : value
watch(() => props.requestedTab, value => { if (value) activeTab.value = canViewMaterialTab(normalizeRequestedTab(value)) ? normalizeRequestedTab(value) : 'materials' })
onMounted(() => {
  if (props.requestedTab !== 'materials') activeTab.value = normalizeRequestedTab(props.requestedTab)
  if (!canViewMaterialTab(activeTab.value)) activeTab.value = 'materials'
  void loadMainDirectory()
  void resumeMaterialSyncBatch()
})
const inspection = ref<PdmMaterial>(), inspectionOpen = ref(false)
const inspectionFields = computed(() => inspection.value ? ['materialCode','name','specification','brand','material','remark'].map((key,index) => ({ label: ['料号','名称','型号','品牌','材质','备注'][index]!, value: String(inspection.value![key as keyof PdmMaterial] ?? '—') })) : [])
function inspectMaterial(row: PdmMaterial) { inspection.value = row; inspectionOpen.value = true }
watch(() => props.token, () => { inspectionOpen.value = false; inspection.value = undefined })
</script>

<template>
  <MaterialBrandLibrary v-if="brandLibraryOpen" :token="token" :can-manage="canEdit" @close="brandLibraryOpen = false" />
  <ObjectInspector v-model="inspectionOpen" :title="inspection?.name || '料品详情'" :fields="inspectionFields" />
  <el-dialog v-if="classificationTarget && canEdit" :model-value="true" title="设置 PLM 业务分类" width="min(440px, 96vw)"
    class="pdm-fit-dialog" align-center append-to-body :close-on-click-modal="false" :close-on-press-escape="!classifying"
    :show-close="!classifying" @close="classificationTarget = null">
    <el-form label-position="top" :disabled="classifying" @submit.prevent="saveClassification">
      <el-form-item :label="classificationTarget.materialCode + ' · ' + classificationTarget.name">
        <el-select v-model="classificationKind" aria-label="PLM 业务分类" placeholder="选择分类">
          <el-option v-for="(label, kind) in classificationKinds" :key="kind" :label="label" :value="kind" />
        </el-select>
      </el-form-item>
      <el-button native-type="submit" type="primary" data-pdm-primary :disabled="!classificationKind" :loading="classifying">保存</el-button>
    </el-form>
  </el-dialog>
  <section class="material-page pdm-panel" :aria-busy="loading || materialPageLoading">
    <el-tabs v-model="activeTab" class="material-tabs">
      <el-tab-pane label="料品主档" name="materials">
        <template #label><span class="material-tab-label">料品主档</span></template>
        <div class="material-master-layout" :class="{ 'is-category-collapsed': categoryNavCollapsed }">
          <CategoryNavigation class="material-category-nav" :nodes="materialCategoryNodes" :model-value="selectedMaterialCategoryCode" aria-label="料品分类" all-label="全部料品" :collapsed="categoryNavCollapsed" collapsible default-expand-all @toggle="categoryNavCollapsed = !categoryNavCollapsed" @update:model-value="selectMaterialCategory" />
          <section class="material-master-content" aria-label="料品列表">
            <div class="material-toolbar pdm-toolbar">
              <div class="material-toolbar__actions pdm-toolbar__group"><el-button :loading="loading" :disabled="loading || materialPageLoading" @click="load">刷新</el-button><el-button class="material-select-drafts" aria-label="勾选本页草稿" :disabled="!pageDrafts.length || loading || materialPageLoading || queryingInventory" @click="selectPageDrafts">勾选本页草稿</el-button><el-button v-if="canCreateMaterial" type="primary" @click="openCreate">新增料品</el-button><el-button v-if="canEdit || canManageValidation" :disabled="selectedMaterials.length > 1 ? !canEdit || !canBatchEditSelected : !canEditSelected" @click="selectedMaterials.length > 1 ? openBatchEdit() : openSelectedEdit()">{{ selectedMaterials.length > 1 ? '批量编辑' : '编辑' }}</el-button><el-button v-if="canApprove" :disabled="!canApproveSelected" @click="approveSelected">批准</el-button><el-button @click="brandLibraryOpen = true">品牌库</el-button><MoreActions><el-button v-if="canCreateMaterial" @click="openMaterialImport">批量导入</el-button><el-button :disabled="selectedMaterials.length === 0" :loading="queryingU9" @click="querySelected">查询U9C</el-button><el-button :loading="queryingInventory" :disabled="Object.values(rowInventoryLoading).some(Boolean)" @click="querySelectedInventory">库存查询</el-button><el-button v-if="canEdit" :disabled="!canArchiveSelected" @click="archiveSelected">停用</el-button><el-button v-if="canEdit" :loading="reactivatingMaterial" :disabled="!canReactivateSelected" @click="reactivateSelected">启用</el-button><el-button v-if="canEdit" type="danger" :disabled="!canDeleteSelected" @click="deleteSelected">删除</el-button></MoreActions></div>
              <div class="material-toolbar__filters pdm-toolbar__group"><el-checkbox v-model="showArchived" @change="searchMaterials">显示已停用</el-checkbox><el-select v-model="brandFilter" class="material-brand-filter" clearable filterable remote remote-show-suffix aria-label="筛选品牌" placeholder="筛选品牌" :remote-method="loadBrandFilterOptions" :loading="brandFilterLoading" @visible-change="openBrandFilter"><el-option v-for="brand in brandFilterOptions" :key="brand" :label="brand" :value="brand" /></el-select>
              <el-input v-model="codeFilter" class="material-field-filter" clearable maxlength="128" placeholder="料号" aria-label="按料号筛选" @clear="searchMaterials" @keyup.enter="searchMaterials" />
              <el-input v-model="nameFilter" class="material-field-filter" clearable maxlength="128" placeholder="名称关键词" aria-label="按名称筛选" @clear="searchMaterials" @keyup.enter="searchMaterials" />
              <el-input v-model="specificationFilter" class="material-field-filter" clearable maxlength="128" placeholder="完整规格" aria-label="按规格筛选" @clear="searchMaterials" @keyup.enter="searchMaterials" />
              <SearchField><el-input v-model="query" class="material-toolbar__search" clearable maxlength="128" placeholder="名称/料号/型号/品牌" aria-label="搜索料品" @keyup.enter="searchMaterials" /><template #action><el-button type="primary" class="material-toolbar__search-button" :loading="materialSearchInProgress" @click="searchMaterials">搜索</el-button></template></SearchField>

              </div>
            </div>
            <div class="material-table-shell">
              <el-table ref="materialTable" class="material-table" data-pdm-column-layout="scroll" :data="pagedMaterials" :row-class-name="materialRowClass" height="100%" stripe row-key="id" table-layout="fixed" :fit="true" :empty-text="materialEmptyText" :default-sort="{ prop: 'createdAt', order: 'descending' }" @sort-change="sortMaterials" @selection-change="selectedMaterials = $event">
          <el-table-column align="center" header-align="center" type="selection" width="38" fixed="left" class-name="pdm-column-fixed-width" />
          <el-table-column align="center" header-align="center" prop="materialCode" label="物料编码" sortable="custom" :sort-orders="['ascending', 'descending', null]" min-width="140" fixed="left" :show-overflow-tooltip="actionColumnTooltip">
            <template #default="{ row }">
              <button v-if="row.materialCode" type="button" class="pdm-text-action" v-stocked-material.highlight="row.materialCode" :aria-label="`复制料号 ${row.materialCode}`" title="点击复制料号" @click.stop="copyText(row.materialCode, '料号')">{{ row.materialCode }}</button>
              <span v-else>—</span>
            </template>
          </el-table-column>
          <el-table-column align="center" header-align="center" prop="name" label="名称" sortable="custom" :sort-orders="['ascending', 'descending', null]" min-width="180" fixed="left" :show-overflow-tooltip="actionColumnTooltip">
            <template #default="{ row }">
              <el-tag v-if="row.isRecommended" size="small" type="warning">推荐</el-tag>
              <button type="button" class="pdm-inspect-link pdm-text-action" v-stocked-material="row.materialCode" :aria-label="`查看料品 ${row.materialCode || row.name} 详情`" @click.stop="inspectMaterial(row)">{{ row.name || '详情' }}</button>
              <button v-if="row.kind === 'Unclassified' && canEdit && !row.isArchived" type="button" class="pdm-text-action"
                :aria-label="`归类料品 ${row.materialCode}`" @click.stop="openClassification(row)">未归类</button>
              <span v-else-if="row.kind === 'Unclassified'" class="pdm-muted">未归类</span>
            </template>
          </el-table-column>
          <el-table-column align="center" header-align="center" v-if="canViewRelations" label="关联配置" min-width="88"><template #default="{ row }"><el-button link :type="relationStatus(row).type" :aria-label="`查看 ${row.materialCode} 的关联物料`" @click.stop="openRelationDetail(row)">{{ relationStatus(row).label }}</el-button></template></el-table-column>
          <el-table-column align="center" header-align="center" label="引用" min-width="48"><template #default="{ row }">{{ row.referenceCount ?? 0 }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="库存" min-width="72"><template #default="{ row }"><el-tooltip :content="rowInventoryTooltip(row)" placement="top"><el-button link :type="rowInventoryErrors[row.id] ? 'danger' : 'primary'" :disabled="!row.materialCode || queryingInventory" :loading="rowInventoryLoading[row.id]" :aria-label="`查询 ${row.materialCode} 的库存`" @click.stop="queryRowInventory(row)">{{ rowInventoryErrors[row.id] ? '查询失败' : rowInventoryResults[row.id] ? formatInventoryQuantity(rowInventoryResults[row.id].quantity) : '查询' }}</el-button></el-tooltip></template></el-table-column>
          <el-table-column align="center" header-align="center" prop="specification" label="规格" sortable="custom" :sort-orders="['ascending', 'descending', null]" min-width="220" :show-overflow-tooltip="actionColumnTooltip">
            <template #default="{ row }">
              <button v-if="row.specification" type="button" class="pdm-text-action" :aria-label="`复制规格 ${row.specification}`" title="点击复制规格" @click.stop="copyText(row.specification, '规格')">{{ row.specification }}</button>
              <span v-else>—</span>
            </template>
          </el-table-column>
          <el-table-column align="center" header-align="center" prop="brand" label="品牌" sortable="custom" :sort-orders="['ascending', 'descending', null]" min-width="56" show-overflow-tooltip><template #default="{ row }">{{ row.brand || '—' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="材质" min-width="52" show-overflow-tooltip><template #default="{ row }">{{ row.material || '—' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="表面处理" min-width="64" show-overflow-tooltip><template #default="{ row }">{{ row.surfaceTreatment || '—' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="重量" min-width="54" show-overflow-tooltip><template #default="{ row }">{{ weightLabel(row) }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="备注" min-width="180" show-overflow-tooltip><template #default="{ row }">{{ row.remark || '—' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="选型建议" min-width="100" show-overflow-tooltip><template #default="{ row }">{{ row.selectionAdvice || '—' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="参考价格" min-width="72" show-overflow-tooltip><template #default="{ row }">{{ formatMaterialReferencePrice(row.referencePrice) }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="3D" min-width="48"><template #default="{ row }"><el-button link type="primary" :disabled="attachmentCount(row, 'Model3D') === 0" @click.stop="openAttachmentViewer(row, 'Model3D')">{{ attachmentCount(row, 'Model3D') || '—' }}</el-button></template></el-table-column>
          <el-table-column align="center" header-align="center" label="资料" min-width="48"><template #default="{ row }"><el-button link type="primary" :disabled="attachmentCount(row, 'Document') === 0" @click.stop="openAttachmentViewer(row, 'Document')">{{ attachmentCount(row, 'Document') || '—' }}</el-button></template></el-table-column>
          <el-table-column align="center" header-align="center" prop="createdBy" label="创建人" sortable="custom" :sort-orders="['ascending', 'descending', null]" min-width="70" show-overflow-tooltip><template #default="{ row }"><PersonName :name="displayUserName(row.createdBy)" /></template></el-table-column>
          <el-table-column align="center" header-align="center" prop="createdAt" label="创建时间" sortable="custom" :sort-orders="['descending', 'ascending', null]" min-width="130" show-overflow-tooltip><template #default="{ row }">{{ dateTimeLabel(row.createdAt) }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="计量单位" min-width="76"><template #default="{ row }">{{ u9UnitLabel(row.unitCode) }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="来源/主控" min-width="90"><template #default="{ row }">{{ row.sourceSystem === 'U9C' ? 'U9C' : 'PLM' }}/{{ row.masterOwner === 'U9C' ? '待对账接管' : 'PLM' }}</template></el-table-column>
          <el-table-column align="center" header-align="center" label="状态" min-width="56"><template #default="{ row }"><el-tag :type="row.isArchived ? 'info' : row.approvalStatus === 'Approved' ? 'success' : 'info'">{{ row.isArchived ? '已停用' : row.approvalStatus === 'Approved' ? '已批准' : '草稿' }}</el-tag></template></el-table-column>
          <el-table-column align="center" header-align="center" label="U9C同步/对账" min-width="110"><template #default="{ row }"><el-button v-if="canEdit && ['Failed', 'NeedsReview'].includes(row.syncStatus)" link type="primary" @click.stop="retryMaterialSynchronization(row)">重试同步</el-button><span>{{ row.syncStatus === 'Succeeded' && !row.u9SyncConfirmed ? '待校正' : syncLabels[row.syncStatus] }}</span><el-tooltip v-if="row.u9ReconciliationMessage" :content="row.u9ReconciliationMessage" placement="top"><span> · 对账差异</span></el-tooltip><span v-else-if="row.u9ReconciledAt"> · 已对账</span><el-button v-if="canEdit && row.approvalStatus === 'Approved' && (row.u9ReconciliationMessage || row.masterOwner === 'U9C')" link type="primary" :disabled="reactivatingMaterial || row.syncStatus === 'Pending'" @click.stop="reconcileSelectedMaster(row)">核对并同步</el-button></template></el-table-column>
          <el-table-column align="center" header-align="center" label="U9/删除校验" min-width="112"><template #default="{ row }"><el-tooltip v-if="u9ValidationResults[row.id]" :content="u9ValidationResults[row.id].message" placement="top"><div class="u9-validation" :aria-label="u9ValidationResults[row.id].message"><el-tag :type="u9ValidationResults[row.id].status === 'Matched' ? 'success' : u9ValidationResults[row.id].status === 'SpecificationMismatch' ? 'danger' : 'warning'">{{ validationLabel(u9ValidationResults[row.id]) }}</el-tag></div></el-tooltip><span v-else class="u9-unchecked">未校验</span></template></el-table-column>
              </el-table>
            </div>
            <el-pagination v-model:current-page="currentPage" v-model:page-size="pageSize" class="material-pagination" :page-sizes="[50, 100, 200]" :total="materialTotal" layout="total, sizes, prev, pager, next" />
          </section>
        </div>
      </el-tab-pane>

      <el-tab-pane label="料品库存" name="inventory" lazy>
        <template #label><span class="material-tab-label">料品库存</span></template>
        <MaterialInventory :token="token" :requested-material-code="inventoryRequestedMaterialCode" :request-key="inventoryRequestKey" />
      </el-tab-pane>

      <el-tab-pane v-if="canViewRelations" label="关联配置" name="relations">
        <template #label><span class="material-tab-label">关联配置</span></template>
        <MaterialRelationDirectory
          v-if="activeTab === 'relations'"
          :token="token"
          :relations="materialRelations"
          :can-manage="canManageRelations"
          :can-publish="canPublishRelations"
          :can-change-activity="canPublishRelations && canChangeRelationActivity"
          :can-delete-drafts="canManageRelations && canDeleteRelationDrafts"
          @refresh="loadMaterialRelations"
        />
      </el-tab-pane>

      <el-tab-pane v-if="canViewKits || canManageKits" label="料品套件" name="kits">
        <template #label><span class="material-tab-label">料品套件</span></template>
        <EngineeringKitLibrary v-if="activeTab === 'kits'" :token="token" :can-manage="canManageKits" :can-delete-drafts="canManageKits && canDeleteKitDrafts" :active="active !== false" />
      </el-tab-pane>

      <el-tab-pane v-if="canViewBomHeaders" label="BOM料号" name="bom-headers">
        <template #label><span class="material-tab-label">BOM料号</span></template>
        <BomHeaderMaterialDirectory v-if="activeTab === 'bom-headers'" :token="token" />
      </el-tab-pane>

      <el-tab-pane name="code-approvals" lazy>
        <template #label><span class="material-tab-label">料号审批<em v-if="canReceiveNotices && currentWorkCount">{{ currentWorkCount }}</em></span></template>
        <div class="material-code-approval-workflow">
          <el-tabs v-model="codeApprovalView" class="material-code-approval-subtabs">
          <el-tab-pane v-for="tab in codeApprovalWorkTabs" :key="tab.name" :name="tab.name">
            <template #label><span class="material-code-approval-subtab-label">{{ tab.label }} <em v-if="canReceiveNotices">{{ currentCodeWorkflowRowsByTab[tab.name].length }}</em></span></template>
            <section v-if="codeApprovalView === tab.name" class="material-code-workflow-stage material-code-workflow-stage--unified" :aria-label="tab.title">
              <div class="material-code-workflow-toolbar material-code-approval-toolbar material-sync-toolbar">
                <div class="material-code-approval-toolbar__actions"><template v-if="showCodeDecisions"><el-button type="primary" :disabled="selectedCodeApplications.length === 0 || decidingApplicationId !== null" :loading="batchDecidingApplications" @click="decideSelectedCodeApplications(true)">批量批准</el-button><el-button type="danger" plain :disabled="selectedCodeApplications.length === 0 || batchDecidingApplications || decidingApplicationId !== null" @click="decideSelectedCodeApplications(false)">批量退回</el-button><el-button v-if="canDecideMaterialCode || canApprove" type="primary" plain :disabled="selectedExecutableSyncTasks.length === 0 || batchSyncingTasks || syncingTaskId !== null" :loading="batchSyncingTasks" @click="executeSelectedTasks">{{ batchSyncActionLabel }}</el-button></template><el-button aria-label="刷新料号审批" :loading="codeApplicationsLoading" :disabled="batchDecidingApplications || decidingApplicationId !== null || syncingTaskId !== null || batchSyncingTasks" @click="loadCodeApplications">刷新</el-button></div>
                <span v-if="showCodeDecisions">已选 {{ selectedCodeApplications.length }} 项待审批<template v-if="canDecideMaterialCode || canApprove">、{{ selectedExecutableSyncTasks.length }} 项可同步</template></span>
              </div>
              <div class="material-code-approval-table-shell">
                <el-table ref="syncTaskSelectionTables" class="material-code-approval-table material-code-approval-table--pending material-sync-table material-code-sync-table--pending material-code-workflow-table" :data="pagedCurrentCodeWorkflowRows" row-key="id" stripe table-layout="fixed" :fit="true" empty-text="当前没有待处理记录" @selection-change="setWorkflowSelection">
                  <el-table-column v-if="showCodeDecisions" type="selection" width="38" :selectable="canSelectCodeWorkflowRow" />
                  <el-table-column label="申请类型" width="76"><template #default="{ row }">{{ workflowRowTypeLabel(row) }}</template></el-table-column>
                  <el-table-column label="来源" width="150" show-overflow-tooltip><template #default="{ row }">{{ workflowRowSourceLabel(row) }}</template></el-table-column>
                  <el-table-column label="BOM层级" width="88" show-overflow-tooltip><template #default="{ row }">{{ workflowRowTargetLabel(row) }}</template></el-table-column>
                  <el-table-column label="料号分类" width="148"><template #default="{ row }"><el-select v-if="row.approval?.status === 'Pending' && !row.approval.masterMaterial && (row.approval.canDecide ?? canDecideMaterialCode)" class="material-code-approval-category" :model-value="approvalCategoryCode(row.approval)" filterable :disabled="decidingApplicationId === row.approval.id || batchDecidingApplications" @update:model-value="setApprovalCategoryCode(row.approval, String($event))"><el-option v-for="category in creatableCategories" :key="category.code" :label="`${category.code} ${category.name}`" :value="category.code" /></el-select><span v-else>{{ row.approval?.categoryCode || row.syncTask?.categoryCode || defaultStandardApprovalCategoryCode || '—' }}</span></template></el-table-column>
                  <el-table-column label="PLM料号" width="110" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material.highlight="workflowRowMaterialCode(row)">{{ workflowRowMaterialCode(row) || '—' }}</span></template></el-table-column>
                  <el-table-column label="名称" width="110" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material="workflowRowMaterialCode(row)">{{ row.approval?.applicationName || row.approval?.bomItemName || row.syncTask?.materialName || '—' }}</span></template></el-table-column>
                  <el-table-column label="型号" width="90" show-overflow-tooltip><template #default="{ row }">{{ row.approval?.specification || row.syncTask?.specification || '—' }}</template></el-table-column>
                  <el-table-column label="品牌" width="72" show-overflow-tooltip><template #default="{ row }">{{ row.approval?.brand || row.syncTask?.brand || '—' }}</template></el-table-column>
                  <el-table-column label="申请人" width="82" show-overflow-tooltip><template #default="{ row }"><PersonName :name="displayUserName(row.approval?.requestedBy || row.syncTask?.requestedBy || '')" /></template></el-table-column>
                  <el-table-column label="申请时间" width="124" show-overflow-tooltip><template #default="{ row }">{{ row.approval?.requestedAt ? dateTimeLabel(row.approval.requestedAt) : row.syncTask?.requestedAt ? dateTimeLabel(row.syncTask.requestedAt) : '—' }}</template></el-table-column>
                  <el-table-column label="当前节点／状态" min-width="160"><template #default="{ row }"><el-tag :title="applicationApprovalHistory(row.approval)" :type="workflowRowStatusType(row)">{{ workflowRowStatusLabel(row) }}</el-tag></template></el-table-column>
                  <el-table-column label="说明" min-width="180"><template #default="{ row }">{{ workflowRowDescription(row) }}
                    <ApprovalNoteEditor v-if="row.approval?.approvalWorkflow" v-model="approvalNotes[row.approval.id]" label="料号申请说明"
                      :identity="row.approval.id + ':' + row.approval.rowVersion" :nodes="row.approval.approvalWorkflow.nodes"
                      :editable="!!(row.approval.canDecide && pendingNode(row.approval)?.policy?.editBusinessNote)" />
                  </template></el-table-column>
                  <el-table-column label="操作" width="150"><template #default="{ row }"><template v-if="row.approval?.status === 'Pending'"><el-button v-if="row.approval.masterMaterial ? canApprove : (row.approval.canDecide ?? canDecideMaterialCode)" link type="primary" :loading="decidingApplicationId === row.approval.id" :disabled="batchDecidingApplications" @click="decideCodeApplication(row.approval, true)">批准</el-button><el-button v-if="canRejectCodeApplication(row.approval)" link type="danger" :disabled="decidingApplicationId === row.approval.id || batchDecidingApplications" @click="decideCodeApplication(row.approval, false)">退回</el-button><el-button v-if="row.approval.canEmergencyDecide && !row.approval.canDecide" link type="warning" :disabled="!!decidingApplicationId || batchDecidingApplications" @click="emergencyCodeApplication(row.approval, true)">紧急代批</el-button><el-button v-if="row.approval.canEmergencyDecide && !row.approval.canDecide" link type="danger" :disabled="!!decidingApplicationId || batchDecidingApplications" @click="emergencyCodeApplication(row.approval, false)">紧急代退回</el-button></template><template v-else-if="row.syncTask"><el-button link type="primary" @click="showPreview(row.syncTask)">查看请求</el-button><el-button v-if="canExecuteSyncTask(row.syncTask)" link type="primary" :disabled="batchSyncingTasks" :loading="syncingTaskId === row.syncTask.id" @click="executeTask(row.syncTask)">{{ syncTaskActionLabel(row.syncTask) }}</el-button></template><span v-else>—</span></template></el-table-column>
                </el-table>
              </div>
              <el-pagination v-model:current-page="pendingApprovalPage" class="material-workflow-pagination material-pending-approval-pagination material-code-workflow-pagination" :page-size="workflowPageSize" :total="visibleCodeWorkflowRows.length" layout="total, prev, pager, next" size="small" @current-change="changePendingApprovalPage" />
            </section>
          </el-tab-pane>
          <el-tab-pane name="history">
            <template #label><span class="material-code-approval-subtab-label">审批/同步历史 <em>{{ historyWorkCount }}</em></span></template>
            <section class="material-code-workflow-stage material-code-workflow-stage--unified" aria-label="料号审批与U9C同步历史">
              <div class="material-code-workflow-toolbar"><el-button aria-label="刷新审批同步历史" :loading="codeApplicationsLoading" :disabled="batchDecidingApplications || decidingApplicationId !== null || syncingTaskId !== null || batchSyncingTasks" @click="loadCodeApplications">刷新</el-button></div>
              <div class="material-code-approval-table-shell">
                <el-table class="material-code-approval-table material-code-approval-table--history material-code-workflow-table" :data="pagedHistoryCodeWorkflowRows" row-key="id" stripe table-layout="fixed" :fit="true" empty-text="尚无审批或同步历史">
                  <el-table-column label="申请类型" width="76"><template #default="{ row }">{{ workflowRowTypeLabel(row) }}</template></el-table-column>
                  <el-table-column label="来源" width="150" show-overflow-tooltip><template #default="{ row }">{{ workflowRowSourceLabel(row) }}</template></el-table-column>
                  <el-table-column label="BOM层级" width="88" show-overflow-tooltip><template #default="{ row }">{{ workflowRowTargetLabel(row) }}</template></el-table-column>
                  <el-table-column label="料号分类" width="148"><template #default="{ row }">{{ row.approval?.categoryCode || row.syncTask?.categoryCode || defaultStandardApprovalCategoryCode || '—' }}</template></el-table-column>
                  <el-table-column label="PLM料号" width="110" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material.highlight="workflowRowMaterialCode(row)">{{ workflowRowMaterialCode(row) || '—' }}</span></template></el-table-column>
                  <el-table-column label="名称" width="110" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material="workflowRowMaterialCode(row)">{{ row.approval?.applicationName || row.approval?.bomItemName || row.syncTask?.materialName || '—' }}</span></template></el-table-column>
                  <el-table-column label="型号" width="90" show-overflow-tooltip><template #default="{ row }">{{ row.approval?.specification || row.syncTask?.specification || '—' }}</template></el-table-column>
                  <el-table-column label="品牌" width="72" show-overflow-tooltip><template #default="{ row }">{{ row.approval?.brand || row.syncTask?.brand || '—' }}</template></el-table-column>
                  <el-table-column label="处理人" width="82" show-overflow-tooltip><template #default="{ row }"><PersonName :name="historyProcessorName(row)" /></template></el-table-column>
                  <el-table-column label="完成时间" width="124" show-overflow-tooltip><template #default="{ row }">{{ dateTimeLabel(row.completedAt) }}</template></el-table-column>
                  <el-table-column label="状态" width="100"><template #default="{ row }"><el-tag :type="workflowRowStatusType(row)">{{ workflowRowStatusLabel(row) }}</el-tag></template></el-table-column>
                  <el-table-column label="说明" min-width="180"><template #default="{ row }">{{ workflowRowDescription(row) }}
                    <ApprovalNoteEditor v-if="row.approval?.approvalWorkflow" v-model="approvalNotes[row.approval.id]" label="料号申请说明"
                      :identity="row.approval.id + ':' + row.approval.rowVersion" :nodes="row.approval.approvalWorkflow.nodes"
                      :editable="!!(row.approval.canDecide && pendingNode(row.approval)?.policy?.editBusinessNote)" />
                  </template></el-table-column>
                </el-table>
              </div>
              <el-pagination v-model:current-page="historyWorkflowPage" class="material-workflow-pagination material-history-workflow-pagination" :page-size="workflowPageSize" :total="historyCodeWorkflowRows.length" layout="total, prev, pager, next" size="small" />
            </section>
          </el-tab-pane>
          </el-tabs>
        </div>
      </el-tab-pane>

      <el-tab-pane v-if="canManageIntegration" label="取号设置" name="numbering-settings">
        <template #label><span class="material-tab-label">取号设置</span></template>
        <div class="material-numbering-settings-scroll">
          <section class="material-duplicate-settings" aria-label="料品查重与审核规则设置">
            <header><div><strong>全局查重规则（按分类配置字段）</strong><p>全局查询PLM料品主档，分类不参与查重；按待保存料品所属分类取规则。所选字段必填，忽略首尾空格和大小写，全部相同即判重。右侧审核规则适用于单个新增料品，Excel 批量导入统一生成待审核草稿。</p></div><div class="material-rules-header-actions"><el-input-number class="material-numbering-settings__input" v-model="numberingStartSequence" aria-label="PLM料号起始流水" :min="1000000" :max="9999999" :step="1" :precision="0" /><el-button type="primary" :loading="savingNumberingSettings" @click="saveNumberingSettings">保存基线设置</el-button><el-button type="primary" :loading="savingMaterialRules" @click="saveMaterialRules">保存规则</el-button></div></header>
            <div class="material-duplicate-rule-list">
              <div v-for="rule in duplicateRules" :key="rule.categoryCode" class="material-duplicate-rule-row">
                <span>{{ rule.categoryCode }} {{ categories.find(category => category.code === rule.categoryCode)?.name || '' }}</span>
                <el-checkbox-group v-model="rule.fields"><el-checkbox v-for="field in duplicateFieldOptions" :key="field.value" :value="field.value">{{ field.label }}</el-checkbox></el-checkbox-group>
                <el-switch
                  class="material-approval-rule-control"
                  :model-value="approvalRules.find(item => item.categoryCode === rule.categoryCode)?.requiresApproval ?? true"
                  active-text="需要审核"
                  inactive-text="免审核"
                  @update:model-value="updateApprovalRequirement(rule.categoryCode, $event)"
                />
              </div>
            </div>
          </section>
        </div>
      </el-tab-pane>

      <el-tab-pane label="分类维护" name="rules">
        <template #label><span class="material-tab-label">分类维护</span></template>
        <div class="category-layout">
          <aside class="category-tree-panel">
            <div class="category-actions"><el-button v-if="canManageIntegration" size="small" @click="startCategory(null)">新增根分类</el-button><el-button v-if="canManageIntegration" size="small" :disabled="!selectedCategoryCode" @click="startCategory(selectedCategoryCode)">新增下级</el-button></div>
            <el-tree :data="categoryTree" node-key="code" default-expand-all :expand-on-click-node="false" @node-click="selectCategory">
              <template #default="{ data }"><span class="category-node"><span>{{ data.code }} {{ data.name }}</span><el-tag v-if="data.allowCreate" size="small" type="success">可创建</el-tag><el-tag v-else size="small" type="info">屏蔽</el-tag></span></template>
            </el-tree>
          </aside>
          <section class="category-editor">
            <div v-if="!selectedCategoryCode && !categoryCreating" class="category-empty">请选择分类查看设置，或新增分类。</div>
            <el-form v-else label-position="top">
              <div class="form-grid">
                <el-form-item label="分类编码" required><el-input v-model="categoryDraft.code" :disabled="!categoryCreating || !canManageIntegration" /></el-form-item>
                <el-form-item label="分类名称" required><el-input v-model="categoryDraft.name" :disabled="!canManageIntegration" /></el-form-item>
                <el-form-item label="上级分类"><el-select v-model="categoryDraft.parentCode" clearable filterable :disabled="!canManageIntegration"><el-option v-for="item in categories.filter(item => item.code !== categoryDraft.code)" :key="item.code" :label="`${item.code} ${item.name}`" :value="item.code" /></el-select></el-form-item>
                <el-form-item label="U9C分类ID"><el-input v-model="categoryDraft.u9CategoryId" :disabled="!canManageIntegration" placeholder="同步后保存稳定ID" /></el-form-item>
                <el-form-item label="PLM业务分类"><el-select v-model="categoryDraft.pdmKind" clearable :disabled="!canManageIntegration"><el-option label="电气件" value="Electrical" /><el-option label="机械外购件" value="Standard" /><el-option label="非标机加件" value="NonStandard" /><el-option label="产品/组件" value="Product" /></el-select></el-form-item>
                <el-form-item label="默认供给方式"><el-select v-model="categoryDraft.defaultSupplyMode" :disabled="!canManageIntegration"><el-option label="采购" value="Purchase" /><el-option label="自制" value="Manufacture" /><el-option label="委外" value="Outsource" /></el-select></el-form-item>
                <el-form-item label="编号前缀"><el-input v-model="categoryDraft.numberPrefix" :disabled="!canManageIntegration" :placeholder="categoryDraft.code" /></el-form-item>
                <el-form-item label="流水位数"><el-input-number v-model="categoryDraft.sequenceLength" :min="1" :max="9" :disabled="!canManageIntegration || categoryDraft.allowCreate" /><p class="field-help">开放创建的分类固定为7位。</p></el-form-item>
                <el-form-item label="流水范围"><el-input v-model="categoryDraft.counterScope" :disabled="!canManageIntegration" :placeholder="categoryDraft.code" /></el-form-item>
                <el-form-item label="排序号"><el-input-number v-model="categoryDraft.sortOrder" :disabled="!canManageIntegration" /></el-form-item>
              </div>
              <div class="category-switches"><el-switch v-model="categoryDraft.allowCreate" :disabled="!canManageIntegration" active-text="开放创建" inactive-text="屏蔽创建" /><el-switch v-model="categoryDraft.isVisible" :disabled="!canManageIntegration" active-text="PLM可见" /><el-switch v-model="categoryDraft.isActive" :disabled="!canManageIntegration" active-text="U9C有效" /></div>
              <p class="field-help">开放创建控制新增料品与取号。同步范围请到「系统设置 → 系统接口 → 料品同步」单独勾选。屏蔽创建后，现有料品仍可查询并供历史 BOM 引用。</p>
              <p class="field-help">当前流水 {{ categoryDraft.currentSequence }} · 下一个编号 {{ categoryDraft.numberPrefix || categoryDraft.code }}{{ Math.max(categoryDraft.currentSequence + 1, numberingStartSequence).toString().padStart(categoryDraft.sequenceLength, '0') }}</p>
              <el-button v-if="canManageIntegration" type="primary" @click="saveCategory">保存分类</el-button>
            </el-form>
          </section>
        </div>
      </el-tab-pane>

    </el-tabs>

    <MaterialEditorDialog
      :error-message="editorError"
      :token="token"
      v-model="editorOpen"
      :editing-id="editingId"
      :main-material="editingMaterial"
      :initial-tab="editorInitialTab"
      :can-edit="canEdit || (!editingId && canCreateMaterial)"
      :can-delete-attachments="canEdit"
      :can-manage-drawings="canManageKits && !editingMaterial?.isArchived"
      :can-view-relations="canViewRelations"
      :can-manage-relations="canManageRelations"
      :can-publish-relations="canPublishRelations"
      :form="form"
      :categories="creatableCategories"
      :brands="brandOptions"
      :material-code-placeholder="materialCodePlaceholder"
      :attachments="editorAttachments"
      :saving="saving || changingCover"
      :uploading-kind="uploadingAttachmentKind"
      :upload-progress="attachmentUploadProgress"
      :cover-url="coverUrl"
      :cover-attachment-id="editingMaterial?.coverImageAttachmentId"
      :changing-cover="changingCover"
      :u9-fields-locked="editorU9FieldsLocked" :u9-review-required="editingMaterial?.syncStatus === 'NeedsReview' && !editingMaterial?.u9SyncConfirmed"
      @category-change="applyCategoryDefaults"
      @attachment-files="handleAttachmentFiles"
      @attachments-changed="editorAttachments = $event; load()"
      @download-attachment="downloadAttachment"
      @attachment-deleted="editorAttachmentDeleted"
      @clear-cover="changeCover(null)"
      @set-cover="changeCover"
      @save="saveMaterial"
      @relations-changed="handleRelationsChanged"
    />

    <el-dialog v-model="attachmentViewerOpen" :title="attachmentViewerTitle" width="620px">
      <el-table v-loading="attachmentViewerLoading" :data="attachmentViewerItems" empty-text="暂无附件" max-height="420">
        <el-table-column prop="originalFileName" label="文件名" min-width="210" show-overflow-tooltip />
        <el-table-column label="大小" width="90"><template #default="{ row }">{{ fileSizeLabel(row.fileLength) }}</template></el-table-column>
        <el-table-column prop="uploadedBy" label="上传人" width="100" show-overflow-tooltip />
        <el-table-column label="上传时间" width="145"><template #default="{ row }">{{ dateTimeLabel(row.uploadedAt) }}</template></el-table-column>
        <el-table-column label="操作" width="64"><template #default="{ row }"><el-button link type="primary" @click="downloadAttachment(row)">下载</el-button></template></el-table-column>
      </el-table>
    </el-dialog>

    <el-dialog v-model="batchEditorOpen" title="批量编辑料品" width="680px">
      <p class="batch-editor-note">已选择 {{ selectedMaterials.length }} 个料品。只会修改勾选的字段；逐条提交，失败料品保持原数据。</p>
      <el-form label-position="top" class="batch-editor-form">
        <el-checkbox-group v-model="batchFields">
          <div class="form-grid">
            <el-form-item><template #label><el-checkbox value="supplyMode">供给方式</el-checkbox></template><el-select v-model="batchForm.supplyMode" :disabled="!batchFields.includes('supplyMode')"><el-option label="采购" value="Purchase" /><el-option label="自制" value="Manufacture" /><el-option label="委外" value="Outsource" /></el-select></el-form-item>
            <el-form-item><template #label><el-checkbox value="unitCode">计量单位</el-checkbox></template><el-select v-model="batchForm.unitCode" filterable :disabled="!batchFields.includes('unitCode')"><el-option v-for="unit in u9UnitOptions" :key="unit.code" :label="unit.name" :value="unit.code" /></el-select></el-form-item>
            <el-form-item><template #label><el-checkbox value="specification">规格</el-checkbox></template><el-input v-model="batchForm.specification" :disabled="!batchFields.includes('specification')" /></el-form-item>
            <el-form-item><template #label><el-checkbox value="material">材质</el-checkbox></template><el-input v-model="batchForm.material" :disabled="!batchFields.includes('material')" /></el-form-item>
            <el-form-item><template #label><el-checkbox value="brand">品牌</el-checkbox></template><MaterialBrandSelect v-model="batchForm.brand" :token="token" :disabled="!batchFields.includes('brand')" /></el-form-item>
            <el-form-item><template #label><el-checkbox value="surfaceTreatment">表面处理</el-checkbox></template><el-input v-model="batchForm.surfaceTreatment" :disabled="!batchFields.includes('surfaceTreatment')" /></el-form-item>
          </div>
          <el-form-item><template #label><el-checkbox value="remark">备注</el-checkbox></template><el-input v-model="batchForm.remark" type="textarea" :rows="3" :disabled="!batchFields.includes('remark')" /></el-form-item>
        </el-checkbox-group>
      </el-form>
      <template #footer><el-button @click="batchEditorOpen = false">取消</el-button><el-button type="primary" :loading="saving" @click="saveBatchEdit">保存批量修改</el-button></template>
    </el-dialog>

    <el-dialog v-model="importDialogOpen" title="Excel批量新增料品" width="900px" class="material-import-dialog">
      <input ref="importFileInput" class="pdm-visually-hidden" type="file" accept=".xlsx" @change="selectImportFile">
      <div class="material-import-header" v-html="`<style>${projectHeaderCss}</style>${projectHeaderHtml({title:'料品导入预检',company:'UPTON 阿普顿',scope:'全局料品',versionLabel:'模板版本',version:'V1',exportedAt:new Date().toLocaleString('sv-SE',{timeZone:'Asia/Shanghai'}),exportedBy:'—',fields:[{key:'文件',value:importFile?.name || '未选择'},{key:'适用格式',value:'XLSX'},{key:'数据范围',value:'全局料品'},{key:'状态',value:importPreview ? '预检完成，待确认' : '等待预检'}]})}`"></div>
      <div class="material-import-actions">
        <el-button @click="downloadImportTemplate">下载Excel模板</el-button>
        <el-button type="primary" :loading="importPreviewing" @click="importFileInput?.click()">{{ importFile ? '重新选择Excel' : '上传Excel' }}</el-button>
        <span>{{ importFile?.name || '请先下载模板并填写；单次最多1000行、10MB。' }}</span>
      </div>
      <el-alert title="请填写 U9C 分类编码、物料名称、计量单位和规格型号。单位默认“个”。导入后生成草稿，标准化审核通过后才会同步 U9C。0204 料品审批前需填写材质。" type="info" :closable="false" show-icon />
      <div v-if="importPreview" class="material-import-summary" :class="{ 'has-errors': importPreview.errorCount > 0 }">
        <strong>预检结果</strong><span>共 {{ importPreview.totalCount }} 行</span><span>可导入 {{ importPreview.validCount }} 行</span><span>错误 {{ importPreview.errorCount }} 行</span>
      </div>
      <el-table v-if="importPreview" :data="importPreview.rows" max-height="390" stripe empty-text="没有数据行">
        <el-table-column prop="rowNumber" label="Excel行" width="72" />
        <el-table-column prop="categoryCode" label="分类编码" width="100" />
        <el-table-column prop="name" label="物料名称" min-width="150" show-overflow-tooltip />
        <el-table-column prop="unitCode" label="单位" width="72"><template #default="{ row }">{{ u9UnitLabel(row.unitCode) }}</template></el-table-column>
        <el-table-column prop="specification" label="规格型号" min-width="150" show-overflow-tooltip />
        <el-table-column label="校验结果" min-width="230"><template #default="{ row }"><el-tag v-if="!row.errors.length" type="success">可导入</el-tag><span v-else class="material-import-errors">{{ row.errors.join('；') }}</span></template></el-table-column>
      </el-table>
      <template #footer><el-button @click="importDialogOpen=false">取消</el-button><el-button type="primary" :loading="importingMaterials" :disabled="!importPreview || importPreview.errorCount > 0 || importPreview.validCount === 0" @click="confirmMaterialImport">确认导入</el-button></template>
    </el-dialog>

    <el-dialog v-model="previewOpen" title="U9C请求预览" width="760px"><div v-if="previewTask" class="preview-meta"><span>关联号：{{ previewTask.correlationId }}</span><span>SHA-256：{{ previewTask.payloadSha256 }}</span></div><pre v-if="previewTask" class="payload-preview">{{ previewTask.payloadJson }}</pre></el-dialog>
  </section>
</template>

<style scoped>
.material-toolbar__actions :deep(.pdm-more-actions > summary){width:80px;min-width:80px;max-width:80px}
.material-master-content .material-toolbar,
.material-master-content .material-toolbar__filters {flex-wrap:wrap}
.material-master-content .material-toolbar__filters {flex:1 1 460px}
.material-toolbar .material-field-filter {width:134px;min-width:108px;flex:0 1 134px}

.material-toolbar__actions :deep(.el-button.material-select-drafts){min-width:88px!important;flex:0 0 88px}
.material-toolbar__search{width:clamp(220px,20vw,340px)!important;min-width:160px!important;flex:0 1 340px!important}
.material-import-actions{display:flex;align-items:center;gap:8px;margin-bottom:12px}.material-import-actions>span{min-width:0;overflow:hidden;color:var(--pdm-muted);text-overflow:ellipsis;white-space:nowrap}.material-import-summary{display:flex;align-items:center;gap:18px;margin:12px 0 8px;padding:9px 12px;border:1px solid var(--pdm-green-border);border-radius:6px;background:var(--pdm-green-soft);color:var(--pdm-green)}.material-import-summary.has-errors{border-color:var(--pdm-danger-border);background:var(--pdm-danger-soft);color:var(--pdm-danger)}.material-import-errors{color:var(--pdm-danger);line-height:1.4}.material-import-dialog :deep(.el-alert){margin-bottom:10px}
@media(max-width:1000px){.material-page .material-toolbar{flex-wrap:wrap}.material-page .material-toolbar__actions{flex:0 0 auto;max-width:100%;flex-wrap:wrap}}
.material-table :deep(.el-table__body tr.is-pending-material > td.el-table__cell){background-color:var(--pdm-orange-soft)}
.material-table :deep(.el-table__body tr.is-pending-material:hover > td.el-table__cell){background-color:var(--pdm-change-highlight-hover)}
.material-master-layout{display:grid;grid-template-columns:200px minmax(0,1fr);gap:var(--pdm-container-gap);min-width:0;background:var(--shell-content-bg)}.material-master-layout.is-category-collapsed{grid-template-columns:34px minmax(0,1fr)}.material-master-content{min-width:0;padding:10px;border:1px solid var(--pdm-border-soft);border-radius:8px;background:var(--pdm-surface);overflow:hidden}
.material-page{min-width:0;min-height:calc(100vh - 112px);overflow:hidden;padding:5px 28px 28px}.material-tabs{min-width:0;max-width:100%}.material-tabs :deep(.el-tabs__content),.material-tabs :deep(.el-tab-pane){min-width:0;max-width:100%;overflow:hidden}.material-toolbar{display:flex;min-width:0;align-items:center;justify-content:flex-start;flex-wrap:nowrap;gap:5px;margin-bottom:14px;font-size:11px}.material-toolbar__actions,.material-toolbar__filters{display:flex;min-width:0;align-items:center;flex-wrap:nowrap;gap:5px}.material-toolbar__actions{flex:0 1 auto}.material-toolbar__filters{flex:1 1 260px}.material-toolbar :deep(.el-button),.material-toolbar :deep(.el-checkbox__label),.material-toolbar :deep(.el-input__inner),.material-toolbar :deep(.el-select__placeholder),.material-toolbar :deep(.el-select__selected-item){font-size:11px}.material-toolbar__actions :deep(.el-button){width:clamp(60px,5vw,80px);height:var(--pdm-button-default);flex:1 1 60px;margin-left:0;padding:0}.material-toolbar__filters :deep(.el-checkbox){flex:0 0 auto}.material-brand-filter{width:110px;min-width:80px;flex:0 1 110px}.material-toolbar .el-input{width:auto;min-width:80px;flex:1 1 180px}.material-table{width:100%;min-width:0;max-width:100%;box-sizing:border-box}.material-table :deep(.el-table__inner-wrapper),.material-table :deep(.el-scrollbar),.material-table :deep(.el-scrollbar__wrap){max-width:100%}.material-table :deep(.el-scrollbar__wrap){overflow-x:auto}.material-table :deep(.el-table__cell){font-size:11px;text-align:center}.material-table :deep(.cell){overflow:hidden;padding:0 6px;text-overflow:ellipsis;white-space:nowrap}.material-table :deep(.el-button),.material-table :deep(.el-tag){font-size:11px}.u9-validation{display:flex;align-items:center;justify-content:center;white-space:nowrap}.u9-unchecked{color:var(--pdm-muted);font-size:11px}.batch-editor-note{margin:0 0 14px;color:var(--pdm-muted);font-size:11px}.batch-editor-form :deep(.el-checkbox){margin-right:0}.material-numbering-settings{display:flex;align-items:center;gap:12px;margin-bottom:12px;padding:12px 16px;border:1px solid var(--pdm-theme-accent-border);border-radius:var(--pdm-radius-panel);background:var(--pdm-theme-accent-soft)}.material-numbering-settings__description{min-width:0;flex:1}.material-numbering-settings strong{color:var(--pdm-text);font-size:12px}.material-numbering-settings p{margin:3px 0 0;color:var(--pdm-text-soft);line-height:1.4}.material-numbering-settings__input{width:284px;flex:0 0 284px}.category-layout{display:grid;grid-template-columns:min(400px,100%) minmax(0,1fr);grid-template-rows:minmax(0,1fr);gap:18px;height:100%;min-height:0}.category-tree-panel,.category-editor{padding:18px;border:1px solid var(--pdm-border-soft);border-radius:var(--pdm-radius-panel);background:var(--pdm-table-header)}.category-actions{display:flex;gap:8px;margin-bottom:14px}.category-node{display:flex;align-items:center;justify-content:space-between;gap:12px;width:100%;padding-right:8px}.category-empty{display:grid;min-height:420px;place-items:center;color:var(--pdm-muted)}.category-switches{display:flex;flex-wrap:wrap;gap:24px;margin:2px 0 14px}.form-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));column-gap:18px}.field-help{width:100%;margin:6px 0 0;color:var(--pdm-muted);font-size:11px;line-height:1.4}.weight-unit{width:76px;margin-left:8px}.preview-meta{display:grid;gap:6px;margin-bottom:12px;color:var(--pdm-muted);font-size:12px;word-break:break-all}.payload-preview{max-height:480px;overflow:auto;padding:18px;border-radius:var(--pdm-radius-panel);background:var(--pdm-text);color:var(--pdm-surface);font:12px/1.4 var(--pdm-font-mono);white-space:pre-wrap;word-break:break-all}.material-tabs :deep(.el-tabs__content){font-size:var(--pdm-font-size-body)}:global(.material-editor-dialog),:global(.material-editor-dialog *){font-size:11px}:global(.material-editor-dialog .el-dialog__title){font-size:11px!important}@media(max-width:1000px){.material-page{padding:5px 18px 18px}.material-toolbar__actions :deep(.el-button){width:48px;min-width:48px!important;flex:0 0 48px}.material-brand-filter{width:70px;min-width:70px;flex-basis:70px}.material-toolbar .el-input{min-width:70px;flex-basis:70px}.material-numbering-settings{align-items:stretch;flex-direction:column}.category-layout{grid-template-columns:minmax(0,1fr);grid-template-rows:minmax(0,min(48%,360px)) minmax(0,1fr)}.form-grid{grid-template-columns:1fr}}
.category-tree-panel, .category-editor { box-sizing: border-box; min-width: 0; min-height: 0; }
.category-tree-panel { display: flex; flex-direction: column; width: min(400px, 100%); }
.category-actions { flex: 0 0 auto; }
.category-tree-panel :deep(.el-tree) { min-height: 0; overflow: auto; }
.category-editor { overflow: auto; }
.category-node { box-sizing: border-box; min-width: 0; }
.category-node > span:first-child { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.category-node :deep(.el-tag) { flex-shrink: 0; }
.material-numbering-settings-scroll{height:100%;box-sizing:border-box;overflow-y:auto;padding-right:4px}.material-duplicate-settings{padding:14px 16px;border:1px solid var(--pdm-border-soft);border-radius:var(--pdm-radius-panel);background:var(--pdm-surface)}.material-duplicate-settings>header{display:flex;align-items:flex-start;justify-content:space-between;gap:12px;margin-bottom:10px}.material-duplicate-settings>header p{margin:3px 0 0;color:var(--pdm-muted);line-height:1.4}.material-duplicate-rule-list{display:grid;gap:6px}.material-duplicate-rule-row{display:grid;grid-template-columns:minmax(180px,240px) minmax(260px,1fr) 170px;align-items:center;gap:12px;padding:8px 10px;border-radius:6px;background:var(--pdm-table-header)}.material-duplicate-rule-row>span{font-weight:600}.material-duplicate-rule-row :deep(.el-checkbox){margin-right:18px}.material-approval-rule-control{justify-self:end}@media(max-width:800px){.material-duplicate-rule-row{grid-template-columns:1fr}.material-approval-rule-control{justify-self:start}}
.material-page{height:100%;min-height:0;display:flex;flex-direction:column}.material-tabs{min-height:0;flex:1 1 auto;display:flex;flex-direction:column}.material-tabs :deep(.el-tabs__header .el-tabs__item){font-size:12px;font-weight:600}.material-tabs :deep(.el-tabs__content){min-height:0;flex:1 1 auto}.material-tabs :deep(.el-tab-pane){height:100%;min-height:0}.material-master-layout{height:100%;min-height:0}.material-master-content{display:flex;flex-direction:column}.material-toolbar{flex:0 0 auto;margin-bottom:5px}.material-table-shell{min-height:0;flex:1 1 auto}.material-table{height:100%}.material-pagination{flex:0 0 auto;justify-content:flex-end;margin-top:5px}.material-pagination :deep(.el-pagination__total),.material-pagination :deep(.el-select__selected-item),.material-pagination :deep(button),.material-pagination :deep(.number){font-size:11px}
.material-tab-label{display:inline-flex;align-items:center;gap:5px}.material-tab-label em{min-width:18px;height:18px;padding:0 5px;border-radius:9px;background:var(--pdm-blue);color:var(--pdm-surface);font-size:11px;font-style:normal;font-weight:600;line-height:18px;text-align:center}
.material-table :deep(.el-table__body tr.el-table__row){height:30px}.material-table :deep(.el-table__body td.el-table__cell){height:30px;padding:0}.material-table :deep(.el-table__body .el-tag){height:20px;padding-top:0;padding-bottom:0;line-height:18px}
.material-code-approval-workflow{height:100%;min-height:0;overflow:auto;padding-right:2px}.material-code-approval-subtabs{min-height:0}.material-code-approval-subtabs :deep(.el-tabs__content),.material-code-approval-subtabs :deep(.el-tab-pane){height:auto;min-height:0;overflow:visible}.material-code-approval-subtabs :deep(.el-tabs__header){margin:0 0 8px}.material-code-approval-subtabs :deep(.el-tabs__item){height:var(--pdm-tab-secondary);font-size:11px;font-weight:600}.material-code-approval-subtab-label{display:inline-flex;align-items:center;gap:5px}.material-code-approval-subtab-label em{min-width:18px;height:18px;padding:0 5px;border-radius:9px;background:var(--pdm-theme-accent-soft-strong); color:var(--pdm-text);font-size:11px;font-style:normal;line-height:18px;text-align:center}
.material-code-workflow-stage{min-width:0;overflow:hidden;padding:10px;border:1px solid var(--pdm-border);border-radius:8px;background:var(--pdm-surface)}
.material-sync-toolbar{display:flex;align-items:center;gap:8px;margin-bottom:8px}.material-sync-toolbar :deep(.el-button){min-width:100px;height:var(--pdm-button-default);margin-left:0;font-size:11px}.material-sync-toolbar>span{color:var(--pdm-muted);font-size:11px}
.material-code-workflow-stage--unified{width:100%}.material-code-workflow-toolbar{display:flex;align-items:center;justify-content:space-between;gap:12px;margin-bottom:8px}.material-code-workflow-toolbar>span{color:var(--pdm-muted);font-size:11px}.material-code-workflow-toolbar :deep(.el-button){min-width:80px;height:var(--pdm-button-default);margin-left:0;font-size:11px}
.material-sync-table{width:100%;min-width:0;max-width:100%}.material-sync-table :deep(.el-table__cell){padding-left:0;padding-right:0;text-align:center}.material-sync-table :deep(.cell){overflow:hidden;padding:0 4px;text-overflow:ellipsis;white-space:nowrap}.material-sync-table :deep(.el-button){margin-left:0;padding:2px 3px;font-size:11px}
.material-code-approval-toolbar{display:flex;align-items:center;justify-content:space-between;gap:12px;margin-bottom:8px}.material-code-approval-toolbar__actions{display:flex;align-items:center;gap:6px}.material-code-approval-toolbar :deep(.el-button){min-width:80px;height:var(--pdm-button-default);margin-left:0;font-size:11px}.material-code-approval-toolbar>span{color:var(--pdm-muted);font-size:11px}
.material-code-approval-table-shell{width:100%;min-width:0;max-width:100%;overflow:hidden}.material-code-approval-table{width:100%;min-width:0;max-width:100%}.material-code-approval-table :deep(.el-table__inner-wrapper),.material-code-approval-table :deep(.el-scrollbar),.material-code-approval-table :deep(.el-scrollbar__wrap){max-width:100%}.material-code-approval-table :deep(.el-table__cell){padding-left:0;padding-right:0;text-align:center}.material-code-approval-table :deep(.cell){overflow:hidden;padding:0 4px;text-overflow:ellipsis;white-space:nowrap}.material-code-approval-table :deep(.el-button){margin-left:0;padding:2px 3px;font-size:11px}.material-code-approval-table :deep(.el-tag){max-width:100%;padding:0 5px;font-size:11px}
.material-history-pagination{justify-content:flex-end;margin-top:8px}.material-history-pagination :deep(.el-pagination__total),.material-history-pagination :deep(.el-select__selected-item),.material-history-pagination :deep(button),.material-history-pagination :deep(.number){font-size:11px}
.material-workflow-pagination{justify-content:flex-end;margin-top:8px}.material-workflow-pagination :deep(.el-pagination__total),.material-workflow-pagination :deep(button),.material-workflow-pagination :deep(.number){font-size:11px}
.material-editor-grid{grid-template-columns:repeat(3,minmax(0,200px));gap:0 12px}.material-editor-grid :deep(.el-form-item){margin-bottom:10px}.material-editor-grid__wide{grid-column:span 2}.material-weight-input{display:flex;min-width:0}.material-weight-input :deep(.el-input-number){min-width:0;flex:1}.material-recommend-button{width:100%}.material-attachment-field{display:flex;min-width:0;width:100%;align-items:center;flex-wrap:wrap;gap:4px}.material-attachment-input{display:none}.material-attachment-field>.el-button{width:100%;margin-left:0}.material-upload-progress{color:var(--pdm-muted);font-size:11px}.material-attachment-list{display:flex;max-height:44px;min-width:0;width:100%;overflow:auto;align-items:flex-start;flex-direction:column}.material-attachment-list :deep(.el-button){display:block;max-width:100%;height:20px;margin-left:0;overflow:hidden;padding:0;text-overflow:ellipsis;white-space:nowrap}
@media(max-width:700px){.material-master-layout{grid-template-columns:1fr}.material-master-layout.is-category-collapsed{grid-template-columns:34px minmax(0,1fr)}.material-category-nav{max-height:190px}}
@media(max-width:1000px){.material-editor-grid{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media(max-width:1000px){.material-toolbar__actions :deep(.el-button:not(.is-link):not(.is-circle):not(.el-button--text):not([aria-label])){min-width:48px!important}}
@media(max-width:760px){.material-editor-grid{grid-template-columns:1fr}.material-editor-grid__wide{grid-column:auto}}
.material-toolbar__filters{flex:0 1 auto}.material-toolbar__search{width:200px!important;min-width:0!important;flex:0 1 200px!important}.material-toolbar__search-button{width:clamp(60px,5vw,80px);height:var(--pdm-button-default);flex:0 0 auto;margin-left:0;padding:0}
</style>
<style scoped>
.material-toolbar__actions :deep(.pdm-more-actions > summary){width:80px;min-width:80px;max-width:80px}

.material-tabs > :deep(.el-tabs__header) { margin: 0 0 12px; border: 1px solid var(--pdm-border); border-radius: var(--pdm-radius-panel); background: var(--pdm-surface); padding: 0 12px; }
.material-tabs > :deep(.el-tabs__header .el-tabs__nav-wrap::after) { display: none; }
.material-tabs > :deep(.el-tabs__header .el-tabs__nav) { display: flex; gap: 4px; }
.material-tabs > :deep(.el-tabs__header .el-tabs__item) { padding: 8px 10px; color: var(--pdm-muted); font-size: 12px; font-weight: 600; }
.material-tabs > :deep(.el-tabs__header .el-tabs__item:hover) { color: var(--pdm-text); }
.material-tabs > :deep(.el-tabs__header .el-tabs__item.is-active) { color:var(--pdm-text); }
.material-tabs > :deep(.el-tabs__header .el-tabs__active-bar) { height: 3px; background: var(--pdm-blue); }
.material-tab-label { display: inline-flex; align-items: center; gap: 6px; white-space: nowrap; }
</style>
