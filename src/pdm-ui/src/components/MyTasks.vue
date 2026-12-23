<script setup lang="ts">
import '../styles/opl-board.css'
import { copyText } from '../copyText'
import PanelActions from './PanelActions.vue'
import StockAlertDetails from './StockAlertDetails.vue'
import { computed, ref, watch, type FunctionalComponent } from 'vue'
import { ElMessage } from '../statusMessage'
import { ElMessageBox } from 'element-plus'
import { ArrowRight, CalendarClock, Copy, ClipboardCheck, KeyRound, RotateCw as RefreshCw, UserRound } from '@lucide/vue'
import type { EditLockSummary, MaterialCodeApplication, MyApprovalTask, PasswordResetTask, ProgramTemplateTask, UserNotification } from '../types'
import { useUserDisplayName } from '../userDisplay'
import { isStockAlert, type StockAlertGroup } from '../stockAlertNotifications'
import { assignedTaskForNotification, isProjectTodo, isTaskCenterNotification, oplResponseCategory, releaseApprovalTaskForNotification, releaseDrawingResubmittedCategory, releaseDrawingReworkCategory } from '../taskNotifications'

const displayUserName = useUserDisplayName()
function passwordApplicantName(task: PasswordResetTask) {
  const name = task.displayName?.trim()
  return name && name.toLowerCase() !== task.username.trim().toLowerCase() ? name : displayUserName(task.username)
}

const props = withDefaults(defineProps<{
  tasks: MyApprovalTask[]
  notifications?: UserNotification[]
  stockAlertGroups?: StockAlertGroup[] | null
  materialCodeTasks: MaterialCodeApplication[]
  programTemplateTasks?: ProgramTemplateTask[]
  locks: EditLockSummary[]
  passwordResetTasks: PasswordResetTask[]
  pending: boolean
  displayModes?: boolean
  showSystemMessagesInType?: boolean
  onRequestRelease: (documentId: string, reason: string) => Promise<void>
  onForceRelease: (documentId: string, reason: string) => Promise<void>
  onEmergencyRelease?: (documentId: string, sessionId: string, checkedOutAt: string, reason: string) => Promise<void>
  onResetPassword: (taskId: string) => Promise<void>
  onMarkAllNotificationsRead?: () => Promise<void>
  onLoadStockAlertDay?: (day: string) => Promise<UserNotification[]>
  onMarkStockAlertDayRead?: (day: string, through: string, materialKey?: string) => Promise<UserNotification[]>
}>(), {
  notifications: () => [],
  programTemplateTasks: () => [],
  onMarkAllNotificationsRead: async () => {},
  displayModes: true,
})
defineEmits<{ assigned: [id: string]; open: [projectId: string, releasePackageId: string]; openValidationPlan: [projectId: string, qualityAcceptance?: boolean]; openNotification: [notification: UserNotification]; openStockedMaterials: []; openMaterialApprovals: []; openProgramTemplate: [templateId: string]; refresh: [] }>()
const visibleNotifications = computed(() => props.notifications.filter(isTaskCenterNotification)
  .filter(n => (!props.stockAlertGroups || !isStockAlert(n)) && !assignedTaskForNotification(n, props.tasks)))
const selectedStockAlertDay = ref('')
const selectedStockAlert = computed(() => props.stockAlertGroups?.find(group => group.day === selectedStockAlertDay.value))
const approvalNotifications = computed(() => {
  const notifications = new Map<string, UserNotification>()
  for (const notification of visibleNotifications.value) {
    const task = releaseApprovalTaskForNotification(notification, props.tasks)
    if (!task) continue
    const previous = notifications.get(task.id)
    const resubmitted = notification.category === releaseDrawingResubmittedCategory
    const previousResubmitted = previous?.category === releaseDrawingResubmittedCategory
    if (!previous || (resubmitted !== previousResubmitted ? resubmitted : !!previous.readAt === !!notification.readAt
      ? new Date(notification.createdAt).getTime() > new Date(previous.createdAt).getTime()
      : !!previous.readAt)) notifications.set(task.id, notification)
  }
  return notifications
})

type TaskFilter = 'all' | 'todo' | 'notification' | 'approval' | 'material' | 'program' | 'lock'
const taskGroupLabels = {
  todo: '项目待办',
  approval: '审批任务',
  material: '料号审批',
  program: '程序模板',
  lock: '编辑权限',
  notification: '系统消息',
} as const
type TaskCenterRow = {
  key: string
  kind: Exclude<TaskFilter, 'all'> | 'password'
  status: string
  statusClass: string
  title: string
  content: string
  createdAt: string
  notification?: UserNotification
  stockAlert?: StockAlertGroup
  approval?: MyApprovalTask
  material?: MaterialCodeApplication
  program?: ProgramTemplateTask
  locks?: EditLockSummary[]
  password?: PasswordResetTask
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
  const bomHeaderGroups = new Map<string, MaterialCodeApplication[]>()
  const individualTasks: MaterialCodeApplication[] = []
  const assigned = new Set(props.tasks.filter(t => t.assignedKind === 'material').map(t => t.releasePackageId))
  for (const task of props.materialCodeTasks) {
    if (assigned.has(task.id)) continue
    if (task.applicationType !== 'BomHeader') {
      individualTasks.push(task)
      continue
    }
    const tasks = bomHeaderGroups.get(task.projectId) ?? []
    tasks.push(task)
    bomHeaderGroups.set(task.projectId, tasks)
  }

  const groupedRows = [...bomHeaderGroups.values()].map(tasks => {
    const first = tasks[0]
    const latest = tasks.reduce((result, task) => new Date(task.requestedAt).getTime() > new Date(result.requestedAt).getTime() ? task : result)
    const kinds = [...new Set(tasks.map(task => task.bomHeaderKind).filter((kind): kind is NonNullable<MaterialCodeApplication['bomHeaderKind']> => !!kind))]
      .sort((left, right) => bomHeaderOrder.indexOf(left) - bomHeaderOrder.indexOf(right))
      .map(kind => bomHeaderLabels[kind])
    const applicants = [...new Set(tasks.map(task => task.requestedBy))]
    return {
      key: `material-bom-project-${first.projectId}`,
      kind: 'material' as const,
      status: '待审批',
      statusClass: 'is-remind',
      title: `${first.projectCode || '项目'} BOM料号审批${tasks.length > 1 ? `（${tasks.length}项）` : ''}`,
      content: `${first.projectName || first.projectId} · ${kinds.join('、') || 'BOM物料'}${tasks.length > 1 ? ` · 共${tasks.length}项` : ''} · 申请人 ${applicants.map(item => displayUserName(item)).join('、')}`,
      createdAt: latest.requestedAt,
      material: first,
    }
  })
  const individualRows = individualTasks.map(task => ({
    key: `material-${task.id}`,
    kind: 'material' as const,
    status: '待审批',
    statusClass: 'is-remind',
    title: `${task.projectCode || '项目'} 标准件料号审批`,
    content: `${task.projectName || task.projectId} · ${task.applicationName || task.bomItemName || 'BOM物料'}${task.approvalWorkflow ? ` · ${task.approvalWorkflow.nodes.find(node => node.decision == null)?.name || '审批完成'}` : ''} · 申请人 ${displayUserName(task.requestedBy)}`,
    createdAt: task.requestedAt,
    material: task,
  }))
  return [...groupedRows, ...individualRows]
})

const taskFilter = ref<TaskFilter>('all')
const selectedViewMode = ref<'type' | 'list'>('type')
const viewMode = computed(() => props.displayModes ? selectedViewMode.value : 'list')
const typeGroups = computed<Array<Exclude<TaskFilter, 'all'>>>(() => {
  const groups: Array<Exclude<TaskFilter, 'all'>> = ['todo', 'approval', 'material', 'lock']
  if (props.showSystemMessagesInType || props.stockAlertGroups?.length) groups.push('notification')
  return groups
})
const FlatRows: FunctionalComponent = (_, { slots }) => slots.default?.()
FlatRows.inheritAttrs = false
const showHistory = ref(false)
const currentPage = ref(1)
const pageSize = ref(20)
const pageSizeOptions = [20, 50, 100]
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

function notificationActionLabel(notification: UserNotification) {
  if (notification.category === oplResponseCategory) return notification.resolvedAt ? '查看问题' : '回填问题'
  if (notification.category.startsWith('ProjectBonus')) return '查看项目奖金'
  if (notification.category === 'ProjectStaffingPending') return notification.resolvedAt ? '查看项目' : '指定项目经理'
  if (notification.category === 'ProjectAssigned') return '查看项目'
  if (notification.category.startsWith('ExpenseApproval')) return '查看费用申请'
  if (notification.category === releaseDrawingReworkCategory || notification.category === releaseDrawingResubmittedCategory) return '查看图纸'
  if (notification.category.startsWith('DrawingReview')) return '查看审核'
  if (notification.category === 'WorkflowValidationPlan') return '查看验证计划'
  if (notification.category === 'WorkflowMaterialCode') return '查看BOM'
  if (notification.category === 'MaterialCodeApplicationRejected') return '查看料号申请'
  if (notification.category === 'project-plan-approval') return '查看计划'
  if (notification.category === 'stocked-material') return '查看常备件'
  if (notification.category === 'project-application') return '查看立项申请'
  if (notification.category.startsWith('EditLock')) return '查看图档'
  if (notification.category === 'ProjectTodo') return notification.projectId ? '查看项目' : '查看待办'
  return notification.category === 'MaterialMasterRejected'
    ? '查看料品'
    : '查看发布包'
}

function isApprovalNotification(notification: UserNotification) {
  if (notification.category.startsWith('ProjectBonus') || notification.category === releaseDrawingReworkCategory
    || notification.category === releaseDrawingResubmittedCategory) return true
  return notification.category.startsWith('ExpenseApproval') || notification.category.startsWith('DrawingReview') || notification.category.startsWith('ReleaseApproval')
    || ['WorkflowValidationPlan', 'WorkflowMaterialCode', 'MaterialMasterRejected', 'MaterialCodeApplicationRejected',
      'project-plan-approval', 'project-application'].includes(notification.category)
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

const rows = computed<TaskCenterRow[]>(() => [
  ...(props.stockAlertGroups ?? []).map(group => ({
    key: `stock-alert-${group.day}`, kind: 'notification' as const, status: group.unreadCount ? '未读' : '已读',
    statusClass: group.unreadCount ? 'is-alert' : 'is-ok', title: `常备件低于安全库存 · ${group.materialCount} 个料号`,
    content: `${group.day} · ${group.unreadCount} 个料号未读`, createdAt: group.latestAt, stockAlert: group,
  })),
  ...visibleNotifications.value.filter(isProjectTodo).map(notification => ({
    key: `notification-${notification.id}`,
    kind: 'todo' as const,
    status: notification.isSenderReceipt ? '已发送' : notification.resolvedAt ? '已结束' : notification.category === oplResponseCategory ? '待回填' : notification.readAt ? '已读' : notification.dueDate && notification.dueDate < new Date().toISOString().slice(0, 10) ? '已逾期' : '待处理',
    statusClass: notification.readAt || notification.isSenderReceipt || notification.resolvedAt ? 'is-ok' : notification.dueDate && notification.dueDate < new Date().toISOString().slice(0, 10) ? 'is-alert' : 'is-remind',
    title: notification.title,
    content: `${notification.dueDate ? `截止 ${notification.dueDate} · ` : ''}${notification.content}`,
    createdAt: notification.createdAt,
    notification,
  })),
  ...visibleNotifications.value.filter(notification => !isProjectTodo(notification) && !releaseApprovalTaskForNotification(notification, props.tasks)).map(notification => ({
    key: `notification-${notification.id}`,
    kind: isApprovalNotification(notification) ? 'approval' as const : 'notification' as const,
    status: notification.isSenderReceipt ? '已发送' : notification.resolvedAt ? notification.category === 'ReleaseManagementRisk' ? '已解除' : '已结束' : notification.readAt ? '已读' : '未读',
    statusClass: notification.readAt ? 'is-ok' : 'is-alert',
    title: notification.title,
    content: notification.content,
    createdAt: notification.createdAt,
    notification,
  })),
  ...props.tasks.map((task): TaskCenterRow => {
    const notification = approvalNotifications.value.get(task.id)
    const resubmitted = notification?.category === releaseDrawingResubmittedCategory ? notification : undefined
    return {
      key: `approval-${task.id}`,
      kind: 'approval',
      status: resubmitted ? '待复审' : '待审批',
      statusClass: 'is-remind',
      title: task.assignedKind && task.assignedKind !== 'release' && task.kind !== 'validationPlan' ? `${task.projectCode} ${task.releasePackageNumber}` : resubmitted?.title ?? (task.kind === 'validationPlan' ? `${task.projectCode} ${task.qualityAcceptance ? '质量验收' : '验证计划'}审批` : `${task.projectCode} ${task.electricalDrawingApproval ? '电气图纸发布审批' : task.electricalApproval ? '电气 BOM 审批' : 'BOM发布审批'}`),
      content: resubmitted?.content ?? (task.kind === 'validationPlan' ? `${task.projectName} · R${task.validationPlanRevision} · ${task.stepName || stageLabel(task.stage)}` : `${task.projectName} · ${task.releasePackageNumber} · ${task.stepName || '审批节点（名称待补充）'}`),
      createdAt: notification?.createdAt ?? task.createdAt,
      approval: task,
      notification,
    }
  }),
  ...materialTaskRows.value,
  ...props.programTemplateTasks.filter(task => !props.tasks.some(a => a.assignedKind === 'program' && a.id === task.id)).map(task => ({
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

const cardTime = new Intl.DateTimeFormat('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
function cardInfo(row: TaskCenterRow) {
  const { approval, material, notification, locks } = row
  const lock = locks?.[0]
  const project = approval ?? material ?? lock
  const code = project?.projectCode
  const name = project?.projectName
  const due = row.kind === 'todo' ? notification?.dueDate?.slice(0, 10) : undefined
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
  } else if (lock && locks) {
    title = locks.length === 1 ? lock.documentName || lock.fileName : locks.length + ' 个图档正在编辑'
    if (locks.length === 1 && lock.releaseRequestedBy) {
      detail = ['申请人 ' + displayUserName(lock.releaseRequestedBy), lock.releaseRequestReason].filter(Boolean).join(' · ')
    }
  } else if (notification && !notification.isSenderReceipt && !notification.resolvedAt) {
    if (row.kind === 'todo') {
      action = '去处理'
      if (due && !notification.readAt) {
        const today = new Date()
        const days = (Date.parse(due) - Date.UTC(today.getFullYear(), today.getMonth(), today.getDate())) / 86400000
        status = days < 0 ? '已逾期' : days <= 1 ? '即将到期' : notification.category === oplResponseCategory ? '待回填' : '待处理'
      }
    } else if (row.kind === 'approval' && pendingBusinessTask(row)) {
      status = '待审批'
      action = '去审批'
    }
  }
  if (status === '已读' || status === '已发送') tone = 'is-muted'
  else if (['已结束', '已解除', '已完成'].includes(status)) tone = 'is-ok'
  else if (['待处理', '待回填', '未读'].includes(status)) tone = 'is-info'
  else if (status === '已逾期') tone = 'is-alert'
  else if (status === '即将到期') tone = 'is-remind'
  const time = new Date(row.createdAt)
  return { title, code, name, detail, number, status, tone, action, due,
    time: Number.isFinite(time.getTime()) ? cardTime.format(time).replace('/', '-') : '' }
}

const pendingBusinessTask = (row: TaskCenterRow) => ['ExpenseApprovalPending', 'ProjectBonusPending', oplResponseCategory].includes(row.notification?.category ?? '') && !row.notification?.resolvedAt
const isPendingRow = (row: TaskCenterRow) => row.stockAlert ? row.stockAlert.unreadCount > 0
  : row.approval || pendingBusinessTask(row) || !row.notification?.readAt
const pendingRows = computed(() => rows.value.filter(isPendingRow))
const taskGroupForRow = (row: TaskCenterRow) => row.kind === 'password' ? 'notification' : row.kind
const includeInAll = (row: TaskCenterRow) => row.kind !== 'lock' &&
  (viewMode.value === 'list' || typeGroups.value.includes(taskGroupForRow(row)))
const matchesTaskFilter = (row: TaskCenterRow) =>
  taskFilter.value === 'all' ? includeInAll(row) : taskGroupForRow(row) === taskFilter.value
const filterCounts = computed(() => ({
  all: pendingRows.value.filter(includeInAll).length,
  todo: pendingRows.value.filter(item => item.kind === 'todo').length,
  notification: pendingRows.value.filter(row => taskGroupForRow(row) === 'notification').length,
  approval: pendingRows.value.filter(item => item.kind === 'approval').length,
  material: materialTaskRows.value.length,
  program: props.programTemplateTasks.length,
  lock: lockGroups.value.length,
}))
const filteredRows = computed(() => rows.value.filter(row =>
  (showHistory.value || isPendingRow(row)) && matchesTaskFilter(row)))
const pagedRows = computed(() => filteredRows.value.slice((currentPage.value - 1) * pageSize.value, currentPage.value * pageSize.value))
const totalPages = computed(() => Math.max(1, Math.ceil(filteredRows.value.length / pageSize.value)))
const displayGroups = computed(() => {
  if (viewMode.value === 'list') return [{ key: 'all', label: '', rows: pagedRows.value, count: pagedRows.value.length }]
  const groups = new Map<ReturnType<typeof taskGroupForRow>, TaskCenterRow[]>()
  for (const row of pagedRows.value) {
    const key = taskGroupForRow(row)
    const group = groups.get(key) ?? []
    group.push(row)
    groups.set(key, group)
  }
  return typeGroups.value
    .filter(key => taskFilter.value === 'all' || key === taskFilter.value)
    .map(key => {
      const rows = groups.get(key) ?? []
      // 全部待办不合并编辑权限记录，保留该组入口并显示专属页签的数量。
      const count = key === 'lock' && taskFilter.value === 'all' ? filterCounts.value.lock : rows.length
      return { key, label: taskGroupLabels[key], rows, count }
    })
})

function setTaskFilter(value: TaskFilter) {
  if (taskFilter.value === value) return
  taskFilter.value = value
  selectedViewMode.value = value === 'all' ? 'type' : 'list'
}

function setViewMode(mode: 'type' | 'list') {
  if (selectedViewMode.value === mode) return
  selectedViewMode.value = mode
  currentPage.value = 1
}

watch([viewMode, typeGroups], ([mode, groups]) => {
  if (mode === 'type' && taskFilter.value !== 'all' && !groups.includes(taskFilter.value)) setTaskFilter('all')
}, { flush: 'sync' })

watch(taskFilter, () => {
  currentPage.value = 1
})
watch([pageSize, () => filteredRows.value.length], () => {
  currentPage.value = Math.min(currentPage.value, totalPages.value)
})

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
      await props.onRequestRelease(lock.documentId, '需要继续编辑该图档，请在完成后关闭图档。')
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
      } else await props.onForceRelease(lock.documentId, reason)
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
    await props.onResetPassword(task.id)
    ElMessage.success('密码已重置为 11111111')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '密码重置失败')
  }
}
</script>

<template>
  <section class="pdm-project-manager pdm-task-center" aria-label="我的待办">
    <nav class="pdm-task-filters pdm-tabs" role="tablist" aria-label="待办类型">
      <button type="button" role="tab" :aria-selected="taskFilter === 'all'" @click="setTaskFilter('all')">全部待办（{{ filterCounts.all }}）</button>
      <button v-if="visibleNotifications.some(isProjectTodo)" type="button" role="tab" :aria-selected="taskFilter === 'todo'" @click="setTaskFilter('todo')">{{ taskGroupLabels.todo }}（{{ filterCounts.todo }}）</button>
      <button type="button" role="tab" :aria-selected="taskFilter === 'approval'" @click="setTaskFilter('approval')">{{ taskGroupLabels.approval }}（{{ filterCounts.approval }}）</button>
      <button type="button" role="tab" :aria-selected="taskFilter === 'material'" @click="setTaskFilter('material')">{{ taskGroupLabels.material }}（{{ filterCounts.material }}）</button>
      <button v-if="viewMode === 'list' && programTemplateTasks.length" type="button" role="tab" :aria-selected="taskFilter === 'program'" @click="setTaskFilter('program')">{{ taskGroupLabels.program }}（{{ filterCounts.program }}）</button>
      <button type="button" role="tab" :aria-selected="taskFilter === 'lock'" @click="setTaskFilter('lock')">{{ taskGroupLabels.lock }}（{{ filterCounts.lock }}）</button>
      <button v-if="viewMode === 'list' || typeGroups.includes('notification')" type="button" role="tab" :aria-selected="taskFilter === 'notification'" @click="setTaskFilter('notification')">{{ taskGroupLabels.notification }}（{{ filterCounts.notification }}）</button>
    </nav>
    <section class="pdm-panel pdm-task-message-panel" aria-label="消息中心">
      <div class="pdm-task-toolbar" :class="{ 'pdm-task-toolbar--switchable': displayModes }">
        <button type="button" class="pdm-secondary-action" :disabled="pending" @click="$emit('refresh')"><RefreshCw :size="14" />刷新</button>
        <label class="pdm-history-toggle"><input v-model="showHistory" type="checkbox">显示已读记录</label>
        <div class="pdm-task-status-host" data-pdm-dialog-status-host></div>
        <PanelActions><button v-if="viewMode === 'list' && (visibleNotifications.some(item => !item.readAt) || stockAlertGroups?.some(group => group.unreadCount))" type="button" class="pdm-secondary-action" :disabled="pending" @click="onMarkAllNotificationsRead">全部已读</button></PanelActions>
        <div v-if="displayModes" class="opl-view-switch pdm-task-view-switch" role="group" aria-label="待办显示方式">
          <button type="button" :aria-pressed="viewMode === 'type'" @click="setViewMode('type')">类型</button>
          <button type="button" :aria-pressed="viewMode === 'list'" @click="setViewMode('list')">列表</button>
        </div>
      </div>

      <div v-if="viewMode === 'type' || pagedRows.length" :class="viewMode === 'type' ? 'pdm-task-board' : 'pdm-table-scroll pdm-task-table-scroll'"
        :style="viewMode === 'type' ? { '--pdm-task-group-count': displayGroups.length } : undefined"
        :aria-label="viewMode === 'type' ? '按待办类型分组' : undefined">
        <component :is="viewMode === 'type' ? 'section' : FlatRows" v-for="group in displayGroups" :key="group.key"
          :class="viewMode === 'type' ? 'opl-board-column' : undefined" :aria-label="group.label || undefined">
          <header v-if="viewMode === 'type'" class="opl-board-column__header">
            <h3>{{ group.label }}</h3>
            <span class="opl-board-count">{{ group.count }}</span>
          </header>
        <div v-if="!group.rows.length" class="opl-board-empty">
          <button v-if="group.key === 'lock' && group.count" type="button" class="pdm-text-action" @click="setTaskFilter('lock')">查看编辑权限</button>

        </div>
        <table v-else class="pdm-task-table" :class="viewMode === 'type' ? 'pdm-task-card-table' : ['pdm-project-table', displayModes && 'pdm-task-list-table']"
          :data-pdm-min-width="displayModes && viewMode === 'list' ? 620 : undefined"
          :data-pdm-column-layout="displayModes && viewMode === 'list' ? 'custom' : undefined">
          <thead v-if="viewMode === 'list'"><tr><th>状态</th><th>标题</th><th>内容</th><th>创建时间</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="row in group.rows" :key="row.key" :class="{ 'opl-board-card': viewMode === 'type', 'is-task-actionable': row.kind === 'todo' || row.kind === 'notification' || row.kind === 'approval' || row.kind === 'material' || row.kind === 'program' }" @click="row.stockAlert ? selectedStockAlertDay = row.stockAlert.day : row.approval?.assignedKind ? $emit('assigned', row.approval.id) : row.notification ? $emit('openNotification', row.notification) : row.approval?.kind === 'validationPlan' ? $emit('openValidationPlan', row.approval.projectId, row.approval.qualityAcceptance) : row.approval ? $emit('open', row.approval.projectId, row.approval.releasePackageId!) : row.material ? $emit('openMaterialApprovals') : row.program ? $emit('openProgramTemplate', row.program.templateId) : undefined">
              <template v-if="viewMode === 'type'">
                <template v-for="card in [cardInfo(row)]" :key="row.key">
                  <td class="task-head">
                    <span class="pdm-status" :class="card.tone">{{ card.status }}</span>
                    <time :title="formatDateTime(row.createdAt)">{{ card.time }}</time>
                  </td>
                  <td class="task-title" :title="card.title"><strong>{{ card.title }}</strong></td>
                  <td class="task-summary" :title="[card.code, card.name, card.detail].filter(Boolean).join(' · ')">
                    <div v-if="card.code || card.name" class="task-project"><b>{{ card.code }}</b>{{ card.code && card.name ? ' · ' : '' }}{{ card.name }}</div>
                    <div v-if="card.due" class="task-due"><CalendarClock :size="13" />截止 {{ card.due }}</div>
                    <div v-if="card.detail" class="task-detail">{{ card.detail }}</div>
                    <div v-if="row.approval?.initiatorName" class="task-initiator"><UserRound :size="13" aria-hidden="true" />发起人 · {{ row.approval.initiatorName }}</div>
                  </td>
                  <td v-if="card.number" class="task-reference">
                    <button type="button" class="task-copy" :title="'复制单号 ' + card.number" @click.stop="copyText(card.number, '单号')"><Copy :size="12" /><span>{{ card.number }}</span></button>
                  </td>
                  <td v-if="!row.password && !row.locks" class="task-open">
                    <button type="button" class="pdm-text-action">{{ card.action }}<ArrowRight :size="14" /></button>
                  </td>
                </template>
              </template>
              <template v-else>
              <td><span class="pdm-status" :class="row.statusClass">{{ row.status }}</span></td>
              <td :class="{ 'pdm-task-copy-title': isReleaseApprovalCopy(row) }" :title="isReleaseApprovalCopy(row) ? row.title : undefined"><strong>{{ row.title }}</strong></td>
              <td :title="row.content">{{ row.content }}</td>
              <td>{{ formatDateTime(row.createdAt) }}</td>
              </template>
              <td v-if="viewMode === 'list' || row.password || row.locks">
                <div class="pdm-task-actions">
                <button v-if="row.stockAlert" type="button" class="pdm-text-action" @click.stop="selectedStockAlertDay = row.stockAlert.day">展开明细</button>
                <button v-else-if="row.approval?.assignedKind" type="button" class="pdm-text-action" @click.stop="$emit('assigned', row.approval.id)">查看</button>
                <button v-else-if="row.notification" type="button" class="pdm-text-action" @click.stop="$emit('openNotification', row.notification)">{{ notificationActionLabel(row.notification) }}</button>
                <button v-else-if="row.approval?.kind === 'validationPlan'" type="button" class="pdm-text-action" @click.stop="$emit('openValidationPlan', row.approval.projectId, row.approval.qualityAcceptance)">查看</button>
                <button v-else-if="row.approval" type="button" class="pdm-text-action" @click.stop="$emit('open', row.approval.projectId, row.approval.releasePackageId!)">查看</button>
                <button v-else-if="row.material" type="button" class="pdm-text-action" @click.stop="$emit('openMaterialApprovals')">查看申请</button>
                <button v-else-if="row.program" type="button" class="pdm-text-action" @click.stop="$emit('openProgramTemplate', row.program.templateId)">查看模板</button>
                <button v-else-if="row.password" type="button" class="pdm-text-action" :disabled="pending" @click.stop="resetPassword(row.password)"><KeyRound :size="14" />重置密码</button>
                <button v-else-if="forceReleaseTargets(row.locks).length" type="button" class="pdm-text-action is-danger" :disabled="pending" @click.stop="openForceRelease(row.locks!)">{{ forceReleaseLabel(row.locks) }}</button>
                <button v-else-if="requestReleaseTargets(row.locks).length" type="button" class="pdm-text-action" :disabled="pending || requestReleaseSubmitting" @click.stop="requestRelease(row.locks!)">{{ requestReleaseLabel(row.locks) }}</button>
                <span v-else-if="row.locks?.some(lock => lock.releaseRequestedBy)">已申请</span>
                <span v-else-if="row.locks?.some(lock => lock.ownedByCurrentUser)" class="pdm-lock-own">关闭图档后自动结束编辑</span>
                <span v-else>—</span>
                <button v-if="onEmergencyRelease && row.locks?.some(lock => lock.canEmergencyRelease && lock.sessionId)" type="button" class="pdm-text-action is-danger" :disabled="pending" @click.stop="openForceRelease(row.locks!, true)">紧急接管</button>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
        </component>
      </div>
      <div v-else class="pdm-project-empty pdm-task-empty"><ClipboardCheck :size="42" /><h2>当前没有待办或消息</h2><p>新的审批、退回消息、编辑权限或密码重置任务会显示在这里。</p></div>

      <footer class="pdm-task-pagination">
        <span>共 {{ filteredRows.length }} 条</span>
        <label>每页<select v-model.number="pageSize"><option v-for="size in pageSizeOptions" :key="size" :value="size">{{ size }}</option></select>条</label>
        <button type="button" :disabled="currentPage <= 1" aria-label="上一页" @click="currentPage--">‹</button>
        <strong>{{ currentPage }} / {{ totalPages }}</strong>
        <button type="button" :disabled="currentPage >= totalPages" aria-label="下一页" @click="currentPage++">›</button>
      </footer>
    </section>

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
.pdm-task-center > .pdm-task-filters.pdm-tabs {
  --pdm-tabs-height: var(--pdm-tab-primary);
  align-self: stretch;
  flex-shrink: 0;
  width: 100%;
}
.pdm-task-toolbar--switchable { flex-wrap: wrap; }
.pdm-task-view-switch { margin-inline-start: auto; }
.pdm-task-board {
  min-width: 0;
  min-height: 0;
  flex: 1 1 auto;
  overflow: auto;
  display: grid;
  grid-template-columns: repeat(var(--pdm-task-group-count), minmax(min(180px, 100%), 1fr));
  align-items: stretch;
  gap: 8px;
  padding: 2px 2px 8px;
}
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
  font-size: 11px;
}
.pdm-task-card-table .opl-board-card {
  --pdm-board-card-display: grid;
  box-sizing: border-box;
  min-height: 148px;
  grid-template-columns: minmax(0,1fr) auto;
  grid-template-rows: auto auto 1fr auto;
  gap: 5px 8px;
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
.pdm-task-card-table .opl-board-card .task-head,
.pdm-task-card-table .task-due { display:flex; align-items:center; gap:5px; }
.task-initiator { display:flex; align-items:center; gap:4px; color:var(--pdm-muted); font-size:var(--pdm-font-size-body); }
.task-head time { margin-left:auto; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.task-head .is-info { color:var(--pdm-link, #2563eb); background:color-mix(in srgb,currentColor 10%,transparent); }
.task-head .is-muted { color:var(--pdm-muted); background:var(--pdm-surface-muted); }
.pdm-task-card-table .opl-board-card .task-title strong { font-size:14px; font-weight:650; line-height:20px; }
.task-title strong,.task-detail { display:-webkit-box; -webkit-box-orient:vertical; -webkit-line-clamp:2; overflow:hidden; }
.task-project,.task-reference span { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.task-project,.task-due { color:var(--pdm-text); font-size:var(--pdm-font-size-body); }
.task-detail,.task-reference button { color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.pdm-task-card-table .opl-board-card .task-reference { grid-area:4 / 1; align-self:center; }
.task-reference .task-copy { display:flex; align-items:center; gap:4px; max-width:100%; min-width:0; padding:0; border:0; background:transparent; cursor:pointer; }
.task-reference svg { flex:none; }
.pdm-task-card-table .opl-board-card .task-open { grid-area:4 / 2; justify-self:end; }
.pdm-task-card-table .task-open button { color:var(--pdm-theme-accent); font-weight:600; padding:0; }
.pdm-task-card-table .opl-board-card .pdm-task-actions { justify-content:flex-end; }
@layer pdm-business {
  :global(:root body .pdm-task-board table.pdm-task-card-table .opl-board-card td) { text-align:left !important; }
}
@layer pdm-button-sizing {
  :global(:root body .pdm-task-board .opl-board-card) {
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
