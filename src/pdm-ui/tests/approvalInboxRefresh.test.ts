import { flushPromises, mount } from '@vue/test-utils'
import { h } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { usePdmWorkspace } from '../src/composables/usePdmWorkspace'
import { sessionKey } from '../src/plmStorage'

const release = '/api/approval-tasks/mine'
const validation = '/api/validation-plan-approval-tasks/mine'
const quality = '/api/quality/validation-plan-approval-tasks/mine'
const messages = '/api/notifications/mine?take=200&includePopups=true&groupStockAlerts=true&includePlanTodos=true&includeWorkItems=true'
const permission = '/api/materials/notification-permission'
const codes = '/api/material-code/applications?status=Pending'
const sync = '/api/material-sync-tasks?ordinaryOnly=true'
const routes = [release, validation, quality, messages, permission, codes, sync]
const json = (data: unknown, status = 200) => new Response(JSON.stringify(data), { status })
const session = (username: string, activeCompanyId = 'company1') => ({
  username, accessToken: username + activeCompanyId, activeCompanyId, role: 'Engineer',
  permissions: ['project.view', 'material.view'], expiresAt: '2099-01-01T00:00:00Z',
})
const requests: string[] = []
const override = new Map<string, () => Response | Promise<Response>>()
let workspace: ReturnType<typeof usePdmWorkspace>
let unmount: () => void
let revision: string

function delay(path: string) {
  let resolve!: (response: Response) => void
  const pending = new Promise<Response>(complete => { resolve = complete })
  override.set(path, () => pending)
  return resolve
}

beforeEach(async () => {
  localStorage.clear()
  localStorage.setItem(sessionKey, JSON.stringify(session('first')))
  requests.length = 0
  override.clear()
  revision = '原'
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = new URL(String(input), location.href)
    const path = url.pathname + url.search
    requests.push(path)
    const response = override.get(path)
    if (response) return response()
    if (path === permission) return json({ enabled: true })
    if (path === messages) return json({ notifications: [{ id: revision + path, category: 'System' }], popupNotificationIds: [] })
    if (routes.includes(path)) return json([{ id: revision + path, canDecide: true }])
    if (path === '/api/organization-directory') return json({ users: [], units: [] })
    if (path === '/api/auth/me') return json({ username: 'first' })
    if (path === '/health') return json({ status: 'ok' })
    return json([])
  }))
  const wrapper = mount({ setup() { workspace = usePdmWorkspace(); return () => h('div') } })
  unmount = () => wrapper.unmount()
  await flushPromises()
  await vi.waitFor(() => expect(workspace.ready.value).toBe(true))
  expect(workspace.myApprovalTasks.value.map(item => item.id)).toEqual([release, validation, quality].map(path => '原' + path))
  expect(requests.filter(path => path === permission)).toHaveLength(1)
  requests.length = 0
  revision = '新'
})

afterEach(() => {
  unmount()
  localStorage.clear()
  vi.unstubAllGlobals()
})

describe('待办与消息分组刷新', () => {
  it.each([403, 404])('质量验收返回 %i 时只清除该来源，保留其他有效审批', async status => {
    override.set(quality, () => json({}, status))
    await workspace.loadMyApprovalTasks()
    expect(workspace.myApprovalTasks.value.map(item => item.id)).toEqual(['新' + release, '新' + validation])
    expect(requests.filter(path => path === permission)).toHaveLength(1)
  })

  it('料品同步和验证计划失败不影响其他分组，重试后消除过期提示', async () => {
    for (const path of [sync, validation]) override.set(path, () => json({ title: 'network error' }, 503))
    await workspace.refreshApprovalInbox()
    expect([...requests].sort()).toEqual([...routes].sort())
    expect(workspace.materialSyncTasks.value[0].id).toBe('原' + sync)
    expect(workspace.myApprovalTasks.value.map(item => item.id)).toEqual(['新' + release, '原' + validation, '新' + quality])
    expect(workspace.notifications.value[0].id).toBe('新' + messages)
    expect(workspace.materialCodeApprovalTasks.value[0].id).toBe('新' + codes)
    expect(workspace.approvalInboxNotice.value).toContain('验证计划审批')
    expect(workspace.approvalInboxNotice.value).toContain('料品同步任务')
    expect(workspace.approvalInboxNotice.value).not.toContain('network error')
    override.clear()
    await workspace.refreshApprovalInbox()
    expect(workspace.materialSyncTasks.value[0].id).toBe('新' + sync)
    expect(workspace.myApprovalTasks.value[1].id).toBe('新' + validation)
    expect(workspace.approvalInboxNotice.value).toBe('')
  })

  it('刷新权限拒绝后即使消息失败也清空料品数据，不再请求两份明细', async () => {
    override.set(permission, () => json({}, 403))
    override.set(messages, () => json({}, 503))
    await workspace.reload()
    expect(workspace.canReceiveMaterialNotifications.value).toBe(false)
    expect(workspace.materialCodeApprovalTasks.value).toEqual([])
    expect(workspace.materialSyncTasks.value).toEqual([])
    expect(requests).not.toContain(sync)
    expect(requests).not.toContain(codes)
    expect(workspace.notifications.value[0].id).toBe('原' + messages)
    expect(workspace.approvalInboxNotice.value).toContain('系统消息')
  })

  it('慢请求期间先展示已返回的消息，重叠轮询不重复查询，退出后忽略迟到结果', async () => {
    const complete = delay(sync)
    const pending = workspace.refreshApprovalInbox()
    await flushPromises()
    await workspace.refreshApprovalInbox()
    expect(workspace.notifications.value[0].id).toBe('新' + messages)
    expect([...requests].sort()).toEqual([...routes].sort())
    workspace.logout()
    complete(json([{ id: '旧会话' }]))
    await pending
    expect(workspace.materialSyncTasks.value).toEqual([])
    expect(workspace.myApprovalTasks.value).toEqual([])
    expect(workspace.notifications.value).toEqual([])
  })

  it.each([['first', 'company2'], ['second', 'company1']])('跨账号或公司切换后拒绝迟到的权限及数据 %s %s', async (username, company) => {
    const complete = delay(permission)
    const pending = workspace.loadMyApprovalTasks()
    await flushPromises()
    window.dispatchEvent(new StorageEvent('storage', { key: sessionKey, newValue: JSON.stringify(session(username, company)) }))
    await flushPromises()
    complete(json({ enabled: true }))
    await pending
    expect(workspace.canReceiveMaterialNotifications.value).toBe(false)
    expect(workspace.myApprovalTasks.value).toEqual([])
    expect(workspace.materialCodeApprovalTasks.value).toEqual([])
    expect(requests).not.toContain(sync)
    override.clear()
    await workspace.refreshApprovalInbox()
    expect(workspace.materialSyncTasks.value[0].id).toBe('新' + sync)
  })

  it('登录失效时停止沿用旧列表', async () => {
    override.set(messages, () => json({}, 401))
    await workspace.refreshApprovalInbox()
    expect(workspace.authenticated.value).toBe(false)
    expect(workspace.notifications.value).toEqual([])
    expect(workspace.myApprovalTasks.value).toEqual([])
  })
})
