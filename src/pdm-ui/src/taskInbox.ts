import { isStockAlert, type StockAlertGroup } from './stockAlertNotifications'
import { assignedTaskForNotification, isProjectTodo, isTaskCenterNotification, oplResponseCategory,
  releaseApprovalTaskForNotification, releaseDrawingResubmittedCategory, releaseDrawingReworkCategory } from './taskNotifications'
import type { MaterialSyncTask, MaterialCodeApplication, MyApprovalTask, ProgramTemplateTask, UserNotification } from './types'

export type TaskViewMode = 'type' | 'list'
export type TaskGroup = 'todo' | 'approval' | 'material' | 'lock' | 'notification' | 'program' | 'rework' | 'handoff' | 'exception' | 'management'

interface InboxSources {
  tasks: MyApprovalTask[]
  notifications?: UserNotification[]
  stockAlertGroups?: StockAlertGroup[] | null
  syncTasks?: MaterialSyncTask[]
  materialCodeTasks: MaterialCodeApplication[]
  programTemplateTasks?: ProgramTemplateTask[]
}

export function notificationGroup(n: UserNotification): TaskGroup {
  if (n.isSenderReceipt || n.resolvedAt) return 'notification'
  if (n.workKind) return n.workKind === 'lock' ? 'handoff' : n.workKind
  if (n.category === 'ReleaseManagementRisk') return 'exception'
  if (isProjectTodo(n) || n.category === 'ProjectStaffingPending') return 'todo'
  if (n.category === 'ReleaseApprovalPending' && n.readAt) return 'notification'
  if (['ProjectBonusPending', 'ExpenseApprovalPending', 'ReleaseApprovalPending', releaseDrawingResubmittedCategory,
    'DrawingReviewAssigned', 'DrawingReviewSupervisorApproval', 'DrawingReviewResubmitted'].includes(n.category)) return 'approval'
  if (['ReleaseApprovalRejected', 'DrawingReviewChangesRequested', releaseDrawingReworkCategory,
    'MaterialMasterRejected', 'MaterialCodeApplicationRejected'].includes(n.category)) return 'rework'
  return 'notification'
}

export function isPendingBusinessNotification(notification?: UserNotification) {
  return !!notification && notificationGroup(notification) !== 'notification'
}

export function isManualTodo(n?: UserNotification): n is UserNotification {
  return !!n && !n.resolvedAt && !n.isSenderReceipt && n.category === 'ProjectTodo'
    && /^(project-todo|project-short-term-goal|calendar-todo):/.test(n.sourceKey)
}

export function groupWork(items: UserNotification[]) {
  const groups = new Map<string, UserNotification[]>()
  for (const n of items) {
    const key = !isPendingBusinessNotification(n) ? n.id
      : n.category === oplResponseCategory && n.projectId ? ['opl', n.projectId, n.dueDate].join(':')
      : n.category === releaseDrawingReworkCategory && n.releasePackageId ? 'drawing:' + n.releasePackageId
      : n.id
    const group = groups.get(key)
    if (group) group.push(n)
    else groups.set(key, [n])
  }
  return [...groups.values()].map(members => {
    const first = members[0]
    if (members.length === 1) return first
    const label = first.category === oplResponseCategory ? 'OPL 待回填' : '图纸待整改'
    return { ...first, members, title: label + ' · ' + members.length + ' 项', content: first.title + ' 等，点击逐项查看' }
  })
}

export function isPendingInboxNotification(notification: UserNotification) {
  return !notification.readAt || isPendingBusinessNotification(notification)
}

export function projectTaskInbox({ tasks, notifications = [], stockAlertGroups, materialCodeTasks, syncTasks = [], programTemplateTasks = [] }: InboxSources) {
  // 同一签批节点可能同时来自审批队列、业务列表和提醒。
  tasks = Array.from(new Map(tasks.map(t => [t.id, t])).values())
  const visibleNotifications = Array.from(new Map(notifications.map(n => [n.id, n])).values()).filter(n => isTaskCenterNotification(n)
    && (!stockAlertGroups || !isStockAlert(n)) && !assignedTaskForNotification(n, tasks))
  const notificationRows: Array<{ kind: ReturnType<typeof notificationGroup>; notification: UserNotification }> = []
  const linkedApprovals: Array<{ task: MyApprovalTask; notification: UserNotification }> = []
  const failures = syncTasks.filter(t => t.status === 'NeedsReview' || (t.status === 'Failed' && !t.nextAttemptAt))
  if (failures.length) notificationRows.push({ kind: 'exception', notification: {
    id: 'material-sync-blocked', category: 'MaterialSyncBlocked', sourceKey: 'material-sync-blocked', recipient: '',
    workKind: 'exception', title: '料品同步待处理 · ' + failures.length + ' 项', createdAt: failures[0].updatedAt,
    content: failures.slice(0, 3).map(t => t.materialCode || t.materialName || '待核对').join('、') + ' · 请核对同步结果',
  } })
  for (const notification of groupWork(visibleNotifications)) {
    const kind = notificationGroup(notification)
    const task = releaseApprovalTaskForNotification(notification, tasks)
    if (task) linkedApprovals.push({ task, notification })
    if (kind === 'todo' || !task) notificationRows.push({ kind, notification })
  }
  const assignedMaterials = new Set(tasks.filter(task => task.assignedKind === 'material').map(task => task.releasePackageId))
  const bomHeaders = new Map<string, MaterialCodeApplication[]>()
  const individualMaterials: MaterialCodeApplication[] = []
  for (const material of new Map(materialCodeTasks.map(item => [item.id, item])).values()) {
    if (assignedMaterials.has(material.id)) continue
    if (material.applicationType === 'BomHeader') {
      const key = material.projectId + ':' + (material.canDecide !== false)
      const group = bomHeaders.get(key)
      if (group) group.push(material)
      else bomHeaders.set(key, [material])
    } else individualMaterials.push(material)
  }
  const assignedPrograms = new Set(tasks.filter(task => task.assignedKind === 'program').map(task => task.id))
  return {
    tasks: tasks.filter(t => t.canDecide !== false), substitutes: tasks.filter(t => t.canDecide === false), visibleNotifications, notificationRows, linkedApprovals, stockAlertGroups: stockAlertGroups ?? [],
    bomHeaderGroups: [...bomHeaders.values()], individualMaterials,
    programTasks: programTemplateTasks.filter(task => !assignedPrograms.has(task.id)),
  }
}

export type TaskInbox = ReturnType<typeof projectTaskInbox>

export const taskTabs = { all: '全部待办', approval: '待审批', action: '待处理', plan: '计划任务' } as const
export type TaskTab = keyof typeof taskTabs
export const isMaterialWatch = (n?: UserNotification) => n?.category === 'BomUnreleased' || n?.category === 'BomUnreleasedTodo'
export type TaskSection = 'unreleased' | Exclude<TaskTab, 'all'> | 'notification' | 'lock' | 'substitute'

export function taskSection(kind: TaskGroup | 'password', plan = false, substitute = false): TaskSection {
  if (substitute) return 'substitute'
  if (plan) return 'plan'
  if (kind === 'lock' || kind === 'notification') return kind
  return kind === 'approval' || kind === 'material' || kind === 'program' ? 'approval' : 'action'
}

export function inboxCounts(inbox: TaskInbox, passwordCount: number, plan: number) {
  let approval = inbox.tasks.length + inbox.programTasks.length
    + inbox.bomHeaderGroups.filter(group => group[0].canDecide !== false).length
    + inbox.individualMaterials.filter(m => m.canDecide !== false).length
  let action = passwordCount
  for (const row of inbox.notificationRows) {
    const section = taskSection(row.kind)
    if (section === 'approval') approval++
    if (section === 'action') action++
  }
  return { all: approval + action + plan, approval, action, plan }
}
