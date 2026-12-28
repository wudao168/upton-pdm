import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import ProductionPackageControlDialog from '../src/components/ProductionPackageControlDialog.vue'
import ProductionTrackingSettings from '../src/components/ProductionTrackingSettings.vue'
import ProductionWorkbench from '../src/components/ProductionWorkbench.vue'
import ProductionOperationPanel from '../src/components/ProductionOperationPanel.vue'
import { effectiveDemand, lineState, lotStage, type ProductionPackageAction, type ProductionPackageFlow, type ProductionPackagePreview, type ProductionReleaseRecord, type ProductionReleaseSummary } from '../src/productionTracking'
import { matchesProductionStatus } from '../src/productionStatusFilter'

const summary = (id: string, flowStatus: ProductionPackageFlow = 'Active'): ProductionReleaseSummary => ({
  releasePackageId: id, packageNumber: 'RP-' + id, projectId: 'project', projectCode: 'P-001', projectName: '制造测试',
  scope: 'NonStandardWithDrawing', publishedAt: '2026-12-01T00:00:00Z', status: '待接收', totalLines: 1, totalQuantity: 6,
  qualifiedLines: 0, issuedLines: 0, urgentLines: 0, priorityLines: 0, atRiskLines: 0, unplannedLines: 0,
  flowStatus, allowedPackageActions: flowStatus === 'Active' ? ['Pause', 'Offline', 'Cancel'] : flowStatus === 'Paused'
    ? ['Resume', 'Offline', 'Cancel'] : flowStatus === 'Offline' ? ['Reopen'] : [],
})
const record = (id: string, flowStatus: ProductionPackageFlow): ProductionReleaseRecord => ({
  rowVersion: 9, state: { ...summary(id, flowStatus), companyId: 'company', lines: [
    { id: 'line', materialKey: 'part', drawingNumber: 'D01', name: '端盖', revision: 'V1', unit: '件', requiredQuantity: 6, priority: 'Normal' },
  ], lots: [], movements: [] },
})
const preview = (id: string, action: ProductionPackageAction, overrides: Partial<ProductionPackagePreview> = {}): ProductionPackagePreview => ({
  releasePackageId: id, packageNumber: 'RP-' + id, action, rowVersion: 8, lineCount: 120, lotCount: 21, issuedQuantity: 5, remainingQuantity: 200,
  requiresDisposition: id === 'a', blockers: [], targetStatus: action === 'Offline' ? 'Offline' : 'Paused', ...overrides,
})
const dialog = (action: ProductionPackageAction, packages: ProductionReleaseSummary[]) => mount(ProductionPackageControlDialog, {
  props: { action, packages, token: 'token' },
  global: { stubs: { ElDialog: { template: '<div><slot /><slot name="footer" /></div>' } } },
})
afterEach(() => vi.restoreAllMocks())

describe('发布包操作', () => {
  it('跨包预览，原因和实物说明必填，部分成功后仅重试失败包且操作号不变', async () => {
    vi.spyOn(api, 'previewProductionPackage').mockImplementation(async (id, action) => preview(id, action))
    const submit = vi.spyOn(api, 'controlProductionPackage').mockResolvedValueOnce(record('a', 'Offline'))
      .mockRejectedValueOnce(new Error('网络中断，请核实结果。')).mockResolvedValueOnce(record('b', 'Offline'))
    const wrapper = dialog('Offline', [summary('a'), summary('b', 'Paused')])
    await flushPromises()
    expect(wrapper.text()).toContain('恢复跟踪时仍为整包暂停')
    expect(wrapper.text()).toContain('120')
    const button = wrapper.get<HTMLButtonElement>('button.pdm-primary-action')
    const [reason, disposition] = wrapper.findAll('textarea')
    expect(button.element.disabled).toBe(true)
    await reason!.setValue('  现场人工跟踪  ')
    expect(button.element.disabled).toBe(true)
    await disposition!.setValue('  实物已交外协  ')
    expect(submit).not.toHaveBeenCalled()
    await button.trigger('click')
    await flushPromises()
    expect(submit).toHaveBeenCalledTimes(2)
    expect(submit.mock.calls[0]![1]).toMatchObject({ action: 'Offline', reason: '现场人工跟踪', disposition: '实物已交外协', expectedRowVersion: 8 })
    expect(submit.mock.calls[1]![1].requestId).not.toBe(submit.mock.calls[0]![1].requestId)
    expect(submit.mock.calls[1]![1].disposition).toBeUndefined()
    expect(wrapper.get('[role=alert]').text()).toContain('网络中断')
    expect(wrapper.emitted('close')).toBeUndefined()
    await button.trigger('click')
    await flushPromises()
    expect(submit).toHaveBeenCalledTimes(3)
    expect(submit.mock.calls[2]).toEqual(submit.mock.calls[1])
    expect(wrapper.emitted('updated')).toHaveLength(2)
    expect(wrapper.emitted('close')).toEqual([[true]])
    wrapper.unmount()
  })
  it('恢复时提示实际恢复为暂停，预览受阻时不能提交', async () => {
    vi.spyOn(api, 'previewProductionPackage').mockResolvedValueOnce(preview('a', 'Reopen'))
      .mockResolvedValueOnce(preview('b', 'Cancel', { blockers: ['图纸变更尚未处理。'] }))
    const submit = vi.spyOn(api, 'controlProductionPackage')
    const reopen = dialog('Reopen', [summary('a', 'Offline')])
    await flushPromises()
    expect(reopen.text()).toContain('仍为整包暂停')
    reopen.unmount()
    const cancel = dialog('Cancel', [summary('b', 'Paused')])
    await flushPromises()
    expect(cancel.text()).toContain('图纸变更尚未处理')
    expect(cancel.get<HTMLButtonElement>('.pdm-danger-action').element.disabled).toBe(true)
    expect(submit).not.toHaveBeenCalled()
    cancel.unmount()
  })
  it('未接收时可操作整包，明细筛选为空不改变范围，无授权包不可勾选，线下可单独查找', async () => {
    const packages = [summary('a'), { ...summary('b'), allowedPackageActions: [] }, summary('c', 'Offline'), summary('d', 'Cancelled'), summary('e', 'Paused')]
    vi.spyOn(api, 'listProductionTrackingProjects').mockResolvedValue([{ id: 'project', code: 'P-001', name: '示例', packages }])
    vi.spyOn(api, 'readProductionStatusRelease').mockImplementation(async id => record(id, packages.find(item => item.releasePackageId === id)!.flowStatus!))
    vi.spyOn(api, 'readProductionStatusSupplierChoices').mockRejectedValue(new api.PdmApiError('未获供应商库权限。', 403))
    const inspect = vi.spyOn(api, 'previewProductionPackage').mockImplementation(async (id, action) => preview(id, action))
    const wrapper = mount(ProductionWorkbench, {
      props: { token: 'token', username: 'test', permissions: ['project.content.view', 'production.tracking.view', 'production.assign'] },
      global: { stubs: { ProductionDrawingQr: true, ProductionOperationPanel: true, ReleaseAttentionBorder: true,
        ElDialog: { template: '<div><slot /><slot name="footer" /></div>' } } },
    })
    try {
      await flushPromises()
      const tree = wrapper.get('.production-workbench__tree')
      expect(tree.findAll('.production-workbench__package')).toHaveLength(3)
      expect(tree.findAll('.package-entry input')).toHaveLength(2)
      expect(wrapper.get('[aria-label="整包操作"]').text()).toContain('整包接收')
      await wrapper.get('[aria-label="搜索本包物料"]').setValue('完全不匹配')
      await wrapper.get('[aria-label="筛选生产状态"]').setValue('线下执行')
      await flushPromises()
      expect(tree.findAll('.production-workbench__package')).toHaveLength(1)
      expect(wrapper.get('[aria-label="整包操作"]').text()).toBe('恢复跟踪')
      expect(wrapper.text()).not.toContain('批量分配')
      await wrapper.get('[aria-label="筛选生产状态"]').setValue('已暂停')
      await flushPromises()
      expect(wrapper.get('[aria-label="整包操作"]').text()).toContain('整包取消')
      await wrapper.get('[aria-label="筛选生产状态"]').setValue('')
      await flushPromises()
      await tree.get('.package-selection input').setValue(true)
      await tree.get('.package-selection button').trigger('click')
      await flushPromises()
      expect(inspect.mock.calls.map(([id, action]) => [id, action])).toEqual([['a', 'Offline'], ['e', 'Offline']])
    } finally { wrapper.unmount() }
  })
  it.each(['Offline', 'Paused', 'Cancelled'] as const)('扫码查看 %s 仅读，不能补录或重打', async status => {
    const actions = vi.spyOn(api, 'readProductionActions')
    const wrapper = mount(ProductionOperationPanel, { props: { token: 'token', username: 'test', record: record('a', status), lineId: 'line' } })
    await flushPromises()
    expect(wrapper.text()).toContain('当前仅可查看')
    expect(wrapper.find('form').exists()).toBe(false)
    expect(actions).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it('公司开关按读取的版本保存', async () => {
    vi.spyOn(api, 'readProductionTrackingSettings').mockResolvedValue({ enabled: true, rowVersion: 8 })
    const save = vi.spyOn(api, 'saveProductionTrackingSettings').mockResolvedValue({ enabled: false, rowVersion: 9 })
    const wrapper = mount(ProductionTrackingSettings, { props: { token: 'token' } })
    await flushPromises()
    await wrapper.get('input').setValue(false)
    expect(save).not.toHaveBeenCalled()
    await wrapper.get('.pdm-primary-action').trigger('click')
    await flushPromises()
    expect(save).toHaveBeenCalledExactlyOnceWith(false, 8, 'token')
    expect(wrapper.text()).toContain('已保存')
    wrapper.unmount()
  })
  it('整包取消需求按已领用保留，抵扣历史暂停后新的环节暂停仍然可见', () => {
    const state = record('a', 'Active').state
    const lot = { id: 'l', lineId: 'line', route: 'Self' as const, quantity: 6, paused: false, frozen: false, schedule: [] }
    state.lots = [lot]
    const movement = { requestId: 'move', lotId: 'l', quantity: 1, actor: 'test', occurredAt: '2026-12-01T00:00:00Z', sourceKind: 'Assigned' }
    state.movements = [{ ...movement, id: '1', kind: 'TaskCancelled', cancelledPauseQuantity: 1 },
      { ...movement, id: '2', kind: 'Pause' }, { ...movement, id: '3', kind: 'Issue' }]
    expect(lotStage(state, lot)).toBe('部分暂停')
    state.flowStatus = 'Cancelled'
    expect(lineState(state, state.lines[0]!)).toBe('已取消')
    expect(effectiveDemand(state, state.lines[0]!)).toBe(1)
    expect(matchesProductionStatus('已取消', '', false)).toBe(false)
    expect(matchesProductionStatus('已取消', '已取消', false)).toBe(true)
  })
})
