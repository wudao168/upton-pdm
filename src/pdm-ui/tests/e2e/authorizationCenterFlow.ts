import { expect, type Page, type TestInfo } from '@playwright/test'
import type { AuthorizationDirectory, AuthorizationSettings } from '../../src/authorization'
import type { PermissionDefinition } from '../../src/types'

/** 系统权限、消息提示和项目岗位均通过同一权限中心维护。 */
export async function exerciseAuthorizationCenter(page: Page, testInfo: TestInfo, mode: 'notice' | 'directory' | 'positions' | 'preserve' | 'production-control' | 'copy-permissions' | 'bulk-permissions') {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const companyScope = 'company:70000000-0000-0000-0000-000000000001'
  const target: PermissionDefinition = mode === 'notice'
    ? { code: 'material.notify', name: '接收料品管理消息提示', module: '料品管理', scope: 'system', sensitive: false, dependencies: ['material.view'] }
    : mode === 'positions'
      ? { code: 'project.change.create', name: '创建项目变更', module: '项目变更', scope: 'project', sensitive: true, dependencies: ['project.view'] }
      : mode === 'production-control'
        ? { code: 'production.flow.control', name: '暂停、恢复与取消生产', module: '生产跟踪', scope: 'project', sensitive: true, dependencies: ['project.content.view'] }
        : { code: 'document.edit', name: '编辑项目图档', module: '项目内容', scope: 'project', sensitive: true, dependencies: ['project.content.view'] }
  const directory: AuthorizationDirectory = {
    settings: { revision: 7, migratedAt: '', templates: [
      { key: 'reviewer', name: '验收角色', description: '明确授权的测试角色', roleCode: null, isActive: true, projectAssignable: mode !== 'notice', grants: [{ permission: 'project.view', scopes: ['company'] }] },
      { key: 'budget', name: '预算角色', description: '', roleCode: null, isActive: true, projectAssignable: true, grants: [{ permission: 'project.budget.view', scopes: ['Custom:budget-review'] }] },
    ], positions: [{ key: 'Custom:change-review', name: '变更复核', description: '', scope: 'self', isSystem: false, isActive: true, sortOrder: 1 }], assignments: [{ id: 'assignment-existing', username: 'reviewer', templateKey: 'budget', companyId: 'org-ks', scope: 'project', targetId: 'existing-project' }] },
    permissions: [
      { code: 'project.view', name: '查看项目', module: '项目', scope: 'project', sensitive: false, dependencies: [] },
      { code: 'project.content.view', name: '查看项目内容', module: '项目内容', scope: 'project', sensitive: false, dependencies: ['project.view'] },
      { code: 'project.budget.view', name: '查看项目预算', module: '项目预算', scope: 'project', sensitive: true, dependencies: ['project.view'] },
      { code: 'material.view', name: '查看料品管理', module: '料品管理', scope: 'system', sensitive: false, dependencies: [] },
      { code: 'future-module.view', name: '查看新增模块', module: '新增模块', scope: 'system', sensitive: false, dependencies: [] }, target,
    ], scopes: { company: '授权范围内全部', 'Custom:change-review': '变更复核', 'Custom:budget-review': '预算复核' }, users: [], projects: [], departments: [], canEdit: true,
  }
  if (mode === 'production-control') {
    directory.scopes[companyScope] = '仅限昆山阿普顿自动化系统有限公司'
    directory.editableCompanyScope = companyScope
  }
  const otherCompany = 'company:70000000-0000-0000-0000-000000000002'
  if (mode === 'copy-permissions') {
    directory.editableCompanyScope = companyScope
    directory.scopes[otherCompany] = '已保留的其他公司范围'
    directory.permissions.find(permission => permission.code === 'project.view')!.isReadOnly = true
    directory.settings.templates[0]!.grants.push({ permission: 'project.content.view', scopes: [otherCompany] })
    directory.settings.templates[1]!.grants.push(
      { permission: 'project.view', scopes: ['company'] },
      { permission: 'project.content.view', scopes: [companyScope] },
      { permission: 'material.view', scopes: ['company'] },
    )
  }
  const bulkRows = [
    { code: 'material.qa.details', name: '批量验收只读详情', dependencies: ['material.qa.base'], isReadOnly: true },
    { code: 'material.qa.audit', name: '批量验收只读明细', dependencies: ['material.qa.setup'], isReadOnly: true },
    { code: 'material.qa.edit', name: '批量验收维护数据', dependencies: [], isReadOnly: false },
    { code: 'material.qa.base', name: '查看基本资料', dependencies: [], isReadOnly: true },
    { code: 'material.qa.setup', name: '配置复核资料', dependencies: [], isReadOnly: false },
    { code: 'material.qa.unmatched', name: '维护其他资料', dependencies: [], isReadOnly: false },
    { code: 'material.qa.foreign', name: '批量验收跨公司维护', dependencies: [], isReadOnly: false },
    { code: 'material.qa.existing-read', name: '批量验收已授权只读', dependencies: [], isReadOnly: true },
  ] as const
  const [details, audit, edit, base, setup, hiddenWrite, crossCompany, existingRead] = bulkRows
  const currentScopeLabel = '仅限当前验收公司'
  const otherScopeLabel = '已保留的其他公司范围'
  const otherBulkRow: PermissionDefinition = { code: 'future-module.qa', name: '批量验收外部模块', module: '新增模块', scope: 'project', sensitive: false, dependencies: [], isReadOnly: true }
  if (mode === 'bulk-permissions') {
    directory.editableCompanyScope = companyScope
    directory.scopes[companyScope] = currentScopeLabel
    directory.scopes[otherCompany] = otherScopeLabel
    directory.permissions.push(...bulkRows.map(row => ({ ...row, module: '料品管理', scope: 'project' as const, sensitive: false, dependencies: [...row.dependencies] })), otherBulkRow)
    directory.settings.templates[0]!.grants.push(
      { permission: edit.code, scopes: [companyScope] },
      { permission: crossCompany.code, scopes: [companyScope, otherCompany] },
      { permission: existingRead.code, scopes: [companyScope] },
      { permission: hiddenWrite.code, scopes: [companyScope] },
      { permission: otherBulkRow.code, scopes: [companyScope] },
    )
  }
  const originalTarget = structuredClone(directory.settings.templates[0])
  const originalBudget = structuredClone(directory.settings.templates[1])
  const originalAssignments = structuredClone(directory.settings.assignments)
  const originalPositions = structuredClone(directory.settings.positions)
  let saved: AuthorizationSettings | undefined
  let saveRequests = 0
  await page.route(/\/api\/users\/management-access(?:\?|$)/, async route => {
    return route.fulfill({ json: {
      companyId: 'org-ks', canCreateAccount: false, manageableCompanyIds: [], adjustableScopeCompanyIds: [],
      assignableRoleCodes: [], accounts: [],
    } })
  })
  await page.route('**/api/authorization-center', async route => {
    if (route.request().method() === 'PUT') {
      saveRequests++
      saved = route.request().postDataJSON()
      directory.settings = { ...saved!, revision: 8 }
      return route.fulfill({ json: directory.settings })
    }
    return route.fulfill({ json: directory })
  })
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('region', { name: '系统管理', exact: true }).getByRole('button', { name: '用户设置', exact: true }).click()
  await page.getByLabel('用户设置功能').getByRole('button', { name: '权限中心', exact: true }).click()
  const panel = page.getByRole('region', { name: '权限中心', exact: true })
  await expect(panel).toContainText('查看新增模块')
  const checkbox = panel.getByRole('checkbox', { name: `授权${target.name}`, exact: true })
  if (mode === 'bulk-permissions') {
    const permission = (name: string) => panel.getByRole('checkbox', { name: `授权${name}`, exact: true })
    const visibleRows = panel.locator('.authorization-permission-table tbody').getByRole('checkbox')
    const all = panel.getByRole('button', { name: '全选', exact: true })
    const readOnly = panel.getByRole('button', { name: '仅保留只读', exact: true })
    const clear = panel.getByRole('button', { name: '清空', exact: true })
    const reset = panel.getByRole('button', { name: '撤销修改', exact: true })
    const save = panel.getByRole('button', { name: '保存生效', exact: true })
    const search = panel.getByRole('searchbox', { name: '搜索权限' })
    const category = panel.getByRole('navigation', { name: '权限分类' })
    const toolbar = panel.locator('.authorization-filters').filter({ has: page.getByRole('button', { name: '全选', exact: true }) })
    const foreignRelation = panel.getByRole('button', { name: `${crossCompany.name}适用关系`, exact: true })
    await expect(toolbar.getByRole('button')).toHaveText(['复制权限', '全选', '仅保留只读', '清空', '项目副本', '删除角色', '撤销修改', '保存生效'])
    const roleGroup = panel.locator('.authorization-role-list').getByRole('group', { name: '未分类' })
    await expect(roleGroup.locator('.authorization-category-heading')).toHaveCSS('font-weight', '700')
    await expect(roleGroup.getByRole('button', { name: '验收角色' })).toHaveCSS('padding-inline-start', '22px')
    await expect(save).toBeDisabled()
    await category.getByText('料品管理', { exact: true }).click()
    await search.fill('批量验收')
    await expect(visibleRows).toHaveCount(5)
    await expect(permission(otherBulkRow.name)).toHaveCount(0)
    await expect(permission(edit.name)).toBeChecked()
    await expect(permission(existingRead.name)).toBeChecked()
    await expect(foreignRelation).toHaveAttribute('title', `${currentScopeLabel}、${otherScopeLabel}`)
    const clearStartedAt = performance.now()
    await clear.click()
    await expect(permission(edit.name)).not.toBeChecked()
    await expect(permission(existingRead.name)).not.toBeChecked()
    const clearElapsed = performance.now() - clearStartedAt
    await expect(permission(crossCompany.name)).toBeChecked()
    await expect(foreignRelation).toHaveAttribute('title', otherScopeLabel)
    await expect(clear).toBeDisabled()
    await expect(save).toBeEnabled()
    expect(saveRequests).toBe(0)
    await search.fill('')
    await expect(permission(hiddenWrite.name)).toBeChecked()
    await search.fill('批量验收')
    await category.getByText('全部模块', { exact: true }).click()
    await expect(permission(otherBulkRow.name)).toBeChecked()
    await reset.click()
    await expect(save).toBeDisabled()
    await expect(permission(edit.name)).toBeChecked()
    await expect(permission(existingRead.name)).toBeChecked()
    await expect(foreignRelation).toHaveAttribute('title', `${currentScopeLabel}、${otherScopeLabel}`)

    await category.getByText('料品管理', { exact: true }).click()
    const allStartedAt = performance.now()
    await all.click()
    await expect(permission(details.name)).toBeChecked()
    await expect(permission(audit.name)).toBeChecked()
    await expect(permission(edit.name)).toBeChecked()
    const allElapsed = performance.now() - allStartedAt
    await search.fill('')
    await expect(permission(setup.name)).toBeChecked()
    await search.fill('批量验收')
    await reset.click()
    expect(saveRequests).toBe(0)

    await expect(permission(edit.name)).toBeChecked()
    const readOnlyStartedAt = performance.now()
    await readOnly.click()
    const preview = page.getByRole('dialog', { name: '仅保留当前列表的只读权限' })
    await expect(preview).toContainText('新增 3 项 · 取消 2 项')
    await expect(permission(edit.name)).toBeChecked()
    await preview.getByRole('button', { name: '应用到草稿' }).click()
    await expect(permission(details.name)).toBeChecked()
    await expect(permission(audit.name)).toBeChecked()
    await expect(permission(edit.name)).not.toBeChecked()
    await expect(permission(existingRead.name)).toBeChecked()
    const readOnlyElapsed = performance.now() - readOnlyStartedAt
    await expect(page.getByRole('status').filter({ hasText: /前置.*生效/ })).toBeVisible()
    await expect(foreignRelation).toHaveAttribute('title', otherScopeLabel)
    await search.fill('')
    await expect(permission(base.name)).toBeChecked()
    await expect(permission(setup.name)).not.toBeChecked()
    await expect(permission(hiddenWrite.name)).toBeChecked()
    await search.fill('批量验收')
    expect(saveRequests).toBe(0)
    await category.getByText('全部模块', { exact: true }).click()
    await expect(permission(otherBulkRow.name)).toBeChecked()
    await page.screenshot({ path: testInfo.outputPath('permission-center-bulk-desktop.png') })
    await page.setViewportSize({ width: 430, height: 900 })
    await toolbar.evaluate(element => element.scrollIntoView({ block: 'center', inline: 'nearest' }))
    await all.click({ trial: true })
    await readOnly.click({ trial: true })
    await clear.click({ trial: true })
    const toolbarFits = await toolbar.evaluate(element => [...element.querySelectorAll('button')].every(button => {
      const buttonRect = button.getBoundingClientRect()
      const toolbarRect = element.getBoundingClientRect()
      return buttonRect.left >= Math.max(0, toolbarRect.left) - 1 && buttonRect.right <= Math.min(innerWidth, toolbarRect.right) + 1
    }))
    expect(toolbarFits).toBe(true)
    const table = panel.locator('.authorization-permission-table')
    const narrowRows = await table.locator('tbody tr').evaluateAll(rows => {
      const context = document.createElement('canvas').getContext('2d')!
      return rows.map(row => {
        const rowBounds = row.getBoundingClientRect()
        const cells = [...row.querySelectorAll('td[data-label]')].map(cell => {
          const bounds = cell.getBoundingClientRect()
          const label = getComputedStyle(cell, '::before')
          const text = cell.getAttribute('data-label') ?? ''
          const labelColumn = parseFloat(getComputedStyle(cell).gridTemplateColumns)
          context.font = `${label.fontWeight} ${label.fontSize} ${label.fontFamily}`
          return {
            bottom: bounds.bottom,
            labelFits: Boolean(text) && label.content === JSON.stringify(text) &&
              context.measureText(text).width <= labelColumn + 1 && parseFloat(label.fontSize) <= bounds.height + 1,
          }
        })
        return { top: rowBounds.top, bottom: rowBounds.bottom, cells }
      })
    })
    expect(narrowRows).toHaveLength(6)
    for (const [index, row] of narrowRows.entries()) {
      expect(row.cells).toHaveLength(4)
      for (const cell of row.cells) {
        expect(cell.bottom).toBeLessThanOrEqual(row.bottom + 1)
        expect(cell.labelFits).toBe(true)
      }
      if (index > 0) expect(row.top + 1).toBeGreaterThanOrEqual(narrowRows[index - 1]!.bottom)
    }
    await page.screenshot({ path: testInfo.outputPath('permission-center-bulk-narrow.png') })

    await save.click()
    expect(saveRequests).toBe(0)
    await page.getByRole('dialog', { name: '确认权限变更', exact: true }).getByRole('button', { name: '保存生效', exact: true }).click()
    await expect(panel).toContainText('配置版本 8')
    expect(saveRequests).toBe(1)
    const preservedGrants = originalTarget.grants.filter(grant => grant.permission !== edit.code && grant.permission !== crossCompany.code)
    const savedGrants = saved?.templates[0]?.grants ?? []
    expect(savedGrants.map(grant => grant.permission).sort()).toEqual([
      ...preservedGrants.map(grant => grant.permission), crossCompany.code, details.code, audit.code, base.code,
    ].sort())
    expect(savedGrants).toEqual(expect.arrayContaining([...preservedGrants, { permission: crossCompany.code, scopes: [otherCompany] }]))
    expect(saved?.templates[1]).toEqual(originalBudget)
    expect(saved?.assignments).toEqual(originalAssignments)
    expect(saved?.positions).toEqual(originalPositions)
    await testInfo.attach('bulk-permission-timing', { contentType: 'application/json', body: JSON.stringify({ directoryRows: directory.permissions.length, visibleRows: 5, readOnlyElapsed, allElapsed, clearElapsed }) })
    expect(errors).toEqual([])
    return
  }
  if (mode === 'copy-permissions') {
    const table = panel.locator('.authorization-permission-table')
    await expect(table.getByRole('columnheader')).toHaveText(['操作', '授权', '适用关系', '只读', '敏感操作', '说明'])
    await expect(table.getByRole('row').filter({ has: page.getByRole('checkbox', { name: '授权查看项目清单及基本信息', exact: true }) })
      .locator('[data-label="只读"]')).toHaveText('只读')
    await expect(table.getByRole('row').filter({ has: page.getByRole('checkbox', { name: `授权${target.name}`, exact: true }) })
      .locator('[data-label="只读"]')).toBeEmpty()
    await expect(panel.getByRole('button', { name: '复制角色', exact: true })).toHaveCount(0)
    await expect(panel.getByRole('button', { name: '项目副本', exact: true })).toBeVisible()
    const copy = panel.getByRole('button', { name: '复制权限', exact: true })
    const dialog = page.getByRole('dialog', { name: '复制权限', exact: true })
    const source = dialog.getByRole('combobox', { name: '来源角色' })
    const apply = dialog.getByRole('button', { name: '复制到草稿', exact: true })
    await copy.click()
    await expect(apply).toBeDisabled()
    await source.selectOption('budget')
    await dialog.getByRole('button', { name: '取消', exact: true }).click()
    await expect(panel.getByRole('button', { name: '保存生效', exact: true })).toBeDisabled()
    await copy.click()
    await source.selectOption('budget')
    await expect(dialog).toContainText('受公司范围或项目分配规则限制')
    await apply.click()
    expect(saved).toBeUndefined()
    await expect(panel.getByRole('checkbox', { name: '授权查看项目预算汇总', exact: true })).toBeChecked()
    await expect(panel.getByRole('checkbox', { name: '授权查看料品管理', exact: true })).not.toBeChecked()
    await panel.getByRole('button', { name: '保存生效', exact: true }).click()
    await page.getByRole('dialog', { name: '确认权限变更', exact: true }).getByRole('button', { name: '保存生效', exact: true }).click()
    await expect(panel).toContainText('配置版本 8')
    expect(saved?.templates).toHaveLength(2)
    expect(saved?.templates[0]).toEqual({
      ...originalTarget,
      grants: expect.arrayContaining([
        { permission: 'project.view', scopes: ['company'] },
        { permission: 'project.content.view', scopes: [otherCompany, companyScope] },
        { permission: 'project.budget.view', scopes: ['Custom:budget-review'] },
      ]),
    })
    expect(saved?.templates[0]?.grants).toHaveLength(3)
    expect(saved?.templates[1]).toEqual(originalBudget)
    expect(saved?.assignments).toEqual(originalAssignments)
    await page.screenshot({ path: testInfo.outputPath('permission-center-copy-desktop.png') })
    await page.setViewportSize({ width: 834, height: 900 })
    await expect(table.getByRole('columnheader', { name: '只读' })).toBeVisible()
    await page.screenshot({ path: testInfo.outputPath('permission-center-copy-narrow.png') })
    expect(errors).toEqual([])
    return
  }
  if (mode === 'production-control') {
    await panel.getByRole('searchbox', { name: '搜索权限' }).fill(target.name)
    await expect(panel.getByRole('rowheader', { name: '自制生产 → 发布跟踪 · 生产状态与流程', exact: true })).toBeVisible()
  }
  if (mode === 'directory') {
    const categoryPanel = panel.getByRole('region', { name: '权限模块' })
    const search = categoryPanel.getByRole('searchbox', { name: '搜索权限' })
    await expect(panel.getByRole('searchbox', { name: '搜索权限' })).toHaveCount(1)
    await search.fill(target.name)
    await expect(checkbox).toBeVisible()
    await expect(panel.getByRole('checkbox', { name: '授权查看新增模块' })).toHaveCount(0)
    await search.fill('找不到的权限')
    await expect(panel.getByText('没有符合条件的权限。')).toBeVisible()
    await search.fill('')
    await expect(panel.getByRole('checkbox', { name: '授权查看新增模块' })).toBeVisible()
    await expect(panel.getByRole('button', { name: '保存生效', exact: true })).toBeDisabled()
  }
  await expect(checkbox).not.toBeChecked()
  await checkbox.check()
  if (mode === 'production-control') {
    await panel.getByRole('button', { name: `${target.name}适用关系`, exact: true }).click()
    const dialog = page.getByRole('dialog', { name: `适用关系 · ${target.name}`, exact: true })
    await expect(dialog.getByRole('radio', { name: '不限项目分工' })).toBeChecked()
    await expect(dialog.getByRole('radio', { name: '按项目分工限制' })).not.toBeChecked()
    await expect(dialog).toContainText('仅在角色已获授权的公司和项目范围内生效')
    await dialog.getByRole('radio', { name: '按项目分工限制' }).check()
    await expect(dialog.getByRole('radio', { name: '不限项目分工' })).not.toBeChecked()
    await dialog.getByRole('button', { name: '完成', exact: true }).click()
  }
  if (mode === 'directory') {
    const view = panel.getByRole('checkbox', { name: '授权读取项目业务内容（通用前置）', exact: true })
    await expect(view).toBeChecked()
    await view.uncheck()
    await expect(checkbox).not.toBeChecked()
    await checkbox.check()
  }
  if (mode === 'positions') {
    await panel.getByRole('button', { name: `${target.name}适用关系`, exact: true }).click()
    const dialog = page.getByRole('dialog', { name: `适用关系 · ${target.name}`, exact: true })
    await dialog.getByText('其他适用条件', { exact: false }).click()
    await dialog.getByRole('checkbox', { name: '变更复核', exact: true }).check()
    await dialog.getByRole('button', { name: '完成', exact: true }).click()
  }
  await panel.getByRole('button', { name: '保存生效', exact: true }).click()
  await page.getByRole('dialog', { name: '确认权限变更', exact: true }).getByRole('button', { name: '保存生效', exact: true }).click()
  await expect.poll(() => saved?.templates[0]?.grants.map(grant => grant.permission)).toContain(target.code)
  expect(saved?.templates[1]).toEqual(originalBudget)
  expect(saved?.assignments).toEqual(originalAssignments)
  expect(saved?.positions).toEqual(originalPositions)
  if (mode === 'notice') expect(saved?.templates[0]?.grants.map(grant => grant.permission)).toContain('material.view')
  if (mode === 'positions') expect(saved?.templates[0]?.grants.find(grant => grant.permission === target.code)?.scopes).toContain('Custom:change-review')
  if (mode === 'production-control') {
    expect(saved?.templates[0]?.grants.map(grant => grant.permission)).toContain('project.content.view')
    expect(saved?.templates[0]?.grants.find(grant => grant.permission === target.code)?.scopes).toEqual(['role-project.assigned'])
  }
  await expect(panel).toContainText('配置版本 8')
  await page.screenshot({ path: testInfo.outputPath(`permission-center-${mode}-desktop.png`) })
  await page.setViewportSize({ width: 834, height: 900 })
  await expect(checkbox).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath(`permission-center-${mode}-narrow.png`) })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(errors).toEqual([])
}
