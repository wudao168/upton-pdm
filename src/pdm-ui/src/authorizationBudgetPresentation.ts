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
    description: '可读取获准项目的预算汇总。执行预算、实际成本、初始预算与立项结算分别授权，其他工作台也会使用汇总数据。',
  }],
  ['project.budget.original.view', {
    name: '查看初始预算与初始工时费用',
    description: '按授权范围查看原立项金额、追加明细及最新立项预算。初始工时费用按金额显示，单位为元。',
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
    name: '允许调整执行预算（前置）',
    description: '用于编辑物料预算、人工预算和预算汇总。只勾选此项不能直接修改金额。',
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
    name: '查看立项结算明细及奖金估算',
    description: '查看批准立项中的工作内容、数量、单价、合计和按比例估算的奖金。历史项目可有旧记录，预算页只读。',
  }],
  ['financial.budget.read', {
    name: '查看项目执行预算和设计评估数据',
    description: '可查看所授权项目的执行预算、预计金额及工时。与所属部门查看同时授予时，范围按较宽的授权生效。',
  }],
  ['financial.actual.read', {
    name: '查看项目实际金额与工时明细',
    description: '可读取获授权项目的实际成本及工时，可能涉及采购金额。与部门查看同时授予时按较宽范围生效。剩余工时费用按执行预算减实际费用计算。',
  }],
  ['financial.department.read', {
    name: '按费用归属部门读取预算与实际数据',
    description: '按人员所属部门匹配费用行。它是附加读取权，若同时有项目整体读取权，整体范围仍然有效。',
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
    name: '维护共用的预算评估工时单价',
    description: '维护用于折算预计人工费用的工时单价。多个项目共用同一份单价设置，调整会影响其他项目的评估。',
  }],
])

export function presentBudgetPermission<T extends { code: string; name: string; description?: string | null }>(
  definition: T,
): T & { catalogName?: string } {
  const presentation = budgetPresentation.get(definition.code)
  return presentation ? { ...definition, ...presentation, catalogName: definition.name } : definition
}
