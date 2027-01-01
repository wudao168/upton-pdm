import { processInspectionPermissions } from './authorizationNavigation'
import { bomMasterApplyPermission } from './authorizationRelations'

interface PermissionForDisplay {
  code: string
  module: string
  action?: string | null
  isReadOnly?: boolean
}

interface PermissionLocation {
  sectionKey: string
  sectionLabel: string
  path: string
  entryOrder: number
  sectionOrder: number
}

// Group display by business function. Patterns ending in a period match a permission family.
const businessGroups: readonly [label: string, codes: readonly string[]][] = [
  ['项目预算', ['project.budget.', 'financial.budget.', 'financial.actual.', 'financial.department.', 'financial.labor-rates.']],
  ['预算评估', ['project.budget.assessment.']],
  ['费用申请', ['project.expense.']],
  ['项目奖金', ['project.bonus.', 'project.budget.bonus-rate.']],
  ['目录默认权限', ['folder.']],
  ['项目文件夹', ['project.file.create', 'project.file.edit', 'project.file.move', 'project.file.delete']],
  ['项目文件', ['project.file.']],
  ['样件需求计划', ['project.file.sample-demand.']],
  ['客户需求变更单', ['project.file.customer-change.']],
  ['预验收单', ['project.file.pre-acceptance.']],
  ['终验收单', ['project.file.final-acceptance.']],
  ['项目基本信息', ['project.contact.edit', 'project.child.create', 'project.customer-factory.select']],
  ['客户工厂档案', ['project.customer-factory.manage']],
  ['项目群绑定', ['project.dingtalk.binding.manage']],
  ['项目铭牌', ['project.nameplate.', 'nameplate.template.']],
  ['项目记录', ['project.record.']],
  ['项目计划', ['project.plan.']],
  ['计划基线与变更', ['project.plan.baseline', 'project.plan.change', 'project.plan.change-complete', 'project.plan.change-abandon']],
  ['系统计划模板', ['project.plan-template.']],
  ['验证计划', ['validation-plan.']],
  ['验证检查项库', ['validation-catalog.']],
  ['质量检验资料', ['quality.incoming.', 'quality.assembly.', 'quality.inspection.']],
  ['过程检验', processInspectionPermissions],
  ['项目验收资料', ['quality.pre-acceptance.', 'quality.final-acceptance.']],
  ['图档与版本', ['document.']],
  ['图档编辑权限', ['document.checkout', 'document.lock.']],
  ['图档回收站', ['document.recycle']],
  ['标准件／非标件BOM', ['bom.mechanical.']],
  ['电气件BOM', ['bom.electrical.']],
  ['BOM公共维护', ['bom.edit', bomMasterApplyPermission, 'bom.entry-options.']],
  ['发布包', ['release.create', 'release.edit', 'release.delete', 'release.submit', 'release.withdraw', 'release.view', 'release.node.approve']],
  ['BOM发布', ['release.mechanical', 'release.electrical', 'release.finalize', 'release.outside.create']],
  ['电气 BOM 待办审批', ['release.electrical.approve.']],
  ['电气件 BOM 发布', ['release.electrical.']],
  ['业务审批', ['approval.']],
  ['场地操作', ['workshop.assign', 'workshop.manage']],
  ['生产状态与流程', ['production.status.', 'production.flow.', 'production.tracking.manage', 'production.package.cancel']],
  ['供应链看板', ['production.supply.']],
  ['自制与外协分配', ['production.assign']],
  ['自制排产', ['production.schedule']],
  ['生产资源工时', ['production.capacity.manage']],
  ['生产图纸资料', ['production.drawing.']],
  ['加工进度', ['production.execute']],
  ['生产质检', ['production.inspect']],
  ['项目领料', ['production.issue']],
  ['生产执行 App', ['production.mobile.']],
  ['包装标签', ['production.labels.', 'production.printers.']],
  ['备件资料', ['spare-parts.maintain', 'spare-parts.categories.', 'spare-parts.export']],
  ['备件价格与成本', ['spare-parts.price.', 'spare-parts.cost.', 'spare-parts.pricing.']],
  ['备件图纸', ['spare-parts.drawing.']],
  ['料品主档', ['material.manage']],
  ['料号申请', ['material.apply', 'material.application.', 'material.notify', 'material.code.approve']],
  ['关联物料', ['material-relation.']],
  ['料品验证关联', ['material.validation-links.']],
  ['料品套件', ['engineering-kit.']],
  ['常备物料', ['stock.purchase-cycle.view', 'stock.manage', 'stock.synchronize']],
  ['常备物料设置', ['stock.settings.']],
  ['库存提醒', ['stock.low-inventory.']],
  ['采购报表', ['purchase-analysis.export', 'purchase-analysis.cost.']],
  ['采购数据采集', ['purchase-analysis.synchronize', 'purchase-analysis.settings.']],
  ['公司问题汇总规则', ['quality.review.settings.']],
  ['公司问题管理', ['quality.review.']],
  ['持续改善', ['quality.improvement.']],
  ['经验与落实', ['quality.experience.']],
  ['工时汇总与管理', ['work-hours.report.', 'work-hours.manage.']],
  ['工时填报名单', ['work-hours.roster.']],
  ['工时填报设置', ['work-hours.settings.']],
  ['客户同步', ['settings.customer.']],
  ['组织架构', ['settings.organization.']],
  ['平台与公司管理', ['system.platform.']],
  ['目录模板与权限', ['settings.folder.']],
  ['编号与存储规则', ['settings.storage.']],
  ['项目岗位目录', ['system.project-permission.']],
  ['人员账号', ['system.user.']],
  ['生产扫码岗位', ['production.scan.']],
  ['制造跟踪设置', ['production.tracking.settings']],
  ['登录安全策略', ['system.login-policy.']],
  ['AI对话与模型', ['ai.chat.', 'ai.cloud.']],
  ['AI业务查询', ['ai.business.']],
  ['AI联网搜索', ['ai.web.']],
]

const pageAccessCodes = new Set([
  'reporting.project.view', 'project.view', 'project.quality.view', 'project.summary.view',
  'workshop.view',
  'production.tracking.view', 'production.supply.view', 'production.external.view', 'production.self.view', 'production.self.board.view',
  'production.capacity.view', 'production.execution.view', 'production.drawing.view', 'production.supplier.view',
  'spare-parts.view', 'standard-library.view', 'stock.view', 'program-template.view',
  'material.view', 'purchase-analysis.view', 'quality.review.view', 'audit.view', 'system.client-logs.view',
])

const nameplateOperations = ['project.nameplate.edit', 'project.nameplate.execution.edit', 'project.nameplate.hardware.edit', 'nameplate.template.manage']

const permissionBusinessGroups = (() => {
  const byCode = new Map<string, { label: string; order: number }>()
  const byPrefix: [string, { label: string; order: number }][] = []
  businessGroups.forEach(([label, codes], order) => {
    const group = { label, order }
    for (const code of codes) {
      if (code.endsWith('.')) byPrefix.push([code, group])
      else byCode.set(code, group)
    }
  })
  byPrefix.sort(([a], [b]) => b.length - a.length)
  return { byCode, byPrefix }
})()

function permissionBusinessGroup(permission: PermissionForDisplay) {
  if (/^project\.tab\.[^.]+\.view$/.test(permission.code) || pageAccessCodes.has(permission.code)) {
    return { label: '', order: -1 }
  }
  return permissionBusinessGroups.byCode.get(permission.code)
    ?? permissionBusinessGroups.byPrefix.find(([prefix]) => permission.code.startsWith(prefix))?.[1]
    ?? { label: permission.module || '其他权限', order: businessGroups.length }
}

function permissionOperationOrder({ code, action, isReadOnly }: PermissionForDisplay) {
  const nameplateOrder = nameplateOperations.indexOf(code)
  if (nameplateOrder >= 0) return nameplateOrder
  const operation = code.slice(code.lastIndexOf('.') + 1)
  if (operation === 'archive') return 4
  if (/^(download|export|print|reprint)$/.test(action ?? '') || /^(download|export|print|reprint)$/.test(operation)) return 1
  if (isReadOnly ?? (action === 'view')) return 0
  if (action === 'create' || /^(create|upload|import|register)$/.test(operation)) return 2
  if (action === 'delete' || /^(delete|recycle|void|obsolete|reset)$/.test(operation)) return 5
  if (/^(submit|approve|decide|review|publish|verify|execute|close|close-others|reopen|withdraw|complete|pay|assign|schedule|control|issue|inspect|dispatch|emergency-substitute|change|change-complete|change-abandon)$/.test(operation)) return 4
  return 3
}

const groupNameOrder = new Intl.Collator('zh-CN')

export function sortPermissionRows<T extends PermissionForDisplay, L extends PermissionLocation>(
  permissions: readonly T[],
  locate: (permission: T) => L,
) {
  return permissions.map(permission => ({
    ...permission,
    location: locate(permission),
    businessGroup: permissionBusinessGroup(permission),
    operationOrder: permissionOperationOrder(permission),
  })).sort((a, b) => a.location.entryOrder - b.location.entryOrder
    || a.location.sectionOrder - b.location.sectionOrder
    || (a.location.sectionKey === b.location.sectionKey ? 0 : groupNameOrder.compare(a.location.sectionKey, b.location.sectionKey))
    || a.businessGroup.order - b.businessGroup.order
    || groupNameOrder.compare(a.businessGroup.label, b.businessGroup.label)
    || a.operationOrder - b.operationOrder)
}

export function displayPermissionGroups<T extends { location: PermissionLocation; businessGroup: { label: string } }>(
  rows: readonly T[],
  category: string,
) {
  const groups: { key: string; label: string; rows: T[] }[] = []
  for (const row of rows) {
    const { sectionKey, path } = row.location
    const { label } = row.businessGroup
    const key = `${sectionKey}/${label}`
    const previous = groups[groups.length - 1]
    if (previous?.key === key) previous.rows.push(row)
    else groups.push({
      key,
      label: sectionKey === category ? label : label && label !== path ? `${path} · ${label}` : path,
      rows: [row],
    })
  }
  return groups
}
