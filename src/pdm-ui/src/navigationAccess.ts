import { notificationRemindersManagePermission } from './notificationReminders'

export type NavigationKey = 'work-hours' | 'project-applications' | 'project-calendar' | 'project-center' | 'project-workbench' | 'project-reports' | 'projects' | 'workshop-layout' | 'production-drawings' | 'production-external' | 'spare-parts' | 'purchase-analysis' | 'design-tools' | 'quality-review' | 'ai-assistant' | 'materials' | 'standard-library' | 'stocked-materials' | 'standard-structure' | 'program-templates' | 'tasks' | 'admin'
type PermissionCheck = (permission: string) => boolean

const productionStatusTabs = new Set(['tracking', 'external', 'schedule'])
export const isProductionStatusTab = (tab: string) => productionStatusTabs.has(tab)

const productionOperations = ['production.assign', 'production.schedule', 'production.execute', 'production.inspect', 'production.issue', 'production.capacity.manage', 'production.drawing.manage', 'production.scan.manage']

export const userAccountPermissions = { deactivate: 'system.user.deactivate', delete: 'system.user.delete' } as const
export const workHoursSettingsPermission = 'work-hours.settings.manage'
export const designToolsPermission = 'design-tools.use'
export const productionSettingsLabel = '生产设置'

const systemTabs = {
  ai: ['ai.settings.manage'],
  u9: ['settings.customer.manage', 'settings.storage.manage', 'stock.settings.manage', 'settings.purchase-cost.manage'],
  users: ['settings.organization.manage', 'system.role.view', ...Object.values(userAccountPermissions)],
  settings: ['settings.storage.manage', 'settings.folder.manage'],
  approval: ['settings.storage.manage'],
  'notification-reminders': [notificationRemindersManagePermission],
  'work-hours': [workHoursSettingsPermission],
  'production-scan': ['production.scan.manage', 'production.tracking.settings'],
  audit: ['audit.view'],
  'client-logs': ['system.client-logs.view'],
  'login-security': ['system.login-policy.manage'],
}
export type SystemTab = keyof typeof systemTabs | 'system-info'

export function systemManagementTabs(can: PermissionCheck): SystemTab[] {
  const tabs = (Object.keys(systemTabs) as Array<keyof typeof systemTabs>).filter(tab => systemTabs[tab].some(can))
  return tabs.length ? [...tabs, 'system-info'] : tabs
}

export const productionTabs = {
  self: ['tracking', 'schedule', 'board', 'capacity', 'execution', 'drawings', 'quality'],
  external: ['tracking', 'supply', 'overview', 'external', 'monthly', 'quality', 'suppliers'],
}
export function visibleProductionTabs(area: keyof typeof productionTabs, can: PermissionCheck) {
  return productionTabs[area].filter(key => canViewProductionTab(key, can))
}
export function canViewProductionTab(tab: string, can: PermissionCheck) {
  const status = can('production.status.view')
  switch (tab) {
    case 'tracking': return status || can('production.tracking.view')
    case 'overview':
    case 'monthly':
    case 'supply': return can('production.supply.view')
    case 'quality': return can('production.inspect')
    case 'external': return status || can('production.external.view')
    case 'board': return can('production.self.board.view') && can('production.self.view')
    case 'schedule': return status || can('production.self.view')
    case 'capacity': return can('production.capacity.view') || can('production.capacity.manage')
    case 'drawings': return can('production.drawing.view') || can('production.drawing.manage')
    case 'execution': return can('production.execution.view') || can('production.mobile.use') || productionOperations.some(can)
    case 'suppliers':
      return can('production.supplier.view') || can('production.supplier.manage')
    default: return false
  }
}

export function canViewNavigation(key: NavigationKey | 'workspace', can: PermissionCheck) {
  switch (key) {
    case 'project-reports':
      return can('project.view') && can('reporting.project.view')
    case 'project-workbench': case 'project-calendar': case 'projects':
      return can('project.view')
    case 'project-center': case 'workspace':
      return can('project.view') && (!can('system.project-center-permissions.v1') ||
        can('project.summary.view') || ['overview', 'information', 'files', 'project-plan', 'opl', 'budget', 'validation-plan', 'documents', 'bom', 'release', 'procurement', 'records'].some(tab => can(`project.tab.${tab}.view`)))
    case 'project-applications':
      return can('project.application.submit') || can('project.application.approve') || can('project.application.presales.confirm')
        || can('project.application.presales.maintain') || can('project.application.product-category.manage')
    case 'standard-library': case 'standard-structure':
      return can('standard-library.view')
    case 'stocked-materials': return can('stock.view')
    case 'program-templates': return can('program-template.view')
    case 'materials': return can('material.view')
    case 'workshop-layout': return can('workshop.view')
    case 'production-drawings':
    case 'production-external':
      return visibleProductionTabs(key === 'production-external' ? 'external' : 'self', can).length > 0
    case 'spare-parts': return can('spare-parts.view')
    case 'purchase-analysis': return can('purchase-analysis.view')
    case 'design-tools': return can(designToolsPermission)
    case 'quality-review': return can('quality.review.view')
    case 'ai-assistant': return can('ai.chat.use')
    case 'admin': return systemManagementTabs(can).length > 0
    // Personal work-hour records and personal tasks are available to authenticated users.
    case 'work-hours': case 'tasks': return true
    default: return false
  }
}
