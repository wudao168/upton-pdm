import { flushPromises, mount } from '@vue/test-utils'
import { ElMessageBox } from 'element-plus'
import { afterEach, describe, expect, it, vi } from 'vitest'
import BomManager from '../src/components/BomManager.vue'
import type { BomGenerationResult, BomItem, ProjectSummary } from '../src/types'
import * as api from '../src/api'

afterEach(() => vi.restoreAllMocks())

it('独立发布页按可见性读取变更统计，离开后停止，再进入重新读取', async () => {
  const project = { id: 'P1', canReadContent: true, effectiveProjectPermissions: ['project.tab.release.view', 'release.view'] } as ProjectSummary
  const read = vi.spyOn(api, 'readReleaseChangeOverview').mockResolvedValue([{ category: 'All', count: 3, reasons: [] }])
  const wrapper = mount(BomManager, { props: {
    project, projectId: project.id, token: 'session', standard: [], nonStandard: [], electrical: [],
    declarations: [], pending: false, requestedBomKind: 'Release', active: false, releasePageActive: false,
  } })
  try {
    await flushPromises()
    expect(read).not.toHaveBeenCalled()
    await wrapper.setProps({ releasePageActive: true })
    await flushPromises()
    expect(read).toHaveBeenCalledOnce()
    expect(wrapper.get('[aria-label="增补／变更总次数"] strong').text()).toBe('3次')
    await wrapper.setProps({ releasePageActive: false })
    expect(read.mock.calls[0]![2].aborted).toBe(true)
    await wrapper.setProps({ releasePageActive: true })
    await flushPromises()
    expect(read).toHaveBeenCalledTimes(2)
    await wrapper.setProps({ project: { ...project, effectiveProjectPermissions: [] } })
    expect(wrapper.find('[aria-label="增补／变更总次数"]').exists()).toBe(false)
  } finally { wrapper.unmount() }
})

const row: BomItem = {
  id: 'bom-1', kind: 'Standard', sequence: 1, drawingNumber: 'STD-001', name: '公共件', quantity: 2,
  unit: '001', revision: 'W1', complete: true, releaseReviewTokens: { 'bom-1': 'work-1' },
  source: 'Auto', sourceDocumentId: 'part-1',
}

async function selection(overrides: Partial<BomItem> = {}) {
  const wrapper = mount(BomManager, { props: {
    standard: [{ ...row, ...overrides }], nonStandard: [], electrical: [], declarations: [],
    pending: false, editable: true, requestedBomKind: 'Standard',
  } })
  await flushPromises()
  await wrapper.get('input[aria-label="选择物料"]').setValue(true)
  const action = (label: string) => wrapper.findAll('.pdm-bom-selection-actions button').find(b => b.text() === label)!
  return { wrapper, action }
}

describe('工作 BOM 确认期间的选择和授权', () => {
  it.each(['权限撤销', '选中项变化', '项目切换'])('彻底删除人工项遇到%s时保留回收站记录', async change => {
    let answer!: () => void
    const gate = new Promise<never>(resolve => { answer = () => resolve('confirm' as never) })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockReturnValue(gate)
    const wrapper = mount(BomManager, { props: {
      standard: [{ ...row, source: 'Manual', sourceDocumentId: undefined, manuallyExcluded: true }],
      nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
    } })
    try {
      await wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '回收站 1')!.trigger('click')
      const all = wrapper.get('input[aria-label="选择回收站全部物料"]')
      await all.setValue(true)
      await wrapper.findAll('.pdm-bom-recycle-dialog footer button').find(b => b.text().includes('彻底删除人工项'))!.trigger('click')
      await flushPromises()
      expect(confirm).toHaveBeenCalledOnce()
      if (change === '权限撤销') await wrapper.setProps({ editable: false })
      else if (change === '选中项变化') await all.setValue(false)
      else await wrapper.setProps({ projectId: 'other-project' })
      answer()
      await flushPromises()
      expect(wrapper.emitted('batchPermanentlyDeleteManual')).toBeUndefined()
    } finally { wrapper.unmount() }
  })

  it('待审批料号申请在确认撤回时撤销授权或切换会话，不得发出请求', async () => {
    const item = { ...row, drawingNumber: '', specification: 'D-M9BL', brand: '亿格' }
    const application = {
      id: 'apply-1', projectId: 'project', bomItemId: item.id, requestedBy: 'engineer', status: 'Pending', rowVersion: 3,
      applicationType: 'StandardBomItem', requestedAt: '2026-12-01T08:00:00Z', workflowState: 'PendingApproval',
    } as const
    vi.spyOn(api, 'resolveBomMaterialCodes').mockResolvedValue([{
      bomItemId: item.id!, status: 'ApplicationPending', candidates: [], application, issues: [],
    }])
    const withdraw = vi.spyOn(api, 'withdrawMaterialCodeApplication').mockRejectedValue(new Error('不应提交'))
    let answer!: () => void
    const pending = new Promise<never>(resolve => { answer = () => resolve('confirm' as never) })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockReturnValue(pending)
    const wrapper = mount(BomManager, { props: {
      standard: [item], nonStandard: [], electrical: [], declarations: [], pending: false, editable: true,
      token: 'session', projectId: 'project', username: 'engineer', requestedBomKind: 'Standard',
    } })
    try {
      await flushPromises()
      await wrapper.get('.pdm-bom-code-request-action').trigger('click')
      expect(confirm).toHaveBeenCalledOnce()
      await wrapper.setProps({ editable: false, token: 'another-session' })
      answer()
      await flushPromises()
      expect(withdraw).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it.each([
    ['暂不发布', 'releaseConfirmation', {}],
    ['恢复发布', 'releaseConfirmation', { releaseConfirmation: { token: 'work-1', actor: 'admin', confirmedAt: '2026-12-01', reason: '核实' } }],
    ['恢复旧的不发布设置', 'releaseExclusion', { releaseExcluded: true }],
    ['恢复至源', 'restoreSource', {}],
    ['删除', 'batchDelete', {}],
  ] as const)('%s 等待确认期间失去编辑权限不得提交', async (label, event, overrides) => {
    let answer!: () => void
    const gate = new Promise<never>(resolve => { answer = () => resolve({ value: '说明' } as never) })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockReturnValue(gate)
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockReturnValue(gate)
    const { wrapper, action } = await selection(overrides)
    try {
      await action(label).trigger('click')
      expect(confirm.mock.calls.length + prompt.mock.calls.length).toBe(1)
      await wrapper.setProps({ editable: false })
      answer()
      await flushPromises()
      expect(wrapper.emitted(event)).toBeUndefined()
    } finally { wrapper.unmount() }
  })

  it('数量或版本已刷新时不得把旧确认用于新令牌', async () => {
    let answer!: () => void
    const pending = new Promise<never>(resolve => { answer = () => resolve({ value: '已确认' } as never) })
    const prompt = vi.spyOn(ElMessageBox, 'prompt').mockReturnValue(pending)
    const { wrapper, action } = await selection()
    try {
      await action('暂不发布').trigger('click')
      expect(prompt).toHaveBeenCalledOnce()
      await wrapper.setProps({ standard: [{ ...row, quantity: 5, releaseReviewTokens: { 'bom-1': 'work-2' } }] })
      answer()
      await flushPromises()
      expect(wrapper.emitted('releaseConfirmation')).toBeUndefined()
    } finally { wrapper.unmount() }
  })

  it('正常恢复旧设置及恢复源数据只作用于原物料', async () => {
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    const { wrapper, action } = await selection({ releaseExcluded: true })
    try {
      await action('恢复旧的不发布设置').trigger('click')
      await flushPromises()
      expect(wrapper.emitted('releaseExclusion')).toEqual([[['bom-1'], false, '']])
      await wrapper.get('input[aria-label="选择物料"]').setValue(true)
      await action('恢复至源').trigger('click')
      await flushPromises()
      expect(wrapper.emitted('restoreSource')).toEqual([[['bom-1']]])
    } finally { wrapper.unmount() }
  })
})

describe('对比源数据中的数量裁决', () => {
  it.each([['跟随来源', 'quantity-follow'], ['待确认', 'quantity-pending']])('%s 遇到读取失败可重试，不因筛选而写入', async (label, action) => {
    const preview: BomGenerationResult = {
      standardItems: [], nonStandardItems: [], electricalItems: [], unclassifiedItems: [], virtualItems: [], componentDrawingItems: [],
      virtualCount: 0, unclassifiedCount: 0, pendingRemovalCount: 0, manualUnmatchedCount: 0, applied: false,
      quantityDifferences: [{ itemId: 'main', materialCode: 'A001', name: '导轨', sourceQuantity: 4, previousQuantity: 3,
        manualQuantity: 6, effectiveQuantity: 6, releasedQuantity: 5, expectedToken: 'before', canFollow: true }],
    }
    const read = vi.fn().mockRejectedValueOnce(new Error('读取失败')).mockResolvedValue(preview)
    const save = vi.spyOn(api, 'resolveBomSourceQuantity').mockResolvedValue([])
    vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValue('confirm' as never)
    const wrapper = mount(BomManager, { props: {
      projectId: 'P1', token: 'session', sourceData: [], standard: [], nonStandard: [], electrical: [], declarations: [],
      pending: false, editable: true, previewReconciliation: read,
    } })
    try {
      await wrapper.get('button[aria-label="对比源数据"]').trigger('click')
      await flushPromises()
      await wrapper.get('.pdm-reconciliation-error button').trigger('click')
      await flushPromises()
      expect(read).toHaveBeenCalledTimes(2)
      const filters = wrapper.findAll('.pdm-reconciliation-summary button')
      expect(filters).toHaveLength(7)
      for (const filter of [...filters.slice(1), filters[0]!]) {
        await filter.trigger('click')
        expect(filter.classes()).toContain('is-active')
      }
      const command = () => wrapper.get('table[aria-label="来源数量变化"]').findAll('button').find(b => b.text() === label)!
      await command().trigger('click')
      await flushPromises()
      expect(save).not.toHaveBeenCalled()
      await command().trigger('click')
      await flushPromises()
      expect(save).toHaveBeenCalledTimes(1)
      expect(save).toHaveBeenCalledWith('P1', 'main', action, 'before', '', 'session')
      expect(read).toHaveBeenCalledTimes(3)
    } finally { wrapper.unmount() }
  })
})

it('来源视图保持只读，切回工作 BOM 才提供加入备件操作', async () => {
  const wrapper = mount(BomManager, { props: {
    standard: [row], nonStandard: [], electrical: [], declarations: [], sourceData: [row],
    pending: false, editable: true, canAddSpareParts: true, requestedBomKind: 'Source',
    sourceDataError: '读取超时', projectId: 'p', token: 'qa',
  } })
  try {
    await flushPromises()
    const spare = '[title="已保存的零件无需发布即可加入备件"]'
    expect(wrapper.find(spare).exists()).toBe(false)
    expect(wrapper.find('[aria-label="恢复至源"]').exists()).toBe(false)
    await wrapper.get('.pdm-reconciliation-error button').trigger('click')
    expect(wrapper.emitted('kindChange')).toContainEqual(['Source'])
    await wrapper.setProps({ requestedBomKind: 'Standard' })
    await flushPromises()
    expect(wrapper.findAll(spare)).toHaveLength(1)
    expect(wrapper.get(spare).attributes('disabled')).toBeDefined()
    await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    expect(wrapper.get(spare).attributes('disabled')).toBeUndefined()
  } finally { wrapper.unmount() }
})

describe('批量编辑的输入与异步确认', () => {
  async function open() {
    const wrapper = mount(BomManager, { props: {
      standard: [1, 2, 3].map(n => ({ ...row, id: 'row-' + n, source: 'Manual' as const, sourceDocumentId: undefined,
        drawingNumber: 'P' + n, sequence: n, releaseReviewTokens: undefined })),
      nonStandard: [], electrical: [], declarations: [], token: 'qa', projectId: 'p',
      pending: false, active: true, editable: true, requestedBomKind: 'Standard',
    } })
    await flushPromises()
    const boxes = wrapper.findAll('input[aria-label="选择物料"]')
    for (const checkbox of boxes.slice(0, 2)) await checkbox.setValue(true)
    const action = (label: string) => wrapper.findAll('button').find(b => b.text() === label)!
    await action('批量编辑').trigger('click')
    await flushPromises()
    async function field(label: string, value: string) {
      const check = wrapper.get('.pdm-bom-batch-field input[aria-label="修改' + label + '"]')
      const input = wrapper.findAll('.pdm-bom-batch-field').find(w => w.element.contains(check.element))!
        .get('input:not([type="checkbox"]),select')
      expect(input.attributes('disabled')).toBeDefined()
      await check.setValue(true)
      expect(input.attributes('disabled')).toBeUndefined()
      await input.setValue(value)
    }
    return { wrapper, action, field, boxes }
  }

  it('分类与数量互斥，批改只提交勾选行和启用字段', async () => {
    const { wrapper, action, field } = await open()
    try {
      await field('物料分类', 'Virtual')
      await field('数量', '3')
      await action('确认批量修改').trigger('click')
      expect(wrapper.text()).toContain('请先完成分类变更')
      expect(wrapper.emitted('batchUpdate')).toBeUndefined()
      await wrapper.get('[aria-label="修改数量"]').setValue(false)
      for (const [label, value] of Object.entries({
        物料名称: '新料', 备注信息: ' 复核 ', 材质: '铝', 表面处理: '阳极氧化', 重量: '1.5', 影响: 'Assembly', 版本: 'A',
      })) await field(label, value)
      await action('确认批量修改').trigger('click')
      const [payload] = wrapper.emitted('batchUpdate')![0] as [Record<string, unknown>]
      expect(payload).toMatchObject({ itemIds: ['row-1', 'row-2'], targetKind: 'Virtual', name: '新料',
        remark: '复核', material: '铝', surfaceTreatment: '阳极氧化', impactStage: 'Assembly', revision: 'A' })
      expect(payload).not.toHaveProperty('quantity')
      expect(payload.fields).toEqual(expect.arrayContaining(['kind', 'name', 'remark', 'material', 'surfaceTreatment', 'weight', 'impactStage', 'revision']))
    } finally { wrapper.unmount() }
  })

  it.each(['取消', '切换项目', '撤销权限', '修改输入', '正常提交'])('料品匹配返回前%s，核对提交目标', async change => {
    let finish!: () => void
    const match = vi.spyOn(api, 'matchApprovedMaterials').mockReturnValue(new Promise(resolve => { finish = () => resolve([]) }))
    const { wrapper, action, field } = await open()
    try {
      await field('物料分类', 'Virtual')
      await field('物料编码', 'P-NEW')
      await action('确认批量修改').trigger('click')
      expect(match).toHaveBeenCalledOnce()
      if (change === '取消') await wrapper.get('button[aria-label="关闭批量编辑"]').trigger('click')
      if (change === '切换项目') await wrapper.setProps({ projectId: 'other' })
      if (change === '撤销权限') await wrapper.setProps({ editable: false })
      if (change === '修改输入') await field('备注信息', '保留新输入')
      finish()
      await flushPromises()
      if (change === '正常提交') {
        expect(wrapper.emitted('batchUpdate')).toEqual([[expect.objectContaining({ itemIds: ['row-1', 'row-2'], drawingNumber: 'P-NEW' })]])
      } else expect(wrapper.emitted('batchUpdate')).toBeUndefined()
    } finally { wrapper.unmount() }
  })
})
