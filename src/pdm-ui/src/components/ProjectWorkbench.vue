<script setup lang="ts">
import { compareProjectsDescending } from '../projectOrder'
import { readPlmStorage } from '../plmStorage'
import AuditLog from './AuditLog.vue'
import ProjectShortTermGoalCard from './ProjectShortTermGoalCard.vue'
import DepartmentName from './DepartmentName.vue'
import CompanyName from './CompanyName.vue'
import PersonName from './PersonName.vue'
import SearchField from './SearchField.vue'
import { invalidateProjectAttention, readProjectAttentionFamily, useProjectAttention } from '../composables/useProjectAttention'
import ReleaseAttentionBorder from './ReleaseAttentionBorder.vue'
import UserSelect from './UserSelect'
import { canPerformProjectOperation, canViewProjectTab, projectCenterPermissions } from '../projectCenterAccess'

import { computed, defineAsyncComponent, nextTick, onBeforeUnmount, ref, useId, watch } from 'vue'
import { ElOption, ElSelect } from 'element-plus'
import { Calendar, ChevronLeft, ChevronRight, Clock, RotateCw as RefreshCw, Maximize2, Minimize2 } from '@lucide/vue'
import { readProjectWorkbench, readProjectOpl, readProjectOverviewRecords } from '../api'
import { deliveryDate, effectiveTasks, isEffective, isMine, progress, splitPeople, stageName } from '../projectWorkbench'
import type { WorkbenchData, WorkbenchProject, WorkbenchTab, WorkbenchView } from '../projectWorkbench'
import type { AuditEntry, OrganizationDirectory, OrganizationUnit, PdmUser, ProjectSummary } from '../types'
import type { OplRow, OplView } from '../projectOpl'
import { chinaToday } from '../projectCalendar'

const ProjectOplManager = defineAsyncComponent(() => import('./ProjectOplManager.vue'))
const props = withDefaults(defineProps<{ users: PdmUser[]; projects?: ProjectSummary[]; token: string; currentUsername: string; companyId: string; organizationUnits?: OrganizationUnit[]; organizationDirectory?: Pick<OrganizationDirectory, 'memberships' | 'managers'>; canViewAllWorkbench?: boolean; active?: boolean; showCompanyReviewEntry?: boolean; companyReviewRevision?: number; canUseManagerView?: boolean; preferManagedProjects?: boolean }>(), { active: true })
const emit = defineEmits<{ open: [projectId: string, tab?: WorkbenchTab, taskId?: string]; openRelease: [projectId: string, releasePackageId: string]; openCompanyReview: [] }>()
const data = ref<WorkbenchData>(), loading = ref(false), error = ref(''), scope = ref('company')
const navigationOptions = ref<Pick<WorkbenchData, 'views' | 'scopes'>>()
const workbenchView = ref<WorkbenchView | ''>('')
const selectedId = ref(''), query = ref(''), unit = ref(''), phaseFilter = ref(''), managerFilter = ref('')
const maximized = ref(false), oplFilter = ref('open')
const today = ref(chinaToday())
const timer = setInterval(() => { today.value = chinaToday() }, 60000)
const opl = ref<Record<string, OplView | null | undefined>>({}), oplErrors = ref<Record<string, string>>({})
const logEntries = ref<AuditEntry[]>([]), logError = ref(''), logLoading = ref(false), logDenied = ref(false)
const projectLog = ref<{ hasOpenPanel(): boolean }>()
const goalCard = ref<{ hasOpenPanel(): boolean }>()
const initialDetailsFinished = ref(false)
let loadedDetails = new Set<string>(), pendingDetails = new Map<string, Promise<void>>()
const oplPaginationId = "workbench-opl-pagination-" + useId()
const oplManager = ref<{ canCreate: boolean; openNew(): Promise<void>; hasOpenPanel(): boolean }>()
let generation = 0, logGeneration = 0
let pendingOpl = new Map<string, Promise<void>>()
const memoryKey = computed(() => `plm.workbench.review.${props.companyId}.${props.currentUsername}`)
const preferDivisionScope = computed(() => {
  const directory = props.organizationDirectory
  if (!directory || !props.currentUsername || !props.companyId) return false
  const units = new Map((props.organizationUnits ?? [])
    .filter(unit => unit.isActive && unit.organizationId === props.companyId)
    .map(unit => [unit.id, unit]))
  const username = props.currentUsername.trim().toLowerCase()
  const sameUser = (name: string | null | undefined) => name?.trim().toLowerCase() === username
  const managedUnits = directory.managers
    .filter(manager => units.has(manager.unitId) && (sameUser(manager.primaryManager) || manager.collaborativeManagers.some(sameUser)))
    .map(manager => manager.unitId)
  if (!props.canViewAllWorkbench && !managedUnits.length) return false
  const ownUnits = directory.memberships.filter(member => sameUser(member.username)).map(member => member.unitId)
  const visited = new Set<string>()
  for (const id of [...managedUnits, ...ownUnits]) {
    let unit = units.get(id)
    while (unit && !visited.has(unit.id)) {
      if (unit.kind === 'BusinessDivision') return true
      visited.add(unit.id)
      unit = unit.parentUnitId ? units.get(unit.parentUnitId) : undefined
    }
  }
  return false
})
let scopeChosenManually = false
const scopeLabels: Record<string, string> = { division: '事业部', company: '公司', manager: '我负责', sales: '我负责' }
const managesProject = (project: ProjectSummary) => isMine(project.primaryProjectManager, props.currentUsername)
  || project.collaborativeProjectManagers?.some(manager => isMine(manager, props.currentUsername))
const useManagedScope = computed(() => props.canUseManagerView === true && (props.preferManagedProjects
  || props.projects?.some(project => project.canReadContent && managesProject(project))))
const nameOf = (value?: string) => splitPeople(value).map(username => props.users.find(user => user.username.toLowerCase() === username)?.displayName || '姓名待补充').join('、') || '待分派'
const closed = (row: OplRow) => ['已完成', '已作废'].includes(row.issue.status)
const overdue = (row: OplRow) => !closed(row) && !!row.issue.dueDate && row.issue.dueDate < today.value
const all = computed(() => (data.value?.projects ?? []).filter(item => !['Completed', 'Cancelled', 'Terminated', '已完成', '已取消', '已终止'].includes(item.project.businessStatus || item.plan?.currentStage || '')))
const projectIds = computed(() => new Set(all.value.map(item => item.project.id)))
function rootId(item: WorkbenchProject) {
  const parent = item.project.rootProjectId || item.project.parentProjectId
  return parent && projectIds.value.has(parent) ? parent : item.project.id
}
const roots = computed(() => all.value.filter(item => rootId(item) === item.project.id))
const groups = computed(() => {
  const result = new Map<string, WorkbenchProject[]>()
  for (const item of all.value) {
    const key = rootId(item), family = result.get(key)
    if (family) family.push(item)
    else result.set(key, [item])
  }
  return result
})
const familyOf = (root: WorkbenchProject) => groups.value.get(root.project.id) ?? []
const scopedRoots = computed(() => {
  if (workbenchView.value || scope.value !== 'manager') return roots.value
  const managed = new Set(data.value?.projects.filter(item => managesProject(item.project)).map(rootId))
  return roots.value.filter(root => managed.has(root.project.id))
})
// 用户当前选中的项目先走共用详情队列，整页状态随后仍按原范围读取。
const listAttention = useProjectAttention(() => props.token, () => scopedRoots.value.map(item => item.project.id), () => props.active && initialDetailsFinished.value)
const units = computed(() => {
  const directory = (props.organizationUnits ?? []).filter(item => item.organizationId === props.companyId)
  const order = new Map<string, number>()
  const visit = (siblings: OrganizationUnit[]) => {
    for (const item of [...siblings].sort((a, b) => a.sortOrder - b.sortOrder || a.code.localeCompare(b.code, 'zh-CN', { numeric: true }))) {
      if (!order.has(item.name)) order.set(item.name, order.size)
      visit(directory.filter(child => child.parentUnitId === item.id))
    }
  }
  visit(directory.filter(item => !item.parentUnitId || !directory.some(parent => parent.id === item.parentUnitId)))
  return [...new Set(scopedRoots.value.map(item => item.project.executionUnitName).filter((name): name is string => !!name))]
    .sort((a, b) => (order.get(a) ?? Number.MAX_SAFE_INTEGER) - (order.get(b) ?? Number.MAX_SAFE_INTEGER) || a.localeCompare(b, 'zh-CN', { numeric: true }))
})
const plannedDelivery = (item: WorkbenchProject) => isEffective(item) ? deliveryDate(item) : undefined
const deliveryByRoot = computed(() => new Map(roots.value.map(root => [root.project.id, plannedDelivery(root) || familyOf(root).map(plannedDelivery).filter(Boolean).sort().at(-1)])))
const rootDelivery = (root: WorkbenchProject) => deliveryByRoot.value.get(root.project.id)
const selectedDeliveryDate = computed(() => selected.value && rootDelivery(selected.value))
const deliveryDays = computed(() => {
  const finish = selectedDeliveryDate.value
  return finish ? Math.round((Date.parse(`${finish}T00:00:00Z`) - Date.parse(`${today.value}T00:00:00Z`)) / 86400000) : null
})
const deliveryCountdown = computed(() => {
  const days = deliveryDays.value
  if (days === null) return '未排程'
  return days > 0 ? `${days}天` : days === 0 ? '今天交付' : `逾期${-days}天`
})
const selectedProgress = computed(() => selected.value ? progress(selected.value) : null)
const progressPhase = (item: WorkbenchProject) => isEffective(item) ? stageName(item) : item.plan ? '计划未生效' : '未排程'
const phaseOptions = computed(() => {
  const order = new Map<string, number>()
  for (const item of scopedRoots.value) for (const stage of item.plan?.stages ?? []) if (!order.has(stage.name)) order.set(stage.name, order.size)
  return [...new Set(scopedRoots.value.map(progressPhase))].sort((a, b) => (order.get(a) ?? 999) - (order.get(b) ?? 999) || a.localeCompare(b, 'zh-CN'))
})
const managerKey = (item: WorkbenchProject) => item.project.primaryProjectManager?.trim().toLowerCase() || '__unassigned'
const managerOptions = computed(() => [...new Set(scopedRoots.value.map(managerKey))]
  .map(value => ({ value, label: value === '__unassigned' ? '待分派' : nameOf(value) }))
  .sort((a, b) => a.label.localeCompare(b.label, 'zh-CN')))
const searchText = computed(() => query.value.trim().toLowerCase())
const filteredRoots = computed(() => scopedRoots.value.filter(root => (!unit.value || root.project.executionUnitName === unit.value)
  && (!phaseFilter.value || progressPhase(root) === phaseFilter.value)
  && (!managerFilter.value || managerKey(root) === managerFilter.value)
  && (!searchText.value || familyOf(root).some(({ project: p }) => [p.code, p.name, p.customerName, p.primaryProjectManager, nameOf(p.primaryProjectManager), p.designLead, nameOf(p.designLead)].join(' ').toLowerCase().includes(searchText.value))))
  .sort((a, b) => compareProjectsDescending(a.project, b.project)))
const warningsByProject = computed(() => new Map(filteredRoots.value.map(item => [item.project.id, listAttention.reasons(item.project.id, item, true)])))
const projectWarnings = (item: WorkbenchProject) => warningsByProject.value.get(item.project.id) ?? []
const selected = computed(() => filteredRoots.value.find(item => item.project.id === selectedId.value))
const goalPermissions = computed(() => selected.value ? projectCenterPermissions(selected.value.project, []) : [])
const canReadGoal = computed(() => !!selected.value?.project.canReadContent && canViewProjectTab(goalPermissions.value, 'overview'))
const canEditGoal = computed(() => canReadGoal.value && !!selected.value?.canMaintainRecord && canPerformProjectOperation(goalPermissions.value, 'write'))
const selectedOplProject = computed(() => props.projects?.find(project => project.id === selectedId.value) ?? selected.value?.project)
const family = computed(() => selected.value ? familyOf(selected.value) : [])
const index = computed(() => filteredRoots.value.findIndex(item => item.project.id === selectedId.value))
const selectedOpl = computed(() => opl.value[selectedId.value])
const selectedIssues = computed(() => selectedOpl.value?.rows ?? [])
const canReadProjectLog = (project: ProjectSummary) => project.canReadContent
  && canViewProjectTab(projectCenterPermissions(project, []), 'records')
const canReadSelectedLog = computed(() => !!selected.value && canReadProjectLog(selected.value.project))
const logProjects = computed(() => {
  const project = selected.value?.project
  if (!project || !canReadSelectedLog.value) return []
  const root = project.rootProjectId || project.parentProjectId || project.id
  const candidates = [...(props.projects ?? []), ...(data.value?.projects.map(item => item.project) ?? [])]
  return [...new Map(candidates.filter(item => item.id === root || item.rootProjectId === root || item.parentProjectId === root)
    .map(item => [item.id, item])).values()].filter(canReadProjectLog)
})
const logProjectById = computed(() => new Map(logProjects.value.map(project => [project.id.toLowerCase(), project])))
const visibleLogEntries = computed(() => {
  const entries = new Map<string, AuditEntry>()
  for (const entry of logEntries.value) {
    const projectId = logProjectById.value.get((entry.projectId || entry.entityId).toLowerCase())?.id
    if (projectId) entries.set(entry.id, { ...entry, projectId })
  }
  return [...entries.values()].sort((a, b) => b.occurredAt.localeCompare(a.occurredAt))
})
function canAddProjectLog(projectId: string) {
  if (logDenied.value) return false
  const permissions = logProjectById.value.get(projectId.toLowerCase())?.effectiveProjectPermissions
  return permissions?.includes('project.record.manage') === true && permissions.includes('project.content.write')
}
const visibleIssues = computed(() => selectedIssues.value.filter(row => oplFilter.value === 'closed' ? closed(row) : !closed(row)
  && (oplFilter.value === 'open' || oplFilter.value === 'overdue' && overdue(row) || oplFilter.value === 'mine' && isMine(row.issue.owner, props.currentUsername) || oplFilter.value === 'confirm' && row.issue.status === '待确认'))
  .sort((a, b) => b.issue.number - a.issue.number))
const issueTabs = computed(() => [
  { key: 'open', label: '未完成', count: selectedIssues.value.filter(row => !closed(row)).length },
  { key: 'overdue', label: '逾期', count: selectedIssues.value.filter(overdue).length },
  { key: 'mine', label: '待我处理', count: selectedIssues.value.filter(row => !closed(row) && isMine(row.issue.owner, props.currentUsername)).length },
  { key: 'confirm', label: '待确认', count: selectedIssues.value.filter(row => row.issue.status === '待确认').length },
  { key: 'closed', label: '已关闭', count: selectedIssues.value.filter(closed).length },
])
const phases = computed(() => selected.value?.plan?.stages?.filter(stage => effectiveTasks(selected.value!).some(task => task.stage === stage.code)) ?? [])
const phaseStatus = (code: string) => { const tasks = selected.value ? effectiveTasks(selected.value).filter(task => task.stage === code) : []; return selected.value?.plan?.currentStage === code ? 'current' : tasks.length && tasks.every(task => task.status === 'Completed') ? 'done' : '' }
const viewOptions = computed(() => navigationOptions.value?.views ?? [])
const scopeOptions = computed(() => ['division', 'company', 'manager', 'sales'].filter(key => key === 'manager'
  ? useManagedScope.value && (!navigationOptions.value || viewOptions.value.some(view => view.key === 'manager'))
  : (navigationOptions.value?.scopes || ['company']).includes(key)))
const scopeLabel = (key: string) => key === 'sales' && scopeOptions.value.includes('manager') ? '销售' : scopeLabels[key]
function friendlyFailure(reason: unknown, text: string) { console.error(text, reason); return text }
async function ensureOpl(id: string, run = generation) {
  if (pendingOpl.has(id)) return pendingOpl.get(id)
  const request = (async () => {
    try { const value = await readProjectOpl(id, props.token, false); if (run === generation) { opl.value = { ...opl.value, [id]: value }; delete oplErrors.value[id] } }
    catch (reason) { if (run === generation) { opl.value = { ...opl.value, [id]: null }; oplErrors.value[id] = friendlyFailure(reason, 'OPL暂时无法读取，请重试或核实项目权限。') } }
  })()
  pendingOpl.set(id, request)
  try { await request } finally { if (run === generation) pendingOpl.delete(id) }
}
async function load(requestedScope = scope.value, requestedView = workbenchView.value) {
  scope.value = requestedScope
  workbenchView.value = requestedView
  invalidateProjectAttention(props.token)
  initialDetailsFinished.value = false
  const run = ++generation; loadedDetails = new Set(); pendingDetails = new Map(); loading.value = true; error.value = ''; data.value = undefined; opl.value = {}; oplErrors.value = {}; pendingOpl = new Map()
  try {
    const view = requestedView || (requestedScope === 'manager' ? 'manager' : '')
    const result = await readProjectWorkbench(view, props.token, view ? '' : requestedScope, { summaryOnly: true })
    if (run !== generation) return
    navigationOptions.value = { views: result.views, scopes: result.scopes }
    data.value = result
    if (!requestedView && requestedScope !== 'manager' && (requestedScope !== 'division' || !preferDivisionScope.value || scopeChosenManually)) localStorage.setItem(memoryKey.value, requestedScope)
  } catch (reason) {
    if (run !== generation) return
    if ((reason as { status?: number }).status === 403) {
      if (requestedView) {
        if (navigationOptions.value) navigationOptions.value.views = viewOptions.value.filter(view => view.key !== requestedView)
        await load(requestedScope, '')
        return
      }
      if (requestedScope !== 'company') { await load('company', ''); return }
    }
    error.value = friendlyFailure(reason, '项目总览读取失败，请检查网络后重试。')
  } finally { if (run === generation) loading.value = false }
}
async function loadDetails(id: string) {
  if (loadedDetails.has(id)) {
    if (id === selectedId.value) initialDetailsFinished.value = true
    return
  }
  if (pendingDetails.has(id)) return pendingDetails.get(id)
  const run = generation
  const request = (async () => {
    try {
      const details = await readProjectAttentionFamily(id, props.token)
      if (run !== generation || !data.value) return
      loadedDetails.add(id)
      const byId = new Map(details.projects.map(item => [item.project.id, item]))
      data.value.projects = data.value.projects.map(item => byId.has(item.project.id) ? { ...byId.get(item.project.id)!, oplOpenCount: item.oplOpenCount } : item)
    } catch (reason) {
      if (run === generation) friendlyFailure(reason, '采购和验收详情读取失败，请重试；现有计划和OPL仍可查看。')
    } finally {
      if (run === generation) {
        pendingDetails.delete(id)
        if (id === selectedId.value) initialDetailsFinished.value = true
      }
    }
  })()
  pendingDetails.set(id, request)
  return request
}
async function loadProjectLog() {
  const id = selected.value?.project.id
  const token = props.token
  if (!id || !token || !props.active || !canReadSelectedLog.value) return
  const run = ++logGeneration
  const current = () => run === logGeneration && id === selected.value?.project.id && token === props.token && props.active
  logError.value = ''
  logLoading.value = true
  try {
    const entries = await readProjectOverviewRecords(id, token)
    if (current()) { logEntries.value = entries; logDenied.value = false }
  } catch (reason) {
    if (!current()) return
    logDenied.value = (reason as { status?: number }).status === 403
    if (logDenied.value) logEntries.value = []
    logError.value = friendlyFailure(reason, logDenied.value ? '当前账号没有查看项目日志的权限。' : '项目日志读取失败，请重试。')
  } finally {
    if (run === logGeneration) logLoading.value = false
  }
}
watch(filteredRoots, rows => { if (!rows.length && loading.value) return; if (!rows.some(item => item.project.id === selectedId.value)) selectedId.value = rows[0]?.project.id || '' })
watch(() => selected.value?.project.id, id => { if (id) localStorage.setItem(memoryKey.value + '.selected', id); oplFilter.value = 'open'; if (id) { if (opl.value[id] === undefined) void ensureOpl(id); void loadDetails(id) } })
watch([() => selected.value?.project.id, () => props.token, () => props.companyId, () => props.active, canReadSelectedLog], () => {
  logGeneration++
  logEntries.value = []
  logError.value = ''
  logLoading.value = false
  logDenied.value = false
  void loadProjectLog()
})
function resetScopeFilters() { unit.value = ''; phaseFilter.value = ''; managerFilter.value = '' }
function selectScope(key: string) { resetScopeFilters(); void load(key, '') }
function chooseScope(key: string) { scopeChosenManually = true; selectScope(key) }
function chooseWorkbenchView(key?: string) {
  if (key === workbenchView.value || loading.value) return
  if (!key) {
    if (workbenchView.value) chooseScope(scope.value)
    return
  }
  const selectedView = viewOptions.value.find(view => view.key === key)
  if (!selectedView) return
  scopeChosenManually = true
  resetScopeFilters()
  void load(scope.value, selectedView.key)
}
function defaultScope() {
  if (preferDivisionScope.value) return 'division'
  if (useManagedScope.value) return 'manager'
  const savedScope = readPlmStorage(localStorage, memoryKey.value)
  return savedScope && ['division', 'company', 'sales'].includes(savedScope) ? savedScope : 'company'
}
watch([() => props.token, () => props.companyId, () => props.currentUsername], () => {
  navigationOptions.value = undefined
  scopeChosenManually = false
  selectedId.value = readPlmStorage(localStorage, memoryKey.value + '.selected') || ''
  query.value = ''; resetScopeFilters()
  void load(defaultScope(), '')
}, { immediate: true })
watch([() => props.active, preferDivisionScope], ([active, preferDivision], [wasActive]) => {
  if (!active) return
  if (wasActive && (!preferDivision || scopeChosenManually)) return
  scopeChosenManually = false
  const preferredScope = defaultScope()
  if (preferredScope === 'division' && navigationOptions.value?.scopes?.includes('division') === false) {
    if (workbenchView.value) selectScope(scope.value)
    return
  }
  if (preferredScope !== scope.value || workbenchView.value) selectScope(preferredScope)
})
watch(useManagedScope, allowed => { if (!allowed && !workbenchView.value && scope.value === 'manager') selectScope('company') })
async function selectProject(id: string) { selectedId.value = id; await nextTick(); document.getElementById(`workbench-project-${id}`)?.scrollIntoView?.({ block: 'nearest' }) }
function move(offset: number) { const target = filteredRoots.value[index.value + offset]; if (target) void selectProject(target.project.id) }
function markIssueViewed(id: string) {
  if (selectedOpl.value) selectedOpl.value.rows = selectedOpl.value.rows.map(row => row.issue.id === id ? { ...row, isNew: false } : row)
}
function escape(event: KeyboardEvent) { if (event.key === 'Escape' && !goalCard.value?.hasOpenPanel() && !projectLog.value?.hasOpenPanel() && !oplManager.value?.hasOpenPanel()) maximized.value = false }
window.addEventListener('keydown', escape)
onBeforeUnmount(() => { generation++; logGeneration++; clearInterval(timer); window.removeEventListener('keydown', escape) })
</script>
<template>
  <section class="pdm-project-workbench review-workbench" :class="{ 'is-maximized': maximized }" aria-label="项目总览" :aria-busy="loading">
    <aside class="wr-projects pdm-panel">
      <header><h2>运行中项目 <em>{{ filteredRoots.length }}</em></h2><button aria-label="刷新项目总览" :disabled="loading" @click="load()"><RefreshCw :size="14" /></button></header>
      <nav class="wr-tabs pdm-tabs" aria-label="项目范围"><button v-for="key in scopeOptions" :key="key" :aria-pressed="!workbenchView && scope === key" :disabled="loading" @click="chooseScope(key)">{{ scopeLabel(key) }}</button></nav>
      <ElSelect v-if="viewOptions.length" class="wr-workbench-view" aria-label="工作台视角" placeholder="工作台视角"
        :model-value="workbenchView" :disabled="loading" clearable @update:model-value="chooseWorkbenchView">
        <ElOption v-for="view in viewOptions" :key="view.key" :label="view.label" :value="view.key" />
      </ElSelect>
      <SearchField><input v-model="query" type="search" aria-label="搜索总览项目" placeholder="项目号、名称、客户"></SearchField>
      <div class="wr-filter">
        <select v-model="unit" aria-label="筛选事业部"><option value="">全部事业部</option><option v-for="value in units" :key="value">{{ value }}</option></select>
        <select v-model="phaseFilter" aria-label="筛选阶段"><option value="">全部阶段</option><option v-for="value in phaseOptions" :key="value">{{ value }}</option></select>
        <UserSelect v-model="managerFilter" aria-label="筛选项目经理"><option value="">全部项目经理</option><option v-for="option in managerOptions" :key="option.value" :value="option.value">{{ option.label }}</option></UserSelect>
      </div>
      <p v-if="error" class="wr-error" role="alert">{{ error }} <button @click="load()">重试</button></p>
      <div class="wr-project-list" aria-label="运行中项目列表">
        <button v-for="item in filteredRoots" :id="`workbench-project-${item.project.id}`" :key="item.project.id" class="wr-project" :class="{ selected: selectedId === item.project.id }" :data-project-warning="projectWarnings(item).length ? 'warning' : undefined" :title="projectWarnings(item).join('；') || listAttention.error.value || undefined" :aria-label="`选择项目 ${item.project.code}`" :aria-pressed="selectedId === item.project.id" @click="selectProject(item.project.id)">
          <ReleaseAttentionBorder v-if="projectWarnings(item).length" tone="error" />
          <span class="wr-project-first"><b>{{ item.project.code }}</b><span :title="item.project.name">{{ item.project.name }}</span></span>
          <span class="wr-project-second">
            <PersonName :name="nameOf(item.project.primaryProjectManager)" />
            <span>{{ progressPhase(item) }}</span>
          </span>
        </button>
        <p v-if="!filteredRoots.length" class="wr-empty">{{ loading ? '正在读取授权项目…' : '暂无符合条件的运行中项目' }}</p>
      </div>
      <footer>共 {{ filteredRoots.length }} 个项目 · 当前第 {{ index + 1 }} 个</footer>
    </aside>
    <main v-if="selected" class="wr-content" style="--pdm-opl-height: 340px">
      <section class="pdm-panel wr-identity">
        <div>
          <h2>{{ selected.project.code }} · {{ selected.project.name }}</h2>
          <p class="wr-identity-meta">
            <CompanyName :name="selected.project.customerName || '客户待补充'" />
            <DepartmentName :name="selected.project.executionUnitName" fallback="事业部待分配" />
            <span class="wr-identity-field">项目经理 <PersonName :name="nameOf(selected.project.primaryProjectManager)" /></span>
            <span class="wr-identity-field">主设计 <PersonName :name="nameOf(selected.project.designLead)" /></span>
          </p>
        </div>
        <div class="wr-controls"><button @click="emit('open', selectedId, 'overview')">打开项目</button><button :disabled="index <= 0" aria-label="上一项目" @click="move(-1)"><ChevronLeft :size="14" /></button><span>{{ index + 1 }} / {{ filteredRoots.length }}</span><button :disabled="index >= filteredRoots.length - 1" aria-label="下一项目" @click="move(1)"><ChevronRight :size="14" /></button><button :aria-label="maximized ? '退出看板' : '最大化看板'" @click="maximized = !maximized"><Minimize2 v-if="maximized" :size="14" /><Maximize2 v-else :size="14" /></button></div>
      </section>
      <section class="pdm-panel wr-status" aria-label="项目状态">
        <ProjectShortTermGoalCard v-if="active && canReadGoal" ref="goalCard" :project-id="selectedId" :token="token" :can-edit="canEditGoal" />
        <div class="pdm-stat-card pdm-stat-card--compact wr-phase-summary">
          <div v-if="phases.length" class="wr-phases" role="list" aria-label="项目阶段进度">
            <span v-for="phase in phases" :key="phase.code" :class="phaseStatus(phase.code)" :aria-current="phaseStatus(phase.code) === 'current' ? 'step' : undefined" :title="phase.name" role="listitem">
              <i aria-hidden="true" /><small>{{ phase.name }}</small>
            </span>
          </div>
          <div v-else>{{ isEffective(selected) ? stageName(selected) : selected.plan ? '待提交基线' : '未排程' }}</div>
        </div>
        <div class="wr-metrics">
          <article class="pdm-stat-card pdm-stat-card--compact wr-metric-card">
            <span class="pdm-stat-card__heading">整体进度</span>
            <strong>{{ selectedProgress === null ? '—' : selectedProgress + '%' }}</strong>
          </article>
          <article class="pdm-stat-card pdm-stat-card--compact wr-metric-card" :class="{ 'is-warning': deliveryDays !== null && deliveryDays < 0 }">
            <span class="pdm-stat-card__heading pdm-stat-card__label">
              <i class="pdm-stat-card__icon" aria-hidden="true"><Clock :size="13" /></i>距交期
            </span>
            <strong>{{ deliveryCountdown }}</strong>
          </article>
          <article class="pdm-stat-card pdm-stat-card--compact wr-metric-card">
            <span class="pdm-stat-card__heading pdm-stat-card__label">
              <i class="pdm-stat-card__icon" aria-hidden="true"><Calendar :size="13" /></i>计划交付
            </span>
            <strong><time v-if="selectedDeliveryDate" :datetime="selectedDeliveryDate">{{ selectedDeliveryDate }}</time><template v-else>未排程</template></strong>
          </article>
        </div>
      </section>
      <section class="pdm-panel wr-panel wr-opl" aria-label="OPL 开口问题清单">
        <header><h2>OPL 开口问题清单</h2><div class="wr-opl-actions"><div :id="oplPaginationId" class="wr-opl-pagination" /><button @click="emit('open', selectedId, 'opl')">全部OPL</button><button v-if="oplManager?.canCreate" @click="oplManager.openNew()">新增问题</button><button :disabled="loading" @click="ensureOpl(selectedId)">刷新</button></div></header>
        <div class="wr-panel-tools"><nav class="wr-tabs pdm-tabs"><button v-for="tab in issueTabs" :key="tab.key" :aria-pressed="oplFilter === tab.key" @click="oplFilter = tab.key">{{ tab.label }} {{ selectedOpl ? tab.count : '—' }}</button></nav><small>编号由新到旧，与OPL列表一致</small></div>
        <p v-if="oplErrors[selectedId]" role="alert" class="wr-error">{{ oplErrors[selectedId] }} <button @click="ensureOpl(selectedId)">重试</button></p>
        <ProjectOplManager v-else-if="selectedOpl && selectedOplProject" ref="oplManager" :key="selectedId" :project="selectedOplProject" :projects="projects || family.map(item => item.project)" :token="token" :embedded-view="selectedOpl" :embedded-rows="visibleIssues" :embedded-pagination-target="`#${oplPaginationId}`" :show-company-review-entry="showCompanyReviewEntry" :company-review-revision="companyReviewRevision" @editor-loaded="value => opl[selectedId] = value" @issue-viewed="markIssueViewed" @saved="ensureOpl(selectedId)" @open-release="(projectId, packageId) => emit('openRelease', projectId, packageId)" @open-company-review="emit('openCompanyReview')" />
        <p v-else class="wr-empty">正在读取开口问题…</p>
      </section>
      <AuditLog v-if="canReadSelectedLog && active" ref="projectLog" :key="selectedId" class="wr-project-log"
        title="项目日志" description="" project-records-only project-log-only :loading="logLoading" :load-error="logError"
        :project-id="selectedId" :projects="logProjects" :entries="visibleLogEntries" :users="users" :token="token"
        :can-add-manager-note="canAddProjectLog" @refresh="loadProjectLog" @retry="loadProjectLog" />
      <section v-else-if="active" class="pdm-panel wr-panel wr-project-log" aria-label="项目日志">
        <p class="wr-empty">当前账号没有查看项目日志的权限。</p>
      </section>
    </main>
    <div v-else class="pdm-panel wr-empty wr-no-selection">{{ loading ? '正在读取项目…' : '请选择左侧项目，或调整筛选范围' }}</div>
  </section>
</template>
<style scoped>
.review-workbench{height:100%;min-height:0;min-width:0;display:grid;grid-template-columns:minmax(310px,28%) minmax(0,1fr);gap:5px;overflow:hidden;color:var(--pdm-text);font-size:12px;container-type:inline-size}
.review-workbench.is-maximized{position:fixed;inset:0;z-index:1000;padding:5px;background:var(--pdm-bg,var(--pdm-surface-muted));height:100dvh;box-sizing:border-box}
.review-workbench h2{font-size:var(--pdm-font-size-heading,14px);font-weight:600;margin:0}.review-workbench button,.review-workbench input,.review-workbench select,.wr-form input,.wr-form select,.wr-form textarea,.wr-form button{font:inherit;color:var(--pdm-text);border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-surface);padding:5px 7px;box-sizing:border-box;min-width:0}.review-workbench button,.wr-form button{cursor:pointer}.review-workbench button:disabled,.wr-form button:disabled{opacity:.5;cursor:default}.review-workbench button:focus-visible{outline:2px solid var(--pdm-blue);outline-offset:-2px}.review-workbench em{font-style:normal; color:var(--pdm-text)}
.wr-projects{display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;gap:5px;padding:5px}.wr-projects>header,.wr-panel>header{display:flex;justify-content:space-between;align-items:center;gap:5px}.wr-projects>header{padding:5px}.wr-projects>footer{padding:5px;color:var(--pdm-muted);font-size:11px;flex-shrink:0}.wr-tabs{display:flex;gap:3px;min-width:0;flex-wrap:wrap}.wr-tabs button{border:0;background:transparent;padding:5px 8px;white-space:nowrap;color:var(--pdm-muted)}.wr-tabs button[aria-pressed=true]{ color:var(--pdm-text);background:var(--pdm-theme-accent-soft);box-shadow:inset 0 -2px var(--pdm-blue)}.wr-filter { display: grid; grid-template-columns: minmax(0, 1fr); gap: 5px; }
.wr-filter > * { width: 100%; min-width: 0; }
.wr-workbench-view { width: 100%; min-width: 0; flex-shrink: 0; }
.wr-project-list{flex:1;overflow:auto;min-height:0;padding:0 7px 8px}.wr-project-list .wr-project{display:grid;align-content:center;gap:3px;width:100%;min-height:49px;padding:7px 8px 7px 10px;border:0;border-radius:5px;text-align:left;background:transparent}.wr-project-list .wr-project+.wr-project{margin-top:2px}.wr-project-list .wr-project.selected{background:var(--pdm-theme-accent-soft);border-left-color:var(--pdm-blue)}.wr-project:hover{background:var(--pdm-surface-muted)}.wr-project-first{display:grid;grid-template-columns:auto minmax(0,1fr);align-items:center;gap:6px;line-height:1.4}
.wr-project-first > b,
.wr-project-first > span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-weight: 700 }
.wr-project-second {
  display: grid;
  grid-template-columns: minmax(0, 3fr) minmax(0, 2fr);
  align-items: center;
  gap: 5px;
  font-size: 11px;
  line-height: 1.4;
  color: var(--pdm-muted);
  white-space: normal;
  overflow-wrap: anywhere;
}
.wr-project-second > span:last-child { min-width: 0; text-align: right; }
.wr-project-second :deep(.pdm-person-names) { display: flex; flex-wrap: wrap; align-items: center; }
.wr-project-second :deep(.pdm-person-name__text) { white-space: normal; }
.wr-content{min-width:0;min-height:0;display:grid;grid-template-rows:auto auto minmax(130px,1.6fr) minmax(100px,1fr) minmax(90px,.85fr);gap:5px;overflow:hidden}.wr-identity{padding:8px;display:flex;align-items:center;justify-content:space-between;gap:6px}.wr-identity>div:first-child{min-width:0}.wr-identity h2 { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.wr-identity-meta {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 8px;
  margin: 4px 0 0;
  font-size: 11px;
  color: var(--pdm-muted);
}
.wr-identity-meta > * { min-width: 0; max-width: 100%; }
.wr-identity-field, .wr-identity-meta :deep(.pdm-person-names), .wr-identity-meta :deep(.pdm-department-names) {
  display: inline-flex;
  align-items: center;
}
.wr-identity-field { gap: 4px; white-space: nowrap; }
.wr-controls{display:flex;align-items:center;gap:5px;flex-shrink:0}.wr-controls button{display:flex;align-items:center;white-space:nowrap}
.wr-panel{display:flex;flex-direction:column;min-height:0;min-width:0;overflow:hidden}.wr-panel>header{padding:5px 8px;border-bottom:1px solid var(--pdm-border);flex-shrink:0;min-height:28px}.wr-panel>header>div{display:flex;gap:5px}.wr-panel-tools{display:flex;align-items:center;justify-content:space-between;gap:5px;padding:3px 5px;flex-shrink:0}.wr-panel-tools>small{color:var(--pdm-muted);font-size:10px;white-space:nowrap}.wr-scroll{overflow:auto;min-height:0;flex:1}.wr-scroll table{border-collapse:collapse;width:100%;font-size:12px;min-width:660px}.wr-scroll th,.wr-scroll td{border-bottom:1px solid var(--pdm-border-soft);padding:5px 7px;text-align:center;white-space:nowrap;max-width:220px;overflow:hidden;text-overflow:ellipsis}.wr-scroll th{background:var(--pdm-table-header);font-weight:500;position:sticky;top:0;z-index:1}.wr-scroll tr:hover td{background:var(--pdm-theme-accent-soft)}.wr-scroll td button{border:0;background:transparent; color:var(--pdm-text);padding:2px 5px}.wr-scroll .wr-description{max-width:200px}.wr-scroll .wr-note-content{max-width:400px;white-space:nowrap}.wr-empty{padding:12px;margin:0;color:var(--pdm-muted);text-align:center}.wr-no-selection{display:grid;place-items:center}.wr-error{color:var(--pdm-danger);padding:6px;margin:0;font-size:12px}.danger{color:var(--pdm-danger)!important}.warning{color:var(--pdm-orange)!important}
.wr-form{display:grid;gap:12px;font-size:12px;color:var(--pdm-text)}.wr-form label{display:grid;gap:5px}.wr-form-grid{display:grid;grid-template-columns:1fr 1fr;gap:10px}.wr-form footer{display:flex;gap:8px;justify-content:flex-end}.wr-form textarea{resize:vertical}.wr-form button[type=submit]{background:var(--pdm-blue);color:var(--pdm-on-accent,#fff)}
@container(max-width:1100px){.wr-content{grid-template-rows:auto auto minmax(130px,1.6fr) minmax(90px,1fr) minmax(85px,.85fr)}.wr-identity{align-items:flex-start;flex-wrap:wrap}.wr-panel-tools{flex-wrap:wrap}.wr-panel-tools>small{display:none}.wr-panel>header{flex-wrap:wrap}}
@media(max-width:1000px){.review-workbench{grid-template-columns:280px minmax(0,1fr)}.wr-project-second{font-size:10px}.wr-project-first{font-size:11px}.wr-panel .wr-tabs button{padding:4px;font-size:11px}}
.review-workbench { grid-template-columns: 200px minmax(0, 1fr); }
.review-workbench > .wr-content { grid-template-columns: minmax(0, 1fr); grid-template-rows: auto auto minmax(130px,var(--pdm-opl-height,340px)) minmax(140px,1fr) !important; overflow: auto; }
.wr-status { display: flex; flex-wrap: wrap; align-items: stretch; gap: 8px 12px; min-width: 0; padding: 8px; font-size: 11px; }
.wr-status :deep(.wr-goal-card) { flex: 0 0 clamp(230px, 22%, 300px); max-width: 100%; }
.wr-opl-actions { align-items: center; justify-content: flex-end; flex-wrap: wrap; min-width: 0; }
.wr-opl-pagination:empty { display: none; }
.wr-phase-summary { flex: 3 1 235px; }
.wr-metrics {
  display: grid;
  flex: 2 1 390px;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 148px), 1fr));
  grid-auto-rows: 1fr;
  gap: 8px;
  min-width: 0;
}
:root body .wr-status :deep(.pdm-stat-card--compact:is(.wr-metric-card, .wr-phase-summary)) {
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  height: auto;
  min-height: 50px;
  max-height: none;
  gap: 8px;
  padding: 4px 8px !important;
}
:root body .wr-status :deep(.wr-metric-card > .pdm-stat-card__heading) {
  flex: 1 1 auto;
  align-items: flex-start;
  gap: 4px;
  font-size: 12px;
  line-height: 16px;
  white-space: normal;
  overflow-wrap: anywhere;
}
:root body .wr-status :deep(.wr-metric-card > .pdm-stat-card__heading)::before,
:root body .wr-status :deep(.wr-metric-card .pdm-stat-card__icon) { flex-basis: 16px; width: 16px; height: 16px; background-size: 12px 12px; }
:root body .wr-status :deep(.wr-metric-card > strong) {
  flex: 0 0 auto;
  margin: 0;
  margin-inline-start: auto;
  font-size: 14px;
  line-height: 18px;
  text-align: end;
  white-space: nowrap;
}
.wr-phases{display:flex;gap:0;width:100%;height:42px;padding-top:4px;white-space:nowrap;color:var(--pdm-muted)}
.wr-phases>span{position:relative;flex:1;min-width:0;display:flex;flex-direction:column;align-items:center;gap:7px;border:0;padding:0;background:transparent}
.wr-phases>span:not(:first-child)::before{content:'';position:absolute;top:8px;left:-50%;width:100%;height:2px;background:var(--pdm-border);z-index:0}
.wr-phases>span.done::before,.wr-phases>span.current::before{background:var(--pdm-blue)}
.wr-phases i{position:relative;z-index:1;box-sizing:border-box;display:block;flex-shrink:0;width:18px;height:18px;border:2px solid var(--pdm-border);border-radius:50%;background:var(--pdm-surface)}
.wr-phases .done i{border-color:var(--pdm-blue)}
.wr-phases .current i{border-color:var(--pdm-blue);background:var(--pdm-blue);box-shadow:0 0 0 2px var(--pdm-surface),0 0 0 4px var(--pdm-blue)}
.wr-phases small{display:block;max-width:100%;overflow:hidden;text-overflow:ellipsis;font-size:11px;line-height:16px;color:var(--pdm-muted)}
.wr-projects > .wr-tabs { flex-wrap: nowrap; gap: 4px; align-items: stretch; }
.wr-projects > .wr-tabs button { min-width: 0; height: 36px; padding: 0 4px; border-bottom: 3px solid transparent; border-radius: 0; font-size: 12px; font-weight: 600; background: transparent; }
.wr-projects > .wr-tabs button[aria-pressed=true] { color:var(--pdm-text); border-bottom-color: var(--pdm-blue); background: transparent; box-shadow: none; }
.review-workbench .wr-projects, .review-workbench .wr-projects :is(h2, em, button, input, select, label, span, b, time, footer),
.review-workbench .wr-content .wr-scroll, .review-workbench .wr-content .wr-scroll :is(table, th, td, button, span, small, p) { font-size: 11px; }
.wr-projects > .wr-tabs button { flex: 1 1 0; width: 0; text-align: center; }
.wr-project-list .wr-project.selected { border-left-color: transparent; border-radius: 0; background: var(--pdm-surface-muted); box-shadow: inset 5px 0 0 var(--shell-brand); }
.wr-project-list .wr-project.selected .wr-project-first b { color:var(--pdm-text); }
.review-workbench .wr-tabs { gap: 4px; }
.review-workbench .wr-tabs button { border: 0; border-bottom: 3px solid transparent; border-radius: 0; background: transparent; box-shadow: none; font-weight: 600; }
.review-workbench .wr-tabs button[aria-pressed=true] { color:var(--pdm-text); background: transparent; border-bottom-color: var(--pdm-blue); box-shadow: none; }
.review-workbench .wr-projects > .wr-tabs button { font-size: 12px; }
.wr-project-log { display: flex; flex-direction: column; min-height: 0; min-width: 0; overflow: hidden; }
.wr-project-log :deep(.pdm-audit-record-filters) { flex: 0 0 auto; }
.wr-project-log :deep(.pdm-project-log-actions) { display: flex; flex: 0 0 auto; margin-inline-start: auto; align-items: center; gap: 5px; }
.wr-project-log :deep(.pdm-table-scroll) { flex: 1 1 auto; min-height: 0; overflow: auto; }
</style>
