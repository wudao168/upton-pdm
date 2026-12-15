import { describe, expect, it } from 'vitest'
import { canViewNavigation, canViewProductionTab, designToolsPermission, systemManagementTabs } from '../src/navigationAccess'
import { permissionNavigationLocation } from '../src/authorizationNavigation'

const can = (...permissions: string[]) => (permission: string) => permissions.includes(permission)
describe('导航查看权限', () => {
  it('装配场地按独立查看权限开放，三个权限项均归入生产下的装配场地', () => {
    expect(canViewNavigation('workshop-layout', can('workshop.view'))).toBe(true)
    expect(canViewNavigation('production-drawings', can('workshop.view'))).toBe(false)
    expect(canViewNavigation('workshop-layout', can('production.capacity.view', 'project.view', 'workshop.assign', 'workshop.manage'))).toBe(false)
    for (const code of ['workshop.view', 'workshop.assign', 'workshop.manage']) {
      expect(permissionNavigationLocation({ code, module: '装配场地' })).toMatchObject({
        entryKey: 'workshop-layout', groupLabel: '生产', path: '装配场地',
      })
    }
  })
  it('设计工具用一项授权控制入口，权限中心直接按设计工具展示', () => {
    expect(canViewNavigation('design-tools', can(designToolsPermission))).toBe(true)
    expect(canViewNavigation('design-tools', can('design-tools.cycle-time.use', 'design-tools.gage.use'))).toBe(false)
    expect(permissionNavigationLocation({ code: designToolsPermission, module: '设计工具' }))
      .toMatchObject({ entryKey: 'design-tools', sectionLabel: '', path: '设计工具' })
  })
  it('未授权的业务模块隐藏，本人待办和本人工时沿用登录权限', () => {
    for (const key of ['project-center', 'project-workbench', 'project-calendar', 'projects', 'materials', 'standard-library', 'program-templates', 'production-drawings', 'admin'] as const)
      expect(canViewNavigation(key, can()), key).toBe(false)
    expect(canViewNavigation('tasks', can())).toBe(true)
    expect(canViewNavigation('work-hours', can())).toBe(true)
  })
  it('只读权限可进入相应模块，不要求编辑权限', () => {
    expect(canViewNavigation('materials', can('material.view'))).toBe(true)
    expect(canViewNavigation('program-templates', can('program-template.view'))).toBe(true)
    expect(canViewNavigation('standard-library', can('standard-library.view'))).toBe(true)
    expect(canViewNavigation('projects', can('project.view'))).toBe(true)
    expect(canViewNavigation('admin', can('system.role.view'))).toBe(true)
    expect(systemManagementTabs(can('system.role.view'))).toEqual(['users', 'system-info'])
    expect(systemManagementTabs(can('system.login-policy.manage'))).toEqual(['login-security', 'system-info'])
    expect(systemManagementTabs(can('system.client-logs.view'))).toEqual(['client-logs', 'system-info'])
    expect(systemManagementTabs(can('project.view'))).toEqual([])
  })
  it('新版项目中心配置至少有一个可查看页签才显示入口', () => {
    expect(canViewNavigation('project-center', can('project.view', 'system.project-center-permissions.v1'))).toBe(false)
    expect(canViewNavigation('project-center', can('project.view', 'system.project-center-permissions.v1', 'project.tab.records.view'))).toBe(true)
    expect(canViewNavigation('project-center', can('project.view'))).toBe(true)
  })
  it('只有生产状态查看权限开放三个追溯页签', () => {
    const statusOnly = can('production.status.view')
    expect(canViewNavigation('production-drawings', statusOnly)).toBe(true)
    for (const tab of ['tracking', 'external', 'schedule']) {
      expect(canViewProductionTab(tab, statusOnly), tab).toBe(true)
      expect(canViewProductionTab(tab, can('project.content.view', 'production.assign', 'production.schedule', 'production.execute')), tab).toBe(false)
    }
    for (const tab of ['capacity', 'execution', 'drawings', 'suppliers'])
      expect(canViewProductionTab(tab, statusOnly), tab).toBe(false)
  })
  it('供应商只读角色只显示供应商页签', () => {
    expect(canViewNavigation('production-drawings', can('production.supplier.view'))).toBe(true)
    expect(canViewProductionTab('suppliers', can('production.supplier.view'))).toBe(true)
    for (const tab of ['tracking', 'external', 'schedule', 'capacity', 'execution', 'drawings'])
      expect(canViewProductionTab(tab, can('production.supplier.view')), tab).toBe(false)
  })
  it('操作角色不会得到未授权的产能及图纸查看入口', () => {
    expect(canViewProductionTab('execution', can('production.execute'))).toBe(true)
    expect(canViewProductionTab('capacity', can('production.execute'))).toBe(false)
    expect(canViewProductionTab('drawings', can('production.execute'))).toBe(false)
    expect(canViewProductionTab('capacity', can('project.content.view'))).toBe(false)
    expect(canViewProductionTab('capacity', can('production.capacity.view'))).toBe(true)
    expect(canViewProductionTab('capacity', can('production.capacity.manage'))).toBe(true)
  })
})
