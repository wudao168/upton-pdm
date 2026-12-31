<script setup lang="ts">
import { activeCompanyKey, legacyPlmKey } from '../plmStorage'
import { sessionExpiredEvent } from '../plmProtocol'
import CompanyName from './CompanyName.vue'
import PersonName from './PersonName.vue'
import PlmCubeIcon from './PlmCubeIcon.vue'
import SearchField from './SearchField.vue'
import { computed, defineAsyncComponent, onBeforeUnmount, onMounted, provide, ref, watch } from 'vue'
import { heartbeatSession, inboxRefreshNotice, listMyApprovalTasks, listProjects, listStockAlertsForDay, listUserNotificationInbox, loginDingTalkOffice, logoutSession, markStockAlertsRead, markUserNotificationRead, readDingTalkOfficeBootstrap, readInboxList, readProjectPlan, readWorkHours, readPublishedMobileOfficeLayout } from '../api'
import type { AuthSession } from '../api'
import type { MyApprovalTask, ProjectPlan, ProjectSummary, UserNotification } from '../types'
import { dingTalkOfficeAuthCode } from '../dingtalkOffice'
import { useWorkHoursReminder } from '../composables/useWorkHoursReminder'
import { canViewProjectTab, projectCenterAccessKey } from '../projectCenterAccess'
import { useDirectoryDisplayName, userDisplayNameKey } from '../userDisplay'
import { getOrganizationDirectory, requestJson } from '../api'
import type { OrganizationDirectory } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import { projectTaskInbox, isManualTodo } from '../taskInbox'
import { completeUserTodo } from '../api'
import { assignedTaskForNotification, oplResponseIssueId } from '../taskNotifications'
import MyTasks from './MyTasks.vue'
import { currentPlanTodo, type PlanTodoItem, type PlanTodoGroup } from '../taskNotifications'
import { updateStockAlertGroups, type StockAlertGroup } from '../stockAlertNotifications'
import { chinaToday } from '../projectCalendar'
import { defaultMobileOfficeLayout, mobileOfficeInitialPage, mobileOfficeNavigation, type MobileOfficePage } from '../mobileOfficeLayout'
import MobileOfficeHome from './MobileOfficeHome.vue'
import MobileOfficeNavigation from './MobileOfficeNavigation.vue'
import '../styles/mobile-office.css'
import '../styles/mobile-office-layout.css'

const WorkHoursManager = defineAsyncComponent(() => import('./WorkHoursManager.vue'))
const ProjectOplManager = defineAsyncComponent(() => import('./ProjectOplManager.vue'))
const ElectricalApprovalTask = defineAsyncComponent(() => import('./ElectricalApprovalTask.vue'))
const AssignedBomRelease = defineAsyncComponent(() => import('./AssignedBomRelease.vue'))
const MobileApproval = defineAsyncComponent(() => import('./MobileApproval.vue'))
const StockAlertDetails = defineAsyncComponent(() => import('./StockAlertDetails.vue'))
type Page = MobileOfficePage
type Guard = { canLeave: () => boolean; prefill?: (projectId: string) => void }
const query = new URLSearchParams(window.location.search)
const session = ref<AuthSession>(), pending = ref(false), refreshing = ref(false), error = ref(''), notice = ref('')
const bindingCode = ref('')
const people = ref<OrganizationDirectory['users']>([])
const page = ref<Page>('home'), projects = ref<ProjectSummary[]>([]), tasks = ref<MyApprovalTask[]>([]), notifications = ref<UserNotification[]>([])
const planTodos = ref<PlanTodoGroup[]>([])
const focusedTodo = ref<{ item: PlanTodoItem, task: ProjectPlan['tasks'][number] }>()
const stockAlertGroups = ref<StockAlertGroup[] | null>(null), stockAlertDay = ref('')
const selectedStockAlert = computed(() => stockAlertGroups.value?.find(group => group.day === stockAlertDay.value))
let stockAlertRevision = 0
const projectId = ref(''), projectSection = ref<'overview' | 'opl'>('overview'), plan = ref<ProjectPlan | null>(null), projectLoading = ref(false), projectError = ref('')
const requestedOplIssueId = ref<string>()
const search = ref(''), taskFilter = ref<'pending' | 'read' | 'messages'>('pending'), selectedTask = ref<MyApprovalTask>()
const workHours = ref<Guard>(), opl = ref<Guard>(), approval = ref<Guard>(), workHoursVisited = ref(false), workHoursProject = ref('')
const todayHours = ref<number | null>(null), version = ref(''), todayHoursError = ref('')
const layout = ref(defaultMobileOfficeLayout()), layoutVersion = ref(0), layoutNotice = ref('')
const token = computed(() => session.value?.accessToken ?? '')
const permissions = computed(() => session.value?.permissions ?? [])
const selectedProject = computed(() => projects.value.find(project => project.id === projectId.value))
const visibleProjects = computed(() => projects.value.filter(project => `${project.code} ${project.name} ${project.customerName || ''}`.toLowerCase().includes(search.value.trim().toLowerCase())))
const mobileInbox = computed(() => projectTaskInbox({ tasks: tasks.value, notifications: notifications.value,
  stockAlertGroups: stockAlertGroups.value, materialCodeTasks: [] }))
const messages = computed(() => mobileInbox.value.notificationRows.filter(r => r.kind === 'notification'))
const visibleNotifications = computed(() => messages.value.filter(r => !!r.notification.readAt === (taskFilter.value === 'read')).map(r => r.notification))
const entries = computed(() => [
  ...visibleNotifications.value.map(notification => ({ key: notification.id, createdAt: notification.createdAt, notification, group: undefined })),
  ...(stockAlertGroups.value ?? []).filter(group => taskFilter.value === 'read' ? !group.unreadCount : taskFilter.value === 'messages' && group.unreadCount > 0)
    .map(group => ({ key: `stock-alert-${group.day}`, createdAt: group.latestAt, notification: undefined, group })),
].sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt)))
const unread = computed(() => planTodos.value.length + mobileInbox.value.notificationRows.length - messages.value.length)
const reminder = useWorkHoursReminder(() => ({ token: token.value, companyId: session.value?.activeCompanyId ?? '', username: session.value?.username ?? '' }))
provide(projectCenterAccessKey, permissions)
const directoryName = useDirectoryDisplayName(() => people.value)
const displayUserName = (username?: string | null, fallback = '—') => {
  if (!username) return fallback
  const name = session.value && username.toLowerCase() === session.value.username.toLowerCase() ? session.value.displayName : ''
  return name && name.toLowerCase() !== username.toLowerCase() ? name : directoryName(username, fallback)
}
provide(userDisplayNameKey, displayUserName)
const canView = (tab: string) => canViewProjectTab(permissions.value, tab)
const canViewProjects = computed(() => permissions.value.includes('project.view') && (canView('overview') || canView('opl')))
const visibleNavigation = computed(() => mobileOfficeNavigation(layout.value, canViewProjects.value))
watch(canViewProjects, allowed => { if (!allowed && page.value === 'projects') { page.value = 'home'; projectId.value = ''; plan.value = null } })
const failure = (cause: unknown, fallback: string) => userErrorMessage(cause instanceof Error ? cause.message : fallback)
let disposed = false, heartbeat: ReturnType<typeof setInterval> | undefined, generation = 0, projectGeneration = 0

function canLeave() {
  const current = selectedTask.value ? approval.value : page.value === 'work-hours' ? workHours.value : page.value === 'projects' && projectSection.value === 'opl' ? opl.value : undefined
  if (current && !current.canLeave()) { error.value = '当前有未保存内容或操作正在进行，请先保存或取消修改。'; return false }
  return true
}
function navigate(target: Page) {
  if (target === 'projects' && !canViewProjects.value) return
  if (!canLeave()) return
  selectedTask.value = undefined; stockAlertDay.value = ''; page.value = target; error.value = ''; notice.value = ''
  if (target === 'work-hours') workHoursVisited.value = true
  window.scrollTo(0, 0)
}
async function refreshHours() {
  if (!session.value) return
  const current = token.value
  try {
    const view = await readWorkHours(chinaToday(), chinaToday(), false, current)
    if (current !== token.value || disposed) return
    todayHours.value = view.sheets.flatMap(sheet => sheet.entries).filter(entry => entry.date === view.today).reduce((sum, entry) => sum + entry.hours, 0); todayHoursError.value = ''
  } catch (cause) { if (current === token.value && !disposed) todayHoursError.value = failure(cause, '今日工时暂时无法读取，请进入工时页核对。') }
}
async function refresh() {
  if (!session.value || refreshing.value) return
  refreshing.value = true; error.value = ''
  const current = ++generation, currentToken = token.value
  const currentStockAlertRevision = stockAlertRevision
  let incomingPlans: PlanTodoGroup[] | undefined
  let stockAlerts: StockAlertGroup[] | null | undefined
  const unavailable: string[] = []
  const missing = (label: string) => unavailable.push(label)
  const results = await Promise.allSettled([
    canViewProjects.value ? listProjects(currentToken) : Promise.resolve([]),
    listMyApprovalTasks(currentToken, tasks.value, missing),
    readInboxList('业务待办', listUserNotificationInbox(currentToken, false).then(inbox => {
      incomingPlans = inbox.planTodos ?? []
      stockAlerts = inbox.stockAlertGroups ?? null
      return inbox.notifications
    }), notifications.value, missing),
  ])
  if (current !== generation || disposed || currentToken !== token.value) return
  const [projectResult, taskResult, notificationResult] = results
  const failures: string[] = unavailable.length ? [inboxRefreshNotice(unavailable)] : []
  if (projectResult.status === 'fulfilled') projects.value = projectResult.value.filter(project => project.canReadContent !== false)
  else failures.push(failure(projectResult.reason, '项目读取失败。'))
  if (taskResult.status === 'fulfilled') {
    tasks.value = taskResult.value
    const current = selectedTask.value
    if ((current?.electricalApproval || current?.assignedKind) && !tasks.value.some(task => (task.electricalApproval || task.assignedKind) && task.id === current.id)) {
      selectedTask.value = undefined
      notice.value = '该电气审批已处理或不再分配给你。'
    }
  }
  else { tasks.value = []; failures.push(failure(taskResult.reason, '审批待办读取失败。')) }
  if (notificationResult.status === 'fulfilled') {
    notifications.value = notificationResult.value
    if (incomingPlans !== undefined) planTodos.value = incomingPlans
    if (stockAlerts !== undefined && stockAlertRevision === currentStockAlertRevision) stockAlertGroups.value = stockAlerts
  } else { notifications.value = []; planTodos.value = []; focusedTodo.value = undefined; stockAlertGroups.value = null; failures.push(failure(notificationResult.reason, '业务待办读取失败。')) }
  error.value = [...new Set(failures)].join('；'); refreshing.value = false
  void refreshHours()
}
async function loadLayout() {
  const currentToken = token.value
  try {
    const published = await readPublishedMobileOfficeLayout(currentToken)
    if (disposed || currentToken !== token.value) return
    if (!published?.layout || published.layout.schemaVersion !== 1) throw new Error('移动端页面配置格式无效，请联系管理员核对发布版本。')
    layout.value = published.layout; layoutVersion.value = published.version; layoutNotice.value = ''
  } catch (cause) {
    if (!disposed && currentToken === token.value) layoutNotice.value = failure(cause, '移动端布局读取失败，请检查网络后重新进入。') + ' 当前继续使用已加载布局或系统默认布局。'
  }
}
async function verifyBinding() {
  if (pending.value || !/^[0-9a-f]{8}$/i.test(bindingCode.value)) return
  pending.value = true
  error.value = ''; notice.value = ''
  try {
    const bootstrap = await readDingTalkOfficeBootstrap(query.get('companyId') || undefined)
    if (!bootstrap.enabled) throw new Error('当前公司尚未启用钉钉移动办公，请联系管理员。')
    const authCode = await dingTalkOfficeAuthCode(bootstrap.corpId, bootstrap.appKey)
    await requestJson<void>('/api/integrations/dingtalk/office/binding-proof', {
      method: 'POST', body: JSON.stringify({ companyId: bootstrap.companyId, code: bindingCode.value, authCode }),
    })
    bindingCode.value = ''
    notice.value = '钉钉身份已验证。请回到客户端核对姓名并确认绑定，再点此处「重新进入」。'
  } catch (cause) { error.value = failure(cause, '绑定验证失败，请重新生成绑定码后重试。') }
  finally { pending.value = false }
}

async function signIn() {
  if (pending.value) return
  pending.value = true; error.value = ''; notice.value = ''
  try {
    const bootstrap = await readDingTalkOfficeBootstrap(query.get('companyId') || undefined)
    if (!bootstrap.enabled) throw new Error('钉钉移动办公尚未启用，请联系管理员完成企业应用配置。')
    const code = await dingTalkOfficeAuthCode(bootstrap.corpId, bootstrap.appKey)
    const result = await loginDingTalkOffice(bootstrap.companyId, code)
    if (disposed) return
    window.localStorage.setItem(activeCompanyKey, result.activeCompanyId)
    generation++; projectGeneration++; refreshing.value = false
    projects.value = []; tasks.value = []; notifications.value = []; planTodos.value = []; focusedTodo.value = undefined; stockAlertGroups.value = null; stockAlertDay.value = ''; selectedTask.value = undefined; projectId.value = ''; plan.value = null; workHoursVisited.value = false; todayHours.value = null
    session.value = result
    people.value = []
    void getOrganizationDirectory(result.accessToken).then(directory => {
      if (!disposed && token.value === result.accessToken) people.value = directory.users
    }).catch(() => { /* 历史人员仍由姓名占位展示。 */ })
    layout.value = defaultMobileOfficeLayout(); layoutVersion.value = 0; layoutNotice.value = ''
    await loadLayout()
    await refresh()
    navigate(mobileOfficeInitialPage(layout.value, canViewProjects.value))
    const target = query.get('view')
    if (visibleNavigation.value.some(item => item.key === target)) navigate(target as Page)
    if (query.get('projectId')) await openProject(query.get('projectId')!, query.get('tab') === 'opl' ? 'opl' : 'overview')
    if (query.get('taskId')) {
      const task = tasks.value.find(item => item.id === query.get('taskId'))
      if (task) openTask(task)
      else error.value = '该待办已处理或当前账号无权访问，请刷新待办核对。'
    }
  } catch (cause) { if (!disposed) error.value = failure(cause, '钉钉登录失败，请重新进入。') }
  finally { pending.value = false }
}
async function openProject(id: string, section: 'overview' | 'opl' = 'overview') {
  if (!canViewProjects.value) return
  if (!canLeave()) return
  const project = projects.value.find(item => item.id === id)
  if (!project) { error.value = '项目不存在或当前账号无权访问，请刷新项目列表。'; return }
  if (section === 'overview' && !canView('overview') && canView('opl')) section = 'opl'
  if (!canView(section === 'opl' ? 'opl' : 'overview')) { error.value = '当前账号没有此项目页签的查看权限。'; return }
  const current = ++projectGeneration
  selectedTask.value = undefined; projectId.value = id; projectSection.value = section; page.value = 'projects'; plan.value = null; projectError.value = ''; error.value = ''
  if (section === 'overview' && canView('project-plan')) {
    projectLoading.value = true
    try { const result = await readProjectPlan(id, token.value); if (current === projectGeneration && !disposed) plan.value = result }
    catch (cause) { if (current === projectGeneration && !disposed) projectError.value = failure(cause, '项目计划读取失败，请重试。') }
    finally { if (current === projectGeneration) projectLoading.value = false }
  }
}
async function openPlanTodo(item: PlanTodoItem) {
  if (!canLeave() || !session.value) return
  const request = ++projectGeneration
  const currentToken = token.value
  const current = () => request === projectGeneration && currentToken === token.value && !disposed && page.value === 'tasks'
  error.value = ''
  try {
    const result = await readProjectPlan(item.auxiliaryId ? { projectId: item.projectId, auxiliaryId: item.auxiliaryId } : item.projectId, currentToken)
    if (!current()) return
    const found = currentPlanTodo(result, item, session.value.username)
    if (found) focusedTodo.value = { item, task: found.owner.auxiliary
      ? { ...found.task, name: found.owner.auxiliary.name + ' · ' + found.task.name } : found.task }
    else { notice.value = '计划任务已调整或已完成，正在刷新待办。'; void refresh() }
  } catch (cause) {
    if (current()) error.value = failure(cause, '无法读取计划任务，请刷新待办后重试。')
  }
}
watch(planTodos, groups => {
  const target = focusedTodo.value?.item
  if (target && !groups.some(group => group.items.some(item => item.projectId === target.projectId && item.auxiliaryId === target.auxiliaryId && item.taskId === target.taskId))) focusedTodo.value = undefined
})
let previousTaskPosition = 0
function openTask(task: MyApprovalTask) {
  if (!canLeave()) return
  previousTaskPosition = page.value === 'tasks' ? window.scrollY : 0
  selectedTask.value = task
  page.value = 'tasks'
  error.value = ''
  window.scrollTo(0, 0)
}
watch(selectedTask, (task, previous) => {
  if (!task && previous && page.value === 'tasks' && session.value) window.scrollTo(0, previousTaskPosition)
}, { flush: 'post' })
async function approvalInvalid() {
  selectedTask.value = undefined
  notice.value = '该电气审批已处理或不再分配给你，请查看最新待办。'
  await refresh()
}
async function approvalDone(message?: string) { selectedTask.value = undefined; notice.value = message || '审批操作已保存，待办已刷新。'; await refresh() }
async function finishTodo(n: UserNotification) {
  if (!isManualTodo(n)) return
  const current = token.value
  await completeUserTodo(n, current)
  if (token.value === current) await refresh()
}
const mobilePending = ref<{code: string; totals: string[]; lines: string[]}>()
watch(token, () => { mobilePending.value = undefined })
async function openNotification(notification: UserNotification) {
  if (!canLeave()) return
  if (notification.category.startsWith('BomUnreleased') && notification.projectId) {
    const current = token.value
    try {
      const { getPending, materialLabels, pendingQuantityText } = await import('../unreleasedMaterials')
      const { bomQuantityText } = await import('../bomQuantities')
      const view = await getPending(notification.projectId, current)
      if (current !== token.value) return
      mobilePending.value = {
        code: view.projectCode,
        totals: (view.totals ?? []).map(total => materialLabels[total.kind] + '合计 · ' + bomQuantityText(total)),
        lines: view.rows.map(r => [materialLabels[r.kind], r.code, r.name, pendingQuantityText(r), r.status, r.days + ' 个工作日'].filter(Boolean).join(' · ')),
      }
    } catch { error.value = '未能读取待发布清单，请刷新后重试。' }
    return
  }
  const assigned = assignedTaskForNotification(notification, tasks.value)
  if (assigned) return openTask(assigned)
  try {
    const oplIssueId = oplResponseIssueId(notification)
    if (oplIssueId && notification.projectId) {
      await openProject(notification.projectId, 'opl')
      if (page.value === 'projects' && projectId.value === notification.projectId && projectSection.value === 'opl')
        requestedOplIssueId.value = oplIssueId
      return
    }
    if (!notification.workKind || isManualTodo(notification)) {
      await markUserNotificationRead(notification.id, token.value)
      notification.readAt = new Date().toISOString()
    }
    if (notification.workKind && !notification.projectId && !isManualTodo(notification)) {
      notice.value = '请在电脑端「我的待办」中办理此事项。'
      return
    }
    if (notification.category === 'work-hours-correction') navigate('work-hours')
    else if (notification.releasePackageId) {
      const task = tasks.value.find(item => item.releasePackageId === notification.releasePackageId)
      if (task) openTask(task)
      else if (notification.projectId) await openProject(notification.projectId)
    } else if (notification.projectId) await openProject(notification.projectId)
  } catch (cause) { error.value = failure(cause, '待办打开失败，请重试。') }
}
async function readStockAlertDay(day: string) {
  const current = token.value
  const records = await listStockAlertsForDay(day, current)
  return !disposed && current === token.value ? records : []
}
async function markStockAlertDay(day: string, through: string, materialKey?: string) {
  const current = token.value
  const records = await markStockAlertsRead(day, through, materialKey, current)
  if (disposed || current !== token.value) return []
  stockAlertRevision++
  stockAlertGroups.value = updateStockAlertGroups(stockAlertGroups.value, day, records)
  return records
}
function projectHours() {
  if (!canLeave()) return
  if (workHours.value?.prefill) workHours.value.prefill(projectId.value)
  else workHoursProject.value = projectId.value
  navigate('work-hours')
}
function reenter() { if (canLeave()) void signIn() }
function workHoursChanged() {
  if (error.value === '当前有未保存内容或操作正在进行，请先保存或取消修改。') error.value = ''
  void reminder.refresh(); void refreshHours()
}
async function signOut() {
  if (!canLeave() || !session.value || pending.value) return
  pending.value = true
  try {
    await logoutSession(token.value)
    generation++; projectGeneration++; refreshing.value = false; session.value = undefined; projects.value = []; tasks.value = []; notifications.value = []; planTodos.value = []; focusedTodo.value = undefined; stockAlertGroups.value = null; stockAlertDay.value = ''; workHoursVisited.value = false; todayHours.value = null; projectId.value = ''; selectedTask.value = undefined; page.value = 'home'; notice.value = '已退出，可点击重新进入识别当前钉钉账号。'
  } catch (cause) { error.value = failure(cause, '退出未完成，请检查网络后重试。') }
  finally { pending.value = false }
}
function expired(event: Event) {
  const detail = (event as CustomEvent<{ token?: string }>).detail
  if (session.value && detail?.token === token.value) error.value = '登录已失效，当前填写内容仍保留。请保存可保留的内容后重新进入应用。'
}
async function keepAlive() {
  if (!session.value || document.hidden) return
  try { await heartbeatSession(token.value) }
  catch (cause) { error.value = failure(cause, '登录状态核对失败，请检查网络。'); return }
  if (page.value === 'tasks' && !selectedTask.value && !refreshing.value && session.value) {
    try {
      const currentToken = token.value, current = generation
      const snapshot = await listUserNotificationInbox(currentToken, false)
      if (current === generation && currentToken === token.value && !disposed) planTodos.value = snapshot.planTodos ?? []
    } catch (cause) {
      if (session.value && !disposed) error.value = failure(cause, '计划待办刷新失败，请重试。')
    }
  }
}
function companyChanged(event: StorageEvent) {
  if (session.value && (event.key === activeCompanyKey || event.key === legacyPlmKey(activeCompanyKey)) && event.newValue !== session.value.activeCompanyId) {
    window.localStorage.setItem(activeCompanyKey, session.value.activeCompanyId)
    error.value = '其他页面切换了公司，当前移动办公仍使用已绑定的企业，请核对后再操作。'
  }
}
onMounted(() => {
  document.documentElement.classList.add('pdm-mobile-office')
  document.body.classList.add('pdm-mobile-office')
  window.addEventListener(sessionExpiredEvent, expired); window.addEventListener('storage', companyChanged)
  heartbeat = setInterval(() => void keepAlive(), 60_000)
  void fetch('./client-bootstrap.json', { cache: 'no-store' }).then(response => response.ok ? response.json() : null).then(value => { version.value = value?.ConfigurationVersion ?? '' }).catch(() => {})
  void signIn()
})
onBeforeUnmount(() => { disposed = true; generation++; projectGeneration++; document.documentElement.classList.remove('pdm-mobile-office'); document.body.classList.remove('pdm-mobile-office'); window.removeEventListener(sessionExpiredEvent, expired); window.removeEventListener('storage', companyChanged); if (heartbeat) clearInterval(heartbeat) })
</script>
<template>
  <div class="mobile-office" :data-layout-theme="layout.theme">
    <header class="mobile-office-header">
      <div class="mobile-office-brand"><PlmCubeIcon /><strong>UPLM</strong></div>
      <small v-if="session" class="mobile-office-user" :title="session.displayName || '姓名待补充'">{{ session.displayName || '姓名待补充' }}</small>
    </header>
    <main class="mobile-office-main">
      <p v-if="error" class="mobile-error" role="alert">{{ error }}</p><p v-if="notice" class="mobile-notice" role="status">{{ notice }}</p>
      <p v-if="session && layoutNotice" class="mobile-notice" role="status">{{ layoutNotice }}</p>
      <section v-if="!session" class="mobile-signin">
        <h1>UPLM 员工移动办公</h1><p>待办 · 审批 · 项目 · OPL · 工时</p>
        <p v-if="pending" role="status">正在验证钉钉员工身份…</p>
        <button v-else class="pdm-primary-action" @click="signIn">重新进入</button>
        <details><summary>使用旧版客户端绑定码</summary>
          <p>请输入客户端「个人设置 → 绑定钉钉」生成的绑定码。</p>
          <form class="pdm-toolbar__group" @submit.prevent="verifyBinding">
            <input v-model.trim="bindingCode" aria-label="钉钉绑定码" placeholder="八位绑定码" maxlength="8" autocomplete="off" :disabled="pending">
            <button type="submit" class="pdm-primary-action" :disabled="pending || !/^[0-9a-f]{8}$/i.test(bindingCode)">验证身份</button>
          </form>
        </details>
      </section>
      <template v-else>
        <MobileOfficeHome v-if="page === 'home'" :layout="layout" :display-name="session.displayName" :today="chinaToday()" :tasks="mobileInbox.tasks" :projects="projects" :unread="unread" :today-hours="todayHours" :today-hours-error="todayHoursError" :refreshing="refreshing" :can-view-projects="canViewProjects" @navigate="navigate" @open-task="id => { const task = tasks.find(item => item.id === id); if (task) openTask(task) }" @open-project="openProject" />
        <section v-if="page === 'tasks'" aria-label="我的待办">
          <AssignedBomRelease v-if="selectedTask && (selectedTask.assignedKind === 'release' || selectedTask.electricalApproval && !selectedTask.electricalDrawingApproval)"
            ref="approval" :key="selectedTask.id" :task="selectedTask" :token="token" :username="session.username" show-project-heading
            @done="approvalDone" @invalid="approvalInvalid" @back="navigate('tasks')" />
          <ElectricalApprovalTask v-else-if="selectedTask?.electricalApproval || selectedTask?.assignedKind" ref="approval" :key="selectedTask.id" :task="selectedTask" :token="token"
            @done="approvalDone" @invalid="approvalInvalid" @back="navigate('tasks')" />
          <MobileApproval v-else-if="selectedTask" ref="approval" :key="selectedTask.id" :task="selectedTask" :token="token" :username="session.username" :permissions="permissions" @done="approvalDone" @back="navigate('tasks')" />
          <template v-else><div class="mobile-tabs"><button :aria-pressed="taskFilter === 'pending'" @click="taskFilter = 'pending'">待办</button><button :aria-pressed="taskFilter === 'messages'" @click="taskFilter = 'messages'">消息（{{ messages.filter(r => !r.notification.readAt).length }}）</button><button :aria-pressed="taskFilter === 'read'" @click="taskFilter = 'read'">已读事项</button></div>

            <el-dialog v-if="focusedTodo" :model-value="true" title="计划任务" width="min(460px, calc(100vw - 32px))" append-to-body @close="focusedTodo = undefined">
              <strong>{{ focusedTodo.item.projectCode }} · {{ focusedTodo.task.name }}</strong>
              <p>计划日期 {{ focusedTodo.task.plannedStart }} 至 {{ focusedTodo.task.plannedFinish }}</p>
              <p>责任人 <PersonName :name="displayUserName(focusedTodo.task.assignee, '未分派')" /></p>
              <progress :value="focusedTodo.task.completionPercent" max="100" aria-label="完成比例" /> {{ focusedTodo.task.completionPercent }}%
            </el-dialog>
            <template v-if="taskFilter !== 'pending'">
            <h2>{{ taskFilter === 'read' ? '已读' : '未读' }}消息（{{ entries.length }}）</h2>
            <article v-for="entry in entries" :key="entry.key" class="mobile-record">
              <template v-if="entry.group"><strong>常备件低于安全库存 · {{ entry.group.materialCount }} 个料号</strong><p>{{ entry.group.day }} · {{ entry.group.unreadCount }} 个料号未读</p><footer class="mobile-record-footer"><button type="button" @click="stockAlertDay = entry.group.day">展开明细</button></footer></template>
              <template v-else-if="entry.notification"><strong>{{ entry.notification.title }}</strong><p>{{ entry.notification.content }}</p><footer class="mobile-record-footer"><small>{{ entry.notification.dueDate ? `截止 ${entry.notification.dueDate} · ` : '' }}{{ entry.createdAt.slice(0, 10) }}</small>
                <button @click="openNotification(entry.notification)">{{ entry.notification.projectId ? '查看事项' : '标记已读' }}</button></footer></template>
            </article>
            <p v-if="!refreshing && !entries.length">暂无符合条件的消息。</p>
            </template>
            <StockAlertDetails v-if="selectedStockAlert" :group="selectedStockAlert" :load="readStockAlertDay" :mark-read="markStockAlertDay" @close="stockAlertDay = ''" />
          </template>
          <el-dialog v-if="mobilePending" :model-value="true" :title="mobilePending.code + ' 未发布物料'" width="94vw" append-to-body @close="mobilePending = undefined">
            <p v-for="total in mobilePending.totals" :key="total"><strong>{{ total }}</strong></p>
            <p v-for="(line, i) in mobilePending.lines" :key="i">{{ line }}</p>
            <p>{{ mobilePending.lines.length ? '请在电脑端 BOM 中处理。' : '当前没有待发布物料。' }}</p>
          </el-dialog>
          <MyTasks v-show="!selectedTask && taskFilter === 'pending'" compact :inbox="mobileInbox" :plan-todos="planTodos" :tasks="tasks"
              :notifications="notifications" :locks="[]" :material-code-tasks="[]" :password-reset-tasks="[]" :pending="refreshing"
              :on-complete-todo="finishTodo" @open-approval="openTask" @open-plan-task="openPlanTodo"
              @open-notification="openNotification" @refresh="refresh" />
        </section>
        <section v-if="page === 'projects' && canViewProjects" aria-label="移动项目">
          <template v-if="!selectedProject"><label class="mobile-field">搜索项目<SearchField><input v-model="search" aria-label="搜索项目" placeholder="项目号、名称或客户" /></SearchField></label><button v-for="project in visibleProjects" :key="project.id" class="mobile-record mobile-record-button" @click="openProject(project.id)"><strong>{{ project.code }} · {{ project.name }}</strong><span>{{ project.stage }} · {{ project.parentProjectId ? '子项目' : '主项目' }}</span><small><CompanyName :name="project.customerName" />{{ project.deliveryDate ? ` · 交期 ${project.deliveryDate}` : '' }}</small></button><p v-if="!visibleProjects.length">暂无符合条件的项目。</p></template>
          <template v-else><button @click="() => { if (canLeave()) { projectGeneration++; projectId = ''; projectSection = 'overview' } }">返回项目列表</button><h1>{{ selectedProject.code }} · {{ selectedProject.name }}</h1><div class="mobile-tabs"><button v-if="canView('overview')" :aria-pressed="projectSection === 'overview'" @click="openProject(selectedProject.id)">项目概况</button><button v-if="canView('opl')" :aria-pressed="projectSection === 'opl'" @click="openProject(selectedProject.id, 'opl')">OPL开口问题</button><button @click="projectHours">填写项目工时</button></div>
            <ProjectOplManager v-if="projectSection === 'opl'" ref="opl" :key="selectedProject.id" :project="selectedProject" :projects="projects" :token="token" :mobile="true" :requested-issue-id="requestedOplIssueId" @issue-request-handled="requestedOplIssueId = undefined" @saved="refresh" @open-release="notice = '请在待办中打开对应审批；历史发布资料可在电脑端查看。'" />
            <template v-else><dl class="mobile-project-facts"><dt>项目状态</dt><dd>{{ selectedProject.stage }}</dd><dt>客户</dt><dd><CompanyName :name="selectedProject.customerName || '—'" /></dd><dt>项目经理</dt><dd><PersonName :name="displayUserName(selectedProject.primaryProjectManager || selectedProject.owner)" /></dd><dt>协同经理</dt><dd>{{ selectedProject.collaborativeProjectManagers?.join('、') || '—' }}</dd><dt>设计人员</dt><dd>{{ selectedProject.designers?.join('、') || '—' }}</dd><dt>交付日期</dt><dd>{{ selectedProject.deliveryDate || '—' }}</dd></dl>
              <h2 v-if="canView('project-plan')">项目计划</h2><p v-if="projectLoading" role="status">正在读取项目计划…</p><p v-if="projectError" class="mobile-error" role="alert">{{ projectError }} <button @click="openProject(selectedProject.id)">重试</button></p><p v-if="canView('project-plan') && !projectLoading && !projectError && !plan">项目尚未建立计划。</p><template v-if="plan"><p>{{ plan.templateName }} · 计划完成 {{ plan.plannedFinish }}</p><article v-for="item in plan.tasks" :key="item.id" class="mobile-record"><strong>{{ item.name }}</strong><p><PersonName :name="displayUserName(item.assignee, '未分派')" /> · {{ item.plannedStart }} 至 {{ item.plannedFinish }}</p><progress :value="item.completionPercent" max="100" :aria-label="`${item.name}完成比例`" /><span>{{ item.completionPercent }}%</span></article></template>
            </template>
          </template>
        </section>
        <WorkHoursManager v-if="workHoursVisited" v-show="page === 'work-hours'" ref="workHours" :token="token" :company-id="session.activeCompanyId" :active="page === 'work-hours'" :mobile="true" :initial-project-id="workHoursProject" @changed="workHoursChanged" />
        <section v-if="page === 'mine'" aria-label="我的账号"><dl class="mobile-project-facts"><dt>姓名</dt><dd>{{ session.displayName }}</dd><dt>公司</dt><dd><CompanyName :name="session.activeCompanyName" /></dd><dt>界面版本</dt><dd>{{ version || '开发预览' }}</dd><dt>页面布局版本</dt><dd>{{ layoutVersion ? `V${layoutVersion}` : '系统默认 V0' }}</dd></dl><p>权限和审批规则沿用UPLM设置。工时保存后立即计入汇总；工时缺填在独立入口提醒。</p><button :disabled="pending" @click="reenter">重新验证钉钉身份</button><button :disabled="pending" @click="signOut">退出当前登录</button></section>
      </template>
    </main>
    <MobileOfficeNavigation v-if="session" :layout="layout" :page="page" :can-view-projects="canViewProjects" :task-count="mobileInbox.tasks.length + unread" :reminder-count="reminder.count.value" @navigate="navigate" />
  </div>
</template>
