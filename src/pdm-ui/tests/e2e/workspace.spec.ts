import { exerciseAuthorizationCenter } from './authorizationCenterFlow'
import { permissionDirectory as projectPermissionDirectory } from '../projectPermissionFixture'
import { expect, test, type Locator, type Page } from '@playwright/test'
import type { AssessmentGroup } from '../../src/projectBudget'
import { activeCompanyKey, legacyPlmKey } from '../../src/plmStorage'
import { readFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import jsQR from 'jsqr'
function expectNoRuntimeErrors(errors: string[]) {
  // 开发构建通过同名全局组件替换 Element Plus 弹窗，Vue 会记录这两条注册提示。
  // 原文与数量保留在测试结果中，其他 warning/error 均继续导致失败。
  const known = /^(?:warning: )?\[Vue warn\]: Component "El(?:Drawer|Dialog)" has already been registered in target app\.(?: https?:\/\/\S+)?$/
  const warnings = errors.filter(message => known.test(message))
  if (warnings.length) test.info().annotations.push({ type: 'known-development-warnings', description: JSON.stringify({ count: warnings.length, warnings }) })
  expect(errors.filter(message => !known.test(message))).toEqual([])
}
// Browser plugin not available: Playwright validates AI navigation, configuration and streaming on LAN HTTP.
test('AI assistant DeepSeek settings chat history and narrow LAN layout', async ({ page }) => {
  test.setTimeout(120_000)
  const errors: string[] = []
  page.on('pageerror', e => errors.push(e.message)); page.on('console', m => { if (m.type() === 'error') errors.push(m.text()) })
  const permissions = ['ai.chat.use', 'ai.settings.manage', 'ai.business.read', 'ai.cloud.use', 'ai.web.search']
  await page.route('**/api/auth/login', route => route.fulfill({ json: { accessToken: 'ai-test', expiresAt: '2099-01-01T00:00:00Z', username: 'ai-qa', displayName: 'AI验收人员', role: 'Engineer', permissions,
    primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '验收公司', accessibleCompanies: [{ id: 'org-ks', name: '验收公司', code: '7' }] } }))
  let settings: import('../../src/aiAssistant').AiSettings = { revision: 0, providers: [], defaultModel: null, web: { enabled: false, providerId: null, dailyLimit: 100, monthlyLimit: 1000, perTurnLimit: 3 }, webUsage: { today: 0, month: 0 } }
  let canWeb = true
  const conversations: import('../../src/aiAssistant').AiConversation[] = []
  const sendRequests: unknown[] = []
  await page.route('**/api/ai/**', async route => {
    const path = new URL(route.request().url()).pathname, method = route.request().method()
    expect(route.request().headers()['x-company-id']).toBe('org-ks')
    if (path.endsWith('/bootstrap')) return route.fulfill({ json: { canChat: true, canManage: true, canBusiness: true, canWeb, webEnabled: settings.web?.enabled, web: settings.web, webUsage: settings.webUsage, defaultModel: settings.defaultModel,
      models: settings.providers.filter(p => p.enabled).flatMap(p => p.models.filter(m => m.enabled).map(m => ({ key: `${p.id}:${m.id}`, provider: p.name, name: m.name, tools: m.tools, network: p.network }))) } })
    if (path.endsWith('/settings')) {
      if (method === 'PUT') { settings = route.request().postDataJSON(); settings.revision++; settings.providers.forEach(p => { p.hasKey = !!p.apiKey || p.hasKey; delete p.apiKey }) }
      return route.fulfill({ json: settings })
    }
    if (path.endsWith('/test')) return route.fulfill({ json: { success: true, message: '流式回复与工具调用验证通过。' } })
    if (path.endsWith('/messages')) {
      const input = route.request().postDataJSON(); sendRequests.push(input)
      expect(input.requestId).toMatch(/^[a-f0-9-]{36}$/)
      const c = conversations.find(c => path.includes(c.id))!
      const answer = input.web ? '模拟验收完成：已搜索公开网页。' : input.business ? '模拟验收完成：已查询BOM发布记录。' : '模拟验收完成：当前为普通对话。'
      const sources = input.web ? [{ name: 'DeepSeek官方文档', kind: 'web', projectId: null, permissions: ['ai.web.search', 'ai.cloud.use'], url: 'https://api-docs.deepseek.com/zh-cn/guides/search/', date: '2026-11-12' }] : []
      if (input.web) settings.webUsage = { today: 1, month: 1 }
      c.title = input.text; c.business = input.business; c.web = input.web; c.messages.push({ id: input.requestId, role: 'user', text: input.text, status: 'complete', createdAt: new Date().toISOString() },
        { id: `answer-${sendRequests.length}`, role: 'assistant', text: answer, status: 'complete', createdAt: new Date().toISOString(), sources })
      return route.fulfill({ contentType: 'text/event-stream', body: `event: start\ndata: ${JSON.stringify({ business: input.business, web: input.web })}\n\nevent: delta\ndata: ${JSON.stringify({ text: answer })}\n\nevent: done\ndata: ${JSON.stringify({ status: 'complete', inputTokens: 25, outputTokens: 12, sources })}\n\n` })
    }
    if (path.endsWith('/conversations')) {
      if (method === 'POST') { const input = route.request().postDataJSON(); const c = { ...input, id: `conversation-${conversations.length}`, title: '新对话', revision: 1, updatedAt: new Date().toISOString(), messages: [] }; conversations.push(c); return route.fulfill({ json: c }) }
      return route.fulfill({ json: conversations.map(c => ({ ...c, messages: [] })) })
    }
    const i = conversations.findIndex(c => path.endsWith('/' + c.id))
    if (i >= 0) { if (method === 'DELETE') { conversations.splice(i, 1); return route.fulfill({ status: 204 }) }; return route.fulfill({ json: conversations[i] }) }
    return route.fulfill({ status: 404, json: { message: '会话不存在' } })
  })
  await page.setViewportSize({ width: 1520, height: 950 }); await page.goto('/'); await expect(page).toHaveTitle(/UPLM|UPTON|PLM/)
  const login = page.getByLabel('登录PLM'); await login.getByRole('textbox', { name: '账号' }).fill('ai-qa'); await login.getByRole('textbox', { name: '密码' }).fill('test-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: 'AI助手', exact: true }).click()
  const chat = page.getByRole('region', { name: 'AI助手', exact: true })
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: 'AI助手', exact: true }).locator('svg.lucide-bot')).toBeVisible()
  await expect(chat.getByRole('combobox', { name: '思考强度', exact: true })).toHaveCount(0)
  await expect(chat.getByText('今天需要了解什么？')).toBeVisible(); await expect(chat.getByRole('button', { name: '发送', exact: true })).toBeDisabled()
  await expect(chat.getByRole('checkbox', { name: '联网查询', exact: true })).toBeDisabled()
  await expect(chat.getByRole('button', { name: '服务配置', exact: true })).toHaveCount(0)
  await page.locator('.pdm-sidebar').getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('navigation', { name: '系统管理功能' }).getByRole('button', { name: 'AI服务', exact: true }).click()
  const settingsPanel = page.getByRole('region', { name: 'AI服务配置', exact: true })
  await settingsPanel.getByRole('button', { name: 'DeepSeek', exact: true }).click()
  const form = page.getByRole('dialog', { name: '配置AI服务', exact: true }).locator('.ai-provider-form')
  await expect(form.getByLabel('API基础地址')).toHaveValue('https://api.deepseek.com'); await expect(form.getByLabel('模型ID', { exact: true })).toHaveValue('deepseek-flash')
  await form.getByLabel('服务名称').fill('DeepSeek模拟验收'); await form.getByLabel('网络范围').selectOption('cloud')
  await form.getByLabel('API基础地址').fill('https://api.deepseek.com'); await form.getByLabel('API密钥').fill('mock-secret')
  await expect(form.getByLabel('API密钥')).toHaveAttribute('type', 'password'); await form.getByLabel('启用服务', { exact: true }).check()
  await expect(form.getByRole('combobox', { name: '思考强度', exact: true })).toBeDisabled()
  await form.getByRole('combobox', { name: '思考模式', exact: true }).selectOption({ label: '开启思考' })
  for (const effort of ['low', 'high', 'max']) {
    await form.getByRole('combobox', { name: '思考强度', exact: true }).selectOption(effort)
    await expect(form.getByRole('combobox', { name: '思考强度', exact: true })).toHaveValue(effort)
  }
  await page.setViewportSize({ width: 500, height: 900 })
  expect(await form.evaluate(el => el.scrollWidth <= el.clientWidth + 2)).toBe(true)
  await form.getByRole('combobox', { name: '思考强度', exact: true }).scrollIntoViewIfNeeded()
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-thinking-settings-mobile.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 1520, height: 950 })
  await form.getByRole('combobox', { name: '思考模式', exact: true }).selectOption({ label: '关闭（非思考）' })
  await expect(form.getByRole('combobox', { name: '思考强度', exact: true })).toBeDisabled()
  await form.getByRole('combobox', { name: '思考模式', exact: true }).selectOption({ label: '开启思考' })
  await form.getByRole('combobox', { name: '思考强度', exact: true }).selectOption('high')
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-thinking-settings-desktop.png'), animations: 'disabled' })
  await form.getByRole('button', { name: '保存', exact: true }).click(); await expect(form).toHaveCount(0)
  await settingsPanel.getByRole('button', { name: '工具测试', exact: true }).click(); await expect(settingsPanel.getByRole('status')).toContainText('验证通过')
  expect(settings.providers[0]?.models[0]).toMatchObject({ thinking: true, reasoningEffort: 'high' })
  await settingsPanel.getByRole('button', { name: '配置', exact: true }).click()
  await expect(form.getByRole('combobox', { name: '思考强度', exact: true })).toHaveValue('high')
  await expect(form.getByRole('combobox', { name: '思考强度', exact: true })).toBeEnabled()
  await form.getByLabel('允许工具调用').check(); await form.getByRole('button', { name: '保存', exact: true }).click(); await expect(form).toHaveCount(0)
  await settingsPanel.getByRole('combobox', { name: '联网服务', exact: true }).selectOption({ label: 'DeepSeek模拟验收' }); await settingsPanel.getByLabel('启用联网服务', { exact: true }).check()
  await expect(settingsPanel.getByLabel('每日上限')).toHaveValue('100'); await expect(settingsPanel.getByLabel('每月上限')).toHaveValue('1000')
  await settingsPanel.getByLabel('每轮上限').fill('2'); await settingsPanel.getByRole('button', { name: '保存', exact: true }).click()
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-settings-desktop.png'), animations: 'disabled' })
  await page.locator('.pdm-sidebar').getByRole('button', { name: 'AI助手', exact: true }).click()
  await chat.getByRole('button', { name: '刷新', exact: true }).click()
  const businessMode = chat.getByRole('checkbox', { name: '只读业务查询' })
  await expect(businessMode).toBeChecked()
  await businessMode.uncheck()
  await chat.getByRole('textbox', { name: '输入问题' }).fill('查询我有权限查看的项目，并列出计划交期。请说明当前对话模式。'); await chat.getByRole('button', { name: '发送', exact: true }).click()
  await expect(chat.getByText('模拟验收完成：当前为普通对话。')).toBeVisible(); expect(sendRequests).toHaveLength(1)
  await expect(chat.getByRole('button', { name: '发送', exact: true })).toHaveCSS('border-radius', '999px')
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-chat-desktop.png'), animations: 'disabled' })
  for (const width of [1703, 1000, 800]) {
    await page.setViewportSize({ width, height: 963 })
    await expect.poll(() => chat.evaluate(el => {
      const left = el.querySelector('.ai-history')!.getBoundingClientRect(), right = el.querySelector('.ai-chat')!.getBoundingClientRect()
      const children = [...el.querySelectorAll('.ai-history>header,.ai-history>input,.ai-history>nav,.ai-history header button')]
      return left.right <= right.left && children.every(child => { const r = child.getBoundingClientRect(); return r.left >= left.left && r.right <= left.right })
    })).toBe(true)
    await expect(chat.getByRole('button', { name: '新建对话', exact: true })).toHaveCSS('width', '80px')
    const refreshBox = await chat.getByRole('button', { name: '刷新', exact: true }).boundingBox(), newBox = await chat.getByRole('button', { name: '新建对话', exact: true }).boundingBox()
    expect(refreshBox!.x + refreshBox!.width).toBeLessThanOrEqual(newBox!.x); expect(refreshBox!.y).toBeCloseTo(newBox!.y, 0)
    const modelBox = await chat.getByRole('combobox', { name: '选择模型' }).boundingBox(), retryBox = await chat.getByRole('button', { name: '重新回答', exact: true }).boundingBox()
    expect(modelBox!.x + modelBox!.width).toBeLessThanOrEqual(retryBox!.x); expect(modelBox!.y).toBeCloseTo(retryBox!.y, 0)
    await chat.getByRole('searchbox', { name: '搜索对话' }).fill('不存在的对话')
    await expect(chat.getByText('暂无对话', { exact: true })).toBeVisible()
    await chat.getByRole('searchbox', { name: '搜索对话' }).fill('')
    await expect(chat.locator('.ai-history-item')).toHaveCount(1)
  }
  await page.setViewportSize({ width: 1703, height: 963 })
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-layout-fixed.png'), animations: 'disabled' })
  await chat.getByRole('button', { name: '新建对话', exact: true }).click(); await expect(chat.getByText('今天需要了解什么？')).toBeVisible()
  await chat.getByRole('navigation', { name: '历史对话' }).getByRole('button').first().click(); await expect(chat.getByText('模拟验收完成：当前为普通对话。')).toBeVisible()
  await chat.getByRole('checkbox', { name: '只读业务查询' }).check()
  await chat.getByRole('textbox', { name: '输入问题' }).fill('700016项目发布BOM了吗？'); await chat.getByRole('button', { name: '发送', exact: true }).click()
  await expect(chat.getByText('模拟验收完成：已查询BOM发布记录。')).toBeVisible(); expect(sendRequests[1]).toMatchObject({ business: true })
  await chat.getByText('可查询的内容与范围', { exact: true }).click(); await expect(chat.getByText(/联网查询：通过DeepSeek官方服务/)).toBeVisible()
  await chat.getByText('可查询的内容与范围', { exact: true }).click()
  await chat.getByRole('checkbox', { name: '联网查询', exact: true }).check(); await expect(chat.getByRole('checkbox', { name: '只读业务查询' })).not.toBeChecked()
  await expect(chat.getByText(/每轮最多 2 次/)).toBeVisible()
  await chat.getByRole('textbox', { name: '输入问题' }).fill('搜索DeepSeek官方公开文档'); await chat.getByRole('button', { name: '发送', exact: true }).click()
  await expect(chat.getByText('模拟验收完成：已搜索公开网页。')).toBeVisible(); expect(sendRequests[2]).toMatchObject({ web: true, business: false })
  const source = chat.getByRole('link', { name: /DeepSeek官方文档/ }); await expect(source).toHaveAttribute('href', 'https://api-docs.deepseek.com/zh-cn/guides/search/'); await expect(source).toHaveAttribute('rel', 'noopener noreferrer')
  await expect(chat.getByText(/今日 1\/100/)).toBeVisible(); await page.screenshot({ path: join(tmpdir(), 'pdm-ai-web-desktop.png'), animations: 'disabled' })
  await chat.getByRole('button', { name: '新建对话', exact: true }).click(); await chat.getByRole('navigation', { name: '历史对话' }).getByRole('button').first().click(); await expect(chat.getByRole('checkbox', { name: '联网查询', exact: true })).toBeChecked(); await expect(source).toBeVisible()
  await page.setViewportSize({ width: 500, height: 900 }); await expect(chat.getByRole('textbox', { name: '输入问题' })).toBeVisible()
  expect(await chat.evaluate(el => el.scrollWidth <= el.clientWidth + 2)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'pdm-ai-chat-narrow.png'), animations: 'disabled' })
  await chat.getByRole('checkbox', { name: '联网查询', exact: true }).uncheck(); canWeb = false; await chat.getByRole('button', { name: '刷新', exact: true }).click(); await expect(chat.getByRole('checkbox', { name: '联网查询', exact: true })).toBeDisabled()
  page.once('dialog', dialog => dialog.accept()); await chat.getByRole('button', { name: '删除对话', exact: true }).click(); await expect(chat.getByText('今天需要了解什么？')).toBeVisible(); await expect(chat.getByRole('navigation', { name: '历史对话' }).getByRole('button')).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})
import { samplePdf } from './fixtures/samplePdf'
import { budgetCategories, calculateBudgetRow, assessmentItemTotal, assessmentSum } from '../../src/projectBudget'
import { defaultProductionFlow } from '../../src/productionFlowSettings'
import type { ProjectApplication, ProjectApplicationEvent, ProjectApplicationInput } from '../../src/projectApplications'
import type { SaveWorkHours, WorkHoursView, WorkHoursManagement } from '../../src/workHours'

test('material tabs show text only and project navigation uses detail label over LAN HTTP', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/project-activities/mine', route => route.fulfill({ json: [] }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' } }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.setViewportSize({ width: 2043, height: 964 }); await page.goto('/'); await expect(page).toHaveTitle(/UPTON|UPLM|PLM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  const projectTabs = page.locator('.pdm-navigation-tabs')
  await expect(projectTabs.getByRole('tab', { name: '项目明细', exact: true })).toBeVisible()
  await expect(projectTabs.getByRole('tab', { name: '项目总览', exact: true })).toHaveCount(0)
  await projectTabs.getByRole('tab', { name: '项目明细', exact: true }).click()
  await expect(projectTabs.getByRole('tab', { name: '项目明细', exact: true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('[data-navigation-page="project-workbench"]')).toBeVisible()
  await projectTabs.screenshot({ path: testInfo.outputPath('project-detail-label.png') })
  await page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true }).click()
  const tabs = page.locator('.material-tabs > .el-tabs__header').first()
  const names = ['料品主档', '料品库存', '关联配置', '料品套件', 'BOM料号', '料号审批', '取号设置', '分类维护']
  await expect(tabs.locator('.material-tab-label')).toHaveCount(8); await expect(tabs.locator('.material-tab-label svg')).toHaveCount(0)
  expect(await tabs.locator('.material-tab-label').allTextContents()).toEqual(names)
  for (const name of ['分类维护', '料品主档']) { await tabs.getByRole('tab', { name, exact: true }).click(); await expect(tabs.getByRole('tab', { name, exact: true })).toHaveAttribute('aria-selected', 'true') }
  await tabs.screenshot({ path: testInfo.outputPath('material-tabs-text-only.png') })
  await page.setViewportSize({ width: 1280, height: 800 }); await expect(tabs.getByRole('tab', { name: '分类维护', exact: true })).toBeVisible()
  await tabs.screenshot({ path: testInfo.outputPath('material-tabs-text-only-compact.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

for (const mode of ['standard', 'stocked'] as const) test(`material toolbar ${mode} embeds capsule search without overlap over LAN HTTP`, async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/workbench**', route => route.fulfill({ json: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' } }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = [], requests: Array<{ query: string; brand: string }> = []
  let mutations = 0
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const materials = ['CKD', 'SMC'].map((brand, index) => ({ id: `toolbar-${index}`, materialCode: '0102001000' + index, name: `${brand}气缸`, specification: `MODEL-${index}`,
    brand, kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', isArchived: false, approvalStatus: 'Approved', syncStatus: 'Succeeded', u9SyncConfirmed: true, referenceCount: 0, model3DAttachmentCount: 0, documentAttachmentCount: 0 }))
  await page.route('**/api/standard-library/categories*', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-categories?*', route => route.fulfill({ json: [] }))
  const serve = async (route: import('@playwright/test').Route, stocked: boolean) => {
    if (route.request().method() !== 'GET') { mutations++; return route.fulfill({ status: 400, json: { title: '本次只验证搜索与刷新。' } }) }
    const url = new URL(route.request().url()), query = url.searchParams.get('query') ?? '', brand = url.searchParams.get('brand') ?? ''
    if (stocked === (mode === 'stocked')) requests.push({ query, brand })
    const items = materials.filter(item => (!brand || item.brand === brand) && (!query || `${item.name} ${item.materialCode} ${item.specification} ${item.brand}`.toLowerCase().includes(query.toLowerCase())))
      .map(material => ({ material, categories: [], coverImage: null, ...(stocked ? { snapshot: { materialId: material.id, plan: { enterpriseCode: '001', organizationCode: '7', materialCode: material.materialCode, safetyStockQuantity: 10, reorderQuantity: 20, isEffective: true }, stockQuantity: 15, inventorySyncedAt: '2026-11-07T01:00:00Z', isLowStock: false, lastError: null } } : {}) }))
    return route.fulfill({ json: { items, total: items.length, page: 1, pageSize: 50, lowStockCount: 0, scope: { organizationCode: '7' }, lastSuccessAt: '2026-11-07T01:00:00Z', lastError: null, canSynchronize: false, canManageSettings: false } })
  }
  await page.route('**/api/standard-library/materials?*', route => serve(route, false))
  await page.route('**/api/stocked-materials/**', route => serve(route, true))
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z',
    username: 'material-reader', displayName: '物料查阅人员', role: 'ProductionViewer',
    permissions: ['standard-library.view', ...(mode === 'stocked' ? ['stock.view'] : [])],
    primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司',
    accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }],
  } }))
  await page.setViewportSize({ width: 2043, height: 964 })
  await page.goto('/'); await expect(page).toHaveTitle(/UPTON|UPLM|PLM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '标准物料', exact: true }).click()
  if (mode === 'stocked') await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '常备件', exact: true }).click()
  else await expect(page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '常备件', exact: true })).toHaveCount(0)
  const panel = page.getByRole('region', { name: mode === 'stocked' ? '常备件' : '标准库', exact: true })
  const toolbar = panel.locator(mode === 'stocked' ? '.stocked-toolbar' : '.standard-library__toolbar').first()
  const shell = toolbar.locator('.pdm-search-field'), input = shell.getByRole('searchbox'), action = shell.getByRole('button', { name: '搜索', exact: true })
  const brand = toolbar.getByRole('combobox', { name: mode === 'stocked' ? '筛选常备件品牌' : '筛选标准物料品牌', exact: true })
  const rows = panel.locator(mode === 'stocked' ? '.stocked-table .el-table__body tbody tr' : '.material-list-table .el-table__body tbody tr')
  await expect(rows).toHaveCount(2); await expect(toolbar.getByRole('button').first()).toHaveText('刷新')
  const assertLayout = async () => {
    const bounds = await shell.evaluate(element => {
      const box = element.getBoundingClientRect(), input = element.querySelector('input')!, button = element.querySelector('button')!
      const field = input.getBoundingClientRect(), action = button.getBoundingClientRect(), style = getComputedStyle(button)
      const hit = document.elementFromPoint(field.left + 12, field.top + field.height / 2)
      return { box: { left: box.left, right: box.right, top: box.top, bottom: box.bottom }, field: { left: field.left, right: field.right },
        action: { left: action.left, right: action.right, top: action.top, bottom: action.bottom, height: action.height }, radius: parseFloat(style.borderTopLeftRadius), inputHit: hit === input }
    })
    expect(bounds.radius).toBeGreaterThanOrEqual(bounds.action.height / 2)
    expect(bounds.field.right).toBeLessThanOrEqual(bounds.action.left)
    expect(bounds.action.left).toBeGreaterThan(bounds.box.left); expect(bounds.action.right).toBeLessThanOrEqual(bounds.box.right)
    expect(bounds.action.top).toBeGreaterThanOrEqual(bounds.box.top); expect(bounds.action.bottom).toBeLessThanOrEqual(bounds.box.bottom)
    expect(bounds.inputHit).toBe(true)
    const brandBox = await brand.locator('..').boundingBox()
    expect(brandBox!.x + brandBox!.width).toBeLessThanOrEqual(bounds.box.left)
  }
  await assertLayout()
  await input.fill('气缸'); let count = requests.length; await action.click(); await expect.poll(() => requests.length).toBe(count + 1)
  expect(requests.at(-1)).toMatchObject({ query: '气缸' })
  await brand.click(); await page.getByRole('option', { name: 'CKD', exact: true }).click()
  count = requests.length; await input.fill('CKD'); await input.press('Enter'); await expect.poll(() => requests.length).toBe(count + 1)
  expect(requests.at(-1)).toEqual({ query: 'CKD', brand: 'CKD' }); await expect(rows).toHaveCount(1)
  await input.click(); const inputBox = (await input.boundingBox())!; await input.click({ position: { x: inputBox.width - 8, y: inputBox.height / 2 } }); await expect(input).toHaveValue('')
  count = requests.length; await action.click(); await expect.poll(() => requests.length).toBe(count + 1); expect(requests.at(-1)).toEqual({ query: '', brand: 'CKD' })
  count = requests.length; await toolbar.getByRole('button', { name: '刷新', exact: true }).click(); await expect.poll(() => requests.length).toBe(count + 1); expect(mutations).toBe(0)
  await page.screenshot({ path: testInfo.outputPath(`${mode}-toolbar-desktop.png`) })
  await toolbar.screenshot({ path: testInfo.outputPath(`${mode}-toolbar-detail.png`) })
  await page.setViewportSize({ width: 1280, height: 800 }); await assertLayout(); await page.screenshot({ path: testInfo.outputPath(`${mode}-toolbar-compact.png`) })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('published removed BOM remains searchable in removal history over LAN HTTP', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page); await mockBomHierarchySummary(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const project = { id: projectId, code: 'P700017-11', name: '移除历史验收', owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true,
    quantity: 1, serialNumbers: [], designers: ['admin'], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  const removed = { id: 'history-support', kind: 'Standard', sequence: 1, drawingNumber: '01020016699', name: 'T型支座', specification: 'SH12', brand: '美亚特', quantity: 4, unit: '001', revision: 'W1', complete: true }
  const kept = { ...removed, id: 'kept-part', sequence: 2, drawingNumber: 'KEEP-001', name: '保留物料', quantity: 1 }
  const versions = [1, 2].map(number => ({ id: 'history-version-' + number, projectId, kind: 'Standard', versionNumber: number, label: 'S-P700017-11-V0' + number,
    state: 'Released', items: number === 1 ? [removed, kept] : [kept], createdBy: 'admin', updatedBy: 'admin', createdAt: `2026-11-0${number}T00:00:00Z`, updatedAt: `2026-11-0${number}T00:00:00Z` }))
  const packages = versions.map((version, index) => ({ id: 'history-release-' + index, number: 'RP-P700017-11-20261106-000' + (index + 1), state: '已发布',
    scope: index ? 'StandardSupplement' : 'StandardFormal', standardBomSnapshot: version.items, nonStandardBomSnapshot: [], electricalBomSnapshot: [], standardBomVersionId: version.id,
    selectedBomItemIds: [], confirmedRemovedBomItemIds: index ? [removed.id] : [], steps: [], workflowVersion: 1, createsManufacturingBaseline: false, locksDocuments: false,
    wholeSetMultiplier: 1, createdAt: version.createdAt, publishedAt: version.createdAt }))
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/api/projects/*/boms/Standard**', route => route.fulfill({ json: [kept, { ...removed, manuallyExcluded: true, deletedAt: '2026-11-02' }] }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: versions }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: packages }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page); await page.getByRole('button', { name: 'BOM', exact: true }).click(); await page.getByRole('tab', { name: /^标准件/ }).click()
  const summary = page.locator('.pdm-bom-comparison-summary')
  await expect(summary.getByRole('button', { name: '已移除 0', exact: true })).toBeVisible()
  await summary.getByRole('button', { name: '历史已移除 1', exact: true }).click()
  const tabLayout = await summary.locator('button').evaluateAll(buttons => buttons.map(button => { const rect = button.getBoundingClientRect(); const parent = button.parentElement!.getBoundingClientRect(); return { left: rect.left, right: rect.right, top: rect.top, parentLeft: parent.left, parentRight: parent.right, scrollWidth: button.scrollWidth, clientWidth: button.clientWidth } }))
  expect(tabLayout.every((rect, index) => rect.scrollWidth <= rect.clientWidth + 1 && rect.left >= rect.parentLeft - 1 && rect.right <= rect.parentRight + 1
    && (index === 0 || rect.top !== tabLayout[index - 1]!.top || rect.left >= tabLayout[index - 1]!.right))).toBe(true)
  const table = page.getByRole('table', { name: '历史已移除物料', exact: true })
  await expect(table).toContainText('01020016699'); await expect(table).toContainText('T型支座'); await expect(table).toContainText('SH12')
  await expect(table).toContainText(packages[1]!.number); await expect(table).toContainText('2026/11/2')
  await expect(table.locator('tbody tr td:nth-child(6)')).toHaveText('4')
  await expect(table.locator('input,button')).toHaveCount(0)
  await expect(page).toHaveTitle(/UPTON|UPLM/)
  await page.screenshot({ path: testInfo.outputPath('removal-history-desktop.png') })
  await page.getByLabel('搜索BOM物料', { exact: true }).fill('不存在的料号'); await expect(table).toContainText('没有符合当前筛选条件')
  await page.getByLabel('搜索BOM物料', { exact: true }).fill('SH12'); await expect(table).toContainText('T型支座')
  const scopes = page.getByRole('group', { name: '移除记录范围' })
  await scopes.getByRole('button', { name: '本轮移除 0', exact: true }).click()
  await expect(page.getByRole('table', { name: '本轮已移除物料', exact: true })).toContainText('当前没有本轮已移除')
  await scopes.getByRole('button', { name: '历史已移除 1', exact: true }).click(); await expect(table).toContainText('T型支座')
  await page.setViewportSize({ width: 1280, height: 800 }); await page.screenshot({ path: testInfo.outputPath('removal-history-compact.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('standard library BOM attachments are read only for execution engineers over LAN HTTP',async({page},testInfo)=>{
  test.setTimeout(120_000)
  await page.setViewportSize({width:1959,height:1080})
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  await page.route('**/api/material-code/resolve',route=>route.fulfill({json:[]}))
  await page.route('**/*jelly*.html*',route=>new URL(route.request().url()).searchParams.has('import')?route.fallback():route.fulfill({contentType:'text/html',body:'<html><body></body></html>'}))
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message));page.on('console',message=>{if(message.type()==='error')errors.push(message.text())})
  const project={id:projectId,code:'LIB-FILE-PERM',name:'标准库附件权限验收',owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,
    quantity:1,serialNumbers:[],designers:['engineer'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const file={id:'existing-project-image',materialId:'scope',kind:'Document',fileName:'已有项目配图.jpg',versionNumber:0,fileLength:1,sha256:'A',uploadedBy:'engineer',uploadedAt:'2026-11-03',source:'项目上传',purpose:'配图'}
  const row={id:'library-part',summaryItemIds:['library-part'],summaryFingerprint:'part',kind:'Standard',sequence:1,drawingNumber:'02030000310',name:'标准库物料',specification:'QA',brand:'UPTON',unit:'001',revision:'W1',isComplete:true,quantity:1,files:[file]}
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}));await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}));await page.route('**/api/projects/*/release-packages',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/boms/Standard**',route=>route.fulfill({json:[row]}))
  await page.route('**/api/projects/*/bom-files/library-part',route=>route.fulfill({json:{files:[file],libraryUpdateAvailable:true,rowVersion:1,canEditFiles:false,isStandardLibraryMaterial:true}}))
  await page.route('**/api/projects/*/bom-files/library-part/existing-project-image/file?*',route=>route.fulfill({contentType:'image/png',body:Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aMsUAAAAASUVORK5CYII=','base64')}))
  await page.goto('/');const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件/}).click()
  await page.getByRole('button',{name:'02030000310 · 图纸附件',exact:true}).click()
  const dialog=page.getByRole('dialog',{name:'02030000310 · 图纸附件',exact:true})
  await expect(dialog).toContainText('当前为只读')
  await expect(dialog.getByLabel('上传项目附件',{exact:true})).toHaveCount(0)
  await expect(dialog.getByRole('button',{name:'移除',exact:true})).toHaveCount(0)
  await expect(dialog.getByRole('button',{name:'采用当前启用版本及资料',exact:true})).toHaveCount(0)
  await expect(dialog.getByRole('button',{name:'下载',exact:true})).toBeVisible()
  await expect(dialog).toContainText('已有项目配图.jpg')
  await dialog.getByRole('button',{name:'预览',exact:true}).click();await expect(dialog.getByAltText('附件预览',{exact:true})).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('engineer-library-files-readonly.png')})
  await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
})

test('BOM attachment indicators survive save reload and configured main rows over LAN HTTP',async({page},testInfo)=>{
  test.setTimeout(120_000)
  await page.setViewportSize({width:1959,height:1080})
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/material-code/resolve',route=>route.fulfill({json:[]}))
  const errors:string[]=[]
  page.on('pageerror',error=>errors.push(error.message))
  page.on('console',message=>{if(message.type()==='error')errors.push(message.text())})
  await page.route('**/*jelly*.html*',route=>new URL(route.request().url()).searchParams.has('import')?route.fallback():route.fulfill({contentType:'text/html',body:'<html><body></body></html>'}))
  const project={id:projectId,code:'BOM-FILES-QA',name:'附件保存提示验收',owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,
    quantity:1,serialNumbers:[],designers:[],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const file={id:'drawing',materialId:'material',kind:'Drawing2D',fileName:'安装图.pdf',versionNumber:1,fileLength:1,sha256:'A',uploadedBy:'admin',uploadedAt:'2026-11-04',source:'标准物料',purpose:'图纸'}
  let files=[file,{...file,id:'model',kind:'Model3D',fileName:'参考模型.step',purpose:'模型'}]
  let amount=2,saved=0
  const rows=()=>[{id:'file-part',summaryItemIds:['file-part'],summaryFingerprint:'part-'+saved,kind:'Standard',sequence:1,drawingNumber:'FILE-PART',name:'带附件物料',specification:'QA',brand:'UPTON',unit:'001',revision:'W1',isComplete:true,quantity:amount,files},
    {id:'file-main',summaryItemIds:['file-main'],summaryFingerprint:'main-'+saved,kind:'Standard',sequence:2,drawingNumber:'FILE-MAIN',name:'带附件配置主料',specification:'QA',brand:'UPTON',unit:'001',revision:'W1',isComplete:true,quantity:1,files:[file],
      relationAllocations:[{id:'allocation',name:'组合A',quantity:1,revisionId:'recipe',revisionVersion:1,groups:[]}]}]
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/release-packages',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/boms/Standard**',async route=>{
    if(route.request().method()==='PUT'){
      const input=route.request().postDataJSON();expect(input.summaryRows[0].values.quantity).toBe(3)
      amount=3;saved++;await route.fulfill({json:{items:rows(),draft:null}})
    }else await route.fulfill({json:rows()})
  })
  await page.route('**/api/projects/*/bom-files/file-*',route=>route.fulfill({json:{files:route.request().url().endsWith('file-main')?[file]:files,libraryUpdateAvailable:false,rowVersion:1,canEditFiles:true,isStandardLibraryMaterial:true}}))
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^标准件/}).click()
  const mainLink=page.getByRole('button',{name:'FILE-MAIN · 图纸附件',exact:true})
  const partLink=page.getByRole('button',{name:'FILE-PART · 图纸附件',exact:true})
  await expect(mainLink).toHaveText('查看（1）');await expect(partLink).toHaveText('查看（2）')
  await partLink.locator('..').locator('..').getByRole('button',{name:'编辑数量',exact:true}).click()
  const editor=page.getByLabel('内联编辑数量',{exact:true});await editor.fill('3');await editor.press('Enter')
  await page.locator('.pdm-bom-save-action').click()
  await expect.poll(()=>saved).toBe(1)
  await expect(partLink).toHaveText('查看（2）')
  await partLink.click()
  const dialog=page.getByRole('dialog',{name:'FILE-PART · 图纸附件',exact:true})
  await expect(dialog.getByRole('cell',{name:'安装图.pdf',exact:true})).toBeVisible()
  await expect(dialog.getByRole('cell',{name:'参考模型.step',exact:true})).toBeVisible()
  await dialog.getByRole('button',{name:'关闭',exact:true}).click()
  await page.screenshot({path:testInfo.outputPath('bom-attachment-after-save.png')})
  await page.getByRole('button',{name:'刷新',exact:true}).click()
  await expect(partLink).toHaveText('查看（2）')
  await mainLink.click()
  const mainDialog=page.getByRole('dialog',{name:'FILE-MAIN · 图纸附件',exact:true})
  await expect(mainDialog.getByRole('cell',{name:'安装图.pdf',exact:true})).toBeVisible()
  await mainDialog.getByRole('button',{name:'关闭',exact:true}).click()
  await page.setViewportSize({width:1200,height:900})
  await mainLink.scrollIntoViewIfNeeded();await expect(mainLink).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('bom-attachment-compact.png')})
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('flat BOM quantity saves four legacy halves as one total without allocation',async({page},testInfo)=>{
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  const project={id:projectId,code:'FLAT-QA',name:'汇总总数维护验证',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/release',isActive:true,quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','bom.electrical.edit','bom.mechanical.row.update','bom.electrical.row.update','bom.mechanical.row.delete','bom.electrical.row.delete','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',drawingNumber:'01021000173',name:'DLVC-L150',specification:'DLVC-L150',brand:'YHDA',quantity:1,unit:'001',revision:'W1',isComplete:true,source:'Auto',sourceDocumentId:'model',isPublishedInBom:true,bomPublishedVersion:'S-FLAT-V05'}
  const frozen=Array.from({length:4},(_,i)=>({...base,id:'flat-source-'+i,sequence:i+1,sourceInstancePath:'ASM/DLVC-'+i}))
  let row={...frozen[0]!,quantity:2,summaryItemIds:frozen.map(item=>item.id),summaryFingerprint:'before',displayRevision:'S-FLAT-V05'}
  let saves=0,rawReads=0
  await page.route('**/bom-baselines', r => r.fulfill({ json: [{ id: 'flat-baseline', label: 'BL-FLAT-001', projectId, standardBomVersionId: 'flat-version' }] }))
  await page.route('**/api/projects',r=>r.fulfill({json:[project]}));await page.route('**/api/projects/'+projectId,r=>r.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',r=>r.fulfill({json:[{id:'flat-version',projectId,kind:'Standard',versionNumber:5,label:'S-FLAT-V05',state:'Released',items:frozen,createdBy:'admin',createdAt:'2026-11-02',updatedBy:'admin',updatedAt:'2026-11-02'}]}))
  await page.route('**/api/projects/*/boms/Standard**',async r=>{
    if(r.request().method()==='PUT'){
      const body=r.request().postDataJSON();expect(body.summaryRows).toHaveLength(1);expect(body.summaryRows[0].values.quantity).toBe(4);expect(body.summaryRows[0].quantityAllocations).toBeUndefined();expect(body.summaryRows[0].itemIds).toEqual(frozen.map(item=>item.id))
      row={...row,quantity:4,summaryItemIds:[row.id],summaryFingerprint:'after'};saves++;await r.fulfill({json:{items:[row],draft:null}})
    }else{if(new URL(r.request().url()).searchParams.get('summary')!=='true')rawReads++;await r.fulfill({json:[row]})}
  })
  await page.route('**/api/material-code/resolve',r=>r.fulfill({json:[]}));await page.route('**/api/material-code/validate',r=>r.fulfill({json:[]}))
  await page.setViewportSize({width:1959,height:1080});await page.goto('/')
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  await page.setViewportSize({ width: 1718, height: 1018 })
  const toolbar = page.locator('.pdm-bom-selection-toolbar.is-category-bom')
  for (const category of ['标准件', '非标件', '电气件', '标准件']) {
    await page.getByRole('tab', { name: new RegExp('^' + category + '(?:\\s|（)') }).click()
    await expect(toolbar.getByRole('button', { name: '查看设置', exact: true })).toBeVisible()
    const baseline = await page.getByLabel('选择制造BOM基线').boundingBox()
    const version = await page.getByText('当前工作版', { exact: true }).boundingBox()
    expect(Math.abs(baseline!.y + baseline!.height / 2 - version!.y - version!.height / 2)).toBeLessThan(5)
    const bounds = await toolbar.evaluate(element => {
      const rect = element.getBoundingClientRect()
      const controls = Array.from(element.querySelectorAll<HTMLElement>(
        '.pdm-bom-filters > *, .pdm-bom-version-picker > button, .pdm-bom-selection-actions > button, .pdm-bom-operation-menu summary, .pdm-bom-publish-actions > button',
      )).filter(control => control.getClientRects().length).map(control => control.getBoundingClientRect())
      return { height: rect.height, right: rect.right, controls: controls.map(control => ({ bottom: control.bottom, right: control.right })) }
    })
    expect(bounds.height).toBeLessThanOrEqual(86)
    const filter = await toolbar.locator('.pdm-bom-filters').boundingBox()
    const actions = await toolbar.locator('.pdm-bom-selection-actions').boundingBox()
    expect(filter!.y).toBeLessThan(actions!.y)
    const compare = await toolbar.locator('.pdm-bom-release-picker-trigger').boundingBox()
    expect(bounds.right - compare!.x - compare!.width).toBeLessThan(12)
    const publish = await toolbar.getByRole('button', { name: '发布', exact: true }).boundingBox()
    expect(bounds.right - publish!.x - publish!.width).toBeLessThan(12)
    await expect(toolbar.locator('.pdm-bom-selection-actions > button').filter({ hasText: /^删除$/ })).toBeVisible()
    await expect(toolbar.getByRole('button', { name: '发布记录', exact: true })).toHaveCount(0)
  }
  await page.screenshot({ path: testInfo.outputPath('bom-two-toolbar-rows.png'), animations: 'disabled' })

  const beforeEditingReads=rawReads
  await page.getByRole('button',{name:'编辑数量',exact:true}).click()
  const warning=page.getByRole('dialog').filter({hasText:'已发布'})
  if(await warning.isVisible())await warning.getByRole('button',{name:/确认|继续/}).first().click()
  const input=page.getByRole('spinbutton',{name:'内联编辑数量',exact:true});await expect(input).toBeVisible();await input.fill('4');await input.press('Enter')
  await expect(page.locator('[aria-labelledby="pdm-summary-quantity-title"]')).toHaveCount(0)
  await expect(page.getByRole('button',{name:'编辑数量',exact:true})).toHaveText('4')
  expect(rawReads).toBe(beforeEditingReads)
  await page.locator('.pdm-bom-save-action').click();await expect.poll(()=>saves).toBe(1)
  await expect(page.getByRole('button',{name:'编辑数量',exact:true})).toHaveText('4');expect(frozen.map(item=>item.quantity)).toEqual([1,1,1,1]);expectNoRuntimeErrors(errors)
  await page.screenshot({path:testInfo.outputPath('flat-total-four.png'),animations:'disabled'})
})

test('one configuration per fold and themed arrows with explicit quantity confirmation',async({page},testInfo)=>{
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  const project={id:projectId,code:'CONFIG-QA',name:'配置分栏与联动确认',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/release',isActive:true,quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','bom.electrical.edit','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',quantity:1,unit:'001',revision:'W1',isComplete:true,brand:'UPTON',specification:'MODEL',source:'Manual'}
  const allocation=(id:string,name:string,code:string,quantity=1,ratio=1)=>({id,name,quantity,revisionId:'motor-rule',revisionVersion:1,groups:[{groupId:'drive',groupName:'驱动器',optionIds:[code],confirmNoAccessory:false,options:[{optionId:code,materialCode:code,materialName:code,unitCode:'001',quantityMode:0,quantityPerSet:ratio,quantity:quantity*ratio}]}]})
  const a=allocation('allocation-a','组合A','DRIVE-X',1,2),b=allocation('allocation-b','组合B','DRIVE-Y')
  const main={...base,id:'motor',sequence:1,drawingNumber:'MOTOR',name:'伺服电机',quantity:2,isPublishedInBom:true,bomPublishedVersion:'S-CONFIG-V07',relationAllocations:[a,b]}
  const x={...base,id:'drive-x',sequence:2,drawingNumber:'DRIVE-X',name:'驱动器X',quantity:2,source:'MaterialRelation',relationMainBomItemId:'motor',isPublishedInBom:true,bomPublishedVersion:'S-CONFIG-V07'}
  const y={...x,id:'drive-y',sequence:3,drawingNumber:'DRIVE-Y',name:'驱动器Y',quantity:1}
  const new1={...base,id:'new-motor-a',sequence:4,drawingNumber:'MOTOR',name:'伺服电机',quantity:2,isPublishedInBom:false}
  const new2={...new1,id:'new-motor-b',sequence:5,quantity:3}
  const ka={...allocation('kit-a','组合A','PANEL-X'),revisionId:'kit-rule'},kb={...allocation('kit-b','组合B','PANEL-Y'),revisionId:'kit-rule'}
  const kit={...base,id:'kit-base',sequence:6,drawingNumber:'KIT-BASE',name:'套件基础件',quantity:2,source:'EngineeringKit',engineeringKitId:'kit',engineeringKitReferenceId:'kit-reference',engineeringKitRevisionId:'kit-v1',engineeringKitCode:'UKIT-QA',engineeringKitVersionNumber:1,engineeringKitComponentId:'component',engineeringKitRelationAllocations:[ka,kb],isPublishedInBom:false}
  const panels=['PANEL-X','PANEL-Y'].map((code,i)=>({...base,id:'panel-'+i,sequence:7+i,drawingNumber:code,name:code,relationMainBomItemId:'kit-reference',source:'MaterialRelation',isPublishedInBom:false}))
  let rows:any[]=[main,x,y,new1,new2,kit,...panels],planned:any[]=rows, saves=0, previews=0
  const summary=()=>rows.filter(row=>row.id!=='new-motor-b').map(row=>({...row,quantity:row.id==='new-motor-a'?5:row.quantity,summaryItemIds:row.id==='new-motor-a'?['new-motor-a','new-motor-b']:[row.id],summaryFingerprint:'f-'+row.id}))
  const option=(code:string,ratio=1)=>({id:code,materialId:code,materialCode:code,materialName:code,materialKind:1,unitCode:'001',quantityMode:0,quantityPerSet:ratio,isDefault:false,sortOrder:1})
  const check=(id:string,quantity:number,selected:string[],allocations:any[]=[])=>({mainBomItemId:id,mainMaterialCode:'MOTOR',mainMaterialName:'伺服电机',mainQuantity:quantity,templateId:'template',revisionId:'motor-rule',revisionVersion:1,isComplete:!!selected.length,allocations,
    groups:[{groupId:'drive',groupName:'驱动器',isRequired:true,selectionMode:0,maxSelection:1,isComplete:!!selected.length,status:selected.length?'已选配':'待核对',expectedQuantity:3,actualQuantity:3,selectedOptionIds:selected,reviewDecision:selected.length?0:null,accessoryBomItemIds:{'DRIVE-X':'drive-x','DRIVE-Y':'drive-y'},options:[option('DRIVE-X',2),option('DRIVE-Y')]}]})
  await page.route('**/api/projects',r=>r.fulfill({json:[project]}));await page.route('**/api/projects/'+projectId,r=>r.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',r=>r.fulfill({json:[{id:'configuration-version',projectId,kind:'Standard',versionNumber:7,label:'S-CONFIG-V07',state:'Released',items:[main,x,y],createdBy:'admin',createdAt:'2026-11-02',updatedBy:'admin',updatedAt:'2026-11-02'}]}))
  await page.route('**/api/projects/*/boms/Standard**',async r=>{if(r.request().method()==='PUT'){const body=r.request().postDataJSON();expect(body.configurationQuantities).toEqual([{members:[{mainBomItemId:'motor',allocationId:'allocation-a'}],quantity:3,expectedQuantity:1,confirmed:true,confirmationToken:'qa-confirmation'}]);rows=planned;saves++;await r.fulfill({json:{items:summary(),draft:null}})}else await r.fulfill({json:summary()})})
  await page.route('**/api/engineering-kits?**',r=>r.fulfill({json:[{id:'kit',code:'UKIT-QA',name:'HMI套件',model:'KIT-MODEL',brand:'UPTON',isActive:true,revisions:[{id:'kit-v1',versionNumber:1,state:'Released',components:[{id:'component',materialCode:'KIT-BASE',materialName:'套件基础件',quantity:1,unit:'001'}]}]}]}))
  await page.route('**/api/material-code/resolve',r=>r.fulfill({json:[]}));await page.route('**/api/material-code/validate',r=>r.fulfill({json:[]}))
  await page.route('**/api/material-relations/projects/*/completeness**',r=>r.fulfill({json:{projectId,isComplete:false,mainMaterialCount:3,incompleteGroupCount:2,mainMaterials:[check('motor',saves?4:2,['DRIVE-X','DRIVE-Y'],saves?[{...a,quantity:3},b]:[a,b]),check('new-motor-a',2,[]),check('new-motor-b',3,[])]}}))
  await page.route('**/api/material-relations/projects/*/quantity-preview',async r=>{const change=r.request().postDataJSON()[0];expect(change.quantity).toBe(3);previews++;planned=rows.map(row=>row.id==='motor'?{...row,quantity:4,relationAllocations:[{...a,quantity:3},b]}:row.id==='drive-x'?{...row,quantity:6}:row);await r.fulfill({json:{confirmationToken:'qa-confirmation',changes:[{bomItemId:'motor',materialCode:'MOTOR',materialName:'伺服电机',before:2,after:4,isAccessory:false,unit:'001'},{bomItemId:'drive-x',materialCode:'DRIVE-X',materialName:'驱动器X',before:2,after:6,isAccessory:true,unit:'001'}],items:planned}})})
  await page.setViewportSize({width:1959,height:1080});await page.goto('/')
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  const motorA=page.locator('tr.pdm-bom-relation-group[data-configuration="组合A"]').filter({hasText:'MOTOR'}), motorB=page.locator('tr.pdm-bom-relation-group[data-configuration="组合B"]').filter({hasText:'MOTOR'})
  await expect(motorA).toContainText('S-CONFIG-V07');await expect(motorB).toContainText('S-CONFIG-V07')
  const pending=page.locator('tr[data-configuration="待选配"]').filter({hasText:'MOTOR'});await expect(pending).toContainText('未发布');await expect(pending.getByRole('button',{name:/修改配置数量/})).toHaveText('5')
  const kits=page.locator('tr.pdm-bom-kit-group').filter({hasText:'UKIT-QA'});await expect(kits).toHaveCount(2)
  const arrow=motorA.getByRole('button',{name:'展开配套 MOTOR',exact:true});await expect(arrow).toHaveText('▶')
  const style=await arrow.evaluate(element=>{const el=element as HTMLElement;const probe=document.createElement('span');probe.style.color='var(--pdm-theme-accent)';el.parentElement!.appendChild(probe);const result={color:getComputedStyle(el).color,expected:getComputedStyle(probe).color,border:getComputedStyle(el).borderTopWidth,shadow:getComputedStyle(el).boxShadow};probe.remove();return result})
  expect(style.color).toBe(style.expected);expect(style.border).toBe('0px');expect(style.shadow).toBe('none')
  await arrow.click();await expect(motorA.getByRole('button',{name:'折叠配套 MOTOR',exact:true})).toHaveAttribute('aria-expanded','true')
  const contents=await motorA.evaluate(element=>{let row=element.nextElementSibling;let text='';while(row?.classList.contains('is-group-child')){text+=row.textContent;row=row.nextElementSibling}return text});expect(contents).toContain('DRIVE-X');expect(contents).not.toContain('DRIVE-Y')
  const edit=async()=>{await motorA.getByRole('button',{name:'修改配置数量 MOTOR 组合A',exact:true}).click();const input=page.getByRole('spinbutton',{name:'配置汇总数量',exact:true});await input.fill('3');await input.press('Enter');await expect(page.getByRole('dialog',{name:'确认主料与配件同步修改',exact:true})).toBeVisible()}
  await edit();let dialog=page.getByRole('dialog',{name:'确认主料与配件同步修改',exact:true});await expect(dialog).toContainText('驱动器X');await dialog.getByRole('button',{name:'取消',exact:true}).click();await expect(motorA.getByRole('button',{name:'修改配置数量 MOTOR 组合A',exact:true})).toHaveText('1');expect(saves).toBe(0)
  await edit();dialog=page.getByRole('dialog',{name:'确认主料与配件同步修改',exact:true});await page.screenshot({path:testInfo.outputPath('quantity-confirmation.png'),animations:'disabled'});await dialog.getByRole('button',{name:'确认同步修改',exact:true}).click()
  await expect(motorA.getByRole('button',{name:'修改配置数量 MOTOR 组合A',exact:true})).toHaveText('3');await expect(motorB.getByRole('button',{name:'修改配置数量 MOTOR 组合B',exact:true})).toHaveText('1');await expect(pending.getByRole('button',{name:/修改配置数量/})).toHaveText('5')
  await page.locator('.pdm-bom-save-action').click();await expect.poll(()=>saves).toBe(1);await expect(motorA.getByRole('button',{name:'修改配置数量 MOTOR 组合A',exact:true})).toHaveText('3');expect(previews).toBe(2);expectNoRuntimeErrors(errors)
  await page.screenshot({path:testInfo.outputPath('one-configuration-per-fold.png'),animations:'disabled'});await page.setViewportSize({width:1366,height:900});await page.screenshot({path:testInfo.outputPath('configuration-compact.png'),animations:'disabled'})
})

test('BOM top entry and repeated kits keep new sources unpublished', async ({page},testInfo) => {
  test.setTimeout(60_000)
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const project={id:projectId,code:'ADDITIONS-QA',name:'新增与发布来源验证',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/release',isActive:true,quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',quantity:1,unit:'001',revision:'W1',isComplete:true,brand:'UPTON',specification:'MODEL'}
  const old={...base,id:'published-ordinary',sequence:1,drawingNumber:'PUB-MAIN',name:'已发布主料'}
  const kitChild={...base,id:'published-kit',sequence:2,drawingNumber:'KIT-PART',name:'套件子料',source:'EngineeringKit',engineeringKitId:'kit-qa',engineeringKitReferenceId:'old-ref',engineeringKitRevisionId:'kit-r1',engineeringKitCode:'UKIT-QA',engineeringKitVersionNumber:1,engineeringKitComponentId:'component'}
  const rows=[old,kitChild,...[1,2,3].map(i=>({...kitChild,id:'new-kit-'+i,sequence:i+2,engineeringKitReferenceId:'new-ref-'+i}))].map(row=>({...row,summaryItemIds:[row.id],summaryFingerprint:'f-'+row.id}))
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/boms/Standard**',route=>route.fulfill({json:rows}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[{id:'published-bom',projectId,kind:'Standard',versionNumber:7,label:'S-QA-V07',state:'Released',items:[old,kitChild],createdBy:'admin',createdAt:'2026-11-02',updatedBy:'admin',updatedAt:'2026-11-02'}]}))
  await page.route('**/api/engineering-kits?**',route=>route.fulfill({json:[{id:'kit-qa',code:'UKIT-QA',name:'安装套件',model:'KIT-MODEL',brand:'UPTON',isActive:true,revisions:[{id:'kit-r1',versionNumber:1,state:'Released',components:[{id:'component',materialCode:'KIT-PART',materialName:'套件子料',quantity:1,unit:'001'}]}]}]}))
  await page.route('**/api/material-code/resolve',route=>route.fulfill({json:[]}))
  await page.route('**/api/material-code/validate',route=>route.fulfill({json:[]}))
  await page.route('**/api/materials/match**',route=>route.fulfill({json:[{id:'master',materialCode:old.drawingNumber,name:old.name,unitCode:'001',kind:'Standard',approvalStatus:'Approved',brand:'UPTON',specification:'MODEL'}]}))
  await page.setViewportSize({width:1959,height:1080});await page.goto('/')
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  await expect(page.locator('.pdm-bom-table tbody tr').first()).toHaveClass(/is-quick-entry/)
  const kitGroups=page.locator('.pdm-bom-kit-group')
  await expect(kitGroups).toHaveCount(2)
  await expect(kitGroups.first()).toContainText('1 套')
  await expect(kitGroups.first()).toContainText('S-QA-V07')
  await expect(kitGroups.last()).toContainText('3 套')
  await expect(kitGroups.last()).toContainText('未发布')
  for(const group of await kitGroups.all())await group.getByRole('button',{name:'展开套件 UKIT-QA',exact:true}).click()
  const kitChildren=page.locator('tr.is-group-child').filter({hasText:'KIT-PART'})
  await expect(kitChildren).toHaveCount(2)
  const childCode = kitChildren.first().locator('.pdm-bom-code-text')
  await expect(childCode).not.toHaveCSS('background-color', 'rgba(0, 0, 0, 0)')
  expect(await childCode.evaluate(code => {
    const cell = code.closest('td')!
    return code.getBoundingClientRect().width < cell.getBoundingClientRect().width
      && getComputedStyle(code).backgroundColor !== getComputedStyle(cell).backgroundColor
  })).toBe(true)
  await expect(kitChildren.first()).toContainText('S-QA-V07')
  await expect(kitChildren.last()).toContainText('未发布')
  for(const group of await kitGroups.all())await group.getByRole('button',{name:'折叠套件 UKIT-QA',exact:true}).click()
  for(let i=0;i<2;i++){const input=page.locator('tr.is-quick-entry input[aria-label="物料编码"]');await input.fill('PUB-MAIN');await input.press('Tab');await expect(page.locator('tr.is-inserted-row')).toHaveCount(1)}
  await expect(page.locator('tr.is-inserted-row')).toContainText('未发布')
  await expect(page.locator('tr.is-inserted-row input[aria-label="数量"]')).toHaveValue('2')
  await expect(page.locator('tr').filter({has:page.getByRole('button',{name:'编辑物料编码',exact:true}).filter({hasText:'PUB-MAIN'})}).getByRole('button',{name:'编辑数量',exact:true})).toHaveText('1')
  await page.screenshot({path:testInfo.outputPath('new-sources-unpublished.png'),animations:'disabled'})
  expectNoRuntimeErrors(errors)
})

test('counted BOM keeps released one and changes pending configuration total to two', async ({page}) => {
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const project={id:projectId,code:'INTEGER-QA',name:'已发布1与新增2验证',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/release',isActive:true,quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',drawingNumber:'COUNT-MOTOR',name:'伺服电机',quantity:1,unit:'001',revision:'W1',isComplete:true,source:'Manual',specification:'MOTOR-MODEL',brand:'UPTON'}
  let instances=[{...base,id:'old-count-main',sequence:1},{...base,id:'new-count-main',sequence:2}]
  const summary=()=>({...instances[0],quantity:instances.reduce((sum,item)=>sum+item.quantity,0),summaryItemIds:instances.map(item=>item.id),summaryFingerprint:'count-v1'})
  const group={groupId:'drive',groupName:'驱动器',isRequired:true,selectionMode:'Single',maxSelection:1,isComplete:true,status:'已选配',expectedQuantity:1,actualQuantity:1,selectedOptionIds:['option'],reviewDecision:'Selected',options:[{id:'option',materialId:'acc',materialCode:'COUNT-ACC',materialName:'驱动器',materialKind:'Standard',unitCode:'001',quantityMode:'PerMainQuantity',quantityPerSet:1,isDefault:false,sortOrder:1}]}
  const completeness=()=>({projectId,isComplete:false,mainMaterialCount:2,incompleteGroupCount:1,mainMaterials:instances.map((item,index)=>({mainBomItemId:item.id,mainMaterialCode:item.drawingNumber,mainMaterialName:item.name,mainQuantity:item.quantity,bomSequence:item.sequence,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:index===0,groups:[index===0?group:{...group,isComplete:false,status:'待核对',expectedQuantity:0,actualQuantity:0,selectedOptionIds:[],reviewDecision:null}]}))})
  let saves=0
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[{id:'integer-release',projectId,kind:'Standard',versionNumber:7,label:'S-INTEGER-V07',state:'Released',items:[{...base,id:'old-count-main',sequence:1}],createdBy:'admin',createdAt:'2026-11-02',updatedBy:'admin',updatedAt:'2026-11-02'}]}))
  await page.route('**/api/projects/*/boms/Standard**',async route=>{
    if(route.request().method()==='PUT'){
      const body=route.request().postDataJSON()
      expect(body.configurationQuantities).toEqual([{members:[{mainBomItemId:'new-count-main'}],quantity:2,expectedQuantity:1,confirmed:true,confirmationToken:'count-confirmation'}])
      expect(body.summaryRows?.some((row:any)=>row.quantityAllocations)).toBeFalsy()
      instances=instances.map(item=>({...item,quantity:item.id==='new-count-main'?2:1}));saves++
      await route.fulfill({json:{items:[summary()],draft:null}})
    }else await route.fulfill({json:new URL(route.request().url()).searchParams.get('summary')==='true'?[summary()]:instances})
  })
  await page.route('**/api/material-code/resolve',route=>route.fulfill({json:[]}))
  await page.route('**/api/material-code/validate',route=>route.fulfill({json:[]}))
  await page.route('**/api/material-relations/projects/*/completeness**',route=>route.fulfill({json:completeness()}))
  await page.route('**/api/material-relations/projects/*/quantity-preview',route=>{
    expect(route.request().postDataJSON()[0].quantity).toBe(2)
    return route.fulfill({json:{confirmationToken:'count-confirmation',changes:[{bomItemId:'new-count-main',materialCode:'COUNT-MOTOR',materialName:'伺服电机',before:1,after:2,isAccessory:false,unit:'001'}],items:instances.map(item=>({...item,quantity:item.id==='new-count-main'?2:1}))}})
  })
  await page.setViewportSize({width:1959,height:1080});await page.goto('/')
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  await page.getByRole('button',{name:'修改配置数量 COUNT-MOTOR 待选配',exact:true}).click()
  const inline=page.getByRole('spinbutton',{name:'配置汇总数量',exact:true})
  await inline.fill('2');await inline.press('Enter')
  const dialog=page.getByRole('dialog',{name:'确认主料与配件同步修改',exact:true})
  await expect(dialog).toBeVisible()
  await expect(page.getByRole('dialog',{name:'分配汇总数量到结构位置'})).toHaveCount(0)
  await dialog.getByRole('button',{name:'确认同步修改',exact:true}).click()
  await page.locator('.pdm-bom-save-action').click();await expect.poll(()=>saves).toBe(1)
  expect(instances.map(item=>item.quantity)).toEqual([1,2])
  await page.locator('.pdm-bom-relation-action').click()
  const mains=page.locator('.pdm-material-relation-main-table tbody tr')
  await expect(mains).toHaveCount(2);await expect(mains.nth(0)).toContainText('1 个');await expect(mains.nth(0)).toContainText('已核对')
  await expect(mains.nth(1)).toContainText('2 个');await expect(mains.nth(1)).toContainText('待核对')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
  await page.screenshot({path:join(tmpdir(),'pdm-integer-quantity-20261103','integer-allocation.png'),animations:'disabled'})
})

test('BOM parent rows collapse by default and one main can allocate two accessory combinations', async ({page}) => {
  await mockPlanCompanionPanels(page);await mockBomHierarchySummary(page)
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const project={id:projectId,code:'ALLOCATION-QA',name:'组合选配验证',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/release',isActive:true,
    quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',quantity:2,unit:'001',revision:'W1',isComplete:true,brand:'UPTON',specification:'MODEL'}
  const rows=[{...base,id:'allocation-main',sequence:1,drawingNumber:'MOTOR',name:'选配主料'},
    {...base,id:'allocation-accessory',sequence:2,drawingNumber:'OLD-ACC',name:'原配件',source:'MaterialRelation',relationMainBomItemId:'allocation-main'},
    {...base,id:'allocation-kit-child',sequence:3,drawingNumber:'KIT-CHILD',name:'套件内部零件',quantity:6,source:'EngineeringKit',engineeringKitReferenceId:'allocation-kit',engineeringKitId:'kit-meta',engineeringKitCode:'UKIT-QA',engineeringKitRevisionId:'kit-rev',engineeringKitVersionNumber:1,engineeringKitComponentId:'kit-component'}]
    .map(row=>({...row,summaryItemIds:[row.id],summaryFingerprint:row.id}))
  const options=['A','B'].map(id=>({id:'option-'+id,materialId:'material-'+id,materialCode:'ACC-'+id,materialName:'配件'+id,materialKind:'Standard',unitCode:'001',quantityMode:'PerMainQuantity',quantityPerSet:1,isDefault:false,sortOrder:1}))
  const group={groupId:'drive-group',groupName:'驱动器',isRequired:true,selectionMode:'Single',maxSelection:1,isComplete:false,status:'待核对',expectedQuantity:0,actualQuantity:0,selectedOptionIds:[],options}
  const result={projectId,isComplete:false,mainMaterialCount:1,incompleteGroupCount:1,mainMaterials:[{mainBomItemId:'allocation-main',mainMaterialCode:'MOTOR',mainMaterialName:'选配主料',mainQuantity:2,bomSequence:1,templateId:'template',revisionId:'revision',revisionVersion:1,isComplete:false,groups:[group]}]}
  let saved=false
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[{id:'allocation-bom-released',projectId,kind:'Standard',versionNumber:2,label:'S-ALLOCATION-V02',state:'Released',items:rows,createdBy:'admin',createdAt:'2026-11-01',updatedBy:'admin',updatedAt:'2026-11-01'}]}))
  await page.route('**/api/projects/*/boms/Standard**',route=>route.fulfill({json:rows}))
  await page.route('**/api/material-code/resolve',route=>route.fulfill({json:[]}))
  await page.route('**/api/material-code/validate',route=>route.fulfill({json:[]}))
  await page.route('**/api/engineering-kits**',route=>route.fulfill({json:[{id:'kit-meta',code:'UKIT-QA',name:'完整套件名称',model:'KIT-MODEL',brand:'套件品牌',description:'整套安装备注',isActive:true,currentReleasedRevisionId:'kit-rev',revisions:[{id:'kit-rev',versionNumber:1,state:'Released',components:[{id:'kit-component',quantity:3}]}]}]}))
  await page.route('**/api/material-relations/projects/*/completeness**',route=>route.fulfill({json:result}))
  await page.route('**/api/material-relations/projects/*/apply',async route=>{
    const main=route.request().postDataJSON().mainMaterials[0]
    expect(main.allocations.map((item:{quantity:number})=>item.quantity)).toEqual([1,1])
    expect(main.allocations.map((item:{choices:Array<{optionIds:string[]}>})=>item.choices[0].optionIds)).toEqual([['option-A'],['option-B']])
    saved=true;await route.fulfill({json:result})
  })
  await page.setViewportSize({width:1959,height:1080});await page.goto('/')
  await expect(page).toHaveTitle(/PLM/)
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  await expect(page.getByRole('button',{name:'展开配套 MOTOR',exact:true})).toHaveAttribute('aria-expanded','false')
  await expect(page.locator('.pdm-bom-table')).not.toContainText('套件内部零件')
  const kit=page.locator('.pdm-bom-kit-group').filter({hasText:'UKIT-QA'})
  await expect(kit).toContainText('完整套件名称');await expect(kit).toContainText('KIT-MODEL');await expect(kit).toContainText('套件品牌');await expect(kit).toContainText('整套安装备注');await expect(kit).toContainText('2 套')
  await expect(kit).toContainText('S-ALLOCATION-V02');await expect(kit).toContainText('套件 V01')
  const code=kit.locator('.pdm-bom-code-content .pdm-bom-cell-value')
  expect(await code.evaluate(element=>getComputedStyle(element).textAlign)).toBe('center')
  expect(await kit.locator('.pdm-bom-structure-toggle').evaluate(element=>getComputedStyle(element).borderTopWidth)).toBe('0px')
  await page.screenshot({path:join(tmpdir(),'uplm-bom-allocations-20261103','collapsed-parent-rows.png'),animations:'disabled'})
  await page.getByRole('button',{name:'展开套件 UKIT-QA',exact:true}).click();await expect(page.locator('.pdm-bom-table')).toContainText('套件内部零件')
  await page.locator('.pdm-bom-relation-action').click()
  await page.getByLabel('选择关联物料 ACC-A',{exact:true}).check()
  await page.getByRole('button',{name:'拆分组合',exact:true}).click()
  await expect(page.getByRole('navigation',{name:'主料配置组合'}).getByRole('button',{name:'组合A · 1',exact:true})).toBeVisible()
  await expect(page.getByRole('navigation',{name:'主料配置组合'}).getByRole('button',{name:'组合B · 1',exact:true})).toBeVisible()
  await expect(page.getByLabel('组合分配数量',{exact:true})).toHaveValue('1')
  await page.getByLabel('选择关联物料 ACC-B',{exact:true}).check()
  await page.getByLabel('组合名称',{exact:true}).fill('组合乙')
  await page.screenshot({path:join(tmpdir(),'uplm-bom-allocations-20261103','allocation-editor.png'),animations:'disabled'})
  await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
  await page.setViewportSize({width:1366,height:900});await page.screenshot({path:join(tmpdir(),'uplm-bom-allocations-20261103','allocation-editor-compact.png'),animations:'disabled'})
  await page.getByRole('button',{name:'保存核对结果',exact:true}).click();await expect.poll(()=>saved).toBe(true)
})

test('BOM duplicate additions merge and locate while shared accessories and kits collapse under their owners', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  const errors: string[]=[]
  page.on('pageerror',error=>errors.push(error.message))
  await page.addInitScript(()=>{window.setInterval=(()=>0) as unknown as typeof window.setInterval})
  const project={id:projectId,code:'GROUP-QA',name:'BOM配套分组验证',owner:'admin',vaultLocation:'D:/qa',releaseLocation:'D:/qa-release',isActive:true,
    quantity:1,serialNumbers:[],designers:['admin'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const base={projectId,kind:'Standard',quantity:2,unit:'001',revision:'W1',isComplete:true,brand:'UPTON',specification:'MODEL'}
  let rows=[{...base,id:'group-main-a',sequence:1,drawingNumber:'MAIN-A',name:'电机甲'},
    {...base,id:'group-main-b',sequence:2,drawingNumber:'MAIN-B',name:'电机乙'},
    {...base,id:'group-acc-a',sequence:3,drawingNumber:'SHARED',name:'共用配件甲',source:'MaterialRelation',relationMainBomItemId:'group-main-a'},
    {...base,id:'group-acc-b',sequence:4,drawingNumber:'SHARED',name:'共用配件乙',source:'MaterialRelation',relationMainBomItemId:'group-main-b'},
    {...base,id:'group-kit-a',sequence:5,drawingNumber:'PART-A',name:'套件子料甲',source:'EngineeringKit',engineeringKitReferenceId:'group-kit',engineeringKitCode:'UKIT-QA',engineeringKitVersionNumber:2},
    {...base,id:'group-kit-b',sequence:6,drawingNumber:'PART-B',name:'套件子料乙',source:'EngineeringKit',engineeringKitReferenceId:'group-kit',engineeringKitCode:'UKIT-QA',engineeringKitVersionNumber:2}]
    .map(row=>({...row,summaryItemIds:[row.id],summaryFingerprint:'group-'+row.id}))
  let saves=0
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/boms/Standard**',async route=>{
    if(route.request().method()==='PUT'){
      const body=route.request().postDataJSON()
      expect(body.items).toEqual([])
      expect(body.summaryRows).toHaveLength(1)
      expect(body.summaryRows[0].itemIds).toEqual(['group-main-a'])
      expect(body.summaryRows[0].fields).toEqual(['quantity'])
      expect(body.summaryRows[0].values.quantity).toBe(3)
      rows=rows.map(row=>row.id==='group-main-a'?{...row,quantity:3}:row)
      saves++;await route.fulfill({json:{items:rows,draft:null}})
    }else await route.fulfill({json:rows})
  })
  await page.route('**/api/material-code/resolve', route=>route.fulfill({json:[]}))
  await page.route('**/api/material-code/validate', route=>route.fulfill({json:[]}))
  await page.route('**/api/materials/match**',route=>route.fulfill({json:[{id:'group-master',materialCode:'MAIN-A',name:'电机甲',unitCode:'001',kind:'Standard',approvalStatus:'Approved',specification:'MODEL',brand:'UPTON'}]}))
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM/)
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page)
  await page.getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  const codes=()=>page.locator('.pdm-bom-table tr.pdm-bom-relation-group .pdm-bom-code-content .pdm-bom-cell-value, .pdm-bom-table tr[data-row-index]:not(.is-quick-entry) .pdm-bom-code-content .pdm-bom-cell-value, .pdm-bom-table tr[data-row-index]:not(.is-quick-entry) [aria-label="编辑物料编码"]').allTextContents()
  await expect.poll(codes).toEqual(['MAIN-A','MAIN-B'])
  await page.getByRole('button',{name:'展开配套 MAIN-A',exact:true}).click()
  await page.getByRole('button',{name:'展开配套 MAIN-B',exact:true}).click()
  await page.getByRole('button',{name:'展开套件 UKIT-QA',exact:true}).click()
  await expect.poll(codes).toEqual(['MAIN-A','SHARED','MAIN-B','SHARED','PART-A','PART-B'])
  await page.getByRole('button',{name:'折叠配套 MAIN-A',exact:true}).click()
  await expect.poll(codes).toEqual(['MAIN-A','MAIN-B','SHARED','PART-A','PART-B'])
  await page.getByRole('button',{name:'折叠套件 UKIT-QA',exact:true}).click()
  await expect.poll(codes).toEqual(['MAIN-A','MAIN-B','SHARED'])
  await page.screenshot({path:testInfo.outputPath('collapsed-groups.png'),animations:'disabled'})
  await page.getByRole('button',{name:'展开配套 MAIN-A',exact:true}).click()
  const input=page.locator('tr.is-quick-entry input[aria-label="物料编码"]')
  await input.fill('MAIN-A'); await input.press('Tab')
  await page.locator('.pdm-bom-save-action').click()
  await expect.poll(()=>saves).toBe(1)
  const collapsedMain=page.getByRole('button',{name:'展开配套 MAIN-A',exact:true})
  if(await collapsedMain.count())await collapsedMain.click()
  await expect.poll(codes).toEqual(['MAIN-A','SHARED','MAIN-B','SHARED'])
  await page.getByRole('button',{name:'展开套件 UKIT-QA',exact:true}).click()
  await expect.poll(codes).toEqual(['MAIN-A','SHARED','MAIN-B','SHARED','PART-A','PART-B'])
  await expect(page.locator('.pdm-global-status.is-error')).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  const child=page.locator('tr.is-group-child').first()
  expect(await child.locator('td').first().evaluate(cell=>getComputedStyle(cell).backgroundColor)).not.toBe(await page.locator('tr.is-group-parent').first().locator('td').first().evaluate(cell=>getComputedStyle(cell).backgroundColor))
  await page.screenshot({path:testInfo.outputPath('grouped-and-merged.png'),animations:'disabled'})
  await page.setViewportSize({width:1366,height:900})
  await expect(child.locator('.pdm-bom-code-content .pdm-bom-cell-value')).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('grouped-1366.png'),animations:'disabled'})
})

test('related-material release gate lists unresolved rows and requires explicit choices before submission', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.setViewportSize({ width: 1959, height: 1080 })
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion: '2026.11.02.relation-qa', Desktop: { Version: 'QA' }, SolidWorksAddin: { Version: 'QA' } } }))
  const project = { id: projectId, code: 'REL-RELEASE-QA', name: '关联发布核对', owner: 'admin', vaultLocation: 'D:/qa', releaseLocation: 'D:/qa-release', isActive: true,
    quantity: 1, serialNumbers: [], designers: ['admin'], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/api/release-packages/*/execution', route => route.fulfill({ json: { id: 'execution', state: 'Draft', ready: false, acknowledgementIds: [], confirmedRemovedBomItemIds: [],
    progress: { u9: {}, previewRequired: false, previewState: 'None', notificationRules: [], departments: [], deliveries: [] } } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  const rows = ['A', 'B'].map((id, index) => ({ id: `relation-main-${id}`, projectId, kind: 'Standard', sequence: index + 1,
    drawingNumber: `REL-MAIN-${id}`, name: `关联主料${id}`, specification: `M-${id}`, brand: 'UPTON', quantity: 1, unit: '001', revision: 'W1', isComplete: true }))
  const checks = rows.map((row, index) => ({ mainBomItemId: row.id, bomSequence: row.sequence, mainMaterialCode: row.drawingNumber, mainMaterialName: row.name,
    mainQuantity: 1, templateId: `relation-template-${index}`, revisionId: `relation-revision-${index}`, revisionVersion: 1, isComplete: false,
    groups: [{ groupId: `relation-group-${index}`, groupName: `配件组${index + 1}`, isRequired: false, selectionMode: 'Single', maxSelection: 1,
      isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [] as string[], reviewDecision: null as string | null,
      options: [{ id: `relation-option-${index}`, materialId: `relation-accessory-${index}`, materialCode: `REL-ACC-${index}`, materialName: `配件${index + 1}`,
        materialKind: 'Standard', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: false, sortOrder: 1 }] }] }))
  let completed = false, submitCount = 0
  let applied: { mainMaterials: { mainBomItemId: string; choices: { optionIds: string[]; confirmNoAccessory: boolean }[] }[] } | undefined
  const completeness = () => ({ projectId, isComplete: completed, mainMaterialCount: 2, incompleteGroupCount: completed ? 0 : 2,
    mainMaterials: checks.map((main, index) => ({ ...main, isComplete: completed, groups: main.groups.map(group => ({ ...group,
      isComplete: completed, status: completed ? index === 0 ? '已确认无需' : '已选配' : '待核对',
      reviewDecision: completed ? index === 0 ? 'NoAccessory' : 'Selected' : null,
      selectedOptionIds: completed && index === 1 ? ['relation-option-1'] : [] })) })) })
  const draft = { id: 'relation-release-draft', projectId, number: 'RP-REL-GATE', state: 'Draft', scope: 'StandardFormal', workflowVersion: 1,
    standardBomVersionId: 'relation-bom-version', standardBomSnapshot: rows, nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    selectedBomItemIds: rows.map(row => row.id), approvalTasks: [], wholeSetMultiplier: 1, createdAt: '2026-11-02T00:00:00Z' }
  await page.route('**/api/projects/*/boms/Standard**', route => route.fulfill({ json: rows }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [{ id: 'relation-bom-version', projectId, kind: 'Standard', versionNumber: 1,
    label: 'S-REL-V01', state: 'Draft', items: rows, wholeSetMultiplier: 1 }] }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [draft] }))
  await page.route('**/api/material-relations/projects/*/completeness**', route => route.fulfill({ json: completeness() }))
  await page.route('**/api/material-relations/projects/*/apply', async route => {
    applied = route.request().postDataJSON()
    expect(applied?.mainMaterials[0]?.choices[0]?.confirmNoAccessory).toBe(true)
    expect(applied?.mainMaterials[0]?.choices[0]?.optionIds).toEqual([])
    expect(applied?.mainMaterials[1]?.choices[0]?.optionIds).toEqual(['relation-option-1'])
    completed = true
    await route.fulfill({ json: completeness() })
  })
  await page.route('**/api/release-packages/relation-release-draft/submit', async route => {
    submitCount++
    await route.fulfill({ json: { ...draft, state: 'ProcessReview' } })
  })
  await page.route('**/api/release-packages/relation-release-draft/item-comments', route => route.fulfill({ json: [] }))
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^标准件/ }).click()
  const operations = page.locator('.pdm-bom-operation-menu')
  const openReleaseHistory = async () => {
    await operations.getByText('更多操作', { exact: true }).click()
    await operations.getByRole('button', { name: /处理审批|发布记录/ }).click()
  }
  await openReleaseHistory()
  const release = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await release.getByRole('button', { name: '提交审批', exact: true }).click()
  const blocker = page.getByRole('dialog', { name: '关联物料未处理，不能发布', exact: true })
  await expect(blocker).toContainText('第1行 REL-MAIN-A 关联主料A / 配件组1')
  await expect(blocker).toContainText('第2行 REL-MAIN-B 关联主料B / 配件组2')
  await expect(blocker.getByRole('button', { name: '仍然提交审批' })).toHaveCount(0)
  expect(submitCount).toBe(0)
  await page.screenshot({ path: testInfo.outputPath('release-blocked.png'), animations: 'disabled' })
  await blocker.getByRole('button', { name: '知道了', exact: true }).click()
  await release.locator('.el-drawer__close-btn').click()
  await page.getByRole('button', { name: '选择发布包', exact: true }).click()
  const picker = page.getByRole('dialog', { name: '选择发布包', exact: true })
  await picker.getByText('单版查看', { exact: true }).click()
  await picker.getByLabel('选择BOM版本', { exact: true }).selectOption('current')
  await page.getByRole('button', { name: '关联物料', exact: true }).click()
  const relation = page.getByRole('dialog', { name: 'BOM 关联物料核对', exact: true })
  await relation.getByRole('button', { name: '无需配套', exact: true }).click()
  await page.getByRole('dialog', { name: '二次确认', exact: true }).getByRole('button', { name: '确认无需配套', exact: true }).click()
  await relation.locator('.pdm-material-relation-main-table tbody tr').filter({ hasText: 'REL-MAIN-B' }).click()
  await relation.getByLabel('选择关联物料 REL-ACC-1', { exact: true }).check()
  await relation.getByRole('button', { name: '保存核对结果', exact: true }).click()
  await expect.poll(() => Boolean(applied)).toBe(true)
  await relation.getByRole('button', { name: '关闭', exact: true }).click()
  await openReleaseHistory()
  await release.getByRole('button', { name: '提交审批', exact: true }).click()
  await expect.poll(() => submitCount).toBe(1)
  await expect(blocker).not.toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('release-handled.png'), animations: 'disabled' })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('release quantity simulation keeps BOM multiplier and formal net demand consistent', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.setViewportSize({width:1959,height:1080})
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/release-packages/*/item-comments',route=>route.fulfill({json:[]}))
  await page.route('**/api/release-packages/*/execution',route=>route.fulfill({json:{id:'execution',state:'Published',ready:true,acknowledgementIds:[],confirmedRemovedBomItemIds:[],progress:{u9:{},previewRequired:false,previewState:'None',notificationRules:[],departments:[],deliveries:[]}}}))
  const project={id:projectId,code:'SIM-QTY',name:'发布数量模拟',owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,
    quantity:3,serialNumbers:[],designers:[],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const item={id:'sim-part',kind:'Standard',sequence:1,drawingNumber:'SIM-PART',name:'模拟物料',quantity:2,unit:'001',revision:'W1',isComplete:true}
  let versions: unknown[]=[]
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/boms/Standard**',async route=>{
    if(route.request().method()==='PUT'){
      expect(route.request().postDataJSON()).toEqual({multiplier:5,expectedMultiplier:3})
      const version={id:'sim-version',projectId,kind:'Standard',versionNumber:1,label:'S-SIM-QTY-V01',state:'Draft',items:[item],wholeSetMultiplier:5,isMultiplierOverridden:true}
      versions=[version];await route.fulfill({json:version})
    } else await route.fulfill({json:[item]})
  })
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:versions}))
  const early={id:'sim-early',projectId,number:'RP-SIM-EARLY',scope:'StandardLongLead',state:'Published',workflowVersion:1,
    publishedAt:'2026-11-01T01:00:00Z',standardBomSnapshot:[{...item,quantity:4}],nonStandardBomSnapshot:[],electricalBomSnapshot:[],approvalTasks:[],selectedBomItemIds:[item.id],wholeSetMultiplier:1}
  await page.route('**/api/projects/*/release-packages',route=>route.fulfill({json:[early]}))
  let submitted: Record<string,unknown>|undefined
  await page.route('**/api/release-packages',async route=>{
    submitted=route.request().postDataJSON()
    await route.fulfill({status:400,json:{detail:'模拟请求已核对，未写入实际发布数据。'}})
  })
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page)
  await page.getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^标准件(?:\s|（)/}).click()
  const multiplier=page.getByLabel('BOM整套倍率',{exact:true})
  await page.locator('.pdm-bom-operation-menu').getByText('更多操作', { exact: true }).click()
  await expect(multiplier).toHaveValue('3')
  for (const width of [1534, 850]) {
    await page.setViewportSize({ width, height: 960 })
    const labelFits = await multiplier.evaluate(input => {
      const control = input.closest('label')!
      const label = control.querySelector('span')!
      const range = document.createRange()
      range.selectNodeContents(label)
      const text = range.getBoundingClientRect()
      const bounds = control.getBoundingClientRect()
      const toolbar = control.closest('.pdm-bom-selection-actions')!.getBoundingClientRect()
      return text.left >= Math.max(bounds.left, toolbar.left) - 1
        && text.right <= Math.min(bounds.right, input.getBoundingClientRect().left) + 1
    })
    expect(labelFits).toBe(true)
  }
  await page.setViewportSize({width:1959,height:1080})
  await multiplier.click();await page.getByRole('button',{name:'确认修改',exact:true}).click();await multiplier.fill('5');await multiplier.press('Tab')
  await expect(multiplier).toHaveValue('5')
  await expect(page.getByRole('tab',{name:/标准件BOM|非标件BOM|电气件BOM|易损件BOM/})).toHaveCount(0)
  await page.screenshot({path:testInfo.outputPath('bom-multiplier.png')})
  await page.locator('.pdm-bom-publish-actions').getByRole('button',{name:'发布',exact:true}).click()
  const drawer=page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('StandardFormal')
  await expect(drawer.getByLabel('发布采用的BOM整套倍率')).toHaveText('×5')
  const row=drawer.locator('.release-detail-picker tbody tr').filter({hasText:'SIM-PART'})
  await expect(row.locator('td').nth(6)).toHaveText('10')
  await expect(row.locator('td').nth(7)).toHaveText('6')
  await drawer.getByLabel('整包需求日期', { exact: true }).fill('2026-11-12')
  await drawer.getByRole('button',{name:'创建草稿',exact:true}).click()
  await expect.poll(()=>submitted?.wholeSetMultiplier).toBe(5)
  expect(submitted?.selectedBomItemIds).toEqual([item.id])
  await page.screenshot({path:testInfo.outputPath('formal-net-demand.png')})
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('release quantity simulation displays first early credit and full frozen target by unit', async ({page},testInfo)=>{
  test.setTimeout(90_000)
  await page.setViewportSize({width:1959,height:1080})
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/release-packages/*/item-comments',route=>route.fulfill({json:[]}))
  await page.route('**/api/release-packages/*/execution',route=>route.fulfill({json:{id:'execution',state:'Published',ready:true,acknowledgementIds:[],confirmedRemovedBomItemIds:[],progress:{u9:{},previewRequired:false,previewState:'None',notificationRules:[],departments:[],deliveries:[]}}}))
  const a={id:'first',kind:'Standard',sequence:1,drawingNumber:'SIM-FIRST',name:'首次正式物料',quantity:1,unit:'001',revision:'A',isComplete:true}
  const b={...a,id:'deferred',sequence:2,drawingNumber:'SIM-DEFERRED',name:'后续纳入物料',quantity:6}
  const project={id:projectId,code:'SIM-CREDIT',name:'提前抵扣模拟',owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,
    quantity:1,serialNumbers:[],designers:[],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','release.manage', 'release.mechanical']}
  const base={projectId,state:'Published',workflowVersion:1,nonStandardBomSnapshot:[],electricalBomSnapshot:[],approvalTasks:[],wholeSetMultiplier:1}
  const releases=[{...base,id:'early',number:'RP-SIM-EARLY',scope:'StandardLongLead',publishedAt:'2026-11-01T01:00:00Z',standardBomSnapshot:[{...b,quantity:4}],selectedBomItemIds:[b.id]},
    {...base,id:'formal',number:'RP-SIM-FORMAL',scope:'StandardFormal',publishedAt:'2026-11-01T02:00:00Z',standardBomSnapshot:[a],selectedBomItemIds:[a.id]},
    {...base,id:'added',number:'RP-SIM-ADDED',scope:'StandardSupplement',publishedAt:'2026-11-01T03:00:00Z',standardBomSnapshot:[a,b],selectedBomItemIds:[b.id]}]
  await page.route('**/api/projects',route=>route.fulfill({json:[project]}))
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:project}))
  await page.route('**/api/projects/*/boms/Standard**',route=>route.fulfill({json:[a,b]}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/release-packages',route=>route.fulfill({json:releases}))
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page)
  await page.getByRole('button', { name: '发布', exact: true }).click()
  await page.getByLabel('发布总览').getByRole('button', { name: /RP-SIM-ADDED/ }).click()
  const drawer=page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await expect(drawer.getByLabel('发布数量核对')).toContainText('完整目标 7；新增需求 2；减少需求 0')
  const labels=await drawer.locator('.pdm-release-frozen-table th').allTextContents()
  const cells=drawer.locator('.pdm-release-frozen-table tbody tr').filter({hasText:'SIM-DEFERRED'}).locator('td')
  await expect(cells.nth(labels.indexOf('物料名称'))).toHaveText(b.name)
  await expect(cells.nth(labels.indexOf('首次提前抵扣'))).toHaveText('4')
  await expect(cells.nth(labels.indexOf('需求净变更'))).toHaveText('+2')
  await expect(cells.nth(labels.indexOf('变更后总量'))).toHaveText('6')
  await page.screenshot({path:testInfo.outputPath('first-early-credit.png')})
  await drawer.getByRole('button', { name: '查看完整BOM' }).click()
  await expect(drawer.locator('.pdm-release-frozen-table tbody tr').filter({ hasText: 'SIM-DEFERRED' }).locator('.pdm-frozen-item-name')).toHaveText(b.name)
  await page.setViewportSize({width:1100,height:900})
  await expect(drawer.getByLabel('发布数量核对')).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('first-early-credit-compact.png')})
})

test('latest selected theme survives delayed profile saves and the older login profile response', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-11-01', startDate: '2026-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  const profile = { username: 'engineer', displayName: '真实工程师', gender: 'unspecified', theme: 'a' }
  let releaseLoginProfile: (() => Promise<void>) | undefined
  const saves: Array<{ theme: string; finish: () => Promise<void> }> = []
  await page.route('**/api/auth/me', route => { releaseLoginProfile = () => route.fulfill({ json: profile }) })
  await page.route('**/api/auth/profile', route => {
    const input = route.request().postDataJSON() as { theme: string }
    saves.push({ theme: input.theme, finish: () => route.fulfill({ json: { ...profile, ...input } }) })
  })
  await page.setViewportSize({ width: 1703, height: 963 })
  await page.addInitScript(() => localStorage.setItem('pdm_theme', 'a'))
  await page.emulateMedia({ colorScheme: 'light' })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await expect.poll(() => Boolean(releaseLoginProfile)).toBe(true)
  const themeTrigger = page.getByRole('banner').getByRole('button', { name: '切换深浅色主题', exact: true })
  const sun = themeTrigger.locator('svg.lucide-sun')
  const moon = themeTrigger.locator('svg.lucide-moon')
  await expect(sun).toBeVisible()
  await expect(moon).toBeHidden()
  await expect(themeTrigger).toHaveCSS('width', '28px')
  await page.emulateMedia({ colorScheme: 'dark' })
  await expect(moon).toBeVisible()
  await expect(sun).toBeHidden()
  await page.emulateMedia({ colorScheme: 'light' })
  await expect(sun).toBeVisible()
  await themeTrigger.click()
  await expect(page.locator('html')).toHaveAttribute('data-pdm-color-scheme', 'dark')
  await expect(themeTrigger).not.toHaveAttribute('aria-haspopup', /.+/)
  await expect(page.getByRole('menuitem', { name: '深色', exact: true })).toBeHidden()
  await expect(moon).toBeVisible()
  await expect(sun).toBeHidden()
  await page.getByRole('banner').screenshot({ path: testInfo.outputPath('theme-moon-header.png') })
  await expect.poll(() => saves.length).toBe(1)
  await themeTrigger.press('Enter')
  await expect(sun).toBeVisible()
  await expect(moon).toBeHidden()
  await expect(page.locator('html')).toHaveAttribute('data-pdm-color-scheme', 'light')
  await expect(page.locator('html')).toHaveAttribute('data-pdm-theme', 'g')
  expect(saves.map(item => item.theme)).toEqual(['c'])
  await saves[0]!.finish()
  await expect.poll(() => saves.length).toBe(2)
  await expect(page.locator('html')).toHaveAttribute('data-pdm-theme', 'g')
  await saves[1]!.finish()
  await releaseLoginProfile!()
  await enterProject(page)
  await expect(page.locator('html')).toHaveAttribute('data-pdm-theme', 'g')
  expect(saves.map(item => item.theme)).toEqual(['c', 'g'])
  await page.setViewportSize({ width: 540, height: 900 })
  await expect(sun).toBeVisible()
  await expect(themeTrigger).toHaveCSS('width', '28px')
  await expect(themeTrigger).toBeInViewport()
  await page.getByRole('banner').screenshot({ path: testInfo.outputPath('theme-sun-narrow-header.png') })
  await page.screenshot({ path: testInfo.outputPath('theme-latest-choice-after-delayed-responses.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('role inbox keeps assigned work while sender receipts and finished workflow notices stay in history', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-11-01', startDate: '2026-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  const base = { recipient: 'engineer', projectId, createdAt: '2026-11-01T01:00:00Z' }
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: [
    { ...base, id: 'role-review', category: 'DrawingReviewAssigned', title: '当前指定审图事项', content: '本轮仍需本人办理', sourceKey: 'drawing-review:current:reviewer' },
    { ...base, id: 'own-task', category: 'ProjectTodo', title: '本人明确接收的任务', content: '需本人办理', sourceKey: 'own-task' },
    { ...base, id: 'old-review', category: 'DrawingReviewAssigned', title: '上一轮审图事项', content: '审核已进入后续节点', sourceKey: 'old-review', readAt: '2026-11-01T02:00:00Z', resolvedAt: '2026-11-01T02:00:00Z' },
    { ...base, id: 'sent-receipt', category: 'ProjectTodo', title: '发送跟踪记录', content: '已指派给其他人', sourceKey: 'sent-receipt', isSenderReceipt: true, readAt: '2026-11-01T01:00:00Z' },
  ] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: /我的待办/ }).click()
  const rows = page.locator('.pdm-task-table tbody tr')
  await expect(rows).toHaveCount(2)
  await expect(rows.filter({ hasText: '当前指定审图事项' })).toBeVisible()
  await expect(rows.filter({ hasText: '本人明确接收的任务' })).toBeVisible()
  await expect(page.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（2）')
  await page.screenshot({ path: testInfo.outputPath('role-inbox-current-work-only.png') })
  await page.locator('.pdm-history-toggle input').check()
  await expect(rows).toHaveCount(4)
  await expect(rows.filter({ hasText: '发送跟踪记录' })).toContainText('已发送')
  await expect(rows.filter({ hasText: '上一轮审图事项' })).toContainText('已结束')
  await expect(page.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（2）')
  await page.screenshot({ path: testInfo.outputPath('role-inbox-history-and-receipts.png') })
  expectNoRuntimeErrors(errors)
})

test('navigation reuses information and BOM panels without repeating nameplate or U9 preview reads', async ({ page }, testInfo) => {
  await page.clock.setFixedTime(new Date('2026-11-01T09:30:00Z'))
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/browser-archives/capabilities**', route => route.fulfill({ json: { enabled: false, available: false, canArchive: false } }))
  const errors: string[] = [], requests: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  page.on('request', request => { requests.push(new URL(request.url()).pathname) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-11-01', startDate: '2026-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const tabs = page.getByRole('navigation', { name: '项目功能' })
  await tabs.getByRole('button', { name: '信息', exact: true }).click()
  await expect(page.getByLabel('项目基本信息列表', { exact: true })).toBeVisible()
  await page.waitForLoadState('networkidle')
  const loadedNameplates = requests.filter(path => path.endsWith('/nameplate')).length
  expect(loadedNameplates).toBeGreaterThan(0)
  await tabs.getByRole('button', { name: 'BOM', exact: true }).click()
  await expect(page.getByLabel('BOM多级总览', { exact: true })).toBeVisible()
  await expect.poll(() => requests.filter(path => path.endsWith('/bom-headers/overview')).length).toBe(1)
  await tabs.getByRole('button', { name: '图档', exact: true }).click()
  await expect(page.getByLabel('项目设计树', { exact: true })).toBeVisible()
  await tabs.getByRole('button', { name: '信息', exact: true }).click()
  await page.waitForLoadState('networkidle')
  // 当前项目保留一次“已查看”状态核对，项目族铭牌内容使用现有面板。
  const acknowledgedNameplates = requests.filter(path => path.endsWith('/nameplate')).length
  expect(acknowledgedNameplates).toBeLessThanOrEqual(loadedNameplates + 1)
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目中心', exact: true }).click()
  await expect(page.getByLabel('项目基本信息列表', { exact: true })).toBeVisible()
  expect(requests.filter(path => path.endsWith('/nameplate'))).toHaveLength(acknowledgedNameplates)
  expect(requests.filter(path => path.endsWith('/bom-headers/overview'))).toHaveLength(1)
  expect(requests.filter(path => path.endsWith('/u9-preview'))).toHaveLength(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('navigation-cached-information.png') })
  expectNoRuntimeErrors(errors)
})

test('slow project tab refresh overlays the overview without moving its panels', async ({ page }, testInfo) => {
  test.setTimeout(60_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/projects/*/risk-overview', route => route.fulfill({ json: [] }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const tabs = page.getByRole('navigation', { name: '项目功能' })
  const overviewTab = tabs.getByRole('button', { name: '概览', exact: true })
  await overviewTab.click()
  const content = page.locator('.pdm-project-tab-content')
  const panel = page.getByLabel('项目状态与下一步', { exact: true })
  const loader = content.locator(':scope > [role="status"]').filter({ hasText: '正在读取页面资料…' })
  const standardBom = '**/api/projects/*/boms/Standard**'
  await expect(panel).toBeVisible()
  await expect(loader).toBeHidden()

  for (const viewport of [{ width: 1440, height: 900 }, { width: 1920, height: 1080 }]) {
    await page.setViewportSize(viewport)
    const before = await panel.boundingBox()
    const now = await page.evaluate(() => Date.now())
    await page.clock.setFixedTime(new Date(now + 45_000))
    let release!: () => void
    const hold = new Promise<void>(resolve => { release = resolve })
    await page.route(standardBom, async route => {
      await hold
      await route.fallback()
    })
    try {
      await overviewTab.click()
      await expect(loader).toBeVisible()
      await expect(loader).toHaveText('正在读取页面资料…')
      expect(await panel.boundingBox()).toEqual(before)
      expect(await loader.boundingBox()).toEqual(await content.boundingBox())
      expect(await tabs.getByRole('button', { name: '信息', exact: true }).evaluate(button => {
        const { x, y, width, height } = button.getBoundingClientRect()
        return button.contains(document.elementFromPoint(x + width / 2, y + height / 2))
      })).toBe(true)
      if (viewport.width === 1920) await page.screenshot({ path: testInfo.outputPath('overview-refresh-overlay.png') })
    } finally {
      release()
      await page.unroute(standardBom)
    }
    await expect(loader).toBeHidden()
    expect(await panel.boundingBox()).toEqual(before)
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('refresh and a repeated project center click share the pending project selection', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByRole('form', { name: '登录PLM' })
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const tabs = page.getByRole('navigation', { name: '项目功能' })
  await tabs.getByRole('button', { name: '文件', exact: true }).click()
  await expect(page.locator('.pdm-file-library:visible')).toBeVisible()
  await expect(page.locator('.pdm-project-tab-content > .pdm-square-loader')).toHaveCount(0)

  let release!: () => void
  const hold = new Promise<void>(resolve => { release = resolve })
  let projectReads = 0
  await page.route(`**/api/projects/${projectId}`, async route => {
    projectReads++
    await hold
    await route.fallback()
  })
  try {
    const restoring = page.waitForRequest(request => new URL(request.url()).pathname === `/api/projects/${projectId}`)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await restoring
    await page.locator('.pdm-sidebar').getByRole('button', { name: '项目中心', exact: true }).click()
    await page.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))
    expect(projectReads).toBe(1)
  } finally {
    release()
  }
  await expect(page.locator('.pdm-file-library:visible')).toBeVisible()
  await expect(tabs.getByRole('button', { name: '文件', exact: true })).toHaveClass(/is-active/)
})

test('BOM hides on document navigation while cached tab state and unavailable-preview properties remain usable', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/projects/*/risk-overview', route => route.fulfill({ json: [] }))
  await page.route('**/api/browser-archives/capabilities**', route => route.fulfill({ json: { enabled: false, available: false, canArchive: false } }))
  await page.route('**/api/documents/doc-part/versions', route => route.fulfill({ json: [{
    id: 'part-without-preview', documentId: 'doc-part', revision: { display: 'W2' }, status: 0,
    fileName: 'REAL-PRT-001.SLDPRT', fileLength: 1024, sha256: 'A'.repeat(64), createdBy: 'engineer',
    createdAt: '2026-08-12T03:04:05Z', changeNote: '历史版本缺少派生预览', preview: null,
  }] }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.text().includes('Runtime directive used on component with non-element root')) errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-11-01', startDate: '2026-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^源数据/ }).click()
  const bom = page.getByLabel('BOM维护', { exact: true })
  await expect(bom).toBeVisible()
  await page.getByRole('button', { name: '图档', exact: true }).click()
  await expect(bom).not.toBeVisible()
  const tree = page.getByLabel('项目设计树', { exact: true })
  await tree.getByRole('searchbox').fill('REAL-PRT-001')
  const part = tree.locator('.pdm-tree-row').filter({ hasText: 'REAL-PRT-001' }).first()
  await expect(part).toBeVisible()
  await part.click()
  const properties = page.getByLabel('图档属性', { exact: true })
  await expect(properties).toContainText('REAL-PRT-001')
  await expect(properties.locator('dt')).toHaveCount(10)
  await page.getByRole('button', { name: '收起属性', exact: true }).click()
  await expect(properties.locator('dt')).toHaveCount(4)
  await page.getByRole('button', { name: '更多属性', exact: true }).click()
  await expect(properties.locator('dt')).toHaveCount(10)
  await expect(properties).toContainText('10mm')
  await expect(properties).toContainText('Q235B')
  await page.getByRole('button', { name: '加载预览', exact: true }).click()
  await expect(page.getByLabel('网页端图档预览状态', { exact: true })).toHaveAttribute('data-preview-state', 'unavailable')
  await expect(properties).toContainText('10mm')
  await page.screenshot({ path: testInfo.outputPath('document-properties-without-bom-overlap.png') })
  await page.getByRole('button', { name: '全屏预览', exact: true }).click()
  for (const size of [{ width: 1440, height: 900 }, { width: 1920, height: 1080 }]) {
    await page.setViewportSize(size)
    const treeBounds = (await tree.boundingBox())!
    const previewBounds = (await page.getByLabel('图档查看与操作').boundingBox())!
    expect(treeBounds.x).toBe(0)
    expect(treeBounds.height).toBe(size.height)
    expect(previewBounds.x).toBeGreaterThanOrEqual(treeBounds.width)
    expect(previewBounds.x + previewBounds.width).toBeLessThanOrEqual(size.width)
  }
  await tree.getByRole('searchbox').clear()
  await tree.locator('.pdm-tree-row').filter({ hasText: 'REAL-ASM-001' }).first().click()
  await expect(properties).toContainText('REAL-ASM-001')
  await expect(page.getByRole('button', { name: '还原预览', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('document-fullscreen-with-design-tree.png') })
  await page.keyboard.press('Escape')
  await expect(page.getByRole('button', { name: '全屏预览', exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await expect(bom).toBeVisible()
  await expect(page.getByRole('tab', { name: /^源数据/ })).toHaveAttribute('aria-selected', 'true')
  expectNoRuntimeErrors(errors)
})

test('task board cards keep equal heights and clamp long content to two lines', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const longProjectName = '需要核对完整图纸和评审意见并保留原始文件。'.repeat(15)
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: [] }))
  await page.route('**/api/approval-tasks/mine', route => route.fulfill({ json: [
    { id: 'short-task', projectId, projectCode: 'P-SHORT', projectName: '短项', releasePackageId: 'short-release',
      releasePackageNumber: 'RP-SHORT', stage: 20, packageState: 1, createdAt: '2026-11-20T00:00:00Z' },
    { id: 'long-task', projectId, projectCode: 'P-LONG', projectName: longProjectName, releasePackageId: 'long-release',
      releasePackageNumber: 'RP-LONG', stage: 20, packageState: 1, createdAt: '2026-11-19T00:00:00Z' },
  ] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: /我的待办/ }).click()
  const inbox = page.getByRole('region', { name: '我的待办', exact: true })
  const cards = inbox.getByRole('region', { name: '审批任务' }).locator('.opl-board-card')
  const long = cards.filter({ hasText: 'P-LONG BOM发布审批' })
  const content = long.locator('td').nth(2)

  for (const width of [1707, 814]) {
    await page.setViewportSize({ width, height: 974 })
    await expect(cards).toHaveCount(2)
    await expect(content).toHaveCSS('-webkit-line-clamp', '2')
    await expect(content).toHaveAttribute('title', new RegExp(longProjectName))
    const heights = await cards.evaluateAll(rows => rows.map(row => row.getBoundingClientRect().height))
    expect(heights).toEqual([148, 148])
    const contentSize = await content.evaluate(element => ({
      height: element.getBoundingClientRect().height,
      fullHeight: element.scrollHeight,
      lineHeight: parseFloat(getComputedStyle(element).lineHeight),
    }))
    expect(contentSize.height).toBe(2 * contentSize.lineHeight)
    expect(contentSize.fullHeight).toBeGreaterThan(contentSize.height)
    await expect(long.getByRole('button', { name: '查看', exact: true })).toBeVisible()
  }
  await page.screenshot({ path: testInfo.outputPath('task-board-two-lines.png'), animations: 'disabled' })
  await inbox.getByRole('button', { name: '列表', exact: true }).click()
  const listContent = inbox.locator('.pdm-task-list-table tr').filter({ hasText: 'P-LONG BOM发布审批' }).locator('td').nth(2)
  await expect(listContent).toHaveCSS('-webkit-line-clamp', 'none')
  await expect(listContent).toContainText(longProjectName)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

async function expectTaskBoardToFillWidth(board: ReturnType<Page['locator']>) {
  const remainingWidth = await board.evaluate(element => Math.abs(
    element.getBoundingClientRect().right - element.lastElementChild!.getBoundingClientRect().right,
  ))
  expect(remainingWidth).toBeLessThanOrEqual(3)
}

test('release approval copies display project numbers and approval results in the task page and message drawer', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.setViewportSize({ width: 1707, height: 974 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const title = 'P700017 · P700017-2 · 机械主管批准 · 审批通过'
  const content = '主项目：P700017；子项目：P700017-2；发布包：RP-001\n请按冻结发布内容安排后续工作，并保留这段较长的原配置补充说明以便在消息中完整查看。'
  const messages = [
    { id: 'release-copy', recipient: 'engineer', category: 'ApprovalNodeCopy', title, content, projectId,
      releasePackageId: 'release-copy-package', sourceKey: 'approval-copy:task:1', createdAt: '2026-11-19T06:00:00Z' },
    { id: 'ordinary-message', recipient: 'engineer', category: 'System', title: '普通系统消息', content: '其他消息保持原有显示方式',
      sourceKey: 'ordinary-message', createdAt: '2026-11-19T05:00:00Z' },
  ]
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: messages }))
  await page.route('**/api/approval-tasks/mine', route => route.fulfill({
    json: [{ id: 'board-approval', projectId, projectCode: 'P700017-9', projectName: '设备',
      releasePackageId: 'board-package', releasePackageNumber: 'RP-BOARD', stage: 20, packageState: 1,
      createdAt: '2026-11-20T00:00:00Z' }],
  }))
  await page.addInitScript(() => localStorage.setItem('upton-pdm-active-navigation', 'project-center'))
  const requestedProjectDetails: string[] = []
  page.on('request', request => {
    if (new URL(request.url()).pathname === `/api/projects/${projectId}`) requestedProjectDetails.push(request.url())
  })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  expect(new URL(page.url()).protocol).toBe('http:')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: /^我的待办/ }).click()
  const inbox = page.getByRole('region', { name: '我的待办', exact: true })
  const modes = inbox.getByRole('group', { name: '待办显示方式' })
  await expect(modes.getByRole('button', { name: '类型', exact: true })).toHaveAttribute('aria-pressed', 'true')
  const board = inbox.locator('.pdm-task-board')
  const groups = board.locator('.opl-board-column')
  await expect(groups.locator('h3')).toHaveText(['项目待办', '审批任务', '料号审批', '编辑权限'])
  await expect(groups.locator('.opl-board-count')).toHaveText(['0', '1', '0', '0'])
  await expect(groups.locator('.opl-board-empty')).toHaveCount(3)
  await expect(inbox.getByRole('tab', { name: /^系统消息/ })).toHaveCount(0)
  await expect(board.getByText(title, { exact: true })).toHaveCount(0)
  expect(await board.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true)
  await expectTaskBoardToFillWidth(board)
  const category = board.getByRole('region', { name: '审批任务' })
  const card = category.locator('.opl-board-card').filter({ hasText: 'P700017-9 BOM发布审批' })
  await expect(card.getByRole('button', { name: '查看', exact: true })).toBeVisible()
  const overlappingCards = await category.locator('.opl-board-card').evaluateAll(cards => cards.some((item, index) => {
    const bounds = item.getBoundingClientRect()
    const next = cards[index + 1]?.getBoundingClientRect()
    return (next && next.top < bounds.bottom) || Array.from(item.children).some(cell => cell.getBoundingClientRect().bottom > bounds.bottom + 1)
  }))
  expect(overlappingCards).toBe(false)
  expect(requestedProjectDetails).toEqual([])
  await page.screenshot({ path: testInfo.outputPath('approval-copy-task-type.png'), animations: 'disabled' })
  await modes.getByRole('button', { name: '列表', exact: true }).click()
  await inbox.getByRole('tab', { name: '系统消息（2）' }).click()
  const list = inbox.locator('.pdm-task-list-table')
  const titleCell = page.locator('.pdm-task-copy-title')
  await expect(titleCell).toHaveText(title)
  await expect(titleCell).toHaveAttribute('title', title)
  await expect(titleCell).toHaveCSS('white-space', 'pre-line')
  await expect(page.locator('.pdm-task-table tbody tr').filter({ hasText: title }).locator('td').nth(2)).toHaveAttribute('title', content)
  await expect(page.locator('.pdm-task-table tbody tr').filter({ hasText: '普通系统消息' }).locator('td').nth(1)).toHaveCSS('white-space', 'pre-line')
  await page.screenshot({ path: testInfo.outputPath('approval-copy-task-page.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 814, height: 900 })
  await expect(list.locator('tbody tr').filter({ hasText: title }).getByRole('button', { name: '查看发布包' })).toBeVisible()
  await modes.getByRole('button', { name: '类型', exact: true }).click()
  await expect(inbox.getByRole('tab', { name: '全部待办（1）' })).toHaveAttribute('aria-selected', 'true')
  await expect(card.getByRole('button', { name: '查看', exact: true })).toBeVisible()
  await expect(groups).toHaveCount(4)
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('approval-copy-task-type-814.png'), animations: 'disabled' })
  await page.getByRole('button', { name: /^消息\s*3$/ }).click()
  const drawer = page.getByRole('dialog', { name: '消息', exact: true })
  await expect(drawer).toBeVisible()
  await page.setViewportSize({ width: 814, height: 900 })
  const drawerTitle = drawer.locator('.pdm-task-copy-title')
  await expect(drawerTitle).toHaveText(title)
  await expect(drawerTitle).toHaveCSS('white-space', 'normal')
  expect(await drawerTitle.evaluate(cell => cell.scrollHeight <= cell.clientHeight + 1)).toBe(true)
  await expect(drawer.locator('.pdm-task-table tbody tr').filter({ hasText: title }).locator('td').nth(2)).toHaveAttribute('title', content)
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('approval-copy-message-drawer-814.png'), animations: 'disabled' })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('opening home starts at tasks and reloading restores the selected project tab', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.addInitScript(() => {
    if (!new URLSearchParams(location.search).has('open-home')) return
    Object.defineProperty(performance, 'getEntriesByType', { value: () => [] })
    Object.defineProperty(performance, 'navigation', { value: undefined })
    const visibleViews = new Set<string>()
    new MutationObserver(() => {
      for (const view of document.querySelectorAll('.pdm-main [data-navigation-page], .pdm-main [aria-label="正在打开项目中心"]')) {
        if (view.getClientRects().length) visibleViews.add(view.getAttribute('data-navigation-page') ?? 'project-center')
      }
      sessionStorage.setItem('qa-visible-startup-views', JSON.stringify([...visibleViews]))
    }).observe(document, { childList: true, subtree: true, attributes: true, attributeFilter: ['style'] })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const inbox = page.getByRole('region', { name: '我的待办', exact: true })
  await expect(inbox).toBeVisible()
  await enterProject(page)
  const budgetTab = page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '预算', exact: true })
  await budgetTab.click()
  await expect(page.locator('.pdm-budget')).toBeVisible()
  await expect.poll(() => page.evaluate(() => {
    const key = `upton-pdm-project-center:${JSON.stringify(['engineer', 'org-ks'])}`
    return JSON.parse(sessionStorage.getItem(key) ?? 'null')?.tab
  })).toBe('budget')
  await page.evaluate(id => {
    const key = `upton-pdm-project-center:${JSON.stringify(['engineer', 'org-ks'])}`
    localStorage.setItem(key, JSON.stringify({ projectId: id, tab: 'overview', username: 'engineer', companyId: 'org-ks' }))
  }, projectId)
  await page.reload()
  await expect(budgetTab).toHaveClass(/is-active/)
  await expect(page.locator('.pdm-budget')).toBeVisible()
  await expect(inbox).toBeHidden()
  const startupProjectRequests: string[] = []
  page.on('request', request => {
    const url = new URL(request.url())
    if (url.pathname === `/api/projects/${projectId}`) startupProjectRequests.push(url.pathname)
  })
  await page.goto('/?open-home')
  await expect(inbox).toBeVisible()
  await expect.poll(() => page.evaluate(() => sessionStorage.getItem('qa-visible-startup-views'))).toBe('["tasks"]')
  expect(startupProjectRequests).toEqual([])
})

test('administrator task board fits the columns and groups reset requests with system messages', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: [{
    id: 'system-board-message', title: '管理员测试消息', content: '系统消息正文', category: 'System',
    recipient: 'admin', sourceKey: 'system-board-message', createdAt: '2026-12-01T01:01:00Z',
  }] }))
  await page.route('**/api/password-reset-requests', route => route.fulfill({ json: [{
    id: 'board-password-reset', username: 'engineer', displayName: '真实工程师', requestedAt: '2026-12-01T01:00:00Z',
  }] }))
  await page.setViewportSize({ width: 1707, height: 974 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const inbox = page.getByRole('region', { name: '我的待办', exact: true })
  const board = inbox.locator('.pdm-task-board')
  const columns = board.locator('.opl-board-column')
  const system = board.getByRole('region', { name: '系统消息', exact: true })
  await expect(columns.locator('h3')).toHaveText(['项目待办', '审批任务', '料号审批', '编辑权限', '系统消息'])
  await expect(inbox.getByRole('tab', { name: '全部待办（2）' })).toBeVisible()
  await expect(inbox.getByRole('tab', { name: /^密码重置/ })).toHaveCount(0)
  await expect(system).toContainText('管理员测试消息')
  await expect(system.getByRole('button', { name: '重置密码' })).toBeVisible()
  await expectTaskBoardToFillWidth(board)
  await page.screenshot({ path: testInfo.outputPath('administrator-task-board.png'), animations: 'disabled' })
  await inbox.getByRole('tab', { name: '系统消息（2）' }).click()
  await expect(columns).toHaveCount(1)
  await page.setViewportSize({ width: 814, height: 900 })
  await expectTaskBoardToFillWidth(board)
  await expect(system.getByRole('button', { name: '重置密码' })).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('administrator-task-board-narrow.png'), animations: 'disabled' })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('manager inbox keeps one actionable risk and retains archived technical messages and resolved history', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-11-01', startDate: '2026-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  const base = { recipient: 'engineer', projectId, releasePackageId: 'manager-risk-package', createdAt: '2026-11-01T00:00:00Z' }
  const messages = [
    { ...base, id: 'old-completed', category: 'ReleasePreviewResult', title: '图纸转换已完成', content: '历史技术处理记录', sourceKey: 'old-completed', readAt: '2026-11-01T01:00:00Z' },
    { ...base, id: 'old-retry', category: 'ReleasePreviewPending', title: '发布已完成，图纸转换转为后台重试', content: '历史转图过程记录', sourceKey: 'old-retry', readAt: '2026-11-01T01:00:00Z' },
    { ...base, id: 'manager-risk', category: 'ReleaseManagementRisk', title: '生产资料未齐，需协调', content: 'P700016 · RP-01，请协调发布人与技术助理补齐生产资料。', sourceKey: 'manager-risk' },
    { ...base, id: 'resolved-risk', category: 'ReleaseManagementRisk', title: '生产资料未齐，需协调', content: 'P700016 · RP-02，资料已补齐。', sourceKey: 'resolved-risk', readAt: '2026-11-01T01:00:00Z', resolvedAt: '2026-11-01T01:00:00Z' },
  ]
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: messages }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: /我的待办/ }).click()
  await page.getByRole('group', { name: '待办显示方式' }).getByRole('button', { name: '列表', exact: true }).click()
  const systemTab = page.getByRole('tab', { name: /^系统消息/ })
  await systemTab.click()
  await expect(systemTab).toHaveText('系统消息（1）')
  const rows = page.locator('.pdm-task-table tbody tr')
  await expect(rows).toHaveCount(1)
  await expect(rows).toContainText('生产资料未齐，需协调')
  await expect(rows.getByRole('button', { name: '查看发布包', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('manager-inbox-actionable-only.png') })
  await page.locator('.pdm-history-toggle input').check()
  await expect(rows).toHaveCount(4)
  await expect(rows.filter({ hasText: 'RP-02' })).toContainText('已解除')
  await expect(rows.filter({ hasText: '图纸转换已完成' })).toContainText('已读')
  await expect(systemTab).toHaveText('系统消息（1）')
  await page.screenshot({ path: testInfo.outputPath('manager-inbox-history-preserved.png') })
  expectNoRuntimeErrors(errors)
})

test('personnel initials search and bulk assignment keep selected projects, permissions and dialog feedback consistent', async ({ page }, testInfo) => {
  test.setTimeout(90000)
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-10-31', startDate: '2026-10-31', username: 'admin', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  const users = [
    { username: 'admin', displayName: '系统管理员', role: 'Administrator' },
    { username: 'engineer', displayName: '钟先鲁', role: 'Engineer' },
    { username: 'hardware.01', displayName: '陈康', role: 'HardwareEngineer' },
    { username: 'engineer.02', displayName: '王一', role: 'Engineer' },
  ].map(user => ({ ...user, roles: [user.role], isActive: true, canBeDesigner: true, companyId: 'org-ks' }))
  const directory = { ...organizationDirectory, users, memberships: users.map(user => ({ username: user.username, unitId: 'ks-department', isPrimary: true })), managers: [] }
  const root = { id: projectId, code: 'P700030', name: '人员搜索回归', owner: 'admin', isActive: true, organizationId: 'org-ks', projectTypeCode: 'P', executionUnitId: 'ks-division',
    vaultName: 'PDM', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', primaryProjectManager: 'hardware.01', collaborativeProjectManagers: ['admin'],
    designLead: 'admin', designLeads: ['admin'], designers: [] as string[], quantity: 1, serialNumbers: ['70000120'], rootProjectId: projectId,
    canReadContent: true, canAssignDesigners: true, canReassignPrimaryManager: false, canManagePhaseOwners: true, canManageMainStaffing: true, phaseOwners: { ElectricalHardware: 'hardware.01', ElectricalAssembly: 'engineer.02' },
    effectiveProjectPermissions: ['project.view', 'project.content.view', 'project.content.write', 'project.staffing.manage', 'project.tab.information.view', 'project.designer.assign', 'project.phase-owners.manage', 'project.edit'] }
  let projects = [root,
    { ...root, id: 'personnel-child-1', code: 'P700030-1', name: '设备一', parentProjectId: root.id, childSequence: 1, phaseOwners: { ...root.phaseOwners, ElectricalHardware: '' } },
    { ...root, id: 'personnel-child-2', code: 'P700030-2', name: '设备二', parentProjectId: root.id, childSequence: 2, phaseOwners: { ...root.phaseOwners, ElectricalHardware: '' } },
    { ...root, id: 'personnel-readonly', code: 'P700030-3', name: '无分配权限的设备', parentProjectId: root.id, childSequence: 3, canAssignDesigners: false, canManagePhaseOwners: false },
    { ...root, id: 'personnel-other', code: 'P700029', name: '另一经理的项目', rootProjectId: 'personnel-other', primaryProjectManager: 'engineer.02' },
  ]
  await page.route('**/api/users', route => route.fulfill({ json: users }))
  await page.route('**/api/organization-directory', route => route.fulfill({ json: directory }))
  await page.route('**/api/projects/*/{folder-documents,document-relations,folders,drawing-reviews,validation-plan}', route => route.fulfill({ json: new URL(route.request().url()).pathname.endsWith('/validation-plan') ? null : [] }))
  await page.route('**/api/projects/*/plan/portfolio', route => route.fulfill({ json: { projects: [], completionPercent: 0, plannedFinish: null } }))
  await page.route('**/api/projects', route => route.fulfill({ json: projects }))
  await page.route('**/api/projects/*', route => {
    const found = projects.find(project => project.id === new URL(route.request().url()).pathname.split('/')[3])
    return found ? route.fulfill({ json: found }) : route.fallback()
  })
  await page.route('**/api/projects/*/position-members', route => route.fulfill({ json: { positions: [], members: {} } }))
  await page.route('**/api/projects/*/designers', route => {
    const id = new URL(route.request().url()).pathname.split('/')[3]
    const input = route.request().postDataJSON() as { designers: string[] }
    projects = projects.map(project => project.id === id ? { ...project, designers: input.designers } : project)
    return route.fulfill({ json: projects.find(project => project.id === id) })
  })
  let heavyReads = 0
  page.on('request', request => { const path = new URL(request.url()).pathname; if (request.method() === 'GET' && (path === '/api/projects' || path.endsWith('/folder-documents') || path.endsWith('/document-relations') || path.endsWith('/boms/Standard'))) heavyReads++ })
  const ownerRequests: string[] = []
  await page.route('**/api/projects/*/phase-owners', route => {
    const id = new URL(route.request().url()).pathname.split('/')[3]!
    ownerRequests.push(id)
    const input = route.request().postDataJSON() as { phaseOwners: typeof root.phaseOwners }
    projects = projects.map(project => project.id === id ? { ...project, phaseOwners: input.phaseOwners } : project)
    return route.fulfill({ json: projects.find(project => project.id === id) })
  })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('button', { name: '分配项目经理 P700030', exact: true }).click()
  const team = page.getByRole('dialog', { name: '分配项目经理与主设计' })
  await expect(team.getByRole('combobox', { name: '项目经理', exact: true })).toBeDisabled()
  await expect(team.getByRole('combobox', { name: '协同项目经理', exact: true })).toBeEnabled()
  await expect(team.getByRole('combobox', { name: '主设计', exact: true })).toBeEnabled()
  await page.screenshot({ path: testInfo.outputPath('c2-staffing-limited.png') })
  await team.getByRole('button', { name: '取消', exact: true }).click()
  const manager = page.getByRole('combobox', { name: '项目经理筛选', exact: true })
  await manager.click()
  await manager.fill('CK')
  await page.getByRole('option', { name: '陈康', exact: true }).click()
  await expect(page.getByLabel('项目列表', { exact: true }).locator('tbody')).not.toContainText('P700029')
  await enterProject(page)
  await page.getByRole('button', { name: '信息', exact: true }).click()
  await page.getByRole('button', { name: '分配设计人员 P700030-1', exact: true }).click()
  let dialog = page.getByRole('dialog', { name: '分配设计人员 · P700030-1', exact: true })
  await expect(dialog.locator('.pdm-dialog-status')).toHaveCount(0)
  await dialog.locator('.pdm-user-select .el-select__wrapper').click()
  await dialog.getByRole('combobox', { name: '设计人员', exact: true }).fill('ZXL')
  await expect(page.getByRole('option', { name: '王一', exact: true })).toHaveCount(0)
  await page.getByRole('option', { name: '钟先鲁', exact: true }).click()
  await dialog.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(dialog).not.toBeVisible()
  await expect(page.locator('.pdm-global-status')).toContainText('人员分配已保存')
  await page.getByRole('button', { name: '分配设计人员 P700030-2', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '分配设计人员 · P700030-2', exact: true })
  await expect(dialog.locator('.pdm-dialog-status')).toHaveCount(0)
  await expect(page.locator('.pdm-global-status')).not.toContainText('人员分配已保存')
  await dialog.locator('.pdm-user-select .el-select__wrapper').click({ trial: true })
  await page.screenshot({ path: testInfo.outputPath('personnel-dialog-reopened-clean.png') })
  await dialog.locator('.pdm-user-select .el-select__wrapper').click()
  await dialog.getByRole('combobox', { name: '设计人员', exact: true }).fill('CK')
  await expect(page.getByRole('option', { name: '陈康', exact: true })).toBeVisible()
  await expect(page.getByRole('option', { name: '钟先鲁', exact: true })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('personnel-initials-search.png') })
  await page.getByRole('option', { name: '陈康', exact: true }).click()
  await dialog.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(dialog).not.toBeVisible()
  expect(projects.find(project => project.id === 'personnel-child-1')?.designers).toEqual(['engineer'])
  expect(projects.find(project => project.id === 'personnel-child-2')?.designers).toEqual(['hardware.01'])
  const information = page.getByLabel('项目基本信息列表', { exact: true })
  const batchAction = information.getByRole('button', { name: '批量分配人员', exact: true })
  await expect(batchAction).toBeDisabled()
  await expect(information.getByRole('checkbox', { name: '选择项目 P700030-3', exact: true })).toBeDisabled()
  await information.getByRole('checkbox', { name: '选择项目 P700030-1', exact: true }).check()
  await information.getByRole('checkbox', { name: '选择项目 P700030-2', exact: true }).check()
  await expect(information.getByRole('checkbox', { name: '全选可分配项目', exact: true })).toBeChecked({ indeterminate: true })
  await expect(information).toContainText('已选 2 项')
  await batchAction.click()
  dialog = page.getByRole('dialog', { name: '批量分配人员 · 2 个项目', exact: true })
  await expect(dialog.locator('.pdm-dialog-status')).toHaveCount(0)
  await dialog.locator('label').filter({ hasText: '分配岗位' }).locator('.el-select__wrapper').click()
  await page.getByRole('option', { name: '硬件工程师', exact: true }).click()
  await dialog.locator('.pdm-user-select .el-select__wrapper').click()
  await dialog.getByRole('combobox', { name: '硬件工程师', exact: true }).fill('CK')
  await page.getByRole('option', { name: '陈康', exact: true }).click()
  await page.screenshot({ path: testInfo.outputPath('personnel-bulk-selected-hardware.png') })
  await dialog.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(dialog).not.toBeVisible()
  expect(ownerRequests).toEqual(['personnel-child-1', 'personnel-child-2'])
  await expect(information).toContainText('已选 2 项')
  expect(projects.filter(project => ['personnel-child-1', 'personnel-child-2'].includes(project.id)).map(project => project.phaseOwners.ElectricalHardware)).toEqual(['hardware.01', 'hardware.01'])
  expect(projects.filter(project => 'parentProjectId' in project).every(project => project.phaseOwners.ElectricalAssembly === 'engineer.02')).toBe(true)
  await information.getByRole('checkbox', { name: '全选可分配项目', exact: true }).check()
  await expect(information).toContainText('已选 3 项')
  await expect(information.getByRole('checkbox', { name: '选择项目 P700030-3', exact: true })).not.toBeChecked()
  await page.screenshot({ path: testInfo.outputPath('personnel-bulk-select-all.png') })
  await batchAction.click()
  dialog = page.getByRole('dialog', { name: '批量分配人员 · 3 个项目', exact: true })
  const readsBeforeBatchSave = heavyReads
  await dialog.locator('.pdm-user-select .el-select__wrapper').click()
  await dialog.getByRole('combobox', { name: '设计人员', exact: true }).fill('ZXL')
  await page.getByRole('option', { name: '钟先鲁', exact: true }).click()
  await dialog.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(dialog).not.toBeVisible()
  expect(projects.filter(project => project.canAssignDesigners && project.id !== 'personnel-other').map(project => project.designers)).toEqual([['engineer'], ['engineer'], ['engineer']])
  expect(projects.find(project => project.id === 'personnel-readonly')?.designers).toEqual([])
  expect(heavyReads).toBe(readsBeforeBatchSave)
  await expect(page.locator('.pdm-global-status')).toContainText('已完成 3 个项目的人员分配')
  await expect(information).toContainText('已选 3 项')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('procurement drawing attachment column opens published files read only over LAN HTTP', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/risk-overview', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-stock-plans', route => route.fulfill({ json: {
    enterpriseCode: '01', organizationCode: '7', items: [{
      enterpriseCode: '01', organizationCode: '7', materialCode: 'PUR-001',
      safetyStockQuantity: 10, reorderQuantity: 20, isEffective: true, unitName: '个', syncedAt: '2026-10-30T01:00:00Z',
    }],
  } }))
  const errors: string[] = [], fileRequests: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  page.on('request', request => { if (request.url().includes('/procurement-files')) fileRequests.push(request.method()) })
  const files = [
    { id:'purchase-old',materialId:'purchase-material',kind:'Drawing2D',fileName:'采购图V01.pdf',versionNumber:1,purpose:'图纸' },
    { id:'purchase-agreement',materialId:'purchase-material',kind:'Document',fileName:'采购技术协议.pdf',versionNumber:0,purpose:'技术协议' },
  ].map(file => ({ ...file,fileLength:100,sha256:'A'.repeat(64),uploadedBy:'标准化',uploadedAt:'2026-10-30T01:00:00Z',source:'标准物料' }))
  const row = { sequence:1,projectCode:'PRJ-REAL-001',subprojectCode:null,materialCode:'PUR-001',materialName:'带图采购件',specification:'UT-01',brand:'UPTON',quantity:2,bomKind:'标准件',releasePackageNumber:'RP-PURCHASE-V01',purchaseRequisitionNumbers:[],purchaseRequisitionStatus:'未请购',purchaseOrderNumbers:[],purchaseOrderStatus:'未采购',purchaseQuantity:0,arrivedQuantity:0,requestedQuantity:0,approvedQuantity:0,details:[],files }
  await page.route(`**/api/projects/${projectId}/procurement-tracking`, route => route.fulfill({ json: { projectId,projectCode:row.projectCode,hasPublishedBom:true,items:[row],lastSuccessfulRefreshAt:'2026-10-30T01:00:00Z' } }))
  await page.route(`**/api/projects/${projectId}/boms/Standard*`, route => route.fulfill({ json: [{id:'work-item',kind:'Standard',sequence:1,drawingNumber:'PUR-001',name:'带图采购件',specification:'UT-01',quantity:2,unit:'001',revision:'W2',isComplete:true,files:[{...files[0],id:'new-file',fileName:'未发布V02.pdf',versionNumber:2}]}] }))
  const stream = 'BT /F1 20 Tf 50 240 Td (Purchase Drawing - V01) Tj ET\n50 80 300 100 re S\n'
  const objects = ['<< /Type /Catalog /Pages 2 0 R >>','<< /Type /Pages /Kids [3 0 R] /Count 1 >>','<< /Type /Page /Parent 2 0 R /MediaBox [0 0 450 320] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>',`<< /Length ${Buffer.byteLength(stream)} >>\nstream\n${stream}endstream`,'<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>']
  let pdf = '%PDF-1.4\n'; const offsets: number[] = []
  objects.forEach((object,index) => { offsets.push(Buffer.byteLength(pdf)); pdf += `${index+1} 0 obj\n${object}\nendobj\n` })
  const xref = Buffer.byteLength(pdf)
  pdf += `xref\n0 6\n0000000000 65535 f \n${offsets.map(offset => `${String(offset).padStart(10,'0')} 00000 n \n`).join('')}trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF`
  await page.route(`**/api/projects/${projectId}/procurement-files**`, route => new URL(route.request().url()).pathname.endsWith('/file')
    ? route.fulfill({contentType:'application/pdf',body:Buffer.from(pdf)}) : route.fulfill({json:files}))
  await page.setViewportSize({width:1959,height:1080})
  await page.goto('/'); await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'备料',exact:true}).click()
  const panel = page.getByLabel('采购跟踪',{exact:true})
  const stockColors = (scope: import('@playwright/test').Locator) => scope.locator('.pdm-stocked-material-highlight')
  await expect(stockColors(panel)).toHaveText(['带图采购件', 'UT-01', '常备件', '常备件'])
  for (const cell of await stockColors(panel).all()) await expect(cell).toHaveCSS('color', 'rgb(126, 34, 206)')
  await expect(panel.getByRole('columnheader',{name:'图纸附件',exact:true})).toHaveCount(0)
  await panel.getByRole('button',{name:'列设置',exact:true}).click()
  const settings = page.getByRole('dialog',{name:'采购跟踪列设置',exact:true})
  await settings.getByText('图纸附件',{exact:true}).click()
  await expect(settings.getByRole('checkbox',{name:'图纸附件',exact:true})).toBeChecked()
  await settings.getByRole('button',{name:'保存',exact:true}).click()
  await expect(panel.getByRole('columnheader',{name:'图纸附件',exact:true})).toBeVisible()
  const link = panel.getByRole('button',{name:'PUR-001 · 图纸附件',exact:true})
  await expect(link).toHaveText('查看（2）');await link.click()
  const dialog = page.getByRole('dialog',{name:'PUR-001 · 图纸附件',exact:true})
  await expect(dialog.getByRole('cell',{name:'采购图V01.pdf',exact:true})).toBeVisible()
  await expect(dialog.getByRole('cell',{name:'采购技术协议.pdf',exact:true})).toBeVisible()
  await expect(dialog.getByRole('cell',{name:'未发布V02.pdf',exact:true})).toHaveCount(0)
  await expect(dialog.getByLabel('上传项目附件')).toHaveCount(0)
  await expect(dialog.getByRole('button',{name:'移除',exact:true})).toHaveCount(0)
  const drawing = dialog.getByRole('row').filter({hasText:'采购图V01.pdf'})
  await drawing.getByRole('button',{name:'预览',exact:true}).click()
  await expect(dialog.locator('canvas')).toBeVisible()
  const download = page.waitForEvent('download');await drawing.getByRole('button',{name:'下载',exact:true}).click()
  expect((await download).suggestedFilename()).toBe('采购图V01.pdf')
  await page.screenshot({path:testInfo.outputPath('procurement-drawing-files.png'),fullPage:false})
  await page.setViewportSize({width:900,height:900})
  await expect(dialog.getByRole('button',{name:'关闭',exact:true})).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('procurement-drawing-files-narrow.png'),fullPage:false})
  await dialog.getByRole('button',{name:'关闭',exact:true}).click()
  await page.setViewportSize({width:1440,height:900})
  await page.getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^标准件/}).click()
  const bom = page.getByLabel('BOM维护',{exact:true})
  await expect(stockColors(bom)).toHaveText(['带图采购件', 'UT-01', '常备件'])
  for (const cell of await stockColors(bom).all()) await expect(cell).toHaveCSS('color', 'rgb(126, 34, 206)')
  await page.screenshot({path:testInfo.outputPath('bom-stocked-material-purple.png'),fullPage:false})
  await page.evaluate(() => document.documentElement.setAttribute('data-pdm-color-scheme', 'dark'))
  for (const cell of await stockColors(bom).all()) await expect(cell).toHaveCSS('color', 'rgb(216, 180, 254)')
  expect(fileRequests.length).toBeGreaterThan(1);expect(fileRequests.every(method=>method==='GET')).toBe(true)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('standard library and material editor share BOM validation links over LAN HTTP', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', e => errors.push(e.message))
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  const material = { id:'qa-cylinder', materialCode:'QA-CYL', name:'验证验收气缸', kind:'Standard', supplyMode:'Purchase', unitCode:'001', approvalStatus:'Approved', syncStatus:'Succeeded', rowVersion:1 }
  const item = { id:'qa-leak', categoryId:'qa-category', content:'气路泄漏检查', isActive:true }
  let links: string[] = []
  await page.route('**/api/material-categories?*', r => r.fulfill({json:[]}))
  await page.route('**/api/standard-library/categories*', r => r.fulfill({json:[]}))
  await page.route('**/api/standard-library/materials?*', r => r.fulfill({json:{items:[{material,categories:[]}],total:1,page:1,pageSize:50}}))
  await page.route('**/api/materials/page**', r => r.fulfill({json:{items:[material],total:1,page:1,pageSize:50}}))
  await page.route('**/api/materials/qa-cylinder/attachments*', r => r.fulfill({json:[]}))
  await page.route('**/api/materials/qa-cylinder/validation-links', r => {
    if (r.request().method()==='PUT') {
      const body = r.request().postDataJSON()
      expect(body.expectedItemIds).toEqual(links)
      links = body.itemIds
    }
    return r.fulfill({json:{itemIds:links,canManage:true,catalog:{categories:[{id:'qa-category',name:'气动',isActive:true}],items:[item]}}})
  })
  await page.route('**/*jelly*.html*', r => new URL(r.request().url()).searchParams.has('import') ? r.fallback() : r.fulfill({contentType:'text/html',body:'<html></html>'}))
  await page.setViewportSize({width:1440,height:900})
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'标准物料',exact:true}).click()
  await page.locator('.material-list-table .el-table__body tr').filter({hasText:material.name}).locator('label.el-checkbox').click()
  await page.getByRole('button',{name:'维护',exact:true}).click()
  const editor=page.getByRole('dialog',{name:'料品明细',exact:true})
  await editor.getByRole('tab',{name:'验证内容'}).click()
  await expect(editor).toContainText('尚未关联验证内容')
  await editor.getByRole('button',{name:'关联验证内容'}).click()
  const picker=page.getByRole('dialog',{name:'关联验证内容',exact:true})
  await picker.getByRole('textbox',{name:'搜索验证内容'}).fill('泄漏')
  await picker.getByText('气动 · 气路泄漏检查').click()
  await picker.getByRole('button',{name:/加入/}).click()
  await editor.getByRole('button',{name:'保存关联'}).click()
  await expect.poll(()=>links).toEqual([item.id])
  await editor.getByRole('button',{name:'关闭',exact:true}).last().click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'料品管理',exact:true}).click()
  const table=page.locator('.material-table .el-table__body tr').filter({hasText:material.name})
  await table.locator('label.el-checkbox').click()
  await page.getByRole('button',{name:'编辑',exact:true}).filter({visible:true}).first().click()
  await editor.getByRole('tab',{name:'验证内容'}).click()
  await expect(editor.getByRole('row').filter({hasText:item.content})).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('料品验证关联.png')})
  await editor.getByRole('button',{name:'解除',exact:true}).click()
  await editor.getByRole('button',{name:'保存关联'}).click()
  await expect.poll(()=>links).toEqual([])
  expect(errors).toEqual([])
})

test('standard drawing versions and BOM files preserve published references over LAN HTTP', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  // 装饰性WebGPU背景另行验证，图纸流程在普通内网HTTP下执行。
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text() + ' ' + message.location().url) })
  const material = { id: 'version-material', materialCode: 'STD-001', name: '内部标准轴套', kind: 'Standard', supplyMode: 'Manufacture', unitCode: '001', specification: 'UT-01', brand: '内部', drawing2DAttachmentCount: 1, model3DAttachmentCount: 1, documentAttachmentCount: 0, enabledDrawing2DVersion: 1, enabledModel3DVersion: 1 }
  let files = ['Drawing2D','Model3D'].map(kind => ({ id: `${kind}-1`, materialId: material.id, kind, originalFileName: kind === 'Drawing2D' ? '轴套2D.pdf' : '轴套3D.step', fileLength: 20, sha256: 'A'.repeat(64), versionNumber: 1, isEnabled: true, uploadedBy: '标准化', uploadedAt: '2026-10-29T10:00:00Z' }))
  const frozenFiles = files.map(file => ({ ...file, fileName: file.originalFileName, source: '标准物料', purpose: file.kind === 'Drawing2D' ? '图纸' : '模型' }))
  let projectFiles = [...frozenFiles], rowVersion = 1
  const row = { id: 'standard-bom-file', projectId, kind: 'Standard', sequence: 1, drawingNumber: material.materialCode, name: material.name, quantity: 2, unit: '001', specification: 'UT-01', brand: '内部', revision: 'W1', isComplete: true, files: frozenFiles }
  await page.route('**/api/material-categories?*', route => route.fulfill({ json: [] }))
  await page.route('**/api/standard-library/categories*', route => route.fulfill({ json: [] }))
  await page.route('**/api/standard-library/materials?*', route => route.fulfill({ json: { items: [{ material, categories: [], coverImage: null }], total: 1, page: 1, pageSize: 50 } }))
  let uploadKind = 'Drawing2D'
  await page.route('**/api/materials/version-material/**', route => {
    const url = new URL(route.request().url())
    if (url.pathname.endsWith('/attachments/uploads')) { uploadKind = route.request().postDataJSON().kind; return route.fulfill({ json: { id: 'version-upload', chunkSize: 1048576 } }) }
    if (url.pathname.endsWith('/enable')) {
      const id = url.pathname.split('/').at(-2)!
      const file = files.find(file => file.id === id)!
      files = files.map(value => value.kind === file.kind ? { ...value, isEnabled: value.id === id } : value)
      if (file.kind === 'Drawing2D') material.enabledDrawing2DVersion = file.versionNumber
      else material.enabledModel3DVersion = file.versionNumber
      return route.fulfill({ json: files.find(value => value.id === id) })
    }
    return route.fulfill({ json: files.filter(file => !url.searchParams.get('kind') || file.kind === url.searchParams.get('kind')) })
  })
  await page.route('**/api/material-attachment-uploads/version-upload/**', route => {
    if (route.request().url().endsWith('/complete')) {
      const file = { ...files.find(file => file.kind === uploadKind)!, id: `${uploadKind}-2`, versionNumber: 2, isEnabled: false, originalFileName: uploadKind === 'Drawing2D' ? '轴套2D新版.pdf' : '轴套3D新版.step' }
      files.push(file)
      if (uploadKind === 'Drawing2D') material.drawing2DAttachmentCount++
      else material.model3DAttachmentCount++
      return route.fulfill({ json: file })
    }
    return route.fulfill({ status: 200, json: {} })
  })
  await page.route(`**/api/projects/${projectId}/boms/Standard*`, route => route.fulfill({ json: [row, { ...row, id: 'missing-code-row', drawingNumber: '', name: '未填写料号样例', files: [] }] }))
  await page.route(`**/api/projects/${projectId}/bom-versions*`, route => route.fulfill({ json: [{ id: 'frozen-bom', projectId, kind: 'Standard', versionNumber: 1, label: 'S-V01', state: 'Released', items: [row] }] }))
  await page.route(`**/api/projects/${projectId}/bom-files/standard-bom-file**`, route => {
    const url = new URL(route.request().url())
    if (url.pathname.endsWith('/uploads')) return route.fulfill({ json: { id: 'project-upload', chunkSize: 1048576 } })
    if (url.pathname.endsWith('/chunks/0')) return route.fulfill({ status: 204 })
    if (url.pathname.endsWith('/complete')) { projectFiles = [...projectFiles, { ...frozenFiles[0]!, id: 'agreement', kind: 'Document', fileName: '采购技术协议.pdf', source: '项目上传', purpose: '技术协议', versionNumber: 0 }]; rowVersion++ }
    return route.fulfill({ json: { files: url.searchParams.has('bomVersionId') ? frozenFiles : projectFiles, libraryUpdateAvailable: !url.searchParams.has('bomVersionId'), rowVersion, canEditFiles: !url.searchParams.has('bomVersionId'), isStandardLibraryMaterial: true } })
  })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/'); await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox',{ name: '账号' }).fill('admin'); await login.getByRole('textbox',{ name: '密码' }).fill('correct-password'); await login.getByRole('button',{ name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button',{ name: '标准物料', exact: true }).click()
  const materialRow = page.locator('.material-list-table .el-table__body tr').filter({hasText:'内部标准轴套'})
  await materialRow.locator('label.el-checkbox').click()
  await page.getByRole('button',{name:'维护',exact:true}).click()
  const editor = page.getByRole('dialog',{name:'料品明细',exact:true})
  await expect(editor.locator('.material-editor-file-list').nth(0)).toHaveAttribute('aria-label','2D图纸附件')
  await expect(editor.locator('.material-editor-file-list').nth(1)).toHaveAttribute('aria-label','3D附件')
  const section2d = editor.getByLabel('2D图纸附件',{exact:true})
  await editor.getByLabel('选择2D附件',{exact:true}).setInputFiles({name:'轴套2D新版.pdf',mimeType:'application/pdf',buffer:Buffer.from('test drawing')})
  await expect(section2d.getByRole('cell',{name:'V02',exact:true})).toBeVisible()
  await expect(section2d.getByRole('cell',{name:'V01 · 已启用',exact:true})).toBeVisible()
  await section2d.getByRole('button',{name:'版本管理',exact:true}).click()
  const versionDialog = page.getByRole('dialog',{name:'STD-001 · 2D图纸版本',exact:true})
  await versionDialog.getByRole('row').filter({hasText:'轴套2D新版.pdf'}).getByRole('button',{name:'启用',exact:true}).click()
  await page.getByRole('button',{name:'确认启用',exact:true}).click()
  await expect(versionDialog.locator('p strong')).toHaveText('V02')
  await versionDialog.getByRole('button',{name:'关闭',exact:true}).click()
  await expect(section2d.getByRole('cell',{name:'V02 · 已启用',exact:true})).toBeVisible()
  await expect(section2d.getByRole('cell',{name:'轴套2D.pdf',exact:true})).toBeVisible()
  await section2d.scrollIntoViewIfNeeded()
  await page.screenshot({path:testInfo.outputPath('material-detail-2d-above-3d.png'),fullPage:false})
  await editor.getByRole('button',{name:'取消',exact:true}).click()
  for (const [kind, label, name] of [['Model3D','3D模型','轴套3D新版.step']]) {
    await page.getByRole('button',{ name: `STD-001 · ${label}版本`, exact: true }).click()
    const dialog = page.getByRole('dialog',{ name: `STD-001 · ${label}版本`, exact: true })
    await dialog.getByLabel(`上传${label}新版本`).setInputFiles({ name: name!, mimeType: 'application/octet-stream', buffer: Buffer.from('test drawing') })
    await expect(dialog.getByRole('cell',{ name: 'V02', exact: true })).toBeVisible()
    await expect(dialog.locator('p strong')).toHaveText('V01')
    expect(files.find(file => file.kind === kind && file.isEnabled)?.versionNumber).toBe(1)
    await dialog.getByRole('row').filter({ hasText: name }).getByRole('button',{ name: '启用', exact: true }).click()
    await page.getByRole('button',{ name: '确认启用', exact: true }).click()
    await expect(dialog.locator('p strong')).toHaveText('V02')
    await expect(dialog.getByRole('button',{ name: '删除', exact: true })).toHaveCount(0)
    await page.screenshot({ path: testInfo.outputPath(`${kind}-versions.png`), fullPage: false })
    await dialog.getByRole('button',{ name: '关闭', exact: true }).click()
  }
  await page.locator('.pdm-sidebar').getByRole('button',{ name: '项目中心', exact: true }).click()
  await enterProject(page); await page.getByRole('button',{ name: 'BOM', exact: true }).click(); await page.getByRole('tab',{ name: /^标准件/ }).click()
  const bom = page.locator('.pdm-bom-table')
  await expect(bom.getByRole('columnheader',{ name: '图纸附件', exact: true })).toHaveCount(1)
  for (const label of ['2D图纸','3D模型','附件']) await expect(bom.getByRole('columnheader',{ name: label, exact: true })).toHaveCount(0)
  const info = bom.getByRole('button',{ name: '查看问题详情：未填写料号', exact: true })
  await expect(info).toHaveCount(0)
  const filesLink = page.getByRole('button',{ name: 'STD-001 · 图纸附件', exact: true })
  await expect(filesLink).toHaveText('查看（2）')
  await expect(filesLink).toHaveCSS('border-top-width', '0px')
  await filesLink.click()
  let dialog = page.getByRole('dialog',{ name: 'STD-001 · 图纸附件', exact: true })
  await expect(dialog.getByRole('cell',{ name: '2D图纸', exact: true })).toBeVisible()
  await expect(dialog.getByRole('cell',{ name: '3D模型', exact: true })).toBeVisible()
  await dialog.getByLabel('上传项目附件').setInputFiles({ name: '采购技术协议.pdf', mimeType: 'application/pdf', buffer: Buffer.from('agreement') })
  await expect(dialog.getByRole('cell',{ name: '采购技术协议.pdf', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-files-list.png'), fullPage: false })
  await dialog.getByRole('button',{ name: '关闭', exact: true }).click()
  await expect(filesLink).toHaveText('查看（3）')
  await page.screenshot({ path: testInfo.outputPath('bom-current-files.png'), fullPage: false })
  await page.getByRole('button',{ name: '选择发布包', exact: true }).click()
  await page.getByText('单版查看', { exact: true }).click()
  await page.getByLabel('选择BOM版本').selectOption('frozen-bom')
  await page.getByRole('button',{ name: 'STD-001 · 图纸附件', exact: true }).click()
  dialog = page.getByRole('dialog',{ name: 'STD-001 · 图纸附件', exact: true })
  await expect(dialog.getByRole('cell',{ name: '轴套2D.pdf', exact: true })).toBeVisible()
  await expect(dialog.getByLabel('上传项目附件')).toHaveCount(0)
  await expect(dialog.getByRole('cell',{ name: '采购技术协议.pdf', exact: true })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('bom-frozen-files.png'), fullPage: false })
  await page.setViewportSize({ width: 900, height: 900 })
  await expect(dialog.getByRole('button',{ name: '关闭', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-frozen-files-narrow.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('engineering kit library metadata uses material editor with read-only identity over LAN HTTP', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion:'2026.10.23.kit-metadata-qa', Desktop:{Version:'QA'}, SolidWorksAddin:{Version:'QA'} } }))
  await page.route('**/api/material-stock-plans', route => route.fulfill({json:[]}))
  await page.route('**/api/auth/heartbeat', route => route.fulfill({json:{}}))
  let kit = { id:'kit-metadata-qa',code:'UKIT-000003',name:'套件资料验证样本',model:'UTJ-10-0001',brand:'UPTON',description:'原备注',selectionAdvice:'',referencePrice:null as number|null,isRecommended:false,coverImageAttachmentId:null as string|null,
    currentReleasedRevisionId:'kit-released',revisions:[{id:'kit-released',kitId:'kit-metadata-qa',versionNumber:1,state:'Released',components:[]}],rowVersion:2,createdBy:'admin',createdAt:'2026-10-23T01:00:00Z',updatedBy:'admin',updatedAt:'2026-10-23T01:00:00Z' }
  const attachments: Array<{id:string;materialId:string;kind:string;originalFileName:string}> = []
  const requests: Array<Record<string,unknown>> = []
  const uploads = new Map<string,{kind:string;fileName:string}>()
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR0kAAAAASUVORK5CYII=','base64')
  await page.route(/\/api\/standard-library\/categories(?:\?.*)?$/, route => route.fulfill({json:[]}))
  await page.route('**/api/standard-library/materials?*', route => route.fulfill({json:{items:[{kit,categories:[],coverImage:attachments.find(item=>item.id===kit.coverImageAttachmentId)??null,
    material:{id:kit.id,materialCode:kit.code,name:kit.name,specification:kit.model,brand:kit.brand,remark:kit.description,selectionAdvice:kit.selectionAdvice,isRecommended:kit.isRecommended,coverImageAttachmentId:kit.coverImageAttachmentId,referencePrice:kit.referencePrice,
      rowVersion:kit.rowVersion,kind:'Standard',supplyMode:'Purchase',unitCode:'001',approvalStatus:'Approved',syncStatus:'Succeeded',u9SyncConfirmed:true,model3DAttachmentCount:attachments.filter(a=>a.kind==='Model3D').length,documentAttachmentCount:attachments.filter(a=>a.kind==='Document').length}}],total:1,page:1,pageSize:50}}))
  await page.route('**/api/materials/kit-metadata-qa/attachments', route => route.fulfill({json:attachments}))
  await page.route('**/api/materials/kit-metadata-qa/attachments/*/file', route => route.fulfill({contentType:'image/png',body:png}))
  await page.route('**/api/materials/kit-metadata-qa/attachments/uploads', route => {
    const input=route.request().postDataJSON();const id='kit-upload-'+uploads.size;uploads.set(id,input);return route.fulfill({json:{id,chunkSize:1024}})
  })
  await page.route('**/api/material-attachment-uploads/*/chunks/*', route => route.fulfill({status:204}))
  await page.route('**/api/material-attachment-uploads/*/complete', route => {
    const id=new URL(route.request().url()).pathname.split('/')[3]!,file=uploads.get(id)!
    const attachment={id:'attachment-'+id,materialId:kit.id,kind:file.kind,originalFileName:file.fileName};attachments.push(attachment);return route.fulfill({json:attachment})
  })
  await page.route('**/api/engineering-kits/kit-metadata-qa/library-metadata', route => {
    const input=route.request().postDataJSON();requests.push(input)
    expect(input.expectedRowVersion).toBe(kit.rowVersion);expect(input).not.toHaveProperty('name');expect(input).not.toHaveProperty('components')
    kit={...kit,description:input.remark,selectionAdvice:input.selectionAdvice??'',referencePrice:input.referencePrice??null,isRecommended:input.isRecommended,coverImageAttachmentId:input.coverImageAttachmentId,rowVersion:kit.rowVersion+1}
    return route.fulfill({json:kit})
  })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM');await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'标准物料',exact:true}).click()
  const open = async () => {const row=page.locator('.material-list-table .el-table__body tr').filter({hasText:'套件资料验证样本'});await expect(row.getByRole('button',{name:'套件资料验证样本',exact:true})).toHaveCount(0);await row.getByText('套件资料验证样本',{exact:true}).click();await expect(page.getByRole('dialog',{name:'套件资料维护'})).not.toBeVisible();if(!await row.getByRole('checkbox').isChecked())await row.locator('label.el-checkbox').click();await page.getByRole('button',{name:'维护',exact:true}).click();return page.getByRole('dialog',{name:'套件资料维护'})}
  let dialog=await open()
  for(const label of ['料号','名称','型号','品牌']) await expect(dialog.getByLabel(label,{exact:true})).toBeDisabled()
  await expect(dialog.getByLabel('料号',{exact:true})).toHaveValue('UKIT-000003');await expect(dialog.getByLabel('型号',{exact:true})).toHaveValue('UTJ-10-0001')
  await dialog.getByLabel('备注',{exact:true}).fill('适用于真空泵组合')
  await dialog.getByLabel('选型建议',{exact:true}).fill('优先用于真空系统，安装前核对接口')
  await dialog.getByLabel('选择套件图片').setInputFiles([{name:'封面.png',mimeType:'image/png',buffer:png},{name:'细节.png',mimeType:'image/png',buffer:png}])
  await expect(dialog.locator('.material-image-card')).toHaveCount(2)
  expect(requests[0]?.remark).toBe('原备注');await expect(dialog.getByLabel('备注',{exact:true})).toHaveValue('适用于真空泵组合')
  await dialog.getByRole('button',{name:'将 细节.png 设为封面',exact:true}).click()
  await expect.poll(()=>kit.coverImageAttachmentId).toBe(attachments[1]!.id)
  await dialog.getByRole('button',{name:'清除当前封面'}).click();await expect.poll(()=>kit.coverImageAttachmentId).toBe(null)
  await expect(dialog.locator('.material-image-card')).toHaveCount(2)
  await dialog.getByRole('button',{name:'将 封面.png 设为封面',exact:true}).click();await expect.poll(()=>kit.coverImageAttachmentId).toBe(attachments[0]!.id)
  await dialog.getByLabel('上传套件3D附件').setInputFiles({name:'组合泵.step',mimeType:'application/octet-stream',buffer:Buffer.from('step fixture')})
  await expect(dialog.getByRole('cell',{name:'组合泵.step',exact:true})).toBeVisible()
  await dialog.getByLabel('上传套件资料附件').setInputFiles({name:'选型资料.pdf',mimeType:'application/pdf',buffer:Buffer.from('pdf fixture')})
  await expect(dialog.getByRole('cell',{name:'选型资料.pdf',exact:true})).toBeVisible()
  await page.screenshot({path:testInfo.outputPath('kit-material-editor-desktop.png'),fullPage:false})
  await page.setViewportSize({width:780,height:900});await expect(dialog.getByRole('button',{name:'保存修改'})).toBeVisible()
  expect(await page.locator('body').evaluate(element=>element.scrollWidth<=innerWidth)).toBe(true)
  await page.screenshot({path:testInfo.outputPath('kit-material-editor-narrow.png'),fullPage:false})
  await dialog.getByRole('button',{name:'保存修改'}).click();await expect(dialog).not.toBeVisible()
  expect(kit.description).toBe('适用于真空泵组合');expect(kit.selectionAdvice).toBe('优先用于真空系统，安装前核对接口');expect(kit.currentReleasedRevisionId).toBe('kit-released')
  dialog=await open();await expect(dialog.getByLabel('备注',{exact:true})).toHaveValue(kit.description)
  await expect(dialog.getByLabel('选型建议',{exact:true})).toHaveValue(kit.selectionAdvice);await expect(dialog.locator('.material-image-card')).toHaveCount(2)
  expectNoRuntimeErrors(errors)
})

test('folder template save refreshes existing project permissions on LAN HTTP', async ({ page }) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-stock-plans', route => route.fulfill({ json: { enterpriseCode: '01', organizationCode: '7', items: [] } }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  let saved = false
  let reads = 0
  let created = false
  const folders = () => [
    { id: 'acl-root', rootProjectId: projectId, folderKey: 'root', templateKey: 'root', name: 'PRJ-REAL-001', purpose: 0, sortOrder: 0, isSystem: true, inheritPermissions: true, effectiveAccess: 127, permissions: [] },
    { id: 'acl-inherited', rootProjectId: projectId, parentFolderId: 'acl-root', folderKey: 'project-files', templateKey: 'project-files', name: '项目资料', purpose: 5, sortOrder: 10, isSystem: true, inheritPermissions: !saved, effectiveAccess: saved ? 3 : 15, permissions: [] },
    { id: 'acl-independent', rootProjectId: projectId, parentFolderId: 'acl-root', folderKey: 'purchase', templateKey: 'purchase', name: '独立权限目录', purpose: 5, sortOrder: 20, isSystem: true, inheritPermissions: true, effectiveAccess: 15, permissions: [{ principalType: 0, principalKey: 'Engineer', access: 15 }] },
    ...(created ? [{ id: 'acl-created', rootProjectId: projectId, parentFolderId: 'acl-inherited', folderKey: 'custom:created', templateKey: 'custom', name: '新建资料子目录', purpose: 5, sortOrder: 10, isSystem: false, inheritPermissions: true, effectiveAccess: saved ? 3 : 15, permissions: [] }] : []),
  ]
  await page.route(`**/api/projects/${projectId}/folders`, route => { reads++; return route.fulfill({ json: folders() }) })
  await page.route(`**/api/projects/${projectId}/folders/acl-inherited/children`, async route => {
    expect(route.request().postDataJSON().name).toBe('新建资料子目录')
    created = true; await route.fulfill({ json: folders().find(folder => folder.id === 'acl-created') })
  })
  await page.route('**/api/folder-template', async route => {
    if (route.request().method() === 'PUT') { saved = true; return route.fulfill({ json: route.request().postDataJSON().nodes }) }
    return route.fulfill({ json: [{ folderKey: 'project-files', name: '项目资料', purpose: 5, sortOrder: 10, isSystem: true, inheritPermissions: true, permissions: [] }] })
  })
  await page.route(`**/api/projects/${projectId}/files?*`, route => route.fulfill({ json: [] }))
  await page.goto('/'); await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page); await page.getByRole('button', { name: '文件', exact: true }).click()
  await page.locator('.pdm-folder-pane').getByText('项目资料', { exact: true }).click()
  await page.getByRole('button', { name: '新建文件夹', exact: true }).click()
  const prompt = page.getByRole('dialog', { name: '新建文件夹', exact: true })
  await prompt.getByRole('textbox').fill('新建资料子目录')
  await prompt.getByRole('button', { name: '确定', exact: true }).click()
  await expect.poll(() => created).toBe(true)
  await expect(page.locator('.pdm-global-status')).toContainText('文件夹已创建')
  await page.locator('.pdm-folder-pane .el-tree-node__content').filter({ hasText: '项目资料' }).locator('.el-tree-node__expand-icon').click()
  await expect(page.locator('.pdm-folder-pane')).toContainText('新建资料子目录')
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '编号与存储', exact: true }).click()
  await page.getByRole('tab', { name: '文件夹模板', exact: true }).click()
  await page.locator('.pdm-template-settings tbody tr').first().locator('.el-switch').click()
  const beforeSave = reads
  await page.getByRole('button', { name: '保存模板', exact: true }).click()
  await expect.poll(() => reads).toBeGreaterThan(beforeSave)
  await expect(page.locator('.pdm-global-status')).toContainText('独立权限保持不变')
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目中心', exact: true }).click()
  await page.getByRole('button', { name: '文件', exact: true }).click()
  await page.locator('.pdm-folder-pane').getByText('项目资料', { exact: true }).click()
  await expect(page.getByRole('button', { name: '新建文件夹', exact: true })).toHaveCount(0)
  await page.locator('.pdm-folder-pane').getByText('独立权限目录', { exact: true }).click()
  await expect(page.getByRole('button', { name: '新建文件夹', exact: true })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-folder-template-preserved.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('table column settings follow the account after clearing browser storage', async ({ page }) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/risk-overview', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const login = async (username: string) => {
    const form = page.getByLabel('登录PLM')
    await form.getByRole('textbox', { name: '账号' }).fill(username)
    await form.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await form.getByRole('button', { name: '登录', exact: true }).click()
    await enterProject(page)
  }
  const procurement = async () => {
    await page.getByRole('button', { name: '备料', exact: true }).click()
    return page.getByLabel('采购跟踪', { exact: true })
  }
  await page.goto('/'); await login('engineer')
  let panel = await procurement()
  const projectNumberColumns = ['项目号', '子项目号']
  for (const name of projectNumberColumns) await expect(panel.getByRole('columnheader', { name, exact: true })).toHaveCount(0)
  await panel.getByRole('button', { name: '列设置', exact: true }).click()
  let dialog = page.getByRole('dialog', { name: '采购跟踪列设置', exact: true })
  for (const name of projectNumberColumns) await dialog.getByText(name, { exact: true }).click()
  await dialog.getByText('PR', { exact: true }).click()
  await dialog.getByText('品牌', { exact: true }).click()
  await dialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(dialog).not.toBeVisible()
  await expect(panel.getByRole('columnheader', { name: 'PR', exact: true })).toBeVisible()
  for (const name of projectNumberColumns) await expect(panel.getByRole('columnheader', { name, exact: true })).toBeVisible()
  await expect(panel.getByRole('columnheader', { name: '品牌', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.getByRole('button', { name: '查看设置', exact: true }).click()
  await page.getByRole('button', { name: '列设置', exact: true }).click()
  const bomDialog = page.getByRole('dialog', { name: 'BOM列设置', exact: true })
  await bomDialog.getByText('备注信息', { exact: true }).click()
  await bomDialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(bomDialog).not.toBeVisible()
  await page.evaluate(() => { localStorage.clear(); sessionStorage.clear() }); await page.reload(); await login('engineer')
  panel = await procurement()
  await expect(panel.getByRole('columnheader', { name: 'PR', exact: true })).toBeVisible()
  for (const name of projectNumberColumns) await expect(panel.getByRole('columnheader', { name, exact: true })).toBeVisible()
  await expect(panel.getByRole('columnheader', { name: '品牌', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await expect(page.locator('.pdm-bom-table').getByRole('columnheader', { name: '备注信息', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: '退出', exact: true }).click(); await login('admin')
  panel = await procurement()
  await expect(panel.getByRole('columnheader', { name: 'PR', exact: true })).toHaveCount(0)
  await expect(panel.getByRole('columnheader', { name: '品牌', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '退出', exact: true }).click(); await login('engineer')
  panel = await procurement()
  await expect(panel.getByRole('columnheader', { name: 'PR', exact: true })).toBeVisible()
  await panel.getByRole('button', { name: '列设置', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '采购跟踪列设置', exact: true })
  await expect(dialog.getByRole('checkbox', { name: 'PR', exact: true })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: '品牌', exact: true })).not.toBeChecked()
  await page.screenshot({ path: join(tmpdir(), 'account-table-preferences-restored.png'), fullPage: false })
  await dialog.getByRole('button', { name: '恢复默认', exact: true }).click()
  for (const name of projectNumberColumns) await expect(dialog.getByRole('checkbox', { name, exact: true })).not.toBeChecked()
  await dialog.getByRole('button', { name: '保存', exact: true }).click(); await expect(dialog).not.toBeVisible()
  await page.evaluate(() => { localStorage.clear(); sessionStorage.clear() }); await page.reload(); await login('engineer')
  panel = await procurement()
  await expect(panel.getByRole('columnheader', { name: 'PR', exact: true })).toHaveCount(0)
  for (const name of projectNumberColumns) await expect(panel.getByRole('columnheader', { name, exact: true })).toHaveCount(0)
  await expect(panel.getByRole('columnheader', { name: '品牌', exact: true })).toBeVisible()
  expectNoRuntimeErrors(errors)
})

for (const [field,lookup] of [['型号','PK-MOUNT-01'],['物料编码','UKIT-000001']]) {
  test('BOM paginated insertion keeps typing visible and confirms kit details via '+field,async({page})=>{
    test.setTimeout(120_000);await mockPlanCompanionPanels(page);await page.setViewportSize({width:1958,height:1080})
    const errors:string[]=[],saves:any[]=[],expansions:any[]=[];page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error')errors.push(m.text())})
    const original=Array.from({length:160},(_,i)=>({id:'page-item-'+i,kind:'Standard',sequence:i+1,drawingNumber:'0102'+String(i+1).padStart(7,'0'),name:'已有物料'+i,specification:'ORIGINAL-'+i,brand:'UPTON',quantity:1,unit:'001',revision:'W1',complete:true,source:'Manual'}))
    const kit={id:'page-kit',code:'UKIT-000001',model:'PK-MOUNT-01',name:'分页确认套件',brand:'UPTON',currentReleasedRevisionId:'page-kit-release',revisions:[{id:'page-kit-release',versionNumber:1,state:'Released',components:[{id:'page-part-1',materialCode:'01029999001',materialName:'安装螺栓',specification:'M8',brand:'UPTON',quantity:5,unit:'001'},{id:'page-part-2',materialCode:'01029999002',materialName:'安装垫圈',specification:'D8',brand:'UPTON',quantity:2,unit:'001'}]}]}
    await page.route('**/api/engineering-kits?*',r=>r.fulfill({json:[kit]}));await page.route('**/api/material-code/resolve',r=>r.fulfill({json:[]}));await page.route('**/api/material-code/validate',r=>r.fulfill({json:[]}))
    await page.route('**/api/engineering-kits/*/expand',r=>{const input=r.request().postDataJSON();expansions.push(input);return r.fulfill({json:{referenceId:'page-reference',kitId:kit.id,revisionId:'page-kit-release',kitCode:kit.code,kitName:kit.name,versionNumber:1,kitQuantity:input.quantity,lines:kit.revisions[0]!.components.map(c=>({kitComponentId:c.id,materialCode:c.materialCode,materialName:c.materialName,specification:c.specification,brand:c.brand,quantity:c.quantity*input.quantity,unit:c.unit,isOptional:false}))}})})
    await page.route('**/api/projects/*/boms/Standard**',r=>{if(r.request().method()==='GET')return r.fulfill({json:original});const items=r.request().postDataJSON().items;saves.push(items);return r.fulfill({json:{items,draft:{id:'paged-draft',projectId,kind:'Standard',state:'Draft',versionNumber:1,label:'S-PAGED-V01',items:[],createdBy:'engineer',createdAt:'2026-10-23T04:00:00Z',updatedBy:'engineer',updatedAt:'2026-10-23T04:00:00Z'},draftItemIds:items.map((x:any)=>x.id),draftItemOverrides:[]}})})
    await page.goto('/',{waitUntil:'domcontentloaded'});const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click();await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:'标准件'}).click()
    await expect(page.getByLabel('BOM明细分页',{exact:true})).toContainText('1 / 4')
    if (field === '物料编码') {
      await page.locator('.pdm-bom-table tbody tr[data-row-index="49"]').scrollIntoViewIfNeeded()
      await page.getByRole('button', { name: '在第 50 行下方插入物料', exact: true }).click()
    }
    const name=field==='型号'?page.locator('tr.is-quick-entry input[aria-label="物料名称"]'):page.locator('tr.is-inserted-row input[aria-label="物料名称"]');await name.click();await page.keyboard.type('NEW-ROW',{delay:20})
    const row=page.locator('tr.is-inserted-row');await expect(row).toHaveAttribute('data-row-index',field==='型号'?'0':'50');await expect(row.getByLabel('物料名称',{exact:true})).toHaveValue('NEW-ROW');await expect(row.getByLabel('物料名称',{exact:true})).toBeFocused();await expect(page.getByLabel('BOM明细分页',{exact:true})).toContainText(field==='型号'?'1 / 4':'2 / 4')
    const input=row.getByLabel(field!,{exact:true});await input.click();await page.keyboard.type(lookup!,{delay:20});await page.keyboard.press('Tab')
    const dialog=page.getByRole('dialog',{name:'确认添加套件',exact:true});await expect(dialog).toBeVisible();const preview=dialog.getByRole('table',{name:'套件展开明细',exact:true});await expect(preview.locator('tbody tr')).toHaveCount(2);expect(expansions).toHaveLength(0);await dialog.getByLabel('套件数量',{exact:true}).fill('2');await expect(preview.locator('tbody tr').first().locator('td').last()).toHaveText('10');await expect(preview.locator('tbody tr').nth(1).locator('td').last()).toHaveText('4')
    await page.screenshot({path:join(tmpdir(),'pdm-kit-confirm-'+(field==='型号'?'model':'code')+'.png'),fullPage:false})
    await dialog.getByRole('button',{name:'取消',exact:true}).click();await expect(dialog).not.toBeVisible();expect(expansions).toHaveLength(0);await expect(row.getByLabel('物料名称',{exact:true})).toHaveValue('NEW-ROW');expect(saves).toHaveLength(0)
    await input.press('Enter');await expect(dialog).toBeVisible();await dialog.getByLabel('套件数量',{exact:true}).fill('2');await dialog.getByRole('button',{name:'确认添加到BOM',exact:true}).click();await expect(dialog).not.toBeVisible();expect(expansions).toHaveLength(1);await expect(page.locator('tr.is-inserted-row')).toHaveCount(2);await expect(page.getByLabel('BOM明细分页',{exact:true})).toContainText(field==='型号'?'1 / 4':'2 / 4');await expect(page.locator('tr.is-inserted-row').first().getByLabel('物料名称',{exact:true})).toHaveValue('安装螺栓')
    await page.screenshot({path:join(tmpdir(),'pdm-kit-insert-visible-'+(field==='型号'?'model':'code')+'.png'),fullPage:false})
    await page.locator('.pdm-bom-save-action').click();await expect.poll(()=>saves.length).toBe(1);expect(saves[0]).toHaveLength(162);expect(saves[0][field==='型号'?0:50].drawingNumber).toBe('01029999001');expect(saves[0][field==='型号'?1:51].drawingNumber).toBe('01029999002');expect(saves[0].filter((x:any)=>x.source==='EngineeringKit').map((x:any)=>x.quantity)).toEqual([10,4]);expect(saves[0].some((x:any)=>x.drawingNumber.startsWith('UKIT-'))).toBe(false);expect(original.every(old=>saves[0].some((x:any)=>x.id===old.id&&x.drawingNumber===old.drawingNumber&&x.quantity===1))).toBe(true)
    await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
  })
}

test('project record viewers can read history without note maintenance or plan access on LAN HTTP',async({page})=>{
  await page.clock.install()
  test.setTimeout(120_000);await mockPlanCompanionPanels(page);await page.setViewportSize({width:1959,height:1080})
  const errors:string[]=[],recordReads:string[]=[],writes:string[]=[];let planDenied=false
  page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error'&&!m.location().url.includes('/plan/portfolio'))errors.push(m.text())});page.on('request',r=>{const u=new URL(r.url());if(r.method()!=='GET'&&(u.pathname.endsWith('/manager-notes')||u.pathname.endsWith('/todos')))writes.push(u.pathname)})
  await page.route('**/api/projects/*/plan/portfolio',r=>r.fulfill(planDenied?{status:403,json:{message:'当前角色无权查看计划'}}:{json:{rootProjectId:projectId,currentStage:'Design',completionPercent:0,laggingProjectCount:0,riskProjectCount:0,projects:[{projectId,projectCode:'PRJ-REAL-001',projectName:'真实装配项目',isRoot:true,hasPlan:false,completionPercent:0,isLagging:false,isAtRisk:false}]}}))
  await page.route('**/api/projects/*/overview-records',r=>{const id=new URL(r.request().url()).pathname.split('/')[3]!;recordReads.push(id);return r.fulfill({json:[{id:'record-'+id,actor:'project-manager',action:'project.manager-note',entityType:'Project',entityId:id,detail:'项目经理填写的可见记录',occurredAt:'2026-10-23T06:00:00Z'}]})})
  await page.goto('/',{waitUntil:'domcontentloaded'});expect(await page.title()).toBe('UPTON-PLM');const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click();await enterProject(page)
  const record=page.getByRole('button',{name:'查看 PRJ-REAL-001 的日志',exact:true});await expect(record).toBeVisible();await record.click()
  const dialog=page.getByRole('dialog',{name:'项目日志 · PRJ-REAL-001',exact:true});await expect(dialog).toBeVisible();await expect(dialog).toContainText('项目经理填写的可见记录');await expect(dialog.getByLabel('项目备注内容',{exact:true})).toHaveCount(0);await expect(dialog.getByLabel('待办接收人',{exact:true})).toHaveCount(0);await expect(dialog.getByRole('button',{name:'保存记录',exact:true})).toHaveCount(0);await expect.poll(async()=>{const b=(await dialog.boundingBox())!;return b.x+b.width}).toBeLessThanOrEqual(1960);await expect.poll(()=>dialog.evaluate(el=>getComputedStyle(el).opacity)).toBe('1');await page.screenshot({path:join(tmpdir(),'pdm-project-record-readonly.png'),fullPage:false});await dialog.getByRole('button',{name:'关闭',exact:true}).click();await expect(dialog).not.toBeVisible()
  planDenied=true;const denied=page.waitForResponse(r=>new URL(r.url()).pathname.endsWith('/plan/portfolio')&&r.status()===403);await page.clock.fastForward(300_000);await denied
  const fallback=page.getByRole('button',{name:'查看记录',exact:true});await expect(fallback).toBeVisible();await fallback.click();await expect(dialog).toBeVisible();await expect(dialog).toContainText('项目经理填写的可见记录');await expect(dialog.getByRole('button',{name:'保存记录',exact:true})).toHaveCount(0);expect(recordReads).toContain(projectId);expect(writes).toEqual([])
  await page.setViewportSize({width:1000,height:900});await expect(dialog).toBeVisible();await expect.poll(async()=>{const b=(await dialog.boundingBox())!;return b.x+b.width}).toBeLessThanOrEqual(1001);await expect.poll(()=>dialog.evaluate(el=>getComputedStyle(el).opacity)).toBe('1');await page.screenshot({path:join(tmpdir(),'pdm-project-record-readonly-without-plan.png'),fullPage:false});await dialog.getByRole('button',{name:'关闭',exact:true}).click();await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
})

test('summary BOM duplicate kit and ordinary additions keep existing rows unchanged on LAN HTTP', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page); await mockBomHierarchySummary(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = [], saves: any[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`) })
  const original = { id: 'original-part', kind: 'Standard', sequence: 1, drawingNumber: '01029999001', name: '已有螺栓', specification: 'M8', brand: 'UPTON',
    quantity: 5, unit: '001', revision: 'W1', isComplete: true, summaryItemIds: ['original-part'], summaryFingerprint: 'original-fingerprint',
    source: 'EngineeringKit', engineeringKitReferenceId: 'original-kit-reference', engineeringKitCode: 'UKIT-000001' }
  await page.route('**/api/materials/matches**', route => route.fulfill({ json: [{ id: 'bolt-master', materialCode: original.drawingNumber, name: '普通螺栓', specification: 'M8', brand: 'UPTON',
    kind: 'Standard', unitCode: '001', approvalStatus: 'Approved', isArchived: false }] }))
  const kit = { id: 'duplicate-kit', code: 'UKIT-000001', name: '安装套件', currentReleasedRevisionId: 'duplicate-kit-release', revisions: [{ id: 'duplicate-kit-release', versionNumber: 1, state: 'Released',
    components: [{ id: 'bolt', materialCode: original.drawingNumber, materialName: '安装螺栓', specification: 'M8', quantity: 5, unit: '001', isOptional: false }] }] }
  let rows: any[] = [original]
  await page.route('**/api/engineering-kits?*', route => route.fulfill({ json: [kit] }))
  await page.route('**/api/engineering-kits/*/expand', route => route.fulfill({ json: { referenceId: 'new-kit-reference', kitId: kit.id, revisionId: 'duplicate-kit-release', kitCode: kit.code, kitName: kit.name,
    versionNumber: 1, kitQuantity: 1, lines: [{ kitComponentId: 'bolt', materialCode: original.drawingNumber, materialName: '安装螺栓', specification: 'M8', quantity: 5, unit: '001', isOptional: false }] } }))
  await page.route('**/api/projects/*/boms/Standard**', route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: rows })
    const input = route.request().postDataJSON(); saves.push(input)
    expect(input.summaryRows).toEqual([])
    rows = [...rows, ...input.items.map((item: any, index: number) => { const id = `added-${saves.length}-${index}`; return { ...item, id, summaryItemIds: [id], summaryFingerprint: `fingerprint-${id}`, isComplete: true } })]
    return route.fulfill({ json: { items: rows, draft: null } })
  })
  await page.goto('/'); await expect(page).toHaveTitle(/UPLM|PLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page); await page.getByRole('button', { name: 'BOM', exact: true }).click(); await page.getByRole('tab', { name: '标准件' }).click()
  await page.locator('tr.is-quick-entry').getByLabel('物料编码', { exact: true }).fill(kit.code); await page.keyboard.press('Tab')
  await page.getByRole('dialog', { name: '确认添加套件', exact: true }).getByRole('button', { name: '确认添加到BOM', exact: true }).click()
  await page.getByRole('button', { name: '确认引用', exact: true }).click()
  for (const width of [1959, 1280, 1000]) {
    await page.setViewportSize({ width, height: 1080 })
    const actions = page.locator('.pdm-bom-row-actions').filter({ has: page.locator('.pdm-bom-delete-draft-button') }).first()
    const layout = await actions.evaluate(element => {
      const controls = [...element.querySelectorAll('.pdm-bom-row-drag-handle, button')].map(control => control.getBoundingClientRect())
      const cell = element.closest('td')!.getBoundingClientRect()
      return { wrap: getComputedStyle(element).flexWrap, count: controls.length, centers: controls.map(rect => rect.y + rect.height / 2),
        left: Math.min(...controls.map(rect => rect.left)), right: Math.max(...controls.map(rect => rect.right)), cellLeft: cell.left, cellRight: cell.right }
    })
    expect(layout.count).toBe(3)
    expect(layout.wrap).toBe('nowrap')
    expect(Math.max(...layout.centers) - Math.min(...layout.centers)).toBeLessThan(2)
    expect(layout.left).toBeGreaterThanOrEqual(layout.cellLeft)
    expect(layout.right).toBeLessThanOrEqual(layout.cellRight)
    if (width === 1280) {
      await page.screenshot({ path: testInfo.outputPath('bom-three-row-actions-inline.png'), fullPage: false })
      await page.locator('.pdm-bom-table').screenshot({ path: testInfo.outputPath('bom-three-row-actions-table.png') })
    }
  }
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.locator('.pdm-bom-save-action').click(); await expect.poll(() => saves.length).toBe(1)
  expect(saves[0].items).toHaveLength(1)
  expect(saves[0].items[0]).toMatchObject({ quantity: 5, engineeringKitReferenceId: 'new-kit-reference' })
  await expect(page.locator('.pdm-global-status')).toContainText('BOM已保存')
  const code = page.locator('tr.is-quick-entry').getByLabel('物料编码', { exact: true })
  await code.fill(original.drawingNumber); await code.press('Tab')
  await expect(page.locator('.pdm-global-status')).toContainText(`已自动关联料品 ${original.drawingNumber}`)
  await page.locator('.pdm-bom-save-action').click(); await expect.poll(() => saves.length).toBe(2)
  expect(saves[1].items).toHaveLength(1)
  expect(saves[1].items[0]).toMatchObject({ drawingNumber: original.drawingNumber, quantity: 1 })
  expect(rows.find(item => item.id === original.id)).toMatchObject({ quantity: 5, engineeringKitReferenceId: 'original-kit-reference' })
  expect(rows.reduce((total, item) => total + item.quantity, 0)).toBe(11)
  await page.screenshot({ path: testInfo.outputPath('duplicate-kit-and-ordinary-saved.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('BOM indexes released kits by model and confirms duplicate models on LAN HTTP',async({page})=>{
  test.setTimeout(120_000);await mockPlanCompanionPanels(page);await page.setViewportSize({width:1958,height:1080})
  const errors:string[]=[],saves:any[]=[],expansions:any[]=[];let duplicate=false
  page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error')errors.push(m.text())})
  const kit={id:'kit-model-one',code:'UKIT-000001',model:'PK-MOUNT-01',name:'型号索引套件',brand:'UPTON',currentReleasedRevisionId:'kit-release',revisions:[{id:'kit-release',versionNumber:1,state:'Released',components:[{id:'kit-part-1',materialCode:'01029999001',materialName:'安装螺栓',specification:'M8',brand:'UPTON',quantity:5,unit:'001'},{id:'kit-part-2',materialCode:'01029999002',materialName:'安装垫圈',specification:'D8',brand:'UPTON',quantity:2,unit:'001'}]}]}
  await page.route('**/api/engineering-kits?*',r=>r.fulfill({json:duplicate?[kit,{...kit,id:'kit-model-two',code:'UKIT-000002',name:'同型号另一套件'}]:[kit]}))
  await page.route('**/api/engineering-kits/*/expand',async r=>{const input=r.request().postDataJSON();expansions.push(input);return r.fulfill({json:{referenceId:'kit-ref-'+expansions.length,kitId:kit.id,revisionId:'kit-release',kitCode:kit.code,kitName:kit.name,versionNumber:1,kitQuantity:input.quantity,lines:[{kitComponentId:'kit-part-1',materialCode:'01029999001',materialName:'安装螺栓',quantity:5*input.quantity,unit:'001',specification:'M8',brand:'UPTON',material:'钢',isOptional:false},{kitComponentId:'kit-part-2',materialCode:'01029999002',materialName:'安装垫圈',quantity:2*input.quantity,unit:'001',specification:'D8',brand:'UPTON',material:'钢',isOptional:false}]}})})
  await page.route('**/api/material-code/resolve',r=>r.fulfill({json:[]}))
  await page.route('**/api/material-code/validate',r=>r.fulfill({json:[]}))
  await page.route('**/boms/Standard?includeDraft=true',async r=>{const items=r.request().postDataJSON().items;saves.push(items);return r.fulfill({json:{items,draft:{id:'kit-saved-draft',projectId,kind:'Standard',state:'Draft',versionNumber:1,label:'S-KIT-V01',items:[],createdBy:'engineer',createdAt:'2026-10-23T03:00:00Z',updatedBy:'engineer',updatedAt:'2026-10-23T03:00:00Z'},draftItemIds:items.map((x:any)=>x.id),draftItemOverrides:[]}})})
  await page.goto('/',{waitUntil:'domcontentloaded'});expect(await page.title()).toBe('UPTON-PLM');const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'BOM',exact:true}).click();await page.getByRole('tab',{name:'标准件'}).click()
  let model=page.locator('tr.is-quick-entry input[aria-label="型号"]');await model.fill(' pk-mount-01 ');await model.press('Enter')
  const confirmation=page.getByRole('dialog',{name:'确认添加套件',exact:true});await expect(confirmation).toBeVisible();expect(expansions).toHaveLength(0);await expect(confirmation.getByRole('table',{name:'套件展开明细',exact:true}).locator('tbody tr')).toHaveCount(2);await confirmation.getByRole('button',{name:'确认添加到BOM',exact:true}).click();await expect.poll(()=>expansions.length).toBe(1);await expect(page.locator('.pdm-global-status')).toContainText('已确认添加套件 UKIT-000001');expect(saves).toHaveLength(0)
  await page.screenshot({path:join(tmpdir(),'pdm-bom-kit-model-expanded.png'),fullPage:false})
  await page.locator('.pdm-bom-save-action').click();await expect.poll(()=>saves.length).toBe(1)
  const children=saves[0].filter((x:any)=>x.source==='EngineeringKit');expect(children.map((x:any)=>x.drawingNumber)).toEqual(['01029999001','01029999002']);expect(children.map((x:any)=>x.quantity)).toEqual([5,2]);expect(children.every((x:any)=>x.engineeringKitRevisionId==='kit-release')).toBe(true)
  duplicate=true;model=page.locator('tr.is-quick-entry input[aria-label="型号"]');await model.fill('PK-MOUNT-01');await model.press('Tab')
  const choice=page.getByRole('dialog',{name:'确认添加套件',exact:true});await expect(choice).toBeVisible();await expect(choice.locator('.pdm-kit-reference-list tbody tr')).toHaveCount(2);await expect(choice.getByRole('columnheader',{name:'型号',exact:true})).toBeVisible();expect(expansions).toHaveLength(1)
  await choice.getByLabel('搜索套件',{exact:true}).fill('mount');await expect(choice.locator('.pdm-kit-reference-list tbody tr')).toHaveCount(2);await choice.getByLabel('套件数量',{exact:true}).fill('2')
  await page.screenshot({path:join(tmpdir(),'pdm-bom-kit-model-choices.png'),fullPage:false})
  await page.setViewportSize({width:1000,height:900});await expect(choice).toBeVisible();const box=(await choice.boundingBox())!;expect(box.x+box.width).toBeLessThanOrEqual(1001);await page.screenshot({path:join(tmpdir(),'pdm-bom-kit-model-choices-narrow.png'),fullPage:false})
  await choice.getByRole('button',{name:'取消',exact:true}).click();await expect(choice).not.toBeVisible();await page.setViewportSize({width:1958,height:1080});await page.locator('.pdm-bom-save-action').click();await expect(page.locator('.pdm-global-status')).toContainText('套件型号尚未展开');expect(saves).toHaveLength(1)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
})

test('manual work hour reminders repeat and show explicit skip reasons on LAN HTTP',async({page})=>{
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page);await page.setViewportSize({width:1958,height:1080});await page.clock.setFixedTime(new Date('2026-10-23T01:20:00Z'))
  const errors:string[]=[],sent:string[][]=[];let paused=false
  page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error')errors.push(m.text())})
  const view:WorkHoursView={today:'2026-10-23',startDate:'2026-10-22',username:'engineer',displayName:'技术助理',scope:'授权部门',defaultDepartment:'设计部',canManage:true,manageableUsernames:['worker'],people:[{username:'worker',displayName:'员工甲',department:'设计部',isActive:true}],projects:[],sheets:[],compliance:[{username:'worker',days:[{date:'2026-10-22',expected:8,actual:0,status:'未填写',muted:false,reason:''}]}]}
  await page.route('**/api/work-hours**',async r=>{if(r.request().method()==='POST'&&new URL(r.request().url()).pathname.endsWith('/remind')){const names=r.request().postDataJSON().usernames;sent.push(names);return r.fulfill({json:{sent:paused?0:1,skipped:paused?1:0,results:[{username:'worker',displayName:'员工甲',sent:!paused,reason:paused?'缺填日期已暂停提醒':'已发送站内工时提醒'}]}})}return r.fulfill({json:view})})
  await page.goto('/',{waitUntil:'domcontentloaded'});expect(await page.title()).toBe('UPTON-PLM');const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'工时管理',exact:true}).click();const panel=page.getByRole('region',{name:'工时管理',exact:true});await panel.getByRole('button',{name:'汇总工时',exact:true}).click();const checks=panel.getByRole('region',{name:'人员填报完整性',exact:true})
  await expect(checks).not.toContainText('每人每天最多一次');await expect(checks).not.toContainText('手动提醒可以再次发送')
  for(let i=0;i<2;i++){await checks.getByRole('button',{name:'提醒',exact:true}).click();await expect.poll(()=>sent.length).toBe(i+1);await expect(page.locator('.pdm-global-status')).toContainText('已向1人发送站内工时提醒')}
  await checks.getByRole('button',{name:'提醒当前缺填人员',exact:true}).click();await expect.poll(()=>sent.length).toBe(3);expect(sent).toEqual([['worker'],['worker'],['worker']]);await expect(checks).toContainText('1天待处理')
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-manual-reminder.png'),fullPage:false})
  paused=true;await checks.getByRole('button',{name:'提醒',exact:true}).click();await expect(page.locator('.pdm-global-status')).toContainText('本次未发送提醒：员工甲：缺填日期已暂停提醒。');await expect(page.locator('.pdm-global-status')).not.toHaveClass(/is-success/)
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-reminder-skip.png'),fullPage:false});await page.setViewportSize({width:1000,height:900});await expect(checks).toBeVisible();await page.screenshot({path:join(tmpdir(),'pdm-work-hours-reminder-narrow.png'),fullPage:false});expectNoRuntimeErrors(errors);await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('drawing published revisions stay distinct from working archive ids on LAN HTTP', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`) })
  const rows = [
    { id: 'revision-a', sourceDocumentId: 'doc-part', sequence: 1, drawingNumber: 'PART-A', name: '已发布底板', revision: 'W1' },
    { id: 'revision-b', sourceDocumentId: 'model-b', sequence: 2, drawingNumber: 'PART-B', name: '修改中的支架', revision: 'A-W2' },
    { id: 'revision-first', sourceDocumentId: 'model-first', sequence: 3, drawingNumber: 'PART-FIRST', name: '首次设计件', revision: 'W7' },
  ].map(item => ({ ...item, kind: 'NonStandard', quantity: 1, unit: '001', material: '钢', isComplete: true, source: 'Auto' }))
  await page.route(new RegExp(`/api/projects/${projectId}/boms/NonStandard(?:\\?.*)?$`), route => route.fulfill({ json: rows }))
  await page.route(`**/api/projects/${projectId}/release-packages`, route => route.fulfill({ json: [{
    id: 'revision-release', number: 'RP-REVISION-A', state: 5, scope: 'NonStandardWithDrawing', createdAt: '2026-10-21T00:00:00Z', publishedAt: '2026-10-21T01:00:00Z',
    standardBomSnapshot: [], nonStandardBomSnapshot: [rows[0]], electricalBomSnapshot: [], selectedBomItemIds: ['revision-a'], approvalTasks: [],
    versionBindings: [{ documentId: 'doc-part', versionId: 'frozen-work', revision: 'W1', targetRevision: 'A', publish: true, requiresPromotion: true, sha256: 'hash' }],
  }] }))
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '非标件' }).click()
  const table = page.locator('.pdm-bom-table')
  await expect(table.getByRole('columnheader', { name: '发布版本', exact: true })).toBeVisible()
  const first = table.locator('tbody tr').filter({ has: page.locator('[title="已发布；存档版本：W1"]') })
  await expect(first.locator('[title="已发布；存档版本：W1"]')).toHaveText('A')
  const pendingRevision = table.locator('[title="未发布；存档版本：A-W2"]')
  await expect(pendingRevision).toHaveText('未发布')
  expect(await pendingRevision.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await expect(table.locator('[title="未发布；存档版本：W7"]')).toHaveText('未发布')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  if (process.env.PDM_REVISION_SCREENSHOT_DIR) {
    await page.screenshot({ path: join(process.env.PDM_REVISION_SCREENSHOT_DIR, 'drawing-revision-desktop.png'), fullPage: false })
  }
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.getByRole('tab', { name: '非标件' }).click()
  await expect(first.locator('[title="已发布；存档版本：W1"]')).toHaveText('A')
  await page.setViewportSize({ width: 1000, height: 900 })
  await expect(pendingRevision).toHaveText('未发布')
  if (process.env.PDM_REVISION_SCREENSHOT_DIR) {
    await page.screenshot({ path: join(process.env.PDM_REVISION_SCREENSHOT_DIR, 'drawing-revision-narrow.png'), fullPage: false })
  }
  expect(rows.map(item => item.revision)).toEqual(['W1', 'A-W2', 'W7'])
  expectNoRuntimeErrors(errors)
})

test('nonstandard procurement uses manufacturing quantities, batches and exports on LAN HTTP',async({page})=>{
  await mockPlanCompanionPanels(page)
  await page.setViewportSize({width:1916,height:1080})
  const errors:string[]=[],inventoryRequests:string[]=[],refreshRequests:string[]=[]
  page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error')errors.push(m.text())})
  page.on('request',r=>{if(r.url().includes('/api/material-inventory'))inventoryRequests.push(r.url());if(r.url().includes('/procurement-tracking/refresh'))refreshRequests.push(r.url())})
  const base={projectCode:'PRJ-REAL-001',materialCode:'02040001',materialName:'非标底板',specification:'BASE-42',quantity:10,bomKind:'非标件',releasePackageNumber:'RP-MFG-0001',purchaseRequisitionNumbers:[],purchaseRequisitionStatus:'',purchaseOrderNumbers:[],purchaseOrderStatus:'',purchaseQuantity:999,arrivedQuantity:999,requestedQuantity:null,approvedQuantity:null,warehouseMovements:[],details:[]}
  const movement={id:'move',requestId:'req',lotId:'lot',kind:'QualityReceived',quantity:8,actor:'制造人员',occurredAt:'2026-10-21T10:00:00+08:00',note:'分批交检，待完成检验'}
  const manufacturing={releasePackageId:'release',lineId:'line',revision:'A',publishedAt:'2026-10-20T10:00:00+08:00',receivedAt:'2026-10-21T09:00:00+08:00',status:'质检',assignedQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,responsible:'制造负责人',suppliers:'外协厂',requiredOn:'2026-10-24',forecastOn:'2026-10-26',qualifiedAt:'2026-10-21',issuedAt:'2026-10-21',batches:[{id:'batch-external',route:'External',quantity:10,status:'质检',supplier:'外协厂',assignee:'制造负责人',promisedOn:'2026-10-26',deliveredQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,history:[movement]}]}
  const response:any={projectId,projectCode:'PRJ-REAL-001',hasPublishedBom:true,manufacturingReadAt:'2026-10-22T10:00:00+08:00',items:[{...base,sequence:1,manufacturing},{...base,sequence:2,quantity:2,manufacturing:{...manufacturing,lineId:'line-b',revision:'B',receivedAt:null,status:'待生产接收',assignedQuantity:0,submittedQuantity:0,qualifiedQuantity:0,issuedQuantity:0,responsible:null,suppliers:null,forecastOn:null,batches:[]}}]}
  await page.route(`**/api/projects/${projectId}/procurement-tracking`,r=>r.fulfill({json:response}))
  await page.route(`**/api/projects/${projectId}/export-metadata`,r=>r.fulfill({json:{title:'物料跟踪',company:'测试公司',scope:'当前项目',versionLabel:'版本',version:'测试',exportedAt:'2026-10-22T10:00:00+08:00',exportedBy:'测试人员',fields:[]}}))
  await page.route('**/api/material-inventory?*',r=>r.fulfill({json:{items:[],total:0,lastSuccessfulRefreshAt:'2026-10-22T10:00:00+08:00',warehouseNames:[]}}))
  await page.goto('/');expect(await page.title()).toBe('UPTON-PLM')
  const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page);await page.getByRole('button',{name:'备料',exact:true}).click()
  const panel=page.getByLabel('采购跟踪',{exact:true}),rows=panel.locator('.el-table__body tbody tr')
  const expectOriginalHeaders=async()=>{
    const headers=(await panel.locator('.el-table__header th').allTextContents()).map(label=>label.trim())
    expect(headers).toEqual(expect.arrayContaining(['库存','请购状态','请购日期','PO','采购状态','采购员','购买数','到货数','入库日期','入库数','出库日期','出库数']))
    expect(headers.some(label=>/[／/]/.test(label))).toBe(false)
    await expect(panel.getByRole('button',{name:'筛选请购状态',exact:true})).toHaveText('全部请购状态')
    await expect(panel.getByRole('button',{name:'筛选采购状态',exact:true})).toHaveText('全部采购状态')
    await expect(panel.getByRole('button',{name:'筛选采购员',exact:true})).toHaveText('全部采购员')
  }
  const stats = panel.locator('.procurement-stats-card')
  const statsLabels = ['齐套率','超期物料','交期不符','缺料风险','关键物料','待落实物料']
  await expect(rows).toHaveCount(2);await expect(stats.locator('.procurement-stats-card__label')).toHaveText(statsLabels);await expect(panel).not.toContainText('无PO')
  await expect(stats.first().locator('.procurement-stats-card__value')).toHaveText('0%')
  await expect(stats.last().locator('.procurement-stats-card__value')).toHaveText('1')
  await expectOriginalHeaders()
  await panel.getByRole('button',{name:'列设置',exact:true}).click()
  const columnSettings=page.getByRole('dialog',{name:'采购跟踪列设置',exact:true})
  await columnSettings.getByText('PR',{exact:true}).click()
  await expect(columnSettings.getByRole('checkbox',{name:'PR',exact:true})).toBeChecked()
  await columnSettings.getByRole('button',{name:'保存',exact:true}).click()
  await expect(panel.getByRole('columnheader',{name:'PR',exact:true})).toBeVisible()
  await expect(panel.getByRole('columnheader',{name:'PO',exact:true})).toBeVisible()
  await expect(panel.getByRole('button',{name:'库存设置',exact:true})).toHaveCount(0)
  const first=rows.first();await expect(first).toContainText('制造中心');await expect(first).not.toContainText('999')
  expect(inventoryRequests).toEqual([])
  await panel.getByRole('button',{name:'查看非标底板制造明细',exact:true}).first().click()
  const drawer=page.getByRole('dialog',{name:'非标件制造明细',exact:true});await expect(drawer).toContainText('RP-MFG-0001');await expect(drawer).toContainText('外协厂');await expect(drawer).toContainText('分批交检，待完成检验')
  await expect.poll(async()=>{const b=(await drawer.boundingBox())!;return b.x+b.width}).toBeLessThanOrEqual(1917)
  await page.screenshot({path:join(tmpdir(),'pdm-procurement-manufacturing-batches.png'),fullPage:false})
  await drawer.getByRole('button',{name:'关闭此对话框'}).click();await expect(drawer).not.toBeVisible()
  const downloaded=page.waitForEvent('download');await panel.getByRole('button',{name:'导出 Excel',exact:true}).click();expect((await downloaded).suggestedFilename()).toMatch(/物料状态清单.*xlsx$/)
  await panel.getByRole('button',{name:'刷新',exact:true}).click();expect(refreshRequests).toEqual([]);expect(inventoryRequests).toEqual([])
  await page.screenshot({path:join(tmpdir(),'pdm-procurement-manufacturing.png'),fullPage:false})
  await page.setViewportSize({width:1000,height:900});await expect(panel).toBeVisible();await panel.getByRole('button',{name:'查看非标底板制造明细',exact:true}).first().click();await expect(drawer).toContainText('外协厂');await expect.poll(async()=>{const b=(await drawer.boundingBox())!;return b.x+b.width}).toBeLessThanOrEqual(1001);await page.screenshot({path:join(tmpdir(),'pdm-procurement-manufacturing-narrow.png'),fullPage:false})
  await drawer.getByRole('button',{name:'关闭此对话框'}).click();await expect(drawer).not.toBeVisible();await page.setViewportSize({width:1916,height:1080})
  response.items.push({...base,sequence:3,bomKind:'标准件',materialName:'标准紧固件',quantity:2,purchaseOrderNumbers:['PO-STD'],purchaseRequisitionNumbers:['PR-STD'],purchaseRequisitionStatus:'已核准',purchaseOrderStatus:'执行中',purchaseQuantity:2,arrivedQuantity:1})
  await panel.getByRole('button',{name:'刷新',exact:true}).click();await expect(rows).toHaveCount(3)
  await expectOriginalHeaders()
  await expect(stats.locator('.procurement-stats-card__label')).toHaveText(statsLabels);await expect(stats.first().locator('.procurement-stats-card__value')).toHaveText('0%');await expect(rows.last()).toContainText('PO-STD');await expect(rows.last()).toContainText('U9C')
  await expect.poll(()=>inventoryRequests.length).toBeGreaterThan(0)
  await page.screenshot({path:join(tmpdir(),'pdm-procurement-mixed-sources.png'),fullPage:false})
  await panel.getByLabel('筛选物料分类').selectOption('标准件');await expect(rows).toHaveCount(1);await expectOriginalHeaders()
  await expect(stats.locator('.procurement-stats-card__label')).toHaveText(statsLabels);await expect(stats.first().locator('.procurement-stats-card__value')).toHaveText('0%')
  await panel.getByLabel('筛选物料分类').selectOption('非标件');await expect(rows).toHaveCount(2);await expectOriginalHeaders()
  await expect(stats.locator('.procurement-stats-card__label')).toHaveText(statsLabels);await expect(stats.first().locator('.procurement-stats-card__value')).toHaveText('0%')
  await panel.getByRole('button',{name:'筛选采购状态',exact:true}).click();await page.locator('.procurement-tracking__multi-options:visible').getByRole('checkbox',{name:'待生产接收',exact:true}).check();await expect(rows).toHaveCount(1);await expect(rows).toContainText('B')
  expectNoRuntimeErrors(errors);await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('work hours organization tree scopes personnel, charts and completeness on LAN HTTP',async({page})=>{
  await mockPlanCompanionPanels(page)
  await page.clock.setFixedTime(new Date('2026-10-21T02:00:00Z'))
  await page.setViewportSize({width:1916,height:1080})
  const errors:string[]=[]
  page.on('pageerror',error=>errors.push(error.message))
  page.on('console',message=>{if((message.type()==='error'||message.type()==='warning')&&!/Component "El(Drawer|Dialog)" has already been registered/.test(message.text()))errors.push(message.text())})
  const project={id:'hours-root',code:'P700012',name:'装配设备',rootProjectId:'hours-root',rootProjectCode:'P700012',rootProjectName:'装配设备'}
  const people=[{username:'a',displayName:'员工甲',department:'机械组',departmentId:'t2-mech',isActive:true},{username:'b',displayName:'员工乙',department:'电气组',departmentId:'t2-elec',isActive:true},{username:'c',displayName:'员工丙',department:'机械组',departmentId:'t3-mech',isActive:true}]
  const value:WorkHoursView={today:'2026-10-21',startDate:'2026-10-20',username:'admin',displayName:'系统管理员',scope:'当前公司',people,projects:[project],defaultDepartmentId:'t2-mech',organizationUnits:[
    {id:'t2',parentUnitId:null,name:'T2事业部',sortOrder:1,isActive:true},{id:'t2-mech',parentUnitId:'t2',name:'机械组',sortOrder:1,isActive:true},{id:'t2-elec',parentUnitId:'t2',name:'电气组',sortOrder:2,isActive:true},
    {id:'t3',parentUnitId:null,name:'T3事业部',sortOrder:2,isActive:true},{id:'t3-mech',parentUnitId:'t3',name:'机械组',sortOrder:1,isActive:true}],
    sheets:people.map((p,i)=>({companyId:'org-ks',username:p.username,month:'2026-10',rowVersion:1,history:[],entries:[{...project,id:`entry-${i}`,projectId:project.id,projectCode:project.code,projectName:project.name,date:'2026-10-20',location:'厂内',hours:[8,4,6][i]!}]})),
    compliance:people.map((p,i)=>({username:p.username,days:[{date:'2026-10-20',expected:8,actual:[8,4,6][i]!,status:i===0?'完整':'填写不完整',muted:false,reason:''}]}))}
  await page.route('**/api/work-hours**',route=>route.fulfill({json:value}))
  await page.goto('/')
  expect(await page.title()).toBe('UPTON-PLM')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'工时管理',exact:true}).click()
  const panel=page.getByRole('region',{name:'工时管理',exact:true})
  await panel.getByRole('button',{name:'汇总工时',exact:true}).click()
  const department=panel.getByRole('combobox',{name:'汇总部门',exact:true}),staff=panel.getByLabel('汇总人员',{exact:true})
  const expectStaff = async (names:string[]) => { await staff.click(); const popup=page.locator(`[id="${await staff.getAttribute('aria-controls')}"]`); await expect(popup.getByRole('option')).toHaveText(names); await staff.press('Escape') }
  await expectStaff(['全部','员工甲'])
  await expect(panel.locator('.wh-toolbar')).toHaveCount(0)
  const bottom=panel.locator('.wh-report-bottom'),left=bottom.getByRole('region',{name:'人员填报完整性',exact:true}),right=bottom.getByRole('region',{name:'工时统计列表',exact:true})
  const [lb,rb,dc,pc]=await Promise.all([left.boundingBox(),right.boundingBox(),panel.locator('.wh-charts>section').nth(0).boundingBox(),panel.locator('.wh-charts>section').nth(1).boundingBox()])
  expect(Math.abs(lb!.width-rb!.width)).toBeLessThan(1);expect(lb!.height).toBe(rb!.height);expect(lb!.y).toBe(rb!.y);expect(rb!.x).toBeGreaterThan(lb!.x)
  expect(Math.abs(dc!.width-pc!.width)).toBeLessThan(1);expect(dc!.height).toBe(pc!.height);expect(dc!.y).toBe(pc!.y)
  await expect(left).not.toContainText('暂停提醒仍显示缺填');await expect(left).not.toContainText('自动提醒在北京时间9点后检查')
  await expect(right.getByRole('button',{name:'导出Excel',exact:true})).toBeVisible()
  await department.click()
  const tree=page.getByRole('tree')
  const t2=tree.getByRole('treeitem').filter({has:page.getByRole('option',{name:'T2事业部',exact:true})}).first()
  if(await t2.getAttribute('aria-expanded')==='true')await t2.locator(':scope > .el-tree-node__content > .el-tree-node__expand-icon').click()
  await t2.locator(':scope > .el-tree-node__content > .el-tree-node__expand-icon').click()
  await expect(t2.getByText('机械组',{exact:true})).toBeVisible()
  await expect(t2.getByText('电气组',{exact:true})).toBeVisible()
  await expect.poll(async()=> (await t2.boundingBox())!.height).toBeGreaterThan(70)
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-organization-tree.png'),fullPage:false})
  await t2.getByText('T2事业部',{exact:true}).click()
  await expectStaff(['全部','员工甲','员工乙'])
  await expect(panel.locator('.wh-report-summary strong').first()).toHaveText('12 小时')
  await staff.click(); await page.getByRole('option',{name:'员工乙',exact:true}).click()
  await expect(panel.locator('.wh-report-summary strong').first()).toHaveText('4 小时')
  await department.click();await tree.getByText('T3事业部',{exact:true}).click()
  await expect(staff).toHaveValue('')
  await expectStaff(['全部','员工丙'])
  await expect(panel.locator('.wh-report-summary strong').first()).toHaveText('6 小时')
  await expect(panel.locator('.wh-report-table tbody')).toContainText('员工丙')
  await expect(panel.locator('.wh-report-table tbody')).not.toContainText('员工甲')
  await expect(panel.getByRole('region',{name:'人员填报完整性'}).locator('tbody')).toContainText('员工丙')
  await expect(panel.getByRole('region',{name:'人员填报完整性'}).locator('tbody')).not.toContainText('员工乙')
  await expect(panel.getByRole('region',{name:'每日工时统计'})).toContainText('6')
  const projectBars=panel.getByRole('group',{name:'项目投入厂内与厂外工时，单位小时',exact:true})
  await expect(projectBars.locator('button')).toHaveCount(1);await expect(projectBars).toContainText('6')
  await projectBars.getByRole('button',{name:'查看P700012项目工时明细',exact:true}).click()
  const projectDetail=page.getByRole('dialog',{name:'P700012 · 装配设备',exact:true});await expect(projectDetail).toContainText('员工丙');await projectDetail.getByRole('button',{name:'关闭此对话框'}).click();await expect(projectDetail).not.toBeVisible()
  await right.getByRole('button',{name:'按项目',exact:true}).click();await expect(right.locator('tbody')).toContainText('6小时')
  await right.getByRole('button',{name:'填报明细',exact:true}).click();await expect(right.locator('thead')).toContainText('日期');await expect(right.locator('tbody')).toContainText('装配设备')
  await right.getByRole('button',{name:'按人员',exact:true}).click();await expect(right.locator('tbody')).toContainText('员工丙')
  const download=page.waitForEvent('download');await panel.getByRole('button',{name:'导出Excel',exact:true}).click();expect((await download).suggestedFilename()).toMatch(/工时汇总.*\.xlsx$/)
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-organization-filtered.png'),fullPage:false})
  await department.hover();await panel.locator('.el-select__clear').click()
  await expectStaff(['全部','员工甲','员工乙','员工丙'])
  await expect(panel.locator('.wh-report-summary strong').first()).toHaveText('18 小时')
  await page.setViewportSize({width:1000,height:900})
  await expect(department).toBeVisible();await department.click();await tree.getByText('T3事业部',{exact:true}).click()
  await expectStaff(['全部','员工丙'])
  await expect(tree).not.toBeVisible()
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-organization-narrow.png'),fullPage:false})
  const [narrowLeft,narrowRight]=await Promise.all([left.boundingBox(),right.boundingBox()]);expect(narrowLeft!.width).toBe(narrowRight!.width);expect(narrowLeft!.height).toBe(narrowRight!.height);expect(narrowRight!.y).toBeGreaterThanOrEqual(narrowLeft!.y+narrowLeft!.height)
  await panel.getByLabel('汇总所在地',{exact:true}).selectOption('厂外');await expect(panel.locator('.wh-project-chart .wh-daily-chart__empty')).toHaveText('当前范围暂无工时记录');await expect(right.locator('.wh-empty')).toContainText('没有填报记录');await expect(left).toContainText('员工丙')
  expectNoRuntimeErrors(errors);await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('work hours settings, completeness, mute and audited correction work on LAN HTTP', async ({ page }) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await page.clock.setFixedTime(new Date('2026-10-21T02:00:00Z'))
  await page.setViewportSize({width:1916,height:1080})
  const errors: string[] = [], writes: Array<{path:string;input:any}> = []
  page.on('pageerror',error=>errors.push(error.message))
  page.on('console',message=>{if(message.type()==='error')errors.push(message.text())})
  const person={username:'hours-worker',displayName:'员工甲',department:'设计部',isActive:true}
  const project={id:'hours-child',code:'P700012-1',name:'上料单元',rootProjectId:'hours-root',rootProjectCode:'P700012',rootProjectName:'装配设备'}
  const entry={...project,id:'hours-entry',projectId:project.id,projectCode:project.code,projectName:project.name,date:'2026-10-20',location:'厂内',hours:4}
  const value:WorkHoursView={today:'2026-10-21',startDate:'2026-10-20',username:'admin',displayName:'系统管理员',scope:'当前公司',people:[person,{username:'test',displayName:'测试账号',department:'设计部',isActive:true}],projects:[project],sheets:[{companyId:'org-ks',username:person.username,month:'2026-10',rowVersion:1,entries:[entry],history:[]}],canManage:true,manageableUsernames:[person.username],defaultDepartment:'设计部',compliance:[{username:person.username,days:[{date:'2026-10-20',expected:8,actual:4,status:'填写不完整',muted:false,reason:''}]}]}
  const settings:WorkHoursManagement={today:value.today,rowVersion:1,canAuthorize:true,scope:'当前公司',people:value.people,units:[{id:'unit-design',name:'设计部'}],assistants:[{username:'assistant',displayName:'技术助理',department:'设计部',isActive:true}],requirements:[{id:'requirement',username:person.username,from:'2026-10-20',to:null,hours:8}],exceptions:[],grants:[],history:[]}
  settings.departmentGroups=[{id:'unit-design',name:'设计部',participating:true,people:[{...person,required:true,canEdit:false}]},{id:'unit-assembly',name:'装配部',participating:true,people:[{username:'assembly-worker',displayName:'员工乙',department:'装配组',isActive:true,required:false,canEdit:false}]}]
  await page.route('**/api/work-hours**',async route=>{
    const request=route.request(),path=new URL(request.url()).pathname
    if(request.method()!=='GET'){
      const input=request.postDataJSON();writes.push({path,input})
      if(path.endsWith('/settings')){settings.rowVersion++;for(const change of input.departments){settings.departmentGroups!.find(g=>g.id===change.unitId)!.participating=change.participating}return route.fulfill({json:settings})}
      if(path.endsWith('/requirements')){settings.rowVersion++;settings.requirements[0]!.to='2026-10-20';settings.requirements.push({id:'new',username:person.username,from:input.from,to:input.to,hours:input.hours});return route.fulfill({json:settings})}
      if(path.endsWith('/exceptions')){settings.rowVersion++;settings.exceptions.push({...input,id:'exception'});const day=value.compliance![0]!.days[0]!;day.muted=true;day.reason=`暂停提醒：${input.reason}`;return route.fulfill({json:settings})}
      if(path.endsWith('/correction')){const sheet=value.sheets[0]!;sheet.history.push({id:'rev',at:'2026-10-21T02:00:00Z',actor:'admin',dates:['2026-10-20'],before:[{...entry}],after:[{...entry,hours:8}],reason:input.reason});entry.hours=8;sheet.rowVersion++;Object.assign(value.compliance![0]!.days[0]!,{actual:8,status:'完整'});return route.fulfill({status:204})}
      if(path.endsWith('/remind'))return route.fulfill({json:{sent:1,skipped:0}})
    }
    if(path.endsWith('/correction'))return route.fulfill({json:{sheet:value.sheets[0],projects:[project]}})
    if(path.includes('/settings'))return route.fulfill({json:settings})
    return route.fulfill({json:value})
  })
  await page.goto('/')
  expect(await page.title()).toBe('UPTON-PLM')
  const login=page.getByLabel('登录PLM')
  const loginResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/auth/login')
  await login.getByRole('textbox',{name:'账号'}).fill('admin');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  const loginSession = await (await loginResponse).json()
  await page.route('**/api/auth/resume', route => route.fulfill({json:loginSession}))
  await page.locator('.pdm-sidebar').getByRole('button',{name:'工时管理',exact:true}).click()
  const panel=page.getByRole('region',{name:'工时管理',exact:true})
  await panel.getByRole('button',{name:'工时设置',exact:true}).click()
  await expect(panel.getByRole('region',{name:'工时设置',exact:true})).toBeVisible()
  await expect(panel.getByRole('region',{name:'设计部',exact:true})).toBeVisible()
  await panel.getByRole('button',{name:/^装配部/}).click()
  await expect(panel.getByRole('region',{name:'装配部',exact:true})).toBeVisible()
  await panel.getByRole('button',{name:/^设计部/}).click()
  await expect(panel.getByRole('checkbox',{name:'设计部员工甲需要填报',exact:true})).toBeDisabled()
  await panel.getByRole('checkbox',{name:'设计部参与工时',exact:true}).uncheck()
  await panel.getByRole('button',{name:'保存设置',exact:true}).click()
  await expect.poll(()=>writes.filter(x=>x.path.endsWith('/settings')).length).toBe(1)
  expect(writes[0]!.input).toMatchObject({companyId:'org-ks',rowVersion:1,departments:[{unitId:'unit-design',participating:false}],people:[]})
  await panel.getByRole('checkbox',{name:'设计部参与工时',exact:true}).check()
  await panel.getByRole('button',{name:'保存设置',exact:true}).click()
  await expect.poll(()=>writes.filter(x=>x.path.endsWith('/settings')).length).toBe(2)
  await page.reload()
  await expect(panel.getByRole('button',{name:'工时设置',exact:true})).toHaveClass(/active/)
  await expect(panel.getByRole('checkbox',{name:'设计部员工甲需要填报',exact:true})).toBeChecked()
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-settings.png'),fullPage:false})
  await panel.getByRole('button',{name:'汇总工时',exact:true}).click()
  const checks=panel.getByRole('region',{name:'人员填报完整性'})
  await expect(checks.locator('tbody')).toContainText('员工甲')
  await expect(checks.locator('tbody')).not.toContainText('测试账号')
  await expect(checks.locator('tbody')).toContainText('1天待处理')
  await panel.getByLabel('汇总所在地',{exact:true}).selectOption('厂外')
  await expect(checks.locator('tbody')).toContainText('1天待处理')
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-completeness.png'),fullPage:false})
  await checks.getByRole('button',{name:'逐日检查',exact:true}).click()
  const drawer=page.getByRole('dialog',{name:'员工甲 · 逐日填报检查'})
  await drawer.getByRole('button',{name:'调整应填／暂停提醒',exact:true}).click()
  const special=page.getByRole('dialog',{name:'特殊情况处理',exact:true})
  await special.getByLabel('特殊处理方式').selectOption('mute');await special.getByLabel('特殊处理原因').fill('特殊情况暂缓提醒')
  await special.getByRole('button',{name:'保存特殊处理'}).click()
  await expect(special).not.toBeVisible()
  await expect(checks.locator('tbody')).toContainText('已暂停提醒')
  await expect(drawer.locator('tbody')).toContainText('填写不完整')
  await drawer.getByRole('button',{name:'代更正实际工时'}).click()
  const correction=page.getByRole('dialog',{name:'员工甲 · 2026-10-20 · 代更正工时',exact:true})
  await correction.getByLabel('代更正小时').fill('8');await correction.getByLabel('代更正原因').fill('核对项目投入后补正')
  await correction.getByRole('button',{name:'保存代更正'}).click()
  await expect(correction).not.toBeVisible();await expect(drawer.locator('tbody')).toContainText('完整')
  expect(writes.find(x=>x.path.endsWith('/correction'))!.input).toMatchObject({username:'hours-worker',reason:'核对项目投入后补正',sheet:{versions:[{month:'2026-10',rowVersion:1}],entries:[{date:'2026-10-20',projectId:'hours-child',location:'厂内',hours:8}]}})
  await drawer.getByRole('button',{name:'代更正实际工时'}).click()
  await correction.locator('.wh-check-history>summary').click()
  await correction.locator('.wh-check-history details>summary').click()
  await expect(correction).toContainText('修改前');await expect(correction).toContainText('4小时');await expect(correction).toContainText('8小时')
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-correction-history.png'),fullPage:false})
  await correction.getByRole('button',{name:'关闭此对话框'}).click();await drawer.getByRole('button',{name:'关闭此对话框'}).click();await expect(drawer).not.toBeVisible()
  await page.setViewportSize({width:1000,height:900})
  await expect(checks).toBeVisible();await page.screenshot({path:join(tmpdir(),'pdm-work-hours-completeness-narrow.png'),fullPage:false})
  expect(await page.locator('vite-error-overlay').count()).toBe(0);expectNoRuntimeErrors(errors)
})

test('work hours assistant edits several department rosters together on one page',async({page})=>{
  await mockPlanCompanionPanels(page)
  await page.setViewportSize({width:1916,height:1080})
  const errors:string[]=[],saved:any[]=[]
  page.on('pageerror',error=>errors.push(error.message))
  page.on('console',message=>{if(message.type()==='error')errors.push(message.text())})
  const view:WorkHoursView={today:'2026-10-21',startDate:'2026-10-20',username:'engineer',displayName:'部门助理',scope:'授权部门',people:[],projects:[],sheets:[],canManage:false,canManageSettings:true}
  const settings:WorkHoursManagement={today:view.today,rowVersion:2,canAuthorize:false,scope:'授权部门',people:[],units:[],assistants:[],requirements:[],exceptions:[],grants:[],history:[],departmentGroups:[
    {id:'t2',name:'T2事业部',participating:true,people:[{username:'a',displayName:'员工甲',department:'T2机械组',isActive:true,required:true,canEdit:true},{username:'b',displayName:'员工乙',department:'T2电气组',isActive:true,required:false,canEdit:true}]},
    {id:'t3',name:'T3事业部',participating:true,people:[{username:'c',displayName:'员工丙',department:'T3项目组',isActive:true,required:false,canEdit:true}]},
    {id:'production',name:'生产部',participating:true,people:[{username:'d',displayName:'员工丁',department:'装配组',isActive:true,required:false,canEdit:false}]}
  ]}
  await page.route('**/api/work-hours**',async route=>{
    const path=new URL(route.request().url()).pathname
    if(path.endsWith('/settings')&&route.request().method()==='PUT'){
      const input=route.request().postDataJSON();saved.push(input);settings.rowVersion++
      for(const group of settings.departmentGroups!)for(const person of group.people){const change=input.people.find((x:any)=>x.username===person.username);if(change)person.required=change.required}
      return route.fulfill({json:settings})
    }
    return route.fulfill({json:path.endsWith('/settings')?settings:view})
  })
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-sidebar').getByRole('button',{name:'工时管理',exact:true}).click()
  const panel=page.getByRole('region',{name:'工时管理',exact:true})
  await panel.getByRole('button',{name:'工时设置',exact:true}).click()
  await expect(panel.getByRole('checkbox',{name:'T2事业部参与工时',exact:true})).toBeDisabled()
  await panel.getByRole('button',{name:/^生产部/}).click()
  await expect(panel.getByRole('checkbox',{name:'生产部员工丁需要填报',exact:true})).toBeDisabled()
  await panel.getByRole('button',{name:/^T2事业部/}).click()
  await panel.getByRole('checkbox',{name:'T2事业部员工乙需要填报',exact:true}).check()
  await panel.getByRole('button',{name:/^T3事业部/}).click()
  await panel.getByRole('checkbox',{name:'T3事业部员工丙需要填报',exact:true}).check()
  await panel.getByRole('button',{name:/^T2事业部/}).click()
  await expect(panel.getByRole('checkbox',{name:'T2事业部员工乙需要填报',exact:true})).toBeChecked()
  await panel.getByRole('button',{name:'汇总工时',exact:true}).click()
  await expect(panel.getByRole('button',{name:'工时设置',exact:true})).toHaveClass(/active/)
  await panel.getByRole('button',{name:/^T2事业部/}).click()
  await panel.getByRole('button',{name:'保存设置',exact:true}).click()
  await expect.poll(()=>saved.length).toBe(1)
  expect(saved[0]).toEqual({companyId:'org-ks',rowVersion:2,departments:[],people:[{username:'b',required:true},{username:'c',required:true}]})
  await expect(panel.getByRole('button',{name:'保存设置',exact:true})).toBeDisabled()
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-groups-assistant.png'),fullPage:false})
  await page.setViewportSize({width:1000,height:900})
  await expect(panel.getByRole('checkbox',{name:'T2事业部员工乙需要填报',exact:true})).toBeVisible()
  await panel.getByRole('button',{name:/^T3事业部/}).click()
  await expect(panel.getByRole('checkbox',{name:'T3事业部员工丙需要填报',exact:true})).toBeChecked()
  await page.screenshot({path:join(tmpdir(),'pdm-work-hours-groups-narrow.png'),fullPage:false})
  expectNoRuntimeErrors(errors);await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('refresh opens my tasks and preserves internal tabs and native and Element Plus column widths', async ({ page }) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await page.setViewportSize({ width: 1916, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const hours: WorkHoursView = { today: '2026-10-20', startDate: '2026-10-20', username: 'admin', displayName: '系统管理员', scope: '当前公司', people: [{ username: 'admin', displayName: '系统管理员', department: '设计部', isActive: true }], projects: [], sheets: [] }
  await page.route('**/api/work-hours**', route => route.fulfill({ json: hours }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const sidebar = page.locator('.pdm-sidebar')
  async function resize(header: ReturnType<Page['locator']>, delta = 45) {
    await header.scrollIntoViewIfNeeded()
    const before = (await header.boundingBox())!
    await page.mouse.move(before.x + before.width - 2, before.y + before.height / 2)
    await page.mouse.down()
    await page.mouse.move(before.x + before.width - 2 + delta, before.y + before.height / 2, { steps: 5 })
    await page.mouse.up()
    await expect.poll(async () => (await header.boundingBox())!.width - before.width).toBeGreaterThan(20)
    return (await header.boundingBox())!.width
  }
  async function sameWidth(header: ReturnType<Page['locator']>, width: number) {
    await expect.poll(async () => Math.abs((await header.boundingBox())!.width - width)).toBeLessThan(2)
  }
  await sidebar.getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('tab', { name: '全部项目', exact: true }).click()
  const projectHeader = page.locator('[data-navigation-page="projects"] .pdm-project-table thead th').nth(1)
  const projectWidth = await resize(projectHeader)
  await page.reload()
  await expect(page.getByRole('region', { name: '我的待办', exact: true })).toBeVisible()
  await sidebar.getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('tab', { name: '全部项目', exact: true }).click()
  await sameWidth(projectHeader, projectWidth)
  await page.screenshot({ path: join(tmpdir(),'pdm-refresh-project-columns.png'), fullPage: false })
  await sidebar.getByRole('button', { name: '工时管理', exact: true }).click()
  const panel = page.getByRole('region', { name: '工时管理', exact: true })
  await panel.getByRole('button', { name: '汇总工时', exact: true }).click()
  await panel.getByRole('button', { name: '填报明细', exact: true }).click()
  const hoursHeader = panel.locator('.wh-report-table thead th').nth(2)
  const hoursWidth = await resize(hoursHeader)
  await page.reload()
  await sidebar.getByRole('button', { name: '工时管理', exact: true }).click()
  await expect(panel.getByRole('button', { name: '汇总工时', exact: true })).toHaveClass(/active/)
  await expect(panel.getByRole('button', { name: '填报明细', exact: true })).toHaveClass(/active/)
  await sameWidth(hoursHeader, hoursWidth)
  await page.screenshot({ path: join(tmpdir(),'pdm-refresh-hours-columns.png'), fullPage: false })
  await sidebar.getByRole('button', { name: '料品管理', exact: true }).click()
  const materialHeader = page.locator('[data-navigation-page="materials"] .material-table .el-table__header th').nth(2)
  const materialWidth = await resize(materialHeader, 60)
  await page.reload()
  await sidebar.getByRole('button', { name: '料品管理', exact: true }).click()
  await expect(page.locator('[data-navigation-page="materials"]')).toBeVisible()
  await sameWidth(materialHeader, materialWidth)
  await page.screenshot({ path: join(tmpdir(),'pdm-refresh-material-columns.png'), fullPage: false })
  await sidebar.getByRole('button', { name: '项目中心', exact: true }).click()
  await page.locator('.pdm-project-tabs').getByRole('button', { name: 'BOM', exact: true }).click()
  await page.reload()
  await sidebar.getByRole('button', { name: '项目中心', exact: true }).click()
  await expect(page.locator('.pdm-project-tabs').getByRole('button', { name: 'BOM', exact: true })).toHaveClass(/is-active/)
  expect(await page.evaluate(() => Object.keys(localStorage).filter(key => key.startsWith('upton-plm:table-preferences:v1:')).flatMap(key => Object.keys(JSON.parse(localStorage.getItem(key) ?? '{}'))).filter(key=>key.startsWith('upton-plm-column-widths:v1:')).length)).toBeGreaterThanOrEqual(3)
  expectNoRuntimeErrors(errors)
})

test('work hours calendar, weekly entry and reports preserve data and export on LAN HTTP', async ({ page }) => {
  const longProjectName = '上料单元及自动化装配检测设备现场安装调试项目名称'
  await mockPlanCompanionPanels(page)
  await page.clock.setFixedTime(new Date('2026-10-20T02:00:00Z'))
  await page.setViewportSize({ width: 1916, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const value: WorkHoursView = { today: '2026-10-20', startDate: '2026-10-12', username: 'admin', displayName: '系统管理员', scope: '当前公司',
    people: [{ username: 'admin', displayName: '系统管理员', department: '设计部', isActive: true }],
    projects: [{ id: 'hours-root', code: 'P700012', name: '自动化装配设备', rootProjectId: 'hours-root', rootProjectCode: 'P700012', rootProjectName: '自动化装配设备' }, { id: 'hours-child', code: 'P700012-1', name: longProjectName, rootProjectId: 'hours-root', rootProjectCode: 'P700012', rootProjectName: '自动化装配设备' }],
    sheets: [{ companyId: 'org-ks', username: 'admin', month: '2026-09', rowVersion: 0, history: [], entries: [] }, { companyId: 'org-ks', username: 'admin', month: '2026-10', rowVersion: 1, history: [], entries: [{ id: 'hours-existing', date: '2026-10-19', location: '厂内', hours: 8, projectId: 'hours-child', projectCode: 'P700012-1', projectName: '上料单元', rootProjectId: 'hours-root', rootProjectCode: 'P700012', rootProjectName: '自动化装配设备' }] }, { companyId: 'org-ks', username: 'admin', month: '2026-11', rowVersion: 0, history: [], entries: [] }] }
  await page.route('**/api/work-hours**', async route => {
    if (route.request().method() === 'PUT') {
      const input = route.request().postDataJSON() as SaveWorkHours
      for (const sheet of value.sheets) {
        const after = input.entries.filter(x => x.date.slice(0,7) === sheet.month).map((entry,index) => {
          const project = value.projects.find(x => x.id === entry.projectId)!
          return { ...entry, id: `hours-${sheet.month}-${index}`, projectCode: project.code, projectName: project.name, rootProjectId: project.rootProjectId, rootProjectCode: project.rootProjectCode, rootProjectName: project.rootProjectName }
        })
        if (input.versions.some(x => x.month === sheet.month)) { sheet.entries = sheet.entries.filter(x => x.date < input.from || x.date > input.to).concat(after); sheet.rowVersion++ }
      }
    }
    return route.fulfill({ json: value })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '工时管理', exact: true }).click()
  const panel = page.getByRole('region', { name: '工时管理', exact: true })
  await expect(panel.locator('.wh-calendar')).toBeVisible()
  await expect(panel.getByRole('button', { name: '2026-10-17 0小时', exact: true })).not.toHaveClass(/\brest\b/)
  const sunday = panel.getByRole('button', { name: '2026-10-18 0小时', exact: true })
  await expect(sunday).toHaveClass(/\brest\b/)
  await expect(sunday).not.toContainText('休息日')
  await expect(panel.locator('.wh-calendar')).not.toContainText('休息日')
  await panel.getByRole('combobox', { name: '填报项目', exact: true }).click()
  await page.getByRole('option', { name: `P700012-1 · ${longProjectName}`, exact: true }).click()
  await expect(panel.getByLabel('自动带出项目名称')).toHaveValue(longProjectName)
  await panel.getByLabel('工时数', { exact: true }).fill('4.5')
  await panel.getByRole('button', { name: '保存并继续', exact: true }).click()
  await expect(panel.locator('.wh-entry')).toContainText('4.5 小时')
  const savedDay = panel.getByRole('button', { name: '2026-10-20 4.5小时', exact: true })
  await expect(savedDay.locator('.wh-day-project-code')).toHaveText('P700012-1')
  await expect(savedDay.locator('.wh-day-project-name')).toHaveText(longProjectName)
  await expect(savedDay.locator('.wh-day-record-hours')).toHaveText('4.5小时')
  await expect(savedDay.locator('.wh-day-status')).toHaveCount(0)
  expect(await savedDay.locator('.wh-day-project').evaluate(element => getComputedStyle(element).textOverflow)).toBe('ellipsis')
  expect(await savedDay.locator('.wh-day-project').evaluate(element => element.scrollWidth > element.clientWidth)).toBe(true)
  await expect(savedDay).not.toContainText('条记录')
  await page.screenshot({ path: join(tmpdir(), 'pdm-work-hours-calendar.png'), fullPage: false })
  await page.setViewportSize({ width: 800, height: 900 })
  await expect(savedDay.locator('.wh-day-record')).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-work-hours-records-narrow.png'), fullPage: false })
  await page.setViewportSize({ width: 1916, height: 1080 })
  await panel.getByRole('button', { name: '周表', exact: true }).click()
  await panel.getByLabel('2026-10-20工时', { exact: true }).fill('6')
  await panel.getByRole('button', { name: '保存本周', exact: true }).click()
  await expect(panel.locator('.wh-week-table tfoot')).toContainText('14')
  await page.screenshot({ path: join(tmpdir(), 'pdm-work-hours-week.png'), fullPage: false })
  await panel.getByRole('button', { name: '汇总工时', exact: true }).click()
  await expect(panel.getByPlaceholder('结束日期', { exact: true })).toHaveValue('2026-10-19')
  await panel.getByPlaceholder('结束日期', { exact: true }).fill('2026-10-20')
  await panel.getByRole('button', { name: '查询', exact: true }).click()
  await expect(panel.locator('.wh-report-summary')).toContainText('14 小时')
  await panel.getByRole('button', { name: '按项目', exact: true }).click()
  await expect(panel.locator('.wh-report-table tbody')).toContainText('P700012')
  await expect(panel.locator('.wh-report-table tbody')).toContainText('14小时')
  const download = page.waitForEvent('download')
  await panel.getByRole('button', { name: '导出Excel', exact: true }).click()
  expect((await download).suggestedFilename()).toMatch(/工时汇总.*\.xlsx$/)
  await panel.getByLabel('汇总所在地', { exact: true }).selectOption('厂外')
  await expect(panel.locator('.wh-report-summary')).toContainText('0 小时')
  await panel.getByLabel('汇总所在地', { exact: true }).selectOption('')
  await page.screenshot({ path: join(tmpdir(), 'pdm-work-hours-report.png'), fullPage: false })
  await page.setViewportSize({ width: 800, height: 900 })
  await expect(panel.locator('.wh-report-filters')).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-work-hours-narrow.png'), fullPage: false })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true)
  expectNoRuntimeErrors(errors)
})

test('standard library category icon can be searched, saved and restored', async ({ page }) => {
  const category = { id: 'icon-category', name: '传动零件', code: 'UTJ-01', parentId: null, isActive: true, sortOrder: 1, rowVersion: 1, iconKey: null as string | null }
  const child = { ...category, id: 'icon-child', name: '丝杆配件', parentId: category.id, iconKey: 'fan' }
  const pneumatic = { ...category, id: 'inferred-icon', name: '气动标准件', code: 'UTJ-02' }
  const vacuum = { ...category, id: 'inferred-vacuum-icon', name: '真空元器件', code: 'UTJ-03' }
  const edits: unknown[] = []
  const childEdits: unknown[] = []
  const listRequests: string[] = []
  await page.route(/\/api\/standard-library\/categories(?:\?.*)?$/, route => {
    listRequests.push(route.request().method())
    return route.fulfill({ json: [category, child, pneumatic, vacuum] })
  })
  await page.route('**/api/standard-library/categories/icon-category', route => {
    expect(route.request().method()).toBe('PUT')
    const input = route.request().postDataJSON()
    edits.push(input)
    category.iconKey = input.iconKey
    category.rowVersion++
    return route.fulfill({ json: category })
  })
  await page.route('**/api/standard-library/categories/icon-child', route => {
    expect(route.request().method()).toBe('PUT')
    childEdits.push(route.request().postDataJSON())
    return route.fulfill({ json: { ...child, rowVersion: child.rowVersion + 1 } })
  })
  await page.route('**/api/standard-library/materials?*', route => route.fulfill({
    json: { items: [], total: 0, page: 1, pageSize: 50 },
  }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号', exact: true }).fill('admin')
  await login.getByLabel('密码', { exact: true }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '标准物料', exact: true }).click()

  const sidebar = page.getByLabel('标准物料分类筛选', { exact: true })
  const node = sidebar.locator('.standard-library__category-label').filter({ hasText: category.name })
  await expect(node.locator('svg[data-category-icon="tag"]')).toBeVisible()
  await expect(sidebar.locator('.standard-library__category-label').filter({ hasText: pneumatic.name })
    .locator('svg[data-category-icon="wind"]')).toBeVisible()
  await expect(sidebar.locator('.standard-library__category-label').filter({ hasText: vacuum.name })
    .locator('svg[data-category-icon="fan"]')).toBeVisible()
  await node.click()
  const childNode = sidebar.locator('.standard-library__category-label').filter({ hasText: child.name })
  await expect(childNode).toBeVisible()
  await expect(childNode.locator('svg[data-category-icon]')).toHaveCount(0)
  const loadsBeforeEdit = listRequests.length
  await sidebar.getByRole('button', { name: '分类维护', exact: true }).click()
  const manager = page.getByRole('dialog', { name: '标准分类维护', exact: true })
  await manager.locator('.category-manager__row').filter({ hasText: category.name })
    .getByRole('button', { name: '编辑', exact: true }).click()
  const picker = manager.getByRole('combobox', { name: '图标', exact: true })
  await picker.click()
  const iconOptions = page.getByRole('option').filter({ has: page.locator('svg[data-category-icon]') })
  await expect.poll(() => iconOptions.count()).toBeGreaterThanOrEqual(50)
  await picker.fill('齿')
  await page.getByRole('option', { name: '齿轮', exact: true }).click()
  expect(listRequests).toHaveLength(loadsBeforeEdit)
  await manager.getByRole('button', { name: '保存', exact: true }).click()
  await expect(node.locator('svg[data-category-icon="cog"]')).toBeVisible()
  expect(edits).toEqual([expect.objectContaining({ name: category.name, iconKey: 'cog', expectedRowVersion: 1 })])
  expect(listRequests.slice(loadsBeforeEdit)).toEqual(['GET'])

  await manager.getByRole('button', { name: '关闭', exact: true }).click()
  await sidebar.getByRole('button', { name: '分类维护', exact: true }).click()
  await manager.locator('.category-manager__row').filter({ hasText: category.name })
    .getByRole('button', { name: '编辑', exact: true }).click()
  await expect(manager.locator('.el-select').filter({ hasText: '齿轮' })).toBeVisible()
  const childRow = manager.locator('.category-manager__row').filter({ hasText: child.name })
  await expect(childRow.locator('svg[data-category-icon]')).toHaveCount(0)
  await childRow.getByRole('button', { name: '编辑', exact: true }).click()
  await expect(picker).toHaveCount(0)
  await manager.getByRole('button', { name: '保存', exact: true }).click()
  await expect.poll(() => childEdits.length).toBe(1)
  expect(childEdits[0]).not.toHaveProperty('iconKey')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

for (const canManageCategories of [true, false]) test(
  'shared categories filter stocked materials and are maintained only in the standard library (' + (canManageCategories ? 'administrator' : 'stock-only manager') + ')',
  async ({ page }, testInfo) => {
    test.setTimeout(60_000)
    const categories = [
      { id: 'shared-root', name: '气动标准件', code: 'UTJ-01', parentId: null, sortOrder: 10, isActive: true, rowVersion: 1, iconKey: null as string | null },
      { id: 'shared-child', name: '气缸配件', code: '', parentId: 'shared-root', sortOrder: 10, isActive: true, rowVersion: 1, iconKey: 'fan' },
      { id: 'shared-inactive', name: '历史停用分类', code: 'UTJ-02', parentId: null, sortOrder: 20, isActive: false, rowVersion: 1, iconKey: 'camera' },
    ]
    const edits: Array<{ id: string; name: string; expectedRowVersion: number; iconKey?: string }> = []
    const phases: Record<string, number> = {}
    const stockCategoryIds: (string | null)[] = []
    let categoryReads = 0
    const errors: string[] = []
    page.on('pageerror', error => errors.push(error.message))
    await page.route('**/api/auth/login', route => route.fulfill({ json: {
      accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z',
      username: 'shared-category-qa', displayName: '分类测试', role: canManageCategories ? 'Administrator' : 'ProductionViewer',
      permissions: ['standard-library.view', 'stock.view', 'stock.manage', ...(canManageCategories ? ['standard-library.manage'] : [])],
      primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '分类测试公司',
      accessibleCompanies: [{ id: 'org-ks', name: '分类测试公司', code: '7' }],
    } }))
    await page.route(/\/api\/standard-library\/categories(?:\/[^/]+)?(?:\?.*)?$/, route => {
      const request = route.request()
      if (request.method() === 'GET') {
        categoryReads++
        const includeInactive = new URL(request.url()).searchParams.get('includeInactive') === 'true'
        return route.fulfill({ json: categories.filter(category => category.isActive || includeInactive) })
      }
      const id = new URL(request.url()).pathname.split('/').at(-1)!
      const input = request.postDataJSON()
      edits.push({ id, ...input })
      if (!canManageCategories) return route.fulfill({ status: 403, json: { title: '当前账号没有分类维护权限' } })
      expect(request.method()).toBe('PUT')
      const category = categories.find(item => item.id === id)!
      expect(input.expectedRowVersion).toBe(category.rowVersion)
      expect(input.parentId).toBe(category.parentId)
      category.name = input.name
      if ('iconKey' in input) category.iconKey = input.iconKey
      category.rowVersion++
      return route.fulfill({ json: category })
    })
    const pageFixture = { items: [], total: 0, page: 1, pageSize: 50, lowStockCount: 0, scope: { organizationCode: '7' }, canSynchronize: false, canManageSettings: false }
    await page.route('**/api/standard-library/materials?*', route => route.fulfill({ json: pageFixture }))
    await page.route(/\/api\/stocked-materials\/?(?:\?.*)?$/, route => {
      expect(route.request().method()).toBe('GET')
      stockCategoryIds.push(new URL(route.request().url()).searchParams.get('categoryId'))
      return route.fulfill({ json: pageFixture })
    })
    await page.goto('/', { waitUntil: 'domcontentloaded' })
    await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号', exact: true }).fill('shared-category-qa')
    await login.getByLabel('密码', { exact: true }).fill('test-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()

    const tabs = page.locator('.pdm-navigation-tabs')
    const standard = page.getByRole('region', { name: '标准库', exact: true })
    const stocked = page.getByRole('region', { name: '常备件', exact: true })
    const categoryLabel = (panel: typeof standard, name: string) =>
      panel.locator('.standard-library__category-label').filter({ hasText: name })
    const manager = page.getByRole('dialog', { name: '标准分类维护', exact: true })
    const managerButton = (panel: typeof standard) => panel.getByRole('button', { name: '分类维护', exact: true })
    const editCategory = async (name: string) => {
      await manager.locator('.category-manager__row').filter({ hasText: name }).getByRole('button', { name: '编辑', exact: true }).click()
      return manager.locator('.category-manager__editor').getByRole('textbox', { name: /名称/ })
    }
    let started = performance.now()
    await page.locator('.pdm-sidebar').getByRole('button', { name: '标准物料', exact: true }).click()
    await expect(categoryLabel(standard, '气动标准件').locator('svg[data-category-icon="wind"]')).toBeVisible()
    await expect(categoryLabel(standard, '未分类')).toBeVisible()
    phases.firstStandardTreeMs = Math.round(performance.now() - started)

    started = performance.now()
    await tabs.getByRole('tab', { name: '常备件', exact: true }).click()
    const stockRoot = categoryLabel(stocked, '气动标准件')
    await expect(stockRoot).toBeVisible()
    phases.firstStockTreeMs = Math.round(performance.now() - started)
    await testInfo.attach('category-initial-load.json', { body: JSON.stringify({ categoryReads, phases }), contentType: 'application/json' })
    await expect(stockRoot.locator('svg[data-category-icon="wind"]')).toBeVisible()
    await expect(categoryLabel(stocked, '未分类')).toHaveCount(0)
    await expect(categoryLabel(stocked, '历史停用分类')).toHaveCount(canManageCategories ? 1 : 0)
    await expect(managerButton(stocked)).toHaveCount(0)
    await expect(manager).toHaveCount(0)
    await stockRoot.click()
    await expect.poll(() => stockCategoryIds.at(-1)).toBe('shared-root')
    const stockChild = categoryLabel(stocked, '气缸配件')
    await expect(stockChild).toBeVisible()
    await expect(stockChild.locator('svg[data-category-icon]')).toHaveCount(0)
    await stockChild.click()
    await expect.poll(() => stockCategoryIds.at(-1)).toBe('shared-child')
    await stocked.getByRole('button', { name: '全部分类', exact: true }).click()
    await expect.poll(() => stockCategoryIds.at(-1)).toBeNull()

    await tabs.getByRole('tab', { name: '标准物料', exact: true }).click()
    if (canManageCategories) {
      await managerButton(standard).click()
      await expect(manager.getByRole('button', { name: '新增顶级分类', exact: true })).toBeVisible()
      await expect(manager.locator('.category-manager__row.is-child svg[data-category-icon]')).toHaveCount(0)
      await (await editCategory('气动标准件')).fill('气动件验证')
      const picker = manager.getByRole('combobox', { name: '图标', exact: true })
      await picker.click()
      const options = page.getByRole('option').filter({ has: page.locator('svg[data-category-icon]') })
      const automationLabels = [
        '气缸', '电磁阀', '球阀', '单向阀', '真空吸盘', '空气过滤减压阀', '真空泵', '离心泵', '液压泵',
        '电机', '伺服电机', '减速机', '直线导轨', '滚珠丝杠', '联轴器', '同步带',
        '工业机器人机械臂', '夹爪', '输送机', '压机', '储罐', '压力容器', '周转容器', '料斗',
        '检测仪器', '激光传感器', '安全光栅', '监控屏幕', '人机界面', '控制柜',
      ]
      await expect.poll(async () => (await options.allTextContents()).map(label => label.trim())).toEqual(
        expect.arrayContaining([...automationLabels, '齿轮', '机器人']),
      )
      await picker.fill('气缸')
      const cylinder = page.getByRole('option', { name: '气缸', exact: true })
      const cylinderKey = await cylinder.locator('svg[data-category-icon]').getAttribute('data-category-icon')
      expect(cylinderKey).toBeTruthy()
      expect(cylinderKey).not.toBe('tag')
      const cylinderIcon = 'svg[data-category-icon="' + cylinderKey + '"]'
      await cylinder.click()
      started = performance.now()
      await manager.getByRole('button', { name: '保存', exact: true }).click()
      await expect(categoryLabel(standard, '气动件验证').locator(cylinderIcon)).toBeVisible()
      phases.standardSaveAndTreeMs = Math.round(performance.now() - started)

      await editCategory('气动件验证')
      await expect(manager.locator('.category-manager__editor .el-select').filter({ hasText: '气缸' }).locator(cylinderIcon)).toBeVisible()
      await (await editCategory('气缸配件')).fill('气缸配件验证')
      await expect(manager.getByRole('combobox', { name: '图标', exact: true })).toHaveCount(0)
      await manager.getByRole('button', { name: '保存', exact: true }).click()
      await expect(manager.locator('.category-manager__row.is-child').filter({ hasText: '气缸配件验证' })).toBeVisible()
      await manager.getByRole('button', { name: '关闭', exact: true }).click()
      started = performance.now()
      await tabs.getByRole('tab', { name: '常备件', exact: true }).click()
      const updatedRoot = categoryLabel(stocked, '气动件验证')
      await expect(updatedRoot.locator(cylinderIcon)).toBeVisible()
      phases.updatedStockTreeMs = Math.round(performance.now() - started)
      const updatedChild = categoryLabel(stocked, '气缸配件验证')
      if (!await updatedChild.isVisible()) await updatedRoot.click()
      await expect(updatedChild).toBeVisible()
      await expect(managerButton(stocked)).toHaveCount(0)
      expect(edits).toEqual([
        expect.objectContaining({ id: 'shared-root', name: '气动件验证', iconKey: cylinderKey, expectedRowVersion: 1 }),
        expect.objectContaining({ id: 'shared-child', name: '气缸配件验证', expectedRowVersion: 1 }),
      ])
      expect(edits[1]).not.toHaveProperty('iconKey')
    } else {
      await expect(managerButton(standard)).toHaveCount(0)
      expect(edits).toEqual([])
    }
    await expect(page.locator('vite-error-overlay')).toHaveCount(0)
    expectNoRuntimeErrors(errors)
    await testInfo.attach('category-workflow.json', { body: JSON.stringify({ categoryReads, stockCategoryIds, mutations: edits.length, phases }), contentType: 'application/json' })
  },
)


test('standard library shows nonempty asset icons and previews attachments before downloading', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = [], downloads: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  page.on('download', download => downloads.push(download.suggestedFilename()))
  const material = { id: 'asset-material', materialCode: '01021000205', name: '真空发生器', specification: 'EZH10DLA-06-06-08N', brand: '亿太诺', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', model3DAttachmentCount: 2, documentAttachmentCount: 3, referenceCount: 0 }
  await page.route('**/api/material-categories?*', route => route.fulfill({ json: [] }))
  await page.route('**/api/standard-library/categories*', route => route.fulfill({ json: [] }))
  await page.route('**/api/standard-library/materials?*', route => route.fulfill({ json: { items: [{ material, categories: [], coverImage: null }, { material: { ...material, id: 'empty-material', materialCode: '01021000206', name: '暂无附件物料', model3DAttachmentCount: 0, documentAttachmentCount: 0 }, categories: [], coverImage: null }], total: 2, page: 1, pageSize: 50 } }))
  const attachments = [{ id: 'manual', materialId: material.id, kind: 'Document', originalFileName: '产品说明.pdf', uploadedBy: '工程师' }, { id: 'photo', materialId: material.id, kind: 'Document', originalFileName: '产品外观.png', uploadedBy: '工程师' }, { id: 'word', materialId: material.id, kind: 'Document', originalFileName: '说明.docx', uploadedBy: '工程师' }]
  await page.route('**/api/materials/asset-material/attachments?*', route => route.fulfill({ json: attachments }))
  const pdfStream = 'BT /F1 20 Tf 50 250 Td (Product Manual / Preview) Tj ET\n50 80 400 100 re S\n'
  const objects = ['<< /Type /Catalog /Pages 2 0 R >>', '<< /Type /Pages /Kids [3 0 R] /Count 1 >>', '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 500 350] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>', `<< /Length ${Buffer.byteLength(pdfStream)} >>\nstream\n${pdfStream}endstream`, '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>']
  let pdf = '%PDF-1.4\n'; const offsets = [0]
  objects.forEach((object, index) => { offsets.push(Buffer.byteLength(pdf)); pdf += `${index + 1} 0 obj\n${object}\nendobj\n` })
  const xref = Buffer.byteLength(pdf)
  pdf += `xref\n0 6\n0000000000 65535 f \n${offsets.slice(1).map(offset => `${String(offset).padStart(10, '0')} 00000 n \n`).join('')}trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF`
  await page.route('**/api/materials/asset-material/attachments/*/file', route => route.request().url().includes('/manual/') ? route.fulfill({ contentType: 'application/pdf', body: Buffer.from(pdf) }) : route.fulfill({ contentType: 'image/png', body: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1ioAAAAASUVORK5CYII=', 'base64') }))
  await page.goto('/', { waitUntil: 'domcontentloaded' }); await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '标准物料', exact: true }).click()
  const library = page.getByRole('region', { name: '标准库', exact: true }), rows = library.locator('.material-list-table .el-table__body tbody tr')
  await expect(rows).toHaveCount(2)
  await expect(rows.first().getByRole('button', { name: '01021000205 · 3D模型版本', exact: true })).toHaveText('未启用')
  await expect(rows.last().getByRole('button', { name: '01021000206 · 2D图纸版本', exact: true })).toHaveText('维护')
  await expect(rows.last().getByRole('button', { name: '01021000206 · 3D模型版本', exact: true })).toHaveText('维护')
  await expect(rows.last().getByRole('button', { name: /份资料/ })).toHaveCount(0)
  const screenshotRoot = process.env.PDM_STANDARD_LIBRARY_SCREENSHOTS || tmpdir()
  await page.screenshot({ path: join(screenshotRoot, 'standard-library-asset-icons.png'), fullPage: false })
  await library.getByRole('button', { name: '01021000205 · 3 份资料', exact: true }).click()
  const list = page.getByRole('dialog', { name: '01021000205 · 资料', exact: true }), pdfRow = list.getByRole('row').filter({ hasText: '产品说明.pdf' })
  await expect(list.getByRole('row').filter({ hasText: '说明.docx' }).getByRole('button', { name: '预览', exact: true })).toBeDisabled()
  await pdfRow.getByRole('button', { name: '预览', exact: true }).click()
  const preview = page.getByRole('dialog', { name: '产品说明.pdf', exact: true })
  await expect(preview.locator('canvas')).toBeVisible(); expect(downloads).toEqual([])
  await page.screenshot({ path: join(screenshotRoot, 'standard-library-attachment-pdf.png'), fullPage: false })
  await page.setViewportSize({ width: 1000, height: 900 }); await expect(preview.locator('canvas')).toBeVisible()
  const box = (await preview.boundingBox())!; expect(box.x + box.width).toBeLessThanOrEqual(1001)
  await preview.getByRole('button', { name: '关闭此对话框', exact: true }).click(); await expect(preview).toBeHidden()
  await list.getByRole('row').filter({ hasText: '产品外观.png' }).getByRole('button', { name: '预览', exact: true }).click()
  const imagePreview = page.getByRole('dialog', { name: '产品外观.png', exact: true }); await expect(imagePreview.getByRole('img', { name: '产品外观.png', exact: true })).toBeVisible()
  await expect.poll(() => imagePreview.getByRole('img', { name: '产品外观.png', exact: true }).evaluate(image => (image as HTMLImageElement).naturalWidth)).toBe(1)
  await imagePreview.getByRole('button', { name: '关闭此对话框', exact: true }).click()
  const download = page.waitForEvent('download'); await pdfRow.getByRole('button', { name: '下载', exact: true }).click(); expect((await download).suggestedFilename()).toBe('产品说明.pdf')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('standard materials no longer expose a standard structure tab', async ({ page }) => {
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '标准物料', exact: true }).click()
  const tabs = page.locator('.pdm-navigation-tabs')
  await expect(tabs.getByRole('tab', { name: '标准物料', exact: true })).toBeVisible()
  await expect(tabs.getByRole('tab', { name: '标准结构', exact: true })).toHaveCount(0)
})

test('special project application keeps null order date and complete submission approval history over HTTP', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  page.setDefaultTimeout(15_000)
  await page.setViewportSize({ width: 2043, height: 964 })
  let account: 'admin' | 'planner' = 'admin'
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-' + account, expiresAt: '2099-01-01T00:00:00Z', username: account, displayName: account === 'admin' ? '系统管理员' : '计划管理', role: account === 'admin' ? 'Administrator' : 'PlanningManager',
    permissions: ['project.view', 'project.content.view', 'project.application.approve', 'project.application.budget.view', 'project.application.budget.edit',
      ...(account === 'admin' ? ['project.application.submit'] : [])],
    primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '测试公司', accessibleCompanies: [{ id: 'org-ks', name: '测试公司', code: '7' }],
  } }))
  await page.route('**/api/project-activities/mine', route => route.fulfill({ json: [] }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  let app: ProjectApplication | null = null
  const history: ProjectApplicationEvent[] = []
  const people = [{ username: 'sales', displayName: '销售甲' }, { username: 'sales2', displayName: '销售乙' }, { username: 'pre1', displayName: '售前甲' }, { username: 'pre2', displayName: '售前乙' }, { username: 'pre3', displayName: '售前丙' }]
  const customers = [{ id: 'customer-qa', code: 'C001', name: '立项验收客户', isActive: true, sourceSystem: 'u9c' }]
  const budgetAccess = { canViewBudget: true, canEditBudget: true, requiresBudget: true }
  const snapshot = (input: ProjectApplicationInput) => ({ ...budgetAccess, input: structuredClone(input), salesName: people.find(x => x.username === input.salesUsername)!.displayName, presalesPeople: input.presalesUsernames.map(username => people.find(x => x.username === username)!) })
  await page.route('**/api/project-applications**', async route => {
    const path = new URL(route.request().url()).pathname
    const method = route.request().method()
    const own = account === app?.applicant
    const canApprove = !!app && !own && app.status === '待审批'
    if (method === 'GET' && path === '/api/project-applications') return route.fulfill({ json: { applications: app ? [{ ...app, canApprove }] : [], ...budgetAccess, canApply: account === 'admin', canApprove: true, people, customers,
      numberingOptions: { organizations: [], projectTypes: [{ code: 'P', name: '标准项目', isActive: true }], equipmentTypes: [{ code: 2, name: '气密设备', isActive: true }] } } })
    if (method === 'GET') return route.fulfill({ json: { application: { ...app, canApprove }, canViewBudget: true, history,
      canEdit: own && (app?.status === '已退回' || app?.status === '待审批'), canWithdraw: own && app?.status === '待审批',
      canApprove, canSupplementContract: own && app?.status === '待补合同' } })
    expect(account).toBe(/\/(approve|return)$/.test(path) ? 'planner' : 'admin')
    const input = route.request().postDataJSON()
    if (path.endsWith('/return')) {
      app = { ...app!, status: '已退回', rowVersion: app!.rowVersion + 1 }
      history.push({ id: `event-${history.length}`, action: '退回修改', revision: app.revision, actor: account, actorName: '计划管理', at: app.updatedAt, data: structuredClone(app.data), comment: input.comment, approval: null, projectId: null, projectCode: null })
    } else if (path.endsWith('/approve')) {
      expect(input.expectedRowVersion).toBe(app!.rowVersion)
      expect(input.projectData.projectName).toBe('审批调整后的项目')
      expect(input.projectData.salesUsername).toBe('sales2')
      expect(input.projectData.presalesUsernames).toContain('pre3')
      expect(input.projectData.settlementLines).toEqual([
        { content: '设备合同结算', quantity: 2, unitPrice: 150.25, unit: '项', note: null },
        { content: '技术服务', quantity: 3, unitPrice: 0.10, unit: '项', note: null },
      ])
      expect(app!.data.input.settlementLines?.[0]?.unitPrice).toBe(100.25)
      expect(input.projectData.contract).not.toHaveProperty('primaryGroupIndex')
      expect(input.projectData.contract).toMatchObject({ number: 'HT-2026-01', groups: [
        { main: { name: '独立检测设备' }, children: [{ name: '检测配件', quantity: 2 }] },
        { main: { name: '合同所列装配设备' }, children: [{ name: '装配配件', quantity: null }] },
      ] })
      app = { ...app!, status: '待补合同', rowVersion: app!.rowVersion + 1, projectId: 'project-qa', projectCode: 'P700099', contract: input.projectData.contract }
      history.push({ id: `event-${history.length}`, action: '批准并创建主项目', revision: app.revision, actor: account, actorName: '计划管理', at: app.updatedAt, data: structuredClone(app.data), comment: input.comment, approval: input, approvedData: snapshot(input.projectData), projectId: app.projectId, projectCode: app.projectCode })
    } else if (path.endsWith('/contract')) {
      expect(input.expectedRowVersion).toBe(app!.rowVersion)
      expect(Object.keys(input).sort()).toEqual(['contract', 'expectedRowVersion'])
      expect(input.contract).toMatchObject({ number: 'HT-2026-01', groups: [
        { main: { name: '独立检测设备' }, children: [{ name: '检测配件', quantity: 2 }] },
        { main: { name: '合同所列装配设备' }, children: [{ name: '装配配件', quantity: 4, remarks: '交付设备及技术文件' }] },
      ] })
      app = { ...app!, status: '已批准', rowVersion: app!.rowVersion + 1, contract: input.contract }
      history.push({ id: `event-${history.length}`, action: '补充合同资料', revision: app.revision, actor: 'admin', actorName: '申请人', at: app.updatedAt,
        data: structuredClone(app.data), comment: null, approval: null, projectId: app.projectId, projectCode: app.projectCode, supplementedContract: input.contract })
    } else {
      expect(input.data.orderDate).toBeNull()
      expect(input.data.isSpecial).toBe(true)
      if (!app) expect(input.data.projectName).toBe('提前启动设备')
      expect(input.data.contract.groups[1].main.name).toBe('合同所列装配设备')
      expect(input.data.presalesUsernames).toEqual(['pre1', 'pre2'])
      expect(input.data.budgetAmounts).toMatchObject({ Standard: 120.25, MechanicalDesign: 600.5 })
      expect(input.data.settlementLines).toEqual([
        { content: '设备合同结算', quantity: 2, unitPrice: 100.25, unit: '项', note: null },
        { content: '技术服务', quantity: 3, unitPrice: 0.10, unit: '项', note: null },
      ])
      const action = app?.status === '待审批' ? '修改并重新提交' : '提交申请'
      app = { id: 'app-qa', number: 'LX20261019-ACCEPTANCE', companyId: 'org-ks', applicant: 'admin', applicantName: '销售助理', status: '待审批', revision: (app?.revision ?? 0) + 1,
        data: snapshot(input.data), rowVersion: (app?.rowVersion ?? 0) + 1, createdAt: '2026-10-19T04:00:00Z', updatedAt: '2026-10-19T04:00:00Z', projectId: null, projectCode: null }
      history.push({ id: `event-${history.length}`, action, revision: app.revision, actor: 'admin', actorName: '销售助理', at: app.createdAt, data: structuredClone(app.data), comment: null, approval: null, projectId: null, projectCode: null })
    }
    return route.fulfill({ json: app })
  })
  await page.goto('/')
  const enterApplications = async (user: 'planner' | 'admin') => {
    account = user
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号' }).fill(account)
    await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()
    await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
    await page.getByRole('tab', { name: '立项申请', exact: true }).click()
  }
  const reopenAs = async (user: 'planner' | 'admin') => {
    await page.getByRole('dialog', { name: '立项申请详情', exact: true }).getByRole('button', { name: '关闭', exact: true }).click()
    await page.getByRole('button', { name: '退出', exact: true }).click()
    await enterApplications(user)
    await page.locator('.application-table').getByRole('button', { name: user === 'planner' ? '引用并审批' : '查看详情', exact: true }).click()
  }
  await enterApplications('admin')
  await expect(page.getByText('销售助理发起，计划管理审批后自动创建主项目。原申请及历次审批记录长期保留。', { exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: '新建申请', exact: true }).click()
  let dialog = page.getByRole('dialog', { name: '新建立项申请', exact: true })
  await expect(dialog.getByRole('textbox', { name: '合同编号', exact: true })).toHaveAttribute('aria-required', 'true')
  await page.setViewportSize({ width: 814, height: 964 })
  const mainContractRow = dialog.getByRole('table', { name: '合同明细', exact: true }).locator('tbody tr').first()
  await expect(mainContractRow.getByRole('textbox', { name: '主项目 1名称' })).toHaveAttribute('placeholder', '主项目')
  await expect(mainContractRow.getByRole('cell').first()).toHaveText('')
  await expect(dialog.getByRole('region', { name: '合同资料' }).getByRole('radio')).toHaveCount(0)
  const closeGap = () => dialog.locator('.el-dialog__header').evaluate(header => {
    const action = header.querySelector('.pdm-panel-header-actions button:last-child')!.getBoundingClientRect()
    const close = header.querySelector('.el-dialog__headerbtn')!.getBoundingClientRect()
    return close.left - action.right
  })
  await expect.poll(closeGap).toBeCloseTo(20, 0)
  await dialog.getByRole('button', { name: '删除主项目 1', exact: true }).click()
  await expect(dialog.getByRole('table', { name: '合同明细', exact: true })).toContainText('暂无合同明细')
  await dialog.getByRole('button', { name: '添加主项目', exact: true }).click()
  await page.setViewportSize({ width: 390, height: 844 })
  await expect(dialog.getByRole('table', { name: '合同明细', exact: true })).toBeVisible()
  expect(await dialog.locator('.contract-table-scroll').evaluate(node => node.scrollWidth > node.clientWidth)).toBe(true)
  await expect.poll(closeGap).toBeCloseTo(20, 0)
  await page.setViewportSize({ width: 2043, height: 964 })
  await dialog.getByText('特殊立项（合同未签，提前启动）', { exact: true }).click()
  await expect(dialog.getByRole('textbox', { name: '合同编号', exact: true })).toHaveAttribute('aria-required', 'false')
  await expect(dialog.locator('.application-create-form .application-special-note')).toHaveCount(0)
  await expect(dialog.getByRole('table', { name: '合同明细', exact: true }).getByRole('columnheader')).toHaveText(['名称', '规格', '数量', '备注', '操作'])
  await dialog.getByRole('textbox', { name: '合同编号', exact: true }).fill('HT-2026-01')
  await dialog.getByRole('combobox', { name: '客户名称', exact: true }).click()
  await page.getByRole('option', { name: '立项验收客户（C001）', exact: true }).click()
  await dialog.getByRole('textbox', { name: '主项目 1名称', exact: true }).fill('独立检测设备')
  await dialog.getByRole('spinbutton', { name: '主项目 1数量', exact: true }).fill('1')
  await dialog.getByRole('button', { name: '为主项目 1添加子项目', exact: true }).click()
  await expect(dialog.getByRole('textbox', { name: '主项目 1 子项目 1名称', exact: true })).toHaveAttribute('placeholder', '子项目')
  await dialog.getByRole('textbox', { name: '主项目 1 子项目 1名称', exact: true }).fill('检测配件')
  const contractQuantity = dialog.getByRole('spinbutton', { name: '主项目 1 子项目 1数量', exact: true })
  await contractQuantity.fill('2'); await contractQuantity.press('ArrowUp'); await expect(contractQuantity).toHaveValue('3')
  await contractQuantity.press('ArrowDown'); await expect(contractQuantity).toHaveValue('2')
  await expect(dialog.getByRole('button', { name: '删除主项目 1', exact: true })).toBeDisabled()
  await dialog.getByRole('button', { name: '添加主项目', exact: true }).click()
  await dialog.getByRole('textbox', { name: '主项目 2名称', exact: true }).fill('合同所列装配设备')
  await dialog.getByRole('spinbutton', { name: '主项目 2数量', exact: true }).fill('1')
  await dialog.getByRole('button', { name: '为主项目 2添加子项目', exact: true }).click()
  await dialog.getByRole('textbox', { name: '主项目 2 子项目 1名称', exact: true }).fill('装配配件')
  await expect(dialog.getByRole('region', { name: '合同资料' }).getByRole('radio')).toHaveCount(0)
  const childName = dialog.getByRole('textbox', { name: '主项目 2 子项目 1名称', exact: true })
  const parentName = dialog.getByRole('textbox', { name: '主项目 2名称', exact: true })
  for (const width of [2043, 814, 390]) {
    await page.setViewportSize({ width, height: 964 })
    await expect.poll(closeGap).toBeCloseTo(20, 0)
    expect((await childName.boundingBox())!.x - (await parentName.boundingBox())!.x).toBeGreaterThan(8)
    const rows = await dialog.locator('.contract-table tbody tr').evaluateAll(items => items.map(row => {
      const controls = Array.from(row.querySelectorAll('td input:not([type="radio"]):not(.el-input__inner), .el-input-number .el-input__wrapper, .contract-row-actions button'))
      const bounds = controls.map(control => control.getBoundingClientRect())
      const centers = bounds.map(rect => rect.top + rect.height / 2)
      const actions = row.lastElementChild!.getBoundingClientRect()
      return { spread: Math.max(...centers) - Math.min(...centers), count: controls.length,
        actionsFit: bounds.slice(4).every(rect => rect.left >= actions.left && rect.right <= actions.right) }
    }))
    expect(rows.map(row => row.count)).toEqual([6, 5, 6, 5])
    expect(rows.every(row => row.spread < 1 && row.actionsFit)).toBe(true)
    if (width === 814) {
      await dialog.locator('.application-contract-fields').screenshot({ path: testInfo.outputPath('contract-fields-814.png'), animations: 'disabled' })
      await dialog.locator('.el-dialog__header').screenshot({ path: testInfo.outputPath('dialog-header-gap-814.png'), animations: 'disabled' })
    }
  }
  await page.setViewportSize({ width: 2043, height: 964 })
  await dialog.getByRole('textbox', { name: '项目名称', exact: true }).fill('提前启动设备')
  await dialog.getByLabel('交货日期', { exact: true }).fill('2026-12-30')
  await dialog.getByRole('combobox', { name: '销售经理', exact: true }).click()
  await page.getByRole('option', { name: '销售甲', exact: true }).click()
  await dialog.getByText('可选择多位工程师', { exact: true }).click()
  const presalesListId = await dialog.getByRole('combobox', { name: '售前工程师', exact: true }).getAttribute('aria-controls')
  const presalesList = page.locator(`[id="${presalesListId}"]`)
  await presalesList.getByRole('option', { name: '售前甲', exact: true }).click()
  await expect(dialog.getByRole('combobox', { name: '售前工程师', exact: true })).not.toBeFocused()
  await dialog.getByRole('combobox', { name: '售前工程师', exact: true }).press('Escape')
  await expect(presalesList).not.toBeVisible()
  await dialog.getByRole('combobox', { name: '售前工程师', exact: true }).click()
  await expect(presalesList).toBeVisible()
  await presalesList.getByRole('option', { name: '售前乙', exact: true }).click()
  await dialog.getByRole('textbox', { name: '备注', exact: true }).click()
  await dialog.getByRole('textbox', { name: '备注', exact: true }).fill('合同待签，申请提前启动')
  await dialog.getByRole('tab', { name: '结算预算', exact: true }).click()
  const settlement = dialog.getByRole('region', { name: '项目结算', exact: true })
  await expect(settlement.locator('.application-settlement__total')).toContainText('—')
  await settlement.getByRole('button', { name: '添加结算明细', exact: true }).click()
  await settlement.getByRole('textbox', { name: '结算第1行内容', exact: true }).fill('设备合同结算')
  const quantity = settlement.getByRole('spinbutton', { name: '结算第1行数量', exact: true })
  await quantity.fill('2'); await quantity.press('ArrowUp'); await expect(quantity).toHaveValue('3')
  await quantity.press('ArrowDown'); await expect(quantity).toHaveValue('2')
  const quantityControl = settlement.locator('.el-input-number').filter({ has: page.getByRole('spinbutton', { name: '结算第1行数量', exact: true }) })
  await expect(quantityControl.locator('.el-input-number__increase, .el-input-number__decrease')).toHaveCount(0)
  await quantity.fill('1'); await quantity.press('ArrowDown'); await expect(quantity).toHaveValue('1')
  await quantity.fill('1000000'); await quantity.blur(); await quantity.press('ArrowUp'); await expect(quantity).toHaveValue(/^(1,000,000|1000000)$/)
  await quantity.fill('2')
  await settlement.getByRole('spinbutton', { name: '结算第1行单价', exact: true }).fill('100.25')
  await settlement.getByRole('button', { name: '添加结算明细', exact: true }).click()
  await settlement.getByRole('textbox', { name: '结算第2行内容', exact: true }).fill('技术服务')
  await settlement.getByRole('spinbutton', { name: '结算第2行数量', exact: true }).fill('3')
  await settlement.getByRole('spinbutton', { name: '结算第2行单价', exact: true }).fill('0.10')
  await settlement.getByRole('heading', { name: '项目结算', exact: true }).click()
  await expect(settlement.locator('.application-settlement__total')).toContainText('200.80')
  await expect(settlement.locator('.application-settlement__total')).toContainText('人民币贰佰元捌角')
  await settlement.getByRole('button', { name: '添加结算明细', exact: true }).click()
  await expect(settlement.locator('.application-settlement__total')).toContainText('—')
  await settlement.getByRole('button', { name: '删除第3行结算明细', exact: true }).click()
  const budgetTotal = dialog.locator('.application-budget__total')
  const materialTotal = dialog.getByRole('region', { name: '物料成本', exact: true }).locator('tfoot')
  const laborTotal = dialog.getByRole('region', { name: '人工成本', exact: true }).locator('tfoot')
  const standardBudget = dialog.getByRole('spinbutton', { name: '标准件预算金额', exact: true })
  const mechanicalBudget = dialog.getByRole('spinbutton', { name: '机械设计预算金额', exact: true })
  await expect(budgetTotal).toContainText('—')
  await standardBudget.fill('120.25'); await standardBudget.blur()
  await expect(budgetTotal).toContainText('120.25')
  await expect(materialTotal).toContainText('120.25')
  await expect(laborTotal).toContainText('—')
  await expect(mechanicalBudget).toHaveValue('')
  await expect(dialog.getByRole('spinbutton', { name: '非标件预算金额', exact: true })).toHaveValue('')
  await mechanicalBudget.fill('600.50'); await mechanicalBudget.blur()
  await expect(budgetTotal).toContainText('720.75')
  await expect(budgetTotal).toContainText('人民币柒佰贰拾元柒角伍分')
  await expect(materialTotal).toContainText('120.25')
  await expect(laborTotal).toContainText('600.50')
  await dialog.getByRole('region', { name: '立项预算', exact: true }).scrollIntoViewIfNeeded()
  await page.screenshot({ path: testInfo.outputPath('partial-budget.png'), fullPage: false })
  await dialog.getByRole('button', { name: '提交申请', exact: true }).click()
  await expect(dialog).toBeVisible(); expect(app).toBeNull()
  await expect(dialog).toContainText('请补齐物料成本和人工成本预算')
  await dialog.getByRole('button', { name: '关闭提醒', exact: true }).click()
  await standardBudget.fill(''); await standardBudget.blur()
  await expect(budgetTotal).toContainText('600.50')
  await expect(materialTotal).toContainText('—')
  await expect(laborTotal).toContainText('600.50')
  await mechanicalBudget.fill(''); await mechanicalBudget.blur()
  await expect(budgetTotal).toContainText('—')
  await expect(materialTotal).toContainText('—')
  await expect(laborTotal).toContainText('—')
  await standardBudget.fill('0'); await standardBudget.blur()
  await expect(budgetTotal).toContainText('0.00')
  await expect(budgetTotal).toContainText('人民币零元整')
  await expect(materialTotal).toContainText('0.00')
  await expect(laborTotal).toContainText('—')
  await standardBudget.fill(''); await standardBudget.blur()
  await expect(budgetTotal).toContainText('—')
  for (const category of budgetCategories) await dialog.getByRole('spinbutton', { name: `${category.name}预算金额`, exact: true }).fill('0')
  await dialog.getByRole('spinbutton', { name: '标准件预算金额', exact: true }).fill('120.25')
  await dialog.getByRole('spinbutton', { name: '机械设计预算金额', exact: true }).fill('600.50')
  await dialog.getByRole('heading', { name: '立项预算', exact: true }).click()
  await expect(dialog.locator('.application-budget__total')).toContainText('720.75')
  await expect(dialog.locator('.application-budget__total')).toContainText('人民币柒佰贰拾元柒角伍分')
  await quantity.fill('1.5'); await quantity.blur(); await expect(quantity).toHaveValue('1.5')
  await dialog.getByRole('button', { name: '提交申请', exact: true }).click()
  await expect(dialog).toBeVisible(); expect(app).toBeNull()
  await quantity.fill('2'); await quantity.blur()
  await dialog.getByRole('button', { name: '关闭提醒', exact: true }).click()
  await expect(dialog.getByRole('region', { name: '物料成本', exact: true })).toBeVisible()
  await expect(dialog.getByRole('region', { name: '人工成本', exact: true })).toBeVisible()
  const footerRows = await dialog.locator('.application-budget tfoot tr').evaluateAll(rows => rows.map(row => row.getBoundingClientRect().top))
  expect(Math.abs(footerRows[0]! - footerRows[1]!)).toBeLessThanOrEqual(1)
  const cellAlignment = await settlement.locator('th,td,input').evaluateAll(cells => [...new Set(cells.map(cell => getComputedStyle(cell).textAlign))])
  expect(cellAlignment).toEqual(['center'])
  const formBounds = await dialog.boundingBox()
  expect(formBounds!.y).toBeGreaterThanOrEqual(0); expect(formBounds!.y + formBounds!.height).toBeLessThanOrEqual(965)
  await expect(dialog.getByRole('button', { name: '提交申请', exact: true })).toBeVisible()
  await dialog.locator('.application-budget tfoot tr').first().scrollIntoViewIfNeeded()
  await expect(dialog.locator('.application-budget tfoot tr').first()).toBeInViewport()
  await expect(dialog.locator('.application-budget tfoot tr').last()).toBeInViewport()
  await page.screenshot({ path: testInfo.outputPath('application-budget-2043.png'), fullPage: false })
  await page.setViewportSize({ width: 1280, height: 720 })
  const compactBounds = await dialog.boundingBox()
  expect(compactBounds!.y + compactBounds!.height).toBeLessThanOrEqual(721)
  await expect(dialog.getByRole('button', { name: '提交申请', exact: true })).toBeVisible()
  await dialog.locator('.application-budget tfoot tr').first().scrollIntoViewIfNeeded()
  await expect(dialog.locator('.application-budget tfoot tr').first()).toBeInViewport()
  await expect(dialog.locator('.application-budget tfoot tr').last()).toBeInViewport()
  await page.screenshot({ path: testInfo.outputPath('application-budget-1280.png'), fullPage: false })
  await page.setViewportSize({ width: 2043, height: 964 })
  await page.screenshot({ path: join(tmpdir(), 'pdm-application-special-form.png'), fullPage: false })
  await dialog.getByRole('button', { name: '提交申请', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '立项申请详情', exact: true })
  await expect(dialog).toContainText('未填写')
  await expect(dialog).toContainText('售前甲、售前乙')
  await dialog.getByRole('button', { name: '修改申请', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '修改立项申请', exact: true })
  await dialog.getByRole('textbox', { name: '项目名称', exact: true }).fill('申请人修改后的项目')
  await dialog.getByRole('button', { name: '保存修改并重新提交', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '立项申请详情', exact: true })
  await expect(dialog).toContainText('第 2 次提交')
  await expect(dialog.getByRole('button', { name: '退回修改' })).toHaveCount(0)
  await expect(dialog.getByRole('button', { name: '引用申请' })).toHaveCount(0)
  await expect(dialog).toContainText('本人提交的申请不能自行批准或退回')
  await reopenAs('planner')
  await dialog.getByRole('textbox', { name: '退回原因', exact: true }).fill('请确认交货日期')
  await dialog.getByRole('button', { name: '退回修改', exact: true }).click()
  await expect(dialog).toContainText('已退回')
  await reopenAs('admin')
  await dialog.getByRole('button', { name: '修改申请', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '修改立项申请', exact: true })
  await dialog.getByRole('textbox', { name: '项目名称', exact: true }).fill('确认交期后的设备')
  await dialog.getByRole('button', { name: '提交申请', exact: true }).click()
  dialog = page.getByRole('dialog', { name: '立项申请详情', exact: true })
  await expect(dialog).toContainText('第 3 次提交')
  await reopenAs('planner')
  await dialog.getByRole('button', { name: '引用申请', exact: true }).click()
  await dialog.getByRole('textbox', { name: '审批项目名称', exact: true }).fill('审批调整后的项目')
  await dialog.getByLabel('审批订单日期', { exact: true }).fill('2026-11-02')
  await dialog.getByLabel('审批交货日期', { exact: true }).fill('2027-01-20')
  await dialog.getByRole('combobox', { name: '审批销售经理', exact: true }).click()
  const salesListId = await dialog.getByRole('combobox', { name: '审批销售经理', exact: true }).getAttribute('aria-controls')
  await page.locator(`[id="${salesListId}"]`).getByRole('option', { name: '销售乙', exact: true }).click()
  await dialog.getByRole('combobox', { name: '审批售前工程师', exact: true }).fill('售前丙')
  const finalPresalesListId = await dialog.getByRole('combobox', { name: '审批售前工程师', exact: true }).getAttribute('aria-controls')
  await page.locator(`[id="${finalPresalesListId}"]`).getByRole('option', { name: '售前丙', exact: true }).click()
  await dialog.getByRole('textbox', { name: '审批备注', exact: true }).fill('审批调整人员和交期')
  await dialog.getByRole('textbox', { name: '审批意见', exact: true }).fill('同意提前立项')
  await dialog.getByRole('tab', { name: '结算预算', exact: true }).click()
  const approvalSettlement = dialog.getByRole('region', { name: '审批结算预算', exact: true }).locator('.application-settlement')
  await approvalSettlement.getByRole('spinbutton', { name: '结算第1行单价', exact: true }).fill('150.25')
  await approvalSettlement.getByRole('heading', { name: '项目结算', exact: true }).click()
  await expect(approvalSettlement.locator('.application-settlement__total')).toContainText('300.80')
  await expect(approvalSettlement.locator('.application-settlement__total')).toContainText('人民币叁佰元捌角')
  await page.screenshot({ path: join(tmpdir(), 'pdm-application-edit-approval.png'), fullPage: false })
  await dialog.getByRole('button', { name: '批准创建', exact: true }).click()
  await expect(dialog.locator('.application-detail-title')).toContainText('待补合同')
  await expect(dialog.getByRole('button', { name: '保存合同资料' })).toHaveCount(0)
  await reopenAs('admin')
  const contractForm = dialog.getByRole('region', { name: '待补合同资料', exact: true })
  await expect(contractForm.getByRole('textbox', { name: '合同编号', exact: true })).toHaveValue('HT-2026-01')
  const supplementalQuantity = contractForm.getByRole('spinbutton', { name: '主项目 2 子项目 1数量', exact: true })
  await supplementalQuantity.fill('1.5'); await supplementalQuantity.blur()
  await contractForm.getByRole('button', { name: '保存合同资料', exact: true }).click()
  await expect(dialog.locator('.application-detail-title')).toContainText('待补合同')
  await supplementalQuantity.fill('4')
  await contractForm.getByRole('textbox', { name: '主项目 2 子项目 1备注', exact: true }).fill('交付设备及技术文件')
  await contractForm.getByRole('button', { name: '保存合同资料', exact: true }).click()
  await expect(dialog).toContainText('已批准')
  await expect(dialog.getByRole('region', { name: '已补合同资料', exact: true })).toContainText('交付设备及技术文件')
  await expect(dialog).toContainText('P700099')
  await expect(dialog.getByLabel('最终建项资料', { exact: true })).toContainText('审批调整后的项目')
  await expect(dialog.getByLabel('最终建项资料', { exact: true })).toContainText('销售乙')
  await expect(dialog.getByLabel('最终建项资料', { exact: true })).toContainText('售前丙')
  await expect(dialog.locator('.application-history details')).toHaveCount(6)
  await dialog.locator('.application-history summary').first().click()
  await expect(dialog.locator('.application-history details').first()).toContainText('提前启动设备')
  await expect(dialog.locator('.application-history details').first().locator('.application-settlement__total')).toContainText('200.80')
  await dialog.getByRole('tab', { name: '结算预算', exact: true }).click()
  await expect(dialog.getByRole('region', { name: '最终建项结算预算', exact: true }).locator('.application-settlement__total')).toContainText('300.80')
  await page.screenshot({ path: join(tmpdir(), 'pdm-application-approved-history.png'), fullPage: false })
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(dialog).toBeHidden()
  const applicationCells = page.locator('.application-table th, .application-table td')
  expect(await applicationCells.evaluateAll(cells => [...new Set(cells.map(cell => getComputedStyle(cell).textAlign))])).toEqual(['center'])
  await page.screenshot({ path: join(tmpdir(), 'pdm-application-list-centered.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('archive states agree in structure and 2D list over HTTP', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const documents = [
    { id: 'doc-root', projectId, drawingNumber: 'REAL-ASM-001', name: '真实总装配', fileName: 'REAL-ASM-001.SLDASM', kind: 0, revision: { display: 'W2' }, storedVersionCount: 2 },
    { id: 'doc-drawing', projectId, drawingNumber: 'REAL-ASM-001', name: '真实总装工程图', fileName: 'REAL-ASM-001.SLDDRW', kind: 2, revision: { display: 'W1' }, storedVersionCount: 0 },
  ]
  await page.route('**/api/projects/*/documents', route => route.fulfill({ json: documents }))
  await page.route('**/api/projects/*/folder-documents', route => route.fulfill({ json: documents }))
  await page.route('**/api/projects/*/reference-tree', route => route.fulfill({ json: {
    documentId: 'doc-root', nodeId: 'root', instancePath: 'root', fileName: 'REAL-ASM-001.SLDASM', displayName: '真实总装配', kind: 0, quantity: 1, children: [],
  } }))
  await page.goto('/')
  expect(new URL(page.url()).protocol).toBe('http:')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '图档', exact: true }).click()
  const tree = page.getByLabel('项目设计树')
  await expect(tree).toContainText('真实总装工程图')
  await expect(tree).toContainText('未存档')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'pdm-archive-state-structure.png'), fullPage: false })
  await page.getByRole('tab', { name: /^2D/ }).click()
  await expect(tree.locator('.pdm-drawing-list')).toContainText('未存档')
  await expect(tree.locator('.pdm-drawing-list')).not.toContainText('W1')
  await page.screenshot({ path: join(tmpdir(), 'pdm-archive-state-2d.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('version restore retries reuse operation and baseline over HTTP', async ({ page }) => {
  const requests: Record<string, unknown>[] = []
  await page.route('**/api/documents/doc-root/versions', route => route.fulfill({ json: [...versions].reverse() }))
  await page.route('**/api/documents/doc-root/versions/*/restore', async route => {
    requests.push(route.request().postDataJSON())
    await route.fulfill({ status: requests.length === 1 ? 503 : 200, json: requests.length === 1 ? { message: '存档结果尚未确认，请重试核对。' } : {} })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '图档', exact: true }).click()
  await page.locator('.pdm-tree-row').first().click({ button: 'right' })
  await page.getByRole('menuitem', { name: /查看\/对比历史版本/ }).click()
  const restore = page.getByRole('button', { name: '以左版为基线创建新工作版' })
  await restore.click()
  await expect(page.getByText('存档结果尚未确认，请重试核对。', { exact: true })).toBeVisible()
  await restore.click()
  await expect.poll(() => requests.length).toBe(2)
  expect(requests[0]).toEqual(requests[1])
  expect(requests[0]?.operationId).toMatch(/^[a-f0-9]{32}$/)
  expect(requests[0]?.expectedVersionId).toBe('version-w2')
  await expect(page.getByText('已从历史版本创建新的工作版本，当前文件未被覆盖', { exact: true })).toBeVisible()
})

test('client diagnostic logs filter and download with Chinese status', async ({ page }) => {
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message))
  let filtered = false
  let agentFiltered = false
  await page.route('**/api/client-logs?*', async route => {
    filtered = new URL(route.request().url()).searchParams.get('kind') === 'error'
    agentFiltered = new URL(route.request().url()).searchParams.get('component') === 'preview-agent'
    await route.fulfill({ json: { total: 1, pageSize: 50, runtimeDays: 30, errorDays: 90, items: [{ id: 'batch-1', deviceId: 'a'.repeat(32), machine: agentFiltered ? 'PC-07' : '设计部-PC01', username: 'engineer', component: agentFiltered ? 'preview-agent' : 'solidworks', kind: filtered ? 'error' : 'runtime', version: '2026.10.13', uiVersion: 'main-test.js', startedAt: '2026-10-13T08:00:00Z', endedAt: '2026-10-13T08:05:00Z', receivedAt: '2026-10-13T08:06:00Z', entryCount: 3, bytes: 1000 }] } })
  })
  await page.route('**/api/client-logs/download?*', route => route.fulfill({ status: 200, contentType: 'application/zip', body: Buffer.from('diagnostic download fixture') }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '客户端日志', exact: true }).click()
  const panel = page.getByRole('region', { name: '客户端日志' })
  await expect(panel).toContainText('设计部-PC01')
  await panel.getByLabel('日志类型', { exact: true }).selectOption('error')
  await panel.getByRole('button', { name: '查询日志' }).click()
  await expect.poll(() => filtered).toBe(true)
  await expect(panel.locator('tbody')).toContainText('错误日志')
  await panel.getByLabel('组件', { exact: true }).selectOption('preview-agent')
  await panel.getByRole('button', { name: '查询日志' }).click()
  await expect.poll(() => agentFiltered).toBe(true)
  await expect(panel.locator('tbody')).toContainText('PC-07')
  await expect(panel.locator('tbody')).toContainText('转图代理')
  const download = page.waitForEvent('download')
  await panel.getByRole('button', { name: '下载完整诊断包' }).click()
  expect((await download).suggestedFilename()).toContain('UPLM-客户端诊断')
  await expect(panel.getByRole('status')).toContainText('诊断包已下载')
  await page.screenshot({ path: join(tmpdir(), 'pdm-client-logs-desktop.png'), fullPage: false })
  await page.setViewportSize({ width: 780, height: 900 })
  await expect(panel.getByLabel('日志类型', { exact: true })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-client-logs-narrow.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('DingTalk self-service application settings and shared project group binding', async ({ page }) => {
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message))
  const group = { id: 'shared-group', name: '设备项目共享群', projectCount: 1, registered: true, entryUrl: 'http://192.168.2.8:5173/?dingtalkOpl=1&companyId=org-ks&groupId=shared-group' }
  let saved = false, bound = false, entrySent = false, commandGenerated = false
  const settings = { notificationTemplate: '问题描述：{问题描述}\n负责人：{负责人}', defaultNotificationTemplate: '问题描述：{问题描述}\n负责人：{负责人}', notificationFields: ['问题描述','负责人','实施状态'], enabled: false, corpId: 'ding-test-corp', appKey: 'test-app-key', hasAppSecret: true, publicUrl: 'http://192.168.2.8:5173', companyId: 'org-ks', rowVersion: 2, users: [{ dingTalkUserId: 'ding-user', username: 'engineer' }], groups: [group], entryUrl: 'http://192.168.2.8:5173/?dingtalkOpl=1&companyId=org-ks' }
  await page.route('**/api/settings/dingtalk', async route => {
    if (route.request().method() === 'PUT') { expect(route.request().postDataJSON().appSecret).toBe(''); expect(route.request().postDataJSON().robotCode).toBe('ding-robot-test'); expect(route.request().postDataJSON().notificationTemplate).toBe('内容：{问题描述}'); saved = true }
    await route.fulfill({ json: settings })
  })
  await page.route('**/api/projects/*/dingtalk/entry', async route => {
    entrySent = true
    await route.fulfill({ json: { sent: true, message: '入口已发送' } })
  })
  const command = '绑定项目 PRJ-REAL-001 11223344AABBCCDD'
  await page.route('**/api/projects/*/dingtalk/binding-command', route => { commandGenerated = true; return route.fulfill({ json: { command, expiresAt: '2026-10-26T13:00:00+08:00' } }) })
  await page.route('**/api/projects/*/dingtalk', async route => {
    expect(route.request().method()).toBe('GET')
    await route.fulfill({ json: { rootProjectId: projectId, canManage: true, rowVersion: 2, groupId: bound ? group.id : null, groups: bound ? [group] : [], enabled: true, entryUrl: bound ? group.entryUrl : '', bindingCommand: bound ? null : command, bindingCommandExpiresAt: bound ? null : new Date(Date.now()+60_000).toISOString() } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '项目设置', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: /项目设置/ })
  await drawer.getByRole('tab', { name: '钉钉群绑定', exact: true }).click()
  await expect(drawer.getByRole('combobox')).toHaveCount(0)
  await expect(drawer.getByRole('textbox',{name:'项目绑定码',exact:true})).toHaveValue(command)
  await drawer.getByRole('button', { name: '复制项目绑定码', exact: true }).click()
  expect(commandGenerated).toBe(false)
  await expect(drawer.getByRole('button', { name: '保存群绑定' })).toHaveCount(0)
  bound = true // 模拟目标群收到专用指令后，服务端已完成绑定。
  await page.evaluate(() => window.dispatchEvent(new Event('focus')))
  await expect(drawer.getByRole('textbox', { name: '快捷入口地址', exact: true })).toHaveValue(group.entryUrl)
  const unlinkBinding = drawer.getByRole('button', { name: '解除群绑定' })
  await expect(unlinkBinding).toBeVisible()
  await expect(drawer.getByRole('button', { name: '重新检查范围' })).toHaveCount(0)
  await expect(drawer.getByRole('heading', { name: '使用说明', exact: true })).toHaveCount(0)
  expect((await unlinkBinding.boundingBox())!.y).toBeLessThan((await drawer.getByRole('heading', { name: '直接绑定本项目', exact: true }).boundingBox())!.y)
  await drawer.getByRole('button', { name: '重发提交入口' }).click()
  await expect.poll(() => entrySent).toBe(true)
  await expect(drawer.getByText('新增群机器人', { exact: true })).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'dingtalk-shared-group-settings.png') })
  await drawer.getByRole('button', { name: '取消', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('tab', { name: '钉钉应用', exact: true }).click()
  const panel = page.getByLabel('钉钉应用设置')
  await expect(panel.getByLabel('统一应用首页地址')).toHaveValue(settings.entryUrl)
  await expect(panel.getByLabel('群聊酷应用编码', { exact: true })).toHaveCount(0)
  await expect(panel).toContainText('负责人：白红梅')
  await expect(panel).not.toContainText('qyapi_chat_read')
  await expect(panel.getByLabel('AppSecret', { exact: true })).toHaveValue('')
  await panel.getByLabel('企业机器人RobotCode', { exact: true }).fill('ding-robot-test')
  await expect(panel.locator('.ding-message-preview')).toContainText('问题描述：测试')
  await panel.getByLabel('群通知消息内容', { exact: true }).fill('内容：{问题描述}')
  await expect(panel.locator('.ding-message-preview')).toHaveText('内容：测试')
  await panel.getByRole('region', { name: '群通知消息模板' }).scrollIntoViewIfNeeded()
  await page.screenshot({ path: join(tmpdir(), 'dingtalk-template-desktop.png') })
  await page.setViewportSize({ width: 780, height: 900 })
  await panel.getByLabel('群通知消息内容', { exact: true }).scrollIntoViewIfNeeded()
  expect(await page.locator('body').evaluate(element => element.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'dingtalk-template-narrow.png') })
  await page.setViewportSize({ width: 1280, height: 720 })
  await expect(panel.getByRole('button', { name: '新增账号绑定' })).toHaveCount(0)
  await expect(panel.getByRole('button', { name: '员工账号绑定', exact: true })).toBeVisible()
  await panel.getByRole('button', { name: '保存配置', exact: true }).click(); await expect.poll(() => saved).toBe(true)
  await expect(panel).toContainText('配置已保存')
  await expect(panel.getByRole('button', { name: '编辑机器人' })).toHaveCount(0)
  await expect(panel.getByLabel('CorpId', { exact: true })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'dingtalk-application-settings.png') })
  expectNoRuntimeErrors(errors)
})

test('edit collaboration emergency takeover and policy switch work over LAN HTTP', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion: '2026.10.23.edit-collaboration-qa', Desktop: { Version: 'QA' }, SolidWorksAddin: { Version: 'QA' } } }))
  await page.route('**/api/standard-structures/storage', route => route.fulfill({ json: { storageRoot: 'D:/PDM/Standard', rowVersion: 1 } }))
  await page.route('**/api/browser-archives/capabilities', route => route.fulfill({ json: { enabled: false, canConfigure: false } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  let takeover: Record<string, unknown> | undefined
  let settings = { vaultRoot: 'D:\\PDM\\Vault', releaseRoot: 'D:\\PDM\\Release', checkoutHeartbeatSeconds: 60, checkoutLeaseMinutes: 5, checkoutOfflineGraceMinutes: 30, checkoutReminderHours: 4, checkoutStrongReminderHours: 8, checkoutOverdueHours: 24, checkoutForceReleaseHours: 48, checkoutOverdueReleaseGraceHours: 12, checkoutAutoReleaseEnabled: true, checkoutIdleReleaseMinutes: 30, checkoutReleaseCountdownSeconds: 60 }
  await page.route('**/api/system-settings', async route => {
    if (route.request().method() === 'PUT') settings = route.request().postDataJSON()
    await route.fulfill({ json: settings })
  })
  await page.route('**/api/edit-locks', route => route.fulfill({ json: takeover ? [] : [{
    documentId: 'edit-qa', projectId, projectCode: 'PRJ-REAL-001', projectName: '协作项目', drawingNumber: 'EDIT-001', documentName: '机架', fileName: 'EDIT-001.SLDPRT',
    checkedOutBy: 'designer', checkedOutAt: '2026-10-23T00:00:00Z', lastHeartbeatAt: '2026-10-23T00:01:00Z', leaseExpiresAt: '2026-10-23T00:06:00Z',
    connectionState: 'Active', attentionLevel: 'Normal', ownedByCurrentUser: false, canRequestRelease: true, canForceRelease: false, canEmergencyRelease: true, sessionId: 'original-session',
  }] }))
  await page.route('**/api/documents/edit-qa/emergency-release', async route => {
    takeover = route.request().postDataJSON(); await route.fulfill({ json: {} })
  })
  await page.goto('/')
  expect(page.url()).toMatch(/^http:\/\/(?:192\.168\.2\.8|127\.0\.0\.1):\d+\//)
  await expect(page).toHaveTitle('UPTON-PLM')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: /^消息/ }).click()
  await page.getByRole('dialog', { name: '消息', exact: true }).getByRole('tab', { name: /^编辑权限/ }).click()
  await page.getByRole('button', { name: '紧急接管', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '紧急接管编辑权限' })
  await dialog.getByRole('button', { name: '确认释放' }).click()
  expect(takeover).toBeUndefined()
  await dialog.getByRole('textbox').fill('项目负责人确认交接')
  await page.screenshot({ path: testInfo.outputPath('emergency-takeover.png'), fullPage: false })
  await dialog.getByRole('button', { name: '确认释放' }).click()
  await expect(dialog).not.toBeVisible()
  expect(takeover).toEqual({ sessionId: 'original-session', checkedOutAt: '2026-10-23T00:00:00Z', reason: '项目负责人确认交接' })
  await page.keyboard.press('Escape')
  await expect(page.locator('.el-overlay.is-drawer:visible')).toHaveCount(0)
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '编号与存储', exact: true }).click()
  await page.getByRole('tab', { name: '编辑权限', exact: true }).click()
  const toggle = page.getByRole('checkbox', { name: /启用自动释放/ })
  await expect(toggle).toBeChecked()
  await expect(page.getByLabel(/提醒后宽限/)).toHaveValue('12')
  await toggle.uncheck()
  await page.getByRole('button', { name: '保存编辑权限策略' }).click()
  await expect.poll(() => settings.checkoutAutoReleaseEnabled).toBe(false)
  await toggle.check()
  await page.getByRole('button', { name: '保存编辑权限策略' }).click()
  await expect.poll(() => settings.checkoutAutoReleaseEnabled).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('edit-policy.png'), fullPage: false })
  await page.setViewportSize({ width: 780, height: 900 })
  await expect(toggle).toBeVisible()
  expect(await page.locator('body').evaluate(element => element.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('edit-policy-narrow.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('editing request needs one click and no reason dialog over HTTP', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  let requests = 0
  await page.route('**/api/edit-locks', route => route.fulfill({ json: [{
    documentId: 'edit-qa', projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', drawingNumber: 'EDIT-001', documentName: '机架', fileName: 'EDIT-001.SLDPRT',
    checkedOutBy: 'designer', checkedOutAt: '2026-10-13T00:00:00Z', lastHeartbeatAt: '2026-10-13T00:00:00Z', leaseExpiresAt: '2026-10-13T00:15:00Z',
    connectionState: 'Active', attentionLevel: 'Normal', ownedByCurrentUser: false, canRequestRelease: true, canForceRelease: false,
  }] }))
  await page.route('**/api/documents/edit-qa/request-release', route => {
    requests++
    expect(route.request().postDataJSON().reason).toBe('需要继续编辑该图档，请在完成后关闭图档。')
    return route.fulfill({ json: {} })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: /^消息/ }).click()
  await page.getByRole('dialog', { name: '消息', exact: true }).getByRole('tab', { name: /^编辑权限/ }).click()
  await page.getByRole('button', { name: '我需要编辑', exact: true }).click()
  await expect.poll(() => requests).toBe(1)
  await expect(page.getByText('已向编辑人员发送 1 个图档的处理请求')).toBeVisible()
  await expect(page.locator('.el-message-box')).toHaveCount(0)
  await expect(page.getByRole('dialog', { name: '消息', exact: true }).getByLabel('消息中心')).toContainText('EDIT-001')
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: join(tmpdir(), 'pdm-edit-request-http.png') })
})

test('system information shows versions and update history with navigation collapsed', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1703, height: 963 })
  await page.route('**/health', route => route.fulfill({ json: { status: 'Healthy', database: 'MySQL', databaseName: 'qa-isolated' } }))
  await page.route('**/client-bootstrap.json', route => route.fulfill({ json: {
    ConfigurationVersion: '2026.11.11.221712', ReleaseNote: '本机验收版本。',
    Desktop: { Version: '2026.11.10.173200' }, SolidWorksAddin: { Version: '2026.11.10.161500' },
  } }))
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: Array.from({ length: 105 }, (_, i) => ({
    id: 'todo-' + i, category: 'ReleaseManagementRisk', recipient: 'admin', projectId, title: '待办验收',
    content: '待办验收', sourceKey: 'todo-' + i, createdAt: '2026-11-11T00:00:00Z',
  })) }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const sidebar = page.locator('.pdm-sidebar')
  await expect(sidebar.getByRole('button', { name: /版本.*点击查看详情/ })).toHaveCount(0)
  const tasks = sidebar.getByRole('button', { name: '我的待办 105', exact: true })
  await expect(tasks).toBeVisible()
  const overview = sidebar.getByRole('button', { name: '项目总览', exact: true })
  const overviewLeft = (await overview.locator('span').boundingBox())!.x
  const position = await tasks.evaluate(element => {
    const label = element.querySelector('span')!
    const badge = element.querySelector('em')!
    const labelBox = label.getBoundingClientRect()
    const badgeBox = badge.getBoundingClientRect()
    const digits = document.createRange()
    digits.selectNodeContents(badge)
    const textBox = digits.getBoundingClientRect()
    return { x: labelBox.x, noOverlap: labelBox.right <= badgeBox.left,
      labelFits: label.scrollWidth === label.clientWidth, centered: Math.abs(textBox.left + textBox.width / 2 - (badgeBox.left + badgeBox.width / 2)) < 1 }
  })
  expect(position).toEqual({ x: overviewLeft, noOverlap: true, labelFits: true, centered: true })
  await page.getByRole('button', { name: '折叠主导航', exact: true }).click()
  await sidebar.getByRole('button', { name: '系统设置', exact: true }).click()
  const tabs = page.getByRole('navigation', { name: '系统管理功能' })
  const version = tabs.getByRole('button', { name: '系统信息', exact: true })
  await expect(tabs.getByRole('button').last()).toHaveText('系统信息')
  await version.click()
  const details = page.getByRole('region', { name: '系统版本信息', exact: true })
  await expect(details).toContainText('V2026.11.11.221712')
  await expect(details).toContainText('MySQL · qa-isolated')
  await expect(details).toContainText('Windows 客户端发布版本')
  await expect(details).toContainText('V2026.11.10.173200')
  await expect(details).toContainText('SolidWorks 插件发布版本')
  await expect(details).toContainText('V2026.11.10.161500')
  const history = page.getByRole('region', { name: '更新日志' })
  await expect(history).toContainText('本机验收版本。')
  const detailsBox = (await details.boundingBox())!
  expect((await history.boundingBox())!.x).toBeGreaterThan(detailsBox.x)
  await page.screenshot({ path: testInfo.outputPath('version-in-system-settings.png') })
  await page.setViewportSize({ width: 814, height: 963 })
  await expect.poll(async () => (await history.boundingBox())!.y - (await details.boundingBox())!.y).toBeGreaterThan(0)
  await expect(history).toBeInViewport()
  await tabs.getByRole('button', { name: '系统接口', exact: true }).click()
  await expect(details).toBeHidden()
})
test('running project list text inset and typography match project center family selection', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const roots = [projectId, 'indent-second'].map((id, index) => ({ project: { id, owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', code: index ? 'QA-CONF-1012000559' : 'P700012', name: index ? '长名称项目用于验证缩进及省略显示效果' : '检测工作站', isActive: true, primaryProjectManager: 'admin', executionUnitName: 'T2事业部', canReadContent: true }, plan: null, planState: 'NotScheduled', oplOpenCount: 0, warnings: [], canRegisterRisk: false, canMaintainRecord: false }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['personal', 'company'], projects: roots, risks: [], updatedAt: '' } }))
  await page.route('**/api/projects/*/opl*', route => route.fulfill({ json: { rows: [], people: [], subprojects: [] } }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const family = page.locator('.pdm-project-family__list > button').first()
  await enterProject(page)
  await expect(family).toBeVisible()
  const measure = (element: Element, codeSelector: string) => {
    const row = getComputedStyle(element), list = getComputedStyle(element.parentElement!), code = getComputedStyle(element.querySelector(codeSelector)!)
    return { padding: row.padding, minHeight: row.minHeight, border: row.borderLeftWidth, listPadding: list.padding, textInset: element.querySelector(codeSelector)!.getBoundingClientRect().left - element.parentElement!.getBoundingClientRect().left, fontSize: code.fontSize, weight: code.fontWeight, lineHeight: code.lineHeight }
  }
  const reference = await family.evaluate(measure, '.pdm-project-family__identity strong')
  expect(reference.weight).toBe('700')
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.getByRole('tab',{name:'项目明细',exact:true}).click()
  const list = page.getByLabel('运行中项目列表', { exact: true })
  await expect(list.locator('.wr-project')).toHaveCount(2)
  await expect(list).not.toHaveAttribute('data-pdm-control-layout')
  expect(await list.locator('.wr-project').first().evaluate(measure, '.wr-project-first b')).toEqual(reference)
  await list.getByRole('button', { name: '选择项目 QA-CONF-1012000559', exact: true }).click()
  await expect(list.locator('.wr-project.selected')).toHaveAttribute('aria-label', '选择项目 QA-CONF-1012000559')
  expect(await list.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await page.mouse.move(900, 70)
  await page.screenshot({ path: testInfo.outputPath('running-project-list-inset.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('project review workbench follows OPL and records across dozens of projects', async ({ page }) => {
  test.setTimeout(60000)
  const initialOplRequests: string[] = []
  const workbenchProjectReads: string[] = []
  page.on('request', request=>{if(request.method()==='GET' && /\/opl(?:\?|$)/.test(new URL(request.url()).pathname+new URL(request.url()).search))initialOplRequests.push(request.url())})
  let releaseDetails!:()=>void
  const detailGate=new Promise<void>(resolve=>{releaseDetails=resolve})
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const rootProject={id:projectId,code:'P700057',name:'检测工作站',owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,primaryProjectManager:'admin',customerName:'华东制造',collaborativeProjectManagers:[],designers:[],responsibleUsers:[],serialNumbers:[],quantity:1}
  const reviewStages=['Design','MaterialPreparation','Assembly','Commissioning','Acceptance','Delivery'].map((code,i)=>({code,name:['设计','备料','装配','调试','验收','交付'][i],participatesInDelivery:true}))
  const projects = Array.from({ length: 46 }, (_, i) => ({ project: { ...rootProject, id: i ? 'review-' + i : projectId, code: 'P' + (700057 - i), name: i ? '例会项目' + i : '检测工作站', primaryProjectManager:'admin', designLead:'engineer', executionUnitName:'T2事业部', canReadContent:true }, plan: { id:'plan-'+i, currentStage:'Assembly', approvalStatus:'Approved', plannedFinish:'2026-11-20', tasks:reviewStages.map((stage,k)=>({id:'task-'+i+'-'+k,name:stage.name+'完成',stage:stage.code,assignee:'admin',plannedStart:'2026-10-10',plannedFinish:'2026-10-20',status:k<2?'Completed':k===2?'InProgress':'NotStarted',isMilestone:true,predecessorTaskIds:[]})),stages:reviewStages }, planState:'Approved', completionPercent:62, oplOpenCount:1, warnings:[],canRegisterRisk:true,canMaintainRecord:true,budget:null,procurement:null,quality:null }))
  await page.route(/\/api\/workbench(?:\?.*)?$/, async route=>{
    const target = new URL(route.request().url()).searchParams.get('projectId')
    if (target) { workbenchProjectReads.push(target); await detailGate }
    await route.fulfill({json:{views:[{key:'manager',label:'项目经理'}],view:'manager',scopes:['personal','division','company','sales'],projects:[...projects.slice(1),projects[0]],risks:[],updatedAt:new Date().toISOString()}})
  })
  const issue={id:'issue-1',projectId,number:1,description:'关键传感器未到货',priority:'紧急',status:'处理中',owner:'admin',dueDate:'2026-10-10',solution:'联系供应商确认到货',createdBy:'admin',updatedBy:'admin',createdAt:'',updatedAt:'',completedAt:null,rowVersion:1,attachments:[],relatedProjectId:null}
  await page.route('**/api/projects/*/opl*',route=>route.fulfill({json:{rows:[{issue,canEdit:true,canComplete:true}],people:[{username:'admin',displayName:'系统管理员'}],subprojects:[]}}))
  await page.route('**/api/projects/*/opl/*',async route=>{issue.solution='已协调，明日到货';await route.fulfill({json:issue})})
  const records: any[]=[]
  await page.route('**/api/projects/*/audit*',route=>route.fulfill({json:records.filter(record=>route.request().url().includes('/'+record.entityId+'/'))}))
  await page.route('**/api/projects/*/overview-records',route=>route.fulfill({json:records}))
  await page.route('**/api/projects/*/manager-notes',async route=>{
    const { content } = route.request().postDataJSON()
    const entityId = new URL(route.request().url()).pathname.split('/')[3]
    const entry={id:'note',occurredAt:new Date().toISOString(),actor:'admin',action:'project.manager-note',entityType:'Project',entityId,detail:content}
    records.push(entry)
    await route.fulfill({json:entry})
  })
  await page.setViewportSize({width:1518,height:855})
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await page.locator('.pdm-project-workspace, .pdm-project-manager').first().waitFor()
  initialOplRequests.length=0
  await page.locator('.pdm-sidebar__nav').getByRole('button',{name:/^(项目工作台|项目总览)$/}).click()
  await page.getByRole('tab',{name:'项目明细',exact:true}).click()
  const panel=page.locator('.review-workbench')
  await expect(panel.locator('.wr-project')).toHaveCount(46)
  await expect(panel.locator('.wr-project').first()).toHaveAccessibleName('选择项目 P700057')
  await expect(panel.locator('.wr-project').last()).toHaveAccessibleName('选择项目 P700012')
  await expect(page.locator('.pdm-sidebar')).toHaveCSS('background-color','rgb(249, 249, 249)')
  await expect(page.locator('.pdm-sidebar__nav .pdm-nav-item.is-active')).toHaveCSS('background-color','rgb(239, 239, 239)')
  await expect(panel.locator('.wr-project.selected')).toHaveCSS('background-color','rgb(241, 241, 241)')
  for(const tab of await panel.locator('.pdm-tabs button[aria-pressed="true"]').all()) await expect(tab).toBeVisible()
  await expect(panel.locator('.wr-project-second').first()).toContainText('装配')
  await panel.getByLabel('筛选阶段',{exact:true}).selectOption('装配')
  await panel.getByLabel('筛选项目经理',{exact:true}).click()
  await page.getByRole('option',{name:'系统管理员',exact:true}).click()
  await panel.getByLabel('筛选事业部',{exact:true}).selectOption('T2事业部')
  await expect(panel.locator('.wr-project')).toHaveCount(46)
  const filters = panel.locator('.wr-filter')
  for (const width of [1518, 850]) {
    await page.setViewportSize({ width, height: 855 })
    const department = (await filters.getByLabel('筛选事业部', { exact: true }).boundingBox())!
    const phase = (await filters.getByLabel('筛选阶段', { exact: true }).boundingBox())!
    expect(Math.abs(department.width - phase.width)).toBeLessThanOrEqual(1)
    expect(Math.abs(department.height - phase.height)).toBeLessThanOrEqual(1)
    const phaseColor = await filters.getByLabel('筛选阶段', { exact: true }).evaluate(el => getComputedStyle(el).color)
    await expect(filters.getByLabel('筛选事业部', { exact: true })).toHaveCSS('color', phaseColor)
    await expect(panel.locator('.wr-project-first b').first()).toHaveCSS('font-weight', '700')
    const rows = panel.locator('.wr-project-second')
    const alignment = await rows.evaluateAll(elements => elements.map(element => {
      const [manager, stage] = [...element.children].map(child => child.getBoundingClientRect())
      return { stageRight: stage!.right, textAlign: getComputedStyle(element.lastElementChild!).textAlign, centerOffset: Math.abs((manager!.top + manager!.bottom - stage!.top - stage!.bottom) / 2) }
    }))
    expect(alignment.every(row => row.centerOffset <= 1 && row.textAlign === 'right' && row.stageRight === alignment[0]!.stageRight)).toBe(true)
    const identityAligned = await panel.locator('.wr-identity-field').evaluateAll(fields => fields.every(field => {
      const middle = (rect: DOMRect) => (rect.top + rect.bottom) / 2
      return Math.abs(middle(field.getBoundingClientRect()) - middle(field.querySelector('.pdm-person-names')!.getBoundingClientRect())) <= 1
    }))
    expect(identityAligned).toBe(true)
  }
  await page.setViewportSize({ width: 1518, height: 855 })

  await expect(panel.locator('.wr-phases i')).toHaveCount(6)
  await expect(panel.locator('.wr-phases [aria-current=step]')).toHaveText('装配')
  await expect(panel.locator('.wr-opl tbody tr').first()).toContainText('关键传感器未到货')
  // 项目中心可能仍有一个延后请求，只统计总览发起的轻量OPL读取。
  expect(initialOplRequests.filter(url=>url.includes('includePeople=false'))).toHaveLength(1)
  await expect(panel.locator('.wr-tasks')).toContainText('详情加载中')
  await expect.poll(() => workbenchProjectReads).toEqual([projectId])
  const search = panel.getByRole('searchbox', { name: '搜索总览项目' })
  await search.fill('ZA-NO-PROJECT')
  await expect(panel.locator('.wr-project')).toHaveCount(0)
  const selectedDetails = page.waitForResponse(response => {
    const url = new URL(response.url())
    return url.pathname === '/api/workbench' && url.searchParams.get('projectId') === projectId
  })
  releaseDetails()
  await (await selectedDetails).finished()
  await page.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))
  expect(workbenchProjectReads).toEqual([projectId])
  await search.clear()
  await expect(panel.locator('.wr-project.selected')).toHaveAccessibleName('选择项目 P700057')
  await expect.poll(() => workbenchProjectReads.some(id => id !== projectId)).toBe(true)
  expect(workbenchProjectReads.filter(id => id === projectId)).toHaveLength(1)
  await panel.locator('.wr-opl tbody tr').first().getByRole('button',{name:'跟进',exact:true}).click()
  const dialog=page.getByRole('dialog',{name:'OPL问题跟进'})
  await dialog.getByLabel('解决措施',{exact:true}).fill('已协调，明日到货')
  await dialog.getByRole('button',{name:'保存跟进',exact:true}).click()
  await expect(dialog).not.toBeVisible()
  await expect(panel.locator('.wr-opl')).toContainText('已协调，明日到货')
  await panel.getByRole('button',{name:'记录跟进',exact:true}).click()
  const note=page.getByRole('dialog',{name:'记录项目跟进'})
  await note.getByLabel('本次结论',{exact:true}).fill('本周确认到货安排')
  await note.getByLabel('下一步行动',{exact:true}).fill('确认到货时间')
  await note.getByRole('combobox', { name: '负责人', exact: true }).click()
  await page.getByRole('option', { name: '系统管理员', exact: true }).click()
  // 点击输入框文字区域，验证不必点右侧日历图标。
  await note.getByLabel('完成期限',{exact:true}).click({position:{x:12,y:12}})
  const calendar=page.locator('.el-picker-panel:visible')
  await expect(calendar).toBeVisible()
  await calendar.locator('td.available:not(.prev-month):not(.next-month)').filter({hasText:/^20$/}).click()
  await expect(note.getByLabel('完成期限',{exact:true})).toHaveValue(/\d{4}-\d{2}-20/)
  const dateBox=await note.getByLabel('完成期限',{exact:true}).boundingBox()
  await note.getByLabel('完成期限',{exact:true}).click({position:{x:dateBox!.width-10,y:dateBox!.height/2}})
  await expect(calendar).toBeVisible()
  await note.getByLabel('本次结论',{exact:true}).click()
  await expect(calendar).not.toBeVisible()

  await note.getByRole('button',{name:'保存记录',exact:true}).click()
  await expect(note).not.toBeVisible()
  await expect(panel.getByLabel('跟进记录',{exact:true})).toContainText('本周确认到货安排')
  for (const size of [{width:1959,height:1080},{width:1518,height:855},{width:1000,height:760}]) {
    await page.setViewportSize(size)
    const layout = await panel.evaluate(element => {
      const rect = (selector: string) => element.querySelector(selector)!.getBoundingClientRect().toJSON()
      return {opl:rect('.wr-opl'),tasks:rect('.wr-tasks'),records:rect('.wr-bottom')}
    })
    expect(layout.opl.bottom).toBeLessThanOrEqual(layout.tasks.top)
    if (size.width > 1000) {
      expect(Math.abs(layout.tasks.width-layout.records.width)).toBeLessThanOrEqual(1)
      expect(Math.abs(layout.tasks.top-layout.records.top)).toBeLessThanOrEqual(1)
      expect(Math.abs(layout.tasks.bottom-layout.records.bottom)).toBeLessThanOrEqual(1)
      expect(layout.tasks.right).toBeLessThanOrEqual(layout.records.left)
    } else {
      expect(layout.tasks.bottom).toBeLessThanOrEqual(layout.records.top)
    }
    if(size.width===1959)await page.screenshot({path:join(tmpdir(),'pdm-workbench-opl-above.png'),animations:'disabled'})
  }
  const nextCode = await panel.locator('.wr-project.selected + .wr-project .wr-project-first b').textContent()
  await panel.getByRole('button',{name:'下一项目',exact:true}).click()
  await expect(panel.locator('.wr-identity')).toContainText('P700056')
  await expect(panel.locator('.wr-project.selected')).toHaveCSS('background-color','rgb(241, 241, 241)')
  for(const size of [{width:1518,height:855},{width:1000,height:760}]){await page.setViewportSize(size);expect(await panel.evaluate(el=>el.scrollHeight<=el.clientHeight+2 && el.scrollWidth<=el.clientWidth+2)).toBe(true)}
  await page.setViewportSize({width:1518,height:855})
  expect((await panel.locator('.wr-projects').boundingBox())!.width).toBe(200)
  await expect(panel.locator('.wr-project-first time')).toHaveCount(0)
  await expect(panel.locator('.wr-project-second time')).toHaveCount(0)
  const statusWidths=await panel.locator('.wr-status').evaluate(el=>Array.from(el.children).map(child=>child.getBoundingClientRect().width))
  for(const [index,ratio] of [5,1,1,1,2].entries()) expect(Math.abs(statusWidths[index]!/statusWidths[1]!-ratio)).toBeLessThan(.03)
  await page.screenshot({path:join(tmpdir(),'pdm-workbench-review.png')})
  await page.emulateMedia({ colorScheme: 'light' })
  await page.locator('.pdm-user-profile-trigger').click()
  const themeSettings = page.getByRole('dialog', { name: '个人设置', exact: true })
  await themeSettings.getByRole('tab', { name: '界面主题', exact: true }).click()
  const colors=[]
  for (const label of ['系统','浅色']) {
    await themeSettings.locator('.personal-theme-group').getByText(label, { exact: true }).click()
    colors.push(await panel.locator('.wr-project.selected').evaluate(el=>getComputedStyle(el).backgroundColor))
  }
  await page.keyboard.press('Escape')
  await expect(themeSettings).toBeHidden()
  expect(colors).toEqual(['rgb(241, 241, 241)','rgb(241, 241, 241)'])
  await page.screenshot({path:join(tmpdir(),'workbench-review-theme.png')})
  await panel.getByRole('button',{name:'最大化看板',exact:true}).click()
  await expect(panel).toHaveClass(/is-maximized/)
  await page.keyboard.press('Escape')
  await expect(panel).not.toHaveClass(/is-maximized/)
  expectNoRuntimeErrors(errors)
})

async function expectAlignedBudgetCards(cards: Locator) {
  const rows = await cards.evaluateAll(elements => {
    const rows = new Map<number, number[][]>()
    for (const card of elements) {
      const frame = card.getBoundingClientRect()
      const heading = card.querySelector('.pdm-budget__card-heading')!.getBoundingClientRect()
      const amount = card.querySelector('.pdm-budget__card-value strong')!.getBoundingClientRect()
      const caption = card.querySelector('.pdm-budget__card-caption')!.getBoundingClientRect()
      const top = Math.round(frame.top)
      const positions = [frame.height, heading.top - top, amount.top - top, caption.bottom - top]
      const row = rows.get(top) ?? []
      row.push(positions.map(value => Math.round(value)))
      rows.set(top, row)
    }
    return [...rows.values()]
  })
  for (const row of rows) {
    for (const positions of row) expect(positions).toEqual(row[0])
  }
}

test('project budget compares costs and saves manual amounts', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const assessmentRootCode = 'PRJ-REAL-001'
  const expectedAssessmentCodes = [assessmentRootCode, ...[1, 2, 9, 10, 11].map(number => `${assessmentRootCode}-${number}`)]
  const childAssessments = [10, 2, 11, 1, 9].map(number => ({
    projectId: `budget-child-${number}`, projectCode: `${assessmentRootCode}-${number}`, projectName: `子项目 ${number}`,
    designLead: 'engineer', canEdit: false, canAddNote: false, rowVersion: 0, notes: [], groups: [], total: null, updatedAt: null, updatedBy: null,
  }))
  let assessmentGroups: AssessmentGroup[] = []
  let assessmentSaved = false
  let assessmentVersion = 1
  const assessmentNotes: Array<{ id: string; category: string; content: string; createdBy: string; createdAt: string }> = []
  await page.route(`**/api/projects/${projectId}/budget/assessments`, async route => {
    if (route.request().method() === 'PUT') {
      const body = route.request().postDataJSON()
      expect(body.expectedRowVersion).toBe(assessmentVersion)
      assessmentVersion++
      expect(body.groups[0].category).toBe('Standard')
      expect(body.groups[1].category).toBe('Labor')
      expect(body.groups[1].items[0].laborCategory).toBe('MechanicalDesign')
      assessmentGroups = body.groups
      assessmentSaved = true
    }
    const amounts = Object.fromEntries(['Standard', 'MechanicalDesign'].map(category => [category, assessmentSum(assessmentGroups.flatMap(group => group.items.filter(item => (group.category === 'Labor' ? item.laborCategory : group.category) === category).map(assessmentItemTotal)))]))
    const rootAssessment = { projectId, projectCode: assessmentRootCode, projectName: '真实装配项目', designLead: 'engineer', canEdit: true, canAddNote: true, rowVersion: assessmentVersion, notes: assessmentNotes, groups: assessmentGroups, total: assessmentSum(assessmentGroups.flatMap(group => group.items.map(assessmentItemTotal))), updatedAt: null, updatedBy: null }
    await route.fulfill({ json: { laborRates: { MechanicalDesign: 100 }, canEditLaborRates: false, sheets: [...childAssessments, rootAssessment], amounts } })
  })
  let saved = false
  let canViewOriginalBudget = false
  const originalBudget: Record<string, number> = { Standard: 5000.25, Nonstandard: 0, MechanicalDesign: 6250.75 }
  const storedDepartments: Record<string, string> = { Standard: 'material-department', MechanicalDesign: 'labor-department' }
  const rows = budgetCategories.filter(category => category.key !== 'RiskReserve').map(category => calculateBudgetRow({ category: category.key,
    budgetAmount: 10000, actualAmount: 1000, remainingAmount: 0, plannedHours: 100, hourlyRate: 100,
    actualHours: 10, actualHourlyRate: 100, remainingHours: 0, note: null, departmentId: storedDepartments[category.key] }, null))
  await page.route(`**/api/projects/${projectId}/budget`, async route => {
    if (route.request().method() === 'PUT') {
      const body = route.request().postDataJSON()
      expect(body.lines.some((line: { category: string }) => line.category === 'RiskReserve')).toBe(false)
      expect(body.lines.find((line: { category: string }) => line.category === 'Standard').budgetAmount).toBe(12000)
      expect(body.lines.find((line: { category: string }) => line.category === 'MechanicalDesign').actualAmount).toBe(777)
      expect(body.lines.find((line: { category: string }) => line.category === 'MechanicalDesign').actualHours).toBe(10)
      expect(body.lines.some((line: { category: string }) => 'originalBudgetAmount' in line)).toBe(false)
      for (const [category, departmentId] of Object.entries(storedDepartments))
        expect(body.lines.find((line: { category: string }) => line.category === category).departmentId).toBe(departmentId)
      saved = true
    }
    await route.fulfill({ json: { projectId, rows: canViewOriginalBudget ? rows.map(row => ({ ...row, originalBudgetAmount: originalBudget[row.input.category] ?? null })) : rows,
      canViewOriginalBudget, orders: [], canEdit: true, canViewReserve: false,
      rowVersion: saved ? 2 : 1, updatedAt: null, updatedBy: null } })
  })
  await page.route(`**/api/projects/${projectId}/budget/notes`, async route => {
    const body = route.request().postDataJSON()
    expect(body.category).toBe('Assessment')
    expect(body.expectedRowVersion).toBe(assessmentVersion)
    assessmentVersion++
    assessmentNotes.push({ id: 'assessment-note', category: 'Assessment', content: body.content, createdBy: 'engineer', createdAt: '2026-10-02T02:00:00Z' })
    await route.fulfill({ json: { projectId, rows, notes: assessmentNotes, orders: [], canEdit: true, canAddNote: true, canViewReserve: false, rowVersion: assessmentVersion, updatedBy: null, updatedAt: null } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '预算', exact: true }).click()
  const budget = page.locator('.pdm-budget')
  await expect(budget.locator('.pdm-budget__cards article')).toHaveCount(5)
  await expect(budget).not.toContainText('风险预留')
  await expect(budget).not.toContainText('现场电气工程师调试')
  await expect(budget.locator('thead tr')).toHaveCount(2)
  await expect(budget.locator('thead th')).toHaveCount(14)
  await expect(budget.getByRole('columnheader', { name: '归属部门', exact: true })).toHaveCount(0)
  await expect(budget.getByRole('columnheader', { name: '立项申请金额', exact: true })).toHaveCount(0)
  await expect(budget.locator('tfoot tr')).toHaveCount(2)
  await expect(budget.locator('tfoot').first()).toContainText('50,000.00')
  await expect(budget.locator('.pdm-budget__cards article').nth(2)).toContainText('10.0%')
  await expect(budget.locator('.pdm-budget__cards article').nth(3)).toContainText('50.0%')
  await expect(budget.getByLabel('计划工时', { exact: true })).toHaveCount(0)
  canViewOriginalBudget = true
  await budget.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(budget.getByRole('columnheader', { name: '立项申请金额', exact: true })).toHaveCount(2)
  const materialTable = budget.locator('.pdm-budget__costs table').first()
  const laborTable = budget.locator('.pdm-budget__costs table').nth(1)
  await expect(materialTable.locator('thead th').nth(1)).toHaveText('立项申请金额')
  await expect(materialTable.locator('thead th').nth(2)).toHaveText('预算金额')
  await expect(materialTable.locator('tbody .pdm-budget__original-amount').nth(0)).toHaveText('¥ 5,000.25')
  await expect(materialTable.locator('tbody .pdm-budget__original-amount').nth(1)).toHaveText('¥ 0.00')
  await expect(materialTable.locator('tbody .pdm-budget__original-amount').nth(2)).toHaveText('—')
  await expect(materialTable.locator('tfoot .pdm-budget__original-amount')).toHaveText('¥ 5,000.25')
  await expect(laborTable.locator('tfoot .pdm-budget__original-amount')).toHaveText('¥ 6,250.75')
  await expect(budget.locator('.pdm-budget__original-amount input')).toHaveCount(0)
  expect(await budget.locator('th, td').evaluateAll(cells => cells.every(cell => getComputedStyle(cell).textAlign === 'center'))).toBe(true)
  const widths = await budget.locator('.pdm-budget__costs thead').first().locator('th').evaluateAll(cells => cells.map(cell => cell.getBoundingClientRect().width))
  const laborWidths = await budget.locator('.pdm-budget__costs thead').nth(1).locator('th').evaluateAll(cells => cells.map(cell => cell.getBoundingClientRect().width))
  expect(laborWidths).toEqual(widths)
  await budget.getByLabel('预算金额', { exact: true }).first().fill('999999999')
  await budget.getByLabel('预算金额', { exact: true }).first().blur()
  expect(await budget.locator('.pdm-budget__costs thead').first().locator('th').evaluateAll(cells => cells.map(cell => cell.getBoundingClientRect().width))).toEqual(widths)
  await budget.getByLabel('预算金额', { exact: true }).first().fill('12000')
  await budget.getByLabel('预算金额', { exact: true }).first().blur()
  await budget.getByLabel('实际工时费用', { exact: true }).first().fill('777')
  await budget.getByLabel('实际工时费用', { exact: true }).first().blur()
  await budget.getByRole('button', { name: '保存预算' }).click()
  await expect.poll(() => saved).toBe(true)
  await expect(budget.getByRole('button', { name: '保存预算' })).toBeDisabled()
  await expect(budget.locator('.pdm-budget__cards article').nth(1)).toContainText('壹拾万元整')
  const amountFont = await budget.locator('.pdm-budget__card-value').nth(3).locator('strong').first().evaluate(element => getComputedStyle(element).fontSize)
  expect(parseFloat(await budget.locator('.pdm-budget__ratio').nth(1).evaluate(element => getComputedStyle(element).fontSize))).toBeGreaterThanOrEqual(14)
  expect(parseFloat(amountFont)).toBeGreaterThanOrEqual(18)
  const actualRatio = budget.locator('.pdm-budget__ratio').nth(1)
  expect(await actualRatio.evaluate(node => { const box=node.getBoundingClientRect(),parent=node.parentElement!.getBoundingClientRect();return box.left>=parent.left && box.right<=parent.right })).toBe(true)
  for (const width of [1707, 1024]) {
    await page.setViewportSize({ width, height: 974 })
    await expectAlignedBudgetCards(budget.locator('.pdm-budget__cards > article'))
    expect(await budget.getByRole('columnheader', { name: '立项申请金额', exact: true })
      .evaluateAll(headers => headers.every(header => header.scrollWidth <= header.clientWidth + 1))).toBe(true)
  }
  await page.setViewportSize({ width: 1280, height: 720 })
  await actualRatio.hover()
  await expect(page.getByRole('tooltip')).toHaveCount(0)
  expect(await actualRatio.evaluate(node => node.parentElement!.classList.contains('pdm-budget__card-value'))).toBe(true)
  await page.mouse.move(0, 0)
  await budget.getByRole('tab', { name: '预算评估', exact: true }).click()
  const assessmentList = budget.locator('.pdm-budget-assessment__list')
  await expect(assessmentList.locator('thead th').first()).toHaveText('项目号')
  const assessmentCodes = assessmentList.locator('tbody tr > td:first-child')
  await expect(assessmentCodes).toHaveText(expectedAssessmentCodes)
  for (const width of [1518, 1024]) {
    await page.setViewportSize({ width, height: 855 })
    const columns = await assessmentList.locator('thead th').evaluateAll(cells => cells.map(cell => cell.getBoundingClientRect().width))
    expect(columns.every(width => width >= 44)).toBe(true)
    expect(await assessmentList.evaluate(table => table.getBoundingClientRect().right <= window.innerWidth && table.parentElement!.scrollWidth <= table.parentElement!.clientWidth)).toBe(true)
  }
  await page.setViewportSize({ width: 1280, height: 720 })
  await assessmentList.locator('tbody tr td').nth(1).click()
  await budget.getByRole('button', { name: '添加分组' }).click()
  await budget.getByLabel('分组名称').first().fill('标准件评估')
  await budget.getByRole('button', { name: '添加明细' }).first().click()
  await budget.getByLabel('明细名称').first().fill('气缸')
  await budget.getByLabel('评估数量').fill('2')
  await budget.getByLabel('评估单价').first().fill('125')
  await budget.getByLabel('评估单价').first().blur()
  await expect(budget.locator('.pdm-assessment-group tfoot')).toContainText('250.00')
  await budget.getByRole('button', { name: '添加分组' }).click()
  await budget.getByLabel('分组名称').nth(1).fill('机械设计评估')
  await budget.locator('.pdm-assessment-group').nth(1).locator('.el-select__wrapper').first().click()
  await page.getByRole('option', { name: '人工成本', exact: true }).click()
  await budget.getByRole('button', { name: '添加明细' }).nth(1).click()
  await expect(budget.locator('.pdm-assessment-group').nth(1).getByRole('combobox', { name: '分组类型', exact: true })).toBeVisible()
  await expect(budget.locator('.pdm-assessment-group').nth(1).getByRole('combobox', { name: '人工类型', exact: true })).toBeVisible()
  await budget.locator('.pdm-assessment-group').nth(1).locator('tbody .el-select__wrapper').click()
  await page.getByRole('option', { name: '机械设计', exact: true }).click()
  await budget.getByLabel('明细名称').nth(1).fill('设计工时')
  await budget.getByLabel('评估工时').fill('3')
  await expect(budget.getByLabel('评估单价')).toHaveCount(1)
  await expect(budget.getByRole('button', { name: '工时单价设置' })).toHaveCount(0)
  await expect(budget.locator('.pdm-budget-assessment > footer')).toContainText('550.00')
  await page.screenshot({ path: testInfo.outputPath('project-budget-assessment.png'), fullPage: false })
  await budget.locator('.pdm-assessment-title').getByRole('button', { name: 'PRJ-REAL-001评估备注', exact: true }).click()
  const assessmentNotesDialog = page.getByRole('dialog', { name: 'PRJ-REAL-001评估备注', exact: true })
  await assessmentNotesDialog.getByLabel('新备注', { exact: true }).fill('保留未保存的评估明细')
  await assessmentNotesDialog.getByRole('button', { name: '添加备注', exact: true }).click()
  await expect(assessmentNotesDialog.locator('article')).toContainText('保留未保存的评估明细')
  await assessmentNotesDialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(budget.getByLabel('分组名称').first()).toHaveValue('标准件评估')
  await expect(budget.getByLabel('评估工时')).toHaveValue('3.00')
  await budget.getByRole('button', { name: '保存评估' }).click()
  await expect.poll(() => assessmentSaved).toBe(true)
  await budget.getByRole('tab', { name: '预算评估', exact: true }).click()
  await budget.getByRole('button', { name: '返回列表', exact: true }).click()
  await expect(assessmentList.locator('thead th')).toHaveText(['项目号', '项目名称', '主设计', '物料成本', '人工成本', '备注', '更新时间', '操作'])
  await expect(assessmentCodes).toHaveText(expectedAssessmentCodes)
  await expect(assessmentList.locator('tbody tr').first().locator('td').nth(3)).toContainText('250.00')
  await expect(assessmentList.locator('tbody tr').first().locator('td').nth(4)).toContainText('300.00')
  await expect(assessmentList.locator('tfoot td').nth(0)).toContainText('250.00')
  await expect(assessmentList.locator('tfoot td').nth(1)).toContainText('300.00')
  await expect(assessmentList.locator('tfoot td').nth(2)).toContainText('550.00')
  await page.screenshot({ path: testInfo.outputPath('project-budget-assessment-list.png'), fullPage: false })
  await budget.getByRole('tab', { name: '预算汇总', exact: true }).click()
  for (const [index, amount] of ['250.00', '300.00'].entries()) {
    const table = budget.locator('.pdm-budget__costs table').nth(index)
    const assessmentColumn = (await table.locator('thead th').allTextContents()).indexOf('评估金额')
    expect(assessmentColumn).toBeGreaterThan(0)
    await expect(table.locator('tbody tr').first().locator(':scope > th, :scope > td').nth(assessmentColumn)).toContainText(amount)
    const budgetLabel = index === 0 ? '预算金额' : '预算工时费用'
    await expect(table.locator('tbody tr').first().getByRole('spinbutton', { name: budgetLabel, exact: true })).toHaveValue('10000.00')
  }
  await page.screenshot({ path: testInfo.outputPath('project-budget-desktop.png'), fullPage: false })
  await page.setViewportSize({ width: 1024, height: 768 })
  await expect(budget.locator('.pdm-budget__cards article')).toHaveCount(5)
  await page.screenshot({ path: testInfo.outputPath('project-budget-compact.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('budget viewers append notes and inspect history without editing amounts', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const notes = [{ id: 'legacy', category: 'Standard', content: '已有备注', createdBy: 'planner', createdAt: '2026-10-01T12:00:00Z' }]
  let version = 1
  const rows = budgetCategories.filter(category => category.key !== 'RiskReserve').map(category => calculateBudgetRow({ category: category.key, budgetAmount: 1000, actualAmount: 100, remainingAmount: null, plannedHours: null, hourlyRate: null, actualHours: null, actualHourlyRate: null, remainingHours: null, note: null }, null))
  const view = () => ({ projectId, rows, notes, orders: [], canEdit: false, canAddNote: true, canViewReserve: false, rowVersion: version, updatedAt: null, updatedBy: null })
  await page.route(`**/api/projects/${projectId}/budget`, route => route.fulfill({ json: view() }))
  await page.route(`**/api/projects/${projectId}/budget/assessments`, route => route.fulfill({ json: { sheets: [{ projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', designLead: 'other', canEdit: false, canAddNote: true, rowVersion: version, groups: [], total: null, updatedAt: null, updatedBy: null, notes: notes.filter(note => note.category === 'Assessment') }], amounts: {} } }))
  await page.route(`**/api/projects/${projectId}/budget/notes`, async route => {
    const body = route.request().postDataJSON()
    expect(['Standard', 'Assessment']).toContain(body.category)
    expect(body.expectedRowVersion).toBe(version)
    notes.push({ id: `note-${++version}`, category: body.category, content: body.content.trim(), createdBy: 'engineer', createdAt: '2026-10-02T01:30:00Z' })
    await route.fulfill({ json: view() })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '预算', exact: true }).click()
  const budget = page.locator('.pdm-budget')
  await expect(budget.getByRole('button', { name: '保存预算' })).toHaveCount(0)
  await expect(budget.getByLabel('预算金额', { exact: true }).first()).toBeDisabled()
  await expect(budget.getByRole('button', { name: '标准件备注', exact: true })).toHaveText('已有备注')
  await budget.getByRole('button', { name: '标准件备注', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '标准件备注', exact: true })
  await expect(dialog).toContainText('已有备注')
  for (const content of ['第一条新备注', '最新备注']) {
    await dialog.getByLabel('新备注', { exact: true }).fill(content)
    await dialog.getByRole('button', { name: '添加备注', exact: true }).click()
    await expect(dialog.locator('.pdm-budget__note-history article').first()).toContainText(content)
  }
  await expect(dialog.locator('article')).toHaveCount(3)
  await expect(dialog).toContainText('真实工程师')
  await expect(dialog).toContainText('2026/10/2')
  await page.screenshot({ path: testInfo.outputPath('budget-note-history.png'), fullPage: false })
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(budget.getByRole('button', { name: '标准件备注', exact: true })).toHaveText('最新备注')
  await budget.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(budget.getByRole('button', { name: '标准件备注', exact: true })).toHaveText('最新备注')
  await budget.getByRole('tab', { name: '预算评估', exact: true }).click()
  const list = budget.locator('.pdm-budget-assessment__list')
  await expect(list.getByRole('columnheader', { name: '备注', exact: true })).toBeVisible()
  await list.getByRole('button', { name: 'PRJ-REAL-001评估备注', exact: true }).click()
  const assessmentDialog = page.getByRole('dialog', { name: 'PRJ-REAL-001评估备注', exact: true })
  await assessmentDialog.getByLabel('新备注', { exact: true }).fill('评估第一条')
  await assessmentDialog.getByRole('button', { name: '添加备注', exact: true }).click()
  await expect(assessmentDialog.locator('article')).toContainText('评估第一条')
  await assessmentDialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(list.getByRole('button', { name: 'PRJ-REAL-001评估备注', exact: true })).toHaveText('评估第一条')
  await expect(list).toBeVisible()
  await list.locator('tbody td').nth(1).click()
  const headingNote = budget.locator('.pdm-assessment-title').getByRole('button', { name: 'PRJ-REAL-001评估备注', exact: true })
  await expect(headingNote).toHaveText('评估第一条')
  await headingNote.click()
  await assessmentDialog.getByLabel('新备注', { exact: true }).fill('评估最新备注')
  await assessmentDialog.getByRole('button', { name: '添加备注', exact: true }).click()
  await expect(assessmentDialog.locator('article')).toHaveCount(2)
  await expect(assessmentDialog.locator('article').first()).toContainText('评估最新备注')
  await page.screenshot({ path: testInfo.outputPath('assessment-note-history.png'), fullPage: false })
  await assessmentDialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(headingNote).toHaveText('评估最新备注')
  await budget.getByRole('button', { name: '返回列表', exact: true }).click()
  await expect(list.getByRole('button', { name: 'PRJ-REAL-001评估备注', exact: true })).toHaveText('评估最新备注')
  await page.screenshot({ path: testInfo.outputPath('assessment-note-list.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('approved settlement details are read-only and planning sets the bonus percentage', async ({ page }, testInfo) => {
  let version = 1
  let lines: Array<{ content: string; unit: string | null; quantity: number | null; unitPrice: number | null; note: string | null }> = [
    { content: '电磁阀装配线项目', unit: '套', quantity: 1, unitPrice: 1620000, note: '立项审批' },
    { content: '追加委托工作', unit: '套', quantity: 2, unitPrice: 1000, note: null },
  ]
  let rate = .005
  let editing = true
  let viewing = true
  const view = () => {
    const settlement = lines.length ? lines.reduce((sum, line) => sum + (line.quantity ?? 0) * (line.unitPrice ?? 0), 0) : null
    return { projectId, rows: [], notes: [], orders: [], canEdit: false, canViewReserve: false, rowVersion: version, updatedAt: null, updatedBy: null, settlementLines: viewing ? lines : [], settlementAmount: viewing ? settlement : null, bonusRate: editing ? rate : null, bonusAmount: settlement == null ? null : settlement < 200000 ? 0 : Math.round(settlement * rate * 100) / 100, canViewSettlement: viewing, settlementFromApplication: viewing, canEditBonus: editing }
  }
  await page.route(`**/api/projects/${projectId}/budget`, route => route.fulfill({ json: view() }))
  await page.route(`**/api/projects/${projectId}/budget/assessments`, route => route.fulfill({ json: { sheets: [], amounts: {} } }))
  let settlementWrites = 0
  await page.route(`**/api/projects/${projectId}/budget/settlement`, async route => {
    settlementWrites++
    await route.fulfill({ status: 400 })
  })
  await page.route(`**/api/projects/${projectId}/budget/bonus-rate`, async route => {
    const body = route.request().postDataJSON()
    expect(body.expectedRowVersion).toBe(version++)
    expect(body.rate).toBe(.008)
    rate = body.rate
    await route.fulfill({ json: view() })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '预算', exact: true }).click()
  const budget = page.locator('.pdm-budget')
  await expect(budget.locator('.pdm-budget__cards article')).toHaveCount(6)
  await expect(budget.locator('.pdm-budget__cards article').nth(1)).toContainText('0.5%')
  await budget.getByRole('button', { name: '结算金额明细', exact: true }).click()
  const settlementDialog = page.getByRole('dialog', { name: '结算金额明细', exact: true })
  await expect(settlementDialog).toContainText('已批准的立项申请')
  await expect(settlementDialog.locator('tbody tr')).toHaveCount(2)
  await expect(settlementDialog.locator('input')).toHaveCount(0)
  await expect(settlementDialog.getByRole('button', { name: /保存|添加明细|删除/ })).toHaveCount(0)
  await expect(settlementDialog.locator('tfoot')).toContainText('1,622,000.00')
  await page.screenshot({ path: testInfo.outputPath('settlement-details.png'), fullPage: false })
  await settlementDialog.getByRole('button', { name: '关闭', exact: true }).click()
  expect(settlementWrites).toBe(0)
  await expect(settlementDialog).toBeHidden()
  await expect(budget.locator('.pdm-budget__cards article').first()).toContainText('1,622,000.00')
  await expect(budget.locator('.pdm-budget__cards article').nth(1)).toContainText('8,110.00')
  await budget.getByRole('button', { name: '项目奖金比例', exact: true }).click()
  const bonusDialog = page.getByRole('dialog', { name: '项目奖金', exact: true })
  await bonusDialog.getByLabel('奖金比例', { exact: true }).fill('1.1')
  await bonusDialog.getByLabel('奖金比例', { exact: true }).blur()
  await expect(bonusDialog.getByLabel('奖金比例', { exact: true })).toHaveValue('1.0000')
  await bonusDialog.getByLabel('奖金比例', { exact: true }).fill('0.8')
  await bonusDialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(bonusDialog).toBeHidden()
  await expect(budget.locator('.pdm-budget__cards article').nth(1)).toContainText('12,976.00')
  await page.setViewportSize({ width: 1518, height: 855 })
  await page.screenshot({ path: testInfo.outputPath('settlement-summary.png'), fullPage: false })
  for (const width of [1707, 1518, 1024]) {
    await page.setViewportSize({ width, height: 855 })
    expect(await budget.locator('.pdm-budget__cards').evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true)
    await expectAlignedBudgetCards(budget.locator('.pdm-budget__cards > article'))
  }
  await page.setViewportSize({ width: 1707, height: 855 })
  const cardHeights = () => budget.locator('.pdm-budget__cards > article').evaluateAll(cards =>
    cards.map(card => card.getBoundingClientRect().height))
  const heightsWithBonusRate = await cardHeights()
  const originalLines = lines
  lines = [{ content: '小额结算', unit: '项', quantity: 1, unitPrice: 10000, note: null }]
  await budget.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(budget.locator('.pdm-budget__cards article').nth(1)).toContainText('¥ 0.00')
  await budget.getByRole('button', { name: '项目奖金比例', exact: true }).click()
  await expect(bonusDialog).toContainText('项目奖金：¥ 0.00')
  await bonusDialog.getByRole('button', { name: '关闭', exact: true }).click()
  lines = originalLines
  editing = false
  await budget.getByRole('button', { name: '刷新', exact: true }).click()
  await budget.getByRole('button', { name: '结算金额明细', exact: true }).click()
  await expect(settlementDialog.getByRole('cell', { name: '电磁阀装配线项目', exact: true })).toBeVisible()
  await expect(settlementDialog.locator('input')).toHaveCount(0)
  await expect(settlementDialog.getByRole('button', { name: '保存', exact: true })).toHaveCount(0)
  await settlementDialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(budget.getByRole('button', { name: '项目奖金比例', exact: true })).toHaveCount(0)
  await expect(budget.locator('.pdm-budget__cards > article').nth(1)).toContainText('12,976.00')
  await expect(budget.locator('.pdm-budget__cards > article').nth(1)).not.toContainText('%')
  expect(await cardHeights()).toEqual(heightsWithBonusRate)
  await expect(page.locator('.el-overlay:visible')).toHaveCount(0)
  await page.setViewportSize({ width: 1518, height: 855 })
  await page.screenshot({ path: testInfo.outputPath('bonus-viewer.png'), fullPage: false })
  viewing = false
  await budget.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(budget.getByRole('button', { name: '结算金额明细', exact: true })).toHaveCount(0)
  await expect(budget.locator('.pdm-budget__cards article')).toHaveCount(5)
  await expect(budget.locator('.pdm-budget__cards')).not.toContainText('结算金额')
  await expect(budget.locator('.pdm-budget__cards article').first()).toContainText('12,976.00')
  await page.screenshot({ path: testInfo.outputPath('settlement-hidden.png'), fullPage: false })
})

test('assessment labor rates are configured separately from design lead estimates', async ({ page }) => {
  let rates: Record<string, number | null> = {}
  let rateVersion = 0
  const directory = () => ({ ratesProjectId: projectId, ratesRowVersion: rateVersion, canEditLaborRates: true, laborRates: rates, amounts: {}, sheets: [{ projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', designLead: 'other', canEdit: false, rowVersion: rateVersion, groups: [], total: null, updatedAt: null, updatedBy: null }] })
  await page.route(`**/api/projects/${projectId}/budget/assessments/labor-rates`, async route => {
    const body = route.request().postDataJSON()
    expect(body.expectedRowVersion).toBe(0)
    expect(body.rates.MechanicalDesign).toBe(150)
    rates = body.rates; rateVersion++
    await route.fulfill({ json: directory() })
  })
  await page.route(`**/api/projects/${projectId}/budget/assessments`, route => route.fulfill({ json: directory() }))
  await page.route(`**/api/projects/${projectId}/budget`, route => route.fulfill({ json: { projectId, rows: [], orders: [], canEdit: false, canViewReserve: false, rowVersion: rateVersion } }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '预算', exact: true }).click()
  await page.getByRole('tab', { name: '预算评估', exact: true }).click()
  await page.getByRole('button', { name: '工时单价设置' }).click()
  const dialog = page.getByRole('dialog', { name: '工时单价设置' })
  await expect(dialog.locator('tbody tr')).toHaveCount(5)
  await dialog.getByLabel('机械设计工时单价', { exact: true }).fill('150')
  await dialog.getByRole('button', { name: '保存单价' }).click()
  await expect.poll(() => rateVersion).toBe(1)
  await expect(dialog).not.toBeVisible()
  await page.getByRole('button', { name: '工时单价设置' }).click()
  await expect(dialog.getByLabel('机械设计工时单价', { exact: true })).toHaveValue('150.00')
})

const projectId = '11111111-1111-1111-1111-111111111111'

test('release approval notifications merge with the pending task over LAN HTTP including resubmission and read history', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/assets/melon-jelly-*.html?embed=login', route => route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景测试占位</title>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const uiRoot = process.env.PDM_E2E_BUILD_DIR || join(process.cwd(), 'dist')
  await page.route('http://192.168.2.8:5173/**', async route => {
    const url = new URL(route.request().url())
    if (/\/(?:melon|pirate)-jelly(?:-[^/]*)?\.html$/.test(url.pathname)) return route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景测试占位</title>' })
    if (url.pathname.startsWith('/api/') || url.pathname === '/health') return route.fallback()
    if (url.pathname === '/client-bootstrap.json') return route.fulfill({ json: { ConfigurationVersion: 'approval-resubmission-qa' } })
    return route.fulfill({ path: join(uiRoot, url.pathname === '/' ? 'index.html' : decodeURIComponent(url.pathname)) })
  })
  await page.route('**/api/browser-archives/capabilities**', route => route.fulfill({ json: { enabled: false, canArchive: false, canConfigure: false } }))
  let tasks: object[] = []
  let messages: object[] = []
  await page.route('**/api/approval-tasks/mine', route => route.fulfill({ json: tasks }))
  await page.route('**/api/notifications/mine**', route => route.fulfill({ json: messages }))
  await page.route('**/api/notifications/read-all', route => {
    messages = messages.map(message => ({ ...message, readAt: '2026-10-28T09:00:00Z' }))
    return route.fulfill({ status: 204 })
  })
  await page.goto('http://192.168.2.8:5173/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: /^我的待办/ }).click()
  await page.getByRole('group', { name: '待办显示方式' }).getByRole('button', { name: '列表', exact: true }).click()
  const task = { id: 'reused-approval-task', projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', releasePackageId: 'resubmitted-package', releasePackageNumber: 'RP-RETRY', stage: 20, packageState: 1, createdAt: '2026-10-27T08:20:00Z' }
  const notice = { id: 'round-1-notice', category: 'ReleaseApprovalPending', title: 'BOM发布已重新提交审批', content: 'RP-RETRY 待您审批', projectId, releasePackageId: task.releasePackageId, sourceKey: 'approval-round-1', createdAt: task.createdAt, readAt: null as string | null }
  tasks = [task]
  messages = [notice]
  await page.getByRole('button', { name: '刷新', exact: true }).click()
  const notices = page.getByRole('row').filter({ hasText: 'RP-RETRY' })
  await expect(notices).toHaveCount(1)
  await expect(notices.first()).toContainText('待审批')
  await expect(page.getByRole('tab', { name: /^审批任务/ })).toHaveText('审批任务（1）')
  await expect(page.locator('.pdm-message-button')).toHaveText(/消息\s*1/)
  await page.getByRole('button', { name: /^消息\s*1$/ }).click()
  const activeDrawer = page.getByRole('dialog', { name: '消息', exact: true })
  await activeDrawer.getByRole('tab', { name: /^审批任务/ }).click()
  await expect(activeDrawer.getByRole('row').filter({ hasText: 'RP-RETRY' })).toHaveCount(1)
  await expect(activeDrawer.getByRole('tab', { name: /^审批任务/ })).toHaveText('审批任务（1）')
  await page.screenshot({ path: join(tmpdir(), 'pdm-approval-merged-drawer.png'), fullPage: false })
  await activeDrawer.getByLabel('关闭').click()
  await expect(activeDrawer).not.toBeVisible()
  const revised = { ...notice, id: 'drawing-resubmitted-notice', category: 'ReleaseDrawingResubmitted',
    title: '退回图纸已重新存档，待复审', content: 'RP-RETRY · 护板1.SLDDRW · V2',
    sourceKey: 'release-drawing-resubmitted:77c24ca38df741e9a1763f879a001541:package:round:reusedapprovaltask:version',
    createdAt: '2026-10-27T08:20:30Z' }
  messages = [notice, revised]
  await page.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(notices).toHaveCount(1)
  await expect(notices).toContainText(revised.title)
  await expect(notices).toContainText('护板1.SLDDRW · V2')
  await expect(notices.getByRole('button', { name: '查看图纸', exact: true })).toBeVisible()
  tasks = []
  messages = [{ ...notice, readAt: '2026-10-27T08:21:00Z' }]
  await page.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(page.getByRole('tab', { name: /^审批任务/ })).toContainText('（0）')
  tasks = [task]
  messages.push({ ...notice, id: 'round-2-notice', sourceKey: 'approval-round-2', createdAt: '2026-10-27T08:22:00Z' })
  await page.evaluate(() => window.dispatchEvent(new Event('focus')))
  await expect(notices).toHaveCount(1)
  await expect(notices.first()).toContainText('待审批')
  await expect(page.getByRole('tab', { name: /^审批任务/ })).toContainText('（1）')
  messages.push({ ...notice, id: 'system-notice', category: 'project-plan', title: '计划提醒', content: '请核对项目计划', sourceKey: 'project-plan-reminder' })
  await page.evaluate(() => window.dispatchEvent(new Event('focus')))
  await expect(page.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（2）')
  await expect(page.getByRole('tab', { name: /^系统消息/ })).toHaveText('系统消息（1）')
  await page.getByRole('button', { name: '全部已读', exact: true }).click()
  await expect(page.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（1）')
  await expect(page.getByRole('tab', { name: /^审批任务/ })).toHaveText('审批任务（1）')
  await expect(page.getByRole('tab', { name: /^系统消息/ })).toHaveText('系统消息（0）')
  tasks = []
  await page.getByRole('button', { name: '刷新', exact: true }).click()
  await expect(page.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（0）')
  await expect(page.getByRole('tab', { name: /^审批任务/ })).toHaveText('审批任务（0）')
  await expect(notices).toHaveCount(0)
  await page.getByRole('checkbox', { name: '显示已读记录' }).check()
  await expect(notices).toHaveCount(2)
  await expect(notices.filter({ hasText: '已读' })).toHaveCount(2)
  await page.screenshot({ path: join(tmpdir(), 'pdm-task-counts-zero-page.png'), fullPage: false })
  await page.getByRole('button', { name: /^消息\s*0$/ }).click()
  const drawer = page.getByRole('dialog', { name: '消息', exact: true })
  await expect(drawer.getByRole('tab', { name: /^全部待办/ })).toHaveText('全部待办（0）')
  await expect(drawer.getByRole('tab', { name: /^审批任务/ })).toHaveText('审批任务（0）')
  await expect(drawer.getByRole('tab', { name: /^系统消息/ })).toHaveText('系统消息（0）')
  await drawer.getByRole('tab', { name: /^系统消息/ }).click()
  await drawer.getByLabel('显示已读记录').check()
  await expect(drawer.getByRole('row').filter({ hasText: '计划提醒' })).toContainText('已读')
  await page.screenshot({ path: join(tmpdir(), 'pdm-task-counts-zero-drawer.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'pdm-approval-resubmission-unread.png'), fullPage: false })
  expectNoRuntimeErrors(errors)
})

test('project switcher supports inline search while its magnifier keeps the project drawer', async ({ page }, testInfo) => {
  test.setTimeout(60_000)
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror',error=>errors.push(error.message))
  const base = {owner:'admin',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,quantity:1,serialNumbers:[],designers:[],collaborativeProjectManagers:[],primaryProjectManager:'admin',organizationId:'org-ks',canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit']}
  const first={...base,id:projectId,code:'P700014',name:'装配源项目',projectTypeCode:'P'}
  const second={...base,id:'22222222-2222-2222-2222-222222222222',code:'P700015',name:'检测目标设备',projectTypeCode:'P',customerName:'索引客户',deviceModel:'QA-INDEX',serialNumbers:['80000015']}
  const legacy={...base,id:'33333333-3333-3333-3333-333333333333',code:'QA-001',name:'历史项目'}
  await page.route('**/api/customers', route => route.fulfill({ json: [
    { id: 'indexed-customer', code: 'C001', name: '索引客户', isActive: true },
    { id: 'unused-customer', code: 'C002', name: '暂无项目的客户', isActive: true },
  ] }))
  await page.route('**/api/project-numbering/options', route => route.fulfill({ json: {
    organizations: organizationDirectory.organizations, equipmentTypes: [],
    projectTypes: [{ code: 'P', name: '标准项目' }, { code: 'R', name: '研发项目' }, { code: 'S', name: '售后项目' }, { code: 'W', name: '外发项目' }],
  } }))
  await page.route('**/api/projects**',async route=>{
    const url=new URL(route.request().url())
    if(url.pathname==='/api/projects')return route.fulfill({json:[first,second,legacy]})
    if(url.pathname===`/api/projects/${first.id}`)return route.fulfill({json:first})
    if(url.pathname===`/api/projects/${second.id}`)return route.fulfill({json:second})
    if(url.pathname===`/api/projects/${legacy.id}`)return route.fulfill({json:legacy})
    if(url.pathname.startsWith(`/api/projects/${second.id}/`))return route.fallback({url:url.toString().replace(second.id,first.id)})
    return route.fallback()
  })
  await page.setViewportSize({width:1959,height:1080})
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('admin')
  await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click()
  await enterProject(page)
  const input=page.getByRole('textbox',{name:'快速搜索项目'})
  await expect(input).toBeVisible()
  if ((await input.getAttribute('placeholder'))?.startsWith(legacy.code)) {
    await input.fill(first.code)
    await page.locator('.pdm-project-quick-search').getByRole('option').filter({hasText:first.code}).click()
    await expect(input).toHaveAttribute('placeholder',`${first.code} · ${first.name}`)
  }
  const original=(await input.getAttribute('placeholder'))!.startsWith(first.code)?first:second
  const destination=original.id===first.id?second:first
  await input.click()
  await expect(page.getByRole('dialog',{name:'浏览项目',exact:true})).toHaveCount(0)
  await input.fill(destination.name)
  const suggestion=page.locator('.pdm-project-quick-search').getByRole('option').filter({hasText:destination.code})
  await expect(suggestion).toBeVisible()
  await expect(input).toHaveAttribute('placeholder',`${original.code} · ${original.name}`)
  await page.screenshot({path:join(tmpdir(),'pdm-project-quick-search.png'),animations:'disabled'})
  await suggestion.click()
  await expect(input).toHaveAttribute('placeholder',`${destination.code} · ${destination.name}`)
  await expect(input).toBeEnabled()
  await expect(page.getByRole('dialog',{name:'浏览项目',exact:true})).toHaveCount(0)
  await input.fill(original.code.toLowerCase())
  await expect(page.locator('.pdm-project-quick-search').getByRole('option').filter({hasText:original.code})).toBeVisible()
  await input.press('Enter')
  await expect(input).toHaveAttribute('placeholder',`${original.code} · ${original.name}`)
  await expect(input).toBeEnabled()
  await input.fill('没有匹配的项目')
  await input.press('Escape')
  await expect(input).toHaveValue('')
  await expect(input).toHaveAttribute('placeholder',`${original.code} · ${original.name}`)
  await page.getByRole('button',{name:'浏览项目',exact:true}).click()
  const drawer=page.getByRole('dialog',{name:'浏览项目',exact:true})
  await expect(drawer).toBeVisible()
  expect((await drawer.boundingBox())!.x).toBeGreaterThan(900)
  await drawer.getByRole('combobox', { name: '项目分类筛选' }).press('ArrowDown')
  await expect(page.getByRole('option', { name: '研发项目 R', exact: true })).toBeVisible()
  await expect(page.getByRole('option', { name: '售后项目 S', exact: true })).toBeVisible()
  await expect(page.getByRole('option', { name: '外发项目 W', exact: true })).toBeVisible()
  await expect(page.getByRole('option', { name: 'Q 类项目', exact: true })).toHaveCount(0)
  await drawer.getByRole('heading', { name: '浏览项目', exact: true }).click()
  const customerFilter = drawer.getByLabel('客户筛选', { exact: true })
  await customerFilter.selectOption({ label: '暂无项目的客户' })
  await expect(drawer.getByText('没有符合搜索条件的项目。')).toBeVisible()
  await customerFilter.selectOption('')
  const divisionFilter = drawer.getByLabel('事业部筛选', { exact: true })
  await expect(divisionFilter.locator('option')).toHaveText(['全部事业部', '昆山其他部门', '昆山自动化事业部'])
  await divisionFilter.selectOption({ label: '昆山其他部门' })
  await expect(drawer.getByText('没有符合搜索条件的项目。')).toBeVisible()
  await drawer.screenshot({ path: testInfo.outputPath('project-browser-filters.png'), animations: 'disabled' })
  await divisionFilter.selectOption('')
  await drawer.getByRole('searchbox',{name:'搜索项目',exact:true}).fill(destination.code)
  await drawer.getByRole('option',{name:`选择浏览项目 ${destination.code}`,exact:true}).click()
  await expect(drawer).toHaveCount(0)
  await expect(input).toHaveAttribute('placeholder',`${destination.code} · ${destination.name}`)
  await expect(input).toBeEnabled()
  for(const width of [1959,1000]){
    await page.setViewportSize({width,height:1080})
    const field=await input.boundingBox(),icon=await page.getByRole('button',{name:'浏览项目',exact:true}).boundingBox()
    expect(field!.width).toBeGreaterThan(40)
    expect(field!.x+field!.width).toBeLessThanOrEqual(icon!.x)
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('document tree uses 50px two-line rows and highlights only stale drawing versions', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const common = { projectId, folderId: 'folder-main-mechanical', storedVersionCount: 4, drawingVersionNumber: 4, publishedVersion: 'A', checkedOutBy: null }
  const documents = [
    { ...common, id: 'doc-root', drawingNumber: '700022.00', name: '四立柱机构', fileName: '700022.00.SLDASM', kind: 0, revision: { display: 'A' } },
    { ...common, id: 'doc-part', drawingNumber: '700022.00-01', name: '顶板-30', fileName: '700022.00-01.SLDPRT', kind: 1, revision: { display: 'A-W1' } },
    { ...common, id: 'doc-drawing', drawingNumber: '700022.00-01', name: '顶板工程图', fileName: '700022.00-01.SLDDRW', kind: 2, revision: { display: 'A-W1' } },
    ...Array.from({length:5},(_,index)=>({...common,id:`sub-${index}`,drawingNumber:`SUB-0${index+1}`,name:`第${index+1}层装配`,fileName:`SUB-0${index+1}.SLDASM`,kind:0,revision:{display:'A'}})),
    {...common,id:'deep-part',drawingNumber:'DEEP-PRT-001',name:'深层名称显示优化样本',fileName:'DEEP-PRT-001.SLDPRT',kind:1,revision:{display:'A'}},
  ]
  let deepBranch: Record<string,unknown> = {nodeId:'deep-part',documentId:'deep-part',instancePath:'root/deep/part',fileName:'DEEP-PRT-001.SLDPRT',kind:1,quantity:1,revision:{display:'A'},children:[]}
  for(let index=4;index>=0;index--)deepBranch={nodeId:`sub-${index}`,documentId:`sub-${index}`,instancePath:`root/deep/${index}`,fileName:`SUB-0${index+1}.SLDASM`,kind:0,quantity:1,revision:{display:'A'},children:[deepBranch]}
  await page.route('**/api/projects/*/documents', route => route.fulfill({ json: documents }))
  await page.route('**/api/projects/*/folder-documents', route => route.fulfill({ json: documents }))
  await page.route('**/api/projects/*/reference-tree', route => route.fulfill({ json: { nodeId: 'root', documentId: 'doc-root', instancePath: 'root', fileName: documents[0].fileName, kind: 0, quantity: 1, revision: { display: 'A' }, children: [
    { nodeId: 'stale-part', documentId: 'doc-part', instancePath: 'root/part', fileName: documents[1].fileName, kind: 1, quantity: 1, revision: { display: 'A' }, children: [] },
    deepBranch,
  ] } }))
  await page.route('**/api/projects/*/drawing-review-candidates', route => route.fulfill({ json: [{ candidateId: 'approved-part', modelDocumentId: 'doc-part', drawingDocumentId: 'doc-drawing', drawingNumber: '700022.00-01', bomKinds: ['NonStandard'], state: 'ApprovedCurrent', selectable: false }] }))
  await page.route('**/api/projects/*/drawing-reviews', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', {name:'账号'}).fill('admin')
  await login.getByRole('textbox', {name:'密码'}).fill('correct-password')
  await login.getByRole('button', {name:'登录',exact:true}).click()
  await enterProject(page)
  await page.getByRole('navigation', {name:'项目功能'}).getByRole('button', {name:'图档',exact:true}).click()
  const tree = page.getByLabel('项目设计树')
  const stale = tree.locator('.pdm-tree-row.has-version-warning').filter({hasText:'顶板-30'})
  await expect(stale).toHaveCSS('height','50px')
  await expect(stale.locator('.pdm-tree-row__states')).toHaveText('已批准')
  await expect(stale.locator('.pdm-tree-drawing-version')).toHaveText('V4')
  await expect(stale.locator('.pdm-tree-published-version')).toHaveText('A')
  await expect(stale.locator('.pdm-tree-drawing-version')).toHaveCSS('font-weight','700')
  await expect(stale).not.toContainText('引用版本较旧')
  await expect(stale.locator('.pdm-tree-drawing-version')).toHaveAttribute('title',/引用版本较旧/)
  for(let index=0;index<5;index++)await tree.locator('.pdm-tree-row').filter({has:page.getByText(`SUB-0${index+1}`,{exact:true})}).locator('.pdm-tree-row__toggle').click()
  const deepRow=tree.locator('.pdm-tree-row').filter({has:page.getByText('DEEP-PRT-001',{exact:true})})
  await expect(deepRow).toBeVisible()
  await expect(deepRow).toHaveCSS('padding-left','53px')
  await expect(tree.locator('.pdm-tree-row').filter({has:page.getByText('SUB-05',{exact:true})}).locator('.pdm-tree-row__label strong')).toHaveCSS('font-weight','700')
  await expect(deepRow.locator('.pdm-tree-row__label strong')).toHaveCSS('font-weight','500')
  await expect(deepRow.locator('.pdm-tree-row__content')).toHaveCSS('gap','2px')
  await expect(deepRow.locator('.pdm-tree-row__label')).toHaveAttribute('title',/深层名称显示优化样本/)
  const guide=await deepRow.evaluate(element=>{const style=getComputedStyle(element.parentElement!,'::before');return{content:style.content,width:style.borderLeftWidth}})
  expect(guide.content).not.toBe('none')
  expect(guide.width).toBe('1px')
  for (const width of [1959,1000]) {
    await page.setViewportSize({width,height:1080})
    expect((await tree.boundingBox())!.width).toBe(width === 1959 ? 250 : 190)
    expect(await tree.locator('.pdm-tree-row').evaluateAll(rows=>rows.every(row=>row.getBoundingClientRect().height===50))).toBe(true)
    const versionBounds=await tree.locator('.pdm-tree-row').evaluateAll(rows=>rows.map(row=>{const versions=row.querySelector('.pdm-tree-row__versions')!;const rect=versions.getBoundingClientRect();return{text:versions.textContent?.replace(/\s/g,''),width:rect.width,inside:rect.right<=row.getBoundingClientRect().right}}))
    expect(versionBounds.every(item=>item.text==='V4A' && item.width>20 && item.inside),JSON.stringify(versionBounds)).toBe(true)
    const layout = await stale.evaluate(element => {
      const rect = (selector:string) => element.querySelector(selector)!.getBoundingClientRect().toJSON()
      const version = element.querySelector('.pdm-tree-drawing-version')!
      return {row:element.getBoundingClientRect().toJSON(),number:rect('.pdm-tree-row__label strong'),name:rect('.pdm-tree-row__label small'),state:rect('.pdm-tree-row__states'),versions:rect('.pdm-tree-row__versions'),orange:getComputedStyle(element).getPropertyValue('--pdm-orange').trim(),color:getComputedStyle(version).color,publishedColor:getComputedStyle(element.querySelector('.pdm-tree-published-version')!).color}
    })
    expect(layout.row.height).toBe(50)
    expect(Math.abs(layout.number.top-layout.state.top)).toBeLessThanOrEqual(1)
    expect(Math.abs(layout.name.top-layout.versions.top)).toBeLessThanOrEqual(1)
    expect(layout.name.bottom).toBeLessThanOrEqual(layout.row.bottom)
    expect(layout.versions.right).toBeLessThanOrEqual(layout.row.right)
    expect(layout.color).not.toBe(layout.publishedColor)
    await expect(stale.locator('.pdm-tree-drawing-version')).toHaveCSS('color',await stale.evaluate(element=>{const probe=document.createElement('span');probe.style.color='var(--pdm-orange)';element.append(probe);const color=getComputedStyle(probe).color;probe.remove();return color}))
    if(width===1959)await tree.locator('.pdm-tree > .pdm-tree-item').screenshot({path:join(tmpdir(),'pdm-tree-hierarchy-guides.png'),animations:'disabled'})
  }
  await tree.getByRole('tab',{name:/^2D/}).click()
  await expect(tree.locator('.pdm-drawing-list .pdm-tree-row')).toHaveCSS('height','50px')
  await expect(tree.locator('.pdm-drawing-list .pdm-tree-drawing-version')).toHaveText('V4')
  await expect(tree.locator('.pdm-drawing-list .pdm-tree-published-version')).toHaveText('A')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('drawing V versions and published letters remain separate over LAN HTTP', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/projects/*/risk-overview', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1600, height: 1000 })
  const errors: string[] = []
  const failedRequests: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('response', response => { if (response.status() >= 400 && new URL(response.url()).pathname.startsWith('/api/')) failedRequests.push(new URL(response.url()).pathname) })
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/api/browser-archives/capabilities**', route => route.fulfill({ json: { enabled: false, canArchive: false, canConfigure: false } }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  let number = 3
  const documents = () => [
    { id: 'doc-root', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '双版本总装', fileName: 'REAL-ASM-001.SLDASM', kind: 0, revision: { display: number === 3 ? 'A' : 'A-W1' }, drawingVersionNumber: number, drawingVersion: `V${number}`, publishedVersion: 'A', storedVersionCount: number + 1 },
    { id: 'doc-drawing', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '双版本工程图', fileName: 'REAL-ASM-001.SLDDRW', kind: 2, revision: { display: 'A-W1' }, drawingVersionNumber: 4, drawingVersion: 'V4', publishedVersion: 'A', storedVersionCount: 5 },
  ]
  await page.route('**/api/projects/*/documents', route => route.fulfill({ json: documents() }))
  await page.route('**/api/projects/*/folder-documents', route => route.fulfill({ json: documents() }))
  await page.route('**/api/projects/*/reference-tree', route => route.fulfill({ json: { nodeId: 'root', documentId: 'doc-root', instancePath: 'root', fileName: 'REAL-ASM-001.SLDASM', displayName: '双版本总装', kind: 0, quantity: 1, children: [] } }))
  await page.route('**/api/projects/*/boms/Standard**', route => route.fulfill({ json: [{ id: 'bom-version-qa', projectId, kind: 'Standard', sequence: 1, drawingNumber: 'REAL-ASM-001', name: '双版本总装', quantity: 1, unit: '个', revision: 'A-W1', displayRevision: 'A', isComplete: true, sourceDocumentId: 'doc-root' }] }))
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '图档', exact: true }).click()
  const tree = page.getByLabel('项目设计树')
  await expect(tree.locator('.pdm-tree-drawing-version').first()).toHaveText('V3')
  await expect(tree.locator('.pdm-tree-published-version').first()).toHaveText('A')
  number = 4
  await tree.getByRole('button', { name: '刷新设计树', exact: true }).click()
  await expect(tree.locator('.pdm-tree-drawing-version').first()).toHaveText('V4')
  await expect(tree.locator('.pdm-tree-published-version').first()).toHaveText('A')
  const query = tree.getByRole('searchbox', { name: '搜索图号或名称' })
  const modelRow = tree.getByRole('treeitem', { name: /装配体 REAL-ASM-001 双版本总装/ })
  await query.fill('没有匹配的料号')
  await expect(modelRow).toBeVisible()
  await tree.getByRole('button', { name: '搜索', exact: true }).click()
  await expect(modelRow).toHaveCount(0)
  await query.fill('')
  await expect(modelRow).toHaveCount(0)
  await query.press('Enter')
  await expect(modelRow).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-business-versions-desktop.png') })
  await page.getByRole('tab', { name: /^2D/ }).click()
  await expect(tree.locator('.pdm-drawing-list .pdm-tree-drawing-version')).toHaveText('V4')
  await expect(tree.locator('.pdm-drawing-list .pdm-tree-published-version')).toHaveText('A')
  await page.setViewportSize({ width: 780, height: 900 })
  await page.screenshot({ path: join(tmpdir(), 'pdm-business-versions-narrow.png') })
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^标准件/ }).click()
  await expect(page.locator('.pdm-bom-table thead')).toContainText('发布版本')
  await expect(page.locator('.pdm-bom-table tbody')).toContainText('双版本总装')
  await expect(page.locator('.pdm-bom-table tbody')).not.toContainText('A-W1')
  await expect(page.locator('.pdm-bom-table tbody')).not.toContainText('B-D')
  await page.screenshot({ path: join(tmpdir(), 'pdm-business-versions-bom.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  expect(failedRequests).toEqual([])
})
test('project list creates sorted child projects below read-only parent details', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const parent = {
    id: projectId, rootProjectId: projectId, code: 'P700101', name: '批量子项目验收',
    deviceModel: 'AK-2-C00465-001-00', projectTypeCode: 'P', owner: 'admin',
    equipmentTypeCode: 2, bomItemCategoryCode: '0301', customerCode: 'C00465',
    customerName: '中山比亚迪电子有限公司', projectAlias: '验收主项目', signedDate: '2026-11-21',
    vaultLocation: 'D:/PDM/Vault', releaseLocation: 'D:/PDM/Release', isActive: true,
    quantity: 3, serialNumbers: [], organizationId: 'org-ks', designers: [], collaborativeProjectManagers: [],
    canReadContent: true, effectiveProjectPermissions: ['project.view', 'project.child.create', 'project.content.write'],
  }
  const projects = [parent]
  const availableCodes = ['P700101-1', 'P700101-3', 'P700101-4']
  type ChildRow = { name: string; projectAlias: string; quantity: number }
  const requests: ChildRow[][] = []
  await page.route(/\/api\/projects(?:\?.*)?$/, route => route.fulfill({ json: projects }))
  await page.route(new RegExp(`/api/projects/${projectId}(?:\\?.*)?$`), route => route.fulfill({ json: parent }))
  await page.route(`**/api/projects/${projectId}/children/numbering/preview?*`, route => {
    expect(route.request().method()).toBe('GET')
    const count = Number(new URL(route.request().url()).searchParams.get('childCount'))
    return route.fulfill({ json: { projectCode: parent.code, childCodes: availableCodes.slice(0, count) } })
  })
  await page.route(new RegExp(`/api/projects/${projectId}/children(?:\\?.*)?$`), route => {
    expect(route.request().method()).toBe('POST')
    const { items } = route.request().postDataJSON() as { items: ChildRow[] }
    requests.push(items)
    const children = items.map((item, index) => ({
      ...parent, ...item, id: `batch-child-${index + 1}`, parentProjectId: parent.id,
      childSequence: Number(availableCodes[index].split('-').at(-1)), code: availableCodes[index],
    }))
    projects.push(...children)
    return route.fulfill({ status: 201, json: children })
  })
  await page.setViewportSize({ width: 1703, height: 963 })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号', exact: true }).fill('admin')
  await login.getByLabel('密码', { exact: true }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar__nav').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  const list = page.getByRole('region', { name: '项目列表', exact: true })
  await list.getByRole('button', { name: '为P700101创建子项目', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: /创建0302设备子项目/ })
  const form = dialog.getByRole('form', { name: '创建PLM子项目' })
  const protectedFields = {
    organizationId: '昆山阿普顿自动化系统有限公司（7 / AK）',
    projectTypeCode: 'P · 标准项目',
    bomItemCategoryCode: '0301 · 产线',
    equipmentTypeCode: '2 · 类型02',
    customerId: '中山比亚迪电子有限公司（C00465）',
    projectName: '批量子项目验收',
    projectAlias: '验收主项目',
    signedDate: '2026-11-21',
    quantity: '3',
  }
  for (const [name, value] of Object.entries(protectedFields)) {
    const field = form.locator(`input[name="${name}"]`)
    await expect(field).toHaveValue(value)
    await expect(field).not.toBeEditable()
  }
  const table = dialog.getByRole('table', { name: '待创建子项目' })
  const submit = dialog.getByRole('button', { name: '创建子项目', exact: true })
  await expect(table.getByRole('columnheader')).toHaveText(['子项目号', '子项目名称', '子项目别名', '数量', '操作'])
  await expect(table.getByRole('button', { name: '删除第 1 行', exact: true })).toBeDisabled()
  const firstCode = table.getByRole('cell', { name: 'P700101-1', exact: true })
  await expect(firstCode).toBeVisible()
  await expect(firstCode.locator('input')).toHaveCount(0)
  await table.getByLabel('第 1 行子项目名称').fill('装配设备')
  await table.getByLabel('第 1 行子项目别名').fill('主机')
  await expect(table.getByLabel('第 1 行数量')).toHaveValue('1')
  await dialog.getByRole('button', { name: '新增行', exact: true }).click()
  await expect(table.getByLabel('第 2 行子项目名称')).toBeFocused()
  await submit.click()
  await expect(page.getByText('请填写第 2 行的子项目名称', { exact: true })).toBeVisible()
  expect(requests).toHaveLength(0)
  await dialog.getByRole('button', { name: '关闭提醒', exact: true }).click()
  await table.getByLabel('第 2 行子项目名称').fill('检测设备')
  await table.getByLabel('第 2 行数量').press('ArrowUp')
  await expect(table.getByLabel('第 2 行数量')).toHaveValue('2')
  await dialog.getByRole('button', { name: '新增行', exact: true }).click()
  await expect(table.getByRole('cell', { name: 'P700101-4', exact: true })).toBeVisible()
  await table.getByRole('button', { name: '删除第 3 行', exact: true }).click()
  await expect(table.locator('tbody tr')).toHaveCount(2)
  await expect(table.getByRole('cell', { name: 'P700101-3', exact: true })).toBeVisible()
  await expect(table.getByRole('button', { name: '上移第 1 行', exact: true })).toBeDisabled()
  await expect(table.getByRole('button', { name: '下移第 2 行', exact: true })).toBeDisabled()
  await table.getByRole('button', { name: '下移第 1 行', exact: true }).click()
  const firstRow = table.locator('tbody tr').nth(0)
  const secondRow = table.locator('tbody tr').nth(1)
  await expect(firstRow).toContainText('P700101-1')
  await expect(firstRow.getByLabel('第 1 行子项目名称')).toHaveValue('检测设备')
  await expect(firstRow.getByLabel('第 1 行数量')).toHaveValue('2')
  await expect(secondRow).toContainText('P700101-3')
  await expect(secondRow.getByLabel('第 2 行子项目别名')).toHaveValue('主机')
  const quantity = table.getByLabel('第 2 行数量')
  const remove = table.getByRole('button', { name: '删除第 2 行', exact: true })
  const quantityBounds = (await quantity.boundingBox())!
  const removeBounds = (await remove.boundingBox())!
  expect(quantityBounds.x + quantityBounds.width).toBeLessThanOrEqual(removeBounds.x)
  expect(Math.abs(quantityBounds.y + quantityBounds.height / 2 - removeBounds.y - removeBounds.height / 2)).toBeLessThan(2)
  await expect(page.getByText('请填写第 2 行的子项目名称', { exact: true })).toBeHidden()
  await dialog.screenshot({ path: testInfo.outputPath('child-projects-desktop.png') })
  await page.setViewportSize({ width: 540, height: 900 })
  await expect(table.getByLabel('第 2 行数量')).toBeInViewport()
  expect(await table.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await dialog.screenshot({ path: testInfo.outputPath('child-projects-narrow.png') })
  await submit.click()
  await expect(dialog).toBeHidden()
  await expect(list.getByRole('button', { name: '进入项目 P700101-3', exact: true })).toBeVisible()
  expect(requests).toEqual([[
    { name: '检测设备', projectAlias: '', quantity: 2 },
    { name: '装配设备', projectAlias: '主机', quantity: 1 },
  ]])
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(errors).toEqual([])
})

test('main and child projects are created together from one drawer', async ({ page }, testInfo) => {
  const createdProjects: unknown[] = []
  const submissions: unknown[] = []
  const organization = organizationDirectory.organizations[0]
  await page.route('**/api/project-numbering/options', route => route.fulfill({ json: {
    organizations: [organization],
    projectTypes: [{ code: 'P', name: '标准项目' }, { code: 'R', name: '研发项目' }],
    equipmentTypes: [{ code: 2, name: '类型02' }],
  } }))
  await page.route('**/api/projects/numbering/preview?*', route => {
    expect(route.request().method()).toBe('GET')
    const parameters = new URL(route.request().url()).searchParams
    expect(parameters.get('organizationId')).toBe(organization.id)
    const projectType = parameters.get('projectTypeCode')
    expect(['P', 'R']).toContain(projectType)
    const projectCode = `${projectType}700191`
    const count = Number(parameters.get('childCount'))
    return route.fulfill({ json: { projectCode, childCodes: [`${projectCode}-1`, `${projectCode}-2`].slice(0, count) } })
  })
  await page.route(/\/api\/projects(?:\?.*)?$/, route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: createdProjects })
    const request = route.request().postDataJSON()
    submissions.push(request)
    const root = { ...request, id: projectId, code: 'P700191', rootProjectId: projectId, owner: 'admin',
      deviceModel: 'AK-2-C00465-001-00', vaultLocation: 'D:/PDM/Vault', releaseLocation: 'D:/PDM/Release',
      serialNumbers: [], isActive: true, canReadContent: true, effectiveProjectPermissions: ['project.child.create'] }
    createdProjects.push(root, ...request.children.map((item: object, index: number) => ({
      ...root, ...item, id: `combined-child-${index + 1}`, parentProjectId: projectId,
      childSequence: index + 1, code: `P700191-${index + 1}`,
    })))
    return route.fulfill({ status: 201, json: root })
  })
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: createdProjects[0] }))
  await page.setViewportSize({ width: 1703, height: 963 })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号', exact: true }).fill('admin')
  await login.getByLabel('密码', { exact: true }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar__nav').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('button', { name: '创建主项目', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: '创建主项目', exact: true })
  const form = drawer.getByRole('form', { name: '创建PLM项目' })
  await expect(form.getByText('子项目（选填）', { exact: true })).toBeVisible()
  await expect(form.getByText(/0301产线通常包含|客户编码由U9C/)).toHaveCount(0)
  await form.locator('input[name="projectName"]').fill('装配产线')
  await form.getByRole('button', { name: '新增行', exact: true }).click()
  await form.getByLabel('第 1 行子项目名称').fill('装配设备')
  await form.getByLabel('第 1 行子项目别名').fill('装配')
  await form.getByRole('button', { name: '新增行', exact: true }).click()
  await form.getByLabel('第 2 行子项目名称').fill('检测设备')
  await form.getByLabel('第 2 行数量').press('ArrowUp')
  await expect(form.getByRole('columnheader')).toHaveText(['子项目号', '子项目名称', '子项目别名', '数量', '操作'])
  const table = form.getByRole('table', { name: '待创建子项目' })
  await expect(table.getByRole('cell', { name: 'P700191-1', exact: true })).toBeVisible()
  await expect(table.getByRole('cell', { name: 'P700191-2', exact: true })).toBeVisible()
  await form.locator('select[name="projectTypeCode"]').selectOption('R')
  await expect(table.getByRole('cell', { name: 'R700191-2', exact: true })).toBeVisible()
  await form.locator('select[name="projectTypeCode"]').selectOption('P')
  await expect(table.getByRole('cell', { name: 'P700191-2', exact: true })).toBeVisible()
  await table.getByRole('button', { name: '上移第 2 行', exact: true }).click()
  const firstRow = table.locator('tbody tr').nth(0)
  await expect(firstRow).toContainText('P700191-1')
  await expect(firstRow.getByLabel('第 1 行子项目名称')).toHaveValue('检测设备')
  expect((await drawer.locator('.el-dialog').boundingBox())!.width).toBeCloseTo(800, 0)
  const quantityWidth = (await firstRow.getByLabel('第 1 行数量').boundingBox())!.width
  expect((await firstRow.getByLabel('第 1 行子项目名称').boundingBox())!.width).toBeGreaterThan(quantityWidth)
  expect((await firstRow.getByLabel('第 1 行子项目别名').boundingBox())!.width).toBeGreaterThan(quantityWidth)
  await drawer.screenshot({ path: testInfo.outputPath('main-with-children-desktop.png') })
  await page.setViewportSize({ width: 540, height: 900 })
  expect(await table.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await drawer.screenshot({ path: testInfo.outputPath('main-with-children-narrow.png') })
  await drawer.getByRole('button', { name: '创建并取号', exact: true }).click()
  await expect(drawer).toBeHidden()
  expect(submissions).toEqual([expect.objectContaining({ name: '装配产线', children: [
    { name: '检测设备', projectAlias: '', quantity: 2 },
    { name: '装配设备', projectAlias: '装配', quantity: 1 },
  ] })])
  await expect(page.getByRole('button', { name: '进入项目 P700191-2', exact: true })).toBeVisible()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

const projectDetailsEditTest = 'project details are edited only in initiation while information displays the saved details'

test(projectDetailsEditTest, async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1707, height: 974 })
  const organization = organizationDirectory.organizations[0]
  const editable = {
    id: projectId, rootProjectId: projectId, code: 'P700104', name: '可编辑项目', projectAlias: '原别名',
    organizationId: organization.id, projectTypeCode: 'P', bomItemCategoryCode: '0301', equipmentTypeCode: 2,
    customerCode: 'C00465', customerName: '中山比亚迪电子有限公司', deviceModel: 'AK-2-C00465-001-00',
    owner: 'admin', vaultLocation: 'D:/PDM/Vault', releaseLocation: 'D:/PDM/Release', isActive: true,
    signedDate: '2026-11-21', quantity: 2, serialNumbers: ['70000001'], designers: [], collaborativeProjectManagers: [],
    canReadContent: true, permissionSchemaVersion: 2, canAssignExecutionUnit: true,
    effectiveProjectPermissions: ['project.view', 'project.edit', 'project.content.write', 'project.tab.overview.view', 'project.tab.information.view'],
  }
  const deniedId = '22222222-2222-2222-2222-222222222222'
  const denied = { ...editable, id: deniedId, rootProjectId: deniedId, code: 'P700105', name: '限定查看项目', effectiveProjectPermissions: ['project.view', 'project.child.create', 'project.content.write'] }
  const requests: unknown[] = []
  await page.route('**/api/project-numbering/options', route => route.fulfill({ json: {
    organizations: [organization], projectTypes: [{ code: 'P', name: '标准项目' }], equipmentTypes: [{ code: 2, name: '类型02' }],
  } }))
  await page.route('**/api/projects', route => route.fulfill({ json: [editable, denied] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: editable }))
  await page.route(`**/api/projects/${deniedId}`, route => route.fulfill({ json: denied }))
  await page.route(`**/api/projects/${projectId}/nameplate**`, route => route.fulfill({ json: [] }))
  await page.route(`**/api/projects/${projectId}/contact-information`, route => route.fulfill({ json: { entries: [], canEdit: false } }))
  await page.route(`**/api/projects/${projectId}/details`, route => {
    expect(route.request().method()).toBe('PUT')
    const input = route.request().postDataJSON()
    requests.push(input)
    Object.assign(editable, input)
    return route.fulfill({ json: editable })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号', exact: true }).fill('admin')
  await login.getByLabel('密码', { exact: true }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar__nav').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  const list = page.getByRole('region', { name: '项目列表', exact: true })
  const deniedActions = list.getByRole('button', { name: '操作项目P700105', exact: true })
  const createChildAction = page.getByRole('menuitem', { name: '创建子项目', exact: true })
  await deniedActions.click()
  await expect(createChildAction).toBeVisible()
  await expect(page.getByRole('menuitem', { name: '编辑', exact: true })).toHaveCount(0)
  await deniedActions.click()
  await expect(createChildAction).toBeHidden()
  await list.getByRole('button', { name: '操作项目P700104', exact: true }).click()
  await page.getByRole('menuitem', { name: '编辑', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: '编辑项目 · P700104', exact: true })
  const form = drawer.getByRole('form', { name: '编辑PLM项目' })
  await expect(form.locator('input[name="projectName"]')).toHaveValue('可编辑项目')
  await expect(form.locator('input[name="projectAlias"]')).toHaveValue('原别名')
  await expect(form.locator('input[name="signedDate"]')).toHaveValue('2026-11-21')
  await form.locator('input[name="projectName"]').fill('已更新的项目')
  await form.locator('input[name="projectAlias"]').fill('新别名')
  await form.locator('input[name="quantity"]').press('ArrowUp')
  await drawer.getByRole('button', { name: '保存', exact: true }).click()
  await expect(drawer).toBeHidden()
  expect(requests).toEqual([{
    organizationId: organization.id, projectTypeCode: 'P', equipmentTypeCode: 2,
    name: '已更新的项目', projectAlias: '新别名', signedDate: '2026-11-21', quantity: 3,
  }])
  await expect(list.getByText('已更新的项目', { exact: true })).toBeVisible()
  await list.getByRole('button', { name: '进入项目 P700104', exact: true }).click()
  const tabs = page.getByRole('navigation', { name: '项目功能' })
  await expect(tabs.getByRole('button', { name: 'BOM', exact: true })).toHaveCount(0)
  await tabs.getByRole('button', { name: '信息', exact: true }).click()
  const info = page.getByLabel('项目信息', { exact: true })
  await expect(info.getByRole('status').filter({ hasText: '主项目待分配执行事业部' })).toBeVisible()
  await expect(info.getByRole('button', { name: '分配事业部', exact: true })).toBeVisible()
  await expect(info.getByRole('button', { name: '分配团队人员', exact: true })).toHaveCount(0)
  const basicInfo = info.getByRole('region', { name: '项目基本信息列表', exact: true })
  await expect(basicInfo.getByRole('button', { name: /^编辑项目/ })).toHaveCount(0)
  await expect(basicInfo.getByRole('columnheader', { name: '操作', exact: true })).toHaveCount(0)
  await expect(basicInfo.getByText('新别名', { exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('project-information-readonly.png') })
  expect(requests).toHaveLength(1)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('project list separates project types while preserving child hierarchy and search over LAN HTTP', async ({ page }) => {
  await page.setViewportSize({ width: 1916, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const common = { owner: 'admin', vaultLocation: 'D:/PDM/Vault', releaseLocation: 'D:/PDM/Release', isActive: true, quantity: 1, serialNumbers: [], organizationId: 'org-ks', designers: [], collaborativeProjectManagers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'project.child.create'] }
  const researchId = '22222222-2222-2222-2222-222222222222'
  const records = [
    { ...common, id: projectId, rootProjectId: projectId, code: 'P700101', name: '标准项目样本', projectTypeCode: 'P', signedDate: '2026-10-19' },
    { ...common, id: researchId, rootProjectId: researchId, code: 'R700101', name: '研发主项目样本', projectTypeCode: 'R' },
    { ...common, id: '33333333-3333-3333-3333-333333333333', rootProjectId: researchId, parentProjectId: researchId, childSequence: 1, code: 'R700101-1', name: '研发子项目样本' },
    { ...common, id: '44444444-4444-4444-4444-444444444444', code: 'W700101', name: '外发项目样本', projectTypeCode: 'W' },
    { ...common, id: '55555555-5555-5555-5555-555555555555', code: 'LEGACY-001', name: '旧项目样本' },
  ]
  await page.route('**/api/projects', route => route.fulfill({ json: records }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: records[0] }))
  await page.route('**/api/project-numbering/options', route => route.fulfill({ json: { organizations: [organizationDirectory.organizations[0]], projectTypes: [
    { code: 'P', name: '标准项目', isActive: true }, { code: 'R', name: '研发项目', isActive: true }, { code: 'W', name: '外发项目', isActive: true }, { code: 'S', name: '售后项目', isActive: true },
  ], equipmentTypes: [{ code: 2, name: '类型02', isActive: true }] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' } }))
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号', exact: true }).fill('admin')
  await login.getByLabel('密码', { exact: true }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar__nav').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  const panel = page.getByRole('region', { name: '项目列表', exact: true })
  const tabs = panel.getByLabel('项目类型',{exact:true})
  await expect(tabs.getByRole('tab')).toHaveText(['全部项目', '标准项目', '研发项目', '外发项目', '售后项目', '未分类'])
  await expect(tabs.getByRole('tab', { name: '标准项目', exact: true })).toHaveAttribute('aria-selected', 'true')
  await expect(panel.locator('tbody tr')).toHaveCount(1)
  await expect(panel.locator('tbody')).toContainText('P700101')
  await tabs.getByRole('tab', { name: '研发项目', exact: true }).click()
  await expect(panel.locator('tbody tr')).toHaveCount(1)
  await expect(panel.locator('tbody')).toContainText('R700101')
  await panel.getByRole('button', { name: '展开全部项目明细', exact: true }).click()
  await expect(panel.locator('tbody tr')).toHaveCount(2)
  await expect(panel.locator('tbody')).toContainText('研发子项目样本')
  await panel.getByRole('searchbox', { name: '搜索项目', exact: true }).fill('研发子项目')
  await panel.getByRole('button', { name: '搜索', exact: true }).click()
  await expect(panel.locator('tbody')).toContainText('R700101')
  await tabs.getByRole('tab', { name: '标准项目', exact: true }).click()
  await expect(panel.getByRole('heading', { name: '未找到匹配项目', exact: true })).toBeVisible()
  await panel.getByRole('button', { name: '清除筛选', exact: true }).click()
  await expect(tabs.getByRole('tab', { name: '全部项目', exact: true })).toHaveAttribute('aria-selected', 'true')
  await tabs.getByRole('tab', { name: '未分类', exact: true }).click()
  await expect(panel.locator('tbody tr')).toHaveCount(1)
  await expect(panel.locator('tbody')).toContainText('LEGACY-001')
  await tabs.getByRole('tab', { name: '研发项目', exact: true }).click()
  await panel.getByRole('button', { name: '创建主项目', exact: true }).click()
  const create = page.getByRole('dialog', { name: '创建主项目', exact: true })
  await expect(create.locator('[name="projectTypeCode"]')).toHaveValue('R')
  await create.getByRole('button', { name: '取消', exact: true }).click()
  await expect(create).toBeHidden()
  await page.screenshot({ path: join(tmpdir(), 'pdm-project-type-research.png'), fullPage: false, animations: 'disabled' })
  await tabs.getByRole('tab', { name: '全部项目', exact: true }).click()
  await expect(tabs.getByRole('tab', { name: '全部项目', exact: true })).toHaveAttribute('aria-selected', 'true')
  await expect(panel.locator('tbody tr')).toHaveCount(4)
  await expect(page.getByText('部分数据刷新失败', { exact: false })).toHaveCount(0)
  await page.mouse.move(30, 30)
  await page.screenshot({ path: join(tmpdir(), 'pdm-project-type-tabs.png'), fullPage: false, animations: 'disabled' })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})
let materialCodeApplications: Array<Record<string, unknown>> = []

async function enterProject(page: Page) {
  const projectNavigation = page.getByRole('navigation', { name: '项目功能' })
  const projectEntry = page.locator('button.pdm-project-code-link').first()
  const tasks = page.getByRole('region', { name: '我的待办', exact: true })
  await expect(projectNavigation.or(projectEntry).or(tasks).first()).toBeVisible()
  if (await tasks.isVisible()) {
    await page.getByRole('button', { name: '项目中心', exact: true }).click()
    await expect(projectNavigation.or(projectEntry).first()).toBeVisible()
  }
  if (await projectNavigation.isVisible()) return
  await projectEntry.evaluate(button => (button as HTMLButtonElement).click())
  await expect(projectNavigation).toBeVisible()
}

const versions = [
  { id: 'version-w1', documentId: 'doc-root', revision: { display: 'W1' }, status: 0, fileLength: 1024, sha256: 'A'.repeat(64), createdBy: 'engineer', createdAt: '2026-08-10T01:00:00Z', changeNote: '首次存档' },
  { id: 'version-w2', documentId: 'doc-root', revision: { display: 'W2' }, status: 0, fileLength: 2048, sha256: 'B'.repeat(64), createdBy: 'engineer', createdAt: '2026-08-11T01:00:00Z', changeNote: '完善结构' },
]
const organizationDirectory = {
  organizations: [
    { id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', projectCompanyCode: '7', modelCompanyCode: 'AK', crmCompanyName: '昆山阿普顿自动化系统有限公司', isActive: true, currentProjectSequence: 1, currentSerialSequence: 1 },
    { id: 'org-gz', name: '广州阿普顿自动化系统有限公司', projectCompanyCode: '3', modelCompanyCode: 'AG', crmCompanyName: '广州阿普顿自动化系统有限公司', isActive: true, currentProjectSequence: 1, currentSerialSequence: 1 },
  ],
  units: [
    { id: 'ks-division', organizationId: 'org-ks', code: 'KS-AUTO', name: '昆山自动化事业部', kind: 'BusinessDivision', isActive: true, sortOrder: 1 },
    { id: 'ks-department', organizationId: 'org-ks', parentUnitId: 'ks-division', code: 'KS-AUTO-DESIGN', name: '昆山设计部', kind: 'Department', isActive: true, sortOrder: 1 },
    { id: 'ks-other', organizationId: 'org-ks', code: 'KS-OTHER', name: '昆山其他部门', kind: 'BusinessDivision', isActive: true, sortOrder: 2 },
    { id: 'gz-division', organizationId: 'org-gz', code: 'GZ-AUTO', name: '广州自动化事业部', kind: 'BusinessDivision', isActive: true, sortOrder: 1 },
  ],
  memberships: [
    { unitId: 'ks-department', username: 'engineer', isPrimary: true },
    { unitId: 'gz-division', username: 'gz-user', isPrimary: true },
  ],
  managers: [{ unitId: 'ks-division', primaryManager: 'engineer', collaborativeManagers: [] }],
  users: [
    { username: 'admin', displayName: '系统管理员', role: 'Administrator', isActive: true },
    { username: 'engineer', displayName: '真实工程师', role: 'Engineer', isActive: true, canBeDesigner: true },
    { username: 'gz-user', displayName: '广州设计员', role: 'Engineer', isActive: true, canBeDesigner: true },
    { username: 'new-user', displayName: '待分配人员', role: 'Engineer', isActive: true, canBeDesigner: true },
    { username: 'project-manager', displayName: '王经理', role: 'Engineer', isActive: true, canBeDesigner: true },
    { username: 'project-manager-2', displayName: '陈经理', role: 'Engineer', isActive: true, canBeDesigner: true },
    { username: 'design-lead', displayName: '李主设', role: 'Engineer', isActive: true, canBeDesigner: true },
  ],
}

const referenceChildren = Array.from({ length: 40 }, (_, index) => ({
  nodeId: `node-part-${index + 1}`,
  documentId: index === 0 ? 'doc-part' : null,
  instancePath: `REAL-ASM-001/REAL-PRT-${String(index + 1).padStart(3, '0')}`,
  fileName: `REAL-PRT-${String(index + 1).padStart(3, '0')}.SLDPRT`,
  displayName: `真实零件 ${index + 1}`,
  kind: 1,
  configuration: '默认',
  quantity: index + 1,
  status: 0,
  revision: null,
  checkedOutBy: null,
  children: [],
}))

for(const scope of ['budget-only','actual-only','department','none'] as const) {
  test(`financial visibility stays within ${scope} scope on desktop and narrow HTTP pages`,async({page},testInfo)=>{
    await mockPlanCompanionPanels(page)
    const viewBudget=scope==='budget-only'||scope==='department',viewActual=scope==='actual-only'||scope==='department'
    const rows=scope==='none'?[]:[calculateBudgetRow({category:'Standard',budgetAmount:viewBudget?1250.25:null,actualAmount:viewActual?426.50:null,remainingAmount:null,plannedHours:null,hourlyRate:null,actualHours:null,actualHourlyRate:null,remainingHours:null,note:null,departmentId:scope==='department'?'procurement':null},null)]
    await page.route(`**/api/projects/${projectId}/budget`,route=>route.fulfill({json:{projectId,rows,orders:[],notes:[],canEdit:false,canEditBudgetAmounts:false,canEditActualAmounts:false,canViewBudget:viewBudget,canViewActual:viewActual,isDepartmentScoped:scope==='department',canViewSettlement:false,canViewReserve:false,rowVersion:1,departments:[],updatedAt:null,updatedBy:null}}))
    await page.route(`**/api/projects/${projectId}/budget/assessments`,route=>route.fulfill({json:{sheets:[],amounts:{},laborRates:{},canEditLaborRates:false}}))
    await page.goto('/')
    const login=page.getByLabel('登录PLM');await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password');await login.getByRole('button',{name:'登录',exact:true}).click()
    await enterProject(page);await page.getByRole('navigation',{name:'项目功能'}).getByRole('button',{name:'预算',exact:true}).click()
    const panel=page.locator('.pdm-budget')
    await expect(panel).toBeVisible()
    await expect(panel.getByRole('button',{name:'保存预算',exact:true})).toHaveCount(0)
    await expect(panel.getByRole('spinbutton',{name:'预算金额',exact:true})).toHaveCount(viewBudget?1:0)
    await expect(panel.getByRole('spinbutton',{name:'实际金额',exact:true})).toHaveCount(viewActual?1:0)
    if(viewBudget)await expect(panel.getByRole('spinbutton',{name:'预算金额',exact:true})).toHaveValue('1250.25')
    else await expect(panel).not.toContainText('1,250.25')
    if(viewActual)await expect(panel.getByRole('spinbutton',{name:'实际金额',exact:true})).toHaveValue('426.50')
    else await expect(panel).not.toContainText('426.50')
    if(scope==='department')await expect(panel).toContainText('合计仅包含本部门数据')
    if(scope==='none')await expect(panel.locator('tbody tr')).toHaveCount(0)
    for(const width of [1518,1000]){
      await page.setViewportSize({width,height:900})
      expect(await panel.locator('th,td').evaluateAll(cells=>cells.every(cell=>getComputedStyle(cell).textAlign==='center'&&getComputedStyle(cell).verticalAlign==='middle'))).toBe(true)
      await page.screenshot({path:testInfo.outputPath(`financial-${scope}-${width}.png`),animations:'disabled'})
    }
  })
}

test.beforeEach(async ({ page }, testInfo) => {
  materialCodeApplications = []
  // 正向场景显式模拟权限中心授权，账号名称本身不授予业务权限。
  const engineerPermissions = ['project.view', 'project.create', 'project.child.create', 'project.content.view', 'document.edit', 'bom.edit', 'bom.mechanical.edit', 'bom.electrical.edit', 'material.view', 'release.manage']
  if (/project gallery/.test(testInfo.title)) engineerPermissions.push('project.tab.gallery.view', 'project.tab.files.view', 'project.file.view')
  if (testInfo.title === 'engineer logs in and reads the API-backed PLM workspace') engineerPermissions.push('drawing-review.annotate')
  const scenarioPermissions = [
    ...(/BOM automatic validation rows/.test(testInfo.title) ? ['validation-plan.edit'] : []),
    ...(/share BOM validation links/.test(testInfo.title) ? ['material.validation-links.manage'] : []),
    ...(testInfo.title === projectDetailsEditTest ? ['project.edit'] : []),
    ...(/client diagnostic logs/.test(testInfo.title) ? ['system.client-logs.view'] : []),
    ...(/login security settings/.test(testInfo.title) ? ['system.login-policy.manage'] : []),
    ...(/material tabs|standard (library|drawing|structure)|engineering kit|shared relation editor|relations and kits|material relation editor/.test(testInfo.title) ? ['standard-library.view', 'standard-library.manage', 'material-relation.view', 'material-relation.manage', 'material-relation.publish'] : []),
    ...(/standard structure (lifecycle|uses)/.test(testInfo.title) ? ['bom.mechanical.edit'] : []),
    ...(/drawing review/.test(testInfo.title) ? ['drawing-review.decide'] : []),
    ...(/drawing review select all/.test(testInfo.title) ? ['drawing-review.submit'] : []),
  ]
  const productionDrawingTestPermissions = /production drawing/.test(testInfo.title) ? ['production.drawing.view', 'production.drawing.download'] : []
  const scenarioProjectPermissions = [
    ...(/release/.test(testInfo.title) ? ['release.manage', 'release.mechanical'] : []),
    ...(/drawing review/.test(testInfo.title) ? ['drawing-review.decide'] : []),
  ]
  let currentUsername = 'engineer'
  const tablePreferences = new Map<string, Record<string, string>>()
  await page.route(/^https?:\/\/(?:127\.0\.0\.1:\d+|192\.168\.2\.8:\d+)\/(?:api(?:\/.*)?|health)(?:\?.*)?$/, async (route) => {
    const path = new URL(route.request().url()).pathname
    const fulfill = (body: unknown, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) })
    if (path === '/health') return fulfill({ status: 'ok' })
    if (path === '/api/auth/heartbeat') return fulfill(true)
    if (path === '/api/organizations/business-details') return fulfill([])
    if (path === '/api/project-activities/mine') return fulfill([])
    if (/^\/api\/projects\/[^/]+\/risk-overview$/.test(path)) return fulfill([])
    if (path === '/api/project-report') return fulfill({ workbench: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' }, details: [], canViewCompany: true, scopeLabel: '当前公司' })
    if (path === '/api/workbench') return fulfill({ projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' })
    if (path === '/api/material-brands') return fulfill([{ id: 'upton-brand', name: 'UPTON', isActive: true, rowVersion: 1, previousNames: [] }])
    if (path === '/api/work-hours') return fulfill({ today: '2026-11-01', startDate: '2025-11-01', username: 'engineer', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] })
    if (path === '/api/materials/notification-permission') return fulfill({ enabled: false })
    if (path === '/api/material-stock-plans') return fulfill({ enterpriseCode: '01', organizationCode: '7', items: [] })
    if (path === '/api/me/table-preferences') {
      if (route.request().method() === 'PUT') {
        const input = route.request().postDataJSON() as { key: string; value: string }
        tablePreferences.set(currentUsername, { ...tablePreferences.get(currentUsername), [input.key]: input.value })
        return route.fulfill({ status: 204 })
      }
      return fulfill({ preferences: tablePreferences.get(currentUsername) ?? {} })
    }
    if (path === '/api/auth/logout') return fulfill(true)
    if (path === '/api/auth/login' || path === '/api/auth/resume') {
      const credentials = route.request().postDataJSON() as { username?: string }
      const administrator = (path.endsWith('/resume') ? currentUsername : credentials.username) === 'admin'
      currentUsername = administrator ? 'admin' : 'engineer'
      return fulfill({ accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z', resumeToken: 'e2e-resume-token', username: currentUsername, displayName: administrator ? '系统管理员' : '真实工程师', role: administrator ? 'Administrator' : 'Engineer', permissions: administrator ? [...scenarioPermissions, 'project.view', 'project.create', 'project.child.create', 'project.content.view', 'project.content.reset', 'document.edit', 'document.recycle', 'bom.edit', 'release.manage', 'material.view', 'material.manage', 'settings.customer.manage', 'settings.organization.manage', 'settings.folder.manage', 'settings.storage.manage', 'system.role.view', 'system.role.edit', 'system.project-permission.view', 'system.project-permission.edit', 'audit.view'] : engineerPermissions, primaryCompanyId: 'org-ks', activeCompanyId: administrator && route.request().headers()['x-company-id'] === 'org-gz' ? 'org-gz' : 'org-ks', activeCompanyName: administrator && route.request().headers()['x-company-id'] === 'org-gz' ? '广州阿普顿自动化系统有限公司' : '昆山阿普顿自动化系统有限公司', crossCompanyView: administrator, accessibleCompanies: administrator ? [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }, { id: 'org-gz', name: '广州阿普顿自动化系统有限公司', code: '3' }] : [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }] })
    }
    if (path === '/api/auth/me') return fulfill({ username: currentUsername, displayName: currentUsername === 'admin' ? '系统管理员' : '真实工程师', nickname: null, gender: 'unspecified', landline: null, mobilePhone: null, email: null })
    if (path === '/api/system-connections') return fulfill({ pdf: { state: 'unconfigured', message: 'PDF：测试环境未配置。' }, u9c: { state: 'unconfigured', message: 'U9C：测试环境未配置。' } })
    if (path === '/api/standard-structures/storage') return fulfill({ storageRoot: '', rowVersion: 0 })
    if (path === '/api/system-settings/storage') return fulfill({settings:{version:1,projectFileRoot:'',oplAttachmentRoot:'',legacyOplAttachmentRoot:'',programTemplateRoot:'',uploadTempRoot:'',browserCadArchiveRoot:'',conversionWorkRoot:'',clientLogRoot:'',backupRoot:'',databaseDataTarget:'',secretsTarget:'',previewAgentWorkTarget:'',historicalRoots:{}},databaseDataRoot:'',secretsRoot:'',databaseBackupRoot:'',filesBackupRoot:'',previewAgentUrl:'',historyPolicy:'保留历史文件'})
    if (/^\/api\/projects\/[^/]+\/contact-information$/.test(path)) return fulfill({information:{projectId:path.split('/')[3],entries:[],salesPeople:'',presalesPeople:'',rowVersion:0},customerName:'',canEdit:false})
    if (/^\/api\/projects\/[^/]+\/nameplate$/.test(path)) return fulfill({nameplate:{enabled:false,rowVersion:0},canEdit:false,template:{fields:[]}})
    if (/^\/api\/projects\/[^/]+\/budget\/assessments$/.test(path)) return fulfill({sheets:[],amounts:{}})
    if (/^\/api\/projects\/[^/]+\/dingtalk$/.test(path)) return fulfill({rootProjectId:path.split('/')[3],canManage:false,rowVersion:0,groupId:null,groups:[],enabled:false,entryUrl:''})
    if (path === '/api/material-code/resolve') return fulfill([])
    if (path === '/api/project-calendar') return fulfill({views:[{key:'manager',label:'项目经理'}],view:'manager',projects:[],risks:[],updatedAt:'2026-11-08T00:00:00Z'})
    if (path === '/api/calendar-todos') return fulfill([])
    if (path === '/api/auth/profile') return fulfill({ username: currentUsername, displayName: currentUsername === 'admin' ? '系统管理员' : '真实工程师', nickname: null, gender: 'unspecified', landline: null, mobilePhone: null, email: null })
    if (path === '/api/password-reset-requests') return fulfill([])
    if (path === '/api/approval-tasks/mine') return fulfill([])
    if (path === '/api/validation-plan-approval-tasks/mine') return fulfill([])
    if (path === '/api/quality/validation-plan-approval-tasks/mine') return fulfill([])
    if (/^\/api(?:\/quality)?\/validation-plan-summaries$/.test(path)) return fulfill({ plans: [], deniedProjectIds: [] })
    if (path === '/api/notifications/mine') return fulfill([])
    if (/^\/api\/projects\/[^/]+\/cad-property-writeback-versions$/.test(path)) return fulfill([])
    if (/^\/api\/projects\/[^/]+\/drawing-reviewers$/.test(path)) return fulfill([])
    if (path === '/api/bom-validation-rules') return fulfill({ standard: ['drawingNumber', 'name', 'unit', 'specification', 'quantity', 'revision'], nonStandard: ['drawingNumber', 'name', 'unit', 'material', 'quantity', 'revision'], electrical: ['drawingNumber', 'name', 'unit', 'quantity', 'revision'] })
    if (path === '/api/material-code/applications') return fulfill(materialCodeApplications)
    if (path === '/api/materials/pending-approval') return fulfill([])
    if (path === '/api/material-sync-tasks') return fulfill([])
    if (path === '/api/material-sync-batches') return fulfill([])
    if (path === '/api/materials' || path === '/api/materials/matches') {
      const parameters = new URL(route.request().url()).searchParams
      const query = parameters.get('query') ?? parameters.get('value') ?? ''
      return fulfill(query.toLocaleLowerCase().includes('ph602') ? [
        { id: 'material-ph602-a', materialCode: '01020000601', name: 'PH602候选A', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'PH602', brand: 'AIRTAC', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-09-01T01:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-03T01:00:00Z', rowVersion: 1, isArchived: false },
        { id: 'material-ph602-b', materialCode: '01020000602', name: 'PH602候选B', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'PH602', brand: 'FESTO', approvalStatus: 'Approved', syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-09-01T01:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-03T01:00:00Z', rowVersion: 1, isArchived: false },
      ] : [])
    }
    if (path === '/api/materials/page') {
      const includeArchived = new URL(route.request().url()).searchParams.get('includeArchived') === 'true'
      const items = includeArchived ? [{
        id: 'material-archived', materialCode: '01021000001', name: '测试停用料品', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
        specification: 'TEST-001', material: null, remark: null, brand: 'UPTON', surfaceTreatment: null, weight: null, weightUnit: null,
        approvalStatus: 'Approved', approvedBy: 'admin', approvedAt: '2026-09-01T01:00:00Z', categoryCode: '0102', u9CategoryCode: '0102',
        u9ItemId: null, u9ItemCode: null, syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-09-01T01:00:00Z',
        updatedBy: 'admin', updatedAt: '2026-09-03T01:00:00Z', rowVersion: 3, isArchived: true, archivedBy: 'admin',
        archivedAt: '2026-09-03T01:00:00Z', u9SyncConfirmed: true, sourceSystem: 'Pdm', masterOwner: 'Pdm', referenceCount: 0,
      }] : []
      return fulfill({ items, total: items.length, page: 1, pageSize: 50 })
    }
    if (path === '/api/material-categories') return fulfill([{ code: '0102', name: '机械外购件', parentCode: null, pdmKind: 'Standard', defaultSupplyMode: 'Purchase', allowCreate: true, isVisible: true, isActive: true, numberPrefix: '0102', sequenceLength: 7, counterScope: '0102', sortOrder: 1, updatedBy: 'admin', updatedAt: '2026-09-01T01:00:00Z', rowVersion: 1 }])
    if (path === '/api/material-numbering-settings') return fulfill({ startSequence: 1000000, sequenceLength: 7 })
    if (path === '/api/material-approval-rules') return fulfill([{ categoryCode: '0102', requiresApproval: true }])
    if (path === '/api/material-duplicate-rules') return fulfill([{ categoryCode: '0102', fields: ['Specification', 'Brand'] }])
    if (/^\/api\/projects\/[^/]+\/quality-upload-access$/.test(path)) return fulfill(['quality'])
    if (path === '/api/material-inventory') return fulfill({
      items: [], total: 0, page: 1, pageSize: 50,
      warehouseNames: [], brandNames: [], projectCodes: [], projectSubprojects: [],
      lastSuccessfulRefreshAt: null,
    })
    if (path === '/api/material-relations/templates') return fulfill([])
    if (/^\/api\/material-relations\/projects\/[^/]+\/completeness$/.test(path)) return fulfill({
      projectId: path.split('/')[4], isComplete: true, mainMaterialCount: 0, incompleteGroupCount: 0, mainMaterials: [],
    })
    if (path === '/api/program-templates/tasks/mine') return fulfill([])
    if (path === '/api/customers') return fulfill([{ id: 'customer-1', code: 'C00465', name: '中山比亚迪电子有限公司', isActive: true }])
    if (path === '/api/organization-directory') return fulfill(organizationDirectory)
    if (path === '/api/crm-integration') return fulfill({ baseUrl: '', username: '', passwordConfigured: false, autoSyncEnabled: false, autoSyncIntervalMinutes: 60, lastSyncAt: null, lastSyncCount: 0, lastAutoSyncAttemptAt: null, lastAutoSyncError: null })
    if (path === '/api/u9-material-integration') return fulfill({ baseUrl: '', enterpriseCode: '', organizationCode: '', userCode: '', clientId: '', clientSecretConfigured: false, itemCreatePath: '', itemQueryPath: '', itemModifyPath: '', itemDeletePath: '', unitCodeMappings: {}, writeEnabled: false, updatedBy: null, updatedAt: null })
    if (path === '/api/u9-material-full-sync/status') return fulfill({ scheduleTime: '02:00', checkIntervalMinutes: 30, categories: [], latestRun: null })
    if (path === '/api/u9-inventory-sync/status') return fulfill({ settings: { autoSyncEnabled: false, syncIntervalMinutes: 60, queryPath: '' }, latestRun: null })
    if (path === '/api/u9-procurement-sync/status') return fulfill({ settings: { autoSyncEnabled: false, syncIntervalMinutes: 60, queryPath: '' }, latestRun: null })
    if (path === '/api/role-permissions') return fulfill({ permissions: [], roles: [] })
    if (path === '/api/system-settings') return fulfill({ vaultRoot: 'D:\\PDM\\Vault', releaseRoot: 'D:\\PDM\\Release', checkoutHeartbeatSeconds: 180, checkoutLeaseMinutes: 15, checkoutOfflineGraceMinutes: 60, checkoutReminderHours: 4, checkoutStrongReminderHours: 8, checkoutOverdueHours: 24, checkoutForceReleaseHours: 48 })
    if (path === '/api/system-settings/equipment-types') return fulfill([])
    if (path === '/api/folder-template') return fulfill([])
    if (path === '/api/edit-locks') return fulfill([])
    if (path === '/api/project-numbering/options') return fulfill({ organizations: [{ id: '70000000-0000-0000-0000-000000000001', name: '昆山阿普顿自动化系统有限公司', projectCompanyCode: '7', modelCompanyCode: 'AK', crmCompanyName: '昆山阿普顿自动化系统有限公司' }], projectTypes: [{ code: 'P', name: '标准项目' }], equipmentTypes: [{ code: 2, name: '类型02' }] })
    if (path === '/api/projects') return fulfill([{ id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: '真实工程师', vaultLocation: 'D:\\PDM\\PRJ-REAL-001', releaseLocation: 'D:\\Release\\PRJ-REAL-001', isActive: true, quantity: 1, serialNumbers: ['70000001'], executionUnitName: '自动化事业部', primaryProjectManager: 'project-manager', collaborativeProjectManagers: ['project-manager-2'], designLead: 'design-lead', designers: [], canReadContent: true, effectiveProjectPermissions: [...scenarioProjectPermissions, 'project.edit', 'project.plan.edit', 'bom.mechanical.edit', 'bom.electrical.edit', 'validation-plan.edit'] }])
    if (/^\/api\/projects\/[^/]+\/content-reset\/readiness$/.test(path)) {
      const resetProjectId = path.split('/')[3]
      return fulfill({ project: { id: resetProjectId, code: resetProjectId === projectId ? 'PRJ-REAL-001' : 'P700002', name: '测试项目' }, includeChildren: false, includedProjects: [{ id: resetProjectId, code: resetProjectId === projectId ? 'PRJ-REAL-001' : 'P700002', name: '测试项目' }], canReset: true, blockers: [], counts: {}, restorableSnapshots: [] })
    }
    if (path === `/api/projects/${projectId}`) return fulfill({ id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: '真实工程师', vaultLocation: 'D:\\PDM\\PRJ-REAL-001', releaseLocation: 'D:\\Release\\PRJ-REAL-001', isActive: true, quantity: 1, serialNumbers: ['70000001'], executionUnitName: '自动化事业部', primaryProjectManager: 'project-manager', collaborativeProjectManagers: ['project-manager-2'], designLead: 'design-lead', designers: [], canReadContent: true, effectiveProjectPermissions: [...scenarioProjectPermissions, 'project.edit', 'project.plan.edit', 'bom.mechanical.edit', 'bom.electrical.edit', 'validation-plan.edit'] })
    if (path === `/api/projects/${projectId}/versions`) return fulfill(versions.map(version => ({ ...version, drawingNumber: 'REAL-ASM-001', documentName: '真实总装配', fileName: 'REAL-ASM-001.SLDASM' })))
    if (path === '/api/browser-archives/capabilities') return fulfill({ enabled: false, available: false, canArchive: false })
    if (path === `/api/projects/${projectId}/audit`) return fulfill([])
    if (route.request().method() === 'GET' && path.startsWith('/api/projects/') && (path.endsWith('/audit') || path.endsWith('/overview-records') || path.endsWith('/files'))) return fulfill([])
    if (path === `/api/projects/${projectId}/drawing-reviews`) return fulfill([])
    if (path === `/api/projects/${projectId}/drawing-review-candidates`) return fulfill([])
    if (path === `/api/projects/${projectId}/plan/portfolio`) return fulfill({ projects: [], completionPercent: 0, plannedFinish: null })
    if (path === `/api/projects/${projectId}/validation-plan`) return fulfill(null)
    if (path === `/api/projects/${projectId}/procurement-tracking`) return fulfill({ items: [] })
    if (path === `/api/projects/${projectId}/files`) return fulfill([])
    if (path === `/api/projects/${projectId}/folders`) return fulfill([
      { id: 'folder-root', rootProjectId: projectId, parentFolderId: null, targetProjectId: projectId, folderKey: 'root', templateKey: 'root', name: 'PRJ-REAL-001', purpose: 0, sortOrder: 0, isSystem: true, inheritPermissions: true, effectiveAccess: 127, permissions: [] },
      { id: 'folder-mechanical', rootProjectId: projectId, parentFolderId: 'folder-root', targetProjectId: null, folderKey: 'mechanical', templateKey: 'mechanical', name: '机械图纸', purpose: 1, sortOrder: 10, isSystem: true, inheritPermissions: true, effectiveAccess: 15, permissions: [] },
      { id: 'folder-main-mechanical', rootProjectId: projectId, parentFolderId: 'folder-mechanical', targetProjectId: projectId, folderKey: 'mechanical.project:main', templateKey: 'mechanical.project', name: 'PRJ-REAL-001-0', purpose: 3, sortOrder: 10, isSystem: true, inheritPermissions: true, effectiveAccess: 15, permissions: [] },
      { id: 'folder-electrical', rootProjectId: projectId, parentFolderId: 'folder-root', targetProjectId: null, folderKey: 'electrical', templateKey: 'electrical', name: '电气图纸', purpose: 2, sortOrder: 20, isSystem: true, inheritPermissions: true, effectiveAccess: 15, permissions: [] },
      { id: 'folder-main-electrical', rootProjectId: projectId, parentFolderId: 'folder-electrical', targetProjectId: projectId, folderKey: 'electrical.project:main', templateKey: 'electrical.project', name: 'PRJ-REAL-001-0', purpose: 3, sortOrder: 10, isSystem: true, inheritPermissions: true, effectiveAccess: 15, permissions: [] },
    ])
    if (path === `/api/projects/${projectId}/document-relations`) return fulfill([{ modelDocumentId: 'doc-root', drawingDocumentId: 'doc-drawing' }])
    if (path === `/api/projects/${projectId}/folder-documents`) return fulfill([{ id: 'doc-root', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '真实总装配', fileName: 'REAL-ASM-001.SLDASM', kind: 0, lifecycleState: 0, revision: { display: 'W2' }, checkedOutBy: 'engineer' }, { id: 'doc-part', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-PRT-001', name: '真实底板', fileName: 'REAL-PRT-001.SLDPRT', kind: 1, lifecycleState: 0, revision: { display: 'A' }, checkedOutBy: null }, { id: 'doc-drawing', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '真实总装工程图', fileName: 'REAL-ASM-001.SLDDRW', kind: 2, lifecycleState: 0, revision: { display: 'W1' }, checkedOutBy: null }])
    if (path.endsWith('/documents')) return fulfill([{ id: 'doc-root', drawingNumber: 'REAL-ASM-001', name: '真实总装配', fileName: 'REAL-ASM-001.SLDASM', kind: 0, revision: { display: 'W2' }, checkedOutBy: 'engineer' }, { id: 'doc-part', drawingNumber: 'REAL-PRT-001', name: '真实底板', fileName: 'REAL-PRT-001.SLDPRT', kind: 1, revision: { display: 'A' }, checkedOutBy: null }, { id: 'doc-drawing', drawingNumber: 'REAL-ASM-001', name: '真实总装工程图', fileName: 'REAL-ASM-001.SLDDRW', kind: 2, revision: { display: 'W1' }, checkedOutBy: null }])
    if (path.endsWith('/reference-tree')) return fulfill({ nodeId: 'node-root', documentId: 'doc-root', instancePath: 'REAL-ASM-001', fileName: 'REAL-ASM-001.SLDASM', displayName: '真实总装配', kind: 0, configuration: '默认', quantity: 1, status: 0, revision: null, checkedOutBy: 'engineer', children: referenceChildren })
    if (route.request().method() === 'GET' && path.endsWith('/plan')) return fulfill(null)
    if (route.request().method() === 'GET' && path.endsWith('/opl')) return fulfill({ rows: [], people: [] })
    if (route.request().method() === 'GET' && path.endsWith('/budget')) return fulfill({ projectId: path.split('/')[3], rows: [], orders: [], notes: [], budgetAmount: null, actualAmount: null, estimatedAmount: null, overrunAmount: null, canEdit: false, canViewReserve: false, canViewSettlement: false, rowVersion: 0, updatedBy: null, updatedAt: null })
    if (path.endsWith('/boms/Standard')) return fulfill([
      { id: 'bom-standard-1', kind: 'Standard', sequence: 1, drawingNumber: 'REAL-STD-001', name: '标准紧固件', quantity: 4, unit: '件', material: null, specification: 'M8', brand: 'FESTO', revision: 'A', isComplete: true, source: 'Auto', isWearPart: true, isManuallyOverridden: false, isPendingRemoval: false },
      { id: 'bom-standard-2', kind: 'Standard', sequence: 2, drawingNumber: 'REAL-STD-001', name: '标准紧固件', quantity: 6, unit: '件', material: null, specification: 'M8', brand: 'FESTO', revision: 'A', isComplete: true, source: 'Auto', isWearPart: true, isManuallyOverridden: false, isPendingRemoval: false },
    ])
    if (path.endsWith('/boms/NonStandard')) return fulfill([{ id: 'bom-non-standard-1', kind: 'NonStandard', sequence: 1, drawingNumber: 'REAL-PRT-001', name: '真实底板', quantity: 2, unit: '件', material: 'Q235B', specification: '10mm', revision: 'A', isComplete: true, source: 'Auto', isWearPart: true, isManuallyOverridden: false, isPendingRemoval: false }])
    if (path.endsWith('/boms/Unclassified')) return fulfill([])
    if (path.endsWith('/boms/Electrical')) return fulfill([{ id: 'bom-electrical-1', kind: 'Electrical', sequence: 1, drawingNumber: 'REAL-EL-001', name: '真实传感器', quantity: 1, unit: '件', material: null, specification: 'PNP', revision: 'A', isComplete: false }])
    if (path.endsWith('/bom-source-data')) return fulfill([])
    if (path.endsWith('/bom-versions')) return fulfill([])
    if (path.endsWith('/bom-baselines')) return fulfill([])
    if (path.endsWith('/bom-headers')) return fulfill([])
    if (path.endsWith('/bom-headers/overview')) return fulfill([])
    if (path.endsWith('/boms/empty-declarations')) return fulfill([])
    if (path.endsWith('/release-packages')) return fulfill([{ id: 'package-1', number: 'RP-REAL-001', state: 2, approvalTasks: [{ stage: 1, assignee: '工艺工程师', decisionBy: '工艺工程师', decision: 0, decidedAt: '2026-08-11T01:00:00Z' }, { stage: 2, assignee: '批准人', decisionBy: null, decision: null, decidedAt: null }], publishedAt: null }])
    if (path === '/api/documents/doc-root/versions') return fulfill(versions)
    if (path === '/api/documents/doc-root/where-used') return fulfill([{ documentId: 'doc-root', parentDocumentId: 'doc-parent', projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', parentDrawingNumber: 'REAL-TOP-001', parentName: '上层总装', parentFileName: 'REAL-TOP-001.SLDASM', parentKind: 0, parentState: 0, parentRevision: { display: 'W3' }, instancePath: 'REAL-TOP-001/REAL-ASM-001-1', configuration: '默认', quantity: 1 }])
    if (path === '/api/documents/doc-root/versions/compare') return fulfill({ documentId: 'doc-root', left: versions[0], right: versions[1], propertyChanges: [], referenceChanges: [], bomChanges: [] })
    if (path === '/api/audit') return fulfill([{ id: 'audit-1', occurredAt: '2026-08-11T01:00:00Z', actor: 'engineer', action: 'VersionViewed', entityType: 'Document', entityId: 'doc-root', detail: '查看 W2' }])
    if (path.endsWith('/storage-status')) return fulfill({ vaultAvailable: true, releaseAvailable: true })
    return fulfill({ title: `Unexpected route: ${path}` }, 404)
  })
})

test('program template owner can delete a saved draft after confirmation', async ({ page }, testInfo) => {
  let drafts = [{
    id: 'template-draft-1', code: 'PT-PLC-0001', assetType: 'PlcProgram', originCompanyId: 'org-ks', originCompanyName: '昆山阿普顿自动化系统有限公司',
    currentPublishedRevisionId: null, isArchived: false, createdBy: 'engineer', createdAt: '2026-09-17T01:00:00Z',
    revisions: [{
      id: 'revision-draft-1', version: 'v1.0.0', attemptNumber: 1, state: 'Draft', name: '待删除程序草稿', category: '控制', description: '浏览器删除验证',
      vendor: 'Siemens', platform: 'TIA Portal', softwareVersion: 'V19', applicableSeries: 'S7-1500', tags: [], changeNote: '',
      packageFileName: 'draft.rar', packageFileLength: 128, packageSha256: 'A'.repeat(64), evidenceFileName: null, evidenceFileLength: null, evidenceSha256: null,
      createdBy: 'engineer', createdAt: '2026-09-17T01:00:00Z', submittedAt: null, publishedAt: null, rowVersion: 3, parameters: [],
    }],
  }]
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z', resumeToken: 'e2e-resume-token', username: 'engineer', displayName: '真实工程师', role: 'Engineer',
    permissions: ['project.view', 'project.create', 'project.child.create', 'project.content.view', 'document.edit', 'bom.edit', 'bom.mechanical.edit', 'bom.electrical.edit', 'material.view', 'release.manage', 'program-template.view', 'program-template.submit'],
    primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司', crossCompanyView: false,
    accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }],
  } }))
  await page.route(/^http:\/\/(?:127\.0\.0\.1:\d+|192\.168\.2\.8:\d+)\/api\/program-templates(?:\/.*)?(?:\?.*)?$/, route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/api/program-templates/tasks/mine') return route.fulfill({ json: [] })
    if (url.pathname === '/api/program-templates/options') return route.fulfill({ json: { categories: [], vendors: [], platforms: [] } })
    if (url.pathname === '/api/program-templates' && route.request().method() === 'GET')
      return route.fulfill({ json: url.searchParams.get('mine') === 'true' ? drafts : [] })
    if (url.pathname === '/api/program-templates/template-draft-1') return route.fulfill({ json: drafts[0] })
    if (url.pathname === '/api/program-templates/revisions/revision-draft-1' && route.request().method() === 'DELETE') {
      expect(url.searchParams.get('expectedRowVersion')).toBe('3')
      drafts = []
      return route.fulfill({ status: 204 })
    }
    return route.fulfill({ status: 404, json: { title: `Unexpected program template route: ${url.pathname}` } })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.locator('.pdm-sidebar').getByRole('button', { name: '标准程序', exact: true }).click()
  const library = page.getByLabel('程序模板库')
  await expect(library).toContainText('待删除程序草稿')
  await library.getByRole('button', { name: '查看' }).click()
  await expect(page.getByRole('button', { name: '删除草稿' })).toBeVisible()
  await page.getByRole('button', { name: '删除草稿' }).click()
  const confirmation = page.getByRole('dialog', { name: '删除程序模板草稿' })
  await expect(confirmation).toContainText('无法恢复')
  await page.screenshot({ path: testInfo.outputPath('program-template-delete-confirmation.png') })
  await confirmation.getByRole('button', { name: '确认删除' }).click()
  await expect(library).not.toContainText('待删除程序草稿')
  expectNoRuntimeErrors(errors)
})

for (const kind of ['Standard', 'Electrical'] as const) test(`current ${kind} BOM row published version follows release records`, async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-10-31', startDate: '2026-10-31', username: 'admin', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  const prefix = kind === 'Standard' ? 'S' : 'E', title = kind === 'Standard' ? '标准件BOM' : '电气件BOM'
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const item = { id: `${kind}-published`, projectId, kind, sequence: 1, drawingNumber: `${prefix}-PART`, name: `${title}已发布物料`, specification: 'TEST-01', brand: 'UPTON', revision: 'W1', displayRevision: '未发布', unit: '001', quantity: 2, isComplete: true }
  const independent = { ...item, id: `${kind}-independent`, sequence: 2, drawingNumber: `${prefix}-PART-A`, name: '独立版本物料', revision: 'A', displayRevision: 'A' }
  const added = { ...item, id: `${kind}-new`, sequence: 3, drawingNumber: `${prefix}-NEW`, name: '新增未发布物料' }
  const release = (version: number, state = 'Published') => ({ id: `${kind}-release-${version}`, projectId, number: `${prefix}-RP-V0${version}`, state,
    scope: kind === 'Standard' ? 'StandardSupplement' : 'ElectricalSupplement', standardBomRevision: kind === 'Standard' ? `${prefix}-P700016-2-B0${version}` : '', electricalBomRevision: kind === 'Electrical' ? `${prefix}-P700016-2-B0${version}` : '',
    standardBomVersionId: kind === 'Standard' ? `${kind}-version-${version}` : null, electricalBomVersionId: kind === 'Electrical' ? `${kind}-version-${version}` : null,
    standardBomSnapshot: kind === 'Standard' ? [{ ...item, quantity: version === 3 ? 1 : 2 }, independent] : [], electricalBomSnapshot: kind === 'Electrical' ? [{ ...item, quantity: version === 3 ? 1 : 2 }, independent] : [], nonStandardBomSnapshot: [], versionBindings: [], selectedBomItemIds: [item.id, independent.id],
    approvalTasks: [], locksDocuments: false, createsManufacturingBaseline: false, createdAt: `2026-10-${10 + version}T01:00:00Z`, publishedAt: `2026-10-${10 + version}T02:00:00Z` })
  await page.route('**/api/projects/*/boms/*', route => route.fulfill({ json: new URL(route.request().url()).pathname.endsWith('/' + kind) ? [item, independent, added] : [] }))
  await page.route('**/api/projects/*/bom-source-data**', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [3, 6].map(version => ({ id: `${kind}-version-${version}`, projectId, kind, state: 'Released', versionNumber: version, label: `${prefix}-P700016-2-B0${version}`, items: [{ ...item, quantity: version === 3 ? 1 : 2 }, independent], createdBy: 'admin', updatedBy: 'admin', createdAt: `2026-10-${10 + version}`, updatedAt: `2026-10-${10 + version}`, releasedAt: `2026-10-${10 + version}` })) }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [release(3), release(6), release(9, 'Approval')] }))
  await page.route('**/api/projects/*/release-preview-items*', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/item-comments', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/execution', route => route.fulfill({ json: { id: 'execution', state: 'Published', ready: true, acknowledgementIds: [], confirmedRemovedBomItemIds: [], progress: { u9: {}, previewRequired: false, previewState: 'None', notificationRules: [], departments: [], deliveries: [] } } }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: kind === 'Standard' ? '标准件' : '电气件' }).click()
  const table = page.locator('.pdm-bom-table:visible'), index = (await table.locator('thead th').allTextContents()).findIndex(value => value.trim() === '发布版本')
  const cell = (name: string) => table.locator('tr[data-row-index]').filter({ hasText: name }).locator('td').nth(index)
  await expect(cell(item.name)).toHaveText(`${prefix}-P700016-2-V06`)
  expect(await cell(item.name).locator('.pdm-bom-cell-value').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await expect(cell(added.name)).toHaveText('未发布')
  await expect(cell(independent.name)).toHaveText('A')
  await expect(page.getByRole('region', { name: '当前BOM审批发布' })).toContainText(`${prefix}-P700016-2-V06`)
  await page.mouse.move(1100, 95)
  await page.screenshot({ path: testInfo.outputPath(`${kind}-bom-row-version.png`), fullPage: false })
  await page.locator('.pdm-bom-operation-menu').getByText('更多操作', { exact: true }).click()
  await page.getByRole('button', { name: /^(发布记录|处理审批)/ }).click()
  const drawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await drawer.getByRole('button', { name: new RegExp(`${prefix}-RP-V06`) }).click()
  const record = drawer.locator('.pdm-release-frozen-table tbody tr').filter({ hasText: item.name }).locator('td').nth(4)
  await expect(record).toHaveText(`${prefix}-P700016-2-V06`)
  await drawer.getByRole('button', { name: new RegExp(`${prefix}-RP-V03`) }).click()
  await expect(record).toHaveText(`${prefix}-P700016-2-V03`)
  await page.keyboard.press('Escape')
  await expect(drawer).not.toBeVisible()
  await expect(cell(item.name)).toHaveText(`${prefix}-P700016-2-V03`)
  await expect(table.locator('tr[data-row-index]').filter({ hasText: added.name })).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('standard release item version uses its frozen BOM publication version', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => { if (!error.message.includes('浏览器禁止使用 WebGPU')) errors.push(error.message) })
  page.on('console', message => { if (message.type() === 'error' && !message.text().includes('浏览器禁止使用 WebGPU')) errors.push(`${message.text()} ${message.location().url}`) })
  if (!process.env.STANDARD_VERSION_QA_BASE_URL || new URL(process.env.STANDARD_VERSION_QA_BASE_URL).hostname === '127.0.0.1') await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion: '2026.10.30.standard-version-qa', Desktop: { Version: 'QA' }, SolidWorksAddin: { Version: 'QA' } } }))
  await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { entries: [], salesPeople: '', presalesPeople: '', rowVersion: 0 }, customerName: '', canEdit: false } }))
  await page.route('**/api/projects/*/nameplate', route => route.fulfill({ json: { nameplate: { enabled: false }, canEdit: false } }))
  await page.route('**/api/projects/*/budget/assessments', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  const item = { id: 'standard-release-item', projectId, kind: 'Standard', sequence: 1, drawingNumber: '01021000223', name: '折弯钣金', specification: '7000-001', brand: '国优', revision: 'W1', displayRevision: '未发布', unit: '001', quantity: 1, isComplete: true, sourceDocumentId: 'standard-model' }
  const older = { id: 'standard-release-v03', projectId, number: 'RP-STANDARD-V03', state: 'Published', scope: 'StandardFormal', standardBomRevision: 'S-P700016-2-B03', standardBomVersionId: 'standard-v03', standardBomSnapshot: [item], nonStandardBomSnapshot: [], electricalBomSnapshot: [], versionBindings: [], approvalTasks: [], locksDocuments: false, createsManufacturingBaseline: false, createdAt: '2026-10-29T01:00:00Z', publishedAt: '2026-10-29T02:00:00Z' }
  const latest = { ...older, id: 'standard-release-v04', number: 'RP-STANDARD-V04', scope: 'StandardSupplement', standardBomRevision: 'S-P700016-2-B04', standardBomVersionId: 'standard-v04', standardBomSnapshot: [{ ...item, quantity: 2 }], selectedBomItemIds: [item.id], createdAt: '2026-10-30T01:00:00Z', publishedAt: '2026-10-30T02:00:00Z' }
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [latest, older] }))
  await page.route('**/api/projects/*/release-preview-items*', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/item-comments', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/execution', route => route.fulfill({ json: { id: 'execution', state: 'Published', ready: true, acknowledgementIds: [], confirmedRemovedBomItemIds: [], workflowNotifications: [], progress: { u9: { Standard: { state: 'Succeeded' } }, previewRequired: false, previewState: 'None', notificationRules: [], departments: [], deliveries: [] } } }))
  await page.setViewportSize({ width: 1700, height: 1000 })
  await page.goto(process.env.STANDARD_VERSION_QA_BASE_URL || '/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '发布', exact: true }).click()
  await page.getByRole('region', { name: '发布总览' }).getByRole('button', { name: /RP-STANDARD-V04/ }).click()
  const drawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await expect(drawer).toBeVisible()
  const versionCell = () => drawer.locator('.pdm-release-frozen-table tbody tr').filter({ hasText: '折弯钣金' }).locator('td').nth(4)
  await expect(versionCell()).toHaveText('S-P700016-2-V04')
  await expect(versionCell()).toHaveAttribute('title', '标准件BOM发布版本：S-P700016-2-V04；取自本次发布包冻结记录')
  const information = drawer.locator('details[aria-label="发布包信息"]')
  await information.locator('summary').click()
  await expect(information).toContainText('标准件：S-P700016-2-V04')
  await information.locator('summary').click()
  await drawer.getByRole('button', { name: /RP-STANDARD-V03/ }).click()
  await expect(versionCell()).toHaveText('S-P700016-2-V03')
  await drawer.getByRole('button', { name: /RP-STANDARD-V04/ }).click()
  await expect(versionCell()).toHaveText('S-P700016-2-V04')
  await page.screenshot({ path: join(process.env.NAMEPLATE_QA_OUTPUT_DIR || tmpdir(), 'standard-bom-published-version.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

for (const enabled of [false, true]) test(`material notice routing respects notification permission (${enabled ? 'standardization' : 'project manager'})`, async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => { if (!error.message.includes('浏览器禁止使用 WebGPU')) errors.push(error.message) })
  page.on('console', message => { if (message.type() === 'error' && !message.text().includes('浏览器禁止使用 WebGPU')) errors.push(`${message.text()} ${message.location().url}`) })
  await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { entries: [], salesPeople: '', presalesPeople: '', rowVersion: 0 }, customerName: '', canEdit: false } }))
  await page.route('**/api/projects/*/nameplate', route => route.fulfill({ json: { nameplate: { enabled: false }, canEdit: false } }))
  await page.route('**/api/projects/*/budget/assessments', route => route.fulfill({ json: [] }))
  if (!process.env.MATERIAL_NOTICE_QA_BASE_URL || new URL(process.env.MATERIAL_NOTICE_QA_BASE_URL).hostname === '127.0.0.1') await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion: '2026.10.30.material-notice-qa', Desktop: { Version: 'QA' }, SolidWorksAddin: { Version: 'QA' } } }))
  await page.route('**/api/materials/notification-permission', route => route.fulfill({ json: { enabled } }))
  await page.route('**/api/auth/login', route => route.fulfill({ json: { accessToken: 'e2e-material-notice', expiresAt: '2099-01-01T00:00:00Z', resumeToken: 'e2e-material-resume', username: 'engineer', displayName: enabled ? '标准化工程师' : '项目经理', role: enabled ? 'ProcessReviewer' : 'ProjectManager', roles: enabled ? ['ProcessReviewer'] : ['ProjectManager'], permissions: ['project.view', 'project.content.view', 'material.view', ...(enabled ? ['material.notify'] : [])], primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司', crossCompanyView: false, accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }] } }))
  await page.route('**/api/material-code/applications*', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-sync-tasks*', route => route.fulfill({ json: [{ id: 'material-notice-sync', materialId: 'notice-material', materialCode: '02030000313', materialName: '消息验证料品', specification: 'TEST', brand: 'UPTON', status: 'PreviewReady', createdAt: '2026-10-30T01:00:00Z', updatedAt: '2026-10-30T01:00:00Z', diffLines: [] }] }))
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.goto(process.env.MATERIAL_NOTICE_QA_BASE_URL || '/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const entry = page.locator('.pdm-sidebar__nav button').filter({ hasText: '料品管理' })
  await expect(entry).toBeVisible()
  await expect(entry.locator('em')).toHaveCount(enabled ? 1 : 0)
  await entry.click()
  const approvals = page.getByRole('tab').filter({ hasText: '料号审批' })
  await approvals.click()
  await expect(approvals.locator('em')).toHaveCount(enabled ? 1 : 0)
  await expect(entry.locator('em')).toHaveCount(enabled ? 1 : 0)
  await expect(page.locator('.material-code-workflow-table.material-code-approval-table--pending')).toContainText('消息验证料品')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: join(process.env.NAMEPLATE_QA_OUTPUT_DIR || tmpdir(), `material-notices-${enabled ? 'standardization' : 'project-manager'}.png`) })
})

test('material notice permission is independently configurable in role settings', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'notice')
})

test('nameplate split entry and hardware confirmation feed content-only manufacturing', async ({ page }) => {
  const errors: string[] = []
  const loginAnimationWarnings: string[] = []
  function captureError(message: string) {
    if (message.includes('普通 HTTP') && message.includes('浏览器禁止使用 WebGPU')) loginAnimationWarnings.push(message)
    else errors.push(message)
  }
  page.on('pageerror', error => captureError(error.message))
  page.on('console', message => { if (message.type() === 'error') captureError(message.text()) })
  if (!process.env.NAMEPLATE_QA_BASE_URL || new URL(process.env.NAMEPLATE_QA_BASE_URL).hostname === '127.0.0.1') await page.route('**/client-bootstrap.json*', route => route.fulfill({ json: { ConfigurationVersion: '2026.10.29.nameplate-qa', Desktop: { Version: 'QA' }, SolidWorksAddin: { Version: 'QA' } } }))
  await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { entries: [], salesPeople: '', presalesPeople: '', rowVersion: 0 }, customerName: '', canEdit: false } }))
  await page.route('**/api/projects/*/budget/assessments', route => route.fulfill({ json: [] }))
  const project = { id: projectId, code: 'MP-QA-001', name: '铭牌流程验收', owner: 'engineer', stage: '进行中', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', quantity: 1, deviceModel: 'AK-QA-001', serialNumbers: ['70000001'], organizationId: 'org-ks', executionUnitName: '自动化事业部', primaryProjectManager: 'admin', designers: ['engineer'], phaseOwners: { ElectricalHardware: 'hardware' }, canReadContent: true, effectiveProjectPermissions: ['project.edit'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  let hardware = false, confirmations = 0
  let plate = { projectId, enabled: false, powerSupply: '', dimensions: '', airPressure: '', weight: '', factoryDate: null as string | null, rowVersion: 0, executionSavedAt: null as string | null, hardwareSavedAt: null as string | null, executionSavedBy: null as string | null, releasePackageId: null as string | null, releasePackageNumber: null as string | null, confirmedBy: null as string | null }
  const view = () => ({ nameplate: plate, name: project.name, model: project.deviceModel, serialNumbers: project.serialNumbers, template: { title: '设备铭牌', labels: {}, rowVersion: 0 }, canEdit: !plate.releasePackageId, canEditExecution: !hardware, canEditHardware: hardware, canConfirm: hardware && !plate.releasePackageId, canManageTemplate: false })
  await page.route('**/api/projects/*/nameplate', route => {
    if (route.request().method() === 'PUT') {
      const input = route.request().postDataJSON()
      expect(input.expectedRowVersion).toBe(plate.rowVersion)
      if (hardware) expect(input.dimensions).toBe(plate.dimensions)
      else expect(input.powerSupply).toBe('')
      plate = { ...plate, ...input, rowVersion: plate.rowVersion + 1, executionSavedAt: hardware ? plate.executionSavedAt : '2026-10-29T01:00:00Z', hardwareSavedAt: hardware ? '2026-10-29T01:01:00Z' : plate.hardwareSavedAt, executionSavedBy: 'engineer' }
    }
    return route.fulfill({ json: view() })
  })
  await page.route('**/api/projects/*/nameplate/confirm', route => {
    expect(hardware).toBe(true)
    expect(route.request().postDataJSON().expectedRowVersion).toBe(plate.rowVersion)
    confirmations++
    plate = { ...plate, rowVersion: plate.rowVersion + 1, releasePackageId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', releasePackageNumber: 'MP-QA-001-MP-001', confirmedBy: 'hardware' }
    return route.fulfill({ json: view() })
  })
  const content = { name: project.name, model: project.deviceModel, serialNumber: '70000001', powerSupply: '380V 50Hz / 5A', ratedPower: 1.9, dimensions: '1500mm x 1800mm x 2200mm', airPressure: '0.5~0.7 MPa', weight: '12000 kg', factoryDate: '2026-10-01', confirmedBy: 'hardware', confirmedAt: '2026-10-29T01:00:00Z' }
  const state = { releasePackageId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', projectId, companyId: 'org-ks', projectCode: project.code, projectName: project.name, packageNumber: 'MP-QA-001-MP-001', scope: 'Nameplate', publishedAt: content.confirmedAt, flowMode: 'DepartmentHandover', lines: [{ id: 'nameplate-line', materialKey: 'MP|001', sourceBomItemIds: ['nameplate-item'], drawingNumber: '70000001', materialCode: 'MP-70000001', name: '设备铭牌', revision: 'A', unit: '001', requiredQuantity: 1, priority: 'Normal', nameplateContent: content }], lots: [], movements: [] }
  await page.route('**/api/production-tracking/projects*', route => route.fulfill({ json: [{ id: projectId, code: project.code, name: project.name, packages: [{ releasePackageId: state.releasePackageId, projectId, projectCode: project.code, projectName: project.name, packageNumber: state.packageNumber, scope: 'Nameplate', publishedAt: state.publishedAt, status: '待接收', totalLines: 1, qualifiedLines: 0, issuedLines: 0, urgentLines: 0, priorityLines: 0, atRiskLines: 0, unplannedLines: 1, totalQuantity: 1 }] }] }))
  await page.route(`**/api/production-tracking/status/releases/${state.releasePackageId}`, route => route.fulfill({ json: { state, rowVersion: 1 } }))
  await page.route(`**/api/production-tracking/status/releases/${state.releasePackageId}/external-suppliers`, route => route.fulfill({ json: { companyId: 'org-ks', categories: [], suppliers: [] } }))
  await page.route(`**/api/production-tracking/releases/${state.releasePackageId}/actions`, route => route.fulfill({ json: { actions: [], hint: '等待接收铭牌生产内容' } }))
  await page.setViewportSize({ width: 1440, height: 1000 })
  await page.goto(process.env.NAMEPLATE_QA_BASE_URL || '/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '信息', exact: true }).click()
  await page.getByRole('button', { name: '创建铭牌 MP-QA-001', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '铭牌 · MP-QA-001', exact: true })
  await dialog.getByRole('button', { name: '编辑铭牌', exact: true }).click()
  await dialog.getByText('启用铭牌', { exact: true }).click()
  await expect(dialog.getByRole('spinbutton', { name: '电压', exact: true })).toBeDisabled()
  for (const [name, value] of [['长度', '1500'], ['宽度', '1800'], ['高度', '2200'], ['重量', '12000']]) await dialog.getByRole('spinbutton', { name, exact: true }).fill(value)
  await dialog.getByRole('textbox', { name: '气压', exact: true }).fill('0.5~0.7')
  await dialog.getByLabel('出厂日期', { exact: true }).fill('2026-10')
  await dialog.getByLabel('出厂日期', { exact: true }).press('Enter')
  await dialog.getByRole('button', { name: '保存执行信息', exact: true }).click()
  await expect(dialog.getByLabel('铭牌填写分工')).toContainText('已填写')
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  const entry = page.getByRole('button', { name: '查看铭牌 MP-QA-001', exact: true })
  await expect(entry).toHaveText('执行已填写')
  const editableColor = await entry.evaluate(element => getComputedStyle(element).color)
  hardware = true
  await page.getByRole('button', { name: '查看铭牌 MP-QA-001', exact: true }).click()
  await dialog.getByRole('button', { name: '编辑铭牌', exact: true }).click()
  await expect(dialog.getByRole('spinbutton', { name: '长度', exact: true })).toBeDisabled()
  for (const [name, value] of [['电压', '380'], ['频率', '50'], ['电流', '5']]) await dialog.getByRole('spinbutton', { name, exact: true }).fill(value)
  await expect(dialog.getByLabel('额定功率', { exact: true })).toHaveText('1.9 kW')
  await page.screenshot({ path: join(process.env.NAMEPLATE_QA_OUTPUT_DIR || tmpdir(), 'nameplate-hardware-entry-state.png') })
  await dialog.getByRole('button', { name: '保存硬件信息', exact: true }).click()
  await expect(dialog.getByLabel('铭牌状态')).toContainText('待硬件确认')
  await dialog.getByRole('button', { name: '确认并发布', exact: true }).click()
  await expect(dialog).toContainText(state.packageNumber)
  expect(confirmations).toBe(1)
  await expect(dialog.getByRole('button', { name: '编辑铭牌', exact: true })).toHaveCount(0)
  await expect(dialog.getByLabel('铭牌状态')).toHaveText('铭牌已发布')
  const plateSections = ':scope > header, :scope > table, :scope > footer'
  const publishedMarkup = await dialog.getByLabel('铭牌信息', { exact: true }).locator(plateSections).evaluateAll(nodes => nodes.map(node => node.outerHTML))
  expect(publishedMarkup).toHaveLength(3)
  await dialog.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(entry).toHaveText('已发布')
  expect(await entry.evaluate(element => getComputedStyle(element).color)).not.toBe(editableColor)
  await page.screenshot({ path: join(process.env.NAMEPLATE_QA_OUTPUT_DIR || tmpdir(), 'nameplate-published-status.png') })
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  await page.getByRole('combobox', { name: '发布包排序' }).selectOption('project')
  const packageButton = page.locator('.production-workbench__package').filter({ hasText: state.packageNumber })
  const projectToggle = page.locator(`[aria-controls="production-project-packages-${projectId}"]`)
  await expect(projectToggle).toBeVisible()
  if (await projectToggle.getAttribute('aria-expanded') !== 'true') await projectToggle.click()
  await expect(packageButton).toBeVisible()
  await packageButton.click()
  await page.getByRole('button', { name: '查看铭牌内容 70000001', exact: true }).click()
  await expect(page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)')).toContainText(content.dimensions)
  await expect(page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)')).toContainText('70000001')
  await expect(page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)')).toContainText('公司统一铭牌标准')
  const productionPreview = page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)').getByLabel('铭牌信息', { exact: true })
  await expect(productionPreview).toBeVisible()
  expect(await productionPreview.locator(plateSections).evaluateAll(nodes => nodes.map(node => node.outerHTML))).toEqual(publishedMarkup)
  const serialQr = page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)').getByRole('img', { name: '铭牌序列号二维码', exact: true })
  await expect(serialQr).toBeVisible()
  await expect(serialQr).toHaveAttribute('title', content.serialNumber)
  await expect.poll(() => serialQr.evaluate(element => (element as HTMLImageElement).complete && (element as HTMLImageElement).naturalWidth > 0)).toBe(true)
  const pixels = await serialQr.evaluate(element => {
    const image = element as HTMLImageElement, canvas = document.createElement('canvas')
    canvas.width = image.naturalWidth; canvas.height = image.naturalHeight
    const context = canvas.getContext('2d')!
    context.fillStyle = '#fff'; context.fillRect(0, 0, canvas.width, canvas.height)
    context.drawImage(image, 0, 0)
    return { width: canvas.width, height: canvas.height, data: [...context.getImageData(0, 0, canvas.width, canvas.height).data] }
  })
  expect(jsQR(new Uint8ClampedArray(pixels.data), pixels.width, pixels.height)?.data).toBe(content.serialNumber)
  await expect(page.getByRole('button', { name: '批量下载 PDF', exact: true })).toHaveCount(0)
  await page.screenshot({ path: join(process.env.NAMEPLATE_QA_OUTPUT_DIR || tmpdir(), 'nameplate-serial-qr.png') })
  await page.setViewportSize({ width: 390, height: 844 })
  const panel = page.locator('.nameplate-content:visible:not([data-pdm-genie-layer] *)')
  expect(await panel.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  if (loginAnimationWarnings.length) console.info('已知环境提示：内网 HTTP 下登录背景动画无法使用 WebGPU；铭牌填写、发布及制造内容查看不受影响。')
})

test('project information shows family members and persists independent nameplates', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  let contactCanEdit = true
  let failContactSave = false
  let contactInformation = { entries: [] as Array<{ contact: string; phone: string; address: string; isShippingAddress: boolean; position?: string; remarks?: string }>, salesPeople: '', presalesPeople: '', projectId, customerContact: '', customerPhone: '', shippingAddress: '', shippingContact: '', shippingPhone: '', rowVersion: 0 }
  await page.route('**/api/projects/*/contact-information', route => {
    if (route.request().method() === 'PUT') {
      if (failContactSave) return route.fulfill({ status: 409, json: { message: '客户及发货信息已被修改，请刷新后重试。' } })
      const input = route.request().postDataJSON()
      expect(input.expectedRowVersion).toBe(contactInformation.rowVersion)
      expect(input.customerName).toBeUndefined()
      contactInformation = { ...contactInformation, ...input, rowVersion: contactInformation.rowVersion + 1 }
    }
    return route.fulfill({ json: { information: contactInformation, customerName: '自动带出客户公司', canEdit: contactCanEdit } })
  })
  const childId = '22222222-2222-2222-2222-222222222222'
  const root = { id: projectId, code: 'PRJ-REAL-001', canManageMainStaffing: true, canAssignDesigners: true, executionUnitId: 'ks-division', name: '真实装配项目', owner: 'engineer', stage: '进行中', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', quantity: 1, deviceModel: 'AK-ROOT-001', serialNumbers: ['70000001'], organizationId: 'org-ks', executionUnitName: '自动化事业部', primaryProjectManager: 'admin', collaborativeProjectManagers: [], designLeads: ['engineer'], designers: [], phaseOwners: { StandardProcurement: 'engineer' }, canReadContent: true, effectiveProjectPermissions: ['project.edit', 'project.plan.edit'] }
  const child = { ...root, id: childId, code: 'PRJ-REAL-001-1', name: '子项目设备', parentProjectId: projectId, rootProjectId: projectId, childSequence: 1, deviceModel: 'AK-CHILD-001', serialNumbers: ['70000002'], designers: ['engineer'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [root, child] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: root }))
  await page.route(`**/api/projects/${childId}`, route => route.fulfill({ json: child }))
  let staffingWrites = 0
  let phaseWrites = 0
  await page.route('**/api/projects/*/staffing', route => {
    staffingWrites++
    Object.assign(root, route.request().postDataJSON())
    return route.fulfill({ json: root })
  })
  await page.route('**/api/projects/*/phase-owners', route => {
    phaseWrites++
    Object.assign(root, route.request().postDataJSON())
    return route.fulfill({ json: root })
  })
  await page.route('**/api/projects/*/designers', route => {
    const project = route.request().url().includes(childId) ? child : root
    Object.assign(project, route.request().postDataJSON())
    return route.fulfill({ json: project })
  })
  await page.route(`**/api/projects/${childId}/**`, route => route.fallback({ url: route.request().url().replace(childId, projectId) }))
  await page.route(`**/api/projects/${projectId}/release-preview-items`, route => route.fulfill({ json: [] }))
  await page.route('**/api/quality/validation-plan-approval-tasks/mine', route => route.fulfill({ json: [] }))
  const template = { title: '设备铭牌', labels: { name: '名称', model: '型号', serial: '序列号', powerSupply: '电源', dimensions: '尺寸', airPressure: '气压', weight: '重量', factoryDate: '出厂日期' }, rowVersion: 0 }
  let canEditNameplate = true
  const records = new Map([root, child].map(project => [project.id, { projectId: project.id, enabled: false, powerSupply: '', dimensions: '', airPressure: '', weight: '', factoryDate: null as string | null, rowVersion: 0 }]))
  await page.route('**/api/projects/*/nameplate', route => {
    const id = new URL(route.request().url()).pathname.split('/')[3]!
    const project = id === projectId ? root : child
    if (route.request().method() === 'PUT') {
      const input = route.request().postDataJSON()
      expect(input.expectedRowVersion).toBe(records.get(id)!.rowVersion)
      records.set(id, { ...records.get(id)!, ...input, rowVersion: input.expectedRowVersion + 1 })
    }
    return route.fulfill({ json: { nameplate: records.get(id), name: project.name, model: project.deviceModel, serialNumbers: project.serialNumbers, template, canEdit: canEditNameplate, canManageTemplate: true, canEditExecution: canEditNameplate, canEditHardware: canEditNameplate, canConfirm: false } })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`) })
  await page.setViewportSize({ width: 1518, height: 855 })
  await page.route('**/api/organization-directory', route => route.fulfill({ json: { ...organizationDirectory, users: organizationDirectory.users.map(user => user.username === 'engineer' ? { ...user, roles: ['Engineer', 'HardwareEngineer'] } : user), memberships: [...organizationDirectory.memberships, { unitId: 'ks-department', username: 'new-user', isPrimary: true }] } }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '信息', exact: true }).click()
  const info = page.getByLabel('项目信息', { exact: true })
  await expect(info.getByLabel('项目基本信息列表').locator('tbody tr')).toHaveCount(2)
  const contacts = info.getByRole('form', { name: '客户及发货信息', exact: true })
  await expect(contacts).toContainText('自动带出客户公司')
  await contacts.getByRole('button', { name: '新增', exact: true }).click()
  await contacts.getByRole('textbox', { name: '联系人 1', exact: true }).fill('张先生')
  await contacts.getByRole('textbox', { name: '联系方式 1', exact: true }).fill('13800000000')
  for (const index of [2, 3]) {
    await contacts.getByRole('button', { name: '新增', exact: true }).click()
    await contacts.getByRole('textbox', { name: '联系人 ' + index, exact: true }).fill('收货联系人' + index)
    await contacts.getByRole('textbox', { name: '收货地址 ' + index, exact: true }).fill('测试地址' + index)
    await contacts.getByRole('combobox', { name: '地址用途 ' + index, exact: true }).selectOption({ label: '收货地址' })
  }
  await contacts.getByRole('textbox', { name: '职位 1', exact: true }).fill('采购经理')
  await contacts.getByRole('textbox', { name: '备注 1', exact: true }).fill('工作日联系')
  await expect(contacts.getByRole('columnheader')).toHaveText(['序号', '用途', '联系人', '联系方式', '职位', '备注', '收货地址', '操作'])
  for (const label of ['销售经理', '售前工程师']) {
    await info.getByRole('button', { name: '分配' + label, exact: true }).click()
    const selectDialog = page.getByRole('dialog', { name: '分配' + label, exact: true })
    await selectDialog.locator('.el-select').click()
    const combo = selectDialog.getByRole('combobox', { name: '选择销售经理或售前工程师' })
    await page.locator('#' + await combo.getAttribute('aria-controls')).getByRole('option', { name: '真实工程师', exact: true }).click()
    await selectDialog.getByRole('button', { name: '完成人员选择' }).click()
  }
  await contacts.getByRole('button', { name: '保存客户信息', exact: true }).click()
  await expect.poll(() => contactInformation.rowVersion).toBe(1)
  expect(contactInformation.entries.filter(entry => entry.isShippingAddress)).toHaveLength(2)
  expect(contactInformation.entries[0]!.address).toBe('')
  expect(contactInformation.salesPeople).toBe('engineer')
  expect(contactInformation.entries[0]!.position).toBe('采购经理')
  expect(contactInformation.entries[0]!.remarks).toBe('工作日联系')
  await contacts.getByRole('button', { name: '刷新客户信息', exact: true }).click()
  await expect(contacts.locator('tbody input, tbody select')).toHaveCount(0)
  await expect(contacts.locator('tbody tr').nth(1)).toContainText('测试地址2')
  await expect(contacts.getByRole('button', { name: '编辑联系人 2', exact: true })).toBeVisible()
  await expect(contacts.locator('tr.is-shipping')).toHaveCount(2)
  const personnel = info.getByLabel('项目人员信息列表')
  await expect(personnel.locator('tbody tr')).toHaveCount(1)
  await expect(personnel.getByRole('columnheader', { name: '设计人员', exact: true })).toBeVisible()
  await expect(info.getByLabel('项目基本信息列表').locator('tbody tr').nth(1)).toContainText('真实工程师')
  expect(await personnel.locator('table').evaluate(el => el.scrollWidth <= el.clientWidth)).toBeTruthy()
  const buttons = await contacts.locator('header .el-button').evaluateAll(elements => elements.map(el => ({ width: el.getBoundingClientRect().width, height: el.getBoundingClientRect().height })))
  expect(buttons).toEqual([{ width: 80, height: 28 }, { width: 80, height: 28 }, { width: 80, height: 28 }])
  expect(await personnel.evaluate(el => el.compareDocumentPosition(document.querySelector('[aria-label="项目基本信息列表"]')!) & Node.DOCUMENT_POSITION_FOLLOWING)).toBeTruthy()
  await page.screenshot({ path: testInfo.outputPath('project-contact-information.png') })
  await info.getByRole('button', { name: '分配团队人员', exact: true }).click()
  const team = page.getByRole('dialog', { name: '分配项目团队', exact: true })
  await expect(team.getByRole('combobox')).toHaveCount(15)
  const hardware = page.getByRole('combobox', { name: '硬件工程师', exact: true })
  await team.locator('.el-select').filter({ has: hardware }).click()
  const hardwareOptions = page.locator('#' + await hardware.getAttribute('aria-controls'))
  await expect(hardwareOptions.getByRole('option')).toHaveText(['真实工程师', '待分配人员'])
  await hardwareOptions.getByRole('option', { name: '真实工程师', exact: true }).click()
  await team.getByText('分配项目团队', { exact: true }).click()
  await expect(team.getByRole('combobox', { name: '项目经理', exact: true })).toBeDisabled()
  await expect(team.getByRole('combobox', { name: '主设计', exact: true })).toBeEnabled()
  await expect(team.getByRole('combobox', { name: '协同项目经理', exact: true })).toBeEnabled()
  await page.screenshot({ animations: 'disabled', path: testInfo.outputPath('project-complete-team.png') })
  await team.locator('.el-select').filter({ has: page.getByRole('combobox', { name: '团队售前工程师', exact: true }) }).click()
  await page.locator('#' + await team.getByRole('combobox', { name: '团队售前工程师' }).getAttribute('aria-controls')).getByRole('option', { name: '真实工程师', exact: true }).click()
  await team.getByText('分配项目团队', { exact: true }).click()
  await team.locator('.el-select').filter({ has: page.getByRole('combobox', { name: '质量', exact: true }) }).click()
  await page.locator('#' + await team.getByRole('combobox', { name: '质量', exact: true }).getAttribute('aria-controls')).getByRole('option', { name: '真实工程师', exact: true }).click()
  await expect(team.getByRole('combobox', { name: '质量', exact: true })).not.toBeFocused()
  await team.getByRole('combobox', { name: '质量', exact: true }).press('Escape')
  await expect(page.locator('#' + await team.getByRole('combobox', { name: '质量', exact: true }).getAttribute('aria-controls'))).not.toBeVisible()
  await team.getByRole('combobox', { name: '质量', exact: true }).click()
  await page.locator('#' + await team.getByRole('combobox', { name: '质量', exact: true }).getAttribute('aria-controls')).getByRole('option', { name: '待分配人员', exact: true }).click()
  await team.getByText('分配项目团队', { exact: true }).click()
  await team.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(team).not.toBeVisible()
  expect(staffingWrites).toBe(1)
  expect(contactInformation.presalesPeople).toBe('')
  expect(phaseWrites).toBe(1)
  await expect(personnel.locator('thead th').nth(4)).toHaveText('硬件工程师')
  await expect(personnel.locator('tbody td').nth(4)).toHaveText('真实工程师')
  await expect(personnel.locator('tbody td').last()).toHaveText('真实工程师、待分配人员')
  await info.getByRole('button', { name: '分配设计人员 PRJ-REAL-001', exact: true }).click()
  const engineerDialog = page.getByRole('dialog', { name: '分配设计人员 · PRJ-REAL-001', exact: true })
  await engineerDialog.locator('.el-select').filter({ has: page.getByRole('combobox', { name: '设计人员', exact: true }) }).click()
  await page.locator('#' + await engineerDialog.getByRole('combobox', { name: '设计人员', exact: true }).getAttribute('aria-controls')).getByRole('option', { name: '真实工程师', exact: true }).click()
  await engineerDialog.getByText('分配设计人员 · PRJ-REAL-001', { exact: true }).click()
  root.primaryProjectManager = 'engineer'
  await engineerDialog.getByRole('button', { name: '保存人员分配', exact: true }).click()
  await expect(engineerDialog).not.toBeVisible()
  expect(root.designers).toEqual(['engineer'])
  await expect(info.getByRole('button', { name: '分配团队人员', exact: true })).toBeVisible()
  failContactSave = true
  await contacts.getByRole('button', { name: '编辑联系人 1', exact: true }).click()
  await contacts.getByRole('textbox', { name: '联系人 1', exact: true }).fill('未保存联系人')
  await contacts.getByRole('button', { name: '保存客户信息', exact: true }).click()
  await expect(contacts.getByRole('alert')).toContainText('已被修改')
  expect(contactInformation.entries[0]!.contact).toBe('张先生')
  errors.length = 0
  failContactSave = false
  contactCanEdit = false
  await contacts.getByRole('button', { name: '刷新客户信息', exact: true }).click()
  await expect(contacts.getByRole('textbox')).toHaveCount(0)
  await expect(contacts.getByRole('button', { name: '保存客户信息' })).toHaveCount(0)
  await expect(contacts).toContainText('张先生')
  await expect(personnel).toContainText('真实工程师')
  await expect(contacts).toContainText('采购经理')
  await expect(contacts).toContainText('工作日联系')
  await page.screenshot({ path: testInfo.outputPath('project-information-people.png') })
  await info.getByRole('button', { name: '创建铭牌 PRJ-REAL-001', exact: true }).click()
  const nameplate = page.getByRole('dialog', { name: '铭牌 · PRJ-REAL-001', exact: true })
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('AK-ROOT-001')
  const dialogSize = await nameplate.locator('.el-dialog').boundingBox()
  const plateSize = await nameplate.getByLabel('铭牌信息').boundingBox()
  expect(dialogSize!.width).toBe(620)
  expect(dialogSize!.width - plateSize!.width).toBeLessThanOrEqual(80)
  await expect(nameplate.getByLabel('铭牌信息').locator('input')).toHaveCount(0)
  await nameplate.getByRole('button', { name: '编辑铭牌', exact: true }).click()
  await expect(nameplate.getByRole('spinbutton', { name: '电压', exact: true })).toBeDisabled()
  await expect(nameplate.getByRole('textbox', { name: '气压', exact: true })).toHaveValue('0.5~0.7')
  const currentMonth = await page.evaluate(() => { const now = new Date(); return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}` })
  await expect(nameplate.getByLabel('出厂日期', { exact: true })).toHaveValue(currentMonth)
  await nameplate.getByText('启用铭牌', { exact: true }).click()
  await nameplate.getByRole('spinbutton', { name: '电压', exact: true }).fill('220')
  await nameplate.getByRole('spinbutton', { name: '频率', exact: true }).fill('50')
  await nameplate.getByRole('spinbutton', { name: '电流', exact: true }).fill('4')
  await expect(nameplate.getByLabel('额定功率', { exact: true })).toHaveText('0.88 kW')
  await nameplate.getByRole('spinbutton', { name: '长度', exact: true }).fill('1200')
  await nameplate.getByRole('spinbutton', { name: '宽度', exact: true }).fill('1200')
  await nameplate.getByRole('spinbutton', { name: '高度', exact: true }).fill('2200')
  await nameplate.getByRole('textbox', { name: '气压', exact: true }).fill('0.6')
  await nameplate.getByRole('spinbutton', { name: '重量', exact: true }).fill('500')
  await nameplate.getByLabel('出厂日期', { exact: true }).fill('2026-10')
  await nameplate.getByLabel('出厂日期', { exact: true }).press('Enter')
  await nameplate.getByRole('button', { name: '保存铭牌', exact: true }).click()
  await expect.poll(() => records.get(projectId)!.rowVersion).toBe(1)
  expect(records.get(projectId)!.factoryDate).toBe('2026-10-01')
  await expect(nameplate.getByRole('button', { name: '维护模板', exact: true })).toHaveCount(0)
  expect(records.get(projectId)!.powerSupply).toBe('220V 50Hz / 4A')
  expect(records.get(projectId)!.dimensions).toBe('1200mm x 1200mm x 2200mm')
  expect(records.get(projectId)!.weight).toBe('500 kg')
  expect(records.get(projectId)!.airPressure).toBe('0.6 MPa')
  await expect(nameplate.getByLabel('铭牌信息').locator('input')).toHaveCount(0)
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('0.6 MPa')
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('500 kg')
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('1200mm x 1200mm x 2200mm')
  const selectedNameplate = await nameplate.getByLabel('铭牌信息').evaluate(element => {
    const range = document.createRange()
    range.selectNodeContents(element)
    const selection = window.getSelection()!
    selection.removeAllRanges()
    selection.addRange(range)
    const text = selection.toString()
    selection.removeAllRanges()
    return text
  })
  for (const value of ['220V 50Hz / 4A', '0.88 kW', '0.6 MPa', '500 kg', '1200mm x 1200mm x 2200mm', '2026-10', 'AK-ROOT-001', '70000001']) expect(selectedNameplate).toContain(value)
  await page.screenshot({ path: testInfo.outputPath('project-nameplate.png') })
  await nameplate.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(nameplate).toBeHidden()
  await info.getByRole('button', { name: '创建铭牌 PRJ-REAL-001-1', exact: true }).click()
  const childNameplate = page.getByRole('dialog', { name: '铭牌 · PRJ-REAL-001-1', exact: true })
  await expect(childNameplate.getByLabel('铭牌信息')).toContainText('70000002')
  await expect(childNameplate.getByLabel('铭牌信息').locator('input')).toHaveCount(0)
  await childNameplate.getByRole('button', { name: '编辑铭牌', exact: true }).click()
  await expect(childNameplate.getByRole('spinbutton', { name: '电压', exact: true })).toHaveValue('')
  await expect(childNameplate.getByRole('checkbox', { name: '启用铭牌', exact: true })).not.toBeChecked()
  await childNameplate.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(childNameplate).toBeHidden()
  await info.getByRole('button', { name: '查看铭牌 PRJ-REAL-001', exact: true }).click()
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('220V 50Hz / 4A')
  await expect(nameplate.getByLabel('铭牌信息').locator('input')).toHaveCount(0)
  await nameplate.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(nameplate).toBeHidden()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  const projectList = page.getByLabel('项目列表', { exact: true })
  await projectList.getByRole('tab', { name: '全部项目', exact: true }).click()
  await expect(projectList.getByRole('columnheader', { name: '铭牌', exact: true })).toBeVisible()
  await projectList.getByRole('button', { name: '查看铭牌 PRJ-REAL-001', exact: true }).click()
  await expect(nameplate.getByLabel('铭牌信息')).toContainText('220V 50Hz / 4A')
  await expect(nameplate.getByLabel('铭牌信息').locator('input')).toHaveCount(0)
  await nameplate.getByRole('button', { name: '关闭', exact: true }).click()
  await expect(nameplate).toBeHidden()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '发布', exact: true }).click()
  await expect(page.locator('.pdm-release-stream-card')).toHaveCount(3)
  await expect(page.locator('.pdm-release-overview-grid')).not.toContainText('历史组合发布')
  canEditNameplate = false
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '信息', exact: true }).click()
  const childRow = info.getByLabel('项目基本信息列表').locator('tbody tr').filter({ hasText: 'PRJ-REAL-001-1' })
  await expect(childRow.locator('td').last()).toHaveText('未启用')
  await expect(childRow.getByRole('button', { name: '查看铭牌 PRJ-REAL-001-1', exact: true })).toHaveCount(0)
  await expect(info.getByRole('button', { name: '查看铭牌 PRJ-REAL-001', exact: true })).toBeEnabled()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('project overview renders five-stage progress and shipping countdown', async ({ page }, testInfo) => {
  async function reopenOverview() {
    const tabs = page.getByRole('navigation', { name: '项目功能' })
    await tabs.getByRole('button', { name: '信息', exact: true }).click()
    await tabs.getByRole('button', { name: '概览', exact: true }).click()
  }
  await mockPlanCompanionPanels(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/validation-plans/*/execution-records', route => route.fulfill({ json: [] }))
  await page.clock.setFixedTime(new Date('2026-09-18T12:00:00+08:00'))
  await page.route('**/api/quality/validation-plan-approval-tasks/mine', route => route.fulfill({ json: [] }))
  const overviewProject = { id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: 'engineer', stage: '进行中', vaultLocation: 'D:\\PDM\\PRJ-REAL-001', releaseLocation: 'D:\\Release\\PRJ-REAL-001', isActive: true, organizationId: 'org-ks', quantity: 1, serialNumbers: ['70000001'], executionUnitName: '自动化事业部', primaryProjectManager: 'engineer', collaborativeProjectManagers: [], designLead: 'engineer', designers: ['engineer'], phaseOwners: { StandardProcurement: 'engineer' }, canManageMainStaffing: true, canAssignDesigners: true, effectiveProjectPermissions: ['release.view', 'project.record.manage', 'project.content.write'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [overviewProject] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: overviewProject }))
  await page.route('**/api/projects/*/release-packages/change-overview', route => route.fulfill({ json: [
    { category: 'All', count: 3, reasons: [{ reason: '买错物料', count: 2 }, { reason: '图纸错误', count: 1 }] },
    { category: 'Standard', count: 2, reasons: [{ reason: '买错物料', count: 2 }] },
    { category: 'NonStandard', count: 1, reasons: [{ reason: '图纸错误', count: 1 }] },
    { category: 'Electrical', count: 0, reasons: [] },
  ] }))
  let isLagging = false
  let isAtRisk = false
  await page.route(`**/api/projects/${projectId}/plan/portfolio`, route => route.fulfill({ json: {
    rootProjectId: projectId, currentStage: 'Design', completionPercent: 62, laggingProjectCount: 0, riskProjectCount: 0, plannedStart: '2026-08-01', plannedFinish: '2026-10-18',
    projects: [{ projectId, projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', isRoot: true, hasPlan: true, completionPercent: 62, plannedFinish: '2026-10-18', isLagging, isAtRisk, plan: {
      id: 'plan-1', projectId, currentStage: 'Design', plannedStart: '2026-08-01', plannedFinish: '2026-10-18', approvalStatus: 'Approved', stages: [{ code: 'Design', name: '设计' }], tasks: [
        { id: 'task-drawing', name: '完成图纸审核', stage: 'Design', assignee: 'engineer', plannedStart: '2026-09-16', plannedFinish: '2026-09-18', actualStart: isLagging || isAtRisk ? '2026-09-16' : undefined, actualFinish: isLagging || isAtRisk ? '2026-09-17' : undefined, completionPercent: 40, status: 'InProgress', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 1, durationDays: 3 },
        { id: 'task-bom', name: '标准件BOM核对', stage: 'Design', assignee: 'engineer', plannedStart: '2026-09-17', plannedFinish: '2026-09-19', completionPercent: 0, status: 'NotStarted', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 2, durationDays: 3 },
        { id: 'task-material', name: '备料主任务', stage: 'MaterialPreparation', plannedStart: '2026-09-17', plannedFinish: '2026-09-19', completionPercent: 100, status: 'Completed', predecessorTaskIds: [], weight: 1, isMilestone: false, sortOrder: 3, durationDays: 3 },
      ],
    } }],
  } }))
  await page.route(`**/api/projects/${projectId}/validation-plan`, route => route.fulfill({ json: { id: 'validation-1', projectId, revisionNumber: 1, state: 'PendingApproval', items: [], approvalTasks: [], attachments: [], createdBy: 'engineer', createdAt: '2026-09-10', updatedBy: 'engineer', updatedAt: '2026-09-10', rowVersion: 1 } }))
  await page.route('**/api/validation-plan-summaries', route => route.fulfill({ json: {
    plans: [{ id: 'validation-1', projectId, revisionNumber: 1, state: 'PendingApproval', itemCount: 0, approvalTasks: [], attachments: [], updatedAt: '2026-09-10', rowVersion: 1 }],
    deniedProjectIds: [],
  } }))
  await page.route(`**/api/material-relations/projects/${projectId}/completeness`, route => route.fulfill({ json: { projectId, isComplete: false, mainMaterialCount: 2, incompleteGroupCount: 2, mainMaterials: [] } }))
  await page.route(`**/api/projects/${projectId}/procurement-tracking`, route => route.fulfill({ json: { projectId, projectCode: 'PRJ-REAL-001', hasPublishedBom: true, items: [
    { sequence: 1, projectCode: 'PRJ-REAL-001', materialCode: 'MAT-001', materialName: '关键传感器', impactStage: 'Assembly', quantity: 1, bomKind: 'Electrical', purchaseRequisitionNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderNumbers: [], purchaseOrderStatus: '未采购', purchaseQuantity: 0, arrivedQuantity: 0, details: [] },
    { sequence: 2, projectCode: 'PRJ-REAL-001', materialCode: 'MAT-002', materialName: '普通紧固件', impactStage: null, quantity: 2, bomKind: 'Standard', purchaseRequisitionNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderNumbers: [], purchaseOrderStatus: '未采购', purchaseQuantity: 0, arrivedQuantity: 0, details: [] },
  ] } }))
  await page.route(`**/api/projects/${projectId}/manager-notes`, route => route.fulfill({ json: { id: 'note-1', actor: 'engineer', action: 'project.manager-note', entityType: 'Project', entityId: projectId, detail: '风险已同步', occurredAt: '2026-09-25T09:00:00Z' } }))
  let todoRequest: { content?: string; dueDate?: string; recipientUsernames?: string[] } | undefined
  await page.route(`**/api/projects/${projectId}/todos`, route => {
    todoRequest = route.request().postDataJSON()
    return route.fulfill({ json: [] })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)

  const overview = page.getByLabel('工作台主页面')
  await expect(overview.getByLabel('项目状态与下一步')).toContainText('设计阶段')
  await expect(overview.getByLabel('项目状态与下一步')).toContainText('项目进度 62%')
  await expect(overview.getByLabel('项目状态与下一步')).toContainText('2026/10/18')
  await expect(overview.getByLabel('三行项目进度')).toContainText('设计')
  const progressCard = await overview.getByLabel('三行项目进度').evaluate(element => ({ radius: getComputedStyle(element).borderRadius, shadow: getComputedStyle(element).boxShadow, background: getComputedStyle(element).backgroundColor }))
  const shippingCard = await overview.getByLabel('发货倒计时').evaluate(element => ({ radius: getComputedStyle(element).borderRadius, shadow: getComputedStyle(element).boxShadow, background: getComputedStyle(element).backgroundColor }))
  expect(progressCard).toEqual(shippingCard)
  expect(progressCard.shadow).not.toBe('none')
  await page.screenshot({ path: testInfo.outputPath('overview-floating-progress.png'), fullPage: false })
  await expect(overview.getByLabel('实际进度')).toContainText('未填报实际日期')
  await expect(overview.getByLabel('当前计划').locator('button').first()).toHaveAttribute('title', /2026-09-16 — 2026-09-19/)
  await expect(overview.getByLabel('初始基线')).toContainText('未建立基线')
  await expect(overview.locator('.pdm-overview-timeline__legend')).toHaveCount(0)
  await expect(overview.getByLabel('每日时间轴')).toHaveCount(0)
  const timeAxis = overview.getByLabel('计划时间刻度')
  const tickDates = await timeAxis.locator('time').evaluateAll(ticks => ticks.map(tick => (tick as HTMLTimeElement).dateTime))
  expect(tickDates.length).toBeGreaterThan(2)
  expect(tickDates[0]).toBe('2026-08-01')
  expect(tickDates.at(-1)).toBe('2026-10-18')
  expect(tickDates.every((date, index) => index === 0 || date > tickDates[index - 1]!)).toBe(true)
  await page.setViewportSize({ width: 1518, height: 855 })
  const tickBoxes = await timeAxis.locator('time').evaluateAll(ticks => ticks.filter(tick => tick.textContent).map(tick => ({ left: tick.getBoundingClientRect().left, right: tick.getBoundingClientRect().right })))
  expect(tickBoxes.every((box, index) => index === 0 || box.left >= tickBoxes[index - 1]!.right + 4)).toBe(true)
  const axisBox = await timeAxis.locator('.pdm-overview-timeline__axis').boundingBox()
  const trackBox = await overview.getByLabel('当前计划').locator('.pdm-overview-timeline__track').boundingBox()
  expect(Math.abs(axisBox!.x - trackBox!.x)).toBeLessThanOrEqual(1)
  expect(Math.abs(axisBox!.width - trackBox!.width)).toBeLessThanOrEqual(1)
  await overview.getByLabel('项目状态与下一步').screenshot({ path: testInfo.outputPath('timeline-date-scale.png') })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await expect(overview.locator('.pdm-overview-timeline__day-line')).toHaveCount(0)
  await expect(overview.getByLabel('三行项目进度')).not.toContainText('今天')
  await expect(overview.locator('.pdm-overview-timeline__milestone')).toHaveCount(0)
  const dateArrows = overview.locator('.pdm-overview-timeline__today-arrow')
  await expect(dateArrows).toHaveCount(1)
  await expect(overview.getByLabel('实际进度').locator('.pdm-overview-timeline__today-arrow')).toHaveCount(0)
  for (const arrow of await dateArrows.all()) {
    await expect(arrow).toHaveClass(/is-success/)
    await expect(arrow).toHaveAttribute('title', '2026-09-18 · 正常')
    expect(await arrow.evaluate(element => {
      const probe = document.createElement('i'); probe.style.color = 'var(--pdm-green)'; element.appendChild(probe)
      const matches = getComputedStyle(element).borderBottomColor === getComputedStyle(probe).color; probe.remove(); return matches
    })).toBe(true)
  }
  await overview.getByLabel('项目状态与下一步').screenshot({ path: testInfo.outputPath('timeline-no-actual-arrow.png') })
  await expect(overview.locator('.pdm-overview-timeline__truck')).toHaveCount(1)
  isLagging = true
  await reopenOverview()
  const speeder = overview.getByRole('img', { name: '计划发货日期 2026-09-19' })
  await expect(speeder).toBeVisible()
  await expect(dateArrows).toHaveCount(2)
  await expect(dateArrows.first()).toHaveClass(/is-danger/)
  const arrowPositions = await dateArrows.evaluateAll(elements => elements.map(element => element.getBoundingClientRect().x))
  expect(arrowPositions[0]).toBe(arrowPositions[1])
  const actualBar = await overview.getByLabel('实际进度').locator('.pdm-overview-timeline__segment').boundingBox()
  const plannedDesignBar = await overview.getByLabel('当前计划').locator('.pdm-overview-timeline__segment').first().boundingBox()
  expect(actualBar!.x).toBeCloseTo(plannedDesignBar!.x, 0)
  expect(actualBar!.width / plannedDesignBar!.width).toBeCloseTo(.2, 2)
  const speederBox = await speeder.boundingBox()
  const shipMarker = await overview.getByLabel('实际进度').locator('.pdm-overview-timeline__track').evaluate(element => {
    const marker = getComputedStyle(element, '::after')
    return { x: element.getBoundingClientRect().left + Number.parseFloat(marker.left), width: marker.width,
      border: marker.borderLeftStyle, top: marker.top, bottom: marker.bottom }
  })
  expect(shipMarker).toMatchObject({ width: '1px', border: 'dashed', top: '0px', bottom: '0px' })
  expect(speederBox!.x - shipMarker.x).toBeCloseTo(4, 0)
  expect(speederBox!.height).toBeLessThanOrEqual(27)
  expect(Math.abs(speederBox!.y + speederBox!.height / 2 - actualBar!.y - actualBar!.height / 2)).toBeLessThanOrEqual(.5)
  expect(await speeder.locator('.pdm-overview-truck__body').evaluate(element => getComputedStyle(element).animationName)).toBe('pdm-truck-motion')
  await overview.getByLabel('项目状态与下一步').screenshot({ path: testInfo.outputPath('timeline-truck.png') })
  await page.emulateMedia({ reducedMotion: 'reduce' })
  expect(await speeder.locator('.pdm-overview-truck__body').evaluate(element => getComputedStyle(element).animationName)).toBe('none')
  await page.emulateMedia({ reducedMotion: 'no-preference' })
  isAtRisk = true
  isLagging = false
  await reopenOverview()
  await expect(dateArrows.first()).toHaveClass(/is-warning/)
  await overview.getByLabel('项目状态与下一步').screenshot({ path: testInfo.outputPath('timeline-truck-risk.png') })
  isAtRisk = false
  await reopenOverview()
  await expect(overview.getByRole('button', { name: '刷新项目概览' })).toHaveCount(0)
  await expect(dateArrows.first()).toHaveClass(/is-success/)
  await expect(overview.getByLabel('项目待办与风险').locator('.pdm-overview-alerts > *')).toHaveCount(3)
  await expect(overview.getByRole('button', { name: '查看关键物料' })).toHaveCount(0)
  await expect(overview.getByLabel('项目核心业务概览').locator('article')).toHaveCount(1)
  await expect(overview.getByLabel('当前阶段任务')).toHaveCount(0)
  const portfolio = overview.getByLabel('项目总览')
  await expect(portfolio.locator('thead th')).toHaveText(['项目', '执行', '阶段', '计划完成', '剩余工期', '进度', '负责人', '当前', '状态', '备注'])
  const portfolioRow = portfolio.locator('tbody tr').first()
  const portfolioProgress = portfolioRow.locator('.pdm-project-portfolio__progress')
  await expect(portfolioProgress.locator(':scope > em')).toHaveText('62%')
  expect(await portfolioProgress.evaluate(element => getComputedStyle(element).gridTemplateRows)).toBe('14px 10px')
  const [progressValue, progressBar] = await Promise.all([portfolioProgress.locator(':scope > em').boundingBox(), portfolioProgress.locator(':scope > i').boundingBox()])
  expect(progressValue!.y).toBeLessThan(progressBar!.y)
  const executionCell = portfolioRow.locator('td').nth(1)
  await expect(executionCell).toHaveText('真实工程师')
  const executionInitial = executionCell.locator('.pdm-person-initial')
  const ownerInitial = portfolioRow.locator('td').nth(6).locator('.pdm-person-initial')
  await expect(executionInitial).toHaveAttribute('data-initial', '真')
  await expect(ownerInitial).toHaveAttribute('style', (await executionInitial.getAttribute('style'))!)
  await expect(portfolioRow.locator('td').nth(2)).toHaveText('设计')
  await expect(portfolioRow.locator('td').nth(3)).toHaveText('2026/09/19')
  await expect(portfolioRow.locator('td').nth(3)).toHaveAttribute('title', /当前主任务“设计”/)
  await expect(portfolioRow.locator('td').nth(4)).toHaveText(/^(逾期 \d+ 天|剩余 \d+ 天)$/)
  await expect(portfolioRow.locator('td').nth(7)).toContainText('完成图纸审核')
  await expect(portfolioRow.locator('td').nth(7)).toHaveAttribute('title', /完成图纸审核/)
  const manageRecord = portfolio.getByRole('button', { name: '维护 PRJ-REAL-001 的日志' })
  await expect(manageRecord).toBeVisible()
  await manageRecord.click()
  const managerNoteDialog = page.getByRole('dialog', { name: '项目日志 · PRJ-REAL-001' })
  await expect(managerNoteDialog).toBeVisible()
  await managerNoteDialog.getByLabel('项目备注内容').fill('风险已同步')
  await managerNoteDialog.getByRole('button', { name: '保存记录' }).click()
  await expect(managerNoteDialog).toBeHidden()
  await manageRecord.click()
  await expect(managerNoteDialog).toBeVisible()
  await managerNoteDialog.getByLabel('项目备注内容').fill('确认客户现场准备情况')
  await managerNoteDialog.getByLabel('待办截止日期').fill('2026-10-01')
  await managerNoteDialog.locator('.pdm-project-todo-settings .el-select__wrapper').click()
  await page.getByRole('option', { name: /真实工程师/ }).click()
  await managerNoteDialog.getByRole('button', { name: '保存记录' }).click()
  await expect(managerNoteDialog).toBeHidden()
  expect(todoRequest).toEqual({ content: '确认客户现场准备情况', dueDate: '2026-10-01', recipientUsernames: ['engineer'] })
  await expect(page.getByLabel('工作台主页面')).toBeVisible()
  expect(await portfolio.locator('thead th').last().evaluate(cell => cell.getBoundingClientRect().right <= cell.closest('.pdm-project-portfolio__table-wrap')!.getBoundingClientRect().right)).toBe(true)
  expect(await portfolio.locator('thead th, tbody tr:not(.is-empty) td').evaluateAll(cells => cells.every(cell => getComputedStyle(cell).textAlign === 'center'))).toBe(true)
  const notesLayout = await portfolioRow.locator('td').last().evaluate(cell => {
    const button = cell.querySelector('button')!
    const cellBox = cell.getBoundingClientRect()
    const buttonBox = button.getBoundingClientRect()
    return { height: Math.round(cellBox.height), rightInset: Math.round(cellBox.right - buttonBox.right) }
  })
  expect(notesLayout.height).toBeLessThanOrEqual(44)
  expect(notesLayout.rightInset).toBeGreaterThanOrEqual(5)
  const releasePanel = overview.getByLabel('发布详情', { exact: true })
  const releaseCount = releasePanel.getByLabel('增补／变更总次数').locator('strong')
  const releaseCategory = releasePanel.getByLabel('发布物料类别')
  await expect(releaseCount).toHaveText('3次')
  await expect(releasePanel.locator('.release-reason-label')).toHaveText(['买错物料', '图纸错误'])
  await releaseCategory.selectOption('Standard')
  await expect(releaseCount).toHaveText('2次')
  await expect(releasePanel.locator('.release-reason-label')).toHaveText('买错物料')
  expect(await releasePanel.evaluate(panel => panel.parentElement?.classList.contains('pdm-overview-summary'))).toBe(true)
  await expect(overview.getByRole('button', { name: '分配人员' })).toHaveCount(0)
  await page.setViewportSize({ width: 1537, height: 889 })
  const statusPanel = overview.getByLabel('项目状态与下一步')
  const statusHeader = statusPanel.locator(':scope > header')
  const riskHeader = overview.getByLabel('项目待办与风险').locator(':scope > header')
  const statusBounds = async () => {
    const panel = (await statusPanel.boundingBox())!
    const lastAlert = (await overview.getByLabel('项目待办与风险').locator('.pdm-overview-alerts > :last-child').boundingBox())!
    return { panel, lastAlert }
  }
  for (const width of [2043, 1537, 1285]) {
    await page.setViewportSize({ width, height: 889 })
    await expect(statusHeader).toHaveCSS('display', 'flex')
    const [statusHeading, riskHeading] = await Promise.all([statusHeader, riskHeader].map(header => header.getByRole('heading').boundingBox()))
    expect(Math.abs(statusHeading!.y - riskHeading!.y)).toBeLessThanOrEqual(1)
    const { panel, lastAlert } = await statusBounds()
    const alerts = (await overview.getByLabel('项目待办与风险').boundingBox())!
    await expect(releasePanel).toBeVisible()
    await expect(releaseCount).toHaveText('2次')
    const left = (await overview.getByLabel('项目总览').boundingBox())!
    expect(Math.abs(panel.x - left.x)).toBeLessThanOrEqual(1)
    expect(Math.abs(panel.width - left.width)).toBeLessThanOrEqual(1)
    expect(lastAlert.x + lastAlert.width).toBeLessThanOrEqual(alerts.x + alerts.width + 1)
    expect(lastAlert.y + lastAlert.height).toBeLessThanOrEqual(panel.y + panel.height + 1)
  }
  await page.setViewportSize({ width: 1537, height: 889 })
  expect(await portfolio.locator('thead th').last().evaluate(cell => cell.getBoundingClientRect().right <= cell.closest('.pdm-project-portfolio__table-wrap')!.getBoundingClientRect().right)).toBe(true)
  expect(await portfolioRow.locator('.pdm-project-portfolio__overdue').evaluate(element => getComputedStyle(element).textAlign)).toBe('center')
  await page.screenshot({ path: join(tmpdir(), 'pdm-overview-1537x889.png') })
  await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { projectId, entries: [], salesPeople: '', presalesPeople: '', rowVersion: 0 }, customerName: '', canEdit: false } }))
  await page.route('**/api/projects/*/nameplate', route => route.fulfill({ json: { nameplate: { enabled: false }, canEdit: false } }))
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '信息', exact: true }).click()
  await expect(page.getByLabel('项目基本信息列表')).toBeVisible()
  await expect(page.getByRole('heading', { name: '人员信息', exact: true })).toBeVisible()
  await expect(page.getByRole('dialog', { name: '配置项目团队 · PRJ-REAL-001' })).toHaveCount(0)
  await page.getByRole('button', { name: '概览', exact: true }).click()
  await expect(overview.getByLabel('项目位置')).toHaveCount(0)
  const overviewBox = await overview.boundingBox()
  expect(overviewBox).not.toBeNull()
  expect((overviewBox?.y ?? 0) + (overviewBox?.height ?? 0)).toBeLessThanOrEqual(page.viewportSize()!.height + 1)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('project-overview-command-center.png') })
  await page.route('**/api/projects/*/procurement-tracking', route => route.fulfill({ json: {
    projectId, projectCode: 'PRJ-REAL-001', hasPublishedBom: true, items: [],
  } }))
  await releaseCategory.selectOption('Electrical')
  await expect(releaseCount).toHaveText('0次')
  await expect(releasePanel).toContainText('暂无具体变更原因')
  expectNoRuntimeErrors(errors)
})

test('procurement summary cards use ten pixel vertical gaps without subtitles', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/api/projects/*/procurement-tracking', route => route.fulfill({
    json: { projectId, projectCode: 'PRJ-REAL-001', hasPublishedBom: false, items: [] },
  }))
  await page.setViewportSize({ width: 1707, height: 974 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '备料', exact: true }).click()

  const panel = page.getByLabel('采购跟踪', { exact: true })
  const stats = panel.getByRole('group', { name: '采购跟踪统计' })
  await expect(panel.getByText(/当前项目尚无已发布/)).toBeVisible()
  await expect(stats.locator('.procurement-stats-card__label')).toHaveText(['齐套率', '超期物料', '交期不符', '缺料风险', '关键物料', '待落实物料'])
  await expect(stats.locator('.procurement-stats-card__value')).toHaveText(['—', '0', '0', '0', '0', '0'])
  await expect(stats.locator('.procurement-stats-card__sub')).toHaveCount(0)

  for (const width of [1707, 1000]) {
    await page.setViewportSize({ width, height: 974 })
    await expect.poll(() => stats.evaluate(element => {
      const cards = Array.from(element.querySelectorAll('article')).map(card => card.getBoundingClientRect())
      const previous = element.previousElementSibling!.getBoundingClientRect()
      const next = element.nextElementSibling!.getBoundingClientRect()
      return [
        Math.round(Math.min(...cards.map(card => card.top)) - previous.bottom),
        Math.round(next.top - Math.max(...cards.map(card => card.bottom))),
      ]
    })).toEqual([10, 10])
  }
  await page.screenshot({ path: testInfo.outputPath('procurement-summary-gaps.png'), animations: 'disabled' })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('procurement BOM kind filter stays on one line and filters all three kinds', async ({ page }, testInfo) => {
  await page.route(`**/api/projects/${projectId}/procurement-tracking`, route => route.fulfill({ json: {
    projectId, projectCode: 'PRJ-REAL-001', hasPublishedBom: true, lastSuccessfulRefreshAt: '2026-09-17T12:00:00Z', items: [
      { sequence: 1, projectCode: 'PRJ-REAL-001', materialCode: 'STD-01', materialName: '标准紧固件', brand: 'UPTON', quantity: 1, bomKind: 'Standard', purchaseRequisitionNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderNumbers: [], purchaseOrderStatus: '未采购', purchaseQuantity: 0, arrivedQuantity: 0, details: [] },
      { sequence: 2, projectCode: 'PRJ-REAL-001', materialCode: 'NONSTD-01', materialName: '非标底板', brand: 'UPTON', quantity: 1, bomKind: 'NonStandard', purchaseRequisitionNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderNumbers: [], purchaseOrderStatus: '未采购', purchaseQuantity: 0, arrivedQuantity: 0, details: [] },
      { sequence: 3, projectCode: 'PRJ-REAL-001', materialCode: 'ELEC-01', materialName: '电气传感器', brand: 'UPTON', quantity: 1, bomKind: 'Electrical', purchaseRequisitionNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderNumbers: [], purchaseOrderStatus: '未采购', purchaseQuantity: 0, arrivedQuantity: 0, details: [] },
    ],
  } }))
  await page.route('**/api/quality/validation-plan-approval-tasks/mine', route => route.fulfill({ json: [] }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1920, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '备料', exact: true }).click()

  const kindFilter = page.getByLabel('筛选物料分类')
  const procurement = page.getByLabel('采购跟踪', { exact: true })
  await expect(procurement.locator('.procurement-tracking__filters').getByRole('combobox')).toHaveCount(2)
  await expect(kindFilter).toBeVisible()
  expect(await procurement.locator('.procurement-tracking__heading button, .procurement-tracking__pagination button').evaluateAll(buttons => buttons.filter(button => button.checkVisibility() && (button.getBoundingClientRect().width < 28 || button.getBoundingClientRect().height < 28)).map(button => button.textContent))).toEqual([])
  expect(await procurement.locator('.procurement-tracking__filters').getByRole('combobox').evaluateAll(controls => controls.map(control => Math.round(control.getBoundingClientRect().width)))).toEqual([80, 80])
  await expect(procurement.locator('.procurement-tracking__filters :is(input,button,select)[aria-hidden="true"]')).toHaveCount(0)
  expect(await procurement.locator('.procurement-tracking__heading input:not([type=checkbox]), .procurement-tracking__heading select, .procurement-tracking__heading button, .procurement-tracking__delay-filter').evaluateAll(controls => controls.filter(control => control.checkVisibility() && parseFloat(getComputedStyle(control).fontSize) < 11).map(control => ({ tag: control.tagName, font: getComputedStyle(control).fontSize })))).toEqual([])
  await expect(kindFilter.locator('option')).toHaveText(['全部分类', '标准件', '非标件', '电气件'])
  const layout = await page.locator('.procurement-tracking__heading').evaluate(heading => {
    const filters = heading.querySelector<HTMLElement>('.procurement-tracking__filters')!
    const controls = [...heading.querySelectorAll<HTMLElement>('.procurement-tracking__filters > :not(datalist), .procurement-tracking__actions > *, .procurement-tracking__updated')]
      .filter(element => element.getBoundingClientRect().width > 0)
    const centers = controls.map(element => {
      const rect = element.getBoundingClientRect()
      return Math.round(rect.top + rect.height / 2)
    })
    return {
      filterWrap: getComputedStyle(filters).flexWrap,
      headingOverflow: heading.scrollWidth - heading.clientWidth,
      centerSpread: Math.max(...centers) - Math.min(...centers),
    }
  })
  expect(['nowrap', 'wrap']).toContain(layout.filterWrap)
  expect(layout.headingOverflow).toBeLessThanOrEqual(1)
  expect(layout.centerSpread).toBeLessThanOrEqual(1)

  await procurement.getByRole('button', { name: '列设置', exact: true }).click()
  const columnSettings = page.getByRole('dialog', { name: '采购跟踪列设置' })
  await expect(columnSettings).toBeVisible()
  for (const name of ['恢复默认', '取消', '保存']) {
    const button = columnSettings.getByRole('button', { name, exact: true })
    await expect(button).toBeVisible()
    expect(Math.round((await button.boundingBox())!.width)).toBe(80)
  }
  await columnSettings.getByRole('button', { name: '取消', exact: true }).click()
  await expect(columnSettings).toBeHidden()
  await kindFilter.selectOption('非标件')
  await expect(page.getByText('NONSTD-01', { exact: true })).toBeVisible()
  await expect(page.getByText('STD-01', { exact: true })).toHaveCount(0)
  await expect(page.getByText('ELEC-01', { exact: true })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('procurement-kind-filter-one-line.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('wear-part BOM aggregates categories and stays outside release', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1988, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /易损件/ }).click()

  await expect(page.getByRole('tab', { name: '易损件 2' })).toHaveAttribute('aria-selected', 'true')
  const summary = page.getByLabel('易损件BOM统计说明')
  await expect(summary).toContainText('统计物料2 种')
  await expect(summary).toContainText('结构实例3 条')
  await expect(summary).toContainText('合计数量12')
  await expect(summary).toContainText('不参与审批、版本、发布包及 U9C')
  await expect(page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '保存BOM' })).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('wear-part-bom-statistics.png'), fullPage: true })
  expectNoRuntimeErrors(errors)
})

test('released BOM rows expose linked 2D and 3D preview downloads', async ({ page }, testInfo) => {
  const releasedDocuments = [
    { id: 'doc-root', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '真实总装配', fileName: 'REAL-ASM-001.SLDASM', kind: 0, lifecycleState: 2, revision: { display: 'W2' }, storedVersionCount: 2, checkedOutBy: null },
    { id: 'doc-drawing', projectId, folderId: 'folder-main-mechanical', drawingNumber: 'REAL-ASM-001', name: '真实总装工程图', fileName: 'REAL-ASM-001.SLDDRW', kind: 2, lifecycleState: 2, revision: { display: 'W2' }, storedVersionCount: 2, checkedOutBy: null },
  ]
  await page.route(`**/api/projects/${projectId}/folder-documents`, route => route.fulfill({ json: releasedDocuments }))
  await page.route(`**/api/projects/${projectId}/bom-source-data`, route => route.fulfill({ json: [{
    id: 'source-non-standard-1', kind: 'NonStandard', sequence: 1, drawingNumber: 'REAL-ASM-001', name: '真实总装配', quantity: 1, unit: '件', material: 'Q235B', specification: '总装', heatTreatment: '调质', revision: 'W2', isComplete: true, source: 'Auto', sourceDocumentId: 'doc-root', isWearPart: false, isManuallyOverridden: false, isPendingRemoval: false,
  }] }))
  await page.route(`**/api/projects/${projectId}/boms/NonStandard**`, route => route.fulfill({ json: [{
    id: 'bom-non-standard-1', kind: 'NonStandard', sequence: 1, drawingNumber: 'REAL-ASM-001', name: '真实总装配', quantity: 1, unit: '件', material: 'Q235B', specification: '总装', heatTreatment: '淬火', revision: 'W2', isComplete: true, source: 'Auto', sourceDocumentId: 'doc-root', isWearPart: false, isManuallyOverridden: false, isPendingRemoval: false,
  }] }))
  await page.route(`**/api/projects/${projectId}/release-packages`, route => route.fulfill({ json: [{
    id: 'package-non-standard-w2', number: 'RP-REAL-001', state: 5, scope: 6, publishedAt: '2026-09-16T01:00:00Z', approvalTasks: [],
  }] }))
  await page.route(`**/api/projects/${projectId}/drawing-review-candidates`, route => route.fulfill({ json: [{
    candidateId: 'review-bom-non-standard-1', bomItemId: 'bom-non-standard-1', modelDocumentId: 'doc-root', drawingDocumentId: 'doc-drawing', drawingNumber: 'REAL-ASM-001', name: '真实总装配', bomKinds: ['NonStandard'], modelRevision: 'W2', drawingRevision: 'W2', state: 'Ready', reason: '当前工程图尚未发起审核', selectable: true,
  }] }))
  await page.route('**/api/documents/doc-drawing/versions', route => route.fulfill({ json: [{
    id: 'drawing-release-w2', documentId: 'doc-drawing', revision: { display: 'W2' }, status: 1, fileLength: 100, sha256: 'D'.repeat(64), createdBy: 'engineer', createdAt: '2026-09-16T01:00:00Z', changeNote: '发布',
    preview: { format: 1, storageRelativePath: '.release-previews/drawing.pdf', fileLength: 80, sha256: 'P'.repeat(64), sourceSha256: 'D'.repeat(64) },
  }] }))
  await page.route('**/api/production-drawings?*', route => route.fulfill({json:[{documentId:'doc-drawing',versionId:'drawing-release-w2',projectId,releasePackageId:'package-non-standard-w2',releasePackageNumber:'RP-REAL-001',drawingNumber:'REAL-ASM-001',revision:'A',isCurrent:true,pdfReady:true,bomItems:[],modelFiles:[]}]}))
  await page.route('**/api/production-drawings/doc-drawing/versions/drawing-release-w2/preview?*', route => route.fulfill({ contentType: 'application/pdf', body: samplePdf() }))

  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()

  const table = page.locator('.pdm-bom-table')
  await page.getByRole('tab', { name: '源数据' }).click()
  await expect(page.getByRole('tab', { name: '源数据' })).toHaveAttribute('aria-selected', 'true')
  await expect(table.getByRole('columnheader', { name: '热处理', exact: true })).toBeVisible()
  await expect(table.locator('tbody tr').first()).toContainText('调质')
  await expect(table.getByRole('button', { name: '编辑热处理' })).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), `pdm-bom-source-heat-treatment-${Date.now()}.png`) })

  await page.getByRole('tab', { name: /非标件/ }).click()

  await expect(table.getByRole('columnheader', { name: '图纸', exact: true })).toBeVisible()
  await expect(table.getByRole('columnheader', { name: '热处理', exact: true })).toBeVisible()
  await expect(table.getByRole('button', { name: '编辑热处理' })).toHaveText('淬火')
  await expect(table.getByRole('button', { name: '预览2D图纸 REAL-ASM-001' })).toBeVisible()
  await expect(table.getByRole('button', { name: '下载3D图纸 REAL-ASM-001' })).toBeVisible()
  expect(await table.locator('tbody tr').first().evaluate(element => getComputedStyle(element).height)).toBe('30px')
  await page.screenshot({ path: testInfo.outputPath('non-standard-drawing-review-warning.png'), fullPage: false })

  let downloaded = false
  page.on('download', () => { downloaded = true })
  await table.getByRole('button', { name: '预览2D图纸 REAL-ASM-001' }).click()
  const preview = page.getByRole('dialog', { name: '2D图纸预览 · REAL-ASM-001' })
  await expect(preview.getByRole('link', { name: '下载 PDF' })).toHaveAttribute('download', 'RP-REAL-001-REAL-ASM-001.pdf')
  await expect(preview.getByRole('region', { name: 'PDF图纸预览' })).toBeVisible()
  await expect(preview.locator('canvas')).toBeVisible()
  expect(downloaded).toBe(false)
  await preview.getByRole('button', { name: '关闭此对话框' }).click()

  await page.getByRole('tab', { name: /标准件/ }).click()
  await expect(table.getByRole('columnheader', { name: '热处理', exact: true })).toHaveCount(0)
  await expect(page.getByText('查看版本', { exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '选择发布包', exact: true })).toBeVisible()
  const filterRows = await page.locator('.pdm-bom-filters > *').evaluateAll(elements =>
    elements.map(element => Math.round(element.getBoundingClientRect().top)),
  )
  expect(new Set(filterRows).size).toBe(1)
  const filterWidth = await page.locator('.pdm-bom-filters').evaluate(element => ({
    clientWidth: element.clientWidth,
    scrollWidth: element.scrollWidth,
  }))
  expect(filterWidth.scrollWidth).toBeLessThanOrEqual(filterWidth.clientWidth)
  await page.getByRole('button', { name: '查看设置', exact: true }).click()
  await page.getByRole('button', { name: '列设置', exact: true }).click()
  const columnDialog = page.getByRole('dialog', { name: 'BOM列设置' })
  const heatTreatmentCheckbox = columnDialog.getByRole('checkbox', { name: '热处理' })
  await expect(heatTreatmentCheckbox).not.toBeChecked()
  await heatTreatmentCheckbox.check()
  await expect(heatTreatmentCheckbox).toBeChecked()
  await columnDialog.getByRole('button', { name: '保存', exact: true }).click()
  await expect(table.getByRole('columnheader', { name: '热处理', exact: true })).toBeVisible()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), `pdm-bom-drawing-links-${Date.now()}.png`) })
  expectNoRuntimeErrors(errors)
})

for (const useKit of [false, true]) {
  test(`relation review saves checked ${useKit ? 'kit' : 'material'} instances automatically and independently`, async ({ page }, testInfo) => {
    await mockPlanCompanionPanels(page)
    await mockBomHierarchySummary(page)
    const errors: string[] = [], submissions: string[][] = []
    page.on('pageerror', error => errors.push(error.message))
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
    const ids = ['relation-main-a', 'relation-main-b', 'relation-main-c']
    const choices: Record<string, string> = { [ids[0]!]: 'PANEL-A', [ids[1]!]: 'PANEL-B', [ids[2]!]: 'PANEL-A' }
    const reviewed = new Set<string>()
    const base = ids.map((id, index) => ({ id: useKit && index < 2 ? `child-${id}` : id, kind: 'Standard', sequence: index + 1,
      drawingNumber: index === 2 ? 'OTHER-MAIN' : useKit ? 'KIT-BASE' : 'SAME-MAIN', name: index === 2 ? '不同关联配置主料' : '独立实例',
      quantity: index + 2, unit: '001', specification: 'MODEL', revision: 'W1', isComplete: true,
      ...(useKit && index < 2 ? { source: 'EngineeringKit', engineeringKitReferenceId: id, engineeringKitId: 'kit-identity',
        engineeringKitRevisionId: 'kit-revision', engineeringKitComponentId: 'kit-component', engineeringKitCode: 'UKIT-000004', engineeringKitVersionNumber: 1 } : {}) }))
    const kit = { id: 'kit-identity', code: 'UKIT-000004', model: 'UTJ-12-00001', name: 'HMI安装套件', brand: 'UPTON', isActive: true,
      currentReleasedRevisionId: 'kit-revision', revisions: [{ id: 'kit-revision', versionNumber: 1, state: 'Released',
        components: [{ id: 'kit-component', materialId: 'base-master', materialCode: 'KIT-BASE', materialName: '套件子料', materialKind: 'Standard', quantity: 1, unitCode: '001', isOptional: false, sortOrder: 1 }] }] }
    const completeness = () => ({ projectId, isComplete: ids.every(id => reviewed.has(id)), mainMaterialCount: 3,
      incompleteGroupCount: ids.filter(id => !reviewed.has(id)).length, mainMaterials: ids.map((id, index) => ({ mainBomItemId: id,
        bomSequence: index + 1, mainMaterialCode: index === 2 ? 'OTHER-MAIN' : useKit ? 'UKIT-000004' : 'SAME-MAIN', mainMaterialName: '独立实例',
        mainQuantity: index + 2, templateId: index === 2 ? 'other-template' : 'shared-template', revisionId: index === 2 ? 'other-revision' : 'shared-revision',
        revisionVersion: 1, isComplete: reviewed.has(id), groups: [{ groupId: index === 2 ? 'other-panel' : 'panel', groupName: '面板', isRequired: true,
          selectionMode: 'Single', maxSelection: 1, isComplete: reviewed.has(id), status: reviewed.has(id) ? '已选配' : '待核对',
          expectedQuantity: index + 2, actualQuantity: reviewed.has(id) ? index + 2 : 0, selectedOptionIds: [choices[id]],
          reviewDecision: reviewed.has(id) ? 'Selected' : null, accessoryBomItemIds: { [choices[id]!]: `accessory-${id}` },
          options: ['PANEL-A', 'PANEL-B'].map(code => ({ id: code, materialId: `master-${code}`, materialCode: code, materialName: code === 'PANEL-A' ? '面板甲' : '面板乙',
            materialKind: 'Standard', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: false, sortOrder: 1 })) }] })) })
    const bom = () => [...base, ...ids.filter(id => reviewed.has(id)).map(id => ({ id: `accessory-${id}`, kind: 'Standard', sequence: 10 + ids.indexOf(id),
      drawingNumber: choices[id], name: choices[id] === 'PANEL-A' ? '面板甲' : '面板乙', quantity: ids.indexOf(id) + 2, unit: '001',
      revision: 'W1', isComplete: true, source: 'MaterialRelation', relationMainBomItemId: id }))]
    await page.route('**/api/engineering-kits**', route => route.fulfill({ json: useKit ? [kit] : [] }))
    await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
    await page.route('**/api/projects/*/boms/Standard**', route => route.fulfill({ json: bom() }))
    await page.route('**/api/material-relations/projects/*/completeness**', route => route.fulfill({ json: completeness() }))
    await page.route('**/api/material-relations/projects/*/apply', async route => {
      const body = route.request().postDataJSON() as { mainMaterials: Array<{ mainBomItemId: string; choices: Array<{ optionIds: string[] }>; allocations?: Array<{ choices: Array<{ optionIds: string[] }> }> }> }
      submissions.push(body.mainMaterials.map(main => main.mainBomItemId))
      for (const main of body.mainMaterials) { choices[main.mainBomItemId] = (main.choices[0] ?? main.allocations?.[0]?.choices[0])!.optionIds[0]!; reviewed.add(main.mainBomItemId) }
      await route.fulfill({ json: completeness() })
    })
    await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html></html>' }))
    await page.setViewportSize({ width: 1959, height: 1080 })
    await page.goto('/')
    await expect(page).toHaveTitle(/PLM/)
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号' }).fill('admin')
    await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()
    await enterProject(page)
    await page.getByRole('button', { name: 'BOM', exact: true }).click()
    await page.getByRole('tab', { name: /^标准件(?:\s|（)/ }).click()
    await page.getByRole('button', { name: '关联物料', exact: true }).click()
    const drawer = page.getByRole('dialog', { name: 'BOM 关联物料核对', exact: true })
    await expect(drawer.locator('.pdm-material-relation-main-table tbody tr')).toHaveCount(3)
    await expect(drawer.getByRole('button', { name: '应用当前选配到勾选主料', exact: true })).toHaveCount(0)
    const mainRows = drawer.locator('.pdm-material-relation-main-table tbody tr')
    await drawer.getByLabel('选择关联物料 PANEL-B', { exact: true }).check()
    await drawer.getByRole('button', { name: '保存核对结果', exact: true }).click()
    await expect.poll(() => submissions.length).toBe(1)
    expect(submissions[0]).toEqual([ids[0]])
    await expect(mainRows.nth(1)).toContainText('待核对')
    await drawer.getByLabel('选择关联物料 PANEL-A', { exact: true }).check()
    await mainRows.nth(0).getByRole('checkbox').check()
    await mainRows.nth(1).getByRole('checkbox').check()
    await expect(mainRows.nth(2).getByRole('checkbox')).toBeDisabled()
    await drawer.getByRole('button', { name: '保存核对结果', exact: true }).click()
    await expect.poll(() => submissions.length).toBe(2)
    expect(submissions[1]).toEqual(ids.slice(0, 2))
    await drawer.getByLabel('选择关联物料 PANEL-B', { exact: true }).check()
    await drawer.getByRole('button', { name: '保存核对结果', exact: true }).click()
    await expect.poll(() => submissions.length).toBe(3)
    expect(submissions[2]).toEqual([ids[0]])
    expect(choices[ids[1]!]).toBe('PANEL-A')
    await mainRows.nth(1).click()
    await expect(drawer.getByLabel('选择关联物料 PANEL-A', { exact: true })).toBeChecked()
    await expect(drawer.getByLabel('组合分配数量')).toHaveValue('3')
    await expect(drawer.getByLabel('关联物料明细')).toContainText('1 × 3 = 3')
    await expect(drawer.locator('.pdm-material-relation-main-table tbody tr').nth(0)).toContainText('2')
    expectNoRuntimeErrors(errors)
    await expect(page.locator('vite-error-overlay')).toHaveCount(0)
    await page.screenshot({ path: testInfo.outputPath(`relation-${useKit ? 'kit' : 'material'}-isolated.png`), fullPage: false })
  })
}

test('related materials use a scoped right drawer for electrical BOM', async ({ page }, testInfo) => {
  await page.route(`**/api/projects/${projectId}/boms/Electrical`, route => route.fulfill({ json: [
    { id: 'bom-electrical-1', kind: 'Electrical', sequence: 1, drawingNumber: 'REAL-EL-001', name: '真实传感器', quantity: 1, unit: '件', material: null, specification: 'PNP', revision: 'A', isComplete: false },
    { id: 'bom-electrical-unconfigured', kind: 'Electrical', sequence: 2, drawingNumber: 'REAL-EL-UNCONFIGURED', name: '无关联配置电气料', quantity: 1, unit: '件', material: null, specification: 'NPN', revision: 'A', isComplete: false },
  ] }))
  await page.route(`**/api/material-relations/projects/${projectId}/completeness`, route => route.fulfill({ json: {
    projectId, isComplete: false, mainMaterialCount: 2, incompleteGroupCount: 2,
    mainMaterials: [
      { mainBomItemId: 'bom-standard-1', mainMaterialCode: 'REAL-STD-001', mainMaterialName: '标准紧固件', mainQuantity: 4, templateId: 'standard-template', revisionId: 'standard-revision', revisionVersion: 1, isComplete: false, groups: [{ groupId: 'standard-group', groupName: '标准配件', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [{ id: 'standard-option', materialId: 'standard-accessory', materialCode: 'STD-ACC-001', materialName: '标准附件', materialKind: 'Standard', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: true, sortOrder: 1 }] }] },
      { mainBomItemId: 'bom-electrical-1', mainMaterialCode: 'REAL-EL-001', mainMaterialName: '真实传感器', mainQuantity: 1, templateId: 'electrical-template', revisionId: 'electrical-revision', revisionVersion: 2, isComplete: false, groups: [{ groupId: 'electrical-group', groupName: '传感器附件', isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对', expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null, options: [{ id: 'electrical-option', materialId: 'electrical-accessory', materialCode: 'EL-ACC-001', materialName: '电气附件', materialKind: 'Electrical', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: true, sortOrder: 1, specification: 'PNP-M18', brand: 'UPTON', selectionAdvice: '优先用于高速工位' }] }] },
    ],
  } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /电气件/ }).click()
  await page.getByRole('button', { name: '关联物料', exact: true }).click()

  const drawer = page.getByRole('dialog', { name: 'BOM 关联物料核对' })
  await expect(drawer).toBeVisible()
  const mainPane = drawer.getByLabel('主物料明细')
  const relationPane = drawer.getByLabel('关联物料明细')
  await expect(mainPane).toContainText('REAL-EL-001')
  await expect(mainPane).not.toContainText('REAL-EL-UNCONFIGURED')
  await expect(mainPane).not.toContainText('REAL-STD-001')
  await expect(mainPane).toContainText('共 1 条')
  const optionControl = relationPane.getByLabel('选择关联物料 EL-ACC-001')
  await expect(optionControl).toBeVisible()
  await expect(relationPane.getByRole('columnheader')).toHaveText(['选择', '名称', '型号', '品牌', '选型建议', '数量'])
  await expect(relationPane).toContainText('PNP-M18')
  await expect(relationPane).toContainText('UPTON')
  await expect(relationPane).toContainText('优先用于高速工位')
  await expect(relationPane.locator('.pdm-material-relation-preferred')).toHaveText('优先')
  await expect(relationPane.locator('header')).not.toContainText('REAL-EL-001')
  const noAccessoryButton = relationPane.getByRole('button', { name: '无需配套', exact: true })
  await expect(noAccessoryButton).toBeVisible()
  const reopenButton = relationPane.getByRole('button', { name: '重新核对', exact: true })
  const clearButton = relationPane.getByRole('button', { name: '清除选择', exact: true })
  await expect(reopenButton).toBeDisabled()
  await expect(clearButton).toBeVisible()
  await expect(clearButton).toBeDisabled()
  const noAccessoryBox = await noAccessoryButton.boundingBox()
  expect(Math.round(noAccessoryBox?.width ?? 0)).toBe(80)
  expect(Math.round(noAccessoryBox?.height ?? 0)).toBe(28)
  const actionBoxes = await Promise.all([reopenButton, noAccessoryButton, clearButton].map(button => button.boundingBox()))
  expect(actionBoxes.every(box => Math.round(box?.width ?? 0) === 80 && Math.round(box?.height ?? 0) === 28)).toBe(true)
  expect(new Set(actionBoxes.map(box => Math.round(box?.y ?? 0))).size).toBe(1)
  const groupTitle = relationPane.locator('.pdm-material-relation-group-title')
  expect(await groupTitle.evaluate(element => element.scrollWidth <= element.clientWidth && element.getBoundingClientRect().height <= 32)).toBe(true)
  const optionCell = optionControl.locator('xpath=..')
  const [optionControlBox, optionCellBox] = await Promise.all([optionControl.boundingBox(), optionCell.boundingBox()])
  expect(optionControlBox).not.toBeNull()
  expect(optionCellBox).not.toBeNull()
  expect(optionControlBox!.x).toBeGreaterThanOrEqual(optionCellBox!.x)
  expect(optionControlBox!.x + optionControlBox!.width).toBeLessThanOrEqual(optionCellBox!.x + optionCellBox!.width)
  expect(Math.abs((optionControlBox!.x + optionControlBox!.width / 2) - (optionCellBox!.x + optionCellBox!.width / 2))).toBeLessThanOrEqual(1)
  const relationCells = relationPane.locator('table th, table td')
  expect(await relationCells.evaluateAll(cells => cells.every(cell => getComputedStyle(cell).textAlign === 'center' && getComputedStyle(cell).verticalAlign === 'middle'))).toBe(true)
  const mainCells = mainPane.locator('table th, table td')
  expect(await mainCells.evaluateAll(cells => cells.every(cell => getComputedStyle(cell).textAlign === 'center' && getComputedStyle(cell).verticalAlign === 'middle'))).toBe(true)
  expect(await relationPane.locator('.pdm-material-relation-option-list').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
  await optionControl.check()
  await expect(clearButton).toBeEnabled()
  await clearButton.click()
  await expect(optionControl).not.toBeChecked()
  await expect(clearButton).toBeDisabled()
  await noAccessoryButton.click()
  await page.getByRole('button', { name: '确认无需配套', exact: true }).click()
  await expect(reopenButton).toBeEnabled()
  await expect(noAccessoryButton).toBeDisabled()
  await reopenButton.click()
  await expect(noAccessoryButton).toBeEnabled()
  await expect.poll(async () => {
    const box = await drawer.boundingBox()
    return (box?.x ?? 0) + (box?.width ?? 0)
  }).toBeLessThanOrEqual(page.viewportSize()!.width + 1)
  const [mainBox, relationBox] = await Promise.all([mainPane.boundingBox(), relationPane.boundingBox()])
  const drawerBox = await drawer.boundingBox()
  expect(mainBox).not.toBeNull()
  expect(relationBox).not.toBeNull()
  expect(drawerBox).not.toBeNull()
  expect(Math.abs((mainBox?.width ?? 0) - (relationBox?.width ?? 0))).toBeLessThanOrEqual(2)
  expect((drawerBox?.x ?? 0) + (drawerBox?.width ?? 0)).toBeLessThanOrEqual(page.viewportSize()!.width + 1)
  expect(await mainPane.locator('tbody td').first().evaluate(element => getComputedStyle(element).fontSize)).toBe('12px')
  expect(await relationPane.locator('tbody td').first().evaluate(element => getComputedStyle(element).fontSize)).toBe('12px')
  await expect(drawer.getByRole('button', { name: '保存核对结果' })).toBeInViewport()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('electrical-related-material-drawer.png') })
  expectNoRuntimeErrors(errors)
})

test('related material candidates remain scrollable within many groups', async ({ page }, testInfo) => {
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  const groups = Array.from({ length: 8 }, (_, groupIndex) => ({
    groupId: `scroll-group-${groupIndex}`, groupName: groupIndex === 0 ? '驱动器' : `配件组${groupIndex + 1}`,
    isRequired: true, selectionMode: 'Single', maxSelection: 1, isComplete: false, status: '待核对',
    expectedQuantity: 0, actualQuantity: 0, selectedOptionIds: [], reviewDecision: null,
    options: Array.from({ length: groupIndex === 0 ? 12 : 3 }, (_, optionIndex) => ({
      id: `scroll-option-${groupIndex}-${optionIndex}`, materialId: `scroll-material-${groupIndex}-${optionIndex}`,
      materialCode: `SCROLL-${groupIndex}-${optionIndex}`, materialName: `配件${groupIndex + 1}-${optionIndex + 1}`,
      materialKind: 'Electrical', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1,
      isDefault: false, sortOrder: optionIndex + 1, specification: `MODEL-${optionIndex + 1}`, brand: 'UPTON',
    })),
  }))
  await page.route(`**/api/projects/${projectId}/boms/Electrical`, route => route.fulfill({ json: [
    { id: 'bom-electrical-1', kind: 'Electrical', sequence: 1, drawingNumber: 'REAL-EL-001', name: '伺服电机', quantity: 1, unit: '个', revision: 'A', isComplete: false },
  ] }))
  await page.route(`**/api/material-relations/projects/${projectId}/completeness`, route => route.fulfill({ json: {
    projectId, isComplete: false, mainMaterialCount: 1, incompleteGroupCount: groups.length,
    mainMaterials: [{ mainBomItemId: 'bom-electrical-1', mainMaterialCode: 'REAL-EL-001', mainMaterialName: '伺服电机', mainQuantity: 1,
      templateId: 'scroll-template', revisionId: 'scroll-revision', revisionVersion: 1, isComplete: false, groups }],
  } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/assets/melon-jelly-*.html*', route => route.fulfill({ contentType: 'text/html', body: '<!doctype html>' }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /电气件/ }).click()
  await page.getByRole('button', { name: '关联物料', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: 'BOM 关联物料核对' })
  await expect(drawer).toBeVisible()
  await expect(drawer).toHaveCSS('transform', 'none')
  const candidateLists = drawer.locator('.pdm-material-relation-option-list')
  const firstList = candidateLists.first()
  await expect(firstList.locator('tbody tr')).toHaveCount(12)
  for (const viewport of [{ width: 1912, height: 1050 }, { width: 1280, height: 800 }]) {
    await page.setViewportSize(viewport)
    await firstList.evaluate(element => { element.scrollTop = 0 })
    // 鼠标滚轮必须能到达最后一项；仅在DOM中存在但被裁切不能算通过。
    await firstList.hover()
    await page.mouse.wheel(0, 1200)
    await expect.poll(() => firstList.evaluate(element => element.scrollTop)).toBeGreaterThan(0)
    const lastOption = firstList.getByLabel('选择关联物料 SCROLL-0-11', { exact: true })
    await expect(lastOption).toBeInViewport()
    await lastOption.check()
    await expect(lastOption).toBeChecked()
    const headerBox = await firstList.locator('th').first().boundingBox()
    const listBox = await firstList.boundingBox()
    expect(Math.abs(headerBox!.y - listBox!.y)).toBeLessThanOrEqual(2)
    await page.screenshot({ path: testInfo.outputPath(`related-candidate-options-${viewport.width}.png`) })
    const groupList = drawer.locator('.pdm-material-relation-groups')
    await groupList.evaluate(element => { element.scrollTop = element.scrollHeight })
    const finalOption = candidateLists.last().getByLabel('选择关联物料 SCROLL-7-2', { exact: true })
    await expect(finalOption).toBeInViewport()
    await finalOption.check()
    await expect(finalOption).toBeChecked()
    await expect(drawer.getByRole('button', { name: '保存核对结果', exact: true })).toBeInViewport()
    await expect(drawer.locator('.pdm-material-relation-workspace')).toBeVisible()
    await page.screenshot({ path: testInfo.outputPath(`related-candidate-scroll-${viewport.width}.png`) })
    await groupList.evaluate(element => { element.scrollTop = 0 })
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('project settings keeps the confirmed project-copy scope', async ({ page }, testInfo) => {
  const failedResponses: string[] = []
  page.on('response', response => { if (response.status() >= 400) failedResponses.push(response.url()) })
  const targetId = '33333333-3333-3333-3333-333333333333'
  const sourceId = '44444444-4444-4444-4444-444444444444'
  const baseProject = { owner: 'admin', vaultLocation: 'D:\\PDM\\TEST', releaseLocation: 'D:\\Release\\TEST', isActive: true,
    quantity: 1, serialNumbers: [], collaborativeProjectManagers: [], designers: [], canReadContent: true }
  let previewBody: Record<string, unknown> | null = null
  await page.route('**/api/projects', route => route.fulfill({ json: [
    { ...baseProject, id: targetId, code: 'P700002', name: '新建目标项目' },
    { ...baseProject, id: sourceId, code: 'P700001', name: '现有源项目' },
  ] }))
  await page.route(new RegExp(`/api/projects/(?:${targetId}|${sourceId})$`), route => {
    const id = new URL(route.request().url()).pathname.split('/').at(-1)!
    return route.fulfill({ json: { ...baseProject, id, code: id === targetId ? 'P700002' : 'P700001', name: id === targetId ? '新建目标项目' : '现有源项目' } })
  })
  await page.route(`**/api/projects/${targetId}/**`, route => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/reference-tree')) return route.fulfill({ json: null })
    if (path.endsWith('/plan/portfolio')) return route.fulfill({ json: { projects: [], completionPercent: 0, plannedFinish: null } })
    if (path.endsWith('/validation-plan')) return route.fulfill({ json: null })
    if (path.endsWith('/procurement-tracking')) return route.fulfill({ json: { items: [] } })
    if (['/folders', '/documents', '/folder-documents', '/document-relations', '/boms/Standard', '/boms/NonStandard', '/boms/Unclassified', '/boms/Electrical', '/bom-source-data', '/boms/empty-declarations', '/bom-versions', '/bom-baselines', '/drawing-reviews', '/release-packages'].some(suffix => path.endsWith(suffix))) return route.fulfill({ json: [] })
    return route.fallback()
  })
  await page.route(`**/api/projects/${targetId}/copy-preview`, async route => {
    previewBody = route.request().postDataJSON()
    await route.fulfill({ json: {
      sourceProjectId: sourceId, targetProjectId: targetId, modelCount: 12, drawingCount: 8, bomItemCount: 36,
      validationItemCount: 5, projectFileCount: 1, totalBytes: 10485760, blockingReasons: [], warnings: [], canExecute: true,
      folders: [
        { id: 'gas-folder', name: '气路时序', path: '机械图纸 / 气路时序', templateKey: 'mechanical.air-sequence', fileCount: 1, totalBytes: 1024, defaultSelected: true },
        { id: 'other-folder', name: '其他资料', path: '机械图纸 / 其他资料', templateKey: 'mechanical.other', fileCount: 2, totalBytes: 2048, defaultSelected: false },
      ],
    } })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1988, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await expect(page.locator('section.pdm-project-workspace')).toBeVisible()
  const projectTabs = page.getByRole('navigation', { name: '项目功能' })
  await expect(projectTabs.getByRole('button').last()).toHaveAccessibleName('项目设置')
  await page.screenshot({ path: testInfo.outputPath('project-settings-entry.png') })
  await projectTabs.getByRole('button', { name: '项目设置' }).click()

  const dialog = page.getByRole('dialog', { name: /项目设置 · P700002/ })
  const copyTab = dialog.getByRole('tab', { name: '项目复制' })
  const resetTab = dialog.getByRole('tab', { name: '项目重置' })
  await copyTab.click()
  await expect(copyTab).toHaveAttribute('aria-selected', 'true')
  await expect(dialog.getByRole('heading', { name: '项目复制' })).toBeVisible()
  await expect(dialog.getByRole('heading', { name: '项目重置' })).toBeHidden()
  await expect(dialog).toContainText('目标项目')
  await dialog.getByRole('combobox').click()
  await page.getByRole('option', { name: 'P700001 · 现有源项目' }).click()
  await expect(dialog.getByRole('checkbox', { name: '最新 3D 图档' })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: '最新 2D 图档' })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: 'BOM' })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: '验证计划检查项目' })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: /气路时序/ })).toBeChecked()
  await expect(dialog.getByRole('checkbox', { name: /其他资料/ })).not.toBeChecked()
  await expect(dialog).toContainText('验证检查项 5')
  await expect(dialog).toContainText('共 10.0 MB')
  expect(previewBody).toMatchObject({ sourceProjectId: sourceId, copyModels: true, copyDrawings: true, copyBom: true, copyValidationItems: true, folderIds: null })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('project-settings-copy.png') })
  await resetTab.click()
  await expect(resetTab).toHaveAttribute('aria-selected', 'true')
  await expect(dialog.getByRole('heading', { name: '项目复制' })).toBeHidden()
  await expect(dialog.getByRole('heading', { name: '项目重置' })).toBeVisible()
  await expect(dialog).toContainText('当前项目没有可重置的业务内容')
  await page.screenshot({ path: testInfo.outputPath('project-settings-reset.png') })
  expect(await page.title()).toBe('UPTON-PLM')
  expect(errors, failedResponses.join(' | ')).toEqual([])
})

test('project plan week header centers ISO week and places Monday day on the gridline', async ({ page }) => {
  const plan = {
    id: 'plan-week-header', projectId, templateId: 'template-1', templateName: '设备模板', currentStage: 'Design',
    approvalStatus: 'Draft', baselineVersion: 0, plannedStart: '2026-09-07', plannedFinish: '2026-11-08', forecastFinish: '2026-11-08', rowVersion: 1,
    stages: [{ code: 'Design', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 }],
    stageSchedules: [{ stage: 'Design', startDate: '2026-09-07', durationDays: 63 }],
    tasks: [{
      id: 'task-week-header', name: '机械设计', stage: 'Design', assignee: 'engineer', durationDays: 63,
      plannedStart: '2026-09-07', plannedFinish: '2026-11-08', completionPercent: 0, status: 'NotStarted',
      predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 10,
    }],
    createdBy: 'admin', createdAt: '2026-09-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-10T00:00:00Z',
  }
  await page.route(/\/api\/(?:project-plan-templates|projects\/[^/]+\/plan(?:\/portfolio)?)(?:\?.*)?$/, async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/project-plan-templates') return route.fulfill({ json: [] })
    if (path.endsWith('/portfolio')) return route.fulfill({ json: { rootProjectId: projectId, currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [] } })
    return route.fulfill({ json: plan })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.setViewportSize({ width: 1988, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '计划', exact: true }).click()

  await page.getByLabel('甘特图缩放').getByRole('button', { name: '周', exact: true }).click()
  const holiday = page.getByRole('checkbox', { name: '显示假期', exact: true })
  const initialHoliday = await holiday.isChecked()
  await page.locator('label.pdm-plan-switch').getByText('显示假期', { exact: true }).click()
  await expect(holiday).toBeChecked({ checked: !initialHoliday })
  await page.locator('label.pdm-plan-switch').getByText('显示假期', { exact: true }).click()
  await expect(page.locator('.pdm-gantt-calendar-band.is-year')).toHaveText('2026年')
  await expect(page.locator('.pdm-gantt-calendar-band.is-month')).toHaveText(['8月', '9月', '10月', '11月'])
  const ticks = page.locator('.pdm-gantt-tick')
  await expect(ticks.first().locator('.pdm-gantt-tick__week')).toHaveText(/^W\d{2}$/)
  await expect(ticks.first().locator('.pdm-gantt-tick__week-start')).toHaveText(/^\d{1,2}$/)
  const linePlacement = await ticks.nth(1).evaluate(tick => {
    const tickBox = tick.getBoundingClientRect()
    const dateBox = tick.querySelector<HTMLElement>('.pdm-gantt-tick__week-start')!.getBoundingClientRect()
    return { lineX: tickBox.left, dateCenterX: dateBox.left + dateBox.width / 2 }
  })
  expect(Math.abs(linePlacement.dateCenterX - linePlacement.lineX)).toBeLessThanOrEqual(1)
  const starts = await ticks.locator('time').evaluateAll(items => items.map(item => item.getAttribute('datetime')!))
  expect(starts.length).toBeGreaterThan(2)
  for (let index = 1; index < starts.length; index += 1) {
    expect(new Date(starts[index]!).getTime() - new Date(starts[index - 1]!).getTime()).toBe(7 * 86_400_000)
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'pdm-plan-week-header.png') })
  expect(await page.title()).toBe('UPTON-PLM')
  expectNoRuntimeErrors(errors)
})

test('hierarchy category links open the owning project BOM', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/assets/melon-jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景占位</title>' }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  const childId = '22222222-2222-2222-2222-222222222222'
  const base = { owner: '真实工程师', vaultLocation: 'D:\\PDM\\TEST', releaseLocation: 'D:\\Release\\TEST', isActive: true, quantity: 1, serialNumbers: [], designers: [], rootProjectId: projectId, canReadContent: true, effectiveProjectPermissions: ['project.content.view','bom.mechanical.edit','bom.electrical.edit'] }
  const root = { ...base, id: projectId, code: 'PRJ-REAL-001', name: '导航测试产线', bomItemCategoryCode: '0301' }
  const child = { ...base, id: childId, code: 'PRJ-REAL-001-1', name: '导航测试子项目', parentProjectId: projectId, childSequence: 1, bomItemCategoryCode: '0302' }
  await page.route('**/api/projects/*/bom-headers/overview', route => route.fulfill({ json: [root, child].map(project => ({projectId:project.id,headers:[],categories:['Standard','NonStandard','Electrical'].map(kind=>({projectId:project.id,kind,itemCount:1,effectiveCount:1,unresolvedCount:0,longLeadPublished:false}))})) }))
  await page.route('**/api/projects**', async route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/api/projects') return route.fulfill({ json: [root, child] })
    if (url.pathname === `/api/projects/${projectId}`) return route.fulfill({ json: root })
    if (url.pathname === `/api/projects/${childId}`) return route.fulfill({ json: child })
    if (url.pathname.startsWith(`/api/projects/${childId}/`)) return route.fallback({ url: url.toString().replace(childId, projectId) })
    return route.fallback()
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.setViewportSize({ width: 1988, height: 1114 })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001', exact: true }).click()
  await page.getByRole('tab', { name: '多级总览' }).click()
  for (const category of ['标准件BOM', '非标件BOM', '电气件BOM']) {
    const expandChild = page.getByRole('button', { name: '展开PRJ-REAL-001-1的三类BOM', exact: true })
    if (await expandChild.isVisible()) await expandChild.click()
    await expect(page.getByRole('button', { name: `进入PRJ-REAL-001-1的${category}`, exact: true })).toBeVisible()
    if (category === '标准件BOM') {
      await page.setViewportSize({ width: 1552, height: 855 })
      const overview = page.locator('.bom-overview:visible')
      const layout = await overview.evaluate(element => {
        const table = element.querySelector('.bom-overview__table-wrap')!
        return {
          bottom: table.getBoundingClientRect().bottom,
          panelBottom: element.closest('.pdm-bom-manager-panel')!.getBoundingClientRect().bottom,
          rows: [...table.querySelectorAll('tbody tr')].map(row => row.getBoundingClientRect().height),
          headerColor: getComputedStyle(table.querySelector('thead th')!).backgroundColor,
          types: [...table.querySelectorAll('tbody tr[data-bom-type]')].map(row => ({ type: row.getAttribute('data-bom-type'), color: getComputedStyle(row.querySelector('td')!).backgroundColor })),
          names: [...table.querySelectorAll('.bom-overview__project')].map(name => ({ width: name.clientWidth, content: name.scrollWidth, whiteSpace: getComputedStyle(name).whiteSpace })),
        }
      })
      expect(layout.panelBottom - layout.bottom).toBeLessThanOrEqual(16)
      for (const height of layout.rows) expect(height).toBeCloseTo(30, 1)
      const typeColors = new Map<string | null, string>()
      for (const row of layout.types) {
        if (typeColors.has(row.type)) expect(row.color).toBe(typeColors.get(row.type))
        typeColors.set(row.type, row.color)
      }
      expect(typeColors.size).toBe(5)
      expect(typeColors.get('Standard')).toBe('rgb(255, 255, 255)')
      expect(typeColors.get('NonStandard')).toBe(typeColors.get('Standard'))
      expect(typeColors.get('Electrical')).toBe(typeColors.get('Standard'))
      expect(typeColors.get('MainProject')).toBe(typeColors.get('ChildProject'))
      expect(typeColors.get('MainProject')).not.toBe(typeColors.get('Standard'))
      expect(typeColors.get('MainProject')).toBe(layout.headerColor)
      for (const name of layout.names) {
        expect(name.whiteSpace).toBe('nowrap')
        expect(name.content).toBeLessThanOrEqual(name.width + 1)
      }
      await page.screenshot({ path: testInfo.outputPath('hierarchy-links.png') })
    }
    await page.getByRole('button', { name: `进入PRJ-REAL-001-1的${category}`, exact: true }).click()
    await expect(page.getByRole('tab', { name: category.replace('BOM','') })).toHaveAttribute('aria-selected', 'true')
    await expect(page.locator('.pdm-project-detail')).toContainText('导航测试子项目')
    await expect(page.getByLabel('BOM维护')).toBeVisible()
    if (category === '标准件BOM') await page.screenshot({ path: testInfo.outputPath('child-standard-bom.png') })
    await page.getByRole('tab', { name: '多级总览' }).click()
    await expect(page.locator('.bom-overview .is-master-row')).toHaveCount(1)
    await expect(page.locator('.bom-overview .is-master-row')).toContainText('PRJ-REAL-001-1')
    await expect(page.getByRole('button', { name: '进入PRJ-REAL-001的标准件BOM', exact: true })).toHaveCount(0)
  }
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001', exact: true }).click()
  await expect(page.locator('.bom-overview .is-master-row')).toHaveCount(2)
  await page.getByRole('button', { name: '进入PRJ-REAL-001的标准件BOM', exact: true }).click()
  await expect(page.getByRole('tab', { name: '标准件' })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('.pdm-project-detail')).toContainText('导航测试产线')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).not.toBe('')
  expectNoRuntimeErrors(errors)
})

test('three BOM categories highlight state and differences behind text', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.route('**/assets/melon-jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景占位</title>' }))
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/bom-entry-options/**', route => route.fulfill({ json: [] }))
  await page.route('**/api/auth/heartbeat', route => route.fulfill({ json: {} }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const categories = [
    { kind: 'Standard', prefix: 'S', label: '标准件BOM' },
    { kind: 'NonStandard', prefix: 'N', label: '非标件BOM' },
    { kind: 'Electrical', prefix: 'E', label: '电气件BOM' },
  ]
  const snapshots = categories.flatMap(({ kind, prefix }) => [1, 2].map(number => ({
    id: `${kind}-version-${number}`, projectId, kind, versionNumber: number, label: `${prefix}-V0${number}`, state: 'Released',
    items: [
      { id: `${kind}-part`, kind, sequence: 1, drawingNumber: 'PART', name: `${prefix}历史版本物料${number}`, quantity: number, unit: '001', revision: 'A', complete: true },
      { id: `${kind}-unchanged`, kind, sequence: 2, drawingNumber: 'SAME', name: '原样物料', quantity: 1, unit: '001', revision: 'A', complete: true },
      { id: `${kind}-different`, kind, sequence: 3, drawingNumber: `ONLY-${number}`, name: '版本专属物料', quantity: 1, unit: '001', revision: 'A', complete: true },
    ],
    createdBy: 'engineer', updatedBy: 'engineer', createdAt: `2026-10-0${number}T00:00:00Z`, updatedAt: `2026-10-0${number}T00:00:00Z`,
  })))
  await page.route(/\/boms\/(Standard|NonStandard|Electrical)(?:\?.*)?$/, route => {
    const kind = new URL(route.request().url()).pathname.split('/').at(-1)
    const latest = snapshots.find(snapshot => snapshot.kind === kind && snapshot.versionNumber === 2)!
    const [changed, unchanged] = latest.items
    return route.fulfill({ json: [{ ...changed, quantity: 3 }, unchanged,
      { ...unchanged, id: `${kind}-excluded`, sequence: 3, name: '不参与发布物料', drawingNumber: 'EXCLUDED', isReleaseExcluded: true }] })
  })
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: snapshots }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  async function expectTextHighlight(marker: ReturnType<typeof page.locator>) {
    await expect(marker).toBeVisible()
    expect(await marker.evaluate(element => {
      const cell = element.closest('td')!
      const row = cell.closest('tr')!
      const background = getComputedStyle(element).backgroundColor
      return {
        highlighted: background !== 'rgba(0, 0, 0, 0)',
        textOnly: element.getBoundingClientRect().width < cell.getBoundingClientRect().width,
        coloredRowOrCell: [row, ...Array.from(row.cells)].some(item => getComputedStyle(item).backgroundColor === background),
      }
    })).toEqual({ highlighted: true, textOnly: true, coloredRowOrCell: false })
  }
  for (const { kind, prefix, label } of categories) {
    await page.getByRole('tab', { name: new RegExp('^' + label.replace('BOM', '')) }).click()
    const currentRows = page.locator('.pdm-bom-table.is-current-bom:visible')
    const changedRow = currentRows.locator('tr.is-release-modified')
    const marker = changedRow.locator('.pdm-bom-sequence-number')
    await expect(marker).toHaveText('1')
    await expect(currentRows.locator('tr.is-release-unchanged .pdm-bom-sequence-number')).toHaveCSS('background-color', 'rgba(0, 0, 0, 0)')
    await expectTextHighlight(marker)
    await marker.hover()
    await expectTextHighlight(marker)
    await expectTextHighlight(currentRows.locator('tr.is-release-unchanged .pdm-bom-quantity-reference-line > .is-published'))
    await expectTextHighlight(currentRows.locator('tr.is-release-excluded .pdm-bom-data-status'))
    if (kind === 'Standard') await currentRows.screenshot({ path: testInfo.outputPath('bom-state-text.png') })
    await page.getByRole('button', { name: '选择发布包', exact: true }).click()
    const picker = page.getByRole('dialog', { name: '选择发布包', exact: true })
    for (const number of [1, 2]) await picker.getByRole('checkbox', { name: `对比 ${prefix}-V0${number}`, exact: true }).check()
    await picker.getByRole('button', { name: '对比', exact: true }).click()
    const comparison = page.getByLabel('BOM发布包多选对比', { exact: true })
    const compared = comparison.locator('.bom-release-comparison__panel').last()
    for (const state of ['added', 'changed', 'removed']) {
      await expectTextHighlight(compared.locator(`tr.is-${state} td.is-difference > span`))
    }
    if (kind === 'Standard') await comparison.screenshot({ path: testInfo.outputPath('bom-comparison-text.png') })
    await page.getByRole('button', { name: '关闭对比', exact: true }).click()
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).toBe('UPTON-PLM')
  expectNoRuntimeErrors(errors)
})

test('three BOM categories compare inside the release picker and return to the previous BOM', async ({ page }, testInfo) => {
  test.setTimeout(90_000)
  await page.route('**/assets/melon-jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景占位</title>' }))
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/auth/heartbeat', route => route.fulfill({ json: {} }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const categories = [
    { kind: 'Standard', prefix: 'S', label: '标准件BOM' },
    { kind: 'NonStandard', prefix: 'N', label: '非标件BOM' },
    { kind: 'Electrical', prefix: 'E', label: '电气件BOM' },
  ]
  const snapshots = categories.flatMap(({ kind, prefix }) => [1, 2].map(number => ({
    id: `${kind}-version-${number}`, projectId, kind, versionNumber: number, label: `${prefix}-V0${number}`, state: 'Released',
    items: [{ id: `${kind}-part`, sequence: 1, drawingNumber: 'PART', name: `${prefix}历史版本物料${number}`, quantity: number, unit: '001', revision: 'A', complete: true }],
    createdBy: 'engineer', updatedBy: 'engineer', createdAt: `2026-10-0${number}T00:00:00Z`, updatedAt: `2026-10-0${number}T00:00:00Z`,
  })))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: snapshots }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const projectSearch = page.getByRole('region', { name: '当前项目', exact: true })
  const searchAlignment = await projectSearch.evaluate(element => {
    const box = element.getBoundingClientRect()
    const layout = element.closest('.pdm-project-layout')!
    const sidebar = layout.querySelector('.pdm-project-sidebar')!.getBoundingClientRect()
    const header = layout.querySelector('.pdm-project-detail__header')!.getBoundingClientRect()
    return Math.abs(box.left - sidebar.left) < 1 && Math.abs(box.width - sidebar.width) < 1 && Math.abs(box.top - header.top) < 1 && Math.abs(box.bottom - header.bottom) < 1
  })
  expect(searchAlignment).toBe(true)
  await projectSearch.getByRole('button', { name: '浏览项目', exact: true }).click()
  await expect(page.getByRole('dialog', { name: '浏览项目', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '关闭项目浏览', exact: true }).click()
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  for (const { kind, prefix, label } of categories) {
    await page.getByRole('tab', { name: new RegExp('^' + label.replace('BOM','')) }).click()
    const summaryActions = page.getByLabel('BOM统计与操作', { exact: true })
    await expect(summaryActions).toBeVisible()
    await expect(summaryActions).not.toContainText('对比已发布基线')
    const filters = summaryActions.getByRole('group', { name: '筛选发布版差异' })
    await expect(filters).toBeVisible()
    const fits = await filters.evaluate(element => {
      const bounds = element.getBoundingClientRect()
      return [...element.querySelectorAll('button')].every(button => {
        const control = button.getBoundingClientRect()
        return control.left >= bounds.left - 1 && control.right <= bounds.right + 1
      })
    })
    expect(fits).toBe(true)
    const searchFilters = page.getByRole('search', { name: '筛选BOM物料', exact: true })
    await expect(searchFilters.getByRole('searchbox')).toHaveCSS('width', '208px')
    for (const select of await searchFilters.locator('select').all()) await expect(select).toHaveCSS('width', '120px')
    await page.screenshot({ path: testInfo.outputPath(`${kind}-summary-actions.png`) })
    const picker = page.getByRole('dialog', { name: '选择发布包', exact: true })
    const openPicker = async () => {
      await page.getByRole('button', { name: '选择发布包', exact: true }).click()
      await expect(picker).toBeVisible()
      await expect(page.locator('.pdm-bom-release-picker-popover:visible')).toHaveCSS('opacity', '1')
    }
    await openPicker()
    if (!await picker.getByLabel('选择BOM版本').isVisible()) await picker.locator('summary').click()
    await picker.getByLabel('选择BOM版本').selectOption(`${kind}-version-1`)
    await expect(picker).not.toBeVisible()
    await expect(page.locator('.pdm-bom-table:visible')).toContainText(`${prefix}历史版本物料1`)
    const startComparison = async () => {
      await openPicker()
      for (const number of [1, 2]) await picker.getByRole('checkbox', { name: `对比 ${prefix}-V0${number}`, exact: true }).check()
      const compare = picker.locator('header').getByRole('button', { name: '对比', exact: true })
      await expect(compare).toBeVisible()
      const boxes = await compare.evaluate(button => ({ button: button.getBoundingClientRect().toJSON(), header: button.closest('header')!.getBoundingClientRect().toJSON() }))
      expect(boxes.button.x).toBeGreaterThan(boxes.header.x + boxes.header.width / 2)
      if (kind === 'Standard') await page.screenshot({ path: testInfo.outputPath('comparison-button-inside-picker.png') })
      await compare.click()
      await expect(picker).not.toBeVisible()
      await expect(page.locator('.bom-release-comparison__panel')).toHaveCount(2)
    }
    await startComparison()
    await page.getByRole('button', { name: '关闭对比', exact: true }).click()
    await expect(page.locator('.bom-release-comparison__panel')).toHaveCount(0)
    await expect(page.locator('.pdm-bom-table:visible')).toContainText(`${prefix}历史版本物料1`)
    await startComparison()
    await page.getByRole('button', { name: '关闭对比', exact: true }).click()
    await openPicker()
    if (!await picker.getByLabel('选择BOM版本').isVisible()) await picker.locator('summary').click()
    await picker.getByLabel('选择BOM版本').selectOption(`${kind}-version-2`)
    await expect(picker).not.toBeVisible()
    await expect(page.locator('.bom-release-comparison__panel')).toHaveCount(0)
    await expect(page.locator('.pdm-bom-table:visible')).toContainText(`${prefix}历史版本物料2`)
  }
  await page.setViewportSize({ width: 1100, height: 800 })
  await page.getByRole('button', { name: '选择发布包', exact: true }).click()
  const picker = page.getByRole('dialog', { name: '选择发布包', exact: true })
  await expect(picker.locator('header').getByRole('button', { name: '对比', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('comparison-picker-narrow.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).toBe('UPTON-PLM')
  expectNoRuntimeErrors(errors)
})

test('login security settings switches and device approval work on LAN HTTP', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const policy = { singleSessionEnabled: false, deviceBindingEnabled: false, version: 'initial' }
  const device = { id: 'device-one', machine: '设计电脑-LI', mac: '001122334455', approved: false, requestedAt: '2026-10-22T01:00:00Z', lastSeenAt: new Date().toISOString() }
  const session = { id: 'plugin-session', type: 'solidworks', machine: device.machine, version: 'initial', revoked: false, createdAt: device.requestedAt, lastSeenAt: device.lastSeenAt }
  const writes: string[] = []
  await mockPlanCompanionPanels(page)
  await page.route('**/api/login-security**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/policy')) { Object.assign(policy, route.request().postDataJSON(), { version: 'enabled' }); writes.push('policy'); return route.fulfill({ json: policy }) }
    if (path.endsWith('/devices/device-one')) { device.approved = route.request().postDataJSON().approved; writes.push('device'); return route.fulfill({ json: true }) }
    if (path.endsWith('/sessions/plugin-session')) { session.revoked = true; writes.push('logout'); return route.fulfill({ json: true }) }
    return route.fulfill({ json: { policy, canEditPolicy: true, users: [{ username: 'li.pw', devices: [device], sessions: [session] }] } })
  })
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.goto('/')
  expect(await page.title()).toBe('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '登录安全', exact: true }).click()
  const panel = page.getByLabel('登录安全设置')
  await expect(panel).toBeVisible()
  await expect(panel.getByRole('switch')).toHaveCount(2)
  for (const item of await panel.getByRole('switch').all()) await expect(item).not.toBeChecked()
  await panel.getByRole('switch', { name: /启用同端登录限制/ }).check()
  await panel.getByRole('button', { name: '保存设置' }).click()
  await expect(panel.getByRole('status')).toContainText('所有旧登录需要重新登录')
  page.on('dialog', dialog => dialog.accept())
  await panel.getByRole('button', { name: '确认绑定' }).click()
  await expect(panel.getByRole('button', { name: '解除绑定' })).toBeVisible()
  await panel.getByRole('button', { name: '强制下线' }).click()
  await expect(panel.getByRole('button', { name: '强制下线' })).toBeDisabled()
  await expect(panel).toContainText('网页端只限制登录会话，不限制电脑')
  await page.screenshot({ path: join(tmpdir(), 'pdm-login-security-desktop.png'), fullPage: false })
  await page.setViewportSize({ width: 1100, height: 800 })
  await expect(panel.getByRole('switch', { name: /启用同端登录限制/ })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-login-security-narrow.png'), fullPage: false })
  expect(writes).toEqual(['policy', 'device', 'logout'])
  expectNoRuntimeErrors(errors)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

async function mockPlanCompanionPanels(page: Page) {
  await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { projectId, rowVersion: 0 }, customerName: '', canEdit: false } }))
  await page.route('**/api/projects/*/nameplate', route => route.fulfill({ json: { nameplate: { projectId, rowVersion: 0 }, canEdit: false, template: { fields: [] } } }))
  await page.route('**/api/projects/*/budget/assessments', route => route.fulfill({ json: { sheets: [], amounts: {} } }))
}

test('BOM more actions stay clickable above the table without a selection', async ({ page }) => {
  await page.setViewportSize({ width: 1787, height: 982 })
  await page.route('**/api/bom-entry-options/*', route => route.fulfill({ json: { options: { revision: 1, material: [] }, canManage: true } }))
  await page.route('**/api/projects/*/boms/planned-outside', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/boms/NonStandard**', route => route.fulfill({ json: [] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^非标件/ }).click()
  const menu = page.locator('.pdm-bom-operation-menu')
  const trigger = menu.locator('summary')
  await trigger.click()
  // 仅检查 details.open 无法发现滚动工具栏把菜单裁掉的情况。
  await menu.getByRole('button', { name: /回收站/ }).click({ timeout: 5000 })
  await page.getByRole('button', { name: '关闭BOM回收站' }).click()
  await page.setViewportSize({ width: 850, height: 600 })
  await page.getByRole('tab', { name: /^标准件/ }).click()
  await trigger.press('Enter')
  await menu.getByRole('button', { name: '导出', exact: true }).click({ trial: true, timeout: 5000 })
  await trigger.press('Escape')
  await expect(trigger).toBeFocused()
  await expect(menu.locator('details')).not.toHaveAttribute('open', '')
})

async function mockBomHierarchySummary(page: Page) {
  await page.route('**/api/projects/*/bom-headers/overview', route => route.fulfill({ json: [{ projectId: new URL(route.request().url()).pathname.split('/')[3], headers: [], categories: ['Standard', 'NonStandard', 'Electrical'].map(kind => ({ kind, itemCount: 0, effectiveCount: 0, unresolvedCount: 0, longLeadPublished: false })) }] }))
}

test('project overview opens the plan for the clicked row, including shared master plans', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/projects/*/{folder-documents,document-relations,folders,drawing-reviews,risk-overview}', route => route.fulfill({ json: [] }))
  await page.route(/\/api\/projects\/[^/]+\/validation-plan(?:\?.*)?$/, route => route.fulfill({ json: null }))
  const root = { id: projectId, code: 'PLAN-NAV', name: '计划跳转主项目', owner: 'admin', designers: [], quantity: 1,
    serialNumbers: [], isActive: true, vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', canReadContent: true }
  const independent = { ...root, id: '22222222-2222-2222-2222-222222222222', code: 'PLAN-NAV-1', name: '独立计划子项目', parentProjectId: root.id, rootProjectId: root.id }
  const shared = { ...independent, id: '33333333-3333-3333-3333-333333333333', code: 'PLAN-NAV-2', name: '共用计划子项目' }
  const projects = [root, independent, shared]
  const plan = (id: string, taskName: string) => ({
    id: `plan-${id}`, projectId: id, templateName: '设备模板', currentStage: 'Design', approvalStatus: 'Draft',
    baselineVersion: 0, plannedStart: '2026-11-10', plannedFinish: '2026-11-20', forecastFinish: '2026-11-20', rowVersion: 1,
    stages: [{ code: 'Design', name: '设计' }],
    tasks: [{ id: `task-${id}`, name: taskName, stage: 'Design', plannedStart: '2026-11-10', plannedFinish: '2026-11-20',
      durationDays: 11, completionPercent: 0, status: 'NotStarted', predecessorTaskIds: [], weight: 1, sortOrder: 10 }],
    createdBy: 'admin', createdAt: '2026-11-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-11-10T00:00:00Z',
  })
  const plans = new Map([[root.id, plan(root.id, '主项目设计任务')], [independent.id, plan(independent.id, '子项目设计任务')]])
  await page.route('**/api/projects', route => route.fulfill({ json: projects }))
  for (const project of projects) {
    await page.route(`**/api/projects/${project.id}`, route => route.fulfill({ json: project }))
    await page.route(`**/api/projects/${project.id}/plan`, route => route.fulfill({ json: plans.get(project.id) ?? null }))
  }
  await page.route('**/api/project-plan-templates**', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/plan/portfolio', route => route.fulfill({ json: {
    rootProjectId: root.id, currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0,
    projects: projects.map(project => ({ projectId: project.id, projectCode: project.code, projectName: project.name,
      isRoot: project.id === root.id, hasPlan: plans.has(project.id), completionPercent: 0, isLagging: false, isAtRisk: false, plan: plans.get(project.id) })),
  } }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.setViewportSize({ width: 1916, height: 960 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const overview = page.getByRole('button', { name: '概览', exact: true })
  const portfolio = page.locator('article[aria-label="项目总览"]')
  const row = (code: string) => portfolio.locator('tbody tr').filter({ has: page.getByText(code, { exact: true }) })
  const tasks = page.locator('.pdm-gantt-info-row.is-task .pdm-gantt-name strong')
  await row(root.code).getByText(root.code, { exact: true }).click()
  await expect(tasks).toHaveText(['主项目设计任务'])
  await overview.click()
  await row(independent.code).getByText(independent.code, { exact: true }).click()
  await expect(tasks).toHaveText(['子项目设计任务'])
  await overview.click()
  await row(shared.code).press('Enter')
  await expect(tasks).toHaveText(['主项目设计任务'])
  await expect(page.getByText(/全部子项目（/)).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'pdm-overview-shared-master-plan.png'), animations: 'disabled' })
  await page.getByRole('button', { name: '查看子项目汇总', exact: true }).click()
  await expect(page.getByText(/全部子项目（/)).toBeVisible()
  await page.getByRole('button', { name: '编辑主计划', exact: true }).click()
  await expect(tasks).toHaveText(['主项目设计任务'])
  await expect(page).toHaveTitle(/UPTON|UPLM/)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('project plan toolbar filters keep table and gantt rows aligned over LAN HTTP', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  const project = { id: projectId, code: 'PLAN-FILTER', name: '甘特图筛选验收', owner: 'admin', primaryProjectManager: 'admin',
    collaborativeProjectManagers: [], designers: ['engineer'], designLeads: [], quantity: 1, serialNumbers: [], isActive: true,
    vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', canReadContent: true, permissionSchemaVersion: 2,
    effectiveProjectPermissions: ['project.view', 'project.content.view', 'project.tab.overview.view', 'project.tab.project-plan.view',
      'project.content.write', 'project.plan.view', 'project.plan.edit', 'project.plan.update'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  const task = { stage: 'Design', plannedStart: '2026-09-10', plannedFinish: '2026-09-22', durationDays: 13, completionPercent: 0,
    status: 'NotStarted', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 10 }
  const plan = { id: 'filter-plan', projectId, templateId: 'template', templateName: '设备模板', currentStage: 'Design', approvalStatus: 'Draft',
    baselineVersion: 0, plannedStart: task.plannedStart, plannedFinish: task.plannedFinish, forecastFinish: task.plannedFinish, rowVersion: 1,
    stages: [{ code: 'Design', name: '设计' }, { code: 'Assembly', name: '装配' }],
    tasks: [{ ...task, id: 'mechanical', name: '机械设计', assignee: 'engineer' }, { ...task, id: 'electrical', name: '电气设计', assignee: 'admin', sortOrder: 20 },
      { ...task, id: 'assembly', name: '机械装配', stage: 'Assembly', assignee: 'engineer', sortOrder: 30 },
      { ...task, id: 'acceptance', name: '装配验收', stage: 'Assembly', sortOrder: 40 }],
    createdBy: 'admin', createdAt: '2026-09-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-10T00:00:00Z' }
  await page.route(/\/api\/(?:project-plan-templates|projects\/[^/]+\/plan(?:\/portfolio)?)(?:\?.*)?$/, route => {
    const path = new URL(route.request().url()).pathname
    return route.fulfill({ json: path === '/api/project-plan-templates' ? [] : path.endsWith('/portfolio')
      ? { rootProjectId: projectId, currentStage: 'Design', completionPercent: 0, projects: [] } : plan })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.setViewportSize({ width: 1916, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '计划', exact: true }).click()
  const filters = page.getByLabel('甘特图任务筛选', { exact: true })
  const taskNames = () => page.locator('.pdm-gantt-info-row.is-task .pdm-gantt-name strong')
  await expect(taskNames()).toHaveText(['机械设计', '电气设计', '机械装配', '装配验收'])
  await expect(page.getByRole('button', { name: '批量调整', exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: '重新生成', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '提交审批', exact: true })).toHaveCount(0)
  const ticks = (await page.locator('.pdm-gantt-timeline-head').textContent())!
  const choose = async (label: string, option: string) => {
    await filters.locator('.el-select').filter({ has: page.getByRole('combobox', { name: label, exact: true }) }).locator('.el-select__wrapper').click()
    await page.getByRole('option', { name: option, exact: true }).click()
    await filters.locator('small').click()
  }
  const checkAlignment = async () => {
    const rows = await page.locator('.pdm-gantt-table').evaluate(element => {
      const info = [...element.querySelectorAll('.pdm-gantt-info-row')].map(row => row.getBoundingClientRect())
      const gantt = [...element.querySelectorAll('.pdm-gantt-timeline-row')].map(row => row.getBoundingClientRect())
      return { sameLength: info.length === gantt.length, aligned: info.every((row, index) => Math.abs(row.top - gantt[index]!.top) <= 1 && Math.abs(row.height - gantt[index]!.height) <= 1) }
    })
    expect(rows).toEqual({ sameLength: true, aligned: true })
  }
  await choose('筛选阶段', '设计')
  await expect(taskNames()).toHaveText(['机械设计', '电气设计'])
  await expect(page.locator('.pdm-gantt-info-row.is-stage')).toHaveCount(1)
  await expect(page.locator('.pdm-gantt-timeline-head')).toHaveText(ticks)
  await expect(page.getByLabel('筛选任务', { exact: true })).toHaveCount(0)
  await choose('筛选责任人', '系统管理员')
  await expect(taskNames()).toHaveText(['电气设计'])
  await checkAlignment()
  await filters.getByRole('button', { name: '清空筛选', exact: true }).click()
  await choose('筛选阶段', '设计')
  await choose('筛选责任人', '待分配')
  await expect(page.getByRole('heading', { name: '暂无符合筛选条件的任务', exact: true })).toBeVisible()
  await filters.getByRole('button', { name: '清空筛选', exact: true }).click()
  await expect(taskNames()).toHaveCount(4)
  await choose('筛选阶段', '装配')
  await choose('筛选责任人', '待分配')
  await expect(taskNames()).toHaveText(['装配验收'])
  await checkAlignment()
  await expect(filters.getByRole('status')).toHaveText('匹配 1 / 4 项任务')
  await page.screenshot({ path: join(tmpdir(), 'pdm-plan-filters-combined.png'), animations: 'disabled' })
  await filters.getByRole('button', { name: '清空筛选', exact: true }).click()
  await expect(taskNames()).toHaveCount(4)
  await page.getByLabel('折叠信息列', { exact: true }).click()
  await expect(page.getByRole('combobox', { name: '筛选责任人', exact: true })).toBeVisible()
  await choose('筛选阶段', '设计')
  await expect(taskNames()).toHaveText(['机械设计', '电气设计'])
  await checkAlignment()
  await page.setViewportSize({ width: 1280, height: 900 })
  await expect(filters).toBeVisible()
  expect(await filters.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true)
  await checkAlignment()
  await page.screenshot({ path: join(tmpdir(), 'pdm-plan-filters-narrow.png'), animations: 'disabled' })
  expectNoRuntimeErrors(errors)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('project plan toolbar uses uniform buttons and shows actual completion date', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const plan = {
    id: 'plan-1', projectId, templateId: 'template-1', templateName: '设备模板', currentStage: 'Design',
    approvalStatus: 'Draft', baselineVersion: 0, plannedStart: '2026-09-10', plannedFinish: '2026-09-22', forecastFinish: '2026-09-22', rowVersion: 1,
    stages: [{ code: 'Design', name: '设计', participatesInDelivery: true, durationRatio: 1, progressRatio: 1 }],
    stageSchedules: [{ stage: 'Design', startDate: '2026-09-10', durationDays: 13 }],
    tasks: [{
      id: 'task-1', name: '机械设计', stage: 'Design', assignee: 'engineer', durationDays: 13,
      plannedStart: '2026-09-10', plannedFinish: '2026-09-22', actualStart: '2026-09-10', actualFinish: '2026-09-20',
      completionPercent: 100, status: 'Completed', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 10,
    }],
    createdBy: 'admin', createdAt: '2026-09-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-10T00:00:00Z',
  }
  await page.route(/\/api\/(?:project-plan-templates|projects\/[^/]+\/plan(?:\/portfolio)?)(?:\?.*)?$/, async route => {
    const path = new URL(route.request().url()).pathname
    const body = path === '/api/project-plan-templates'
      ? []
      : path.endsWith('/portfolio')
        ? { rootProjectId: projectId, currentStage: 'Design', completionPercent: 100, laggingProjectCount: 0, riskProjectCount: 0, projects: [] }
        : plan
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
  })
  const errors: string[] = []
  page.on('console', message => {
    if (message.type() === 'error') errors.push(`${message.location().url}: ${message.text()}`)
  })
  await page.setViewportSize({ width: 1920, height: 1080 })
  await page.clock.install({ time: new Date('2026-09-16T12:00:00+08:00') })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '计划', exact: true }).click()

  const toolbar = page.locator('.pdm-plan-toolbar')
  await expect(toolbar).toBeVisible()
  const buttonSizes = await toolbar.locator('.pdm-plan-view-tabs > button, .pdm-plan-toolbar__actions > button').evaluateAll(buttons => buttons.map(button => {
    const rect = button.getBoundingClientRect()
    return { text: button.textContent?.trim(), isTab: !!button.closest('.pdm-plan-view-tabs'), width: rect.width, height: rect.height }
  }))
  expect(buttonSizes.length).toBeGreaterThan(2)
  expect(buttonSizes.every(button => button.width === 80 && button.height === 28)).toBe(true)
  const headerCells = await page.locator('.pdm-gantt-info-head > span').evaluateAll(cells => cells.filter(cell => cell.textContent?.trim()).map(cell => {
    const rect = cell.getBoundingClientRect()
    return { text: cell.textContent?.trim(), left: rect.left, centerY: rect.top + rect.height / 2 }
  }))
  expect(headerCells.map(cell => cell.text)).toEqual(['项目 / 任务', '阶段', '责任人', '进度', '计划日期', '工期', '完成日期'])
  expect(headerCells.every((cell, index) => index === 0 || cell.left > headerCells[index - 1]!.left), JSON.stringify(headerCells)).toBe(true)
  expect(Math.max(...headerCells.map(cell => cell.centerY)) - Math.min(...headerCells.map(cell => cell.centerY))).toBeLessThanOrEqual(1)
  await expect(page.locator('.pdm-gantt-info-row.is-task > span').filter({ hasText: '2026-09-20' })).toHaveCount(1)
  await toolbar.getByRole('button', { name: '日', exact: true }).click()
  await expect(toolbar.getByRole('button', { name: '日', exact: true })).toHaveClass(/is-active/)
  await toolbar.getByRole('button', { name: '周', exact: true }).click()
  await expect(toolbar.getByRole('button', { name: '周', exact: true })).toHaveClass(/is-active/)
  await expect(page.locator('.pdm-gantt-tick', { hasText: 'W37' }).first()).toBeVisible()
  const todayMarker = await page.locator('.pdm-gantt-today.is-header').evaluate(marker => {
    const line = marker.getBoundingClientRect()
    const label = marker.querySelector<HTMLElement>('.pdm-gantt-today__label')!.getBoundingClientRect()
    return { text: marker.textContent?.trim(), lineX: line.left, labelCenterX: label.left + label.width / 2 }
  })
  expect(todayMarker.text).toBe('今天')
  expect(Math.abs(todayMarker.labelCenterX - todayMarker.lineX)).toBeLessThanOrEqual(1)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('project-plan-toolbar-80x32-completion-date.png'), fullPage: false })
  await page.setViewportSize({ width: 1285, height: 1114 })
  await page.screenshot({ path: testInfo.outputPath('project-plan-week-number-today-1285.png'), fullPage: false })
})

test('project plan stages can overlap and moving one stage keeps unrelated stages unchanged', async ({ page }, testInfo) => {
  const project = { id: projectId, code: 'PRJ-REAL-001', name: '并行排期项目', owner: 'admin', primaryProjectManager: 'admin', collaborativeProjectManagers: [],
    vaultLocation: 'D:\\PDM\\PRJ-REAL-001', releaseLocation: 'D:\\Release\\PRJ-REAL-001', isActive: true, quantity: 1, serialNumbers: [], designers: [], canReadContent: true, effectiveProjectPermissions: ['project.plan.edit'] }
  const plan = {
    id: 'parallel-plan', projectId, templateId: 'template-1', templateName: '并行模板', currentStage: 'Design',
    approvalStatus: 'Draft', baselineVersion: 0, plannedStart: '2026-09-05', plannedFinish: '2026-09-25', forecastFinish: '2026-09-25', rowVersion: 1,
    stages: [
      { code: 'Design', name: '设计', participatesInDelivery: true, durationRatio: .5, progressRatio: .5 },
      { code: 'Preparation', name: '备料', participatesInDelivery: true, durationRatio: .5, progressRatio: .5 },
    ],
    stageSchedules: [
      { stage: 'Design', startDate: '2026-09-05', durationDays: 11 },
      { stage: 'Preparation', startDate: '2026-09-16', durationDays: 10 },
    ],
    tasks: [
      { id: 'design-task', name: '设计任务', stage: 'Design', assignee: 'admin', durationDays: 14, plannedStart: '2026-09-05', plannedFinish: '2026-09-18', completionPercent: 82, status: 'InProgress', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 10 },
      { id: 'prepare-task', name: '备料任务', stage: 'Preparation', assignee: 'admin', durationDays: 16, plannedStart: '2026-09-10', plannedFinish: '2026-09-25', completionPercent: 0, status: 'NotStarted', predecessorTaskIds: [], weight: 1, isMilestone: false, isRequired: true, sortOrder: 20 },
    ],
    createdBy: 'admin', createdAt: '2026-09-10T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-09-10T00:00:00Z',
  }
  let saved: { tasks: typeof plan.tasks; changeReason: string } | null = null
  await page.route('**/api/projects**', async route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/api/projects') return route.fulfill({ json: [project] })
    if (url.pathname === `/api/projects/${projectId}`) return route.fulfill({ json: project })
    return route.fallback()
  })
  await page.route(/\/api\/(?:project-plan-templates|projects\/[^/]+\/plan(?:\/portfolio)?)(?:\?.*)?$/, async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/project-plan-templates') return route.fulfill({ json: [] })
    if (path.endsWith('/portfolio')) return route.fulfill({ json: { rootProjectId: projectId, currentStage: 'Design', completionPercent: 0, laggingProjectCount: 0, riskProjectCount: 0, projects: [] } })
    if (route.request().method() === 'PUT') {
      saved = route.request().postDataJSON() as typeof saved
      return route.fulfill({ json: { ...plan, ...(saved ?? {}), rowVersion: 2 } })
    }
    return route.fulfill({ json: plan })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.setViewportSize({ width: 1988, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '计划', exact: true }).click()

  await expect(page.getByText(/拖动阶段条可整体平移/)).toHaveCount(0)
  await expect(page.getByText(/保存主项目计划会同步跟随且未批准/)).toHaveCount(0)
  await expect(page.locator('.pdm-plan-summary')).toContainText('项目发货日期')
  await expect(page.locator('.pdm-plan-summary')).toContainText('2026-09-25')
  const summaryCards = page.locator('.pdm-plan-summary > article')
  await expect(summaryCards).toHaveCount(6)
  const cardLayout = () => summaryCards.evaluateAll(cards => cards.map(card => {
    const header = card.querySelector('.pdm-budget__card-heading')!.getBoundingClientRect()
    const value = card.querySelector('.pdm-budget__card-value > strong')!.getBoundingClientRect()
    const caption = card.querySelector('.pdm-budget__card-caption')?.getBoundingClientRect()
    return {
      height: card.getBoundingClientRect().height,
      headerBeforeValue: header.bottom <= value.top,
      captionAfterValue: !caption || caption.top >= value.bottom,
    }
  }))
  for (const [width, expectedHeight] of [[1707, 112], [1180, 82]] as const) {
    await page.setViewportSize({ width, height: 974 })
    const layout = await cardLayout()
    expect(layout.map(card => card.height)).toEqual(Array(6).fill(expectedHeight))
    expect(layout.every(card => card.headerBeforeValue && card.captionAfterValue)).toBe(true)
  }
  await page.setViewportSize({ width: 1988, height: 1114 })
  const stageCard = page.getByRole('button', { name: '查看阶段进度详情' })
  await expect(stageCard).toBeVisible()
  await stageCard.press('Enter')
  await expect(page.getByRole('heading', { name: '阶段进度详情', exact: true })).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(page.getByText('资源冲突', { exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '收起阶段', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '折叠列', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: '收起全部阶段', exact: true }).click()
  await expect(page.getByRole('button', { name: '展开全部阶段', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '展开全部阶段', exact: true }).click()
  await page.getByRole('button', { name: '折叠信息列', exact: true }).click()
  await expect(page.getByRole('button', { name: '展开信息列', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '展开信息列', exact: true }).click()
  const infoRowHeights = await page.locator('.pdm-gantt-info-row').evaluateAll(rows => rows.map(row => row.getBoundingClientRect().height))
  const timelineRowHeights = await page.locator('.pdm-gantt-timeline-row').evaluateAll(rows => rows.map(row => row.getBoundingClientRect().height))
  expect([...new Set(infoRowHeights)]).toEqual([40])
  expect([...new Set(timelineRowHeights)]).toEqual([40])
  const stageBars = page.locator('.pdm-gantt-timeline-row.is-stage .pdm-gantt-bar')
  await expect(stageBars).toHaveCount(2)
  await expect(stageBars.first().locator('b')).toHaveText('0%')
  const boxes = await stageBars.evaluateAll(items => items.map(item => {
    const rect = item.getBoundingClientRect()
    return { left: rect.left, right: rect.right }
  }))
  expect(boxes[0]!.right).toBeGreaterThan(boxes[1]!.left)
  const first = await stageBars.first().boundingBox()
  expect(first).not.toBeNull()
  await page.mouse.move(first!.x + first!.width / 2, first!.y + first!.height / 2)
  await page.mouse.down()
  await page.mouse.move(first!.x + first!.width / 2 + 60, first!.y + first!.height / 2)
  await page.mouse.up()
  await expect.poll(() => saved).not.toBeNull()
  const design = saved!.tasks.find(task => task.id === 'design-task')!
  const preparation = saved!.tasks.find(task => task.id === 'prepare-task')!
  expect(design.plannedStart).not.toBe('2026-09-05')
  expect(preparation.plannedStart).toBe('2026-09-10')
  expect(preparation.plannedFinish).toBe('2026-09-25')
  expect(saved!.changeReason).toContain('其他阶段不再保持首尾连续')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('project-plan-overlapping-stages.png'), fullPage: false })
})

test('engineer logs in and reads the API-backed PLM workspace', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1920, height: 1080 })
  const projectTabErrors: string[] = []
  page.on('pageerror', error => projectTabErrors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' || message.type() === 'warning') projectTabErrors.push(`${message.text()} ${message.location().url}`.trim())
  })
  const contentResponses: number[] = []
  page.on('response', response => {
    if (response.url().includes('globalStatusContent')) contentResponses.push(response.status())
  })
  await page.addInitScript(() => {
    Object.defineProperty(window, 'pdmHostMessages', {
      configurable: true,
      value: [],
      writable: true,
    })
    Object.defineProperty(window.chrome, 'webview', {
      configurable: true,
      value: { postMessage: (message: unknown) => (window as unknown as { pdmHostMessages: unknown[] }).pdmHostMessages.push(message), addEventListener: () => undefined },
    })
  })
  await page.goto('/')

  await expect(page.getByRole('main', { name: '未登录主页' })).toBeVisible()
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('engineer')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.getByRole('button', { name: '项目中心', exact: true })).toBeVisible()
  const titlebar = page.locator('.pdm-titlebar')
  await expect(titlebar).toContainText('昆山阿普顿自动化系统有限公司')
  await expect(titlebar).toContainText('工程师')
  await expect(titlebar.getByRole('button', { name: '消息' })).toBeVisible()
  await expect(titlebar.getByRole('button', { name: '切换深浅色主题', exact: true })).toBeVisible()
  await expect(titlebar.getByRole('button', { name: '退出' })).toBeVisible()
  const idleStatus = titlebar.locator('.pdm-global-status.is-idle')
  await expect(idleStatus).toBeVisible()
  await expect(idleStatus.locator('.pdm-global-status__text')).not.toBeEmpty()
  await expect(idleStatus.locator('.pdm-global-status__source')).not.toBeEmpty()
  await expect(idleStatus).not.toContainText('UPTON')
  await idleStatus.click()
  await expect(page.locator('.pdm-global-status-detail')).toContainText('来源：')
  await page.screenshot({ path: testInfo.outputPath('global-status-content.png'), fullPage: false })
  await page.keyboard.press('Escape')
  await page.setViewportSize({ width: 1285, height: 1114 })
  const statusGeometry = await page.evaluate(() => {
    const company = document.querySelector<HTMLElement>('.pdm-tenant-company')?.getBoundingClientRect()
    const statusElement = document.querySelector<HTMLElement>('.pdm-global-status')
    const textElement = statusElement?.querySelector<HTMLElement>('.pdm-global-status__text')
    const sourceElement = statusElement?.querySelector<HTMLElement>('.pdm-global-status__source')
    const status = statusElement?.getBoundingClientRect()
    const text = textElement?.getBoundingClientRect()
    const source = sourceElement?.getBoundingClientRect()
    return {
      gap: company && status ? status.left - company.right : -1,
      overflow: document.documentElement.scrollWidth - window.innerWidth,
      lineHeight: statusElement ? getComputedStyle(statusElement).lineHeight : '',
      sourceFontWeight: sourceElement ? getComputedStyle(sourceElement).fontWeight : '',
      textInside: Boolean(status && text && text.top >= status.top && text.bottom <= status.bottom),
      sourceInside: Boolean(status && source && source.top >= status.top && source.bottom <= status.bottom),
    }
  })
  expect(Math.abs(statusGeometry.gap - 5)).toBeLessThanOrEqual(1)
  expect(statusGeometry.overflow).toBeLessThanOrEqual(0)
  expect(statusGeometry.lineHeight).toBe('20px')
  expect(statusGeometry.sourceFontWeight).toBe('400')
  expect(statusGeometry.textInside).toBe(true)
  expect(statusGeometry.sourceInside).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('global-status-content-1285.png'), fullPage: false })
  expect(contentResponses).toContain(200)
  await page.setViewportSize({ width: 1920, height: 1080 })
  const crmShellLayout = await page.evaluate(() => {
    const sidebar = document.querySelector<HTMLElement>('.pdm-sidebar')
    const brand = document.querySelector<HTMLElement>('.pdm-sidebar__brand')
    const navItem = document.querySelector<HTMLElement>('.pdm-nav-item')
    const titlebar = document.querySelector<HTMLElement>('.pdm-titlebar')
    const main = document.querySelector<HTMLElement>('.pdm-main')
    const sidebarStyle = sidebar ? getComputedStyle(sidebar) : null
    const titlebarStyle = titlebar ? getComputedStyle(titlebar) : null
    const mainStyle = main ? getComputedStyle(main) : null
    return {
      sidebarWidth: sidebar?.getBoundingClientRect().width ?? 0,
      brandHeight: brand?.getBoundingClientRect().height ?? 0,
      navItemHeight: navItem?.getBoundingClientRect().height ?? 0,
      titlebarHeight: titlebar?.getBoundingClientRect().height ?? 0,
      sidebarBackground: sidebarStyle?.backgroundImage ?? '',
      titlebarBackground: titlebarStyle?.backgroundColor ?? '',
      mainPadding: mainStyle?.paddingTop ?? '',
    }
  })
  expect(crmShellLayout.sidebarWidth).toBe(140)
  expect(crmShellLayout.brandHeight).toBe(50)
  expect(crmShellLayout.navItemHeight).toBe(44)
  expect(crmShellLayout.titlebarHeight).toBe(50)
  expect(crmShellLayout.sidebarBackground).toBe('none')
  expect(crmShellLayout.titlebarBackground).toBe('rgb(249, 249, 249)')
  expect(crmShellLayout.mainPadding).toBe('0px')
  await page.screenshot({ path: testInfo.outputPath('crm-shell-project-center.png'), fullPage: false })
  await page.getByRole('banner').getByRole('button', { name: '切换深浅色主题', exact: true }).click()
  await expect(page.locator('.pdm-app-shell')).toHaveClass(/theme-c/)
  await expect.poll(() => page.evaluate(() => localStorage.getItem('plm_theme'))).toBe('c')
  await page.getByRole('banner').getByRole('button', { name: '消息' }).click()
  await expect(page.locator('.pdm-message-drawer:not([data-pdm-genie-layer] *)').getByLabel('我的待办')).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(page.locator('.pdm-message-drawer:not([data-pdm-genie-layer] *)')).toBeHidden()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('tab', { name: '全部项目', exact: true }).click()
  await expect(page.getByRole('columnheader', { name: '序列号' })).toBeVisible()
  await expect(page.getByRole('cell', { name: '70000001' })).toBeVisible()
  await page.getByLabel('事业部筛选').selectOption('自动化事业部')
  for (const [label, name] of [['项目经理筛选', '陈经理'], ['主设计或设计人员筛选', '李主设']]) {
    const combo = page.getByRole('combobox', { name: label, exact: true })
    await combo.click()
    await page.locator('#' + await combo.getAttribute('aria-controls')).getByRole('option', { name, exact: true }).click()
  }
  await expect(page.getByRole('button', { name: '进入项目 PRJ-REAL-001', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '进入项目 PRJ-REAL-001', exact: true }).click()

  await enterProject(page)
  await expect(page.locator('.pdm-project-sidebar__summary').getByText('PRJ-REAL-001 · 真实装配项目', { exact: true })).toBeVisible()
  await expect(page.getByRole('banner').getByText('真实工程师', { exact: true })).toBeVisible()
  await expect(page.locator('.pdm-project-tabs button')).toHaveText(['概览', '信息', '文件', '计划', '预算', '质量', 'OPL', '图档', 'BOM', '发布', '备料', '记录', '设置'])
  await page.getByRole('button', { name: '文件', exact: true }).click()
  await expect(page.getByRole('region', { name: '项目文件夹', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('project-tabs-overview-file-project-plan-1920.png'), fullPage: false })
  await page.setViewportSize({ width: 1285, height: 1114 })
  await expect(page.locator('.pdm-project-tabs button')).toHaveText(['概览', '信息', '文件', '计划', '预算', '质量', 'OPL', '图档', 'BOM', '发布', '备料', '记录', '设置'])
  await page.screenshot({ path: testInfo.outputPath('project-tabs-overview-file-project-plan-1285.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(projectTabErrors)
  await page.setViewportSize({ width: 1920, height: 1080 })
  const folderTree = page.getByRole('region', { name: '项目文件夹', exact: true }).getByRole('tree')
  const mechanical = folderTree.getByText('机械图纸', { exact: true })
  await expect(mechanical).toBeVisible()
  await expect(folderTree.getByText('PRJ-REAL-001-0', { exact: true })).toHaveCount(0)
  await mechanical.click()
  await folderTree.getByText('PRJ-REAL-001-0', { exact: true }).click()
  const fileDetails = page.getByRole('table', { name: '受控图档' })
  await expect(fileDetails).toBeVisible()
  await expect(fileDetails.getByRole('columnheader')).toHaveCount(8)
  const fileDetailWidths = await fileDetails.evaluate(table => {
    const headers = [...table.querySelectorAll<HTMLElement>('th')]
    return { table: table.getBoundingClientRect().width, number: headers[1]?.getBoundingClientRect().width ?? 0, name: headers[2]?.getBoundingClientRect().width ?? 0, updated: headers[7]?.getBoundingClientRect().width ?? 0 }
  })
  expect(fileDetailWidths.table).toBeGreaterThanOrEqual(1080)
  expect(fileDetailWidths.number).toBeGreaterThanOrEqual(170)
  expect(fileDetailWidths.name).toBeGreaterThanOrEqual(170)
  expect(fileDetailWidths.updated).toBeGreaterThanOrEqual(170)
  await page.getByRole('button', { name: '图档', exact: true }).click()
  await page.evaluate(({ projectId }) => window.dispatchEvent(new CustomEvent('pdm-workspace-local-state', { detail: {
    projectId,
    projectCode: 'PRJ-REAL-001',
    projectDirectory: 'E:\\Workspace\\View\\PRJ-REAL-001',
    projectDirectoryExists: true,
    items: [
      { documentId: 'doc-root', fileName: 'REAL-ASM-001.SLDASM', fullPath: 'E:\\Workspace\\View\\PRJ-REAL-001\\REAL-ASM-001.SLDASM', localState: 'Editable', localStateLabel: '可编辑', localRevision: 'W2', latestRevision: 'W2', message: '已由你检出，可以继续编辑。', isReadOnly: false },
      { documentId: 'doc-part', fileName: 'REAL-PRT-001.SLDPRT', fullPath: 'E:\\Workspace\\View\\PRJ-REAL-001\\REAL-PRT-001.SLDPRT', localState: 'NeedsUpdate', localStateLabel: '需要更新', localRevision: 'W1', latestRevision: 'A', message: '本地版本需要更新。', isReadOnly: true },
    ],
  } })), { projectId })
  await expect(page.getByLabel('项目设计树')).toContainText('REAL-PRT-001')
  await expect(page.getByLabel('工作区位置')).toContainText('可编辑')
  await expect(page.getByLabel('项目设计树')).toContainText('需要更新')
  await page.getByRole('button', { name: '打开文件夹', exact: true }).click()
  await expect.poll(() => page.evaluate(() => (window as unknown as { pdmHostMessages: Array<{ type?: string }> }).pdmHostMessages.some(message => message.type === 'workspace-open-folder'))).toBe(true)
  await expect(page.getByLabel('项目基本信息与全部项目号').getByLabel('BOM完整性')).toHaveCount(0)
  await expect(page.getByLabel('项目基本信息与全部项目号').getByLabel('当前发布包')).toHaveCount(0)
  const previewLayout = await page.evaluate(() => {
    const preview = document.querySelector<HTMLElement>('[aria-label="客户端内嵌eDrawings预览区"]')?.getBoundingClientRect()
    const controls = document.querySelector<HTMLElement>('[aria-label="图档查看与操作"]')?.getBoundingClientRect()
    const family = document.querySelector<HTMLElement>('.pdm-project-family')?.getBoundingClientRect()
    const sidebar = document.querySelector<HTMLElement>('.pdm-project-sidebar')?.getBoundingClientRect()
    return { previewTop: preview?.top ?? -1, controlsBottom: controls?.bottom ?? -1, familyBottom: family?.bottom ?? -1, sidebarWidth: sidebar?.width ?? -1, sidebarBottom: sidebar?.bottom ?? -1, viewportHeight: window.innerHeight, pageHeight: document.documentElement.scrollHeight }
  })
  expect(previewLayout.previewTop).toBeGreaterThanOrEqual(previewLayout.controlsBottom)
  expect(previewLayout.previewTop - previewLayout.controlsBottom).toBeLessThanOrEqual(1)
  expect(Math.abs(previewLayout.sidebarWidth - 200)).toBeLessThanOrEqual(2)
  expect(Math.abs(previewLayout.familyBottom - previewLayout.sidebarBottom)).toBeLessThanOrEqual(2)
  expect(previewLayout.sidebarBottom).toBeLessThanOrEqual(previewLayout.viewportHeight)
  expect(previewLayout.pageHeight).toBeLessThanOrEqual(previewLayout.viewportHeight)
  await expect(page.getByText('PRJ-2026-018')).toHaveCount(0)

  await page.getByRole('button', { name: '展开图纸审核栏' }).click()
  await page.getByRole('button', { name: '加载交互预览' }).click()
  await page.evaluate(() => window.dispatchEvent(new CustomEvent('pdm-preview-status', {
    detail: { state: 'ready', documentId: 'doc-root', fileName: 'REAL-ASM-001.SLDASM' },
  })))
  const markupToolbar = page.getByLabel('图纸审核面板').getByLabel('图形批注工具')
  await expect(markupToolbar.locator('button')).toHaveCount(4)
  expect(await markupToolbar.locator('button').evaluateAll(buttons => buttons.map(button => button.getAttribute('aria-label')))).toEqual([
    '引线批注',
    '云线批注',
    '框选批注',
    '手绘批注',
  ])
  await expect(page.getByRole('button', { name: '使用位置' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '作废图档' })).toHaveCount(0)
  await expect(page.getByLabel('图档属性')).toBeVisible()
  await expect(page.getByText('设计工作版 · 不供生产')).toHaveCount(0)
  await page.getByRole('button', { name: '保存批注' }).click()
  await expect.poll(() => page.evaluate(() => (window as unknown as { pdmHostMessages: Array<{ type?: string }> }).pdmHostMessages.some(message => message.type === 'preview-host-save-markup'))).toBe(true)
  await page.evaluate(() => window.dispatchEvent(new CustomEvent('pdm-preview-markup-status', { detail: { state: 'saved', message: '批注已保存。' } })))

  await page.evaluate(() => window.dispatchEvent(new CustomEvent('pdm-solidworks-capability', { detail: { available: true } })))
  const previewCommands = page.locator('.pdm-preview-command')
  await expect(previewCommands).toHaveCount(3)
  expect(await previewCommands.evaluateAll(buttons => buttons.map(button => Math.round(button.getBoundingClientRect().width)))).toEqual([80, 80, 80])
  await page.evaluate(() => window.dispatchEvent(new CustomEvent('pdm-preview-markup-status', { detail: { state: 'dirty', message: '批注尚未保存。' } })))
  await expect(page.getByRole('button', { name: '保存批注' })).toHaveClass(/is-markup-dirty/)
  const solidWorksButton = page.getByRole('button', { name: '打开最新' })
  await expect(solidWorksButton).toBeEnabled()
  await page.screenshot({ path: testInfo.outputPath('controlled-open-actions.png'), fullPage: false })
  await solidWorksButton.click()
  await expect.poll(() => page.evaluate(() => (window as unknown as { pdmHostMessages: Array<{ type?: string; payload?: { mode?: string } }> }).pdmHostMessages?.filter(message => message.type === 'open-document').at(-1))).toMatchObject({ type: 'open-document', payload: { mode: 'LatestReadOnly' } })

  await page.getByRole('treeitem').first().click({ button: 'right' })
  await expect(page.getByRole('menuitem', { name: '获取最新版本并编辑' })).toHaveCount(0)
  const releasedButton = page.getByRole('menuitem', { name: '只读打开最近正式发布版' })
  await expect(releasedButton).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('controlled-open-context-menu.png'), fullPage: false })
  await releasedButton.click()
  await expect.poll(() => page.evaluate(() => (window as unknown as { pdmHostMessages: Array<{ type?: string; payload?: { mode?: string } }> }).pdmHostMessages?.filter(message => message.type === 'open-document').at(-1))).toMatchObject({ type: 'open-document', payload: { mode: 'LatestReleased' } })

  await page.getByRole('tab', { name: /^2D/ }).click()
  await expect(page.getByLabel('项目设计树')).toContainText('真实总装工程图')
  await page.locator('.pdm-drawing-list .pdm-tree-row').first().click()
  await expect(page.getByLabel('图档预览')).toContainText('REAL-ASM-001.SLDDRW')
  await expect(page.getByText('设计工作版 · 不供生产')).toBeVisible()

  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await expect(page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByRole('button', { name: '编辑物料编码' })).toHaveText('REAL-STD-001')
  await page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByLabel('选择物料').check()
  await expect(page.getByText(/已选择 1 项/)).toBeVisible()
  await page.getByRole('button', { name: '编辑', exact: true }).click()
  const batchDialog = page.getByRole('dialog', { name: '批量编辑BOM属性' })
  await expect(batchDialog).toBeVisible()
  await expect(batchDialog.getByText('1 条物料 · 0 个属性')).toBeVisible()
  await batchDialog.getByLabel('修改品牌').check()
  await batchDialog.getByPlaceholder('勾选后留空即清空').nth(2).fill('UPTON')
  await batchDialog.getByLabel('修改易损件').check()
  await batchDialog.getByLabel('易损件批量值').selectOption({ label: '否' })
  await expect(batchDialog.getByText('1 条物料 · 2 个属性')).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-bom-batch-wearpart-20260915.png'), fullPage: false })
  await batchDialog.getByRole('button', { name: '取消' }).click()
  await expect(batchDialog).toHaveCount(0)
})

test('BOM field warnings shade only the displayed content across all three categories', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/bom-entry-options/**', route => route.fulfill({ json: [] }))
  await page.route('**/api/auth/heartbeat', route => route.fulfill({ json: {} }))
  const categories = [
    { kind: 'Standard', tab: '标准件' }, { kind: 'NonStandard', tab: '非标件' }, { kind: 'Electrical', tab: '电气件' },
  ]
  const base = { sequence: 1, quantity: 2, unit: '001', revision: 'W1', source: 'Manual', isComplete: true }
  await page.route(/\/boms\/(Standard|NonStandard|Electrical)(?:\?.*)?$/, route => {
    const kind = new URL(route.request().url()).pathname.split('/').at(-1)
    if (kind === 'NonStandard') return route.fulfill({ json: [{ ...base, id: 'missing-material', kind, drawingNumber: '', name: '非标件样例', material: '' }] })
    return route.fulfill({ json: [
      { ...base, id: `${kind}-missing`, kind, drawingNumber: '', name: '待申请料号样例', specification: 'S1', brand: '品牌A',
        reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码。' },
      { ...base, id: `${kind}-mismatch`, kind, sequence: 2, drawingNumber: `${kind}-1`, name: '主档不一致样例', specification: 'BOM-MODEL', brand: 'BOM品牌' },
    ] })
  })
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: ['Standard', 'Electrical'].flatMap(kind => [
    { bomItemId: `${kind}-missing`, status: 'NoMatch', candidates: [], issues: [] },
    { bomItemId: `${kind}-mismatch`, status: 'ValidationFailed', candidates: [], issues: ['型号、品牌与料品主档不一致'],
      material: { id: `${kind}-master`, materialCode: `${kind}-1`, specification: 'MASTER-MODEL', brand: '主档品牌' } },
  ]) }))
  await page.setViewportSize({ width: 1707, height: 974 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()

  async function expectCompactBackground(cell: ReturnType<typeof page.locator>, tone: string, text: string) {
    await expect(cell).toHaveAttribute('data-field-issue', tone)
    const label = cell.getByRole('button', { name: text, exact: true })
    await expect(label).toBeVisible()
    const background = await label.evaluate(element => {
      const parent = element.closest('td')!
      const color = getComputedStyle(element).backgroundColor
      return {
        color,
        textOnly: element.getBoundingClientRect().width < parent.getBoundingClientRect().width,
        cellColor: getComputedStyle(parent).backgroundColor,
      }
    })
    expect(background.textOnly).toBe(true)
    expect(background.color).not.toBe('rgba(0, 0, 0, 0)')
    expect(background.color).not.toBe(background.cellColor)
    return background.color
  }
  for (const { kind, tab } of categories) {
    await page.getByRole('tab', { name: new RegExp(`^${tab}`) }).click()
    const table = page.locator('.pdm-bom-table.is-category-bom-table:visible')
    await expect(table.locator('.is-quick-entry td[data-field-issue]')).toHaveCount(0)
    if (kind === 'NonStandard') {
      const blank = table.getByRole('row').filter({ hasText: '非标件样例' })
      await expect(blank.locator('td[data-bom-field="drawingNumber"]')).not.toHaveAttribute('data-field-issue', /.+/)
      await expectCompactBackground(table.locator('td[data-bom-field="material"]').filter({ has: page.getByRole('button', { name: '编辑材质', exact: true }) }), 'missing', '编辑材质')
    } else {
      const missing = table.locator('tr').filter({ hasText: '待申请料号样例' })
      const mismatch = table.locator('tr').filter({ hasText: '主档不一致样例' })
      const blankCode = missing.locator('td[data-bom-field="drawingNumber"]')
      await expect(blankCode.getByRole('button', { name: '申请料号', exact: true })).toBeVisible()
      await expect(blankCode).not.toHaveAttribute('data-field-issue', /.+/)
      await expect(missing.getByRole('button', { name: '查看问题详情：待补料号' })).toBeVisible()
      const model = mismatch.locator('td[data-bom-field="specification"]')
      await expectCompactBackground(model, 'mismatch', '编辑型号')
      await expectCompactBackground(mismatch.locator('td[data-bom-field="brand"]'), 'mismatch', '编辑品牌')
      await model.getByRole('button', { name: '编辑型号', exact: true }).hover()
      await expect(page.getByRole('tooltip').filter({ hasText: '型号与料品主档不一致' })).toContainText('MASTER-MODEL')
    }
    await table.screenshot({ path: testInfo.outputPath(`${kind}-field-text.png`) })
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('BOM issue details confirm master model and brand and clear resolved warnings', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route(/\/boms\/Standard(?:\?.*)?$/, route => route.fulfill({ json: [{ id: 'bom-brand-empty', kind: 'Standard', sequence: 1,
    drawingNumber: '01020009750', name: '接头', specification: 'CEF-1.0-20211028123', brand: '', sourceDocumentId: 'doc-part', source: 'Auto', quantity: 2, unit: '001', revision: 'W1', isComplete: true,
    reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：型号、品牌。' }] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [{ bomItemId: 'bom-brand-empty', status: 'ValidationFailed', candidates: [], application: null,
    issues: ['图档品牌缺失'], material: { id: 'material-brand', materialCode: '01020009750', name: '接头', specification: 'CEF-1.0', brand: '西霸士', approvalStatus: 'Approved', isArchived: false } }] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const materialRow = page.locator('.pdm-bom-table tbody tr:not(.is-quick-entry)').filter({ hasText: '01020009750' }).first()
  const model = materialRow.locator('td[data-bom-field="specification"]')
  const brand = materialRow.locator('td[data-bom-field="brand"]')
  await expect(model).toHaveAttribute('data-field-issue', 'mismatch')
  await expect(brand).toHaveAttribute('data-field-issue', 'missing')
  const background = (field: typeof brand) => field.evaluate(el => getComputedStyle(el).backgroundColor)
  const modelText = model.getByRole('button', { name: '编辑型号', exact: true })
  const brandText = brand.getByRole('button', { name: '编辑品牌', exact: true })
  const modelColor = await background(modelText)
  const brandColor = await background(brandText)
  expect(modelColor).not.toBe(brandColor)
  expect(await background(model)).not.toBe(modelColor)
  expect(await background(brand)).not.toBe(brandColor)
  await expect(page.locator('.pdm-bom-table [data-field-issue]').getByText('!', { exact: true })).toHaveCount(0)
  const tooltip = page.getByRole('tooltip').filter({ hasText: '型号与料品主档不一致' })
  await model.getByRole('button', { name: '编辑型号' }).hover()
  await expect(tooltip).toContainText('BOM型号：CEF-1.0-20211028123')
  await expect(tooltip).toContainText('料品主档型号：CEF-1.0')
  await page.screenshot({ path: testInfo.outputPath('BOM字段悬停.png') })
  await brand.hover()
  await expect(page.getByRole('tooltip').filter({ hasText: '请填写品牌。' })).toBeVisible()
  await expect(tooltip).toHaveCount(0)
  const dialog = page.getByRole('dialog', { name: '问题详情' })
  await page.getByRole('button', { name: '查看问题详情：型号、品牌不一致', exact: true }).click()
  await expect(dialog).toContainText('西霸士')
  await expect(dialog.getByRole('button', { name: '确认填入品牌' })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-confirm-master-brand.png') })
  await dialog.getByRole('button', { name: '确认填入型号' }).click()
  await expect(dialog.getByRole('button', { name: '确认填入型号' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '查看问题详情：品牌不一致', exact: true })).toBeVisible()
  await dialog.getByRole('button', { name: '确认填入品牌' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(page.getByRole('button', { name: '查看问题详情：品牌不一致', exact: true })).toHaveCount(0)
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await expect(row.getByRole('button', { name: '编辑品牌', exact: true })).toHaveText('西霸士')
  await expect(row.getByRole('button', { name: '编辑型号', exact: true })).toHaveText('CEF-1.0')
  await expect(row.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('01020009750')
  await expect(model).not.toHaveAttribute('data-field-issue', /.+/)
  await expect(brand).not.toHaveAttribute('data-field-issue', /.+/)
  expectNoRuntimeErrors(errors)
})

test('category BOMs keep the blank entry row neutral and validate the new detail row', async ({ page }, testInfo) => {
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  const quickEntry = page.locator('.pdm-bom-table tr.is-quick-entry')
  for (const category of ['标准件', '电气件', '非标件']) {
    await page.getByRole('tab', { name: category }).click()
    await expect(quickEntry).toContainText('待录入')
    await expect(quickEntry.locator('[data-field-issue]')).toHaveCount(0)
    await quickEntry.getByRole('textbox', { name: '物料名称', exact: true }).hover()
    await expect(page.locator('.pdm-bom-field-tooltip:visible')).toHaveCount(0)
  }
  await quickEntry.getByRole('textbox', { name: '物料名称', exact: true }).fill('测试零件')
  const material = page.locator('.pdm-bom-table tr:not(.is-quick-entry) [data-bom-field="material"]').filter({ has: page.getByRole('textbox', { name: '材质', exact: true }) })
  await expect(material).toHaveAttribute('data-field-issue', 'missing')
  await expect(quickEntry.locator('[data-field-issue]')).toHaveCount(0)
  await material.getByRole('textbox').hover()
  const materialTip = page.getByRole('tooltip').filter({ hasText: '请填写材质。' })
  await expect(materialTip).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('非标件材质提示.png') })
  await material.getByRole('textbox').fill('6061')
  await expect(material.getByRole('textbox')).toHaveValue('6061')
  await expect(material).not.toHaveAttribute('data-field-issue', /.+/)
  await expect(materialTip).toHaveCount(0)
})

test('BOM field indicators on a 185-row standard list', async ({ page }) => {
  const data = Array.from({ length: 185 }, (_, i) => ({ id: `field-${i}`, kind: 'Standard', sequence: i+1,
    drawingNumber: i === 0 ? '' : `F-${i}`, name: `校验样件${i}`, specification: 'M10', brand: i%3 ? '品牌A' : '',
    quantity: 1, unit: '001', revision: 'W1', source: 'Manual', isComplete: true }))
  await page.route(/\/boms\/Standard(?:\?.*)?$/, route => route.fulfill({ json: data }))
  let checks = 0
  await page.route('**/api/material-code/resolve', route => {
    checks++
    return route.fulfill({ json: data.map((r, i) => ({ bomItemId: r.id, status: i === 0 ? 'NoMatch' : i === 1 ? 'CodeNotFound' : 'Verified',
      issues: i === 1 ? ['料号不存在于料品主档'] : [], candidates: [] })) })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  const tab = page.getByRole('tab', { name: '标准件' })
  await expect(tab).toBeVisible()
  const start = await page.evaluate(() => performance.now())
  await tab.click()
  const row = (name: string) => page.locator('.pdm-bom-table tbody tr').filter({ has: page.getByText(name, { exact: true }) })
  await expect(row('校验样件1')).toBeVisible()
  const elapsed = await page.evaluate(start => new Promise<number>(resolve =>
    requestAnimationFrame(() => requestAnimationFrame(() => resolve(performance.now()-start)))), start)
  console.log(`BOM 185行 · 测试数据 ${Buffer.byteLength(JSON.stringify(data))} 字节 · 首屏 ${elapsed.toFixed(1)} ms · 核对请求 ${checks}`)
  const blank = row('校验样件0')
  await expect(blank.locator('[data-bom-field="drawingNumber"]')).not.toHaveAttribute('data-field-issue', /.+/)
  await expect(blank.locator('[data-bom-field="brand"]')).toHaveAttribute('data-field-issue','missing')
  await expect(blank.locator('[data-bom-field="specification"]')).not.toHaveAttribute('data-field-issue', /.+/)
  const invalid = row('校验样件1').locator('[data-bom-field="drawingNumber"]')
  await expect(invalid).toHaveAttribute('data-field-issue','mismatch')
  await invalid.hover()
  const unknownCode = page.getByRole('tooltip').filter({ hasText: '料号“F-1”不存在于料品主档' })
  await expect(unknownCode).toBeVisible()
  await row('校验样件1').locator('[data-bom-field="name"]').hover()
  await expect(unknownCode).toHaveCount(0)
  await row('校验样件1').getByRole('button', { name: '编辑物料名称', exact: true }).click()
  const editor = page.getByRole('textbox', { name: '内联编辑物料名称', exact: true })
  await expect(editor).toBeFocused()
  await page.keyboard.type('test')
  await page.keyboard.press('Escape')
  await expect(row('校验样件1')).toBeVisible()
  await page.getByLabel('BOM明细每页条数').selectOption('200')
  const table = page.locator('.pdm-bom-table')
  await expect(table.locator('.pdm-bom-deferred-row').first()).toBeAttached()
  const scroll = table.locator('..')
  await scroll.evaluate(el => { el.scrollTop = el.scrollHeight })
  const lastName = row('校验样件184').getByRole('button', { name: '编辑物料名称', exact: true })
  await lastName.click()
  await editor.fill('尚未提交')
  await scroll.evaluate(el => { el.scrollTop = 0 })
  await expect(editor).toBeFocused()
  await expect(editor).toHaveValue('尚未提交')
  await editor.press('Escape')
  await table.getByLabel('选择当前分类全部物料').check()
  await scroll.evaluate(el => { el.scrollTop = el.scrollHeight })
  await expect(lastName).toHaveText('校验样件184')
  await expect(row('校验样件184').getByLabel('选择物料', { exact: true })).toBeChecked()
  await page.evaluate(() => window.dispatchEvent(new Event('beforeprint')))
  await expect(table.locator('.pdm-bom-deferred-row')).toHaveCount(0)
  await expect(table.locator('tbody tr')).toHaveCount(186)
  await page.evaluate(() => window.dispatchEvent(new Event('afterprint')))
  expect(checks).toBeLessThan(5)
})

test('large BOM configuration pages retain expanded children, group selection and focused quantity', async ({page}) => {
  const items = Array.from({length: 200}, (_, i) => ({
    id: `cfg-${i}`, kind: 'Standard', sequence: i + 1, drawingNumber: `F-${i}`, name: `配套样件${i}`,
    quantity: 1, unit: '001', revision: 'W1', source: i % 2 ? 'MaterialRelation' : 'Manual',
    relationMainBomItemId: i % 2 ? `cfg-${i - 1}` : undefined, isComplete: true,
  }))
  await page.route(/\/boms\/Standard(?:\?.*)?$/, route => route.fulfill({json: items}))
  await page.route('**/api/material-code/resolve', route => route.fulfill({json: []}))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', {name: '账号'}).fill('engineer')
  await login.getByRole('textbox', {name: '密码'}).fill('correct-password')
  await login.getByRole('button', {name: '登录', exact: true}).click()
  await enterProject(page)
  await page.getByRole('button', {name: 'BOM', exact: true}).click()
  await page.getByRole('tab', {name: '标准件'}).click()
  const pane = page.locator('.pdm-bom-manager-panel')
  await pane.getByLabel('BOM明细每页条数').selectOption('200')
  const groups = pane.locator('tr.pdm-bom-kit-group')
  await expect(groups).toHaveCount(100)
  const first = groups.first(), last = groups.last()
  await first.getByRole('button', {name: '展开配套 F-0', exact: true}).click()
  await expect(pane.getByText('配套样件1', {exact: true})).toBeVisible()
  await first.getByRole('button', {name: '折叠配套 F-0', exact: true}).click()
  await first.getByRole('checkbox').check()
  await last.evaluate(row => row.scrollIntoView({block: 'center'}))
  await last.getByRole('button', {name: /修改配置数量/}).click()
  const quantity = last.getByRole('spinbutton', {name: '配置汇总数量'})
  await quantity.fill('2')
  await first.evaluate(row => row.scrollIntoView({block: 'center'}))
  await expect(quantity).toBeFocused()
  await expect(quantity).toHaveValue('2')
  await quantity.press('Escape')
  await first.evaluate(row => row.scrollIntoView({block: 'center'}))
  await expect(first.getByRole('checkbox')).toBeChecked()
})

test('three BOMs process summary groups and load instance structure only in source data', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  let sourceReads = 0
  let saveBody: { items: unknown[]; summaryRows: Array<{ itemIds: string[]; fields: string[] }>; summaryOrder: string[] } | undefined
  let summaries = Array.from({ length: 31 }, (_, index) => ({ id: `summary-${index}`, kind: 'Standard', sequence: index + 1, drawingNumber: `CODE-${index}`, name: `物料${index}`, quantity: 100,
    unit: '001', specification: 'MODEL', brand: 'BRAND', revision: 'W1', isComplete: true, source: 'Auto', sourceDocumentId: 'doc-part',
    summaryItemIds: Array.from({ length: 100 }, (_, member) => member === 0 ? `summary-${index}` : `instance-${index}-${member}`), summaryFingerprint: `fingerprint-${index}` }))
  const deleted = { ...summaries[0], id: 'deleted-summary', drawingNumber: 'DELETED', isManuallyExcluded: true, summaryItemIds: ['deleted-summary', 'deleted-instance'] }
  await page.route('**/boms/Standard?*', async route => {
    if (route.request().method() === 'PUT') {
      saveBody = route.request().postDataJSON()
      summaries = summaries.map((item, index) => index === 0 ? { ...item, quantity: 120, remark: '按种类处理' } : item)
      await route.fulfill({ json: { items: [...summaries, deleted], draft: null } })
    } else await route.fulfill({ json: [...summaries, deleted] })
  })
  await page.route('**/bom-source-data', async route => {
    sourceReads++
    await route.fulfill({ json: [0, 1].map(index => ({ id: `source-${index}`, kind: 'Standard', sequence: index + 1,
      drawingNumber: 'SOURCE', name: '结构物料', quantity: 1, unit: '001', revision: 'W1', isComplete: true,
      source: 'Auto', sourceDocumentId: 'doc-part', sourceInstancePath: `ROOT/PART-${index}` })) })
  })
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件 31', exact: true }).click()
  await expect(page.getByRole('button', { name: '按结构', exact: true })).toHaveCount(0)
  await expect(page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)')).toHaveCount(31)
  expect(sourceReads).toBe(0)
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await row.getByRole('button', { name: '编辑备注信息', exact: true }).click()
  await row.getByLabel('内联编辑备注信息').fill('按种类处理')
  await row.getByLabel('内联编辑备注信息').press('Enter')
  await row.getByRole('button', { name: '编辑数量', exact: true }).click()
  await row.getByLabel('内联编辑数量').fill('120')
  await row.getByLabel('内联编辑数量').press('Enter')
  await expect(page.getByRole('dialog', { name: '选择汇总数量修改位置' })).toHaveCount(0)
  await page.getByRole('button', { name: /保存BOM/ }).click()
  await expect.poll(() => saveBody?.summaryRows.length).toBe(1)
  expect(saveBody!.items).toHaveLength(0)
  expect(saveBody!.summaryRows[0].itemIds).toHaveLength(100)
  expect(saveBody!.summaryRows[0].fields.sort()).toEqual(['quantity', 'remark'])
  expect(saveBody!.summaryOrder).toHaveLength(31)
  await page.locator('.pdm-bom-operation-menu').getByText('更多操作', { exact: true }).click()
  await page.getByRole('button', { name: '回收站 1', exact: true }).click()
  await expect(page.locator('.pdm-bom-recycle-dialog tbody tr')).toHaveCount(1)
  await page.getByRole('button', { name: '关闭BOM回收站', exact: true }).click()
  await page.screenshot({ path: testInfo.outputPath('bom-31-summary-groups.png') })
  await page.getByRole('tab', { name: /^源数据/ }).click()
  await expect.poll(() => sourceReads).toBe(1)
  await expect(page.locator('.pdm-bom-table')).toContainText('结构物料')
  await expect(page.locator('.pdm-bom-table tbody tr')).toHaveCount(1)
  await expect(page.getByTitle('当前汇总数量：2；输入新的汇总总数量')).toHaveText('2')
  await page.getByRole('tab', { name: '标准件 31', exact: true }).click()
  await expect(page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByRole('button', { name: '编辑数量', exact: true })).toHaveText('120')
  expectNoRuntimeErrors(errors)
})

test('BOM distinguishes absent material codes from property mismatches', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route(/\/boms\/Standard(?:\?.*)?$/, route => route.fulfill({ json: [
    { id: 'code-absent', kind: 'Standard', sequence: 1, drawingNumber: '01021000072', name: '接头', specification: 'MODEL', brand: 'KEYENCE', sourceDocumentId: 'doc-part', source: 'Auto', quantity: 2, unit: '001', revision: 'W1', isComplete: true,
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码、型号、品牌。' },
    { id: 'code-empty', kind: 'Standard', sequence: 2, drawingNumber: '', name: '未填写料号物料', specification: 'OTHER', brand: '', quantity: 1, unit: '001', revision: 'W1', isComplete: false,
      reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与最新图档源数据或料品主档不一致：物料编码、型号、品牌。' }
  ] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [{ bomItemId: 'code-absent', status: 'CodeNotFound', material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'] }] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const table = page.locator('.pdm-bom-table.is-category-bom-table:visible')
  await expect(table.getByRole('columnheader', { name: '状态', exact: true })).toHaveCount(1)
  await expect(table.getByRole('columnheader', { name: /^(信息|资料状态)$/ })).toHaveCount(0)
  await expect(page.locator('.pdm-bom-selection-toolbar').getByRole('button', { name: '发布记录', exact: true })).toHaveCount(0)
  const emptyRow = page.locator('.pdm-bom-table tbody tr').filter({ hasText: '未填写料号物料' })
  await expect(emptyRow).toBeVisible()
  const missingCode = emptyRow.getByRole('button', { name: '查看问题详情：待补料号' })
  await expect(missingCode).toBeVisible()
  await expect(emptyRow.locator('[data-bom-field="brand"]')).not.toHaveAttribute('data-field-issue', /.+/)
  await expect(table.getByRole('button', { name: /查看字段问题/ })).toHaveCount(0)
  const hoverSummary = await missingCode.locator('..').getAttribute('title')
  expect(hoverSummary).toBe('缺少物料编码')
  await missingCode.hover()
  await missingCode.click()
  const missingDialog = page.getByRole('dialog', { name: '问题详情' })
  await expect(missingDialog.locator('.pdm-bom-issue-summary').first()).toContainText(hoverSummary!)
  await expect(missingDialog).not.toContainText('缺少品牌')
  await missingDialog.getByRole('button', { name: '关闭问题详情' }).click()
  await expect(emptyRow.locator('[data-field-issue="mismatch"]')).toHaveCount(0)
  const unknownRow = page.locator('.pdm-bom-table tbody tr').filter({ hasText: '01021000072' })
  await expect(unknownRow.locator('[data-bom-field="specification"][data-field-issue="mismatch"], [data-bom-field="brand"][data-field-issue="mismatch"]')).toHaveCount(0)
  await page.getByRole('button', { name: '查看问题详情：料号不存在', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '问题详情' })
  await expect(dialog).toContainText('料号“01021000072”不存在于料品主档')
  await expect(dialog).toContainText('无法核对型号和品牌')
  await expect(dialog.locator('.pdm-bom-issue-comparison').filter({ hasText: '料品主档' })).toHaveCount(1)
  await expect(dialog.getByRole('button', { name: '确认填入品牌' })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('bom-code-not-found.png') })
  expectNoRuntimeErrors(errors)
})

test('BOM archived master permits confirmed model and brand fill', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route(/\/boms\/Standard(?:\?.*)?$/, route => route.fulfill({ json: [{ id: 'bom-brand-empty', kind: 'Standard', sequence: 1,
    drawingNumber: '01020009750', name: '接头', specification: 'CEF-1.0-20211028123', brand: '', sourceDocumentId: 'doc-part', source: 'Auto', quantity: 2, unit: '001', revision: 'W1', isComplete: true,
    reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码、型号、品牌。' }] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [{ bomItemId: 'bom-brand-empty', status: 'ValidationFailed', candidates: [], application: null,
    issues: ['料品主档已归档', '图档品牌缺失'], material: { id: 'material-brand', materialCode: '01020009750', name: '接头', specification: 'CEF-1.0', brand: '西霸士', approvalStatus: 'Approved', isArchived: true } }] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.getByRole('button', { name: '查看问题详情：物料编码等3项不一致', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '问题详情' })
  await expect(dialog).toContainText('西霸士')
  await expect(dialog.getByRole('button', { name: '确认填入品牌' })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-confirm-master-brand.png') })
  await dialog.getByRole('button', { name: '确认填入型号' }).click()
  await expect(dialog.getByRole('button', { name: '确认填入型号' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '查看问题详情：物料编码、品牌不一致', exact: true })).toBeVisible()
  await dialog.getByRole('button', { name: '确认填入品牌' }).click()
  await expect(dialog).toBeVisible()
  await expect(dialog).toContainText('料品主档已归档')
  await expect(dialog).not.toContainText('图档品牌缺失')
  await expect(dialog).not.toContainText('型号与料品主档不一致')
  await expect(page.getByRole('button', { name: '查看问题详情：物料编码不一致', exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: '查看问题详情：品牌不一致', exact: true })).toHaveCount(0)
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await expect(row.getByRole('button', { name: '编辑品牌', exact: true })).toHaveText('西霸士')
  await expect(row.getByRole('button', { name: '编辑型号', exact: true })).toHaveText('CEF-1.0')
  await expect(row.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('01020009750')
  expectNoRuntimeErrors(errors)
})

test('BOM inline brand searches existing brands and accepts a suggestion', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/materials/brands?*', async route => {
    const query = new URL(route.request().url()).searchParams.get('query') || ''
    await route.fulfill({ json: ['SMC', '施耐德'].filter(brand => brand.toLowerCase().includes(query.toLowerCase())) })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const buttonSizes = await page.locator('.pdm-bom-manager-panel :is(.pdm-project-subtabs, .pdm-manager-actions, .pdm-bom-selection-toolbar, .pdm-bom-release-strip-actions) button').evaluateAll(buttons => buttons
    .filter(button => button.getClientRects().length > 0)
    .map(button => ({ label: button.textContent, isTab: button.getAttribute('role') === 'tab', width: button.getBoundingClientRect().width, height: button.getBoundingClientRect().height })))
  expect(buttonSizes.length).toBeGreaterThan(10)
  for (const button of buttonSizes) {
    if (button.isTab) expect(button.width, button.label || '').toBeCloseTo(120, 1)
    else { expect(button.width, button.label || '').toBeGreaterThanOrEqual(48); expect(button.width, button.label || '').toBeLessThanOrEqual(120) }
    expect(button.height, button.label || '').toBeCloseTo(28, 1)
  }
  await page.screenshot({ path: testInfo.outputPath('bom-buttons-60x28.png') })
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await row.getByRole('button', { name: '编辑品牌', exact: true }).click()
  const input = row.getByLabel('内联编辑品牌')
  await input.fill('sm')
  await expect(page.getByRole('option', { name: 'SMC', exact: true })).toBeVisible()
  await input.fill('施')
  const option = page.getByRole('option', { name: '施耐德', exact: true })
  await expect(option).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-brand-suggestions.png') })
  await option.click()
  await expect(input).toHaveCount(0)
  await expect(row.getByRole('button', { name: '编辑品牌', exact: true })).toHaveText('施耐德')
  await page.screenshot({ path: testInfo.outputPath('bom-brand-one-selection.png') })
  await page.locator('tr.is-quick-entry').getByLabel('物料名称', { exact: true }).fill('新增气缸')
  const draft = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  const draftBrand = draft.getByLabel('品牌', { exact: true })
  await draftBrand.fill('sm')
  await page.getByRole('option', { name: 'SMC', exact: true }).click()
  await expect(draftBrand).toHaveValue('SMC')
  await page.screenshot({ path: testInfo.outputPath('bom-new-row-brand-index.png') })
  expectNoRuntimeErrors(errors)
})

test('release overview displays failure details and published status', async ({ page }, testInfo) => {
  const releaseProject = { id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: 'admin',
    vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1, serialNumbers: ['70000001'],
    designers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [releaseProject] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: releaseProject }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.setViewportSize({ width: 994, height: 855 })
  const common = { workflowVersion: 1, approvalTasks: [], selectedBomItemIds: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [] }
  let conversionRunning = false
  let failedRetryRequests = 0
  await page.route('**/api/release-packages/failed-release/preview/retry', route => {
    expect(route.request().method()).toBe('POST')
    failedRetryRequests++
    return route.fulfill({ status: 202, json: { message: '已重新排队' } })
  })
  await page.route('**/api/release-packages/waiting-release/preview/retry', route => {
    setTimeout(() => { conversionRunning = true }, 1200)
    return route.fulfill({ status: 202, json: { message: '已重新排队' } })
  })
  await page.route(`**/api/projects/${projectId}/release-packages`, route => route.fulfill({ json: [
    { ...common, id: 'failed-release', number: 'RP-FAILED', scope: 'NonStandardWithDrawing', state: failedRetryRequests ? 'Publishing' : 'PublishFailed',
      previewState: 'Pending', canResumePreviewRetry: !failedRetryRequests,
      publishError: 'Deadlock found when trying to get lock; try restarting transaction' },
    { ...common, id: 'published-release', number: 'RP-SUCCESS', scope: 'NonStandardWithDrawing', state: 'Published', previewState: 'Running', publishedAt: '2026-10-08T09:34:23Z' },
    { ...common, id: 'waiting-release', number: 'RP-WAITING', scope: 'NonStandardWithDrawing', state: 'Publishing',
      previewState: conversionRunning ? 'Running' : 'Pending', previewError: conversionRunning ? null : 'COM error 80080005 (CO_E_SERVER_EXEC_FAILURE)', previewUpdatedAt: '2026-10-09T00:15:41Z' },
  ] }))
  await page.route(`**/api/projects/${projectId}/release-preview-items*`, route => route.fulfill({ json: [{
    releasePackageId: 'published-release', releasePackageNumber: 'RP-SUCCESS', documentId: 'preview-doc',
    drawingNumber: 'D-001', fileName: 'D-001.SLDPRT', kind: 'Part', format: 'Step', succeeded: false,
    fileLength: 0, error: '正在转换…',
  }, {
    releasePackageId: 'published-release', releasePackageNumber: 'RP-SUCCESS', documentId: 'preview-ready',
    drawingNumber: 'D-002', fileName: 'D-002.SLDPRT', kind: 'Part', format: 'Step', succeeded: true,
    fileLength: 1024, error: null,
  }] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '发布', exact: true }).click()
  const overview = page.getByRole('region', { name: '发布总览' })
  await expect(overview.locator('.pdm-release-failure-reason')).toHaveText('失败原因：数据库事务发生死锁，本次发布被中止。请稍后重试；如反复出现，请联系管理员排查。')
  await expect(overview.locator('.pdm-release-published-state')).toHaveText('已发布')
  await expect(overview.locator('.pdm-release-published-state')).toBeVisible()
  await expect(overview.locator('.pdm-release-preview-table').getByText('转换中', { exact: true })).toBeVisible()
  await expect(overview.locator('.pdm-release-preview-progress')).toContainText('1 / 2（50%）')
  await expect(overview.locator('.pdm-release-preview-progress').locator('..')).toHaveAttribute('title', '成功 1、转换中 1、排队中 0、失败 0')
  await expect(overview.locator('.pdm-release-preview-table').getByRole('button', { name: '重试', exact: true })).toHaveCount(0)
  await expect(overview.locator('.pdm-release-publishing-reason')).toContainText('当前环节：等待图纸转换')
  await expect(overview.locator('.pdm-release-publishing-reason')).toContainText('转图服务器无法启动 SolidWorks（错误码 80080005）')
  await expect(overview.getByRole('progressbar', { name: 'RP-SUCCESS 转出进度' })).toHaveAttribute('value', '1')
  await expect(overview.getByRole('combobox', { name: '按最新BOM筛选' })).toHaveCount(0)
  const conversionHeader = overview.getByRole('region', { name: '图纸转出' }).locator('header')
  const electricalHeader = overview.locator('.pdm-release-stream-card > header').filter({ hasText: '电气件BOM' })
  for (const width of [1703, 1200, 994]) {
    await page.setViewportSize({ width, height: 963 })
    const electrical = (await electricalHeader.boundingBox())!
    const conversion = (await conversionHeader.boundingBox())!
    const actions = (await conversionHeader.locator('.pdm-release-preview-actions').boundingBox())!
    expect(conversion.height).toBe(electrical.height)
    if (width > 1000) expect(conversion.y).toBe(electrical.y)
    expect(actions.x + actions.width).toBeLessThanOrEqual(conversion.x + conversion.width)
  }
  await page.setViewportSize({ width: 994, height: 855 })
  await expect(overview.locator('.pdm-release-publishing-reason')).toBeVisible()
  const waitingRow = overview.locator('.pdm-release-overview-active > div').filter({ hasText: 'RP-WAITING' })
  await expect(waitingRow.getByRole('button', { name: '重试转图', exact: true })).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('release-status-overview.png'), fullPage: false })
  await waitingRow.getByRole('button', { name: '重试转图', exact: true }).click()
  await expect(overview.locator('.pdm-release-retry-feedback')).toContainText('已请求重试')
  await expect(overview.locator('.pdm-release-publishing-reason')).toContainText('正在生成正式图纸及发布资料', { timeout: 15000 })
  await overview.getByRole('button', { name: /RP-FAILED/ }).click()
  await expect(page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')).toBeVisible()
  const failedDrawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await expect(failedDrawer).toContainText('数据库事务发生死锁，本次发布被中止')
  await expect(failedDrawer.locator('.pdm-release-preview-state')).toContainText('发布已中断，可重试转图并继续发布')
  await expect(failedDrawer.getByRole('button', { name: '提交审批', exact: true })).toHaveCount(0)
  await failedDrawer.getByRole('button', { name: '重试转图', exact: true }).click()
  await expect.poll(() => failedRetryRequests).toBe(1)
  expectNoRuntimeErrors(errors)
})

test('PDF title block fields are independent and persist in administrator settings', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/system-settings/preview-servers', route => route.fulfill({ json: [] }))
  await page.route('**/api/standard-structures/storage', route => route.fulfill({ json: { storageRoot: 'D:/Standard', rowVersion: 1 } }))
  await page.route('**/api/browser-archives/capabilities', route => route.fulfill({ json: { enabled: false, canConfigure: false } }))
  await page.route('**/@vite/client', route => route.request().frame().parentFrame()
    ? route.fulfill({ contentType: 'application/javascript', headers: { 'Access-Control-Allow-Origin': '*' }, body: '' }) : route.fallback())
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    const loginGpuFallback = message.text().includes('WebGPU') && (message.location().url.includes('melon-jelly-') || message.text().includes('普通 HTTP'))
    if (message.type() === 'error' && !loginGpuFallback) errors.push(message.text())
  })
  let settings: Record<string, unknown> = { vaultRoot: 'D:/PDM/Vault', releaseRoot: 'D:/PDM/Release',
    checkoutHeartbeatSeconds: 180, checkoutLeaseMinutes: 15, checkoutOfflineGraceMinutes: 60,
    checkoutReminderHours: 4, checkoutStrongReminderHours: 8, checkoutOverdueHours: 24, checkoutForceReleaseHours: 48 }
  await page.route('**/api/system-settings', async route => {
    if (route.request().method() === 'PUT') settings = route.request().postDataJSON()
    await route.fulfill({ json: settings })
  })
  await page.setViewportSize({ width: 1680, height: 1050 })
  await page.goto(process.env.PDM_QA_LAN_URL || '/', { waitUntil: 'domcontentloaded' })
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '编号与存储', exact: true }).click()
  await page.getByRole('tab', { name: 'PDF属性填写', exact: true }).click()
  const panel = page.locator('.pdf-title-block-settings')
  await expect(panel.getByRole('heading', { name: 'PDF 属性自动填写' })).toBeInViewport({ ratio: 1 })
  await expect(panel.getByRole('button', { name: '保存 PDF 填写设置' })).toBeInViewport({ ratio: 1 })
  for (const checkbox of await panel.getByRole('checkbox').all()) await expect(checkbox).toBeInViewport({ ratio: 1 })
  await expect(panel.getByRole('checkbox')).toHaveCount(19)
  await expect(panel.locator('input:checked')).toHaveCount(0)
  for (const name of ['易损件', '物料编码', '重量', '存档日期', '本次下发数量']) await panel.getByLabel(`自动填写${name}`, { exact: true }).check()
  await panel.getByRole('button', { name: '保存 PDF 填写设置' }).click()
  await expect.poll(() => settings.pdfTitleBlockFill).toEqual({
    enabledFields: ['wearPart', 'materialCode', 'weight', 'designedOn', 'quantity'],
    drawingLabels: {},
  })
  await expect(panel.getByLabel('自动填写设计人员', { exact: true })).not.toBeChecked()
  await page.getByRole('tab', { name: '图纸转换', exact: true }).click()
  await expect(panel).not.toBeVisible()
  await page.getByRole('tab', { name: 'PDF属性填写', exact: true }).click()
  await expect(panel.getByLabel('自动填写重量', { exact: true })).toBeChecked()
  await expect(panel.getByRole('heading', { name: 'PDF 属性自动填写' })).toBeVisible()
  expect(await panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true)
  const evidence = process.env.PDM_QA_SCREENSHOT
  if (evidence) await page.screenshot({ path: evidence, fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(new URL(page.url()).protocol).toBe('http:')
  expectNoRuntimeErrors(errors)
})

test('conversion settings display and manage individual servers', async ({ page }) => {
  test.setTimeout(90_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/standard-structures/storage', route => route.fulfill({ json: { storageRoot: 'D:/Standard', rowVersion: 1 } }))
  await page.route('**/api/browser-archives/capabilities', route => route.fulfill({ json: { enabled: false, canConfigure: false } }))
  await page.route('**/@vite/client', route => route.request().frame().parentFrame()
    ? route.fulfill({ contentType: 'application/javascript', headers: { 'Access-Control-Allow-Origin': '*' }, body: '' }) : route.fallback())
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    const loginGpuFallback = message.text().includes('WebGPU') && (message.location().url.includes('melon-jelly-') || message.text().includes('普通 HTTP'))
    if (message.type() === 'error' && !loginGpuFallback) errors.push(message.text())
  })
  type PreviewServer = import('../../src/types').PreviewServer
  type PreviewServerInput = import('../../src/types').PreviewServerInput
  let servers: PreviewServer[] = [
    { name: '一号转图机', agentUrl: 'http://one:5199', hasToken: false, timeoutMinutes: 30, disabled: false },
    { name: '二号转图机', agentUrl: 'http://two:5199', hasToken: true, timeoutMinutes: 45, disabled: true },
  ]
  const saves: Array<{ method: string; input: PreviewServerInput }> = []
  const removed: string[] = []
  const tested: string[] = []
  let statusReads = 0
  let firstConnected = true
  await page.route('**/api/system-settings/preview-servers**', route => {
    const url = new URL(route.request().url())
    const method = route.request().method()
    if (url.pathname.endsWith('/preview-servers/status')) {
      expect(method).toBe('GET')
      statusReads++
      return route.fulfill({ json: servers.map(server => {
        const isFirst = server.agentUrl === 'http://one:5199'
        const connected = isFirst ? firstConnected : true
        return {
          agentUrl: server.agentUrl, connected, workerReady: isFirst && connected,
          checkedAt: '2026-11-21T03:00:00Z',
          message: connected ? (isFirst ? '连接正常' : '已连接，转换程序未就绪') : '无法连接',
        }
      }) })
    }
    if (url.pathname.endsWith('/preview-servers/test')) {
      expect(method).toBe('POST')
      const { agentUrl } = route.request().postDataJSON() as { agentUrl: string }
      tested.push(agentUrl)
      return route.fulfill({ json: agentUrl === 'http://one:5199'
        ? { ok: true, message: '一号转图机连接正常' }
        : { ok: false, message: '无法连接服务器，请检查代理状态。' } })
    }
    if (method === 'GET') return route.fulfill({ json: servers })
    if (method === 'DELETE') {
      const agentUrl = url.searchParams.get('agentUrl')!
      removed.push(agentUrl)
      servers = servers.filter(server => server.agentUrl !== agentUrl)
      return route.fulfill({ status: 204 })
    }
    const input = route.request().postDataJSON() as PreviewServerInput
    expect(method).toBe(input.originalUrl ? 'PUT' : 'POST')
    saves.push({ method, input })
    const { originalUrl, agentToken, ...fields } = input
    const previous = servers.find(server => server.agentUrl === originalUrl)
    const saved = { ...fields, hasToken: agentToken === undefined ? previous?.hasToken ?? false : Boolean(agentToken) }
    servers = originalUrl ? servers.map(server => server.agentUrl === originalUrl ? saved : server) : [...servers, saved]
    return route.fulfill({ json: saved })
  })

  await page.setViewportSize({ width: 1280, height: 900 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  expect(new URL(page.url()).protocol).toBe('http:')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '编号与存储', exact: true }).click()
  await page.clock.install()
  const conversionTab = page.getByRole('tab', { name: '图纸转换', exact: true })
  await conversionTab.click()
  const table = page.getByRole('table', { name: '转图服务器列表', exact: true })
  const first = table.getByRole('row', { name: /一号转图机/ })
  const second = table.getByRole('row', { name: /二号转图机/ })
  const third = table.getByRole('row', { name: /三号转图机/ })
  await expect(table.getByRole('columnheader')).toHaveText(['服务器名称', '地址', '访问令牌', '超时（分钟）', '启用状态', '连接状态', '操作'])
  await expect(first.getByRole('cell').nth(4)).toHaveText('已启用')
  await expect(second.getByRole('cell').nth(4)).toHaveText('已停用')
  await expect(first.getByRole('cell').nth(3)).toHaveText('30')
  await expect(second.getByRole('cell').nth(3)).toHaveText('45')
  await expect(first.getByRole('cell').nth(5)).toHaveText('在线')
  await expect(second.getByRole('cell').nth(5)).toHaveText('未就绪')
  await page.screenshot({ path: join(tmpdir(), 'pdm-conversion-status-1280.png'), fullPage: false, animations: 'disabled' })

  firstConnected = false
  await page.clock.fastForward(5_100)
  await expect(first.getByRole('cell').nth(5)).toHaveText('离线')
  await expect(first.getByRole('cell').nth(4)).toHaveText('已启用')
  await expect(second.getByRole('cell').nth(4)).toHaveText('已停用')
  await page.getByRole('tab', { name: '存档位置', exact: true }).click()
  await expect(table).toBeHidden()
  const pausedReads = statusReads
  await page.clock.fastForward(10_100)
  expect(statusReads).toBe(pausedReads)
  firstConnected = true
  await conversionTab.click()
  await expect(first.getByRole('cell').nth(5)).toHaveText('在线')
  expect(statusReads).toBeGreaterThan(pausedReads)

  await first.getByRole('button', { name: '测试连接', exact: true }).click()
  await expect(first.getByRole('status')).toHaveText('一号转图机连接正常')
  await expect(second.getByRole('status')).toHaveCount(0)
  await second.getByRole('button', { name: '测试连接', exact: true }).click()
  await expect(second.getByRole('status')).toHaveText('无法连接服务器，请检查代理状态。')
  expect(tested).toEqual(['http://one:5199', 'http://two:5199'])

  const editDialog = page.getByRole('dialog', { name: '编辑转图服务器', exact: true })
  await second.getByRole('button', { name: '编辑', exact: true }).click()
  await expect(editDialog.getByLabel('服务器名称', { exact: true })).toHaveValue('二号转图机')
  await expect(editDialog.getByLabel('服务器地址', { exact: true })).toHaveValue('http://two:5199')
  await expect(editDialog.getByLabel('访问令牌', { exact: true })).toHaveValue('')
  await expect(editDialog.getByLabel('访问令牌', { exact: true })).toHaveAttribute('placeholder', '已设置，留空保留原令牌')
  await expect(editDialog.getByLabel('转换超时（分钟）', { exact: true })).toHaveValue('45')
  await expect(editDialog.getByLabel('参与转图', { exact: true })).not.toBeChecked()
  await editDialog.getByLabel('服务器地址', { exact: true }).fill('https://two-new:5199/')
  await editDialog.getByLabel('转换超时（分钟）', { exact: true }).fill('60')
  await editDialog.getByLabel('参与转图', { exact: true }).check()
  await editDialog.getByRole('button', { name: '保存服务器', exact: true }).click()
  await expect(editDialog).toBeHidden()
  expect(saves[0]).toEqual({ method: 'PUT', input: {
    name: '二号转图机', originalUrl: 'http://two:5199', agentUrl: 'https://two-new:5199', timeoutMinutes: 60, disabled: false,
  } })
  await expect(second.getByRole('cell').nth(1)).toHaveText('https://two-new:5199')
  await expect(second.getByRole('cell').nth(2)).toHaveText('已设置')
  await expect(second.getByRole('cell').nth(3)).toHaveText('60')
  await expect(first.getByRole('cell').nth(1)).toHaveText('http://one:5199')
  await expect(first.getByRole('cell').nth(3)).toHaveText('30')
  await page.screenshot({ path: join(tmpdir(), 'pdm-conversion-servers-1280.png'), fullPage: false, animations: 'disabled' })

  await second.getByRole('button', { name: '编辑', exact: true }).click()
  await editDialog.getByLabel('清除原令牌', { exact: true }).check()
  await expect(editDialog.getByLabel('访问令牌', { exact: true })).toBeDisabled()
  await editDialog.getByRole('button', { name: '保存服务器', exact: true }).click()
  await expect(editDialog).toBeHidden()
  expect(saves[1]?.input.agentToken).toBe('')
  await expect(second.getByRole('cell').nth(2)).toHaveText('未设置')

  await page.setViewportSize({ width: 814, height: 900 })
  const newDialog = page.getByRole('dialog', { name: '新增转图服务器', exact: true })
  await page.getByRole('button', { name: '新增服务器', exact: true }).click()
  await newDialog.getByRole('button', { name: '取消', exact: true }).click()
  await expect(newDialog).toBeHidden()
  expect(saves).toHaveLength(2)
  await page.getByRole('button', { name: '新增服务器', exact: true }).click()
  await newDialog.getByLabel('服务器名称', { exact: true }).fill('三号转图机')
  await newDialog.getByLabel('服务器地址', { exact: true }).fill('http://three:5199')
  await newDialog.getByLabel('转换超时（分钟）', { exact: true }).fill('55')
  await expect(newDialog.getByLabel('访问令牌', { exact: true })).toHaveAttribute('type', 'password')
  const bounds = await newDialog.boundingBox()
  expect(bounds).not.toBeNull()
  expect(bounds!.x).toBeGreaterThanOrEqual(0)
  expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(815)
  await page.screenshot({ path: join(tmpdir(), 'pdm-conversion-server-edit-814.png'), fullPage: false, animations: 'disabled' })
  await newDialog.getByLabel('访问令牌', { exact: true }).fill('fixture-token')
  await newDialog.getByRole('button', { name: '保存服务器', exact: true }).click()
  await expect(newDialog).toBeHidden()
  expect(saves[2]).toEqual({ method: 'POST', input: {
    name: '三号转图机', agentUrl: 'http://three:5199', agentToken: 'fixture-token', timeoutMinutes: 55, disabled: false,
  } })
  await expect(third.getByRole('cell').nth(2)).toHaveText('已设置')
  await expect(third.getByRole('cell').nth(5)).toHaveText('未就绪')
  await page.screenshot({ path: join(tmpdir(), 'pdm-conversion-status-814.png'), fullPage: false, animations: 'disabled' })
  await page.screenshot({ path: join(tmpdir(), 'pdm-conversion-servers-814.png'), fullPage: false, animations: 'disabled' })

  const deleteDialog = page.getByRole('dialog', { name: '删除转图服务器', exact: true })
  await third.getByRole('button', { name: '删除', exact: true }).click()
  await expect(deleteDialog).toContainText('三号转图机')
  await deleteDialog.getByRole('button', { name: '取消', exact: true }).click()
  await expect(deleteDialog).toBeHidden()
  expect(removed).toEqual([])
  for (const row of [first, second, third]) {
    await row.getByRole('button', { name: '删除', exact: true }).click()
    await deleteDialog.getByRole('button', { name: '确认删除', exact: true }).click()
    await expect(row).toHaveCount(0)
  }
  expect(removed).toEqual(['http://one:5199', 'https://two-new:5199', 'http://three:5199'])
  await expect(table.getByText('暂无转图服务器，请添加已运行转图代理的服务器。')).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

for (const historyFails of [false, true]) test(`direct BOM entry loads release history before choosing new materials: ${historyFails ? 'read failure' : 'nine additions'}`, async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' && !/Failed to load resource: the server responded with a status of (400|503)/.test(message.text())) errors.push(`${message.text()} ${message.location().url}`)
  })
  const project = { id: projectId, code: 'P700016-2', name: '增补发布核对', owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release',
    isActive: true, quantity: 1, serialNumbers: [], canReadContent: true, effectiveProjectPermissions: ['bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  const items = Array.from({ length: 23 }, (_, index) => ({ id: `release-item-${index + 1}`, projectId, kind: 2, sequence: index + 1,
    drawingNumber: `0102${String(index + 1).padStart(7, '0')}`, name: `核对物料${index + 1}`, specification: `M-${index + 1}`,
    brand: 'UPTON', quantity: 1, unit: '001', revision: 'W1', isComplete: true }))
  const previous = items.slice(0, 14)
  const formal = { id: 'audit-formal', projectId, number: 'RP-INITIAL', scope: 2, state: 5, publishedAt: '2026-10-19T01:00:00Z',
    standardBomVersionId: 'audit-v06', standardBomSnapshot: previous, nonStandardBomSnapshot: [], electricalBomSnapshot: [], approvalTasks: [] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/boms/Standard?summary=true', route => route.fulfill({ json: items }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [{ id: 'audit-v06', projectId, kind: 2,
    versionNumber: 6, label: 'S-P700016-2-B06', state: 2, items: previous, releasedAt: formal.publishedAt }] }))
  let historyReads = 0
  await page.route('**/api/projects/*/release-packages', route => { historyReads++; return historyFails
    ? route.fulfill({ status: 503, json: { detail: '发布历史暂时无法读取，请重试。' } })
    : route.fulfill({ json: [formal] }) })
  let submitted: { scope: string; selectedBomItemIds: string[] } | undefined
  await page.route('**/api/release-packages', async route => {
    submitted = route.request().postDataJSON()
    await route.fulfill({ status: 400, json: { detail: '测试已核对发布范围，未执行发布。' } })
  })
  // 直接恢复到BOM，不能先进入会预加载发布资料的项目概览页。
  await page.addInitScript(({ projectId }) => {
    if (window !== window.top) return
    localStorage.setItem('upton-pdm-project-center', JSON.stringify({ projectId, tab: 'bom', username: 'admin', companyId: 'org-ks' }))
  }, { projectId })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await expect.poll(() => historyReads).toBeGreaterThan(0)
  if (historyFails) {
    await expect(page.locator('.pdm-module-error')).toContainText('发布记录')
    await expect(page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true })).toHaveCount(0)
  } else {
    await page.getByRole('tab', { name: '标准件' }).click()
    await page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true }).click()
    const release = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
    await expect(release).toContainText('RP-INITIAL')
    await expect(release.getByRole('combobox', { name: '发布类型', exact: true })).toHaveValue('StandardSupplement')
    await expect(release.locator('.release-detail-picker tbody tr')).toHaveCount(9)
    await expect(release.locator('.release-detail-picker tbody input[type="checkbox"]:checked')).toHaveCount(9)
    await expect(release.locator('.release-detail-picker tbody td:nth-child(7)')).toHaveText(Array(9).fill('1'))
    await expect(release.locator('.release-detail-picker tbody td:nth-child(8)')).toHaveText(Array(9).fill('1'))
    await release.getByLabel('整包需求日期', { exact: true }).fill('2026-11-12')
    await release.getByLabel('变更原因 设计问题 / 设计变更').check()
    await page.screenshot({ path: testInfo.outputPath('nine-new-materials-only.png') })
    await release.getByRole('button', { name: '创建草稿', exact: true }).click()
    await expect.poll(() => submitted?.selectedBomItemIds).toEqual(items.slice(14).map(item => item.id))
    expect(submitted?.scope).toBe('StandardSupplement')
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('supplement release links multiple OPL issues and exposes complete publication history over LAN HTTP', async ({ page }) => {
  await page.setViewportSize({ width: 1916, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const project = { id: projectId, code: 'PRJ-REAL-001', name: 'OPL发布关联验收', owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release',
    isActive: true, quantity: 1, serialNumbers: ['70000001'], designers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  const formal = { id: 'formal-opl', projectId, number: 'RP-FORMAL', scope: 'StandardFormal', state: 'Published', workflowVersion: 1,
    publishedAt: '2026-10-18T01:00:00Z', standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], approvalTasks: [], selectedBomItemIds: [] }
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [formal] }))
  await page.route('**/boms/Standard?summary=true', route => route.fulfill({ json: [{ id: 'new-material', kind: 'Standard', sequence: 1,
    drawingNumber: '01020003283', name: '新增接头', quantity: 1, unit: '001', revision: 'W1', isComplete: true, specification: 'H08-01', brand: 'SMC' }] }))
  const issue = { id: 'opl-a', projectId, number: 1, description: '相机支架位置调整', priority: '普通', status: '待处理', owner: 'admin', dueDate: null,
    solution: '', createdBy: 'admin', createdAt: '2026-10-18T00:00:00Z', updatedBy: 'admin', updatedAt: '2026-10-18T00:00:00Z', rowVersion: 1, attachments: [] }
  const records = [
    { releasePackageId: 'history-new', projectId, packageNumber: 'RP-OPL-002', bomType: '非标件', drawingCount: 8, publishedAt: '2026-10-19T01:00:00Z' },
    { releasePackageId: 'history-old', projectId, packageNumber: 'RP-OPL-001', bomType: '标准件', drawingCount: 0, publishedAt: '2026-10-18T01:00:00Z' },
  ]
  await page.route('**/api/projects/*/opl', route => route.fulfill({ json: { rows: [{ issue, canEdit: true, canComplete: true, releases: records },
    { issue: { ...issue, id: 'opl-b', number: 2, description: '电气线路修改' }, canEdit: true, canComplete: true, releases: [records[0]] }],
    people: [{ username: 'admin', displayName: '系统管理员' }], rootProject: project, subprojects: [] } }))
  let submitted: { relatedOplIssueIds: string[] } | undefined
  await page.route('**/api/release-packages', async route => {
    submitted = route.request().postDataJSON()
    await route.fulfill({ status: 400, json: { detail: '验收请求已捕获，未写入实际发布数据。' } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true }).click()
  const release = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
    await release.getByRole('combobox', { name: '发布类型', exact: true }).selectOption('StandardSupplement')
  await release.getByLabel('整包需求日期', { exact: true }).fill('2026-10-30')
  await release.getByLabel('变更原因 设计问题 / 设计变更').check()
  await release.locator('.release-opl-picker summary').click()
  await release.getByLabel('关联OPL 1', { exact: true }).check()
  await release.getByLabel('关联OPL 2', { exact: true }).check()
  await expect(release.locator('.release-opl-picker summary')).toContainText('已选 2 项')
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-release-picker.png'), animations: 'disabled' })
  await release.getByRole('button', { name: '创建草稿', exact: true }).click()
  await expect.poll(() => submitted?.relatedOplIssueIds).toEqual(['opl-a', 'opl-b'])
  await release.locator('.el-drawer__close-btn').click()
  await page.getByRole('button', { name: 'OPL', exact: true }).click()
  await page.getByRole('region', { name: '开口问题清单', exact: true }).getByRole('button', { name: '列表', exact: true }).click()
  await expect(page.locator('.opl-table')).toContainText('2026-10-19')
  await page.locator('.opl-table tbody tr').first().click()
  const history = page.getByRole('region', { name: '关联发布记录', exact: true })
  await expect(history).toContainText('2 次')
  await expect(history).toContainText('RP-OPL-002')
  await expect(history).toContainText('RP-OPL-001')
  await expect(history.locator('tbody tr').first()).toContainText('8')
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-release-history.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 800, height: 900 })
  await expect(history).toBeVisible()
  await expect(page.getByRole('button', { name: '保存问题', exact: true })).toBeVisible()
  expect(await page.locator('body').evaluate(el => el.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-release-history-narrow.png'), animations: 'disabled' })
  expectNoRuntimeErrors(errors)
  expect(await page.locator('vite-error-overlay').count()).toBe(0)
})

test('compact BOM formal release sends every selected instance', async ({ page }, testInfo) => {
  const releaseProject = { id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: 'admin',
    vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1, serialNumbers: ['70000001'],
    designers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [releaseProject] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: releaseProject }))
  const ids = Array.from({ length: 8 }, (_, index) => `11111111-1111-4111-8111-${String(index + 1).padStart(12, '0')}`)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/boms/Standard?summary=true', route => route.fulfill({ json: [{
    id: ids[0], summaryItemIds: ids, kind: 'Standard', sequence: 1, drawingNumber: '01020003283', name: '直通卡套接头',
    quantity: 8, unit: '001', revision: 'W1', isComplete: true, specification: 'H08-01', brand: 'SMC',
  }] }))
  let submitted: string[] | undefined
  await page.route('**/api/release-packages', async route => {
    if (route.request().method() !== 'POST') return route.fallback()
    submitted = route.request().postDataJSON().selectedBomItemIds
    await route.fulfill({ status: 400, json: { detail: '测试请求已捕获，未创建实际发布包' } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true }).click()
  await page.getByRole('combobox', { name: '发布类型', exact: true }).selectOption('StandardFormal')
  await page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)').getByLabel('整包需求日期', { exact: true }).fill('2026-10-18')
  await page.getByRole('button', { name: '创建草稿', exact: true }).click()
  await expect.poll(() => submitted).toEqual(ids)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('compact-release-instances.png'), fullPage: false })
})

test('BOM unsaved count tracks material rows across autofill and multiple field edits over LAN HTTP', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const project = { id: projectId, code: 'COUNT-QA', name: 'BOM物料条数验证', owner: 'admin', vaultLocation: 'D:/qa', releaseLocation: 'D:/release',
    isActive: true, quantity: 1, serialNumbers: [], designers: ['engineer'], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  let rows = [0, 1].map(index => ({ id: `count-${index}`, summaryItemIds: index ? ['count-1'] : ['count-0', 'count-extra'], summaryFingerprint: `count-${index}`,
    kind: 'Standard', sequence: index + 1, drawingNumber: `COUNT-${index}`, name: `计数物料${index}`, specification: `MODEL-${index}`, brand: 'UPTON',
    unit: '001', revision: 'W1', isComplete: true, quantity: index + 1 }))
  let saves = 0
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/materials/matches?*', route => route.fulfill({ json: [{ id: 'count-master', materialCode: 'COUNT-MASTER', name: '自动补全物料',
    kind: 'Standard', specification: 'COUNT-MODEL', brand: 'UPTON', material: '钢', remark: '自动备注', unitCode: '001', approvalStatus: 'Approved', isArchived: false }] }))
  await page.route('**/api/projects/*/boms/Standard**', async route => {
    if (route.request().method() === 'PUT') {
      const input = route.request().postDataJSON()
      expect(input.summaryRows).toHaveLength(2)
      rows = rows.map(row => ({ ...row, ...input.summaryRows.find((entry: { itemIds: string[] }) => entry.itemIds.includes(row.id))?.values }))
      saves++
      await route.fulfill({ json: { items: rows, draft: null } })
    } else await route.fulfill({ json: rows })
  })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  expect(new URL(page.url()).protocol).toBe('http:')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^标准件/ }).click()
  const first = page.locator('.pdm-bom-table tbody tr:not(.is-quick-entry)').first()
  await first.getByRole('button', { name: '编辑型号', exact: true }).click()
  await first.getByLabel('内联编辑型号', { exact: true }).fill('COUNT-MODEL')
  await first.getByLabel('内联编辑型号', { exact: true }).press('Enter')
  await expect(first.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('COUNT-MASTER')
  await first.getByRole('button', { name: '编辑物料名称', exact: true }).click()
  await first.getByLabel('内联编辑物料名称', { exact: true }).fill('补全后手工名称')
  await first.getByLabel('内联编辑物料名称', { exact: true }).press('Enter')
  await expect(page.locator('.pdm-bom-unsaved-count')).toHaveText('未保存 1 条物料')
  const second = page.locator('.pdm-bom-table tbody tr:not(.is-quick-entry)').nth(1)
  await second.getByRole('button', { name: '编辑物料名称', exact: true }).click()
  await second.getByLabel('内联编辑物料名称', { exact: true }).fill('第二条修改')
  await second.getByLabel('内联编辑物料名称', { exact: true }).press('Enter')
  await expect(page.locator('.pdm-bom-unsaved-count')).toHaveText('未保存 2 条物料')
  await page.getByRole('tab', { name: /^非标件/ }).click()
  const confirmation = page.getByRole('dialog', { name: '放弃未保存修改？', exact: true })
  await expect(confirmation).toContainText('当前BOM有 2 条物料未保存')
  await confirmation.getByRole('button', { name: '取消', exact: true }).click()
  await page.screenshot({ path: testInfo.outputPath('bom-unsaved-material-count.png'), fullPage: false })
  await page.setViewportSize({ width: 1200, height: 900 })
  await page.locator('.pdm-bom-unsaved-count').scrollIntoViewIfNeeded()
  await expect(page.locator('.pdm-bom-unsaved-count')).toBeVisible()
  await page.screenshot({ path: testInfo.outputPath('bom-unsaved-material-count-compact.png'), fullPage: false })
  await page.locator('.pdm-bom-save-action').click()
  await expect.poll(() => saves).toBe(1)
  await expect(page.locator('.pdm-bom-unsaved-count')).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('BOM quantity preview keeps matching visible and saves after duplicate confirmation over LAN HTTP', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const project = { id: projectId, code: 'MATCH-QA', name: '预览后料品匹配验证', owner: 'admin', vaultLocation: 'D:/qa', releaseLocation: 'D:/release',
    isActive: true, quantity: 1, serialNumbers: [], designers: ['engineer'], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'release.manage', 'release.mechanical'] }
  const base = { kind: 'Standard', quantity: 1, unit: '001', revision: 'W1', isComplete: true, brand: 'UPTON', specification: 'OLD', source: 'Manual' }
  const main = { ...base, id: 'preview-main', sequence: 1, drawingNumber: 'PREVIEW-MAIN', name: '配置主料', summaryItemIds: ['preview-main'], summaryFingerprint: 'main',
    relationAllocations: [{ id: 'allocation', name: '组合A', quantity: 1, revisionId: 'recipe', revisionVersion: 1, groups: [] }] }
  const ordinary = { ...base, id: 'preview-ordinary', sequence: 2, drawingNumber: 'PREVIEW-OLD', name: '普通物料', summaryItemIds: ['preview-ordinary'], summaryFingerprint: 'ordinary' }
  let rows: Array<Record<string, any>> = [main, ordinary], planned = rows, saves = 0
  let finishMatch: (() => Promise<void>) | undefined
  const material = (code: string, specification: string) => ({ id: code, materialCode: code, name: '匹配物料', kind: 'Standard', specification, brand: 'UPTON', unitCode: '001', approvalStatus: 'Approved', isArchived: false })
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-relations/projects/*/quantity-preview', async route => {
    expect(route.request().postDataJSON()[0].quantity).toBe(2)
    planned = [{ ...main, quantity: 2, relationAllocations: [{ ...main.relationAllocations[0], quantity: 2 }] }, ordinary]
    await route.fulfill({ json: { items: planned, confirmationToken: 'preview-confirmation', changes: [{ bomItemId: main.id, materialCode: main.drawingNumber, materialName: main.name, before: 1, after: 2, isAccessory: false, unit: '001' }] } })
  })
  await page.route('**/api/materials/matches?*', async route => {
    const value = new URL(route.request().url()).searchParams.get('value')
    if (value === 'PREVIEW-SLOW') finishMatch = () => route.fulfill({ json: [material('MATCH-UNIQUE', 'PREVIEW-SLOW')] })
    else await route.fulfill({ json: [material('MATCH-A', 'PREVIEW-DUP'), material('MATCH-B', 'PREVIEW-DUP')] })
  })
  await page.route('**/api/projects/*/boms/Standard**', async route => {
    if (route.request().method() === 'PUT') {
      const input = route.request().postDataJSON()
      expect(input.configurationQuantities[0]).toMatchObject({ quantity: 2, confirmationToken: 'preview-confirmation' })
      expect(input.summaryRows.find((entry: { itemIds: string[] }) => entry.itemIds.includes(ordinary.id)).values).toMatchObject({ drawingNumber: 'MATCH-B', specification: 'PREVIEW-DUP' })
      rows = planned.map(row => ({ ...row, ...input.summaryRows.find((entry: { itemIds: string[] }) => entry.itemIds.includes(row.id))?.values, quantity: row.id === main.id ? 2 : row.quantity }))
      saves++
      await route.fulfill({ json: { items: rows, draft: null } })
    } else await route.fulfill({ json: rows })
  })
  await page.goto('/')
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  expect(new URL(page.url()).protocol).toBe('http:')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^标准件/ }).click()
  const quantity = page.getByRole('button', { name: '修改配置数量 PREVIEW-MAIN 组合A', exact: true })
  await quantity.click()
  await page.getByRole('spinbutton', { name: '配置汇总数量', exact: true }).fill('2')
  await page.getByRole('spinbutton', { name: '配置汇总数量', exact: true }).press('Enter')
  await page.getByRole('dialog', { name: '确认主料与配件同步修改', exact: true }).getByRole('button', { name: '确认同步修改', exact: true }).click()
  await expect(quantity).toHaveText('2')
  const row = page.locator('.pdm-bom-table tbody tr[data-row-index="1"]')
  await row.getByRole('button', { name: '编辑型号', exact: true }).click()
  await row.getByLabel('内联编辑型号', { exact: true }).fill('PREVIEW-SLOW')
  await row.getByLabel('内联编辑型号', { exact: true }).press('Enter')
  await expect(row.getByText('匹配中…', { exact: true })).toBeVisible()
  await page.locator('.pdm-bom-save-action').click()
  expect(saves).toBe(0)
  await row.getByRole('button', { name: '编辑物料名称', exact: true }).click()
  await row.getByLabel('内联编辑物料名称', { exact: true }).fill('后续手工名称')
  await row.getByLabel('内联编辑物料名称', { exact: true }).press('Enter')
  await expect.poll(() => Boolean(finishMatch)).toBe(true)
  await finishMatch!()
  await expect(row.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('MATCH-UNIQUE')
  await expect(row.getByRole('button', { name: '编辑物料名称', exact: true })).toHaveText('后续手工名称')
  await row.getByRole('button', { name: '编辑型号', exact: true }).click()
  await row.getByLabel('内联编辑型号', { exact: true }).fill('PREVIEW-DUP')
  await row.getByLabel('内联编辑型号', { exact: true }).press('Enter')
  await expect(row.getByRole('button', { name: '确认料品', exact: true })).toBeVisible()
  await page.locator('.pdm-bom-save-action').click()
  expect(saves).toBe(0)
  await row.getByRole('button', { name: '确认料品', exact: true }).click()
  const choice = page.getByRole('dialog', { name: '重复料品，请确认选择', exact: true })
  await choice.getByRole('row').filter({ hasText: 'MATCH-B' }).getByRole('button', { name: '确认选择', exact: true }).click()
  await expect(row.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('MATCH-B')
  await expect(page.locator('.pdm-bom-inline-match')).toHaveCount(0)
  await page.locator('.pdm-bom-save-action').click()
  await expect.poll(() => saves).toBe(1)
  await expect(page.locator('.pdm-bom-unsaved-count')).toHaveCount(0)
  await expect(quantity).toHaveText('2')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('bom-preview-match-saved.png'), fullPage: false })
})

test('BOM save timeout releases the button and preserves unsaved edits', async ({ page }) => {
  let saves = 0
  await page.route('**/boms/Standard?includeDraft=true', () => { saves++ })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await row.getByRole('button', { name: '编辑品牌', exact: true }).click()
  await row.getByLabel('内联编辑品牌').fill('超时后保留')
  await row.getByLabel('内联编辑品牌').press('Enter')
  await page.clock.install()
  await page.getByRole('button', { name: /保存BOM/ }).click()
  await expect(page.getByRole('button', { name: '保存中…' })).toBeDisabled()
  await page.clock.fastForward(60_001)
  await expect(page.getByText(/服务端保存结果尚未确认/).first()).toBeVisible()
  await expect(page.getByRole('button', { name: /保存BOM/ })).toBeEnabled()
  await expect(row.getByRole('button', { name: '编辑品牌', exact: true })).toHaveText('超时后保留')
  await expect(page.getByText(/未保存 \d+ 条物料/)).toBeVisible()
  expect(saves).toBe(1)
})

test('BOM save reuses returned draft rows without reloading all versions', async ({ page }, testInfo) => {
  let versionReads = 0
  let baselineReads = 0
  let saves = 0
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/bom-versions', async route => { versionReads++; await route.fulfill({ json: [] }) })
  await page.route('**/bom-baselines', async route => { baselineReads++; await route.fulfill({ json: [] }) })
  await page.route('**/boms/Standard?includeDraft=true', async route => {
    saves++
    const items = route.request().postDataJSON().items
    await route.fulfill({ json: {
      items, draft: { id: 'saved-draft', projectId, kind: 'Standard', state: 'Draft', versionNumber: 1,
        label: 'S-COMPACT-V01', items: [], createdBy: 'engineer', createdAt: '2026-10-08T05:00:00Z', updatedBy: 'engineer', updatedAt: '2026-10-08T05:01:00Z' },
      draftItemIds: items.map((item: { id: string }) => item.id), draftItemOverrides: [],
    } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await row.getByRole('button', { name: '编辑品牌', exact: true }).click()
  await row.getByLabel('内联编辑品牌').fill('保存性能测试')
  await row.getByLabel('内联编辑品牌').press('Enter')
  const before = [versionReads, baselineReads]
  await page.getByRole('button', { name: /保存BOM/ }).click()
  await expect(page.getByText('S-COMPACT-V01', { exact: false }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: /保存BOM/ })).toBeEnabled()
  await expect(row.getByRole('button', { name: '编辑品牌', exact: true })).toHaveText('保存性能测试')
  expect(saves).toBe(1)
  expect([versionReads, baselineReads]).toEqual(before)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('bom-compact-save.png'), fullPage: false })
})

test('BOM duplicate candidates require confirmation and summary quantity is editable', async ({ page }, testInfo) => {
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  const consoleMessages: string[] = []
  const failedResponses: string[] = []
  page.on('console', message => {
    if (message.type() === 'error' || message.type() === 'warning') consoleMessages.push(`${message.type()}: ${message.text()}`)
  })
  page.on('response', response => {
    if (response.status() >= 400) failedResponses.push(`${response.status()} ${response.url()}`)
  })
  await page.setViewportSize({ width: 1440, height: 900 })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('engineer')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()

  const materialCodeActions = page.locator('.pdm-bom-selection-actions .pdm-bom-material-code-toolbar-action')
  await expect(materialCodeActions).toHaveText(['引用物料', '关联物料', '核对料号', '申请料号'])
  expect(await materialCodeActions.evaluateAll(buttons => buttons.map(button => {
    const box = button.getBoundingClientRect()
    return { width: box.width, height: box.height }
  }))).toEqual([
    { width: 70, height: 28 },
    { width: 70, height: 28 },
    { width: 70, height: 28 },
    { width: 70, height: 28 },
  ])
  await page.screenshot({ path: testInfo.outputPath('bom-material-code-actions.png'), fullPage: false })
  await page.getByRole('button', { name: '引用物料', exact: true }).click()
  const materialReferenceDialog = page.getByRole('dialog', { name: '引用物料' })
  await expect(materialReferenceDialog).toBeVisible()
  await expect(materialReferenceDialog.getByRole('button', { name: '普通料品', exact: true })).toBeVisible()
  await expect(materialReferenceDialog.getByRole('button', { name: 'UKIT套件', exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: '引用套件', exact: true })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('bom-unified-material-reference.png'), fullPage: false })
  await materialReferenceDialog.getByRole('button', { name: '关闭物料引用' }).click()

  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await expect(row.getByRole('button', { name: '编辑数量' })).toHaveText('10')
  await row.getByRole('button', { name: '编辑数量' }).click()
  await row.getByLabel('内联编辑数量').fill('2')
  await row.getByLabel('内联编辑数量').press('Enter')
  await expect(page.getByRole('dialog', { name: '分配汇总数量到结构位置' })).toHaveCount(0)
  await expect(row.getByRole('button', { name: '编辑数量' })).toHaveText('2')

  await row.getByRole('button', { name: '编辑型号' }).click()
  await row.getByLabel('内联编辑型号').fill('PH602')
  await row.getByLabel('内联编辑型号').press('Enter')
  await expect(row.getByRole('button', { name: '编辑型号' })).toHaveText('PH602')
  await row.getByRole('button', { name: '确认料品', exact: true }).click()
  const duplicateDialog = page.getByRole('dialog', { name: '重复料品，请确认选择' })
  await expect(duplicateDialog).toBeVisible()
  await expect(duplicateDialog.getByRole('row')).toHaveCount(3)
  await expect.poll(() => duplicateDialog.evaluate(element => getComputedStyle(element).transform)).toBe('none')
  const dialogBox = await duplicateDialog.boundingBox()
  const confirmButtonBoxes = await duplicateDialog.getByRole('button', { name: '确认选择' }).evaluateAll(buttons => buttons.map(button => {
    const box = button.getBoundingClientRect()
    return { left: box.left, right: box.right }
  }))
  const viewportWidth = await page.evaluate(() => window.innerWidth)
  expect(dialogBox?.width).toBeGreaterThan(900)
  expect(confirmButtonBoxes.every(box => box.left >= 0 && box.right <= viewportWidth)).toBe(true)
  await expect(row.getByRole('button', { name: '编辑物料编码' })).toHaveText('—')
  await page.screenshot({ path: testInfo.outputPath('duplicate-material-choice.png'), fullPage: false })
  await duplicateDialog.getByRole('row').filter({ hasText: '01020000602' }).getByRole('button', { name: '确认选择' }).click()
  await expect(duplicateDialog).toHaveCount(0)
  await expect(row.getByRole('button', { name: '编辑物料编码' })).toHaveText('01020000602')
  await page.screenshot({ path: testInfo.outputPath('bom-duplicate-confirmation.png'), fullPage: false })
  expectNoRuntimeErrors(consoleMessages)
  expect(failedResponses).toEqual([])
})

test('project numbers remain fully visible at the compact adaptive width', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 982, height: 994 })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('engineer')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()

  await enterProject(page)
  await expect(page.locator('.pdm-project-sidebar__summary').getByText('PRJ-REAL-001 · 真实装配项目', { exact: true })).toBeVisible()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '立项信息', exact: true }).click()
  await page.getByRole('tab', { name: '全部项目', exact: true }).click()
  const projectCode = page.getByRole('button', { name: '进入项目 PRJ-REAL-001' })
  await expect(projectCode).toBeVisible()
  const layout = await projectCode.evaluate(element => {
    const table = element.closest('table')
    const container = table?.closest('.pdm-project-number-scroll')
    return {
      codeClientWidth: element.clientWidth,
      codeScrollWidth: element.scrollWidth,
      tableScrollWidth: table?.scrollWidth ?? 0,
      containerClientWidth: container?.clientWidth ?? 0,
    }
  })
  expect(layout.codeScrollWidth).toBeLessThanOrEqual(layout.codeClientWidth)
  expect(layout.tableScrollWidth).toBeGreaterThan(layout.containerClientWidth)
  await page.screenshot({ path: testInfo.outputPath('project-number-compact.png'), fullPage: false })
  for (const width of [600, 1600]) {
    await page.setViewportSize({ width, height: 994 })
    await expect(projectCode).toHaveText('PRJ-REAL-001')
    expect(await projectCode.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
    await expect(projectCode).toHaveCSS('text-overflow', 'clip')
    await page.screenshot({ path: testInfo.outputPath(`project-number-${width}.png`) })
  }
  const firstHeader = page.locator('.pdm-project-number-table thead th').first()
  const before = (await firstHeader.boundingBox())!
  await page.mouse.move(before.x + before.width - 2, before.y + before.height / 2)
  await page.mouse.down()
  await page.mouse.move(before.x + before.width + 24, before.y + before.height / 2, { steps: 4 })
  await page.mouse.up()
  await expect(page.locator('.pdm-project-number-table')).toHaveClass(/pdm-columns-resized/)
  expect(await projectCode.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true)
})

test('operator columns display the user name instead of the account name', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' || message.type() === 'warning') errors.push(`${message.text()} ${message.location().url}`.trim())
  })
  await page.setViewportSize({ width: 1285, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '图档', exact: true }).click()
  await expect(page.getByLabel('项目设计树')).toBeVisible()
  await page.locator('.pdm-tree-row').first().click({ button: 'right' })
  await page.getByRole('menuitem', { name: /查看\/对比历史版本/ }).click()

  const versionDrawer = page.getByRole('dialog', { name: '图档历史版本对比' })
  await expect(versionDrawer).toContainText('真实工程师')
  await expect(versionDrawer).not.toContainText('engineer')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('operator-display-name.png'), fullPage: false })
})

async function mockOrganizationUserAccess(page: Page) {
  await page.route('**/api/users/management-access**', route => {
    const companyId = new URL(route.request().url()).searchParams.get('companyId') ?? 'org-ks'
    const unitIds = new Set(organizationDirectory.units.filter(unit => unit.organizationId === companyId).map(unit => unit.id))
    const usernames = new Set(organizationDirectory.memberships.filter(membership => unitIds.has(membership.unitId)).map(membership => membership.username))
    return route.fulfill({ json: { companyId, canCreateAccount: false, manageableCompanyIds: [companyId], adjustableScopeCompanyIds: [],
      assignableRoleCodes: [], accounts: organizationDirectory.users.filter(user => usernames.has(user.username)).map(user => ({
        username: user.username, canViewAccount: true, canEditAccount: true, canResetPassword: true, canEditMemberships: true,
      })) } })
  })
}

test('administrator switches independent company organization trees', async ({ page }, testInfo) => {
  await mockOrganizationUserAccess(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() !== 'error' && message.type() !== 'warning') return
    const location = message.location().url
    if (location.endsWith('/api/auth/resume') && message.text().includes('404')) return
    errors.push(`${message.text()} ${location}`.trim())
  })
  await page.setViewportSize({ width: 1536, height: 864 })
  await page.addInitScript(() => { if(window.top === window) localStorage.setItem('pdm_active_organization', 'org-ks') })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('admin')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()

  await enterProject(page)
  await expect(page.locator('.pdm-project-sidebar__summary').getByText('PRJ-REAL-001 · 真实装配项目', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '用户设置', exact: true }).click()
  await page.getByLabel('用户设置功能').getByRole('button', { name: '组织关系', exact: true }).click()
  await expect(page.locator('.org-embedded-heading').getByText('组织关系', { exact: true })).toBeVisible()
  const companyTree = page.getByLabel('公司组织树')
  await expect(companyTree).toContainText('昆山自动化事业部')
  await expect(companyTree).not.toContainText('广州自动化事业部')
  await expect(page.getByLabel('组织详情')).toContainText('真实工程师')
  await expect(page.getByLabel('组织详情').getByRole('button', { name: '删除组织', exact: true })).toHaveCount(0)
  await expect(companyTree).toContainText(`未分配人员${organizationDirectory.users.length - organizationDirectory.memberships.length}`)

  await page.getByLabel('选择当前公司').selectOption('org-gz')
  await expect(page.getByRole('button', { name: '切换当前公司' })).toContainText('广州阿普顿自动化系统有限公司')
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '用户设置', exact: true }).click()
  await page.getByLabel('用户设置功能').getByRole('button', { name: '组织关系', exact: true }).click()
  const switchedCompanyTree = page.getByLabel('公司组织树')
  await expect(switchedCompanyTree).toContainText('广州自动化事业部')
  await expect(switchedCompanyTree).not.toContainText('昆山自动化事业部')
  await expect(page.getByLabel('组织详情')).toContainText('广州设计员')
  await expect.poll(() => page.evaluate(([current, legacy]) => localStorage.getItem(current!) ?? localStorage.getItem(legacy!),
    [activeCompanyKey, legacyPlmKey(activeCompanyKey)])).toBe('org-gz')

  await page.getByRole('button', { name: '公司管理', exact: true }).click()
  await expect(page.getByLabel('公司管理')).toContainText('昆山阿普顿自动化系统有限公司')
  await expect(page.getByLabel('公司管理')).toContainText('广州阿普顿自动化系统有限公司')
  await page.screenshot({ path: testInfo.outputPath('company-organization-management.png'), fullPage: false })
  await page.getByLabel('公司管理').getByRole('button', { name: '编辑', exact: true }).first().click()
  const companyDialog = page.getByRole('dialog', { name: '编辑公司' })
  const activeToggle = companyDialog.locator('.org-form-check').filter({ hasText: '启用' })
  await expect(activeToggle).toBeVisible()
  await expect(activeToggle.locator('input[type="checkbox"]')).toBeChecked()
  const companyAlignment = await activeToggle.evaluate(element => {
    const checkboxBox = element.querySelector('input[type="checkbox"]')!.getBoundingClientRect()
    const textBox = element.querySelector('span')!.getBoundingClientRect()
    return { checkboxX: checkboxBox.x, textX: textBox.x, centerDelta: Math.abs((checkboxBox.y + checkboxBox.height / 2) - (textBox.y + textBox.height / 2)) }
  })
  expect(companyAlignment.checkboxX).toBeLessThan(companyAlignment.textX)
  expect(companyAlignment.centerDelta).toBeLessThanOrEqual(1)
  await page.screenshot({ path: testInfo.outputPath('company-active-checkbox.png'), fullPage: false })
  await companyDialog.getByRole('button', { name: '取消', exact: true }).click()

  await page.getByLabel('用户设置功能').getByRole('button', { name: '组织关系', exact: true }).click()
  await page.getByRole('button', { name: '新建部门', exact: true }).click()
  const unitDialog = page.getByRole('dialog', { name: '新建部门' })
  for (const label of ['制造部门（可承接项目）', '启用']) {
    const toggle = unitDialog.locator('.org-form-check').filter({ hasText: label })
    const alignment = await toggle.evaluate(element => {
      const checkboxBox = element.querySelector('input[type="checkbox"]')!.getBoundingClientRect()
      const textBox = element.querySelector('span')!.getBoundingClientRect()
      return { checkboxX: checkboxBox.x, textX: textBox.x, centerDelta: Math.abs((checkboxBox.y + checkboxBox.height / 2) - (textBox.y + textBox.height / 2)) }
    })
    expect(alignment.checkboxX).toBeLessThan(alignment.textX)
    expect(alignment.centerDelta).toBeLessThanOrEqual(1)
  }
  await page.screenshot({ path: testInfo.outputPath('organization-checkbox-alignment.png'), fullPage: false })
  await unitDialog.getByRole('button', { name: '取消', exact: true }).click()
  await page.getByLabel('选择当前公司').selectOption('org-ks')
  await expect(page.getByRole('button', { name: '切换当前公司' })).toContainText('昆山阿普顿自动化系统有限公司')
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '用户设置', exact: true }).click()
  await page.getByLabel('用户设置功能').getByRole('button', { name: '组织关系', exact: true }).click()
  const returnedCompanyTree = page.getByLabel('公司组织树')
  await expect(returnedCompanyTree).toContainText('昆山设计部')
  await returnedCompanyTree.getByText('昆山设计部', { exact: true }).click()
  await page.getByLabel('组织详情').getByRole('button', { name: '编辑', exact: true }).click()
  const editUnitDialog = page.getByRole('dialog', { name: '编辑组织' })
  await expect(editUnitDialog.getByLabel('本级组织编码')).toHaveValue('DESIGN')
  await expect(editUnitDialog).toContainText('完整编码：KS-AUTO-DESIGN')
  await editUnitDialog.locator('label').filter({ hasText: '上级组织' }).locator('select').selectOption('ks-other')
  await expect(editUnitDialog).toContainText('完整编码：KS-OTHER-DESIGN')
  await page.screenshot({ path: testInfo.outputPath('organization-hierarchical-code.png'), fullPage: false })
  await editUnitDialog.getByRole('button', { name: '取消', exact: true }).click()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('organization deletion explains blockers and confirms only an empty team over LAN HTTP', async ({ page }, testInfo) => {
  await mockOrganizationUserAccess(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.setViewportSize({ width: 1536, height: 864 })
  const blocked = { id: 'ks-sales-team', organizationId: 'org-ks', parentUnitId: 'ks-division', code: 'KS-AUTO-SALES', name: '销售助理团队', kind: 'Team', isActive: true, sortOrder: 3 }
  const empty = { ...blocked, id: 'ks-empty-team', code: 'KS-AUTO-EMPTY', name: '验收空团队', isActive: false, sortOrder: 4 }
  let directoryReads = 0
  const readinessReads: string[] = []
  const deleteWrites: string[] = []
  let units = [...organizationDirectory.units, blocked, empty]
  const memberships = [...organizationDirectory.memberships,
    { unitId: blocked.id, username: 'engineer', isPrimary: false }, { unitId: blocked.id, username: 'new-user', isPrimary: true },
  ]
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-org-deletion-token', expiresAt: '2099-01-01T00:00:00Z', username: 'engineer', displayName: '组织维护人员', role: 'Engineer',
    permissions: ['settings.organization.manage', 'settings.organization.delete'], primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks',
    activeCompanyName: '昆山阿普顿自动化系统有限公司', accessibleCompanies: [organizationDirectory.organizations[0]],
  } }))
  await page.route('**/api/organization-directory', route => {
    directoryReads++
    return route.fulfill({ json: { ...organizationDirectory, units, memberships } })
  })
  await page.route('**/api/organization-units/*/deletion-readiness', route => {
    const unitId = new URL(route.request().url()).pathname.split('/').at(-2)!
    expect(route.request().method()).toBe('GET')
    expect(route.request().headers()['x-company-id']).toBe('org-ks')
    readinessReads.push(unitId)
    if (unitId === blocked.id) return route.fulfill({ json: { unitId, unitName: blocked.name, canDelete: false,
      blockers: [{ code: 'members', label: '人员组织关系', count: 2 }, { code: 'authorization', label: '权限中心部门授权', count: 1 }] } })
    expect(unitId).toBe(empty.id)
    return route.fulfill({ json: { unitId, unitName: empty.name, canDelete: true, blockers: [] } })
  })
  await page.route('**/api/organization-units/*', route => {
    if (route.request().method() !== 'DELETE') return route.fallback()
    const unitId = new URL(route.request().url()).pathname.split('/').at(-1)!
    expect(unitId).toBe(empty.id)
    expect(route.request().headers()['x-company-id']).toBe('org-ks')
    deleteWrites.push(unitId)
    units = units.filter(unit => unit.id !== unitId)
    return route.fulfill({ status: 204 })
  })

  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '用户设置', exact: true }).click()
  await page.getByLabel('用户设置功能').getByRole('button', { name: '组织关系', exact: true }).click()
  const tree = page.getByLabel('公司组织树')
  const detail = page.getByLabel('组织详情')
  const deleteAction = detail.getByRole('button', { name: '删除组织', exact: true })
  const dialog = page.getByRole('dialog', { name: '删除组织', exact: true })
  const confirm = dialog.getByRole('button', { name: '确认删除', exact: true })
  await tree.locator('.org-company-root').click()
  await expect(deleteAction).toHaveCount(0)
  await tree.getByText(blocked.name, { exact: true }).click()
  await expect(deleteAction).toHaveClass(/\bpdm-danger-action\b/)
  const directoryReadsBefore = directoryReads
  const started = performance.now()
  await deleteAction.click()
  await expect(dialog.getByRole('list', { name: '删除阻止原因' })).toContainText('人员组织关系（2）')
  const checkMs = Math.round(performance.now() - started)
  await expect(dialog).toContainText('权限中心部门授权（1）')
  await expect(dialog).toContainText('设置归属')
  await expect(dialog).toContainText('取消启用')
  await expect(confirm).toHaveCount(0)
  expect(deleteWrites).toHaveLength(0)
  await dialog.getByRole('button', { name: '取消', exact: true }).hover()
  await page.screenshot({ path: testInfo.outputPath('organization-deletion-blocked.png'), animations: 'disabled' })
  await dialog.getByRole('button', { name: '取消', exact: true }).click()

  await tree.getByText(empty.name, { exact: true }).click()
  await expect(detail).toContainText('停用')
  await deleteAction.click()
  await expect(confirm).toBeEnabled()
  await dialog.getByRole('button', { name: '取消', exact: true }).click()
  expect(deleteWrites).toHaveLength(0)
  await deleteAction.click()
  await expect(confirm).toBeEnabled()
  const confirmedAt = performance.now()
  await confirm.click()
  await expect(tree.getByText(empty.name, { exact: true })).toHaveCount(0)
  const deleteMs = Math.round(performance.now() - confirmedAt)
  await expect(detail.getByRole('heading', { name: '昆山自动化事业部', exact: true })).toBeVisible()
  await expect(tree.getByText(blocked.name, { exact: true })).toBeVisible()
  expect(readinessReads).toEqual([blocked.id, empty.id, empty.id])
  expect(deleteWrites).toEqual([empty.id])
  expect(directoryReads).toBe(directoryReadsBefore)
  console.log(`部门删除内网模拟，${organizationDirectory.units.length + 2} 个组织，预检 ${checkMs} 毫秒，确认到树更新 ${deleteMs} 毫秒。单次预检 1 GET，确认 1 DELETE，无目录重读。`)
  expectNoRuntimeErrors(errors)
})

test('role permissions follow the system module directory and include future modules', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'directory')
})

test('production flow control can be configured from release tracking permissions', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'production-control')
})

test('copies scoped grants into the selected role draft and labels read-only permissions', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'copy-permissions')
})

test('bulk authorizes, clears and selects only read-only role permissions in draft', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'bulk-permissions')
})

test('custom project positions consume future directory operations without UI changes', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'positions')
})

test('project permission matrix preserves budget and other positions when saving over HTTP', async ({ page }, testInfo) => {
  await exerciseAuthorizationCenter(page, testInfo, 'preserve')
})

test('controlled folders expose selection controls without recycle permission', async ({ page }, testInfo) => {
  const consoleErrors: string[] = []
  page.on('pageerror', error => consoleErrors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()) })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '文件', exact: true }).click()
  await page.locator('.pdm-folder-pane .el-tree-node').filter({ hasText: 'PRJ-REAL-001-0' }).first().click()

  const table = page.getByRole('table', { name: '受控图档' })
  const selectAll = table.getByRole('checkbox', { name: '选择当前列表全部受控图档' })
  await expect(selectAll).toBeVisible()
  await selectAll.check()
  await expect(table.locator('tbody input[type="checkbox"]:checked')).toHaveCount(3)
  await page.screenshot({ path: testInfo.outputPath('controlled-folder-selection.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(consoleErrors).toEqual([])
})

test('project file list provides a direct preview link and editable description', async ({ page }, testInfo) => {
  let savedDescription = ''
  await page.route(`**/api/projects/${projectId}/folders`, route => route.fulfill({ json: [
    { id: 'folder-root', rootProjectId: projectId, parentFolderId: null, targetProjectId: projectId, folderKey: 'root', templateKey: 'root', name: 'PRJ-REAL-001', purpose: 0, sortOrder: 0, isSystem: true, inheritPermissions: true, effectiveAccess: 127, permissions: [] },
    { id: 'folder-project-files', rootProjectId: projectId, parentFolderId: 'folder-root', targetProjectId: projectId, folderKey: 'project-files', templateKey: 'project-files', name: '项目资料', purpose: 5, sortOrder: 10, isSystem: true, inheritPermissions: true, effectiveAccess: 31, permissions: [] },
  ] }))
  await page.route(`**/api/projects/${projectId}/files?*`, route => route.fulfill({ json: [{
    id: 'project-file-pdf', rootProjectId: projectId, folderId: 'folder-project-files', fileName: '项目交付清单.pdf', description: savedDescription,
    createdBy: 'engineer', createdAt: '2026-09-23T12:00:00Z', updatedBy: 'engineer', updatedAt: '2026-09-23T12:00:00Z',
    currentVersion: { id: 'project-file-pdf-v1', projectFileId: 'project-file-pdf', versionNumber: 1, fileName: '项目交付清单.pdf', fileLength: 1024, sha256: 'A'.repeat(64), uploadedBy: 'engineer', uploadedAt: '2026-09-23T12:00:00Z' },
  }] }))
  await page.route(`**/api/projects/${projectId}/files/project-file-pdf/description`, async route => {
    savedDescription = (route.request().postDataJSON() as { description: string }).description
    await route.fulfill({ json: { id: 'project-file-pdf', rootProjectId: projectId, folderId: 'folder-project-files', fileName: '项目交付清单.pdf', description: savedDescription } })
  })
  await page.route(`**/api/projects/${projectId}/files/project-file-pdf/content?*`, route => route.fulfill({ status: 200, contentType: 'application/pdf', body: '%PDF-1.4' }))
  await page.addInitScript(() => {
    ;(window as unknown as { previewUrls: string[] }).previewUrls = []
    window.open = ((url?: string | URL) => { (window as unknown as { previewUrls: string[] }).previewUrls.push(String(url)); return null }) as typeof window.open
    window.setInterval = (() => 0) as unknown as typeof window.setInterval
  })
  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '文件', exact: true }).click()
  await page.getByText('项目资料', { exact: true }).click()

  const table = page.getByRole('table', { name: '项目资料文件' })
  await expect(table).toBeVisible()
  await expect(table.getByRole('columnheader')).toHaveText(['', '文件名', '说明', '版本', '大小', '上传人', '更新时间', '操作'])
  await table.getByRole('button', { name: '项目交付清单.pdf', exact: true }).click()
  const filePreview=page.getByRole('dialog',{name:'项目交付清单.pdf',exact:true})
  await expect(filePreview.getByLabel('项目文件预览',{exact:true})).toBeVisible()
  await filePreview.getByRole('button',{name:'关闭此对话框'}).click()
  await table.getByRole('button', { name: '编辑 项目交付清单.pdf 的说明' }).click()
  const descriptionInput = table.getByRole('textbox', { name: '编辑 项目交付清单.pdf 的说明' })
  await expect(descriptionInput).toBeVisible()
  await expect(page.getByRole('dialog', { name: '编辑文件说明' })).toHaveCount(0)
  await descriptionInput.fill('供现场验收使用')
  await descriptionInput.press('Enter')
  await expect.poll(() => savedDescription).toBe('供现场验收使用')
  await expect(table).toContainText('供现场验收使用')
  await page.screenshot({ path: testInfo.outputPath('project-file-preview-and-description.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('rechecking reactivated U9 materials clears stale code warnings without changing or saving codes over LAN HTTP', async ({ page }) => {
  test.setTimeout(60_000)
  await page.setViewportSize({ width: 1959, height: 1080 })
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import')
    ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  let active = false, saves = 0, checks = 0
  const material = { id: 'reactivated-master', materialCode: '01020007010', name: '限位开关', specification: 'APL6-01',
    brand: 'AIRTAC', kind: 'Standard', approvalStatus: 'Approved', isArchived: false, unitCode: '001' }
  const row = { id: 'reactivated', kind: 'Standard', sequence: 1, drawingNumber: material.materialCode, name: material.name,
    specification: material.specification, brand: material.brand, quantity: 3, unit: '001', revision: 'W1', isComplete: true,
    source: 'FromDrawing', reconciliationStatus: 'ManualOverrideMismatch', reconciliationNote: 'BOM维护值与料品主档不一致：物料编码。' }
  await page.route('**/boms/Standard?*', async route => {
    if (route.request().method() === 'PUT') saves++
    await route.fulfill({ json: [row] })
  })
  await page.route('**/api/material-code/resolve', async route => {
    checks++
    await route.fulfill({ json: [{ bomItemId: row.id, status: active ? 'Verified' : 'ValidationFailed',
      material: { ...material, isArchived: !active }, candidates: [], application: null, issues: active ? [] : ['料品主档已归档'] }] })
  })
  const loginAndEnterBom = async () => {
    await page.goto('/')
    const login = page.getByLabel('登录PLM')
    await expect(login.or(page.locator('.pdm-sidebar'))).toBeVisible({ timeout: 20_000 })
    if (await login.isVisible()) {
      const loginResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/auth/login')
      await login.getByRole('textbox', { name: '账号' }).fill('engineer')
      await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
      await login.getByRole('button', { name: '登录', exact: true }).click()
      const session = await (await loginResponse).json()
      await page.route('**/api/auth/resume', route => route.fulfill({ json: session }))
    }
    await enterProject(page)
    await page.getByRole('button', { name: 'BOM', exact: true }).click()
    await page.getByRole('tab', { name: /标准件/ }).click()
  }
  await loginAndEnterBom()
  await expect(page.getByRole('button', { name: '查看问题详情：物料编码不一致', exact: true })).toBeVisible()
  active = true
  await page.getByRole('button', { name: '核对料号', exact: true }).click()
  await expect(page.getByText(/已核对 1 行BOM料号，全部通过/).first()).toBeVisible()
  await expect(page.getByRole('button', { name: '查看问题详情：物料编码不一致', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText(material.materialCode)
  await expect(page.locator('.pdm-bom-table')).toContainText('已完善')
  await page.screenshot({ path: join(tmpdir(), 'u9-reactivated-material-checked.png') })
  await page.reload()
  await loginAndEnterBom()
  await expect.poll(() => checks).toBeGreaterThan(2)
  await expect(page.getByRole('button', { name: '查看问题详情：物料编码不一致', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText(material.materialCode)
  expect(saves).toBe(0)
  expect(await page.title()).toContain('UPTON-PLM')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('summary material check includes hidden instances and exposes their failures', async ({ page }) => {
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import')
    ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const ids = ['coded-instance', 'hidden-instance-1', 'hidden-instance-2', 'hidden-instance-3']
  const requests: string[][] = []
  const material = { id: 'master', materialCode: '01021000088', name: 'HFC71-50', specification: 'HFC71-50',
    brand: '国优', kind: 'Standard', approvalStatus: 'Approved', isArchived: false, unitCode: '001', u9SyncConfirmed: true }
  await page.route('**/boms/Standard?*', route => route.fulfill({ json: [{ id: ids[0], kind: 'Standard', sequence: 1,
    drawingNumber: material.materialCode, name: material.name, specification: material.specification, brand: material.brand,
    quantity: 4, unit: '001', revision: 'W1', isComplete: true, source: 'FromDrawing',
    summaryItemIds: ids, summaryFingerprint: 'four-instances' }] }))
  await page.route('**/api/material-code/resolve', async route => {
    const selected = route.request().postDataJSON().bomItemIds as string[]
    requests.push(selected)
    await route.fulfill({ json: selected.map(id => ({ bomItemId: id, status: id === ids[0] ? 'Verified' : 'CodeNotFound',
      material: id === ids[0] ? material : null, candidates: [], application: null,
      issues: id === ids[0] ? [] : ['料号不存在于料品主档'] })) })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /标准件/ }).click()
  await expect(page.getByRole('button', { name: '查看问题详情：料号不存在', exact: true })).toBeVisible()
  await page.locator('.pdm-bom-table').getByRole('checkbox', { name: '选择物料', exact: true }).check()
  await page.getByRole('button', { name: '核对料号', exact: true }).click()
  await expect(page.getByText(/已核对 4 行.*需人工维护 3 项/).first()).toBeVisible()
  expect(requests.at(-1)).toEqual(ids)
  await expect(page.locator('.pdm-bom-table').getByRole('checkbox', { name: '选择物料', exact: true })).not.toBeChecked()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).toContain('UPTON-PLM')
  await page.screenshot({ path: join(tmpdir(), 'standard-summary-material-check.png') })
  expectNoRuntimeErrors(errors)
})

test('unsaved new standard rows report unknown codes in check results and issue cells', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await page.addInitScript(() => Object.defineProperty(window.crypto, 'randomUUID', { value: undefined, configurable: true }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/boms/Standard?*', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-code/validate', async route => {
    const { items } = route.request().postDataJSON()
    await route.fulfill({ json: items.map((item: { id: string }) => ({ bomItemId: item.id, status: 'CodeNotFound',
      material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'] })) })
  })
  await page.route('**/api/materials/matches?*', route => route.fulfill({ json: [] }))
  await page.goto('/', { timeout: 90_000 })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /标准件/ }).click()
  for (const [index, code] of ['01030000968', '01030000666'].entries()) {
    await page.locator('tr.is-quick-entry').getByLabel('物料名称', { exact: true }).fill(`测试${index + 1}`)
    await page.locator('tr.is-quick-entry').getByLabel('物料名称', { exact: true }).press('Tab')
    await page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByLabel('物料编码', { exact: true }).fill(code)
  }
  await page.getByRole('button', { name: '核对料号', exact: true }).click()
  await expect(page.getByText(/已核对 2 行.*需人工维护 2 项/).first()).toBeVisible()
  for (const input of await page.locator('tbody tr:not(.is-quick-entry)').getByLabel('物料编码', { exact: true }).all()) await expect(input).toHaveValue('')
  for (const input of await page.locator('.pdm-bom-table').getByRole('checkbox', { name: '选择物料', exact: true }).all()) await expect(input).not.toBeChecked()
  await page.screenshot({ path: testInfo.outputPath('unsaved-codes-checked.png') })
  expectNoRuntimeErrors(errors)
})

test('electrical BOM exposes code verification and application actions', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/boms/Electrical**', route => route.fulfill({ json: [{ id: 'electrical-code', kind: 'Electrical', sequence: 1,
    drawingNumber: 'INVALID-ELECTRICAL', name: '电气模块', specification: 'FX20', brand: '品牌', quantity: 1, unit: '001', revision: 'W1', isComplete: true }] }))
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [{ bomItemId: 'electrical-code', status: 'CodeNotFound', material: null, candidates: [], issues: ['料号不存在于料品主档'] }] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /电气件/ }).click()
  await page.locator('.pdm-bom-table').getByRole('checkbox', { name: '选择物料', exact: true }).check()
  await page.getByRole('button', { name: '核对料号', exact: true }).click()
  await expect(page.locator('.pdm-bom-table')).not.toContainText('INVALID-ELECTRICAL')
  await expect(page.locator('.pdm-bom-table').getByRole('button', { name: '申请料号', exact: true })).toBeVisible()
  const operations = page.locator('.pdm-bom-operation-menu')
  await operations.getByText('更多操作', { exact: true }).click()
  await expect(page.locator('.pdm-bom-selection-actions').getByRole('button', { name: '申请料号', exact: true })).toBeDisabled()
  await operations.getByText('更多操作', { exact: true }).press('Escape')
  await page.locator('.pdm-bom-table').getByRole('checkbox', { name: '选择物料', exact: true }).check()
  await operations.getByText('更多操作', { exact: true }).click()
  await expect(page.locator('.pdm-bom-selection-actions').getByRole('button', { name: '申请料号', exact: true })).toBeEnabled()
  await page.screenshot({ path: testInfo.outputPath('electrical-material-code-actions.png') })
  expectNoRuntimeErrors(errors)
})

test('manual unknown standard code is detected and a rejected save keeps the edit', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/boms/Standard?*', async route => {
    if (route.request().method() === 'PUT') {
      await route.fulfill({ status: 400, json: { message: '料号不存在于料品主档：01021812461。本次BOM未保存。' } })
      return
    }
    await route.fulfill({ json: [{ id: 'manual-invalid', kind: 'Standard', sequence: 1, drawingNumber: '01021812460', name: '手动新增', specification: 'MODEL', brand: 'TEST',
      quantity: 1, unit: '001', revision: 'W1', isComplete: true, source: 'Manual', summaryItemIds: ['manual-invalid'], summaryFingerprint: 'snapshot' }] })
  })
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [{ bomItemId: 'manual-invalid', status: 'CodeNotFound', material: null, candidates: [], application: null, issues: ['料号不存在于料品主档'] }] }))
  await page.route('**/api/materials/matches?*', route => route.fulfill({ json: [] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /标准件/ }).click()
  await expect(page.getByRole('button', { name: '查看问题详情：料号不存在', exact: true })).toBeVisible()
  const row = page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first()
  await row.getByRole('button', { name: '编辑物料编码', exact: true }).click()
  await row.getByLabel('内联编辑物料编码').fill('01021812461')
  await row.getByLabel('内联编辑物料编码').press('Enter')
  await expect(page.getByRole('button', { name: /保存BOM/ })).toBeEnabled()
  await page.getByRole('button', { name: /保存BOM/ }).click()
  await expect(page.getByText(/本次BOM未保存/).first()).toBeVisible()
  await expect(row.getByRole('button', { name: '编辑物料编码', exact: true })).toHaveText('01021812461')
  await page.screenshot({ path: testInfo.outputPath('manual-code-rejected.png') })
  expectNoRuntimeErrors(errors)
})

test('material master exits a stalled query with a timeout message', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/api/materials/page**', () => {})
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  const spinner = page.locator('.material-table-shell').getByText('正在加载料品…',{exact:true})
  await expect(spinner).toBeVisible()
  await expect(spinner).toHaveCount(0, { timeout: 18_000 })
  await expect(page.getByText('料品主档查询超时，请重试或缩小查询范围。', { exact: true }).first()).toBeVisible()
  expectNoRuntimeErrors(errors)
})

test('material master shares duplicate queries and keeps the latest search result', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const queries: string[] = []
  let finishOld!: () => void
  await page.route('**/api/materials/page**', async route => {
    const query = new URL(route.request().url()).searchParams.get('query') || ''
    queries.push(query)
    if (query === '慢查询') await new Promise<void>(resolve => { finishOld = resolve })
    await route.fulfill({ json: { items: [{ id: 'responsive-material', materialCode: '01020015047',
      name: query === '慢查询' ? '迟到的旧结果' : query ? '精确料号查询结果' : '首屏料品',
      kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'ADN-16-50-A-P-A', brand: 'FESTO',
      approvalStatus: 'Approved', syncStatus: 'Succeeded', createdAt: '2026-10-08T01:00:00Z',
      updatedAt: '2026-10-08T01:00:00Z', referenceCount: 0 }], total: 1, page: 1, pageSize: 50 } }).catch(() => {})
  })
  await page.setViewportSize({ width: 1920, height: 1000 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await expect(page.locator('.material-table')).toContainText('首屏料品')
  expect(queries.filter(query => !query)).toHaveLength(1)
  const search = page.locator('.material-toolbar__search input')
  await search.fill('慢查询')
  await page.locator('.material-toolbar__search-button').click()
  await expect.poll(() => queries.filter(query => query === '慢查询').length).toBe(1)
  await expect(page.locator('.material-toolbar__search-button')).toBeDisabled()
  await search.press('Enter')
  await search.fill('01020015047')
  await page.locator('.material-toolbar__search-button').click()
  await expect(page.locator('.material-table')).toContainText('精确料号查询结果')
  finishOld()
  expect(queries.filter(query => query === '慢查询')).toHaveLength(1)
  await expect(page.locator('.material-table')).not.toContainText('迟到的旧结果')
  await expect(page.getByText('正在查询料品主档')).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).toBe('UPTON-PLM')
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('material-latest-query.png'), fullPage: false })
})

test('material badge matches ordinary pending work and stays clear after refresh over LAN HTTP', async ({ page }) => {
  await page.route('**/api/materials/notification-permission',route=>route.fulfill({json:{enabled:true}}))
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/api/workbench*', route => route.fulfill({ json: { views: [], view: 'manager', projects: [], risks: [] } }))
  let ordinaryStatus = ''
  let includeNonstandardTask = false
  const syncUrls: string[] = []
  const header = { id: 'automatic-header', materialId: 'header-material', bomHeaderKind: 'Standard', operation: 'Create', status: 'Failed', materialCode: 'P-HEADER', createdAt: '2026-10-23T00:00:00Z', updatedAt: '2026-10-23T00:00:00Z' }
  await page.route('**/api/material-sync-tasks*', route => {
    syncUrls.push(route.request().url())
    return route.fulfill({ json: [header, ...(ordinaryStatus ? [{ ...header, id: 'ordinary', materialId: 'ordinary-material', bomHeaderKind: null,
      materialCode: '01020001', materialName: '待处理普通料品', status: ordinaryStatus, lastError: '请重新同步', payloadJson: '[]' }] : []), ...(includeNonstandardTask ? [{ ...header,
      id: 'nonstandard', materialId: 'nonstandard-material', bomHeaderKind: null, materialKind: 'NonStandard',
      materialCode: '02041000292', materialName: '下机架', status: 'PreviewReady', payloadJson: '{}' }] : [])] })
  })
  await page.route('**/api/material-code/applications*', route => route.fulfill({ json: [{ id: 'header-application', projectId, materialId: 'header-material',
    applicationType: 'BomHeader', bomHeaderKind: 'Standard', status: 'Pending', workflowState: 'PendingApproval', canDecide: true, requestedBy: 'admin', requestedAt: '2026-10-23T00:00:00Z' }] }))
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', {name:'账号'}).fill('admin')
  await login.getByRole('textbox', {name:'密码'}).fill('correct-password')
  await login.getByRole('button', {name:'登录',exact:true}).click()
  const sidebar = page.locator('.pdm-sidebar')
  const materialNav = sidebar.getByRole('button', {name:/料品管理/})
  await expect(materialNav).toBeVisible()
  await expect(materialNav.locator('em')).toHaveCount(0)
  await materialNav.click()
  await page.getByRole('tab', {name:/料号审批/}).click()
  const workflow = page.getByLabel('料号审批与U9C同步', {exact:true})
  await expect(workflow.locator('tbody')).not.toContainText('P-HEADER')
  await expect(materialNav.locator('em')).toHaveCount(0)
  await sidebar.getByRole('button', {name:/我的待办/}).click()
  await expect(materialNav.locator('em')).toHaveCount(0)
  ordinaryStatus = 'Failed'
  await materialNav.click()
  await sidebar.getByRole('button', {name:/我的待办/}).click()
  await expect(materialNav.locator('em')).toHaveText('1')
  await materialNav.click()
  await page.getByRole('button', {name:'刷新料号审批',exact:true}).click()
  await expect(workflow).toContainText('待处理普通料品')
  await expect(materialNav.locator('em')).toHaveText('1')
  ordinaryStatus = 'Succeeded'
  await page.getByRole('button', {name:'刷新料号审批',exact:true}).click()
  await expect(workflow).not.toContainText('待处理普通料品')
  await expect(materialNav.locator('em')).toHaveCount(0)
  await sidebar.getByRole('button', {name:/我的待办/}).click()
  await expect(materialNav.locator('em')).toHaveCount(0)
  await materialNav.click()
  ordinaryStatus = 'Failed'
  includeNonstandardTask = true
  await page.getByRole('button', {name:'刷新料号审批',exact:true}).click()
  await expect(workflow).toContainText('待处理普通料品')
  await expect(workflow).not.toContainText('下机架')
  await expect(materialNav.locator('em')).toHaveText('2')
  await workflow.getByRole('row', { name: /待处理普通料品/ }).locator('label.el-checkbox').click()
  await expect(workflow.getByRole('button', { name: /批量同步/ })).toBeEnabled()
  await page.getByRole('tab', { name: '非标件审批 1', exact: true }).click()
  const nonstandard = page.getByLabel('非标件料号审批与U9C同步', { exact: true })
  await expect(nonstandard).toContainText('下机架')
  await expect(nonstandard).not.toContainText('待处理普通料品')
  await expect(nonstandard.getByRole('button', { name: /批量同步/ })).toBeDisabled()
  await page.screenshot({path:join(tmpdir(),'pdm-material-badge-consistency.png'),animations:'disabled'})
  await page.getByRole('tab', { name: '当前处理 1', exact: true }).click()
  await expect(workflow.getByRole('button', { name: /批量同步/ })).toBeDisabled()
  expect(syncUrls.length).toBeGreaterThan(3)
  expect(syncUrls.every(url => url.includes('ordinaryOnly=true'))).toBe(true)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('material master loads and searches without waiting for background approvals', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  let approvalRequests = 0
  await page.route('**/api/material-code/applications', () => { approvalRequests++ })
  const queries: string[] = []
  await page.route('**/api/materials/page**', async route => {
    const query = new URL(route.request().url()).searchParams.get('query') || ''
    queries.push(query)
    await route.fulfill({ json: { items: [{ id: 'fast-material', materialCode: '01020001', name: query ? '搜索结果气缸' : '首屏气缸',
      kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', specification: 'MDBB32', brand: 'SMC',
      approvalStatus: 'Approved', syncStatus: 'Succeeded', createdAt: '2026-10-08T01:00:00Z', updatedAt: '2026-10-08T01:00:00Z', referenceCount: 0 }], total: 1, page: 1, pageSize: 50 } })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await expect(page.locator('.material-table')).toContainText('首屏气缸')
  await expect(page.getByText('正在加载料品数据')).toHaveCount(0)
  await page.locator('.material-toolbar__search input').fill('MDBB32')
  await page.locator('.material-toolbar__search-button').click()
  await expect(page.locator('.material-table')).toContainText('搜索结果气缸')
  expect(queries).toContain('MDBB32')
  expect(approvalRequests).toBe(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('material-responsive-search.png'), fullPage: false })
})

test('material more actions stay clickable when the toolbar wraps', async ({ page }) => {
  await page.setViewportSize({ width: 780, height: 495 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true }).click()
  const menu = page.locator('.material-toolbar .pdm-more-actions')
  await menu.locator('summary').click()
  // 滚动区域会裁掉按钮左半边，仅判断可见不足以验证能否操作。
  await menu.getByRole('button', { name: '批量导入' }).click({ position: { x: 12, y: 12 }, timeout: 5000 })
  await expect(page.getByRole('dialog').first()).toBeVisible()
  await expect(menu).not.toHaveAttribute('open', '')
})

test('administrator can select one archived material and open the reactivate confirmation', async ({ page }, testInfo) => {
  const consoleErrors: string[] = []
  const failedResponses: string[] = []
  page.on('console', message => {
    if (message.type() === 'error') consoleErrors.push(message.text())
  })
  page.on('response', response => {
    if (response.status() >= 400) failedResponses.push(`${response.status()} ${response.url()}`)
  })
  await page.setViewportSize({ width: 956, height: 1114 })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('admin')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()
  await page.waitForLoadState('networkidle')
  const materialNav = page.getByRole('button', { name: '料品管理', exact: true })
  await expect(materialNav).toBeVisible()
  await materialNav.click()
  await expect(materialNav).toHaveAttribute('aria-current', 'page')
  await expect(page.getByRole('tab', { name: '料品主档', exact: true })).toBeVisible()

  await page.getByText('显示已停用', { exact: true }).click()
  const archivedRow = page.locator('.material-table tbody tr').filter({ hasText: '01021000001' })
  await expect(archivedRow).toHaveCount(1)
  await archivedRow.locator('label.el-checkbox').click()

  const toolbar = page.locator('.material-toolbar')
  await toolbar.locator('.pdm-more-actions summary').click()
  await expect(page.getByRole('button', { name: '启用', exact: true })).toBeEnabled()
  await expect(page.getByRole('button', { name: '停用', exact: true })).toBeDisabled()
  const toolbarLayout = await toolbar.evaluate(element => ({
    clientWidth: element.clientWidth,
    scrollWidth: element.scrollWidth,
  }))
  expect(toolbarLayout.scrollWidth).toBeLessThanOrEqual(toolbarLayout.clientWidth)

  await page.getByRole('button', { name: '启用', exact: true }).click()
  await expect(page.getByRole('dialog')).toContainText('启用料品')
  await expect(page.getByRole('dialog')).toContainText('保留原料号、审批状态和历史记录')
  await page.screenshot({ path: testInfo.outputPath('material-reactivation-confirmation.png'), fullPage: false })
  await page.getByRole('dialog').getByRole('button', { name: '取消', exact: true }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect({ consoleErrors, failedResponses }).toEqual({ consoleErrors: [], failedResponses: [] })
})

for (const rejected of [false, true]) {
  test(`PLM material authority preserves intent and ${rejected ? 'retries U9 failure' : 'confirms U9 success'}`, async ({ page }, testInfo) => {
    let archived = true
    let syncStatus = 'Succeeded'
    let requests = 0
    let complete!: () => void
    const pending = new Promise<void>(resolve => { complete = resolve })
    const errors: string[] = []
    page.on('pageerror', error => errors.push(error.message))
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
    const material = () => ({
      id: 'material-archived', materialCode: '01021000001', name: '启用同步测试', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
      specification: 'TEST-001', brand: 'UPTON', approvalStatus: 'Approved', categoryCode: '0102', u9CategoryCode: '0102',
      u9ItemId: 'u9-existing', u9ItemCode: '01021000001', syncStatus, createdBy: 'admin', createdAt: '2026-09-01T01:00:00Z',
      updatedBy: 'admin', updatedAt: '2026-09-03T01:00:00Z', rowVersion: archived ? 3 : 4, isArchived: archived,
      u9SyncConfirmed: true, sourceSystem: 'U9C', masterOwner: archived ? 'U9C' : 'Pdm', referenceCount: 0,
    })
    await page.route('**/api/materials/page**', route => route.fulfill({ json: { items: [material()], total: 1, page: 1, pageSize: 50 } }))
    await page.route('**/api/projects/*/contact-information', route => route.fulfill({ json: { information: { entries: [], salesPeople: '', presalesPeople: '', rowVersion: 0 }, customerName: '', canEdit: false } }))
    await page.route('**/api/projects/*/nameplate', route => route.fulfill({ json: { nameplate: { enabled: false }, canEdit: false } }))
    await page.route('**/api/projects/*/budget/assessments', route => route.fulfill({ json: [] }))
    await page.route('**/api/materials/material-archived/reactivate?**', async route => {
      requests++
      expect(route.request().method()).toBe('POST')
      expect(new URL(route.request().url()).searchParams.get('expectedRowVersion')).toBe('3')
      await pending
      archived = false
      syncStatus = 'PreviewReady'
      return route.fulfill({ json: material() })
    })
    await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html></html>' }))
    await page.setViewportSize({ width: 1959, height: 1080 })
    await page.goto('/')
    await expect(page).toHaveTitle('UPTON-PLM')
    expect(new URL(page.url()).hostname).toBe('192.168.2.8')
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号' }).fill('admin')
    await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()
    await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()
    await page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true }).click()
    await page.getByText('显示已停用', { exact: true }).click()
    const row = page.locator('.material-table tbody tr').filter({ hasText: '01021000001' })
    await row.locator('label.el-checkbox').click()
    const toolbar = page.locator('.material-toolbar')
    await toolbar.locator('details.pdm-more-actions > summary').click()
    const enable = toolbar.getByRole('button', { name: '启用', exact: true, includeHidden: true })
    await enable.click()
    const dialog = page.getByRole('dialog')
    await expect(dialog).toContainText('按PLM决定自动同步启用U9C并回查确认')
    await dialog.getByRole('button', { name: '确认启用', exact: true }).click()
    await expect.poll(() => requests).toBe(1)
    await expect(enable).toBeDisabled()
    await expect(row).toContainText('已停用')
    complete()
    await expect(page.locator('.pdm-global-status__text')).toHaveText('PLM料品已启用，U9C启用待同步；请查看同步结果')
    await expect(row).not.toContainText('已停用')
    await expect(row).toContainText('待同步')
    syncStatus = rejected ? 'Failed' : 'Succeeded'
    if (rejected) {
      await expect(row).toContainText('重试同步', { timeout: 15_000 })
      await expect(row).toContainText('已批准')
      await page.route('**/api/material-sync-tasks?**', route => route.fulfill({ json: [{ id: 'availability-task', materialId: 'material-archived', materialCode: '01021000001', operation: 'SetAvailability', status: 'Failed' }] }))
      await page.route('**/api/material-sync-tasks/availability-task/execute', route => {
        syncStatus = 'Succeeded'
        return route.fulfill({ json: { material: material(), completed: true, message: 'PLM启用决定已同步U9C并回查确认' } })
      })
      await page.screenshot({ path: testInfo.outputPath('plm-active-u9-failed.png'), fullPage: false })
      await row.getByRole('button', { name: '重试同步', exact: true }).click()
      await expect(page.getByRole('dialog')).toContainText('PLM已生效的变更')
      await page.getByRole('dialog').getByRole('button', { name: '确认同步', exact: true }).click()
      await expect(row).toContainText('已同步', { timeout: 15_000 })
    } else {
      await expect(row).toContainText('已同步', { timeout: 15_000 })
      await expect(row).not.toContainText('已停用')
      await expect(row).toContainText('已批准')
    }
    expect(requests).toBe(1)
    expectNoRuntimeErrors(errors)
    await expect(dialog).toBeHidden()
    await expect(page.locator('vite-error-overlay')).toHaveCount(0)
    await page.screenshot({ path: testInfo.outputPath(`plm-authority-${rejected ? 'retry-success' : 'success'}.png`), fullPage: false })
  })
}

test('administrator can configure category approval rules and 0204 defaults to no review', async ({ page }, testInfo) => {
  const categories = [
    { code: '0102', name: '机械外购件', parentCode: null, pdmKind: 'Standard', defaultSupplyMode: 'Purchase', allowCreate: true, isVisible: true, isActive: true, numberPrefix: '0102', sequenceLength: 7, counterScope: '0102', sortOrder: 1, updatedBy: 'admin', updatedAt: '2026-09-01T01:00:00Z', rowVersion: 1 },
    { code: '0204', name: '非标机加件', parentCode: null, pdmKind: 'NonStandard', defaultSupplyMode: 'Manufacture', allowCreate: true, isVisible: true, isActive: true, numberPrefix: '0204', sequenceLength: 7, counterScope: '0204', sortOrder: 2, updatedBy: 'admin', updatedAt: '2026-09-01T01:00:00Z', rowVersion: 1 },
  ]
  const approvalRules = [
    { categoryCode: '0102', requiresApproval: true },
    { categoryCode: '0204', requiresApproval: false },
  ]
  let savedRules: typeof approvalRules | null = null
  await page.route('**/api/material-categories?*', route => route.fulfill({ json: categories }))
  await page.route('**/api/material-approval-rules', route => {
    if (route.request().method() === 'PUT') {
      savedRules = (route.request().postDataJSON() as { rules: typeof approvalRules }).rules
      return route.fulfill({ json: savedRules })
    }
    return route.fulfill({ json: approvalRules })
  })
  await page.route('**/api/material-duplicate-rules', route => route.fulfill({ json: [
    { categoryCode: '0102', fields: ['Specification', 'Brand'] },
    { categoryCode: '0204', fields: ['Specification', 'Material'] },
  ] }))

  const consoleErrors: string[] = []
  page.on('pageerror', error => consoleErrors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()) })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await page.getByRole('tab', { name: '取号设置', exact: true }).click()

  const settings = page.getByLabel('料品查重与审核规则设置')
  await expect(settings).toBeVisible()
  await expect(settings).toContainText('全局查重规则（按分类配置字段）')
  await expect(settings).toContainText('分类不参与查重')
  const nonStandardRule = settings.locator('.material-duplicate-rule-row').filter({ hasText: '0204 非标机加件' })
  await expect(nonStandardRule).toContainText('免审核')
  await expect(nonStandardRule.getByRole('switch')).not.toBeChecked()
  await settings.getByRole('button', { name: '保存规则', exact: true }).click()
  await expect.poll(() => savedRules).toEqual(approvalRules)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(consoleErrors).toEqual([])
  await page.screenshot({ path: testInfo.outputPath('material-approval-rules.png'), fullPage: false })
})

test('retired notification settings stay absent and production flow cards and tag close retain their native layout', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  const flowNodes = defaultProductionFlow(), packingId = flowNodes.find(node => node.post === 'Packing')!.id
  const roles = [{ role: 'manager', name: '机加主管' }, { role: 'worker', name: '机加人员' }]
  const catalog = { companyId: 'org-ks', rowVersion: 1, flowMode: 'DepartmentHandover', flowNodes, controlRoleCodes: [], labelWidthMm: 60, labelHeightMm: 40,
    workstations: [{ id: 'packing', name: '包装标签工位', resourceGroup: '', isActive: true }],
    bindings: roles.map((role, index) => ({ id: `binding-${index}`, flowNodeId: packingId, post: 'Packing', subjectType: 'Role', subject: role.role, workstationIds: ['packing'], isActive: true })) }
  let saved: typeof catalog | null = null
  const errors: string[] = [], legacyRequests: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  page.on('request', request => { if (request.url().includes('/settings/release-notifications')) legacyRequests.push(request.url()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/auth/login', route => route.fulfill({ json: { accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z', username: 'scan-maintainer', displayName: '扫码维护人员', role: 'ProductionViewer', roles: ['scan-maintainer'], permissions: ['production.scan.manage'], activeCompanyId: 'org-ks', primaryCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司', accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }] } }))
  await page.route('**/api/production-tracking/scan-settings/options', route => route.fulfill({ json: { users: [], roles } }))
  await page.route('**/api/production-tracking/scan-settings', route => {
    if (route.request().method() === 'PUT') saved = route.request().postDataJSON()
    return route.fulfill({ json: saved || catalog })
  })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '系统设置', exact: true }).click()
  await expect(page.getByRole('navigation', { name: '系统管理功能' }).getByRole('button')).toHaveText(['生产设置', '系统信息'])
  await expect(page.getByRole('button', { name: '发布通知', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: '生产设置', exact: true }).click()
  const panel = page.getByLabel('生产设置', { exact: true })
  await expect(panel.locator('.production-scan-settings__node')).toHaveCount(7)
  const metrics = await panel.locator('.production-scan-settings__node').evaluateAll(nodes => nodes.map(node => ({ width: node.getBoundingClientRect().width, height: node.getBoundingClientRect().height, size: (node as HTMLElement).dataset.pdmButtonSize, kind: (node as HTMLElement).dataset.pdmButtonKind })))
  for (const metric of metrics) { expect(metric.width).toBeGreaterThan(180); expect(metric.height).toBeGreaterThanOrEqual(60); expect(metric.size).toBeUndefined(); expect(metric.kind).toBeUndefined() }
  await expect(panel.locator('.production-scan-settings__trace')).toHaveText(/资源组追溯/)
  const editor = panel.locator('.production-scan-settings__editor')
  const close = editor.locator('.el-tag__close').first()
  await expect(close).toBeVisible()
  expect(await close.evaluate(node => { const s = getComputedStyle(node); return { border: s.borderTopWidth, outline: s.outlineStyle, shadow: s.boxShadow, kind: (node as HTMLElement).dataset.pdmButtonKind } })).toEqual({ border: '0px', outline: 'none', shadow: 'none', kind: undefined })
  await page.mouse.move(950, 60)
  await page.screenshot({ path: testInfo.outputPath('production-flow-restored.png'), fullPage: false })
  await close.click()
  await expect(editor.locator('.el-select').first().getByText('机加主管', { exact: true })).toHaveCount(0)
  await expect(editor.locator('.el-select').first().getByText('机加人员', { exact: true })).toBeVisible()
  await panel.getByRole('button', { name: '保存扫码配置', exact: true }).click()
  await expect.poll(() => saved?.bindings.length).toBe(1)
  await panel.getByRole('button', { name: '流程控制与标签', exact: true }).click()
  await expect(panel.getByLabel('流程控制与标签', { exact: true })).toContainText('权限中心 → 制造中心 → 发布跟踪')
  await expect(panel.getByLabel('流程管理授权角色', { exact: true })).toHaveCount(0)
  expect(saved).not.toHaveProperty('controlRoleCodes')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(legacyRequests).toEqual([])
  expectNoRuntimeErrors(errors)
})

test('brand catalog maintains names and material editor selects registered brands only', async ({ page }, testInfo) => {
  test.setTimeout(90000)
  await mockPlanCompanionPanels(page)
  const errors: string[] = [], writes: any[] = []
  page.on('pageerror', error => errors.push(error.message))
  let brands = [{ id: 'upton', name: 'UPTON', isActive: true, rowVersion: 1, previousNames: [] as string[] }, ...Array.from({ length: 124 }, (_, index) => ({ id: `brand-${index + 1}`, name: `Brand-${String(index + 1).padStart(3, '0')}`, isActive: true, rowVersion: 1, previousNames: [`旧品牌${index + 1}`] }))]
  await page.route('**/api/material-brands**', route => {
    const request = route.request()
    if (request.method() === 'GET') return route.fulfill({ json: brands })
    const body = request.postDataJSON(); writes.push({ method: request.method(), body })
    if (request.method() === 'POST') brands.push({ id: 'created-brand', ...body, rowVersion: 1, previousNames: [] })
    else brands = brands.map(brand => brand.id === 'created-brand' ? { ...brand, ...body, rowVersion: brand.rowVersion + 1, previousNames: [brand.name] } : brand)
    return route.fulfill({ json: brands.find(brand => brand.id === 'created-brand') })
  })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true }).click()
  await page.getByRole('tab', { name: '料品主档', exact: true }).click()
  await page.getByRole('button', { name: '品牌库', exact: true }).click()
  const library = page.getByRole('dialog', { name: '品牌库', exact: true })
  await expect(library).toContainText('UPTON')
  const pager = library.getByLabel('品牌库分页', { exact: true }), tableRows = library.locator('.el-table__body-wrapper tbody tr')
  await expect(tableRows).toHaveCount(50); await expect(pager).toContainText('125')
  await pager.getByRole('button', { name: '下一页', exact: true }).click(); await expect(tableRows.first()).toContainText('Brand-050')
  await pager.getByRole('button', { name: '下一页', exact: true }).click(); await expect(tableRows).toHaveCount(25)
  await pager.locator('.el-select__wrapper').click(); await page.getByRole('option', { name: /100.*页/ }).click()
  await expect(tableRows).toHaveCount(100); await expect(tableRows.first()).toContainText('UPTON')
  await page.screenshot({ path: testInfo.outputPath('brand-pagination-100.png') })
  await pager.getByRole('button', { name: '下一页', exact: true }).click(); await expect(tableRows).toHaveCount(25)
  const search = library.getByLabel('搜索品牌', { exact: true })
  await search.fill('  旧品牌124  '); await expect(tableRows).toHaveCount(1); await expect(tableRows.first()).toContainText('Brand-124')
  await expect(pager.getByRole('button', { name: '上一页', exact: true })).toBeDisabled()
  await search.fill(''); await expect(tableRows).toHaveCount(100); await expect(tableRows.first()).toContainText('UPTON')
  await search.fill('QA-新品牌'); await expect(tableRows).toHaveCount(0)
  await library.getByLabel('品牌名称', { exact: true }).fill('QA-新品牌')
  await library.getByRole('button', { name: '新增品牌', exact: true }).click()
  const row = library.getByRole('row').filter({ hasText: 'QA-新品牌' })
  await row.getByRole('button', { name: '编辑', exact: true }).click()
  await library.getByLabel('品牌名称', { exact: true }).fill('QA-规范品牌')
  await library.getByRole('button', { name: '保存品牌', exact: true }).click()
  await expect(library).toContainText('QA-规范品牌'); await expect(library).toContainText('QA-新品牌')
  await page.screenshot({ path: testInfo.outputPath('brand-catalog.png') })
  await library.getByRole('button', { name: '关闭', exact: true }).click(); await expect(library).not.toBeVisible()
  await page.getByRole('button', { name: '新增料品', exact: true }).click()
  const editor = page.locator('.el-dialog:visible').last()
  const input = editor.getByRole('combobox', { name: '品牌', exact: true })
  await input.click(); await input.fill('QA-规范')
  await page.getByRole('option', { name: 'QA-规范品牌', exact: true }).click()
  await input.click(); await input.fill('库外任意品牌')
  await expect(page.getByRole('option', { name: '库外任意品牌', exact: true })).toHaveCount(0)
  await page.keyboard.press('Escape')
  expect(writes.map(write => write.method)).toEqual(['POST', 'PUT'])
  expect(writes[1].body.rowVersion).toBe(1)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('shared relation editor publishes main ranges together, fold icons are frameless and project list paginates', async ({ page }, testInfo) => {
  test.setTimeout(120000)
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-10-31', startDate: '2026-10-31', username: 'admin', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', scopes: ['company'], projects: [], risks: [], updatedAt: '' } }))
  const category = { id: 'shared-category', name: '机械标准件', parentId: null, isActive: true, sortOrder: 1 }
  const material = (id: string, code: string, name: string) => ({ id, materialCode: code, name, specification: name, brand: 'UPTON', remark: '', approvalStatus: 'Approved', isArchived: false, u9SyncConfirmed: true, kind: 'Standard', supplyMode: 'Purchase', unitCode: '001', rowVersion: 1, syncStatus: 'Succeeded', model3DAttachmentCount: 0, documentAttachmentCount: 0 })
  const a = { ...material('main-a', 'UKIT-000004', 'HMI组件'), specification: 'UTJ-12-0001' }, b = material('main-b', 'MAIN-B', 'M6x20螺钉'), c = material('main-c', 'MAIN-C', 'M6x25螺钉'), occupied = material('occupied', 'OCCUPIED', '已配置主料'), part = material('washer', 'WASHER-M6', 'M6平垫圈')
  const materials = [a, b, c, occupied, part], byId = new Map(materials.map(value => [value.id, value]))
  const classified = new Set([a.id, c.id, occupied.id])
  const mains = (ids: string[]) => ids.map(id => { const value = byId.get(id)!; return { isEngineeringKit: id === a.id, materialId: id, materialCode: value.materialCode, materialName: value.name, specification: value.specification, brand: value.brand, remark: value.remark, standardLibraryCategories: classified.has(id) ? [category] : [] } })
  let shared: any = null, publishedCount = 0, savedBodies: any[] = []
  const existing: any = { id: 'existing', mainMaterialId: occupied.id, mainMaterialCode: occupied.materialCode, mainMaterialName: occupied.name, name: '已占用配置', isArchived: false, rowVersion: 1, updatedAt: '2026-10-31T01:00:00Z', standardLibraryCategories: [category], publishedRevision: { id: 'existing-v1', version: 1, mainMaterials: mains([occupied.id]), groups: [] }, draftRevision: null }
  const decorate = (value: any, draft: boolean) => { const result = structuredClone(value); if (!draft) result.draftRevision = null; for (const revision of [result.draftRevision, result.publishedRevision].filter(Boolean)) revision.mainMaterials = mains(revision.mainMaterials.map((main: any) => main.materialId)); result.mainMaterials = (result.draftRevision || result.publishedRevision).mainMaterials; result.publishedMainMaterials = result.publishedRevision?.mainMaterials || []; result.standardLibraryCategories = result.mainMaterials.some((main: any) => main.standardLibraryCategories.length) ? [category] : []; return result }
  await page.route('**/api/material-relations/categories', route => route.fulfill({ json: [category] }))
  await page.route('**/api/material-relations/materials/*/categories', route => { const id = new URL(route.request().url()).pathname.split('/').at(-2)!; if (route.request().method() === 'PUT') classified.add(id); return route.fulfill({ json: classified.has(id) ? [category] : [] }) })
  await page.route('**/api/material-relations/main-options**', route => { const query = new URL(route.request().url()).searchParams.get('query')?.toLowerCase() || ''; return route.fulfill({ json: mains(materials.filter(value => [value.materialCode, value.name, value.specification].some(text => text.toLowerCase().includes(query))).map(value => value.id)) }) })
  await page.route('**/api/materials?**', route => { const query = new URL(route.request().url()).searchParams.get('query')?.toLowerCase() || ''; return route.fulfill({ json: materials.filter(value => [value.materialCode, value.name, value.specification].some(text => text.toLowerCase().includes(query))) }) })
  await page.route('**/api/materials/page**', route => route.fulfill({ json: { items: materials, total: materials.length, page: 1, pageSize: 50 } }))
  await page.route('**/api/material-relations/templates**', route => {
    const url = new URL(route.request().url()), method = route.request().method()
    if (method === 'GET') return route.fulfill({ json: [existing, ...(shared ? [shared] : [])].filter(value => url.searchParams.get('includeDraft') === 'true' || value.publishedRevision).map(value => decorate(value, url.searchParams.get('includeDraft') === 'true')) })
    const body = route.request().postDataJSON()
    if (url.pathname.endsWith('/publish')) { expect(body.expectedRowVersion).toBe(shared.draftRevision.rowVersion); shared.publishedRevision = { ...structuredClone(shared.draftRevision), state: 'Published', rowVersion: shared.draftRevision.rowVersion + 1 }; shared.draftRevision = null; shared.rowVersion++; publishedCount++; return route.fulfill({ json: decorate(shared, true) }) }
    savedBodies.push(body)
    const version = shared?.draftRevision?.version || (shared?.publishedRevision?.version || 0) + 1
    shared = { ...(shared || { id: 'shared', mainMaterialId: body.mainMaterialIds[0], mainMaterialCode: a.materialCode, mainMaterialName: a.name, isArchived: false, publishedRevision: null, rowVersion: 0 }), name: body.name, updatedAt: new Date().toISOString(), rowVersion: (shared?.rowVersion || 0) + 1,
      draftRevision: { id: `shared-v${version}`, version, state: 'Draft', changeNote: body.changeNote, rowVersion: (shared?.draftRevision?.rowVersion || 0) + 1, mainMaterials: mains(body.mainMaterialIds), groups: body.groups.map((group: any, index: number) => ({ ...group, id: `group-${version}-${index}`, options: group.options.map((option: any, optionIndex: number) => ({ ...option, id: `option-${version}-${optionIndex}`, materialCode: byId.get(option.materialId)!.materialCode, materialName: byId.get(option.materialId)!.name, unitCode: '001', materialKind: 'Standard' })) })) } }
    return route.fulfill({ json: decorate(shared, true) })
  })
  const projects = Array.from({ length: 75 }, (_, index) => ({ id: index === 0 ? projectId : `paged-${index}`, code: index === 0 ? 'P999999' : `P${700000 + index}`, name: `分页项目${index}`, owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, primaryProjectManager: 'admin', collaborativeProjectManagers: [], designers: [], responsibleUsers: [], serialNumbers: [], quantity: 1, organizationId: 'org-ks', projectTypeCode: 'P', canReadContent: true }))
  await page.route('**/api/projects', route => route.fulfill({ json: projects }))
  await page.setViewportSize({ width: 1959, height: 1080 }); await page.goto('/'); await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM'); await login.getByRole('textbox', { name: '账号' }).fill('admin'); await login.getByRole('textbox', { name: '密码' }).fill('correct-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true }).click(); await page.getByRole('tab', { name: '关联配置', exact: true }).click()
  const directory = page.getByLabel('关联配置汇总', { exact: true }); await directory.getByRole('button', { name: '新增配置', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '新增关联配置', exact: true }), editor = dialog.getByLabel('关联物料', { exact: true })
  await expect(editor.getByRole('table', { name: '共享配置主物料' })).toBeVisible(); await expect(dialog.getByRole('button', { name: '开始配置', exact: true })).toHaveCount(0)
  const selectMain = async (code: string) => { await editor.locator('.material-relation-main-add-row .el-select__wrapper').click(); await editor.getByRole('combobox', { name: '新增主物料', exact: true }).fill(code); const popper = page.locator('.material-relation-main-popper:visible'); await popper.getByRole('option').filter({ hasText: code }).click(); await editor.getByText('配置名称', { exact: true }).click() }
  await selectMain(a.specification); await selectMain(b.materialCode)
  await editor.getByLabel('关联配置名称', { exact: true }).fill('M6系列通用垫圈')
  await editor.getByRole('button', { name: '添加配件组', exact: true }).click(); await editor.getByLabel('分类名称（必填）', { exact: true }).fill('通用垫圈')
  await editor.getByRole('combobox', { name: '新增候选配件', exact: true }).fill(part.materialCode); await page.locator('.material-relation-material-popper:visible').getByRole('option').filter({ hasText: part.materialCode }).click()
  await expect(editor.locator('.material-relation-main-add-row')).toHaveCount(1)
  await expect(editor.locator('.material-relation-option-row.is-quick-entry')).toHaveCount(1)
  await editor.locator('.material-relation-option-row:not(.is-quick-entry)').getByRole('spinbutton').fill('2'); await editor.getByText('配置名称', { exact: true }).click()
  await editor.getByRole('button', { name: '保存修改', exact: true }).click(); await expect.poll(() => savedBodies.length).toBe(1); expect(savedBodies[0].mainMaterialIds).toEqual([a.id, b.id])
  await expect(editor.getByRole('button', { name: '发布生效', exact: true })).toBeDisabled()
  await expect(editor.locator('.el-loading-mask:visible')).toHaveCount(0)
  const bRow = editor.getByRole('row').filter({ hasText: b.materialCode })
  const categoryLine = bRow.getByLabel('关联配置继承分类', { exact: true })
  const categoryLayout = await categoryLine.evaluate(element => {
    const label = element.querySelector('span')!.getBoundingClientRect(), select = element.querySelector('.el-select')!.getBoundingClientRect(), button = element.querySelector('button')!.getBoundingClientRect()
    return { wrap: getComputedStyle(element).flexWrap, centers: [label.y + label.height / 2, select.y + select.height / 2, button.y + button.height / 2],
      controlsRight: Math.max(label.right, select.right, button.right), cellRight: element.parentElement!.getBoundingClientRect().right }
  })
  expect(categoryLayout.wrap).toBe('nowrap')
  expect(Math.max(...categoryLayout.centers) - Math.min(...categoryLayout.centers)).toBeLessThan(2)
  expect(categoryLayout.controlsRight).toBeLessThanOrEqual(categoryLayout.cellRight)
  await page.screenshot({ path: testInfo.outputPath('relation-inline-add-and-single-line-category.png'), fullPage: false })
  await page.setViewportSize({ width: 1000, height: 900 })
  expect(await page.locator('body').evaluate(element => element.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('relation-inline-add-narrow.png'), fullPage: false })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await bRow.getByRole('combobox', { name: '补选标准物料分类', exact: true }).click(); await page.locator('.el-select__popper:visible').getByRole('treeitem').filter({ hasText: category.name }).getByText(category.name, { exact: true }).click(); await bRow.getByRole('button', { name: '保存分类', exact: true }).click()
  await expect(editor.getByRole('button', { name: '发布生效', exact: true })).toBeEnabled(); await editor.getByRole('button', { name: '发布生效', exact: true }).click(); await page.getByRole('button', { name: '确认发布', exact: true }).click(); await expect.poll(() => publishedCount).toBe(1)
  await selectMain(c.materialCode); await editor.getByRole('button', { name: `移除主料 ${a.materialCode}`, exact: true }).click(); await editor.getByRole('button', { name: '保存修改', exact: true }).click(); await expect.poll(() => savedBodies.length).toBe(2)
  expect(shared.publishedRevision.mainMaterials.map((main: any) => main.materialId)).toEqual([a.id, b.id]); expect(shared.draftRevision.mainMaterials.map((main: any) => main.materialId)).toEqual([b.id, c.id])
  await expect(editor.getByRole('button', { name: '发布生效', exact: true })).toBeEnabled(); await expect(editor.locator('.el-loading-mask:visible')).toHaveCount(0)
  await page.mouse.move(1400, 70); await page.screenshot({ path: testInfo.outputPath('shared-main-range-draft.png'), fullPage: false })
  await expect(editor.getByRole('button', { name: '发布生效', exact: true })).toBeEnabled(); await editor.getByRole('button', { name: '发布生效', exact: true }).click(); await page.getByRole('button', { name: '确认发布', exact: true }).click(); await expect.poll(() => publishedCount).toBe(2); expect(shared.publishedRevision.mainMaterials.map((main: any) => main.materialId)).toEqual([b.id, c.id])
  await dialog.locator('.el-dialog__headerbtn').click(); await directory.getByPlaceholder('搜索编码、名称、规格、品牌、分类或配置名称').fill(c.materialCode)
  const fold = directory.locator('button.el-table__expand-icon').first(); await expect(fold).toHaveAttribute('data-pdm-fold-control', 'true'); await fold.hover(); await fold.focus()
  expect(await fold.evaluate(element => { const style = getComputedStyle(element); return [style.borderTopWidth, style.outlineStyle, style.boxShadow] })).toEqual(['0px', 'none', 'none'])
  expect((await fold.boundingBox())!.width).toBeLessThanOrEqual(32); await fold.press('Enter'); await expect(directory.getByLabel(`关联配置 ${b.materialCode} 的配件明细`, { exact: true })).toBeVisible()
  await page.mouse.move(1300, 75); await page.screenshot({ path: testInfo.outputPath('shared-main-published-frameless-fold.png'), fullPage: false })
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click(); await page.getByRole('tab', { name: '立项信息', exact: true }).click()
  const list = page.getByLabel('项目列表', { exact: true }), pager = list.getByLabel('项目列表分页', { exact: true })
  await expect(list.locator('tbody tr')).toHaveCount(50); await expect(list.locator('.pdm-project-collapse-action')).toHaveAttribute('data-pdm-fold-control', 'true'); await page.screenshot({ path: testInfo.outputPath('project-list-pagination-default50.png'), fullPage: false }); await pager.getByRole('button', { name: '下一页', exact: true }).click(); await expect(list.locator('tbody tr')).toHaveCount(25)
  await pager.locator('.el-select__wrapper').click(); await page.getByRole('option', { name: /100.*页/ }).click(); await expect(list.locator('tbody tr')).toHaveCount(75)
  await list.getByLabel('搜索项目', { exact: true }).fill('P700074'); await list.getByLabel('搜索项目', { exact: true }).press('Enter'); await expect(list.locator('tbody tr')).toHaveCount(1)
  await page.mouse.move(1300, 75); await page.screenshot({ path: testInfo.outputPath('project-list-pagination.png'), fullPage: false }); await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('relations and kits share standard categories and relation codes expand contents', async ({ page }, testInfo) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/work-hours**', route => route.fulfill({ json: { today: '2026-10-31', startDate: '2026-10-31', username: 'admin', scope: '当前公司', people: [], projects: [], sheets: [], compliance: [] } }))
  const root = { id: 'category-root', name: '机械标准件', parentId: null, sortOrder: 1, isActive: true }
  const child = { ...root, id: 'category-child', name: '安装附件', parentId: root.id }
  const main = { id: 'relation-main', materialCode: '01021000002', name: '弹垫 Φ5', specification: 'Φ5', brand: 'UPTON', approvalStatus: 'Approved', isArchived: false }
  const revision = { id: 'published', version: 1, groups: [{ id: 'group', name: '安装件', isRequired: true, selectionMode: 0, minSelection: 1, maxSelection: 1, options: [{ id: 'option', materialCode: '01021000006', materialName: '安装螺栓', specification: 'M6', brand: 'UPTON', unitCode: '001', quantityMode: 0, quantityPerSet: 2 }] }] }
  const relation = { id: 'relation-template', mainMaterialId: main.id, mainMaterialCode: main.materialCode, mainMaterialName: main.name, name: '主料配件', updatedAt: '2026-10-30T09:00:00Z', standardLibraryCategories: [child], publishedRevision: revision, draftRevision: null }
  const kit = { id: 'kit-category', code: 'UTJ-01-001', name: '安装套件', model: 'INSTALL', brand: 'UPTON', currentReleasedRevisionId: 'kit-release', revisions: [{ id: 'kit-release', versionNumber: 1, state: 'Released', standardLibraryCategoryId: child.id, components: [{ materialCode: '01021000006', materialName: '安装螺栓', quantity: 2, unit: '001' }] }] }
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/material-relations/templates**', route => route.fulfill({ json: [relation, { ...relation, id: 'unclassified', mainMaterialCode: '01021000007', standardLibraryCategories: [] }] }))
  await page.route('**/api/material-relations/categories', route => route.fulfill({ json: [root, child] }))
  await page.route('**/api/materials?**', route => route.fulfill({ json: [main] }))
  await page.route('**/api/engineering-kits?**', route => route.fulfill({ json: [kit] }))
  await page.route('**/api/standard-library/categories**', route => route.fulfill({ json: [root, child] }))
  await page.route('**/api/standard-library/materials?**', route => route.fulfill({ json: { items: [{ material: { ...main, unitCode: '001', model3DAttachmentCount: 0, documentAttachmentCount: 0 }, categories: [child], coverImage: null, relation }], total: 1, page: 1, pageSize: 50 } }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await page.getByRole('button', { name: '展开料品分类', exact: true }).click()
  const classificationMetrics = async (selector: string) => page.locator(selector).evaluate(element => {
    const style = getComputedStyle(element), row = element.querySelector('.el-tree-node__content')!, all = element.querySelector('.standard-library__all')!, icon = element.querySelector('.standard-library__category-label svg')!
    return { width: element.getBoundingClientRect().width, padding: style.padding, fontSize: style.fontSize, border: style.borderLeftWidth, rowHeight: row.getBoundingClientRect().height, rowFont: getComputedStyle(row).fontSize, allPadding: getComputedStyle(all).padding, iconWidth: icon.getBoundingClientRect().width }
  })
  await expect(page.locator('.material-category-nav .el-tree-node__content').first()).toBeVisible()
  const mainMetrics = await classificationMetrics('.material-category-nav')
  await page.screenshot({ path: testInfo.outputPath('master-classification-shared-style.png'), fullPage: false })
  await page.getByRole('tab', { name: '关联配置', exact: true }).click()
  const directory = page.getByLabel('关联配置汇总', { exact: true })
  await expect(directory.getByText('未分类（待补选）', { exact: true })).toBeVisible()
  await directory.getByRole('treeitem').filter({ hasText: '机械标准件' }).getByText('机械标准件', { exact: true }).click()
  await expect(directory.getByRole('cell', { name: '01021000007', exact: true })).toHaveCount(0)
  await directory.getByRole('button', { name: '展开当前行', exact: true }).first().click()
  await expect(directory.getByRole('cell', { name: '安装螺栓', exact: true })).toBeVisible()
  await expect(directory.getByRole('cell', { name: 'V1', exact: true }).first()).toBeVisible()
  const relationMetrics = await classificationMetrics('.material-relation-directory .pdm-category-sidebar')
  await page.screenshot({ path: testInfo.outputPath('relation-classification-expanded.png'), fullPage: false })
  await directory.getByRole('button', { name: '收起当前行', exact: true }).first().click()
  await page.getByRole('tab', { name: '料品套件', exact: true }).click()
  const kits = page.getByLabel('料品套件', { exact: true })
  await kits.getByRole('treeitem').filter({ hasText: '机械标准件' }).getByText('机械标准件', { exact: true }).click()
  await expect(kits.getByRole('row').filter({hasText:'UTJ-01-001'}).getByRole('button', { name: '展开当前行', exact: true })).toBeVisible()
  const kitMetrics = await classificationMetrics('.engineering-kit-library .pdm-category-sidebar')
  await page.screenshot({ path: testInfo.outputPath('kit-classification-shared-style.png'), fullPage: false })
  await kits.getByRole('treeitem').filter({ hasText: '未分类' }).click()
  await expect(kits.getByText('暂无套件', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: '标准物料', exact: true }).click()
  await expect(page.locator('.standard-library .el-tree-node__content').first()).toBeVisible()
  const standardMetrics = await classificationMetrics('.standard-library .pdm-category-sidebar')
  expect(mainMetrics).toEqual(standardMetrics)
  expect(relationMetrics).toEqual(standardMetrics)
  expect(kitMetrics).toEqual(standardMetrics)
  await page.screenshot({ path: testInfo.outputPath('standard-classification-shared-style.png'), fullPage: false })
  await page.getByRole('button', { name: '查看 01021000002 的关联配置', exact: true }).click()
  await expect(page.getByRole('dialog', { name: '已生效关联配置', exact: true }).getByRole('cell', { name: '安装螺栓', exact: true })).toBeVisible()
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('material relation editor keeps confirmed columns inside the dialog and saves selection advice', async ({ page }, testInfo) => {
  await page.route('**/api/material-relations/materials/*/categories', route => route.fulfill({ json: [] }))
  const mainMaterial = {
    id: 'relation-main', materialCode: '01021000002', name: '弹垫 Φ5', kind: 'Standard', supplyMode: 'Purchase', unitCode: '001',
    specification: '弹垫 Φ5', material: null, remark: '主物料备注', brand: 'MITSUBISHI', surfaceTreatment: null, weight: null, weightUnit: null,
    approvalStatus: 'Approved', approvedBy: 'admin', approvedAt: '2026-09-01T01:00:00Z', categoryCode: '0102', u9CategoryCode: '0102',
    u9ItemId: null, u9ItemCode: null, syncStatus: 'Succeeded', createdBy: 'admin', createdAt: '2026-09-01T01:00:00Z',
    updatedBy: 'admin', updatedAt: '2026-09-16T01:00:00Z', rowVersion: 3, isArchived: false, archivedBy: null,
    archivedAt: null, u9SyncConfirmed: true, sourceSystem: 'Pdm', masterOwner: 'Pdm', referenceCount: 0,
  }
  const optionMaterial = {
    ...mainMaterial,
    id: 'relation-option', materialCode: '01021000006', name: '弹垫 Φ6', specification: 'MR-J3-40A', brand: 'YASKAWA', remark: '候选备注', rowVersion: 2,
  }
  const relation = {
    id: 'relation-template', mainMaterialId: mainMaterial.id, mainMaterialCode: mainMaterial.materialCode, mainMaterialName: mainMaterial.name,
    name: `${mainMaterial.materialCode}关联物料`, isArchived: false, updatedBy: 'admin', updatedAt: '2026-09-16T01:00:00Z', rowVersion: 2,
    publishedRevision: null,
    draftRevision: {
      id: 'relation-revision', version: 1, state: 'Draft', changeNote: '', createdBy: 'admin', createdAt: '2026-09-16T01:00:00Z',
      publishedBy: null, publishedAt: null, rowVersion: 1,
      groups: [{
        id: 'relation-group', name: '安装件', isRequired: true, selectionMode: 'Single', minSelection: 1, maxSelection: 1,
        autoSelectUnique: false, sortOrder: 1,
        options: [{
          id: 'relation-option-row', materialId: optionMaterial.id, materialCode: optionMaterial.materialCode, materialName: optionMaterial.name,
          materialKind: 'Standard', unitCode: '001', quantityMode: 'PerMainQuantity', quantityPerSet: 1, isDefault: true, sortOrder: 1,
          selectionAdvice: '优先用于高速工位',
        }],
      }],
    },
  }
  let searchedByModel = false
  let savedBody: Record<string, unknown> | null = null
  await page.route('**/api/materials/page**', route => route.fulfill({ json: { items: [mainMaterial], total: 1, page: 1, pageSize: 50 } }))
  await page.route(/^http:\/\/(?:127\.0\.0\.1:\d+|192\.168\.2\.8:\d+)\/api\/materials(?:\?.*)?$/, route => {
    const query = new URL(route.request().url()).searchParams.get('query') ?? ''
    if (query.includes('MR-J3')) searchedByModel = true
    return route.fulfill({ json: query && !optionMaterial.specification.includes(query) ? [] : [mainMaterial, optionMaterial] })
  })
  await page.route('**/api/material-relations/templates**', async route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: [relation] })
    return route.fallback()
  })
  await page.route('**/api/material-relations/templates/relation-template/draft', async route => {
    savedBody = route.request().postDataJSON() as Record<string, unknown>
    return route.fulfill({ json: relation })
  })
  await page.route('**/api/materials/relation-main/attachments', route => route.fulfill({ json: [] }))
  await page.route('**/api/material-relations/categories', route => route.fulfill({json:[]}))
  await page.route('**/api/material-relations/main-options**', route => route.fulfill({json:[]}))

  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.addInitScript(() => { window.setInterval = (() => 0) as unknown as typeof window.setInterval })
  await page.setViewportSize({ width: 1236, height: 1114 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()
  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await page.getByRole('button', { name: `查看 ${mainMaterial.materialCode} 的关联物料` }).click()

  const dialog = page.getByRole('dialog', { name: '料品明细' })
  const editor = dialog.getByLabel('关联物料')
  await expect(editor).toBeVisible()
  await expect(editor.locator('.material-relation-main-table')).toContainText('MITSUBISHI')
  await expect(editor.locator('.material-relation-help')).toHaveCount(0)
  await expect(editor.getByRole('columnheader', { name: '标准物料分类', exact: true })).toBeVisible()
  await expect(editor.locator('.material-relation-option-head span')).toHaveText([
    '料号', '名称', '型号', '品牌', '备注', '选型建议', '数量计算', '每套数量', '优先推荐', '操作',
  ])
  await expect(editor.locator('.material-relation-option-row:not(.is-quick-entry)')).toContainText('YASKAWA')
  const optionTableLayout = await editor.locator('.material-relation-option-table').evaluate(element => ({
    clientWidth: element.clientWidth,
    scrollWidth: element.scrollWidth,
  }))
  expect(optionTableLayout.scrollWidth).toBeLessThanOrEqual(optionTableLayout.clientWidth)

  const materialSearch = editor.locator('.material-relation-option-row .el-select input').first()
  await materialSearch.fill('MR-J3')
  await expect.poll(() => searchedByModel).toBe(true)
  await page.keyboard.press('Escape')
  await editor.getByRole('textbox', { name: '选型建议', exact: true }).fill('高速工位优先，低速工位可替代')
  await editor.getByRole('button', { name: '保存修改', exact: true }).click()
  await expect.poll(() => savedBody).not.toBeNull()
  expect(savedBody).toMatchObject({
    groups: [{ options: [{ selectionAdvice: '高速工位优先，低速工位可替代' }] }],
  })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: testInfo.outputPath('material-relation-editor-confirmed-layout.png'), fullPage: false })
})

test('engineer can read a material rejection reason without approval controls', async ({ page }, testInfo) => {
  materialCodeApplications = [{
    id: 'application-rejected', projectId, bomItemId: 'bom-standard-1', bomHeaderKind: 'Standard', applicationType: 'StandardBomItem',
    status: 'Rejected', requestedBy: 'engineer', requestedAt: '2026-09-04T01:00:00Z', decidedBy: 'standardizer',
    decidedAt: '2026-09-04T02:00:00Z', decisionComment: '型号资料不完整', materialId: null, materialCode: null, rowVersion: 4,
    applicationName: '标准紧固件', projectCode: 'PRJ-REAL-001', projectName: '真实装配项目', categoryCode: '0102',
    specification: 'M8', brand: 'UPTON', remark: null, workflowState: 'Rejected',
  }]
  const consoleErrors: string[] = []
  const failedResponses: string[] = []
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()) })
  page.on('response', response => { if (response.status() >= 400) failedResponses.push(`${response.status()} ${response.url()}`) })

  await page.setViewportSize({ width: 1440, height: 900 })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('engineer')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '料品管理', exact: true })).toBeVisible()

  await page.getByRole('button', { name: '料品管理', exact: true }).click()
  await page.getByRole('tab', { name: /料号审批/ }).click()
  await page.getByRole('tab', { name: /审批\/同步历史/ }).click()
  const history = page.getByLabel('料号审批与U9C同步历史')
  await expect(history).toContainText('已退回')
  await expect(history).toContainText('说明')
  await expect(history).toContainText('型号资料不完整')
  await expect(history.getByRole('button', { name: '批准', exact: true })).toHaveCount(0)
  await expect(history.getByRole('button', { name: '退回', exact: true })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('engineer-material-rejection-history.png'), fullPage: false })
  expect({ consoleErrors, failedResponses }).toEqual({ consoleErrors: [], failedResponses: [] })
})

for (const state of ['PendingApproval', 'Effective']) {
  test(`BOM automatic validation rows appear in ${state} plans over LAN HTTP`, async ({ page }) => {
    const source = { materialId: 'material-a', materialCode: 'CYL-A', name: '气缸' }
    const row = { id: 'row-bom', catalogItemId: 'item-bom', categoryName: '气动', validationContent: '气缸行程检查',
      informationSource: '内部评审', sortOrder: 1 }
    const plan = { id: 'plan-bom', projectId, revisionNumber: 1, state, items: [row], approvalTasks: [], attachments: [],
      rowVersion: 3, createdBy: 'engineer', updatedBy: 'BOM自动关联', createdAt: '2026-12-01T01:00:00Z', updatedAt: '2026-12-01T01:10:00Z',
      bomRequirements: [{ catalogItemId: row.catalogItemId, categoryName: row.categoryName, content: row.validationContent,
        informationSource: row.informationSource, materials: [source] }] }
    await page.route('**/api/validation-plan-summaries', route => route.fulfill({ json: {
      plans: [{ id: plan.id, projectId, revisionNumber: plan.revisionNumber, state, itemCount: 1, approvalTasks: [], attachments: [], updatedAt: plan.updatedAt, rowVersion: plan.rowVersion }],
      deniedProjectIds: [],
    } }))
    await page.route(`**/api/projects/${projectId}/validation-plan`, route => {
      if (route.request().method() !== 'PUT') return route.fulfill({ json: plan })
      const changes = route.request().postDataJSON()
      expect(changes.expectedRowVersion).toBe(plan.rowVersion)
      expect(changes.items[0].validationContent).toBe('人工确认行程')
      expect(changes.items[1].id).toBe(row.id)
      return route.fulfill({ json: { ...plan, rowVersion: 4, items: [{ ...changes.items[0], id: 'manual' }, row] } })
    })
    await page.route('**/api/validation-check-catalog', route => route.fulfill({ json: { categories: [], items: [] } }))
    await page.route('**/api/validation-plans/plan-bom/execution-records', route => route.fulfill({ json: [] }))
    await page.goto('/')
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号' }).fill('engineer')
    await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()
    await enterProject(page)
    await page.getByRole('button', { name: '质量', exact: true }).click()
    await page.locator('.validation-plan-summary__table tbody tr').first().click()
    const match = page.locator('.validation-plan__table tbody tr').filter({ hasText: row.validationContent })
    await expect(match).toHaveCount(1)
    await match.getByText('来源料品（1）').click()
    await expect(match.getByText('CYL-A · 气缸')).toBeVisible()
    await expect(page.getByRole('button', { name: '选择追加' })).toHaveCount(0)
    await match.getByRole('button', { name: '添加自定义项' }).click()
    await page.getByPlaceholder('请输入验证内容').fill('人工确认行程')
    const saved = page.waitForResponse(r => r.request().method() === 'PUT' && r.url().endsWith('/validation-plan'))
    await page.getByRole('button', { name: '保存', exact: true }).click()
    await saved
    await expect(page.getByPlaceholder('请输入验证内容')).toHaveValue('人工确认行程')
    await expect(page.getByRole('button', { name: '提交审批' })).toHaveCount(0)
  })
}

test('quality lists use two batched reads and keep saved validation plans visible when acceptance fails', async ({ page }, testInfo) => {
  const root = { id: projectId, code: 'PRJ-REAL-001', name: '质量测试主项目', canReadContent: true, isActive: true,
    organizationId: 'org-ks', owner: 'engineer', stage: '进行中', projectTypeCode: 'P', rootProjectId: projectId, vaultLocation: 'C:\\PDM\\QA', releaseLocation: 'C:\\PDM\\QA',
    quantity: 1, serialNumbers: [], effectiveProjectPermissions: ['project.content.view', 'project.content.write', 'project.tab.validation-plan.view'] }
  const children = Array.from({ length: 31 }, (_, index) => ({
    ...root, id: `quality-child-${index}`, code: `PRJ-REAL-001-${index + 1}`, name: `质量测试子项目 ${index + 1}`,
    parentProjectId: projectId, rootProjectId: projectId, canReadContent: index !== 30,
  }))
  const projects = [root, ...children]
  await page.route('**/api/projects', route => route.fulfill({ json: projects }))
  await page.route(/\/api\/projects\/[^/?]+$/, route => {
    const match = projects.find(project => project.id === new URL(route.request().url()).pathname.split('/').at(-1))
    return match ? route.fulfill({ json: match }) : route.fallback()
  })
  const validation = { id: 'saved-validation', projectId, revisionNumber: 2, state: 'Effective', itemCount: 48,
    approvalTasks: [], attachments: [], updatedAt: '2026-12-01T10:00:00Z', rowVersion: 3 }
  const summaryRequests: { path: string; projectIds: string[] }[] = []
  const otherQualityReads: string[] = []
  const snapshotReads: string[] = []
  let measuring = false
  let allowAcceptance = false
  for (const scope of ['', '/quality']) {
    await page.route(`**/api${scope}/validation-plan-summaries`, route => {
      if (measuring) summaryRequests.push({ path: scope, projectIds: route.request().postDataJSON().projectIds })
      if (scope && !allowAcceptance) return route.fulfill({ status: 503, json: { message: '质量验收列表暂时无法读取，请重试。' } })
      return route.fulfill({ json: { plans: [validation], deniedProjectIds: scope ? [] : [children[0]!.id] } })
    })
  }
  page.on('request', request => {
    const url = new URL(request.url())
    if (!measuring) return
    if (url.pathname.endsWith('/validation-plan') && url.searchParams.get('snapshot') === 'true') snapshotReads.push(url.pathname)
    else if (/\/(?:validation-plan|quality-inspections|quality-upload-access)$/.test(url.pathname)) otherQualityReads.push(url.pathname)
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001', exact: true }).click()
  measuring = true
  const started = performance.now()
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '质量', exact: true }).click()
  const validationPanel = page.getByLabel('项目验证计划', { exact: true })
  const acceptancePanel = page.getByLabel('项目质量验收', { exact: true })
  await expect(validationPanel.locator('tbody tr')).toHaveCount(projects.length)
  await expect(validationPanel.locator('tbody tr').first()).toContainText('已生效')
  await expect(validationPanel.locator('tbody tr').first()).toContainText('48')
  await expect(acceptancePanel.getByRole('button', { name: '重试读取计划 PRJ-REAL-001', exact: true })).toBeEnabled()
  const familyRequests = summaryRequests.filter(request => request.projectIds.length > 1)
  expect(familyRequests.map(request => request.projectIds.length)).toEqual([31, 31])
  expect(summaryRequests.every(request => !request.projectIds.includes(children[30]!.id))).toBe(true)
  expect(otherQualityReads.filter(path => !path.endsWith('/quality-upload-access'))).toEqual([])
  expect(otherQualityReads.filter(path => path.endsWith('/quality-upload-access')).length).toBeLessThanOrEqual(1)
  expect(new Set(snapshotReads).size).toBeLessThanOrEqual(1)
  expect(snapshotReads.every(path => path === `/api/projects/${projectId}/validation-plan`)).toBe(true)
  const denied = validationPanel.getByRole('button', { name: '查看计划 PRJ-REAL-001-1', exact: true })
  await expect(denied).toBeDisabled()
  console.log(`计划列表模拟接口，${projects.length} 个项目，项目族摘要 ${familyRequests.length} 次、当前项目快照 ${snapshotReads.length} 次、权限 ${otherQualityReads.length} 次，首屏 ${Math.round(performance.now() - started)}毫秒。`)
  await page.screenshot({ path: testInfo.outputPath('quality-plan-list-batched.png'), fullPage: false })
  allowAcceptance = true
  await acceptancePanel.getByRole('button', { name: '重试读取计划 PRJ-REAL-001', exact: true }).click()
  await expect(acceptancePanel.locator('tbody tr').first()).toContainText('已生效')
  expect(summaryRequests.filter(request => request.path === '/quality').at(-1)).toEqual({ path: '/quality', projectIds: [projectId] })
})

test('validation plan selector keeps selections across categories and skips completed category', async ({ page }) => {
  const categories = [
    { id: 'validation-category-complete', name: '定位工装', sortOrder: 10, isActive: true, itemCount: 1, referenceCount: 1, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
    { id: 'validation-category-second', name: '独立工装', sortOrder: 20, isActive: true, itemCount: 1, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
    { id: 'validation-category-third', name: '安全相关', sortOrder: 30, isActive: true, itemCount: 1, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
  ]
  const items = [
    { id: 'validation-item-complete', categoryId: categories[0]!.id, content: '定位销检查', defaultInformationSource: '内部评审', sortOrder: 10, isActive: true, referenceCount: 1, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
    { id: 'validation-item-second', categoryId: categories[1]!.id, content: '独立工装装配确认', defaultInformationSource: '内部评审', sortOrder: 10, isActive: true, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
    { id: 'validation-item-third', categoryId: categories[2]!.id, content: '安全门互锁确认', defaultInformationSource: '内部评审', sortOrder: 10, isActive: true, referenceCount: 0, createdBy: 'system', createdAt: '2026-09-09T00:00:00Z', updatedBy: 'system', updatedAt: '2026-09-09T00:00:00Z', rowVersion: 1 },
  ]
  const plan = {
    id: 'validation-plan-e2e', projectId, preparedBy: 'engineer', validationDate: '2026-09-14', revisionNumber: 1, state: 'Draft', approvalTasks: [], attachments: [],
    items: [{ id: 'validation-plan-row-existing', catalogCategoryId: categories[0]!.id, catalogItemId: items[0]!.id, categoryName: categories[0]!.name, validationContent: items[0]!.content, informationSource: '内部评审', validationDate: null, result: null, responsiblePerson: null, remark: null, sortOrder: 1 }],
    createdBy: 'engineer', createdAt: '2026-09-14T00:00:00Z', updatedBy: 'engineer', updatedAt: '2026-09-14T00:00:00Z', rowVersion: 1,
  }
  await page.route('**/api/validation-plan-summaries', route => route.fulfill({ json: {
    plans: [{ id: plan.id, projectId, revisionNumber: plan.revisionNumber, state: plan.state, itemCount: plan.items.length, approvalTasks: [], attachments: [], updatedAt: plan.updatedAt, rowVersion: plan.rowVersion }],
    deniedProjectIds: [],
  } }))
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z', resumeToken: 'e2e-resume-token', username: 'engineer', displayName: '真实工程师', role: 'Engineer',
    permissions: ['project.view', 'project.content.view', 'validation-plan.edit'], primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司', crossCompanyView: false,
    accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }],
  } }))
  await page.route('**/api/validation-check-catalog', route => route.fulfill({ json: { categories, items } }))
  let savedStandard: string | null = null
  await page.route(`**/api/projects/${projectId}/validation-plan`, route => {
    if (route.request().method() === 'PUT') {
      const request = route.request().postDataJSON() as { items: Array<{ validationStandard?: string | null }> }
      savedStandard = request.items[0]?.validationStandard ?? null
      return route.fulfill({ json: { ...plan, items: request.items.map((item, index) => ({ ...plan.items[index], ...item })) } })
    }
    return route.fulfill({ json: plan })
  })
  await page.route('**/api/validation-plans/validation-plan-e2e/execution-records', route => route.fulfill({ json: [] }))
  await page.route(`**/api/quality/projects/${projectId}/validation-plan`, route => route.fulfill({ json: null }))
  await page.route(`**/api/projects/${projectId}/quality-inspections`, route => route.fulfill({ json: [] }))
  const consoleErrors: string[] = []
  const failedResponses: string[] = []
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()) })
  page.on('response', response => { if (response.status() >= 400) failedResponses.push(response.url()) })

  await page.setViewportSize({ width: 1925, height: 1114 })
  await page.goto('/')
  const loginForm = page.getByLabel('登录PLM')
  await loginForm.getByRole('textbox', { name: '账号' }).fill('engineer')
  await loginForm.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await loginForm.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '质量', exact: true }).click()
  await page.locator('.validation-plan-summary__table tbody tr').first().click()
  await page.getByRole('button', { name: '选取内容' }).click()

  const dialog = page.getByRole('dialog', { name: '选择验证检查项' })
  const completeCategory = dialog.getByRole('button', { name: /定位工装/ })
  const secondCategory = dialog.getByRole('button', { name: /独立工装/ })
  const thirdCategory = dialog.getByRole('button', { name: /安全相关/ })
  await expect(completeCategory).toContainText('0')
  await expect(completeCategory).toHaveClass(/is-complete/)
  await expect(secondCategory).toHaveClass(/is-active/)
  await dialog.getByText('独立工装装配确认').click()
  await thirdCategory.click()
  await dialog.getByText('安全门互锁确认').click()
  await expect(dialog).toContainText('跨分类已选 2 项')
  await completeCategory.click()
  await expect(dialog).toContainText('该分类的 1 项已全部加入当前计划')
  await expect(dialog).toContainText('跨分类已选 2 项')
  await page.screenshot({ path: join(tmpdir(), 'uplm-validation-plan-multiselect-20260914.png'), fullPage: false })
  const addToPlan = dialog.getByRole('button', { name: '加入计划（2）' })
  await addToPlan.hover()
  await expect(addToPlan).toBeEnabled()
  await expect(addToPlan).toBeVisible()
  await addToPlan.click()
  await expect(dialog).toBeHidden()
  await page.waitForTimeout(400)
  await expect(page.locator('.validation-plan__table')).toContainText('独立工装装配确认')
  await expect(page.locator('.validation-plan__table')).toContainText('安全门互锁确认')
  await expect(page.locator('.validation-plan__table thead th')).toHaveText(['序号', '分类', '验证内容', '验证标准', '信息来源', '验证日期', '责任人', '结果', '审核人', '备注', '操作'])
  const standardInput = page.getByRole('textbox', { name: '第 1 行验证标准' })
  await expect(page.locator('.validation-plan__table thead th').nth(3)).toHaveCSS('text-align', 'center')
  await expect(standardInput).toHaveCSS('text-align', 'center')
  await standardInput.fill('定位偏差不超过 2 mm')
  await page.screenshot({ path: join(tmpdir(), 'uplm-validation-standard-20260923.png'), fullPage: false })
  await page.getByRole('button', { name: '保存', exact: true }).click()
  await expect(standardInput).toHaveValue('定位偏差不超过 2 mm')
  expect(savedStandard).toBe('定位偏差不超过 2 mm')
  expect(consoleErrors, JSON.stringify(failedResponses)).toEqual([])
})

test('manufacturing single download offers separate PDF and STEP files over LAN HTTP', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import')
    ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const summary = { releasePackageId: 'step-package', projectId, projectCode: 'STEP-QA', projectName: '制造下载验收', packageNumber: 'RP-STEP-QA',
    scope: 'NonStandardWithDrawing', publishedAt: '2026-11-06', status: '待生产接图', totalLines: 1, totalQuantity: 2,
    qualifiedLines: 0, issuedLines: 0, urgentLines: 0, priorityLines: 0, atRiskLines: 0, unplannedLines: 1 }
  const line = { id: 'line', materialKey: 'material', drawingNumber: 'D-001', name: '冻结模型', revision: 'A', unit: '个', requiredQuantity: 2, priority: 'Normal' }
  const drawing = { projectId, projectCode: 'STEP-QA', projectName: '制造下载验收', documentId: 'drawing', versionId: 'drawing-version',
    releasePackageId: summary.releasePackageId, releasePackageNumber: summary.packageNumber, drawingNumber: line.drawingNumber, model: 'D-001', name: line.name,
    revision: 'A', publishedAt: '2026-11-06', priority: 'Normal', isCurrent: true, pdfReady: true, legacyUnverified: false,
    bomQuantities: [{ materialKey: line.materialKey }], modelFiles: [{ documentId: 'model', versionId: 'frozen-source', drawingNumber: line.drawingNumber, name: line.name, revision: 'W1', stepReady: true }] }
  await page.route('**/api/production-tracking/status/releases/*', route => route.fulfill({ json: { rowVersion: 1, state: { ...summary, companyId: 'org-ks', lines: [line], lots: [], movements: [] } } }))
  await page.route('**/api/production-tracking/status/releases/*/external-suppliers*', route => route.fulfill({ json: { companyId: 'org-ks', suppliers: [], categories: [] } }))
  await page.route('**/api/production-tracking/capacity', route => route.fulfill({ json: { calendar: { rowVersion: 1, days: [] }, usage: [] } }))
  await page.route('**/api/production-tracking/projects*', route => route.fulfill({ json: [{ id: projectId, code: 'STEP-QA', name: summary.projectName, packages: [summary] }] }))
  await page.route('**/api/production-drawings?*', route => route.fulfill({ json: [drawing] }))
  const step = 'ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;'
  const pdf = '%PDF-1.7\n制造下载格式验收'
  const requests: string[] = []
  await page.route('**/api/production-drawings/drawing/versions/drawing-version/preview?*', route => {
    const query = new URL(route.request().url()).searchParams
    requests.push(query.toString())
    expect(query.get('releasePackageId')).toBe(summary.releasePackageId)
    const isStep = query.has('modelDocumentId')
    if (isStep) { expect(query.get('modelDocumentId')).toBe('model'); expect(query.get('modelVersionId')).toBe('frozen-source') }
    return route.fulfill({ contentType: isStep ? 'model/step' : 'application/pdf', body: isStep ? step : pdf })
  })
  await page.setViewportSize({ width: 1959, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  await page.locator('.production-workbench__package').first().click()
  await page.getByRole('button', { name: '下载图纸 D-001', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '正式图纸', exact: true })
  await expect(dialog.getByRole('button', { name: '下载 PDF', exact: true })).toBeVisible()
  await expect(dialog.getByRole('button', { name: '下载 STEP', exact: true })).toBeVisible()
  expect(requests).toEqual([])
  for (const [format, expected] of [['PDF', pdf], ['STEP', step]]) {
    const event = page.waitForEvent('download')
    await dialog.getByRole('button', { name: `下载 ${format}`, exact: true }).click()
    const download = await event
    expect(download.suggestedFilename()).toBe(`D-001.${format!.toLowerCase()}`)
    const { readFile } = await import('node:fs/promises')
    expect(await readFile((await download.path())!, 'utf8')).toBe(expected)
  }
  await page.screenshot({ path: join(tmpdir(), 'manufacturing-pdf-step-choice.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(await page.title()).toContain('UPTON-PLM')
  expectNoRuntimeErrors(errors)
})

test('production package search keeps filtering without summary totals over LAN HTTP', async ({ page }, testInfo) => {
  await page.route('**/api/production-drawings**', route => route.fulfill({json:[]}))
  await page.route('**/assets/melon-jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<!doctype html><title>登录背景占位</title>' }))
  await mockPlanCompanionPanels(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(`${message.text()} ${message.location().url}`) })
  const summary = (id: string, totalLines: number, totalQuantity: number, status = '待排产') => ({
    releasePackageId: id, projectId, projectCode: 'P001', projectName: '生产统计验收', packageNumber: id === 'one' ? 'RP-P700016-1-20261019-74194570' : `RP-${id}`,
    scope: 'NonStandardWithDrawing', publishedAt: '2026-10-19T00:00:00Z', status, totalLines, totalQuantity,
    qualifiedLines: 0, issuedLines: 0, urgentLines: 0, priorityLines: 0, atRiskLines: 0, unplannedLines: totalLines, firstRequiredOn: '2026-11-05',
  })
  const packages = [summary('one', 3, 30, '无新增生产需求'), summary('two', 2, 5.25, '待接收'), summary('three', 1, 0.75), summary('closed', 4, 12, '已完结')]
  await page.route('**/api/production-tracking/status/releases/*/external-suppliers*', route => route.fulfill({ json: { companyId: 'org-ks', suppliers: [], categories: [] } }))
  await page.route('**/api/production-tracking/capacity', route => route.fulfill({ json: { calendar: { rowVersion: 1, days: [] }, usage: [] } }))
  await page.route('**/api/production-tracking/projects*', route => route.fulfill({ json: [
    { id: projectId, code: 'P001', name: '生产统计验收', packages: packages.slice(0, 2) },
    { id: 'other-project', code: 'P002', name: '第二组', packages: packages.slice(2) },
  ] }))
  await page.route('**/api/production-tracking/status/releases/*', route => {
    const pathname = new URL(route.request().url()).pathname
    const current = packages.find(item => pathname.endsWith(item.releasePackageId))!
    return route.fulfill({ json: { rowVersion: 1, state: { ...current, companyId: 'org-ks', lots: [], movements: [],
      lines: Array.from({ length: current.totalLines }, (_, index) => ({ id: `line-${index}`, materialKey: `material-${index}`, drawingNumber: `D-${index}`,
        name: `物料${index + 1}`, revision: 'A', unit: Number.isInteger(current.totalQuantity / current.totalLines) ? '个' : '米', requiredQuantity: current.totalQuantity / current.totalLines, priority: 'Normal' })) } } })
  })
  await page.setViewportSize({ width: 1916, height: 1080 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  for (const tab of ['发布跟踪', '外协追溯', '自制追溯']) {
    await page.getByRole('button', { name: tab, exact: true }).click()
    await page.getByRole('combobox', { name: '发布包排序' }).selectOption('project')
    await expect(page.locator('.production-workbench__package')).toHaveCount(3)
    const tree = page.getByRole('complementary', { name: '项目与发布包', exact: true })
    const selectedProject = tree.locator('.production-workbench__project.selected')
    const selectedPackage = tree.locator('.production-workbench__package.selected')
    const selectedText = await selectedPackage.textContent()
    await expect(selectedProject).toHaveAttribute('aria-expanded', 'true')
    await selectedProject.focus()
    await selectedProject.press('Enter')
    await expect(selectedProject).toHaveAttribute('aria-expanded', 'false')
    await expect(selectedPackage).not.toBeVisible()
    await expect(selectedPackage).toHaveText(selectedText!)
    await selectedProject.click()
    await expect(selectedPackage).toBeVisible()
    const otherProject = tree.locator('.production-workbench__project:not(.selected)')
    if (await otherProject.getAttribute('aria-expanded') === 'false') await otherProject.click()
    await expect(otherProject).toHaveAttribute('aria-expanded', 'true')
    await expect(selectedPackage).toHaveText(selectedText!)
    await expect(selectedProject).toHaveAttribute('aria-expanded', 'true')
    if (tab === '发布跟踪') await tree.screenshot({ path: testInfo.outputPath('compact-release-tree-expanded.png') })
    await expect(tree.locator('.production-workbench__all-categories')).toHaveCount(0)
    await expect(tree.locator('.production-workbench__toggle-projects')).toBeVisible()
    const appearance = await page.locator('.production-workbench__tree').evaluate(element => ({
      unselected: [...element.querySelectorAll('.production-workbench__package:not(.selected)')].map(item => ({ border: getComputedStyle(item).borderLeftColor, borderWidth:getComputedStyle(item).borderLeftWidth, shadow: getComputedStyle(item).boxShadow }))
    }))
    expect(appearance.unselected.length).toBeGreaterThan(0)
    expect(appearance.unselected.every(item => (item.border === 'rgba(0, 0, 0, 0)' || item.borderWidth === '0px') && item.shadow === 'none')).toBe(true)
  }
  await page.getByRole('button', { name: '发布跟踪', exact: true }).click()
  await expect(page.getByLabel('筛选发布包统计', { exact: true })).toHaveCount(0)
  await page.getByLabel('发布包排序', { exact: true }).selectOption('published')
  const releaseCard = page.locator('.production-workbench__package').filter({ hasText: '20261019-74194570' })
  await expect(releaseCard.locator('.production-workbench__package-content > *')).toHaveCount(2)
  await expect(releaseCard.locator('.production-workbench__package-number strong')).toHaveText('P001')
  await expect(releaseCard.locator('.production-workbench__package-number strong')).toHaveCSS('font-weight', '700')
  const packageButtons = page.locator('.production-workbench__package')
  await expect(packageButtons).toHaveCount(3)
  const checkGeometry = async () => {
    const geometry = await page.locator('.production-workbench__tree-search').evaluate(element => {
      const row = element.getBoundingClientRect(), input = element.querySelector('input')!.getBoundingClientRect()
      return { inputWidth: input.width, fits: input.right <= row.right + 1, overflow: element.scrollWidth > element.clientWidth + 1 }
    })
    expect(geometry).toMatchObject({ fits: true, overflow: false })
    expect(geometry.inputWidth).toBeGreaterThan(35)
  }
  await checkGeometry()
  await page.screenshot({ path: join(tmpdir(), 'pdm-production-totals-desktop.png'), animations: 'disabled' })
  const search = page.getByLabel('搜索生产发布包', { exact: true })
  await search.fill('RP-two'); await expect(packageButtons).toHaveCount(1)
  await search.fill('P002'); await expect(packageButtons).toHaveCount(1)
  await page.getByRole('combobox', { name: '筛选生产状态' }).selectOption('待排产'); await expect(packageButtons).toHaveCount(1)
  await search.fill('无匹配结果'); await expect(packageButtons).toHaveCount(0)
  await search.fill(''); await page.getByRole('combobox', { name: '筛选生产状态' }).selectOption('')
  await expect(packageButtons).toHaveCount(3)
  await page.setViewportSize({ width: 1000, height: 900 }); await checkGeometry()
  expect(await page.locator('.production-workbench__tree').evaluate(element => element.scrollWidth <= element.clientWidth + 1)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'pdm-production-totals-narrow.png'), animations: 'disabled' })
  await page.setViewportSize({ width: 600, height: 900 }); await checkGeometry()
  await page.screenshot({ path: join(tmpdir(), 'pdm-production-totals-mobile.png'), animations: 'disabled' })
  expectNoRuntimeErrors(errors)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('manufacturing view-only tabs show records without exposing downloads or production actions', async ({ page }) => {
  await mockPlanCompanionPanels(page)
  await page.route('**/api/auth/login', route => route.fulfill({ json: {
    accessToken: 'e2e-readonly', expiresAt: '2099-01-01T00:00:00Z', username: 'engineer', displayName: '制造查看人员',
    role: 'Engineer', primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks',
    accessibleCompanies: [{ id: 'org-ks', code: '7', name: '测试公司' }],
    permissions: ['project.view', 'production.tracking.view', 'production.external.view', 'production.self.view',
      'production.capacity.view', 'production.execution.view', 'production.drawing.view', 'production.supplier.view'],
  } }))
  const drawing = {
    projectId, projectCode: 'P-RO', projectName: '仅查看验收', documentId: 'readonly-drawing', versionId: 'readonly-version',
    releasePackageId: 'readonly-release', releasePackageNumber: 'RP-READONLY', drawingNumber: 'READONLY-01', model: '测试型号',
    name: '生产图纸', revision: 'A', publishedAt: '2026-11-01T00:00:00Z', pdfReady: true, isCurrent: true, modelFiles: [],
  }
  const release = {
    projectId, projectCode: drawing.projectCode, projectName: drawing.projectName, releasePackageId: drawing.releasePackageId,
    packageNumber: drawing.releasePackageNumber, status: '待接收', totalLines: 1, qualifiedLines: 0, issuedLines: 0,
    unplannedLines: 0, publishedAt: drawing.publishedAt,
  }
  await page.route('**/api/production-tracking/projects*', route => route.fulfill({ json: [
    { id: projectId, code: drawing.projectCode, name: drawing.projectName, packages: [release] },
  ] }))
  await page.route('**/api/production-tracking/status/releases/**', route => route.fulfill({ json:
    new URL(route.request().url()).pathname.endsWith('/external-suppliers')
      ? { companyId: 'org-ks', suppliers: [], categories: [] }
      : { rowVersion: 1, state: { ...release, companyId: 'org-ks', scope: 'NonStandardWithDrawing', lines: [], lots: [], movements: [] } },
  }))
  await page.route('**/api/production-tracking/capacity', route => route.fulfill({ json: { calendar: { rowVersion: 1, days: [] }, usage: [] } }))
  await page.route('**/api/production-drawings*', route => route.fulfill({ json: [drawing] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  const tabs = page.getByRole('navigation', { name: '制造中心页签' })
  await expect(tabs.getByRole('button')).toHaveText(['发布跟踪', '外协追溯', '自制追溯', '产能分析', '生产执行', '图纸资料', '供应商库'])
  await expect(page.getByRole('button', { name: /下载本包|批量下载/ })).toHaveCount(0)
  await tabs.getByRole('button', { name: '产能分析', exact: true }).click()
  await expect(page.getByRole('heading', { name: '内部资源组产能' })).toBeVisible()
  await expect(page.getByRole('button', { name: '保存可用工时' })).toHaveCount(0)
  await tabs.getByRole('button', { name: '生产执行', exact: true }).click()
  await expect(page.getByRole('heading', { name: '生产执行记录' })).toBeVisible()
  await expect(page.getByText('RP-READONLY', { exact: true })).toBeVisible()
  await expect(page.locator('iframe[title="PDA移动扫码页面"]')).toHaveCount(0)
  await tabs.getByRole('button', { name: '图纸资料', exact: true }).click()
  const drawings = page.getByRole('region', { name: '生产图纸中心' })
  await drawings.getByRole('button', { name: /P-RO/ }).click()
  await drawings.getByRole('button', { name: /RP-READONLY/ }).click()
  await expect(drawings.getByText('READONLY-01', { exact: true })).toBeVisible()
  await drawings.getByRole('row').filter({ hasText: 'READONLY-01' }).click()
  await expect(drawings.getByRole('button', { name: /下载|保存调整/ })).toHaveCount(0)
})

test('production drawing pagination scrolls and selects the whole package', async ({ page }, testInfo) => {
  await page.route('**/api/production-tracking/projects', route => route.fulfill({ json: [] }))
  const items = Array.from({ length: 121 }, (_, index) => ({
    projectId, projectCode: 'P-121', projectName: '分页图纸项目', documentId: `doc-${index}`, versionId: `version-${index}`,
    releasePackageId: 'package-121', releasePackageNumber: 'RP-121', drawingNumber: `D-${String(index).padStart(3, '0')}`,
    name: '分页图纸', model: 'M-121', revision: 'A', publishedAt: '2026-10-09T00:00:00Z', priority: 'Normal',
    isCurrent: true, pdfReady: true, legacyUnverified: false, bomItems: [], modelFiles: [],
  }))
  const requests: URL[] = []
  await page.route('**/api/production-drawings?*', route => {
    requests.push(new URL(route.request().url()))
    return route.fulfill({ json: items })
  })
  await page.setViewportSize({ width: 1552, height: 855 })
  await page.goto('/')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '账号' }).fill('engineer')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '密码' }).fill('correct-password')
  await page.getByLabel('登录PLM').getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  await page.getByRole('button', { name: '图纸资料', exact: true }).click()
  const center = page.getByLabel('生产图纸中心')
  await expect(center.locator('.production-drawings__project')).toHaveCount(1)
  expect(requests).toHaveLength(1)
  expect(requests[0]!.searchParams.get('indexOnly')).toBe('true')
  await center.locator('.production-drawings__project').click()
  await expect(center.locator('tbody tr')).toHaveCount(50)
  expect(requests[1]!.searchParams.get('projectId')).toBe(projectId)
  await center.getByLabel('全选本包图纸').check()
  await expect(center.locator('.production-drawings__selection')).toContainText('已选 121 张')
  await center.getByLabel('生产图纸下一页').click()
  await expect(center.locator('tbody tr')).toHaveCount(50)
  await expect(center.locator('tbody input[type="checkbox"]').first()).toBeChecked()
  await expect(center.locator('.production-drawings__selection')).toContainText('已选 121 张')
  const geometry = await center.evaluate(element => {
    const scroll = element.querySelector('.pdm-table-scroll')!
    scroll.scrollTop = 500
    return { bottom: element.getBoundingClientRect().bottom, viewport: innerHeight, scrolled: scroll.scrollTop, filtersMargin: getComputedStyle(element.querySelector('.production-drawings__filters')!).marginBottom }
  })
  expect(geometry.scrolled).toBeGreaterThan(0)
  expect(geometry.viewport - geometry.bottom).toBeLessThanOrEqual(12)
  expect(geometry.filtersMargin).toBe('0px')
  await page.screenshot({ path: testInfo.outputPath('production-drawing-pagination.png') })
  await center.getByLabel('生产图纸每页条数').selectOption('30')
  await expect(center.locator('tbody tr')).toHaveCount(30)
  await expect(center.locator('.production-drawings__selection')).toContainText('已选 121 张')
  await center.locator('tbody tr').first().click()
  for (const theme of ['c', 'g']) {
    if (await page.locator('html').getAttribute('data-pdm-theme') !== theme) {
      await page.getByRole('banner').getByRole('button', { name: '切换深浅色主题' }).click()
    }
    await expect(page.locator('html')).toHaveAttribute('data-pdm-theme', theme)
    const colors = await center.evaluate(element => {
      const style = getComputedStyle(element)
      const probe=document.createElement('span');element.appendChild(probe)
      const resolve=(value:string)=>{probe.style.color=value;return getComputedStyle(probe).color}
      const result={ background: resolve(style.getPropertyValue('--pdm-selection-bg').trim()), border: resolve(style.getPropertyValue('--pdm-theme-accent').trim()) }
      probe.remove();return result
    })
    await expect(center.locator('.production-drawings__project.is-selected')).toHaveCSS('background-color', colors.background)
    await expect(center.locator('.production-drawings__package.is-selected')).toHaveCSS('border-color', colors.border)
    await expect(center.locator('tbody tr.is-selected')).toHaveCSS('background-color', colors.background)
    await page.screenshot({ path: testInfo.outputPath(`production-drawing-theme-${theme}.png`) })
  }
})
test('production drawings open by project and package, then download selected versions', async ({ page }) => {
  test.setTimeout(60_000)
  await page.route('**/api/production-tracking/projects*', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/export-metadata?*', route => route.fulfill({ json: { title: '发布包BOM清单', company: '测试公司', scope: '当前项目', versionLabel: '发布包', version: 'RP-001', exportedAt: '2026-11-08T10:00:00+08:00', exportedBy: '真实工程师', fields: [] } }))
  await page.addInitScript(() => { Object.defineProperty(window, 'showSaveFilePicker', { value: undefined, configurable: true }) })
  const first = {
    projectId: projectId, projectCode: 'P-001', projectName: '装配项目', documentId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    versionId: '11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa', releasePackageId: '11111111-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
    releasePackageNumber: 'RP-001', drawingNumber: 'D-100', model: 'M-100', name: '装配图', revision: 'B',
    publishedAt: '2026-09-22T00:00:00Z', priority: 'Urgent', requiredOn: '2026-10-01',
    publishedBy: 'engineer', division: '机械事业部', projectManager: 'admin',
    isCurrent: true, pdfReady: true, legacyUnverified: false,
    modelFiles: [{ documentId: 'model-d-100', versionId: 'model-v-d-100', drawingNumber: 'M-100', name: '三维装配', revision: 'B', stepReady: true }],
    bomItems: [{ id: 'bom-frozen-100', sequence: 1, drawingNumber: 'MAT-100', name: '冻结机架', specification: 'MODEL-X', revision: 'B', remark: '先加工', material: '铝', surfaceTreatment: '阳极', heatTreatment: '无', quantity: 2, unit: '001', complete: true, brand: '自制' }],
    bomQuantities: [{ materialKey: 'MAT-100|MODEL-X|自制|001', sourceBomItemIds: ['bom-frozen-100'], singleSetQuantity: 2, wholeSetMultiplier: 1, totalQuantity: 2, priorReleasedQuantity: 0, netIssueQuantity: 2 }],
  }
  const second = {
    ...first, documentId: 'cccccccc-cccc-cccc-cccc-cccccccccccc', versionId: '22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    releasePackageId: '22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb', releasePackageNumber: 'RP-002',
    drawingNumber: 'D-200', model: 'M-200', name: '机架图', publishedAt: '2026-09-23T00:00:00Z', pdfReady: false,
    modelFiles: [{ documentId: 'model-d-200', versionId: 'model-v-d-200', drawingNumber: 'M-200', name: '三维机架', revision: 'A', stepReady: false }], bomItems: [], publishedBy: 'admin',
  }
  const anotherProject = {
    ...first, projectId: '33333333-3333-3333-3333-333333333333', projectCode: 'P-002', projectName: '电气项目',
    documentId: 'dddddddd-dddd-dddd-dddd-dddddddddddd', versionId: '33333333-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    releasePackageId: '33333333-bbbb-bbbb-bbbb-bbbbbbbbbbbb', releasePackageNumber: 'RP-003', drawingNumber: 'E-100',
    publishedBy: 'admin', division: '电气事业部', projectManager: 'new-user',
  }
  let archiveRequest: { versionIds: string[]; format: string } | null = null
  await page.route('**/api/production-drawings?*', route => route.fulfill({ json: [first, second, anotherProject] }))
  await page.route('**/api/projects/*/production-drawings/archive', route => {
    archiveRequest = route.request().postDataJSON()
    if (route.request().headers().authorization !== 'Bearer e2e-token') {
      return route.fulfill({ status: 401, json: { detail: '未带登录令牌' } })
    }
    return route.fulfill({ contentType: 'application/zip', body: 'PK-test-archive' })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.setViewportSize({ width: 1440, height: 900 })
  await page.goto('/')
  expect(new URL(page.url()).pathname).toBe('/')
  await expect(page).toHaveTitle('UPTON-PLM')
  let releaseInitialProjects!: () => void
  const initialProjectsGate = new Promise<void>(resolve => { releaseInitialProjects = resolve })
  let initialProjects = true
  await page.route('**/api/projects', async route => {
    if (initialProjects) {
      initialProjects = false
      await initialProjectsGate
    }
    await route.fallback()
  })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.getByRole('button', { name: '制造中心', exact: true }).click()
  releaseInitialProjects()
  await page.getByRole('button', { name: '图纸资料', exact: true }).click()
  await expect(page.getByLabel('生产图纸中心')).toBeVisible()
  await expect(page.locator('.production-drawings__header')).toHaveCount(0)
  await expect(page.locator('.production-drawings__project')).toHaveCount(2)
  await page.getByLabel('搜索生产图纸').fill('电气项目')
  await expect(page.locator('.production-drawings__project')).toHaveCount(1)
  await expect(page.locator('.production-drawings__project')).toContainText('P-002')
  await page.getByLabel('搜索生产图纸').fill('')
  await page.getByLabel('按发布日期筛选').fill('2026-09-23')
  await expect(page.locator('.production-drawings__project')).toHaveCount(1)
  await expect(page.locator('.production-drawings__project')).toContainText('P-001')
  await page.getByLabel('按发布日期筛选').fill('')
  await expect(page.locator('.production-drawings__project').filter({ hasText: 'P-001' })).toBeVisible()
  const projectMeta = page.locator('.production-drawings__project').filter({ hasText: 'P-001' }).locator('.production-drawings__project-meta')
  await expect(projectMeta).toHaveText('2 张图纸2026-09-23')
  await expect(projectMeta).not.toContainText('发布')
  await expect(projectMeta).toHaveCSS('justify-content', 'space-between')
  await expect(page.locator('.production-drawings__project').first()).toHaveCSS('height', '49px')
  await expect(page.locator('.production-drawings__packages')).toHaveCount(0)
  for (const label of ['按发布人筛选', '按项目经理筛选']) {
    const combo = page.getByRole('combobox', { name: label, exact: true })
    await combo.click()
    await expect(page.locator('#' + await combo.getAttribute('aria-controls')).getByRole('option', { name: '系统管理员', exact: true })).toBeVisible()
    await page.keyboard.press('Escape')
  }
  await page.locator('.production-drawings__project').filter({ hasText: 'P-001' }).click()
  await expect(page.locator('.production-drawings__package')).toHaveCount(2)
  await expect(page.locator('.production-drawings__package').first()).toContainText('RP-002')
  expect((await page.locator('.production-drawings__package').first().boundingBox())!.height).toBeGreaterThanOrEqual(40)
  await expect(page.locator('.production-drawings__project-header')).toHaveCount(0)
  await expect(page.locator('.production-drawings__projects h2')).toHaveCount(0)
  await expect(page.locator('.production-drawings__toolbar')).toHaveCount(0)
  await expect(page.locator('.production-drawings__selection').getByRole('button', { name: '下载本包', exact: true })).toBeVisible()
  await expect(page.locator('tbody')).toContainText('D-200')
  await page.locator('.production-drawings__package').filter({ hasText: 'RP-001' }).click()
  await expect(page.locator('.production-drawings__project-title').first()).toHaveCSS('font-size', '11px')
  await expect(page.locator('.production-drawings__project-title strong').first()).toHaveCSS('font-size', '11px')
  await expect(page.locator('.production-drawings__package strong').first()).toHaveCSS('font-size', '11px')
  await expect(page.locator('.production-drawings__package small').first()).toHaveCSS('font-size', '10px')
  await expect(page.locator('tbody')).toContainText('MAT-100')
  await expect(page.locator('tbody')).not.toContainText('D-200')
  await expect(page.locator('.production-drawings thead th')).toHaveText(['选择', '物料编码', '名称', '型号', '版本', '备注', '材质', '表面处理', '热处理', '单套数量 × 套数', '发布总量', '已提前发布', '本次新增下发', '图纸', '紧急程度', '需求货期'])
  await expect(page.locator('.production-drawings__column--quantity').last()).toHaveText('2 个')
  await expect(page.locator('.production-drawings__column--netIssueQuantity').last()).toHaveText('2 个')
  await expect(page.locator('tbody')).toContainText('MAT-100')
  await expect(page.locator('tbody')).toContainText('冻结机架')
  await expect(page.locator('tbody')).toContainText('阳极')
  await expect(page.locator('tbody')).toContainText('紧急')
  await expect(page.locator('tbody')).toContainText('2026-10-01')
  await expect(page.getByRole('button', { name: '下载 M-100 STEP' })).toBeVisible()
  await expect(page.locator('.production-drawings thead th').nth(1)).toHaveCSS('text-align', 'center')
  await expect(page.locator('.production-drawings tbody td').nth(1)).toHaveCSS('text-align', 'center')
  await page.screenshot({ path: join(tmpdir(), 'production-drawings-bom-default-desktop.png'), fullPage: false })
  await page.getByRole('button', { name: '列设置' }).click()
  const columnDialog = page.getByRole('dialog', { name: '生产图纸列设置' })
  await expect(columnDialog.locator('input[type="checkbox"]')).toHaveCount(25)
  await page.screenshot({ path: join(tmpdir(), 'production-drawings-bom-column-settings.png'), fullPage: false })
  await columnDialog.getByRole('checkbox', { name: '品牌', exact: true }).check()
  await columnDialog.getByRole('button', { name: '保存' }).click()
  await expect(page.getByRole('columnheader', { name: '品牌' })).toBeVisible()
  await expect(page.locator('tbody')).toContainText('自制')
  await page.getByLabel('全选本包图纸').check()
  const selectedBom = page.waitForEvent('download')
  await page.getByRole('button', { name: '下载BOM', exact: true }).click()
  const selectedBomFile = await selectedBom
  expect(selectedBomFile.suggestedFilename()).toBe('RP-001-选中BOM.xlsx')
  const { readFile } = await import('node:fs/promises')
  const { unzipSync, strFromU8 } = await import('three/examples/jsm/libs/fflate.module.js')
  const workbook = unzipSync(new Uint8Array(await readFile((await selectedBomFile.path())!)))
  const exportedQuantities = await page.evaluate(xml => {
    const document = new DOMParser().parseFromString(xml, 'application/xml')
    const rows = [...document.querySelectorAll('sheetData > row')]
    const header = rows.find(row => [...row.querySelectorAll('c')].some(cell => cell.textContent === '发布总量'))!
    const material = rows.find(row => [...row.querySelectorAll('c')].some(cell => cell.textContent === 'MAT-100'))!
    return Object.fromEntries(['发布总量', '已提前发布', '本次新增下发', '单套数量', '整套数量'].map(label => {
      const column = [...header.querySelectorAll('c')].find(cell => cell.textContent === label)!.getAttribute('r')!.replace(/\d+$/, '')
      const cell = [...material.querySelectorAll('c')].find(cell => cell.getAttribute('r')!.replace(/\d+$/, '') === column)!
      return [label, Number(cell.querySelector('v')!.textContent)]
    }))
  }, strFromU8(workbook['xl/worksheets/sheet1.xml']!))
  expect(exportedQuantities).toEqual({ '发布总量': 2, '已提前发布': 0, '本次新增下发': 2, '单套数量': 2, '整套数量': 1 })
  const packageFiles: string[] = []
  const collectPackageFile = (download: { suggestedFilename: () => string }) => packageFiles.push(download.suggestedFilename())
  page.on('download', collectPackageFile)
  await page.getByRole('button', { name: '下载本包', exact: true }).click()
  await expect.poll(() => packageFiles.length).toBe(3)
  expect(packageFiles).toContain('RP-001-本包BOM.xlsx')
  expect(packageFiles.some(name => name.includes('RP-001-STEP'))).toBe(true)
  expect(packageFiles.some(name => name.includes('RP-001-PDF'))).toBe(true)
  page.off('download', collectPackageFile)
  const stepArchive = page.waitForEvent('download')
  await page.getByRole('button', { name: '下载STEP', exact: true }).click()
  expect((await stepArchive).suggestedFilename()).toContain('RP-001-STEP')
  expect(archiveRequest).toEqual({ versionIds: [first.versionId], format: 'Step', items: [{ releasePackageId: first.releasePackageId, documentId: first.documentId, versionId: first.versionId }] })
  const download = page.waitForEvent('download')
  await page.getByRole('button', { name: '下载PDF', exact: true }).click()
  expect((await download).suggestedFilename()).toContain('RP-001-PDF')
  expect(archiveRequest).toEqual({ versionIds: [first.versionId], format: 'Pdf', items: [{ releasePackageId: first.releasePackageId, documentId: first.documentId, versionId: first.versionId }] })
  const downloadStatus = page.locator('.production-drawings__toolbar-actions > [role="status"]')
  await expect(downloadStatus).toContainText('文件已下载')
  expect(await downloadStatus.evaluate(element => element.nextElementSibling?.textContent)).toBe('列设置')
  await page.screenshot({ path: join(tmpdir(), 'production-drawings-bom-columns-desktop.png'), fullPage: false })
  const publisher = page.getByRole('combobox', { name: '按发布人筛选', exact: true })
  await publisher.click()
  await page.locator('#' + await publisher.getAttribute('aria-controls')).getByRole('option', { name: '系统管理员', exact: true }).click()
  await page.getByLabel('按事业部筛选').selectOption('机械事业部')
  const manager = page.getByRole('combobox', { name: '按项目经理筛选', exact: true })
  await manager.click()
  await page.locator('#' + await manager.getAttribute('aria-controls')).getByRole('option', { name: '系统管理员', exact: true }).click()
  await expect(page.locator('.production-drawings__project')).toHaveCount(1)
  await expect(page.locator('.production-drawings__package')).toHaveCount(1)
  await expect(page.locator('.production-drawings__package')).toContainText('RP-002')
  await page.locator('.production-drawings__package').filter({ hasText: 'RP-002' }).click()
  await expect(page.locator('tbody')).toContainText('STEP待转换')
  await page.getByLabel('全选本包图纸').check()
  await page.getByRole('button', { name: '下载STEP', exact: true }).click()
  await expect(page.getByRole('alert')).toContainText('不能用 SolidWorks 源文件替代')
  expect(archiveRequest).toEqual({ versionIds: [first.versionId], format: 'Pdf', items: [{ releasePackageId: first.releasePackageId, documentId: first.documentId, versionId: first.versionId }] })
  await page.screenshot({ path: join(tmpdir(), 'production-drawings-filtered-desktop.png'), fullPage: false })
  await page.setViewportSize({ width: 390, height: 844 })
  await expect(page.locator('.production-drawings__project').filter({ hasText: 'P-001' })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'production-drawings-bom-columns-mobile.png'), fullPage: false })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})


test('component drawings stay in source data and support classification filtering', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.setViewportSize({ width: 1920, height: 1080 })
  const component = { id: 'component-drawing', kind: 6, sequence: 1, drawingNumber: 'COMP-001', name: '按钮安装组件', quantity: 2, unit: '个', revision: 'W1', isComplete: false, source: 'Auto', sourceDocumentId: 'component-document', sourceInstancePath: 'root/component', isPendingClassification: false }
  const pending = { ...component, id: 'pending-component', kind: 4, sequence: 2, name: '待分类组件', drawingNumber: 'COMP-002', sourceDocumentId: 'pending-document', sourceInstancePath: 'root/pending', isPendingClassification: true }
  await page.route(`**/api/projects/${projectId}/boms/items/batch`, async route => {
    pending.kind = 6
    pending.isPendingClassification = false
    await route.fulfill({ json: [pending] })
  })
  await page.route(`**/api/projects/${projectId}/bom-source-data`, route => route.fulfill({ json: [component, pending] }))
  await page.route(`**/api/projects/${projectId}/boms/Unclassified`, route => route.fulfill({ json: pending.isPendingClassification ? [pending] : [] }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '源数据' }).click()
  const manager = page.getByLabel('BOM维护', { exact: true })
  await manager.getByLabel('筛选物料分类').selectOption('ComponentDrawing')
  await expect(manager.locator('.pdm-bom-table > tbody tr')).toHaveCount(1)
  await expect(manager.locator('.pdm-bom-table > tbody')).toContainText('按钮安装组件')
  await expect(manager.locator('.pdm-bom-table > tbody')).toContainText('部件图')
  await expect(manager.locator('.pdm-bom-table > tbody .pdm-bom-classification-indicator')).toHaveAttribute('aria-label', '已归类')
  await expect(manager.getByRole('button', { name: '发布', exact: true })).toHaveCount(0)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expect(new URL(page.url()).protocol).toBe('http:')
  expect(await page.title()).not.toBe('')
  await page.screenshot({ path: join(tmpdir(), 'pdm-component-drawing-filter.png'), fullPage: true })
  await manager.getByLabel('筛选物料分类').selectOption('Unclassified')
  await manager.getByLabel('选择物料', { exact: true }).check()
  const requestPromise = page.waitForRequest(request => request.url().includes('/boms/items/batch') && request.method() !== 'GET')
  await manager.getByRole('button', { name: '归部件图', exact: true }).click()
  const request = await requestPromise
  expect(request.postDataJSON()).toMatchObject({ itemIds: ['pending-component'], fields: ['kind'], targetKind: 'ComponentDrawing' })
  await manager.getByLabel('筛选物料分类').selectOption('ComponentDrawing')
  await expect(manager.locator('.pdm-bom-table > tbody')).toContainText('待分类组件')
  await expect(manager.locator('.pdm-bom-table > tbody tr')).toHaveCount(2)
  expectNoRuntimeErrors(errors)
})

test('BOM release buttons remain inside the right edge at all widths', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  for (const width of [1552, 994, 834]) {
    await page.setViewportSize({ width, height: 855 })
    for (const category of ['标准件', '非标件', '电气件', '易损件']) {
      await page.getByRole('tab', { name: new RegExp(category) }).click()
      const toolbar = page.locator('.pdm-bom-selection-toolbar').first()
      const publishActions = toolbar.locator('.pdm-bom-publish-actions')
      if(category === '易损件') { await expect(publishActions).toHaveCount(0); await expect(page.locator('.pdm-bom-publish-actions').getByRole('button',{name:'发布',exact:true})).toHaveCount(0); continue }
      await expect(publishActions.getByRole('button', { name: '发布', exact: true })).toBeVisible()
      const result = await toolbar.evaluate(element => {
        const box = element.getBoundingClientRect()
        const controls = [...element.querySelectorAll<HTMLElement>('.pdm-bom-publish-actions > button')].filter(button=>button.checkVisibility())
        const buttons = controls.map(button => button.getBoundingClientRect())
        return { inside: buttons.every(button => button.right <= box.right+1 && button.left >= box.left-1 && button.left >= 0 && button.right <= window.innerWidth),
          outside: controls.filter(button=>{const rect=button.getBoundingClientRect();return rect.right>box.right+1||rect.left<box.left-1}).map(button=>button.textContent),
          aligned: Math.abs(Math.max(...buttons.map(button => button.right)) - box.right) <= 13 }
      })
      expect(result.inside, `${width} ${category}: ${JSON.stringify(result)}`).toBe(true)
      expect(result.aligned).toBe(true)
    }
    await page.screenshot({ path: testInfo.outputPath(`bom-buttons-${width}.png`) })
  }
  expectNoRuntimeErrors(errors)
})

test('U9 correction previews selected attributes before saving BOM', async ({ page }, testInfo) => {
  let saved: any = null
  await page.route('**/api/u9-material-query/*', route => route.fulfill({ json: { responseCode: 0, items: [{ u9ItemCode: 'REAL-STD-001', u9Material: 'U9确认材质', u9Weight: 4.93 }] } }))
  await page.route('**/api/projects/*/boms/Standard**', async route => {
    if (route.request().method() !== 'PUT') return route.fallback()
    saved = route.request().postDataJSON()
    return route.fulfill({ json: { items: saved.items, draft: null } })
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.setViewportSize({ width: 1552, height: 855 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /标准件/ }).click()
  await page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByRole('checkbox').check()
  await page.locator('.pdm-bom-manager-panel .pdm-more-actions summary').click()
  await page.getByRole('button', { name: '按U9校正', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '按U9校正BOM属性' })
  await expect(dialog).toBeVisible()
  expect(saved).toBeNull()
  await dialog.getByRole('checkbox', { name: 'REAL-STD-001 材质' }).check()
  await page.screenshot({ path: testInfo.outputPath('u9-bom-confirmation.png') })
  await dialog.getByRole('button', { name: '确认保存' }).click()
  await expect.poll(() => saved).not.toBeNull()
  expect(saved.items[0].material).toBe('U9确认材质')
  expect(saved.items[0].weight).not.toBe('4.93')
  expectNoRuntimeErrors(errors)
})


test('project calendar month cards and grouped toolbar stay usable', async ({ page }, testInfo) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.route('**/api/workbench*', route => route.fulfill({ json: { views: [{ key: 'manager', label: '项目经理' }], view: 'manager', updatedAt: new Date().toISOString(), projects: [], risks: [] } }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-project-workspace, .pdm-project-manager').first().waitFor()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '项目总览', exact: true }).click()
  await page.locator('.pdm-navigation-tabs').getByRole('tab', { name: '项目日历', exact: true }).click()
  const calendar = page.getByRole('region', { name: '项目日历', exact: true })
  await expect(calendar.locator('.pc-month')).toHaveCount(1)
  await calendar.locator('.pc-controls').getByRole('button', { name: '双月', exact: true }).click()
  await expect(calendar.locator('.pc-month')).toHaveCount(2)
  await expect(calendar.locator('.pc-toolbar .pc-filters')).toBeVisible()
  await page.setViewportSize({ width: 1518, height: 855 })
  await calendar.getByRole('button', { name: '最大化看板', exact: true }).click()
  const before = await calendar.locator('.pc-month h2').first().innerText()
  await calendar.getByRole('button', { name: '下一期', exact: true }).click()
  await expect(calendar.locator('.pc-month h2').first()).not.toHaveText(before)
  await calendar.getByRole('button', { name: '回到本月', exact: true }).click()
  await page.screenshot({ path: testInfo.outputPath('calendar-lcd-board.png') })
  const overflow = await calendar.evaluate(el => el.scrollHeight > el.clientHeight + 2 || el.scrollWidth > el.clientWidth + 2)
  expect(overflow).toBe(false)
  await page.keyboard.press('Escape')
  await expect(calendar).not.toHaveClass(/is-maximized/)
  expectNoRuntimeErrors(errors)
})

test('nonstandard BOM stays visible after material deletion and refresh without navigation', async ({ page }) => {
  test.setTimeout(120_000)
  await page.setViewportSize({ width: 1640, height: 1000 })
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.type() === 'error' && !message.text().includes('the server responded with a status of 503')) errors.push(message.text())
  })
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: {
    id: projectId, code: 'P700017-20', name: '非标删除隔离回归', owner: 'engineer',
    vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1,
    serialNumbers: [], designers: ['engineer'], canReadContent: true,
    effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'bom.nonstandard.edit'],
  } }))
  let rows = Array.from({ length: 18 }, (_, index) => ({ id: `delete-regression-${index}`, projectId,
    kind: 'NonStandard', sequence: index + 1, drawingNumber: '', name: `非标物料${index % 16}`,
    specification: `70003340-${index % 16}`, sourceDocumentId: `delete-model-${index % 16}`,
    sourceConfiguration: '默认', sourceInstancePath: `root/instance-${index}`,
    quantity: 1, unit: '件', material: '钢', revision: 'W1', isComplete: true, source: 'Auto', isManuallyExcluded: false }))
  const deletedRows = Array.from({ length: 124 }, (_, index) => ({ ...rows[2]!, id: `old-deleted-${index}`,
    name: `历史回收项${index}`, sourceDocumentId: `old-deleted-model-${index}`, isManuallyExcluded: true }))
  let deletions = 0, restorations = 0, reads = 0
  let bomReadFailure = false, releaseReadFailure = false, candidateReads = 0
  await page.route('**/api/projects/*/boms/NonStandard**', route => {
    reads++
    if (bomReadFailure) return route.fulfill({ status: 503, json: { message: '非标BOM暂时无法读取' } })
    const active = rows.filter(row => !row.isManuallyExcluded)
    const summaries = [...new Set(active.map(row => row.sourceDocumentId))].map(id => {
      const members = active.filter(row => row.sourceDocumentId === id)
      return { ...members[0]!, summaryItemIds: members.map(row => row.id), summaryFingerprint: `delete-${deletions}`,
        source: 'Summary', isSummaryQuantity: true, quantity: members.length }
    })
    return route.fulfill({ json: [...summaries, ...rows.filter(row => row.isManuallyExcluded), ...deletedRows] })
  })
  const frozenDraftRows = structuredClone(rows)
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [{ id: 'delete-draft', projectId,
    kind: 'NonStandard', versionNumber: 1, label: 'N-W01', state: 'Draft', items: frozenDraftRows,
    createdBy: 'engineer', createdAt: '2026-11-20T01:00:00Z', updatedBy: 'engineer', updatedAt: '2026-11-20T01:00:00Z' }] }))
  await page.route('**/api/projects/*/release-packages', route => releaseReadFailure
    ? route.fulfill({ status: 503, json: { message: '发布记录暂时无法读取' } })
    : route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/drawing-review-candidates', route => {
    candidateReads++
    return route.fulfill({ json: [{ candidateId: rows[0]!.id, bomItemId: rows[0]!.id, modelDocumentId: rows[0]!.sourceDocumentId,
      drawingDocumentId: 'delete-drawing-0', drawingNumber: '70003220-0', name: rows[0]!.name, bomKinds: ['NonStandard'],
      modelRevision: 'W1', drawingRevision: 'W1', state: restorations ? 'Ready' : 'Unavailable' }] })
  })
  await page.route('**/api/projects/*/boms/items/batch-delete', route => {
    const input = route.request().postDataJSON() as { itemIds: string[] }
    expect(input.itemIds).toHaveLength(18)
    rows = rows.map(row => input.itemIds.includes(row.id) ? { ...row, isManuallyExcluded: true } : row); deletions++
    return route.fulfill({ json: [...rows, ...deletedRows] })
  })
  await page.route('**/api/projects/*/boms/items/batch-restore', route => {
    const input = route.request().postDataJSON() as { itemIds: string[]; mode: string }
    expect(input.mode).toBe('Original')
    expect(input.itemIds).toEqual(rows.filter(row => row.sourceDocumentId === rows[0]!.sourceDocumentId).map(row => row.id))
    rows = rows.map(row => input.itemIds.includes(row.id) ? { ...row, isManuallyExcluded: false } : row); restorations++
    return route.fulfill({ json: [...rows, ...deletedRows] })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /^非标件/ }).click()
  const table = page.locator('.pdm-bom-table')
  await expect(table.locator('tbody tr:not(.is-quick-entry)')).toHaveCount(16)
  await expect(table.locator('.pdm-bom-drawing-review-status').filter({ hasText: '不可审核' })).toHaveCount(1)
  bomReadFailure = true
  const refresh = page.locator('.pdm-bom-filters').getByRole('button', { name: '刷新', exact: true })
  await refresh.click()
  const status = page.locator('.pdm-global-status__text')
  await expect(status).toHaveText(/BOM刷新失败，请重试/)
  await expect(table.locator('thead')).toBeVisible()
  await expect(table.locator('tbody tr:not(.is-quick-entry)')).toHaveCount(16)
  bomReadFailure = false
  releaseReadFailure = true
  await table.getByRole('checkbox', { name: '选择当前分类全部物料' }).check()
  await page.locator('.pdm-bom-selection-toolbar').getByRole('button', { name: '批量删除', exact: true }).click()
  await page.getByRole('button', { name: '确认移入', exact: true }).click()
  await expect.poll(() => deletions).toBe(1)
  await expect(table.locator('thead')).toBeVisible()
  await expect(table.locator('tbody tr:not(.is-quick-entry)')).toHaveCount(0)
  await expect(table.locator('tr.is-quick-entry')).toBeVisible()
  await expect(status).toHaveText(/所选物料已移入回收站。BOM刷新失败/)
  releaseReadFailure = false
  const beforeRefresh = reads
  await refresh.click()
  await expect.poll(() => reads).toBeGreaterThan(beforeRefresh)
  await expect(table.locator('thead')).toBeVisible()
  await expect(table.locator('tbody tr:not(.is-quick-entry)')).toHaveCount(0)
  await expect(table.locator('tr.is-quick-entry')).toBeVisible()
  await expect(status).toHaveText('当前BOM已刷新')
  await page.screenshot({ path: test.info().outputPath('nonstandard-after-delete.png'), animations: 'disabled' })
  const recycleButton = page.getByRole('button', { name: /^回收站 \d+$/ })
  if (!await recycleButton.isVisible()) await page.locator('.pdm-bom-operation-menu summary').click({ timeout: 10_000 })
  await recycleButton.click()
  const recycle = page.getByRole('dialog', { name: 'BOM回收站' })
  await recycle.getByRole('row').filter({ hasText: '非标物料0' }).first().getByRole('checkbox').check()
  const candidatesBeforeRestore = candidateReads
  await recycle.getByRole('button', { name: '恢复选中' }).click()
  await expect.poll(() => restorations).toBe(1)
  await recycle.getByRole('button', { name: '关闭BOM回收站', exact: true }).click()
  await expect.poll(() => candidateReads).toBeGreaterThan(candidatesBeforeRestore)
  await expect(table.locator('tbody tr:not(.is-quick-entry)')).toHaveCount(1)
  await expect(table.locator('.pdm-bom-drawing-review-status')).toHaveText('待发起')
  expectNoRuntimeErrors(errors)
  await page.screenshot({ path: test.info().outputPath('nonstandard-after-restore.png'), animations: 'disabled' })
})

test('standard BOM removes confirmed uncoded summaries before release history refresh completes', async ({ page }) => {
  await page.setViewportSize({ width: 1640, height: 1000 })
  await mockPlanCompanionPanels(page)
  await mockBomHierarchySummary(page)
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: {
    id: projectId, code: 'P700017-21', name: '标准件删除隔离回归', owner: 'engineer',
    vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1,
    serialNumbers: [], designers: ['engineer'], canReadContent: true,
    effectiveProjectPermissions: ['project.edit', 'bom.mechanical.edit', 'bom.standard.edit'],
  } }))
  const specifications = ['SA-0111-YKY01-d10', 'AST-203PL', 'ASM-1006 2M', 'AST-203PL', '保留型号']
  const rows = specifications.map((specification, index) => ({
    id: `confirmed-delete-${index}`, projectId, kind: 'Standard', sequence: index + 1, drawingNumber: '',
    name: '', specification, sourceDocumentId: `standard-model-${specification}`, sourceConfiguration: '默认',
    sourceInstancePath: `root/instance-${index}`, quantity: index === 4 ? 12 : index + 1,
    unit: '件', revision: 'W1', isComplete: false, source: 'Auto',
  }))
  const selected = [rows[0]!, rows[1]!, rows[2]!, rows[3]!]
  const survivor = rows[4]!
  const summarize = (items: typeof rows) => [...new Set(items.map(item => item.specification))].map(specification => {
    const members = items.filter(item => item.specification === specification)
    return { ...members[0]!, summaryItemIds: members.map(item => item.id), summaryFingerprint: 'standard-delete-test',
      quantity: members.reduce((quantity, item) => quantity + item.quantity, 0), source: 'Summary', isSummaryQuantity: true }
  })
  let committed = false
  let deletionRequests = 0
  let heldRefreshes = 0
  let finishDelete!: () => void
  let finishRefresh!: () => void
  const deleteGate = new Promise<void>(resolve => { finishDelete = resolve })
  const refreshGate = new Promise<void>(resolve => { finishRefresh = resolve })
  const removed = selected.map(item => ({ ...item, isManuallyExcluded: true, deletedAt: '2026-11-20T06:59:00Z', deleteReason: '批量删除验收' }))
  await page.route('**/api/projects/*/boms/Standard**', route => route.fulfill({ json: committed
    ? [...summarize([survivor]), ...removed] : summarize(rows) }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [] }))
  await page.route('**/api/projects/*/release-packages', async route => {
    if (committed) { heldRefreshes++; await refreshGate }
    await route.fulfill({ json: [] })
  })
  await page.route('**/api/projects/*/boms/items/batch-delete', async route => {
    const input = route.request().postDataJSON() as { itemIds: string[] }
    expect(input.itemIds.slice().sort()).toEqual(selected.map(item => item.id).sort())
    deletionRequests++
    await deleteGate
    committed = true
    await route.fulfill({ json: [...removed, survivor] })
  })

  try {
    await page.goto('/')
    const login = page.getByLabel('登录PLM')
    await login.getByRole('textbox', { name: '账号' }).fill('engineer')
    await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
    await login.getByRole('button', { name: '登录', exact: true }).click()
    await enterProject(page)
    await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: 'BOM', exact: true }).click()
    await page.getByRole('tab', { name: /^标准件/ }).click()
    const table = page.locator('.pdm-bom-table')
    const displayedItems = table.locator('tbody tr:not(.is-quick-entry)')
    await expect(displayedItems).toHaveCount(4)
    for (const specification of new Set(selected.map(item => item.specification))) {
      await displayedItems.filter({ hasText: specification }).getByRole('checkbox', { name: '选择物料' }).check()
    }
    await page.locator('.pdm-bom-selection-toolbar').getByRole('button', { name: '批量删除', exact: true }).click()
    await page.getByRole('button', { name: '确认移入', exact: true }).click()
    await expect.poll(() => deletionRequests).toBe(1)
    await expect(displayedItems).toHaveCount(4)

    finishDelete()
    await expect.poll(() => heldRefreshes).toBeGreaterThan(0)
    await expect(displayedItems).toHaveCount(1)
    await expect(displayedItems).toContainText('保留型号')
    await expect(page.getByRole('tab', { name: /^标准件\s*1$/ })).toBeVisible()
    finishRefresh()
    await expect(page.locator('.pdm-global-status__text')).toHaveText('所选BOM物料已移入回收站')
    await expect(displayedItems).toHaveCount(1)
  } finally {
    finishDelete()
    finishRefresh()
  }
})

test('uncoded long lead release combines repeated model instances and keeps quantities and configurations separate', async ({ page }) => {
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:{id:projectId,code:'PRJ-REAL-001',name:'长交期汇总验证',owner:'engineer',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,quantity:1,serialNumbers:[],designers:['engineer'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','bom.nonstandard.edit','release.manage', 'release.mechanical']}}))
  const repeated=Array.from({length:4},(_,index)=>({id:`row-${index}`,projectId,kind:'NonStandard',sequence:index+1,drawingNumber:'',name:'70006186.01.05-01',specification:'70006186.01.05-01',quantity:1,unit:'件',material:'钢',revision:'W1',isComplete:true,sourceDocumentId:'model',sourceConfiguration:'默认',sourceInstancePath:`root/instance-${index}`,source:'Auto'}))
  const rows=[...repeated,{...repeated[0]!,id:'other-model',sourceDocumentId:'other-model'}, {...repeated[0]!,id:'other-config',sourceConfiguration:'备用'}]
  await page.route('**/api/projects/*/boms/NonStandard**',route=>route.fulfill({json:rows}))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/release-packages',route=>route.fulfill({json:[]}))
  await page.route('**/api/projects/*/drawing-review-candidates',route=>route.fulfill({json:rows.map(row=>({candidateId:row.id,bomItemId:row.id,modelDocumentId:row.sourceDocumentId,drawingDocumentId:`drawing-${row.sourceDocumentId}`,drawingNumber:row.name,name:row.name,bomKinds:['NonStandard'],modelRevision:'W1',state:'ApprovedCurrent',selectable:false}))}))
  const errors:string[]=[];page.on('pageerror',error=>errors.push(error.message))
  await page.goto('/');const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click();await enterProject(page)
  await page.getByRole('navigation',{name:'项目功能'}).getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^非标件/}).click();await page.locator('.pdm-bom-publish-actions').getByRole('button',{name:'发布',exact:true}).click()
  const drawer=page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)');await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('NonStandardLongLead')
  const displayed=drawer.locator('.release-detail-picker tbody tr');await expect(displayed).toHaveCount(3)
  const first=displayed.first();await expect(first.locator('td').nth(6)).toHaveText('4')
  await first.getByRole('checkbox').check()
  const quantity=first.locator('input[type="number"]');await expect(quantity).toHaveValue('4');await expect(quantity).toHaveAttribute('max','4')
  await quantity.fill('2');await quantity.press('ArrowUp');await expect(quantity).toHaveValue('3')
  await quantity.press('ArrowDown');await expect(quantity).toHaveValue('2')
  await first.getByRole('checkbox').uncheck();await expect(first.locator('input[type="number"]')).toHaveCount(0)
  await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('NonStandardWithDrawing')
  await expect(displayed).toHaveCount(3);await expect(displayed.first().locator('td').nth(6)).toHaveText('4')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0);expectNoRuntimeErrors(errors)
  await drawer.screenshot({path:join(tmpdir(),'pdm-release-summary.png'),animations:'disabled'})
})

test('drawing release selects primary models and keeps assembly references out of formal publication', async ({ page }) => {
  const models=['assembly','reference','part']
  await page.route(`**/api/projects/${projectId}`,route=>route.fulfill({json:{id:projectId,code:'PRJ-REAL-001',name:'图模对应发布验证',owner:'engineer',vaultLocation:'D:/PDM',releaseLocation:'D:/Release',isActive:true,quantity:1,serialNumbers:[],designers:['engineer'],canReadContent:true,effectiveProjectPermissions:['project.edit','bom.mechanical.edit','bom.nonstandard.edit','release.manage', 'release.mechanical']}}))
  const rows=models.map((model,index)=>({id:`bom-${model}`,projectId,kind:'NonStandard',sequence:index+1,drawingNumber:model,name:model,quantity:1,unit:'件',material:'钢',specification:model,revision:'W1',isComplete:true,sourceDocumentId:model,source:'Auto'}))
  const unclassified = { ...rows[0], id: 'pending-source', kind: 'Unclassified', name: '源数据待分类', drawingNumber: 'PENDING', sourceDocumentId: 'pending-model', isPendingClassification: true }
  await page.route(`**/api/bom-entry-options/${projectId}`, route => route.fulfill({ json: { options: { revision: 1, material: [] }, canManage: false } }))
  await page.route('**/api/projects/*/boms/NonStandard**',route=>route.fulfill({json:rows}))
  await page.route('**/api/projects/*/boms/Unclassified', route => route.fulfill({ json: [unclassified] }))
  await page.route('**/api/projects/*/bom-source-data', route => route.fulfill({ json: [...rows, unclassified] }))
  await page.route('**/api/projects/*/bom-versions**',route=>route.fulfill({json:[]}))
  let draft: Record<string, unknown> | undefined
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: draft ? [draft] : [] }))
  await page.route('**/api/release-packages/drawing-publish-draft/item-comments', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/drawing-publish-draft/execution', route => route.fulfill({ json: {
    id: 'execution', state: 'Draft', ready: false, acknowledgementIds: [], confirmedRemovedBomItemIds: [],
    progress: { u9: {}, previewRequired: false, previewState: 'None', notificationRules: [], departments: [], deliveries: [] },
  } }))
  await page.route('**/api/release-packages', async route => {
    const input = route.request().postDataJSON()
    expect(input).toMatchObject({ scope: 'NonStandardLongLead', selectedBomItemIds: ['bom-part'], selectedBomItemQuantities: { 'bom-part': 1 } })
    draft = { ...input, id: 'drawing-publish-draft', number: 'RP-PRESELECT', state: 'Draft', approvalTasks: [], standardBomSnapshot: [], nonStandardBomSnapshot: [rows[2]], electricalBomSnapshot: [] }
    await route.fulfill({ json: draft })
  })
  await page.route('**/api/projects/*/drawing-review-candidates',route=>route.fulfill({json:models.map(model=>({candidateId:model,bomItemId:`bom-${model}`,modelDocumentId:model,drawingDocumentId:model==='reference'?null:`drawing-${model}`,drawingNumber:model,name:model,bomKinds:['NonStandard'],modelRevision:'W1',drawingRevision:'W1',state:model==='reference'?'Unavailable':'ApprovedCurrent',selectable:false,isReferenceOnly:model==='reference'}))}))
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error' || message.type() === 'warning') errors.push(message.text()) })
  await page.setViewportSize({ width: 1707, height: 974 })
  await page.goto('/')
  const login=page.getByLabel('登录PLM')
  await login.getByRole('textbox',{name:'账号'}).fill('engineer');await login.getByRole('textbox',{name:'密码'}).fill('correct-password')
  await login.getByRole('button',{name:'登录',exact:true}).click();await enterProject(page)
  await page.getByRole('navigation',{name:'项目功能'}).getByRole('button',{name:'BOM',exact:true}).click()
  await page.getByRole('tab',{name:/^非标件/}).click();await page.locator('.pdm-bom-publish-actions').getByRole('button',{name:'发布',exact:true}).click()
  const drawer=page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('NonStandardWithDrawing')
  await expect(drawer.locator('input[aria-label^="本次发布物料"]')).toHaveCount(2)
  await expect(drawer.locator('input[aria-label^="本次发布物料"]').first()).toBeChecked()
  await drawer.locator('input[aria-label^="本次发布物料"]').last().uncheck()
  await expect(drawer.locator('input[aria-label^="本次发布物料"]').last()).not.toBeChecked()
  await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('NonStandardLongLead')
  await expect(drawer.locator('input[aria-label^="选择长交期物料"]')).toHaveCount(3)
  await drawer.getByRole('combobox',{name:'发布类型',exact:true}).selectOption('NonStandardWithDrawing')
  await expect(drawer.locator('input[aria-label^="本次发布物料"]')).toHaveCount(2)
  await drawer.screenshot({path:join(tmpdir(),'pdm-drawing-primary-release.png'),animations:'disabled'})

  await drawer.locator('.el-drawer__close-btn').click()
  await expect(drawer).toBeHidden()
  const materialRow = page.locator('.pdm-bom-table > tbody tr').filter({ hasText: 'part' })
  await materialRow.getByRole('checkbox', { name: '选择物料', exact: true }).check()
  const publish = page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true })
  await expect(publish).toHaveAttribute('data-pdm-button-kind', 'confirm')
  expect(await publish.boundingBox()).toMatchObject({ width: 80, height: 28 })
  expect(await publish.evaluate(button => getComputedStyle(button, '::before').color)).toBe('rgb(255, 255, 255)')
  await page.screenshot({ path: join(tmpdir(), 'pdm-bom-publish-toolbar.png'), animations: 'disabled' })
  await publish.click()
  await expect(drawer.getByRole('combobox', { name: '发布类型', exact: true })).toHaveValue('NonStandardLongLead')
  await expect(drawer.getByRole('status').filter({ hasText: '源数据中仍有待分类或待核对的物料' })).toBeVisible()
  await expect(drawer.getByRole('checkbox', { name: '选择长交期物料 part', exact: true })).toBeChecked()
  await expect(drawer.getByRole('checkbox', { name: '选择长交期物料 assembly', exact: true })).not.toBeChecked()
  await expect(drawer.getByRole('checkbox', { name: '选择长交期物料 reference', exact: true })).toBeDisabled()
  await expect(drawer.getByRole('button', { name: '创建草稿', exact: true })).toBeEnabled()
  await drawer.screenshot({ path: join(tmpdir(), 'pdm-bom-release-selection-warning.png'), animations: 'disabled' })
  const draftResponse = page.waitForResponse(response => new URL(response.url()).pathname.endsWith('/api/release-packages') && response.request().method() === 'POST')
  await drawer.getByRole('button', { name: '创建草稿', exact: true }).click()
  expect((await draftResponse).ok()).toBe(true)
  await expect(drawer.getByRole('complementary', { name: '发布包记录', exact: true }).getByText('RP-PRESELECT', { exact: true })).toBeVisible()
  await expect(page).toHaveTitle(/PLM|UPLM|PDM/)
  expect(new URL(page.url()).protocol).toBe('http:')
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

type ReviewDecisionFixture = { documentId: string; token: string; approvalTaskId: string; roundId: string; status: string; comment: string }
type ReviewNoteFixture = ReviewDecisionFixture & { actor: string; actorName: string; versionId: string; at: string }

async function frozenDrawingReview(page: Page, options: { desktop?: boolean; granted?: boolean; confirmed?: string } = {}) {
  let granted = options.granted ?? true
  const roundId = 'round-release'
  const drawings = ['SHARED', 'SECOND', 'NO-PREVIEW'].map((name, i) => ({
    documentId: 'drawing-' + name, versionId: 'version-' + name, token: 'token-' + name,
    fileName: name + '.SLDDRW', sha256: String(i + 1).repeat(64), required: true,
    status: 'Pending', bomItemIds: i === 0 ? ['bom-a', 'bom-b'] : ['bom-' + i], notes: [] as ReviewNoteFixture[],
  }))
  const tasks = [
    { id: 'review-node', stepName: '设计审核', assignee: 'admin', stepOrder: 1, decision: null as string | null },
    { id: 'approval-node', stepName: '批准', assignee: 'engineer', stepOrder: 2, decision: null as string | null },
  ]
  const review = { revision: 1, roundId, items: drawings }
  const release = { id: 'frozen-release', projectId, number: 'RP-FROZEN', state: 'Approval', scope: 'NonStandardWithDrawing',
    approvalTasks: tasks, drawingReview: review, versionBindings: drawings.map(d => ({ documentId: d.documentId, versionId: d.versionId, revision: 'W2' })),
    nonStandardBomSnapshot: drawings.flatMap(d => d.bomItemIds.map(id => ({ id, name: d.fileName, specification: d.fileName.replace('.SLDDRW', ''), quantity: 1, unit: '件' }))),
    selectedBomItemIds: [] }
  function note(d: typeof drawings[number], status: string, comment = '') {
    d.notes.push({ documentId: d.documentId, versionId: d.versionId, token: d.token, approvalTaskId: tasks[0]!.id, roundId,
      status, comment, actor: 'admin', actorName: '审核员', at: '2026-12-02T10:00:00Z' })
    d.status = status
    review.revision++
  }
  if (options.confirmed) note(drawings.find(d => d.documentId === options.confirmed)!, 'Confirmed')
  const decisions: ReviewDecisionFixture[] = []
  const project = () => ({ id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: 'admin', primaryProjectManager: 'admin', designLeads: ['admin'],
    vaultLocation: 'C:/qa/project', releaseLocation: 'C:/qa/release',
    isActive: true, quantity: 1, serialNumbers: [], designers: [], canReadContent: true,
    effectiveProjectPermissions: ['project.content.view', 'release.view', ...(granted ? ['approval.decide'] : [])] })
  await page.route('**/api/projects', route => route.fulfill({ json: [project()] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project() }))
  await page.route(`**/api/projects/${projectId}/release-drawing-reviews`, route => route.fulfill({ json: [release] }))
  await page.route('**/api/release-packages/frozen-release/drawing-review', async route => {
    const input = route.request().postDataJSON() as ReviewDecisionFixture
    const d = drawings.find(drawing => drawing.documentId === input.documentId)
    if (!granted || !d || d.token !== input.token || input.roundId !== roundId || input.approvalTaskId !== tasks[0]!.id)
      return route.fulfill({ status: 409, json: { message: '当前版本或审核任务已改变。' } })
    decisions.push(input)
    note(d, input.status, input.comment)
    if (drawings.every(drawing => drawing.status === 'Confirmed')) tasks[0]!.decision = 'Approved'
    await route.fulfill({ json: release })
  })
  if (options.desktop) await page.addInitScript(() => {
    const bridge = { postMessage: (m: { type: string; payload?: { documentId?: string; versionId?: string } }) => {
      if (m.type === 'preview-document') Object.defineProperty(window, 'reviewPreviewRequest', { configurable: true, value: m.payload })
    }, addEventListener: () => undefined }
    Object.defineProperty(window.chrome, 'webview', { configurable: true, value: bridge })
  })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  async function open() {
    await page.getByRole('button', { name: '项目中心', exact: true }).click()
    await enterProject(page)
    await page.getByRole('navigation', { name: '项目功能' }).getByRole('button', { name: '图档', exact: true }).click()
    const select = page.getByRole('combobox', { name: '选择图档发布审核' })
    const expand = page.getByRole('button', { name: '展开图纸审核栏', exact: true })
    await expect(select.or(expand).first()).toBeVisible()
    if (!(await select.isVisible())) await expand.click()
    await select.selectOption(release.id)
  }
  await open()
  const panel = page.getByRole('region', { name: '图档审核', exact: true })
  const approve = panel.getByRole('button', { name: '通过', exact: true })
  const reject = panel.getByRole('button', { name: '退回', exact: true })
  async function preview(index: number, state = 'ready', wrongVersion = false) {
    const d = drawings[index]!
    const start = page.getByRole('button', { name: '加载交互预览' })
    if (await start.isVisible()) await start.click()
    await expect.poll(() => page.evaluate(() => (window as unknown as { reviewPreviewRequest?: { documentId: string; versionId: string } }).reviewPreviewRequest)).toMatchObject({ documentId: d.documentId, versionId: d.versionId })
    await page.evaluate(detail => window.dispatchEvent(new CustomEvent('pdm-preview-status', { detail })),
      { state, fileName: d.fileName, documentId: d.documentId, versionId: wrongVersion ? 'superseded-version' : d.versionId })
  }
  return { open, panel, approve, reject, preview, decisions, drawings, setGranted(value: boolean) { granted = value } }
}

test('drawing review permissions deny ungranted design leads and update after grant and revocation on LAN HTTP', async ({ page }) => {
  const f = await frozenDrawingReview(page, { granted: false })
  await expect(f.reject).toBeDisabled()
  for (const allowed of [true, false]) {
    f.setGranted(allowed)
    await page.reload()
    await f.open()
    if (allowed) {
      await expect(f.reject).toBeEnabled()
      await f.panel.getByRole('textbox', { name: '图纸审核意见' }).fill('请核对尺寸')
      await f.reject.click()
      await expect(f.panel.getByRole('button', { name: '撤回退回' })).toBeEnabled()
    } else await expect(f.panel.getByRole('button', { name: '撤回退回' })).toBeDisabled()
  }
  expect(f.decisions).toHaveLength(1)
  expect(f.decisions[0]).toMatchObject({ documentId: 'drawing-SHARED', token: 'token-SHARED', status: 'Issue' })
})

test('shared drawing review counts physical drawings and switches handlers only after all reviews', async ({ page }) => {
  const f = await frozenDrawingReview(page, { desktop: true })
  await expect(f.panel).toContainText('4条明细／3张图纸')
  await expect(f.panel).toContainText('当前节点：设计审核')
  for (const [index, d] of f.drawings.entries()) {
    await f.preview(index)
    await expect(f.approve).toBeEnabled()
    await f.approve.click()
    await expect.poll(() => f.decisions.length).toBe(index + 1)
    expect(f.decisions[index]).toMatchObject({ documentId: d.documentId, token: d.token, approvalTaskId: 'review-node' })
    if (index < f.drawings.length - 1) await expect(f.panel).toContainText('当前节点：设计审核')
  }
  await expect(f.panel).toContainText('当前节点：批准')
  await expect(f.reject).toBeDisabled()
  await page.getByRole('button', { name: '退出', exact: true }).click()
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await f.open()
  await expect(f.panel).toContainText('当前节点：批准')
  await expect(f.reject).toBeEnabled()
})

test('drawing review automatically selects the next unconfirmed frozen drawing assigned to the reviewer', async ({ page }) => {
  const f = await frozenDrawingReview(page, { desktop: true, confirmed: 'drawing-SECOND' })
  await f.preview(0)
  await f.approve.click()
  await expect.poll(() => f.decisions.length).toBe(1)
  await f.preview(2)
  await expect(f.approve).toBeEnabled()
  expect(f.decisions.map(d => d.documentId)).toEqual(['drawing-SHARED'])
})

test('drawing review actions exclude confirmed versions and drawings without a matching native preview', async ({ page }) => {
  const f = await frozenDrawingReview(page, { desktop: true, confirmed: 'drawing-SHARED' })
  await f.preview(0)
  await expect(f.approve).toBeDisabled()
  await f.panel.getByRole('button', { name: '下一张' }).click()
  await f.preview(1, 'ready', true)
  await expect(f.approve).toBeDisabled()
  await f.preview(1, 'error')
  await expect(f.approve).toBeDisabled()
  await f.preview(1)
  await expect(f.approve).toBeEnabled()
  await f.approve.click()
  await expect.poll(() => f.decisions.length).toBe(1)
  expect(f.decisions[0]).toMatchObject({ documentId: 'drawing-SECOND', token: 'token-SECOND', status: 'Confirmed' })
  await f.preview(2, 'error')
  await expect(f.approve).toBeDisabled()
})


test('all release pages collapse workflow and package information and omit execution notes over LAN HTTP', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/api/material-code/resolve', route => route.fulfill({ json: [] }))
  await page.setViewportSize({ width: 1959, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const scopes = ['StandardLongLead', 'StandardFormal', 'StandardSupplement', 'NonStandardLongLead', 'NonStandardWithDrawing', 'NonStandardSupplement', 'ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement']
  const releases = scopes.map((scope, index) => ({ id: `compact-release-${index}`, projectId, number: `RP-COMPACT-${index}`, scope, state: 'Published', workflowVersion: 1,
    createdAt: '2026-10-23T00:00:00Z', publishedAt: '2026-10-23T01:00:00Z', selectedBomItemIds: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    approvalTasks: [{ id: `approved-${index}`, stepName: '工程师自检', stage: 0, assignee: 'engineer', decisionBy: 'engineer', decision: 'Approved', decidedAt: '2026-10-23T01:00:00Z', comment: '提交人自检' }] }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: releases }))
  await page.route('**/api/projects/*/release-preview-items*', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/item-comments', route => route.fulfill({ json: [] }))
  await page.route('**/api/release-packages/*/execution', route => route.fulfill({ json: { id: 'execution', state: 'Published', ready: true, acknowledgementIds: [], confirmedRemovedBomItemIds: [],
    workflowNotifications: [{ enabled: true, state: 'Sent', message: '应删除的通知说明' }],
    progress: { u9: { Standard: { state: 'Succeeded', message: '应删除的U9说明' } }, previewRequired: false, previewState: 'Succeeded', notificationRules: [], departments: [], deliveries: [] } } }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '发布', exact: true }).click()
  const overview = page.getByRole('region', { name: '发布总览' })
  const drawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  for (const release of releases) {
    await page.getByRole('button', { name: '发布', exact: true }).click()
    await overview.getByRole('button', { name: new RegExp(`^${release.number} `) }).click()
    await expect(drawer).toBeVisible()
    const workflow = drawer.locator('details[aria-label="审批流程"]')
    const information = drawer.locator('details[aria-label="发布包信息"]')
    await expect(drawer.locator('.pdm-approval-chain')).toBeHidden()
    await expect(drawer.locator('.pdm-release-summary')).toBeHidden()
    await expect(drawer.locator('.execution-statuses')).toContainText('已回查确认')
    await expect(drawer).not.toContainText('应删除的通知说明')
    await expect(drawer).not.toContainText('应删除的U9说明')
    await expect(drawer).not.toContainText('本发布版本的U9同步和所需生产图纸已齐套')
    if (release === releases[0]) await drawer.screenshot({ path: join(tmpdir(), 'pdm-release-default-collapsed.png'), animations: 'disabled' })
    await workflow.locator('summary').click()
    await expect(drawer.locator('.pdm-approval-chain')).toBeVisible()
    await expect(workflow).toContainText('工程师自检')
    await information.locator('summary').click()
    await expect(drawer.locator('.pdm-release-summary')).toBeVisible()
    await expect(information).toContainText(release.number)
    await workflow.locator('summary').click()
    await information.locator('summary').click()
    await expect(drawer.locator('.pdm-approval-chain')).toBeHidden()
    await expect(drawer.locator('.pdm-release-summary')).toBeHidden()
    await drawer.locator('.el-drawer__close-btn').click()
    await expect(drawer).toBeHidden()
  }
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('empty electrical release never displays standard BOM items', async ({ page }, testInfo) => {
  await page.route('**/api/projects/*/boms/Electrical**', route => route.fulfill({ json: [] }))
  const releaseProject = { id: projectId, code: 'PRJ-REAL-001', name: '电气发布项目', owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1, serialNumbers: [], designers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.electrical.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [releaseProject] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: releaseProject }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [] }))
  await page.goto('/')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '账号' }).fill('admin')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '密码' }).fill('correct-password')
  await page.getByLabel('登录PLM').getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /电气件/ }).click()
  await page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true }).click()
  const drawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await expect(drawer).toContainText('电气件BOM审批发布')
  await drawer.getByRole('combobox', { name: '发布类型', exact: true }).selectOption('ElectricalFormal')
  await drawer.getByLabel('整包需求日期', { exact: true }).fill('2026-10-20')
  await expect(drawer).toContainText('当前没有可发布的物料')
  await expect(drawer.getByRole('button', { name: '创建草稿', exact: true })).toBeDisabled()
  await expect(drawer.locator('input[aria-label^="本次发布物料"]')).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('empty-electrical-release.png') })
})

test('nonstandard supplement selects only two approved drawing updates against instance baseline', async ({ page }, testInfo) => {
  const items = Array.from({ length: 35 }, (_, i) => ({ id: `current-${i}`, summaryItemIds: [`current-${i}`, `second-${i}`], kind: 'NonStandard', sequence: i + 1, drawingNumber: `NS-${i}`, name: `零件${i}`, specification: `NS-${i}`, sourceDocumentId: `model-${i}`, sourceConfiguration: '默认', quantity: 2, unit: '个', revision: 'A', isComplete: true }))
  const baseline = items.flatMap((item, i) => [0, 1].map(n => ({ ...item, id: `old-${i}-${n}`, summaryItemIds: undefined, quantity: 1, revision: 'W1' })))
  const project = { id: projectId, code: 'PRJ-REAL-001', name: '非标变更项目', owner: 'admin', vaultLocation: 'D:/PDM', releaseLocation: 'D:/Release', isActive: true, quantity: 1, serialNumbers: [], designers: [], canReadContent: true, effectiveProjectPermissions: ['project.edit', 'bom.nonstandard.edit', 'release.manage', 'release.mechanical'] }
  await page.route('**/api/projects', route => route.fulfill({ json: [project] }))
  await page.route(`**/api/projects/${projectId}`, route => route.fulfill({ json: project }))
  await page.route('**/api/projects/*/boms/NonStandard**', route => route.fulfill({ json: items }))
  await page.route('**/api/projects/*/bom-versions**', route => route.fulfill({ json: [{ id: 'baseline', projectId, kind: 'NonStandard', versionNumber: 1, label: 'N-B01', state: 'Released', items: baseline, createdBy: 'admin', createdAt: '2026-10-09T01:00:00Z', updatedBy: 'admin', updatedAt: '2026-10-09T01:00:00Z' }] }))
  await page.route('**/api/projects/*/release-packages', route => route.fulfill({ json: [{ id: 'published', projectId, number: 'RP-PUBLISHED', scope: 'NonStandardWithDrawing', state: 'Published', workflowVersion: 1, createdAt: '2026-10-09T00:00:00Z', publishedAt: '2026-10-09T01:00:00Z', selectedBomItemIds: [], standardBomSnapshot: [], nonStandardBomSnapshot: baseline, electricalBomSnapshot: [], steps: [] }] }))
  await page.route('**/api/projects/*/drawing-review-candidates', route => route.fulfill({ json: items.map((item, i) => ({ candidateId: `candidate-${i}`, bomItemId: item.id, modelDocumentId: `model-${i}`, drawingDocumentId: `drawing-${i}`, drawingNumber: item.drawingNumber, name: item.name, bomKinds: ['NonStandard'], modelRevision: 'W1', drawingRevision: 'W1', state: 'ApprovedCurrent', selectable: false, hasUnreleasedDrawingChanges: i === 7 || i === 9 })) }))
  await page.route('**/api/projects/*/drawing-reviews', route => route.fulfill({ json: [{ id: 'update-review', projectId, number: 'DR-UPDATE', state: 'Approved', createdAt: '2026-10-10T01:00:00Z', approvedAt: '2026-10-10T02:00:00Z', createdBy: 'designer', markups: [], items: [7, 9].map(i => ({ id: `review-${i}`, packageId: 'update-review', bomItemId: items[i]!.id, drawingNumber: `NS-${i}`, name: `零件${i}`, modelDocumentId: `model-${i}`, drawingDocumentId: `drawing-${i}`, modelRevision: 'W1', drawingRevision: 'W1', modelState: 'NotRequired', drawingState: 'Approved', effectiveModelVersionId: 'v2', effectiveDrawingVersionId: 'v2' })) }] }))
  await page.goto('/')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '账号' }).fill('admin')
  await page.getByLabel('登录PLM').getByRole('textbox', { name: '密码' }).fill('correct-password')
  await page.getByLabel('登录PLM').getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: /非标件/ }).click()
  await page.locator('.pdm-bom-publish-actions').getByRole('button', { name: '发布', exact: true }).click()
  const drawer = page.locator('.pdm-bom-release-drawer:not([data-pdm-genie-layer] *)')
  await expect(drawer.getByRole('combobox', { name: '发布类型', exact: true })).toHaveValue('NonStandardSupplement')
  await expect(drawer.locator('.release-change-tag')).toHaveCount(2)
  await expect(drawer).toContainText('NS-7')
  await expect(drawer).toContainText('NS-9')
  for (const checkbox of await drawer.locator('.pdm-edit-table.is-supplement tbody input[type="checkbox"]').all()) await expect(checkbox).toBeChecked()
  const changedChoices = drawer.locator('.pdm-edit-table.is-supplement tbody input[type="checkbox"]')
  await expect(changedChoices.first()).toBeEnabled()
  await changedChoices.first().uncheck()
  await expect(changedChoices.first()).not.toBeChecked()
  await expect(changedChoices.last()).toBeChecked()
  await expect(drawer.locator('.is-release-unselected')).toContainText('本次不发布')
  await page.screenshot({ path: testInfo.outputPath('nonstandard-two-drawing-updates.png') })
})

test('OPL uses the existing sidebar and a responsive right drawer on LAN HTTP', async ({ page }) => {
  test.setTimeout(90_000)
  await page.route('**/api/project-activities/mine', route => route.fulfill({ json: [] }))
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  const failedResponses: string[] = []
  page.on('response', response => { if (response.status() >= 400) failedResponses.push(`${response.status()} ${response.url()}`) })
  const childId = '22222222-2222-2222-2222-222222222222'
  const root = { id: projectId, code: 'PRJ-REAL-001', name: '真实装配项目', owner: '真实工程师', primaryProjectManager: 'admin', vaultLocation: 'D:/PDM/TEST', releaseLocation: 'D:/Release/TEST', isActive: true, quantity: 1, serialNumbers: [], designers: [], canReadContent: true }
  const child = { ...root, id: childId, code: 'PRJ-REAL-001-1', name: '子设备', parentProjectId: projectId, rootProjectId: projectId }
  await page.route('**/api/projects**', async route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/api/projects') return route.fulfill({ json: [root, child] })
    if (url.pathname.endsWith('/plan')) return route.fulfill({ json: null })
    if (url.pathname.endsWith('/budget')) return route.fulfill({ json: { projectId: url.pathname.split('/')[3], rows: [], orders: [], notes: [], budgetAmount: null, actualAmount: null, estimatedAmount: null, overrunAmount: null, canEdit: false, canViewReserve: false, canViewSettlement: false, rowVersion: 0, updatedBy: null, updatedAt: null } })
    if (url.pathname === `/api/projects/${projectId}`) return route.fulfill({ json: root })
    if (url.pathname === `/api/projects/${childId}`) return route.fulfill({ json: child })
    if (url.pathname.startsWith(`/api/projects/${childId}/`)) return route.fallback({ url: url.toString().replace(childId, projectId) })
    return route.fallback()
  })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  let saved = false
  let submitted = ''
  const issue = { id: 'opl-test', projectId: 'project-1', number: 1, description: '相机支架松动', priority: '高', status: '待处理', owner: 'admin', dueDate: '2026-10-10', solution: '', createdBy: 'admin', createdAt: '2026-10-12T00:00:00Z', completedAt: null, updatedBy: 'admin', updatedAt: '2026-10-12T00:00:00Z', rowVersion: 1, attachments: [] }
  await page.route(/\/api\/projects\/[^/]+\/opl(?:\/[^/]+)?$/, async route => {
    if (route.request().method() !== 'GET') { saved = true; submitted = route.request().postData() || ''; return route.fulfill({ json: issue }) }
    return route.fulfill({ json: { rows: [{ issue, canEdit: true, canComplete: true }, { issue: { ...issue, id: 'child-issue', number: 2, description: '子项目专属问题', relatedProjectId: childId }, canEdit: true, canComplete: true }], people: [{ username: 'admin', displayName: '系统管理员' }], rootProject: root, subprojects: [child] } })
  })
  const completedAt = new Date().toISOString()
  let completionRequested = false
  await page.route('**/api/projects/*/opl/*/complete', async route => {
    expect(route.request().postDataJSON()).toEqual({ expectedRowVersion: 1, notifyGroup: true })
    completionRequested = true
    return route.fulfill({ json: { ...issue, status: '已完成', completedAt, rowVersion: 2 } })
  })
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001', exact: true }).click()
  const sidebar = page.locator('.pdm-project-sidebar')
  await expect(page.locator('.pdm-project-family button[aria-current="page"] .pdm-project-family__identity strong')).toHaveText('PRJ-REAL-001')
  await expect(sidebar).not.toContainText('切换中…')
  const original = await sidebar.innerText()
  const geometry = await sidebar.boundingBox()
  await page.getByRole('button', { name: 'OPL', exact: true }).click()
  await expect(page.getByLabel('开口问题清单')).toBeVisible()
  await page.getByLabel('OPL显示方式').getByRole('button', { name: '列表', exact: true }).click()
  expect(await sidebar.innerText()).toBe(original)
  expect(await sidebar.boundingBox()).toEqual(geometry)
  await expect(page.locator('.opl-table')).toContainText('相机支架松动')
  await expect(page.locator('.opl-form')).toHaveCount(0)
  const oplSearch = page.locator('.opl-filters > .pdm-search-field')
  await expect.poll(async () => (await oplSearch.boundingBox())!.width).toBe(300)
  expect(await page.locator('body').evaluate(el => el.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-list.png') })
  await page.getByRole('button', { name: '新增问题', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: '新增开口问题' })
  await expect(drawer).toBeVisible()
  await expect.poll(async () => { const rect = await drawer.boundingBox(); return Math.abs(1600 - rect!.x - rect!.width - 12) }).toBeLessThan(2)
  const saveAction = drawer.getByRole('button', { name: '保存问题', exact: true })
  await expect(drawer.locator('.el-drawer__header').getByRole('button', { name: '保存问题', exact: true })).toBeVisible()
  await expect(drawer.locator('.pdm-panel-topbar-title [role="heading"]')).toHaveCSS('font-size', '16px')
  await expect(drawer.locator('.el-drawer__footer')).toHaveCount(0)
  const closeBounds = await drawer.locator('.el-drawer__close-btn').boundingBox()
  const actionBounds = await saveAction.boundingBox()
  expect(closeBounds!.x - actionBounds!.x - actionBounds!.width).toBeCloseTo(20, 0)
  for (const name of ['问题描述', '解决措施']) {
    expect((await drawer.getByRole('textbox', { name, exact: true }).boundingBox())!.height).toBeGreaterThanOrEqual(60)
  }
  await drawer.getByRole('button', { name: '保存问题', exact: true }).click()
  await expect(drawer).toContainText('请填写问题描述。')
  await drawer.getByRole('textbox', { name: '问题描述', exact: true }).fill('浏览器录入验证')
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-drawer.png') })
  await drawer.getByRole('button', { name: '取消', exact: true }).click()
  await page.getByRole('button', { name: '继续编辑', exact: true }).click()
  await expect(drawer).toBeVisible()
  await drawer.getByRole('button', { name: '保存问题', exact: true }).click()
  await expect(drawer).toBeHidden()
  expect(saved).toBe(true)
  expect(submitted).toContain('"relatedProjectId":null')
  await page.locator('.opl-table tbody tr').first().click()
  const edit = page.getByRole('dialog', { name: '编辑开口问题' })
  await expect(edit.getByRole('textbox', { name: '问题描述', exact: true })).toHaveValue('相机支架松动')
  await edit.getByRole('button', { name: '取消', exact: true }).click()
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001-1', exact: true }).click()
  await page.getByLabel('OPL显示方式').getByRole('button', { name: '列表', exact: true }).click()
  await expect(page.locator('.opl-table')).toContainText('子项目专属问题')
  await expect(page.locator('.opl-table')).not.toContainText('相机支架松动')
  await page.getByRole('button', { name: '新增问题', exact: true }).click()
  await expect(drawer.locator('.el-select').first()).toContainText('PRJ-REAL-001-1 · 子设备')
  await expect(drawer.locator('input[disabled]').first()).toHaveValue('PRJ-REAL-001 · 真实装配项目')
  await drawer.getByRole('textbox', { name: '问题描述', exact: true }).fill('子项目新增验证')
  await drawer.getByRole('button', { name: '保存问题', exact: true }).click()
  await expect(drawer).toBeHidden()
  expect(submitted).toContain(`"relatedProjectId":"${childId}"`)
  await page.getByRole('button', { name: '选择项目号 PRJ-REAL-001', exact: true }).click()
  await page.getByLabel('OPL显示方式').getByRole('button', { name: '列表', exact: true }).click()
  await expect(page.locator('.opl-table')).toContainText('相机支架松动')
  await expect(page.locator('.opl-table')).toContainText('子项目专属问题')
  await page.setViewportSize({ width: 1100, height: 760 })
  await expect(page.locator('.opl-table')).toBeVisible()
  await expect.poll(async () => {
    const searchBounds = (await oplSearch.boundingBox())!
    const filtersBounds = (await page.locator('.opl-filters').boundingBox())!
    return searchBounds.width <= filtersBounds.width && searchBounds.x + searchBounds.width <= filtersBounds.x + filtersBounds.width + 1
  }).toBe(true)
  expect((await oplSearch.boundingBox())!.width).toBe(300)
  expect(await page.locator('body').evaluate(el => el.scrollWidth <= innerWidth)).toBe(true)
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-narrow.png') })
  await page.getByRole('button', { name: '新增问题', exact: true }).click()
  await page.setViewportSize({ width: 600, height: 800 })
  await expect(drawer).toBeVisible()
  await expect.poll(async () => (await drawer.boundingBox())!.width).toBeLessThanOrEqual(600)
  const narrowHeader = await drawer.locator('.el-drawer__header').boundingBox()
  const narrowSave = await drawer.getByRole('button', { name: '保存问题', exact: true }).boundingBox()
  expect(narrowSave!.y).toBeGreaterThanOrEqual(narrowHeader!.y)
  expect(narrowSave!.y + narrowSave!.height).toBeLessThanOrEqual(narrowHeader!.y + narrowHeader!.height)
  await drawer.getByRole('button', { name: '取消', exact: true }).click()
  await page.setViewportSize({ width: 1600, height: 1000 })
  await expect(page.locator('.opl-table').getByRole('columnheader', { name: '子项目', exact: true })).toBeVisible()
  await expect(page.getByText('更新或完成后通知钉钉群', { exact: true })).toHaveCount(0)
  await page.locator('.opl-table').getByRole('button', { name: '完成', exact: true }).first().click()
  await expect(page.locator('.opl-table')).not.toContainText('相机支架松动')
  expect(completionRequested).toBe(true)
  await expect(page.getByRole('dialog', { name: '编辑开口问题' })).toBeHidden()
  await page.locator('.opl-filters .el-select').first().locator('.el-select__wrapper').click()
  await page.getByRole('option', { name: '全部状态', exact: true }).click()
  await expect(page.locator('.opl-table')).toContainText('相机支架松动')
  const expectedDate = await page.evaluate(value => new Date(value).toLocaleDateString('sv-SE'), completedAt)
  await expect(page.locator('.opl-table')).toContainText(expectedDate)
  await page.screenshot({ path: join(tmpdir(), 'pdm-opl-completed.png') })
  expect(errors, failedResponses.join('\n')).toEqual([])
})

test('custom BOM drawer keeps batch actions beside the header close button', async ({ page }) => {
  await page.setViewportSize({ width: 1518, height: 891 })
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  await page.locator('.pdm-edit-table tbody tr:not(.is-quick-entry)').first().getByLabel('选择物料').check()
  await page.getByRole('button', { name: '编辑', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '批量编辑BOM属性' })
  const header = dialog.locator(':scope > header')
  await expect(header.locator('.pdm-panel-topbar-title h3')).toHaveCSS('font-size', '16px')
  const save = header.getByRole('button', { name: '确认批量修改', exact: true })
  await expect(save).toBeVisible()
  await dialog.getByLabel('修改品牌').check()
  await dialog.getByPlaceholder('勾选后留空即清空').nth(2).fill('UPTON')
  await expect(save).toBeEnabled()
  const close = await header.getByRole('button', { name: '关闭批量编辑', exact: true }).boundingBox()
  const bounds = await save.boundingBox()
  expect(close!.x - bounds!.x - bounds!.width).toBeCloseTo(20, 0)
  await expect(dialog.locator(':scope > footer')).toHaveCount(0)
  await page.screenshot({ path: join(tmpdir(), 'pdm-custom-drawer-header-actions.png') })
  await header.getByRole('button', { name: '取消', exact: true }).click()
  await expect(dialog).toHaveCount(0)
})


test('project activity ticker rotates and opens effective events over LAN HTTP', async ({ page }) => {
  test.setTimeout(120000)
  await mockPlanCompanionPanels(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html><body></body></html>' }))
  await page.route('**/api/workbench**', route => route.fulfill({ json: { projects: [], notes: [], risks: [], scope: 'company', companyName: '测试公司' } }))
  const now = Date.now()
  let activities = [
    { id: 'activity-1', projectId, projectCode: 'P700017-11', releasePackageId: null, title: '项目计划变更已生效', content: '计划完成日期：2026/11/20 → 2026/11/25 · 张明鑫', createdAt: new Date(now - 2000).toISOString(), expiresAt: new Date(now + 86400000).toISOString(), important: true, target: 'overview', kind: 'Plan' },
    { id: 'activity-2', projectId, projectCode: 'P700017-11', releasePackageId: null, title: 'BOM增补/减少已发布', content: '新增需求 3 个 · 请查看发布明细', createdAt: new Date(now - 3000).toISOString(), expiresAt: new Date(now + 86400000).toISOString(), important: false, target: 'overview', kind: 'Release' },
  ]
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  await page.route('**/api/project-activities/mine', route => route.fulfill({ json: activities }))
  await page.goto('/')
  await page.getByRole('textbox', { name: '账号' }).fill('engineer')
  await page.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await expect(page).toHaveTitle(/UPTON|PLM/i)
  const ticker = page.locator('.pdm-project-activity')
  await expect(ticker).toBeVisible()
  await page.mouse.move(1, 300)
  const first = await ticker.locator('strong').textContent()
  await expect(ticker.locator('strong')).not.toHaveText(first!, { timeout: 9000 })
  await ticker.hover()
  const pausedText = await ticker.locator('strong').textContent()
  await page.waitForTimeout(6500)
  await expect(ticker.locator('strong')).toHaveText(pausedText!)
  await ticker.getByRole('button', { name: '暂停轮播', exact: true }).click()
  await page.mouse.move(1, 300)
  await page.screenshot({ path: join(tmpdir(), 'pdm-project-activity-desktop.png') })
  await page.locator('header.pdm-titlebar').screenshot({ path: join(tmpdir(), 'pdm-project-activity-header.png') })
  await ticker.locator('.pdm-project-activity__main').click()
  await expect(page.locator('.pdm-project-layout')).toBeVisible()
  await page.setViewportSize({ width: 1100, height: 768 })
  await page.screenshot({ path: join(tmpdir(), 'pdm-project-activity-compact.png') })
  const box = await ticker.boundingBox()
  expect(box && box.width > 150 && box.x + box.width <= 1100).toBeTruthy()
  // New important events notify once without stealing focus, polling uses the same authorized feed.
  activities = [{ ...activities[0]!, id: 'activity-3', title: '项目已暂停', kind: 'Status', createdAt: new Date().toISOString() }, ...activities]
  await expect(page.locator('.el-notification')).toContainText('项目已暂停', { timeout: 35000 })
  await page.waitForTimeout(6500)
  await expect(page.locator('.el-notification')).toHaveCount(0)
  expectNoRuntimeErrors(errors)
})

test('global visual rules keep header controls contained and business tables centered', async ({ page }, testInfo) => {
  test.setTimeout(120_000)
  await mockPlanCompanionPanels(page)
  await page.route('**/*jelly*.html*', route => new URL(route.request().url()).searchParams.has('import') ? route.fallback() : route.fulfill({ contentType: 'text/html', body: '<html></html>' }))
  await page.goto('/')
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('admin')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  await page.getByRole('button', { name: 'BOM', exact: true }).click()
  await page.getByRole('tab', { name: '标准件' }).click()
  const table = page.locator('.pdm-bom-table:visible').first()
  await expect(table.locator('tbody tr').first()).toBeVisible()
  await page.locator('.pdm-global-status__text').evaluate(element => { element.textContent = '较长的系统状态内容，用于检查标题栏操作始终可见。'.repeat(8) })
  for (const width of [1920, 1440, 1280, 1024, 834]) {
    await page.setViewportSize({ width, height: 900 })
    await expect.poll(() => page.locator('.pdm-titlebar').evaluate(element => {
      const outer = element.getBoundingClientRect()
      return [...element.querySelectorAll('button')].filter(button => button.getBoundingClientRect().width > 0).every(button => {
        const box = button.getBoundingClientRect()
        return box.left >= outer.left - 1 && box.right <= outer.right + 1 && box.top >= outer.top - 1 && box.bottom <= outer.bottom + 1
      })
    }), { message: `${width} 像素标题栏控件不越界` }).toBe(true)
    const alignment = await table.locator('th, td').evaluateAll(cells => cells.every(cell => {
      const style = getComputedStyle(cell)
      return style.textAlign === 'center' && style.verticalAlign === 'middle'
    }))
    expect(alignment).toBe(true)
    const fields = await page.locator('.pdm-bom-filters select').evaluateAll(elements => elements.map(element => ({ font: getComputedStyle(element).fontFamily, height: element.getBoundingClientRect().height })))
    expect(fields.length).toBeGreaterThan(0)
    expect(fields.every(field => field.font.includes('YaHei') && field.height === 28)).toBe(true)
  }
  await page.getByRole('searchbox', { name: '搜索BOM物料' }).fill('QA-VISUAL-NO-MATCH')
  await expect(table.locator('.pdm-empty-info')).toBeVisible()
  await expect(table.locator('.pdm-empty-info')).toHaveCSS('text-align', 'center')
  await page.screenshot({ path: testInfo.outputPath('narrow-empty-table.png') })
  await page.getByRole('button', { name: '系统管理员', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '个人设置' })
  await expect(dialog).toBeVisible()
  await expect(dialog.locator('.el-dialog__title')).toHaveCSS('font-size', '16px')
  const bounds = await dialog.boundingBox()
  expect(bounds!.x).toBeGreaterThanOrEqual(0)
  expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(834)
  await page.screenshot({ path: testInfo.outputPath('narrow-personal-dialog.png') })
  await expect(page.locator('vite-error-overlay')).toHaveCount(0)
})

test('purchase analysis navigation filters detail permissions and narrow LAN layout', async ({ page }) => {
  test.setTimeout(120_000)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()) })
  const permissions = ['purchase-analysis.view', 'purchase-analysis.cost.view', 'purchase-analysis.export', 'purchase-analysis.settings.manage', 'purchase-analysis.synchronize', 'standard-library.view']
  await page.route('**/api/auth/login', route => route.fulfill({ json: { accessToken: 'e2e-token', expiresAt: '2099-01-01T00:00:00Z', username: 'purchase-qa', displayName: '采购验收', role: 'Engineer', permissions,
    primaryCompanyId: 'org-ks', activeCompanyId: 'org-ks', activeCompanyName: '昆山阿普顿自动化系统有限公司', accessibleCompanies: [{ id: 'org-ks', name: '昆山阿普顿自动化系统有限公司', code: '7' }] } }))
  const metric = { key: 'material-key', code: '01020001423', name: '精密伺服电机及配套组件', unit: '个', currency: '人民币元（C001）', orders: 12, quantity: 480, amount: 486000,
    averagePrice: 1012.5, lastPrice: 1050, minPrice: 980, maxPrice: 1050, priceChange: 7.14, suppliers: 3, projects: 5, ordersPerMonth: 1, averageInterval: 20,
    averageBatch: 40, fragmentOrders: 8, smallOrders: 2, reason: '范围内采购12次，涉及5个项目、3家供应商；7天内相邻下单8次。', share: 65, cumulativeShare: 65, abc: 'A' }
  let canCost = true
  const requests: Record<string, unknown>[] = []
  await page.route('**/api/purchase-analysis/query', route => {
    const f = route.request().postDataJSON(); requests.push(f)
    const rows = f.query === '无匹配物料' ? [] : [metric]
    return route.fulfill({ json: { running: false, data: { status: { lastSuccess: '2026-11-11T03:00:00Z', from: '2024-11-12', through: '2026-11-11' },
      from: f.from, through: f.through, options: { organizations: [{ value: '7', label: '7' }], types: [{ value: 'PO01', label: '标准采购订单' }, { value: 'PO02', label: '委外采购订单' }],
        categories: [{ value: '01', label: '原材料（含下级）' }, { value: '0102', label: '机械外购件' }], suppliers: [{ value: 'S1', label: '昆山精密机电有限公司' }], buyers: [{ value: 'B1', label: '张三' }], projects: [{ value: '', label: '未关联项目' }], currencies: [{ value: 'C001', label: '人民币元' }], units: [{ value: '001', label: '个' }] },
      frequent: rows, volume: rows, spend: canCost ? rows : [], prices: canCost ? rows : [], fragmented: rows, suppliers: canCost ? rows : [],
      trend: [{ month: '2026-09', orders: 4, quantity: 180, amount: canCost ? 180000 : null, averagePrice: canCost ? 1000 : null }, { month: '2026-10', orders: 8, quantity: 300, amount: canCost ? 306000 : null, averagePrice: canCost ? 1020 : null }],
      priceComparisons: canCost ? [{ ...metric, name: '昆山精密机电有限公司' }] : [],
      details: rows.length ? [{ id: '1', date: '2026-10-01', orderNumber: 'PO20261001001', lineNumber: 10, typeName: '标准采购订单', organization: '7', materialCode: metric.code, materialName: metric.name, specification: '长型号测试-ABCDEFG-123456', brand: 'UPTON', supplierName: '昆山精密机电有限公司', buyerName: '张三', projectCode: 'KS202601', subprojectCode: '', quantity: 40, unitName: '个', unitPrice: canCost ? 1012.5 : null, netAmount: canCost ? 40500 : null, currency: metric.currency }] : [],
      detailCount: rows.length, orderCount: rows.length ? 12 : 0, materialCount: rows.length, supplierCount: rows.length ? 3 : 0, frequentCount: rows.length,
      amounts: canCost ? { '人民币元（C001）': rows.length ? 486000.63 : 0 } : {}, missingAmounts: 0, canCost, canExport: true, canSync: true, canConfigure: true,
      notices: ['采购次数按订单去重；金额为已核准订单未税金额。'] } } })
  })
  await page.route('**/api/purchase-analysis/settings', route => route.fulfill({ json: { revision: 1, organizations: ['7'], historyMonths: 24, intervalMinutes: 30, autoSync: true } }))
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.goto('/'); await expect(page).toHaveTitle(/UPTON|UPLM|PLM/)
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('purchase-qa'); await login.getByRole('textbox', { name: '密码' }).fill('test-password'); await login.getByRole('button', { name: '登录', exact: true }).click()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '采购分析', exact: true }).click()
  const panel = page.getByRole('region', { name: '采购分析', exact: true })
  await expect(panel).toBeVisible()
  await expect(panel.getByRole('heading', { name: '采购分析', exact: true })).toHaveCount(0)
  await expect(panel.getByText('从采购记录发现集中采购、议价与效率改善机会')).toHaveCount(0)
  await expect(panel.getByRole('tab')).toHaveCount(6)
  const groupLabels = await page.locator('.pdm-nav-group__label').allTextContents()
  expect(groupLabels).toContain('标准化')
  await expect(page.locator('.pdm-sidebar').getByRole('button', { name: '采购分析', exact: true })).toBeVisible()
  await expect(panel.getByRole('combobox', { name: '采购类型', exact: true })).toHaveCount(0)
  await expect(panel.getByRole('combobox', { name: '计量单位', exact: true })).toHaveCount(0)
  await expect(panel.getByRole('combobox', { name: '币种', exact: true })).toHaveCount(0)
  const actions = panel.locator('.purchase-analysis__actions')
  await expect(actions.getByRole('button')).toHaveText(['查询', '重置', '刷新', '导出', '同步', '采集设置', '分析条件'])
  const searchBox = (await panel.getByRole('textbox', { name: '采购关键词', exact: true }).boundingBox())!
  expect((await actions.boundingBox())!.y).toBeGreaterThanOrEqual(searchBox.y + searchBox.height)
  await expect(panel.locator('.purchase-analysis__amount strong')).toHaveText('486,000')
  await panel.getByRole('combobox', { name: '物料分类', exact: true }).locator('xpath=ancestor::div[contains(@class,"el-select__wrapper")]').click()
  await page.getByRole('option', { name: '机械外购件', exact: true }).click(); await page.keyboard.press('Escape')
  await panel.getByRole('button', { name: '查询', exact: true }).click()
  await expect.poll(() => requests.at(-1)?.categories).toEqual(['0102'])
  await panel.getByRole('button', { name: '分析条件', exact: true }).click()
  const min = panel.getByRole('spinbutton', { name: '数量下限', exact: true }); await min.fill('1.5'); await min.press('ArrowUp'); await expect(min).toHaveValue('2.5'); await min.press('ArrowDown'); await expect(min).toHaveValue('1.5')
  await panel.getByRole('button', { name: '分析条件', exact: true }).click()
  await page.screenshot({ path: join(tmpdir(), 'pdm-purchase-analysis-desktop.png'), animations: 'disabled' })
  await panel.getByRole('tab', { name: '价格差异', exact: true }).click(); await panel.getByRole('button', { name: '查看明细', exact: true }).click()
  const drawer = page.getByRole('dialog', { name: /采购明细/ }); await expect(drawer.getByText('PO20261001001', { exact: true })).toBeVisible()
  await expect(drawer.getByRole('heading', { name: '同料供应商价格对比' })).toBeVisible()
  await page.screenshot({ path: join(tmpdir(), 'pdm-purchase-analysis-detail.png'), animations: 'disabled' })
  await drawer.getByRole('button', { name: /close|关闭/i }).click()
  await panel.getByRole('button', { name: '采集设置', exact: true }).click(); const dialog = page.getByRole('dialog', { name: '采购分析采集设置' }); await expect(dialog).toBeVisible(); await dialog.getByRole('button', { name: '取消', exact: true }).click()
  await panel.getByRole('textbox', { name: '采购关键词', exact: true }).fill('无匹配物料'); await panel.getByRole('button', { name: '查询', exact: true }).click(); await expect(panel.getByText('当前条件下暂无分析结果')).toBeVisible()
  await panel.getByRole('button', { name: '重置', exact: true }).click(); await expect.poll(() => requests.at(-1)?.categories).toEqual([])
  canCost = false; await panel.getByRole('button', { name: '刷新', exact: true }).click(); await expect(panel.getByRole('tab')).toHaveCount(3); await expect(panel.getByText('采购订单未税金额', { exact: true })).toHaveCount(0)
  await page.setViewportSize({ width: 640, height: 900 }); await page.screenshot({ path: join(tmpdir(), 'pdm-purchase-analysis-narrow.png'), animations: 'disabled' })
  const bounds = await panel.locator('.purchase-analysis__filters').boundingBox(); expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(640)
  await expect(page.locator('vite-error-overlay')).toHaveCount(0); expectNoRuntimeErrors(errors)
})

test('project gallery uses cover-only pages and restores its position after image and range video preview', async ({ page }, testInfo) => {
  test.setTimeout(60_000)
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await page.setViewportSize({ width: 1640, height: 900 })
  await page.goto('/')
  const coverData = await page.evaluate(() => {
    const canvas = document.createElement('canvas')
    canvas.width = 320
    canvas.height = 200
    const drawing = canvas.getContext('2d')!
    const gradient = drawing.createLinearGradient(0, 0, 320, 200)
    gradient.addColorStop(0, '#0c2943')
    gradient.addColorStop(1, '#7f9baf')
    drawing.fillStyle = gradient
    drawing.fillRect(0, 0, 320, 200)
    drawing.fillStyle = '#f0c596'
    drawing.fillRect(110, 65, 90, 70)
    return canvas.toDataURL('image/jpeg').split(',')[1]!
  })
  const cover = Buffer.from(coverData, 'base64')
  // Synthetic VP8 recording with moving geometry used to exercise real HTTP range requests and seeking.
  const video = readFileSync(new URL('./fixtures/sampleGalleryVideo.webm', import.meta.url))
  const folderId = 'gallery-photo-folder'
  const galleryPath = `/api/projects/${projectId}/gallery`
  const records = Array.from({ length: 27 }, (_, index) => ({
    id: `media-${index}`, versionId: `version-${index}`, fileName: index === 1 ? '设备试运转.webm' : `装配照片 ${index + 1}.jpg`,
    description: index === 1 ? '出厂试运转' : '装配现场', kind: index === 1 ? 'video' : 'image',
    contentType: index === 1 ? 'video/webm' : 'image/jpeg', fileLength: 5_000_000, hasThumbnail: true,
    uploadedAt: '2026-12-04T10:00:00Z', folderPath: '照片视频 / 车间',
    canRename: index === 0, canDelete: index === 0, canPin: index === 0 || index === 25, isPinned: false,
  }))
  let listReads = 0
  let thumbnailReads = 0
  let allowFileEdits = true
  const originals: { path: string; range: string }[] = []
  await page.route(new RegExp(`${galleryPath}(?:\\?.*)?$`), route => {
    listReads++
    const query = new URL(route.request().url()).searchParams
    const kind = query.get('kind'), number = Number(query.get('page')), size = Number(query.get('pageSize'))
    const matching = records.filter(item => !kind || item.kind === kind)
      .map(item => allowFileEdits ? item : { ...item, canRename: false, canDelete: false, canPin: false })
      .sort((left, right) => Number(right.isPinned) - Number(left.isPinned))
    return route.fulfill({ headers: { 'Set-Cookie': `gallery-fixture=bound; HttpOnly; Path=${galleryPath}; SameSite=Strict` }, json: {
      folderId, folderName: '照片视频', items: matching.slice((number - 1) * size, number * size), page: number,
      pageSize: size, total: matching.length, mediaExpiresAt: '2099-12-04T10:00:00Z', canUpload: true,
      acceptedUploadExtensions: ['.jpg', '.webm'], maxUploadBytes: 2 * 1024 * 1024 * 1024,
      canPin: allowFileEdits, canBatchRecycle: allowFileEdits, selectionAsOf: '2026-12-04T11:00:00Z',
    } })
  })
  const batchCalls: { action: string; payload: import('../../src/types').ProjectGallerySelection }[] = []
  await page.route(new RegExp(`${galleryPath}/(pin|unpin|recycle)$`), route => {
    const action = new URL(route.request().url()).pathname.split('/').at(-1)!
    const payload: import('../../src/types').ProjectGallerySelection = route.request().postDataJSON()
    expect(payload.operationId).toMatch(/^[a-f0-9-]{36}$/)
    batchCalls.push({ action, payload })
    const targets = records.filter(item => payload.allMatching
      ? (!payload.kind || item.kind === payload.kind) && !payload.excludedIds?.includes(item.id)
        && item.uploadedAt <= payload.selectionAsOf!
      : payload.fileIds?.includes(item.id))
    const eligible = targets.filter(item => action === 'recycle' ? item.canDelete : item.canPin)
    const affected = eligible.filter(item => action === 'recycle' || item.isPinned !== (action === 'pin'))
    for (const item of affected) {
      if (action === 'recycle') records.splice(records.indexOf(item), 1)
      else item.isPinned = action === 'pin'
    }
    return route.fulfill({ json: { matched: eligible.length, changed: affected.length, skipped: payload.allMatching ? 0 : targets.length - eligible.length } })
  })
  await page.route(new RegExp(`${galleryPath}/[^/]+/[^/]+/thumbnail$`), route => {
    thumbnailReads++
    return route.fulfill({ contentType: 'image/jpeg', body: cover })
  })
  await page.route(new RegExp(`${galleryPath}/[^/]+/[^/]+/media$`), async route => {
    const path = new URL(route.request().url())
    const headers = await route.request().allHeaders()
    expect(headers.cookie).toContain('gallery-fixture=bound')
    expect(path.search).toBe('')
    originals.push({ path: path.pathname, range: headers.range ?? '' })
    if (!path.pathname.includes('/media-1/')) return route.fulfill({ contentType: 'image/jpeg', body: cover })
    const requestedRange = headers.range?.match(/^bytes=(\d+)-(\d*)$/)
    if (!requestedRange) return route.fulfill({ contentType: 'video/webm', headers: { 'Accept-Ranges': 'bytes' }, body: video })
    const start = Number(requestedRange[1]), end = requestedRange[2] ? Math.min(Number(requestedRange[2]), video.length - 1) : video.length - 1
    return route.fulfill({ status: 206, contentType: 'video/webm', body: video.subarray(start, end + 1),
      headers: { 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${start}-${end}/${video.length}` } })
  })
  await page.route(`**/api/projects/${projectId}/folders`, route => route.fulfill({ json: [
    { id: 'gallery-test-root', rootProjectId: projectId, folderKey: 'root', templateKey: 'root', name: '项目文件', purpose: 'Root', sortOrder: 0, isSystem: true, inheritPermissions: true, effectiveAccess: 1, permissions: [] },
    { id: folderId, rootProjectId: projectId, parentFolderId: 'gallery-test-root', folderKey: 'media', templateKey: 'media', name: '照片视频', purpose: 'Standard', sortOrder: 1, isSystem: true, inheritPermissions: true, effectiveAccess: 1, permissions: [] },
  ] }))
  let uploadFileName = ''
  let recycled = false
  const renameWrites: { fileId: string; name: string }[] = []
  await page.route(`**/api/projects/${projectId}/folders/${folderId}/file-uploads`, route => {
    const request = route.request().postDataJSON()
    uploadFileName = request.fileName
    expect(request.totalLength).toBe(cover.length)
    expect(request.sha256).toMatch(/^[a-fA-F0-9]{64}$/)
    return route.fulfill({ json: { id: 'gallery-upload-session', chunkSize: cover.length + 100 } })
  })
  await page.route('**/api/project-file-uploads/gallery-upload-session/chunks/0', route => route.fulfill({ status: 204 }))
  await page.route('**/api/project-file-uploads/gallery-upload-session/complete', route => {
    records.unshift({ ...records[0]!, id: 'uploaded-photo', versionId: 'uploaded-version', fileName: uploadFileName })
    return route.fulfill({ json: { id: 'uploaded-photo' } })
  })
  await page.route(new RegExp(`/api/projects/${projectId}/files/(media-0|uploaded-photo)$`), route => {
    const fileId = new URL(route.request().url()).pathname.split('/').at(-1)!
    const item = records.find(record => record.id === fileId)!
    if (route.request().method() === 'PATCH') {
      item.fileName = route.request().postDataJSON().name
      renameWrites.push({ fileId, name: item.fileName })
    } else {
      expect(route.request().method()).toBe('DELETE')
      records.splice(records.indexOf(item), 1)
      recycled = true
    }
    return route.fulfill({ json: item })
  })
  const login = page.getByLabel('登录PLM')
  await login.getByRole('textbox', { name: '账号' }).fill('engineer')
  await login.getByRole('textbox', { name: '密码' }).fill('correct-password')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  await enterProject(page)
  const navigation = page.getByRole('navigation', { name: '项目功能' })
  const began = performance.now()
  await navigation.getByRole('button', { name: '图库', exact: true }).click()
  const gallery = page.getByRole('region', { name: '项目图库', exact: true })
  const cards = gallery.locator('.project-gallery__card')
  const [firstPhotoMs, firstVideoCoverMs] = await Promise.all([0, 1].map(index =>
    expect.poll(() => cards.nth(index).locator('img').evaluate((image: HTMLImageElement) => image.naturalWidth))
      .toBe(320).then(() => Math.round(performance.now() - began))))
  await expect(cards).toHaveCount(24)
  const selectionBar = gallery.getByRole('group', { name: /^图库.*操作$/ })
  const selectedCount = selectionBar.locator('.project-gallery__selection-count')
  const firstPhotoCheckbox = gallery.getByRole('checkbox', { name: '选择 装配照片 1.jpg', exact: true })
  await expect(gallery.getByRole('checkbox')).toHaveCount(24)
  await expect(firstPhotoCheckbox).toBeEnabled()
  await expect(firstPhotoCheckbox).not.toBeChecked()
  await expect(gallery.getByRole('checkbox', { name: '选择 设备试运转.webm', exact: true })).toBeDisabled()
  await expect(selectedCount).toHaveText('已选 0 项')
  await expect(gallery.getByRole('button', { name: /^(多选|退出多选)$/ })).toHaveCount(0)
  await expect(cards.nth(3).locator('img')).toHaveAttribute('loading', 'eager')
  await expect(cards.nth(4).locator('img')).toHaveAttribute('loading', 'lazy')
  for (const index of [0, 1]) {
    const caption = gallery.locator('.project-gallery__item').nth(index).locator('.project-gallery__caption')
    await expect(caption).toHaveText(records[index]!.fileName)
    await expect(caption.locator('small')).toHaveCount(0)
  }
  await expect(gallery.locator('.project-gallery__play svg').first()).toBeVisible()
  await expect(gallery.getByRole('button', { name: /^重命名 |^删除 / })).toHaveCount(0)
  await expect.poll(() => gallery.getByRole('group', { name: '媒体类型', exact: true }).evaluate(group => {
    const [selected, other] = [...group.querySelectorAll('button')].map(button => getComputedStyle(button))
    const underline = getComputedStyle(group, '::before')
    return underline.height === '3px' || selected?.boxShadow !== other?.boxShadow || selected?.fontWeight !== other?.fontWeight
  })).toBe(true)
  const initialReads = listReads
  expect(initialReads).toBe(1)
  expect(originals).toHaveLength(0)
  const refresh = gallery.getByRole('button', { name: '刷新', exact: true })
  const layout = await selectionBar.boundingBox()
  const refreshLayout = await refresh.boundingBox()
  expect(layout).not.toBeNull()
  expect(refreshLayout).not.toBeNull()
  expect(layout!.x + layout!.width).toBeLessThanOrEqual(refreshLayout!.x + 1)
  expect(layout!.y).toBeLessThan(refreshLayout!.y + refreshLayout!.height)
  expect(refreshLayout!.y).toBeLessThan(layout!.y + layout!.height)
  await refresh.click()
  await expect(refresh).toBeEnabled()
  const refreshReads = listReads - initialReads
  expect(refreshReads).toBe(1)
  expect(originals).toHaveLength(0)
  const columnCount = () => gallery.locator('.project-gallery__grid').evaluate(grid => getComputedStyle(grid).gridTemplateColumns.split(/\s+/).length)
  for (const [width, columns] of [[1640, 4], [1040, 2], [635, 1]] as const) {
    await page.setViewportSize({ width, height: 900 })
    await expect.poll(columnCount).toBe(columns)
    if (columns === 1) {
      expect(await selectionBar.evaluate(group => {
        const refreshButton = Array.from(group.parentElement?.querySelectorAll('button') ?? [])
          .find(button => button.textContent?.trim() === '刷新')
        return Boolean(refreshButton && (group.compareDocumentPosition(refreshButton) & Node.DOCUMENT_POSITION_FOLLOWING))
      })).toBe(true)
      await expect(refresh).toBeVisible()
    }
    await page.screenshot({ path: testInfo.outputPath(`project-gallery-${columns}-columns.png`) })
  }
  const preview = page.getByRole('dialog', { name: '媒体预览', exact: true })
  const videoCard = gallery.getByRole('button', { name: '预览视频 设备试运转.webm', exact: true })
  const playCard = gallery.getByRole('button', { name: '播放视频 设备试运转.webm', exact: true })
  const pauseCard = gallery.getByRole('button', { name: '暂停视频 设备试运转.webm', exact: true })
  const inline = gallery.locator('video[aria-label="卡片视频 设备试运转.webm"]')
  await expect(inline).toHaveCount(0)
  await playCard.scrollIntoViewIfNeeded()
  const tap = (await playCard.boundingBox())!
  expect(tap.width).toBeCloseTo(66, 0)
  expect(tap.height).toBeCloseTo(66, 0)
  const centerButtonGeometry = (control: Locator) => control.evaluate(button => {
    const cover = button.closest('.project-gallery__item')!.querySelector('.project-gallery__cover')!.getBoundingClientRect()
    const play = button.getBoundingClientRect()
    return {
      width: play.width,
      height: play.height,
      offsetX: play.x + play.width / 2 - cover.x - cover.width / 2,
      offsetY: play.y + play.height / 2 - cover.y - cover.height / 2,
      iconWidth: button.querySelector('svg, .project-gallery__pause-icon')!.getBoundingClientRect().width,
      alpha: Number(getComputedStyle(button).backgroundColor.match(/, ([\d.]+)\)$/)?.[1]),
    }
  })
  const playGeometry = await centerButtonGeometry(playCard)
  expect(playGeometry.offsetX).toBeCloseTo(0, 0)
  expect(playGeometry.offsetY).toBeCloseTo(0, 0)
  expect(playGeometry.iconWidth).toBeCloseTo(27, 0)
  expect(playGeometry.alpha).toBeCloseTo(0.55, 2)
  const enlargeLayout = (await gallery.getByRole('button', { name: '放大视频 设备试运转.webm', exact: true }).boundingBox())!
  expect(enlargeLayout.width).toBeCloseTo(44, 0)
  expect(enlargeLayout.height).toBeCloseTo(44, 0)
  expect(enlargeLayout.x).toBeGreaterThan(tap.x)
  expect(enlargeLayout.y).toBeLessThan(tap.y)
  const desktopPointer = () => page.evaluate(() => matchMedia('(hover: hover) and (pointer: fine)').matches)
  expect(await desktopPointer()).toBe(true)
  await playCard.click()
  await expect(preview).toHaveCount(0)
  await expect(inline).toBeVisible()
  await expect(inline).toHaveAttribute('controls', '')
  await expect(inline).toHaveAttribute('controlslist', 'nodownload nofullscreen')
  const firstPlayer = (await inline.elementHandle())!
  await inline.evaluate((player: HTMLVideoElement) => { player.playbackRate = 0.125 })
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.currentTime)).toBeGreaterThan(0)
  const moveOutsideVideo = async () => {
    const toolbar = (await refresh.boundingBox())!
    await page.mouse.move(toolbar.x + toolbar.width / 2, toolbar.y + toolbar.height / 2)
  }
  const moveInsideVideo = async () => {
    const cover = (await inline.boundingBox())!
    await page.mouse.move(cover.x + cover.width / 4, cover.y + cover.height / 4)
  }
  await moveOutsideVideo()
  await expect(pauseCard).toHaveCSS('opacity', '0')
  await expect(pauseCard).toHaveCSS('pointer-events', 'none')
  const timeOutsideVideo = await inline.evaluate((player: HTMLVideoElement) => player.currentTime)
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement, prior) => !player.paused && player.currentTime > prior, timeOutsideVideo)).toBe(true)
  await moveInsideVideo()
  await expect(pauseCard).toHaveCSS('opacity', '1')
  await expect(pauseCard).toHaveCSS('pointer-events', 'auto')
  expect(await centerButtonGeometry(pauseCard)).toEqual(playGeometry)
  await pauseCard.focus()
  const centerToggle = (await pauseCard.elementHandle())!
  await pauseCard.click()
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused)).toBe(true)
  const pausedAt = await inline.evaluate((player: HTMLVideoElement) => player.currentTime)
  expect(pausedAt).toBeGreaterThan(0)
  await expect(playCard).toBeVisible()
  await expect(playCard).toBeFocused()
  expect(await playCard.evaluate((button, initialToggle) => button === initialToggle, centerToggle)).toBe(true)
  expect(await centerButtonGeometry(playCard)).toEqual(playGeometry)
  expect(await inline.evaluate((player: HTMLVideoElement) => player.currentTime)).toBeCloseTo(pausedAt, 4)

  await inline.evaluate((player: HTMLVideoElement) => { player.currentTime = 0.5 })
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused && !player.seeking && Math.abs(player.currentTime - 0.5) < 0.01)).toBe(true)
  const previousMediaReads = originals.filter(request => request.path.includes('/media-1/')).length
  await playCard.click()
  await expect(pauseCard).toBeVisible()
  await expect(pauseCard).toBeFocused()
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => !player.paused && player.currentTime > 0.5)).toBe(true)
  expect(await inline.evaluate((player, initialPlayer) => player === initialPlayer, firstPlayer)).toBe(true)
  expect(originals.filter(request => request.path.includes('/media-1/'))).toHaveLength(previousMediaReads)
  await expect(preview).toHaveCount(0)
  await moveOutsideVideo()
  await expect(pauseCard).toHaveCSS('opacity', '0')
  await page.keyboard.press('Tab')
  await page.keyboard.press('Shift+Tab')
  await expect(pauseCard).toBeFocused()
  await expect(pauseCard).toHaveCSS('opacity', '1')
  await page.keyboard.press('Space')
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused)).toBe(true)
  await page.keyboard.press('Space')
  await expect(pauseCard).toBeFocused()
  await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused)).toBe(false)

  const touch = await page.context().newCDPSession(page)
  try {
    await touch.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 })
    await expect.poll(desktopPointer).toBe(false)
    await pauseCard.evaluate(button => button.blur())
    await expect(pauseCard).toHaveCSS('opacity', '1')
    await expect(pauseCard).toHaveCSS('pointer-events', 'auto')
    const tapCenter = async () => {
      await touch.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: tap.x + tap.width / 2, y: tap.y + tap.height / 2 }] })
      await touch.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
    }
    await tapCenter()
    await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused)).toBe(true)
    await tapCenter()
    await expect.poll(() => inline.evaluate((player: HTMLVideoElement) => player.paused)).toBe(false)
  } finally {
    await touch.send('Emulation.setTouchEmulationEnabled', { enabled: false })
    await touch.detach()
  }
  await moveInsideVideo()
  await expect(pauseCard).toHaveCSS('opacity', '1')
  await page.screenshot({ path: testInfo.outputPath('project-gallery-card-video.png') })
  await firstPlayer.dispose()
  await centerToggle.dispose()
  await page.setViewportSize({ width: 1640, height: 900 })
  await gallery.getByRole('button', { name: '放大视频 设备试运转.webm', exact: true }).click()
  await expect(inline).toHaveCount(0)
  await expect(preview.locator('video')).toBeVisible()
  await expect(preview.locator('.project-gallery-preview__title').getByText('照片视频 / 车间', { exact: true })).toBeVisible()
  await expect(preview.getByRole('group', { name: '媒体操作' })).toHaveCount(0)
  await page.keyboard.press('Escape')
  await expect(preview).toHaveCount(0)
  await expect(videoCard).toBeFocused()
  const photo = gallery.getByRole('button', { name: '预览图片 装配照片 1.jpg', exact: true })
  await photo.click()
  await expect(preview).toBeVisible()
  await expect(preview.locator('.project-gallery-preview__title').getByText('照片视频 / 车间', { exact: true })).toBeVisible()
  await expect(preview.getByRole('button', { name: '关闭预览', exact: true })).toBeFocused()
  const previewPhoto = preview.locator('img')
  await preview.getByRole('button', { name: '向右旋转', exact: true }).click()
  await expect(previewPhoto).toHaveClass('is-quarter-turn')
  await expect(previewPhoto).toHaveAttribute('style', /--photo-rotation: 90deg/)
  const themeColors = await preview.evaluate(dialog => {
    const root = document.documentElement
    const initial = root.dataset.pdmColorScheme
    const viewport = dialog.querySelector('.project-gallery-preview__viewport')!
    const colors = (theme: 'light' | 'dark') => {
      root.dataset.pdmColorScheme = theme
      return [getComputedStyle(dialog).backgroundColor, getComputedStyle(viewport).backgroundColor]
    }
    const light = colors('light'), dark = colors('dark')
    if (initial) root.dataset.pdmColorScheme = initial
    else delete root.dataset.pdmColorScheme
    return { light, dark }
  })
  expect(themeColors.light[0]).not.toEqual(themeColors.dark[0])
  expect(themeColors.light[1]).not.toEqual(themeColors.dark[1])
  await preview.getByRole('button', { name: '放大图片', exact: true }).click()
  await expect(preview.getByRole('button', { name: '恢复原比例', exact: true })).toHaveText('150%')
  await preview.getByRole('button', { name: '向左旋转', exact: true }).click()
  await expect(previewPhoto).toHaveAttribute('style', /--photo-rotation: 0deg/)
  // Verify that single-file ordering changes without leaving the active preview.
  await preview.getByRole('button', { name: '置顶 装配照片 1.jpg', exact: true }).click()
  await expect(preview.getByRole('button', { name: '取消置顶 装配照片 1.jpg', exact: true })).toBeVisible()
  await expect(cards.first().locator('.project-gallery__pin')).toBeVisible()
  await preview.getByRole('button', { name: '取消置顶 装配照片 1.jpg', exact: true }).click()
  await expect(preview.getByRole('button', { name: '置顶 装配照片 1.jpg', exact: true })).toBeEnabled()
  await page.keyboard.press('ArrowRight')
  await expect(preview.locator('video')).toBeVisible()
  await expect(preview.getByRole('button', { name: '向右旋转', exact: true })).toHaveCount(0)
  await expect(preview.locator('video')).toHaveAttribute('controlslist', 'nodownload')
  await expect.poll(() => preview.locator('video').evaluate((player: HTMLVideoElement) => player.readyState)).toBeGreaterThanOrEqual(1)
  expect(originals.some(request => request.path.includes('/media-1/') && request.range.startsWith('bytes='))).toBe(true)
  await page.keyboard.press('Escape')
  await expect(preview).toHaveCount(0)
  await expect(photo).toBeFocused()
  await playCard.click()
  await expect(inline).toBeVisible()
  await page.evaluate(() => window.dispatchEvent(new Event('pdm-authorization-changed')))
  await expect(inline).toHaveCount(0)
  await expect(cards).toHaveCount(24)
  await playCard.click()
  await expect(inline).toBeVisible()
  await gallery.getByRole('button', { name: '下一页', exact: true }).click()
  await expect(inline).toHaveCount(0)
  await expect(cards).toHaveCount(3)
  await gallery.getByRole('button', { name: '视频', exact: true }).click()
  await expect(cards).toHaveCount(1)
  await expect(videoCard).toBeVisible()
  await gallery.getByRole('button', { name: '图片', exact: true }).click()
  await expect(cards).toHaveCount(24)
  await expect(gallery.getByRole('button', { name: '上传文件', exact: true })).toBeEnabled()
  const beforeUploadReads = listReads
  await gallery.locator('input[type="file"]').setInputFiles({ name: '上传实测.jpg', mimeType: 'image/jpeg', buffer: cover })
  await expect(gallery.getByRole('button', { name: '预览图片 上传实测.jpg', exact: true })).toBeVisible()
  const uploadReads = listReads - beforeUploadReads
  expect(uploadReads).toBe(1)
  await gallery.getByRole('checkbox', { name: '选择 上传实测.jpg', exact: true }).check()
  await gallery.getByRole('button', { name: '上传实测.jpg', exact: true }).click()
  const cardName = gallery.getByRole('textbox', { name: '文件名称', exact: true })
  await expect(cardName).toBeFocused()
  const savedUploadedName = '上传实测改名.jpg'
  await cardName.fill(savedUploadedName)
  await page.screenshot({ path: testInfo.outputPath('project-gallery-card-inline-name.png') })
  const blank = await gallery.locator('.project-gallery__toolbar').evaluate(toolbar => {
    const rect = toolbar.getBoundingClientRect()
    const x = rect.left + rect.width / 2, y = rect.bottom - 3
    if (document.elementFromPoint(x, y) !== toolbar) throw new Error('图库工具栏未留出用于提交改名的空白区域。')
    return { x, y }
  })
  const beforeBlurRename = listReads
  await page.mouse.click(blank.x, blank.y)
  await expect(cardName).toHaveCount(0)
  await expect(preview).toHaveCount(0)
  await expect(gallery.getByRole('button', { name: savedUploadedName, exact: true })).toBeVisible()
  expect(renameWrites).toEqual([{ fileId: 'uploaded-photo', name: savedUploadedName }])
  expect(listReads - beforeBlurRename).toBe(1)
  const uploadedCheckbox = gallery.getByRole('checkbox', { name: `选择 ${savedUploadedName}`, exact: true })
  await expect(uploadedCheckbox).toBeChecked()
  await uploadedCheckbox.uncheck()
  await firstPhotoCheckbox.check()
  await photo.click()
  await preview.getByRole('button', { name: '删除 装配照片 1.jpg', exact: true }).click()
  const edit = preview.locator('.el-message-box:visible')
  await expect(edit).toBeVisible()
  allowFileEdits = false
  await page.evaluate(() => window.dispatchEvent(new Event('pdm-authorization-changed')))
  await expect(preview).toHaveCount(0)
  await expect(page.locator('.el-message-box:visible')).toHaveCount(0)
  await expect(firstPhotoCheckbox).toBeDisabled()
  await expect(firstPhotoCheckbox).not.toBeChecked()
  await expect(selectionBar).toHaveCount(0)
  await photo.click()
  await expect(preview.getByRole('group', { name: '媒体操作' })).toHaveCount(0)
  await preview.getByRole('button', { name: '关闭预览', exact: true }).click()
  allowFileEdits = true
  await page.evaluate(() => window.dispatchEvent(new Event('pdm-authorization-changed')))
  await firstPhotoCheckbox.check()
  await photo.click()
  await preview.getByRole('button', { name: '装配照片 1.jpg', exact: true }).click()
  const inlineName = preview.getByRole('textbox', { name: '文件名称', exact: true })
  await inlineName.fill('错误扩展名.png')
  await inlineName.press('Enter')
  await expect(preview.getByRole('alert')).toContainText('保留原扩展名')
  await inlineName.press('Escape')
  await expect(preview).toBeVisible()
  await expect(inlineName).toHaveCount(0)
  await preview.getByRole('button', { name: '装配照片 1.jpg', exact: true }).click()
  const beforeRenameReads = listReads
  await inlineName.fill('装配照片已重命名.jpg')
  await inlineName.press('ArrowLeft')
  await inlineName.press('Enter')
  await expect(edit).toHaveCount(0)
  await expect(preview.getByRole('heading', { name: '装配照片已重命名.jpg', exact: true })).toBeVisible()
  await expect(gallery.getByRole('button', { name: '预览图片 装配照片已重命名.jpg', exact: true })).toBeVisible()
  await expect(gallery.getByRole('checkbox', { name: '选择 装配照片已重命名.jpg', exact: true })).toBeChecked()
  const renameReads = listReads - beforeRenameReads
  expect(renameReads).toBe(1)
  expect(renameWrites).toEqual([
    { fileId: 'uploaded-photo', name: savedUploadedName }, { fileId: 'media-0', name: '装配照片已重命名.jpg' },
  ])
  await preview.getByRole('button', { name: '删除 装配照片已重命名.jpg', exact: true }).click()
  await expect(edit).toContainText('历史版本会保留')
  const beforeRecycleReads = listReads
  await edit.getByRole('button', { name: '移入回收站', exact: true }).click()
  await expect(preview.getByRole('heading', { name: '装配照片 3.jpg', exact: true })).toBeVisible()
  await expect(gallery.getByRole('button', { name: '预览图片 装配照片已重命名.jpg', exact: true })).toHaveCount(0)
  expect(recycled).toBe(true)
  const recycleReads = listReads - beforeRecycleReads
  expect(recycleReads).toBe(1)
  await preview.getByRole('button', { name: '关闭预览', exact: true }).click()
  await expect.poll(columnCount).toBe(4)
  const checkboxGeometry = await uploadedCheckbox.evaluate(input => {
    const overlay = input.closest('.project-gallery__check')!
    const cover = overlay.closest('.project-gallery__item')!.querySelector('.project-gallery__cover')!.getBoundingClientRect()
    const check = input.getBoundingClientRect()
    const hitArea = overlay.getBoundingClientRect()
    return { top: check.top - cover.top, left: check.left - cover.left, width: hitArea.width, height: hitArea.height,
      background: getComputedStyle(overlay).backgroundColor }
  })
  expect(checkboxGeometry.background).toBe('rgba(0, 0, 0, 0)')
  expect(checkboxGeometry.top).toBeGreaterThanOrEqual(2)
  expect(checkboxGeometry.top).toBeLessThanOrEqual(10)
  expect(checkboxGeometry.left).toBeGreaterThanOrEqual(2)
  expect(checkboxGeometry.left).toBeLessThanOrEqual(10)
  expect(checkboxGeometry.width).toBeGreaterThanOrEqual(40)
  expect(checkboxGeometry.height).toBeGreaterThanOrEqual(40)
  await uploadedCheckbox.check()
  await expect(selectedCount).toHaveText('已选 1 项')
  await uploadedCheckbox.uncheck()
  await expect(selectedCount).toHaveText('已选 0 项')
  const beforeAllReads = listReads
  await selectionBar.getByRole('button', { name: '全选', exact: true }).click()
  await expect(selectedCount).toContainText('已选当前筛选结果 26 项')
  await page.screenshot({ path: testInfo.outputPath('project-gallery-selection-checkbox.png') })
  expect(listReads).toBe(beforeAllReads)
  await expect(gallery.getByRole('button', { name: savedUploadedName, exact: true })).toBeEnabled()
  await expect(gallery.getByRole('checkbox', { name: '选择 装配照片 3.jpg', exact: true })).toBeDisabled()
  await uploadedCheckbox.uncheck()
  await gallery.getByRole('button', { name: '下一页', exact: true }).click()
  await expect(gallery.getByRole('checkbox', { name: '选择 装配照片 26.jpg', exact: true })).toBeChecked()
  const batchPinStart = performance.now()
  const beforeBatchPinReads = listReads
  await selectionBar.getByRole('button', { name: '批量置顶', exact: true }).click()
  const batchNotice = selectionBar.locator('p.project-gallery__batch-status[role="status"]')
  await expect(batchNotice).toHaveText('已置顶 1 项。')
  const noticeLayout = (await batchNotice.boundingBox())!
  const countLayout = (await selectedCount.boundingBox())!
  expect(noticeLayout.x + noticeLayout.width).toBeLessThanOrEqual(countLayout.x + 1)
  expect(noticeLayout.y).toBeLessThan(countLayout.y + countLayout.height)
  expect(countLayout.y).toBeLessThan(noticeLayout.y + noticeLayout.height)
  await expect(gallery.getByRole('button', { name: '上一页', exact: true })).toBeEnabled()
  const batchPinMs = Math.round(performance.now() - batchPinStart)
  expect(listReads - beforeBatchPinReads).toBe(1)
  expect(batchCalls.at(-1)).toMatchObject({ action: 'pin', payload: {
    allMatching: true, excludedIds: ['uploaded-photo'], kind: 'image', selectionAsOf: '2026-12-04T11:00:00Z',
  } })
  await gallery.getByRole('button', { name: '上一页', exact: true }).click()
  await expect(cards.first()).toHaveAttribute('aria-label', '预览图片 装配照片 26.jpg')
  await uploadedCheckbox.check()
  await selectionBar.getByRole('button', { name: '批量移入回收站', exact: true }).click()
  const batchConfirm = page.locator('.el-message-box:visible')
  await batchConfirm.getByRole('button', { name: '取消', exact: true }).click()
  expect(batchCalls).toHaveLength(3)
  await selectionBar.getByRole('button', { name: '批量移入回收站', exact: true }).click()
  const batchRecycleStart = performance.now()
  const beforeBatchRecycleReads = listReads
  await batchConfirm.getByRole('button', { name: '移入回收站', exact: true }).click()
  await expect(uploadedCheckbox).toHaveCount(0)
  const batchRecycleMs = Math.round(performance.now() - batchRecycleStart)
  expect(listReads - beforeBatchRecycleReads).toBe(1)
  expect(batchCalls.at(-1)).toMatchObject({ action: 'recycle', payload: { fileIds: ['uploaded-photo'] } })
  await expect(selectedCount).toHaveText('已选 0 项')
  await expect(gallery.getByRole('button', { name: '图片', exact: true })).toHaveAttribute('aria-pressed', 'true')
  await gallery.getByRole('button', { name: '打开文件夹', exact: true }).click()
  await expect(page.getByRole('heading', { name: '照片视频', exact: true })).toBeVisible()
  console.log(`项目图库模拟接口 ${records.length} 个媒体，封面 ${cover.length} 字节，首个图片封面 ${firstPhotoMs} 毫秒，首个视频封面 ${firstVideoCoverMs} 毫秒，缩略图 ${thumbnailReads} 次，播放及预览原件 ${originals.length} 次。`)
  console.log(`列表请求总计 ${listReads} 次，首次展示 ${initialReads} 次，刷新 ${refreshReads} 次，上传后 ${uploadReads} 次，改名后 ${renameReads} 次，移入回收站后 ${recycleReads} 次。`)
  console.log(`跨页全选无额外列表请求，批量置顶 ${batchPinMs} 毫秒，批量回收 ${batchRecycleMs} 毫秒，两项操作各执行一次写入和一次列表刷新。`)
  expectNoRuntimeErrors(errors)
})
