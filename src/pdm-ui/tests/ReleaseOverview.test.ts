import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { ElMessageBox } from 'element-plus'
import { projectCenterAccessKey, projectCenterSchema } from '../src/projectCenterAccess'
import ReleaseOverview from '../src/components/ReleaseOverview.vue'
import { releaseFailureMessage } from '../src/releaseFailureMessage'
import type { BomItem, ManufacturingBomBaseline, ReleasePackageSummary, ReleasePreviewItemResult } from '../src/types'

const api = vi.hoisted(() => ({
  listReleasePreviewItems: vi.fn(),
  requestJson: vi.fn(),
}))
vi.mock('../src/api', () => api)

function previewItem(overrides: Partial<ReleasePreviewItemResult> = {}): ReleasePreviewItemResult {
  return {
    releasePackageId: 'release-published', releasePackageNumber: 'RP-N-002', documentId: 'doc-1',
    drawingNumber: '7080113.00-01', fileName: '7080113.00-01.SLDPRT', kind: 'Part', format: 'Step',
    succeeded: true, fileLength: 301975, error: null, ...overrides,
  }
}

function publishedRelease(overrides: Partial<ReleasePackageSummary> = {}): ReleasePackageSummary {
  return {
    id: 'release-published', number: 'RP-N-002', state: '已发布', scope: 'NonStandardWithDrawing', workflowVersion: 1,
    steps: [], selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: true,
    standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], previewState: 'Succeeded', ...overrides,
  }
}

describe('ReleaseOverview', () => {
  beforeEach(() => { vi.clearAllMocks() })

  it('待处理标题右侧显示对应发布包的进度，草稿无进度，切换账号后更新本人状态', async () => {
    const review = publishedRelease({ state: '审批中', id: 'review', createdAt: '2026-12-26', steps: [
      { id: 'check', stage: '主设审核', assignee: 'a', decisionBy: 'a', status: 'approved', detail: '' },
      { id: 'sign', stage: '机械主管批准', assignee: 'b', status: 'current', detail: '' },
    ] })
    const draft = publishedRelease({ state: '草稿', id: 'draft', number: 'RP-DRAFT', createdAt: '2026-12-25' })
    const wrapper = mount(ReleaseOverview, { props: { username: 'a', releasePackages: [draft, review], versions: [], baselines: [] } })
    const rows = wrapper.findAll('.pdm-release-pending-item')
    const title = rows[0]!.get('.pdm-release-pending-heading')
    expect(title.text()).toContain('待处理')
    expect(title.get('.release-flow.is-inline').text()).toContain('已完成 1/2')
    expect(title.text()).toContain('机械主管批准')
    expect(title.text()).toContain('本人已通过')
    expect(rows[1]!.find('.release-flow').exists()).toBe(false)
    await wrapper.setProps({ username: 'b' })
    expect(title.text()).not.toContain('本人已通过')
    await rows[0]!.get('button').trigger('click')
    expect(wrapper.emitted('open')).toEqual([['review']])
    wrapper.unmount()
  })

  it('sets a design revision without a new order, and excludes early and unplanned orders', async () => {
    const permissions = ref([projectCenterSchema, 'project.tab.release.view', 'release.view', 'project.content.write', 'project.tab.bom.view', 'bom.mechanical.row.view'])
    const original = publishedRelease({ nonStandardBomSnapshot: [{ id: 'material' } as BomItem] })
    const outside = { ...original, id: 'outside', scope: 'NonStandardSupplement' as const, changeReason: '计划外 / 更换' }
    const early = { ...original, id: 'early', scope: 'NonStandardLongLead' as const }
    const newOutside = { ...original, id: 'separate', scope: 'PlannedOutsidePurchase' as const }
    const final = { projectId: 'p', id: 'f', kind: 'NonStandard', releasePackageId: original.id, number: original.number }
    api.requestJson.mockResolvedValueOnce([]).mockResolvedValueOnce(final)
    const wrapper = mount(ReleaseOverview, { props: { projectId: 'p', token: 't',
      releasePackages: [original, outside, early, newOutside], versions: [], baselines: [] },
      global: { provide: { [projectCenterAccessKey as symbol]: permissions } } })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    try {
      await flushPromises()
      expect(wrapper.text()).not.toContain('设为定版')
      permissions.value = [...permissions.value, 'release.finalize']
      await flushPromises()
      const actions = wrapper.findAll('button').filter(button => button.text() === '设为定版')
      expect(actions).toHaveLength(1)
      await actions[0].trigger('click')
      await flushPromises()
      expect(api.requestJson).toHaveBeenCalledWith('/api/projects/p/bom-finalizations', {
        method: 'POST', body: JSON.stringify({ kind: 'NonStandard', releasePackageId: original.id, expectedId: null }),
      }, 't')
      expect(wrapper.get('.pdm-final-badge').text()).toBe('已定版')
      expect(wrapper.text()).not.toContain('设为定版')
    } finally { confirm.mockRestore(); wrapper.unmount() }
  })

  it('允许改定为五次发布之前的历史版本，收起历史和新增发布后仍固定原定版', async () => {
    const permissions = ref([projectCenterSchema, 'project.tab.release.view', 'release.view', 'project.content.write',
      'project.tab.bom.view', 'bom.mechanical.row.view', 'release.finalize'])
    const releases = Array.from({ length: 8 }, (_, index) => publishedRelease({
      id: 'v' + index, number: 'S' + index, scope: 'StandardFormal', createdAt: '2026-12-0' + (index + 1),
      previewState: 'None', standardBomSnapshot: [{ id: 'material' } as BomItem],
    }))
    const previous = { projectId: 'p', id: 'previous', kind: 'Standard', releasePackageId: 'v7', number: 'S7' }
    const saved = { ...previous, id: 'saved', releasePackageId: 'v0', number: 'S0' }
    api.requestJson.mockResolvedValueOnce([previous]).mockResolvedValueOnce(saved).mockResolvedValueOnce([saved])
    const wrapper = mount(ReleaseOverview, { props: { projectId: 'p', token: 't',
      releasePackages: releases, versions: [], baselines: [] },
      global: { provide: { [projectCenterAccessKey as symbol]: permissions } } })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    try {
      await flushPromises()
      expect(wrapper.findAll('.pdm-release-published-package')).toHaveLength(5)
      expect(wrapper.find('[data-release-package-id="v0"]').exists()).toBe(false)
      await wrapper.findAll('button').find(b => b.text() === '全部记录')!.trigger('click')
      expect(wrapper.findAll('.pdm-release-published-package')).toHaveLength(8)
      await wrapper.get('[data-release-package-id="v0"] .pdm-primary-action').trigger('click')
      await flushPromises()
      expect(confirm.mock.calls[0][0]).toContain('替换「S7」')
      expect(api.requestJson).toHaveBeenNthCalledWith(2, '/api/projects/p/bom-finalizations', {
        method: 'POST', body: JSON.stringify({ kind: 'Standard', releasePackageId: 'v0', expectedId: 'previous' }),
      }, 't')
      await wrapper.findAll('button').find(b => b.text() === '收起历史')!.trigger('click')
      await wrapper.setProps({ releasePackages: [...releases, { ...releases[7], id: 'v8', number: 'S8', createdAt: '2026-12-09' }] })
      await flushPromises()
      expect(wrapper.findAll('.pdm-release-published-package')).toHaveLength(6)
      expect(wrapper.get('[data-release-package-id="v0"] .pdm-final-badge').text()).toBe('已定版')
      expect(wrapper.findAll('.pdm-final-badge')).toHaveLength(1)
      expect(wrapper.get('[data-release-package-id="v8"] .pdm-primary-action').text()).toBe('设为定版')
      expect(api.requestJson).toHaveBeenCalledTimes(3)
    } finally { confirm.mockRestore(); wrapper.unmount() }
  })

  it('电气定版取消不提交，并发冲突后重读最新定版，确认时撤权不会发送旧请求', async () => {
    const permissions = ref([projectCenterSchema, 'project.tab.release.view', 'release.view', 'project.content.write',
      'project.tab.bom.view', 'bom.electrical.row.view', 'release.finalize'])
    const electric = publishedRelease({ id: 'e', number: 'E-001', scope: 'ElectricalFormal', previewState: 'None',
      electricalBomSnapshot: [{ id: 'switch' } as BomItem] })
    const changed = { projectId: 'p', id: 'someone-else', kind: 'Electrical', releasePackageId: 'other', number: 'E-002' }
    api.requestJson.mockResolvedValueOnce([]).mockRejectedValueOnce(new Error('定版记录已更新，请重新核对。')).mockResolvedValueOnce([changed])
    const wrapper = mount(ReleaseOverview, { props: { projectId: 'p', token: 't',
      releasePackages: [electric, { ...electric, id: 'other', number: 'E-002' }], versions: [], baselines: [] },
      global: { provide: { [projectCenterAccessKey as symbol]: permissions } } })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValue('confirm' as never)
    try {
      await flushPromises()
      const request = () => wrapper.get('[data-release-package-id="e"] .pdm-primary-action').trigger('click')
      await request()
      await flushPromises()
      expect(api.requestJson).toHaveBeenCalledTimes(1)
      await request()
      await flushPromises()
      expect(api.requestJson).toHaveBeenNthCalledWith(2, '/api/projects/p/bom-finalizations', {
        method: 'POST', body: JSON.stringify({ kind: 'Electrical', releasePackageId: 'e', expectedId: null }),
      }, 't')
      expect(api.requestJson).toHaveBeenNthCalledWith(3, '/api/projects/p/bom-finalizations', {}, 't')
      expect(wrapper.get('[data-release-package-id="other"] .pdm-final-badge').text()).toBe('已定版')
      const opening = request()
      permissions.value = permissions.value.filter(p => p !== 'release.finalize')
      await opening
      await flushPromises()
      expect(confirm).toHaveBeenCalledTimes(3)
      expect(api.requestJson).toHaveBeenCalledTimes(3)
      expect(wrapper.text()).not.toContain('设为定版')
    } finally { confirm.mockRestore(); wrapper.unmount() }
  })

  it('电气专属发布仅展示电气卡片，不读取机械转图，也不保留上一项目的发布记录', async () => {
    const permissions = ref([projectCenterSchema, 'project.content.view', 'project.tab.release.view', 'project.tab.bom.view',
      'bom.electrical.row.view', 'release.electrical.view'])
    api.listReleasePreviewItems.mockResolvedValue([])
    const wrapper = mount(ReleaseOverview, {
      props: { releasePackages: [publishedRelease({ previewState: 'Failed' }), publishedRelease({ id: 'e', number: 'E-001',
        scope: 'ElectricalFormal', previewState: 'None' })], versions: [], baselines: [], projectId: 'p', token: 't' },
      global: { provide: { [projectCenterAccessKey as symbol]: permissions } },
    })
    try {
      await flushPromises()
      expect(wrapper.findAll('.pdm-release-stream-card')).toHaveLength(1)
      expect(wrapper.text()).toContain('E-001')
      expect(wrapper.text()).not.toMatch(/RP-N-002|图纸转出|非标件发布包/)
      expect(api.listReleasePreviewItems).not.toHaveBeenCalled()
      permissions.value = [...permissions.value, 'release.view']
      await flushPromises()
      expect(wrapper.findAll('.pdm-release-stream-card')).toHaveLength(3)
      expect(wrapper.text()).toContain('RP-N-002')
      expect(api.listReleasePreviewItems).toHaveBeenCalledTimes(1)
      permissions.value = permissions.value.filter(code => code !== 'release.view')
      await flushPromises()
      expect(wrapper.text()).not.toContain('RP-N-002')
      expect(api.listReleasePreviewItems).toHaveBeenCalledTimes(1)
    } finally { wrapper.unmount() }
  })

  it('电气图纸总览仅转到统一发布工作区，不创建第二个抽屉', async () => {
    const permissions = ref([projectCenterSchema, 'project.content.view', 'project.tab.release.view', 'release.electrical-drawing.view'])
    const candidates = [{ versionId: 'v1', versionNumber: 1, fileName: '电气图纸.pdf' }]
    const draft = { id: 'draft', number: 'ED-001', state: 'Draft', drawingDocumentCount: 1, isPublisher: true }
    api.requestJson.mockResolvedValueOnce({ canSubmit: true, canReadSource: true, candidates, packages: [draft] })
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [], versions: [], baselines: [], projectId: 'p', token: 't' },
      global: {
        provide: { [projectCenterAccessKey as symbol]: permissions },
      } })
    await flushPromises()
    const panel = wrapper.get('[aria-label="电气图纸发布"]')
    await panel.findAll('button').find(button => button.text() === '新建发布')!.trigger('click')
    expect(panel.find('form').exists()).toBe(false)
    expect(api.requestJson).toHaveBeenCalledTimes(1)
    await panel.get('.drawing-release-row').trigger('click')
    expect(wrapper.findComponent({ name: 'ElectricalDrawingReleasePanel' }).emitted('open')).toEqual([[''], ['draft']])
    expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
    expect(api.listReleasePreviewItems).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('在各类 BOM 卡片统计已发布次数和按实际条数计算的增补占比', () => {
    const item = (id: string, quantity = 1): BomItem => ({ id, sequence: 1, drawingNumber: id, name: id,
      kind: 'Standard', quantity, unit: '001', revision: 'A', complete: true })
    const standard = (id: string, scope: ReleasePackageSummary['scope'], date: string, rows: BomItem[], selected: string[],
      other: Partial<ReleasePackageSummary> = {}) => publishedRelease({ id, number: id, scope, publishedAt: date,
      standardBomSnapshot: rows, selectedBomItemIds: selected, previewState: 'None', ...other })
    const releases = [
      standard('early', 'StandardLongLead', '2026-12-01', [item('A')], ['A']),
      standard('formal', 'StandardFormal', '2026-12-02', [item('A'), item('B'), item('D')], ['A', 'B', 'D']),
      standard('change', 'StandardSupplement', '2026-12-03', [item('A', 2), item('C'), item('D')], ['A', 'C'], { confirmedRemovedBomItemIds: ['B'] }),
      standard('draft', 'StandardSupplement', '2026-12-04', [item('E')], ['E'], { state: '草稿' }),
      publishedRelease({ id: 'plate', scope: 'Nameplate' }),
      publishedRelease({ id: 'legacy-supplement', scope: 'ElectricalSupplement', electricalBomSnapshot: [{ ...item('F'), kind: 'Electrical' }] }),
    ]
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: releases, versions: [], baselines: [] } })
    const stats = wrapper.findAll('.pdm-release-stream-metrics')
    expect(stats.map(card => card.findAll('dd').map(value => value.text()))).toEqual([
      ['3 次', '1 次', '42.9%', '0%'], ['0 次', '0 次', '—', '—'], ['1 次', '1 次', '—', '—'],
    ])
    expect(stats[2]!.findAll('div')[2]!.attributes('title')).toContain('历史发布缺少可核对的明细')
    expect(wrapper.find('[aria-label="图纸转出"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('按考核原因合计物料变更和实际升版图档，沿用的图档只累计发布条数', () => {
    const item = (id: string): BomItem => ({ id, sequence: 1, drawingNumber: id, name: id,
      kind: 'NonStandard', quantity: 1, unit: '001', revision: 'A', complete: true })
    const drawing = (documentId: string, requiresPromotion: boolean, publish = true) => ({ documentId,
      versionId: `${documentId}-version`, revision: 'A', sha256: 'hash', fileName: `${documentId}.SLDDRW`, publish, requiresPromotion })
    const releases = [
      publishedRelease({ id: 'early', scope: 'NonStandardLongLead', nonStandardBomSnapshot: [item('A')], drawingDocumentCount: 1 }),
      publishedRelease({ id: 'formal', nonStandardBomSnapshot: [item('A'), item('B')], versionBindings: [drawing('A', true), drawing('B', true)] }),
      publishedRelease({ id: 'assessed', scope: 'NonStandardSupplement', includedInAssessment: true,
        selectedBomItemIds: ['A'], nonStandardBomSnapshot: [item('A'), item('B')],
        versionBindings: [drawing('A', true), drawing('A', true), drawing('B', false), drawing('ref', true, false)] }),
      publishedRelease({ id: 'ordinary', scope: 'NonStandardSupplement', selectedBomItemIds: ['C'],
        nonStandardBomSnapshot: [item('C')], versionBindings: [drawing('C', true)] }),
    ]
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: releases, versions: [], baselines: [] } })
    const assessment = wrapper.findAll('.pdm-release-stream-metrics')[1]!.findAll('div')[3]!
    expect(assessment.text()).toBe('修改率18.2%')
    expect(assessment.attributes('title')).toContain('考核变更 1 条物料和 1 份图档')
    wrapper.unmount()
  })

  it('转图完成但实际投放失败时发出项目异常，明细恢复后清除', async () => {
    api.listReleasePreviewItems.mockResolvedValueOnce([previewItem({ succeeded: false, error: '生产目录尚未投放' })])
    const release = { id: 'release-1', number: 'RP-N-002', state: '已发布', scope: 'NonStandardSupplement', locksDocuments: true, previewState: 'Succeeded', steps: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [] } as unknown as ReleasePackageSummary
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [release], versions: [], baselines: [], projectId: 'project-1', token: 'token' } })
    await flushPromises()
    expect(wrapper.emitted('previewAttention')).toEqual([['project-1', true]])
    api.listReleasePreviewItems.mockResolvedValueOnce([previewItem()])
    await wrapper.setProps({ releasePackages: [{ ...release, previewUpdatedAt: '2026-12-22T09:00:00Z' }] })
    await flushPromises()
    expect(wrapper.emitted('previewAttention')).toEqual([['project-1', true], ['project-1', false]])
    wrapper.unmount()
  })

  it('已发布的非标失败包直接显示重试按钮，点击只重试对应发布包', async () => {
    const packages = ['a', 'b'].map(id => ({ id, number: `RP-${id}`, state: '已发布', scope: 'NonStandardSupplement', locksDocuments: true, previewState: 'Failed', previewAttempts: 5, previewError: '转图失败原因', steps: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [] } as unknown as ReleasePackageSummary))
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: packages, versions: [], baselines: [], canManageRelease: true } })
    expect(wrapper.get('[role="alert"]').text()).toContain('2 个非标件发布包')
    const target = wrapper.get('[data-release-package-id="b"]')
    expect(target.text()).toContain('自动重试已暂停')
    await target.findAll('button').find(button => button.text() === '重试转图')!.trigger('click')
    expect(wrapper.emitted('retryPreview')).toEqual([['b']])
    expect(wrapper.emitted('open')).toBeUndefined()
    await wrapper.setProps({ pending: true })
    expect(target.findAll('button').find(button => button.text() === '正在提交…')!.attributes('disabled')).toBeDefined()
    await wrapper.setProps({ canManageRelease: false })
    expect(wrapper.findAll('.pdm-release-retry-conversion')).toHaveLength(0)
    wrapper.unmount()
  })

  it('标准和电气历史异常状态不显示任何转图提示，较早的非标失败包仍可直接处理', () => {
    const base = { state: '已发布', locksDocuments: true, previewState: 'Pending', previewAttempts: 5, steps: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [] }
    const packages = [ { ...base, id: 'standard', number: 'RP-S', scope: 'StandardFormal' }, { ...base, id: 'electrical', number: 'RP-E', scope: 'ElectricalFormal' },
      ...Array.from({ length: 6 }, (_, index) => ({ ...base, id: `n-${index}`, number: `RP-N-${index}`, scope: 'NonStandardSupplement', createdAt: String(6 - index), previewState: index === 5 ? 'Failed' : 'Succeeded' })) ] as unknown as ReleasePackageSummary[]
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: packages, versions: [], baselines: [], canManageRelease: true } })
    const cards = wrapper.findAll('.pdm-release-stream-card')
    expect(cards[0]!.text()).not.toContain('转图')
    expect(cards[2]!.text()).not.toContain('转图')
    expect(wrapper.get('[data-release-package-id="n-5"]').text()).toContain('重试转图')
    wrapper.unmount()
  })

  it('只读取一次初始明细，相同发布状态和顺序变化不触发重复刷新', async () => {
    const releases = ['a', 'b'].map(id => ({ id, number: id, state: '已发布', scope: 'NonStandardWithDrawing', previewState: 'Succeeded', previewUpdatedAt: '2026-10-27T08:00:00Z', steps: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [] } as unknown as ReleasePackageSummary))
    api.listReleasePreviewItems.mockResolvedValue([previewItem({ releasePackageId: 'a' })])
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: releases, versions: [], baselines: [], projectId: 'project-1', token: 'token' } })
    await flushPromises()
    expect(api.listReleasePreviewItems).toHaveBeenCalledTimes(1)
    for (let index = 0; index < 4; index++) {
      await wrapper.setProps({ releasePackages: [...releases].reverse().map(release => ({ ...release })) })
      await flushPromises()
    }
    expect(api.listReleasePreviewItems).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })

  it('切换项目后丢弃上一项目晚返回的明细', async () => {
    let completePrevious!: (items: ReleasePreviewItemResult[]) => void
    api.listReleasePreviewItems.mockReturnValueOnce(new Promise(resolve => { completePrevious = resolve }))
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [publishedRelease()], versions: [], baselines: [], projectId: 'previous', token: 'token' } })
    api.listReleasePreviewItems.mockResolvedValueOnce([previewItem()])
    await wrapper.setProps({ projectId: 'current' })
    await flushPromises()
    completePrevious([previewItem({ succeeded: false }), previewItem({ documentId: 'doc-2' })])
    await flushPromises()
    expect(wrapper.emitted('previewAttention')).toEqual([['current', false]])
    wrapper.unmount()
  })

  it('shows a Chinese explanation for an unmapped technical release failure', () => {
    expect(releaseFailureMessage('MySqlException: connection timed out')).toBe('操作未完成，请重试；如仍失败，请联系管理员。')
    expect(releaseFailureMessage('发布失败：MySqlException: connection timed out')).toBe('操作未完成，请重试；如仍失败，请联系管理员。')
  })

  it('explains a publishing conversion blocker and clears the old reason when conversion recovers', async () => {
    const release: ReleasePackageSummary = { id: 'waiting', number: 'RP-WAITING', state: '发布中', scope: 'NonStandardWithDrawing',
      workflowVersion: 1, steps: [], selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: true,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], previewState: 'Pending',
      previewError: 'COM error 80080005 (CO_E_SERVER_EXEC_FAILURE)', previewUpdatedAt: '2026-10-09T00:15:41Z' }
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [release], versions: [], baselines: [], canManageRelease: true } })
    await wrapper.get('.pdm-release-retry-conversion').trigger('click')
    expect(wrapper.emitted('retryPreview')).toEqual([['waiting']])
    expect(wrapper.emitted('open')).toBeUndefined()
    expect(wrapper.get('.pdm-release-retry-feedback').text()).toContain('每5秒自动读取')
    await wrapper.setProps({ pending: true })
    expect(wrapper.get('.pdm-release-retry-feedback').text()).toBe('正在提交重试请求…')
    expect(wrapper.get<HTMLButtonElement>('.pdm-release-retry-conversion').element.disabled).toBe(true)
    await wrapper.setProps({ canManageRelease: false })
    expect(wrapper.find('.pdm-release-retry-conversion').exists()).toBe(false)
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('当前环节：等待图纸转换')
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('转图服务器无法启动 SolidWorks（错误码 80080005）')
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('最近转图状态更新')
    await wrapper.setProps({ canManageRelease: true, pending: false, releasePackages: [{ ...release, previewState: 'Failed' }] })
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('自动重试已暂停')
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('无需重新审批')
    expect(wrapper.get('.pdm-release-publishing-reason').text()).not.toContain('图纸转换中')
    expect(wrapper.get('.pdm-release-overview-active em.is-error').text()).toBe('转图失败')
    expect(wrapper.get<HTMLButtonElement>('.pdm-release-retry-conversion').element.disabled).toBe(false)
    await wrapper.setProps({ releasePackages: [{ ...release, previewState: 'Running', previewError: null }] })
    expect(wrapper.get('.pdm-release-publishing-reason').text()).toContain('图纸转换中')
    expect(wrapper.text()).not.toContain('80080005')
    await wrapper.setProps({ releasePackages: [{ ...release, state: '已发布', previewState: 'Succeeded', previewError: null }] })
    expect(wrapper.find('.pdm-release-publishing-reason').exists()).toBe(false)
    expect(wrapper.get('.pdm-release-published-state').text()).toBe('已发布')
    wrapper.unmount()
  })

  it('shows the publishing failure reason and an explicit published state independently of conversion', async () => {
    const base: ReleasePackageSummary = { id: 'failed', number: 'RP-FAILED', state: '发布失败', scope: 'NonStandardWithDrawing',
      workflowVersion: 1, steps: [], selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], publishError: 'Deadlock found when trying to get lock; try restarting transaction' }
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [base, { ...base, id: 'success', number: 'RP-OK',
      scope: 'StandardFormal', state: '已发布', publishError: undefined }], versions: [], baselines: [] } })
    expect(wrapper.get('.pdm-release-failure-reason').text()).toContain('数据库事务发生死锁，本次发布被中止')
    expect(wrapper.get('.pdm-release-failure-reason').text()).not.toContain('Deadlock')
    expect(wrapper.get('.pdm-release-published-state').text()).toBe('已发布')
    await wrapper.get('.pdm-release-overview-active button').trigger('click')
    expect(wrapper.emitted('open')).toEqual([['failed']])
    await wrapper.setProps({ releasePackages: [{ ...base, publishError: ' ' }] })
    expect(wrapper.get('.pdm-release-failure-reason').text()).toContain('服务端未返回失败原因')
    wrapper.unmount()
  })

  it('is read-only and routes a package back to its BOM page', async () => {
    const release: ReleasePackageSummary = {
      id: 'release-1', number: 'RP-S-001', state: '审批中', steps: [], scope: 'StandardFormal', workflowVersion: 1,
      selectedBomItemIds: [], createsManufacturingBaseline: false, locksDocuments: false,
      standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [], createdAt: '2026-08-21T08:00:00Z',
    }
    const baseline: ManufacturingBomBaseline = {
      id: 'baseline-1', projectId: 'project-1', sequence: 1, label: 'BL-001',
      standardBomVersionId: 'standard-1', nonStandardBomVersionId: 'nonstandard-1', electricalBomVersionId: 'electrical-1',
      changeNumber: 'RP-S-001', changeReason: '首次发布', effectiveSerialFrom: '70000001', releasePackageId: 'release-1',
      createdBy: 'admin', createdAt: '2026-08-21T08:00:00Z',
    }
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [release], versions: [], baselines: [baseline] } })

    expect(wrapper.find('.pdm-release-overview-header').exists()).toBe(false)
    expect(wrapper.findAll('.pdm-release-stream-card')).toHaveLength(3)
    expect(wrapper.text()).not.toContain('历史组合发布')
    expect(wrapper.text()).not.toContain('创建草稿')
    expect(wrapper.find('.pdm-release-baseline-list').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('生效序列号')
    expect(wrapper.text()).not.toContain('70000001')
    await wrapper.findAll('button').find(button => button.text().includes('RP-S-001'))!.trigger('click')
    expect(wrapper.emitted('open')).toEqual([['release-1']])
  })

  it('still shows the change number when the package has its own one', () => {
    const supplement: ReleasePackageSummary = {
      id: 'release-supplement', number: 'RP-N-005', changeNumber: 'ECN-N-005', state: '已发布', steps: [],
      scope: 'NonStandardSupplement', workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: false,
      locksDocuments: true, standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
      createdAt: '2026-09-20T09:00:00Z', previewState: 'Succeeded',
    }
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: [supplement], versions: [], baselines: [] } })

    expect(wrapper.get('.pdm-release-package-description>span').text()).toBe('RP-N-005')
    expect(wrapper.get('.pdm-release-package-description>small').text()).toBe('增补/变更 · ECN-N-005')
    expect(wrapper.get('.pdm-release-row-tail em').text()).toBe('转图完成')
  })
  it('铭牌记录合并到非标卡片，保留全部铭牌历史、最近五项BOM及原详情入口', async () => {
    const make = (id: string, scope: ReleasePackageSummary['scope'], state: string, createdAt: string) => ({
      id, number: id, scope, state, createdAt, steps: [], standardBomSnapshot: [], nonStandardBomSnapshot: [], electricalBomSnapshot: [],
    } as unknown as ReleasePackageSummary)
    const packages = [
      make('NP-OLD', 'Nameplate', '已发布', '2026-09-01'),
      make('NP-ACTIVE', 'Nameplate', '待审核', '2026-11-06'),
      ...Array.from({ length: 6 }, (_, index) => make('BOM-' + index, 'NonStandardWithDrawing', '已发布', '2026-11-0' + (6 - index))),
    ]
    const wrapper = mount(ReleaseOverview, { props: { releasePackages: packages, versions: [], baselines: [] } })
    const cards = wrapper.findAll('.pdm-release-stream-card')
    expect(cards).toHaveLength(3)
    const nonStandard = cards[1]!
    expect(nonStandard.text()).toContain('非标件BOM + 图纸')
    expect(nonStandard.text()).toContain('铭牌机加件')
    expect(nonStandard.text()).toContain('在途 1')
    expect(nonStandard.text()).toContain('NP-ACTIVE')
    expect(nonStandard.text()).toContain('NP-OLD')
    for (let index = 0; index < 5; index++) expect(nonStandard.text()).toContain('BOM-' + index)
    expect(nonStandard.text()).not.toContain('BOM-5')
    expect(cards[0]!.text()).not.toContain('NP-OLD')
    expect(cards[2]!.text()).not.toContain('NP-OLD')
    await nonStandard.findAll('button').find(button => button.text().includes('NP-OLD'))!.trigger('click')
    expect(wrapper.emitted('open')).toEqual([['NP-OLD']])
    await nonStandard.findAll('button').find(button => button.text().includes('NP-ACTIVE'))!.trigger('click')
    expect(wrapper.emitted('open')).toEqual([['NP-OLD'], ['NP-ACTIVE']])
    expect(packages[0]!.scope).toBe('Nameplate')
    wrapper.unmount()
  })

})
