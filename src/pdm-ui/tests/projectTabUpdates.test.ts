import { afterEach, expect, it, vi } from 'vitest'
import { defineComponent, nextTick, reactive } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { useProjectTabUpdates, projectTabSnapshot, hasProjectTabUpdate, projectUpdateTabs, projectTabUpdateIntervalMs } from '../src/projectTabUpdates'
import type { ProjectSummary } from '../src/types'

const project = { id: 'p1', canReadContent: true } as ProjectSummary
const snapshot = (tab: string, ...data: any[]) => projectTabSnapshot(tab, data, project)
const changed = (tab: string, before: any[], after: any[]) => hasProjectTabUpdate(snapshot(tab, ...before), snapshot(tab, ...after))
let wrapper: ReturnType<typeof mount>
let state: ReturnType<typeof useProjectTabUpdates>
const context = reactive({ project, currentUsername: 'user1', companyId: '', token: 'token', activeTab: 'information', active: true, readingActiveTab: false })
let issues: any[] = [{ issue: { id: '1', status: '待处理', description: '原问题' } }], fail = false
function setup(clear = true) {
  if (clear) localStorage.clear()
  vi.useFakeTimers()
  Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'visible' })
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.endsWith('/opl?includePeople=false')) {
      if (fail) throw Error('offline')
      return new Response(JSON.stringify({ rows: structuredClone(issues) }))
    }
    return new Response('null')
  }))
  wrapper = mount(defineComponent({ setup() { state = useProjectTabUpdates(context); return () => null } }))
}
async function refresh() { await vi.advanceTimersByTimeAsync(projectTabUpdateIntervalMs); await flushPromises() }
function viewed(tab = 'opl') { window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', { detail: { projectId: context.project.id, tab } })) }
afterEach(() => { wrapper?.unmount(); vi.useRealTimers(); vi.unstubAllGlobals(); issues = [{ issue: { id: '1', status: '待处理', description: '原问题' } }]; fail = false; context.currentUsername = 'user1'; context.activeTab = 'information'; context.project = project; context.active = true; context.readingActiveTab = false })

it.each([
  { label: '旧版', version: 1, views: [], expected: ['Standard', 'NonStandard', 'Electrical', 'Unclassified'] },
  { label: '仅电气', version: 2, views: ['bom.electrical.row.view'], expected: ['Electrical'] },
  { label: '仅机械', version: 2, views: ['bom.mechanical.row.view'], expected: ['Standard', 'NonStandard', 'Unclassified'] },
  { label: '无分工', version: 2, views: [], expected: [] },
])('C3 更新提醒前台、后台只请求有权查看的 BOM 分类（$label）', async ({ version, views, expected }) => {
  context.project = { ...project, permissionSchemaVersion: version, effectiveProjectPermissions: ['project.tab.bom.view', ...views] }
  setup()
  await flushPromises()
  const requested = () => vi.mocked(fetch).mock.calls.map(([url]) => String(url))
    .filter(url => url.includes('/boms/')).map(url => url.split('/').at(-1))
  expect(requested()).toEqual(expected)
  vi.mocked(fetch).mockClear()
  await state.markSeen('bom')
  expect(requested()).toEqual(expected)
  vi.mocked(fetch).mockClear()
  context.project = { ...project, permissionSchemaVersion: 2, effectiveProjectPermissions: ['project.tab.bom.view'] }
  await flushPromises()
  await state.markSeen('bom')
  expect(requested()).toEqual([])
})

it('相同上下文对象更新不重启全量核对，隐藏期间暂停并在恢复后更新', async () => {
  setup(); await flushPromises()
  vi.mocked(fetch).mockClear()
  context.project = { ...project }
  await flushPromises()
  expect(fetch).not.toHaveBeenCalled()
  context.active = false
  await vi.advanceTimersByTimeAsync(projectTabUpdateIntervalMs + 1); await flushPromises()
  expect(fetch).not.toHaveBeenCalled()
  context.active = true
  await flushPromises()
  expect(fetch).toHaveBeenCalled()
})

it('前台加载时挂起红点轮询，丢弃取消回包并在就绪后重新读取', async () => {
  setup(); await flushPromises()
  const original = vi.mocked(fetch).getMockImplementation()!
  let finish: ((response: Response) => void) | undefined
  let staleSignal: AbortSignal | undefined
  vi.mocked(fetch).mockImplementation(async (url: any, init?: any) => {
    if (url.endsWith('/opl?includePeople=false') && !finish) {
      staleSignal = init.signal
      return new Promise<Response>(resolve => { finish = resolve })
    }
    return original(url)
  })
  await refresh()
  expect(finish).toBeDefined()
  context.readingActiveTab = true; await flushPromises()
  expect(staleSignal?.aborted).toBe(true)
  vi.mocked(fetch).mockClear()
  context.readingActiveTab = false; await flushPromises()
  expect(fetch).not.toHaveBeenCalled()
  context.readingActiveTab = true; await flushPromises()
  finish!(new Response(JSON.stringify({ rows: [{ issue: { id: 'old' } }] })))
  await refresh()
  expect(fetch).not.toHaveBeenCalled()
  expect(state.pending.value.opl).toBeUndefined()

  issues.push({ issue: { id: '2' } })
  context.readingActiveTab = false; await flushPromises()
  expect(state.pending.value.opl).toBeDefined()
  context.activeTab = 'opl'; viewed(); await flushPromises()
  expect(state.pending.value.opl).toBeUndefined()
})

it('审图返回复用本次发布记录，后续轮询仍提示新发布的版本', async () => {
  context.readingActiveTab = true
  context.activeTab = 'release'
  const releases = [{ id: 'package-1', createdAt: '2026-12-26T01:00:00Z' }]
  Object.assign(context, { releasePackages: releases })
  try {
    setup(); await flushPromises()
    const mock = vi.mocked(fetch)
    const previous = mock.getMockImplementation()!
    mock.mockImplementation(async (url: any, init?: any) => url.endsWith('/release-packages')
      ? new Response(JSON.stringify([{ ...releases[0], publishedAt: '2026-12-26T01:15:00Z' }])) : previous(url, init))
    const reads = () => mock.mock.calls.filter(([url]) => String(url).endsWith('/release-packages'))
    window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', {
      detail: { projectId: context.project.id, tab: 'release', releaseLoaded: true },
    }))
    context.readingActiveTab = false
    await flushPromises()
    expect(reads()).toHaveLength(0)
    context.activeTab = 'documents'
    await refresh()
    expect(reads()).toHaveLength(1)
    expect(state.pending.value.release).toBeDefined()
  } finally { Reflect.deleteProperty(context, 'releasePackages') }
})

it('页面就绪时前台已读和后台核对共用同一次文件读取，后续刷新仍获取新版本', async () => {
  context.readingActiveTab = true
  context.activeTab = 'files'
  setup(); await flushPromises()
  const mock = vi.mocked(fetch)
  const previous = mock.getMockImplementation()!
  let complete!: (response: Response) => void
  mock.mockImplementation(async (url: any, init?: any) =>
    url.includes('/files?') ? new Promise<Response>(resolve => { complete = resolve }) : previous(url, init))
  context.readingActiveTab = false
  await nextTick()
  const seen = state.markSeen('files')
  await flushPromises()
  const fileReads = () => mock.mock.calls.filter(([url]) => String(url).includes('/files?'))
  expect(fileReads()).toHaveLength(1)
  complete(new Response('[]')); await seen; await flushPromises()
  mock.mockImplementation(async (url: any, init?: any) => url.includes('/files?')
    ? new Response(JSON.stringify([{ id: 'new', currentVersion: { id: 'V2' } }])) : previous(url, init))
  await refresh()
  expect(fileReads()).toHaveLength(2)
  expect(state.pending.value.files).toBeDefined()
})

it('复用文件页已加载的清单，聚焦去重，三分钟后仍核对外部上传', async () => {
  context.activeTab = 'files'
  setup(); await flushPromises()
  const mock = vi.mocked(fetch)
  const initialReads = mock.mock.calls.length
  const fileReads = () => mock.mock.calls.filter(([url]) => String(url).includes('/files?'))
  window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', { detail: {
    projectId: project.id, tab: 'files', token: context.token, companyId: '', files: [{ id: 'file', currentVersion: { id: 'V1' } }],
  } }))
  window.dispatchEvent(new Event('focus')); await flushPromises()
  expect(mock).toHaveBeenCalledTimes(initialReads)
  expect(fileReads()).toHaveLength(0)
  const previous = mock.getMockImplementation()!
  mock.mockImplementation((url, options) => String(url).includes('/files?')
    ? Promise.resolve(new Response('[{"id":"file","currentVersion":{"id":"V2"}}]')) : previous(url, options))
  await vi.advanceTimersByTimeAsync(projectTabUpdateIntervalMs - 1)
  expect(fileReads()).toHaveLength(0)
  await vi.advanceTimersByTimeAsync(1); await flushPromises()
  expect(fileReads().map(([url]) => url)).toEqual(['/api/projects/p1/files?includeDeleted=false'])
  expect(state.pending.value.files).toBeDefined()
})

it('切公司不复用上个公司的已读回包', async () => {
  context.readingActiveTab = true; context.activeTab = 'files'; context.companyId = 'first'
  setup(); await flushPromises()
  const mock = vi.mocked(fetch)
  const pending: ((response: Response) => void)[] = []
  mock.mockImplementation(() => new Promise<Response>(resolve => pending.push(resolve)))
  const previous = state.markSeen('files')
  context.companyId = 'second'; await flushPromises()
  const current = state.markSeen('files')
  expect(mock.mock.calls.map(([, init]) => new Headers(init?.headers).get('X-Company-Id'))).toEqual(['first', 'second'])
  pending[1]!(new Response('[{"id":"current","currentVersion":{"id":"V2"}}]')); await current
  pending[0]!(new Response('[{"id":"old","currentVersion":{"id":"V1"}}]')); await previous
  const saved = JSON.parse(localStorage.getItem('upton-plm-tab-seen:["user1","p1","second"]')!)
  expect(saved.latest.files.tokens).toEqual(['current:V2'])
  context.companyId = ''
})

it('公司切换、已授范围变化和撤权时隐藏原范围红点并按授权重建基线', async () => {
  context.companyId = 'first'
  setup(); await flushPromises()
  issues.push({ issue: { id: 'first-only' } }); await refresh()
  expect(state.pending.value.opl).toBeDefined()
  context.readingActiveTab = true; context.companyId = 'second'; await flushPromises()
  expect(state.pending.value.opl).toBeUndefined()
  context.readingActiveTab = false; await flushPromises()
  expect(state.pending.value.opl).toBeUndefined()
  issues.push({ issue: { id: 'second-only' } }); await refresh()
  expect(state.pending.value.opl).toBeDefined()
  context.project = { ...project, effectiveProjectPermissions: ['project.opl.view'] }; await flushPromises()
  expect(state.pending.value.opl).toBeUndefined()
  issues.push({ issue: { id: 'third' } }); await refresh()
  expect(state.pending.value.opl).toBeDefined()
  window.dispatchEvent(new Event('pdm-authorization-changed')); await flushPromises()
  expect(state.pending.value.opl).toBeUndefined()
  issues.push({ issue: { id: 'again' } }); await refresh()
  expect(state.pending.value.opl).toBeDefined()
  const original=vi.mocked(fetch).getMockImplementation()!
  vi.mocked(fetch).mockImplementation((url: any, options?: any) => url.endsWith('/opl?includePeople=false')
    ? Promise.resolve(new Response(null,{status:403})) : original(url, options))
  await refresh()
  expect(state.pending.value.opl).toBeUndefined()
  context.companyId = ''
})

it('only monitors the nine requested tabs, never overview, procurement or records', () => {
  expect(projectUpdateTabs).toEqual(['information', 'files', 'project-plan', 'opl', 'budget', 'validation-plan', 'documents', 'bom', 'release'])
})
it('information detects business edits but ignores permissions and derived counts', () => {
  expect(changed('information', [{ name: '项目', canReadContent: true, documentCount: 1 }], [{ name: '项目', canReadContent: false, documentCount: 2 }])).toBe(false)
  expect(changed('information', [{ name: '原名' }], [{ name: '新名' }])).toBe(true)
  expect(changed('information', [{}, { information: { customerPhone: '1' } }], [{}, { information: { customerPhone: '2' } }])).toBe(true)
  expect(changed('information', [{}, {}, { nameplate: { weight: '1' } }], [{}, {}, { nameplate: { weight: '2' } }])).toBe(true)
})
it('files only notify for a new upload or uploaded version', () => {
  const file = { id: 'f1', fileName: '文件', currentVersion: { id: 'v1' } }
  expect(changed('files', [[file]], [[{ ...file, fileName: '新名称', folderId: '新目录', updatedAt: '2026-10-19' }]])).toBe(false)
  expect(changed('files', [[file]], [[]])).toBe(false)
  expect(changed('files', [[file]], [[{ ...file, currentVersion: { id: 'v2' } }]])).toBe(true)
  expect(changed('files', [[file]], [[file, { id: 'f2', currentVersion: { id: 'v1' } }]])).toBe(true)
})
it('plan creation, changes and completion notify, forecast and metadata do not', () => {
  const plan = { id: 'plan1', rowVersion: 1, forecastFinish: '2026-10-19', tasks: [{ id: 't1', status: 'InProgress', plannedFinish: '2026-10-19' }] }
  expect(changed('project-plan', [null], [plan])).toBe(true)
  expect(changed('project-plan', [plan], [{ ...plan, rowVersion: 2, forecastFinish: '2026-10-20' }])).toBe(false)
  expect(changed('project-plan', [plan], [{ ...plan, tasks: [{ ...plan.tasks[0], status: 'Completed' }] }])).toBe(true)
  expect(changed('project-plan', [plan], [{ ...plan, tasks: [{ ...plan.tasks[0], plannedFinish: '2026-10-20' }] }])).toBe(true)
})
it('OPL only notifies for added issues, text or attachments', () => {
  const issue = { id: 'i1', description: '原内容', status: '待处理', attachments: [{ id: 'a1' }] }
  const row = (value: any) => [{ rows: [{ issue: value }] }]
  expect(changed('opl', row(issue), row({ ...issue, status: '已完成', owner: '新负责人', rowVersion: 8 }))).toBe(false)
  expect(changed('opl', row(issue), row({ ...issue, solution: '补充解决方案' }))).toBe(true)
  expect(changed('opl', row(issue), row({ ...issue, attachments: [...issue.attachments, { id: 'a2' }] }))).toBe(true)
  expect(changed('opl', row(issue), [{ rows: [{ issue }, { issue: { id: 'i2' } }] }])).toBe(true)
  expect(changed('opl', row(issue), [{ rows: [] }])).toBe(false)
})
it.each(['budget', 'validation-plan'])('%s detects content but not row versions, permissions or sorting', tab => {
  const before = { rows: [{ id: '1', amount: 1 }, { id: '2', amount: 2 }], rowVersion: 1, canEdit: true }
  expect(changed(tab, [before], [{ ...before, rows: [...before.rows].reverse(), rowVersion: 2, canEdit: false, updatedAt: '2026-10-19' }])).toBe(false)
  expect(changed(tab, [before], [{ ...before, rows: [{ id: '1', amount: 3 }, before.rows[1]] }])).toBe(true)
})
it('uses a saved validation plan snapshot and still detects item and execution updates', async () => {
  let plan = { id: 'validation1', items: [{ id: 'item1', validationContent: '原验证内容' }] }
  let records = [{ id: 'execution1', result: '待验证' }]
  setup()
  vi.mocked(fetch).mockImplementation(async (url: any) => {
    if (url.endsWith('/validation-plan?snapshot=true')) return new Response(JSON.stringify(plan))
    if (url.endsWith('/validation-plans/validation1/execution-records')) return new Response(JSON.stringify(records))
    return new Response('null')
  })
  await flushPromises()
  await refresh()
  expect(state.pending.value['validation-plan']).toBeUndefined()
  expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).endsWith('/validation-plan'))).toBe(false)
  plan = { ...plan, items: [{ ...plan.items[0]!, validationContent: '新验证内容' }] }
  await refresh()
  expect(state.pending.value['validation-plan']).toBeDefined()
  context.activeTab = 'validation-plan'
  await state.markSeen('validation-plan')
  expect(state.pending.value['validation-plan']).toBeUndefined()
  records = [{ ...records[0]!, result: '合格' }]
  await refresh()
  expect(state.pending.value['validation-plan']).toBeDefined()
})
it('drawing notifications require a revision change on an existing drawing', () => {
  const doc = { id: 'd1', revision: 'W1', storedVersionCount: 1 }
  expect(changed('documents', [[]], [[doc]])).toBe(false)
  expect(changed('documents', [[doc]], [[{ ...doc, checkedOutBy: 'user', rowVersion: 8, storedVersionCount: 2 }]])).toBe(false)
  expect(changed('documents', [[doc]], [[{ ...doc, revision: 'W2' }]])).toBe(true)
  const fromApi = { ...doc, revision: { baseRevision: null, workIteration: 1, isReleased: false, display: 'W1' } }
  const released = { ...fromApi, revision: { baseRevision: 'A', workIteration: 0, isReleased: true, display: 'A' } }
  expect(changed('documents', [[doc]], [[fromApi]])).toBe(false)
  expect(changed('documents', [[{ ...doc, revision: '[object Object]' }]], [[fromApi]])).toBe(false)
  expect(changed('documents', [[fromApi]], [[released]])).toBe(true)
  expect(changed('documents', [[fromApi]], [[fromApi, { ...released, id: 'd2' }]])).toBe(false)
})
it('BOM changes notify, transient row IDs, order and checkout metadata do not', () => {
  const rows = [{ id: '1', drawingNumber: 'A', quantity: 1 }, { id: '2', drawingNumber: 'B', quantity: 2 }]
  expect(changed('bom', [rows], [[{ ...rows[1], id: 'new', checkedOutBy: 'user' }, rows[0]]])).toBe(false)
  expect(changed('bom', [rows], [[{ ...rows[0], quantity: 2 }, rows[1]]])).toBe(true)
  expect(changed('bom', [rows], [[rows[0]]])).toBe(true)
})
it('release notifies new packages and publication but ignores approval/preview status', () => {
  const pkg = { id: 'r1', state: 'Draft' }
  expect(changed('release', [[pkg]], [[{ ...pkg, state: 'Approval', previewStatus: 'Queued' }]])).toBe(false)
  expect(changed('release', [[pkg]], [[pkg, { id: 'r2' }]])).toBe(true)
  expect(changed('release', [[pkg]], [[{ ...pkg, publishedAt: '2026-10-19T10:00:00Z' }]])).toBe(true)
})
it('baselines unfinished work, keeps real updates until viewed, and re-notifies', async () => {
  setup(); await flushPromises(); expect(Object.keys(state.pending.value)).toHaveLength(0)
  issues.push({ issue: { id: '2', status: '待处理', createdBy: 'engineer', createdAt: '2026-10-19T01:00:00Z' } }); await refresh()
  expect(state.pending.value.opl?.actor).toBe('engineer')
  context.activeTab = 'opl'; await flushPromises(); expect(state.pending.value.opl).toBeDefined()
  viewed(); await flushPromises(); expect(state.pending.value.opl).toBeUndefined()
  await refresh(); expect(state.pending.value.opl).toBeUndefined()
  issues.push({ issue: { id: '3', status: '待处理' } }); await refresh(); expect(state.pending.value.opl).toBeDefined()
})
it('persists unread updates and isolates users and projects', async () => {
  setup(); await flushPromises(); issues.push({ issue: { id: '2' } }); await refresh(); wrapper.unmount()
  setup(false); await flushPromises(); expect(state.pending.value.opl).toBeDefined()
  context.currentUsername = 'user2'; await flushPromises(); expect(state.pending.value.opl).toBeUndefined()
  context.currentUsername = 'user1'; await flushPromises(); expect(state.pending.value.opl).toBeDefined()
  context.project = { ...project, id: 'p2' }; await flushPromises(); expect(state.pending.value.opl).toBeUndefined()
})
it('failure neither invents nor clears unread updates, wrong tab views cannot acknowledge', async () => {
  setup(); await flushPromises(); fail = true; await refresh(); expect(state.pending.value.opl).toBeUndefined()
  fail = false; issues.push({ issue: { id: '2' } }); await refresh(); expect(state.pending.value.opl).toBeDefined()
  viewed(); await flushPromises(); expect(state.pending.value.opl).toBeDefined()
  context.activeTab = 'opl'; fail = true; viewed(); await flushPromises(); expect(state.pending.value.opl).toBeDefined()
  fail = false; viewed(); await flushPromises(); expect(state.pending.value.opl).toBeUndefined()
})
it('migrates old permanent handling dots to a clean baseline', async () => {
  localStorage.clear(); localStorage.setItem('upton-pdm-tab-seen:["user1","p1"]', JSON.stringify({ latest: { overview: { needsHandling: true }, opl: { needsHandling: true } } }))
  setup(false); await flushPromises(); expect(Object.keys(state.pending.value)).toHaveLength(0)
})
it('does not re-notify when a known deleted file is restored', async () => {
  let files = [{ id: 'f1', currentVersion: { id: 'v1' } }]
  setup(); vi.mocked(fetch).mockImplementation(async (url: any) => new Response(JSON.stringify(url.includes('/files?') ? files : null)))
  await flushPromises(); await refresh(); context.activeTab = 'files'; await state.markSeen('files'); files = []; await refresh(); files = [{ id: 'f1', currentVersion: { id: 'v1' } }]; await refresh()
  expect(state.pending.value.files).toBeUndefined()
})
it('baselines HTTP 204 plans and detects first creation', async () => {
  let plan: any = null
  setup(); vi.mocked(fetch).mockImplementation(async (url: any) => url.endsWith('/plan') && !plan ? new Response(null, { status: 204 }) : new Response(JSON.stringify(url.endsWith('/plan') ? plan : null)))
  await flushPromises(); await refresh(); expect(state.pending.value['project-plan']).toBeUndefined()
  plan = { id: 'plan1', tasks: [] }; await refresh(); expect(state.pending.value['project-plan']).toBeDefined()
})
it('an older background read cannot re-light a successfully viewed update', async () => {
  setup(); await flushPromises(); issues.push({ issue: { id: '2' } }); await refresh(); context.activeTab = 'opl'
  const original = vi.mocked(fetch).getMockImplementation()!
  let finish: (() => void) | undefined
  vi.mocked(fetch).mockImplementationOnce(original).mockImplementation(original)
  vi.mocked(fetch).mockImplementation(async (url: any, options?: any) => {
    if (url.endsWith('/opl') && !finish) {
      const rows = structuredClone(issues)
      return new Promise<Response>(resolve => { finish = () => resolve(new Response(JSON.stringify({ rows }))) })
    }
    return original(url, options)
  })
  window.dispatchEvent(new Event('focus')); await flushPromises()
  await state.markSeen('opl'); expect(state.pending.value.opl).toBeUndefined()
  finish?.(); await flushPromises(); expect(state.pending.value.opl).toBeUndefined()
})

it('baselines empty HTTP 200 responses as absent content', async () => {
  setup(); vi.mocked(fetch).mockImplementation(async () => new Response(''))
  await flushPromises(); await refresh();
  const saved = JSON.parse(localStorage.getItem('upton-plm-tab-seen:["user1","p1"]')!)
  expect(Object.keys(saved.latest)).toHaveLength(9)
  expect(Object.keys(state.pending.value)).toHaveLength(0)
})
it.each(projectUpdateTabs)('clears the %s update after a successful view', async tab => {
  localStorage.clear()
  const latest = Object.fromEntries(projectUpdateTabs.map(key => [key, { ...snapshot(key, null), unread: true }]))
  localStorage.setItem('upton-pdm-tab-seen:["user1","p1"]', JSON.stringify({ schemaVersion: 2, latest }))
  setup(false); await flushPromises(); context.activeTab = tab
  await state.markSeen(tab)
  expect(state.pending.value[tab]).toBeUndefined()
  expect(Object.keys(state.pending.value)).toHaveLength(8)
})
