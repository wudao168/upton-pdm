import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ProcessInspections from '../src/components/ProcessInspections.vue'
import type { InspectionProject, InspectionRecord, InspectionTemplate } from '../src/processInspectionApi'
import type { ProjectSummary } from '../src/types'

const api = vi.hoisted(() => ({ requestJson: vi.fn(), readQualityInspections: vi.fn(), authenticatedHeaders: vi.fn(), downloadGeneratedFile: vi.fn(), apiBase: '' }))
vi.mock('../src/api', () => api)
vi.mock('../src/components/PdfDrawingViewer.vue', () => ({ default: { template: '<div />' } }))
vi.mock('../src/statusMessage', () => ({ ElMessage: { success: vi.fn(), error: vi.fn() } }))
const path = '/api/production-mobile/inspections/projects/'
const first = { id: 'p1', code: 'P1', name: '主项目', canReadContent: true } as ProjectSummary
const second = { id: 'p2', code: 'P2', name: '子项目', canReadContent: true } as ProjectSummary
const template: InspectionTemplate = {
  id: 'existing', kind: 'assembly', name: '装配模板', station: '工站 A', version: 3,
  items: [{ type: 'spread', name: '托盘一致性', min: null, max: 0.05, unit: 'mm', attachmentRequired: false }],
}
const failed: InspectionRecord = {
  id: 'first', kind: 'assembly', projectId: first.id, station: template.station, template,
  qualified: false, failedQuantity: 1, quantity: 1, disposition: 'rework', actorName: '张三', remark: '托盘超差',
  values: [{ numbers: [10.01, 10.09], qualified: false, files: [{ id: 'f1', name: '托盘.png' }], passed: null }],
  issueId: 'opl', issuePending: false, files: [], createdAt: '2026-12-12T08:00:00Z', lotId: null, workstationId: null,
  releasePackageId: null, originalId: null, drawingNumber: '', partName: '', route: '',
}
const passed: InspectionRecord = {
  ...failed, id: 'again', originalId: failed.id, createdAt: '2026-12-12T09:00:00Z', qualified: true,
  values: [{ numbers: [10.01, 10.02], qualified: true, files: [], passed: null }], disposition: '', remark: '', failedQuantity: 0,
}
const incoming: InspectionRecord = {
  ...passed, id: 'arrival', projectId: second.id, originalId: null, issueId: null, kind: 'incoming', template: null,
  quantity: 3, values: [], drawingNumber: 'A-101', partName: '支架', route: 'External',
}
const root: InspectionProject = { canManage: true, canAssemble: true, records: [failed, passed], templates: [template] }
const sub: InspectionProject = { canManage: false, canAssemble: false, records: [incoming], templates: [] }
function render() {
  return mount(ProcessInspections, {
    props: { projectId: 'p1', projects: [first, second, { ...second, id: 'hidden', canReadContent: false }], token: 'test',
      active: true, files: false, writable: { incoming: [], assembly: [] }, refreshVersion: 0 },
    global: { plugins: [ElementPlus], stubs: { teleport: true } },
  })
}
beforeEach(() => {
  vi.resetAllMocks()
  api.requestJson.mockImplementation(async (url: string) => structuredClone(url === path + 'p1' ? root : sub))
  api.readQualityInspections.mockResolvedValue([])
})
describe('项目过程检验', () => {
  it('两类检验共享项目快照，并按项目权限开放模板管理和检验资料', async () => {
    const wrapper = render()
    await flushPromises()
    expect(api.requestJson.mock.calls.map(c => c[0])).toEqual([path + 'p1', path + 'p2'])
    expect(api.readQualityInspections).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('合格待领料')
    expect(wrapper.text()).toContain('自检合格')
    expect(wrapper.text()).toContain('外协')
    expect(wrapper.findAll('[aria-label$="模板管理"]')).toHaveLength(2)
    await wrapper.get('[aria-label="筛选检验项目"]').setValue('p2')
    expect(wrapper.text()).not.toContain('自检合格')
    expect(wrapper.text()).not.toContain('模板管理')
    await wrapper.setProps({ files: true })
    await flushPromises()
    expect(api.readQualityInspections.mock.calls.every(c => c[0] === 'p2')).toBe(true)
    expect(wrapper.text()).toContain('暂无装配验收记录')
    wrapper.unmount()
  })
  it('查看复检历史，核对初检时的实测、异常、证据和关联问题', async () => {
    const wrapper = render()
    await flushPromises()
    const assembly = wrapper.get('[aria-label="装配验收"]')
    await assembly.get('tbody button').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('复检历史')
    expect(wrapper.text()).toContain('极差 0.01')
    await wrapper.get('.inspection-detail tbody button').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('极差 ≤ 0.05 mm')
    expect(wrapper.text()).toContain('极差 0.08')
    expect(wrapper.text()).toContain('托盘超差')
    expect(wrapper.text()).toContain('托盘.png')
    const fetchFile = vi.spyOn(window, 'fetch').mockResolvedValueOnce(new Response('file'))
    await wrapper.findAll('.inspection-detail button').find(b => b.text() === '下载')!.trigger('click')
    await flushPromises()
    expect(fetchFile.mock.calls[0]![0]).toBe(path + 'p1/records/first/files/f1')
    expect(api.downloadGeneratedFile).toHaveBeenCalledWith(expect.anything(), '托盘.png')
    fetchFile.mockRestore()
    await wrapper.findAll('.inspection-detail button').find(b => b.text() === '质量问题')!.trigger('click')
    expect(wrapper.emitted('openIssue')).toEqual([['p1', 'opl']])
    wrapper.unmount()
  })
  it('编辑装配模板保留版本，提交出错可修正重试，不影响历史标准', async () => {
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="装配验收模板管理"]').trigger('click')
    await flushPromises()
    const button = (name: string) => wrapper.findAll('button').find(b => b.text() === name)!
    await button('导轨平行度').trigger('click')
    await button('转盘跳动').trigger('click')
    await button('保存模板').trigger('click')
    expect(wrapper.text()).toContain('请填写上限')
    expect(api.requestJson).toHaveBeenCalledTimes(2)
    await wrapper.get('[aria-label="上限 2"]').setValue('0.03')
    await wrapper.get('[aria-label="上限 3"]').setValue('0.02')
    await wrapper.get('[aria-label="附件必填 3"]').setValue(true)
    api.requestJson.mockRejectedValueOnce(new Error('模板版本冲突，请刷新。'))
    await button('保存模板').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('模板版本冲突')
    api.requestJson.mockResolvedValueOnce({ ...template, version: 4 })
    await button('保存模板').trigger('click')
    await flushPromises()
    const [url, init] = api.requestJson.mock.calls.at(-1)!
    expect(url).toBe(path + 'p1/templates')
    expect(init.method).toBe('PUT')
    const data = JSON.parse(init.body)
    expect(data).toMatchObject({ version: 3, id: 'existing', kind: 'assembly', station: '工站 A' })
    expect(data.items[2]).toMatchObject({ name: '转盘跳动', max: 0.02, attachmentRequired: true })
    expect(wrapper.text()).toContain('版本 4')
    wrapper.unmount()
  })
  it('新建来料模板可选填工站，支持范围和勾选，附件默认选填', async () => {
    const wrapper = render()
    await flushPromises()
    await wrapper.get('[aria-label="来料检验模板管理"]').trigger('click')
    await flushPromises()
    const button = (name: string) => wrapper.findAll('button').find(b => b.text() === name)!
    await wrapper.get('[aria-label="模板名称"]').setValue('入厂检验')
    await button('添加检查项').trigger('click')
    await wrapper.get('[aria-label="检查项 1"]').setValue('宽度')
    await wrapper.get('[aria-label="判定方式 1"]').setValue('range')
    await wrapper.get('[aria-label="下限 1"]').setValue('9.99')
    await wrapper.get('[aria-label="上限 1"]').setValue('10.01')
    await button('勾选确认').trigger('click')
    await wrapper.get('[aria-label="检查项 2"]').setValue('外观')
    api.requestJson.mockImplementationOnce(async (_, init) => ({ ...JSON.parse(init.body), version: 1, id: 'new' }))
    await button('保存模板').trigger('click')
    await flushPromises()
    const input = JSON.parse(api.requestJson.mock.calls.at(-1)![1].body)
    expect(input).toMatchObject({ id: null, version: 0, name: '入厂检验', kind: 'incoming', station: '',
      items: [{ name: '宽度', type: 'range', min: 9.99, max: 10.01, attachmentRequired: false }, { name: '外观', type: 'check', attachmentRequired: false }] })
    wrapper.unmount()
  })
})
