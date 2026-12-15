import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { listProjects, loadProjectWorkspace } from '../src/api'

const project = { id: 'project', code: 'P1', name: '按需加载', owner: 'admin', vaultLocation: '', releaseLocation: '', serialNumbers: [], designers: [], responsibleUsers: [], collaborativeProjectManagers: [], quantity: 1, canReadContent: true }
beforeEach(() => { localStorage.clear(); vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(project), { status: 200, headers: { 'Content-Type': 'application/json' } }))) })
afterEach(() => vi.unstubAllGlobals())

it('信息页只加载项目元数据，不提前读取图档、BOM或发布资料', async () => {
  const value = await loadProjectWorkspace('project', 'token', false, [], ['information'])
  expect(value.project.code).toBe('P1')
  expect(fetch).toHaveBeenCalledTimes(1)
  expect(String(vi.mocked(fetch).mock.calls[0]![0])).toMatch(/\/api\/projects\/project$/)
  expect(value.standardBom).toEqual([])
})

it.each([
  { kind: '机械', permissions: ['bom.mechanical.row.view'], mechanical: true, electrical: false },
  { kind: '电气', permissions: ['bom.electrical.row.view'], mechanical: false, electrical: true },
  { kind: '全部', permissions: ['bom.mechanical.row.view', 'bom.electrical.row.view'], mechanical: true, electrical: true },
  { kind: '无', permissions: [], mechanical: false, electrical: false },
])('C3 工作区只请求获授权的BOM明细和源数据（$kind）', async ({ permissions, mechanical, electrical }) => {
  const initial = await loadProjectWorkspace('project', 'token', false, [], ['information'])
  vi.mocked(fetch).mockClear().mockImplementation(async () => new Response('[]', { status: 200 }))
  const result = await loadProjectWorkspace('project', 'token', true, [], ['bom'], {
    ...initial.project, permissionSchemaVersion: 2, effectiveProjectPermissions: ['project.tab.bom.view', ...permissions],
  })
  const paths = vi.mocked(fetch).mock.calls.map(([url]) => String(url)).join(' ')
  expect(result.moduleErrors).toEqual([])
  for (const path of ['/boms/Standard?', '/boms/NonStandard?', '/boms/Unclassified', '/bom-source-data']) {
    expect(paths.includes(path)).toBe(mechanical)
  }
  expect(paths.includes('/boms/Electrical?')).toBe(electrical)
  expect(paths.includes('/boms/empty-declarations')).toBe(mechanical || electrical)
})

it.each([true, false])('C3 BOM 连同发布数据刷新时，另核查看发布记录权限（授权 %s）', async granted => {
  const initial = await loadProjectWorkspace('project', 'token', false, [], ['information'])
  vi.mocked(fetch).mockClear().mockImplementation(async url => {
    if (!granted && String(url).endsWith('/release-packages')) return new Response('', { status: 403 })
    return new Response('[]', { status: 200 })
  })
  const result = await loadProjectWorkspace('project', 'token', true, [], ['bom', 'release'], {
    ...initial.project, permissionSchemaVersion: 2, effectiveProjectPermissions: ['project.tab.bom.view', 'project.tab.release.view',
      'bom.electrical.row.view', ...(granted ? ['release.view'] : [])],
  })
  const paths = vi.mocked(fetch).mock.calls.map(([url]) => String(url)).join(' ')
  expect(result.moduleErrors).toEqual([])
  expect(paths.includes('/boms/Electrical?')).toBe(true)
  expect(paths.includes('/release-packages')).toBe(granted)
  expect(paths.includes('/bom-baselines')).toBe(granted)
  expect(paths.includes('/material-code/applications')).toBe(granted)
})

it('电气专属发布授权只取发布包中的三类电气记录，跨项目撤权不读取任何发布历史', async () => {
  const initial = await loadProjectWorkspace('project', 'token', false, [], ['information'])
  const permissions = ['project.content.view', 'project.tab.bom.view', 'bom.electrical.row.view', 'project.tab.release.view', 'release.electrical.view']
  const records = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map(scope => ({ id: String(scope), scope, number: 'P' + scope, state: 0 }))
  vi.mocked(fetch).mockClear().mockImplementation(async () => new Response(JSON.stringify(records), { status: 200 }))
  const result = await loadProjectWorkspace('project', 'token', false, [], ['release'], {
    ...initial.project, permissionSchemaVersion: 2, effectiveProjectPermissions: permissions,
  })
  expect(result.moduleErrors).toEqual([])
  expect(vi.mocked(fetch).mock.calls).toHaveLength(1)
  expect(String(vi.mocked(fetch).mock.calls[0]![0])).toMatch(/\/release-packages$/)
  expect(result.releasePackages.map(item => item.scope)).toEqual(['ElectricalFormal', 'ElectricalSupplement', 'ElectricalLongLead'])
  expect(result.releasePackage?.scope).toBe('ElectricalFormal')
  vi.mocked(fetch).mockClear()
  for (const revoked of permissions) {
    const other = await loadProjectWorkspace('other', 'other-token', false, [], ['release'], {
      ...initial.project, id: 'other', permissionSchemaVersion: 2, effectiveProjectPermissions: permissions.filter(code => code !== revoked),
    })
    expect(other.releasePackages).toEqual([])
  }
  expect(fetch).not.toHaveBeenCalled()
})

it('已有项目元数据时只补读所需模块', async () => {
  const initial = await loadProjectWorkspace('project', 'token', false, [], ['information'])
  vi.mocked(fetch).mockClear().mockResolvedValue(new Response('[]', { status: 200 }))
  await loadProjectWorkspace('project', 'token', false, [], ['files'], initial.project)
  expect(fetch).toHaveBeenCalledTimes(1)
  expect(String(vi.mocked(fetch).mock.calls[0]![0])).toMatch(/\/folders$/)
})

it('相同账号公司下的并行读取合并请求，返回对象相互独立', async () => {
  let finish!: (response: Response) => void
  vi.mocked(fetch).mockImplementation(() => new Promise(resolve => { finish = resolve }))
  const first = listProjects('dedupe-token')
  const second = listProjects('dedupe-token')
  expect(fetch).toHaveBeenCalledTimes(1)
  finish(new Response('[]', { status: 200 }))
  const [left, right] = await Promise.all([first, second])
  expect(left).not.toBe(right)
})

it('不同公司不共享在途请求', async () => {
  vi.mocked(fetch).mockImplementation(async () => new Response('[]', { status: 200 }))
  localStorage.setItem('pdm_active_organization', 'company-a')
  const first = listProjects('company-token')
  localStorage.setItem('pdm_active_organization', 'company-b')
  const second = listProjects('company-token')
  await Promise.all([first, second])
  expect(fetch).toHaveBeenCalledTimes(2)
})
