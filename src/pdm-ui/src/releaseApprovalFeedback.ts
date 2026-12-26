import type { MyApprovalTask } from './types'

export function releaseTaskStage(task: MyApprovalTask) {
  if (task.kind === 'validationPlan' || (task.assignedKind && task.assignedKind !== 'release')
    || !(task.releasePackageId || task.electricalDrawingApproval || task.assignedKind === 'release')) return ''
  const stage = task.stepName?.trim()
  return stage && !stage.includes('名称待补充') ? stage : ''
}

// Only acknowledge the signed node. A successful decision can still leave other signatures outstanding.
export function releaseDecisionMessage(task: MyApprovalTask, decision: 'Approved' | 'Rejected') {
  const stage = releaseTaskStage(task)
  if (!stage) return undefined
  return decision === 'Approved' ? '您已完成' + stage + '。' : '您已在「' + stage + '」退回。'
}
