import { afterEach, describe, expect, it, vi } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { copyNonStandardBomItem, readProductionDrawingPreview, saveBom } from '../src/api'
import BomMaterialCopyDialog from '../src/components/BomMaterialCopyDialog.vue'
import ReleaseReviewBomTable from '../src/components/ReleaseReviewBomTable.vue'
import { bomRevisionLabel } from '../src/drawingRevision'
import { changedRows, frozenBomChanges } from '../src/frozenBomChanges'
import { productionDrawingForRow } from '../src/materialCopy'
import type { BomItem, ProductionDrawingItem, ReleasePackageSummary } from '../src/types'

const source: BomItem = {
  id: 'source', sourceDocumentId: 'model', kind: 'NonStandard', drawingNumber: 'MAT-01', name: '滑块',
  specification: 'S1', material: '45钢', surfaceTreatment: '无', heatTreatment: '调质', revision: 'A',
  complete: true, quantity: 3, sequence: 1, unit: '001',
}
const copy: BomItem = { ...source, id: 'copy', summaryItemIds: ['copy'], summaryFingerprint: 'copy-v1',
  copiedFromBomItemId: 'source', copiedFromReleasePackageId: 'original', source: 'MaterialCopy',
  sequence: 2, drawingNumber: '', quantity: 1, material: '铝', heatTreatment: '无' }
const originalRelease = {
  id: 'original', nonStandardBomSnapshot: [source], state: '已发布', selectedBomItemIds: ['source'],
  scope: 'NonStandardWithDrawing', versionBindings: [{ documentId: 'model', publish: true, revision: 'A' }],
} as ReleasePackageSummary
const response = (data: unknown) => new Response(JSON.stringify(data), { status: 200, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

describe('非标件复制为新物料', () => {
  it('传入独立的请求标识，保存时只更新副本汇总行', async () => {
    const request = vi.fn().mockResolvedValueOnce(response({ ...copy, isComplete: true }))
      .mockResolvedValueOnce(response({ items: [source, copy], draft: null }))
    vi.stubGlobal('fetch', request)
    const input = { sourceBomItemId: 'source', requestId: 'unique', quantity: 1, name: '滑块', specification: 'S1',
      material: '铝', surfaceTreatment: '无', heatTreatment: '无', processConfirmed: true }
    const result = await copyNonStandardBomItem('project', input, 'token')
    expect(request.mock.calls[0]?.[0]).toContain('/api/projects/project/boms/non-standard/copies')
    expect(JSON.parse(request.mock.calls[0]?.[1].body)).toEqual(input)
    expect(result).toMatchObject(copy)
    await saveBom('project', 'NonStandard', [{ ...source, summaryItemIds: ['source'] }, { ...result, quantity: 2, editedFields: ['quantity'] }], 'token')
    expect(JSON.parse(request.mock.calls[1]?.[1].body).summaryRows).toMatchObject([
      { itemIds: ['copy'], fields: ['quantity'], fingerprint: 'copy-v1', values: { copiedFromBomItemId: 'source', quantity: 2 } },
    ])
  })

  it('原件保持不变，副本不能借用原件的发布状态或抵掉原件删除', () => {
    expect(bomRevisionLabel({ ...copy, displayRevision: 'A' }, [originalRelease])).toBe('未发布')
    expect(changedRows([copy], [source], 1, 1).map(row => row.change)).toEqual(['新增', '删除'])
    const other = { ...copy, id: 'other', summaryItemIds: ['other'], heatTreatment: '时效' }
    const release = { ...originalRelease, scope: 'NonStandardSupplement' as const, selectedBomItemIds: ['copy'], wholeSetMultiplier: 4 }
    const changes = frozenBomChanges(release, [source, copy, other], [source], 4)
    expect(changes).toHaveLength(1)
    expect(changes[0]).toMatchObject({ change: '新增', item: { id: 'copy', quantity: 4 } })
    const table = mount(ReleaseReviewBomTable, { props: { label: '冻结明细', rows: [{ item: copy, quantity: 4 }] } })
    expect(table.text()).toContain('材质 铝 · 表面处理 无 · 热处理 无')
    expect(table.text()).toContain('待分配料号')
    table.unmount()
  })

  it('同一图纸同一版本，按物料和发布包分别打开生产 PDF', async () => {
    const pdf = { documentId: 'drawing', versionId: 'same-version', releasePackageId: 'original', bomItems: [source] } as ProductionDrawingItem
    const variant = { ...pdf, releasePackageId: 'new', bomItems: [{ ...copy, drawingNumber: 'MAT-02' }] }
    expect([variant, pdf].filter(item => productionDrawingForRow(item, source))).toEqual([pdf])
    expect([pdf, variant].filter(item => productionDrawingForRow(item, copy))).toEqual([variant])
    expect(productionDrawingForRow({ ...variant, bomItems: [] }, copy)).toBe(false)
    const request = vi.fn().mockResolvedValueOnce(new Response('PDF'))
    vi.stubGlobal('fetch', request)
    await readProductionDrawingPreview(variant, 'token')
    expect(request.mock.calls[0]?.[0]).toContain('releasePackageId=new')
  })

  it('同包同版按生产图交付标识分别匹配原件与两个副本', () => {
    const other = { ...copy, id: 'other', summaryItemIds: ['other'], material: 'SUS304' }
    const items = [source, copy, other]
    const drawings = items.map((row, index) => ({
      releasePackageId: 'combined', documentId: 'drawing', versionId: 'same', deliveryId: 'pdf-' + index,
      materialCopyBomItemId: index ? row.id : null, bomItems: [row],
    } as ProductionDrawingItem))
    items.forEach((row, index) => {
      expect(drawings.filter(item => productionDrawingForRow(item, row))).toEqual([drawings[index]])
    })
  })

  it('拒绝工艺无变化和小数超限，提交锁定，网络失败后重试不重复新增', async () => {
    const request = vi.fn().mockRejectedValueOnce(new Error('cannot connect')).mockResolvedValueOnce(response(copy))
    vi.stubGlobal('fetch', request)
    const wrapper = mount(BomMaterialCopyDialog, { props: { source: { ...source, unit: '米' },
      multiplier: 3, projectId: 'project', token: 'token', pending: false },
      global: { stubs: { ElDialog: { template: '<div><slot /></div>' } } } })
    const submit = wrapper.get('button[type=submit]')
    expect(submit.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('修改原件数量')
    expect(wrapper.text()).not.toContain('分包提交')
    await wrapper.get('[aria-label="单套数量"]').setValue(4)
    await wrapper.get('[aria-label="表面处理"]').setValue('未处理')
    expect(wrapper.text()).toContain('修改原件数量')
    await wrapper.setProps({ materials: [{ ...copy, material: 'SUS304', heatTreatment: source.heatTreatment }] })
    await wrapper.get('[aria-label="材质"]').setValue(' sus304 ')
    expect(wrapper.text()).toContain('修改该复制件数量')
    expect(submit.attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="材质"]').setValue('铝')
    await wrapper.get('[aria-label="单套数量"]').setValue('1.00001')
    expect(submit.attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="单套数量"]').setValue('1.25')
    expect(wrapper.text()).toContain('总量 3.75')
    expect(wrapper.text()).toContain('材质已变更')
    expect(submit.attributes('disabled')).toBeDefined()
    await wrapper.get('form').trigger('submit')
    expect(request).not.toHaveBeenCalled()
    const confirm = wrapper.get('input[type=checkbox]')
    await confirm.setValue(true)
    expect(submit.attributes('disabled')).toBeUndefined()
    await wrapper.get('[aria-label="热处理"]').setValue('无')
    expect((confirm.element as HTMLInputElement).checked).toBe(false)
    expect(submit.attributes('disabled')).toBeDefined()
    await confirm.setValue(true)
    expect(submit.attributes('disabled')).toBeUndefined()
    await Promise.all([wrapper.get('form').trigger('submit'), wrapper.get('form').trigger('submit')])
    await flushPromises()
    expect(request).toHaveBeenCalledTimes(1)
    expect(JSON.parse(request.mock.calls[0]?.[1].body).processConfirmed).toBe(true)
    expect(wrapper.text()).not.toContain('cannot connect')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(request.mock.calls[1]?.[1].body).toEqual(request.mock.calls[0]?.[1].body)
    expect(wrapper.emitted('created')).toHaveLength(1)
    wrapper.unmount()
  })

  it('只改工艺或将材质改回原值时，无需再次确认材质变更', async () => {
    const wrapper = mount(BomMaterialCopyDialog, { props: { source, multiplier: 1, projectId: 'project', token: 'token', pending: false },
      global: { stubs: { ElDialog: { template: '<div><slot /></div>' } } } })
    await wrapper.get('[aria-label="热处理"]').setValue('无')
    expect(wrapper.find('input[type=checkbox]').exists()).toBe(false)
    expect(wrapper.get('button[type=submit]').attributes('disabled')).toBeUndefined()
    const material = wrapper.get('[aria-label="材质"]')
    await material.setValue('SUS304')
    await wrapper.get('input[type=checkbox]').setValue(true)
    await material.setValue(source.material!)
    expect(wrapper.find('input[type=checkbox]').exists()).toBe(false)
    expect(wrapper.get('button[type=submit]').attributes('disabled')).toBeUndefined()
    await material.setValue('SUS304')
    expect((wrapper.get('input[type=checkbox]').element as HTMLInputElement).checked).toBe(false)
    wrapper.unmount()
  })
})
