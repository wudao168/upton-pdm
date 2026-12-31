import { isMaterialWatch, taskSection, type TaskGroup } from './taskInbox'
import type { EditLockSummary, MaterialCodeApplication, MyApprovalTask, PasswordResetTask, ProgramTemplateTask, UserNotification } from './types'
import { planTodoTaskName, type PlanTodoGroup } from './taskNotifications'
import type { StockAlertGroup } from './stockAlertNotifications'

export type TaskCenterRow = {
  key: string
  kind: TaskGroup | 'password'
  bundle?: TaskCenterRow[]
  status: string
  statusClass: string
  title: string
  content: string
  createdAt: string
  notification?: UserNotification
  stockAlert?: StockAlertGroup
  planTodo?: PlanTodoGroup
  approval?: MyApprovalTask
  material?: MaterialCodeApplication
  program?: ProgramTemplateTask
  locks?: EditLockSummary[]
  password?: PasswordResetTask
}

const summaryThreshold = 6
export const sectionOf = (r: TaskCenterRow) => isMaterialWatch(r.notification) ? 'unreleased' : taskSection(r.kind, !!r.planTodo,
  r.approval?.canDecide === false || r.material?.canDecide === false)
const deadline = (r: TaskCenterRow) => r.planTodo?.dueDate || r.notification?.dueDate?.slice(0, 10) || ''
function priority(r: TaskCenterRow) {
  return r.kind === 'exception' || r.kind === 'rework' ? 0 : deadline(r) ? 1 : 2
}
function compare(a: TaskCenterRow, b: TaskCenterRow) {
  return priority(a) - priority(b) || deadline(a).localeCompare(deadline(b))
    || Date.parse(a.createdAt) - Date.parse(b.createdAt) || a.key.localeCompare(b.key)
}

function collect(rows: TaskCenterRow[], by: (row: TaskCenterRow) => string) {
  const groups = new Map<string, TaskCenterRow[]>()
  for (const row of rows) {
    const id = by(row)
    if (!groups.has(id)) groups.set(id, [])
    groups.get(id)!.push(row)
  }
  return groups
}

function bundle(key: string, title: string, rows: TaskCenterRow[]): TaskCenterRow {
  if (rows.length === 1) return rows[0]
  const first = rows[0]
  const overdue = rows.filter(r => r.planTodo && r.planTodo.daysLeft < 0).length
  return { ...first, key, bundle: rows, title,
    status: overdue ? '逾期 ' + overdue + ' 组' : first.status,
    content: first.planTodo ? planTodoTaskName(first.planTodo) + ' · ' + first.planTodo.projectCode
      : first.notification?.content || first.title }
}

// 保留服务端已经核验的项目边界，不从子项目号推测上级。
function planCards(rows: TaskCenterRow[]) {
  if (rows.length <= summaryThreshold) return rows
  const projects = collect(rows, r => r.planTodo!.rootCode || r.planTodo!.projectCode)
  if (projects.size > 1) return Array.from(projects, ([code, items]) => bundle('root:' + code, code, items))
  const root = projects.keys().next().value
  const stages = collect(rows, r => r.planTodo!.stage || '其他阶段')
  if (stages.size > 1) return Array.from(stages, ([stage, items]) =>
    bundle('stage:' + root + ':' + stage, root + ' · ' + stage, items))
  return Array.from(collect(rows, r => r.planTodo!.taskName), ([name, items]) =>
    bundle('task:' + root + ':' + name, root + ' · ' + name, items))
}

function materialNode(r: TaskCenterRow) {
  return r.material?.approvalWorkflow?.nodes.find(n => n.decision == null)?.name || r.approval?.stepName
}

function materialKey(r: TaskCenterRow) {
  return JSON.stringify([r.material?.projectId || r.approval?.projectId, materialNode(r) || '料号审批'])
}

const actionLabels = new Map([
  ['ReleaseDeliveryResult', '发布资料归档异常'],
  ['ReleasePreviewResult', '图纸转换异常'],
  ['ReleaseManagementRisk', '发布风险'],
  ['ReleaseBlocked', '发布后续异常'],
  ['EditLockRequested', '编辑权限申请'],
  ['EditLockEscalated', '编辑申请升级'],
  ['EditLockOverdue', '编辑超期'],
  ['EditLockHandoff', '图档交接'],
])

// 先为每个有内容的分类保留一项，再按时限和等待时间交错排入剩余卡片。
export function boardCards(rows: TaskCenterRow[]) {
  const plans: TaskCenterRow[] = [], materials: TaskCenterRow[] = [], cards: TaskCenterRow[] = []
  const actions: TaskCenterRow[] = []
  for (const row of rows) {
    if (row.planTodo) plans.push(row)
    else if (row.material || row.approval?.assignedKind === 'material') materials.push(row)
    else if ((row.kind === 'exception' || row.kind === 'handoff') && row.notification && actionLabels.has(row.notification.category))
      actions.push(row)
    else cards.push(row)
  }
  if (actions.length <= summaryThreshold) cards.push(...actions)
  else for (const [category, items] of collect(actions.sort(compare), r => r.notification!.category)) {
    cards.push(bundle('action:' + category, actionLabels.get(category)!, items))
  }
  cards.push(...planCards(plans.sort(compare)))
  if (materials.length <= summaryThreshold) cards.push(...materials)
  else for (const [key, items] of collect(materials.sort(compare), materialKey)) {
    const first = items[0]
    const code = first.material?.projectCode || first.approval?.projectCode
    const node = materialNode(first)
    cards.push(bundle('material:' + key, [code, '料号审批', node].filter(Boolean).join(' · '), items))
  }
  cards.sort(compare)
  const heads = (['approval', 'action', 'plan'] as const).flatMap(kind => {
    const first = cards.find(r => sectionOf(r) === kind)
    return first ? [first] : []
  })
  return [...heads, ...cards.filter(r => !heads.includes(r))]
}

export function matchesWork(row: TaskCenterRow, q: string) {
  return !q || [row.title, row.content, row.planTodo?.rootCode, row.planTodo?.stage,
    row.approval?.projectCode, row.approval?.initiatorName, row.material?.specification, row.material?.requestedMaterialCode]
    .some(value => value?.toLowerCase().includes(q))
    || row.planTodo?.items.some(item => item.projectCode.toLowerCase().includes(q))
    || row.notification?.members?.some(item => (item.title + ' ' + item.content).toLowerCase().includes(q))
}
