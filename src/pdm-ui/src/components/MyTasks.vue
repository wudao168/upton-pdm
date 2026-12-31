<script setup lang="ts">
import { releaseTaskStage } from '../releaseApprovalFeedback'
import '../styles/opl-board.css'
import { copyText } from '../copyText'
import PanelActions from './PanelActions.vue'
import PlanTodoDetails from './PlanTodoDetails.vue'
import { planTodoKey, planTodoStatus, planTodoTaskName, planTodoTitle, type PlanTodoGroup, type PlanTodoItem } from '../taskNotifications'
import StockAlertDetails from './StockAlertDetails.vue'
import { computed, ref, watch, nextTick } from 'vue'
import SearchField from './SearchField.vue'
import { boardCards, matchesWork, sectionOf, type TaskCenterRow } from '../taskBoard'
import { ElMessage } from '../statusMessage'
import { ElDialog, ElMessageBox } from 'element-plus'
import { ArrowRight, CalendarClock, Copy, ClipboardCheck, KeyRound, RotateCw as RefreshCw } from '@lucide/vue'
import type { EditLockSummary, MaterialCodeApplication, MyApprovalTask, PasswordResetTask, ProgramTemplateTask, UserNotification } from '../types'
import { useUserDisplayName } from '../userDisplay'
import type { StockAlertGroup } from '../stockAlertNotifications'
import { oplResponseCategory, releaseDrawingResubmittedCategory, releaseDrawingReworkCategory } from '../taskNotifications'
import { userErrorMessage } from '../userErrorMessage'
import { isMaterialWatch, isManualTodo, inboxCounts, taskTabs, isPendingBusinessNotification, isPendingInboxNotification,
  projectTaskInbox, type TaskSection, type TaskInbox, type TaskViewMode } from '../taskInbox'

const displayUserName = useUserDisplayName()
function passwordApplicantName(task: PasswordResetTask) {
  const name = task.displayName?.trim()
  return name && name.toLowerCase() !== task.username.trim().toLowerCase() ? name : displayUserName(task.username)
}

const props = withDefaults(defineProps<{
  tasks: MyApprovalTask[]
  inbox?: TaskInbox
  messagesFirst?: boolean
  onCompleteTodo?: (n: UserNotification) => Promise<void>
  notifications?: UserNotification[]
  planTodos?: PlanTodoGroup[]
  stockAlertGroups?: StockAlertGroup[] | null
  materialCodeTasks: MaterialCodeApplication[]
  programTemplateTasks?: ProgramTemplateTask[]
  locks: EditLockSummary[]
  passwordResetTasks: PasswordResetTask[]
  pending: boolean
  displayModes?: boolean
  compact?: boolean
  onRequestRelease?: (documentId: string, reason: string) => Promise<void>
  onForceRelease?: (documentId: string, reason: string) => Promise<void>
  onEmergencyRelease?: (documentId: string, sessionId: string, checkedOutAt: string, reason: string) => Promise<void>
  onResetPassword?: (taskId: string) => Promise<void>
  onMarkAllNotificationsRead?: () => Promise<void>
  onLoadStockAlertDay?: (day: string) => Promise<UserNotification[]>
  onMarkStockAlertDayRead?: (day: string, through: string, materialKey?: string) => Promise<UserNotification[]>
}>(), {
  notifications: () => [],
  planTodos: () => [],
  programTemplateTasks: () => [],
  onMarkAllNotificationsRead: async () => {},
  displayModes: true,
})
const planDetails = ref<InstanceType<typeof PlanTodoDetails>>()
const emit = defineEmits<{ openApproval: [task: MyApprovalTask]; openPlanTask: [item: PlanTodoItem]; assigned: [id: string]; open: [projectId: string, releasePackageId: string]; openValidationPlan: [projectId: string, qualityAcceptance?: boolean]; openNotification: [notification: UserNotification]; openStockedMaterials: []; openMaterialApprovals: []; openProgramTemplate: [templateId: string]; refresh: [] }>()
const inbox = computed(() => props.inbox ?? projectTaskInbox(props))
const visibleNotifications = computed(() => inbox.value.visibleNotifications)
const selectedStockAlertDay = ref('')
const selectedStockAlert = computed(() => props.stockAlertGroups?.find(group => group.day === selectedStockAlertDay.value))
const approvalNotifications = computed(() => {
  const notifications = new Map<string, UserNotification>()
  for (const { task, notification } of inbox.value.linkedApprovals) {
    const previous = notifications.get(task.id)
    const resubmitted = notification.category === releaseDrawingResubmittedCategory
    const previousResubmitted = previous?.category === releaseDrawingResubmittedCategory
    if (!previous || (resubmitted !== previousResubmitted ? resubmitted : !!previous.readAt === !!notification.readAt
      ? new Date(notification.createdAt).getTime() > new Date(previous.createdAt).getTime()
      : !!previous.readAt)) notifications.set(task.id, notification)
  }
  return notifications
})

type TaskFilter = 'all' | TaskSection
const categoryLabels = { todo: '待处理', rework: '退回整改', handoff: '编辑交接', exception: '异常处理',
  password: '账号管理', program: '程序审批', material: '料号审批', approval: '待审批', lock: '编辑权限',
  management: '管理待办', notification: '消息' } as const
function categoryLabel(row: TaskCenterRow) {
  if (isMaterialWatch(row.notification)) return '未发布物料'
  if (row.planTodo) return '计划任务'
  if (row.approval?.assignedKind === 'material') return '料号审批'
  return categoryLabels[row.kind]
}
const isReleaseApprovalCopy = (row: TaskCenterRow) => row.notification?.category === 'ApprovalNodeCopy' && !!row.notification.releasePackageId

const bomHeaderLabels = {
  Master: '项目主BOM', Standard: '标准件BOM', NonStandard: '非标件BOM', Electrical: '电气件BOM',
} as const
const bomHeaderOrder = ['Master', 'Standard', 'NonStandard', 'Electrical'] as const

const lockGroups = computed(() => {
  const groups = new Map<string, EditLockSummary[]>()
  for (const lock of props.locks) {
    const locks = groups.get(lock.projectId) ?? []
    locks.push(lock)
    groups.set(lock.projectId, locks)
  }
  return [...groups.values()]
})

const materialTaskRows = computed<TaskCenterRow[]>(() => {
  const groupedRows = inbox.value.bomHeaderGroups.map(tasks => {
    const first = tasks[0]
    const latest = tasks.reduce((result, task) => new Date(task.requestedAt).getTime() > new Date(result.requestedAt).getTime() ? task : result)
    const kinds = [...new Set(tasks.map(task => task.bomHeaderKind).filter((kind): kind is NonNullable<MaterialCodeApplication['bomHeaderKind']> => !!kind))]
      .sort((left, right) => bomHeaderOrder.indexOf(left) - bomHeaderOrder.indexOf(right))
      .map(kind => bomHeaderLabels[kind])
    const applicants = [...new Set(tasks.map(task => task.requestedBy))]
    return {
      key: `material-bom-project-${first.projectId}-${first.canDecide !== false}`,
      kind: 'material' as const,
      status: first.canDecide === false ? '可代批' : '待审批',
      statusClass: 'is-remind',
      title: `${first.projectCode || '项目'} BOM料号审批${tasks.length > 1 ? `（${tasks.length}项）` : ''}`,
      content: `${first.projectName || first.projectId} · ${kinds.join('、') || 'BOM物料'}${tasks.length > 1 ? ` · 共${tasks.length}项` : ''} · 申请人 ${applicants.map(item => displayUserName(item)).join('、')}`,
      createdAt: latest.requestedAt,
      material: first,
    }
  })
  const individualRows = inbox.value.individualMaterials.map(task => ({
    key: `material-${task.id}`,
    kind: 'material' as const,
    status: task.canDecide === false ? '可代批' : '待审批',
    statusClass: 'is-remind',
    title: `${task.projectCode || '项目'} 标准件料号审批`,
    content: `${task.projectName || task.projectId} · ${task.applicationName || task.bomItemName || 'BOM物料'}${task.approvalWorkflow ? ` · ${task.approvalWorkflow.nodes.find(node => node.decision == null)?.name || '审批完成'}` : ''} · 申请人 ${displayUserName(task.requestedBy)}`,
    createdAt: task.requestedAt,
    material: task,
  }))
  return [...groupedRows, ...individualRows]
})

const compactTabs = { all: '全部', approval: '待审批', action: '待处理', plan: '计划', unreleased: '未发布' } as const
const selectedFilter = ref<TaskFilter>('all')
const taskFilter = computed(() => props.messagesFirst ? 'notification' : selectedFilter.value)
const selectedViewMode = defineModel<TaskViewMode>('viewMode', { default: 'type' })
const detailKey = ref('')
const keyword = ref('')
const scrollArea = ref<HTMLElement>()
const viewMode = computed(() => props.compact && taskFilter.value === 'substitute' ? 'type' : props.displayModes && !['lock','notification','substitute'].includes(taskFilter.value)
  ? selectedViewMode.value : 'list')
const showHistory = ref(false)
const commonForceReleaseReasons = ['编辑人长期离线未处理', '项目交接需继续设计', '误获取或未正确释放', '人员离职或岗位调整', '客户端异常导致占用']
const forceReleaseDialogOpen = ref(false)
const forceReleaseDialogTargets = ref<EditLockSummary[]>([])
const forceReleaseReason = ref('')
const emergencyRelease = ref(false)
const forceReleaseSubmitting = ref(false)
const requestReleaseSubmitting = ref(false)
const forceReleaseDialogSummary = computed(() => {
  const targets = forceReleaseDialogTargets.value
  return targets.length ? `将结束 ${targets[0].projectCode} 项目下 ${targets.length} 个${emergencyRelease.value ? '在线或离线' : '离线'}图档的占用。旧会话将失效；未上传修改需要在原电脑另存并与服务器最新版比对。${emergencyRelease.value ? '存档中、审核中或会话已经变化的图档会被拒绝接管。' : ''}` : ''
})

function stageLabel(stage: string | number) {
  const key = typeof stage === 'number'
    ? ({ 1: 'ProcessReview', 2: 'Approval', 10: 'MechanicalEngineer', 20: 'MainDesigner', 30: 'MechanicalSupervisor', 40: 'HardwareEngineer', 50: 'HardwareSupervisor', 60: 'StandardizationSupervisor' } as Record<number, string>)[stage]
    : stage
  return ({
    ProcessReview: '工艺审核', Approval: '批准', MechanicalEngineer: '机械工程师自检', MainDesigner: '主设计审核',
    MechanicalSupervisor: '机械主管批准', HardwareEngineer: '硬件工程师自检', HardwareSupervisor: '硬件主管审核', StandardizationSupervisor: '标准化主管批准',
  } as Record<string, string>)[key] ?? String(stage)
}

const completing = ref('')
const expandedWorkId = ref('')
const expanded = computed(() => inbox.value.notificationRows.find(r => r.notification.id === expandedWorkId.value)?.notification.members)
function openWork(n: UserNotification) {
  if (n.members?.length) expandedWorkId.value = n.id
  else { expandedWorkId.value = ''; emit('openNotification', n) }
}
async function complete(n: UserNotification) {
  if (completing.value || !props.onCompleteTodo || !isManualTodo(n)) return
  completing.value = n.id
  try {
    await ElMessageBox.confirm(n.content, '确认完成这项待办？', { confirmButtonText: '完成', cancelButtonText: '取消' })
    await props.onCompleteTodo(n)
    ElMessage.success('待办已完成')
  } catch (e) {
    if (e !== 'cancel' && e !== 'close') ElMessage.error(userErrorMessage(e instanceof Error ? e.message : '未能完成待办，请刷新后重试。'))
  } finally { completing.value = '' }
}
function notificationActionLabel(notification: UserNotification) {
  if (notification.members) return '展开明细'
  if (notification.category === 'ReleaseBlocked') return '查看发布包'
  if (notification.category === 'StockShortage') return '查看低库存'
  if (notification.category === 'MaterialSyncBlocked') return '查看料品'
  if (notification.category === oplResponseCategory) return notification.resolvedAt ? '查看问题' : '回填问题'
  if (notification.category.startsWith('ProjectBonus')) return '查看项目奖金'
  if (notification.category === 'BudgetAdjustmentPending') return '去调整预算'
  if (notification.category === 'ProjectStaffingPending') return notification.resolvedAt ? '查看项目' : '指定项目经理'
  if (notification.category === 'ProjectAssigned') return '查看项目'
  if (notification.category.startsWith('ExpenseApproval')) return '查看费用申请'
  if (notification.category === releaseDrawingReworkCategory || notification.category === releaseDrawingResubmittedCategory) return '查看图纸'
  if (notification.category.startsWith('DrawingReview')) return '查看审核'
  if (notification.category === 'WorkflowValidationPlan') return '查看验证计划'
  if (notification.category === 'WorkflowMaterialCode') return '查看料号申请'
  if (notification.category === 'MaterialCodeApplicationRejected') return '查看料号申请'
  if (notification.category === 'project-plan' || notification.category === 'project-plan-approval') return '查看计划'
  if (notification.category === 'stocked-material') return '查看常备件'
  if (notification.category === 'project-application') return '查看立项申请'
  if (notification.category.startsWith('EditLock')) return '查看图档'
  if (notification.category === 'ProjectTodo') return notification.projectId ? '查看项目' : '查看待办'
  return notification.category === 'MaterialMasterRejected'
    ? '查看料品'
    : '查看发布包'
}

function attentionIndex(value: EditLockSummary['attentionLevel']) {
  return typeof value === 'number' ? value : ['Normal', 'Reminder', 'StrongReminder', 'Overdue', 'Reclaimable'].indexOf(value)
}

function attentionLabel(value: EditLockSummary['attentionLevel']) {
  return ['正常', '请及时存档', '强提醒', '已超时', '可强制释放'][attentionIndex(value)] ?? '正常'
}

function connectionLabel(value: EditLockSummary['connectionState']) {
  const index = typeof value === 'number' ? value : ['Active', 'OfflineGrace', 'Offline'].indexOf(value)
  return ['在线', '离线宽限', '离线'][index] ?? '未知'
}

function elapsed(from: string) {
  const hours = Math.max(0, Math.floor((Date.now() - new Date(from).getTime()) / 3_600_000))
  return hours < 24 ? `${hours}小时` : `${Math.floor(hours / 24)}天${hours % 24}小时`
}

function lockStatusClass(lock: EditLockSummary) {
  const index = attentionIndex(lock.attentionLevel)
  return index >= 3 ? 'is-alert' : index > 0 ? 'is-remind' : 'is-ok'
}

function formatDateTime(value: string) {
  return new Date(value).toLocaleString()
}

const messageRows = computed<TaskCenterRow[]>(() => [
  ...(props.stockAlertGroups ?? []).map(group => ({
    key: `stock-alert-${group.day}`, kind: 'notification' as const, status: group.unreadCount ? '未读' : '已读',
    statusClass: group.unreadCount ? 'is-alert' : 'is-ok', title: `常备件低于安全库存 · ${group.materialCount} 个料号`,
    content: `${group.day} · ${group.unreadCount} 个料号未读`, createdAt: group.latestAt, stockAlert: group,
  })),
  ...inbox.value.notificationRows.filter(row => row.kind === 'todo').map(({ notification }) => ({
    key: `notification-${notification.id}`,
    kind: 'todo' as const,
    status: notification.isSenderReceipt ? '已发送' : notification.resolvedAt ? '已结束' : notification.category === oplResponseCategory ? '待回填' : notification.dueDate && notification.dueDate < new Date().toISOString().slice(0, 10) ? '已逾期' : '待处理',
    statusClass: notification.isSenderReceipt || notification.resolvedAt ? 'is-ok' : notification.dueDate && notification.dueDate < new Date().toISOString().slice(0, 10) ? 'is-alert' : 'is-remind',
    title: notification.title,
    content: `${notification.dueDate ? `截止 ${notification.dueDate} · ` : ''}${notification.content}`,
    createdAt: notification.createdAt,
    notification,
  })),
  ...inbox.value.notificationRows.filter(row => row.kind !== 'todo').map(({ notification, kind }) => ({
    key: `notification-${notification.id}`,
    kind,
    status: kind === 'approval' ? '待审批' : kind === 'rework' ? '待整改' : kind !== 'notification' ? '待处理'
      : notification.isSenderReceipt ? '已发送' : notification.resolvedAt ? notification.category === 'ReleaseManagementRisk' ? '已解除' : '已结束' : notification.readAt ? '已读' : '未读',
    statusClass: kind === 'notification' && notification.readAt ? 'is-ok' : 'is-alert',
    title: notification.title,
    content: notification.content,
    createdAt: notification.createdAt,
    notification,
  })),
  ...[...inbox.value.tasks, ...inbox.value.substitutes].map((task): TaskCenterRow => {
    const notification = approvalNotifications.value.get(task.id)
    const resubmitted = notification?.category === releaseDrawingResubmittedCategory ? notification : undefined
    return {
      key: `approval-${task.id}`,
      kind: 'approval',
      status: task.canDecide === false ? '可代批' : resubmitted ? '待复审' : releaseTaskStage(task) ? '待您审核' : '待审批',
      statusClass: 'is-remind',
      title: task.assignedKind && task.assignedKind !== 'release' && task.kind !== 'validationPlan' ? `${task.projectCode} ${task.releasePackageNumber}` : resubmitted?.title ?? (task.kind === 'validationPlan' ? `${task.projectCode} ${task.qualityAcceptance ? '质量验收' : '验证计划'}审批` : `${task.projectCode} ${task.electricalDrawingApproval ? '电气图纸发布审批' : task.electricalApproval ? '电气 BOM 审批' : 'BOM发布审批'}`),
      content: resubmitted?.content ?? (task.kind === 'validationPlan' ? `${task.projectName} · R${task.validationPlanRevision} · ${task.stepName || stageLabel(task.stage)}` : `${task.projectName} · ${task.releasePackageNumber} · ${task.stepName || '审批节点（名称待补充）'}`),
      createdAt: notification?.createdAt ?? task.createdAt,
      approval: task,
      notification,
    }
  }),
  ...materialTaskRows.value,
  ...inbox.value.programTasks.map(task => ({
    key: `program-${task.id}`,
    kind: 'program' as const,
    status: task.stage === 'Review' ? '待审核' : '待批准',
    statusClass: 'is-remind',
    title: `${task.templateCode} 程序模板${task.stage === 'Review' ? '审核' : '批准'}`,
    content: `${task.templateName} · ${task.version} · ${task.stage === 'Review' ? '电气组织审核' : '集团标准化批准'}`,
    createdAt: task.createdAt,
    program: task,
  })),
  ...lockGroups.value.map(locks => {
    const first = locks[0]
    const oldest = locks.reduce((result, lock) => new Date(lock.checkedOutAt).getTime() < new Date(result.checkedOutAt).getTime() ? lock : result)
    const mostUrgent = locks.reduce((result, lock) => attentionIndex(lock.attentionLevel) > attentionIndex(result.attentionLevel) ? lock : result)
    const editorCount = new Set(locks.map(lock => lock.checkedOutBy)).size
    return {
      key: `lock-project-${first.projectId}`,
      kind: 'lock' as const,
      status: attentionLabel(mostUrgent.attentionLevel),
      statusClass: lockStatusClass(mostUrgent),
      title: `${first.projectCode} · ${first.projectName}`,
      content: locks.length === 1
        ? `${first.drawingNumber} · ${first.documentName} · ${displayUserName(first.checkedOutBy)}（${first.checkoutMachine || '未知电脑'}）· ${connectionLabel(first.connectionState)} · 已占用${elapsed(first.checkedOutAt)}`
        : `${locks.length} 个图档 · ${editorCount} 位编辑人 · 最长占用${elapsed(oldest.checkedOutAt)}`,
      createdAt: oldest.checkedOutAt,
      locks,
    }
  }),
  ...props.passwordResetTasks.map(task => ({
    key: `password-${task.id}`,
    kind: 'password' as const,
    status: '待处理',
    statusClass: 'is-remind',
    title: `${passwordApplicantName(task)} 密码重置申请`,
    content: `${passwordApplicantName(task)}申请将账号密码重置为初始密码`,
    createdAt: task.requestedAt,
    password: task,
  })),
].sort((left, right) => new Date(right.createdAt).getTime() - new Date(left.createdAt).getTime()))

const planRows = computed<TaskCenterRow[]>(() => [
  ...props.planTodos.map(group => ({
    key: planTodoKey(group), kind: 'todo' as const, ...planTodoStatus(group), title: planTodoTitle(group),
    content: '截止 ' + group.dueDate, createdAt: group.updatedAt, planTodo: group,
  })),
])
const rows = computed(() => [...planRows.value, ...messageRows.value])
const cardTime = new Intl.DateTimeFormat('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
function cardInfo(row: TaskCenterRow) {
  if (row.bundle) return {
    title: row.title + ' · ' + row.bundle.length + (row.planTodo ? ' 组' : ' 项'),
    summary: row.content, status: row.status, tone: row.statusClass, due: row.planTodo?.dueDate, time: '', number: '',
    action: '展开明细',
  }
  if (row.planTodo) return {
    title: planTodoTaskName(row.planTodo), summary: row.planTodo.projectCode + (row.planTodo.items.length > 1 ? ' · ' + row.planTodo.items.length + ' 项' : ''),
    status: row.status, tone: row.statusClass, due: row.planTodo.dueDate, time: '', number: '',
    action: row.planTodo.items.length > 1 ? '展开明细' : '查看任务',
  }
  const { approval, material, notification, locks } = row
  const lock = locks?.[0]
  const project = approval ?? material ?? lock
  const code = project?.projectCode
  const name = project?.projectName
  const due = notification?.dueDate?.slice(0, 10)
  let status = row.status
  let tone = row.statusClass
  let title = row.title
  let detail = notification?.content ?? row.content
  let number = ''
  let action = row.stockAlert ? '展开明细' : '查看详情'
  if (approval || material) {
    if (code && title.startsWith(code + ' ')) title = title.slice(code.length).trim()
    if (approval) {
      if (approval.kind === 'validationPlan') {
        detail = [approval.validationPlanRevision != null ? 'R' + approval.validationPlanRevision : '', approval.stepName || stageLabel(approval.stage)].filter(Boolean).join(' · ')
      } else {
        if ((!approval.assignedKind || approval.assignedKind === 'release') && approval.releasePackageNumber) {
          number = approval.releasePackageNumber
        }
        detail = notification?.category === releaseDrawingResubmittedCategory ? notification.content
          : approval.stepName?.includes('名称待补充') ? '' : approval.stepName || ''
      }
    } else if (material) {
      if (material.applicationType === 'BomHeader') detail = row.content.slice(row.content.indexOf(' · ') + 3)
      else {
        title = material.applicationName || material.bomItemName || title
        detail = [material.specification, '申请人 ' + displayUserName(material.requestedBy)].filter(Boolean).join(' · ')
      }
    }
    if ((approval ?? material)?.canDecide !== false) action = '去审批'
    else status = '可代批'
  } else if (lock && locks) {
    title = locks.length === 1 ? lock.documentName || lock.fileName : locks.length + ' 个图档正在编辑'
    if (locks.length === 1 && lock.releaseRequestedBy) {
      detail = ['申请人 ' + displayUserName(lock.releaseRequestedBy), lock.releaseRequestReason].filter(Boolean).join(' · ')
    }
  } else if (notification && !notification.isSenderReceipt && !notification.resolvedAt) {
    if (row.kind === 'todo') {
      action = notification.category === 'BudgetAdjustmentPending' ? notificationActionLabel(notification) : '去处理'
      if (due) {
        const today = new Date()
        const days = (Date.parse(due) - Date.UTC(today.getFullYear(), today.getMonth(), today.getDate())) / 86400000
        status = days < 0 ? '已逾期' : days <= 1 ? '即将到期' : notification.category === oplResponseCategory ? '待回填' : '待处理'
      }
    } else if (row.kind === 'approval' && isPendingBusinessNotification(notification)) {
      status = '待审批'
      action = '去审批'
    }
  }
  if (row.program) action = '去审批'
  if (row.kind === 'todo' && notification && !notification.projectId && isManualTodo(notification)) action = '查看详情'
  if (notification && ['rework', 'handoff', 'exception'].includes(row.kind)) action = notificationActionLabel(notification)
  if (notification?.members) action = '展开明细'
  if (status === '已读' || status === '已发送') tone = 'is-muted'
  else if (['已结束', '已解除', '已完成'].includes(status)) tone = 'is-ok'
  else if (['待处理', '待回填', '未读'].includes(status)) tone = 'is-info'
  else if (status === '已逾期') tone = 'is-alert'
  else if (status === '即将到期') tone = 'is-remind'
  if (notification?.category === oplResponseCategory && status === '待回填') {
    title = title.replace(/\s*待回填\s*$/, '').trim() || title
  }
  const time = new Date(row.createdAt)
  const projectName = [code?.trim(), name?.trim()].filter(Boolean).join(' · ')
  const initiator = approval?.initiatorName?.trim()
  const stage = approval && releaseTaskStage(approval)
  const summary = [stage, projectName, stage && detail.trim() === stage ? '' : detail.trim(), initiator ? '发起人 ' + initiator : ''].filter(Boolean).join(' · ')
  return { title, summary, number: number.trim(), status, tone, action, due,
    time: Number.isFinite(time.getTime()) ? cardTime.format(time).replace('/', '-') : '' }
}

const isPendingRow = (row: TaskCenterRow) => row.stockAlert ? row.stockAlert.unreadCount > 0
  : row.approval || !row.notification || isPendingInboxNotification(row.notification)
const materialCount = computed(() => inbox.value.notificationRows.filter(row => isMaterialWatch(row.notification)).length)
const tabsWithMaterials = computed(() => materialCount.value || selectedFilter.value === 'unreleased'
  ? { ...taskTabs, unreleased: '未发布物料' } : taskTabs)
const counts = computed(() => inboxCounts(inbox.value, props.passwordResetTasks.length, props.planTodos.length))
const filterCounts = computed(() => ({
  ...counts.value, action: counts.value.action - materialCount.value, unreleased: materialCount.value,
  notification: messageRows.value.filter(row => row.kind === 'notification' && isPendingRow(row)).length,
  lock: lockGroups.value.length,
  substitute: messageRows.value.filter(row => sectionOf(row) === 'substitute').length,
}))
watch(filterCounts, counts => {
  const filter = selectedFilter.value
  if ((filter === 'lock' || filter === 'substitute') && !counts[filter]) setTaskFilter('all')
})
const filteredRows = computed(() => {
  const filter = taskFilter.value
  const query = keyword.value.trim().toLowerCase()
  return rows.value.filter(row => {
    const section = sectionOf(row)
    if (filter === 'all' ? section === 'notification' || section === 'lock' || section === 'substitute' : section !== filter) return false
    return ((filter === 'notification' && showHistory.value) || isPendingRow(row)) && matchesWork(row, query)
  })
})
const cards = computed(() => boardCards(filteredRows.value))
const currentDetail = computed(() => detailKey.value ? cards.value.find(row => row.key === detailKey.value) : undefined)
const displayed = computed(() => viewMode.value === 'list' ? filteredRows.value : currentDetail.value?.bundle ?? cards.value)
// 全量筛选和计数，长列表仅在接近底部时继续绘制。返回看板保留已加载范围。
const renderBatch = 48
const renderLimit = ref(renderBatch)
const loadAnchor = ref<HTMLElement>()
const visibleRows = computed(() => displayed.value.slice(0, renderLimit.value))
watch([taskFilter, keyword, viewMode, showHistory], () => { renderLimit.value = renderBatch })
watch(loadAnchor, (anchor, _, onCleanup) => {
  if (!anchor) return
  if (typeof IntersectionObserver === 'undefined') { renderLimit.value = Number.MAX_SAFE_INTEGER; return }
  const observer = new IntersectionObserver(entries => {
    if (entries.some(entry => entry.isIntersecting)) renderLimit.value += renderBatch
  }, { rootMargin: '320px' })
  observer.observe(anchor)
  onCleanup(() => observer.disconnect())
}, { flush: 'post' })
function scrollToTaskPosition(top: number) {
  if (props.compact) window.scrollTo(0, top)
  else if (scrollArea.value) scrollArea.value.scrollTop = top
}
let boardTop = 0
let boardLimit = renderBatch
function closeDetail() {
  renderLimit.value = boardLimit
  detailKey.value = ''
  nextTick(() => scrollToTaskPosition(boardTop))
}
watch(currentDetail, row => { if (detailKey.value && !row?.bundle) closeDetail() })
function setTaskFilter(value: TaskFilter) {
  selectedFilter.value = value
  keyword.value = ''
  detailKey.value = ''
  if (scrollArea.value) scrollArea.value.scrollTop = 0
}
function setViewMode(mode: TaskViewMode) {
  selectedViewMode.value = mode
  detailKey.value = ''
  if (scrollArea.value) scrollArea.value.scrollTop = 0
}
watch(keyword, () => {
  detailKey.value = ''
  if (scrollArea.value) scrollArea.value.scrollTop = 0
})
function openRow(row: TaskCenterRow) {
  if (row.bundle) {
    boardTop = props.compact ? window.scrollY : scrollArea.value?.scrollTop ?? 0
    boardLimit = renderLimit.value
    renderLimit.value = renderBatch
    detailKey.value = row.key
    scrollToTaskPosition(0)
  } else if (row.planTodo) planDetails.value?.open(row.planTodo)
  else if (row.stockAlert) selectedStockAlertDay.value = row.stockAlert.day
  else if (row.approval && props.compact) emit('openApproval', row.approval)
  else if (row.approval?.assignedKind) emit('assigned', row.approval.id)
  else if (row.notification && !row.notification.projectId && isManualTodo(row.notification))
    ElMessageBox.alert(row.notification.content, row.notification.title, { confirmButtonText: '知道了' }).catch(() => {})
  else if (row.notification) openWork(row.notification)
  else if (row.approval?.kind === 'validationPlan') emit('openValidationPlan', row.approval.projectId, row.approval.qualityAcceptance)
  else if (row.approval) emit('open', row.approval.projectId, row.approval.releasePackageId!)
  else if (row.material) emit('openMaterialApprovals')
  else if (row.program) emit('openProgramTemplate', row.program.templateId)
}

function forceReleaseTargets(locks: EditLockSummary[] = []) {
  return locks.filter(lock => lock.canForceRelease)
}

function requestReleaseTargets(locks: EditLockSummary[] = []) {
  return locks.filter(lock => lock.canRequestRelease && !lock.ownedByCurrentUser)
}

function forceReleaseLabel(locks: EditLockSummary[] = []) {
  const count = forceReleaseTargets(locks).length
  return count > 1 ? `统一强制释放（${count}）` : '强制释放'
}

function requestReleaseLabel(locks: EditLockSummary[] = []) {
  const count = requestReleaseTargets(locks).length
  return count > 1 ? `我需要编辑（${count}）` : '我需要编辑'
}

function openForceRelease(locks: EditLockSummary[], emergency = false) {
  const targets = emergency ? locks.filter(lock => lock.canEmergencyRelease && lock.sessionId) : forceReleaseTargets(locks)
  if (!targets.length) return
  emergencyRelease.value = emergency
  forceReleaseDialogTargets.value = targets
  forceReleaseReason.value = ''
  forceReleaseDialogOpen.value = true
}

async function requestRelease(locks: EditLockSummary[]) {
  const targets = requestReleaseTargets(locks)
  if (!targets.length || requestReleaseSubmitting.value) return
  let completed = 0
  requestReleaseSubmitting.value = true
  try {
    for (const lock of targets) {
      await props.onRequestRelease!(lock.documentId, '需要继续编辑该图档，请在完成后关闭图档。')
      completed++
    }
    ElMessage.success(`已向编辑人员发送 ${completed} 个图档的处理请求`)
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    const message = error instanceof Error ? error.message : '申请释放失败'
    ElMessage.error(completed ? `已提交 ${completed} 个，其余未完成：${message}` : message)
  } finally { requestReleaseSubmitting.value = false }
}

async function confirmForceRelease() {
  const targets = forceReleaseDialogTargets.value
  const reason = forceReleaseReason.value.trim()
  if (!targets.length) return
  if (!reason) {
    ElMessage.warning('请选择常用原因或填写强制释放原因')
    return
  }
  let completed = 0
  forceReleaseSubmitting.value = true
  try {
    for (const lock of targets) {
      if (emergencyRelease.value) {
        if (!props.onEmergencyRelease || !lock.sessionId) throw new Error('当前页面不支持紧急接管，请刷新后重试。')
        await props.onEmergencyRelease(lock.documentId, lock.sessionId, lock.checkedOutAt, reason)
      } else await props.onForceRelease!(lock.documentId, reason)
      completed++
    }
    forceReleaseDialogOpen.value = false
    ElMessage.success(`已${emergencyRelease.value ? '紧急接管' : '统一释放'} ${completed} 个编辑权限`)
  } catch (error) {
    const message = error instanceof Error ? error.message : '强制释放失败'
    ElMessage.error(completed ? `已释放 ${completed} 个，其余未完成：${message}` : message)
  } finally {
    forceReleaseSubmitting.value = false
  }
}

async function resetPassword(task: PasswordResetTask) {
  try {
    await ElMessageBox.confirm(`确认将 ${task.displayName} 的密码重置为 11111111？`, '重置密码', { type: 'warning' })
    await props.onResetPassword!(task.id)
    ElMessage.success('密码已重置为 11111111')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '密码重置失败')
  }
}
</script>

<template>
  <section class="pdm-project-manager pdm-task-center" :class="{ 'is-compact': compact }" :aria-label="messagesFirst ? '消息列表' : compact ? '待办卡片' : '我的待办'">
    <el-dialog v-if="expanded" :model-value="!!expanded" title="待办明细" width="min(640px, 94vw)" append-to-body @close="expandedWorkId = ''">
      <table class="pdm-project-table"><thead><tr><th>事项</th><th>内容</th><th>操作</th></tr></thead>
        <tbody><tr v-for="n in expanded" :key="n.id"><td>{{ n.title }}</td><td>{{ n.content }}</td>
          <td><button class="pdm-text-action" type="button" @click="openWork(n)">{{ notificationActionLabel(n) }}</button></td>
        </tr></tbody>
      </table>
    </el-dialog>
    <nav v-if="!messagesFirst" class="pdm-task-filters pdm-tabs" role="tablist" aria-label="待办类型">
      <button v-for="(label, key) in tabsWithMaterials" :key="key" type="button" role="tab"
        :aria-label="compact ? label + '（' + filterCounts[key] + '）' : undefined"
        :aria-selected="taskFilter === key" @click="setTaskFilter(key)">{{ compact ? compactTabs[key] + ' ' + filterCounts[key] : label + '（' + filterCounts[key] + '）' }}</button>
    </nav>
    <section class="pdm-panel pdm-task-message-panel" aria-label="消息中心">
      <div class="pdm-task-toolbar" :class="{ 'pdm-task-toolbar--switchable': displayModes }">
        <button type="button" class="pdm-secondary-action" :disabled="pending" @click="$emit('refresh')"><RefreshCw :size="14" />刷新</button>
        <label v-if="taskFilter === 'notification'" class="pdm-history-toggle"><input v-model="showHistory" type="checkbox">显示已读记录</label>
        <SearchField v-if="!messagesFirst" class="task-search" :show-action="false">
          <input v-model="keyword" aria-label="搜索待办" type="search" placeholder="项目号或事项" title="搜索项目号、事项或单号">
        </SearchField>
        <span v-if="keyword.trim()" class="task-match-count">匹配 {{ filteredRows.length }} 项</span>
        <button v-if="!messagesFirst && filterCounts.lock" type="button" class="pdm-text-action task-reference"
          :aria-pressed="taskFilter === 'lock'" @click="setTaskFilter(taskFilter === 'lock' ? 'all' : 'lock')">编辑权限（{{ filterCounts.lock }}）</button>
        <button v-if="!messagesFirst && filterCounts.substitute" type="button" class="pdm-text-action task-reference"
          :aria-pressed="taskFilter === 'substitute'" @click="setTaskFilter(taskFilter === 'substitute' ? 'all' : 'substitute')">可代批（{{ filterCounts.substitute }}）</button>
        <div class="pdm-task-status-host" data-pdm-dialog-status-host></div>
        <PanelActions><button v-if="taskFilter === 'notification' && (visibleNotifications.some(item => !isPendingBusinessNotification(item) && !item.readAt) || stockAlertGroups?.some(group => group.unreadCount))" type="button" class="pdm-secondary-action" :disabled="pending" @click="onMarkAllNotificationsRead">全部已读</button></PanelActions>
        <div v-if="displayModes && !compact && !messagesFirst && taskFilter !== 'lock' && taskFilter !== 'substitute'" class="opl-view-switch pdm-task-view-switch" role="group" aria-label="待办显示方式">
          <button type="button" :aria-pressed="viewMode === 'type'" @click="setViewMode('type')">看板</button>
          <button type="button" :aria-pressed="viewMode === 'list'" @click="setViewMode('list')">列表</button>
        </div>
      </div>

      <div v-if="currentDetail" class="task-drill-heading">
        <button type="button" class="pdm-secondary-action" @click="closeDetail">返回看板</button>
        <strong>{{ currentDetail.title }} · {{ displayed.length }} {{ currentDetail.planTodo ? '组' : '项' }}</strong>
      </div>
      <div v-if="displayed.length" ref="scrollArea" :class="viewMode === 'type' ? 'pdm-task-board' : 'pdm-table-scroll pdm-task-table-scroll'"
        :aria-label="viewMode === 'type' ? '待办看板' : '事项列表'">
        <table class="pdm-task-table" :class="viewMode === 'type' ? 'pdm-task-card-table' : ['pdm-project-table', displayModes && 'pdm-task-list-table']"
          :data-pdm-min-width="displayModes && viewMode === 'list' ? 620 : undefined"
          :data-pdm-column-layout="displayModes && viewMode === 'list' ? 'custom' : undefined">
          <thead v-if="viewMode === 'list'"><tr><th>状态</th><th>标题</th><th>内容</th><th>创建时间</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="row in visibleRows" :key="row.key" :class="{ 'opl-board-card': viewMode === 'type', 'is-task-actionable': !row.password && !row.locks }" @click="openRow(row)">
              <template v-if="viewMode === 'type'">
                <template v-for="card in [cardInfo(row)]" :key="row.key">
                  <td class="task-head">
                    <div class="task-head-line">
                      <div class="task-heading">
                        <span v-if="categoryLabel(row) !== card.status && !card.title.includes(categoryLabel(row))" class="task-category" :data-section="sectionOf(row)">{{ categoryLabel(row) }}</span>
                        <strong class="task-title" :title="card.title">{{ card.title }}</strong>
                        <span class="pdm-status" :class="card.tone">{{ card.status }}</span>
                      </div>
                      <time v-if="card.time && !compact" :datetime="row.createdAt" :title="formatDateTime(row.createdAt)">{{ card.time }}</time>
                    </div>
                  </td>
                  <td v-if="card.summary" class="task-summary">
                    <div class="task-summary-line" :class="{ 'is-release-stage': row.approval && releaseTaskStage(row.approval) }" :title="card.summary">{{ card.summary }}</div>
                  </td>
                  <td v-if="!row.password && !row.locks" class="task-footer">
                    <div class="task-footer-line">
                      <span v-if="card.due" class="task-due" :title="'截止 ' + card.due"><CalendarClock :size="13" aria-hidden="true" /><span>截止 {{ card.due }}</span></span>
                      <button v-else-if="card.number" type="button" class="task-copy" :title="'复制单号 ' + card.number" @click.stop="copyText(card.number, '单号')"><Copy :size="12" aria-hidden="true" /><span>{{ card.number }}</span></button>
                      <button v-if="onCompleteTodo && isManualTodo(row.notification)" type="button" class="pdm-text-action" :disabled="!!completing" @click.stop="complete(row.notification)">完成</button>
                      <button v-if="row.bundle" type="button" class="pdm-text-action task-first" @click.stop="openRow(row.bundle[0])">查看首项</button>
                      <span class="task-open"><button type="button" class="pdm-text-action">{{ card.action }}<ArrowRight :size="14" aria-hidden="true" /></button></span>
                    </div>
                  </td>
                </template>
              </template>
              <template v-else>
              <td><span class="pdm-status" :class="row.statusClass">{{ row.status }}</span></td>
              <td :class="{ 'pdm-task-copy-title': isReleaseApprovalCopy(row) }" :title="isReleaseApprovalCopy(row) ? row.title : undefined"><strong>{{ row.title }}</strong></td>
              <td :title="row.content" :class="{ 'is-release-stage': row.approval && releaseTaskStage(row.approval) }">{{ row.content }}</td>
              <td>{{ formatDateTime(row.createdAt) }}</td>
              </template>
              <td v-if="viewMode === 'list' || row.password || row.locks" class="task-special-actions">
                <div class="pdm-task-actions">
                <button v-if="!row.password && !row.locks" type="button" class="pdm-text-action" @click.stop="openRow(row)">{{ row.planTodo ? (row.planTodo.items.length > 1 ? '展开明细' : '查看任务') : row.stockAlert ? '展开明细' : row.approval ? '查看' : row.notification ? notificationActionLabel(row.notification) : row.material ? '查看申请' : '查看模板' }}</button>
                <button v-else-if="row.password" type="button" class="pdm-text-action" :disabled="pending" @click.stop="resetPassword(row.password)"><KeyRound :size="14" />重置密码</button>
                <button v-else-if="forceReleaseTargets(row.locks).length" type="button" class="pdm-text-action is-danger" :disabled="pending" @click.stop="openForceRelease(row.locks!)">{{ forceReleaseLabel(row.locks) }}</button>
                <button v-else-if="requestReleaseTargets(row.locks).length" type="button" class="pdm-text-action" :disabled="pending || requestReleaseSubmitting" @click.stop="requestRelease(row.locks!)">{{ requestReleaseLabel(row.locks) }}</button>
                <span v-else-if="row.locks?.some(lock => lock.releaseRequestedBy)">已申请</span>
                <span v-else-if="row.locks?.some(lock => lock.ownedByCurrentUser)" class="pdm-lock-own">关闭图档后自动结束编辑</span>
                <span v-else-if="viewMode === 'list'">—</span>
                <button v-if="onCompleteTodo && isManualTodo(row.notification)" type="button" class="pdm-text-action" :disabled="!!completing" @click.stop="complete(row.notification)">完成</button>
                <button v-if="onEmergencyRelease && row.locks?.some(lock => lock.canEmergencyRelease && lock.sessionId)" type="button" class="pdm-text-action is-danger" :disabled="pending" @click.stop="openForceRelease(row.locks!, true)">紧急接管</button>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
        <div v-if="displayed.length > renderLimit" :key="renderLimit" ref="loadAnchor" class="task-load-anchor" aria-hidden="true"></div>
      </div>
      <div v-else class="pdm-project-empty pdm-task-empty"><ClipboardCheck :size="42" />
        <h2>{{ keyword.trim() ? '没有匹配的待办' : messagesFirst ? '暂无消息' : '当前没有待办' }}</h2>
        <button v-if="keyword.trim()" type="button" class="pdm-text-action" @click="keyword = ''">清空搜索</button>
      </div>
    </section>

    <PlanTodoDetails ref="planDetails" :groups="planTodos" @open="$emit('openPlanTask', $event)" />
    <StockAlertDetails v-if="selectedStockAlert && onLoadStockAlertDay && onMarkStockAlertDayRead"
      :group="selectedStockAlert" :load="onLoadStockAlertDay" :mark-read="onMarkStockAlertDayRead" show-stock-action
      @close="selectedStockAlertDay = ''" @view-stock="selectedStockAlertDay = ''; $emit('openStockedMaterials')" />

    <el-dialog v-if="forceReleaseDialogOpen" v-model="forceReleaseDialogOpen" class="pdm-force-release-dialog" modal-class="pdm-force-release-overlay" :title="emergencyRelease ? '紧急接管编辑权限' : '批量强制释放超时权限'" width="520px" :close-on-click-modal="!pending && !forceReleaseSubmitting" append-to-body>
      <div class="pdm-force-release-form">
        <p>{{ forceReleaseDialogSummary }}</p>
        <fieldset>
          <legend>常用释放原因</legend>
          <div class="pdm-force-release-reasons" role="group" aria-label="常用释放原因">
            <button v-for="reason in commonForceReleaseReasons" :key="reason" type="button" :aria-pressed="forceReleaseReason === reason" @click="forceReleaseReason = reason">{{ reason }}</button>
          </div>
        </fieldset>
        <label>释放原因<textarea v-model="forceReleaseReason" rows="3" maxlength="500" placeholder="请选择常用原因或填写具体原因" aria-label="强制释放原因" /></label>
      </div>
      <template #footer>
        <div class="pdm-force-release-dialog-actions">
          <button type="button" class="pdm-secondary-action" :disabled="forceReleaseSubmitting" @click="forceReleaseDialogOpen = false">取消</button>
          <button type="button" class="pdm-primary-action" :disabled="pending || forceReleaseSubmitting" @click="confirmForceRelease">{{ forceReleaseSubmitting ? '释放中…' : '确认释放' }}</button>
        </div>
      </template>
    </el-dialog>
  </section>
</template>

<style scoped>
.pdm-task-table .is-release-stage { color:var(--pdm-text); font-weight:600 }
.pdm-status.is-due-today { font-weight: 700; }
.pdm-task-center > .pdm-task-filters.pdm-tabs {
  --pdm-tabs-height: var(--pdm-tab-primary);
  align-self: stretch;
  flex-shrink: 0;
  width: 100%;
}
.pdm-task-toolbar--switchable { flex-wrap: wrap; }
.pdm-task-view-switch { margin-inline-start: auto; }
.pdm-task-message-panel:has(> .pdm-task-board) { container: task-board / inline-size; }
.pdm-task-board {
  min-width: 0;
  min-height: 0;
  flex: 1 1 auto;
  overflow: auto;
  padding: 8px 10px 16px;
}
.task-search { width: min(210px, 48%); min-width: 100px; }
.task-reference[aria-pressed=true] { color:var(--pdm-theme-accent); font-weight:700; }
.task-match-count { color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.task-drill-heading { display:flex;align-items:center;gap:12px;padding:0 8px 8px; }
.pdm-task-board .pdm-task-card-table tbody {
  display:grid;
  grid-template-columns: repeat(4,minmax(0,1fr));
  gap:16px;
  align-content:start;
}
@container task-board (max-width: 1320px) {
  .pdm-task-board .pdm-task-card-table tbody { grid-template-columns:repeat(3,minmax(0,1fr)); }
}
@container task-board (max-width: 980px) {
  .pdm-task-board .pdm-task-card-table tbody { grid-template-columns:repeat(2,minmax(0,1fr)); }
}
@container task-board (max-width: 650px) {
  .pdm-task-board .pdm-task-card-table tbody { grid-template-columns:minmax(0,1fr);gap:12px; }
  .task-head-line time {display:none;}
}
.task-load-anchor { min-height:1px; }
.task-category { flex:none; font-size:var(--pdm-font-size-caption); font-weight:600; color:var(--pdm-theme-accent); }
.task-category[data-section=approval] { color:var(--pdm-blue); }
.task-category[data-section=action] { color:var(--pdm-muted); }
.task-first { flex:none; margin-inline-start:auto; white-space:nowrap; }
.task-first + .task-open { margin-inline-start:4px; }
.pdm-task-center.is-compact, .pdm-task-center.is-compact .pdm-task-message-panel,
.pdm-task-center.is-compact .pdm-task-board { padding:0; overflow:visible; height:auto; width:100%; }
.pdm-task-center.is-compact .pdm-task-board .pdm-task-card-table tbody { grid-template-columns:minmax(0,1fr);gap:10px; }
.pdm-task-center.is-compact .pdm-task-filters {
  --pdm-primary-tabs-inline-inset: 0px;
  display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:2px;
}
.pdm-task-center.is-compact .pdm-task-filters button {
  min-width:0; padding:0 2px !important; margin:0; white-space:nowrap; font-size:var(--pdm-font-size-body);
}
.pdm-task-center.is-compact .task-head-line time { display:none; }
.pdm-task-table td.pdm-task-copy-title {
  white-space: normal;
  overflow-wrap: anywhere;
  line-height: 1.5;
}
.pdm-task-table:is(.pdm-task-list-table, .pdm-task-card-table) td {
  text-align: center;
  vertical-align: middle;
  white-space: pre-line;
  overflow-wrap: anywhere;
  line-height: 1.5;
}
.pdm-task-list-table {
  --pdm-task-status-width: 76px;
  --pdm-task-time-width: 122px;
  --pdm-task-action-width: 126px;
  min-width: 620px;
}
.pdm-task-list-table th { text-align: center; }
.pdm-task-list-table th:nth-child(1) { width: var(--pdm-task-status-width); }
.pdm-task-list-table th:nth-child(2) { width: 23%; }
.pdm-task-list-table th:nth-child(4) { width: var(--pdm-task-time-width); }
.pdm-task-list-table th:nth-child(5) { width: var(--pdm-task-action-width); }
.pdm-task-table:is(.pdm-task-list-table, .pdm-task-card-table) .pdm-task-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  align-items: center;
  gap: 2px 6px;
}
.pdm-task-table:is(.pdm-task-list-table, .pdm-task-card-table) .pdm-task-actions button { margin: 0; }
.pdm-task-card-table,
.pdm-task-card-table tbody {
  min-width: 0;
  display: grid;
  gap: 7px;
}
.pdm-task-card-table {
  --pdm-detail-row-height: auto;
  width: 100%;
  font-size: var(--pdm-font-size-body);
  align-content:start;
}
.pdm-task-card-table .opl-board-card {
  --pdm-board-card-display: grid;
  box-sizing: border-box;
  grid-template-columns: minmax(0, 1fr);
  grid-template-rows: 24px 17px 24px;
  gap: 8px;
  content-visibility: auto;
  contain-intrinsic-size: auto 81px;
}
.pdm-task-card-table .opl-board-card td {
  display: block;
  grid-column: 1 / -1;
  min-width: 0;
  height: auto;
  padding: 0;
  border: 0;
  white-space: normal;
  line-height: 17px;
}
.task-head-line, .task-heading, .task-footer-line {
  display:flex;
  align-items:center;
  gap:6px;
  height:100%;
}
.pdm-task-card-table .task-head { grid-row:1; }
.pdm-task-card-table .task-summary { grid-row:2; }
.pdm-task-card-table :is(.task-footer, .task-special-actions) { grid-row:3; }
.task-heading { flex:1 1 0; min-width:0; }
.task-heading strong { min-width:0; font-size:var(--pdm-font-size-heading); font-weight:650; }
.task-title, .task-summary-line, .task-due span, .task-copy span {
  min-width:0;
  overflow:hidden;
  text-overflow:ellipsis;
  white-space:nowrap;
}
.task-heading .pdm-status { flex:none; white-space:nowrap; }
.task-due { display:flex; align-items:center; gap:4px; min-width:0; font-size:var(--pdm-font-size-body); }
.task-due svg, .task-copy svg { flex:none; }
.task-head time { flex:none; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); white-space:nowrap; }
.task-head .is-info { color:var(--pdm-link, #2563eb); background:color-mix(in srgb,currentColor 10%,transparent); }
.task-head .is-muted { color:var(--pdm-muted); background:var(--pdm-surface-muted); }
.task-summary-line,.task-copy { color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.task-copy { display:flex; align-items:center; gap:4px; max-width:100%; min-width:0; padding:0; border:0; background:transparent; text-align:left; cursor:pointer; }
.task-open { margin-inline-start:auto; flex:none; white-space:nowrap; }
.pdm-task-card-table .task-open button { color:var(--pdm-theme-accent); font-weight:600; padding:0; }
.pdm-task-card-table .opl-board-card .pdm-task-actions { justify-content:flex-end; flex-wrap:nowrap; height:100%; }
.pdm-task-card-table .pdm-task-actions > span { min-width:0; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.pdm-task-card-table .opl-board-card .task-special-actions:not(:has(button, span)) { display:none; }
@layer pdm-business {
  :global(:root body .pdm-task-board table.pdm-task-card-table .opl-board-card td) { text-align:left !important; }
}
@layer pdm-button-sizing {
  :global(:root body .pdm-task-board .opl-board-card) {
    padding:16px !important;
    border-radius:var(--pdm-stat-card-radius) !important;
    box-shadow:var(--pdm-stat-card-shadow) !important;
    transition:transform 160ms, box-shadow 160ms !important;
  }
  :global(:root body .pdm-task-board .opl-board-card:hover) { box-shadow:0 5px 14px var(--pdm-shadow-strong) !important; }
}
@media (prefers-reduced-motion:no-preference) {
  .pdm-task-card-table .is-task-actionable:hover { transform:translateY(-2px); }
}
</style>
