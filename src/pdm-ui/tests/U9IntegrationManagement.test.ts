import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import U9IntegrationManagement from '../src/components/U9IntegrationManagement.vue'
import type { U9MaterialFullSyncSettings, U9MaterialSyncOption } from '../src/types'

const api = vi.hoisted(() => ({
  getU9MaterialIntegration: vi.fn(),
  getU9MaterialFullSyncStatus: vi.fn(),
  requestJson: vi.fn(),
  downloadU9MaterialDifferences: vi.fn(),
  updateU9MaterialFullSyncSettings: vi.fn(),
  getU9InventorySyncStatus: vi.fn(),
  getU9ProcurementSyncStatus: vi.fn(),
  startU9MaterialFullSync: vi.fn(),
  synchronizeU9MaterialCodes: vi.fn(),
  startU9InventoryFullSync: vi.fn(),
  startU9ProcurementFullSync: vi.fn(),
  updateU9InventorySyncSettings: vi.fn(),
  updateU9ProcurementSyncSettings: vi.fn(),
  updateU9MaterialIntegration: vi.fn(),
  testU9MaterialIntegration: vi.fn(),
  previewU9MaterialSample: vi.fn(),
  importU9MaterialSample: vi.fn(),
  queryU9Bom: vi.fn(),
  previewU9BomWrite: vi.fn(),
  executeU9BomWrite: vi.fn(),
}))

vi.mock('../src/api', () => api)

const settings = {
  baseUrl: 'http://u9.example.test/U9', enterpriseCode: '01', organizationCode: '7', userCode: 'pdm', clientId: 'PDM',
  clientSecretConfigured: true, itemCreatePath: '/webapi/ItemMaster/Create', itemQueryPath: '/webapi/ItemMaster/Query',
  itemModifyPath: '/webapi/ItemMaster/Modify', itemDeletePath: '/webapi/ItemMaster/Delete',
  customerQueryPath: '/webapi/GetCommonReference/Create', bomCreatePath: '/webapi/BOM/Create', bomQueryPath: '/webapi/BOM/Query',
  bomModifyPath: '/webapi/BOM/Modify', bomDeletePath: '/webapi/BOM/Delete', bomBatchUnapprovePath: '/webapi/BOM/BatchUnApprove',
  bomBipQueryPagePath: '/webapi/BOM/BIPQueryPage', unitCodeMappings: {}, writeEnabled: false,
}

const customerSettings = {
  baseUrl: settings.baseUrl, username: 'pdm', passwordConfigured: true, autoSyncEnabled: false, autoSyncIntervalMinutes: 60,
  lastSyncAt: null, lastSyncCount: 0, lastAutoSyncAttemptAt: null, lastAutoSyncError: null,
}

function mountPage() {
  return mount(U9IntegrationManagement, {
    props: {
      token: 'token', companyId: 'org-ks', customers: [{ id: 'customer-1', code: 'C001', name: '测试客户', isActive: true }], customerSettings,
      pending: false, canViewU9: true, canManageBase: true, canManageCustomers: true,
      onSaveCustomerSettings: vi.fn(async input => ({ ...customerSettings, ...input, passwordConfigured: true })),
      onTestCustomerConnection: vi.fn(async () => ({ customerCount: 1, skippedCount: 0, testedAt: '2026-08-20T00:00:00Z' })),
      onSyncCustomers: vi.fn(async () => ({ customerCount: 1, skippedCount: 0, syncedAt: '2026-08-20T00:00:00Z', settings: customerSettings, customers: [] })),
    },
    global: { plugins: [ElementPlus] },
  })
}

function syncStatus(categoryCodes: string[] = ['01']) {
  const settings = { autoSyncEnabled: true, scheduleTime: '02:00', syncIntervalHours: 24, referencePageSize: 1000, detailBatchSize: 50, categoryCodes }
  const base = {
    parentCode: null, allowCreate: true, isVisible: true, isActive: true, pdmKind: 'Standard',
    selectable: true, u9Count: null, plmCount: 0, differenceCount: null, checkedAt: null,
  }
  const categoryOptions: U9MaterialSyncOption[] = [
    { ...base, code: '01', name: '原料', u9Count: 0, differenceCount: 0, checkedAt: '2026-12-28T01:00:00Z' },
    { ...base, code: '0101', name: '电气外购件', parentCode: '01', allowCreate: false, u9Count: 5155, plmCount: 1175, differenceCount: 3980, checkedAt: '2026-12-28T02:00:00Z' },
    { ...base, code: '02', name: '半成品' },
    { ...base, code: '0201', name: '已失效', parentCode: '02', isActive: false, selectable: false },
    { ...base, code: '0202', name: '已隐藏', parentCode: '02', isVisible: false, selectable: false },
    { ...base, code: '03', name: '未设置', pdmKind: null, allowCreate: false, selectable: true },
  ].map(item => ({ ...item, selected: categoryCodes.includes(item.code) }))
  return { settings, categoryOptions, categories: categoryOptions.filter(item => item.selected) }
}

describe('U9IntegrationManagement', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    api.requestJson.mockImplementation(async (path: string) => {
      const calendar = { mode: 'Interval', every: 60, weekday: 0, monthDay: 1, at: '00:00:00' }
      if (path === '/api/u9-sync-policy/materials')
        return { schedule: { ...calendar, mode: 'Daily', every: 1, at: '02:00:00' }, progressSeconds: 5 }
      if (path === '/api/u9-sync-policy/inventory')
        return { schedule: calendar, progressSeconds: 5 }
      if (path === '/api/u9-sync-policy/procurement')
        return {
          schedule: { ...calendar, every: 15 }, ordinarySchedule: { ...calendar, mode: 'Daily', every: 1, at: '02:00:00' },
          ordinaryDocumentSchedule: calendar, historicalDocumentSchedule: calendar, recentDocumentDays: 30, progressSeconds: 5,
        }
      if (path.startsWith('/api/u9-sync-policy/') && path.endsWith('/attempts')) return []
    })
    api.getU9MaterialIntegration.mockResolvedValue({ ...settings })
    api.getU9MaterialFullSyncStatus.mockResolvedValue({
      settings: { autoSyncEnabled: true, scheduleTime: '02:00', syncIntervalHours: 24, referencePageSize: 1000, detailBatchSize: 50 },
      categories: [{ code: '0101', name: '电气外购件' }, { code: '0302', name: '设备' }],
      latestRun: {
        id: 'run-1', triggerKind: 'Scheduled', status: 'Succeeded', categoryCodes: ['0101', '0302'],
        categoryCount: 2, completedCategoryCount: 2, discoveredCount: 120, createdCount: 10,
        refreshedCount: 108, skippedCount: 2, failedCategoryCount: 0,
        startedAt: '2026-09-01T18:00:00Z', completedAt: '2026-09-01T18:10:00Z',
        categoryResults: [{ categoryCode: '0302', categoryName: '设备', discoveredCount: 20, createdCount: 2, refreshedCount: 18, skippedCount: 0, maximumSequence: 5424, succeeded: true }],
      },
    })
    api.startU9MaterialFullSync.mockResolvedValue({ message: '全量同步已启动' })
    api.getU9InventorySyncStatus.mockResolvedValue({
      settings: { autoSyncEnabled: true, syncIntervalMinutes: 60, queryPath: '/webapi/Invtrans/QueryQohAndAvailable' },
      latestRun: {
        id: 'inventory-run-1', triggerKind: 'Scheduled', status: 'Succeeded', sourceRowCount: 200,
        storedRowCount: 120, materialCount: 45, startedAt: '2026-09-05T00:00:00Z', completedAt: '2026-09-05T00:01:00Z',
      },
    })
    api.startU9InventoryFullSync.mockResolvedValue({ message: '库存全量刷新已启动' })
    api.updateU9InventorySyncSettings.mockImplementation(async input => ({ ...input }))
    api.getU9ProcurementSyncStatus.mockResolvedValue({
      settings: { autoSyncEnabled: true, syncIntervalMinutes: 15, queryPath: '/webapi/QueryCommon/QueryInfoBySql' },
      latestRun: null,
    })
    api.startU9ProcurementFullSync.mockResolvedValue({ message: '备料同步已启动' })
    api.updateU9ProcurementSyncSettings.mockImplementation(async input => ({ ...input }))
    api.updateU9MaterialIntegration.mockImplementation(async input => ({ ...input, clientSecretConfigured: true }))
    api.testU9MaterialIntegration.mockResolvedValue({ ...settings, testedAt: '2026-08-20T00:00:00Z' })
    api.previewU9MaterialSample.mockResolvedValue({ categoryCodes: ['0101', '0102', '0204'], limitPerCategory: 10, queriedAt: '2026-08-20T00:00:00Z', items: [] })
    api.queryU9Bom.mockResolvedValue({
      queryPath: '/webapi/BOM/Query', requestPreview: '[{"Org":{"Code":"7"},"ItemMaster":{"Code":"03010000001"}}]', queriedAt: '2026-08-21T00:00:00Z',
      result: { responseCode: 0, boms: [{ itemCode: '03010000001', itemName: '测试设备', bomVersionCode: 'V1', organizationCode: '7', productUomCode: '001', lot: 1, status: 2, bomType: 1, bomSort: 0, projectMapNum: 'ASM-001', explain: '测试BOM', components: [{ sequence: 10, itemCode: '01020000057', itemName: '阀岛', usageQty: 2, issueUomCode: '001', parentQty: 1 }] }] },
    })
    api.previewU9BomWrite.mockResolvedValue({ operation: 0, path: '/webapi/BOM/Create', requestPreview: '[{"ItemMaster":{"Code":"02010003168"}}]', requestSha256: 'ABC123', baselineSha256: 'EMPTY', requiredConfirmation: '创建 02010003168/A1', addedComponentCount: 1, retainedHistoricalComponentCount: 0, generatedAt: '2026-08-21T00:00:00Z' })
    api.executeU9BomWrite.mockResolvedValue({ preview: {}, writeResult: { responseCode: 0, rows: [{ isSuccess: true }] }, verification: { responseCode: 0, boms: [] }, executedAt: '2026-08-21T00:01:00Z' })
  })

  it('把接口设置放在基础设置右侧，并统一展示客户料品和BOM接口', async () => {
    const wrapper = mountPage()
    await flushPromises()

    expect(wrapper.find('.u9-integration-page > .pdm-pagebar').exists()).toBe(false)
    const tabs = wrapper.findAll('.u9-interface-tabs > .el-tabs__header [role="tab"]')
    expect(wrapper.findAll('.sync-tabs [role="tab"]').map(tab => tab.text())).toEqual(['料品对账', '库存同步', '备料同步', 'BOM查询与维护'])
    expect(tabs.map(tab => tab.text())).toEqual(['基础设置', '接口设置', '客户查询', '料品同步', '采购采集'])
    expect(tabs.find(tab => tab.text().includes('基础设置'))?.attributes('aria-selected')).toBe('true')
    expect(wrapper.get('input[name="u9BaseUrl"]').element).toHaveProperty('value', settings.baseUrl)

    await tabs.find(tab => tab.text().includes('客户查询'))!.trigger('click')
    await flushPromises()
    const customerPage = wrapper.get('[aria-label="U9C客户同步"]')
    expect(customerPage.text()).toContain('测试客户')
    expect(customerPage.text()).toContain('GetCommonReference/Create')
    expect(customerPage.text()).not.toContain('U9C服务地址')
    expect(customerPage.text()).not.toContain('U9C用户')
    expect(customerPage.find('input[name="u9CustomerBaseUrl"]').exists()).toBe(false)
    expect(customerPage.find('input[name="u9CustomerUser"]').exists()).toBe(false)
    expect(customerPage.find('.pdm-pagebar').exists()).toBe(false)
    expect(customerPage.find('.pdm-crm-customer-list').exists()).toBe(true)
    expect(customerPage.get('.pdm-manager-actions').findAll('button').map(button => button.text().trim())).toEqual(['测试连接', '保存同步计划', '从U9C同步'])

    await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('接口设置'))!.trigger('click')
    await flushPromises()
    const interfacePage = wrapper.get('[aria-label="U9C接口设置"]')
    expect(interfacePage.find('.u9-card-heading, .el-alert').exists()).toBe(false)
    expect(interfacePage.text()).toContain('客户接口')
    expect(interfacePage.text()).toContain('料品接口')
    expect(interfacePage.text()).toContain('库存与采购接口')
    expect(interfacePage.text()).toContain('BOM接口')
    expect(interfacePage.get('input[name="u9CustomerQueryPath"]').element).toHaveProperty('value', settings.customerQueryPath)
    expect(interfacePage.get('input[name="u9InventoryQueryPath"]').element).toHaveProperty('value', '/webapi/Invtrans/QueryQohAndAvailable')
    expect(interfacePage.get('input[name="u9ProcurementQueryPath"]').element).toHaveProperty('value', '/webapi/QueryCommon/QueryInfoBySql')
    expect(interfacePage.get('input[name="u9BomCreatePath"]').element).toHaveProperty('value', settings.bomCreatePath)
    expect(interfacePage.get('.el-checkbox').text()).toBe('启用 U9C 真实写入')
    expect(interfacePage.get('.u9-write-note').text()).toBe('开启后，审批通过的料品及 BOM 可自动同步至 U9C，手动同步仍需预览并确认。关闭后仅允许查询。')
    expect(interfacePage.get('input[type="checkbox"]').element).toHaveProperty('checked', false)
  })

  it('保留已开启的真实写入设置，确认弹窗与页面说明一致，取消时不保存', async () => {
    api.getU9MaterialIntegration.mockResolvedValueOnce({ ...settings, writeEnabled: true })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel')
      .mockResolvedValueOnce('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    const wrapper = mountPage()
    try {
      await flushPromises()
      await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('接口设置'))!.trigger('click')
      await flushPromises()
      const panel = wrapper.get('[aria-label="U9C接口设置"]')
      const save = panel.findAll('button').find(button => button.text().includes('保存接口设置'))!
      expect(panel.get('input[type="checkbox"]').element).toHaveProperty('checked', true)
      await save.trigger('click')
      await flushPromises()
      expect(confirm).toHaveBeenCalledWith(panel.get('.u9-write-note').text(), '确认开启 U9C 真实写入', expect.any(Object))
      expect(api.updateU9MaterialIntegration).not.toHaveBeenCalled()
      expect(api.updateU9InventorySyncSettings).not.toHaveBeenCalled()
      expect(api.updateU9ProcurementSyncSettings).not.toHaveBeenCalled()
      await save.trigger('click')
      await flushPromises()
      expect(api.updateU9MaterialIntegration).toHaveBeenCalledTimes(1)
      expect(api.updateU9MaterialIntegration).toHaveBeenCalledWith(expect.objectContaining({ writeEnabled: true }), 'token')
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('历史同步保存的连接和命令超时分别显示中文原因', async () => {
    api.getU9MaterialFullSyncStatus.mockResolvedValue({
      ...syncStatus(['0101']),
      latestRun: { id: 'run-old', status: 'Failed', lastError: 'Connect Timeout expired.',
        categoryResults: [{ categoryCode: '0101', categoryName: '电气外购件', succeeded: false,
          error: 'The Command Timeout expired before the operation completed.' }] },
    })
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('料品同步'))!.trigger('click')
    await flushPromises()
    const panel = wrapper.get('[aria-label="U9C料品自动全量同步"]')
    expect(panel.text()).toContain('连接超时')
    expect(panel.text()).toContain('数据库命令执行超时')
    expect(panel.text()).not.toContain('Timeout expired')
    wrapper.unmount()
  })

  it('显示续传进度和剩余时间，导出仅用于有权限的已完成任务', async () => {
    const running = { ...syncStatus(['0101']), canExportDifferences: true, idleMinutes: 15,
      latestRun: { id: 'run-test', status: 'Running', categoryResults: [], progress: {
        isFull: true, resuming: true, categoryCode: '0101', stage: '核对明细', processed: 1500, total: 3000,
        reused: 1200, remainingSeconds: 70, updatedAt: '2026-12-30T00:00:00Z' } } }
    api.getU9MaterialFullSyncStatus.mockResolvedValue(running)
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('料品同步'))!.trigger('click')
    const panel = wrapper.get('[aria-label="U9C料品自动全量同步"]')
    const info = panel.get('[aria-label="料品对账进度"]')
    expect(info.text()).toContain('全量续传')
    expect(info.text()).toContain('50%')
    expect(info.text()).toContain('剩余约 2 分钟')
    expect(info.text()).toContain('已复用 1,200 条')
    const button = () => panel.findAll('button').find(b => b.text().includes('导出差异'))
    expect(button()?.attributes('disabled')).toBeDefined()
    const finished = { ...running, latestRun: { ...running.latestRun, status: 'Succeeded', completedAt: '2026-12-30T01:00:00Z' } }
    const refresh = () => panel.findAll('button').find(b => b.text().trim() === '刷新')!.trigger('click')
    api.getU9MaterialFullSyncStatus.mockResolvedValue(finished)
    await refresh()
    await flushPromises()
    await button()!.trigger('click')
    await flushPromises()
    expect(api.downloadU9MaterialDifferences).toHaveBeenCalledWith('run-test', 'token', expect.anything())
    api.getU9MaterialFullSyncStatus.mockResolvedValue({ ...finished, canExportDifferences: false })
    await refresh()
    await flushPromises()
    expect(button()).toBeUndefined()
    wrapper.unmount()
  })

  it('切换公司或撤销权限后放弃旧的同步确认，恢复权限后重新读取状态', async () => {
    const wrapper = mountPage()
    const confirm = vi.spyOn(ElMessageBox, 'confirm')
    let finish!: () => void
    confirm.mockImplementationOnce(() => new Promise(resolve => {
      finish = () => resolve('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    }))
    try {
      await flushPromises()
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '料品同步')!.trigger('click')
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      await card.findAll('button').find(button => button.text() === '立即同步')!.trigger('click')
      await wrapper.setProps({ companyId: 'org-new', canManageBase: false })
      finish()
      await flushPromises()
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(1)
      await wrapper.setProps({ token: 'new-session', canManageBase: true })
      await flushPromises()
      expect(api.getU9ProcurementSyncStatus).toHaveBeenLastCalledWith('new-session')
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('定时任务启动后轮询进度，断线时保留页数，切换分类或撤权不再轮询', async () => {
    vi.useFakeTimers()
    const visible = vi.spyOn(document, 'hidden', 'get').mockReturnValue(false)
    const wrapper = mountPage()
    try {
      await flushPromises()
      await wrapper.setProps({ active: true })
      await wrapper.get('#tab-material-sync').trigger('click')
      await wrapper.get('#tab-procurement').trigger('click')
      await flushPromises()
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      const documents = ['领料申请', '请购', '标准采购', '采购入库', '材料出库', '杂发出库', '转换入库', '采购交期']
      const names = () => card.findAll('.stage-heading > span').map(item => item.text())
      expect(names()).toEqual(documents)
      expect(card.get('.stage-list').text()).toContain('未开始')
      const run = { status: 'Running', startedAt: new Date().toISOString() }
      const settings = { autoSyncEnabled: true, syncIntervalMinutes: 15, queryPath: '' }
      api.getU9ProcurementSyncStatus.mockResolvedValueOnce({ settings, latestRun: run })
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(2)
      await vi.advanceTimersByTimeAsync(30000)
      await flushPromises()
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(3)
      expect(card.text()).toContain('暂未取得本轮分阶段数据')
      expect(names()).toEqual(documents)
      expect(card.get('.stage-list').text()).toContain('等待进度')
      api.getU9ProcurementSyncStatus.mockResolvedValueOnce({ settings, latestRun: {
        ...run, progress: { stage: '采购入库', projectCount: 239, pages: 27, rows: 50000, elapsedMs: 78100, idleMs: 62100,
          mode: '增量核对', resuming: true, fullCheckHours: 168, reusedRows: 21000, loadedRows: 300, fallbackPages: 1,
          stages: [{ name: '采购入库', elapsedMs: 64000 }], pending: [{ scope: '制番号', page: 5, batch: 2, batches: 6, action: '核对版本', elapsedMs: 62100 }] },
      } })
      await vi.advanceTimersByTimeAsync(5000)
      expect(card.text()).toContain('已校验 27 页')
      expect(names()).toEqual(documents)
      expect(card.get('.stage-list .current').text()).toContain('采购入库')
      expect(card.get('.stage-list').text()).toContain('待同步')
      expect(card.text()).toContain('50,000 行')
      expect(card.text()).toContain('制番号 · 第 5 页')
      expect(card.text()).toContain('第 2 / 6 批 · 核对版本')
      expect(card.text()).toContain('断点续传 · 增量核对')
      expect(card.text()).toContain('已复用 21,000 行')
      expect(card.text()).toContain('整页重读 1 页')
      expect(card.text()).toContain('正在等待 U9C 返回')
      api.getU9ProcurementSyncStatus.mockRejectedValueOnce(new Error('private exception'))
      await vi.advanceTimersByTimeAsync(5000)
      expect(card.text()).toContain('暂时无法刷新状态')
      expect(names()).toEqual(documents)
      expect(card.text()).not.toContain('private exception')
      expect(card.text()).toContain('已校验 27 页')
      await wrapper.get('#tab-bom').trigger('click')
      const calls = api.getU9ProcurementSyncStatus.mock.calls.length
      await vi.advanceTimersByTimeAsync(31000)
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(calls)
      await wrapper.setProps({ canManageBase: false })
      await vi.advanceTimersByTimeAsync(31000)
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(calls)
      expect(wrapper.find('#tab-procurement').exists()).toBe(false)
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
    } finally {
      wrapper.unmount()
      visible.mockRestore()
      vi.useRealTimers()
    }
  })

  it('近期单据显示两类项目的间隔，随项目设置联动，不改变单据期限或启动同步', async () => {
    const wrapper = mountPage()
    try {
      await wrapper.setProps({ active: true })
      await wrapper.get('#tab-material-sync').trigger('click')
      await wrapper.get('#tab-procurement').trigger('click')
      await flushPromises()
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      const recent = card.get('.sync-time__recent')
      expect(recent.text()).toContain('活跃项目 每 15 分钟')
      expect(recent.text()).toContain('普通项目 每 1 天 02:00')
      expect(recent.text()).toContain('上方「项目同步」')
      const groups = card.findAll('.sync-time__group')
      const intervals = groups[1].findAll('.el-input-number input')
      await intervals[0].setValue('45')
      await intervals[1].setValue('3')
      expect(recent.text()).toContain('活跃项目 每 45 分钟')
      expect(recent.text()).toContain('普通项目 每 3 天 02:00')
      expect((groups[2].get('.el-input-number input').element as HTMLInputElement).value).toBe('30')
      expect(api.requestJson.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
    } finally {
      wrapper.unmount()
    }
  })

  it('区分备料同步的状态刷新和立即同步', async () => {
    const wrapper = mountPage()
    const confirm = vi.spyOn(ElMessageBox, 'confirm')
      .mockRejectedValueOnce('cancel')
      .mockResolvedValueOnce('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    try {
      await flushPromises()
      await wrapper.setProps({ active: true })
      await wrapper.get('#tab-material-sync').trigger('click')
      await wrapper.get('#tab-procurement').trigger('click')
      await flushPromises()
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      expect(card.text()).toContain('用于备料、项目预算和风险统计')
      expect(card.text()).toContain('采购分析和库存另行同步')
      expect(card.text()).toContain('按项目和单据分级')
      expect(card.text()).toContain('每 15 分钟')
      const statusReads = api.getU9ProcurementSyncStatus.mock.calls.length
      await card.findAll('button').find(button => button.text() === '刷新状态')!.trigger('click')
      await flushPromises()
      expect(api.getU9ProcurementSyncStatus).toHaveBeenCalledTimes(statusReads + 1)
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
      const synchronize = card.findAll('button').find(button => button.text() === '立即同步')!
      await synchronize.trigger('click')
      await flushPromises()
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
      await synchronize.trigger('click')
      await flushPromises()
      expect(api.startU9ProcurementFullSync).toHaveBeenCalledExactlyOnceWith('token', '', '', undefined)
      expect(confirm.mock.calls[0][0]).toContain('同步成功后更新相关快照')
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('已有待补读页时仍显示最终失败、快照状态和实际结束时间，刷新不启动补读', async () => {
    const settings = { autoSyncEnabled: false, syncIntervalMinutes: 60, queryPath: '/webapi/CommonEntity/Query' }
    const latestRun = {
      id: 'legacy-run', triggerKind: 'Manual', status: 'Failed', canResume: true,
      startedAt: '2027-01-02T17:08:53+08:00', completedAt: '2027-01-02T23:58:32+08:00',
      lastError: 'U9C 采购明细读取不完整，未切换快照。请核对接口返回后重新刷新。',
      progress: { stage: '核对明细', elapsedMs: 24579000, pending: [], stages: [], deferredBatches: 1,
        failedPage: { scope: '项目号', batch: 1, batches: 6, page: 46, action: '读取明细' } },
    }
    api.getU9ProcurementSyncStatus.mockResolvedValue({ settings, latestRun, lastSuccessAt: '2026-12-22T16:11:59+08:00' })
    const wrapper = mountPage()
    try {
      await wrapper.setProps({ active: true })
      await wrapper.get('#tab-material-sync').trigger('click')
      await wrapper.get('#tab-procurement').trigger('click')
      await flushPromises()
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      expect(card.get('.u9-card-heading .el-tag').text()).toBe('同步失败')
      expect(card.get('.progress-head').text()).toContain('快照未更新')
      expect(card.text()).toContain('等待补读 1 批')
      expect(card.text()).toContain('第 46 页')
      expect(card.text()).toContain('自动同步已关闭')
      expect(card.text()).toContain('最近结束')
      expect(card.get('.el-alert').text()).toContain('最近成功')
      expect(card.get('.el-alert').text()).toContain('不会启动同步')
      expect(card.text()).toContain('采购明细读取不完整')
      expect(card.get('.el-alert').text()).not.toContain('重新刷新')
      api.getU9ProcurementSyncStatus.mockResolvedValue({ settings, latestRun: {
        ...latestRun, status: 'Succeeded', lastError: null, progress: null, canResume: false,
      } })
      await card.findAll('button').find(button => button.text() === '刷新状态')!.trigger('click')
      await flushPromises()
      expect(card.get('.u9-card-heading .el-tag').text()).toContain('同步成功')
      expect(card.text()).not.toMatch(/快照未更新|等待补读|第 46 页|采购明细读取不完整/)
      expect(api.startU9ProcurementFullSync).not.toHaveBeenCalled()
    } finally {
      wrapper.unmount()
    }
  })

  it('从等待补读的记录继续同一轮同步', async () => {
    api.getU9ProcurementSyncStatus.mockResolvedValue({
      settings: { autoSyncEnabled: false, syncIntervalMinutes: 15, queryPath: '/webapi/CommonEntity/Query' },
      latestRun: {
        id: 'full-run', triggerKind: 'Full', status: 'Failed', canResume: true,
        lastError: '有 1 个批次待补读。其余批次已继续处理，完整快照将在补齐后更新。',
        startedAt: '2027-01-01T00:00:00Z', completedAt: '2027-01-01T00:10:00Z',
        progress: {
          stage: '材料出库', elapsedMs: 600000, pending: [], stages: [], deferredBatches: 1, checkpointPages: 2609,
          splitPages: 2, recoveredPages: 1, splitRequests: 32, skippedRows: 1, reusedSplitRows: 999,
          pageGaps: [{ stage: '材料出库', scope: '项目号', batch: 1, page: 46, pendingRows: 1,
            skippedPositions: [678], reason: 'U9C 单行查询返回 500，已跳过并保留缺口' }],
        },
      },
    })
    const wrapper = mountPage()
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    try {
      await wrapper.setProps({ active: true })
      await wrapper.get('#tab-material-sync').trigger('click')
      await wrapper.get('#tab-procurement').trigger('click')
      await flushPromises()
      const card = wrapper.get('[aria-label="U9C 备料同步"]')
      expect(card.text()).toContain('等待补读')
      expect(card.get('.stage-list').text()).toContain('材料出库待补读')
      expect(card.text()).toContain('从断点直接恢复 2,609 页')
      expect(card.text()).toContain('异常页 2 页 · 已拆分恢复 1 页')
      expect(card.text()).toContain('复用页内明细 999 行')
      expect(card.text()).toContain('跳过 1 行待补读')
      expect(card.get('.page-gaps').text()).toContain('第 46 页')
      expect(card.get('.page-gaps').text()).toContain('页内第 678 行')
      expect(card.get('.page-gaps').text()).toContain('U9C 单行查询返回 500')
      await card.findAll('button').find(button => button.text() === '继续同步')!.trigger('click')
      await flushPromises()
      expect(api.startU9ProcurementFullSync).toHaveBeenCalledExactlyOnceWith('token', 'resume', '', 'full-run')
      expect(confirm.mock.calls[0][0]).toContain('断点')
      expect(confirm.mock.calls[0][0]).toContain('可能重新读取')
    } finally {
      confirm.mockRestore()
      wrapper.unmount()
    }
  })

  it('料品同步显示动态分类的定时全量同步状态，不再提供样本导入', async () => {
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('料品同步'))!.trigger('click')
    await flushPromises()

    const panel = wrapper.get('[aria-label="U9C料品自动全量同步"]')
    expect(wrapper.get('#pane-materials .sync-time > summary').text()).toContain('每 1 天 02:00')
    expect(panel.text()).toContain('0302 设备')
    expect(panel.text()).toContain('本轮对账（新建＋刷新）118')
    expect(panel.text()).toContain('最大流水')
    expect(panel.text()).toContain('立即全量同步')
    expect(panel.text()).not.toContain('每类最多10条')
    expect(panel.text()).not.toContain('只读预览')
    expect(api.getU9MaterialFullSyncStatus).toHaveBeenCalledWith('token')
    expect(api.previewU9MaterialSample).not.toHaveBeenCalled()
    expect(api.importU9MaterialSample).not.toHaveBeenCalled()
    await wrapper.get('#tab-inventory').trigger('click')
    await flushPromises()
    const inventoryPanel = wrapper.get('[aria-label="U9C库存自动全量刷新"]')
    expect(inventoryPanel.text()).toContain('每 60 分钟')
    expect(inventoryPanel.text()).toContain('库存快照明细120')
    expect(inventoryPanel.text()).toContain('覆盖料号45')
    expect(inventoryPanel.text()).toContain('刷新')
    expect(inventoryPanel.text()).not.toContain('库存查询接口路径')
    expect(inventoryPanel.find('input[name="u9InventoryQueryPath"]').exists()).toBe(false)
    expect(api.getU9InventorySyncStatus).toHaveBeenCalledWith('token')
  })

  it('同步范围独立于开放创建，父子分别勾选，全选含折叠分类，明确空范围且刷新不覆盖草稿', async () => {
    let status = syncStatus()
    api.getU9MaterialFullSyncStatus.mockImplementation(async () => status)
    api.updateU9MaterialFullSyncSettings.mockImplementation(async (input: U9MaterialFullSyncSettings) => {
      status = syncStatus(input.categoryCodes)
      return status.settings
    })
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.get('#tab-material-sync').trigger('click')
    const panel = wrapper.get('[aria-label="U9C料品自动全量同步"]')
    const button = (name: string) => panel.findAll('button').find(item => item.text() === name)!
    const checkbox = (code: string) => panel.get<HTMLInputElement>('input[aria-label^="参与同步 ' + code + ' "]')
    const rows = panel.findAll('[aria-label="同步范围及数量"] tbody tr')
    const columns = (row: number) => rows[row].findAll('td').map(item => item.text())
    expect(columns(0).slice(1, 5)).toEqual(['是', '0', '0', '0'])
    expect(columns(1).slice(1, 5)).toEqual(['否', '5,155', '1,175', '3,980'])
    expect(columns(1)[5]).toContain('10:00:00')
    expect(columns(2).slice(1)).toEqual(['是', '待核对', '0', '待核对', '—'])
    expect(columns(3)[0]).toContain('U9C 无效')
    expect(columns(4)[0]).toContain('PLM 不可见')
    expect(columns(5)[1]).toBe('否')
    for (const code of ['0201', '0202']) expect(checkbox(code).element.disabled).toBe(true)
    expect(checkbox('03').element.disabled).toBe(false)
    expect(checkbox('01').element.checked).toBe(true)
    expect(checkbox('0101').element.checked).toBe(false)
    expect(button('立即全量同步').attributes('disabled')).toBeUndefined()
    await checkbox('0101').setValue(true)
    await checkbox('01').setValue(false)
    expect(button('立即全量同步').attributes('disabled')).toBeDefined()
    await button('刷新').trigger('click')
    await flushPromises()
    expect(checkbox('0101').element.checked).toBe(true)
    expect(checkbox('01').element.checked).toBe(false)
    await panel.get('[aria-label="折叠原料"]').trigger('click')
    expect(panel.find('[aria-label="参与同步 0101 电气外购件"]').exists()).toBe(false)
    await button('清空').trigger('click')
    await button('全选').trigger('click')
    expect(panel.text()).toContain('已选 4 / 4')
    await panel.get('form').trigger('submit')
    await flushPromises()
    expect(api.updateU9MaterialFullSyncSettings).toHaveBeenCalledWith({ ...syncStatus().settings, categoryCodes: ['01', '0101', '02', '03'] }, 'token')
    expect(button('立即全量同步').attributes('disabled')).toBeUndefined()
    await button('清空').trigger('click')
    await panel.get('form').trigger('submit')
    await flushPromises()
    expect(api.updateU9MaterialFullSyncSettings).toHaveBeenLastCalledWith({ ...syncStatus().settings, categoryCodes: [] }, 'token')
    expect(button('立即全量同步').attributes('disabled')).toBeDefined()
    expect(panel.text()).toContain('请勾选分类并保存后再同步')
    expect(api.startU9MaterialFullSync).not.toHaveBeenCalled()
    expect(api.updateU9MaterialIntegration).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('按料号同步保留前导零，去除重复，不改分类设置', async () => {
    api.getU9MaterialFullSyncStatus.mockResolvedValue(syncStatus([]))
    api.synchronizeU9MaterialCodes.mockResolvedValue([
      { materialCode: '0000123', categoryCode: '0104', status: 'Imported' },
      { materialCode: '不存在', status: 'Skipped', message: 'U9C 未返回唯一匹配的料品。' },
    ])
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.get('#tab-material-sync').trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(item => item.text() === '按料号同步')!.trigger('click')
    await flushPromises()
    const input = document.body.querySelector<HTMLTextAreaElement>('textarea[aria-label="U9C 料号"]')!
    const dialog = input.closest('[role="dialog"]')!
    input.value = '0000123\n0000123，不存在'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flushPromises()
    expect(dialog.textContent).toContain('已输入 2 / 50')
    input.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flushPromises()
    expect(api.synchronizeU9MaterialCodes).toHaveBeenCalledWith(['0000123', '不存在'], 'token')
    expect(dialog.textContent).toContain('已导入')
    expect(dialog.textContent).toContain('待核实')
    expect(api.updateU9MaterialFullSyncSettings).not.toHaveBeenCalled()
    expect(api.startU9MaterialFullSync).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('切换公司后忽略旧响应，撤销权限后不再展示或加载同步范围', async () => {
    let finishFirst!: (status: ReturnType<typeof syncStatus>) => void
    api.getU9MaterialFullSyncStatus.mockReturnValueOnce(new Promise(resolve => { finishFirst = resolve }))
      .mockResolvedValue(syncStatus(['02']))
    const wrapper = mountPage()
    await wrapper.setProps({ companyId: 'org-b', token: 'token-b' })
    await flushPromises()
    finishFirst(syncStatus())
    await flushPromises()
    expect(wrapper.get<HTMLInputElement>('[aria-label="参与同步 02 半成品"]').element.checked).toBe(true)
    expect(wrapper.get<HTMLInputElement>('[aria-label="参与同步 01 原料"]').element.checked).toBe(false)
    await wrapper.setProps({ canManageBase: false })
    await flushPromises()
    expect(wrapper.find('[aria-label="同步范围"]').exists()).toBe(false)
    expect(api.getU9MaterialFullSyncStatus).toHaveBeenCalledTimes(2)
    expect(api.getU9MaterialFullSyncStatus).toHaveBeenLastCalledWith('token-b')
    wrapper.unmount()
  })

  it('保存基础设置时保留料品接口参数', async () => {
    const wrapper = mountPage()
    await flushPromises()

    await wrapper.get('input[name="u9OrganizationCode"]').setValue('8')
    await wrapper.findAll('button').find(button => button.text().includes('保存基础设置'))!.trigger('click')
    await flushPromises()

    expect(api.updateU9MaterialIntegration).toHaveBeenCalledWith(expect.objectContaining({
      organizationCode: '8',
      itemCreatePath: settings.itemCreatePath,
      bomCreatePath: settings.bomCreatePath,
      unitCodeMappings: {},
    }), 'token')
  })

  it('保存统一接口设置时同时提交客户料品库存和BOM路径', async () => {
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text().includes('接口设置'))!.trigger('click')
    await flushPromises()

    await wrapper.findAll('button').find(button => button.text().includes('保存接口设置'))!.trigger('click')
    await flushPromises()

    expect(api.updateU9MaterialIntegration).toHaveBeenCalledWith(expect.objectContaining({
      baseUrl: settings.baseUrl,
      clientId: settings.clientId,
      clientSecret: null,
      writeEnabled: false,
      customerQueryPath: settings.customerQueryPath,
      bomCreatePath: settings.bomCreatePath,
      bomBipQueryPagePath: settings.bomBipQueryPagePath,
      unitCodeMappings: {},
    }), 'token')
    expect(api.updateU9InventorySyncSettings).toHaveBeenCalledWith({
      autoSyncEnabled: true,
      syncIntervalMinutes: 60,
      queryPath: '/webapi/Invtrans/QueryQohAndAvailable',
    }, 'token')
    expect(api.updateU9ProcurementSyncSettings).toHaveBeenCalledWith({
      autoSyncEnabled: true,
      syncIntervalMinutes: 15,
      queryPath: '/webapi/QueryCommon/QueryInfoBySql',
    }, 'token')
  })

  it('料品同步内的BOM维护可查询U9C并展示请求预览和子项', async () => {
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '料品同步')!.trigger('click')
    await flushPromises()

    const panel = wrapper.get('[aria-label="U9C BOM查询与维护"]')
    expect(panel.text()).toContain('当前只能查询')
    expect(panel.get('input[name="u9BomOrganizationCode"]').element).toHaveProperty('value', '7')
    await panel.get('input[name="u9BomItemCode"]').setValue('03010000001')
    await panel.get('input[name="u9BomVersionCode"]').setValue('V1')
    await panel.get('form').trigger('submit')
    await flushPromises()

    expect(api.queryU9Bom).toHaveBeenCalledWith(expect.objectContaining({ itemCode: '03010000001', bomVersionCode: 'V1' }), 'token')
    expect(panel.text()).toContain('/webapi/BOM/Query')
    expect(panel.text()).toContain('测试设备')
    expect(panel.text()).toContain('子项数')
  })

  it('BOM真实写入必须先预览并输入完全一致的确认文字', async () => {
    api.getU9MaterialIntegration.mockResolvedValueOnce({ ...settings, writeEnabled: true })
    const wrapper = mountPage()
    await flushPromises()
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '料品同步')!.trigger('click')
    await flushPromises()

    const panel = wrapper.get('[aria-label="U9C BOM查询与维护"]')
    await panel.findAll('button').find(button => button.text().includes('新建BOM'))!.trigger('click')
    await flushPromises()
    await wrapper.get('input[name="u9BomWriteItemCode"]').setValue('02010003168')
    expect(wrapper.get('input[name="u9BomWriteVersionCode"]').element).toHaveProperty('value', 'A1')
    expect(wrapper.get('input[name="u9BomWriteVersionCode"]').attributes('disabled')).toBeDefined()
    await wrapper.findAll('button').find(button => button.text().includes('生成请求预览'))!.trigger('click')
    await flushPromises()

    expect(api.previewU9BomWrite).toHaveBeenCalledWith(expect.objectContaining({ operation: 0, itemCode: '02010003168', bomVersionCode: 'A1' }), 'token')
    expect(document.body.textContent).toContain('/webapi/BOM/Create')
    const executeButton = Array.from(document.body.querySelectorAll('button')).find(button => button.textContent?.includes('确认执行并自动回查'))!
    expect(executeButton.disabled).toBe(true)
    expect(api.executeU9BomWrite).not.toHaveBeenCalled()
  })
})
