interface BudgetPermissionPresentation {
  name: string
  description: string
}

// The permission codes and their authorization rules are defined by the server.
const budgetPresentation = new Map<string, BudgetPermissionPresentation>([
  ['project.tab.budget.view', {
    name: '查看预算页签',
    description: '打开预算页签。金额、工时及结算明细按各自的数据权限显示。',
  }],
  ['project.budget.view', {
    name: '查看项目预算汇总',
    description: '查看预算汇总。初始预算、执行预算、预计金额、实际金额和剩余金额按各自的数据权限显示。',
  }],
  ['project.budget.original.view', {
    name: '查看初始预算与初始工时费用',
    description: '查看立项申请时填写的原始金额。初始工时费用按金额显示，单位为元。',
  }],
  ['project.budget.summary.material.budget.edit', {
    name: '编辑物料执行预算',
    description: '调整项目执行期间使用的物料预算金额。',
  }],
  ['project.budget.summary.material.actual.edit', {
    name: '编辑物料实际金额',
    description: '登记物料实际发生的费用。',
  }],
  ['project.budget.summary.labor.budget.edit', {
    name: '编辑执行工时预算',
    description: '调整项目执行期间使用的人工费用预算，单位为元。',
  }],
  ['project.budget.summary.labor.actual.edit', {
    name: '编辑实际工时费用',
    description: '登记已发生工时对应的人工费用，单位为元。',
  }],
  ['project.budget.edit', {
    name: '维护执行预算及汇总明细',
    description: '调整执行预算、费用归属和采购订单分类。汇总中的剩余金额和剩余工时费用由系统按执行预算减去实际金额计算。',
  }],
  ['project.budget.execution.edit', {
    name: '执行预算维护（前置权限）',
    description: '授权维护执行预算汇总、物料执行预算或执行工时预算时，系统会补选此项。',
  }],
  ['project.budget.actual.edit', {
    name: '维护实际金额与实际工时',
    description: '登记实际发生的费用和工时，须有对应项目的实际数据维护权限。',
  }],
  ['project.budget.assessment.edit', {
    name: '维护预计金额与预计工时',
    description: '填写设计评估明细。物料按数量和单价计算预计金额，人工按预计工时和工时单价计费。',
  }],
  ['project.budget.settlement.view', {
    name: '查看结算明细与结算金额',
    description: '查看委托工作明细及其按数量和单价汇总的结算金额。结算金额用于计算项目奖金。',
  }],
  ['project.budget.settlement.edit', {
    name: '维护委托工作结算明细',
    description: '录入委托工作内容、数量和单价，由系统汇总结算金额。',
  }],
  ['financial.budget.read', {
    name: '查看执行预算与设计评估',
    description: '查看执行预算、执行工时预算，以及设计评估的预计金额和预计工时。',
  }],
  ['financial.actual.read', {
    name: '查看实际金额与实际工时数据',
    description: '查看实际金额和实际工时数据。预算汇总中的剩余金额和剩余工时费用为计算结果，单位为元。',
  }],
  ['financial.department.read', {
    name: '查看所属部门预算与实际明细',
    description: '按费用归属部门查看本人所属部门的预算、评估和实际明细。',
  }],
  ['financial.budget.maintain', {
    name: '设计评估维护（前置权限）',
    description: '授予「维护预计金额与预计工时」时，系统会自动补选此项。',
  }],
  ['financial.actual.maintain', {
    name: '实际金额与实际工时维护（前置权限）',
    description: '配合「维护实际金额与实际工时」，按授权范围维护实际数据。',
  }],
  ['financial.labor-rates.manage', {
    name: '维护工时评估单价',
    description: '设置设计评估中用于将预计工时折算为预计人工费用的单价。',
  }],
])

export function presentBudgetPermission<T extends { code: string; name: string; description?: string | null }>(
  definition: T,
): T & { catalogName?: string } {
  const presentation = budgetPresentation.get(definition.code)
  return presentation ? { ...definition, ...presentation, catalogName: definition.name } : definition
}
