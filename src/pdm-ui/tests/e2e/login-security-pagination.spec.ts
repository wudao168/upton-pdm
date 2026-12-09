import { expect, test } from '@playwright/test'

test('large login history renders a bounded page and searches every session', async ({ page }) => {
  const sessionCount = 4138
  const makeSession = (index: number) => ({
    id: `session-${index}`, type: 'web', machine: `验收终端 ${index}`, version: '1', revoked: index === sessionCount - 1,
    createdAt: new Date(Date.UTC(2026, 11, 2, 2, 0, index)).toISOString(),
    lastSeenAt: new Date(Date.UTC(2026, 11, 2, 2, 0, index)).toISOString(),
  })
  let reads = 0
  let revokedSession = ''
  await page.route('**/health', route => route.fulfill({ json: { status: 'ok' } }))
  await page.route('**/api/**', route => {
    const pathname = new URL(route.request().url()).pathname
    if (pathname === '/api/auth/login') return route.fulfill({ json: {
      accessToken: 'login-security-fixture', expiresAt: '2099-01-01T00:00:00Z', username: 'qa-user', displayName: '权限验收人员', role: 'Administrator',
      permissions: ['system.login-policy.manage'], activeCompanyId: 'qa-company',
    } })
    if (pathname === '/api/login-security') {
      reads++
      return route.fulfill({ json: { policy: { singleSessionEnabled: false, deviceBindingEnabled: false, version: '1' }, canEditPolicy: true, users: [
        { username: 'qa-user', devices: [], sessions: Array.from({ length: sessionCount - 1 }, (_, index) => makeSession(index + 1)) },
        { username: 'qa-older', devices: [], sessions: [makeSession(0)] },
      ] } })
    }
    if (route.request().method() === 'DELETE' && pathname.includes('/login-security/users/')) {
      revokedSession = pathname.split('/').at(-1) ?? ''
      return route.fulfill({ json: true })
    }
    return route.fulfill({ json: [] })
  })
  await page.setViewportSize({ width: 1024, height: 768 })
  await page.goto('/', { waitUntil: 'domcontentloaded' })
  const login = page.getByRole('form', { name: '登录PLM' })
  await login.getByRole('textbox', { name: '账号' }).fill('qa-user')
  await login.getByRole('textbox', { name: '密码' }).fill('fixture')
  await login.getByRole('button', { name: '登录', exact: true }).click()
  const start = performance.now()
  await page.locator('.pdm-sidebar').getByRole('button', { name: '系统设置', exact: true }).click()
  await page.getByRole('button', { name: '登录安全', exact: true }).click()
  const panel = page.getByRole('region', { name: '登录安全设置' })
  const table = panel.getByRole('table').last()
  await expect(table.locator('tbody tr')).toHaveCount(50)
  test.info().annotations.push({ type: 'ready-ms', description: String(Math.round(performance.now() - start)) })
  await expect(table.getByRole('row').filter({ hasText: `验收终端 ${sessionCount - 1}` }).getByRole('button', { name: '强制下线' })).toBeDisabled()
  await panel.locator('.session-pages button.btn-next').click()
  await expect(table.getByText(`验收终端 ${sessionCount - 51}`, { exact: true })).toBeVisible()
  const search = panel.getByRole('searchbox', { name: '搜索账号或电脑' })
  await search.fill('qa-older')
  await search.press('Enter')
  await expect(table.locator('tbody tr')).toHaveCount(1)
  await expect(table.getByText('验收终端 0', { exact: true })).toBeVisible()
  expect(reads).toBe(1)
  page.once('dialog', dialog => dialog.accept())
  await table.getByRole('button', { name: '强制下线', exact: true }).click()
  await expect(panel.getByRole('status').filter({ hasText: '该登录会话已下线' })).toBeVisible()
  expect(revokedSession).toBe('session-0')
  await search.fill('')
  await expect(table.locator('tbody tr')).toHaveCount(50)
  await expect(table.getByText(`验收终端 ${sessionCount - 1}`, { exact: true })).toBeVisible()
})
