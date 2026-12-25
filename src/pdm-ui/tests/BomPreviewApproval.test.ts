import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import BomImportPreview from '../src/components/BomImportPreview.vue'
import BomApprovalImpact from '../src/components/BomApprovalImpact.vue'
import { previewBomImport, type BomImportReview } from '../src/api'
import type { BomItem, ReleasePackageSummary } from '../src/types'

vi.mock('../src/api', () => ({ previewBomImport: vi.fn() }))
const preview = vi.mocked(previewBomImport)
const review = (action: string): BomImportReview => ({
  version: action, hasConflicts: action === '冲突',
  rows: [{ sequence: 1, code: 'ST-A', name: '气缸', before: 5, after: 3, action, detail: '数量调整' }],
})
function open(allowReplace = true) {
  return mount(BomImportPreview, {
    props: { projectId: 'p', kind: 'Standard', token: 'test', file: new File([], '清单.xlsx'), allowReplace, blocked: false },
    global: { stubs: { ElDialog: { template: '<div><slot/><slot name="footer"/></div>' } } },
  })
}
describe('BOM 导入预览', () => {
  beforeEach(() => preview.mockReset())
  it('快速切换整表替换时旧响应不覆盖新范围，明确确认且没有并发编辑才允许提交', async () => {
    let finish!: (value: BomImportReview) => void
    preview.mockReturnValueOnce(new Promise(resolve => { finish = resolve })).mockResolvedValueOnce(review('删除'))
    const wrapper = open()
    await wrapper.get('input').setValue(true)
    await flushPromises()
    finish(review('新增'))
    await flushPromises()
    const confirm = wrapper.get('button.pdm-primary-action')
    expect(wrapper.get('tbody').text()).toContain('删除')
    expect(confirm.attributes('disabled')).toBeDefined()
    await wrapper.findAll('input')[1]!.setValue(true)
    await wrapper.setProps({ blocked: true })
    expect(confirm.attributes('disabled')).toBeDefined()
    await wrapper.setProps({ blocked: false })
    await confirm.trigger('click')
    expect(wrapper.emitted('confirm')).toEqual([[{ version: '删除', replace: true }]])
    wrapper.unmount()
  })
  it.each(['冲突','保留'])('只有%s行时没有写入，缺少删除权限不能整表替换', async action => {
    preview.mockResolvedValueOnce(review(action))
    const wrapper = open(false)
    await flushPromises()
    expect(wrapper.get('input').attributes('disabled')).toBeDefined()
    expect(wrapper.get('.pdm-primary-action').attributes('disabled')).toBeDefined()
    expect(wrapper.emitted('confirm')).toBeUndefined()
    wrapper.unmount()
  })
  it('网络错误提供中文重试，取消不提交', async () => {
    preview.mockRejectedValueOnce(new Error('network failed')).mockResolvedValueOnce(review('修改'))
    const wrapper = open()
    await flushPromises()
    expect(wrapper.get('[role=alert]').text()).toContain('重新预览')
    expect(wrapper.text()).not.toContain('network failed')
    await wrapper.get('[role=alert] button').trigger('click')
    await flushPromises()
    expect(wrapper.get('tbody').text()).toContain('数量调整')
    await wrapper.get('button.pdm-secondary-action').trigger('click')
    expect(wrapper.emitted('close')).toHaveLength(1)
    expect(wrapper.emitted('confirm')).toBeUndefined()
    wrapper.unmount()
  })
})

describe('桌面及移动审批共用的冻结差异', () => {
  const row = { id:'c', kind:'Standard', sequence:1, name:'气缸', drawingNumber:'ST-A', quantity:3, unit:'001', revision:'W1', complete:true } as BomItem
  const removed = { ...row, id:'r', name:'附件', drawingNumber:'ST-B' }
  const release = { id:'2', scope:'StandardSupplement', rootDocumentId:'root', state:'审批中',
    wholeSetMultiplier:3, selectedBomItemIds:['c'], confirmedRemovedBomItemIds:['r'] } as ReleasePackageSummary
  const old = { ...release, id:'1', scope:'StandardFormal', state:'已发布', wholeSetMultiplier:2,
    publishedAt:'2026-09-10T01:00:00Z', standardBomSnapshot:[row, removed] } as ReleasePackageSummary
  it('分开应用前后倍率，确认移除的明细归零，隔离其他根装配', () => {
    const other = { ...old, id:'x', rootDocumentId:'different', publishedAt:'2026-10-10T01:00:00Z', wholeSetMultiplier:7 }
    const wrapper = mount(BomApprovalImpact,{props:{release, history:[other,old],items:[row]}})
    expect(wrapper.text()).toContain('6 → 9')
    expect(wrapper.text()).toContain('6 → 0')
    expect(wrapper.text()).toContain('含删除 1 项')
    wrapper.unmount()
  })
  it('缺少前版不推测增量，历史无需配套结论明确标记原因缺失', () => {
    const item = { ...row, relationAllocations:[{name:'组合A',quantity:1,groups:[{groupName:'安装件',confirmNoAccessory:true}]}] } as BomItem
    const wrapper = mount(BomApprovalImpact,{props:{release,history:[],items:[item]}})
    expect(wrapper.get('[role=alert]').text()).toContain('缺少上一版')
    expect(wrapper.text()).toContain('历史记录未提供原因')
    wrapper.unmount()
  })
})
