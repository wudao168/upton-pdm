import type { MyApprovalTask, ProjectPlan, UserNotification } from './types'

export interface PlanTodoItem {
  auxiliaryId?: string | null
  projectId: string
  projectCode: string
  taskId: string
}

export interface PlanTodoGroup {
  auxiliaryName?: string | null
  rootCode?: string | null
  stage?: string | null
  projectCode: string
  taskName: string
  dueDate: string
  daysLeft: number
  updatedAt: string
  items: PlanTodoItem[]
}

export function currentPlanTodo(plan: ProjectPlan | null | undefined, item: PlanTodoItem, username: string) {
  const owner = plan?.changeDraftSource ?? plan
  if (owner?.projectId !== item.projectId || (item.auxiliaryId && owner.id !== item.auxiliaryId) || owner.approvalStatus !== 'Approved'
    || ['Paused', 'Cancelled', 'Terminated'].includes(owner.currentStage)) return
  const task = owner.tasks.find(t => t.id === item.taskId && t.status !== 'Completed'
    && t.assignee?.toLowerCase() === username.toLowerCase())
  if (task) return { owner, task }
}

export function planTodoKey(group: PlanTodoGroup) {
  return 'plan-' + (group.items[0].auxiliaryId || group.items[0].projectId) + '-' + group.items[0].taskId
}

export function planTodoStatus({ daysLeft }: PlanTodoGroup) {
  if (daysLeft < 0) return { status: '逾期 ' + -daysLeft + ' 天', statusClass: 'is-alert' }
  if (daysLeft === 0) return { status: '今天到期', statusClass: 'is-remind is-due-today' }
  return { status: '还剩 ' + daysLeft + ' 天', statusClass: daysLeft <= 3 ? 'is-remind' : '' }
}

export function planTodoTaskName(group: PlanTodoGroup) {
  return [group.auxiliaryName, group.taskName].filter(Boolean).join(' · ')
}

export function planTodoTitle(group: PlanTodoGroup) {
  return [group.projectCode, planTodoTaskName(group)].filter(Boolean).join(' · ') + (group.items.length > 1 ? '（' + group.items.length + ' 项）' : '')
}

export function isPlanDeadlineReminder(item: Pick<UserNotification, 'category'> & { sourceKey?: string }) {
  return item.category === 'project-plan' && /(^project-plan:|:overdue:)/i.test(item.sourceKey ?? '')
}

export function assignedTaskForNotification(n: UserNotification, tasks: MyApprovalTask[]) {
  if (n.resolvedAt || !n.projectId) return
  const parts = (n.sourceKey ?? '').replaceAll('-', '').toLowerCase().split(':')
  const sameId = (id?: string) => !!id && parts.includes(id.replaceAll('-', '').toLowerCase())
  return tasks.find(t => t.assignedKind && t.projectId === n.projectId && (
    sameId(t.id) || (n.category === 'ExpenseApprovalPending' && t.assignedKind === 'expense' && sameId(t.releasePackageId))
    || (n.category === 'ProjectBonusPending' && t.assignedKind === 'bonus' && t.stepName?.endsWith(parts.includes('shipment') ? '（发货）' : '（终验收）'))
    || (t.assignedKind === 'material' && sameId(t.releasePackageId))
    || (t.kind === 'validationPlan' && sameId(t.validationPlanId))
  ))
}

export const releaseDrawingReworkCategory = 'ReleaseDrawingChangesRequested'
export const releaseDrawingResubmittedCategory = 'ReleaseDrawingResubmitted'
export function releaseDrawingReworkDocumentId(notification: UserNotification) {
  if (notification.category !== releaseDrawingReworkCategory && notification.category !== releaseDrawingResubmittedCategory) return undefined
  const id = notification.sourceKey.split(':')[1]
  return id?.match(/^([0-9a-f]{8})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{12})$/i)?.slice(1).join('-')
}

export const oplResponseCategory = 'OplResponsePending'
export function oplResponseIssueId(notification: UserNotification) {
  return notification.category === oplResponseCategory ? notification.sourceKey.split(':')[1] : undefined
}

export function isProjectTodo(notification: UserNotification) {
  return notification.category === 'ProjectTodo' || notification.category === oplResponseCategory
}

/** 工时催填由工时管理入口提醒；更正通知等普通业务消息仍保留。 */
export function isTaskCenterNotification(notification: Pick<UserNotification, 'category'> & { sourceKey?: string }) {
  return notification.category !== 'work-hours' && !isPlanDeadlineReminder(notification)
}

/** 发布审批通知与当前待办共用一行，退回等结果通知仍独立保留。 */
export function releaseApprovalTaskForNotification(notification: UserNotification, tasks: MyApprovalTask[]) {
  const resubmitted = notification.category === releaseDrawingResubmittedCategory
  if (!(resubmitted || notification.category === 'ReleaseApprovalPending') || !notification.releasePackageId
    || notification.resolvedAt || notification.isSenderReceipt) return undefined
  const taskId = resubmitted ? notification.sourceKey.split(':')[4] : undefined
  return tasks.find(task => task.kind !== 'validationPlan' && task.releasePackageId === notification.releasePackageId
    && task.projectId === notification.projectId && (!resubmitted || task.id.replaceAll('-', '').toLowerCase() === taskId))
}
