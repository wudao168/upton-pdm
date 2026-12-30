import { flushPromises, mount } from '@vue/test-utils'
import { ElDropdown, ElDropdownItem } from 'element-plus'
import { afterEach, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import ProductionBatchControlPanel from '../src/components/ProductionBatchControlPanel.vue'
import ProductionWorkbench from '../src/components/ProductionWorkbench.vue'
import type { ProductionProject, ProductionReleaseRecord, ProductionScanContext } from '../src/productionTracking'
import { ElMessage } from '../src/statusMessage'

vi.mock('../src/statusMessage', () => ({ ElMessage: { success: vi.fn(), warning: vi.fn(), error: vi.fn() } }))

afterEach(() => vi.restoreAllMocks())

it('发布跟踪右侧只为已勾选物料读取可办动作，并在整批回执后更新发布包', async () => {
  const materialIds = ['line-one', 'line-two', 'line-three']
  const record: ProductionReleaseRecord = { rowVersion: 1, state: {
    releasePackageId: 'release', projectId: 'project', companyId: 'company', projectCode: 'P-001',
    projectName: '测试项目', packageNumber: 'RP-001', scope: 'NonStandardWithDrawing',
    publishedAt: '2026-12-01T02:00:00Z', receivedAt: '2026-12-01T03:00:00Z',
    lines: materialIds.map((id, index) => ({ id, materialKey: id, drawingNumber: `D-00${index + 1}`,
      name: `物料${index + 1}`, revision: 'W1', unit: '件', requiredQuantity: 2, priority: 'Normal' })),
    lots: materialIds.map(lineId => ({ id: `lot-${lineId}`, lineId, route: 'Self', quantity: 2,
      paused: false, frozen: false, schedule: [] })),
    movements: [],
  } }
  const summary = {
    releasePackageId: 'release', projectId: 'project', projectCode: 'P-001', projectName: '测试项目',
    packageNumber: 'RP-001', scope: 'NonStandardWithDrawing', publishedAt: record.state.publishedAt,
    receivedAt: record.state.receivedAt, status: '执行中', totalLines: 3, totalQuantity: 6,
    qualifiedLines: 0, issuedLines: 0, urgentLines: 0, priorityLines: 0, atRiskLines: 0, unplannedLines: 0,
  }
  const projects: ProductionProject[] = [{ id: 'project', code: 'P-001', name: '测试项目', packages: [
    summary,
    { ...summary, releasePackageId: 'issued', packageNumber: 'RP-002', status: '已完结', issuedLines: 3 },
    { ...summary, releasePackageId: 'closed', packageNumber: 'RP-003', status: '变更已结案' },
  ] }]
  const actionDefaults = { label: '', remainingQuantity: 2, bindingId: '', post: 'Control',
    workstationId: '', workstationName: '', resourceGroup: '', sourceKind: 'Assigned' }
  const context: ProductionScanContext = { canControl: true, hint: '', actions: [
    { ...actionDefaults, lotId: 'lot-line-one', kind: 'Pause' },
    { ...actionDefaults, lotId: 'lot-line-two', kind: 'Resume' },
    { ...actionDefaults, lotId: 'lot-line-three', kind: 'Cancelled' },
  ] }
  const list = vi.spyOn(api, 'listProductionTrackingProjects').mockResolvedValue(projects)
  const readRecord = vi.spyOn(api, 'readProductionStatusRelease').mockResolvedValue(record)
  vi.spyOn(api, 'readProductionStatusSupplierChoices').mockRejectedValue(new api.PdmApiError('未获供应商库权限。', 403))
  const preflight = vi.spyOn(api, 'readProductionBatchControlActions').mockResolvedValue(context)
  const wrapper = mount(ProductionWorkbench, {
    attachTo: document.body,
    props: { token: 'token', username: 'operator', permissions: ['project.content.view', 'production.status.view'] },
    global: { stubs: { ProductionBatchControlPanel: true, ProductionDrawingQr: true, ProductionOperationPanel: true, ProductionRevisionDisposition: true, ReleaseAttentionBorder: true } },
  })

  try {
    await flushPromises()
    const tree = wrapper.get('.production-workbench__tree')
    const statuses = tree.get<HTMLSelectElement>('[aria-label="筛选生产状态"]')
    const packageNumbers = () => tree.findAll('.production-workbench__package-number').map(item => [item.get('strong').text(), item.get('.package-identifier').text()].join(' · '))
    expect(tree.find('.production-workbench__toolbar input[type="checkbox"]').exists()).toBe(false)
    expect(statuses.text()).toContain('已领用')
    expect(packageNumbers()).toEqual(['P-001 · RP-001'])
    await statuses.setValue('已领用')
    expect(packageNumbers()).toEqual(['P-001 · RP-002'])
    expect(list).toHaveBeenCalledTimes(1)
    await statuses.setValue('')

    const right = wrapper.get('.production-workbench__detail [aria-label="批量流程操作"]')
    const check = (number: number) => wrapper.get<HTMLInputElement>(`input[aria-label="选择物料 D-00${number} W1"]`)
    const actionButtons = () => right.findAll<HTMLButtonElement>('.production-workbench__batch-control-button')
    const actionStates = () => Object.fromEntries(actionButtons().map(button => [button.text(), button.element.disabled]))
    const disabled = { 暂停: true, 恢复: true, 取消: true }
    expect(right.find('h4').exists()).toBe(false)
    expect(right.text()).not.toContain('勾选物料后可办理。')
    expect(actionStates()).toEqual(disabled)
    expect(right.findAll('button.pdm-danger-action').map(button => button.text())).toEqual(['暂停', '取消'])
    expect(right.get('button[data-pdm-primary]').text()).toBe('恢复')
    expect(preflight).not.toHaveBeenCalled()

    await check(1).setValue(true)
    await flushPromises()
    expect(preflight).toHaveBeenCalledExactlyOnceWith('release', 'token', expect.any(AbortSignal))
    expect(actionStates()).toEqual({ ...disabled, 暂停: false })

    await check(2).setValue(true)
    await flushPromises()
    expect(preflight).toHaveBeenCalledTimes(1)
    expect(actionStates()).toEqual({ ...disabled, 暂停: false, 恢复: false })

    const pause = right.findAll('button').find(button => button.text() === '暂停')!
    await pause.trigger('click')
    const dialog = wrapper.getComponent(ProductionBatchControlPanel)
    expect(dialog.props()).toMatchObject({ initialKind: 'Pause', lineIds: ['line-one', 'line-two'], record, context })
    const updated: ProductionReleaseRecord = { rowVersion: 2, state: { ...record.state,
      lots: record.state.lots.map(lot => lot.id === 'lot-line-one' ? { ...lot, paused: true } : lot),
      movements: [{ id: 'pause', requestId: 'request', lotId: 'lot-line-one', kind: 'Pause', quantity: 2,
        actor: 'operator', occurredAt: '2026-12-01T04:00:00Z', actorName: '生产人员', note: '批量暂停验收' }],
    } }
    dialog.vm.$emit('updated', updated)
    await flushPromises()

    expect(wrapper.findComponent(ProductionBatchControlPanel).exists()).toBe(false)
    expect(wrapper.get('.production-workbench__detail-heading').text()).toContain('已暂停')
    expect(check(1).element.checked).toBe(false)
    expect(check(2).element.checked).toBe(false)
    expect(actionStates()).toEqual(disabled)
    expect(ElMessage.success).toHaveBeenCalledWith('批量流程操作已完成')
    expect(list).toHaveBeenCalledTimes(2)
    expect(readRecord).toHaveBeenCalledTimes(1)
    expect(preflight).toHaveBeenCalledTimes(1)

    await check(3).setValue(true)
    await flushPromises()
    expect(actionStates()).toEqual({ ...disabled, 取消: false })
    const cancelMenu = right.getComponent(ElDropdown)
    await actionButtons()[2].trigger('click')
    await flushPromises()
    const displayedOptions = () => cancelMenu.findAllComponents(ElDropdownItem).map(item => [item.text(), item.props('disabled')])
    await vi.waitFor(() => expect(displayedOptions()).toEqual([['取消加工', true], ['取消需求', false]]))
    cancelMenu.vm.$emit('command', 'TaskCancelled')
    await flushPromises()
    expect(wrapper.findComponent(ProductionBatchControlPanel).exists()).toBe(false)
    cancelMenu.vm.$emit('command', 'Cancelled')
    await flushPromises()
    const cancelled = wrapper.getComponent(ProductionBatchControlPanel)
    expect(cancelled.props()).toMatchObject({ initialKind: 'Cancelled', lineIds: ['line-three'], record: updated, context })
    cancelled.vm.$emit('close')
    await check(3).setValue(false)
    await flushPromises()

    preflight.mockResolvedValueOnce({ canControl: false, actions: [], hint: '未授权' })
    await check(1).setValue(true)
    await flushPromises()
    expect(actionStates()).toEqual(disabled)
    expect(right.text()).toContain('权限中心 → 自制生产 → 发布跟踪')
    expect(right.text()).toContain('暂停、恢复与取消生产')

    preflight.mockResolvedValueOnce({ ...context, controlCancellationHint: '取消还需「分配非标件自制与外协」权限。' })
    await check(1).setValue(false)
    await check(2).setValue(true)
    await flushPromises()
    expect(actionStates()).toEqual({ ...disabled, 恢复: false })
    expect(right.text()).toContain('取消还需「分配非标件自制与外协」权限。')
  } finally {
    wrapper.unmount()
  }
})
