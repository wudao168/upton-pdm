import { expect, test } from '@playwright/test'

test('历史项目按原始总量核对三类明细并确认选择', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.setViewportSize({ width: 1787, height: 982 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (['warning', 'error'].includes(message.type())) console.log(message.type(), message.text().slice(0, 240)) })
  page.on('console', message => {
    if (message.type() === 'error' && /TypeError|ReferenceError/.test(message.text())) errors.push(message.text())
  })
  const projectId = '11111111-1111-1111-1111-111111111111'
  let confirmation: { choices: { codes: string[] }[] } | undefined
  let batch: { projects: { projectId:string; choices: unknown[] }[] } | undefined
  const permissions = ['bom.history-detail.sync', 'bom.mechanical.row.view', 'bom.mechanical.row.import','project.view', 'project.content.view', 'project.edit', 'bom.edit', 'bom.mechanical.edit',
    'material.view', 'release.manage', 'release.mechanical']
  const project = { id: projectId, code: 'P-SET', name: '历史项目验收', owner: 'engineer', isActive: true, quantity: 3,
    serialNumbers: [], designers: [], vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', canReadContent: true,
    effectiveProjectPermissions: permissions }
  const items = ['气缸', '支架'].map((name, index) => ({
    id: 'part-' + index, kind: 'Standard', sequence: index + 1, drawingNumber: '0102100000' + index, name,
    isHistoricalRestricted: true, historicalRestrictionLabel: index === 0 ? '已归档' : '虚拟件', source: 'U9History',
    sourceQuantityState: { history: { code: '0102100000' + index, total: index + 2, mother: '02010001002', version: 'A1' } },
    quantity: index + 2, unit: '001', revision: 'W1', isComplete: true, specification: 'TYPE-' + index, brand: '品牌',
  }))
  const archivedNonStandard = { ...items[0], id: 'history-nonstandard', kind: 'NonStandard',
    drawingNumber: '02040000001', name: '历史非标件', historicalRestrictionLabel: undefined, isHistoricalRestricted: false }
  const formalNonStandard = { ...archivedNonStandard, id: 'formal-nonstandard', sequence: 2,
    drawingNumber: '02040000002', name: '正式非标件', source: 'Manual', sourceQuantityState: undefined }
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
    if (path === '/api/bom-history/details/progress') return send({ job: batch ? {
      status: 'completed', processed: 1, total: 1, failed: 0, message: '明细任务已完成', rows: [{projectCode:project.code, message:'已同步 3 行。'}]
    } : null })
    if (path === '/api/bom-history/details/jobs') {
      batch = request.postDataJSON()
      return send({ id: 'new-job', status: 'queued', processed: 0, total: 1, failed: 0, message: '等待执行' })
    }
    if (path === '/api/bom-history/details/targets') return send([{ projectId, code: project.code, name: project.name }])
    if (path === '/api/bom-history/details/preview') return send([2,3,1].map(kind => ({
      kind, sourceCount: 3, localCount: 1, stamp: 'proof-' + kind, mother: '0201000100' + kind,
      rows: ['新增','变化','异常'].map((action,i) => ({
        historicalRestrictionLabel: kind === 2 && i < 2 ? ['已归档', '虚拟件'][i] : null,
        code: '0101' + kind + i, sequences: String(i + 1), name: ['气缸','支架','继电器'][i],
        unit: '001', total: 12, local: i === 1 ? 6 : null, action, message: i === 2 ? '请核对单位。' : '', brand: '测试品牌', specification: 'D20' }))
    })))
    if (path === '/api/bom-history/details/confirm') { confirmation = request.postDataJSON(); return send([]) }
    if (path === '/api/materials/page') return send({items:[],total:0,page:1,pageSize:50})
    if (path === '/api/projects') return send([project])
    if (path === '/api/projects/' + projectId) return send(project)
    if (path.endsWith('/contact-information')) return send({ information: { projectId, rowVersion: 0 }, customerName: '', canEdit: false })
    if (path.endsWith('/nameplate')) return send({ nameplate: { projectId, rowVersion: 0 }, template: { fields: [] }, canEdit: false })
    if (path.endsWith('/budget/assessments')) return send({ sheets: [], amounts: {} })
    if (path.endsWith('/bom-headers/overview')) return send([{ projectId, headers: [], categories: [] }])
    if (path.endsWith('/boms/Standard')) return send(items)
    if (path.endsWith('/boms/NonStandard')) return send([archivedNonStandard, formalNonStandard])
    if (path.endsWith('/drawing-review-candidates')) return send([{
      candidateId: formalNonStandard.id, bomItemId: formalNonStandard.id, drawingNumber: formalNonStandard.drawingNumber,
      state: 'Unavailable', reason: '非标BOM没有来源模型，无法定位2D工程图', bomKinds: ['NonStandard'],
    }])
    if (path.endsWith('/unreleased-materials')) return send({ projectId, projectCode: project.code, version: 0, department: '', rows: [] })
    if (path.endsWith('/boms/Standard/set-configurations')) return send({ revision: 0, demandSets: 3, availableItems: items, configurations: [] })
    if (path.endsWith('/formal-issues/Standard')) return send(Object.fromEntries(items.map(item => [item.id, []])))
    return send([])
  })

  const button = (name: string) => page.getByRole('button', { name, exact: true })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  expect(new URL(page.url()).protocol).toBe('http:')
  await expect(page).toHaveTitle(/PLM/i)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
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
  await expect(page.getByText(/历史受限 2 行/)).toBeVisible()
  await expect(button('查看问题详情：已归档')).toBeVisible()
  await expect(button('查看问题详情：虚拟件')).toBeVisible()
  await expect(page.getByRole('button', { name: /01021000000 · 图纸附件/ })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('workbench.png'), animations: 'disabled' })
  await page.locator('.pdm-bom-operation-menu summary').click()
  const entry = button('从 U9 同步明细')
  await expect(entry).toBeVisible({ timeout: 15000 })
  await entry.click()
  const dialog = page.getByRole('dialog', { name: '从 U9 同步历史 BOM 明细' })
  await expect(dialog).toContainText('2D 工程图和 3D 模型均不适用')
  await expect(dialog).not.toContainText('图纸关联待核对')
  await expect(dialog).toContainText('已选 3 行')
  await dialog.locator('summary').first().click()
  await expect(dialog.getByLabel('选择 010122')).toBeDisabled()
  await expect(dialog.getByLabel('选择 010120')).toBeChecked()
  await expect(dialog).toContainText('含受限 1 行')
  await expect(dialog.getByText('虚拟件', { exact: true })).toBeVisible()
  await dialog.getByLabel('选择 010121').check()
  await expect(dialog).toContainText('已选 4 行，含受限 2 行')
  await page.screenshot({ path: testInfo.outputPath('preview.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 820, height: 730 })
  expect(await dialog.locator('.history-grid').first().evaluate(grid =>
    [...grid.querySelectorAll('th,td')].every(cell => cell.scrollWidth <= cell.clientWidth + 1))).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('narrow.png'), animations: 'disabled' })
  expect(confirmation).toBeUndefined()
  await dialog.getByRole('button', { name:'确认同步' }).click()
  await expect(page.locator('.el-message-box')).toContainText('其中 2 行受限，禁止采购和正式发布。')
  await page.locator('.el-message-box').getByRole('button', {name:'取消'}).click()
  expect(confirmation).toBeUndefined()
  await dialog.getByRole('button', { name:'确认同步' }).click()
  await page.locator('.el-message-box').getByRole('button', {name:'确认同步'}).click()
  await expect(dialog).not.toBeVisible()
  expect(confirmation!.choices).toHaveLength(3)
  expect(confirmation!.choices[0]!.codes).toEqual(['010120','010121'])
  await page.setViewportSize({ width: 1787, height: 982 })
  await page.getByRole('tab', { name: /^非标件/ }).click()
  const historicalRow = page.getByRole('row').filter({ hasText: '历史非标件' })
  const formalRow = page.getByRole('row').filter({ hasText: '正式非标件' })
  await expect(historicalRow).toContainText('不适用')
  await expect(historicalRow).not.toContainText('不可审核')
  await expect(formalRow).toContainText('不可审核')
  await expect(formalRow.getByText('不可审核')).toHaveAttribute('title', /无法定位2D工程图/)
  await page.screenshot({ path: testInfo.outputPath('mixed-workbench.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 1380, height: 860 })
  await button('料品管理').click()
  await page.getByRole('tab', { name:'BOM料号' }).click()
  await button('批量同步明细').click()
  await dialog.locator('.el-select').click()
  await page.getByRole('option', {name:/P-SET/}).click()
  await page.keyboard.press('Escape')
  await dialog.getByRole('button', { name:'核对明细' }).click()
  await expect(dialog).toContainText('已选 3 行')
  await dialog.getByRole('button', { name:'确认同步' }).click()
  await page.locator('.el-message-box').getByRole('button', {name:'确认同步'}).click()
  await expect(dialog).toContainText('明细任务已完成')
  expect(batch!.projects).toHaveLength(1)
  expect(batch!.projects[0]!.choices).toHaveLength(3)
  await dialog.locator('summary').first().click()
  await expect(dialog).toContainText('已同步 3 行。')
  expect(errors).toEqual([])
})
