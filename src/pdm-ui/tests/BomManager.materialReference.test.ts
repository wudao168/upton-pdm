import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import BomManager from '../src/components/BomManager.vue'
import type { BomItem, BomVersion, PdmMaterial } from '../src/types'

vi.mock('../src/api', async importOriginal => ({
  ...await importOriginal<typeof import('../src/api')>(),
  listMaterialPage: vi.fn(),
  linkBomMaterial: vi.fn(),
  linkBomMaterials: vi.fn(),
  requestJson: vi.fn().mockResolvedValue([]),
  listDrawingReviewCandidates: vi.fn().mockResolvedValue([]),
  resolveBomMaterialCodes: vi.fn().mockResolvedValue([]),
}))

const cases = [
  ['Standard', '01020000001'],
  ['NonStandard', '02040000001'],
  ['Electrical', '01010000001'],
] as const

afterEach(() => {
  vi.restoreAllMocks()
  vi.clearAllMocks()
})

describe.each(cases)('%s 主档引用与发布记录', (kind, code) => {
  const original: BomItem = {
    id: 'original', kind, sequence: 1, drawingNumber: code, name: '已发布件', quantity: 5,
    source: 'Auto', sourceDocumentId: 'doc', summaryItemIds: ['original', 'another'], summaryFingerprint: 'original-group',
    unit: '001', revision: 'W1', complete: true, material: '钢', isPublishedInBom: true,
    displayRevision: '未发布', bomPublishedVersion: 'V01',
  }

  async function open(items: BomItem[], replace = false, versions: BomVersion[] = [], materialChanges: Partial<PdmMaterial> = {}) {
    const material = { id: 'master', materialCode: replace ? 'NEW-CODE' : code, kind, name: '主档件',
      unitCode: '001', material: '钢', approvalStatus: 'Approved', syncStatus: 'Succeeded', ...materialChanges } as PdmMaterial
    vi.mocked(api.listMaterialPage).mockResolvedValue({ items: [material], page: 1, pageSize: 20, total: 1 })
    const wrapper = mount(BomManager, {
      props: { standard: kind === 'Standard' ? items : [], nonStandard: kind === 'NonStandard' ? items : [],
        electrical: kind === 'Electrical' ? items : [], declarations: [], pending: false, editable: true,
        token: 'test', projectId: 'project', requestedBomKind: kind, versions },
      global: { plugins: [ElementPlus], stubs: { Teleport: true } },
    })
    await flushPromises()
    if (replace) await wrapper.get('input[aria-label="选择物料"]').setValue(true)
    await wrapper.findAll('.pdm-bom-selection-actions button').find(b => b.text() === (replace ? '替换物料' : '新增物料'))!.trigger('click')
    await flushPromises()
    return wrapper
  }

  it.each(['未发布', 'A'])('图档版次为 %s 时新增同号主档件保留已发布实例并单独关联增量', async displayRevision => {
    const row = { ...original, displayRevision }
    const wrapper = await open([row])
    try {
      await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
      await flushPromises()
      const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
      expect(saved).toHaveLength(2)
      expect(saved[0]).toMatchObject({ id: 'original', quantity: 5, summaryItemIds: ['original', 'another'], editedFields: [] })
      expect(saved[1]).toMatchObject({ drawingNumber: code, quantity: 1, source: 'Manual' })
      expect(saved[1].id).toBeUndefined()
      expect(saved[1].sourceDocumentId).toBeUndefined()
      if (kind !== 'Electrical') expect(saved[1].isSummaryQuantity).toBe(true)
      const rows = Object.assign([row, { ...saved[1], id: 'increment', summaryItemIds: ['increment'] }],
        { editBase: 'next', createdIds: ['increment'] })
      const prop = kind === 'Standard' ? 'standard' : kind === 'NonStandard' ? 'nonStandard' : 'electrical'
      await wrapper.setProps({ pending: true, [prop]: rows })
      await flushPromises()
      expect(api.linkBomMaterial).toHaveBeenCalledExactlyOnceWith('project', 'increment', 'master', 'test')
      expect(api.linkBomMaterials).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('普通已发布人工物料同号新增仍是独立的人工行', async () => {
    const wrapper = await open([{ ...original, sourceDocumentId: undefined, source: 'Manual', displayRevision: 'A' }])
    try {
      await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
      await flushPromises()
      const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
      expect(saved).toHaveLength(2)
      expect(saved[0]).toMatchObject({ id: 'original', quantity: 5, editedFields: [] })
      expect(saved[1]).toMatchObject({ drawingNumber: code, quantity: 1, source: 'Manual' })
      expect(saved[1].isSummaryQuantity).not.toBe(true)
    } finally { wrapper.unmount() }
  })

  it('同时有同号未发布人工行时只累加该行，保留已发布组全部实例', async () => {
    const added: BomItem = { ...original, id: 'increment', sourceDocumentId: undefined, sequence: 2, source: 'Manual',
      summaryItemIds: ['increment'], summaryFingerprint: 'increment-group', isPublishedInBom: false,
      bomPublishedVersion: undefined, quantity: 2 }
    const wrapper = await open([original, added])
    try {
      await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
      await flushPromises()
      const saved = wrapper.emitted('save')?.[0]?.[1] as BomItem[]
      expect(saved).toHaveLength(2)
      expect(saved[0]).toMatchObject({ id: 'original', quantity: 5, summaryItemIds: ['original', 'another'], editedFields: [] })
      expect(saved[1]).toMatchObject({ id: 'increment', quantity: 3, editedFields: ['quantity'] })
    } finally { wrapper.unmount() }
  })

  it('替换已发布组须提示历史快照与重新发布，取消后不保存，确认后仅更新原组', async () => {
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    const wrapper = await open([original], true)
    try {
      const pick = wrapper.get('.pdm-material-reference-dialog tbody button')
      await pick.trigger('click')
      await flushPromises()
      expect(confirm).toHaveBeenCalledWith(expect.stringMatching(/已发布.*2 个来源实例.*重新发布/),
        '确认替换已发布物料', expect.objectContaining({ confirmButtonText: '确认替换' }))
      expect(wrapper.emitted('save')).toBeUndefined()
      expect(wrapper.emitted('dirtyChange')?.flat()).not.toContain(true)
      await pick.trigger('click')
      await flushPromises()
      expect(wrapper.emitted('save')).toHaveLength(1)
      expect(wrapper.emitted('save')?.[0]?.[1]).toMatchObject([
        { id: 'original', drawingNumber: 'NEW-CODE', quantity: 5, summaryItemIds: ['original', 'another'] },
      ])
      expect(original.drawingNumber).toBe(code)
    } finally { wrapper.unmount() }
  })

  it('换回原料号时保留同一重量的历史文本，不把小数格式当成属性变更', async () => {
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    const before = { ...original, weight: '2.10' }
    const swapped = { ...original, drawingNumber: 'NEW-CODE', name: '换入料品', weight: '58.3', isPublishedInBom: false }
    const timestamp = '2026-12-30T00:00:00Z'
    const version: BomVersion = {
      id: 'released', projectId: 'project', kind, versionNumber: 1, label: 'V01', state: 'Released',
      items: [before], createdBy: 'admin', updatedBy: 'admin', createdAt: timestamp, updatedAt: timestamp,
    }
    const wrapper = await open([swapped], true, [version], { materialCode: code, name: before.name, weight: 2.1 })
    try {
      await wrapper.get('.pdm-material-reference-dialog tbody button').trigger('click')
      await flushPromises()
      expect(wrapper.emitted('save')?.[0]?.[1]).toMatchObject([{ id: before.id, drawingNumber: code, weight: '2.10' }])
      expect(before.weight).toBe('2.10')
    } finally { wrapper.unmount() }
  })
})
