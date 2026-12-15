import { flushPromises, mount } from '@vue/test-utils'
import { h } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { usePdmWorkspace } from '../src/composables/usePdmWorkspace'
import { sessionKey } from '../src/plmStorage'

const warning = '图档“UNIT-PART.SLDPRT”（修订 W1，配置“默认”）的计量单位“10”待核实，已保留原工作 BOM。请核对单位属性及映射，使用有效的 U9C 单位后重新存档或更新映射。'
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status })
let workspace: ReturnType<typeof usePdmWorkspace>
let unmount: () => void
let source: () => Response | Promise<Response>
let calls: number

beforeEach(async () => {
  localStorage.clear()
  localStorage.setItem(sessionKey, JSON.stringify({ username: 'reader', accessToken: 'test-reader', activeCompanyId: 'company',
    role: 'Engineer', permissions: ['project.view'], expiresAt: '2099-01-01T00:00:00Z' }))
  calls = 0
  source = () => json({ detail: warning }, 400)
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const path = new URL(String(input), location.href).pathname
    if (path.endsWith('/bom-source-data')) { calls++; return source() }
    if (path === '/health') return json({ status: 'ok' })
    if (path === '/api/organization-directory') return json({ users: [], units: [] })
    if (path === '/api/auth/me') return json({ username: 'reader' })
    if (path === '/api/projects/A') return json({ ...workspace.project.value, vaultLocation: 'vault', releaseLocation: 'release' })
    return json([])
  }))
  const wrapper = mount({ setup() { workspace = usePdmWorkspace(); return () => h('div') } })
  unmount = () => wrapper.unmount()
  await flushPromises()
  await vi.waitFor(() => expect(workspace.ready.value).toBe(true))
  workspace.project.value = { ...workspace.project.value, id: 'A', permissionSchemaVersion: 2,
    canReadContent: true, effectiveProjectPermissions: ['project.tab.bom.view', 'bom.mechanical.row.view'] }
})
afterEach(() => { unmount(); localStorage.clear(); vi.unstubAllGlobals() })

describe('只读图档源数据', () => {
  it('C3 仅有电气件查看时不读取机械源数据', async () => {
    workspace.project.value.effectiveProjectPermissions = ['project.tab.bom.view', 'bom.electrical.row.view']
    await workspace.ensureBomSourceData()
    expect(calls).toBe(0)
    expect(workspace.bomSourceDataLoaded.value).toBe(false)
    expect(workspace.bomSourceDataError.value).toBe('')
  })

  it('显示已授权的单位提醒，独立重试区分空数据，刷新失败不隐藏工作 BOM', async () => {
    await Promise.all([workspace.ensureBomSourceData(), workspace.ensureBomSourceData()])
    expect(calls).toBe(1)
    expect(workspace.bomSourceDataError.value).toBe(warning)
    expect(workspace.bomSourceDataLoaded.value).toBe(false)
    expect(workspace.operationError.value).toBe('')
    source = () => json([])
    await workspace.ensureBomSourceData()
    expect(workspace.bomSourceDataLoaded.value).toBe(true)
    expect(workspace.bomSourceDataError.value).toBe('')
    source = () => json({ detail: warning }, 400)
    await workspace.ensureProjectTab('bom', true)
    expect(workspace.bomSourceDataError.value).toBe(warning)
    expect(workspace.moduleErrors.value.filter(error => error.tab === 'bom')).toEqual([])
    workspace.leaveBomSourceData()
    expect(workspace.bomSourceDataError.value).toBe('')
  })

  it.each(['关闭', '项目', '撤权', '公司'])('%s切换后丢弃晚到结果', async mode => {
    let finish!: (value: Response) => void
    source = () => new Promise(resolve => { finish = resolve })
    const pending = workspace.ensureBomSourceData()
    if (mode === '项目') workspace.project.value = { ...workspace.project.value, id: 'B' }
    else if (mode === '公司') workspace.activeCompanyId.value = 'other'
    else if (mode === '撤权') workspace.project.value.effectiveProjectPermissions = []
    else workspace.leaveBomSourceData()
    finish(json({ detail: warning }, 400))
    await pending
    expect(workspace.bomSourceDataError.value).toBe('')
    expect(workspace.bomSourceData.value).toEqual([])
    expect(workspace.bomSourceDataLoaded.value).toBe(false)
  })

  it.each([400, 403, 500])('状态码 %i 不展示原始异常或无权查看的消息', async status => {
    source = () => json({ detail: status === 403 ? warning : 'Unrecognized exception: internal details' }, status)
    await workspace.ensureBomSourceData()
    expect(workspace.bomSourceDataError.value).toMatch(/当前账号|读取失败/)
    expect(workspace.bomSourceDataError.value).not.toMatch(/UNIT-PART|Unrecognized/)
  })
})
