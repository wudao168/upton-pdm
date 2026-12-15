<script setup lang="ts">
import { compareProjectChildren } from '../projectOrder'
import ProjectGageRecords from './ProjectGageRecords.vue'
import { useProjectGageReports } from '../projectGageReports'
import PersonName from './PersonName.vue'
import ApprovalNoteEditor from './ApprovalNoteEditor.vue'
import { canSignNode } from '../approvalParticipants'
import SearchField from './SearchField.vue'
import ValidationCatalogNavigation from './ValidationCatalogNavigation.vue'
import { deleteValidationCheckGroup, saveValidationCheckGroup } from '../validationCatalogGroupApi'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, download: projectDownload, export: projectExport } = useProjectCenterAccess()
import SquareLoader from './SquareLoader.vue'
import { getValidationEmergencyCapability, emergencyDecideValidationPlan } from '../api'
import { ArrowLeft, CalendarDays, CheckCircle2, Download, FileUp, GripVertical, LibraryBig, ListChecks, Paperclip, Plus, RotateCcw, Save, Send, Trash2, XCircle } from '@lucide/vue'
import { ElMessageBox } from 'element-plus'
import { computed, onBeforeUnmount, reactive, ref, useId, watch } from 'vue'
import { appendProjectValidationPlanItems, confirmValidationPlanExecution, createProjectValidationPlanRevision, decideValidationPlanApproval, deleteValidationCheckCategory, deleteValidationCheckItem, downloadValidationPlanAttachment, exportProjectValidationPlan, readProjectValidationPlan, readProjectValidationPlanSummaries, readValidationCheckCatalog, readValidationPlanExecutionRecords, recognizeValidationPlanAttachment, saveProjectValidationPlan, saveValidationCheckCategory, saveValidationCheckItem, submitProjectValidationPlan, transferValidationPlanApproval, updateProjectValidationPlanStandards, uploadValidationPlanAttachment, validationPlanSummaryBatchSize, withdrawProjectValidationPlan } from '../api'
import { createClientId } from '../clientId'
import { ElMessage } from '../statusMessage'
import type { ProjectSummary, ProjectValidationPlan, ProjectValidationPlanItem, ProjectValidationPlanSummary, ValidationCheckCatalog, ValidationCheckCategory, ValidationCheckGroup, ValidationCheckItem, ValidationPlanAttachment, ValidationPlanExecutionRecord, ValidationPlanRecognitionCandidate, ValidationPlanRecognitionDraft } from '../types'
import { useUserDisplayName } from '../userDisplay'
import { userErrorMessage } from '../userErrorMessage'
import { recordClientDiagnostic } from '../clientDiagnostics'
import { requestJson } from '../api'
import { validationPlanPrintHtml, type ValidationPlanPrintData } from '../validationPlanPrint'

const props = defineProps<{
  qualityAcceptance?: boolean
  projectId: string
  projectCode: string
  projectName: string
  projects: ProjectSummary[]
  token: string
  currentUsername: string
  currentDisplayName: string
  canEdit: boolean
  canManageCatalog: boolean
  canDecideApproval?: boolean
  canGrr?: boolean
  requestedProjectId?: string
}>()
const emit = defineEmits<{ requestHandled: []; viewChanged: [view: string] }>()

const displayUserName = useUserDisplayName()
const reports = useProjectGageReports()
const reportRevision = ref(0)
const reportColumns = computed(() => !props.qualityAcceptance ? [] : [
  { grr: false, title: 'Cg/Cgk 分析报告' },
  ...(props.canGrr ? [{ grr: true, title: 'GRR 分析报告' }] : []),
])
const planScope = (): [] | [string] => props.qualityAcceptance ? ['/quality'] : []
const catalogTextOrder = new Intl.Collator('zh-CN-u-co-pinyin', { numeric: true, sensitivity: 'base' })

async function readCatalog(includeInactive = false): Promise<ValidationCheckCatalog> {
  const result = includeInactive || props.qualityAcceptance
    ? await readValidationCheckCatalog(props.token, includeInactive, ...planScope())
    : await readValidationCheckCatalog(props.token)
  return {
    groups: [...(result.groups ?? [])].sort((left, right) => catalogTextOrder.compare(left.name, right.name)),
    categories: [...result.categories].sort((left, right) => catalogTextOrder.compare(left.name, right.name)),
    items: [...result.items].sort((left, right) => catalogTextOrder.compare(left.content, right.content)),
  }
}

const informationSources = ['技术协议', '技术方案', '内部评审', '客户评审']
const customCategoryName = '自定义'
const emptyCatalog = (): ValidationCheckCatalog => ({ groups: [], categories: [], items: [] })
const loading = ref(false)
const detailError = ref('')
const view = ref<'summary' | 'detail'>('summary')
watch(view, value => emit('viewChanged', value))
const detailProject = ref<ProjectSummary | null>(null)
const summaryPlans = ref<Record<string, ProjectValidationPlanSummary | null>>({})
const summaryErrors = ref<Record<string, string>>({})
const summaryDeniedIds = ref(new Set<string>())
const summaryPendingIds = ref(new Set<string>())
const summaryActingId = ref('')
let summaryContext = 0
let detailContext = 0
let summaryRequest: AbortController | undefined
onBeforeUnmount(() => {
  summaryContext++
  detailContext++
  summaryRequest?.abort()
})
const saving = ref(false)
const exporting = ref(false)
const uploading = ref(false)
const submitting = ref(false)
const catalog = ref<ValidationCheckCatalog>(emptyCatalog())
const plan = ref<ProjectValidationPlan | null>(null)
const preparedBy = ref('')
const planDate = ref('')
const executionError = ref('')
const rows = ref<ProjectValidationPlanItem[]>([])
const persistedItemIds = ref<Set<string>>(new Set())
const persistedStandards = ref<Record<string, string | null>>({})
const dirty = ref(false)
const hydrating = ref(false)
const planFileInput = ref<HTMLInputElement | null>(null)
const evidenceFileInput = ref<HTMLInputElement | null>(null)
const executionRecords = ref<ValidationPlanExecutionRecord[]>([])
const recognizing = ref(false)
const confirmingRecognition = ref(false)
const recognitionOpen = ref(false)
const recognitionDraft = ref<ValidationPlanRecognitionDraft | null>(null)
type RecognitionReviewRow = ValidationPlanRecognitionCandidate & { selected: boolean; result: string; validationDate: string; responsiblePerson: string; remark: string }
const recognitionRows = ref<RecognitionReviewRow[]>([])
const attachmentDialogOpen = ref(false)
const attachmentDialogProject = ref<ProjectSummary | null>(null)
const attachmentDialogKind = ref<'PlanDocument' | 'Evidence'>('PlanDocument')

const familyProjects = computed(() => {
  const byId = new Map(props.projects.map(item => [item.id, item]))
  let root = byId.get(props.projectId)
  while (root?.parentProjectId && byId.has(root.parentProjectId)) root = byId.get(root.parentProjectId)
  const rootId = root?.id ?? props.projectId
  const included = new Set([rootId])
  let changed = true
  while (changed) {
    changed = false
    for (const project of props.projects) {
      if (project.parentProjectId && included.has(project.parentProjectId) && !included.has(project.id)) {
        included.add(project.id)
        changed = true
      }
    }
  }
  return props.projects.filter(item => included.has(item.id)).sort((left, right) => {
    return Number(left.id !== rootId) - Number(right.id !== rootId) || compareProjectChildren(left, right)
  })
})
const rootProject = computed(() => familyProjects.value.find(item => !item.parentProjectId) ?? familyProjects.value[0])
const activeDetailProject = computed(() => detailProject.value ?? familyProjects.value.find(item => item.id === props.projectId) ?? null)
const canOutputPlan = computed(() => props.qualityAcceptance ? projectExport.value
  : activeDetailProject.value?.effectiveProjectPermissions?.includes('validation-plan.export') === true)
const readableProjectIds = computed(() => familyProjects.value.filter(project => project.canReadContent).map(project => project.id))
type PlanState = Pick<ProjectValidationPlan, 'state' | 'approvalTasks'>

function normalizedPlanState(valuePlan: PlanState | null | undefined) {
  const value = valuePlan?.state
  return typeof value === 'number' ? ['Draft', 'PendingApproval', 'Effective', 'Rejected', 'Superseded'][value] : value
}
const normalizedState = computed(() => normalizedPlanState(plan.value))
function approvalTaskFor(value: PlanState | null | undefined) {
  return normalizedPlanState(value) === 'PendingApproval' ? value?.approvalTasks?.slice().sort((a, b) => a.stepOrder - b.stepOrder).find(item => item.decision == null) ?? null : null
}
function canSubmitSummary(value: PlanState | null | undefined) {
  return Boolean(projectWritable.value && props.canEdit && value && ['Draft', 'Rejected'].includes(normalizedPlanState(value) ?? ''))
}
function canDecideSummary(value: PlanState | null | undefined) {
  const task = approvalTaskFor(value)
  return Boolean(projectWritable.value && props.canDecideApproval && task && canSignNode(task, props.currentUsername))
}
const canSubmitState = computed(() => !plan.value || normalizedState.value === 'Draft' || normalizedState.value === 'Rejected')
const editable = computed(() => !loading.value && !detailError.value && projectWritable.value && props.canEdit && (canSubmitState.value
  || !props.qualityAcceptance && (normalizedState.value === 'PendingApproval' || normalizedState.value === 'Effective')))
const canAppend = computed(() => !loading.value && !detailError.value && props.qualityAcceptance && projectWritable.value && props.canEdit && normalizedState.value === 'Effective')
const canMaintainStandards = canAppend
const canAdd = computed(() => editable.value || canAppend.value)
const appendedRows = computed(() => rows.value.filter(item => !persistedItemIds.value.has(item.id)))
const standardChanges = computed(() => canMaintainStandards.value
  ? rows.value.filter(item => persistedItemIds.value.has(item.id) && (item.validationStandard || null) !== (persistedStandards.value[item.id] || null))
  : [])
const currentApprovalTask = computed(() => approvalTaskFor(plan.value))
const canDecideCurrent = computed(() => Boolean(projectWritable.value && props.canDecideApproval && currentApprovalTask.value
  && canSignNode(currentApprovalTask.value, props.currentUsername)))
const canEmergencyCurrent = ref(false)
const approvalNote = ref<string>()
let emergencyCheck = 0
watch(() => currentApprovalTask.value?.id, async taskId => {
  const check = ++emergencyCheck
  canEmergencyCurrent.value = false
  if (!projectWritable.value || !taskId || !props.token) return
  try {
    const result = await getValidationEmergencyCapability(taskId, props.token, ...planScope())
    if (check === emergencyCheck) canEmergencyCurrent.value = result.canDecide
  } catch { /* Older servers keep the emergency action hidden. */ }
}, { immediate: true })
async function emergencyDecideCurrent(decision: 'Approved' | 'Rejected') {
  const task = currentApprovalTask.value
  if (!task || !canEmergencyCurrent.value || submitting.value) return
  try {
    const result = await ElMessageBox.prompt('请填写紧急代批原因，只处理当前节点。', '紧急代批', {
      inputType: 'textarea', inputValidator: value => value.trim().length > 0 && value.trim().length <= 500 || '请填写原因，最多500个字符',
      confirmButtonText: decision === 'Approved' ? '代批当前节点' : '代退回', cancelButtonText: '取消',
    })
    submitting.value = true
    hydratePlan(await emergencyDecideValidationPlan(task.id, decision, result.value.trim(), props.token, ...planScope()))
    ElMessage.success('当前审批节点已处理')
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '紧急代批失败，请刷新后重试')
  } finally { submitting.value = false }
}
const canTransferCurrent = computed(() => Boolean(projectWritable.value && props.canDecideApproval && currentApprovalTask.value
  && !currentApprovalTask.value.participants?.policy?.disableTransfer && (currentApprovalTask.value.participants?.members.length ?? 1) === 1
  && currentApprovalTask.value.assignee.toLowerCase() === props.currentUsername.toLowerCase()))
const canWithdraw = computed(() => projectWritable.value && normalizedState.value === 'PendingApproval'
  && plan.value?.submittedBy?.toLowerCase() === props.currentUsername.toLowerCase())
const attachmentDialogFiles = computed(() => {
  const projectId = attachmentDialogProject.value?.id
  if (!projectId) return []
  return (summaryPlans.value[projectId]?.attachments ?? []).filter(file => attachmentKind(file) === attachmentDialogKind.value)
})
const selectedRecognitionCount = computed(() => recognitionRows.value.filter(item => item.selected).length)

const selectionOpen = ref(false)
const selectionQuery = ref('')
const selectionCategoryId = ref('')
const selectedItemIds = ref<string[]>([])
const draggedRowIndex = ref<number | null>(null)
const dragOverRowIndex = ref<number | null>(null)
const dragOverPosition = ref<'before' | 'after' | null>(null)

const catalogOpen = ref(false)
const catalogLoading = ref(false)
const catalogAll = ref<ValidationCheckCatalog>(emptyCatalog())
const catalogCategoryId = ref('')
const catalogCategoryQuery = ref('')
const catalogQuery = ref('')
const groupEditorOpen = ref(false)
const groupEditorFormId = useId()
const groupSaving = ref(false)
const groupForm = reactive({ id: '', name: '', categoryCount: 0, rowVersion: 0 })
const categoryEditorOpen = ref(false)
const categorySaving = ref(false)
const itemEditorOpen = ref(false)
const categoryForm = reactive({ id: '', name: '', groupId: '', isActive: true, note: '', rowVersion: 0 })
const itemForm = reactive({ id: '', categoryId: '', content: '', defaultInformationSource: '内部评审', isActive: true, note: '', rowVersion: 0 })

const activeCategories = computed(() => catalog.value.categories.filter(item => item.isActive))
const existingCatalogItemIds = computed(() => new Set(rows.value.map(item => item.catalogItemId).filter(Boolean)))
const selectionCategoryCounts = computed(() => {
  const active = new Map<string, number>()
  const available = new Map<string, number>()
  for (const item of catalog.value.items) {
    if (!item.isActive) continue
    active.set(item.categoryId, (active.get(item.categoryId) ?? 0) + 1)
    if (!existingCatalogItemIds.value.has(item.id)) available.set(item.categoryId, (available.get(item.categoryId) ?? 0) + 1)
  }
  return { active, available }
})
function availableItemCount(categoryId: string) {
  return selectionCategoryCounts.value.available.get(categoryId) ?? 0
}
function activeItemCount(categoryId: string) {
  return selectionCategoryCounts.value.active.get(categoryId) ?? 0
}
const selectableItems = computed(() => {
  const query = selectionQuery.value.trim().toLocaleLowerCase()
  return catalog.value.items.filter(item => item.categoryId === selectionCategoryId.value && item.isActive && !existingCatalogItemIds.value.has(item.id)
    && (!query || item.content.toLocaleLowerCase().includes(query)))
})
const selectedCatalogCategory = computed(() => catalogAll.value.categories.find(item => item.id === catalogCategoryId.value) ?? null)
const allSelectableItemsSelected = computed(() => selectableItems.value.length > 0
  && selectableItems.value.every(item => selectedItemIds.value.includes(item.id)))
const managedItems = computed(() => {
  const query = catalogQuery.value.trim().toLocaleLowerCase()
  return catalogAll.value.items.filter(item => item.categoryId === catalogCategoryId.value
    && (!query || item.content.toLocaleLowerCase().includes(query)))
})

watch([preparedBy, planDate, rows], () => {
  if (!hydrating.value) dirty.value = true
}, { deep: true, flush: 'sync' })

const projectReadScope = computed(() => JSON.stringify([props.currentUsername, props.projectId, Boolean(props.qualityAcceptance), readableProjectIds.value]))

watch([projectReadScope, () => props.token], ([scope, token], [previousScope]) => {
  summaryContext++
  if (scope === previousScope && token && view.value === 'detail' && detailProject.value) {
    summaryRequest?.abort()
    if (dirty.value) {
      const context = ++detailContext
      executionRecords.value = []
      if (plan.value) void loadExecutionRecords(plan.value.id, context)
    } else {
      void loadDetail(detailProject.value.id)
    }
    return
  }
  detailContext++
  summaryPlans.value = {}
  summaryErrors.value = {}
  summaryDeniedIds.value = new Set()
  attachmentDialogOpen.value = false
  view.value = 'summary'
  detailProject.value = null
  void loadSummary()
}, { immediate: true })

watch(() => props.requestedProjectId, async id => {
  if (!id) return
  const target = familyProjects.value.find(item => item.id === id)
  if (target) await openProjectPlan(target)
  emit('requestHandled')
})

type SummaryBatch = Awaited<ReturnType<typeof readProjectValidationPlanSummaries>>
function applySummaryBatch(projectIds: string[], result: SummaryBatch) {
  const plans = new Map(result.plans.map(plan => [plan.projectId, plan]))
  const denied = new Set(result.deniedProjectIds)
  for (const id of projectIds) {
    if (denied.has(id)) summaryDeniedIds.value.add(id)
    else summaryDeniedIds.value.delete(id)
    summaryPlans.value[id] = denied.has(id) ? null : plans.get(id) ?? null
    delete summaryErrors.value[id]
  }
}

async function loadSummary(projectIds: string[] = readableProjectIds.value) {
  summaryRequest?.abort()
  const request = new AbortController()
  summaryRequest = request
  const token = props.token
  if (!token) {
    summaryRequest = undefined
    summaryPendingIds.value.clear()
    return
  }
  const scope = planScope()[0] ?? ''
  summaryPendingIds.value = new Set(projectIds)
  for (let index = 0; index < projectIds.length; index += validationPlanSummaryBatchSize) {
    const batch = projectIds.slice(index, index + validationPlanSummaryBatchSize)
    try {
      const result = await readProjectValidationPlanSummaries(batch, token, scope, request.signal)
      if (request.signal.aborted) return
      applySummaryBatch(batch, result)
    } catch (error) {
      if (request.signal.aborted) return
      if (error instanceof Error && 'status' in error && (error.status === 401 || error.status === 403)) {
        applySummaryBatch(batch, { plans: [], deniedProjectIds: batch })
      } else {
        const message = userErrorMessage(errorMessage(error))
        recordClientDiagnostic('error', '计划列表读取失败', error)
        for (const id of batch) summaryErrors.value[id] = message
      }
    }
    for (const id of batch) summaryPendingIds.value.delete(id)
  }
  if (summaryRequest === request) summaryRequest = undefined
}

function canOpenSummary(project: ProjectSummary) {
  return project.canReadContent && !summaryDeniedIds.value.has(project.id)
}

async function openProjectPlan(project: ProjectSummary) {
  if (!canOpenSummary(project)) return
  detailProject.value = project
  view.value = 'detail'
  await loadDetail(project.id)
}

async function backToSummary() {
  if (dirty.value) {
    try {
      await ElMessageBox.confirm('当前验证计划有未保存修改，返回列表将放弃这些修改。', '返回验证计划列表', { type: 'warning', confirmButtonText: '放弃并返回', cancelButtonText: '继续编辑' })
    } catch { return }
  }
  view.value = 'summary'
  detailContext++
  detailProject.value = null
  dirty.value = false
  await loadSummary()
}

async function loadDetail(projectId: string) {
  const context = ++detailContext
  loading.value = true
  detailError.value = ''
  executionError.value = ''
  hydrating.value = true
  hydratePlan(null)
  executionRecords.value = []
  try {
    const nextPlan = await readProjectValidationPlan(projectId, props.token, ...planScope())
    if (context !== detailContext) return
    hydratePlan(nextPlan)
    dirty.value = false
    if (nextPlan) void loadExecutionRecords(nextPlan.id, context)
  } catch (error) {
    if (context === detailContext) {
      detailError.value = userErrorMessage(errorMessage(error))
      recordClientDiagnostic('error', '验证计划详情读取失败', error)
    }
  } finally {
    if (context === detailContext) {
      hydrating.value = false
      loading.value = false
    }
  }
}

async function loadExecutionRecords(planId: string, context = detailContext) {
  executionError.value = ''
  try {
    const records = await readValidationPlanExecutionRecords(planId, props.token, ...planScope())
    if (context === detailContext && plan.value?.id === planId) executionRecords.value = records ?? []
  } catch (error) {
    if (context === detailContext && plan.value?.id === planId) {
      executionError.value = userErrorMessage(errorMessage(error))
      recordClientDiagnostic('error', '验证执行记录读取失败', error)
    }
  }
}

const bomRequirements = computed(() => new Map(plan.value?.bomRequirements?.map(r => [r.catalogItemId, r])))
const pendingBom = computed(() => {
  const present = new Set(rows.value.map(row => row.catalogItemId))
  return [...bomRequirements.value.values()].filter(r => r.materials.length && !present.has(r.catalogItemId))
})

function hydratePlan(nextPlan: ProjectValidationPlan | null) {
  plan.value = nextPlan
  const preparedByUsername = nextPlan?.preparedBy || props.currentUsername
  preparedBy.value = props.currentUsername.localeCompare(preparedByUsername, undefined, { sensitivity: 'accent' }) === 0
    ? (props.currentDisplayName || displayUserName(props.currentUsername, props.currentUsername))
    : displayUserName(preparedByUsername, '')
  planDate.value = nextPlan?.effectiveAt?.slice(0, 10) || nextPlan?.validationDate || currentShanghaiDate()
  rows.value = (nextPlan?.items ?? []).map(item => ({
    ...item,
    categoryName: item.catalogItemId == null ? customCategoryName : item.categoryName,
  })).sort((left, right) => left.sortOrder - right.sortOrder)
  moveCustomRowsToTop()
  persistedItemIds.value = new Set(nextPlan?.items.map(item => item.id) ?? [])
  persistedStandards.value = Object.fromEntries((nextPlan?.items ?? []).map(item => [item.id, item.validationStandard || null]))
}

function currentShanghaiDate() {
  return new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' })
}

async function openSelection() {
  try {
    catalog.value = await readCatalog()
    selectedItemIds.value = []
    selectionQuery.value = ''
    const currentCategory = activeCategories.value.find(item => item.id === selectionCategoryId.value && availableItemCount(item.id) > 0)
    selectionCategoryId.value = currentCategory?.id
      ?? activeCategories.value.find(item => availableItemCount(item.id) > 0)?.id
      ?? activeCategories.value[0]?.id
      ?? ''
    selectionOpen.value = true
  } catch (error) {
    ElMessage.error(errorMessage(error))
  }
}

function appendSelectedItems() {
  const byId = new Map(catalog.value.items.map(item => [item.id, item]))
  const categoryById = new Map(catalog.value.categories.map(item => [item.id, item]))
  for (const id of selectedItemIds.value) {
    const item = byId.get(id)
    const category = item ? categoryById.get(item.categoryId) : undefined
    if (!item || !category || rows.value.some(row => row.catalogItemId === item.id)) continue
    rows.value.push({
      id: createClientId(),
      catalogCategoryId: category.id,
      catalogItemId: item.id,
      categoryName: category.name,
      validationContent: item.content,
      validationStandard: null,
      informationSource: item.defaultInformationSource,
      validationDate: null,
      result: null,
      reviewer: null,
      responsiblePerson: null,
      remark: null,
      sortOrder: rows.value.length + 1,
    })
  }
  moveCustomRowsToTop()
  selectionOpen.value = false
}

function addCustomRow() {
  if (!canAdd.value) return
  rows.value.unshift({
    id: createClientId(), catalogCategoryId: null, catalogItemId: null, categoryName: customCategoryName, validationContent: '',
    validationStandard: null, informationSource: '内部评审', validationDate: null, result: null, reviewer: null, responsiblePerson: null, remark: null, sortOrder: rows.value.length + 1,
  })
  normalizeRowOrder()
}

function openDatePicker(event: MouseEvent) {
  const input = (event.currentTarget as HTMLElement).parentElement?.querySelector<HTMLInputElement>('input[type="date"]')
  input?.showPicker?.()
}

let activeDragPointerId: number | null = null

function resetRowDrag() {
  document.removeEventListener('pointermove', moveRowPointerDrag)
  document.removeEventListener('pointerup', finishRowPointerDrag)
  document.removeEventListener('pointercancel', cancelRowPointerDrag)
  activeDragPointerId = null
  draggedRowIndex.value = null
  dragOverRowIndex.value = null
  dragOverPosition.value = null
}

function startRowPointerDrag(index: number, event: PointerEvent) {
  if (!editable.value || event.button !== 0) return
  event.preventDefault()
  activeDragPointerId = event.pointerId
  draggedRowIndex.value = index
  document.addEventListener('pointermove', moveRowPointerDrag, { passive: false })
  document.addEventListener('pointerup', finishRowPointerDrag)
  document.addEventListener('pointercancel', cancelRowPointerDrag)
}

function moveRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId !== event.pointerId || draggedRowIndex.value === null) return
  event.preventDefault()
  const target = document.elementFromPoint(event.clientX, event.clientY)?.closest<HTMLTableRowElement>('tr[data-row-index]')
  if (!target) return
  const index = Number(target.dataset.rowIndex)
  if (!Number.isInteger(index)) return
  const bounds = target.getBoundingClientRect()
  dragOverRowIndex.value = index
  dragOverPosition.value = event.clientY < bounds.top + bounds.height / 2 ? 'before' : 'after'
}

function applyRowDrop() {
  const source = draggedRowIndex.value
  const index = dragOverRowIndex.value
  const position = dragOverPosition.value
  resetRowDrag()
  if (source === null || index === null || position === null || source < 0 || source >= rows.value.length) return
  let target = index + (position === 'after' ? 1 : 0)
  if (source < target) target -= 1
  if (source === target) return
  const [row] = rows.value.splice(source, 1)
  rows.value.splice(target, 0, row)
  normalizeRowOrder()
}

function finishRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId === event.pointerId) applyRowDrop()
}

function cancelRowPointerDrag(event: PointerEvent) {
  if (activeDragPointerId === event.pointerId) resetRowDrag()
}

onBeforeUnmount(resetRowDrag)

function toggleSelectableItems(checked: boolean) {
  const visibleIds = new Set(selectableItems.value.map(item => item.id))
  const next = new Set(selectedItemIds.value)
  for (const id of visibleIds) checked ? next.add(id) : next.delete(id)
  selectedItemIds.value = [...next]
}

async function removeRow(index: number) {
  const row = rows.value[index]
  if (!row || !canRemoveRow(row)) return
  try {
    await ElMessageBox.confirm('从当前项目验证计划中移除此检查项？全局检查项库不会受影响。', '移除检查项', { type: 'warning', confirmButtonText: '移除', cancelButtonText: '取消' })
    rows.value.splice(index, 1)
    normalizeRowOrder()
  } catch { /* 用户取消。 */ }
}

function isRowEditable(row: ProjectValidationPlanItem) {
  return editable.value || canAppend.value && !persistedItemIds.value.has(row.id)
}

function isStandardEditable(row: ProjectValidationPlanItem) {
  return isRowEditable(row) || canMaintainStandards.value && persistedItemIds.value.has(row.id)
}

function canRemoveRow(row: ProjectValidationPlanItem) {
  return !row.sourceAdoptionId && !(persistedItemIds.value.has(row.id) && bomRequirements.value.get(row.catalogItemId ?? '')?.materials.length) && isRowEditable(row)
}

function serializePlanItem(item: ProjectValidationPlanItem, index: number) {
  return {
    id: persistedItemIds.value.has(item.id) ? item.id : null,
    catalogItemId: item.catalogItemId,
    validationContent: item.catalogItemId ? null : item.validationContent,
    validationStandard: item.validationStandard || null,
    informationSource: item.informationSource || null,
    validationDate: item.validationDate || null,
    result: item.result || null,
    reviewer: item.reviewer || null,
    responsiblePerson: item.responsiblePerson || null,
    remark: item.remark || null,
    sortOrder: index + 1,
  }
}

function normalizeRowOrder() {
  rows.value.forEach((item, index) => { item.sortOrder = index + 1 })
}

function moveCustomRowsToTop() {
  rows.value.sort((left, right) => Number(right.catalogItemId == null) - Number(left.catalogItemId == null) || left.sortOrder - right.sortOrder)
  normalizeRowOrder()
}

async function savePlan() {
  if (!activeDetailProject.value) return
  saving.value = true
  try {
    const saved = canAppend.value && plan.value
      ? await appendProjectValidationPlanItems(activeDetailProject.value.id, {
          expectedRowVersion: plan.value.rowVersion,
          items: appendedRows.value.map((item, index) => serializePlanItem(item, index)),
        }, props.token, ...planScope())
      : await saveProjectValidationPlan(activeDetailProject.value.id, {
          preparedBy: preparedBy.value || null,
          validationDate: planDate.value || null,
          expectedRowVersion: plan.value?.rowVersion ?? null,
          items: rows.value.map(serializePlanItem),
        }, props.token, ...planScope())
    hydrating.value = true
    hydratePlan(saved)
    dirty.value = false
    ElMessage.success(canAppend.value ? '新增验证内容已保存' : '验证计划已保存')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    hydrating.value = false
    saving.value = false
  }
}

async function saveValidationStandards() {
  if (!activeDetailProject.value || !plan.value || !standardChanges.value.length || appendedRows.value.length) return
  saving.value = true
  try {
    const saved = await updateProjectValidationPlanStandards(activeDetailProject.value.id, {
      expectedRowVersion: plan.value.rowVersion,
      items: standardChanges.value.map(item => ({ itemId: item.id, validationStandard: item.validationStandard || null })),
    }, props.token, ...planScope())
    hydrating.value = true
    hydratePlan(saved)
    dirty.value = false
    ElMessage.success('验证标准已保存')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    hydrating.value = false
    saving.value = false
  }
}

async function exportPlan(format: 'excel' | 'print' = 'excel') {
  if (!activeDetailProject.value || !plan.value || !canOutputPlan.value || exporting.value) return
  if (dirty.value) {
    ElMessage.warning('请先保存当前修改，再导出或打印。')
    return
  }
  const popup = format === 'print' ? window.open('', '_blank') : null
  if (format === 'print' && !popup) {
    ElMessage.warning('无法打开打印窗口，请允许弹出窗口后重试。')
    return
  }
  if (popup) popup.opener = null
  exporting.value = true
  try {
    const project = activeDetailProject.value
    if (popup) {
      const data = await requestJson<ValidationPlanPrintData>(`/api/projects/${project.id}/validation-plan/export?format=print`, {}, props.token)
      popup.document.write(validationPlanPrintHtml(data))
      popup.document.close()
    } else {
      await exportProjectValidationPlan(project.id, project.code, props.token, ...planScope())
    }
    ElMessage.success(popup ? '已打开打印窗口，可选择打印机或另存为 PDF。' : '验证计划Excel已导出')
  } catch (error) {
    popup?.close()
    ElMessage.error(errorMessage(error))
  } finally {
    exporting.value = false
  }
}

async function createRevision() {
  if (!activeDetailProject.value || !plan.value) return
  try {
    const saved = await createProjectValidationPlanRevision(activeDetailProject.value.id, plan.value.rowVersion, props.token, ...planScope())
    hydrating.value = true
    hydratePlan(saved)
    dirty.value = false
    ElMessage.success(`已创建验证计划R${saved.revisionNumber}草稿`)
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    hydrating.value = false
  }
}

async function submitForApproval() {
  if (!activeDetailProject.value || !plan.value) return
  if (dirty.value) return ElMessage.warning('请先保存当前修改，再提交审批。')
  try {
    await ElMessageBox.confirm(`提交验证计划R${plan.value.revisionNumber}后，本版本在审批完成前不可修改。`, '提交验证计划审批', { type: 'warning', confirmButtonText: '提交审批', cancelButtonText: '取消' })
    submitting.value = true
    hydratePlan(await submitProjectValidationPlan(activeDetailProject.value.id, plan.value.rowVersion, props.token, ...planScope()))
    dirty.value = false
    ElMessage.success('验证计划已提交审批')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(errorMessage(error))
  } finally {
    submitting.value = false
  }
}

async function actFromSummary(project: ProjectSummary, action: 'submit' | 'Approved' | 'Rejected') {
  if (summaryActingId.value || summaryPendingIds.value.has(project.id) || !canOpenSummary(project) || !projectWritable.value) return
  const context = summaryContext
  summaryActingId.value = project.id
  try {
    const latestBatch = await readProjectValidationPlanSummaries([project.id], props.token, planScope()[0] ?? '')
    if (context !== summaryContext) return
    applySummaryBatch([project.id], latestBatch)
    const latest = summaryPlans.value[project.id]
    if (!latest || !(action === 'submit' ? canSubmitSummary(latest) : canDecideSummary(latest))) {
      ElMessage.warning('计划状态或审批权限已变化，列表已更新，请重新查看。')
      return
    }
    let result: ProjectValidationPlan
    if (action === 'submit') {
      await ElMessageBox.confirm(`提交${project.code}的计划R${latest.revisionNumber}后，本版本在审批完成前不可修改。`, '提交计划审批', { type:'warning', confirmButtonText:'提交审批', cancelButtonText:'取消' })
      if (context !== summaryContext) return
      result = await submitProjectValidationPlan(project.id, latest.rowVersion, props.token, ...planScope())
    } else {
      const task = approvalTaskFor(latest)!
      const { value } = await ElMessageBox.prompt(action === 'Approved' ? '可填写审批意见。' : '请填写退回原因。', `${action === 'Approved' ? '批准' : '退回'} ${project.code} 的计划`, {
        inputValidator: value => action === 'Approved' || value.trim().length > 0 || '请填写退回原因',
        confirmButtonText: action === 'Approved' ? '批准' : '退回', cancelButtonText:'取消', type: action === 'Approved' ? 'success' : 'warning',
      })
      if (context !== summaryContext) return
      result = await decideValidationPlanApproval(task.id, action, value, props.token, ...planScope())
    }
    if (context !== summaryContext) return
    summaryPlans.value[project.id] = { ...result, itemCount: result.items.length }
    ElMessage.success(action === 'submit' ? '计划已提交审批' : action === 'Approved' ? '审批已流转' : '计划已退回')
  } catch (error) {
    if (context === summaryContext && error !== 'cancel' && error !== 'close') {
      recordClientDiagnostic('error', '列表计划审批', error)
      ElMessage.error(userErrorMessage(errorMessage(error)))
    }
  } finally { summaryActingId.value = '' }
}

async function decideCurrent(decision: 'Approved' | 'Rejected') {
  const task = currentApprovalTask.value
  if (!task) return
  try {
    const { value } = await ElMessageBox.prompt(decision === 'Approved' ? '可填写审批意见。' : '请填写退回原因。', decision === 'Approved' ? '批准验证计划' : '退回验证计划', {
      inputValidator: value => decision === 'Approved' || value.trim().length > 0 || '请填写退回原因',
      confirmButtonText: decision === 'Approved' ? '批准' : '退回', cancelButtonText: '取消', type: decision === 'Approved' ? 'success' : 'warning',
    })
    submitting.value = true
    hydratePlan(await (approvalNote.value !== undefined && task.participants?.policy?.editBusinessNote ? decideValidationPlanApproval(task.id, decision, value, props.token, planScope()[0] ?? '', approvalNote.value) : decideValidationPlanApproval(task.id, decision, value, props.token, ...planScope())))
    dirty.value = false
    ElMessage.success(decision === 'Approved' ? '审批已流转' : '验证计划已退回')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(errorMessage(error))
  } finally {
    submitting.value = false
  }
}

async function withdrawCurrent() {
  if (!activeDetailProject.value || !plan.value) return
  try {
    await ElMessageBox.confirm('撤回当前验证计划审批并返回草稿？', '撤回验证计划', { type: 'warning' })
    hydratePlan(await withdrawProjectValidationPlan(activeDetailProject.value.id, plan.value.rowVersion, props.token, ...planScope()))
    ElMessage.success('验证计划已撤回')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(errorMessage(error))
  }
}

async function transferCurrent() {
  const task = currentApprovalTask.value
  if (!task) return
  try {
    const { value } = await ElMessageBox.prompt('请输入接收人的登录账号。接收人必须具有验证计划审批权限。', '转交验证计划审批', {
      inputValidator: value => value.trim().length > 0 || '请填写接收人账号',
    })
    hydratePlan(await transferValidationPlanApproval(task.id, value.trim(), props.token, ...planScope()))
    ElMessage.success('审批任务已转交')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(errorMessage(error))
  }
}

async function uploadFile(kind: 'PlanDocument' | 'Evidence', event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file || !plan.value || !activeDetailProject.value) return
  uploading.value = true
  try {
    const attachment = await uploadValidationPlanAttachment(plan.value.id, kind, file, props.token, ...planScope())
    await loadDetail(activeDetailProject.value.id)
    ElMessage.success(kind === 'PlanDocument' ? '验证计划文件已归档' : '佐证附件已归档')
    if (kind === 'PlanDocument' && isRecognizableAttachment(attachment)) await recognizeAttachment(attachment)
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    uploading.value = false
  }
}

function isRecognizableAttachment(file: ValidationPlanAttachment) {
  return attachmentKind(file) === 'PlanDocument' && /\.(pdf|png|jpe?g)$/i.test(file.originalFileName)
}

async function recognizeAttachment(file: ValidationPlanAttachment) {
  recognizing.value = true
  try {
    const draft = await recognizeValidationPlanAttachment(file.id, props.token, ...planScope())
    recognitionDraft.value = draft
    recognitionRows.value = draft.candidates.map(item => ({
      ...item,
      selected: item.matchStatus !== 'Unmatched',
      result: item.recognizedResult ?? '',
      validationDate: item.recognizedValidationDate ?? '',
      responsiblePerson: item.recognizedResponsiblePerson ?? '',
      remark: item.recognizedRemark ?? '',
    }))
    recognitionOpen.value = true
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    recognizing.value = false
  }
}

async function confirmRecognition() {
  if (!plan.value || !recognitionDraft.value) return
  const selected = recognitionRows.value.filter(item => item.selected)
  if (!selected.length) return ElMessage.warning('请至少选择一项识别结果。')
  confirmingRecognition.value = true
  try {
    await confirmValidationPlanExecution(plan.value.id, {
      sourceAttachmentId: recognitionDraft.value.attachmentId,
      ocrText: recognitionDraft.value.ocrText,
      items: selected.map(item => ({
        planItemId: item.planItemId,
        matchConfidence: item.matchConfidence,
        sourceText: item.sourceText,
        recognizedResult: item.recognizedResult ?? null,
        recognizedValidationDate: item.recognizedValidationDate ?? null,
        recognizedResponsiblePerson: item.recognizedResponsiblePerson ?? null,
        recognizedRemark: item.recognizedRemark ?? null,
        result: item.result || null,
        validationDate: item.validationDate || null,
        responsiblePerson: item.responsiblePerson || null,
        remark: item.remark || null,
      })),
    }, props.token, ...planScope())
    executionRecords.value = await readValidationPlanExecutionRecords(plan.value.id, props.token, ...planScope())
    recognitionOpen.value = false
    ElMessage.success('识别结果已确认为验证执行记录')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    confirmingRecognition.value = false
  }
}

function recognitionStatusLabel(status: ValidationPlanRecognitionCandidate['matchStatus']) {
  return ({ Matched: '已匹配', Review: '待复核', Unmatched: '未匹配' } as const)[status]
}

function planItemLabel(planItemId: string) {
  return plan.value?.items.find(item => item.id === planItemId)?.validationContent ?? '检查项'
}

async function downloadAttachment(id: string, fileName: string) {
  try { await downloadValidationPlanAttachment(id, fileName, props.token, ...planScope()) }
  catch (error) { ElMessage.error(errorMessage(error)) }
}

async function openCatalogManager() {
  catalogCategoryQuery.value = ''
  catalogOpen.value = true
  await reloadCatalogManager()
}

async function reloadCatalogManager(preferredCategoryId = catalogCategoryId.value) {
  catalogLoading.value = true
  try {
    catalogAll.value = await readCatalog(true)
    catalogCategoryId.value = catalogAll.value.categories.some(item => item.id === preferredCategoryId)
      ? preferredCategoryId
      : catalogAll.value.categories[0]?.id ?? ''
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    catalogLoading.value = false
  }
}

function editGroup(group?: ValidationCheckGroup) {
  Object.assign(groupForm, group ?? { id: '', name: '', categoryCount: 0, rowVersion: 0 })
  groupEditorOpen.value = true
}

async function submitGroup() {
  if (groupSaving.value) return
  const name = groupForm.name.trim()
  if (!name) return ElMessage.warning('请输入一级分类名称。')
  const id = groupForm.id || undefined
  groupSaving.value = true
  try {
    await saveValidationCheckGroup(id, name, id ? groupForm.rowVersion : null, props.token, ...planScope())
    groupEditorOpen.value = false
    await reloadCatalogManager()
    ElMessage.success(id ? '一级分类已更新' : '一级分类已新增')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    groupSaving.value = false
  }
}

async function removeGroup() {
  if (groupSaving.value || !groupForm.id || groupForm.categoryCount) return
  const { id, name, rowVersion } = groupForm
  groupSaving.value = true
  try {
    await ElMessageBox.confirm(`确定删除一级分类“${name}”？`, '删除一级分类', { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' })
    await deleteValidationCheckGroup(id, rowVersion, props.token, ...planScope())
    groupEditorOpen.value = false
    await reloadCatalogManager()
    ElMessage.success('一级分类已删除')
  } catch (error) {
    if (error instanceof Error) ElMessage.error(errorMessage(error))
  } finally {
    groupSaving.value = false
  }
}

function editCategory(category?: ValidationCheckCategory) {
  Object.assign(categoryForm, category ? {
    id: category.id, name: category.name, groupId: category.groupId ?? '', isActive: category.isActive,
    note: category.note ?? '', rowVersion: category.rowVersion,
  } : {
    id: '', name: '', groupId: '', isActive: true, note: '', rowVersion: 0,
  })
  categoryEditorOpen.value = true
}

// 保留供项目归档和既有调用方使用的技术顺序，新记录按原规则追加。
function catalogStorageOrder(records: ReadonlyArray<{ id: string; sortOrder: number }>, id: string) {
  const current = records.find(record => record.id === id)
  return current?.sortOrder ?? records.reduce((max, record) => Math.max(max, record.sortOrder), 0) + 10
}

async function submitCategory() {
  if (categorySaving.value) return
  if (!categoryForm.name.trim()) return ElMessage.warning('请输入分类名称。')
  categorySaving.value = true
  try {
    const saved = await saveValidationCheckCategory(categoryForm.id || null, {
      name: categoryForm.name,
      groupId: categoryForm.groupId || null,
      sortOrder: catalogStorageOrder(catalogAll.value.categories, categoryForm.id),
      isActive: categoryForm.isActive,
      note: categoryForm.note || null,
      expectedRowVersion: categoryForm.id ? categoryForm.rowVersion : null,
    }, props.token, ...planScope())
    categoryEditorOpen.value = false
    await reloadCatalogManager(saved.id)
    const query = catalogCategoryQuery.value.trim().toLocaleLowerCase()
    const groupName = catalogAll.value.groups.find(group => group.id === saved.groupId)?.name ?? '未归类'
    if (query && !saved.name.toLocaleLowerCase().includes(query) && !groupName.toLocaleLowerCase().includes(query)) catalogCategoryQuery.value = ''
    ElMessage.success(categoryForm.id ? '验证分类已更新' : '验证分类已新增')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  } finally {
    categorySaving.value = false
  }
}

async function removeCategory(category: ValidationCheckCategory) {
  if (category.itemCount || category.referenceCount) return ElMessage.warning('该分类包含检查项或已有项目引用，只能停用。')
  try {
    await ElMessageBox.confirm(`确定删除分类“${category.name}”？`, '删除验证分类', { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' })
    await deleteValidationCheckCategory(category.id, category.rowVersion, props.token, ...planScope())
    await reloadCatalogManager()
    ElMessage.success('验证分类已删除')
  } catch (error) {
    if (error instanceof Error) ElMessage.error(errorMessage(error))
  }
}

function editItem(item?: ValidationCheckItem) {
  const categoryId = item?.categoryId ?? catalogCategoryId.value
  Object.assign(itemForm, item ? {
    id: item.id, categoryId: item.categoryId, content: item.content,
    defaultInformationSource: item.defaultInformationSource,
    isActive: item.isActive, note: item.note ?? '', rowVersion: item.rowVersion,
  } : {
    id: '', categoryId, content: '', defaultInformationSource: '内部评审',
    isActive: true, note: '', rowVersion: 0,
  })
  itemEditorOpen.value = true
}

async function submitItem() {
  if (!itemForm.categoryId || !itemForm.content.trim()) return ElMessage.warning('请选择分类并填写检查项内容。')
  const orderSource = itemForm.id ? catalogAll.value.items : catalogAll.value.items.filter(item => item.categoryId === itemForm.categoryId)
  try {
    const saved = await saveValidationCheckItem(itemForm.id || null, {
      categoryId: itemForm.categoryId,
      content: itemForm.content,
      defaultInformationSource: itemForm.defaultInformationSource,
      sortOrder: catalogStorageOrder(orderSource, itemForm.id),
      isActive: itemForm.isActive,
      note: itemForm.note || null,
      expectedRowVersion: itemForm.id ? itemForm.rowVersion : null,
    }, props.token, ...planScope())
    itemEditorOpen.value = false
    await reloadCatalogManager(saved.categoryId)
    ElMessage.success(itemForm.id ? '检查项已更新' : '检查项已新增')
  } catch (error) {
    ElMessage.error(errorMessage(error))
  }
}

async function removeCatalogItem(item: ValidationCheckItem) {
  if (item.referenceCount) return ElMessage.warning('该检查项已有项目引用，只能停用。')
  try {
    await ElMessageBox.confirm('确定从全局库删除该检查项？', '删除检查项', { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' })
    await deleteValidationCheckItem(item.id, item.rowVersion, props.token, ...planScope())
    await reloadCatalogManager(item.categoryId)
    ElMessage.success('检查项已删除')
  } catch (error) {
    if (error instanceof Error) ElMessage.error(errorMessage(error))
  }
}

function errorMessage(error: unknown) {
  return error instanceof Error ? error.message : '操作失败，请稍后重试。'
}

function summaryStatus(project: ProjectSummary) {
  if (!canOpenSummary(project)) return '无访问权限'
  const projectPlan = summaryPlans.value[project.id]
  if (summaryPendingIds.value.has(project.id) && projectPlan === undefined) return '正在加载'
  if (summaryErrors.value[project.id] && projectPlan === undefined) return '加载失败'
  if (!projectPlan) return '未建立'
  const state = typeof projectPlan.state === 'number' ? ['Draft', 'PendingApproval', 'Effective', 'Rejected', 'Superseded'][projectPlan.state] : projectPlan.state
  return ({ Draft: '草稿', PendingApproval: '审批中', Effective: '已生效', Rejected: '已退回', Superseded: '已替代' } as Record<string, string>)[state] ?? '草稿'
}

function attachmentKind(file: ValidationPlanAttachment): 'PlanDocument' | 'Evidence' {
  return file.kind === 'PlanDocument' || file.kind === 0 ? 'PlanDocument' : 'Evidence'
}

function summaryAttachmentCount(projectId: string, kind: 'PlanDocument' | 'Evidence') {
  if (summaryPlans.value[projectId] === undefined || summaryDeniedIds.value.has(projectId)) return '—'
  return (summaryPlans.value[projectId]?.attachments ?? []).filter(file => attachmentKind(file) === kind).length
}

function openSummaryAttachments(project: ProjectSummary, kind: 'PlanDocument' | 'Evidence') {
  if (!canOpenSummary(project) || summaryPlans.value[project.id] === undefined) return
  attachmentDialogProject.value = project
  attachmentDialogKind.value = kind
  attachmentDialogOpen.value = true
}

function stateLabel() {
  return ({ Draft: '草稿', PendingApproval: '审批中', Effective: '已生效', Rejected: '已退回', Superseded: '已替代' } as Record<string, string>)[normalizedState.value ?? ''] ?? '未建立'
}

function fileSize(value: number) {
  if (value < 1024) return `${value} B`
  if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`
  return `${(value / 1024 / 1024).toFixed(1)} MB`
}

function formatDateTime(value?: string | null) {
  return value ? new Date(value).toLocaleString() : '—'
}

function approvalTaskStatus(task: ProjectValidationPlan['approvalTasks'][number]) {
  if (task.decision == null) return '待处理'
  if (task.decision === 'Rejected' || task.decision === 1) return '已退回'
  return task.decisionComment?.includes('系统自动通过') || task.decisionComment?.includes('即完成编制人自检') ? '系统自动通过' : '已批准'
}
</script>

<template>
  <section class="pdm-panel pdm-manager-panel validation-plan" :aria-label="qualityAcceptance ? '项目质量验收' : '项目验证计划'">
    <header v-if="view === 'summary'" class="validation-plan__toolbar quality-section__toolbar">
      <div class="quality-section__heading">
        <h2><ListChecks :size="18" />{{ qualityAcceptance ? '质量验收' : '验证计划' }}</h2>
        <p>{{ rootProject?.code || projectCode }} · 主项目及子项目{{ qualityAcceptance ? '质量验收' : '验证计划' }}</p>
      </div>
      <div class="validation-plan__actions">
        <button v-if="qualityAcceptance" type="button" class="pdm-secondary-action" aria-label="刷新分析报告" title="刷新分析报告" @click="reportRevision++">刷新</button>
        <button v-if="canManageCatalog" type="button" class="pdm-secondary-action" @click="openCatalogManager"><LibraryBig :size="14" />模板管理</button>
      </div>
    </header>

    <template v-if="view === 'summary'">
      <div class="validation-plan__table-scroll" :aria-busy="summaryPendingIds.size > 0">
        <table class="validation-plan-summary__table" data-pdm-min-width="1240" :data-pdm-column-layout="qualityAcceptance ? 'custom' : undefined">
          <thead><tr><th>项目代号</th><th>项目名称</th><th>项目类型</th><th>{{ qualityAcceptance ? '验收项数' : '验证项数' }}</th><th>编制人</th><th>编制日期</th><th>最近保存</th><th>状态</th><th>{{ qualityAcceptance ? '质量验收' : '验证计划' }}</th><th>附件</th>
            <th v-for="column in reportColumns" :key="column.title" class="validation-plan-summary__report">{{ column.title }}</th>
            <th>操作</th>
          </tr></thead>
          <tbody>
            <tr v-for="project in familyProjects" :key="project.id" :class="{ 'is-disabled': !canOpenSummary(project) }" :tabindex="canOpenSummary(project) ? 0 : -1" @click="openProjectPlan(project)" @keydown.enter.self.prevent="openProjectPlan(project)" @keydown.space.self.prevent="openProjectPlan(project)">
              <td><strong>{{ project.code }}</strong></td>
              <td>{{ project.name }}</td>
              <td>{{ project.parentProjectId ? '子项目' : '主项目' }}</td>
              <td>{{ summaryPlans[project.id]?.itemCount ?? (summaryPlans[project.id] === null && canOpenSummary(project) ? 0 : '—') }}</td>
              <td>{{ summaryPlans[project.id]?.preparedBy ? displayUserName(summaryPlans[project.id]?.preparedBy, summaryPlans[project.id]?.preparedBy ?? undefined) : '—' }}</td>
              <td>{{ summaryPlans[project.id]?.validationDate || '—' }}</td>
              <td>{{ formatDateTime(summaryPlans[project.id]?.updatedAt) }}</td>
              <td><span class="validation-plan-summary__status" :class="`is-${summaryStatus(project)}`" :title="summaryErrors[project.id]">{{ summaryStatus(project) }}</span></td>
              <td><button type="button" class="validation-plan-summary__file-link" :disabled="!canOpenSummary(project) || summaryPlans[project.id] === undefined" :aria-label="`查看 ${project.code} 的验证计划文件`" @click.stop="openSummaryAttachments(project, 'PlanDocument')">{{ summaryAttachmentCount(project.id, 'PlanDocument') }}</button></td>
              <td><button type="button" class="validation-plan-summary__file-link" :disabled="!canOpenSummary(project) || summaryPlans[project.id] === undefined" :aria-label="`查看 ${project.code} 的附件`" @click.stop="openSummaryAttachments(project, 'Evidence')">{{ summaryAttachmentCount(project.id, 'Evidence') }}</button></td>
              <td v-for="column in reportColumns" :key="column.title" @click.stop @keydown.stop>
                <ProjectGageRecords v-if="canOpenSummary(project) && summaryPlans[project.id] !== undefined && token"
                  :project-id="project.id" :project-code="project.code" :token="token" :grr="column.grr" :title="column.title"
                  :reports="reports" :revision="reportRevision" />
                <span v-else>—</span>
              </td>
              <td class="validation-plan-summary__actions" @click.stop @keydown.stop>
                <div class="validation-plan-summary__action-buttons">
                <button type="button" class="pdm-text-action" :aria-label="`查看计划 ${project.code}`" :disabled="!canOpenSummary(project) || Boolean(summaryActingId)" @click="openProjectPlan(project)">查看</button>
                <button v-if="summaryErrors[project.id]" type="button" class="pdm-text-action" :aria-label="`重试读取计划 ${project.code}`" :title="summaryErrors[project.id]" :disabled="summaryPendingIds.size > 0" @click="loadSummary([project.id])">重试</button>
                <button v-else-if="canOpenSummary(project) && canSubmitSummary(summaryPlans[project.id])" type="button" class="pdm-primary-action" :aria-label="`提交计划审批 ${project.code}`" :disabled="Boolean(summaryActingId) || summaryPendingIds.has(project.id)" @click="actFromSummary(project, 'submit')">提交审批</button>
                <template v-if="!summaryErrors[project.id] && canOpenSummary(project) && canDecideSummary(summaryPlans[project.id])">
                  <button type="button" class="pdm-primary-action" :aria-label="`批准计划 ${project.code}`" :disabled="Boolean(summaryActingId) || summaryPendingIds.has(project.id)" @click="actFromSummary(project, 'Approved')">批准</button>
                  <button type="button" class="pdm-secondary-action" :aria-label="`退回计划 ${project.code}`" :disabled="Boolean(summaryActingId) || summaryPendingIds.has(project.id)" @click="actFromSummary(project, 'Rejected')">退回</button>
                </template>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
      <footer class="validation-plan__footer"><span>共 {{ familyProjects.length }} 个项目</span><span>范围：{{ rootProject?.code || projectCode }} 主项目及其子项目</span></footer>
    </template>

    <el-dialog v-model="attachmentDialogOpen" :title="`${attachmentDialogProject?.code || ''} · ${attachmentDialogKind === 'PlanDocument' ? '验证计划文件' : '附件明细'}`" width="960px" append-to-body>
      <div class="validation-plan-attachment-list">
        <table v-if="attachmentDialogFiles.length">
          <thead><tr><th>原文件名</th><th>版本</th><th>上传人</th><th>上传时间</th><th>大小</th><th>SHA-256</th><th>操作</th></tr></thead>
          <tbody><tr v-for="file in attachmentDialogFiles" :key="file.id"><td :title="file.originalFileName">{{ file.originalFileName }}</td><td>V{{ file.fileVersion }}</td><td><PersonName :name="displayUserName(file.uploadedBy, file.uploadedBy)" /></td><td>{{ formatDateTime(file.uploadedAt) }}</td><td>{{ fileSize(file.fileLength) }}</td><td class="is-sha" :title="file.sha256">{{ file.sha256 }}</td><td><button type="button" class="pdm-text-action" v-if="projectDownload" @click="downloadAttachment(file.id, file.originalFileName)">下载</button></td></tr></tbody>
        </table>
        <div v-else class="validation-plan-attachment-list__empty">暂无{{ attachmentDialogKind === 'PlanDocument' ? '验证计划文件' : '附件' }}</div>
      </div>
      <template #footer><button type="button" class="pdm-primary-action" @click="attachmentDialogOpen = false">关闭</button></template>
    </el-dialog>

    <template v-if="view !== 'summary'">
    <header class="validation-plan__toolbar">
      <div>
        <h2><button type="button" class="validation-plan__back" title="返回验证计划列表" @click="backToSummary"><ArrowLeft :size="17" /></button><ListChecks :size="18" />{{ qualityAcceptance ? '质量验收' : '验证计划' }}</h2>
        <p>{{ activeDetailProject?.code }} · {{ activeDetailProject?.name }} · 从全局检查项库选取后形成项目快照</p>
      </div>
      <div class="validation-plan__actions">
        <button v-if="canManageCatalog" type="button" class="pdm-secondary-action" @click="openCatalogManager"><LibraryBig :size="14" />模板管理</button>
        <input ref="planFileInput" class="validation-plan__file-input" type="file" accept=".pdf,.png,.jpg,.jpeg,.xlsx,.xls" @change="uploadFile('PlanDocument', $event)">
        <input ref="evidenceFileInput" class="validation-plan__file-input" type="file" accept=".pdf,.png,.jpg,.jpeg,.xlsx,.xls,.csv,.zip" @change="uploadFile('Evidence', $event)">
        <button type="button" class="pdm-file-picker-button pdm-secondary-action validation-plan__upload-action" :disabled="!plan || normalizedState !== 'Effective' || uploading" title="验证计划审批完成并生效后可上传" @click="planFileInput?.click()"><FileUp :size="14" />上传计划</button>
        <button type="button" class="pdm-file-picker-button pdm-secondary-action validation-plan__upload-action" :disabled="!plan || normalizedState !== 'Effective' || uploading" title="验证计划审批完成并生效后可上传" @click="evidenceFileInput?.click()"><Paperclip :size="14" />上传附件</button>
        <button type="button" class="pdm-secondary-action" :disabled="!canAdd" @click="openSelection"><Plus :size="14" />选取内容</button>
        <button type="button" class="pdm-secondary-action" :disabled="!canAdd" aria-label="添加自定义项" @click="addCustomRow"><Plus :size="14" />添加自定义</button>
        <button v-if="qualityAcceptance && canOutputPlan" type="button" class="pdm-secondary-action" :disabled="!plan || dirty || exporting" @click="exportPlan()"><Download :size="14" />{{ exporting ? '导出中…' : '导出Excel' }}</button>
        <el-dropdown v-else-if="canOutputPlan" trigger="click" :disabled="!plan || dirty || exporting">
          <button type="button" class="pdm-secondary-action" :disabled="!plan || dirty || exporting"><Download :size="14" />{{ exporting ? '处理中…' : '导出 / 打印' }}</button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item @click="exportPlan('excel')">导出Excel</el-dropdown-item>
              <el-dropdown-item @click="exportPlan('print')">打印 / 另存为 PDF</el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
        <button v-if="normalizedState === 'Effective'" type="button" class="pdm-secondary-action" :disabled="!canEdit" @click="createRevision"><RotateCcw :size="14" />创建新版本</button>
        <button v-if="editable || canAppend" type="button" class="pdm-primary-action" :disabled="saving || loading || (canAppend && !appendedRows.length)" @click="savePlan"><Save :size="14" />{{ saving ? '保存中…' : canAppend ? '保存新增' : '保存' }}</button>
        <button v-if="canMaintainStandards" type="button" class="pdm-primary-action" :disabled="saving || loading || !standardChanges.length || Boolean(appendedRows.length)" :title="appendedRows.length ? '请先保存新增验证内容，再保存验证标准' : '保存已生效验证计划的验证标准'" @click="saveValidationStandards"><Save :size="14" />{{ saving ? '保存中…' : '保存标准' }}</button>
        <button v-if="plan && editable && canSubmitState" type="button" class="pdm-primary-action" :disabled="dirty || submitting" @click="submitForApproval"><Send :size="14" />提交审批</button>
        <button v-if="canWithdraw" type="button" class="pdm-secondary-action" :disabled="submitting" @click="withdrawCurrent">撤回申请</button>
        <button v-if="canTransferCurrent" type="button" class="pdm-secondary-action" :disabled="submitting" @click="transferCurrent">转交</button>
        <ApprovalNoteEditor v-if="plan" v-model="approvalNote" label="计划备注" :identity="plan.id + (currentApprovalTask?.id ?? '')" :nodes="plan.approvalTasks.map(step => step.participants)" :editable="!!(canDecideCurrent && currentApprovalTask?.participants?.policy?.editBusinessNote)" />
        <button v-if="canEmergencyCurrent && !canDecideCurrent" type="button" class="pdm-secondary-action" :disabled="submitting" @click="emergencyDecideCurrent('Rejected')">紧急代退回</button>
        <button v-if="canEmergencyCurrent && !canDecideCurrent" type="button" class="pdm-primary-action" :disabled="submitting" @click="emergencyDecideCurrent('Approved')">紧急代批</button>
        <button v-if="canDecideCurrent" type="button" class="pdm-secondary-action" :disabled="submitting" @click="decideCurrent('Rejected')"><XCircle :size="14" />退回</button>
        <button v-if="canDecideCurrent" type="button" class="pdm-primary-action" :disabled="submitting" @click="decideCurrent('Approved')"><CheckCircle2 :size="14" />批准</button>
      </div>
    </header>

    <div class="validation-plan__meta">
      <label>项目号<input :value="activeDetailProject?.code" readonly></label>
      <label>项目名称<input class="validation-plan__project-name" :value="activeDetailProject?.name" readonly></label>
      <label>编制人<input :value="preparedBy" readonly></label>
      <label>编制日期<input :value="planDate" readonly type="date"></label>
      <span v-if="plan" class="validation-plan__state">R{{ plan.revisionNumber }} · {{ stateLabel() }}</span>
      <span v-if="currentApprovalTask" class="validation-plan__current-approval">当前等待：{{ currentApprovalTask.stepName }} · <PersonName :name="displayUserName(currentApprovalTask.assignee, currentApprovalTask.assignee)" /></span>
      <span v-if="dirty" class="validation-plan__dirty">有未保存修改</span>
    </div>

    <div v-if="loading" class="validation-plan__empty pdm-loading-page"><SquareLoader label="正在加载验证计划…" /><span class="pdm-loading-copy">正在加载验证计划…</span></div>
    <div v-else-if="detailError && activeDetailProject" class="validation-plan__empty" role="alert">
      <span>{{ detailError }}</span><button type="button" class="pdm-secondary-action" @click="activeDetailProject && loadDetail(activeDetailProject.id)">重试</button>
    </div>
    <p v-else-if="plan?.bomSyncPending || plan?.archivePending" class="validation-plan__pending-bom" role="status">
      {{ plan.bomSyncPending && plan.archivePending ? 'BOM 同步和归档暂未完成，已显示已保存的验证计划。'
        : plan.bomSyncPending ? 'BOM 同步暂未完成，已显示已保存的验证计划。' : '归档暂未完成，已显示已保存的验证计划。' }}
    </p>
    <section v-if="!loading && pendingBom.length" class="validation-plan__pending-bom">
      <details><summary>验证计划已达容量上限，尚有 {{ pendingBom.length }} 项 BOM 验证内容待补入</summary>
        <p v-for="r in pendingBom" :key="r.catalogItemId">{{ r.content }} · {{ r.materials.map(m => m.materialCode + ' ' + m.name).join('、') }}</p>
      </details>
    </section>
    <div v-if="!loading && !detailError && rows.length" class="validation-plan__table-scroll">
      <table class="validation-plan__table pdm-fit-columns" data-pdm-min-width="1440">
        <thead><tr><th>序号</th><th>分类</th><th>{{ qualityAcceptance ? '验收内容' : '验证内容' }}</th><th>{{ qualityAcceptance ? '验收标准' : '验证标准' }}</th><th>信息来源</th><th>{{ qualityAcceptance ? '验收日期' : '验证日期' }}</th><th>责任人</th><th>结果</th><th>审核人</th><th>备注</th><th>操作</th></tr></thead>
        <tbody>
          <tr v-for="(row, index) in rows" :key="row.id" :data-row-index="index" :class="{ 'is-row-dragging': draggedRowIndex === index, 'is-drag-over-before': dragOverRowIndex === index && dragOverPosition === 'before', 'is-drag-over-after': dragOverRowIndex === index && dragOverPosition === 'after' }">
            <td class="is-sequence">{{ index + 1 }}</td>
            <td><span class="validation-plan__category">{{ row.categoryName }}</span></td>
            <td class="is-content"><input v-if="!row.catalogItemId" v-model="row.validationContent" :disabled="!isRowEditable(row)" maxlength="1500" placeholder="请输入验证内容"><span v-else :title="row.validationContent">{{ row.validationContent }}</span>
              <details v-if="row.catalogItemId && bomRequirements.get(row.catalogItemId)?.materials.length"><summary>来源料品（{{ bomRequirements.get(row.catalogItemId)?.materials.length }}）</summary><div v-for="m in bomRequirements.get(row.catalogItemId)?.materials" :key="m.materialId">{{ m.materialCode }} · {{ m.name }}</div></details>
              <small v-else-if="row.catalogItemId && bomRequirements.has(row.catalogItemId)">BOM 已无对应料品</small></td>
            <td class="is-standard"><input v-model="row.validationStandard" :disabled="!isStandardEditable(row)" maxlength="1000" placeholder="填写验证标准" :aria-label="`第 ${index + 1} 行验证标准`" :title="row.validationStandard || ''"></td>
            <td><span v-if="row.sourceAdoptionId">经验采用</span><select v-else v-model="row.informationSource" :disabled="!isRowEditable(row)"><option value="">—</option><option v-for="source in informationSources" :key="source" :value="source">{{ source }}</option></select></td>
            <td class="validation-plan__date-cell"><input v-model="row.validationDate" :disabled="!isRowEditable(row)" type="date" tabindex="-1" aria-hidden="true"><button type="button" :disabled="!isRowEditable(row)" title="选择验证日期" aria-label="选择验证日期" @click="openDatePicker($event)"><CalendarDays :size="14" /></button></td>
            <td><input v-model="row.responsiblePerson" :disabled="!isRowEditable(row)" maxlength="100" placeholder="责任人"></td>
            <td><input v-model="row.result" :disabled="!isRowEditable(row)" maxlength="1500" placeholder="填写结果"></td>
            <td><input v-model="row.reviewer" :disabled="!isRowEditable(row)" maxlength="100" placeholder="审核人"></td>
            <td><input v-model="row.remark" :disabled="!isRowEditable(row)" maxlength="1000" placeholder="备注"></td>
            <td><div class="validation-plan__row-actions"><button v-if="editable" type="button" class="validation-plan__drag-handle" :aria-label="`拖动第 ${index + 1} 行排序`" :title="`按住拖动第 ${index + 1} 行排序`" @pointerdown="startRowPointerDrag(index, $event)"><GripVertical :size="14" /></button><button type="button" :disabled="!canAdd" title="添加自定义项" aria-label="添加自定义项" @click="addCustomRow"><Plus :size="14" /></button><button type="button" :disabled="!canRemoveRow(row)" title="移除" @click="removeRow(index)"><Trash2 :size="14" /></button></div></td>
          </tr>
        </tbody>
      </table>
    </div>
    <div v-else-if="!loading && !detailError" class="validation-plan__empty"><ListChecks :size="42" /><h3>当前项目还没有{{ qualityAcceptance ? '质量验收' : '验证' }}检查项</h3><p>按分类从全局检查项库选取，或直接添加自定义项。</p><div v-if="canAdd" class="validation-plan__actions"><button type="button" class="pdm-primary-action" @click="openSelection">选取内容</button><button type="button" class="pdm-secondary-action" aria-label="添加自定义项" @click="addCustomRow"><Plus :size="14" />添加自定义</button></div></div>
    <section v-if="plan?.approvalTasks?.length || plan?.attachments?.length || executionRecords.length || executionError" class="validation-plan__records">
      <p v-if="executionError && plan" role="alert">验证执行记录读取失败。{{ executionError }} <button type="button" class="pdm-text-action" @click="plan && loadExecutionRecords(plan.id)">重试</button></p>
      <div v-if="plan?.approvalTasks?.length"><strong>审批记录</strong><span v-for="task in plan.approvalTasks" :key="task.id">{{ task.stepOrder }}. {{ task.stepName }} · <PersonName :name="displayUserName(task.assignee, task.assignee)" /> · {{ approvalTaskStatus(task) }}</span></div>
      <div v-if="plan?.attachments?.length"><strong>归档文件（验收资料 / 验证计划）</strong><div v-for="file in plan.attachments" :key="file.id" class="validation-plan__attachment-row"><button type="button" class="validation-plan__attachment" :title="`SHA-256 ${file.sha256}`" v-if="projectDownload" @click="downloadAttachment(file.id, file.originalFileName)">{{ file.kind === 'PlanDocument' || file.kind === 0 ? '验证计划' : '佐证附件' }} · {{ file.originalFileName }} · V{{ file.fileVersion }} · {{ fileSize(file.fileLength) }} · <PersonName :name="displayUserName(file.uploadedBy, file.uploadedBy)" /></button><button v-if="normalizedState === 'Effective' && isRecognizableAttachment(file)" type="button" class="pdm-text-action" :disabled="recognizing" @click="recognizeAttachment(file)">{{ recognizing ? '识别中…' : '识别结果' }}</button></div></div>
      <div v-if="executionRecords.length"><strong>验证执行记录</strong><article v-for="record in executionRecords" :key="record.id" class="validation-plan__execution-record"><span>{{ record.sourceFileName }} · <PersonName :name="displayUserName(record.confirmedBy, record.confirmedBy)" /> · {{ formatDateTime(record.confirmedAt) }}</span><small v-for="item in record.items" :key="item.id" :title="item.sourceText">{{ planItemLabel(item.planItemId) }}：{{ item.result || '未填写结果' }}<template v-if="item.responsiblePerson"> · <PersonName :name="item.responsiblePerson" /></template><template v-if="item.validationDate"> · {{ item.validationDate }}</template></small></article></div>
    </section>
    <footer class="validation-plan__footer"><span>共 {{ rows.length }} 项</span><span v-if="plan">最近保存：<PersonName :name="displayUserName(plan.updatedBy)" /> · {{ new Date(plan.updatedAt).toLocaleString() }}</span><span v-else>尚未保存</span></footer>
    </template>

    <el-dialog v-model="recognitionOpen" class="validation-plan-recognition-dialog" :title="`识别并确认 · ${recognitionDraft?.originalFileName || ''}`" width="min(1220px, 96vw)" append-to-body destroy-on-close>
      <div class="validation-recognition__notice">OCR结果不会修改已审批的验证计划。请核对后选择需要写入“验证执行记录”的项目；低置信度内容必须人工确认。</div>
      <div class="validation-recognition__table-scroll">
        <table class="validation-recognition__table">
          <thead><tr><th>采用</th><th>状态</th><th>置信度</th><th>验证内容</th><th>结果</th><th>验证日期</th><th>责任人</th><th>备注</th></tr></thead>
          <tbody><tr v-for="row in recognitionRows" :key="row.planItemId" :class="`is-${row.matchStatus.toLowerCase()}`"><td><input v-model="row.selected" type="checkbox" :aria-label="`采用 ${row.validationContent} 的识别结果`"></td><td><span>{{ recognitionStatusLabel(row.matchStatus) }}</span></td><td>{{ Math.round(row.matchConfidence * 100) }}%</td><td class="is-content" :title="row.sourceText">{{ row.validationContent }}</td><td><input v-model="row.result" maxlength="1500" placeholder="人工确认结果"></td><td><input v-model="row.validationDate" type="date"></td><td><input v-model="row.responsiblePerson" maxlength="100" placeholder="责任人"></td><td><input v-model="row.remark" maxlength="1000" placeholder="备注"></td></tr></tbody>
        </table>
      </div>
      <template #footer><span>已选择 {{ selectedRecognitionCount }} 项</span><button type="button" class="pdm-secondary-action" @click="recognitionOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="!selectedRecognitionCount || confirmingRecognition" @click="confirmRecognition">{{ confirmingRecognition ? '确认中…' : '确认写入执行记录' }}</button></template>
    </el-dialog>

    <el-dialog v-model="selectionOpen" class="validation-plan-selector-dialog" :title="qualityAcceptance ? '选择质量验收检查项' : '选择验证检查项'" width="min(920px, calc(100% - 24px))" append-to-body destroy-on-close>
      <div class="validation-selector">
        <aside>
          <strong>检查分类</strong>
          <ValidationCatalogNavigation :groups="catalog.groups" :categories="activeCategories" :selected-id="selectionCategoryId"
            :available-counts="selectionCategoryCounts.available" @select="selectionCategoryId = $event" />
        </aside>
        <section><div class="validation-selector__filter"><label class="validation-selector__select-all"><input type="checkbox" :checked="allSelectableItemsSelected" :disabled="!selectableItems.length" @change="toggleSelectableItems(($event.target as HTMLInputElement).checked)">全选</label><SearchField><input v-model="selectionQuery" type="search" placeholder="搜索检查项内容" aria-label="搜索验证检查项"></SearchField></div><div class="validation-selector__items"><label v-for="item in selectableItems" :key="item.id"><input v-model="selectedItemIds" type="checkbox" :value="item.id"><span>{{ item.content }}</span><small>{{ item.defaultInformationSource }}</small></label><p v-if="!selectableItems.length">{{ availableItemCount(selectionCategoryId) === 0 && activeItemCount(selectionCategoryId) > 0 ? `该分类的 ${activeItemCount(selectionCategoryId)} 项已全部加入当前计划，请选择其他分类。` : selectionQuery.trim() ? '没有符合搜索条件的检查项。' : '当前分类没有可加入的检查项。' }}</p></div></section>
      </div>
      <template #footer><span>跨分类已选 {{ selectedItemIds.length }} 项</span><button type="button" class="pdm-secondary-action" @click="selectionOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="!selectedItemIds.length" @click="appendSelectedItems">加入计划（{{ selectedItemIds.length }}）</button></template>
    </el-dialog>

    <el-dialog v-model="catalogOpen" :title="qualityAcceptance ? '全局质量验收检查项库' : '全局验证检查项库'" width="min(1100px, calc(100% - 24px))" append-to-body destroy-on-close>
      <div v-loading="catalogLoading" class="validation-catalog">
        <aside>
          <header>
            <strong>分类</strong>
            <div class="validation-catalog__category-actions">
              <button type="button" class="pdm-text-action" data-pdm-primary title="新增一级分类" :disabled="catalogLoading" @click="editGroup()">+新增分类</button>
              <button type="button" class="pdm-text-action" :disabled="catalogLoading" @click="editCategory()">+ 新增</button>
            </div>
          </header>
          <SearchField class="validation-catalog__category-filter" :show-action="false">
            <input v-model="catalogCategoryQuery" type="search" placeholder="搜索分类" aria-label="搜索分类">
          </SearchField>
          <ValidationCatalogNavigation :groups="catalogAll.groups" :categories="catalogAll.categories" :selected-id="catalogCategoryId"
            :query="catalogCategoryQuery" :loading="catalogLoading" manage @select="catalogCategoryId = $event" @edit-group="editGroup" />
        </aside>
        <section>
          <header><div><strong>{{ selectedCatalogCategory?.name || '请选择分类' }}</strong><small v-if="selectedCatalogCategory">{{ selectedCatalogCategory.isActive ? '启用中' : '已停用' }} · 引用 {{ selectedCatalogCategory.referenceCount }} 次</small></div><div><button v-if="selectedCatalogCategory" type="button" class="pdm-secondary-action" @click="editCategory(selectedCatalogCategory)">编辑分类</button><button v-if="selectedCatalogCategory" type="button" class="pdm-text-action is-danger validation-catalog__delete" :disabled="Boolean(selectedCatalogCategory.itemCount || selectedCatalogCategory.referenceCount)" @click="removeCategory(selectedCatalogCategory)">删除分类</button><button type="button" class="pdm-primary-action" :disabled="!selectedCatalogCategory" @click="editItem()">新增检查项</button></div></header>
          <SearchField><input v-model="catalogQuery" type="search" placeholder="搜索当前分类检查项" aria-label="搜索全局检查项"></SearchField>
          <div class="validation-catalog__items"><article v-for="item in managedItems" :key="item.id" :class="{ 'is-disabled': !item.isActive }"><div><span>{{ item.content }}</span><small>{{ item.defaultInformationSource }} · {{ item.isActive ? '启用' : '停用' }}<template v-if="item.referenceCount"> · 已引用 {{ item.referenceCount }} 次</template></small></div><button type="button" class="pdm-text-action" @click="editItem(item)">编辑</button><button type="button" class="pdm-text-action is-danger validation-catalog__delete" :disabled="Boolean(item.referenceCount)" @click="removeCatalogItem(item)">删除</button></article><p v-if="!managedItems.length">当前分类没有检查项。</p></div>
        </section>
      </div>
      <template #footer><small>已引用的检查项和分类不可删除，可在编辑中停用；已保存项目仍保留原内容快照。</small><button type="button" class="pdm-primary-action" @click="catalogOpen = false">完成</button></template>
    </el-dialog>

    <el-dialog v-model="groupEditorOpen" class="validation-catalog-group-editor" :title="groupForm.id ? '编辑一级分类' : '新增一级分类'"
      width="min(520px, calc(100% - 24px))" append-to-body :close-on-click-modal="!groupSaving" :close-on-press-escape="!groupSaving" :show-close="!groupSaving">
      <form :id="groupEditorFormId" class="validation-editor" @submit.prevent="submitGroup">
        <label>一级分类名称<input v-model="groupForm.name" maxlength="150" :disabled="groupSaving"></label>
        <p v-if="groupForm.categoryCount" class="validation-catalog-group-editor__hint">关联 {{ groupForm.categoryCount }} 个分类。移除这些归属后可删除本一级分类。</p>
      </form>
      <template #footer>
        <button v-if="groupForm.id" type="button" class="pdm-text-action is-danger validation-catalog__delete"
          :disabled="groupSaving || Boolean(groupForm.categoryCount)" @click="removeGroup">删除一级分类</button>
        <button type="button" class="pdm-secondary-action" :disabled="groupSaving" @click="groupEditorOpen = false">取消</button>
        <button type="submit" :form="groupEditorFormId" class="pdm-primary-action" :disabled="groupSaving">保存</button>
      </template>
    </el-dialog>

    <el-dialog v-model="categoryEditorOpen" :title="categoryForm.id ? '编辑验证分类' : '新增验证分类'" width="min(520px, calc(100% - 24px))" append-to-body>
      <div class="validation-editor">
        <label>分类名称<input v-model="categoryForm.name" maxlength="150"></label>
        <label>所属一级分类<select v-model="categoryForm.groupId"><option value="">未归类</option><option v-for="group in catalogAll.groups" :key="group.id" :value="group.id">{{ group.name }}</option></select></label>
        <label class="is-check"><input v-model="categoryForm.isActive" type="checkbox">启用该分类</label>
        <label>备注<textarea v-model="categoryForm.note" maxlength="500" rows="3"></textarea></label>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" :disabled="categorySaving" @click="categoryEditorOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="categorySaving" @click="submitCategory">保存</button></template>
    </el-dialog>

    <el-dialog v-model="itemEditorOpen" :title="itemForm.id ? '编辑验证检查项' : '新增验证检查项'" width="640px" append-to-body>
      <div class="validation-editor"><label>所属分类<select v-model="itemForm.categoryId"><option v-for="category in catalogAll.categories" :key="category.id" :value="category.id">{{ category.name }}{{ category.isActive ? '' : '（已停用）' }}</option></select></label><label>检查项内容<textarea v-model="itemForm.content" maxlength="1500" rows="5"></textarea></label><label>默认信息来源<select v-model="itemForm.defaultInformationSource"><option v-for="source in informationSources" :key="source" :value="source">{{ source }}</option></select></label><label class="is-check"><input v-model="itemForm.isActive" type="checkbox">启用该检查项</label><label>备注<textarea v-model="itemForm.note" maxlength="500" rows="2"></textarea></label></div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="itemEditorOpen = false">取消</button><button type="button" class="pdm-primary-action" @click="submitItem">保存</button></template>
    </el-dialog>
  </section>
</template>

<style scoped>
.validation-plan { gap: 12px; padding: 12px; }
.validation-plan__toolbar,.validation-plan__meta,.validation-plan__footer { display:flex; align-items:center; justify-content:space-between; gap:12px; }
.validation-plan__toolbar h2 { display:flex; align-items:center; gap:7px; margin:0; font-size:var(--pdm-font-size-heading); }
.validation-plan__toolbar p { margin:4px 0 0; color:var(--pdm-muted); font-size:12px; }
.validation-plan__actions { display:flex; align-items:center; gap:5px; flex-wrap:wrap; }
.validation-plan__actions button,.validation-plan__toolbar button { display:inline-flex; align-items:center; gap:5px; }.validation-plan__toolbar .validation-plan__actions>button { box-sizing:border-box; justify-content:center; width:80px; min-width:80px; max-width:80px; height:30px; min-height:30px; flex:0 0 80px; padding:0; margin:0; gap:4px; font-size:12px; white-space:nowrap; }
.validation-plan__upload-action:disabled { border-color:var(--pdm-border); background:var(--pdm-surface-muted); color:var(--pdm-muted); cursor:not-allowed; opacity:1; }
.validation-plan__back { display:grid!important; place-items:center; width:var(--pdm-symbol-compact); height:var(--pdm-symbol-compact); padding:0; border:1px solid var(--pdm-border); border-radius:5px; background:var(--pdm-surface); color:var(--pdm-text); }
.validation-plan__meta { --pdm-control-gap:20px; justify-content:flex-start; gap:20px; flex-wrap:wrap; padding:10px 12px; border:1px solid var(--pdm-border); border-radius:8px; background:var(--pdm-soft); }
.validation-plan__meta label { --pdm-control-gap:8px; flex:none; display:flex; align-items:center; gap:8px; white-space:nowrap; color:var(--pdm-muted); font-size:11px; }
.validation-plan__meta input { text-align:center; box-sizing:border-box; flex:0 0 120px; min-width:120px; width:120px; max-width:120px; height:30px; padding:0 9px; border:1px solid var(--pdm-border); border-radius:5px; background:var(--pdm-surface); color:var(--pdm-text); }
.validation-plan__meta .validation-plan__project-name { flex-basis:300px; min-width:300px; width:300px; max-width:300px; }
.validation-plan__dirty { margin-left:auto; color:var(--pdm-orange); font-size:12px; }
.validation-plan__table-scroll { min-height:0; flex:1 1 auto; overflow:auto; border:1px solid var(--pdm-border); border-radius:7px; }
.validation-plan__table { width:100%; min-width:1440px; border-collapse:collapse; table-layout:fixed; font-size:12px; }
.validation-plan-summary__table { width:100%; min-width:1240px; border-collapse:collapse; table-layout:fixed; font-size:12px; }
.validation-plan-summary__table th { position:sticky; top:0; z-index:1; padding:9px 6px; border:0; background:var(--pdm-table-header); color:var(--pdm-muted); font-weight:500; text-align:center; vertical-align:middle; }
.validation-plan-summary__table th:nth-child(1), .validation-plan-summary__table th:nth-child(2) { box-sizing:border-box; }
.validation-plan-summary__table th:nth-child(1) { width:8%; }
.validation-plan-summary__table th:nth-child(2) { width:16%; }
/* 质量验收把余宽均分给项目名、报告名，手工调宽后沿用表格列设置。 */
.validation-plan .validation-plan__table-scroll > .validation-plan-summary__table[data-pdm-column-layout="custom"] { min-width:1240px; }
.validation-plan-summary__table[data-pdm-column-layout="custom"]:not(.pdm-fit-columns) th {
  box-sizing:border-box; width:auto; white-space:nowrap;
  &:nth-child(1) { width:100px; }
  &:nth-child(3), &:nth-child(4), &:nth-child(9) { width:68px; }
  &:nth-child(5) { width:78px; }
  &:nth-child(6) { width:92px; }
  &:nth-child(7) { width:148px; }
  &:nth-child(8) { width:88px; }
  &:nth-child(10) { width:48px; }
  &:last-child { width:92px; }
}
.validation-plan-summary__table th:nth-child(7), .validation-plan-summary__table td:nth-child(7) { white-space:nowrap; }
.validation-plan-summary__table tbody tr { background:var(--pdm-surface); cursor:pointer; }
.validation-plan-summary__table tbody tr:hover,.validation-plan-summary__table tbody tr:focus { background:var(--pdm-theme-accent-soft); outline:none; }
.validation-plan-summary__table tbody tr.is-disabled { cursor:not-allowed; opacity:.55; }
.validation-plan-summary__table td { height:38px; padding:0 6px; border:0; border-top:1px solid var(--pdm-border-soft); color:var(--pdm-text); text-align:center; vertical-align:middle; }
.validation-plan-summary__table .validation-plan-summary__actions { padding-block:5px; }
.validation-plan-summary__action-buttons { display:flex; flex-wrap:wrap; align-items:center; justify-content:center; gap:5px; }
.validation-plan-summary__file-link { min-width:34px; padding:3px 8px; border:1px solid var(--pdm-theme-accent-border); border-radius:999px; background:var(--pdm-theme-accent-soft); color:var(--pdm-text); font:inherit; cursor:pointer; }
.validation-plan-summary__file-link:hover,.validation-plan-summary__file-link:focus-visible { border-color:var(--pdm-primary); outline:2px solid var(--pdm-theme-accent-focus); }
.validation-plan-summary__status { display:inline-block; min-width:54px; padding:3px 7px; border-radius:999px; background:var(--pdm-soft); color:var(--pdm-muted); }
.validation-plan-summary__status.is-已生效 { background:var(--pdm-green-soft); color:var(--pdm-green); }
.validation-plan-summary__status.is-审批中 { background:var(--pdm-orange-soft); color:var(--pdm-orange); }
.validation-plan-summary__status.is-已退回 { background:var(--pdm-danger-soft); color:var(--pdm-danger); }
.validation-plan-summary__status.is-加载失败 { background:var(--pdm-danger-soft); color:var(--pdm-danger); }
.validation-plan__table th { position:sticky; top:0; z-index:1; padding:9px 3px; border:0; background:var(--pdm-table-header); color:var(--pdm-muted); font-weight:500; text-align:center; vertical-align:middle; }
.validation-plan__table tbody tr { background:var(--pdm-surface); }
.validation-plan__table td { overflow-wrap:anywhere; padding:0 3px; border:0; border-top:1px solid var(--pdm-border-soft); color:var(--pdm-text); text-align:center; vertical-align:middle; }
.validation-plan__table th:nth-child(1){width:3%}.validation-plan__table th:nth-child(2){width:7%}.validation-plan__table th:nth-child(3){width:25%}.validation-plan__table th:nth-child(4){width:13%}.validation-plan__table th:nth-child(5){width:8%}.validation-plan__table th:nth-child(6){width:6%}.validation-plan__table th:nth-child(7){width:7%}.validation-plan__table th:nth-child(8){width:8%}.validation-plan__table th:nth-child(9){width:7%}.validation-plan__table th:nth-child(10){width:9%}.validation-plan__table th:nth-child(11){width:7%}
.validation-plan__table input,.validation-plan__table select { box-sizing:border-box; width:100%; min-width:0; height:24px; padding:3px 2px; border:1px solid transparent; border-radius:4px; background:transparent; color:var(--pdm-text); font:inherit; text-align:center; }
.validation-plan__table input:focus,.validation-plan__table select:focus { border-color:var(--pdm-blue); background:var(--pdm-surface); outline:2px solid var(--pdm-theme-accent-focus); }
.validation-plan__table .is-standard,.validation-plan__table th:nth-child(4),.validation-plan__table .is-standard input { text-align:center; }
.validation-plan__table input:disabled,.validation-plan__table select:disabled { border-color:transparent; background:transparent; color:inherit; opacity:1; }
.validation-plan__date-cell { position:relative; }.validation-plan__date-cell input[type="date"] { position:absolute; width:1px; height:1px; opacity:0; pointer-events:none; }.validation-plan__date-cell button { display:inline-grid; place-items:center; width:24px; height:24px; padding:0; border:1px solid var(--pdm-theme-accent-border); border-radius:4px; background:var(--pdm-theme-accent-soft); color:var(--pdm-text); }.validation-plan__date-cell button:disabled { opacity:.55; }.validation-plan__table .is-sequence { color:var(--pdm-muted); white-space:nowrap; }.validation-plan__row-actions .validation-plan__drag-handle { cursor:grab; touch-action:none; user-select:none; }.validation-plan__drag-handle:active { cursor:grabbing; }.validation-plan__drag-handle:focus-visible { outline:2px solid var(--pdm-theme-accent-focus); outline-offset:2px; }.validation-plan__table tbody tr.is-row-dragging { opacity:.5; }.validation-plan__table tbody tr.is-drag-over-before { box-shadow:inset 0 2px 0 var(--pdm-primary); }.validation-plan__table tbody tr.is-drag-over-after { box-shadow:inset 0 -2px 0 var(--pdm-primary); }.validation-plan__table .is-content { line-height:1.4; white-space:normal; }.validation-plan__table .is-content input { text-align:left; }
.validation-plan__category { display:inline-block; padding:3px 7px; border-radius:999px; background:var(--pdm-green-soft); color:var(--pdm-green); }
.validation-plan__row-actions { display:flex; flex-wrap:wrap; justify-content:center; gap:5px; }.validation-plan__row-actions button { display:grid; place-items:center; width:var(--pdm-symbol-small); height:var(--pdm-symbol-small); padding:0; border:1px solid var(--pdm-theme-accent-border); border-radius:3px; background:var(--pdm-theme-accent-soft); color:var(--pdm-text); }.validation-plan__row-actions button:last-child { border-color:var(--pdm-danger-border); background:var(--pdm-danger-soft); color:var(--pdm-danger); }
.validation-plan__empty { min-height:0; flex:1 1 auto; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:8px; color:var(--pdm-muted); }.validation-plan__empty h3,.validation-plan__empty p { margin:0; }
.validation-plan__footer { color:var(--pdm-muted); font-size:11px; }
.validation-plan__file-input { display:none; }
.validation-plan__state { align-self:flex-end; padding:4px 9px; border-radius:999px; background:var(--pdm-theme-accent-soft); color:var(--pdm-text); font-size:12px; white-space:nowrap; }
.validation-plan__current-approval { color:var(--pdm-text); font-size:12px; white-space:nowrap; }
.validation-plan__records { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:10px; }
.validation-plan__records>div { display:flex; flex-direction:column; gap:6px; min-width:0; padding:9px 11px; border:1px solid var(--pdm-border-soft); border-radius:7px; background:var(--pdm-soft); font-size:11px; }
.validation-plan__records>div>strong { color:var(--pdm-text); }
.validation-plan__attachment { overflow:hidden; padding:0; border:0; background:transparent; color:var(--pdm-text); text-align:left; text-overflow:ellipsis; white-space:nowrap; cursor:pointer; }
.validation-plan__attachment-row { display:flex; align-items:center; gap:8px; min-width:0; }.validation-plan__attachment-row .validation-plan__attachment { min-width:0; flex:1 1 auto; }.validation-plan__attachment-row .pdm-text-action { flex:0 0 auto; }
.validation-plan__execution-record { display:grid; gap:4px; padding:7px 0; border-top:1px solid var(--pdm-border-soft); }.validation-plan__execution-record:first-of-type { border-top:0; }.validation-plan__execution-record small { overflow:hidden; color:var(--pdm-muted); text-overflow:ellipsis; white-space:nowrap; }
.validation-recognition__notice { margin-bottom:10px; padding:9px 11px; border:1px solid var(--pdm-orange-border); border-radius:6px; background:var(--pdm-orange-soft); color:var(--pdm-orange); font-size:12px; }
.validation-recognition__table-scroll { max-height:min(62vh,650px); overflow:auto; border:1px solid var(--pdm-border); border-radius:7px; }
.validation-recognition__table { width:100%; min-width:1120px; border-collapse:collapse; table-layout:fixed; font-size:12px; }.validation-recognition__table th,.validation-recognition__table td { padding:7px 6px; border-bottom:1px solid var(--pdm-border-soft); text-align:center; vertical-align:middle; }.validation-recognition__table th { position:sticky; top:0; z-index:1; background:var(--pdm-table-header); color:var(--pdm-muted); font-weight:500; }.validation-recognition__table th:nth-child(1){width:46px}.validation-recognition__table th:nth-child(2){width:66px}.validation-recognition__table th:nth-child(3){width:62px}.validation-recognition__table th:nth-child(4){width:300px}.validation-recognition__table th:nth-child(5){width:120px}.validation-recognition__table th:nth-child(6){width:125px}.validation-recognition__table th:nth-child(7){width:100px}.validation-recognition__table th:nth-child(8){width:150px}.validation-recognition__table td.is-content { text-align:left; line-height:1.4; }.validation-recognition__table input:not([type="checkbox"]) { box-sizing:border-box; width:100%; height:29px; padding:4px 6px; border:1px solid var(--pdm-border); border-radius:4px; background:var(--pdm-surface); color:var(--pdm-text); }.validation-recognition__table tr.is-review td:nth-child(2),.validation-recognition__table tr.is-unmatched td:nth-child(2) { color:var(--pdm-orange); }.validation-recognition__table tr.is-unmatched { background:var(--pdm-orange-soft); }
.validation-plan-attachment-list { max-height:min(62vh,620px); overflow:auto; border:1px solid var(--pdm-border); border-radius:7px; }
.validation-plan-attachment-list table { width:100%; min-width:850px; border-collapse:collapse; table-layout:fixed; font-size:12px; }
.validation-plan-attachment-list th,.validation-plan-attachment-list td { padding:9px 8px; border-bottom:1px solid var(--pdm-border-soft); text-align:center; vertical-align:middle; }
.validation-plan-attachment-list th { position:sticky; top:0; z-index:1; background:var(--pdm-table-header); color:var(--pdm-muted); font-weight:500; }
.validation-plan-attachment-list th:first-child,.validation-plan-attachment-list td:first-child { width:190px; text-align:left; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.validation-plan-attachment-list th:nth-child(2) { width:55px; }.validation-plan-attachment-list th:nth-child(3) { width:85px; }.validation-plan-attachment-list th:nth-child(4) { width:145px; }.validation-plan-attachment-list th:nth-child(5) { width:75px; }.validation-plan-attachment-list th:last-child { width:55px; }
.validation-plan-attachment-list td.is-sha { overflow:hidden; font-family:var(--pdm-font-mono); text-align:left; text-overflow:ellipsis; white-space:nowrap; }
.validation-plan-attachment-list__empty { display:grid; place-items:center; min-height:180px; color:var(--pdm-muted); }
.validation-selector { display:grid; grid-template-columns:220px minmax(0, 1fr); height:100%; min-height:0; border:1px solid var(--pdm-border); border-radius:7px; overflow:hidden; }
.validation-selector aside,.validation-catalog aside { display:flex; flex-direction:column; min-height:0; overflow:auto; padding:10px; background:var(--pdm-soft); border-right:1px solid var(--pdm-border); }
.validation-selector aside>strong { padding:5px 7px 10px; }
.validation-selector section { display:flex; flex-direction:column; min-height:0; padding:12px; }.validation-selector__filter { display:flex; flex:0 0 auto; align-items:center; gap:12px; }.validation-selector__filter>input,.validation-catalog section>input { height:34px; padding:0 10px; border:1px solid var(--pdm-border); border-radius:5px; }.validation-selector__filter>input { min-width:0; flex:1 1 auto; }
.validation-selector__select-all { display:flex; flex:0 0 auto; align-items:center; gap:6px; color:var(--pdm-text); font-size:12px; white-space:nowrap; }.validation-selector__items { min-height:0; flex:1 1 auto; margin-top:10px; overflow:auto; }.validation-selector__items label { display:grid; grid-template-columns:22px 1fr 90px; align-items:start; gap:6px; padding:9px 6px; border-bottom:1px solid var(--pdm-border); }.validation-selector__items small { color:var(--pdm-muted); text-align:right; }
.validation-catalog { display:grid; grid-template-columns:240px minmax(0, 1fr); height:600px; min-height:0; border:1px solid var(--pdm-border); border-radius:7px; overflow:hidden; }.validation-catalog aside header,.validation-catalog section>header { display:flex; align-items:center; justify-content:space-between; gap:8px; padding:4px 4px 10px; }.validation-catalog__items article.is-disabled { opacity:.55; }
.validation-catalog aside header>strong { white-space:nowrap; }
.validation-catalog__category-actions { display:flex; gap:4px; }
.validation-catalog__category-filter { flex:0 0 auto; margin-bottom:8px; }
.validation-catalog button.validation-catalog__delete.is-danger,.validation-catalog-group-editor button.validation-catalog__delete.is-danger {
  --pdm-button-fill: transparent;
  --pdm-button-hover: transparent;
  color:var(--pdm-danger) !important;
  box-shadow:none !important;
}
.validation-catalog__delete::before,.validation-catalog__delete::after { display:none !important; }
.validation-catalog-group-editor__hint { margin:0; color:var(--pdm-muted); }
.validation-catalog section { display:flex; flex-direction:column; min-width:0; min-height:0; padding:12px; }.validation-catalog section>header>div { display:flex; align-items:center; gap:8px; }.validation-catalog section>header small { color:var(--pdm-muted); }.validation-catalog__items { min-height:0; margin-top:10px; overflow:auto; }.validation-catalog__items article { display:grid; grid-template-columns:1fr auto auto; align-items:center; gap:10px; padding:9px 6px; border-bottom:1px solid var(--pdm-border); }.validation-catalog__items article>div { display:grid; gap:4px; }.validation-catalog__items article small { color:var(--pdm-muted); }
.validation-editor { display:grid; gap:13px; }.validation-editor label { display:grid; gap:5px; color:var(--pdm-muted); font-size:12px; }.validation-editor input,.validation-editor select,.validation-editor textarea { width:100%; padding:8px 9px; border:1px solid var(--pdm-border); border-radius:5px; background:var(--pdm-surface); color:var(--pdm-text); box-sizing:border-box; }.validation-editor label.is-check { display:flex; flex-direction:row; align-items:center; color:var(--pdm-text); }.validation-editor label.is-check input { width:auto; }
.pdm-text-action.is-danger { color:var(--pdm-danger); }
@media (max-width: 1100px) { .validation-plan__toolbar { align-items:flex-start; }.validation-plan__meta { flex-wrap:wrap; } }
@media (max-width: 680px) {
  .validation-catalog,.validation-selector { grid-template-columns:minmax(0, 1fr); grid-template-rows:minmax(0, 2fr) minmax(0, 3fr); }
  .validation-catalog aside,.validation-selector aside { border-right:0; border-bottom:1px solid var(--pdm-border); }
  .validation-catalog section>header,.validation-catalog section>header>div { flex-wrap:wrap; }
}
</style>
