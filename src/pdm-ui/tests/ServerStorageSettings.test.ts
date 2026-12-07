import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ServerStorageSettings from '../src/components/ServerStorageSettings.vue'
import { readServerStorage, readStorageBackupPlan, saveServerStorage } from '../src/api'
import type { ServerStorageView } from '../src/serverStorage'

vi.mock('../src/api', () => ({ readServerStorage: vi.fn(), saveServerStorage: vi.fn(), readStorageBackupPlan: vi.fn() }))
const view: ServerStorageView = {
  settings: { version: 1, projectFileRoot: 'D:\\PDM\\Vault', oplAttachmentRoot: 'D:\\PDM\\Vault', legacyOplAttachmentRoot: 'D:\\PDM\\Vault',
    programTemplateRoot: 'H:\\archive\\templates', uploadTempRoot: 'H:\\archive\\uploads', browserCadArchiveRoot: 'H:\\archive\\browser',
    conversionWorkRoot: 'D:\\Temp\\conversion', clientLogRoot: 'D:\\Logs', backupRoot: '', databaseDataTarget: '', secretsTarget: '', previewAgentWorkTarget: '', historicalRoots: {} },
  databaseDataRoot: 'H:\\mysql\\data', secretsRoot: 'H:\\secrets', databaseBackupRoot: '', filesBackupRoot: '', previewAgentUrl: 'http://pc-07:5199', historyPolicy: '全部保留',
}
beforeEach(() => { vi.resetAllMocks(); vi.mocked(readServerStorage).mockResolvedValue(structuredClone(view)) })
describe('集中存储设置', () => {
  it.each([undefined, false, true])('sets only fixed runtime directories to read-only for mode %s', async usesFixedRuntimeDirectories => {
    const settings = { ...view.settings }
    if (usesFixedRuntimeDirectories !== undefined) settings.usesFixedRuntimeDirectories = usesFixedRuntimeDirectories
    vi.mocked(readServerStorage).mockResolvedValue({ ...view, settings })
    const wrapper = mount(ServerStorageSettings, { props: { token: 'admin' } })
    await flushPromises()

    for (const label of ['上传暂存根目录', '网页CAD存档任务目录', '服务器本机转图工作目录', '客户端集中日志目录']) {
      expect(wrapper.get<HTMLInputElement>(`[aria-label="${label}"]`).element.readOnly).toBe(usesFixedRuntimeDirectories === true)
    }
    for (const label of ['普通项目文件根目录', 'OPL附件根目录', '程序模板根目录', '备份目标根目录', '数据库数据迁移目标']) {
      expect(wrapper.get<HTMLInputElement>(`[aria-label="${label}"]`).element.readOnly).toBe(false)
    }
    wrapper.unmount()
  })
  it('keeps backup unconfigured and saves migration targets without executing a backup', async () => {
    vi.mocked(saveServerStorage).mockImplementation(async settings => ({ ...view, settings }))
    const wrapper = mount(ServerStorageSettings, { props: { token: 'admin' } })
    await flushPromises()
    const backupRow = wrapper.get('table[aria-label="集中存储目录"]').findAll('tbody tr')
      .find(row => row.get('th').text() === '当前数据库备份位置')!
    expect(backupRow.get('td').text()).toBe('待确认')
    expect(wrapper.get('table[aria-label="历史位置与待迁移目录"]').text()).toContain(view.previewAgentUrl)
    expect(wrapper.findAll('small, input[placeholder]')).toHaveLength(0)
    expect(wrapper.get<HTMLInputElement>('[aria-label="备份目标根目录"]').element.value).toBe('')
    await wrapper.get('[aria-label="程序模板根目录"]').setValue('E:\\ProgramTemplates')
    await wrapper.get('[aria-label="数据库数据迁移目标"]').setValue('E:\\Database')
    await wrapper.findAll('button').find(button => button.text() === '保存集中存储设置')!.trigger('click')
    await flushPromises()
    expect(saveServerStorage).toHaveBeenCalledWith(expect.objectContaining({ backupRoot: '', programTemplateRoot: 'E:\\ProgramTemplates', databaseDataTarget: 'E:\\Database' }), 'admin')
    expect(readStorageBackupPlan).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it('shows actual historical backup sources and the pending destination message', async () => {
    vi.mocked(readStorageBackupPlan).mockResolvedValue({ backupRoot: '', referenceCount: 24000, sources: [{ path: 'E:\\old-vault', categories: ['图档历史位置'], isDirectory: true, required: true }], warnings: [], message: '备份目标待确认；未执行备份。' })
    const wrapper = mount(ServerStorageSettings, { props: { token: 'admin' } })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '核对备份覆盖范围')!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('备份目标待确认')
    expect(wrapper.text()).toContain('24000')
    expect(wrapper.get('[aria-label="实际备份来源"]').text()).toContain('E:\\old-vault')
    expect(saveServerStorage).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})
