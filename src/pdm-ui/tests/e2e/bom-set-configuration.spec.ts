import { expect, test } from '@playwright/test'
import type { BomSetConfigurationInput, BomSetPreview, BomSetRequest } from '../../src/bomSetConfigurations'

test('BOM 保存多种单套配置，按套抵扣已发数量并创建草稿', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.setViewportSize({ width: 1787, height: 982 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' && /TypeError|ReferenceError/.test(message.text())) errors.push(message.text())
  })
  const projectId = '11111111-1111-1111-1111-111111111111'
  const permissions = ['project.view', 'project.content.view', 'project.edit', 'bom.edit', 'bom.mechanical.edit',
    'material.view', 'release.manage', 'release.mechanical']
  const project = { id: projectId, code: 'P-SET', name: '单套配置验收', owner: 'engineer', isActive: true, quantity: 3,
    serialNumbers: [], designers: [], vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', canReadContent: true,
    effectiveProjectPermissions: permissions }
  const items = ['气缸', '支架'].map((name, index) => ({
    id: 'part-' + index, kind: 'Standard', sequence: index + 1, drawingNumber: '0102100000' + index, name,
    quantity: index + 2, unit: '001', revision: 'W1', isComplete: true, specification: 'TYPE-' + index, brand: '品牌',
  }))
  const early = { id: 'early', projectId, number: 'RP-SET-EARLY', scope: 'StandardLongLead', state: 'Published',
    workflowVersion: 1, publishedAt: '2026-11-01T01:00:00Z', selectedBomItemIds: items.map(item => item.id),
    standardBomSnapshot: items.map((item, i) => ({ ...item, quantity: i ? 6 : 1 })), wholeSetMultiplier: 1,
    nonStandardBomSnapshot: [], electricalBomSnapshot: [], approvalTasks: [] }
  let configReads = 0
  let watchRevision = -1
  let saved: BomSetConfigurationInput = { revision: 0, demandSets: 3, bomFingerprint: 'bom-1',
    configurations: [{ id: 'standard', name: '标准配置', sets: 3, publishedSets: 0,
      items: items.map(item => ({ bomItemId: item.id, quantity: item.quantity })) }] }
  const preview: BomSetPreview = { scope: 'StandardFormal', previewKey: 'preview-1', rows: items.map((item, index) => ({
    materialKey: item.id, materialCode: item.drawingNumber, name: item.name, unit: item.unit, sourceBomItemIds: [item.id],
    batchQuantity: item.quantity * 2, targetQuantity: item.quantity * 2, creditedQuantity: index ? 6 : 1,
    publishedQuantity: index ? 6 : 1, quantity: index ? 0 : 3,
  })) }
  const previews: BomSetRequest[] = []
  const submissions: Record<string, unknown>[] = []
  const draft = { ...early, id: 'draft', number: 'RP-SET-DRAFT', state: 'Draft', scope: preview.scope, publishedAt: undefined,
    createdAt: '2026-11-01T02:00:00Z', standardBomSnapshot: items, wholeSetMultiplier: 2,
    setSelection: { demandSets: 3, publishedSets: 0, releaseSets: 2,
      configuration: { rows: preview.rows, configurationId: 'standard', name: '标准配置', revision: 1 } } }
  await page.route(/\/(api\/.*|health)$/, route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    const send = (json: unknown) => route.fulfill({ json })
    if (path === '/health') return send({ status: 'ok' })
    if (path === '/api/auth/heartbeat') return send(true)
    if (path === '/api/auth/login') return send({ username: 'engineer', displayName: '工程师', role: 'Engineer',
      accessToken: 'test', expiresAt: '2099-01-01T00:00:00Z', permissions, primaryCompanyId: 'company', activeCompanyId: 'company',
      accessibleCompanies: [{ id: 'company', name: '测试公司', code: '7' }] })
    if (path === '/api/organization-directory') return send({ users: [], units: [], memberships: [], companies: [] })
    if (path === '/api/me/table-preferences') return send({ preferences: {} })
    if (path === '/api/workbench') return send({ projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' })
    if (path.endsWith('/validation-plan-summaries')) return send({ plans: [], deniedProjectIds: [] })
    if (path === '/api/bom-validation-rules') return send({
      standard: ['drawingNumber', 'name', 'unit', 'specification', 'quantity', 'revision'], nonStandard: [], electrical: [],
    })
    if (path === '/api/projects') return send([project])
    if (path === '/api/projects/' + projectId) return send(project)
    if (path.endsWith('/contact-information')) return send({ information: { projectId, rowVersion: 0 }, customerName: '', canEdit: false })
    if (path.endsWith('/nameplate')) return send({ nameplate: { projectId, rowVersion: 0 }, template: { fields: [] }, canEdit: false })
    if (path.endsWith('/budget/assessments')) return send({ sheets: [], amounts: {} })
    if (path.endsWith('/bom-headers/overview')) return send([{ projectId, headers: [], categories: [] }])
    if (path.endsWith('/boms/Standard')) return send(items)
    if (path.endsWith('/unreleased-materials')) {
      watchRevision = saved.revision
      return send({ projectId, projectCode: project.code, version: watchRevision, department: '', rows: [] })
    }
    if (path.endsWith('/boms/Standard/set-quantities')) {
      return send(preview.rows.map((row, i) => {
        const targetQuantity = saved.revision ? (i ? 6 : 5) : (i ? 9 : 6)
        return { ...row, targetQuantity, quantity: targetQuantity - row.publishedQuantity }
      }))
    }
    if (path.endsWith('/boms/Standard/set-configurations')) {
      if (request.method() === 'PUT') saved = { ...request.postDataJSON(), revision: saved.revision + 1 }
      else configReads++
      return send({ ...saved, availableItems: items })
    }
    if (path.endsWith('/boms/Standard/set-release-preview')) {
      previews.push(request.postDataJSON())
      if (previews.length === 1) return send({
        ...preview, rows: preview.rows.map((row, i) => i ? row : { ...row, inReviewQuantity: 2, quantity: 1 }),
      })
      return send(preview)
    }
    if (path === '/api/release-packages' && request.method() === 'POST') {
      submissions.push(request.postDataJSON())
      return send(draft)
    }
    if (path.endsWith('/release-packages')) return send(submissions.length ? [draft, early] : [early])
    if (path.endsWith('/execution')) return send({ id: 'execution', state: 'Draft', ready: false,
      acknowledgementIds: [], confirmedRemovedBomItemIds: [], progress: { u9: {}, previewState: 'None',
        previewRequired: false, notificationRules: [], departments: [], deliveries: [] } })
    if (path.endsWith('/formal-issues/Standard')) return send(Object.fromEntries(items.map(item => [item.id, []])))
    return send([])
  })

  const button = (name: string) => page.getByRole('button', { name, exact: true })
  const drawer = page.getByRole('dialog', { name: /^(单套配置|按套发布)$/ })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('test-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const tasks = page.getByRole('region', { name: '我的待办', exact: true })
  const projectEntry = page.locator('button.pdm-project-code-link').first()
  const navigation = page.getByRole('navigation', { name: '项目功能' })
  await expect(navigation.or(projectEntry).or(tasks).first()).toBeVisible()
  if (await tasks.isVisible()) await button('项目中心').click()
  await expect(navigation.or(projectEntry).first()).toBeVisible()
  if (!await navigation.isVisible()) await projectEntry.click()
  await navigation.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^标准件/ }).click()
  await expect(page.getByTitle('按物料发布', { exact: true })).toBeVisible()
  const actions = page.locator('.pdm-bom-selection-actions')
  const remove = actions.getByRole('button', { name: /^(批量)?删除$/ })
  const checkCode = actions.getByRole('button', { name: '核对料号', exact: true })
  await expect(remove).toBeDisabled()
  const addMaterial = actions.getByRole('button', { name: '新增物料', exact: true })
  await expect(addMaterial).toBeVisible()
  await expect(addMaterial).toHaveAttribute('data-pdm-button-label', '新增物料')
  const submit = page.locator('.pdm-bom-filters .pdm-search-field__action button')
  await expect(submit).toHaveCSS('width', '70px')
  expect(Math.abs((await submit.boundingBox())!.x - (await remove.boundingBox())!.x)).toBeLessThan(1)
  await expect(checkCode).toHaveCSS('width', '70px')
  await expect(remove).toHaveCSS('width', '70px')
  const selectPart = page.locator('.pdm-bom-table tbody tr').filter({ hasText: '气缸' }).getByRole('checkbox').first()
  await selectPart.check()
  await expect(remove).toBeEnabled()
  await expect(remove).toHaveCSS('width', '70px')
  await selectPart.uncheck()
  const amounts = page.locator('.bom-quantity-summary').first().locator('strong')
  await expect(amounts).toHaveText(['15', '7', '0', '8'])
  const table = page.locator('.pdm-bom-table')
  const headers = table.getByRole('columnheader')
  const details = headers.filter({ hasText: /^(需求数量|已发布数量|审批中数量|待发布数量)$/ })
  const reference = table.locator('tbody .pdm-bom-quantity-reference').filter({ hasText: '/' }).first()
  await expect(details).toHaveCount(0)
  await expect(headers.filter({ hasText: /^累计已发\s+单套总\/源$/ })).toHaveCount(1)
  await expect(reference).toHaveAttribute('title', /需求数量 6 · 已发布数量 1 · 审批中数量 0 · 待发布数量 5/)
  await expect(reference.locator('.has-pending-release')).toHaveText('1')
  await expect(reference.locator('.is-published')).toHaveCount(0)
  await reference.hover()
  await page.screenshot({ path: testInfo.outputPath('bom-combined-quantity.png'), animations: 'disabled' })
  const settings = page.getByRole('dialog', { name: 'BOM列设置' })
  await button('列设置').click()
  await settings.getByRole('checkbox', { name: '待发布数量', exact: true }).check()
  await settings.getByRole('button', { name: '保存', exact: true }).click()
  await expect(details).toHaveText(['待发布数量'])
  await expect(amounts).toHaveText(['15', '7', '0', '8'])
  await button('列设置').click()
  await settings.getByRole('button', { name: '恢复默认', exact: true }).click()
  await settings.getByRole('button', { name: '保存', exact: true }).click()
  await expect(details).toHaveCount(0)
  await expect(reference).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-set-toolbar.png'), animations: 'disabled' })
  const started = Date.now()
  await expect(button('单套配置')).toHaveCount(0)
  await expect(page.getByLabel('BOM需求数量')).toHaveCount(0)
  await button('按套发布').click()
  await expect(drawer.getByLabel('BOM需求数量')).toHaveValue('3')
  await page.screenshot({ path: testInfo.outputPath('bom-set-panel.png'), animations: 'disabled' })
  await drawer.getByRole('button', { name: '单套配置' }).click()
  await expect(drawer.getByLabel('配置名称')).toHaveValue('标准配置')
  await drawer.getByLabel('配置需求套数').fill('2')
  await button('复制配置').click()
  await drawer.getByLabel('配置名称').fill('特殊配置')
  await drawer.getByLabel('单套数量 01021000000').fill('1')
  await drawer.getByLabel('纳入 01021000001').uncheck()
  await drawer.getByRole('button', { name: '保存', exact: true }).click()
  await expect(drawer.getByLabel('本次发布套数')).toBeVisible()
  expect(configReads).toBe(1)
  const configured = Date.now()
  await expect.poll(() => watchRevision, { message: '单套配置保存后应刷新项目催办' }).toBe(1)
  expect(saved.configurations).toMatchObject([
    { name: '标准配置', sets: 2, items: [{ bomItemId: 'part-0', quantity: 2 }, { bomItemId: 'part-1', quantity: 3 }] },
    { name: '特殊配置', sets: 1, items: [{ bomItemId: 'part-0', quantity: 1 }] },
  ])
  await expect(amounts).toHaveText(['11', '7', '0', '4'])
  await drawer.getByRole('button', { name: '标准配置 · 2 套' }).click()
  await drawer.getByLabel('本次发布套数').fill('2')
  await button('预览抵扣').click()
  const credits = page.getByRole('region', { name: '按套发布抵扣明细' })
  await expect(credits).toContainText('请先处理在途发布包')
  await expect(credits.locator('tbody tr').first().locator('td')).toHaveText(['01021000000', '气缸', '个', '4', '1', '4', '1', '2', '1'])
  await expect(button('下一步')).toBeDisabled()
  expect(submissions).toHaveLength(0)
  await button('预览抵扣').click()
  await expect(credits).toContainText('本次下发 1 项')
  await expect(credits.locator('tbody tr').first().locator('td')).toHaveText(['01021000000', '气缸', '个', '4', '1', '4', '1', '0', '3'])
  await expect(credits.locator('tbody tr').last().locator('td').last()).toHaveText('0')
  expect(previews).toHaveLength(2)
  for (const request of previews) expect(request).toEqual({ configurationId: 'standard', revision: 1, sets: 2, bomFingerprint: 'bom-1' })
  const previewed = Date.now()
  await button('下一步').click()
  await expect(drawer).toHaveCount(0)
  await expect(page.getByLabel('本次发布套数')).toHaveCount(0)
  await expect(credits).toContainText('本次下发 1 项')
  await expect(button('创建草稿')).toBeEnabled()
  const ready = Date.now()
  await page.screenshot({ path: testInfo.outputPath('bom-set-create.png'), animations: 'disabled' })
  const submitting = Date.now()
  await button('创建草稿').click()
  await expect.poll(() => submissions.length).toBe(1)
  expect(submissions[0]).toMatchObject({ scope: 'StandardFormal', setRequest: { ...previews[0], previewKey: 'preview-1' } })
  expect(submissions[0]).not.toHaveProperty('releaseSets')
  expect(submissions[0]).not.toHaveProperty('expectedPublishedSets')
  await expect(page.locator('.release-record').filter({ hasText: 'RP-SET-DRAFT' })).toBeVisible({ timeout: 15_000 })
  await expect(page.locator('.release-workspace__info')).toContainText('标准配置')
  await expect(page.getByLabel('本次发布套数')).toHaveCount(0)
  console.log({ editMs: configured - started, previewMs: previewed - configured, openMs: ready - previewed, draftMs: Date.now() - submitting })
  expect(errors).toEqual([])
})
