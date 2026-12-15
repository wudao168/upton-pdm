import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ProjectFileLibrary from '../src/components/ProjectFileLibrary.vue'
import type { ProjectFolder } from '../src/types'

const api = vi.hoisted(() => ({
  listProjectFiles: vi.fn(), uploadProjectFile: vi.fn(), listProjectFileVersions: vi.fn(), downloadProjectFile: vi.fn(),
  readFolderDocumentIndex: vi.fn(async () => ({ documentCounts: {} })),
}))
vi.mock('../src/api', () => api)
const notices = vi.hoisted(() => ({ success: vi.fn(), info: vi.fn(), warning: vi.fn(), error: vi.fn() }))
vi.mock('../src/statusMessage', () => ({ ElMessage: notices }))

const folder = { id: 'a', rootProjectId: 'p', name: '甲目录', folderKey: 'a', templateKey: 'a', sortOrder: 1,
  purpose: 'Standard', effectiveAccess: 31, permissions: [], isSystem: true, inheritPermissions: true } satisfies ProjectFolder
const other = { ...folder, id: 'b', name: '乙目录', folderKey: 'b' }
const file = (id: string) => ({ id, folderId: 'a', fileName: id + '.txt', updatedBy: 'test', updatedAt: '2026-11-01' })
const version = (id: string) => ({ id: 'v-' + id, projectFileId: id, fileName: '原始' + id + '.txt', versionNumber: 1,
  uploadedAt: '2026-11-01', fileLength: 100, uploadedBy: 'test' })
function pending<T>() {
  let finish!: (value: T) => void
  const promise = new Promise<T>(resolve => { finish = resolve })
  return { promise, finish }
}
function render() {
  return mount(ProjectFileLibrary, { props: {
    projectId: 'p', token: 'session', companyId: 'c', folders: [folder, other], documents: [], users: [], roles: [],
    administrator: false, pending: false, onUpdatePermissions: vi.fn(), onReload: vi.fn(),
  }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
}
let wrapper: ReturnType<typeof render>
async function upload(names = ['资料一', '资料二', '资料三']) {
  const input = wrapper.get('input[type=file]')
  Object.defineProperty(input.element, 'files', { configurable: true, value: names.map(name => new File([new Uint8Array(1024)], name + '.txt')) })
  await input.trigger('change')
  await flushPromises()
}
async function changeFolder() {
  await wrapper.findAll('.pdm-folder-node').find(node => node.text().includes(other.name))!.trigger('click')
  await flushPromises()
}

beforeEach(async () => {
  vi.clearAllMocks()
  api.listProjectFiles.mockResolvedValue([file('A'), file('B')])
  api.uploadProjectFile.mockImplementation(async (_p, _f, item: File) => file(item.name.slice(0, -4)))
  wrapper = render()
  await flushPromises()
  api.listProjectFiles.mockClear()
})
afterEach(() => { if (wrapper.exists()) wrapper.unmount(); vi.restoreAllMocks() })

describe('项目文件上传队列', () => {
  it('切换目录不改变本批目标，显示原目录并在批末核对', async () => {
    const first = pending<ReturnType<typeof file>>()
    api.uploadProjectFile.mockReturnValueOnce(first.promise)
    await upload()
    await changeFolder()
    const label = wrapper.get('.pdm-upload-strip').text()
    first.finish(file('资料一'))
    await flushPromises()
    expect(api.uploadProjectFile.mock.calls.map(call => call[1])).toEqual(['a', 'a', 'a'])
    expect(label).toContain(folder.name)
    expect(wrapper.text()).not.toContain('资料一.txt')
    expect(api.listProjectFiles).toHaveBeenCalledTimes(2) // 切目录一次，批末一次
  })
  it('20 个文件成功仅追加一次全项目清单读取', async () => {
    const catalog = Array.from({ length: 1000 }, (_, index) => ({ ...file(String(index)), folderId: 'b' }))
    api.listProjectFiles.mockImplementation(async () => {
      await new Promise(resolve => setTimeout(resolve, 10))
      return [...catalog, file('新资料19')]
    })
    const complete = pending<void>()
    api.uploadProjectFile.mockImplementation(async (_p, _f, item: File) => {
      if (item.name === '新资料19.txt') complete.finish()
      return file(item.name.slice(0, -4))
    })
    const start = performance.now()
    await upload(Array.from({ length: 20 }, (_, i) => '新资料' + i))
    await complete.promise
    await vi.waitFor(() => expect(wrapper.find('.pdm-upload-strip').exists()).toBe(false), { interval: 5, timeout: 10000 })
    console.info('20 个 1 KiB 文件，模拟清单 1001 行、10ms/次', api.listProjectFiles.mock.calls.length, '次，耗时', Math.round(performance.now() - start), 'ms')
    expect(api.listProjectFiles).toHaveBeenCalledTimes(1)
    expect(wrapper.text()).toContain('新资料19.txt')
  })
  it.each(['项目', '公司', '会话', '授权通知', '原目录撤权', '卸载', '取消'])('%s后即使当前请求迟到成功也不再提交下一件', async scope => {
    const first = pending<ReturnType<typeof file>>()
    api.uploadProjectFile.mockReturnValueOnce(first.promise)
    await upload()
    const signal = api.uploadProjectFile.mock.calls[0]![6] as AbortSignal
    if (scope === '取消') await wrapper.get('button[aria-label="取消上传"]').trigger('click')
    else if (scope === '项目') await wrapper.setProps({ projectId: 'p2' })
    else if (scope === '公司') await wrapper.setProps({ companyId: 'c2' })
    else if (scope === '会话') await wrapper.setProps({ token: 'new' })
    else if (scope === '原目录撤权') {
      await changeFolder()
      await wrapper.setProps({ folders: [{ ...folder, effectiveAccess: 1 }, other] })
    } else if (scope === '授权通知') window.dispatchEvent(new Event('pdm-authorization-changed'))
    else wrapper.unmount()
    await flushPromises()
    api.listProjectFiles.mockClear()
    first.finish(file('资料一'))
    await flushPromises()
    expect(signal.aborted).toBe(true)
    expect(api.uploadProjectFile).toHaveBeenCalledTimes(1)
    expect(api.listProjectFiles).toHaveBeenCalledTimes(scope === '取消' ? 1 : 0)
    expect(notices.success).not.toHaveBeenCalled()
  })
  it('同名确认期间切换会话，迟到的确认不能发起上传', async () => {
    type ConfirmResult = Awaited<ReturnType<typeof ElMessageBox.confirm>>
    const confirmation = pending<ConfirmResult>()
    vi.spyOn(ElMessageBox, 'confirm').mockReturnValueOnce(confirmation.promise)
    await upload(['A', 'B2'])
    await wrapper.setProps({ token: 'new' })
    confirmation.finish('confirm' as ConfirmResult)
    await flushPromises()
    expect(api.uploadProjectFile).not.toHaveBeenCalled()
  })
  it('普通失败后独立文件继续，整批只刷新一次且保留失败文件提示', async () => {
    api.uploadProjectFile.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    await upload()
    expect(api.uploadProjectFile).toHaveBeenCalledTimes(3)
    expect(api.listProjectFiles).toHaveBeenCalledTimes(1)
    expect(notices.error).toHaveBeenCalledWith(expect.stringContaining('资料一'))
    expect(JSON.stringify(notices.error.mock.calls)).not.toContain('Failed to fetch')
  })
  it('提交成功但清单刷新失败时提醒核对，避免重复上传', async () => {
    api.listProjectFiles.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    await upload()
    expect(api.uploadProjectFile).toHaveBeenCalledTimes(3)
    expect(api.listProjectFiles).toHaveBeenCalledTimes(1)
    expect(notices.warning).toHaveBeenCalledWith(expect.stringMatching(/3\/3.*清单刷新失败.*核对/))
    expect(notices.success).not.toHaveBeenCalled()
  })
  it.each([401, 403])('上传返回 %i 后不再提交后续文件', async status => {
    api.uploadProjectFile.mockRejectedValueOnce(Object.assign(new Error('授权已变化，请刷新。'), { status }))
    await upload()
    expect(api.uploadProjectFile).toHaveBeenCalledTimes(1)
    expect(notices.error).toHaveBeenCalledWith(expect.stringContaining('授权已变化'))
  })
})

describe('项目文件版本历史', () => {
  it('先查 A 后查 B，迟到的 A 不能替换 B 的列表和下载参数', async () => {
    const first = pending<ReturnType<typeof version>[]>()
    api.listProjectFileVersions.mockReturnValueOnce(first.promise).mockResolvedValueOnce([version('B')])
    const buttons = wrapper.findAll('button[title="版本历史"]')
    await buttons[0]!.trigger('click')
    await buttons[1]!.trigger('click')
    await flushPromises()
    first.finish([version('A')])
    await flushPromises()
    expect(wrapper.text()).toContain('版本历史 · B.txt')
    expect(wrapper.text()).toContain('原始B.txt')
    expect(wrapper.text()).not.toContain('原始A.txt')
    await wrapper.get('button[title="下载该版本"]').trigger('click')
    expect(api.downloadProjectFile).toHaveBeenCalledWith('p', expect.objectContaining({ id: 'B' }), 'session', 'v-B', false)
  })
  it.each(['目录', '会话', '权限'])('切换%s不显示迟到的历史', async scope => {
    const first = pending<ReturnType<typeof version>[]>()
    api.listProjectFileVersions.mockReturnValueOnce(first.promise)
    await wrapper.findAll('button[title="版本历史"]')[0]!.trigger('click')
    if (scope === '目录') await changeFolder()
    else if (scope === '会话') await wrapper.setProps({ token: 'next' })
    else window.dispatchEvent(new Event('pdm-authorization-changed'))
    first.finish([version('A')])
    await flushPromises()
    expect(wrapper.text()).not.toContain('原始A.txt')
    expect(wrapper.find('button[title="下载该版本"]').exists()).toBe(false)
  })
})
