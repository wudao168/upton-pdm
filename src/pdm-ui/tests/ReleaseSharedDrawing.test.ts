import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import ReleaseCenter from '../src/components/ReleaseCenter.vue'
import type { BomItem, DrawingReviewCandidate, ReleasePackageSummary } from '../src/types'

const original: BomItem = {
  id: 'part', sourceDocumentId: 'part-model', sourceConfiguration: '默认', kind: 'NonStandard', name: '支架',
  sequence: 1, drawingNumber: 'M-01', revision: 'W3', unit: '001', quantity: 2, material: '钢',
  surfaceTreatment: '发黑', heatTreatment: '调质', complete: true,
}
const copy: BomItem = {
  ...original, id: 'copy', source: 'MaterialCopy', copiedFromBomItemId: 'part', copiedFromReleasePackageId: 'original',
  sequence: 2, drawingNumber: 'M-02', material: '铝', surfaceTreatment: '阳极氧化', heatTreatment: '无',
}
const newCopy: BomItem = { ...copy, id: 'new', drawingNumber: '', material: '铝合金' }
const candidate: DrawingReviewCandidate = {
  candidateId: 'candidate', drawingNumber: '图号-01', configuration: '默认', drawingDocumentId: 'sheet',
  bomItemId: original.id, modelDocumentId: original.sourceDocumentId, bomKinds: ['NonStandard'], state: 'Ready',
  name: original.name, modelRevision: 'W3', drawingRevision: 'A-W3', hasUnreleasedDrawingChanges: true, selectable: true,
}
function delivery(id: string, items: BomItem[], version = 'A'): ReleasePackageSummary {
  return {
    scope: id === 'original' ? 'NonStandardWithDrawing' : 'NonStandardSupplement', state: '已发布',
    id, number: id, nonStandardBomSnapshot: items, selectedBomItemIds: items.map(item => item.id!),
    versionBindings: [{ documentId: 'sheet', versionId: version, revision: version, targetRevision: version, sha256: 'hash', publish: true }],
    standardBomSnapshot: [], electricalBomSnapshot: [], workflowVersion: 1, steps: [], createsManufacturingBaseline: true, locksDocuments: true,
  }
}
const reason = '设计问题 / 设计变更'
function setup(overrides: Partial<InstanceType<typeof ReleaseCenter>['$props']> = {}) {
  return mount(ReleaseCenter, { props: {
    username: 'reviewer', pending: false, progress: 0, error: '', canManage: true, canDecide: false,
    preferredScope: 'NonStandardSupplement', allowedScopes: ['NonStandardSupplement'], changeReasonTypes: [reason],
    releasePackage: null, releaseItems: [original, copy, newCopy], previousVersionItems: [original, copy],
    initialBomItemIds: ['part'], drawingReviewCandidates: [candidate],
    releasePackages: [delivery('copy-A', [copy]), delivery('original', [original])], ...overrides,
  } })
}

describe('非标件增补共用图纸升版', () => {
  it('从原件或副本勾选，自动纳入有效副本和首次发布件，取消一项时阻止提交', async () => {
    const wrapper = setup()
    try {
      const notice = wrapper.get('[aria-label="共用图纸升版"]')
      for (const label of ['M-01', 'M-02', '待分配料号', '原版 A → 新版 B', '材质 铝', '表面处理 阳极氧化', '热处理 调质'])
        expect(notice.text()).toContain(label)
      const submit = () => wrapper.get('form').trigger('submit')
      const check = (code: string) => wrapper.get<HTMLInputElement>(`input[aria-label="本次纳入 ${code}"]`)
      expect(check('M-02').element.checked).toBe(true)
      await wrapper.get(`input[aria-label="变更原因 ${reason}"]`).setValue(true)
      await check('M-02').setValue(false)
      expect(notice.text()).toContain('独立新图号')
      await submit()
      expect(wrapper.emitted('create')).toBeUndefined()
      await wrapper.get('input[aria-label="全选可发布变更"]').setValue(false)
      await check('M-02').setValue(true)
      expect(check('M-01').element.checked).toBe(true)
      expect(wrapper.text()).not.toContain('分包提交')
      await submit()
      expect((wrapper.emitted('create')?.[0]?.[0] as { selectedBomItemIds: string[] }).selectedBomItemIds.sort()).toEqual(['copy', 'new', 'part'])
    } finally { wrapper.unmount() }
  })

  it('历史副本落后时只联动原件与落后副本，累计快照不推高旧副本版次', async () => {
    const current = { ...copy, id: 'current', drawingNumber: 'M-03' }
    const later = { ...delivery('later', [original, current], 'B'), nonStandardBomSnapshot: [original, current, copy], publishedAt: '2026-12-22' }
    const wrapper = setup({ releaseItems: [original, copy, current], previousVersionItems: [original, copy, current],
      drawingReviewCandidates: [{ ...candidate, drawingRevision: 'B', hasUnreleasedDrawingChanges: false }],
      releasePackages: [later, delivery('copy-A', [copy]), delivery('original', [original])], initialBomItemIds: ['copy'] })
    try {
      const notice = wrapper.get('[aria-label="共用图纸升版"]').text()
      expect(notice).toContain('原版 A → 新版 B')
      expect(notice).not.toContain('M-03')
      await wrapper.get(`input[aria-label="变更原因 ${reason}"]`).setValue(true)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['part', 'copy'] })
    } finally { wrapper.unmount() }
  })

  it('B 版已共同交付，单独增加复制件数量时不连带原件或要求再次升版', async () => {
    const later = { ...delivery('linked-B', [original, copy], 'B'), publishedAt: '2026-12-22' }
    const wrapper = setup({ releaseItems: [original, { ...copy, quantity: 5 }], initialBomItemIds: ['copy'],
      drawingReviewCandidates: [{ ...candidate, drawingRevision: 'B', hasUnreleasedDrawingChanges: false }],
      releasePackages: [delivery('original', [original]), delivery('copy-A', [copy]), later] })
    try {
      expect(wrapper.find('[aria-label="共用图纸升版"]').exists()).toBe(false)
      expect(wrapper.find('input[aria-label="本次纳入 M-01"]').exists()).toBe(false)
      expect(wrapper.get<HTMLInputElement>('input[aria-label="本次纳入 M-02"]').element.checked).toBe(true)
      await wrapper.get(`input[aria-label="变更原因 ${reason}"]`).setValue(true)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['copy'] })
    } finally { wrapper.unmount() }
  })

  it('候选图迟于物料加载时仍能关联勾选，不纳入已排除的副本', async () => {
    const wrapper = setup({ releaseItems: [original, copy, { ...newCopy, manuallyExcluded: true }],
      drawingReviewCandidates: [] })
    try {
      await wrapper.setProps({ drawingReviewCandidates: [candidate] })
      expect(wrapper.get('[aria-label="共用图纸升版"]').text()).not.toContain('待分配料号')
      await wrapper.get(`input[aria-label="变更原因 ${reason}"]`).setValue(true)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('create')?.[0]?.[0]).toMatchObject({ selectedBomItemIds: ['part', 'copy'] })
    } finally { wrapper.unmount() }
  })

  it('跨页勾选全部需升版物料，保留每个汇总行的实例，其他模型不随同纳入', async () => {
    const source = { ...original, summaryItemIds: ['part', 'part-2'] }
    const copies = Array.from({ length: 51 }, (_, i) => ({
      ...copy, id: 'copy-' + i, drawingNumber: 'C-' + i, material: '材料-' + i, sequence: i + 2,
    }))
    const another = { ...original, id: 'spare', sourceDocumentId: 'spare-model', drawingNumber: 'SP-01' }
    const wrapper = setup({ releaseItems: [source, ...copies, another], previousVersionItems: [source, ...copies],
      initialBomItemIds: ['part-2'], drawingReviewCandidates: [candidate, { ...candidate, bomItemId: another.id,
        modelDocumentId: another.sourceDocumentId, drawingDocumentId: 'another-sheet' }] })
    try {
      expect(wrapper.get('[aria-label="共用图纸升版"]').findAll('li')).toHaveLength(52)
      await wrapper.get(`input[aria-label="变更原因 ${reason}"]`).setValue(true)
      await wrapper.get('form').trigger('submit')
      const ids = (wrapper.emitted('create')?.[0]?.[0] as { selectedBomItemIds: string[] }).selectedBomItemIds
      expect(ids.sort()).toEqual(['part', 'part-2', ...copies.map(item => item.id)].sort())
    } finally { wrapper.unmount() }
  })

  it('已有部分勾选的草稿不允许提交，编辑时自动纳入变更组且保留倍率和逐行需求', async () => {
    const draft = { ...delivery('draft', [original]), state: '草稿', changeReason: reason,
      drawingRequiredOn: '2026-12-28', wholeSetMultiplier: 2,
      bomItemDeliveryOverrides: { part: { priority: 'Urgent' as const, requiredOn: '2026-12-27' } } }
    const wrapper = setup({ releasePackage: draft, initialBomItemIds: undefined, bomMultiplier: 2, previousVersionMultiplier: 2 })
    try {
      const button = (label: string) => wrapper.findAll('button').find(node => node.text() === label)!
      expect(button('提交审批').attributes('disabled')).toBeDefined()
      expect(wrapper.text()).toContain('未选全')
      await button('编辑草稿').trigger('click')
      expect(wrapper.get<HTMLInputElement>('input[aria-label="本次纳入 M-02"]').element.checked).toBe(true)
      await wrapper.get('form').trigger('submit')
      expect(wrapper.emitted('updateDraft')?.[0]?.[1]).toMatchObject({ wholeSetMultiplier: 2, bomItemDeliveryOverrides: draft.bomItemDeliveryOverrides })
    } finally { wrapper.unmount() }
  })
})
