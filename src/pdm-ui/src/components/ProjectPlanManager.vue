<script setup lang="ts">
import { checkMaterials } from '../unreleasedMaterials'
import PersonName from './PersonName.vue'
import UserSelect from './UserSelect'
import ProjectChildPlanBatchEditor from './ProjectChildPlanBatchEditor.vue'
import { previewChildPlanDates, saveChildPlanDates, type BatchEditChildPlanDatesInput } from '../childPlanSchedule'
import { canPerformPlanOperation, useProjectCenterAccess, type PlanOperation } from '../projectCenterAccess'
const { write: projectWritable, export: projectExport } = useProjectCenterAccess()
import SquareLoader from './SquareLoader.vue'
import { getProjectExportMetadata } from '../api'
import { createClientUuid } from '../clientId'
import { Calendar, ChevronDown, ChevronRight, Download, History, ListCollapse, ListTree, Pencil, PanelLeftClose, PanelLeftOpen, Plus, RotateCw as RefreshCw, Settings, Trash2 } from '@lucide/vue'
import { ElDropdown, ElDropdownItem, ElDropdownMenu, ElMessageBox } from 'element-plus'
import { computed, nextTick, onBeforeUnmount, reactive, ref, shallowRef, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import {
  createAuxiliaryPlan,
  updateAuxiliaryPlan,
  generateProjectPlan,
  deleteProjectPlan,
  submitProjectPlanBaseline,
  submitProjectPlanChange,
  abandonProjectPlanChange,
  listProjectPlanTemplates,
  listProjectPlanVersions,
  readProjectPlan,
  readProjectPlanAssignees,
  readProjectPlanPortfolio,
  reuseProjectPlan,
  saveProjectPlan as requestPlanSave,
  saveProjectPlanHolidays,
  updateProjectPlanTaskProgress as requestTaskProgress,
} from '../api'
import type { ProjectPlan, ProjectPlanHoliday, ProjectPlanPortfolio, ProjectPlanPortfolioItem, ProjectPlanStage, ProjectPlanStageDefinition, ProjectPlanTask, ProjectPlanTemplate, ProjectPlanVersion, ProjectSummary } from '../types'
import { useUserDisplayName } from '../userDisplay'
import { hasStageAllocation, planProgress, stageProgress } from '../projectPlanAllocation'
import { loadGlobalStatusContent } from '../globalStatusContent'
import { exportProjectPlansExcel, exportProjectPlansPdf } from '../projectPlanExport'
import type { ProjectPlanExportItem } from '../projectPlanExport'
import { currentPlanTodo, type PlanTodoItem } from '../taskNotifications'
import ProjectPlanTemplateSettings from './ProjectPlanTemplateSettings.vue'

const props = defineProps<{
  project: ProjectSummary
  projects: ProjectSummary[]
  requestedTaskId?: string
  requestedBaseline?: { projectId: string; planId: string }
  requestedTodo?: PlanTodoItem
  singlePlan?: boolean
  companyName?: string
  token: string
  currentUsername: string
  currentRole: string
  developer: boolean
  canEdit: boolean
  canManageSystemTemplates: boolean
}>()
const emit = defineEmits<{ switchProject: [projectId: string]; taskRequestHandled: []; baselineHandled: []; todoHandled: []; planChanged: [] }>()
const displayUserName = useUserDisplayName()

type Zoom = 'month' | 'week' | 'day'
type TimelineRow = {
  key: string
  name: string
  code?: string
  level: number
  stage?: ProjectPlanStage
  start?: string
  finish?: string
  actualFinish?: string
  baselineStart?: string
  baselineFinish?: string
  completion: number
  isMilestone?: boolean
  isLagging?: boolean
  isAtRisk?: boolean
  followingCount?: number
  plan?: ProjectPlan
  task?: ProjectPlanTask
  isStage?: boolean
  taskCount?: number
  projectId: string
}

const loading = ref(false)
const error = ref('')
let planLoadRevision = 0
let portfolioRevision = 0
onBeforeUnmount(() => { planLoadRevision++; portfolioRevision++ })
const primaryPlan = ref<ProjectPlan | null>(null)
const auxiliaryEditor = ref<ProjectPlan | null>(null)
const plan = computed(() => auxiliaryEditor.value ?? primaryPlan.value)
const inherited = ref(false)
const inheritedParentPlan = computed(() => !auxiliaryEditor.value && inherited.value)
function targetOf(owner: ProjectPlan) {
  return owner.auxiliary ? { projectId: owner.projectId, auxiliaryId: owner.id } : owner.projectId
}
function planKey(owner: ProjectPlan) {
  return owner.projectId + '/' + owner.id
}
const selectedProjectId = ref('')
const auxiliaryDialogOpen = ref(false)
const editingDetails = ref<ProjectPlan | null>(null)
const defaultPlanDays = 60
const auxiliaryForm = reactive({ projectId: '', name: '', owner: '', notes: '', mode: 'blank', templateId: '',
  startDate: '', totalDurationDays: defaultPlanDays })
const planRootId = computed(() => props.project.rootProjectId || props.project.parentProjectId || props.project.id)
const auxiliaryChoices = computed(() => {
  const rootId = planRootId.value
  const current = props.project
  const root = rootId === current.id ? current : projectsById.value.get(rootId)
  const children = props.projects.filter(p => p.parentProjectId === rootId && (!p.rootProjectId || p.rootProjectId === rootId))
  if (current.parentProjectId === rootId && !projectsById.value.has(current.id)) children.push(current)
  return (root ? [root, ...children] : children).filter(p =>
    (!current.organizationId || !p.organizationId || current.organizationId === p.organizationId)
    && (auxiliaryDialogOpen.value && p.id === editingDetails.value?.projectId
      ? canManageProject(p.id, 'update') : canManageProject(p.id, 'create')))
})
const auxiliaryTarget = computed(() => auxiliaryChoices.value.find(p => p.id === auxiliaryForm.projectId))
const useAuxiliaryTemplate = computed(() => auxiliaryDialogOpen.value && !editingDetails.value && auxiliaryForm.mode === 'template')
const otherProjectTemplates = shallowRef<ProjectPlanTemplate[]>([])
const auxiliaryTemplates = computed(() => (auxiliaryTarget.value?.id === props.project.id
  ? templates.value : otherProjectTemplates.value).filter(t => t.isActive))
const canSaveAuxiliary = computed(() => !!auxiliaryTarget.value && !!auxiliaryForm.name.trim() && !saving.value
  && (!editingDetails.value || canEditSchedule(editingDetails.value))
  && (!useAuxiliaryTemplate.value || (!!auxiliaryForm.startDate && auxiliaryForm.totalDurationDays >= 1
    && auxiliaryForm.totalDurationDays <= 3650 && auxiliaryTemplates.value.some(t => t.id === auxiliaryForm.templateId))))
function openAuxiliaryDialog(edit?: ProjectPlan) {
  editingDetails.value = edit ?? null
  auxiliaryDialogOpen.value = true
  const preferred = edit?.projectId || selectedProjectId.value || props.project.id
  const projectId = auxiliaryChoices.value.find(p => p.id === preferred)?.id ?? ''
  Object.assign(auxiliaryForm, { projectId, name: edit?.auxiliary?.name ?? '', owner: edit?.auxiliary?.owner ?? '',
    notes: edit?.auxiliary?.notes ?? '', mode: 'blank', templateId: '', startDate: isoDate(new Date()), totalDurationDays: defaultPlanDays })
}
function editAuxiliary(owner: ProjectPlan) {
  if (!owner.auxiliary || saving.value) return
  inlineEdit.value = null
  clearTimelineFilters()
  collapsedStages.value = new Set()
  auxiliaryEditor.value = owner
  selectedProjectId.value = owner.projectId
  masterPlanMode.value = true
}
function showOverview() {
  inlineEdit.value = null
  clearTimelineFilters()
  auxiliaryEditor.value = null
  masterPlanMode.value = false
  selectedProjectId.value = props.project.id
}
async function saveAuxiliaryDetails() {
  const { projectId, name, owner, notes, mode, templateId, startDate, totalDurationDays } = auxiliaryForm
  if (!auxiliaryDialogOpen.value || !canSaveAuxiliary.value) return
  const edit = editingDetails.value
  const revision = planLoadRevision
  saving.value = true
  try {
    const details = { name: name.trim(), owner: owner || null, notes: notes.trim() || null }
    const saved = edit ? await updateAuxiliaryPlan(edit, { projectId, ...details }, props.token)
      : await createAuxiliaryPlan(projectId, { ...details, rootProjectId: planRootId.value, copySchedule: mode === 'copy',
          ...(mode === 'template' ? { templateId, startDate, totalDurationDays } : {}) }, props.token)
    if (revision !== planLoadRevision) return
    auxiliaryDialogOpen.value = false
    showOverview()
    await refreshPlanPortfolio()
    if (revision !== planLoadRevision) return
    const inView = ganttProjects.value.some(row => row.plan?.id === saved.id)
    if (!inView) emit('switchProject', saved.projectId)
    else selectedProjectId.value = saved.projectId
    ElMessage.success(edit ? '副计划已更新' : '副计划草稿已创建')
  } catch (cause) {
    ElMessage.error(cause instanceof Error ? cause.message : '保存副计划失败，请重试。')
  } finally { saving.value = false }
}
const portfolio = ref<ProjectPlanPortfolio | null>(null)
const templates = ref<ProjectPlanTemplate[]>([])
const versions = ref<ProjectPlanVersion[]>([])
const zoom = ref<Zoom>('week')
const ganttShell = ref<HTMLElement | null>(null)
const infoHead = ref<HTMLElement | null>(null)
const infoColumnsCollapsed = ref(true)
const summaryOpen = ref(false)
const planToolbar = ref<HTMLElement | null>(null)
const toolbarPopup = ref<'filters' | 'actions' | null>(null)
function toggleToolbarPopup(name: 'filters' | 'actions') {
  toolbarPopup.value = toolbarPopup.value === name ? null : name
}
function closeToolbarPopup() {
  toolbarPopup.value = null
}
watch(toolbarPopup, (popup, _, cleanup) => {
  if (!popup) return
  function outside(event: Event) {
    const target = event.target
    if (!(target instanceof Element) || target.closest('.el-popper') || planToolbar.value?.contains(target)) return
    closeToolbarPopup()
  }
  // 表头列宽调整在 document 捕获阶段拦截按下事件，先收起浮层。
  window.addEventListener('pointerdown', outside, true)
  window.addEventListener('focusin', outside, true)
  window.addEventListener('resize', closeToolbarPopup)
  cleanup(() => {
    window.removeEventListener('pointerdown', outside, true)
    window.removeEventListener('focusin', outside, true)
    window.removeEventListener('resize', closeToolbarPopup)
  })
})
watch(planToolbar, closeToolbarPopup)
const fullscreen = ref(false)
const focusToday = ref(false)
const shellWidth = ref(1024)
const resizedInfoWidth = ref(0)
const ganttActionColumnWidth = 36
const auxiliaryNameColumnWidth = 200
const narrowInfo = computed(() => infoColumnsCollapsed.value && shellWidth.value < 830)
const infoLayout = computed(() => !infoColumnsCollapsed.value ? 'detail' : narrowInfo.value ? 'narrow' : 'default')
const defaultInfoWidth = computed(() => {
  // 各布局都为项目号、折叠箭头和风险标记留出相同的名称列宽度。
  if (portfolioMode.value && portfolio.value?.auxiliaryPlans?.length) {
    const otherColumns = narrowInfo.value ? 25 : infoColumnsCollapsed.value ? 160 : 558
    const width = auxiliaryNameColumnWidth + otherColumns
    return narrowInfo.value ? Math.min(width, Math.max(115, shellWidth.value - 150)) : width
  }
  if (narrowInfo.value) return Math.min(176, Math.max(115, Math.floor(shellWidth.value * 0.39)))
  return (infoColumnsCollapsed.value ? 294 : 708) + (showGanttTaskActions.value ? ganttActionColumnWidth : 0)
})
const infoWidth = computed(() => resizedInfoWidth.value || defaultInfoWidth.value)
const availableWidth = computed(() => Math.max(150, shellWidth.value - infoWidth.value))
const updateTimelineWidth = () => {
  const shell = ganttShell.value
  if (!shell) return
  if (shell.clientWidth) shellWidth.value = shell.clientWidth
  const head = infoHead.value
  resizedInfoWidth.value = head?.parentElement?.classList.contains('pdm-columns-resized') ? head.offsetWidth : 0
}
const resizeObserver = new ResizeObserver(updateTimelineWidth)
watch([ganttShell, infoHead], ([shell, head]) => {
  resizeObserver.disconnect()
  if (!shell) return
  updateTimelineWidth()
  resizeObserver.observe(shell)
  if (head) resizeObserver.observe(head)
}, { flush: 'post' })
function onToolbarAction(event: MouseEvent) {
  // 下拉菜单和复选框有自己的交互，保持操作面板打开。
  const button = event.target instanceof Element ? event.target.closest('button') : null
  if (button && !button.closest('.el-dropdown')) closeToolbarPopup()
}
function closeToolbarOnEscape(event: KeyboardEvent) {
  if (!toolbarPopup.value || event.defaultPrevented || event.isComposing || document.querySelector('.el-popper[aria-hidden="false"]')) return
  event.stopPropagation()
  planToolbar.value?.querySelector<HTMLButtonElement>('.pdm-plan-toolbar-toggle[aria-expanded="true"]')?.focus()
  closeToolbarPopup()
}
function onPlanEscape(event: KeyboardEvent) {
  if (event.key !== 'Escape' || !fullscreen.value || event.defaultPrevented || event.isComposing) return
  // 让正在编辑的单元格、弹窗、选择框和菜单先处理 Esc。
  if (document.querySelector('.el-overlay:not([style*="display: none"]), .el-popper[aria-hidden="false"]')) return
  if (inlineEdit.value) {
    if (!saving.value) inlineEdit.value = null
    return
  }
  fullscreen.value = false
}
watch(fullscreen, enabled => {
  if (enabled) window.addEventListener('keydown', onPlanEscape)
  else window.removeEventListener('keydown', onPlanEscape)
})
onBeforeUnmount(() => {
  resizeObserver.disconnect()
  window.removeEventListener('keydown', onPlanEscape)
})
function changeScale(value: Zoom, today = false) {
  zoom.value = value
  focusToday.value = today
  if (!today && ganttShell.value) ganttShell.value.scrollLeft = 0
  else centerToday()
}
function centerToday() {
  const shell = ganttShell.value
  if (focusToday.value && shell) {
    const offset = infoWidth.value > shellWidth.value - 130 ? infoWidth.value - shellWidth.value / 2 : -availableWidth.value / 2
    shell.scrollLeft = Math.max(0, todayLeft.value + offset)
  }
}
const showBaseline = ref(true)
const showNonWorkingDays = ref(false)
const holidayDialogOpen = ref(false)
type HolidayRange = Omit<ProjectPlanHoliday, 'date'> & { dates: [string, string] | null }
const holidayDraft = ref<HolidayRange[]>([])
const maxHolidayDays = 366
const holidayVersion = ref(0)
const holidayError = ref('')
const savingHolidays = ref(false)
const expanded = ref(new Set<string>())
const collapsedStages = ref(new Set<string>())
const timelineStageFilter = ref<string[]>([])
const timelineAssigneeFilter = ref<string[]>([])
const unassignedFilter = '__unassigned__'
const holidayCalendarDays = ref(new Map<string, { name: string; isOffDay: boolean }>())
void loadGlobalStatusContent().then(library => {
  holidayCalendarDays.value = new Map(library.holidayCalendars.flatMap(calendar => calendar.days.map(day => [day.date, { name: day.name, isOffDay: day.isOffDay }] as const)))
}).catch(() => {
  holidayCalendarDays.value = new Map()
})
const stageProgressDialogOpen = ref(false)
const resourceConflictsDialogOpen = ref(false)
const generateDialogOpen = ref(false)
const taskDialogOpen = ref(false)
type TaskDropPosition = 'before' | 'after'
let draggedTask: { id: string; planId: string; rowVersion: number; stage: ProjectPlanStage } | null = null
let taskDropMarker: { info: Element; timeline: Element; position: TaskDropPosition } | null = null
let taskDragFrame = 0
let pendingTaskTarget: { element: HTMLElement; clientY: number } | null = null
const taskSortPreview = shallowRef<{ planId: string; rowVersion: number; stage: ProjectPlanStage; order: Map<string, number> } | null>(null)
onBeforeUnmount(clearTaskSortDrag)
const reuseDialogOpen = ref(false)
const manageDialogOpen = ref(false)
const showAllChildPlans = ref(false)
const childBatchWorking = ref(false)
watch(manageDialogOpen, open => {
  childBatchWorking.value = false
  if (open) showAllChildPlans.value = false
})
const deleteDialogOpen = ref(false)
const deleteSelectionDialogOpen = ref(false)
const deleteTarget = ref<ProjectPlan | null>(null)
const deleteIndependentChildren = ref(false)
const masterPlanMode = ref(false)
const syncResultsDialogOpen = ref(false)
const versionsDialogOpen = ref(false)
const templatesDrawerOpen = ref(false)
const exportDialogOpen = ref(false)
const exportScope = ref<'root' | 'children'>('root')
const exportChildIds = ref<string[]>([])
const compareBaseKey = ref('')
const compareTargetKey = ref('current')
const selectedTask = ref<ProjectPlanTask | null>(null)
const saving = ref(false)
const stagesDialogOpen = ref(false)
const generateTargetProjectId = ref('')
const stagesDraft = ref<ProjectPlanStageDefinition[]>([])
const stageConfigurationPlan = ref<ProjectPlan | null>(null)
const viewingEffectiveSnapshot = ref(false)
const selectedPlanKey = ref('')
const selectedRow = computed(() => viewingEffectiveSnapshot.value ? undefined : timelineRows.value.find(row => row.plan && planKey(row.plan) === selectedPlanKey.value && row.task?.id === selectedTask.value?.id))
const selectedOwnerPlan = computed(() => selectedRow.value?.plan)
const canReportSelectedProgress = computed(() => !!selectedRow.value && canReportProgress(selectedRow.value))
const isEffective = (value?: ProjectPlan | null) => value?.approvalStatus === 'Approved'
const approvalLabel = (value?: ProjectPlan | null) => !value ? '未排程' : ({ Draft: '草稿', Pending: '草稿', Rejected: '已退回', Approved: '已生效' }[value.approvalStatus ?? 'Draft'])

const rootProject = computed(() => props.project.parentProjectId
  ? projectsById.value.get(planRootId.value) ?? props.project
  : props.project)
const childProjects = computed(() => props.projects.filter(item => item.parentProjectId === rootProject.value.id))
const isMasterWithChildren = computed(() => props.project.id === rootProject.value.id && childProjects.value.length > 0)
const portfolioMode = computed(() => !masterPlanMode.value && !auxiliaryEditor.value && (isMasterWithChildren.value
  || (!props.project.parentProjectId && !!primaryPlan.value)
  || portfolio.value?.auxiliaryPlans?.some(item => !props.project.parentProjectId || item.projectId === props.project.id) === true))
const sourceProjectOptions = computed(() => (portfolio.value?.projects ?? []).filter(item => !item.isRoot && item.hasPlan && canManageProject(item.projectId, 'reuse')))
const targetProjectOptions = computed(() => (portfolio.value?.projects ?? []).filter(item => !item.isRoot && item.projectId !== reuseForm.sourceProjectId))
const managedChildPlans = computed(() => (portfolio.value?.projects ?? []).filter(item => !item.isRoot))
const divergentChildPlans = computed(() => managedChildPlans.value.filter(
  (item): item is ProjectPlanPortfolioItem & { plan: ProjectPlan } => !!item.plan && !!item.scheduleDifferences?.length))
const ownsDisplayedPlan = computed(() => Boolean(plan.value && !inheritedParentPlan.value && (plan.value.auxiliary || plan.value.projectId === props.project.id)))
const canEditHolidays = computed(() => ownsDisplayedPlan.value && !!plan.value && canManageProject(plan.value.projectId, 'update'))
function openHolidays() {
  const ranges: HolidayRange[] = []
  for (const { date, name, isOffDay } of [...(plan.value?.holidayOverrides ?? [])].sort((left, right) => left.date.localeCompare(right.date))) {
    const previous = ranges.at(-1)
    if (previous?.dates && previous.name === name && previous.isOffDay === isOffDay && addDays(previous.dates[1], 1) === date)
      previous.dates[1] = date
    else ranges.push({ dates: [date, date], name, isOffDay })
  }
  holidayDraft.value = ranges
  holidayVersion.value = plan.value?.rowVersion ?? 0
  holidayError.value = ''
  holidayDialogOpen.value = true
}
async function saveHolidays() {
  if (!canEditHolidays.value || savingHolidays.value) return
  const owner = plan.value
  if (!owner) return
  const projectId = owner.projectId
  const days = new Map<string, ProjectPlanHoliday>()
  for (const { dates, name, isOffDay } of holidayDraft.value) {
    const [start, end] = dates ?? []
    if (!start || !end || start > end || start < '2000-01-01' || end > '2199-12-31' || !name.trim()) {
      holidayError.value = '请填写有效的日期区间和说明，日期须在2000至2199年内。'
      return
    }
    const count = dayDiff(start, end) + 1
    if (days.size + count > maxHolidayDays) {
      holidayError.value = `全部日期区间合计最多可设置${maxHolidayDays}天。`
      return
    }
    for (let offset = 0; offset < count; offset++) {
      const date = addDays(start, offset)
      if (days.has(date)) {
        holidayError.value = `日期区间在 ${date} 重叠，同一天只能设置一次。`
        return
      }
      days.set(date, { date, name: name.trim(), isOffDay })
    }
  }
  savingHolidays.value = true
  holidayError.value = ''
  try {
    await commitPlanUpdate(saveProjectPlanHolidays(targetOf(owner), [...days.values()], holidayVersion.value, props.token))
    if (plan.value?.projectId !== projectId) return
    showNonWorkingDays.value = true
    holidayDialogOpen.value = false
    ElMessage.success('项目假期已保存。')
  } catch (cause) {
    if (plan.value?.projectId === projectId) holidayError.value = cause instanceof Error ? cause.message : '保存假期失败，请重试。'
  } finally {
    savingHolidays.value = false
  }
}
const generateTargetProject = computed(() => props.projects.find(item => item.id === generateTargetProjectId.value))
const projectsById = computed(() => new Map(props.projects.map(project => [project.id, project])))
function canManageProject(projectId: string, action: PlanOperation) {
  const current = projectId === props.project.id
  const project = current ? props.project : projectsById.value.get(projectId)
  if (current && !projectWritable.value) return false
  const stage = current ? primaryPlan.value?.currentStage : portfolio.value?.projects.find(item => item.projectId === projectId)?.currentStage
  if (action !== 'stage' && (stage === 'Paused' || stage === 'Cancelled' || stage === 'Terminated')) return false
  return canPerformPlanOperation(project, action, current ? props.canEdit : undefined)
}
function canEditSchedule(owner?: ProjectPlan | null, action: PlanOperation = 'update') {
  const approvedDraft = isEffective(owner) && owner?.changeDraftSource && owner.changeRequest?.status === 'Approved'
    && owner.changeRequest.submittedBy.toLowerCase() === props.currentUsername.toLowerCase()
  return Boolean(owner && !(inheritedParentPlan.value && owner.id === plan.value?.id)
    && (!isEffective(owner) || approvedDraft) && canManageProject(owner.projectId, action))
}
watch([() => useAuxiliaryTemplate.value ? auxiliaryTarget.value?.id : undefined, () => props.token], async ([id, token], _, onCleanup) => {
  auxiliaryForm.templateId = ''
  otherProjectTemplates.value = []
  if (!id || id === props.project.id) return
  let active = true
  onCleanup(() => { active = false })
  try {
    const items = await listProjectPlanTemplates(token, false, id)
    if (active) otherProjectTemplates.value = items
  } catch {
    if (active) ElMessage.error('读取归属项目的计划模板失败，请重新选择项目。')
  }
})
watch([auxiliaryTemplates, useAuxiliaryTemplate, auxiliaryTarget], ([items]) => {
  if (!useAuxiliaryTemplate.value || items.some(t => t.id === auxiliaryForm.templateId)) return
  auxiliaryForm.templateId = items.find(t => !t.projectTypeCode || t.projectTypeCode === auxiliaryTarget.value?.projectTypeCode)?.id
    ?? items[0]?.id ?? ''
})
watch(auxiliaryTarget, target => {
  if (!target && auxiliaryDialogOpen.value) Object.assign(auxiliaryForm, { projectId: '', owner: '' })
})
const canManageTemplates = computed(() => props.canManageSystemTemplates || canManageProject(props.project.id, 'create'))
watch(canManageTemplates, allowed => { if (!allowed) templatesDrawerOpen.value = false })
const canGeneratePlan = computed(() => !auxiliaryEditor.value && canManageProject(props.project.id, 'create')
  && (plan.value ? ownsDisplayedPlan.value && canEditSchedule(plan.value) : !props.project.parentProjectId))
const canGenerateTarget = computed(() => generateTargetProjectId.value === props.project.id ? canGeneratePlan.value
  : !!plan.value && managedChildPlans.value.some(item => item.projectId === generateTargetProjectId.value && !item.plan && canManageProject(item.projectId, 'create')))
const canSubmitPlan = computed(() => ownsDisplayedPlan.value && !isEffective(plan.value)
  && !(plan.value?.followsParentPlan && plan.value.parentPlanId) && !!plan.value?.tasks.length && canManageProject(plan.value.projectId, 'submit'))
const showGanttTaskActions = computed(() => Boolean(!portfolioMode.value && plan.value && canEditSchedule(plan.value)))

const unapprovedPortfolioPlans = computed(() => portfolioMode.value && isMasterWithChildren.value
  ? (portfolio.value?.projects ?? []).filter(item => !item.isRoot && item.plan && !isEffective(item.plan))
  : [])
const deletablePortfolioPlans = computed(() => unapprovedPortfolioPlans.value.filter(item => canManageProject(item.projectId, 'delete')))
const toolbarDeleteTarget = computed(() => {
  if (ownsDisplayedPlan.value && canEditSchedule(plan.value, 'delete')) return plan.value
  return deletablePortfolioPlans.value.length === 1 ? deletablePortfolioPlans.value[0]?.plan ?? null : null
})
const canDeleteDisplayedPlan = computed(() => Boolean(toolbarDeleteTarget.value || deletablePortfolioPlans.value.length > 1))
const deleteDisabledReason = computed(() => {
  if (inheritedParentPlan.value || (props.project.parentProjectId && plan.value && plan.value.projectId !== props.project.id)) return '当前子项目没有独立计划，请在主项目处理'
  if (unapprovedPortfolioPlans.value.length && !deletablePortfolioPlans.value.length) return '当前账号没有删除这些未生效计划的权限'
  if (plan.value && ownsDisplayedPlan.value && !canManageProject(plan.value.projectId, 'delete')) return '当前账号没有删除该计划的权限'
  if (plan.value && ownsDisplayedPlan.value && isEffective(plan.value) && !canEditSchedule(plan.value, 'delete')) return '已生效的计划不可直接删除，请先申请并取得变更权限'
  if (!canDeleteDisplayedPlan.value) return '当前项目及其子项目没有可删除的未生效计划'
  return ''
})
const canEditSelectedPlan = computed(() => canEditSchedule(selectedOwnerPlan.value))
const canDeleteSelectedTask = computed(() => Boolean(selectedTask.value && canEditSelectedPlan.value
  && selectedTask.value.status === 'NotStarted'
  && !selectedTask.value.actualStart && !selectedTask.value.actualFinish && selectedTask.value.completionPercent === 0
  && (selectedOwnerPlan.value?.tasks.length ?? 0) > 1))

function editChildPlan(projectId: string) {
  manageDialogOpen.value = false
  emit('switchProject', projectId)
}

function previewChildBatch(input: BatchEditChildPlanDatesInput) {
  return previewChildPlanDates(rootProject.value.id, input, props.token)
}

async function saveChildBatch(input: BatchEditChildPlanDatesInput) {
  const rootId = rootProject.value.id
  const saved = await commitPlanUpdate(saveChildPlanDates(rootId, input, props.token))
  if (rootProject.value.id === rootId) manageDialogOpen.value = false
  ElMessage.success(`已保存 ${saved.length} 个子项目的排期`)
}

function openChildGenerate(item: ProjectPlanPortfolioItem) {
  if (!plan.value || !canManageProject(item.projectId, 'create') || item.plan) return
  manageDialogOpen.value = false
  openGenerate(null, item.projectId, plan.value)
}

const deleteTargetProject = computed(() => props.projects.find(item => item.id === deleteTarget.value?.projectId))
const pendingChildPlans = computed(() => !deleteTarget.value?.auxiliary && deleteTarget.value?.projectId === rootProject.value.id
  ? (portfolio.value?.projects ?? []).filter(item => !item.isRoot && item.plan && !isEffective(item.plan))
  : [])
function followsPlan(child: ProjectPlan | undefined, parent: ProjectPlan | null | undefined) {
  return Boolean(parent && child?.followsParentPlan && child.parentPlanId === parent.id && (!isEffective(child) || child.parentBaselineVersion != null))
}
const followerChildPlans = computed(() => pendingChildPlans.value.filter(item => followsPlan(item.plan, deleteTarget.value)))
const independentChildPlans = computed(() => pendingChildPlans.value.filter(item => !followerChildPlans.value.includes(item)))

const hasProtectedFollower = computed(() => followerChildPlans.value.some(item => !canManageProject(item.projectId, 'delete')))
const hasProtectedIndependent = computed(() => independentChildPlans.value.some(item => !canManageProject(item.projectId, 'delete')))
const canConfirmDelete = computed(() => canEditSchedule(deleteTarget.value, 'delete') && !hasProtectedFollower.value
  && !(deleteIndependentChildren.value && hasProtectedIndependent.value))

async function openDelete(target: ProjectPlan) {
  if (!canManageProject(target.projectId, 'delete') || (isEffective(target) && !canEditSchedule(target, 'delete'))) return
  try {
    saving.value = true
    const latest = await readProjectPlan(targetOf(target), props.token)
    if (!latest) {
      await load()
      ElMessage.error('计划数据已更新，请重新确认后操作。')
      return
    }
    if (latest.projectId !== target.projectId || !canManageProject(latest.projectId, 'delete')) return
    if (isEffective(latest) && !canEditSchedule(latest, 'delete')) {
      await load()
      ElMessage.error('计划已生效，请先申请并取得变更权限')
      return
    }
    deleteSelectionDialogOpen.value = false
    deleteTarget.value = latest
    deleteIndependentChildren.value = false
    deleteDialogOpen.value = true
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '读取最新计划失败')
  } finally {
    saving.value = false
  }
}

function openToolbarDelete() {
  if (toolbarDeleteTarget.value) {
    openDelete(toolbarDeleteTarget.value)
    return
  }
  if (deletablePortfolioPlans.value.length > 1) deleteSelectionDialogOpen.value = true
}

async function confirmDelete() {
  const target = deleteTarget.value
  if (!target || !canConfirmDelete.value || saving.value) return
  try {
    saving.value = true
    await deleteProjectPlan(targetOf(target), target.rowVersion, deleteIndependentChildren.value, props.token)
    deleteDialogOpen.value = false
    manageDialogOpen.value = false
    deleteTarget.value = null
    if (target.auxiliary) showOverview()
    await load()
    ElMessage.success(target.auxiliary ? '副计划已删除' : isEffective(target) ? '现行计划和变更草稿已删除，可重新生成计划' : '未生效计划已删除，可重新生成计划')
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '计划删除失败')
  } finally {
    saving.value = false
  }
}

const generateForm = reactive({ templateId: '', startDate: isoDate(new Date()), totalDurationDays: defaultPlanDays, replaceExisting: false, changeReason: '' })
const generationTemplate = computed(() => templates.value.find(item => item.id === generateForm.templateId))
const deliveryStageDurationPreview = computed(() => {
  const deliveryStages = (generationTemplate.value?.stages ?? []).filter(stage => stage.participatesInDelivery === true)
  if (!deliveryStages.length || !hasStageAllocation(generationTemplate.value?.stages) || generateForm.totalDurationDays < 1) return []
  let cumulative = 0
  let allocated = 0
  return deliveryStages.map(stage => {
    cumulative += stage.durationRatio ?? 0
    const boundary = Math.round(generateForm.totalDurationDays * cumulative)
    const durationDays = boundary - allocated
    allocated = boundary
    return { code: stage.code, name: stage.name, durationDays }
  })
})
const independentSchedules = ref<Array<{ stage: string; name: string; durationDays: number; deferred: boolean }>>([])
const postDeliveryStartOverride = ref('')
const earliestPostDeliveryStart = computed(() => generateForm.startDate && generateForm.totalDurationDays > 0 ? addDays(generateForm.startDate, generateForm.totalDurationDays) : '')
const scheduledPostDeliveryStages = computed(() => {
  let nextStart = postDeliveryStartOverride.value || earliestPostDeliveryStart.value
  return independentSchedules.value.map(stage => {
    const startDate = nextStart
    nextStart = nextStart && stage.durationDays > 0 ? addDays(nextStart, stage.durationDays) : ''
    return { ...stage, startDate }
  })
})
const allPostDeliveryDeferred = computed(() => independentSchedules.value.length > 0 && independentSchedules.value.every(stage => stage.deferred))
const somePostDeliveryDeferred = computed(() => independentSchedules.value.some(stage => stage.deferred))
function deferOffsitePlan(deferred: boolean) {
  independentSchedules.value.forEach(stage => { stage.deferred = deferred })
}
const postDeliveryDateError = computed(() => scheduledPostDeliveryStages.value.some(stage => !stage.deferred && (!stage.startDate || stage.durationDays < 1))
  ? '请填写交付后阶段的开始日期和工期。'
  : scheduledPostDeliveryStages.value[0] && !scheduledPostDeliveryStages.value[0].deferred && scheduledPostDeliveryStages.value[0].startDate < earliestPostDeliveryStart.value
    ? '客户端调试等交付后阶段不能早于交付完成次日。' : '')
function deferPostDeliveryStage(index: number, deferred: boolean) {
  independentSchedules.value.forEach((stage, position) => {
    if (deferred ? position >= index : position <= index) stage.deferred = deferred
  })
}
watch([generationTemplate, () => generateDialogOpen.value], () => {
  if (!generateDialogOpen.value) return
  postDeliveryStartOverride.value = ''
  independentSchedules.value = (generationTemplate.value?.stages ?? []).filter(stage => stage.participatesInDelivery === false).map(stage => ({
    stage: stage.code, name: stage.name, durationDays: stage.independentDurationDays || 15, deferred: !generateForm.replaceExisting,
  }))
})
const taskForm = reactive({
  name: '', stage: 'Design' as ProjectPlanStage, assignee: '', plannedStart: '', plannedFinish: '',
  completionPercent: 0, actualStart: '', actualFinish: '', weight: 1, isRequired: true,
})
const reuseForm = reactive({ sourceProjectId: '', targetProjectIds: [] as string[], replaceExisting: false, changeReason: '' })

const stageOptions: Array<{ value: ProjectPlanStage; label: string }> = [
  { value: 'Design', label: '设计' },
  { value: 'MaterialPreparation', label: '备料' },
  { value: 'Assembly', label: '装配' },
  { value: 'Commissioning', label: '调试' },
  { value: 'ClientCommissioning', label: '客户端调试' },
  { value: 'AcceptanceProgress', label: '验收推进' },
  { value: 'FinalAcceptance', label: '终验收' },
  { value: 'Paused', label: '暂停' },
  { value: 'Cancelled', label: '取消' },
  { value: 'Terminated', label: '终止' },
]
const defaultStages = stageOptions.slice(0, 7).map(item => ({ code: item.value, name: item.label }))
const taskDateRange = computed<[string, string] | null>({
  get: (): [string, string] | null => taskForm.plannedStart && taskForm.plannedFinish ? [taskForm.plannedStart, taskForm.plannedFinish] : null,
  set: (value: [string, string] | null) => { taskForm.plannedStart = value?.[0] ?? ''; taskForm.plannedFinish = value?.[1] ?? '' },
})
const completionMarks = Object.fromEntries(Array.from({ length: 11 }, (_, index) => [index * 10, `${index * 10}%`]))
function futureActualDate(date: Date) {
  const today = new Date()
  today.setHours(23, 59, 59, 999)
  return date.getTime() > today.getTime()
}
function invalidActualDates(start: string, finish: string) {
  return [start, finish].some(value => value && futureActualDate(new Date(`${value}T00:00:00`)))
}
const inlineEdit = ref<{ row: TimelineRow; field: 'assignee' | 'dates' | 'duration' | 'actualFinish'; assignee: string; dates: [string, string]; duration: number; actualStart: string; actualFinish: string } | null>(null)
const assignmentProjectId = computed(() => auxiliaryDialogOpen.value ? auxiliaryTarget.value?.id : taskDialogOpen.value && canEditSelectedPlan.value
  ? selectedOwnerPlan.value?.projectId : inlineEdit.value?.field === 'assignee' ? inlineEdit.value.row.plan?.projectId : undefined)
const eligibleAssignees = shallowRef<Array<{ username: string; displayName: string }>>([])
const assigneesLoading = ref(false)
watch([assignmentProjectId, () => props.token], async ([projectId, token], _, onCleanup) => {
  eligibleAssignees.value = []
  assigneesLoading.value = false
  if (!projectId) return
  const request = new AbortController()
  onCleanup(() => request.abort())
  assigneesLoading.value = true
  try {
    const people = await readProjectPlanAssignees(projectId, token, request.signal, auxiliaryDialogOpen.value && projectId !== editingDetails.value?.projectId)
    if (!request.signal.aborted) eligibleAssignees.value = people.sort((left, right) => left.displayName.localeCompare(right.displayName, 'zh-CN'))
  } catch {
    if (!request.signal.aborted) ElMessage.error('读取该项目的可分配责任人失败，请重新打开任务后重试。')
  } finally {
    if (!request.signal.aborted) assigneesLoading.value = false
  }
})
function assigneeOptions(current: string) {
  const candidates = eligibleAssignees.value.map(person => ({ ...person, disabled: false }))
  if (current && !candidates.some(person => person.username.toLowerCase() === current.toLowerCase())) {
    candidates.unshift({ username: current, displayName: displayUserName(current), disabled: true })
  }
  return candidates
}
function rowDuration(row: TimelineRow) {
  return row.isMilestone ? 0 : row.start && row.finish ? dayDiff(row.start, row.finish) + 1 : null
}

function canReportProgress(row: TimelineRow) {
  return Boolean((!inheritedParentPlan.value || row.plan?.auxiliary) && row.task && isEffective(row.plan) && row.plan?.projectId === row.projectId
    && canManageProject(row.projectId, 'progress'))
}

function beginInlineEdit(row: TimelineRow, field: 'assignee' | 'dates' | 'duration' | 'actualFinish') {
  if (!row.task || saving.value || (field === 'actualFinish' ? !canReportProgress(row) : !canEditSchedule(row.plan))) return
  if (field === 'duration' && row.isMilestone) return
  inlineEdit.value = { row, field, assignee: row.task.assignee ?? '', dates: [row.task.plannedStart, row.task.plannedFinish], duration: rowDuration(row) ?? 1, actualStart: row.task.actualStart ?? '', actualFinish: row.task.actualFinish ?? '' }
}

/** 完成日期还没填时，一键按“今天”记录并标记 100% 完成。 */
async function completeTaskToday(row: TimelineRow) {
  const owner = row.plan
  const task = row.task
  if (!owner || !task || saving.value || !canReportProgress(row)) return
  const today = todayDate.value
  saving.value = true
  try {
    if (!owner.auxiliary && task.stage === 'FinalAcceptance' && task.completionPercent < 100 && !await checkMaterials(owner.projectId, props.token)) return
      await updateProjectPlanTaskProgress(owner, task.id, {
      completionPercent: 100, actualStart: task.actualStart || today, actualFinish: today, expectedRowVersion: owner.rowVersion,
    }, props.token)
    inlineEdit.value = null
    ElMessage.success(`已完成：完成日期记录为 ${today}，任务标记为100%完成`)
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '完成日期保存失败')
  } finally { saving.value = false }
}

async function saveInlineEdit() {
  const edit = inlineEdit.value
  const owner = edit?.row.plan
  const task = edit?.row.task
  if (!edit || !owner || !task) return
  if (edit.field === 'actualFinish') {
    if (!canReportProgress(edit.row)) return
    if (invalidActualDates(edit.actualStart, edit.actualFinish)) return ElMessage.warning('实际开始和实际完成不能晚于今天')
    if (!edit.actualFinish || (edit.actualStart && edit.actualFinish < edit.actualStart)) return ElMessage.warning('实际完成日期不能早于实际开始日期')
    saving.value = true
    try {
      if (!owner.auxiliary && task.stage === 'FinalAcceptance' && task.completionPercent < 100 && !await checkMaterials(owner.projectId, props.token)) return
      await updateProjectPlanTaskProgress(owner, task.id, {
        completionPercent: 100, actualStart: edit.actualStart || edit.actualFinish,
        actualFinish: edit.actualFinish, expectedRowVersion: owner.rowVersion,
      }, props.token)
      inlineEdit.value = null
      ElMessage.success('完成日期已保存，任务已标记为100%完成')
    } catch (reason) {
      ElMessage.error(reason instanceof Error ? reason.message : '完成日期保存失败')
    } finally { saving.value = false }
    return
  }
  if (!canEditSchedule(owner)) return
  if (edit.field === 'duration') {
    if (task.isMilestone || !Number.isInteger(edit.duration) || edit.duration < 1 || edit.duration > 3650) return ElMessage.warning('工期须为1至3650个自然日')
    edit.dates = [task.plannedStart, addDays(task.plannedStart, edit.duration - 1)]
  }
  if (!edit.dates?.[0] || !edit.dates?.[1] || edit.dates[1] < edit.dates[0]) return ElMessage.warning('请选择有效的计划日期区间')
  const changed = edit.field === 'assignee' ? (task.assignee ?? '') !== edit.assignee : task.plannedStart !== edit.dates[0] || task.plannedFinish !== edit.dates[1]
  if (!changed) { inlineEdit.value = null; return }
  saving.value = true
  try {
    const reason = { value: edit.field === 'duration' ? `调整“${task.name}”工期为${edit.duration}天；结束日期${task.plannedFinish} → ${edit.dates[1]}` : isEffective(owner) ? '保存计划安排' : '' }
    const tasks = owner.tasks.map(item => item.id !== task.id ? item : { ...item, ...(edit.field === 'assignee' ? { assignee: edit.assignee || undefined } : { plannedStart: edit.dates[0], plannedFinish: edit.dates[1] }) })
    await saveProjectPlan(owner, { tasks, changeReason: reason.value, expectedRowVersion: owner.rowVersion }, props.token)
    inlineEdit.value = null
    ElMessage.success('计划已保存')
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '计划保存失败')
  } finally { saving.value = false }
}
const hasEffectivePlans = computed(() => portfolioMode.value ? portfolio.value?.projects.some(item => isEffective(item.plan)) : isEffective(plan.value))
const rootPortfolioItem = computed(() => portfolio.value?.projects.find(item => item.isRoot))
// 只合并甘特图中的跟随项。编辑、导出和同步仍使用完整的授权项目列表。
const primaryRows = computed(() => {
  const projects = portfolio.value?.projects ?? []
  const master = rootPortfolioItem.value?.plan
  if (props.project.parentProjectId) {
    const own = projects.find(p => p.projectId === props.project.id)
    if (own?.plan) return [own]
    return master && rootPortfolioItem.value ? [rootPortfolioItem.value] : []
  }
  if (!isMasterWithChildren.value && primaryPlan.value) {
    const owner = primaryPlan.value
    const effective = owner.changeDraftSource ?? owner
    return [{ ...rootPortfolioItem.value, projectId: props.project.id, projectCode: props.project.code,
      projectName: props.project.name, isRoot: true, hasPlan: true, plan: owner,
      currentStage: effective.currentStage, completionPercent: isEffective(owner) ? planProgress(effective.tasks, effective.stages) : 0,
      plannedStart: owner.plannedStart, plannedFinish: owner.plannedFinish, forecastFinish: owner.forecastFinish,
      isLagging: rootPortfolioItem.value?.isLagging ?? false, isAtRisk: rootPortfolioItem.value?.isAtRisk ?? false }]
  }
  if (!master) return projects
  return projects.filter(item => {
    if (item.isRoot) return true
    const child = item.plan
    if (!child) return item.hasPlan
    if (!followsPlan(child, master)) return true
    // 主计划更新时可能因权限或实际记录跳过同步，保留排期已不同的旧副本。
    if (child.parentPlanRowVersion === master.rowVersion) return false
    return child.tasks.length !== master.tasks.length || child.tasks.some((task, index) => {
      const source = master.tasks[index]
      return !source || task.stage !== source.stage || task.plannedStart !== source.plannedStart || task.plannedFinish !== source.plannedFinish
    })
  })
})
const followingCount = computed(() => !isMasterWithChildren.value ? 0 : (portfolio.value?.projects.length ?? 0) - primaryRows.value.length)
const ganttProjects = computed(() => {
  const rows = primaryRows.value
  const ids = new Set(rows.map(p => p.projectId))
  const grouped = new Map<string, ProjectPlanPortfolioItem[]>()
  for (const item of portfolio.value?.auxiliaryPlans ?? []) {
    if (props.project.parentProjectId && item.projectId !== props.project.id) continue
    const groupId = ids.has(item.projectId) ? item.projectId : rootProject.value.id
    const group = grouped.get(groupId) ?? []
    group.push(item)
    grouped.set(groupId, group)
  }
  const result: ProjectPlanPortfolioItem[] = []
  for (const row of rows) {
    result.push(row, ...(grouped.get(row.projectId) ?? []))
    grouped.delete(row.projectId)
  }
  for (const group of grouped.values()) result.push(...group)
  return result
})
const displayedPlans = computed(() => portfolioMode.value ? ganttProjects.value.flatMap(item => item.plan ? [item.plan] : []) : plan.value ? [plan.value] : [])
const hasVisibleBaseline = computed(() => displayedPlans.value.some(item => item.baselineVersion > 0))
const rootExportPlan = computed(() => rootPortfolioItem.value?.plan ?? (primaryPlan.value?.projectId === rootProject.value.id ? primaryPlan.value : null))
function planExportItem(project: ProjectSummary, owner: ProjectPlan, inherited = false): ProjectPlanExportItem {
  return {
    projectCode: project.code,
    projectName: project.name,
    plan: owner,
    inherited,
    assigneeDisplayNames: Object.fromEntries(owner.tasks.flatMap(task => task.assignee ? [[task.assignee, displayUserName(task.assignee)]] : [])),
    metadata: {
      companyName: props.companyName || project.organizationName,
      customerName: project.customerName,
      projectType: project.projectTypeCode,
      deviceModel: project.deviceModel,
      serialNumbers: project.serialNumbers,
      executionUnitName: project.executionUnitName,
      projectManager: displayUserName(project.primaryProjectManager),
      designLead: displayUserName(project.designLead ?? project.designLeads?.[0]),
      engineers: project.designers.map(username => displayUserName(username)),
    },
  }
}
const childExportOptions = computed<ProjectPlanExportItem[]>(() => (portfolio.value?.projects ?? []).filter(item => !item.isRoot).flatMap(item => {
  const owner = item.plan ?? rootExportPlan.value
  const project = props.projects.find(projectItem => projectItem.id === item.projectId)
  return owner && project ? [planExportItem(project, owner, !item.plan)] : []
}))
const selectedExportItems = computed<ProjectPlanExportItem[]>(() => {
  if (exportScope.value === 'root') return rootExportPlan.value ? [planExportItem(rootProject.value, rootExportPlan.value)] : []
  const selected = new Set(exportChildIds.value)
  return childExportOptions.value.filter(item => selected.has(item.projectCode))
})

function openExportDialog() {
  exportScope.value = rootExportPlan.value ? 'root' : 'children'
  exportChildIds.value = []
  exportDialogOpen.value = true
}

async function exportPlans(format: 'excel' | 'pdf') {
  if (!selectedExportItems.value.length) return ElMessage.warning(exportScope.value === 'root' ? '主项目尚未建立可导出的计划' : '请至少选择一个子项目')
  const items = [...selectedExportItems.value], rootCode = rootProject.value.code
  const popup = format === 'pdf' ? window.open('', '_blank') : null
  try {
    if (format === 'pdf' && !popup) throw new Error('浏览器已拦截打印窗口，请允许弹出窗口后重试。')
    const exported = await Promise.all(items.map(async item => ({...item,metadata:{...item.metadata,exportHeader:await getProjectExportMetadata(props.projects.find(project=>project.code===item.projectCode)!.id,props.token)}})))
    if (format === 'excel') exportProjectPlansExcel(rootCode, exported)
    else exportProjectPlansPdf(rootCode, exported, popup!)
    exportDialogOpen.value = false
    ElMessage.success(format === 'excel' ? '项目计划 Excel 已导出' : '已打开 PDF 打印页，请选择“另存为 PDF”')
  } catch (reason) {
    popup?.close()
    ElMessage.error(reason instanceof Error ? reason.message : '项目计划导出失败')
  }
}

function planStageGroups(owner: ProjectPlan) {
  const definitions: ProjectPlanStageDefinition[] = [...(owner.stages ?? defaultStages)]
  for (const task of owner.tasks) {
    if (!definitions.some(stage => stage.code === task.stage)) definitions.push({ code: task.stage, name: stageLabel(task.stage, owner) })
  }
  return definitions.map(stage => {
    const tasks = owner.tasks.filter(task => task.stage === stage.code).sort((left, right) => left.sortOrder - right.sortOrder)
    const progress = !isEffective(owner) ? 0 : hasStageAllocation(owner.stages) ? Math.round(stageProgress(tasks)) : planProgress(tasks)
    return { ...stage, tasks, progress }
  }).filter(stage => stage.tasks.length > 0 || (canEditSchedule(owner) && (!!owner.auxiliary || stage.participatesInDelivery === false && !stage.independentDurationDays || stage.code.startsWith('extra-'))))
}

type StageWindow = { stage: ProjectPlanStage; startDate: string; durationDays: number }

function stageMinimumDays(owner: ProjectPlan, stage: ProjectPlanStage) {
  const tasks = owner.tasks.filter(task => task.stage === stage)
  const byId = new Map(tasks.map(task => [task.id, task]))
  const depths = new Map<string, number>()
  const visiting = new Set<string>()
  const depth = (task: ProjectPlanTask): number => {
    if (depths.has(task.id)) return depths.get(task.id)!
    if (visiting.has(task.id)) return 1
    visiting.add(task.id)
    const predecessors = task.predecessorTaskIds.flatMap(id => byId.get(id) ? [byId.get(id)!] : [])
    const value = 1 + (predecessors.length ? Math.max(...predecessors.map(depth)) : 0)
    visiting.delete(task.id)
    depths.set(task.id, value)
    return value
  }
  return Math.max(1, ...tasks.map(depth))
}

function stageWindows(owner: ProjectPlan): StageWindow[] {
  const groups = planStageGroups(owner).filter(stage => stage.tasks.length > 0)
  return groups.map(stage => {
    const startDate = stage.tasks.map(task => task.plannedStart).sort()[0]!
    const finishDate = stage.tasks.map(task => task.plannedFinish).sort().slice(-1)[0]!
    return { stage: stage.code, startDate, durationDays: dayDiff(startDate, finishDate) + 1 }
  })
}

function redistributeTasksToStageWindows(owner: ProjectPlan, windows: StageWindow[]) {
  const windowByStage = new Map(windows.map(window => [window.stage, window]))
  const proposed = new Map<string, ProjectPlanTask>()
  for (const group of planStageGroups(owner)) {
    const window = windowByStage.get(group.code)
    if (!window) continue
    const stageStart = group.tasks.map(task => task.plannedStart).sort()[0]!
    const stageFinish = group.tasks.map(task => task.plannedFinish).sort().slice(-1)[0]!
    const oldSpan = dayDiff(stageStart, stageFinish) + 1
    const newSpan = window.durationDays
    for (const task of group.tasks) {
      if (group.tasks.length === 1 && !task.isMilestone) {
        proposed.set(task.id, { ...task, plannedStart: window.startDate, plannedFinish: addDays(window.startDate, newSpan - 1), durationDays: newSpan })
        continue
      }
      const mapOffset = (date: string) => oldSpan <= 1 ? 0 : Math.round(dayDiff(stageStart, date) * (newSpan - 1) / (oldSpan - 1))
      const plannedStart = addDays(window.startDate, mapOffset(task.plannedStart))
      const plannedFinish = task.isMilestone ? plannedStart : addDays(window.startDate, mapOffset(task.plannedFinish))
      proposed.set(task.id, { ...task, plannedStart, plannedFinish: plannedFinish < plannedStart ? plannedStart : plannedFinish,
        durationDays: task.isMilestone ? 0 : dayDiff(plannedStart, plannedFinish < plannedStart ? plannedStart : plannedFinish) + 1 })
    }
  }
  const byId = new Map(owner.tasks.map(task => [task.id, task]))
  const resolved = new Map<string, ProjectPlanTask>()
  const visiting = new Set<string>()
  const resolve = (task: ProjectPlanTask): ProjectPlanTask => {
    if (resolved.has(task.id)) return resolved.get(task.id)!
    if (visiting.has(task.id)) throw new Error('计划任务存在循环前置依赖')
    visiting.add(task.id)
    const predecessors = task.predecessorTaskIds.flatMap(id => byId.get(id) ? [resolve(byId.get(id)!)] : [])
    const mapped = proposed.get(task.id) ?? task
    const earliestStart = predecessors.length ? predecessors.map(item => addDays(item.plannedFinish, 1)).sort().slice(-1)[0]! : mapped.plannedStart
    const plannedStart = mapped.plannedStart < earliestStart ? earliestStart : mapped.plannedStart
    const durationDays = mapped.isMilestone ? 0 : dayDiff(mapped.plannedStart, mapped.plannedFinish) + 1
    const plannedFinish = mapped.isMilestone ? plannedStart
      : mapped.plannedStart < earliestStart ? addDays(plannedStart, durationDays - 1) : mapped.plannedFinish
    const result = { ...mapped, plannedStart, plannedFinish, durationDays: mapped.isMilestone ? 0 : dayDiff(plannedStart, plannedFinish) + 1 }
    visiting.delete(task.id)
    resolved.set(task.id, result)
    return result
  }
  return owner.tasks.map(resolve)
}

function stageRows(owner: ProjectPlan, level: number): TimelineRow[] {
  return planStageGroups(owner).flatMap(stage => {
    const key = `stage-${planKey(owner)}-${stage.code}`
    const rows: TimelineRow[] = [{
      key, name: stage.name, level, stage: stage.code, isStage: true, taskCount: stage.tasks.length,
      projectId: owner.projectId, plan: owner, completion: stage.progress,
      start: stage.tasks.map(task => task.plannedStart).sort()[0] ?? owner.plannedStart,
      finish: stage.tasks.map(task => task.plannedFinish).sort().slice(-1)[0] ?? owner.plannedFinish,
      actualFinish: stage.tasks.every(task => task.completionPercent === 100 && task.actualFinish)
        ? stage.tasks.map(task => task.actualFinish!).sort().slice(-1)[0] : undefined,
      baselineStart: stage.tasks.flatMap(task => task.baselineStart ? [task.baselineStart] : []).sort()[0],
      baselineFinish: stage.tasks.flatMap(task => task.baselineFinish ? [task.baselineFinish] : []).sort().slice(-1)[0],
    }]
    if (!collapsedStages.value.has(key)) {
      const preview = taskSortPreview.value
      const tasks = preview?.planId === owner.id && preview.rowVersion === owner.rowVersion && preview.stage === stage.code
        ? [...stage.tasks].sort((left, right) => (preview.order.get(left.id) ?? 0) - (preview.order.get(right.id) ?? 0))
        : stage.tasks
      rows.push(...tasks.map(task => taskRow(task, owner, owner.projectId, level + 1)))
    }
    return rows
  })
}
const stageProgressGroups = computed(() => displayedPlans.value.map(owner => {
  const project = props.projects.find(item => item.id === owner.projectId) ?? props.project
  return { projectId: planKey(owner), auxiliary: owner.auxiliary, label: `${project.code} · ${owner.auxiliary?.name ?? project.name}`, stages: planStageGroups(owner) }
}))
const summaryGroups = computed(() => stageProgressGroups.value.filter(group => auxiliaryEditor.value || !group.auxiliary))
const stageCount = computed(() => summaryGroups.value.reduce((total, group) => total + group.stages.length, 0))
const completedStageCount = computed(() => summaryGroups.value.reduce((total, group) => total + group.stages.filter(stage => stage.progress === 100 && stage.tasks.every(task => !task.isRequired || task.completionPercent === 100)).length, 0))
const stageKeys = computed(() => stageProgressGroups.value.flatMap(group => group.stages.map(stage => `stage-${group.projectId}-${stage.code}`)))
const allStagesCollapsed = computed(() => portfolioMode.value
  ? stageKeys.value.length > 0 && !displayedPlans.value.some(owner => expanded.value.has(planKey(owner)))
  : stageKeys.value.length > 0 && stageKeys.value.every(key => collapsedStages.value.has(key)))
function toggleStage(key: string) {
  const next = new Set(collapsedStages.value)
  next.has(key) ? next.delete(key) : next.add(key)
  collapsedStages.value = next
}
function toggleAllStages() {
  if (portfolioMode.value) {
    const expanding = allStagesCollapsed.value
    expanded.value = expanding ? new Set(displayedPlans.value.map(planKey)) : new Set()
    collapsedStages.value = expanding ? new Set() : new Set(stageKeys.value)
    return
  }
  collapsedStages.value = allStagesCollapsed.value ? new Set() : new Set(stageKeys.value)
}

const timelineRows = computed<TimelineRow[]>(() => {
  if (!portfolioMode.value) return plan.value ? stageRows(plan.value, 0) : []
  if (!displayedPlans.value.length) return []
  const rows: TimelineRow[] = []
  for (const item of ganttProjects.value) {
    rows.push({
      key: 'project-' + (item.plan ? planKey(item.plan) : item.projectId), name: item.plan?.auxiliary?.name ?? item.projectName,
      code: item.plan?.auxiliary ? '副计划 · ' + item.projectCode : item.projectCode, level: item.plan?.auxiliary ? 1 : 0,
      stage: item.currentStage, start: item.plannedStart, finish: item.plannedFinish,
      completion: item.completionPercent, isLagging: item.isLagging, isAtRisk: item.isAtRisk,
      followingCount: item.isRoot ? followingCount.value : 0, plan: item.plan, projectId: item.projectId,
    })
    if (item.plan && expanded.value.has(planKey(item.plan))) rows.push(...stageRows(item.plan, item.plan.auxiliary ? 2 : 1))
  }
  return rows
})

const planTaskEntries = computed(() => displayedPlans.value.flatMap(owner => owner.tasks.map(task => ({ owner, task }))))
const timelineStageOptions = computed(() => [...new Set(stageProgressGroups.value.flatMap(group => group.stages.map(stage => stage.name)))])
const timelineAssigneeOptions = computed(() => [...new Set(planTaskEntries.value.map(({ task }) => task.assignee?.trim() || ''))]
  .map(username => ({ value: username || unassignedFilter, label: displayUserName(username, '待分配') }))
  .sort((left, right) => left.label.localeCompare(right.label, 'zh-CN')))
const hasTimelineFilters = computed(() => timelineStageFilter.value.length > 0 || timelineAssigneeFilter.value.length > 0)
const matchingPlanTasks = computed(() => planTaskEntries.value.filter(({ owner, task }) =>
  (!timelineStageFilter.value.length || timelineStageFilter.value.includes(stageLabel(task.stage, owner)))
  && (!timelineAssigneeFilter.value.length || timelineAssigneeFilter.value.some(username =>
    username.toLowerCase() === (task.assignee?.trim().toLowerCase() || unassignedFilter)))))
const visibleTimelineRows = computed(() => {
  if (!hasTimelineFilters.value) return timelineRows.value
  const tasks = new Set(matchingPlanTasks.value.map(({ owner, task }) => `${planKey(owner)}:${task.id}`))
  const stages = new Set(matchingPlanTasks.value.map(({ owner, task }) => `stage-${planKey(owner)}-${task.stage}`))
  const projects = new Set(matchingPlanTasks.value.map(({ owner }) => planKey(owner)))
  return timelineRows.value.filter(row => row.task ? tasks.has(`${row.plan && planKey(row.plan)}:${row.task.id}`)
    : row.isStage ? stages.has(row.key) : !!row.plan && projects.has(planKey(row.plan)))
})
function clearTimelineFilters() {
  timelineStageFilter.value = []
  timelineAssigneeFilter.value = []
}
watch([timelineStageFilter, timelineAssigneeFilter], () => {
  if (!hasTimelineFilters.value) return
  expanded.value = new Set(displayedPlans.value.map(planKey))
  collapsedStages.value = new Set()
})

const todayDate = ref(isoDate(new Date()))
// 折叠、筛选和拖动预览都不应改变排期的日期坐标。
const planRange = computed(() => {
  let first = ''
  let last = ''
  function include(value?: string) {
    if (!value) return
    if (!first || value < first) first = value
    if (!last || value > last) last = value
  }
  if (portfolioMode.value) for (const item of ganttProjects.value) {
    include(item.plannedStart)
    include(item.plannedFinish)
  }
  for (const owner of displayedPlans.value) for (const task of owner.tasks) {
    include(task.plannedStart)
    include(task.plannedFinish)
    include(task.baselineStart)
    include(task.baselineFinish)
  }
  return { first, last }
})
const timelineBounds = computed(() => {
  const { first, last } = planRange.value
  let start = first ? addDays(first, -2) : addDays(todayDate.value, -7)
  let end = last ? addDays(last, 2) : addDays(todayDate.value, 28)
  if (focusToday.value) {
    const left = addDays(todayDate.value, -14)
    const right = addDays(todayDate.value, 14)
    if (start > left) start = left
    if (end < right) end = right
  }
  if (zoom.value !== 'day' || !first) {
    start = isoWeekStart(start)
    end = addDays(isoWeekStart(end), 6)
  }
  return { start, end, days: dayDiff(start, end) + 1 }
})
const timelineWidth = computed(() => {
  const days = timelineBounds.value.days
  const minDay = focusToday.value ? Math.max(16, availableWidth.value / 28) : zoom.value === 'day' ? 18 : 0
  return Math.max(availableWidth.value, Math.round(days * minDay))
})
watch([ganttShell, timelineWidth, availableWidth, focusToday, infoWidth], centerToday, { flush: 'post' })
const dayWidth = computed(() => timelineWidth.value / timelineBounds.value.days)
type TimelineBand = { key: string; label: string; left: number; width: number }
function buildTimelineBands(part: 'year' | 'month') {
  const bands: TimelineBand[] = []
  let bandStart = 0
  let bandKey = ''
  for (let index = 0; index <= timelineBounds.value.days; index += 1) {
    const date = index < timelineBounds.value.days ? dateValue(addDays(timelineBounds.value.start, index)) : null
    const key = date ? part === 'year' ? String(date.getFullYear()) : `${date.getFullYear()}-${date.getMonth() + 1}` : ''
    if (index > 0 && key !== bandKey) {
      const startDate = dateValue(addDays(timelineBounds.value.start, bandStart))
      bands.push({
        key: `${part}-${bandKey}-${bandStart}`,
        label: part === 'year' ? `${startDate.getFullYear()}年` : `${startDate.getMonth() + 1}月`,
        left: bandStart * dayWidth.value,
        width: (index - bandStart) * dayWidth.value,
      })
      bandStart = index
    }
    if (date) bandKey = key
  }
  return bands
}
const yearBands = computed(() => buildTimelineBands('year'))
const monthBands = computed(() => buildTimelineBands('month'))
const calendarMarkers = computed(() => {
  const markers: Array<{ date: string; left: number; width: number; tone: 'sunday' | 'holiday' | 'workday'; title: string }> = []
  const custom = new Map((plan.value?.holidayOverrides ?? []).map(day => [day.date, day]))
  for (let index = 0; index < timelineBounds.value.days; index += 1) {
    const date = addDays(timelineBounds.value.start, index)
    const manual = custom.get(date)
    const override = manual ?? holidayCalendarDays.value.get(date)
    const isSunday = dateValue(date).getDay() === 0
    if (!override && !isSunday) continue
    const tone = override ? override.isOffDay ? 'holiday' : 'workday' : 'sunday'
    const title = override
      ? `${date} · ${override.name}${manual ? override.isOffDay ? '（项目假期）' : '（项目工作日）' : override.isOffDay ? '（法定节假日）' : '调休上班'}`
      : `${date} · 周日`
    markers.push({ date, left: index * dayWidth.value, width: dayWidth.value, tone, title })
  }
  return markers
})
const tickStep = computed(() => {
  if (zoom.value === 'week') return 7 * Math.max(1, Math.ceil(56 / (7 * dayWidth.value)))
  const minimumStep = zoom.value === 'month' ? 14 : 1
  const minimumSpacing = zoom.value === 'month' ? 72 : 14
  const requiredStep = Math.max(minimumStep, Math.ceil(minimumSpacing / dayWidth.value))
  const preferredSteps = [1, 2, 3, 5, 7, 10, 14, 21, 28, 42, 56, 84]
  return preferredSteps.find(step => step >= requiredStep) ?? Math.ceil(requiredStep / 28) * 28
})
const ticks = computed(() => {
  const result: Array<{ date: string; endDate: string; left: number; width: number }> = []
  for (let index = 0; index < timelineBounds.value.days; index += tickStep.value) {
    if (index > 0 && index * dayWidth.value + (zoom.value === 'week' ? 48 : 14) > timelineWidth.value) break
    const date = addDays(timelineBounds.value.start, index)
    const days = Math.min(tickStep.value, timelineBounds.value.days - index)
    const endDate = addDays(date, days - 1)
    result.push({ date, endDate, left: index * dayWidth.value, width: days * dayWidth.value })
  }
  return result
})

const todayLeft = computed(() => dayDiff(timelineBounds.value.start, todayDate.value) * dayWidth.value)
function deliveryFinish(owner: ProjectPlan) {
  const deliveryStages = new Set((owner.stages ?? []).filter(stage => stage.participatesInDelivery !== false).map(stage => stage.code))
  const finishes = owner.tasks
    .filter(task => !owner.stages?.length || deliveryStages.has(task.stage))
    .map(task => task.plannedFinish)
    .filter(Boolean)
    .sort()
  return finishes.slice(-1)[0] ?? owner.plannedFinish ?? ''
}
const shippingDate = computed(() => (auxiliaryEditor.value
  ? primaryRows.value.flatMap(item => item.plan ? [item.plan] : [])
  : displayedPlans.value.filter(item => !item.auxiliary)).map(deliveryFinish).filter(Boolean).sort().slice(-1)[0] ?? '')
const shippingDateLeft = computed(() => shippingDate.value ? dayDiff(timelineBounds.value.start, shippingDate.value) * dayWidth.value : -1)
function markerOffset(left: number, other: number, shipping = false) {
  const limit = (value: number) => Math.min(timelineWidth.value - 19, Math.max(19, value))
  let center = limit(left)
  // 同日或相邻时，日期线保持原位，两个文字标签并排放置。
  if (other >= 0 && other <= timelineWidth.value && Math.abs(center - limit(other)) < 38) {
    const middle = Math.max(38, Math.min(timelineWidth.value - 38, (center + limit(other)) / 2))
    center = middle + (left < other || (left === other && !shipping) ? -19 : 19)
  }
  return { marginLeft: `${center - left}px` }
}
const shippingCountdownDays = computed(() => shippingDate.value ? dayDiff(todayDate.value, shippingDate.value) : null)
const shippingCountdown = computed(() => {
  if (shippingCountdownDays.value === null) return ''
  if (shippingCountdownDays.value > 0) return `距发货 ${shippingCountdownDays.value} 天`
  if (shippingCountdownDays.value === 0) return '今日发货'
  return `已超期 ${Math.abs(shippingCountdownDays.value)} 天`
})
const overallProgress = computed(() => portfolioMode.value ? portfolio.value?.completionPercent ?? 0 : isEffective(plan.value) ? planProgress(plan.value?.tasks ?? [], plan.value?.stages) : 0)
const progressLabel = computed(() => {
  if (auxiliaryEditor.value) return '副计划进度'
  const primary = displayedPlans.value.filter(item => !item.auxiliary)
  const allocated = primary.filter(item => hasStageAllocation(item.stages)).length
  return allocated === 0 ? '总体进度（原规则）' : allocated === primary.length ? '交付进度' : '进度（含原规则计划）'
})
const resourceConflicts = computed(() => {
  const visiblePlans = portfolioMode.value ? (portfolio.value?.projects ?? []).flatMap(item => item.plan ? [item.plan] : []) : plan.value ? [plan.value] : []
  const tasks = visiblePlans.flatMap(item => item.tasks).filter(task => task.assignee && !task.isMilestone && task.completionPercent < 100)
  return tasks.flatMap((task, index) => tasks.slice(index + 1).filter(other => task.assignee === other.assignee && task.plannedStart <= other.plannedFinish && other.plannedStart <= task.plannedFinish).map(other => `${task.name} / ${other.name}（${displayUserName(task.assignee!)}）`))
})
const activeStage = computed(() => portfolioMode.value ? portfolio.value?.currentStage : plan.value?.currentStage)
const activeStageGroups = computed(() => {
  if (!hasEffectivePlans.value || portfolioMode.value || !plan.value || ['Paused', 'Cancelled', 'Terminated'].includes(plan.value.currentStage)) return []
  return planStageGroups(plan.value).filter(stage => stage.tasks.some(task => task.status === 'InProgress'
    || (task.status !== 'Completed' && task.plannedStart <= todayDate.value && task.plannedFinish >= todayDate.value)))
})
const activeStageSummary = computed(() => {
  if (!hasEffectivePlans.value) return '待计划生效'
  if (portfolioMode.value || plan.value?.manualStage || !plan.value) return stageLabel(activeStage.value)
  return activeStageGroups.value.length ? activeStageGroups.value.map(stage => stage.name).join('、') : stageLabel(activeStage.value, plan.value)
})
const activeStageFinish = computed(() => activeStageGroups.value.flatMap(stage => stage.tasks.map(task => task.plannedFinish)).filter(Boolean).sort().slice(-1)[0] ?? '')
const activeStageCountdownDays = computed(() => activeStageFinish.value ? dayDiff(todayDate.value, activeStageFinish.value) : null)
const activeStageCountdown = computed(() => {
  if (activeStageCountdownDays.value === null) return ''
  if (activeStageCountdownDays.value > 0) return `距当前节点 ${activeStageCountdownDays.value} 天`
  if (activeStageCountdownDays.value === 0) return '当前节点到期'
  return `当前节点已超期 ${Math.abs(activeStageCountdownDays.value)} 天`
})
// 项目行沿用服务端汇总结果，任务按项目计划的同一到期口径显示。
function taskRisk(task: ProjectPlanTask, owner: ProjectPlan) {
  if (!isEffective(owner) || owner.changeDraftSource || ['Paused', 'Cancelled', 'Terminated'].includes(owner.currentStage)
    || task.status === 'Completed' || !task.plannedFinish) return ''
  if (task.plannedFinish < todayDate.value) return '滞后'
  return task.plannedFinish <= riskDeadline.value ? '风险' : ''
}
const riskDeadline = computed(() => addDays(todayDate.value, 7))
const riskSummary = computed(() => {
  if (portfolioMode.value) return `${portfolio.value?.laggingProjectCount ?? 0} 滞后 / ${portfolio.value?.riskProjectCount ?? 0} 风险`
  const owner = plan.value
  if (!owner || !isEffective(owner)) return '待提交基线'
  if (owner.changeDraftSource) return '变更草稿'
  if (['Paused', 'Cancelled', 'Terminated'].includes(owner.currentStage)) return stageLabel(owner.currentStage, owner)
  const risks = owner.tasks.map(task => taskRisk(task, owner))
  return `${risks.filter(item => item === '滞后').length} 项逾期 / ${risks.filter(item => item === '风险').length} 风险`
})
const inspectedRow = shallowRef<TimelineRow | null>(null)
watch(visibleTimelineRows, () => { inspectedRow.value = null })
function inspectRow(row: TimelineRow) {
  if (!barDrag.value && !inlineEdit.value) inspectedRow.value = row
}
function inspectStatus(row: TimelineRow) {
  if (!row.plan) return '未排程'
  if (!isEffective(row.plan)) return approvalLabel(row.plan)
  if (row.plan.changeDraftSource) return '变更草稿'
  if (row.isLagging) return row.task && row.finish ? `滞后 ${dayDiff(row.finish, todayDate.value)} 天` : '滞后'
  if (row.isAtRisk) return '风险'
  if (row.completion === 100) return '已完成'
  return rowStageLabel(row)
}
let suppressBarClick = false
function selectBar(row: TimelineRow, event: MouseEvent) {
  if (suppressBarClick || event.detail > 1) return
  if (row.task) openTask(row)
  else if (row.isStage) toggleStage(row.key)
  else toggleExpanded(row)
}
function taskRow(task: ProjectPlanTask, taskPlan: ProjectPlan, projectId: string, level: number): TimelineRow {
  const risk = taskRisk(task, taskPlan)
  return {
    isLagging: risk === '滞后', isAtRisk: risk === '风险',
    key: `task-${planKey(taskPlan)}-${task.id}`, name: task.name, level, stage: task.stage, start: task.plannedStart, finish: task.plannedFinish,
    actualFinish: task.actualFinish,
    baselineStart: task.baselineStart, baselineFinish: task.baselineFinish, completion: task.completionPercent,
    isMilestone: task.isMilestone, task, plan: taskPlan, projectId,
  }
}

function stageLabel(stage?: ProjectPlanStage, owner?: ProjectPlan | null) {
  return (owner?.stages ?? plan.value?.stages)?.find(item => item.code === stage)?.name
    ?? portfolio.value?.projects.find(item => item.currentStage === stage)?.plan?.stages?.find(item => item.code === stage)?.name
    ?? stageOptions.find(item => item.value === stage)?.label ?? stage ?? '未排程'
}

function stageTone(stage?: ProjectPlanStage) {
  if (stage === 'Paused') return 'is-warning'
  if (stage === 'Cancelled' || stage === 'Terminated') return 'is-danger'
  if (stage === 'FinalAcceptance') return 'is-complete'
  return 'is-active'
}

function rowStageLabel(row: TimelineRow) {
  if (row.task || row.isStage) return stageLabel(row.stage, row.plan)
  const owner = row.plan
  if (!owner) return '未排程'
  if (!isEffective(owner)) return '待计划生效'
  return stageLabel(owner.manualStage ?? row.stage, owner)
}

function rowStageIsCurrent(row: TimelineRow) {
  if (!row.stage) return false
  if (!row.task && !row.isStage) return isEffective(row.plan)
  return isEffective(row.plan) && row.plan?.currentStage === row.stage
}

type BarDragMode = 'move' | 'resize-start' | 'resize-finish'
const barDrag = ref<{ row: TimelineRow; mode: BarDragMode; originX: number; days: number; pointerId: number; element: HTMLElement } | null>(null)
function canResizeStage(owner?: ProjectPlan | null) {
  return canEditSchedule(owner)
}
function stageIndex(row: TimelineRow) {
  return row.plan && row.stage ? stageWindows(row.plan).findIndex(window => window.stage === row.stage) : -1
}
function canResizeStageEdge(row: TimelineRow, mode: BarDragMode) {
  return row.isStage && canResizeStage(row.plan) && stageIndex(row) >= 0 && (mode === 'resize-start' || mode === 'resize-finish')
}
function resizedStageWindows(drag: NonNullable<typeof barDrag.value>) {
  const windows = stageWindows(drag.row.plan!).map(window => ({ ...window }))
  const index = windows.findIndex(window => window.stage === drag.row.stage)
  if (index < 0) return windows
  if (drag.mode === 'move') {
    windows[index]!.startDate = addDays(windows[index]!.startDate, drag.days)
    return windows
  }
  if (drag.mode === 'resize-start') {
    windows[index]!.startDate = addDays(windows[index]!.startDate, drag.days)
    windows[index]!.durationDays -= drag.days
  } else {
    windows[index]!.durationDays += drag.days
  }
  return windows
}
function clampBarDragDays(row: TimelineRow, mode: BarDragMode, days: number) {
  if (row.isStage && row.plan && row.stage) {
    const windows = stageWindows(row.plan)
    const index = windows.findIndex(window => window.stage === row.stage)
    if (index < 0) return 0
    if (mode === 'move') return days
    const currentMinimum = stageMinimumDays(row.plan, row.stage)
    return mode === 'resize-start'
      ? Math.min(days, windows[index]!.durationDays - currentMinimum)
      : Math.max(days, currentMinimum - windows[index]!.durationDays)
  }
  if (!row.start || !row.finish || mode === 'move') return days
  const durationDays = dayDiff(row.start, row.finish) + 1
  return mode === 'resize-start' ? Math.min(days, durationDays - 1) : Math.max(days, 1 - durationDays)
}
function startBarDrag(event: PointerEvent, row: TimelineRow, mode: BarDragMode = 'move') {
  suppressBarClick = false
  if (event.button !== 0 || !row.plan || saving.value) return
  if (row.isStage ? mode === 'move' ? !canResizeStage(row.plan) : !canResizeStageEdge(row, mode) : !row.task || !canEditSchedule(row.plan) || (mode !== 'move' && row.isMilestone)) return
  const element = event.currentTarget as HTMLElement
  element.setPointerCapture(event.pointerId)
  barDrag.value = { row, mode, originX: event.clientX, days: 0, pointerId: event.pointerId, element }
}
function moveBarDrag(event: PointerEvent) {
  const drag = barDrag.value
  if (drag && drag.pointerId === event.pointerId) drag.days = clampBarDragDays(drag.row, drag.mode, Math.round((event.clientX - drag.originX) / dayWidth.value))
}
function cancelBarDrag() { barDrag.value = null }
async function finishBarDrag(event: PointerEvent) {
  const drag = barDrag.value
  if (!drag || drag.pointerId !== event.pointerId) return
  barDrag.value = null
  suppressBarClick = drag.days !== 0 || drag.mode !== 'move'
  drag.element.releasePointerCapture(event.pointerId)
  const owner = drag.row.plan!
  if (!drag.days) return
  if (drag.row.isStage) {
    const windows = resizedStageWindows(drag)
    saving.value = true
    try {
      const tasks = redistributeTasksToStageWindows(owner, windows)
      const index = windows.findIndex(window => window.stage === drag.row.stage)
      const boundary = drag.mode === 'resize-start' ? windows[index]!.startDate : addDays(windows[index]!.startDate, windows[index]!.durationDays - 1)
      const action = drag.mode === 'move' ? '整体平移' : drag.mode === 'resize-start' ? '开始边界' : '结束边界'
      const description = `拖动“${drag.row.name}”阶段${action}至 ${boundary}，仅重排本阶段任务；显式前置关系按依赖联动，其他阶段不再保持首尾连续`
      await saveProjectPlan(owner, { tasks, changeReason: description, expectedRowVersion: owner.rowVersion }, props.token)
      ElMessage.success(isEffective(owner) ? '变更草稿已保存，原计划继续生效' : '本阶段及依赖任务排期已保存')
    } catch (reason) {
      if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '阶段排期保存失败')
    } finally { saving.value = false }
    return
  }
  const task = drag.row.task!
  const start = drag.mode === 'resize-finish' ? task.plannedStart : addDays(task.plannedStart, drag.days)
  const finish = drag.mode === 'resize-start' ? task.plannedFinish : addDays(task.plannedFinish, drag.days)
  saving.value = true
  try {
    const resizing = drag.mode !== 'move'
    const description = `${task.name}：${task.plannedStart} ～ ${task.plannedFinish} → ${start} ～ ${finish}。${resizing ? `工期由 ${dayDiff(task.plannedStart, task.plannedFinish) + 1} 天调整为 ${dayDiff(start, finish) + 1} 天` : '工期不变'}，其他任务不自动移动。`
    const reason = `${resizing ? '拖动调整工期' : '拖动排期'}：${description}`
    await saveProjectPlan(owner, { tasks: owner.tasks.map(item => item.id === task.id ? { ...item, plannedStart: start, plannedFinish: finish } : item), changeReason: reason, expectedRowVersion: owner.rowVersion }, props.token)
    ElMessage.success(resizing ? '任务工期已保存' : '任务排期已保存')
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '拖动排期保存失败')
  } finally { saving.value = false }
}

function rowBarStyle(row: TimelineRow) {
  if (!row.start || !row.finish) return { display: 'none' }
  const activeDrag = barDrag.value
  const previewWindow = row.isStage && row.plan && activeDrag?.row.isStage && activeDrag.row.plan?.id === row.plan.id
    ? resizedStageWindows(activeDrag).find(window => window.stage === row.stage) : null
  const start = previewWindow?.startDate ?? row.start
  const finish = previewWindow ? addDays(previewWindow.startDate, previewWindow.durationDays - 1) : row.finish
  const drag = !row.isStage && activeDrag?.row.key === row.key ? activeDrag : null
  const leftDays = dayDiff(timelineBounds.value.start, start) + (drag?.mode === 'move' || drag?.mode === 'resize-start' ? drag.days : 0)
  const widthDays = dayDiff(start, finish) + 1 + (drag?.mode === 'resize-start' ? -drag.days : drag?.mode === 'resize-finish' ? drag.days : 0)
  const left = leftDays * dayWidth.value
  const width = row.isMilestone ? 12 : Math.max(8, widthDays * dayWidth.value)
  const labelSpace = 40
  const after = left + width + labelSpace <= timelineWidth.value
  const before = !after && left >= labelSpace
  return {
    left: `${row.isMilestone ? Math.max(0, Math.min(timelineWidth.value - width, left + dayWidth.value / 2 - 6)) : left}px`,
    width: `${width}px`,
    '--progress': `${row.completion}%`,
    '--progress-left': after ? '100%' : 'auto',
    '--progress-right': after ? 'auto' : before ? '100%' : '3px',
    '--progress-bg': after || before ? 'transparent' : 'var(--pdm-surface)',
  }
}

function baselineStyle(row: TimelineRow) {
  if (!row.baselineStart || !row.baselineFinish) return { display: 'none' }
  return {
    left: `${dayDiff(timelineBounds.value.start, row.baselineStart) * dayWidth.value}px`,
    width: `${Math.max(6, (dayDiff(row.baselineStart, row.baselineFinish) + 1) * dayWidth.value)}px`,
  }
}

function toggleExpanded(row: TimelineRow) {
  selectedProjectId.value = row.projectId
  const projectId = row.plan ? planKey(row.plan) : row.projectId
  const next = new Set(expanded.value)
  next.has(projectId) ? next.delete(projectId) : next.add(projectId)
  expanded.value = next
}

function applySavedPlans(savedPlans: ProjectPlan[]) {
  const auxiliary = savedPlans.find(item => item.auxiliary)
  if (auxiliary) {
    if (auxiliaryEditor.value?.id === auxiliary.id) auxiliaryEditor.value = visibleSavedPlan(auxiliary)
    if (portfolio.value?.auxiliaryPlans) {
      portfolio.value.auxiliaryPlans = portfolio.value.auxiliaryPlans.map(item => {
        if (item.plan?.id !== auxiliary.id) return item
        const effective = auxiliary.changeDraftSource ?? auxiliary
        return { ...item, plan: visibleSavedPlan(auxiliary), currentStage: isEffective(auxiliary) ? effective.currentStage : undefined,
          completionPercent: isEffective(auxiliary) ? planProgress(effective.tasks, effective.stages) : 0,
          plannedStart: effective.plannedStart, plannedFinish: effective.plannedFinish, forecastFinish: effective.forecastFinish }
      })
    }
    void refreshPlanPortfolio()
    return
  }
  const byProject = new Map(savedPlans.map(saved => [saved.projectId, saved]))
  const ownPlan = byProject.get(props.project.id)
  if (ownPlan) {
    primaryPlan.value = visibleSavedPlan(ownPlan)
    inherited.value = false
  }
  if (portfolio.value) {
    portfolio.value = { ...portfolio.value, projects: portfolio.value.projects.map(item => {
      const saved = byProject.get(item.projectId)
      if (!saved) return item
      const effective = saved.changeDraftSource ?? saved
      return {
        ...item, hasPlan: true, plan: visibleSavedPlan(saved),
        currentStage: isEffective(saved) ? effective.currentStage : undefined,
        completionPercent: isEffective(saved) ? planProgress(effective.tasks, effective.stages) : 0,
        plannedStart: effective.plannedStart, plannedFinish: effective.plannedFinish, forecastFinish: effective.forecastFinish,
      }
    }) }
  }
  if (childProjects.value.length) void refreshPlanPortfolio()
}

function visibleSavedPlan(saved: ProjectPlan): ProjectPlan {
  const source = saved.changeDraftSource
  if (!source || saved.changeRequest?.submittedBy.toLowerCase() === props.currentUsername.toLowerCase()) return saved
  return {
    ...source, rowVersion: saved.rowVersion, changeRequest: saved.changeRequest, changeDraftSource: null,
    holidayOverrides: saved.holidayOverrides, updatedBy: saved.updatedBy, updatedAt: saved.updatedAt,
  }
}

async function refreshPlanPortfolio() {
  const revision = ++portfolioRevision
  const { id } = props.project
  const token = props.token
  try {
    const updated = await readProjectPlanPortfolio(id, token)
    if (revision === portfolioRevision && id === props.project.id && token === props.token) portfolio.value = updated
  } catch {
    if (revision === portfolioRevision && id === props.project.id && token === props.token)
      ElMessage.warning('计划已保存，项目汇总暂未刷新，可点击刷新重试。')
  }
}

async function commitPlanUpdate<T extends ProjectPlan | ProjectPlan[]>(request: Promise<T>) {
  const selectedProjectId = props.project.id
  const token = props.token
  const revision = planLoadRevision
  const saved = await request
  if (props.project.id === selectedProjectId && props.token === token && revision === planLoadRevision)
    applySavedPlans(Array.isArray(saved) ? saved : [saved])
  if (props.token === token) emit('planChanged')
  return saved
}

function saveProjectPlan(owner: ProjectPlan, input: Parameters<typeof requestPlanSave>[1], token: string) {
  if (!canManageProject(owner.projectId, 'update')) throw new Error('当前项目的计划编辑权限已变化，请刷新后重试。')
  return commitPlanUpdate(requestPlanSave(targetOf(owner), input, token))
}

function updateProjectPlanTaskProgress(owner: ProjectPlan, taskId: string, input: Parameters<typeof requestTaskProgress>[2], token: string) {
  if (!canManageProject(owner.projectId, 'progress')) throw new Error('当前项目的任务进度权限已变化，请刷新后重试。')
  return commitPlanUpdate(requestTaskProgress(targetOf(owner), taskId, input, token))
}

async function load() {
  todayDate.value = isoDate(new Date())
  const revision = ++planLoadRevision
  const groupRevision = ++portfolioRevision
  const { id, parentProjectId } = props.project
  const token = props.token
  templates.value = []
  void listProjectPlanTemplates(token, false, id).then(items => {
    if (revision !== planLoadRevision || id !== props.project.id || token !== props.token) return
    templates.value = items
    if (generateDialogOpen.value && !generateForm.templateId) {
      const target = props.projects.find(project => project.id === generateTargetProjectId.value)
      generateForm.templateId = items.find(item => item.isActive && (!item.projectTypeCode || item.projectTypeCode === target?.projectTypeCode))?.id
        ?? items.find(item => item.isActive)?.id ?? ''
    }
  }).catch(reason => {
    if (revision === planLoadRevision && id === props.project.id && token === props.token) {
      console.warn('计划模板读取失败', reason)
    }
  })
  loading.value = true
  error.value = ''
  try {
    const [loadedPlan, loadedPortfolio, loadedParentPlan] = await Promise.all([
      readProjectPlan(id, token),
      readProjectPlanPortfolio(id, token),
      parentProjectId ? readProjectPlan(rootProject.value.id, token) : Promise.resolve(null),
    ])
    if (revision !== planLoadRevision || id !== props.project.id || token !== props.token) return

    inherited.value = Boolean(!loadedPlan && loadedParentPlan)
    primaryPlan.value = loadedPlan ?? loadedParentPlan
    const targetId = props.requestedTodo ? props.requestedTodo.auxiliaryId : props.requestedTaskId ? undefined : auxiliaryEditor.value?.id
    const picked = loadedPortfolio?.auxiliaryPlans?.find(row => targetId ? row.plan?.id === targetId
      : props.requestedTaskId && row.plan?.tasks.some(t => t.id === props.requestedTaskId))
    auxiliaryEditor.value = picked?.plan ?? null
    if (groupRevision === portfolioRevision) portfolio.value = loadedPortfolio
    if (props.requestedTodo?.projectId === id) {
      const target = props.requestedTodo
      masterPlanMode.value = true
      clearTimelineFilters()
      collapsedStages.value = new Set()
      const found = currentPlanTodo(plan.value, target, props.currentUsername)
      emit('todoHandled')
      if (found) openTask(taskRow(found.task, found.owner, id, 0), !!plan.value?.changeDraftSource)
      else {
        ElMessage.warning('计划任务已调整，请刷新待办后查看。')
        emit('planChanged')
      }
    } else if (props.requestedBaseline?.projectId === id) {
      const key = props.requestedBaseline.planId
      const match = (owner?: ProjectPlan | null) => owner?.id.replaceAll('-', '').toLowerCase() === key
      const auxiliary = loadedPortfolio?.auxiliaryPlans?.find(item => item.projectId === id && match(item.plan))?.plan
      showOverview()
      if (auxiliary) editAuxiliary(auxiliary)
      else if (match(primaryPlan.value)) masterPlanMode.value = true
      else ElMessage.warning('该计划已删除或当前账号无权查看。')
      emit('baselineHandled')
    } else if (props.requestedTaskId) {
      masterPlanMode.value = true
      const row = timelineRows.value.find(item => item.task?.id === props.requestedTaskId)
      if (row) openTask(row)
      emit('taskRequestHandled')
    }
  } catch (reason) {
    if (revision === planLoadRevision) {
      error.value = reason instanceof Error ? reason.message : '项目计划加载失败'
      if (props.requestedBaseline?.projectId === id) emit('baselineHandled')
      if (props.requestedTodo?.projectId === id) emit('todoHandled')
    }
  } finally {
    if (revision === planLoadRevision) loading.value = false
  }
}

function openGenerate(targetPlan: ProjectPlan | null = plan.value, targetProjectId = props.project.id, scheduleSource = targetPlan) {
  if (!canManageProject(targetProjectId, 'create') || (targetPlan && !canEditSchedule(targetPlan))) return
  generateTargetProjectId.value = targetProjectId
  const targetProject = props.projects.find(item => item.id === targetProjectId)
  generateForm.templateId = templates.value.find(item => item.isActive && (!item.projectTypeCode || item.projectTypeCode === targetProject?.projectTypeCode))?.id ?? templates.value.find(item => item.isActive)?.id ?? ''
  const deliverySchedules = scheduleSource?.stageSchedules?.filter(item => scheduleSource.stages?.some(stage => stage.code === item.stage && stage.participatesInDelivery)) ?? []
  generateForm.startDate = deliverySchedules[0]?.startDate ?? scheduleSource?.plannedStart ?? isoDate(new Date())
  generateForm.totalDurationDays = deliverySchedules.length ? deliverySchedules.reduce((sum, item) => sum + item.durationDays, 0) : scheduleSource ? Math.max(1, dayDiff(scheduleSource.plannedStart, scheduleSource.plannedFinish) + 1) : defaultPlanDays
  generateForm.replaceExisting = Boolean(targetPlan)
  generateForm.changeReason = ''
  generateDialogOpen.value = true
}

async function generate() {
  if (!canGenerateTarget.value || saving.value) return
  if (!generateForm.templateId) return ElMessage.warning('请选择计划模板')
  if (postDeliveryDateError.value) return ElMessage.warning(postDeliveryDateError.value)
  saving.value = true
  try {
    const targetProjectId = generateTargetProjectId.value || props.project.id
    await commitPlanUpdate(generateProjectPlan(targetProjectId, {
      ...generateForm,
      independentStages: scheduledPostDeliveryStages.value.filter(stage => !stage.deferred).map(({ stage, startDate, durationDays }) => ({ stage, startDate, durationDays })),
      deferredStages: independentSchedules.value.filter(stage => stage.deferred).map(stage => stage.stage),
    }, props.token))
    generateDialogOpen.value = false
    ElMessage.success(targetProjectId === props.project.id ? '计划草稿已生成，核对排期后可提交基线' : '子项目独立计划草稿已生成')
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '计划生成失败')
  } finally {
    saving.value = false
  }
}

function openTask(row: TimelineRow, snapshot = false) {
  if (inheritedParentPlan.value && !row.plan?.auxiliary) return
  if (!row.task || !row.plan) {
    if (row.projectId !== props.project.id) emit('switchProject', row.projectId)
    return
  }
  viewingEffectiveSnapshot.value = snapshot
  selectedPlanKey.value = planKey(row.plan!)
  selectedTask.value = row.task
  Object.assign(taskForm, {
    name: row.task.name, stage: row.task.stage, assignee: row.task.assignee ?? '', plannedStart: row.task.plannedStart,
    plannedFinish: row.task.plannedFinish, completionPercent: row.task.completionPercent,
    actualStart: row.task.actualStart ?? '', actualFinish: row.task.actualFinish ?? '', weight: row.task.weight, isRequired: row.task.isRequired,
  })
  taskDialogOpen.value = true
}

async function saveTask() {
  if (saving.value || (!canEditSelectedPlan.value && !canReportSelectedProgress.value)) return
  const task = selectedTask.value
  const ownerPlan = selectedOwnerPlan.value
  if (!task || !ownerPlan) return
  const taskName = taskForm.name.trim()
  if (task.isCustom && !taskName) return ElMessage.warning('请输入任务名称')
  if (invalidActualDates(taskForm.actualStart, taskForm.actualFinish)) return ElMessage.warning('实际开始和实际完成不能晚于今天')
  if (!taskForm.plannedStart || !taskForm.plannedFinish || taskForm.plannedFinish < taskForm.plannedStart) return ElMessage.warning('请选择有效的计划日期区间')
  const scheduleChanged = (task.isCustom && task.name !== taskName)
    || (task.assignee ?? '') !== taskForm.assignee.trim()
    || task.plannedStart !== taskForm.plannedStart || task.plannedFinish !== taskForm.plannedFinish || task.isRequired !== taskForm.isRequired
  const saveSchedule = scheduleChanged || !isEffective(ownerPlan)
  if (saveSchedule && !canEditSelectedPlan.value) return ElMessage.error('当前项目没有可用的计划编辑权限，请刷新后重试。')
  if (!saveSchedule && !canReportSelectedProgress.value) return ElMessage.warning('请先修改计划安排。填报实际进度需要当前项目的任务进度权限。')
  saving.value = true
  try {
    if (saveSchedule) {
      const tasks = ownerPlan.tasks.map(item => item.id === task.id ? {
        ...item, name: item.isCustom ? taskName : item.name, assignee: taskForm.assignee.trim() || undefined,
        plannedStart: taskForm.plannedStart, plannedFinish: taskForm.plannedFinish, isRequired: taskForm.isRequired,
      } : item)
      await saveProjectPlan(ownerPlan, { tasks, changeReason: isEffective(ownerPlan) ? '保存计划安排' : '', expectedRowVersion: ownerPlan.rowVersion }, props.token)
    } else {
      if (!ownerPlan.auxiliary && taskForm.completionPercent === 100 && task.stage === 'FinalAcceptance' && task.completionPercent < 100 && !await checkMaterials(ownerPlan.projectId, props.token)) return
      await updateProjectPlanTaskProgress(ownerPlan, task.id, {
        completionPercent: taskForm.completionPercent,
        actualStart: taskForm.actualStart || undefined,
        actualFinish: taskForm.actualFinish || undefined,
        expectedRowVersion: ownerPlan.rowVersion,
      }, props.token)
    }
    taskDialogOpen.value = false
    ElMessage.success(!isEffective(ownerPlan) ? '草稿已保存，提交基线后生效' : scheduleChanged ? '变更草稿已保存，原计划继续生效' : '实际进度已更新，项目阶段已重新判断', { scope: 'page' })
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '任务保存失败')
  } finally {
    saving.value = false
  }
}

async function deleteSelectedTask() {
  const task = selectedTask.value
  const ownerPlan = selectedOwnerPlan.value
  if (!task || !ownerPlan || !canDeleteSelectedTask.value) return
  try {
    await ElMessageBox.confirm(
      `确认删除任务“${task.name}”？系统会移除该任务，并将后续任务改接到它的前置任务后重新计算排期。`,
      '删除项目任务',
      { confirmButtonText: '确认删除', cancelButtonText: '取消', type: 'warning' },
    )
    saving.value = true
    await saveProjectPlan(ownerPlan, {
      tasks: ownerPlan.tasks.filter(item => item.id !== task.id),
      changeReason: `删除任务：${task.name}`,
      expectedRowVersion: ownerPlan.rowVersion,
    }, props.token)
    taskDialogOpen.value = false
    selectedTask.value = null
    ElMessage.success(isEffective(ownerPlan) ? '任务删减已保存到变更草稿' : '任务已删除，排期已重新计算')
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '任务删除失败')
  } finally { saving.value = false }
}

function canDeleteTimelineTask(row: TimelineRow) {
  const task = row.task
  return Boolean(task && row.plan && canEditSchedule(row.plan)
    && task.status === 'NotStarted' && !task.actualStart && !task.actualFinish && task.completionPercent === 0
    && row.plan.tasks.length > 1)
}

async function addCustomTask(row: TimelineRow) {
  const owner = row.plan
  if (!row.isStage || !row.stage || !owner || !canEditSchedule(owner) || !row.start) return
  try {
    const { value } = await ElMessageBox.prompt('请输入任务名称。新增任务默认排在当前阶段的开始日期，可在任务详情中调整。', `新增“${row.name}”自定义任务`, {
      confirmButtonText: '新增', cancelButtonText: '取消', inputPlaceholder: '自定义任务名称', inputPattern: /\S+/, inputErrorMessage: '请输入任务名称',
    })
    const nextSortOrder = Math.max(0, ...owner.tasks.map(task => task.sortOrder)) + 10
    const customTask: ProjectPlanTask = {
      id: createClientUuid(), name: value.trim(), stage: row.stage, assignee: owner.auxiliary?.owner ?? '', durationDays: 1,
      plannedStart: row.start, plannedFinish: row.start, completionPercent: 0, status: 'NotStarted', predecessorTaskIds: [],
      weight: 1, isMilestone: false, isRequired: false, sortOrder: nextSortOrder, isCustom: true,
    }
    saving.value = true
    await saveProjectPlan(owner, {
      tasks: [...owner.tasks, customTask], changeReason: `新增自定义任务：${customTask.name}`, expectedRowVersion: owner.rowVersion,
    }, props.token)
    ElMessage.success(isEffective(owner) ? '自定义任务已保存到变更草稿' : '自定义任务已新增')
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '新增自定义任务失败')
  } finally { saving.value = false }
}

async function deleteTimelineTask(row: TimelineRow) {
  if (!row.task || !row.plan || !canDeleteTimelineTask(row)) return
  viewingEffectiveSnapshot.value = false
  selectedPlanKey.value = planKey(row.plan!)
  selectedTask.value = row.task
  await deleteSelectedTask()
}

function canDragTaskRow(row: TimelineRow) {
  return Boolean(row.task && row.plan && canEditSchedule(row.plan) && !saving.value)
}

function canDropTaskRow(row: TimelineRow) {
  const source = draggedTask
  return Boolean(source && row.task && row.plan && canDragTaskRow(row)
    && source.id !== row.task.id && source.planId === row.plan.id
    && source.rowVersion === row.plan.rowVersion && source.stage === row.task.stage)
}

function startTaskSortDrag(event: DragEvent, row: TimelineRow) {
  if (!row.task || !row.plan || !canDragTaskRow(row)) return event.preventDefault()
  clearTaskSortDrag()
  draggedTask = { id: row.task.id, planId: row.plan.id, rowVersion: row.plan.rowVersion, stage: row.task.stage }
  event.dataTransfer?.setData('text/plain', row.task.id)
  if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move'
}

function taskDropPosition(element: HTMLElement, clientY: number): TaskDropPosition {
  const bounds = element.getBoundingClientRect()
  return clientY > bounds.top + bounds.height / 2 ? 'after' : 'before'
}

function paintTaskDropMarker() {
  taskDragFrame = 0
  const target = pendingTaskTarget
  pendingTaskTarget = null
  if (!target || !target.element.isConnected) return
  const info = target.element.classList.contains('pdm-gantt-info-row') ? target.element : target.element.previousElementSibling
  const timeline = info?.nextElementSibling
  if (!info?.classList.contains('pdm-gantt-info-row') || !timeline?.classList.contains('pdm-gantt-timeline-row')) return
  const position = taskDropPosition(target.element, target.clientY)
  if (taskDropMarker?.info === info && taskDropMarker.position === position) return
  clearTaskDropMarker()
  info.setAttribute('data-task-drop', position)
  timeline.setAttribute('data-task-drop', position)
  taskDropMarker = { info, timeline, position }
}

function dragOverTaskRow(event: DragEvent, row: TimelineRow) {
  if (!draggedTask) return
  if (!canDropTaskRow(row)) {
    clearTaskDropMarker()
    return
  }
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  pendingTaskTarget = { element: event.currentTarget as HTMLElement, clientY: event.clientY }
  if (!taskDragFrame) taskDragFrame = requestAnimationFrame(paintTaskDropMarker)
}

function clearTaskDropMarker() {
  if (taskDragFrame) cancelAnimationFrame(taskDragFrame)
  taskDragFrame = 0
  pendingTaskTarget = null
  taskDropMarker?.info.removeAttribute('data-task-drop')
  taskDropMarker?.timeline.removeAttribute('data-task-drop')
  taskDropMarker = null
}

function leaveTaskSortArea(event: DragEvent) {
  if (draggedTask && !(event.relatedTarget instanceof Node && (event.currentTarget as HTMLElement).contains(event.relatedTarget)))
    clearTaskDropMarker()
}

function clearTaskSortDrag() {
  draggedTask = null
  clearTaskDropMarker()
}

async function dropTaskRow(event: DragEvent, row: TimelineRow) {
  const source = draggedTask
  const owner = row.plan
  if (!source || !owner || !row.task || !canDropTaskRow(row)) {
    clearTaskSortDrag()
    return
  }
  event.preventDefault()
  const position = taskDropPosition(event.currentTarget as HTMLElement, event.clientY)
  clearTaskSortDrag()
  const siblings = owner.tasks.filter(task => task.stage === source.stage)
    .sort((left, right) => left.sortOrder - right.sortOrder)
  const sourceIndex = siblings.findIndex(task => task.id === source.id)
  const movingTask = siblings[sourceIndex]
  if (!movingTask) return
  const reordered = siblings.filter(task => task.id !== source.id)
  const targetIndex = reordered.findIndex(task => task.id === row.task!.id)
  if (targetIndex < 0) return
  const insertIndex = targetIndex + (position === 'after' ? 1 : 0)
  if (insertIndex === sourceIndex) return
  reordered.splice(insertIndex, 0, movingTask)
  const sortOrders = new Map(reordered.map((task, index) => [task.id, siblings[index]!.sortOrder]))
  taskSortPreview.value = { planId: owner.id, rowVersion: owner.rowVersion, stage: source.stage,
    order: new Map(reordered.map((task, index) => [task.id, index])) }
  saving.value = true
  try {
    await saveProjectPlan(owner, {
      tasks: owner.tasks.map(task => sortOrders.has(task.id)
        ? { ...task, sortOrder: sortOrders.get(task.id)! } : task),
      changeReason: `拖动调整任务排序：${movingTask.name}`,
      expectedRowVersion: owner.rowVersion,
    }, props.token)
    ElMessage.success(`已调整“${movingTask.name}”的排序`)
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '调整任务排序失败')
  } finally {
    taskSortPreview.value = null
    saving.value = false
  }
}

async function shiftPlan() {
  if (!plan.value || !canEditSchedule(plan.value) || saving.value) return
  try {
    const daysInput = await ElMessageBox.prompt('输入正数向后顺延，输入负数向前调整。基线不会移动。', '批量调整计划（自然日）', { confirmButtonText: '下一步', cancelButtonText: '取消', inputPattern: /^-?\d+$/, inputErrorMessage: '请输入整数天数' })
    const days = Number(daysInput.value)
    if (!days) return
    saving.value = true
    await saveProjectPlan(plan.value, {
      tasks: plan.value.tasks.map(task => ({ ...task, plannedStart: addDays(task.plannedStart, days), plannedFinish: addDays(task.plannedFinish, days) })),
      changeReason: '批量调整计划',
      expectedRowVersion: plan.value.rowVersion,
    }, props.token)
    ElMessage.success(`计划已整体${days > 0 ? '顺延' : '提前'}${Math.abs(days)}天`)
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '批量调整失败')
  } finally { saving.value = false }
}

async function openVersions() {
  if (!plan.value) return
  try {
    versions.value = await listProjectPlanVersions(targetOf(plan.value), props.token)
    const previousBaseline = versions.value.find(item => item.snapshot.baselineVersion < plan.value!.baselineVersion)
    compareBaseKey.value = plan.value.changeDraftSource ? 'source' : previousBaseline?.id ?? versions.value[0]?.id ?? 'current'
    compareTargetKey.value = 'current'
    versionsDialogOpen.value = true
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '计划版本加载失败')
  }
}

const historyLabel = (item: ProjectPlanVersion) => `记录 ${item.versionNumber} · ${item.changeReason}`
const comparisonOptions = computed(() => {
  const options: Array<{ key: string; label: string; snapshot: ProjectPlan }> = []
  if (plan.value) options.push({ key: 'current', label: editingChangeDraft.value ? '当前变更草稿' : isEffective(plan.value) ? `当前基线V${plan.value.baselineVersion}` : '当前计划草稿', snapshot: plan.value })
  if (plan.value?.changeDraftSource) options.push({ key: 'source', label: '本次变更前的现行计划', snapshot: plan.value.changeDraftSource })
  options.push(...versions.value.map(item => ({ key: item.id, label: historyLabel(item), snapshot: item.snapshot })))
  return options
})
const comparisonRows = computed(() => {
  const before = comparisonOptions.value.find(item => item.key === compareBaseKey.value)?.snapshot
  const after = comparisonOptions.value.find(item => item.key === compareTargetKey.value)?.snapshot
  if (!before || !after) return []
  const ids = [...new Set([...before.tasks.map(task => task.id), ...after.tasks.map(task => task.id)])]
  return ids.map(id => {
    const old = before.tasks.find(task => task.id === id)
    const next = after.tasks.find(task => task.id === id)
    const changed = !old || !next || old.plannedStart !== next.plannedStart || old.plannedFinish !== next.plannedFinish
      || old.assignee !== next.assignee || old.completionPercent !== next.completionPercent || old.actualFinish !== next.actualFinish
    return { id, name: next?.name ?? old?.name ?? '未知任务', stage: next?.stage ?? old?.stage,
      old, next, state: !old ? '新增' : !next ? '删除' : changed ? '变更' : '未变' }
  }).filter(row => row.state !== '未变')
})

const canReusePlan = computed(() => portfolioMode.value && canManageProject(rootProject.value.id, 'reuse'))
function canReceivePlan(item: ProjectPlanPortfolioItem) {
  return canManageProject(item.projectId, 'reuse') && canManageProject(item.projectId, item.hasPlan ? 'update' : 'create')
}
function openReuse() {
  if (!canReusePlan.value || !sourceProjectOptions.value.length) return
  reuseForm.sourceProjectId = sourceProjectOptions.value[0]?.projectId ?? ''
  reuseForm.replaceExisting = false
  reuseForm.targetProjectIds = selectableTargets.value.map(item => item.projectId)
  reuseForm.changeReason = '同批设备复用标准计划时间'
  reuseDialogOpen.value = true
}

function targetSelectable(item: NonNullable<ProjectPlanPortfolio['projects']>[number]) {
  return canReceivePlan(item) && !isEffective(item.plan) && (!item.hasPlan || reuseForm.replaceExisting)
}

const selectableTargets = computed(() => targetProjectOptions.value.filter(targetSelectable))
const canConfirmReuse = computed(() => {
  if (!canReusePlan.value || !sourceProjectOptions.value.some(item => item.projectId === reuseForm.sourceProjectId)) return false
  const allowed = new Set(selectableTargets.value.map(item => item.projectId))
  return reuseForm.targetProjectIds.length > 0 && reuseForm.targetProjectIds.every(id => allowed.has(id))
})
const allTargetsSelected = computed(() => selectableTargets.value.length > 0 && selectableTargets.value.every(item => reuseForm.targetProjectIds.includes(item.projectId)))
function selectAllTargets(checked: boolean) {
  reuseForm.targetProjectIds = checked ? selectableTargets.value.map(item => item.projectId) : []
}
watch(() => reuseForm.replaceExisting, () => {
  reuseForm.targetProjectIds = reuseForm.targetProjectIds.filter(id => selectableTargets.value.some(item => item.projectId === id))
})

const changeDialogOpen = ref(false)
const changeReviewOpen = ref(false)
const changeReason = ref('')
const changeSubmitError = ref<{ type: string; message: string } | null>(null)
const changeVersion = ref(0)
const editingChangeDraft = computed(() => Boolean(plan.value?.changeDraftSource && plan.value.changeRequest?.status === 'Approved'))
const canStartChange = computed(() => ownsDisplayedPlan.value && isEffective(plan.value) && !editingChangeDraft.value && !!plan.value && canManageProject(plan.value.projectId, 'change'))
const canCompleteChange = computed(() => ownsDisplayedPlan.value && editingChangeDraft.value && canEditSchedule(plan.value, 'change-complete'))
const canAbandonChange = computed(() => ownsDisplayedPlan.value && editingChangeDraft.value && canEditSchedule(plan.value, 'change-abandon'))
function openChangeRequest() {
  if (!plan.value || !canStartChange.value) return
  changeVersion.value = plan.value.rowVersion
  changeReason.value = ''
  changeSubmitError.value = null
  changeDialogOpen.value = true
}
async function submitChangeRequest() {
  changeSubmitError.value = null
  if (!plan.value || !canStartChange.value || saving.value) return
  if (!changeReason.value.trim()) {
    changeSubmitError.value = { type: '表单校验失败', message: '请填写变更原因' }
    return
  }
  saving.value = true
  try {
    await commitPlanUpdate(submitProjectPlanChange(targetOf(plan.value), { tasks: [], reason: changeReason.value.trim(), expectedRowVersion: changeVersion.value }, props.token))
    changeDialogOpen.value = false
    ElMessage.success('已取得变更权限：可直接编辑变更草稿，完成并生效后会通知各阶段负责人')
  } catch (reason) {
    changeSubmitError.value = { type: '变更申请提交失败', message: reason instanceof Error ? reason.message : '请稍后重试' }
  }
  finally { saving.value = false }
}
const canSubmitBaseline = computed(() => canSubmitPlan.value || canCompleteChange.value)

async function submitBaseline() {
  if (!plan.value || !canSubmitBaseline.value || saving.value) return
  const target = plan.value
  const next = isEffective(target) ? target.baselineVersion + 1 : 1
  const prompt = `提交后冻结基线V${next}并立即生效，按通知设置提醒责任人。后续排期调整通过变更草稿提交。`
  saving.value = true
  try {
    await ElMessageBox.confirm(prompt, '提交基线', { confirmButtonText: '提交基线', cancelButtonText: '取消' })
    if (plan.value !== target || !canSubmitBaseline.value) return
    const saved = await commitPlanUpdate(submitProjectPlanBaseline(targetOf(target), target.rowVersion, props.token))
    ElMessage.success(`基线V${saved.baselineVersion}已生效`)
  } catch (reason) {
    if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '提交基线失败')
  } finally { saving.value = false }
}

async function abandonChangeDraft() {
  if (!plan.value || !canAbandonChange.value || saving.value) return
  const target = plan.value
  try {
    await ElMessageBox.confirm('放弃后删除本次变更草稿并恢复现行计划；已发生的实际进度不会丢失。', '放弃本次变更', { confirmButtonText: '确认放弃', cancelButtonText: '继续编辑', type: 'warning' })
    saving.value = true
    if (plan.value !== target || !canAbandonChange.value) return
    await commitPlanUpdate(abandonProjectPlanChange(targetOf(target), target.rowVersion, props.token))
    ElMessage.success('变更草稿已放弃，原计划继续生效')
  } catch (reason) { if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '放弃变更失败') }
  finally { saving.value = false }
}



const stageLimit = 50
const allocatedStages = computed(() => hasStageAllocation(stageConfigurationPlan.value?.stages))
const editableStageList = ref<HTMLElement>()
const focusedStageCode = ref('')
function focusStageName() {
  const index = stagesDraft.value.findIndex(s => s.code === focusedStageCode.value)
  const field = editableStageList.value?.querySelectorAll('input')[index]
  field?.focus()
  field?.select()
}
function addStage() {
  if (stagesDraft.value.length >= stageLimit) return
  const code = 'extra-' + createClientUuid().replaceAll('-', '')
  let n = stagesDraft.value.length + 1
  while (stagesDraft.value.some(s => s.name.trim() === '新阶段' + n)) n++
  stagesDraft.value.push({ code, name: '新阶段' + n, ...(allocatedStages.value ? { participatesInDelivery: false } : {}) })
  focusedStageCode.value = code
  void nextTick(focusStageName)
}
function canRemoveStage(stage: ProjectPlanStageDefinition) {
  return !allocatedStages.value || (stage.participatesInDelivery === false && !stage.independentDurationDays)
}
function moveStage(stages: ProjectPlanStageDefinition[], index: number, offset: number) {
  const next = index + offset
  if (next < 0 || next >= stages.length) return
  const [item] = stages.splice(index, 1)
  stages.splice(next, 0, item!)
}
function removeStage(stages: ProjectPlanStageDefinition[], index: number, tasks: Array<{ stage: string }>) {
  if (tasks.some(item => item.stage === stages[index]?.code)) return ElMessage.warning('请先将该阶段的任务分配到其他阶段')
  stages.splice(index, 1)
}
const stageConfigurationContext = computed(() => {
  const owner = stageConfigurationPlan.value
  if (!portfolioMode.value || !owner) return ''
  const code = projectsById.value.get(owner.projectId)?.code
  return [code, owner.auxiliary ? '副计划 · ' + owner.auxiliary.name : '项目计划'].filter(Boolean).join(' · ')
})
const canSaveStages = computed(() => {
  const owner = stageConfigurationPlan.value
  if (!owner || saving.value) return false
  const current = displayedPlans.value.find(item => planKey(item) === planKey(owner))
  return current?.rowVersion === owner.rowVersion && canEditSchedule(current)
})
function openStageConfiguration(owner: ProjectPlan | null | undefined, code = '', append = false) {
  if (!owner || saving.value || !canEditSchedule(owner)) return
  stageConfigurationPlan.value = owner
  stagesDraft.value = JSON.parse(JSON.stringify(owner.stages ?? defaultStages))
  focusedStageCode.value = code
  if (append) addStage()
  stagesDialogOpen.value = true
}
async function saveStageConfiguration() {
  const owner = stageConfigurationPlan.value
  if (!owner || !canSaveStages.value) return
  const names = stagesDraft.value.map(stage => stage.name.trim())
  if (!names.length || names.includes('')) return ElMessage.warning('请填写阶段名称，至少保留一个阶段。')
  if (new Set(names).size !== names.length) return ElMessage.warning('阶段名称不能重复。')
  saving.value = true
  try {
    const reason = isEffective(owner) ? '保存变更草稿阶段配置' : ''
    await saveProjectPlan(owner, { tasks: owner.tasks, stages: stagesDraft.value, changeReason: reason, expectedRowVersion: owner.rowVersion }, props.token)
    stagesDialogOpen.value = false
    ElMessage.success('项目阶段配置已保存')
  } catch (reason) { if (reason !== 'cancel' && reason !== 'close') ElMessage.error(reason instanceof Error ? reason.message : '阶段配置保存失败') }
  finally { saving.value = false }
}

async function reusePlan() {
  if (!reuseForm.sourceProjectId) return ElMessage.warning('请选择来源子项目')
  if (!reuseForm.targetProjectIds.length) return ElMessage.warning('请至少选择一个目标子项目')
  if (saving.value || !canConfirmReuse.value) return ElMessage.warning('项目复用权限或目标计划已变化，请重新选择。')
  if (!reuseForm.changeReason.trim()) return ElMessage.warning('请填写复制原因')
  saving.value = true
  try {
    const saved = await commitPlanUpdate(reuseProjectPlan(rootProject.value.id, { ...reuseForm }, props.token))
    reuseDialogOpen.value = false
    ElMessage.success(`已将计划复制到${saved.length}个子项目；后续计划互相独立`)
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '批量复制计划失败')
  } finally {
    saving.value = false
  }
}

async function syncChildren() {
  if (!plan.value || !canEditSchedule(plan.value) || !isMasterWithChildren.value) return
  saving.value = true
  try {
    await saveProjectPlan(plan.value, { tasks: plan.value.tasks, changeReason: '同步主项目计划到跟随子项目', expectedRowVersion: plan.value.rowVersion, createMissingFollowers: true }, props.token)
    manageDialogOpen.value = false
    syncResultsDialogOpen.value = true
  } catch (reason) {
    ElMessage.error(reason instanceof Error ? reason.message : '同步跟随项目失败')
  } finally { saving.value = false }
}

function openSyncResults() {
  manageDialogOpen.value = false
  syncResultsDialogOpen.value = true
}

function isoDate(date: Date) {
  const year = date.getFullYear()
  return `${year}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`
}

function dateValue(value: string) {
  const [year, month, day] = value.split('-').map(Number)
  return new Date(year, month - 1, day)
}

function isoWeekStart(value: string) {
  const date = dateValue(value)
  const weekday = date.getDay() || 7
  date.setDate(date.getDate() - weekday + 1)
  return isoDate(date)
}

function addDays(value: string, days: number) {
  const date = dateValue(value)
  date.setDate(date.getDate() + days)
  return isoDate(date)
}

function dayDiff(start: string, end: string) {
  return Math.round((dateValue(end).getTime() - dateValue(start).getTime()) / 86_400_000)
}

function formatDayNumber(value: string) {
  return String(dateValue(value).getDate())
}

function formatIsoWeek(value: string) {
  const date = dateValue(value)
  const weekDate = new Date(Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()))
  weekDate.setUTCDate(weekDate.getUTCDate() + 4 - (weekDate.getUTCDay() || 7))
  const yearStart = new Date(Date.UTC(weekDate.getUTCFullYear(), 0, 1))
  const week = Math.ceil((((weekDate.getTime() - yearStart.getTime()) / 86_400_000) + 1) / 7)
  return `W${String(week).padStart(2, '0')}`
}

watch(() => props.singlePlan, singlePlan => { masterPlanMode.value = singlePlan === true })
watch(() => props.project.id, projectId => {
  clearTaskSortDrag()
  closeToolbarPopup()
  fullscreen.value = false
  focusToday.value = false
  taskSortPreview.value = null
  holidayDialogOpen.value = false
  clearTimelineFilters()
  expanded.value = new Set()
  selectedProjectId.value = projectId
  auxiliaryEditor.value = null
  auxiliaryDialogOpen.value = false
  stagesDialogOpen.value = false
  stageConfigurationPlan.value = null
  primaryPlan.value = null
  portfolio.value = null
  inlineEdit.value = null
  taskDialogOpen.value = false
  collapsedStages.value = new Set()
  masterPlanMode.value = props.singlePlan === true
  return load()
}, { immediate: true })
watch(() => props.requestedBaseline ?? props.requestedTodo, target => {
  if (target?.projectId === props.project.id && !loading.value) void load()
})
function refreshAfterWorkControl(event: Event) {
  if ((event as CustomEvent<string>).detail === props.project.id) void load()
}
window.addEventListener('pdm-project-work-control-updated', refreshAfterWorkControl)
onBeforeUnmount(() => window.removeEventListener('pdm-project-work-control-updated', refreshAfterWorkControl))
</script>

<template>
  <section class="pdm-plan-page" :class="{ 'is-plan-fullscreen': fullscreen }" :aria-busy="loading">
    <button v-if="fullscreen && (error || loading)" type="button" class="pdm-secondary-action" @click="fullscreen = false">退出全屏</button>
    <div v-if="error" class="pdm-plan-state is-error"><strong>计划加载失败</strong><span>{{ error }}</span><button type="button" class="pdm-secondary-action" @click="load">重试</button></div>
    <div v-else-if="loading" class="pdm-plan-state pdm-loading-page"><SquareLoader label="正在加载项目计划" /><span class="pdm-loading-copy">正在加载项目计划…</span></div>
    <template v-else>
      <div class="pdm-plan-compact" :class="{ 'is-fullscreen': fullscreen }">
        <strong v-if="fullscreen">{{ project.code }} · {{ project.name }}</strong>
        <span>发货 <b>{{ shippingDate || '未排程' }}</b></span>
        <span>{{ activeStageSummary }}</span>
        <span>{{ progressLabel }} <b>{{ overallProgress }}%</b></span>
        <span>{{ riskSummary }}</span>
        <button v-if="!fullscreen" type="button" class="pdm-text-action" :aria-expanded="summaryOpen" @click="summaryOpen = !summaryOpen">{{ summaryOpen ? '收起指标' : '展开指标' }}</button>
      </div>
      <section v-if="!fullscreen" class="pdm-plan-summary" :class="{ 'is-revealed': summaryOpen }">
        <article class="pdm-plan-shipping-card">
          <div class="pdm-budget__card-heading"><span>项目发货日期</span></div>
          <div class="pdm-budget__card-value"><strong>{{ shippingDate || '未排程' }}</strong></div>
          <div v-if="shippingCountdown" class="pdm-budget__card-caption pdm-plan-shipping-countdown" :class="{ 'is-today': shippingCountdownDays === 0, 'is-overdue': (shippingCountdownDays ?? 0) < 0 }" :aria-label="shippingCountdown">
            <strong><b>{{ Math.abs(shippingCountdownDays ?? 0) }}</b><em v-if="shippingCountdownDays !== 0">天</em></strong>
            <span>{{ (shippingCountdownDays ?? 0) > 0 ? '距发货' : shippingCountdownDays === 0 ? '今日发货' : '已超期' }}</span>
          </div>
        </article>
        <article class="pdm-plan-active-stage-card">
          <div class="pdm-budget__card-heading"><span>{{ portfolioMode ? '当前阶段' : '当前活动阶段' }}</span></div>
          <div class="pdm-budget__card-value">
            <strong class="pdm-plan-active-stage-card__value"><i class="pdm-plan-stage-dot" :class="hasEffectivePlans ? stageTone(activeStage) : 'is-neutral'" /><span :title="activeStageSummary">{{ activeStageSummary }}</span></strong>
          </div>
          <div v-if="activeStageCountdown" class="pdm-budget__card-caption pdm-plan-shipping-countdown" :class="{ 'is-today': activeStageCountdownDays === 0, 'is-overdue': (activeStageCountdownDays ?? 0) < 0 }" :aria-label="activeStageCountdown">
            <strong><b>{{ Math.abs(activeStageCountdownDays ?? 0) }}</b><em v-if="activeStageCountdownDays !== 0">天</em></strong>
            <span>{{ (activeStageCountdownDays ?? 0) > 0 ? '距当前节点' : activeStageCountdownDays === 0 ? '当前节点到期' : '当前节点已超期' }}</span>
          </div>
        </article>
        <article>
          <div class="pdm-budget__card-heading"><span>{{ progressLabel }}</span></div>
          <div class="pdm-budget__card-value">
            <strong>{{ overallProgress }}%</strong>
            <div class="pdm-plan-progress"><i :style="{ width: `${overallProgress}%` }" /></div>
          </div>
        </article>
        <article>
          <div class="pdm-budget__card-heading"><span>计划风险</span></div>
          <div class="pdm-budget__card-value"><strong>{{ riskSummary }}</strong></div>
        </article>
        <article>
          <div class="pdm-budget__card-heading"><span>计划基线</span></div>
          <div class="pdm-budget__card-value"><strong>{{ plan?.baselineVersion ? `V${plan.baselineVersion}` : '未设置' }}</strong></div>
        </article>
        <article class="pdm-budget__editable-card" role="button" tabindex="0" aria-label="查看阶段进度详情" @click="stageProgressDialogOpen = true" @keydown.enter="stageProgressDialogOpen = true" @keydown.space.prevent="stageProgressDialogOpen = true">
          <div class="pdm-budget__card-heading"><span>阶段进度</span></div>
          <div class="pdm-budget__card-value"><strong>{{ stageCount ? `${completedStageCount} / ${stageCount}` : '暂无计划' }}</strong></div>
        </article>
      </section>

      <section class="pdm-plan-panel">
        <header ref="planToolbar" class="pdm-plan-toolbar" @keydown.esc="closeToolbarOnEscape">
          <div v-if="portfolioMode" class="pdm-plan-view-tabs"><strong>项目计划（{{ displayedPlans.length }}）</strong></div>
          <div v-if="displayedPlans.length" class="pdm-plan-filter-group">
            <button type="button" class="pdm-secondary-action pdm-plan-toolbar-toggle" :aria-expanded="toolbarPopup === 'filters'" @click="toggleToolbarPopup('filters')">
              {{ toolbarPopup === 'filters' ? '收起筛选' : hasTimelineFilters ? '已筛选' : '筛选' }}<ChevronDown :size="13" />
            </button>
            <div class="pdm-plan-filters" :class="{ 'is-revealed': toolbarPopup === 'filters' }" role="group" aria-label="甘特图任务筛选">
              <el-select v-model="timelineStageFilter" aria-label="筛选阶段" placeholder="全部阶段" multiple filterable clearable><el-option v-for="name in timelineStageOptions" :key="name" :label="name" :value="name" /></el-select>
              <UserSelect v-model="timelineAssigneeFilter" aria-label="筛选责任人" placeholder="全部责任人" multiple filterable clearable><el-option v-for="person in timelineAssigneeOptions" :key="person.value" :label="person.label" :value="person.value" /></UserSelect>
              <button v-if="hasTimelineFilters" type="button" class="pdm-secondary-action" @click="clearTimelineFilters">清空筛选</button>
              <small role="status"><template v-if="taskSortPreview">正在保存任务顺序…</template><template v-else-if="hasTimelineFilters">匹配 {{ matchingPlanTasks.length }} / {{ planTaskEntries.length }} 项任务</template><template v-else>{{ planTaskEntries.length }} 项任务</template></small>
            </div>
          </div>
          <div class="pdm-plan-toolbar__right">
            <div class="pdm-plan-action-group">
              <button type="button" class="pdm-secondary-action pdm-plan-toolbar-toggle" :aria-expanded="toolbarPopup === 'actions'" @click="toggleToolbarPopup('actions')">
                计划操作<ChevronDown :size="13" />
              </button>
              <div class="pdm-plan-toolbar__actions" :class="{ 'is-revealed': toolbarPopup === 'actions' }" @click="onToolbarAction">
                <button v-if="!portfolioMode && canStartChange" type="button" class="pdm-secondary-action pdm-danger-action" :disabled="saving" @click="openChangeRequest">变更计划</button>
                <button v-if="!portfolioMode && ownsDisplayedPlan && plan?.changeRequest" type="button" class="pdm-secondary-action" @click="changeReviewOpen = true">变更申请记录</button>
                <button v-if="!portfolioMode && canAbandonChange" type="button" class="pdm-secondary-action" :disabled="saving" @click="abandonChangeDraft">放弃变更</button>
                <button v-if="!portfolioMode && canSubmitBaseline" type="button" class="pdm-primary-action" :disabled="saving" @click="submitBaseline">提交基线</button>
                <button v-if="portfolioMode && !project.parentProjectId" type="button" class="pdm-primary-action" data-pdm-primary @click="masterPlanMode = true">编辑主计划</button>
                <button v-if="portfolioMode && project.parentProjectId && plan" type="button" class="pdm-primary-action" @click="masterPlanMode = true">编辑项目计划</button>
                <button v-if="auxiliaryEditor && !isEffective(plan) && canEditSchedule(plan)" type="button" class="pdm-secondary-action" @click="openAuxiliaryDialog(auxiliaryEditor)">副计划信息</button>
                <button v-if="portfolioMode && isMasterWithChildren && (managedChildPlans.length || plan?.childSyncResults?.length || canEditSchedule(plan))" type="button" class="pdm-secondary-action" @click="manageDialogOpen = true">编辑子计划</button>
                <ElDropdown trigger="click" @command="closeToolbarPopup">
                  <button type="button" class="pdm-secondary-action">更多操作</button>
                  <template #dropdown>
                    <ElDropdownMenu>
                      <ElDropdownItem v-if="auxiliaryChoices.length" :disabled="saving || loading" @click="openAuxiliaryDialog()">新建副计划</ElDropdownItem>
                      <ElDropdownItem :disabled="saving || !canDeleteDisplayedPlan" :title="deleteDisabledReason || (isEffective(plan) ? '删除现行计划和变更草稿' : '删除未生效计划')" @click="openToolbarDelete">删除计划</ElDropdownItem>
                      <ElDropdownItem v-if="canReusePlan" :disabled="sourceProjectOptions.length === 0" @click="openReuse">复制计划</ElDropdownItem>
                      <ElDropdownItem v-if="canManageTemplates" @click="templatesDrawerOpen = true"><Settings :size="14" />计划模板</ElDropdownItem>
                      <ElDropdownItem :disabled="!rootExportPlan && !childExportOptions.length" v-if="projectExport && !auxiliaryEditor" @click="openExportDialog"><Download :size="14" />导出计划</ElDropdownItem>
                      <ElDropdownItem @click="openHolidays">假期</ElDropdownItem>
                    </ElDropdownMenu>
                  </template>
                </ElDropdown>
                <button type="button" class="pdm-secondary-action" :disabled="loading || saving || savingHolidays" @click="load"><RefreshCw :size="14" />刷新</button>
                <button v-if="!portfolioMode && (auxiliaryEditor || !project.parentProjectId || portfolio?.auxiliaryPlans?.length)" type="button" class="pdm-secondary-action" :disabled="saving" @click="showOverview">{{ !auxiliaryEditor && isMasterWithChildren ? '查看子项目汇总' : '返回计划列表' }}</button>
                <button v-if="!portfolioMode && canGeneratePlan" type="button" class="pdm-primary-action" :data-pdm-primary="plan ? null : true" @click="openGenerate()"><Calendar :size="14" />{{ plan ? '重新生成' : '生成初始计划' }}</button>
                <label v-if="hasVisibleBaseline" class="pdm-plan-switch"><input v-model="showBaseline" type="checkbox">显示基线</label>
                <label class="pdm-plan-switch"><input v-model="showNonWorkingDays" aria-label="显示假期" type="checkbox">显示假期</label>
                <div v-if="displayedPlans.length" class="pdm-plan-scale">
                  <button type="button" class="pdm-secondary-action" @click="changeScale('week')">全计划</button>
                  <button type="button" class="pdm-secondary-action" :aria-pressed="focusToday" @click="changeScale('day', true)">定位今天</button>
                </div>
                <button v-if="!portfolioMode && canEditSchedule(plan)" type="button" class="pdm-secondary-action" @click="shiftPlan">批量调整</button>
                <template v-if="showGanttTaskActions">
                  <button type="button" class="pdm-secondary-action" :disabled="saving || (plan?.stages?.length ?? 0) >= stageLimit" @click="openStageConfiguration(plan, '', true)">新增阶段</button>
                  <button type="button" class="pdm-secondary-action" :disabled="saving" @click="openStageConfiguration(plan)">阶段配置</button>
                </template>
                <button v-if="!portfolioMode && ownsDisplayedPlan" type="button" class="pdm-secondary-action" @click="openVersions"><History :size="14" />版本对比</button>
              </div>
            </div>
            <div class="pdm-plan-view-actions" @click="closeToolbarPopup">
              <div class="pdm-plan-zoom pdm-tabs" aria-label="甘特图缩放"><button v-for="item in ([['month','月'],['week','周'],['day','日']] as const)" :key="item[0]" :class="{ 'is-active': zoom === item[0] }" :aria-pressed="zoom === item[0]" @click="changeScale(item[0])">{{ item[1] }}</button></div>
              <button type="button" class="pdm-secondary-action pdm-plan-fullscreen" :aria-pressed="fullscreen" :title="fullscreen ? '退出全屏（Esc）' : '全屏显示甘特图'" @click="fullscreen = !fullscreen">
                <svg aria-hidden="true" width="14" height="14" viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path :d="fullscreen ? 'M2 7h5V2M18 7h-5V2M2 13h5v5M18 13h-5v5' : 'M2 7V2h5M18 7V2h-5M2 13v5h5M18 13v5h-5'" /></svg>
                {{ fullscreen ? '退出全屏' : '全屏' }}
              </button>
            </div>
          </div>
        </header>

        <div v-if="auxiliaryEditor?.auxiliary" class="pdm-plan-edit-hint pdm-plan-auxiliary-info">
          <strong>{{ projectsById.get(auxiliaryEditor.projectId)?.code }} · 副计划 · {{ auxiliaryEditor.auxiliary.name }}</strong>
          <span>负责人 {{ displayUserName(auxiliaryEditor.auxiliary.owner, '待分配') }}</span>
          <span v-if="auxiliaryEditor.auxiliary.notes">{{ auxiliaryEditor.auxiliary.notes }}</span>
          <span v-if="!auxiliaryEditor.tasks.length">点击阶段左侧的加号新增任务</span>
        </div>
        <div v-if="inheritedParentPlan" class="pdm-plan-edit-hint is-inherited">当前子项目未建立独立计划，正在只读使用主项目 {{ rootProject.code }} · {{ rootProject.name }} 的计划；如需单独排期，请由项目经理在主项目“子项目计划”中设置。</div>
        <div v-if="!portfolioMode && editingChangeDraft" class="pdm-plan-edit-hint is-change-draft"><strong>正在编辑变更草稿</strong>：原计划继续用于生产、提醒和进度统计；可多次保存，提交新基线后才会替换。已完成任务不可改排期。</div>
        <div v-if="project.parentProjectId && plan && !plan.auxiliary && !inheritedParentPlan" class="pdm-plan-edit-hint">{{ followsPlan(plan, rootPortfolioItem?.plan) ? '跟随主项目基线。单独调整排期时，可提交独立基线。' : '独立计划，单独提交与维护基线。' }}</div>

        <div v-if="visibleTimelineRows.length" ref="ganttShell" class="pdm-gantt-shell" @scroll="inspectedRow = null" @dragleave="leaveTaskSortArea">
          <div :key="infoLayout + showGanttTaskActions" class="pdm-gantt-table"
            :class="{ 'is-info-collapsed': infoColumnsCollapsed, 'is-narrow': narrowInfo, 'has-task-actions': showGanttTaskActions, 'is-wide-detail': infoWidth > shellWidth - 130 }"
            :style="{ '--info-width': defaultInfoWidth + 'px', '--action-width': ganttActionColumnWidth + 'px', minWidth: (infoWidth + timelineWidth) + 'px' }"
            @mouseleave="inspectedRow = null">
            <div ref="infoHead" class="pdm-gantt-head pdm-gantt-info-head" @mouseenter="inspectedRow = null">
              <span v-if="showGanttTaskActions" class="pdm-gantt-action-head" aria-label="任务操作"><Settings :size="14" /></span>
              <span class="pdm-gantt-head-primary"><button v-if="stageKeys.length" type="button" class="pdm-gantt-head-icon" :aria-label="allStagesCollapsed ? '展开全部阶段' : '收起全部阶段'" :title="allStagesCollapsed ? '展开全部阶段' : '收起全部阶段'" @click.stop="toggleAllStages"><component :is="allStagesCollapsed ? ListTree : ListCollapse" :size="15" /></button>项目 / 任务</span>
              <span v-if="!infoColumnsCollapsed">阶段</span><span v-if="!narrowInfo">责任人</span><span v-if="!narrowInfo">进度</span><span v-if="!infoColumnsCollapsed">计划日期</span><span v-if="!infoColumnsCollapsed">工期</span><span v-if="!infoColumnsCollapsed">完成日期</span>
              <button type="button" class="pdm-gantt-head-icon" :aria-label="infoColumnsCollapsed ? '展开信息列' : '折叠信息列'" :title="infoColumnsCollapsed ? '展开信息列' : '折叠信息列'" :aria-pressed="infoColumnsCollapsed" @click.stop="infoColumnsCollapsed = !infoColumnsCollapsed"><component :is="infoColumnsCollapsed ? PanelLeftOpen : PanelLeftClose" :size="15" /></button>
            </div>
            <div class="pdm-gantt-head pdm-gantt-timeline-head" @mouseenter="inspectedRow = null" :style="{ width: `${timelineWidth}px` }">
              <span v-for="marker in showNonWorkingDays ? calendarMarkers : []" :key="`head-${marker.date}`" class="pdm-gantt-calendar-shade is-header" :class="`is-${marker.tone}`" :title="marker.title" :style="{ left: `${marker.left}px`, width: `${Math.max(marker.width, 1)}px` }" />
              <span v-for="band in yearBands" :key="band.key" class="pdm-gantt-calendar-band is-year" :title="band.label" :style="{ left: `${band.left}px`, width: `${band.width}px` }"><span>{{ band.label }}</span></span>
              <span v-for="band in monthBands" :key="band.key" class="pdm-gantt-calendar-band is-month" :title="band.label" :style="{ left: `${band.left}px`, width: `${band.width}px` }"><span>{{ band.label }}</span></span>
              <span v-for="tick in ticks" :key="tick.date" class="pdm-gantt-tick" :class="{ 'is-first': tick.left === 0, 'is-week': zoom === 'week' }" :title="`${tick.date} ～ ${tick.endDate}`" :style="{ left: `${tick.left}px`, width: `${tick.width}px` }">
                <template v-if="zoom === 'week'"><span class="pdm-gantt-tick__week">{{ formatIsoWeek(tick.date) }}</span><time class="pdm-gantt-tick__week-start" :datetime="tick.date">{{ formatDayNumber(tick.date) }}</time></template>
                <time v-else class="pdm-gantt-tick__date" :datetime="tick.date">{{ formatDayNumber(tick.date) }}</time>
              </span>
              <span v-if="todayLeft >= 0 && todayLeft <= timelineWidth" class="pdm-gantt-today is-header" :title="todayDate" :style="{ left: `${todayLeft}px` }"><b class="pdm-gantt-today__label" :style="markerOffset(todayLeft, shippingDateLeft)">今天</b></span>
              <span v-if="shippingDateLeft >= 0 && shippingDateLeft <= timelineWidth" class="pdm-gantt-shipping is-header" :title="`项目发货日期：${shippingDate}`" :style="{ left: `${shippingDateLeft}px` }"><b class="pdm-gantt-shipping__label" :style="markerOffset(shippingDateLeft, todayLeft, true)">发货</b></span>
            </div>
            <template v-for="row in visibleTimelineRows" :key="row.key">
              <div role="button" tabindex="0" class="pdm-gantt-info-row" @mouseenter="inspectRow(row)" @focusin="inspectRow(row)" :class="{ 'is-project': !row.task && !row.isStage, 'is-stage': row.isStage, 'is-task': Boolean(row.task), 'is-sortable': canDragTaskRow(row), 'is-child': row.level > 0 }" :style="{ '--gantt-indent': `${6 + row.level * (narrowInfo ? 5 : 12)}px` }" :aria-expanded="row.isStage ? !collapsedStages.has(row.key) : !row.task && row.plan ? expanded.has(planKey(row.plan)) : undefined" :draggable="canDragTaskRow(row)" @dragstart="startTaskSortDrag($event, row)" @dragend="clearTaskSortDrag" @dragover="dragOverTaskRow($event, row)" @drop="dropTaskRow($event, row)" @keydown.enter.self.prevent="row.isStage ? toggleStage(row.key) : row.task ? openTask(row) : toggleExpanded(row)" @keydown.space.self.prevent="row.isStage ? toggleStage(row.key) : row.task ? openTask(row) : toggleExpanded(row)" @click="row.isStage ? toggleStage(row.key) : row.task ? openTask(row) : toggleExpanded(row)">
                <span v-if="showGanttTaskActions" class="pdm-gantt-action-cell">
                  <button v-if="row.isStage && canEditSchedule(row.plan)" type="button" :aria-label="`在${row.name}新增自定义任务`" :title="`在${row.name}新增自定义任务`" @click.stop="addCustomTask(row)"><Plus :size="14" /></button>
                  <button v-else-if="row.task && canEditSchedule(row.plan)" type="button" class="pdm-gantt-delete-task" :aria-label="`删除任务${row.name}`" title="删除任务" :disabled="saving || !canDeleteTimelineTask(row)" @click.stop="deleteTimelineTask(row)"><Trash2 :size="12" /></button>
                </span>
                <span class="pdm-gantt-name">
                  <component :is="(row.isStage ? !collapsedStages.has(row.key) : expanded.has(planKey(row.plan))) ? ChevronDown : ChevronRight" v-if="!row.task && row.plan" :size="13" />
                  <i v-else class="pdm-gantt-indent" />
                  <button v-if="!row.task && !row.isStage && row.plan?.auxiliary" type="button" class="pdm-text-action pdm-auxiliary-link"
                    :aria-label="'打开副计划 ' + row.name" :title="row.code + ' · ' + row.name + ' · ' + displayUserName(row.plan.auxiliary.owner, '待分配')"
                    :disabled="saving" @click.stop="editAuxiliary(row.plan)"><strong>{{ row.code }}</strong><small>{{ row.name }}</small></button>
                  <span v-else-if="!row.task && !row.isStage"><strong :title="row.code">{{ row.code }}</strong><small :title="row.name">{{ row.name }}</small></span>
                  <span v-else-if="row.isStage && canEditSchedule(row.plan)">
                    <button type="button" class="pdm-text-action pdm-stage-rename" :aria-label="'修改阶段名称 ' + row.name"
                      :disabled="saving" :title="row.name + ' · 点击改名'" @click.stop="openStageConfiguration(row.plan, row.stage)">
                      <strong>{{ row.name }}</strong><Pencil :size="11" />
                    </button>
                    <small>{{ row.taskCount }} 项任务</small>
                  </span>
                  <span v-else><strong :title="row.name">{{ row.name }}</strong><small v-if="row.isStage">{{ row.taskCount }} 项任务</small></span>
                  <em v-if="row.isLagging || row.isAtRisk" :class="row.isLagging ? 'is-lagging' : 'is-risk'">{{ row.isLagging ? '滞后' : '风险' }}</em>
                </span>
                <span v-if="!infoColumnsCollapsed">
                  <span class="pdm-gantt-stage-cell" :class="{ 'is-current': rowStageIsCurrent(row) }" :title="rowStageLabel(row)">{{ rowStageLabel(row) }}</span>
                  <small v-if="row.followingCount" class="pdm-gantt-followers" title="可在「编辑子计划」中查看跟随的子项目">{{ row.followingCount }} 个子项目跟随</small>
                </span>
                <span v-if="!narrowInfo">
                  <template v-if="infoColumnsCollapsed && !row.task && !row.isStage">
                    <span class="pdm-gantt-stage-cell" :class="{ 'is-current': rowStageIsCurrent(row) }" :title="rowStageLabel(row)">{{ rowStageLabel(row) }}</span>
                    <small v-if="row.followingCount" class="pdm-gantt-followers">{{ row.followingCount }} 个子项目跟随</small>
                  </template>
                  <button v-else-if="row.task && canEditSchedule(row.plan)" type="button" class="pdm-gantt-cell-edit" :aria-label="`编辑${row.name}责任人`" :disabled="saving" @click.stop="beginInlineEdit(row, 'assignee')"><PersonName :name="displayUserName(row.task.assignee, '待分配')" /></button>
                  <span v-else><PersonName :name="row.task ? displayUserName(row.task.assignee, '待分配') : '—'" /></span>
                  <div v-if="inlineEdit?.row.key === row.key && inlineEdit.field === 'assignee'" class="pdm-gantt-inline-editor" @click.stop @keydown.stop>
                    <UserSelect v-model="inlineEdit.assignee" aria-label="行内责任人" filterable clearable :loading="assigneesLoading"><el-option v-for="person in assigneeOptions(inlineEdit.assignee)" :key="person.username" :label="person.displayName" :value="person.username" :disabled="person.disabled" /></UserSelect>
                    <div><button type="button" :disabled="saving" @click="inlineEdit = null">取消</button><button type="button" :disabled="saving" @click="saveInlineEdit">保存责任人</button></div>
                  </div>
                </span>
                <span v-if="!narrowInfo" :class="{ 'is-lagging': row.isLagging, 'is-risk': row.isAtRisk }">{{ row.completion }}%</span>
                <span v-if="!infoColumnsCollapsed">
                  <button v-if="row.task && canEditSchedule(row.plan)" type="button" class="pdm-gantt-cell-edit pdm-gantt-date-lines" :aria-label="`编辑${row.name}计划日期`" :disabled="saving" @click.stop="beginInlineEdit(row, 'dates')"><time :datetime="row.start">{{ row.start }}</time> ~ <time :datetime="row.finish">{{ row.finish }}</time></button>
                  <span v-else-if="row.start" class="pdm-gantt-date-lines"><time :datetime="row.start">{{ row.start }}</time> ~ <time :datetime="row.finish">{{ row.finish }}</time></span><span v-else>—</span>
                  <div v-if="inlineEdit?.row.key === row.key && inlineEdit.field === 'dates'" class="pdm-gantt-inline-editor is-dates" @click.stop @keydown.stop>
                    <el-date-picker v-model="inlineEdit.dates" aria-label="行内计划日期区间" type="daterange" value-format="YYYY-MM-DD" range-separator="-" start-placeholder="开始日期" end-placeholder="完成日期" :clearable="false" />
                    <div><button type="button" :disabled="saving" @click="inlineEdit = null">取消</button><button type="button" :disabled="saving" @click="saveInlineEdit">保存日期</button></div>
                  </div>
                </span>
                <span v-if="!infoColumnsCollapsed">
                  <button v-if="row.task && !row.isMilestone && canEditSchedule(row.plan)" type="button" class="pdm-gantt-cell-edit" :aria-label="`编辑${row.name}工期`" :disabled="saving" @click.stop="beginInlineEdit(row, 'duration')">{{ rowDuration(row) }}天</button>
                  <span v-else>{{ rowDuration(row) === null ? '—' : `${rowDuration(row)}天` }}</span>
                  <div v-if="inlineEdit?.row.key === row.key && inlineEdit.field === 'duration'" class="pdm-gantt-inline-editor is-duration" @click.stop @keydown.stop>
                    <label>工期（自然日）<el-input-number v-model="inlineEdit.duration" aria-label="行内工期" :min="1" :max="3650" :precision="0" /></label>
                    <small>开始日期不变，结束日期按工期自动调整。</small>
                    <div><button type="button" :disabled="saving" @click="inlineEdit = null">取消</button><button type="button" :disabled="saving" @click="saveInlineEdit">保存工期</button></div>
                  </div>
                </span>
                <span v-if="!infoColumnsCollapsed">
                  <button v-if="canReportProgress(row) && row.actualFinish" type="button" class="pdm-gantt-cell-edit" :aria-label="`编辑${row.name}完成日期`" :disabled="saving" @click.stop="beginInlineEdit(row, 'actualFinish')">{{ row.actualFinish }}</button>
                  <button v-else-if="canReportProgress(row)" type="button" class="pdm-gantt-cell-edit is-complete" :aria-label="`完成${row.name}`" :title="`完成日期未填写：点击按今天（${todayDate}）记录并标记100%完成`" :disabled="saving" @click.stop="completeTaskToday(row)">完成</button>
                  <span v-else :title="row.isStage ? '全部子任务完成后，显示最晚的实际完成日期' : ''">{{ row.actualFinish || '—' }}</span>
                  <div v-if="inlineEdit?.row.key === row.key && inlineEdit.field === 'actualFinish'" class="pdm-gantt-inline-editor is-actual-finish" @click.stop @keydown.stop>
                    <label>实际开始<el-date-picker v-model="inlineEdit.actualStart" :disabled-date="futureActualDate" aria-label="行内实际开始日期" type="date" value-format="YYYY-MM-DD" /></label>
                    <label>完成日期<el-date-picker v-model="inlineEdit.actualFinish" :disabled-date="futureActualDate" aria-label="行内完成日期" type="date" value-format="YYYY-MM-DD" :clearable="false" /></label>
                    <small>保存即标记100%完成。未填写实际开始时，按完成当天记录；可在上方调整。</small>
                    <div><button type="button" :disabled="saving" @click="inlineEdit = null">取消</button><button type="button" :disabled="saving || !inlineEdit.actualFinish" @click="saveInlineEdit">保存完成日期</button></div>
                  </div>
                </span>
                <span class="pdm-gantt-row-control" aria-hidden="true" />
              </div>
              <div class="pdm-gantt-timeline-row" role="group" :aria-label="row.name" @pointerdown.self="suppressBarClick = false" @mouseenter="inspectRow(row)" :class="{ 'is-project': !row.task && !row.isStage, 'is-stage': row.isStage }" :style="{ width: `${timelineWidth}px` }" @dragover="dragOverTaskRow($event, row)" @drop="dropTaskRow($event, row)" @click="selectBar(row, $event)">
                <span v-for="marker in showNonWorkingDays ? calendarMarkers : []" :key="`${row.key}-calendar-${marker.date}`" aria-hidden="true" class="pdm-gantt-calendar-shade" :class="`is-${marker.tone}`" :style="{ left: `${marker.left}px`, width: `${Math.max(marker.width, 1)}px` }" />
                <span v-for="tick in ticks" :key="`${row.key}-${tick.date}`" class="pdm-gantt-gridline" :style="{ left: `${tick.left}px` }" />
                <span v-if="todayLeft >= 0 && todayLeft <= timelineWidth" class="pdm-gantt-today" :style="{ left: `${todayLeft}px` }" />
                <span v-if="shippingDateLeft >= 0 && shippingDateLeft <= timelineWidth" class="pdm-gantt-shipping" :title="`项目发货日期：${shippingDate}`" :style="{ left: `${shippingDateLeft}px` }" />
                <span v-if="showBaseline" class="pdm-gantt-baseline" :style="baselineStyle(row)" />
                <span class="pdm-gantt-bar" :class="{ 'is-draggable': row.task && canEditSchedule(row.plan) && !saving, 'is-stage': row.isStage, 'is-stage-adjustable': row.isStage && canResizeStage(row.plan) && !saving, 'is-dragging': barDrag?.row.key === row.key, 'is-project': !row.task && !row.isStage, 'is-milestone': row.isMilestone, 'is-lagging': row.isLagging, 'is-risk': row.isAtRisk, 'is-neutral': !isEffective(row.plan) || row.plan?.changeDraftSource }" :style="rowBarStyle(row)" @pointerdown.stop="startBarDrag($event, row)" @pointermove="moveBarDrag" @pointerup="finishBarDrag" @pointercancel="cancelBarDrag" @lostpointercapture="cancelBarDrag">
                  <button v-if="row.isStage ? canResizeStageEdge(row, 'resize-start') && !saving : row.task && !row.isMilestone && canEditSchedule(row.plan) && !saving" type="button" class="pdm-gantt-resize-handle is-start" :class="{ 'is-stage-handle': row.isStage }" :aria-label="row.isStage ? `拖动调整${row.name}阶段开始边界` : `拖动调整${row.name}开始日期`" @click.stop @pointerdown.stop="startBarDrag($event, row, 'resize-start')" @dblclick.stop />
                  <template v-if="!row.isMilestone">
                    <i class="pdm-gantt-bar__fill" aria-hidden="true" />
                    <b>{{ row.completion }}%</b>
                  </template>
                  <button v-if="row.isStage ? canResizeStageEdge(row, 'resize-finish') && !saving : row.task && !row.isMilestone && canEditSchedule(row.plan) && !saving" type="button" class="pdm-gantt-resize-handle is-finish" :class="{ 'is-stage-handle': row.isStage }" :aria-label="row.isStage ? `拖动调整${row.name}阶段结束边界` : `拖动调整${row.name}结束日期`" @click.stop @pointerdown.stop="startBarDrag($event, row, 'resize-finish')" @dblclick.stop />
                </span>
              </div>
            </template>
          </div>
        </div>
        <div v-else-if="hasTimelineFilters" class="pdm-plan-empty" role="status"><h2>暂无符合筛选条件的任务</h2><p>请调整阶段或责任人，或清空筛选后查看全部任务。</p><button type="button" class="pdm-secondary-action" @click="clearTimelineFilters">清空筛选</button></div>
        <div v-else class="pdm-plan-empty">
          <Calendar :size="42" />
          <h2>{{ project.parentProjectId ? '主项目尚未建立计划' : '尚未建立项目计划' }}</h2>
          <p>{{ project.parentProjectId ? '子项目不单独创建初始计划，请返回主项目建立计划；建立后本页默认只读使用主项目计划。' : portfolioMode ? '请先编辑并建立主项目计划；子项目默认跟随主计划，特殊子项目可在“子项目计划”中单独设置。' : '按模板比例和前置关系生成初始计划，之后可持续调整并保留版本。' }}</p>
          <button v-if="!portfolioMode && canGeneratePlan" type="button" class="pdm-primary-action" data-pdm-primary @click="openGenerate()">生成初始计划</button>
        </div>
        <footer class="pdm-plan-legend">
          <template v-if="inspectedRow">
            <strong>{{ inspectedRow.name }}</strong>
            <span v-if="inspectedRow.task">{{ displayUserName(inspectedRow.task.assignee, '待分配') }}</span>
            <span v-if="inspectedRow.start">计划 {{ inspectedRow.start }} 至 {{ inspectedRow.finish }}</span>
            <span>{{ inspectedRow.completion }}%</span>
            <b :class="{ 'is-lagging': inspectedRow.isLagging, 'is-risk': inspectedRow.isAtRisk }">{{ inspectStatus(inspectedRow) }}</b>
            <span v-if="inspectedRow.actualFinish">完成 {{ inspectedRow.actualFinish }}</span>
            <span v-if="showBaseline && inspectedRow.baselineStart">基线 {{ inspectedRow.baselineStart }} 至 {{ inspectedRow.baselineFinish }}</span>
            <span v-if="inspectedRow.followingCount">{{ inspectedRow.followingCount }} 个子项目跟随</span>
          </template>
          <template v-else>
            <span><i class="is-plan" />当前计划</span><span v-if="showBaseline && hasVisibleBaseline"><i class="is-baseline" />冻结基线</span><span><i class="is-progress" />实际完成</span><span><i class="is-today" />今天</span><span><i class="is-shipping" />发货日</span>
            <small>工期按自然日计算，阶段允许交叉，显式前置关系联动。</small>
          </template>
        </footer>
      </section>
    </template>

    <el-dialog v-model="auxiliaryDialogOpen" :title="editingDetails ? '副计划信息' : '新建副计划'" width="min(480px, 94vw)" append-to-body destroy-on-close :close-on-click-modal="false">
      <el-form class="pdm-auxiliary-form" label-position="top" @submit.prevent="saveAuxiliaryDetails">
        <el-form-item label="归属项目" required>
          <el-select v-model="auxiliaryForm.projectId" aria-label="归属项目" filterable placeholder="搜索项目号或名称" @change="auxiliaryForm.owner = ''">
            <el-option v-for="item in auxiliaryChoices" :key="item.id" :value="item.id" :label="item.code + ' · ' + item.name" />
          </el-select>
        </el-form-item>
        <el-form-item label="副计划名称" required><el-input v-model="auxiliaryForm.name" aria-label="副计划名称" maxlength="80" placeholder="例如客户整改计划" /></el-form-item>
        <el-form-item v-if="!editingDetails" label="创建方式">
          <el-radio-group v-model="auxiliaryForm.mode">
            <el-radio value="blank">空白创建</el-radio>
            <el-radio value="copy">复制归属项目计划</el-radio>
            <el-radio value="template">使用模板</el-radio>
          </el-radio-group>
          <small v-if="auxiliaryForm.mode === 'copy'">复制排期和可用责任人，实际进度从零开始。</small>
        </el-form-item>
        <template v-if="useAuxiliaryTemplate">
          <el-form-item label="计划模板" required>
            <el-select v-model="auxiliaryForm.templateId" aria-label="副计划模板" placeholder="选择计划模板" :disabled="!auxiliaryTarget" no-data-text="暂无可用模板">
              <el-option v-for="item in auxiliaryTemplates" :key="item.id" :value="item.id" :label="item.name" />
            </el-select>
          </el-form-item>
          <div class="pdm-plan-form__grid">
            <el-form-item label="计划开始日期" required>
              <el-date-picker v-model="auxiliaryForm.startDate" type="date" value-format="YYYY-MM-DD" aria-label="副计划开始日期" />
            </el-form-item>
            <el-form-item label="交付总工期（自然日）" required>
              <el-input-number v-model="auxiliaryForm.totalDurationDays" aria-label="副计划交付总工期" :min="1" :max="3650" :precision="0" />
            </el-form-item>
          </div>
          <small>交付后阶段按模板另排。副计划独立跟踪，不触发主计划业务流程。</small>
        </template>
        <el-form-item label="计划负责人">
          <UserSelect v-model="auxiliaryForm.owner" aria-label="计划负责人" filterable clearable :loading="assigneesLoading" placeholder="选择负责人">
            <el-option v-for="person in assigneeOptions(auxiliaryForm.owner)" :key="person.username" :label="person.displayName" :value="person.username" :disabled="person.disabled" />
          </UserSelect>
        </el-form-item>
        <el-form-item label="备注"><el-input v-model="auxiliaryForm.notes" type="textarea" aria-label="副计划备注" :rows="2" maxlength="500" /></el-form-item>
      </el-form>
      <template #footer>
        <button type="button" class="pdm-secondary-action" :disabled="saving" @click="auxiliaryDialogOpen = false">取消</button>
        <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="!canSaveAuxiliary" @click="saveAuxiliaryDetails">{{ editingDetails ? '保存' : '创建副计划' }}</button>
      </template>
    </el-dialog>

    <el-dialog v-model="holidayDialogOpen" title="项目假期" width="min(720px, 96vw)" destroy-on-close :close-on-click-modal="!savingHolidays" :close-on-press-escape="!savingHolidays" :show-close="!savingHolidays">
      <div class="pdm-plan-form">
        <p>共享日历继续标记法定节假日、调休和周日。手动调整只用于当前计划的甘特图标记，工期仍按自然日计算。</p>
        <el-table :data="holidayDraft" max-height="380" empty-text="暂无手动设置的假期">
          <el-table-column label="日期区间" width="265" align="center">
            <template #default="{ row }">
              <el-date-picker v-model="row.dates" style="width: 100%; max-width: 100%" aria-label="假期日期区间" type="daterange" value-format="YYYY-MM-DD" range-separator="至" start-placeholder="开始日期" end-placeholder="结束日期" unlink-panels :clearable="false" :disabled="!canEditHolidays || savingHolidays" />
            </template>
          </el-table-column>
          <el-table-column label="说明" min-width="150" align="center">
            <template #default="{ row }"><el-input v-model="row.name" aria-label="假期说明" maxlength="60" :disabled="!canEditHolidays || savingHolidays" /></template>
          </el-table-column>
          <el-table-column label="类型" width="105" align="center">
            <template #default="{ row }"><select v-model="row.isOffDay" aria-label="假期类型" :disabled="!canEditHolidays || savingHolidays"><option :value="true">假期</option><option :value="false">工作日</option></select></template>
          </el-table-column>
          <el-table-column v-if="canEditHolidays" label="操作" width="90" align="center">
            <template #default="{ $index }"><button type="button" class="pdm-text-action" :disabled="savingHolidays" @click="holidayDraft.splice($index, 1)">移除</button></template>
          </el-table-column>
        </el-table>
        <el-alert v-if="holidayError" type="error" :closable="false" :title="holidayError" />
      </div>
      <template #footer>
        <button v-if="canEditHolidays" type="button" class="pdm-primary-action" :disabled="savingHolidays || holidayDraft.length >= maxHolidayDays" @click="holidayDraft.push({ dates: null, name: '', isOffDay: true })">新增</button>
        <button type="button" class="pdm-secondary-action" :disabled="savingHolidays" @click="holidayDialogOpen = false">{{ canEditHolidays ? '取消' : '关闭' }}</button>
        <button v-if="canEditHolidays" type="button" class="pdm-primary-action" :disabled="savingHolidays" @click="saveHolidays">保存</button>
      </template>
    </el-dialog>

    <el-dialog v-model="generateDialogOpen" :title="generateTargetProjectId !== project.id ? '单独设置子项目计划' : '按规则生成初始计划'" width="560px" destroy-on-close>
      <div class="pdm-plan-form">
        <p v-if="generateTargetProjectId !== project.id && generateTargetProject"><strong>{{ generateTargetProject.code }} · {{ generateTargetProject.name }}</strong> 将建立独立计划，之后不再自动跟随主项目排期。</p>
        <label>计划模板<el-select v-model="generateForm.templateId"><el-option v-for="item in templates.filter(template => template.isActive)" :key="item.id" :label="item.name" :value="item.id" /></el-select></label>
        <p>任务按固定天数或初始阶段比例及前置关系生成；首次生成时各阶段在主项目计划范围内首尾连续。生成后可独立平移或调整各阶段，允许交叉，仅显式前置关系联动。</p>
        <div class="pdm-plan-form__grid"><label>交付计划开始<el-date-picker v-model="generateForm.startDate" value-format="YYYY-MM-DD" type="date" /></label><label>交付总工期（自然日）<el-input-number v-model="generateForm.totalDurationDays" aria-label="交付总工期" :min="1" :max="3650" :precision="0" /></label></div>
        <p v-if="!hasStageAllocation(generationTemplate?.stages)">此模板尚未配置两级分配，请管理员在“项目计划 → 计划模板”中补齐阶段比例。</p>
        <section v-else-if="deliveryStageDurationPreview.length" class="pdm-plan-stage-duration-preview" aria-label="交付阶段工期预览">
          <header><strong>主阶段工期预览</strong><small>按模板比例自动分配</small></header>
          <div><span v-for="stage in deliveryStageDurationPreview" :key="stage.code"><strong>{{ stage.name }}</strong><b>{{ stage.durationDays }} 天</b></span></div>
        </section>
        <p v-if="earliestPostDeliveryStart && scheduledPostDeliveryStages.length">交付计划完成：{{ addDays(earliestPostDeliveryStart, -1) }}</p>
        <section v-if="scheduledPostDeliveryStages.length" class="pdm-offsite-plan" aria-label="厂外调试计划">
          <header><strong>厂外调试计划</strong><el-checkbox :model-value="allPostDeliveryDeferred" :indeterminate="somePostDeliveryDeferred && !allPostDeliveryDeferred" aria-label="厂外调试计划暂不建立" @update:model-value="deferOffsitePlan(Boolean($event))">暂不建立</el-checkbox></header>
          <small>首次生成时客户端调试 → 验收推进按顺序连续排期，生成后可独立调整。</small>
          <div v-for="(stage, index) in scheduledPostDeliveryStages" :key="stage.stage" class="pdm-post-delivery-stage">
          <header><strong>{{ stage.name }}</strong><el-checkbox :model-value="stage.deferred" :aria-label="`${stage.name}暂不建立`" @update:model-value="deferPostDeliveryStage(index, Boolean($event))">暂不建立</el-checkbox></header>
          <div class="pdm-plan-form__grid"><label>{{ stage.name }} · 开始日期<el-date-picker :model-value="stage.startDate" :aria-label="`${stage.name}开始日期`" value-format="YYYY-MM-DD" type="date" :disabled="stage.deferred || index > 0" @update:model-value="postDeliveryStartOverride = $event || ''" /></label><label>阶段工期（天）<el-input-number v-model="independentSchedules[index]!.durationDays" :aria-label="`${stage.name}阶段工期`" :min="1" :max="3650" :precision="0" :disabled="stage.deferred" /></label></div>
          <small>{{ stage.deferred ? '本次不生成该阶段及其子任务。' : index === 0 ? '默认从交付完成次日开始，可调整为更晚日期。' : '自动接在上一阶段完成次日开始。' }}</small>
          </div>
        </section>
        <p v-if="postDeliveryDateError" role="alert">{{ postDeliveryDateError }}</p>
        <p>客户端调试、验收推进仅在首次生成时按顺序连续排期，不计入交付工期和交付进度。暂不建立前一阶段时，后续阶段也一并暂缓；恢复后续阶段时，前序阶段同时恢复。生成后可独立调整，阶段内无前置的子任务仍可并行。草稿通过提交基线立即生效。</p>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="generateDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="saving || !canGenerateTarget || !generateForm.startDate || !generateForm.totalDurationDays || !hasStageAllocation(generationTemplate?.stages) || Boolean(postDeliveryDateError)" @click="generate">生成计划</button></template>
    </el-dialog>

    <el-dialog v-model="stageProgressDialogOpen" title="阶段进度详情" width="620px" destroy-on-close>
      <div class="pdm-plan-form pdm-plan-stage-details">
        <p>交付100%不代表终验收完成；厂外调试计划另行统计。未生效计划按0%显示，已完成阶段需同时满足必需任务完成。</p>
        <article v-for="group in summaryGroups" :key="group.projectId"><strong>{{ group.label }}</strong><div class="pdm-plan-stage-progress"><span v-for="stage in group.stages" :key="stage.code">{{ stage.name }}{{ stage.participatesInDelivery === false ? '（交付后）' : '' }}：{{ stage.progress }}%</span></div></article>
        <p v-if="!stageCount">尚未建立阶段任务。</p>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="stageProgressDialogOpen = false">关闭</button></template>
    </el-dialog>

    <el-dialog v-model="resourceConflictsDialogOpen" title="资源冲突详情" width="620px" destroy-on-close>
      <div class="pdm-plan-form"><p>{{ resourceConflicts.length ? `${resourceConflicts.length} 组同责任人排期重叠，请确认资源安排（不会自动串行）` : '未发现同责任人排期重叠。' }}</p><ul v-if="resourceConflicts.length" class="pdm-plan-conflict-list"><li v-for="(conflict, index) in resourceConflicts" :key="index">{{ conflict }}</li></ul></div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="resourceConflictsDialogOpen = false">关闭</button></template>
    </el-dialog>

    <el-dialog v-model="changeDialogOpen" title="申请计划变更权限" width="560px" destroy-on-close>
      <div class="pdm-plan-form">
        <p>填写原因后，从现行计划创建变更草稿。核对并保存排期后提交新基线，系统按通知设置提醒负责人。</p>
        <label><span>变更原因<span class="pdm-plan-required" aria-hidden="true">*</span></span><el-input v-model="changeReason" aria-label="计划变更原因" type="textarea" :maxlength="300" @input="changeSubmitError = null" /></label>
        <div v-if="changeSubmitError" class="pdm-plan-dialog-error" role="alert"><strong>{{ changeSubmitError.type }}</strong><span>{{ changeSubmitError.message }}</span></div>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" :disabled="saving" @click="changeDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="saving || !canStartChange" @click="submitChangeRequest">提交并取得变更权限</button></template>
    </el-dialog>

    <el-dialog v-model="changeReviewOpen" title="计划变更申请与差异" width="760px" destroy-on-close>
      <div v-if="plan?.changeRequest" class="pdm-plan-form">
        <p>{{ plan.changeDraftSource ? '变更草稿编辑中，原基线继续生效' : plan.changeRequest.status === 'Approved' ? '本次变更已结束' : '历史变更已退回' }}</p>
        <p>申请人：<PersonName :name="displayUserName(plan.changeRequest.submittedBy)" />；原因：{{ plan.changeRequest.reason }}<br v-if="plan.changeRequest.comment" />{{ plan.changeRequest.comment ? `说明：${plan.changeRequest.comment}` : '' }}</p>
        <div v-if="plan.changeRequest.tasks.length" class="pdm-plan-change-review">
          <article v-for="change in plan.changeRequest.tasks" :key="change.taskId">
            <strong>{{ plan.tasks.find(task => task.id === change.taskId)?.name }}</strong>
            <span>当前：{{ plan.tasks.find(task => task.id === change.taskId)?.plannedStart }} ～ {{ plan.tasks.find(task => task.id === change.taskId)?.plannedFinish }} · <PersonName :name="displayUserName(plan.tasks.find(task => task.id === change.taskId)?.assignee, '待分配')" /></span>
            <span>申请：{{ change.plannedStart }} ～ {{ change.plannedFinish }} · <PersonName :name="displayUserName(change.assignee, '待分配')" /></span>
          </article>
        </div>
        <p v-else>此申请仅申请变更权限，未预先提交任务排期修改。</p>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="changeReviewOpen = false">关闭</button></template>
    </el-dialog>

    <el-dialog v-model="taskDialogOpen" title="任务详情与实际进度" width="620px" destroy-on-close>
      <div class="pdm-plan-form">
        <label>任务名称<el-input v-model="taskForm.name" aria-label="任务名称" :readonly="!selectedTask?.isCustom || !canEditSelectedPlan" /></label>
        <p v-if="selectedTask?.workflowKey" class="pdm-plan-workflow-lock">流程必需任务沿用模板配置；在计划编辑态删除后，系统会自动重算前置关系和排期。</p>
        <div class="pdm-plan-form__grid"><label>阶段<el-input :model-value="stageLabel(taskForm.stage, selectedOwnerPlan)" aria-label="阶段" readonly /></label><label>责任人<UserSelect v-model="taskForm.assignee" :disabled="!canEditSelectedPlan" :loading="assigneesLoading" filterable clearable placeholder="选择责任人"><el-option v-for="person in assigneeOptions(taskForm.assignee)" :key="person.username" :label="person.displayName" :value="person.username" :disabled="person.disabled" /></UserSelect></label></div>
        <label>计划日期<el-date-picker v-model="taskDateRange" class="pdm-plan-date-range" aria-label="计划日期区间" value-format="YYYY-MM-DD" type="daterange" range-separator="-" start-placeholder="开始日期" end-placeholder="完成日期" :clearable="false" :disabled="!canEditSelectedPlan" /></label>
        <p v-if="!isEffective(selectedOwnerPlan)">当前为{{ approvalLabel(selectedOwnerPlan) }}，可修改安排并保存草稿；基线生效后才可填报实际进度。</p>
        <label class="pdm-progress-ruler">实际完成比例 <strong>{{ taskForm.completionPercent }}%</strong><el-slider v-model="taskForm.completionPercent" aria-label="实际完成比例" :min="0" :max="100" :step="10" show-stops :marks="completionMarks" :format-tooltip="(value: number) => `${value}%`" :disabled="!canReportSelectedProgress" /></label>
        <div class="pdm-plan-form__grid"><label>实际开始<el-date-picker v-model="taskForm.actualStart" aria-label="实际开始" :disabled-date="futureActualDate" value-format="YYYY-MM-DD" type="date" clearable :disabled="!canReportSelectedProgress" /></label><label>实际完成<el-date-picker v-model="taskForm.actualFinish" aria-label="实际完成" :disabled-date="futureActualDate" value-format="YYYY-MM-DD" type="date" clearable :disabled="!canReportSelectedProgress" /></label></div>
        <div class="pdm-plan-form__grid"><label>进度权重<el-input :model-value="String(taskForm.weight)" aria-label="进度权重" readonly /></label><label v-if="canEditSelectedPlan" class="pdm-plan-checkbox"><el-checkbox v-model="taskForm.isRequired">作为阶段门必需任务</el-checkbox></label></div>
        <p v-if="viewingEffectiveSnapshot">计划变更草稿尚未生效，当前显示原计划任务。</p>
        <p v-else>{{ selectedTask?.isCustom ? '自定义任务名称、责任人和日期可在计划编辑态调整；未开始时也可删除。' : '任务名称、阶段和权重沿用生成计划时的模板配置；编辑态可删除未开始任务，权重由系统自动换算占比。' }}</p>
      </div>
      <template #footer><button v-if="canEditSelectedPlan" type="button" class="pdm-plan-delete-task" :disabled="saving || !canDeleteSelectedTask" :title="selectedTask?.status !== 'NotStarted' ? '已有进度的任务不能删除' : ''" @click="deleteSelectedTask">删除任务</button><span class="pdm-plan-dialog-spacer" /><button type="button" class="pdm-secondary-action" @click="taskDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="saving" v-if="canEditSelectedPlan || canReportSelectedProgress" @click="saveTask">保存</button></template>
    </el-dialog>

    <el-drawer v-model="templatesDrawerOpen" title="项目计划模板" size="min(1520px, 96vw)" destroy-on-close @closed="load">
      <ProjectPlanTemplateSettings v-if="canManageTemplates" :token="token" :current-username="currentUsername" :project-id="project.id" :can-manage-system="canManageSystemTemplates" />
    </el-drawer>

    <el-dialog v-model="exportDialogOpen" title="导出项目计划" width="640px" destroy-on-close>
      <div class="pdm-plan-export">
        <p>请选择导出主项目计划，或选择一个及以上子项目计划。PDF 将打开打印页，请选择“另存为 PDF”。</p>
        <label class="pdm-plan-export__scope" :class="{ 'is-disabled': !rootExportPlan }"><input v-model="exportScope" type="radio" value="root" :disabled="!rootExportPlan"><span><strong>主项目</strong><small>{{ rootProject.code }} · {{ rootProject.name }}{{ rootExportPlan ? '' : '（尚未建立计划）' }}</small></span></label>
        <label class="pdm-plan-export__scope" :class="{ 'is-disabled': !childExportOptions.length }"><input v-model="exportScope" type="radio" value="children" :disabled="!childExportOptions.length"><span><strong>子项目</strong><small>可多选，未单独建立的子项目按主计划导出</small></span></label>
        <div v-if="exportScope === 'children'" class="pdm-plan-export__children">
          <label v-for="item in childExportOptions" :key="item.projectCode"><input v-model="exportChildIds" type="checkbox" :value="item.projectCode"><span><strong>{{ item.projectCode }} · {{ item.projectName }}</strong><small>{{ item.inherited ? '跟随主项目计划' : '独立计划' }} · {{ item.plan.tasks.length }} 项任务</small></span></label>
        </div>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="exportDialogOpen = false">取消</button><button type="button" class="pdm-secondary-action" :disabled="!selectedExportItems.length" @click="exportPlans('pdf')">导出 PDF</button><button type="button" class="pdm-primary-action" :disabled="!selectedExportItems.length" @click="exportPlans('excel')">导出 Excel</button></template>
    </el-dialog>

    <el-dialog v-model="manageDialogOpen" title="子项目计划" width="min(920px, calc(100vw - 24px))" destroy-on-close
      :show-close="!childBatchWorking" :close-on-press-escape="!childBatchWorking" :close-on-click-modal="!childBatchWorking">
      <div class="pdm-tabs pdm-child-plan-tabs" aria-label="子项目计划范围">
        <button type="button" :class="{ 'is-active': !showAllChildPlans }" :aria-pressed="!showAllChildPlans" :disabled="childBatchWorking" @click="showAllChildPlans = false">与主计划不同（{{ divergentChildPlans.length }}）</button>
        <button type="button" :class="{ 'is-active': showAllChildPlans }" :aria-pressed="showAllChildPlans" :disabled="childBatchWorking" @click="showAllChildPlans = true">全部子项目（{{ managedChildPlans.length }}）</button>
      </div>
      <ProjectChildPlanBatchEditor v-if="!showAllChildPlans" :items="divergentChildPlans" :root-version="rootPortfolioItem?.plan?.rowVersion ?? 0"
        :status-label="approvalLabel" :preview="previewChildBatch" :save="saveChildBatch"
        @working="childBatchWorking = $event" @open-plan="editChildPlan" />
      <div v-else class="pdm-plan-form">
        <p>全部子项目默认使用主项目计划；只有需要特殊排期时，项目经理才单独建立子项目计划。未批准的独立计划可修改或删除，已生效计划只能申请变更。</p>
        <div class="pdm-plan-management-list">
          <article v-for="item in managedChildPlans" :key="item.projectId">
            <div><strong>{{ item.projectCode }} · {{ item.projectName }}</strong><small v-if="item.plan">{{ followsPlan(item.plan, rootPortfolioItem?.plan) ? '跟随主项目计划' : approvalLabel(item.plan) }} · {{ item.plan.tasks.length }} 项任务</small><small v-else>{{ plan ? '默认跟随主项目计划 · 未单独建立' : '等待主项目建立计划' }}</small></div>
            <button v-if="item.plan" type="button" class="pdm-secondary-action" @click="editChildPlan(item.projectId)">{{ canEditSchedule(item.plan) ? (followsPlan(item.plan, rootPortfolioItem?.plan) ? '单独调整' : '修改计划') : '查看计划' }}</button>
            <button v-else-if="plan && canManageProject(item.projectId, 'create')" type="button" class="pdm-primary-action" :disabled="saving" @click="openChildGenerate(item)">单独设置计划</button>
            <button v-if="item.plan && canManageProject(item.projectId, 'delete') && !isEffective(item.plan)" type="button" class="pdm-secondary-action" :disabled="saving" @click="openDelete(item.plan)">删除计划</button>
          </article>
          <p v-if="!managedChildPlans.length">当前主项目没有子项目。</p>
        </div>
        <section v-if="isMasterWithChildren && plan" class="pdm-plan-sync-management">
          <div>
            <strong>主项目同步</strong>
            <small v-if="plan.childSyncResults?.length">最近同步：{{ plan.childSyncResults.filter(item => !item.differences.length).length }} 项已同步，{{ plan.childSyncResults.filter(item => item.differences.length).length }} 项保留</small>
            <small v-else>保存主项目时自动同步跟随状态的子项目。</small>
          </div>
          <button v-if="plan.childSyncResults?.length" type="button" class="pdm-secondary-action" @click="openSyncResults">查看同步结果</button>
          <button v-if="canEditSchedule(plan)" type="button" class="pdm-primary-action" :disabled="saving" @click="syncChildren">同步跟随项目</button>
        </section>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" :disabled="childBatchWorking" @click="manageDialogOpen = false">关闭</button></template>
    </el-dialog>

    <el-dialog v-model="deleteSelectionDialogOpen" title="选择要删除的计划" width="620px" destroy-on-close>
      <p>主项目当前没有可直接删除的计划，请选择一份未生效的子计划。</p>
      <div class="pdm-plan-management-list">
        <article v-for="item in deletablePortfolioPlans" :key="item.projectId">
          <div><strong>{{ item.projectCode }} · {{ item.projectName }}</strong><small>{{ approvalLabel(item.plan) }} · {{ item.plan?.tasks.length ?? 0 }} 项任务</small></div>
          <button v-if="item.plan" type="button" class="pdm-plan-delete-action" @click="openDelete(item.plan)">删除计划</button>
        </article>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="deleteSelectionDialogOpen = false">取消</button></template>
    </el-dialog>

    <el-dialog v-model="deleteDialogOpen" title="删除项目计划" width="620px" destroy-on-close @closed="deleteTarget = null">
      <div v-if="deleteTarget" class="pdm-plan-form">
        <p v-if="deleteTarget.auxiliary">确认删除 {{ deleteTargetProject?.code }} 的副计划「{{ deleteTarget.auxiliary.name }}」？删除后该计划的任务和提醒将停止，主计划及其他副计划不受影响。</p>
        <p v-else-if="isEffective(deleteTarget)">确认删除 <strong>{{ deleteTargetProject?.code }} · {{ deleteTargetProject?.name }}</strong> 的现行计划和变更草稿？计划任务、实际进度、审批记录和历史版本将永久移除，仅保留删除审计；删除后可重新生成计划并再次提交基线。</p>
        <p v-else>确认删除 <strong>{{ deleteTargetProject?.code }} · {{ deleteTargetProject?.name }}</strong> 的整份未生效计划？计划任务将直接移除，不保留计划内容；项目、模板及已生效计划不受影响。</p>
        <template v-if="!deleteTarget.auxiliary && deleteTarget.projectId === rootProject.id">
          <p v-if="hasProtectedFollower" role="alert">部分跟随子计划没有删除授权，本次不能删除主计划或其子计划。</p>
          <p v-else-if="hasProtectedIndependent && !isEffective(deleteTarget)">部分独立子计划没有删除授权，本次不能同时删除独立子计划。</p>
          <p v-if="!hasProtectedFollower">同时删除 {{ followerChildPlans.length }} 份跟随主计划的未批准子计划。</p>
          <el-checkbox v-if="independentChildPlans.length && !isEffective(deleteTarget)" v-model="deleteIndependentChildren" :disabled="hasProtectedIndependent && !deleteIndependentChildren">同时删除 {{ independentChildPlans.length }} 份独立的未批准子计划</el-checkbox>
          <small v-if="independentChildPlans.length && (isEffective(deleteTarget) || !deleteIndependentChildren)">独立子计划{{ isEffective(deleteTarget) ? '不随已生效主计划联动删除' : '默认保留' }}：{{ independentChildPlans.map(item => item.projectCode).join('、') }}</small>
        </template>
        <p v-if="!deleteTarget.auxiliary">删除后可重新生成计划；本操作仅保留操作人、时间和项目号的审计记录。</p>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" :disabled="saving" @click="deleteDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="saving || !canConfirmDelete" @click="confirmDelete">确认删除计划</button></template>
    </el-dialog>

    <el-dialog v-model="syncResultsDialogOpen" title="主项目同步结果与差异" width="760px" destroy-on-close>
      <p>以下为最近一次主项目保存/同步的结果。保留项不会被覆盖；可进入对应子项目单独维护。</p>
      <div v-for="item in plan?.childSyncResults ?? []" :key="item.projectId" class="pdm-plan-edit-hint">
        <strong>{{ item.projectCode }} · {{ item.result }}</strong>
        <ul v-if="item.differences.length"><li v-for="(difference, index) in item.differences" :key="index">{{ difference }}</li></ul>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="syncResultsDialogOpen = false">关闭</button></template>
    </el-dialog>
    <el-dialog v-model="reuseDialogOpen" title="批量复制子项目计划" width="620px" destroy-on-close>
      <div class="pdm-plan-form">
        <label>来源子项目<el-select v-model="reuseForm.sourceProjectId" @change="reuseForm.targetProjectIds = []"><el-option v-for="item in sourceProjectOptions" :key="item.projectId" :label="`${item.projectCode} · ${item.projectName}`" :value="item.projectId" /></el-select></label>
        <div class="pdm-plan-targets">
          <div class="pdm-plan-targets__header"><strong>目标子项目</strong><span>已选 {{ reuseForm.targetProjectIds.length }} / {{ targetProjectOptions.length }}</span><el-checkbox :model-value="allTargetsSelected" :indeterminate="reuseForm.targetProjectIds.length > 0 && !allTargetsSelected" @change="selectAllTargets(Boolean($event))">全选可选项</el-checkbox></div>
          <el-checkbox-group v-model="reuseForm.targetProjectIds" class="pdm-plan-targets__list">
            <el-checkbox v-for="item in targetProjectOptions" :key="item.projectId" :value="item.projectId" :disabled="!targetSelectable(item)"><span>{{ item.projectCode }} · {{ item.projectName }}</span><small>{{ isEffective(item.plan) ? '已生效，不可覆盖' : !canReceivePlan(item) ? '缺少复用或目标写入权限' : item.hasPlan ? approvalLabel(item.plan) : plan ? '默认跟随主计划（复制后转独立）' : '等待主计划' }}</small></el-checkbox>
          </el-checkbox-group>
        </div>
        <label>复制原因<el-input v-model="reuseForm.changeReason" type="textarea" :rows="3" /></label>
        <el-checkbox v-model="reuseForm.replaceExisting">允许覆盖目标子项目已有的未生效计划</el-checkbox>
        <p>复制阶段、任务结构和相同计划日期；责任人按目标项目人员匹配。复制结果为独立草稿，需各自提交基线；实际进度、日期和基线不会复制。</p>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="reuseDialogOpen = false">取消</button><button type="button" class="pdm-primary-action" :disabled="saving || !canConfirmReuse" @click="reusePlan">确认复制</button></template>
    </el-dialog>

    <el-dialog v-model="stagesDialogOpen" title="项目阶段配置" width="min(620px, 94vw)" destroy-on-close @opened="focusStageName">
      <div class="pdm-plan-form">
        <strong v-if="stageConfigurationContext">{{ stageConfigurationContext }}</strong>
        <p v-if="!saving && !canSaveStages" role="alert">计划或编辑权限已变化，请关闭后重新打开。</p>
        <p v-if="allocatedStages">模板阶段可以改名，原有工期和权重不变。新增阶段独立排期和提醒，不计入交付进度。</p>
        <p v-else>修改阶段名称或顺序。删除阶段前请先移走其中的任务。</p>
        <div ref="editableStageList" class="pdm-plan-stage-list">
          <div v-for="(stage, index) in stagesDraft" :key="stage.code" class="pdm-plan-stage-editor">
            <span>{{ index + 1 }}</span>
            <el-input v-model="stage.name" :maxlength="60" aria-label="阶段名称" />
            <template v-if="!allocatedStages">
              <button type="button" class="pdm-secondary-action" :disabled="index === 0" @click="moveStage(stagesDraft, index, -1)">上移</button>
              <button type="button" class="pdm-secondary-action" :disabled="index === stagesDraft.length - 1" @click="moveStage(stagesDraft, index, 1)">下移</button>
            </template>
            <button v-if="canRemoveStage(stage)" type="button" class="pdm-danger-action" :disabled="stagesDraft.length === 1" @click="removeStage(stagesDraft, index, stageConfigurationPlan?.tasks ?? [])">删除</button>
            <small v-else>模板阶段</small>
          </div>
        </div>
        <button type="button" class="pdm-secondary-action" :disabled="stagesDraft.length >= stageLimit" @click="addStage">增加阶段</button>
      </div>
      <template #footer><button class="pdm-secondary-action" @click="stagesDialogOpen = false">取消</button><button class="pdm-primary-action" :disabled="!canSaveStages" @click="saveStageConfiguration">保存阶段</button></template>
    </el-dialog>

    <el-dialog v-model="versionsDialogOpen" title="计划版本对比" width="980px" destroy-on-close>
      <div class="pdm-plan-compare-selectors">
        <label>对比基准<el-select v-model="compareBaseKey"><el-option v-for="item in comparisonOptions" :key="`base-${item.key}`" :label="item.label" :value="item.key" /></el-select></label>
        <span>对比</span>
        <label>对比目标<el-select v-model="compareTargetKey"><el-option v-for="item in comparisonOptions" :key="`target-${item.key}`" :label="item.label" :value="item.key" /></el-select></label>
      </div>
      <p class="pdm-plan-compare-summary">共 {{ comparisonRows.length }} 项差异；日期、责任人、完成比例和实际完成日期均参与比较。历史版本仅供查看，不会修改当前计划。</p>
      <div v-if="comparisonRows.length" class="pdm-plan-compare-table">
        <article v-for="row in comparisonRows" :key="row.id">
          <strong>{{ row.name }} <small>{{ row.state }}</small></strong>
          <span>{{ row.old ? `${row.old.plannedStart} ～ ${row.old.plannedFinish}` : '—' }}<br>{{ row.old ? `${displayUserName(row.old.assignee, '待分配')} · ${row.old.completionPercent}% · 实际完成 ${row.old.actualFinish ?? '—'}` : '' }}</span>
          <b>→</b>
          <span>{{ row.next ? `${row.next.plannedStart} ～ ${row.next.plannedFinish}` : '—' }}<br>{{ row.next ? `${displayUserName(row.next.assignee, '待分配')} · ${row.next.completionPercent}% · 实际完成 ${row.next.actualFinish ?? '—'}` : '' }}</span>
        </article>
      </div>
      <p v-else class="pdm-empty-info">所选两个版本没有差异。</p>
      <div v-if="versions.length" class="pdm-plan-version-list">
        <article v-for="item in versions" :key="item.id">
          <strong>{{ historyLabel(item) }}</strong>
          <span><PersonName :name="displayUserName(item.createdBy)" /> · {{ new Date(item.createdAt).toLocaleString() }}</span>
          <small>计划 {{ item.snapshot.plannedStart }} — {{ item.snapshot.plannedFinish }}<template
            v-if="item.snapshot.forecastFinish && item.snapshot.forecastFinish !== item.snapshot.plannedFinish"
          > · 预计完成 {{ item.snapshot.forecastFinish }}</template> · {{ item.snapshot.tasks.length }}项任务</small>
        </article>
      </div>
    </el-dialog>

  </section>
</template>

<style scoped>
.pdm-auxiliary-form :deep(.el-form-item) { margin-bottom:12px; }
.pdm-auxiliary-form :deep(.el-select), .pdm-auxiliary-form :deep(.el-date-editor), .pdm-auxiliary-form :deep(.el-input-number) { width:100%; min-width:0; }
.pdm-auxiliary-form :deep(.el-radio) { margin-right:14px; }
.pdm-plan-stage-editor small { flex:none; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.pdm-gantt-name .pdm-stage-rename { display:flex; align-items:center; justify-content:flex-start; max-width:100%; min-height:0; height:auto; padding:0; line-height:16px; gap:4px; }
.pdm-stage-rename strong { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.pdm-stage-rename svg { flex:none; color:var(--pdm-muted); }
.pdm-plan-auxiliary-info { display:flex; gap:12px; flex-wrap:wrap; overflow-wrap:anywhere; }
.pdm-gantt-table .pdm-gantt-name > button.pdm-auxiliary-link {
  min-width:0; width:100%; max-width:100%; height:auto; display:grid; grid-template-columns:minmax(0,1fr); justify-items:start; text-align:left;
  padding:0; line-height:15px; color:var(--plan-accent); font-size:var(--pdm-font-size-body);
}
.pdm-auxiliary-link > * { max-width:100%; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.pdm-auxiliary-link small { color:var(--pdm-text); font-size:var(--pdm-font-size-caption); }
.pdm-auxiliary-link:hover small { text-decoration:underline; }
.pdm-child-plan-tabs { margin-bottom: 8px; }
.pdm-plan-required{margin-left:3px;color:var(--pdm-danger);font-weight:600}.pdm-plan-dialog-error{display:flex;align-items:flex-start;gap:8px;padding:9px 11px;border:1px solid color-mix(in srgb,var(--pdm-danger) 35%,var(--pdm-border));border-radius:6px;background:color-mix(in srgb,var(--pdm-danger) 8%,var(--pdm-surface));color:var(--pdm-danger);font-size:12px;line-height:1.4}.pdm-plan-dialog-error strong{flex-shrink:0}.pdm-plan-dialog-error span{min-width:0;overflow-wrap:anywhere}
.pdm-plan-change-list,.pdm-plan-change-review{max-height:55vh;overflow:auto}.pdm-plan-change-list article{display:grid;grid-template-columns:1fr 1fr;gap:10px;padding:12px 0;border-bottom:1px solid var(--pdm-border)}.pdm-plan-change-list article>strong,.pdm-plan-change-list article>label:first-of-type{grid-column:1/-1}.pdm-plan-change-list .el-date-editor{width:100%;box-sizing:border-box}.pdm-plan-change-review article{display:flex;flex-direction:column;gap:8px;padding:12px;border-bottom:1px solid var(--pdm-border);font-size:12px}
.pdm-progress-ruler{padding:0 12px 22px}.pdm-progress-ruler strong{float:right}.pdm-progress-ruler :deep(.el-slider__marks-text){font-size:11px;white-space:nowrap}.pdm-gantt-bar.is-draggable{cursor:grab;touch-action:none}.pdm-gantt-bar.is-stage-adjustable{cursor:move;touch-action:none}.pdm-gantt-bar.is-dragging{cursor:grabbing;z-index:4}.pdm-gantt-resize-handle{position:absolute;z-index:5;top:0;bottom:0;width:8px;padding:0;border:0;background:transparent;cursor:ew-resize;touch-action:none;opacity:.65}.pdm-gantt-resize-handle::after{content:'';position:absolute;top:4px;bottom:4px;width:2px;border-radius:2px;background:color-mix(in srgb,var(--plan-accent) 72%,var(--pdm-text))}.pdm-gantt-resize-handle.is-stage-handle{width:12px;opacity:.9}.pdm-gantt-resize-handle.is-stage-handle::after{top:2px;bottom:2px;width:3px}.pdm-gantt-resize-handle.is-start{left:0}.pdm-gantt-resize-handle.is-start::after{left:2px}.pdm-gantt-resize-handle.is-finish{right:0}.pdm-gantt-resize-handle.is-finish::after{right:2px}.pdm-gantt-bar:hover .pdm-gantt-resize-handle,.pdm-gantt-resize-handle:focus-visible{opacity:1}.pdm-gantt-resize-handle:focus-visible{outline:1px solid var(--plan-accent);outline-offset:-1px}
.pdm-plan-stage-progress{display:flex;flex-wrap:wrap;gap:8px 18px;padding:8px 12px;font-size:11px;border:1px solid var(--pdm-border);background:var(--pdm-surface);border-radius:5px}.pdm-plan-stage-details article>strong{display:block;margin-bottom:8px;font-size:12px}.pdm-plan-conflict-list{margin:0;padding-left:20px;font-size:12px;line-height:1.4}.pdm-plan-conflict-list li+li{margin-top:6px}
.pdm-plan-stage-editor>.el-input{min-width:0}
.pdm-post-delivery-stage>header>.el-checkbox,.pdm-offsite-plan>header>.el-checkbox{flex-direction:row;gap:6px;height:24px;margin:0}
.pdm-offsite-plan{display:flex;flex-direction:column;gap:8px;padding:10px;border:1px solid var(--pdm-border);border-radius:6px}.pdm-offsite-plan>header,.pdm-post-delivery-stage>header{display:flex;align-items:center;justify-content:space-between;gap:8px}.pdm-offsite-plan>header>strong{font-size:12px}.pdm-post-delivery-stage{display:flex;flex-direction:column;gap:8px;padding:10px 0 0;border-top:1px solid var(--pdm-border)}.pdm-post-delivery-stage strong{font-size:12px}.pdm-offsite-plan small{font-size:11px;color:var(--pdm-muted)}
.pdm-plan-edit-hint{padding:6px 12px;color:var(--pdm-muted);font-size:11px;border-bottom:1px solid var(--pdm-border)}
.pdm-plan-edit-hint.is-change-draft{color:var(--pdm-text);background:color-mix(in srgb,var(--pdm-orange) 10%,var(--pdm-surface));border-color:color-mix(in srgb,var(--pdm-orange) 30%,var(--pdm-border))}.pdm-plan-compare-selectors{display:grid;grid-template-columns:1fr auto 1fr;align-items:end;gap:12px}.pdm-plan-compare-selectors label{display:flex;flex-direction:column;gap:6px;font-size:12px}.pdm-plan-compare-summary{font-size:11px;color:var(--pdm-muted)}.pdm-plan-compare-table{max-height:42vh;overflow:auto;border:1px solid var(--pdm-border);border-radius:6px}.pdm-plan-compare-table article{display:grid;grid-template-columns:170px 1fr 24px 1fr;gap:10px;align-items:center;padding:9px 10px;border-bottom:1px solid var(--pdm-border);font-size:11px}.pdm-plan-compare-table article:last-child{border-bottom:0}.pdm-plan-compare-table strong small{margin-left:6px; color:var(--pdm-text)}.pdm-plan-compare-table span{line-height:1.4}.pdm-plan-compare-table b{text-align:center;color:var(--pdm-muted)}
.pdm-plan-management-list{display:flex;flex-direction:column;gap:8px;max-height:52vh;overflow:auto}.pdm-plan-management-list article{display:flex;align-items:center;gap:8px;padding:10px;border:1px solid var(--pdm-border);border-radius:6px}.pdm-plan-management-list article>div{display:flex;flex:1;min-width:0;flex-direction:column;gap:4px}.pdm-plan-management-list strong{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px}.pdm-plan-management-list small{color:var(--pdm-muted);font-size:11px}.pdm-plan-management-list button{flex-shrink:0}
.pdm-plan-export{display:grid;gap:9px}.pdm-plan-export>p{margin:0 0 3px;color:var(--pdm-muted);line-height:1.4}.pdm-plan-export__scope,.pdm-plan-export__children>label{display:flex;align-items:center;gap:9px;padding:10px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface);cursor:pointer}.pdm-plan-export__scope:has(input:checked),.pdm-plan-export__children>label:has(input:checked){border-color:var(--plan-accent);background:var(--plan-accent-soft)}.pdm-plan-export__scope.is-disabled{cursor:not-allowed;opacity:.55}.pdm-plan-export__scope>span,.pdm-plan-export__children span{display:grid;min-width:0;gap:3px}.pdm-plan-export__scope small,.pdm-plan-export__children small{color:var(--pdm-muted)}.pdm-plan-export__children{display:grid;max-height:280px;gap:6px;overflow:auto;padding:8px 0 0 26px}.pdm-plan-export__scope input,.pdm-plan-export__children input{accent-color:var(--plan-accent)}
.pdm-plan-sync-management{display:flex;align-items:center;gap:8px;padding-top:10px;border-top:1px solid var(--pdm-border)}.pdm-plan-sync-management>div{display:flex;flex:1;min-width:0;flex-direction:column;gap:3px}.pdm-plan-sync-management strong{font-size:12px}.pdm-plan-sync-management small{color:var(--pdm-muted);font-size:11px}.pdm-plan-sync-management button{flex-shrink:0}
.pdm-plan-approval-strip{display:flex;align-items:center;gap:12px;padding:10px 12px;border:1px solid var(--plan-accent-border);border-radius:6px;background:var(--plan-accent-soft);font-size:12px}.pdm-plan-approval-strip span{flex:1}.pdm-plan-targets{border:1px solid var(--pdm-border);border-radius:6px;overflow:hidden}.pdm-plan-targets__header{display:flex;align-items:center;gap:12px;padding:8px 10px;background:var(--pdm-surface-muted);font-size:12px}.pdm-plan-targets__header>span{flex:1;color:var(--pdm-muted)}.pdm-plan-targets__list{display:flex;flex-direction:column;max-height:340px;overflow:auto;padding:4px 10px}.pdm-plan-targets__list :deep(.el-checkbox){margin:0;min-height:38px;flex-shrink:0;display:flex;flex-direction:row;align-items:center;border-bottom:1px solid var(--pdm-border)}.pdm-plan-targets__list :deep(.el-checkbox__label){display:flex;flex:1;justify-content:space-between;gap:12px;white-space:normal}.pdm-plan-targets__list small{color:var(--pdm-muted);white-space:nowrap}.pdm-plan-stage-list{max-height:280px;overflow:auto;margin:8px 0}.pdm-plan-stage-editor{display:flex;gap:6px;align-items:center;margin:6px 0}.pdm-plan-stage-editor>.el-input{flex:1}.pdm-plan-stage-editor>span{width:22px}.pdm-plan-stage-editor>button{white-space:nowrap;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-surface); color:var(--pdm-text);padding:6px}.pdm-plan-stage-editor>button:disabled{opacity:.4}
.pdm-plan-page { --plan-accent: var(--shell-accent, var(--pdm-blue)); --plan-accent-hover: var(--shell-accent-hover, var(--pdm-blue)); --plan-accent-soft: var(--shell-accent-soft, var(--pdm-blue-soft)); --plan-accent-border: var(--shell-accent-border, var(--pdm-border)); min-width: 0; height: 100%; display: flex; flex-direction: column; gap: var(--pdm-container-gap); padding: 0; overflow: auto; color: var(--pdm-text); background: var(--pdm-bg); }
.pdm-plan-toolbar__actions > .pdm-primary-action,.pdm-plan-toolbar__actions > .pdm-secondary-action,.pdm-plan-toolbar__actions > .pdm-plan-delete-action{box-sizing:border-box;width:auto;min-width:80px;height:var(--pdm-button-large);min-height:var(--pdm-button-large);padding:0 4px;font-size:11px}.pdm-plan-delete-action{border:1px solid var(--pdm-danger);border-radius:5px;background:var(--pdm-danger);color:#fff;cursor:pointer}.pdm-plan-delete-action:not(:disabled):hover,.pdm-plan-delete-action:not(:disabled):focus-visible{filter:brightness(.92);outline:2px solid color-mix(in srgb,var(--pdm-danger) 25%,transparent);outline-offset:1px}.pdm-plan-delete-action:disabled{border-color:var(--pdm-border);background:var(--pdm-surface-muted);color:var(--pdm-muted);cursor:not-allowed;opacity:1}
.pdm-plan-delete-task{border:1px solid var(--pdm-danger);border-radius:5px;background:transparent;color:var(--pdm-danger);padding:7px 12px}.pdm-plan-delete-task:disabled{border-color:var(--pdm-border);color:var(--pdm-muted);cursor:not-allowed}.pdm-plan-dialog-spacer{flex:1}.pdm-plan-workflow-lock{padding:8px 10px;border:1px solid var(--plan-accent-border);border-radius:5px;background:var(--plan-accent-soft); color:var(--pdm-text) !important}
/* Plan cards use the budget card rows within the existing plan strip height. */
.pdm-plan-page .pdm-plan-summary > article {
  --pdm-plan-summary-card-height: 82px;
  display: grid;
  grid-template-rows: auto minmax(0, 1fr) auto;
  align-items: start;
  justify-content: stretch;
  height: var(--pdm-plan-summary-card-height);
  min-height: var(--pdm-plan-summary-card-height);
}
.pdm-plan-summary .pdm-budget__card-value { min-block-size: 0; }
@media (min-width: 1280px) {
  .pdm-plan-page .pdm-plan-summary > article { --pdm-plan-summary-card-height: 112px; }
  @container project-metrics (max-width: 1240px) {
    .pdm-plan-page .pdm-plan-summary > article { --pdm-plan-summary-card-height: 94px; }
  }
}
.pdm-plan-active-stage-card__value { display: flex; align-items: center; gap: 7px; }
.pdm-plan-active-stage-card__value > span {
  display: -webkit-box;
  min-width: 0;
  overflow: hidden;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.pdm-plan-page .pdm-plan-summary .pdm-plan-shipping-countdown {
  display: flex;
  flex-direction: row;
  align-items: baseline;
  justify-content: flex-end;
  gap: 6px;
  max-width: 100%;
  white-space: nowrap;
  color: var(--pdm-green);
}
.pdm-plan-summary .pdm-plan-shipping-countdown strong {
  display: inline-flex;
  align-items: baseline;
  gap: 3px;
  font-size: inherit;
  line-height: inherit;
}
.pdm-plan-shipping-countdown em { font-style: normal; }
.pdm-plan-page .pdm-plan-shipping-countdown.is-today { color: var(--pdm-text); }
.pdm-plan-page .pdm-plan-shipping-countdown.is-overdue { color: var(--pdm-danger); }
.pdm-plan-stage-dot { flex: 0 0 8px; width: 8px; height: 8px; border-radius: 50%; background: var(--plan-accent); box-shadow: 0 0 0 4px var(--plan-accent-soft); }.pdm-plan-stage-dot.is-warning{background:var(--pdm-orange)}.pdm-plan-stage-dot.is-danger{background:var(--pdm-danger)}.pdm-plan-stage-dot.is-complete{background:var(--pdm-green)}
.pdm-plan-progress { height: 10px; margin-top: 8px; overflow: hidden; border-radius: 5px; background: var(--pdm-surface-muted); }.pdm-plan-progress i { display: block; height: 100%; border-radius: inherit; background: var(--plan-accent); }
.pdm-plan-panel { min-height: 420px; display: flex; flex: 1; flex-direction: column; overflow: hidden; border: 1px solid var(--pdm-border); border-radius: 8px; background: var(--pdm-surface); box-shadow: var(--pdm-shadow-sm); }
.pdm-plan-toolbar {
  position:relative;
  display:flex;
  flex:none;
  align-items:center;
  gap:var(--pdm-control-gap);
  padding:2px 5px;
  border-bottom:1px solid var(--pdm-border);
}
.pdm-plan-toolbar__right {
  display:flex;
  align-items:center;
  gap:var(--pdm-control-gap);
  margin-inline-start:auto;
}
.pdm-plan-toolbar__actions, .pdm-plan-filters, .pdm-plan-scale, .pdm-plan-view-actions {
  display:grid;
  grid-auto-flow:column;
  grid-auto-columns:max-content;
  align-items:center;
  gap:var(--pdm-control-gap);
  white-space:nowrap;
}
.pdm-plan-filters .el-select { width:120px; }
.pdm-plan-filters > small { color:var(--pdm-muted); font-size:var(--pdm-font-size-body); }
.pdm-plan-page .pdm-plan-toolbar-toggle { display:var(--plan-popup-button, none) !important; }
.pdm-plan-toolbar-toggle[aria-expanded=true] svg { transform:rotate(180deg); }
.pdm-plan-filters:not(.is-revealed), .pdm-plan-toolbar__actions:not(.is-revealed) {
  display:var(--plan-inline-group, grid);
}
.pdm-plan-filters.is-revealed, .pdm-plan-toolbar__actions.is-revealed {
  position:absolute;
  top:100%;
  z-index:30;
  box-sizing:border-box;
  display:flex;
  flex-wrap:wrap;
  max-width:100%;
  padding:10px;
  border:1px solid var(--pdm-border);
  border-radius:8px;
  background:var(--pdm-surface);
  box-shadow:var(--pdm-stat-card-shadow);
}
.pdm-plan-filters.is-revealed { left:0; }
.pdm-plan-filters.is-revealed .el-select { flex:1 1 130px; min-width:0; }
.pdm-plan-toolbar__actions.is-revealed { right:0; width:min(100%,540px); max-height:50vh; overflow:auto; }
/* 编辑、变更或审批模式的操作较多，提前收起筛选和操作组，仍使用同一组控件。 */
@container plan-view (max-width:1680px) {
  .pdm-plan-toolbar:has(.pdm-plan-toolbar__actions > button:nth-of-type(5)) .pdm-plan-filter-group {
    --plan-popup-button:inline-flex;
    --plan-inline-group:none;
  }
}
@container plan-view (max-width:1380px) {
  .pdm-plan-filter-group, .pdm-plan-action-group:has(.pdm-plan-toolbar__actions > button:nth-of-type(5)) {
    --plan-popup-button:inline-flex;
    --plan-inline-group:none;
  }
}
@container plan-view (max-width:1130px) {
  .pdm-plan-action-group { --plan-popup-button:inline-flex; --plan-inline-group:none; }
}
@container plan-view (max-width:520px) {
  .pdm-plan-view-tabs { display:none; }
}
@container plan-view (max-width:405px) {
  .pdm-plan-page .pdm-plan-zoom button { min-width:28px !important; width:28px !important; padding-inline:0 !important; }
}
.pdm-plan-view-tabs { font-size:var(--pdm-font-size-heading); white-space:nowrap; }
.pdm-gantt-followers { display:block; font-size:var(--pdm-font-size-caption); line-height:14px; color:var(--pdm-muted); }
.pdm-plan-switch { display: flex; align-items: center; gap: 5px; color: var(--pdm-muted); font-size: 11px; }.pdm-plan-switch input{accent-color:var(--plan-accent)}
.pdm-plan-zoom { display: inline-flex; padding: 2px; border: 1px solid var(--pdm-border); border-radius: 6px; background: var(--pdm-surface-muted); }.pdm-plan-zoom button { min-height: var(--pdm-tab-secondary); padding: 3px 9px; border: 0; border-radius: 4px; color: var(--pdm-muted); background: transparent; }.pdm-plan-zoom button.is-active { color:var(--pdm-text); background: var(--pdm-surface); box-shadow: var(--pdm-shadow-sm); }
.pdm-gantt-shell { min-height: 0; flex: 1; overflow: auto; }
.pdm-gantt-head { position: sticky; top: 0; z-index: 6; border-bottom: 1px solid var(--pdm-border); background: var(--pdm-surface-muted); }.pdm-gantt-info-head { left: 0; z-index: 8; display: grid; align-items:center;padding:0;color:var(--pdm-muted);font-size:11px;font-weight:600}.pdm-gantt-timeline-head { position: sticky; overflow:clip; }.pdm-gantt-tick { position:absolute;top:40px;height:20px;display:flex;align-items:center;color:var(--pdm-muted);font-size:11px; }
.pdm-gantt-info-row { position: sticky; left: 0; z-index: 3; display:grid;align-items:center;padding:0;border:0;border-bottom:1px solid var(--pdm-border);color:var(--pdm-text);background:var(--pdm-surface);text-align:left;font-size:11px}.pdm-gantt-info-row:hover{background:var(--plan-accent-soft)}.pdm-gantt-name{min-width:0;padding:0 10px;display:flex;align-items:center;gap:5px}.pdm-gantt-name>span{min-width:0;display:flex;flex-direction:column}.pdm-gantt-name strong,.pdm-gantt-name small{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-gantt-name strong{font-size:11px}.pdm-gantt-name small{margin-top:2px;color:var(--pdm-muted);font-size:11px}.pdm-gantt-indent{width:13px}.pdm-gantt-info-row span.is-lagging{color:var(--pdm-danger);font-weight:600}.pdm-gantt-info-row span.is-risk{color:var(--pdm-orange);font-weight:600}.pdm-gantt-stage-cell{display:inline-flex;max-width:78px;overflow:hidden;padding:2px 7px;border-radius:9px;color:var(--pdm-muted);background:var(--pdm-surface-muted);font-size:11px;line-height:16px;text-overflow:ellipsis;white-space:nowrap}.pdm-gantt-stage-cell.is-current{ color:var(--pdm-text);background:var(--plan-accent-soft);font-weight:600}.pdm-gantt-row-control{height:100%}
.pdm-gantt-timeline-row{position:relative;overflow:hidden;border-bottom:1px solid var(--pdm-border);background:var(--pdm-surface)}.pdm-gantt-gridline{position:absolute;z-index:1;top:0;bottom:0;border-left:1px solid color-mix(in srgb,var(--pdm-border) 70%,transparent)}.pdm-gantt-calendar-shade{position:absolute;z-index:0;top:0;bottom:0;pointer-events:none}.pdm-gantt-calendar-shade.is-sunday{background:color-mix(in srgb,#9db7d5 18%,transparent)}.pdm-gantt-calendar-shade.is-holiday{background:color-mix(in srgb,#f2a65a 22%,transparent)}.pdm-gantt-calendar-shade.is-workday{background:transparent}.pdm-gantt-calendar-shade.is-header{z-index:1;top:40px;pointer-events:auto}.pdm-gantt-calendar-band{position:absolute;z-index:2;height:20px;display:flex;align-items:center;justify-content:center;overflow:hidden;border-right:1px solid var(--pdm-border);border-bottom:1px solid var(--pdm-border);color:var(--pdm-text);font-size:11px;font-weight:600;white-space:nowrap}.pdm-gantt-calendar-band.is-year{top:0}.pdm-gantt-calendar-band.is-month{top:20px;color:var(--pdm-muted);font-weight:600}.pdm-gantt-today,.pdm-gantt-shipping{position:absolute;z-index:2;top:0;bottom:0;border-left:1px solid var(--pdm-danger)}.pdm-gantt-shipping{border-left:2px solid var(--pdm-green)}.pdm-gantt-today.is-header,.pdm-gantt-shipping.is-header{z-index:9;top:40px}.pdm-gantt-today.is-header::before,.pdm-gantt-shipping.is-header::before{content:'';position:absolute;top:0;left:-3px;border:3px solid transparent;border-top-color:var(--pdm-danger)}.pdm-gantt-shipping.is-header::before{left:-4px;border-width:4px;border-top-color:var(--pdm-green)}.pdm-gantt-today__label,.pdm-gantt-shipping__label{position:absolute;left:0;bottom:2px;transform:translateX(-50%);padding:0 4px;border:1px solid color-mix(in srgb,var(--pdm-danger) 40%,var(--pdm-border));border-radius:4px;background:var(--pdm-surface);color:var(--pdm-danger);font-size:11px;font-weight:600;line-height:14px;white-space:nowrap}.pdm-gantt-shipping__label{border-color:color-mix(in srgb,var(--pdm-green) 45%,var(--pdm-border));color:var(--pdm-green)}
.pdm-gantt-baseline{position:absolute;z-index:1;bottom:5px;height:4px;border-radius:3px;background:var(--pdm-muted);opacity:.58}

.pdm-plan-legend{min-height:38px;display:flex;align-items:center;gap:16px;padding:7px 12px;border-top:1px solid var(--pdm-border);color:var(--pdm-muted);font-size:11px}.pdm-plan-legend span{display:flex;align-items:center;gap:5px}.pdm-plan-legend i{width:18px;height:5px;border-radius:3px;background:var(--plan-accent)}.pdm-plan-legend i.is-baseline{height:3px;background:var(--pdm-muted)}.pdm-plan-legend i.is-progress{background:linear-gradient(90deg,var(--plan-accent) 55%,var(--plan-accent-soft) 55%)}.pdm-plan-legend i.is-today{width:1px;height:12px;background:var(--pdm-danger)}.pdm-plan-legend i.is-shipping{width:2px;height:12px;background:var(--pdm-green)}.pdm-plan-legend small{margin-left:auto;font-size:11px}
.pdm-plan-empty,.pdm-plan-state{min-height:310px;display:flex;flex:1;flex-direction:column;align-items:center;justify-content:center;gap:10px;color:var(--pdm-muted);text-align:center}.pdm-plan-empty svg{color:var(--plan-accent)}.pdm-plan-empty h2{margin:0;color:var(--pdm-text);font-size:16px}.pdm-plan-empty p{max-width:540px;margin:0;font-size:12px;line-height:1.4}.pdm-plan-state.is-error{color:var(--pdm-danger)}
.pdm-plan-form{display:flex;flex-direction:column;gap:14px}.pdm-plan-form label{display:flex;flex-direction:column;gap:6px;color:var(--pdm-text);font-size:12px}.pdm-plan-form__grid{display:grid;grid-template-columns:1fr 1fr;gap:12px}.pdm-plan-form p{margin:0;padding:9px;border-radius:6px;color:var(--pdm-muted);background:var(--pdm-surface-muted);font-size:11px;line-height:1.4}.pdm-plan-stage-duration-preview{display:flex;flex-direction:column;gap:8px;padding:10px 12px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface-muted);font-size:11px}.pdm-plan-stage-duration-preview>header{display:flex;align-items:center;justify-content:space-between;gap:12px}.pdm-plan-stage-duration-preview>header small{color:var(--pdm-muted)}.pdm-plan-stage-duration-preview>div{display:flex;flex-wrap:wrap;gap:6px}.pdm-plan-stage-duration-preview>div>span{display:inline-flex;align-items:center;gap:5px;padding:4px 8px;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-surface)}.pdm-plan-stage-duration-preview b{ color:var(--pdm-text);font-weight:600}.pdm-plan-progress-input{padding:0 8px}.pdm-plan-checkbox{justify-content:flex-end}.pdm-plan-version-list{display:flex;flex-direction:column;gap:8px}.pdm-plan-version-list article{display:grid;grid-template-columns:1fr auto;gap:4px 14px;padding:11px;border:1px solid var(--pdm-border);border-radius:6px}.pdm-plan-version-list span,.pdm-plan-version-list small{color:var(--pdm-muted);font-size:11px}.pdm-plan-version-list small{grid-column:1/-1}


.pdm-gantt-action-head,.pdm-gantt-action-cell{display:grid;place-items:center;height:100%}
.pdm-gantt-action-head{color:var(--pdm-muted)}
.pdm-gantt-action-cell > button {
  display:inline-grid;
  place-items:center;
  padding:0;
  border:1px solid var(--pdm-border);
  border-radius:var(--pdm-radius-control);
  background:var(--pdm-surface);
  color:var(--pdm-text);
  cursor:pointer;
}
.pdm-gantt-action-cell > .pdm-gantt-delete-task {
  --pdm-button-icon-only-size: 12px;
}
@layer pdm-button-sizing {
  :root body .pdm-gantt-table .pdm-gantt-info-row .pdm-gantt-action-cell > button {
    --pdm-gantt-action-size:20px;
    width:var(--pdm-gantt-action-size) !important;
    min-width:var(--pdm-gantt-action-size) !important;
    max-width:var(--pdm-gantt-action-size) !important;
    height:var(--pdm-gantt-action-size) !important;
    min-height:var(--pdm-gantt-action-size) !important;
    max-height:var(--pdm-gantt-action-size) !important;
  }
}
.pdm-gantt-action-cell>button:hover:not(:disabled),.pdm-gantt-action-cell>button:focus-visible{border-color:var(--plan-accent);background:var(--plan-accent-soft);outline:0}
.pdm-gantt-action-cell>button:disabled{cursor:not-allowed;color:var(--pdm-muted);opacity:.55}
.pdm-gantt-info-row.is-sortable,.pdm-gantt-timeline-row.is-sortable{cursor:grab}.pdm-gantt-info-row.is-sortable:active,.pdm-gantt-timeline-row.is-sortable:active{cursor:grabbing}.pdm-gantt-info-row[data-task-drop="before"]::after,.pdm-gantt-info-row[data-task-drop="after"]::after,.pdm-gantt-timeline-row[data-task-drop="before"]::after,.pdm-gantt-timeline-row[data-task-drop="after"]::after{content:'';position:absolute;z-index:10;left:0;right:0;height:3px;background:var(--plan-accent);pointer-events:none}.pdm-gantt-info-row[data-task-drop="before"]::after,.pdm-gantt-timeline-row[data-task-drop="before"]::after{top:0}.pdm-gantt-info-row[data-task-drop="after"]::after,.pdm-gantt-timeline-row[data-task-drop="after"]::after{bottom:-1px}
.pdm-gantt-date-lines{display:block;font-size:0!important;line-height:0}.pdm-gantt-date-lines time{display:block;font-size:11px;line-height:16px}.pdm-gantt-inline-editor.is-duration{left:396px;width:250px}
.pdm-gantt-info-row>span{text-align:center}.pdm-gantt-name>.pdm-gantt-indent{display:none}
.pdm-gantt-cell-edit{text-align:center!important}.pdm-gantt-inline-editor{text-align:left;white-space:normal}.pdm-gantt-inline-editor.is-actual-finish{left:376px;width:290px}.pdm-gantt-inline-editor label{display:block;margin-bottom:8px}.pdm-gantt-inline-editor small{display:block;line-height:1.4}
.pdm-gantt-info-head>span{text-align:center}.pdm-gantt-head-primary{position:relative;display:flex;align-items:center;justify-content:center;height:100%}.pdm-gantt-head-icon{display:inline-flex;align-items:center;justify-content:center;width:var(--pdm-symbol-compact);height:var(--pdm-symbol-compact);padding:0;border:1px solid var(--pdm-border);border-radius:5px;background:var(--pdm-surface);color:var(--pdm-muted);cursor:pointer}.pdm-gantt-head-primary>.pdm-gantt-head-icon{position:absolute;left:5px}.pdm-gantt-head-icon:hover,.pdm-gantt-head-icon:focus-visible{border-color:var(--plan-accent);color:var(--plan-accent);background:var(--plan-accent-soft);outline:0}.pdm-gantt-tick{z-index:3;box-sizing:border-box;border-left:1px solid var(--pdm-border)}.pdm-gantt-tick__date{position:absolute;left:0;top:50%;z-index:2;transform:translate(-50%,-50%);padding:0 2px;background:var(--pdm-surface-muted);font-size:11px;line-height:16px;white-space:nowrap}.pdm-gantt-tick.is-first .pdm-gantt-tick__date{transform:translateY(-50%)}.pdm-gantt-info-row>span:not(.pdm-gantt-name){min-width:0;white-space:nowrap}
.pdm-gantt-tick.is-week{justify-content:center}.pdm-gantt-tick__week{color:var(--pdm-text);font-size:11px;font-weight:600;white-space:nowrap}.pdm-gantt-tick__week-start{position:absolute;left:0;top:50%;z-index:4;transform:translate(-50%,-50%);padding:0 2px;background:var(--pdm-surface-muted);color:var(--pdm-muted);font-size:11px;line-height:16px;white-space:nowrap}.pdm-gantt-tick.is-first .pdm-gantt-tick__week-start{transform:translateY(-50%)}
.pdm-gantt-info-row{cursor:pointer}.pdm-gantt-info-row:has(.pdm-gantt-inline-editor){z-index:9}
.pdm-gantt-cell-edit{display:block;width:100%;padding:4px 0;overflow:hidden;text-overflow:ellipsis;border:0;background:transparent;color:inherit;text-align:left;font:inherit;cursor:pointer}.pdm-gantt-cell-edit:hover{text-decoration:underline}
.pdm-gantt-cell-edit.is-complete{margin:0 auto;width:auto;padding:2px 10px;border:1px solid var(--pdm-blue);border-radius:10px;background:var(--pdm-blue-soft); color:var(--pdm-text);font-size:11px;font-weight:600;text-align:center}.pdm-gantt-cell-edit.is-complete:hover{background:var(--pdm-blue);color:#fff;text-decoration:none}
.pdm-gantt-inline-editor{position:absolute;top:100%;left:236px;width:260px;padding:10px;background:var(--pdm-surface);border:1px solid var(--pdm-border);border-radius:6px;box-shadow:0 4px 14px var(--pdm-shadow);cursor:default}.pdm-gantt-inline-editor.is-dates{left:216px;width:350px}.pdm-gantt-inline-editor>div:last-child{display:flex;justify-content:flex-end;gap:8px;margin-top:8px}.pdm-gantt-inline-editor button{border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-surface);color:var(--pdm-text);padding:5px 9px;cursor:pointer}
.pdm-plan-date-range.el-date-editor,.pdm-gantt-inline-editor .el-date-editor{width:100%;min-width:0;box-sizing:border-box}
.pdm-plan-stage-dot.is-neutral{background:var(--pdm-muted);box-shadow:none}

.pdm-plan-page {
  container: plan-view / inline-size;
  --gantt-row: 35px;
  --gantt-head: 72px;
  --gantt-track: color-mix(in srgb, var(--plan-accent) 20%, var(--pdm-surface));
}
.pdm-plan-page.is-plan-fullscreen {
  position:fixed;
  inset:0;
  z-index:1500;
  box-sizing:border-box;
  padding-block:8px;
  height:100%;
  background:var(--pdm-bg);
}
.pdm-plan-panel { min-width:0; min-height:min(380px, 80%); }
.pdm-plan-compact { display:none; }
.pdm-plan-compact {
  flex:none;
  flex-wrap:wrap;
  gap:5px 14px;
  padding:6px;
  align-items:center;
  font-size:var(--pdm-font-size-body);
  color:var(--pdm-muted);
}
.pdm-plan-compact.is-fullscreen { display:flex; }
.pdm-plan-compact strong, .pdm-plan-compact b { color:var(--pdm-text); overflow-wrap:anywhere; }
.pdm-plan-compact button { margin-left:auto; }
.pdm-plan-scale button[aria-pressed=true] { color:var(--plan-accent); border-color:var(--plan-accent); }
.pdm-plan-page .pdm-plan-zoom, .pdm-plan-page .pdm-plan-zoom button { border-radius:999px; }
.pdm-plan-view-actions .pdm-plan-fullscreen { display:inline-flex; gap:4px; align-items:center; justify-content:center; }
.pdm-gantt-table {
  display:grid;
  grid-template-columns:var(--info-width) minmax(0,1fr);
  align-content:start;
  --info-columns:minmax(0,1fr) 86px 80px 80px 120px 60px 100px 32px;
  font-variant-numeric:tabular-nums;
}
.pdm-gantt-table.is-info-collapsed { --info-columns:minmax(0,1fr) 86px 46px 28px; }
.pdm-gantt-table.is-narrow { --info-columns:minmax(0,1fr) 25px; }
.pdm-gantt-table .pdm-gantt-info-head, .pdm-gantt-table .pdm-gantt-info-row {
  grid-template-columns:var(--info-columns);
  box-shadow:inset -1px 0 var(--pdm-border);
  z-index:5;
  font-size:var(--pdm-font-size-body);
}
.pdm-gantt-table.has-task-actions :is(.pdm-gantt-info-head,.pdm-gantt-info-row) {
  grid-template-columns:var(--action-width) var(--info-columns);
}
.pdm-gantt-table.is-wide-detail :is(.pdm-gantt-info-head,.pdm-gantt-info-row) { left:auto; }
.pdm-gantt-table .pdm-gantt-info-head { z-index:8; font-size:var(--pdm-font-size-heading); }
.pdm-gantt-table .pdm-gantt-head { height:var(--gantt-head); background:var(--pdm-surface-muted); }
.pdm-gantt-table .pdm-gantt-info-row, .pdm-gantt-table .pdm-gantt-timeline-row {
  box-sizing:border-box;
  height:var(--gantt-row);
  font-size:var(--pdm-font-size-body);
}
.pdm-gantt-table .pdm-gantt-info-row .pdm-gantt-name {
  justify-content:flex-start;
  padding:0 4px 0 var(--gantt-indent);
  text-align:left;
  gap:4px;
}
.pdm-gantt-name > svg { flex:none; }
.pdm-gantt-name strong { font-size:var(--pdm-font-size-body); }
.is-task .pdm-gantt-name strong { font-weight:400; }
.pdm-gantt-table .pdm-gantt-name small, .pdm-gantt-stage-cell { line-height:14px; margin:0; }
.pdm-gantt-table .pdm-gantt-stage-cell { vertical-align:middle; padding:0 4px; }
.pdm-gantt-table .pdm-gantt-info-row > span { min-width:0; }
.pdm-gantt-table .pdm-gantt-info-row > .pdm-gantt-name > em {
  flex:none;
  font-size:var(--pdm-font-size-caption);
  font-style:normal;
  font-weight:600;
}
.pdm-plan-page .is-lagging:not(.pdm-gantt-bar) { color:var(--pdm-danger); }
.pdm-plan-page .is-risk:not(.pdm-gantt-bar) { color:var(--pdm-orange); }
.pdm-gantt-table :is(.pdm-gantt-info-row,.pdm-gantt-timeline-row).is-stage { background:var(--pdm-surface-muted); }
.pdm-gantt-table :is(.pdm-gantt-info-row,.pdm-gantt-timeline-row).is-project { background:color-mix(in srgb,var(--plan-accent) 7%,var(--pdm-surface)); }
.pdm-gantt-info-row:is(:hover,:focus-within), .pdm-gantt-info-row:is(:hover,:focus-within) + .pdm-gantt-timeline-row,
.pdm-gantt-info-row:has(+ .pdm-gantt-timeline-row:hover), .pdm-gantt-table .pdm-gantt-timeline-row:hover {
  background:var(--plan-accent-soft);
}
.pdm-gantt-info-row:has(+ .pdm-gantt-timeline-row:hover), .pdm-gantt-info-row:is(:hover,:focus-within) {
  box-shadow:inset 3px 0 var(--plan-accent),inset -1px 0 var(--pdm-border);
}
.pdm-gantt-table .pdm-gantt-inline-editor { max-width:calc(100vw - 48px); }
.pdm-gantt-table.is-info-collapsed .pdm-gantt-inline-editor { left:25px; }
.pdm-gantt-table.is-wide-detail .pdm-gantt-inline-editor { left:0; }
.pdm-gantt-head-primary { padding-left:23px; white-space:nowrap; }
.is-narrow .pdm-gantt-head-primary { font-size:var(--pdm-font-size-caption); white-space:normal; line-height:1.2; }
.pdm-gantt-timeline-row { cursor:pointer; }
.pdm-gantt-table .pdm-gantt-gridline { opacity:.68; }
.pdm-gantt-calendar-band { white-space:nowrap; overflow:clip; }
.pdm-gantt-calendar-band > span {
  position:sticky;
  left:var(--info-width);
  right:0;
  padding-inline:3px;
}
.pdm-gantt-table.is-wide-detail .pdm-gantt-calendar-band > span { left:0; }
.pdm-gantt-table .pdm-gantt-tick { top:52px; }
.pdm-gantt-table .pdm-gantt-tick.is-first.is-week { padding-inline-start:12px; }
.pdm-gantt-table .pdm-gantt-tick.is-first .pdm-gantt-tick__week-start { left:1px; }
.pdm-gantt-table .pdm-gantt-calendar-shade.is-header { top:52px; }
.pdm-gantt-table :is(.pdm-gantt-today,.pdm-gantt-shipping).is-header { top:36px; }
.pdm-gantt-table .pdm-gantt-today, .pdm-gantt-table .pdm-gantt-shipping { border-left-width:1px; border-left-style:dashed; pointer-events:none; }
.pdm-gantt-table .is-header:is(.pdm-gantt-today,.pdm-gantt-shipping) { pointer-events:auto; }
.pdm-gantt-table .pdm-gantt-calendar-band.is-year { height:18px; }
.pdm-gantt-table .pdm-gantt-calendar-band.is-month { top:18px; height:18px; }
.pdm-gantt-table .is-header .pdm-gantt-today__label, .pdm-gantt-table .is-header .pdm-gantt-shipping__label {
  top:0;
  bottom:auto;
  border:0;
  border-radius:4px;
  font-weight:600;
}
.pdm-gantt-table .pdm-gantt-today__label { background:color-mix(in srgb,var(--pdm-danger) 9%,var(--pdm-surface)); }
.pdm-gantt-table .pdm-gantt-shipping__label { background:color-mix(in srgb,var(--pdm-green) 10%,var(--pdm-surface)); }
.pdm-gantt-table .is-header::before { display:none; }
.pdm-gantt-table .pdm-gantt-baseline { height:3px; bottom:5px; }
.pdm-gantt-bar {
  --progress:0%;
  --gantt-progress-tone:var(--plan-accent);
  position:absolute;
  z-index:3;
  top:calc(50% - 8px);
  height:14px;
  border-radius:5px;
  background:color-mix(in srgb,var(--gantt-progress-tone) 21%,var(--pdm-surface));
}
.pdm-gantt-bar__fill {
  position:absolute;
  inset:0 auto 0 0;
  width:var(--progress);
  border-radius:inherit;
  background:var(--gantt-progress-tone);
  pointer-events:none;
}
.pdm-gantt-bar.is-stage { --gantt-progress-tone:var(--pdm-muted); }
.pdm-gantt-bar.is-risk { --gantt-progress-tone:var(--pdm-orange); }
.pdm-gantt-bar.is-lagging { --gantt-progress-tone:var(--pdm-danger); }
.pdm-gantt-table .pdm-gantt-bar.is-neutral { --gantt-progress-tone:var(--pdm-muted); }
.pdm-gantt-bar.is-milestone {
  height:12px;
  top:calc(50% - 6px);
  border-radius:2px;
  background:var(--gantt-progress-tone);
  transform:rotate(45deg);
}
.pdm-gantt-table .pdm-gantt-bar .pdm-gantt-resize-handle { top:50%; height:22px; transform:translateY(-50%); opacity:0; }
.pdm-gantt-bar:is(:hover,:focus-within) .pdm-gantt-resize-handle { opacity:1; }
.pdm-gantt-bar b { display:none; }
.pdm-gantt-table.is-narrow .pdm-gantt-bar:not(.is-stage) b {
  position:absolute;
  left:var(--progress-left);
  right:var(--progress-right);
  top:50%;
  transform:translateY(-50%);
  display:block;
  padding-inline:4px;
  border-radius:4px;
  background:var(--progress-bg);
  font-size:var(--pdm-font-size-caption);
  font-weight:500;
  pointer-events:none;
}
.pdm-gantt-table.is-narrow .pdm-gantt-bar.is-milestone b { display:none; }
.pdm-plan-page .pdm-plan-legend {
  flex:none;
  min-width:0;
  flex-wrap:wrap;
  align-content:center;
  gap:4px 16px;
  min-height:36px;
  font-size:var(--pdm-font-size-caption);
}
.pdm-plan-legend > span { white-space:nowrap; }
.pdm-plan-legend > strong { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; max-width:220px; color:var(--pdm-text); }
.pdm-plan-legend i.is-plan { background:var(--gantt-track); }
.pdm-plan-legend i.is-progress { background:var(--plan-accent); }
@container plan-view (max-width:1040px) {
  .pdm-plan-page .pdm-plan-summary:not(.is-revealed) { display:none !important; }
  .pdm-plan-compact { display:flex; }
  .pdm-plan-legend > small { display:none; }
  .pdm-plan-page .pdm-plan-summary.is-revealed { grid-template-columns:repeat(auto-fit,minmax(min(100%,165px),1fr)) !important; }
}
@container plan-view (max-width:740px) {
  .pdm-plan-page .pdm-plan-legend { gap:4px 9px; min-height:62px; padding:5px 8px; }
  .pdm-plan-compact { gap:4px 9px; }
  .pdm-plan-panel { min-height:435px; }
}
@media (prefers-reduced-motion:no-preference) {
  .pdm-gantt-table .pdm-gantt-bar__fill { transition:width .25s ease; }
  .pdm-gantt-table:not(:has(.is-dragging)) .pdm-gantt-bar, .pdm-gantt-baseline {
    transition:left .16s ease,width .16s ease;
  }
  .pdm-gantt-table .pdm-gantt-timeline-row, .pdm-gantt-table .pdm-gantt-info-row { animation:plan-row-in .15s ease-out; }
  @keyframes plan-row-in { from { opacity:.35; } to { opacity:1; } }
}
</style>
