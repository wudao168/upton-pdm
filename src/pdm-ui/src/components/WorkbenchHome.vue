<script setup lang="ts">
import PersonName from './PersonName.vue'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, canViewTab } = useProjectCenterAccess()
import ProjectTodoFields from './ProjectTodoFields.vue'
import { projectRecordLogRows } from '../projectRecordLog'
import { ArrowDownWideNarrow, CheckCircle2, ChevronRight, FolderTree, ListTodo } from '@lucide/vue'
import { addProjectManagerNote, createProjectTodo, getMaterialRelationCompleteness, readProjectOverviewRecords, readProjectOpl, listProjectPlanVersions, readProjectPlanPortfolio, readProjectValidationPlanSummaries } from '../api'
import OverviewTimeline from './OverviewTimeline.vue'
import ProjectReleaseChangeOverview from './ProjectReleaseChangeOverview.vue'
import { ElMessage } from '../statusMessage'
import { useDirectoryDisplayName } from '../userDisplay'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { AuditEntry, DocumentNode, DrawingReviewPackage, MaterialCodeApplication, MaterialRelationCompleteness, PdmUser, ProjectPlan, ProjectPlanPortfolio, ProjectSummary, ProjectValidationPlan, ReleasePackageSummary } from '../types'

const props = withDefaults(defineProps<{
  active?: boolean
  project: ProjectSummary
  projects: ProjectSummary[]
  users: PdmUser[]
  selected: DocumentNode
  currentUsername?: string
  hasDocuments: boolean
  modelCount: number
  drawingCount: number
  bomPendingCount: number
  pendingBomItems?: import('../types').BomItem[]
  standardCount: number
  nonStandardCount: number
  electricalCount: number
  standardItemIds: string[]
  nonStandardItemIds: string[]
  electricalItemIds: string[]
  drawingReviews: DrawingReviewPackage[]
  materialApplications: MaterialCodeApplication[]
  releasePackages: ReleasePackageSummary[]
  releasePackage: ReleasePackageSummary | null
  pending: boolean
  token: string
  canAddManagerNote: (projectId: string) => boolean
}>(), { active: true })

const emit = defineEmits<{ selectProject: [projectId: string]; documents: []; bom: [kind?: import('../types').BomKind]; opl: []; projectPlan: [taskId?: string]; validationPlan: []; release: [] }>()

const activeProject = computed(() => props.projects.find(item => item.id === props.project.id) ?? props.project)
const rootProject = computed(() => {
  const rootId = activeProject.value.rootProjectId ?? activeProject.value.parentProjectId
  return rootId ? props.projects.find(item => item.id === rootId) ?? activeProject.value : activeProject.value
})
const canReadOpl = computed(() => activeProject.value.canReadContent && canViewTab('opl')
  && activeProject.value.effectiveProjectPermissions?.includes('project.opl.view') === true)

const recordProjects = computed(() => [...new Map([rootProject.value, ...props.projects, activeProject.value]
  .filter(item => item.id === rootProject.value.id || item.parentProjectId === rootProject.value.id || item.rootProjectId === rootProject.value.id)
  .map(item => [item.id, item])).values()])
const projectRecordError = ref('')
const oplPendingCount = ref(0)
const oplSummaryFailed = ref(false)
const alertDetail = ref<'attention' | 'approval'>()
const alertDetailOpen = computed({ get: () => !!alertDetail.value, set: open => { if (!open) alertDetail.value = undefined } })
const planPortfolio = ref<ProjectPlanPortfolio | null>(null)
const initialBaseline = ref<ProjectPlan | null>(null)
const baselineUnavailable = ref(false)
const validationPlanState = ref<ProjectValidationPlan['state'] | null>(null)
const relationCompleteness = ref<MaterialRelationCompleteness | null>(null)
const managerNotes = ref<AuditEntry[]>([])
const projectRecordHistory = ref<AuditEntry[]>([])
const displayedProjectRecordHistory = computed(() => projectRecordLogRows(projectRecordHistory.value))
const managerNoteDialogOpen = ref(false)
const savedManagerNote = ref<{ projectId: string; content: string; entry: AuditEntry }>()
const managerNoteTarget = ref<{ id: string; code: string; name: string } | null>(null)
const canEditManagerNote = computed(() => Boolean(managerNoteTarget.value && props.canAddManagerNote(managerNoteTarget.value.id)))
const managerNoteContent = ref('')
const savingManagerNote = ref(false)
const todoDueDate = ref<string>()
const todoRecipients = ref<string[]>([])
let overviewRequestId = 0

const canReadReleaseOverview = computed(() => activeProject.value.canReadContent && canViewTab('release')
  && activeProject.value.effectiveProjectPermissions?.includes('release.view') === true)
const releaseOverviewRefresh = ref(0)

function projectDesignLeads(project: ProjectSummary) {
  return project.designLeads?.length ? project.designLeads : project.designLead ? [project.designLead] : []
}

async function fetchOperationalSummary() {
  const requestId = ++overviewRequestId, token = props.token
  if (!token) {
    initialBaseline.value = null; baselineUnavailable.value = false; planPortfolio.value = null
    validationPlanState.value = null; relationCompleteness.value = null; oplPendingCount.value = 0; oplSummaryFailed.value = false
    managerNotes.value = []; projectRecordHistory.value = []; projectRecordError.value = ''
    return
  }
  const visibleProjects = recordProjects.value
  const planRead = (async () => {
    const [planResult] = await Promise.allSettled([readProjectPlanPortfolio(rootProject.value.id, token)])
    if (requestId !== overviewRequestId) return
    planPortfolio.value = planResult.status === 'fulfilled' ? planResult.value : null
    if (planResult.status === 'fulfilled') {
      const current = activePlan.value
      if (current?.baselineVersion) {
        try {
          const versions = await listProjectPlanVersions(current.projectId, token)
          if (requestId !== overviewRequestId) return
          baselineUnavailable.value = false
          initialBaseline.value = [...versions.map(item => item.snapshot), current]
            .filter(item => item.baselineVersion > 0)
            .sort((a, b) => a.baselineVersion - b.baselineVersion || a.updatedAt.localeCompare(b.updatedAt))[0] ?? null
          if (initialBaseline.value?.baselineVersion !== 1) { initialBaseline.value = null; baselineUnavailable.value = true }
        } catch {
          if (requestId !== overviewRequestId) return
          baselineUnavailable.value = true
        }
      } else { initialBaseline.value = null; baselineUnavailable.value = false }
    } else { initialBaseline.value = null; baselineUnavailable.value = false }
  })()
  const validationProjectId = activeProject.value.id
  const validationRead = (activeProject.value.canReadContent && canViewTab('validation-plan')
    ? readProjectValidationPlanSummaries([validationProjectId], token)
    : Promise.resolve(null)).then(value => {
    if (requestId === overviewRequestId) {
      validationPlanState.value = value && !value.deniedProjectIds.includes(validationProjectId)
        ? value.plans.find(plan => plan.projectId === validationProjectId)?.state ?? null : null
    }
  }, () => { if (requestId === overviewRequestId) validationPlanState.value = null })
  const relationRead = (activeProject.value.canReadContent && canViewTab('bom') && projectWritable.value ? getMaterialRelationCompleteness(activeProject.value.id, token) : Promise.resolve(null)).then(value => {
    if (requestId === overviewRequestId) relationCompleteness.value = value
  }, () => { if (requestId === overviewRequestId) relationCompleteness.value = null })
  const recordsRead = (canViewTab('records') ? readProjectOverviewRecords(activeProject.value.id, token) : Promise.resolve([])).then(records => {
    if (requestId !== overviewRequestId) return
    const visibleIds = new Set(visibleProjects.map(item => item.id.toLowerCase()))
    const projectAudits = [...new Map(records.filter(entry => visibleIds.has(entry.entityId.toLowerCase())).map(entry => [entry.id, entry])).values()]
      .sort((left, right) => right.occurredAt.localeCompare(left.occurredAt))
    managerNotes.value = projectAudits.filter(entry => entry.action === 'project.manager-note').slice(0, 30)
    projectRecordHistory.value = projectAudits.filter(isProjectRecordHistoryEntry).slice(0, 50)
    projectRecordError.value = ''
  }, () => { if (requestId === overviewRequestId) projectRecordError.value = '项目记录读取失败，请刷新页面后重试。' })
  const oplRead = (canReadOpl.value ? readProjectOpl(activeProject.value.id, token, false) : Promise.resolve(null)).then(value => {
    if (requestId !== overviewRequestId) return
    oplPendingCount.value = (value?.rows ?? []).filter(row => !['已完成', '已作废'].includes(row.issue.status)
      && (activeProject.value.id === rootProject.value.id || row.issue.relatedProjectId === activeProject.value.id)).length
    oplSummaryFailed.value = false
  }, () => { if (requestId === overviewRequestId) { oplPendingCount.value = 0; oplSummaryFailed.value = true } })
  await Promise.all([planRead, validationRead, relationRead, recordsRead, oplRead])
}

const refreshingOverview = ref(false)
let overviewTimer: number | undefined
async function loadOperationalSummary() {
  refreshingOverview.value = true
  const requestId = overviewRequestId + 1
  try { await fetchOperationalSummary() }
  finally { if (requestId === overviewRequestId) refreshingOverview.value = false }
}
watch([() => props.project.id, () => props.token, () => recordProjects.value.map(item => item.id).join('|'), () => ['bom', 'opl', 'validation-plan'].map(tab => canViewTab(tab)).join('|'), () => activeProject.value.canReadContent, canReadOpl], () => {
  managerNotes.value = []; projectRecordHistory.value = []; projectRecordError.value = ''
  managerNoteDialogOpen.value = false; managerNoteTarget.value = null
  alertDetail.value = undefined; oplPendingCount.value = 0; oplSummaryFailed.value = false
  validationPlanState.value = null; relationCompleteness.value = null
  initialBaseline.value = null
  baselineUnavailable.value = false
  return loadOperationalSummary()
}, { immediate: true })
function refreshOverview() {
  void loadOperationalSummary()
  releaseOverviewRefresh.value++
}
onMounted(() => {
  overviewTimer = window.setInterval(() => {
    if (props.active && !document.hidden && !refreshingOverview.value) refreshOverview()
  }, 300_000)
})
onBeforeUnmount(() => { window.clearInterval(overviewTimer); ++overviewRequestId })

function assignedPeople(usernames: Array<string | undefined>) {
  const uniqueUsernames = [...new Set(usernames.flatMap(item => item?.split('、') ?? []).map(item => item.trim()).filter((item): item is string => Boolean(item)))]
  return uniqueUsernames.map(username => ({
    username,
    name: personName(username),
  }))
}

const stageNames: Record<string, string> = {
  Design: '设计', MaterialPreparation: '备料', Assembly: '装配', Commissioning: '调试',
  ClientCommissioning: '客户端调试', AcceptanceProgress: '验收推进', FinalAcceptance: '终验收',
  Paused: '暂停', Cancelled: '取消', Terminated: '终止',
}
const activePlanItem = computed(() => planPortfolio.value?.projects?.find(item => item.projectId === activeProject.value.id)
  ?? planPortfolio.value?.projects?.find(item => item.isRoot)
  ?? null)
const activePlan = computed(() => activePlanItem.value?.plan ?? null)
function plannedStage(item?: ProjectPlanPortfolio['projects'][number] | null) {
  if (!item?.hasPlan) return undefined
  const isPlanStage = (code?: string) => Boolean(code && (Object.hasOwn(stageNames, code)
    || item.plan?.stages?.some(stage => stage.code === code)))
  return isPlanStage(item.currentStage) ? item.currentStage
    : isPlanStage(item.plan?.currentStage) ? item.plan?.currentStage : undefined
}

function plannedStageLabel(item?: ProjectPlanPortfolio['projects'][number] | null, stage = plannedStage(item)) {
  if (!stage) return '未排程'
  return item?.plan?.stages?.find(definition => definition.code === stage)?.name ?? stageNames[stage] ?? '未排程'
}

const projectStageLabel = computed(() => plannedStageLabel(activePlanItem.value))
const projectProgress = computed(() => activePlanItem.value?.hasPlan
  ? activePlanItem.value.completionPercent
  : activeProject.value.id === rootProject.value.id && planPortfolio.value?.projects?.some(item => item.hasPlan)
    ? planPortfolio.value.completionPercent
    : null)
const projectHealth = computed<{ label: string; tone: 'success' | 'warning' | 'danger' }>(() => {
  if (!activePlanItem.value?.hasPlan) return { label: '计划未建立', tone: 'warning' }
  if (activePlanItem.value.isLagging) return { label: '已滞后', tone: 'danger' }
  if (activePlanItem.value.isAtRisk) return { label: '有风险', tone: 'warning' }
  return { label: '正常', tone: 'success' }
})

function displayDate(value?: string | null) {
  if (!value) return '—'
  return value.slice(0, 10).replaceAll('-', '/')
}

const projectFinish = computed(() => displayDate(activePlanItem.value?.forecastFinish
  ?? activePlanItem.value?.plannedFinish
  ?? (activeProject.value.id === rootProject.value.id ? planPortfolio.value?.plannedFinish : undefined)))

function addPlanDays(value: string, days: number) {
  const [year, month, day] = value.slice(0, 10).split('-').map(Number)
  const date = new Date(Date.UTC(year, month - 1, day))
  date.setUTCDate(date.getUTCDate() + days)
  return date.toISOString().slice(0, 10)
}

function dayDifference(start: string, finish: string) {
  return Math.round((new Date(`${finish}T00:00:00`).getTime() - new Date(`${start}T00:00:00`).getTime()) / 86_400_000)
}

const shippingDate = computed(() => {
  const plan = activePlan.value
  if (!plan) return ''
  const deliveryStages = new Set((plan.stages ?? []).filter(stage => stage.participatesInDelivery !== false).map(stage => stage.code))
  const finishes = plan.tasks
    .filter(task => !plan.stages?.length || deliveryStages.has(task.stage))
    .map(task => task.plannedFinish)
    .filter(Boolean)
    .sort()
  return finishes.slice(-1)[0] ?? plan.plannedFinish ?? ''
})

const shippingCountdownState = computed(() => {
  if (!shippingDate.value) return { label: '距发货', value: '—', detail: '未排程', tone: 'neutral' }
  const days = dayDifference(new Date().toISOString().slice(0, 10), shippingDate.value)
  const detail = displayDate(shippingDate.value)
  if (days > 0) return { label: '距发货', value: String(days), detail, tone: 'info' }
  if (days === 0) return { label: '今日发货', value: '0', detail, tone: 'danger' }
  return { label: '已超期', value: String(Math.abs(days)), detail, tone: 'danger' }
})

const personName = useDirectoryDisplayName(() => props.users)

function phaseOwnerText(project: ProjectSummary, stage?: string) {
  const owners = project.phaseOwners ?? {}
  const usernames = stage === 'Design'
    ? (project.designers.length ? project.designers : projectDesignLeads(project))
    : stage === 'MaterialPreparation' ? [owners.StandardProcurement, owners.NonStandardProcurement]
      : stage === 'Assembly' ? [owners.MechanicalAssembly, owners.ElectricalAssembly]
        : stage === 'Commissioning' || stage === 'ClientCommissioning' ? [owners.ElectricalCommissioning]
          : stage === 'AcceptanceProgress' || stage === 'FinalAcceptance' ? [owners.Acceptance]
            : [project.primaryProjectManager ?? rootProject.value.primaryProjectManager]
  const names = assignedPeople(usernames).map(person => person.name)
  return names.length ? names.join('、') : '—'
}

function currentStageFinish(item: NonNullable<ProjectPlanPortfolio['projects'][number]>) {
  const stage = plannedStage(item)
  if (!stage) return ''
  const stageSchedule = item.plan?.stageSchedules?.find(schedule => schedule.stage === stage)
  if (stageSchedule) return addPlanDays(stageSchedule.startDate, Math.max(1, stageSchedule.durationDays) - 1)
  return item.plan?.tasks
    .filter(task => task.stage === stage && Boolean(task.plannedFinish))
    .map(task => task.plannedFinish)
    .sort()
    .slice(-1)[0] ?? ''
}

function remainingWorkPeriod(item: NonNullable<ProjectPlanPortfolio['projects'][number]>) {
  if (!item.hasPlan) return { label: '未排程', tone: 'neutral', basis: '当前阶段尚未建立计划' }
  const finish = currentStageFinish(item)
  if (!finish) return { label: '未排期', tone: 'neutral', basis: '当前阶段未设置计划完成日期' }
  const days = dayDifference(new Date().toISOString().slice(0, 10), finish)
  const basis = `当前阶段计划完成 ${displayDate(finish)}`
  if (days < 0) return { label: `逾期 ${Math.abs(days)} 天`, tone: 'danger', basis }
  if (days <= 7) return { label: `剩余 ${days} 天`, tone: 'warning', basis }
  return { label: `剩余 ${days} 天`, tone: 'success', basis }
}

function overdueTaskSummary(item: NonNullable<ProjectPlanPortfolio['projects'][number]>) {
  if (!item.hasPlan) return { lines: ['未排程'], tone: 'neutral', basis: '项目计划未建立' }
  const today = new Date().toISOString().slice(0, 10)
  const overdueTasks = (item.plan?.tasks ?? [])
    .filter(task => task.status !== 'Completed' && Boolean(task.plannedFinish) && dayDifference(task.plannedFinish, today) > 0)
    .sort((left, right) => right.plannedFinish.localeCompare(left.plannedFinish) || left.sortOrder - right.sortOrder)
  if (!overdueTasks.length) return { lines: ['正常'], tone: 'success', basis: '全部已到期子任务均已完成，或尚未到期' }
  const lines = overdueTasks.slice(0, 2).map(task => `${task.name} 延期 ${dayDifference(task.plannedFinish, today)} 天`)
  if (overdueTasks.length > 2) lines[1] = `${lines[1]}…`
  return {
    lines,
    tone: 'danger',
    basis: overdueTasks.map(task => `${task.name}：计划完成 ${displayDate(task.plannedFinish)}，延期 ${dayDifference(task.plannedFinish, today)} 天`).join('\n'),
  }
}

const portfolioRows = computed(() => (planPortfolio.value?.projects ?? []).map(item => {
  const project = props.projects.find(candidate => candidate.id === item.projectId)
  const stage = plannedStage(item)
  const currentTask = [...(item.plan?.tasks ?? [])]
    .filter(task => task.status !== 'Completed')
    .sort((left, right) => Number(right.status === 'InProgress') - Number(left.status === 'InProgress')
      || left.plannedFinish.localeCompare(right.plannedFinish)
      || left.sortOrder - right.sortOrder)[0]
  const engineers = project ? assignedPeople(project.designers).map(person => person.name) : []
  const period = remainingWorkPeriod(item)
  const overdue = overdueTaskSummary(item)
  const complete = item.hasPlan && item.completionPercent >= 100 && !currentTask
  const tone = complete ? 'done' : overdue.tone === 'danger' ? 'danger' : period.tone
  const category = tone === 'danger' ? '逾期' : tone === 'warning' ? '临期' : tone === 'neutral' ? '未排期' : ''
  const badge = complete ? '已完成' : tone === 'danger' && period.tone !== 'danger' ? '待办逾期'
    : tone === 'neutral' ? '未排期' : tone === 'success' ? '正常' : period.label
  return {
    ...item, tone, category, badge,
    project,
    stage,
    stageLabel: plannedStageLabel(item, stage),
    executor: currentTask?.assignee ? personName(currentTask.assignee)
      : engineers.length ? engineers.join('、') : project ? phaseOwnerText(project, stage) : '—',
    remainingWorkPeriod: period,
    overdueTaskSummary: overdue,
    currentTask,

  }
}))

const portfolioFilter = ref('全部')
const riskFirst = ref(true)
watch(() => planPortfolio.value?.rootProjectId, (id, previous) => {
  if (id && id !== previous) portfolioFilter.value = '全部'
})
const childRows = computed(() => portfolioRows.value.filter(row => !row.isRoot))
const portfolioFilters = computed(() => ['全部', '逾期', '临期', '未排期'].map(label => ({
  label, count: childRows.value.filter(row => label === '全部' || row.category === label).length,
})))
const visibleRows = computed(() => {
  const root = portfolioRows.value.find(row => row.isRoot)
  const rows = childRows.value.filter(row => portfolioFilter.value === '全部' || row.category === portfolioFilter.value)
  rows.sort((a, b) => (riskFirst.value ? Number(b.category === '逾期') - Number(a.category === '逾期') : 0)
    || a.projectCode.localeCompare(b.projectCode, 'zh-CN', { numeric: true }))
  return root ? [root, ...rows] : rows
})

function isProjectRecordHistoryEntry(entry: AuditEntry) {
  return entry.action === 'project.manager-note' || entry.action === 'project.todo.create'
}

function projectRecordHistoryLabel(entry: AuditEntry) {
  const project = props.projects.find(item => item.id === entry.entityId)
  return project ? `${project.code} · ${project.name}` : entry.entityId
}

function projectRecordHistoryType(entry: AuditEntry) {
  return entry.action === 'project.todo.create' ? '待办推送' : '项目经理备注'
}

function projectRecordHistoryTime(entry: AuditEntry) {
  return new Date(entry.occurredAt).toLocaleString('zh-CN', { hour12: false })
}

function addProjectRecordHistory(entries: AuditEntry[]) {
  projectRecordHistory.value = [...entries, ...projectRecordHistory.value.filter(existing => !entries.some(entry => entry.id === existing.id))]
    .sort((left, right) => right.occurredAt.localeCompare(left.occurredAt))
    .slice(0, 50)
}

function openManagerNote(projectId: string, projectCode: string, projectName: string) {
  if (savingManagerNote.value) return
  managerNoteTarget.value = { id: projectId, code: projectCode, name: projectName }
  managerNoteContent.value = ''
  savedManagerNote.value = undefined
  todoDueDate.value = undefined
  todoRecipients.value = []
  managerNoteDialogOpen.value = true
}

watch(managerNoteContent, content => {
  if (savedManagerNote.value?.content !== content.trim()) savedManagerNote.value = undefined
})
watch(managerNoteDialogOpen, open => { if (!open) savedManagerNote.value = undefined })

async function saveManagerNote() {
  if (savingManagerNote.value) return
  if (!canEditManagerNote.value) return ElMessage.warning('当前账号仅可查看项目记录。')
  const content = managerNoteContent.value.trim()
  const target = managerNoteTarget.value
  const token = props.token
  const dueDate = todoDueDate.value
  const recipients = [...todoRecipients.value]
  if (!target || !content || !token) return ElMessage.warning('请输入项目备注')
  if (dueDate && !recipients.length) return ElMessage.warning('设置待办截止日期时请选择接收人')
  const sameEditor = () => managerNoteDialogOpen.value && managerNoteTarget.value === target && props.token === token
    && managerNoteContent.value.trim() === content
  savingManagerNote.value = true
  try {
    const previous = savedManagerNote.value
    const entry = previous?.projectId === target.id && previous.content === content ? previous.entry : await addProjectManagerNote(target.id, content, token)
    if (sameEditor()) {
      savedManagerNote.value = { projectId: target.id, content, entry }
      managerNotes.value = [entry, ...managerNotes.value.filter(note => note.id !== entry.id)]
        .sort((left, right) => right.occurredAt.localeCompare(left.occurredAt))
        .slice(0, 30)
      addProjectRecordHistory([entry])
    }
    if (recipients.length) {
      await createProjectTodo(target.id, { content, dueDate, recipientUsernames: recipients, sourceNoteId: entry.id }, token)
      if (sameEditor()) {
        const names = recipients.map(username => personName(username)).join('、')
        const deadline = dueDate ? `；截止 ${dueDate}` : ''
        addProjectRecordHistory([{ ...entry, id: `${entry.id}:todo`, action: 'project.todo.create', detail: `创建待办并推送给 ${names}${deadline}：${content}`, relatedProjectNoteId: entry.id }])
      }
    }
    if (!sameEditor()) return
    managerNoteDialogOpen.value = false
    ElMessage.success(recipients.length ? `项目记录已保存，待办已推送给 ${recipients.length} 人` : '项目备注已记录')
  } catch (error) {
    console.error('项目记录保存失败', error)
    if (sameEditor()) ElMessage.error(savedManagerNote.value ? '项目日志已保存，待办推送失败，请重试。' : '项目日志保存失败，请检查权限或网络后重试。')
  }
  finally { savingManagerNote.value = false }
}

const todoRecipientCandidates = computed(() => props.users
  .filter(user => user.isActive)
  .sort((left, right) => left.displayName.localeCompare(right.displayName, 'zh-CN')))

type AlertItem = { key: string; label: string; count: number; tab: string; open: () => void }
const bomLabels = { Standard: '标准件BOM', NonStandard: '非标件BOM', Electrical: '电气件BOM', Unclassified: 'BOM分类' }
const visibleAlertItems = (items: AlertItem[]) => activeProject.value.canReadContent
  ? items.filter(item => item.count > 0 && canViewTab(item.tab) && (item.tab !== 'opl' || canReadOpl.value)) : []
const attentionItems = computed(() => {
  const rows = props.pendingBomItems?.filter(item => !item.manuallyExcluded) ?? []
  const items: AlertItem[] = (['Standard', 'NonStandard', 'Electrical', 'Unclassified'] as const).map(kind => ({
    key: kind, label: bomLabels[kind], tab: 'bom',
    count: props.pendingBomItems ? rows.filter(item => (!item.pendingClassification && item.kind && item.kind in bomLabels ? item.kind : 'Unclassified') === kind).length
      : kind === 'Unclassified' ? props.bomPendingCount : 0,
    open: () => emit('bom', kind),
  }))
  items.push({ key: 'relations', label: '关联物料', count: relationCompleteness.value?.incompleteGroupCount ?? 0, tab: 'bom', open: () => emit('bom') },
    { key: 'opl', label: 'OPL', count: oplPendingCount.value, tab: 'opl', open: () => emit('opl') })
  return visibleAlertItems(items)
})
const approvalItems = computed(() => {
  const items: AlertItem[] = [
    { key: 'drawing', label: '图档审核', count: props.drawingReviews.filter(item => ['InReview', 'PendingSupervisorApproval', 'WritingProperties'].includes(item.state)).length, tab: 'documents', open: () => emit('documents') },
    { key: 'validation', label: '质量计划', count: validationPlanState.value === 'PendingApproval' || validationPlanState.value === 1 ? 1 : 0, tab: 'validation-plan', open: () => emit('validationPlan') },
  ]
  const releases = [...props.releasePackages]
  if (props.releasePackage && !releases.some(item => item.id === props.releasePackage!.id)) releases.push(props.releasePackage)
  const counts = new Map<string, number>()
  for (const item of releases.filter(item => ['审批中', '工艺审核', '待批准', 'ProcessReview', 'Approval', 'Pending', 'Submitted', 'InReview'].includes(item.state))) {
    const label = item.scope?.startsWith('NonStandard') ? '非标件BOM' : item.scope?.startsWith('Standard') ? '标准件BOM' : item.scope?.startsWith('Electrical') ? '电气件BOM' : item.scope === 'Nameplate' ? '铭牌' : '发布审批'
    counts.set(label, (counts.get(label) ?? 0) + 1)
  }
  for (const [label, count] of counts) items.push({ key: label, label, count, tab: 'release', open: () => emit('release') })
  return visibleAlertItems(items)
})
const alertDetailLabel = computed(() => alertDetail.value === 'approval' ? '审批中' : '待处理')
const alertDetailItems = computed(() => alertDetail.value === 'approval' ? approvalItems.value : attentionItems.value)
function openAlertItem(item: AlertItem) {
  if (!activeProject.value.canReadContent || !canViewTab(item.tab) || item.tab === 'opl' && !canReadOpl.value) return
  alertDetail.value = undefined
  item.open()
}
const overviewAlerts = computed(() => [
  { key: 'attention' as const, label: '待处理', value: attentionItems.value.length, tone: attentionItems.value.length ? 'warning' : 'neutral' },
  { key: 'approval' as const, label: '审批中', value: approvalItems.value.length, tone: approvalItems.value.length ? 'info' : 'neutral' },
])

</script>

<template>
  <section class="pdm-workbench" aria-label="工作台主页面">
    <div class="pdm-overview-layout">
      <section class="pdm-panel pdm-overview-status" aria-label="项目状态与下一步">
        <header class="pdm-overview-panel-heading"><span><CheckCircle2 :size="18" /></span><h2>项目状态与下一步</h2><p>{{ projectStageLabel }}阶段 · {{ projectHealth.label }} · 项目进度 {{ projectProgress === null ? '—' : `${projectProgress}%` }} · 计划完成 {{ projectFinish }}</p></header>
        <div class="pdm-overview-status__body">
          <OverviewTimeline :plan="activePlan" :baseline="initialBaseline" :baseline-unavailable="baselineUnavailable" :shipping-date="shippingDate" :progress-tone="projectHealth.tone" @open-task="taskId => emit('projectPlan', taskId)" />
        </div>
      </section>
      <section class="pdm-panel pdm-overview-risk" aria-label="项目待办与风险">
        <header class="pdm-overview-panel-heading"><span><ListTodo :size="18" /></span><h2>项目待办与风险</h2></header>
          <div class="pdm-overview-alerts">
            <article class="pdm-overview-shipping" :class="`is-${shippingCountdownState.tone}`" aria-label="发货倒计时"><span>{{ shippingCountdownState.label }}</span><strong>{{ shippingCountdownState.value }}<small v-if="shippingDate">天</small></strong><em>{{ shippingCountdownState.detail }}</em></article>
            <button v-for="alert in overviewAlerts" :key="alert.key" type="button" :class="`is-${alert.tone}`" :aria-label="`查看${alert.label}`" @click="alertDetail = alert.key">
              <span>{{ alert.label }}</span><strong>{{ alert.value }}</strong><em>查看{{ alert.label }} <ChevronRight :size="13" /></em>
            </button>
          </div>
      </section>

      <div v-if="canReadReleaseOverview" class="pdm-overview-summary" aria-label="项目核心业务概览">
        <ProjectReleaseChangeOverview
          :project-id="activeProject.id"
          :token="token"
          :active="active"
          :refresh-version="releaseOverviewRefresh"
        />
      </div>

      <div class="pdm-overview-bottom">
        <article class="pdm-panel pdm-project-portfolio" aria-label="项目总览">
          <header class="pdm-overview-panel-heading pc-heading">
            <span><FolderTree :size="18" /></span><h2>项目总览</h2>
            <div v-if="childRows.length" class="pc-tools">
              <button v-for="filter in portfolioFilters" :key="filter.label" type="button" :aria-pressed="portfolioFilter === filter.label" @click="portfolioFilter = filter.label">{{ filter.label }} {{ filter.count }}</button>
              <button type="button" class="pc-sort" :aria-pressed="riskFirst" :title="riskFirst ? '切换为项目号排序' : '切换为逾期优先'" @click="riskFirst = !riskFirst"><ArrowDownWideNarrow :size="14" />{{ riskFirst ? '逾期优先' : '项目号排序' }}</button>
            </div>
            <button v-if="!portfolioRows.length && token" type="button" class="pdm-text-action" @click="openManagerNote(activeProject.id, activeProject.code, activeProject.name)">查看记录</button>
            <button type="button" class="pdm-overview-link" @click="emit('projectPlan')">进入项目计划 <ChevronRight :size="13" /></button>
          </header>
          <div class="pc-list" :key="portfolioFilter">
            <div @click="emit('selectProject', row.projectId)" v-for="row in visibleRows" :key="row.projectId" class="pc-card" :class="['pc-' + row.tone, { 'pc-root': row.isRoot, 'pdm-stat-card': !row.isRoot, 'pc-active': activeProject.id === row.projectId && !row.isRoot }]">
              <div class="pc-line pc-head">
                <span role="button" tabindex="0" class="pc-open" :aria-label="'进入项目 ' + row.projectCode" :title="row.projectCode + ' · ' + row.projectName" @keydown.enter.prevent="emit('selectProject', row.projectId)" @keydown.space.prevent="emit('selectProject', row.projectId)">
                  <span v-if="row.isRoot">主项目</span><strong>{{ row.projectCode }}</strong><span>{{ row.projectName }}</span>
                </span>
                <span class="pc-status" :title="row.overdueTaskSummary.tone === 'danger' ? row.overdueTaskSummary.basis : row.remainingWorkPeriod.basis">{{ row.badge }}</span>
              </div>
              <div class="pc-line pc-task" :title="[row.stageLabel, row.currentTask?.name, row.currentTask?.plannedFinish && '待办截止 ' + displayDate(row.currentTask.plannedFinish), row.remainingWorkPeriod.basis].filter(Boolean).join(' · ')">
                <small>节点</small><span>{{ row.currentTask?.name || (row.tone === 'done' ? '已完成' : row.stage ? row.stageLabel : '—') }}</span>
              </div>
              <div class="pc-line pc-people">
                <small>执行</small><PersonName class="pc-engineers" :name="row.executor" />
                <button v-if="canViewTab('records')" type="button" class="pdm-text-action pc-log" :title="managerNotes.find(note => note.entityId === row.projectId)?.detail || '查看日志'" :aria-label="`${canAddManagerNote(row.projectId) ? '维护' : '查看'} ${row.projectCode} 的日志`" @click.stop="openManagerNote(row.projectId, row.projectCode, row.projectName)">日志 ›</button>
              </div>
            </div>
            <p v-if="!portfolioRows.length">尚未加载项目计划总览</p>
            <p v-else-if="childRows.length && !visibleRows.some(row => !row.isRoot)">暂无{{ portfolioFilter }}子项目</p>
          </div>
        </article>

      </div>
    </div>

    <el-drawer v-model="alertDetailOpen" :title="`${alertDetailLabel}事项 · ${alertDetailItems.length}项`" size="min(520px, calc(100vw - 24px))" append-to-body>
      <p class="overview-alert-help">每个有事项的类别计为1项，下表显示各类别的明细数量。</p>
      <table class="overview-alert-details" :aria-label="`${alertDetailLabel}事项明细`">
        <thead><tr><th scope="col">事项</th><th scope="col">状态</th><th scope="col">明细数量</th><th scope="col">操作</th></tr></thead>
        <tbody>
          <tr v-for="item in alertDetailItems" :key="item.key"><td>{{ item.label }}</td><td>{{ alertDetailLabel }}</td><td>{{ item.count }}</td><td><button type="button" class="pdm-text-action" :aria-label="`查看${item.label}${alertDetailLabel}明细`" @click="openAlertItem(item)">查看明细</button></td></tr>
          <tr v-if="!alertDetailItems.length"><td colspan="4">{{ refreshingOverview ? '正在读取事项…' : `暂无${alertDetailLabel}事项` }}</td></tr>
        </tbody>
      </table>
      <p v-if="alertDetail === 'attention' && oplSummaryFailed" role="status" class="overview-alert-help">OPL事项读取失败，请刷新页面后重试。</p>
      <template #footer><button type="button" class="pdm-secondary-action" @click="alertDetailOpen = false">关闭</button></template>
    </el-drawer>

    <el-dialog v-model="managerNoteDialogOpen" class="pdm-manager-note-dialog" :title="managerNoteTarget ? '项目日志 · ' + managerNoteTarget.code : '项目日志'" width="520px" append-to-body>
      <template v-if="canEditManagerNote"><label class="pdm-dialog-field">备注内容<textarea v-model="managerNoteContent" class="pdm-manager-note-dialog__input" maxlength="1000" rows="5" placeholder="记录进度、风险或需要跟进的事项" aria-label="项目备注内容" /></label>
      <ProjectTodoFields v-model:due-date="todoDueDate" v-model:recipients="todoRecipients" :users="todoRecipientCandidates" :pending="savingManagerNote" /></template>
      <section class="pdm-project-record-history" aria-label="当前项目及子项目历史记录">
        <header><strong>历史记录</strong><span>当前项目及子项目</span></header>
        <p v-if="projectRecordError" role="alert">{{ projectRecordError }}</p>
        <div v-if="displayedProjectRecordHistory.length" class="pdm-project-record-history__list">
          <article v-for="entry in displayedProjectRecordHistory" :key="entry.id">
            <header><strong>{{ projectRecordHistoryLabel(entry) }}</strong><span>{{ projectRecordHistoryType(entry) }}</span></header>
            <p><span><PersonName :name="personName(entry.actor)" /></span><time>{{ projectRecordHistoryTime(entry) }}</time></p>
            <small>{{ entry.detail }}</small>
          </article>
        </div>
        <p v-else-if="!projectRecordError" class="pdm-project-record-history__empty">暂无历史记录</p>
      </section>
      <template #footer><el-button @click="managerNoteDialogOpen=false">{{ canEditManagerNote ? '取消' : '关闭' }}</el-button><el-button v-if="canEditManagerNote" type="primary" :loading="savingManagerNote" @click="saveManagerNote">保存记录</el-button></template>
    </el-dialog>


  </section>
</template>

<style scoped>
.overview-alert-help { color:var(--pdm-muted); font-size:12px; line-height:1.6; }
.overview-alert-details { width:100%; border-collapse:collapse; font-size:13px; }
.overview-alert-details th,.overview-alert-details td { padding:10px 4px; text-align:center; vertical-align:middle; border-bottom:1px solid var(--pdm-border-soft); }
.overview-alert-details th { color:var(--pdm-muted); font-weight:500; }
.overview-alert-details button { white-space:nowrap; }
@media (max-width: 1000px) {
  .pdm-overview-summary { display: block; min-height: auto; }
}
</style>

<style scoped>
.pdm-project-portfolio .pc-heading { display:flex; align-items:center; flex-wrap:wrap; height:auto; min-height:46px; gap:6px; padding-block:5px }
.pc-heading h2 { flex:none }
.pc-heading .pdm-overview-link { margin-left:auto }
.pc-tools,.pc-line,.pc-open,.pc-sort { display:flex; align-items:center; gap:5px; min-width:0 }
.pc-tools { flex-wrap:wrap; flex:1 1 auto }
.pc-tools button { border-radius:999px; height:28px; cursor:pointer }
@layer pdm-button-sizing {
  .pc-tools button[aria-pressed=true]:not(.pc-sort) { background:var(--pdm-theme-accent-soft) !important; border-color:var(--pdm-theme-accent) !important }
  .pc-tools button.pc-sort { margin-left:auto !important; width:auto !important; padding-inline:10px !important }
  .pc-list .pc-card.pdm-stat-card { padding:9px 12px !important; min-height:0 !important; height:auto !important; gap:3px !important }
}
.pc-list { container-type:inline-size; display:grid; grid-template-columns:repeat(auto-fit,minmax(min(100%,max(218px,calc((100% - 30px)/4))),1fr)); grid-auto-rows:max-content; gap:10px; align-content:start; overflow:auto; padding:10px 14px 18px; min-height:0; scrollbar-gutter:stable }
.pc-list>p,.pc-root { grid-column:1/-1 }
.pc-list>p { text-align:center }
.pc-card { cursor:pointer; --tone:var(--pdm-theme-accent); display:flex; flex-direction:column; gap:3px; min-width:0; font-size:var(--pdm-font-size-body) }
.pc-list .pc-root { background-color:var(--pdm-theme-accent-soft); border-radius:var(--pdm-stat-card-radius) !important; padding:9px 12px }
.pc-danger { --tone:#df423c }
.pc-warning { --tone:#bb700b }
.pc-neutral { --tone:#75849a }
.pc-done { --tone:#3280df }
.pc-active,.pc-card:hover,.pc-card:focus-within { outline:1px solid var(--pdm-theme-accent); outline-offset:1px }
.pc-line { min-height:20px }
.pc-open { flex:1; font-weight:600 }
.pc-open strong,.pc-open span:last-child,.pc-line>.pdm-person-names,.pc-task span { overflow:hidden; white-space:nowrap; text-overflow:ellipsis; min-width:0 }
.pc-open strong { flex-shrink:0; max-width:75% }
.pc-status,.pc-line small,.pc-log,.pc-open span:first-child { flex:none }
.pc-status { color:var(--tone); background:color-mix(in srgb,var(--tone) 10%,transparent); border-radius:999px; padding:2px 6px; font-size:var(--pdm-font-size-caption) }
.pc-line small { font-size:var(--pdm-font-size-caption); opacity:.78 }
.pc-people>.pdm-person-names { flex:1; display:block }
@container (min-width:640px) {
  .pc-list .pc-root { display:grid; grid-template-columns:minmax(0,1.3fr) repeat(2,minmax(0,1fr)); gap:18px; align-items:center }
}
</style>
