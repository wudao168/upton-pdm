import { describe, expect, it } from 'vitest'
import { permissionNavigationLocation } from '../src/authorizationNavigation'
import { displayPermissionGroups, sortPermissionRows } from '../src/authorizationPermissionGroups'

const permission = (code: string, module: string, action = 'edit') => ({ code, module, action })

describe('permission groups in role management', () => {
  it('过程检验权限归入项目中心的质量页，其他质量闭环权限保持原位', () => {
    const rows = ['project.quality.inspection.templates', 'project.quality.assembly.self', 'project.quality.inspection.report']
      .map(code => permission(code, '质量资料'))
    const sorted = sortPermissionRows(rows, permissionNavigationLocation)
    expect(displayPermissionGroups(sorted, '').map(g => g.label)).toEqual(['项目中心 → 质量 · 过程检验'])
    expect(displayPermissionGroups(sorted, 'project-center/质量').map(g => g.label)).toEqual(['过程检验'])
    expect(permissionNavigationLocation(permission('project.quality.view', '质量资料')).path).toBe('项目中心 → 质量闭环')
  })

  it('外协跟单、供应商和追溯归入外协管理，共用接图权限归入发布跟踪', () => {
    for (const [code, module, label] of [
      ['production.supply.view', '供应链看板', '交期主表'],
      ['production.supply.follow', '供应链看板', '交期主表'],
      ['production.external.view', '外协追溯', '接图分配 → 外协批次'],
      ['production.supplier.view', '供应商库', '供应商库'],
    ] as const) {
      expect(permissionNavigationLocation({ code, module })).toMatchObject({ entryKey: 'production-external', path: '外协管理 → ' + label })
    }
    expect(permissionNavigationLocation({ code: 'production.assign', module: '生产跟踪' }).path).toBe('自制生产 → 接图分配')
  })

  it('两项报表权限归入统计下的独立项目报表入口', () => {
    for (const code of ['reporting.project.view', 'reporting.company.view']) {
      expect(permissionNavigationLocation({ code, module: '项目报表' })).toMatchObject({
        entryKey: 'project-reports', groupLabel: '统计', path: '项目报表',
      })
    }
  })

  it('全部模块为单层导航的入口权限保留标题，并区分具体业务组', () => {
    const rows = [
      permission('purchase-analysis.view', '采购分析', 'view'),
      permission('purchase-analysis.cost.view', '采购分析', 'view'),
      permission('purchase-analysis.synchronize', '采购分析'),
      permission('work-hours.view', '工时管理', 'view'),
    ]
    const sorted = sortPermissionRows(rows, permissionNavigationLocation)
    const groups = displayPermissionGroups(sorted, '')
    expect(groups.map(group => group.label)).toEqual(['工时管理', '采购分析', '采购分析 · 采购报表', '采购分析 · 采购数据采集'])
    const withinPurchase = displayPermissionGroups(sorted.filter(row => row.location.entryKey === 'purchase-analysis'), 'purchase-analysis')
    expect(withinPurchase.map(group => group.label)).toEqual(['', '采购报表', '采购数据采集'])
  })
  it('places the tab permission first and keeps the four budget functions separate', () => {
    const rows = [
      permission('project.expense.approve', '费用申请'),
      permission('project.budget.assessment.edit', '项目预算'),
      permission('project.budget.bonus-rate.edit', '项目预算'),
      permission('financial.budget.maintain', '财务数据范围'),
      permission('project.bonus.view', '项目奖金', 'view'),
      permission('project.tab.budget.view', '项目中心页签', 'view'),
      permission('project.expense.view', '费用申请', 'view'),
      permission('project.budget.view', '项目预算', 'view'),
    ]
    const groups = displayPermissionGroups(sortPermissionRows(rows, permissionNavigationLocation), 'project-center/预算')
    expect(groups.map(group => group.label)).toEqual(['', '项目预算', '预算评估', '费用申请', '项目奖金'])
    expect(groups[0]?.rows.map(row => row.code)).toEqual(['project.tab.budget.view'])
    expect(groups[1]?.rows.map(row => row.code)).toEqual(['project.budget.view', 'financial.budget.maintain'])
    expect(groups[3]?.rows.map(row => row.code)).toEqual(['project.expense.view', 'project.expense.approve'])
    expect(groups[4]?.rows.map(row => row.code)).toEqual(['project.bonus.view', 'project.budget.bonus-rate.edit'])
    expect(groups.flatMap(group => group.rows.map(row => row.code)).sort()).toEqual(rows.map(row => row.code).sort())
  })

  it('orders operations within their group and keeps file and form functions distinct', () => {
    const rows = [
      permission('project.file.recycle', '项目文件', 'delete'),
      permission('project.file.rename', '项目文件'),
      permission('project.file.sample-demand.view', '项目文件', 'view'),
      permission('project.file.upload', '项目文件', 'create'),
      permission('project.file.download', '项目文件', 'view'),
      permission('project.file.view', '项目文件', 'view'),
      permission('project.file.create', '项目文件', 'create'),
      permission('folder.view', '目录默认权限', 'view'),
      permission('project.tab.files.view', '项目中心页签', 'view'),
    ]
    const groups = displayPermissionGroups(sortPermissionRows(rows, permissionNavigationLocation), 'project-center/文件')
    expect(groups.map(group => group.label)).toEqual(['', '目录默认权限', '项目文件夹', '项目文件', '样件需求计划'])
    expect(groups[3]?.rows.map(row => row.code)).toEqual([
      'project.file.view', 'project.file.download', 'project.file.upload', 'project.file.rename', 'project.file.recycle',
    ])
  })

  it('preserves each page boundary when a search spans several pages', () => {
    const rows = [
      permission('production.assign', '生产跟踪', 'other'),
      permission('production.self.view', '自制追溯', 'view'),
      permission('production.tracking.view', '发布跟踪', 'view'),
      permission('production.schedule', '生产跟踪', 'other'),
      permission('production.status.view', '生产跟踪', 'view'),
    ]
    const sorted = sortPermissionRows(rows, permissionNavigationLocation)
    const groups = displayPermissionGroups(sorted, 'production-drawings')
    expect(groups.map(group => group.rows[0]?.code)).toEqual([
      'production.tracking.view', 'production.status.view', 'production.assign', 'production.self.view', 'production.schedule',
    ])
    expect(groups.map(group => group.label)).toEqual([
      '自制生产 → 接图分配', '自制生产 → 接图分配 · 生产状态与流程', '自制生产 → 接图分配 · 自制与外协分配', '自制生产 → 接图分配 → 自制批次', '自制生产 → 接图分配 → 自制批次 · 自制排产',
    ])
  })
})
