import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ProductionLineDrawingDialog from '../src/components/ProductionLineDrawingDialog.vue'
import * as api from '../src/api'
import type { ProductionDrawingItem } from '../src/types'
import type { ProductionLine, ProductionReleaseState } from '../src/productionTracking'

vi.mock('../src/components/PdfDrawingViewer.vue', () => ({ default: { name: 'PdfDrawingViewer', props: { url: String, fillHeight: Boolean }, template: '<div class="test-pdf">{{ url }}<slot name="toolbar" /></div>' } }))
vi.mock('../src/statusMessage', () => ({ ElMessage: { success: vi.fn() } }))
const line: ProductionLine = { id: 'line', materialKey: 'M', drawingNumber: 'D001', name: '机架', revision: 'W1', unit: '001', requiredQuantity: 2, priority: 'Normal' }
const state = { projectId: 'project', releasePackageId: 'opening', formalReleasePackageId: 'frozen-package', packageNumber: 'RP001' } as ProductionReleaseState
const drawing = (overrides = {}): ProductionDrawingItem => ({ projectId: 'project', projectCode: 'P001', projectName: '项目', documentId: 'drawing', versionId: 'frozen-version', releasePackageId: 'frozen-package', releasePackageNumber: 'RP001', drawingNumber: 'D001', model: '', name: '机架', revision: 'W1', publishedAt: '', priority: 'Normal', isCurrent: false, legacyUnverified: false, pdfReady: true, bomQuantities: [{ materialKey: 'M' } as any], ...overrides })
const create = (action: 'preview' | 'download' = 'preview') => mount(ProductionLineDrawingDialog, { props: { token: 'token', state, line, action }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
beforeEach(() => {
  vi.spyOn(window, 'confirm').mockReturnValue(true)
  vi.stubGlobal('URL', class extends URL { static createObjectURL = vi.fn(() => 'blob:test-pdf'); static revokeObjectURL = vi.fn() })
  vi.spyOn(api, 'readProductionDrawingPreview').mockResolvedValue(new Blob(['pdf'], { type: 'application/pdf' }))
  vi.spyOn(api, 'downloadProductionDrawingFile').mockResolvedValue()
})
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals() })

describe('批次列表正式图纸', () => {
  it('取消历史图二次确认时不下载', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([drawing()])
    vi.mocked(window.confirm).mockReturnValue(false)
    const wrapper = create('download'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '下载 PDF')!.trigger('click')
    await flushPromises()
    expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining('历史版'))
    expect(api.downloadProductionDrawingFile).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it('铭牌直接显示定版内容，不请求图纸、PDF或STEP', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([])
    const content = { name: '设备一', model: 'AK001', serialNumber: '70000001', powerSupply: '380V 50Hz / 5A', ratedPower: 1.9, dimensions: '1500mm x 1800mm x 2200mm', airPressure: '0.5~0.7 MPa', weight: '12000 kg', factoryDate: '2026-10-01', confirmedBy: 'hardware', confirmedAt: '2026-10-29T01:00:00Z' }
    const wrapper = mount(ProductionLineDrawingDialog, { props: { token: 'token', state, line: { ...line, nameplateContent: content }, action: 'preview' }, global: { plugins: [ElementPlus], stubs: { teleport: true, NameplateQr: true } } })
    await flushPromises()
    expect(wrapper.get('[aria-label="定版铭牌内容"]').text()).toContain('70000001')
    expect(wrapper.text()).toContain('设备外形尺寸')
    expect(wrapper.text()).toContain('公司统一铭牌标准')
    const preview = wrapper.get('[aria-label="铭牌效果图"]')
    expect(preview.get('img').attributes('alt')).toBe('UPTON')
    expect(preview.text()).toContain('UPTON AUTOMATION SYSTEMS Co., Ltd.')
    for (const value of ['AK001', '70000001', '380V 50Hz / 5A', '1.9 kW', content.dimensions, '2026-10', 'MADE IN CHINA']) expect(preview.text()).toContain(value)
    expect(preview.findAll('input')).toHaveLength(0)
    expect(api.listProductionDrawings).not.toHaveBeenCalled()
    expect(api.readProductionDrawingPreview).not.toHaveBeenCalled()
    expect(api.downloadProductionDrawingFile).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it('只预览所属正式发布包冻结的图纸，关闭时释放预览地址', async () => {
    const frozen = drawing()
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([drawing({ releasePackageId: 'new-package', versionId: 'latest', isCurrent: true }), frozen])
    const wrapper = create()
    await flushPromises()
    expect(api.readProductionDrawingPreview).toHaveBeenCalledWith(frozen, 'token')
    expect(wrapper.get('.test-pdf').text()).toContain('blob:test-pdf')
    expect(wrapper.getComponent({ name: 'PdfDrawingViewer' }).props('fillHeight')).toBe(true)
    wrapper.unmount()
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:test-pdf')
  })
  it('单行下载先选择PDF或STEP，使用相同冻结版本，没有同包图纸时不退回新版', async () => {
    const model = { documentId: 'frozen-model', versionId: 'model-source', drawingNumber: 'D001', name: '机架', revision: 'W1', stepReady: true }
    const frozen = drawing({ modelFiles: [model] })
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([frozen])
    const wrapper = create('download')
    await flushPromises()
    expect(api.downloadProductionDrawingFile).not.toHaveBeenCalled()
    await wrapper.findAll('button').find(button => button.text() === '下载 PDF')!.trigger('click')
    await flushPromises()
    expect(api.downloadProductionDrawingFile).toHaveBeenCalledWith(frozen, 'Pdf', 'token')
    await wrapper.findAll('button').find(button => button.text() === '下载 STEP')!.trigger('click')
    await flushPromises()
    expect(api.downloadProductionDrawingFile).toHaveBeenLastCalledWith(frozen, 'Step', 'token', undefined, model)
    expect(wrapper.emitted('close')).toBeUndefined()
    wrapper.unmount()
    vi.mocked(api.listProductionDrawings).mockResolvedValue([drawing({ releasePackageId: 'new-package' })])
    vi.mocked(api.readProductionDrawingPreview).mockClear()
    const missing = create()
    await flushPromises()
    expect(missing.get('[role="alert"]').text()).toContain('此发布包中没有可用的正式图纸')
    expect(api.readProductionDrawingPreview).not.toHaveBeenCalled()
    missing.unmount()
  })
  it('PDF 待转换时显示状态，不读取其他版本', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([drawing({ pdfReady: false })])
    const wrapper = create()
    await flushPromises()
    expect(wrapper.text()).toContain('PDF 待转换')
    expect(api.readProductionDrawingPreview).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it('PDF未就绪仍可独立下载STEP，STEP未就绪保留明确状态且不使用PDF替代', async () => {
    const model = { documentId: 'model', versionId: 'source', drawingNumber: 'D001', stepReady: true }
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([drawing({ pdfReady: false, modelFiles: [model] })])
    const wrapper = create('download'); await flushPromises()
    expect(wrapper.text()).toContain('PDF 待转换')
    await wrapper.findAll('button').find(button => button.text() === '下载 STEP')!.trigger('click'); await flushPromises()
    expect(api.downloadProductionDrawingFile).toHaveBeenLastCalledWith(expect.anything(), 'Step', 'token', undefined, model)
    wrapper.unmount()
    vi.mocked(api.listProductionDrawings).mockResolvedValue([drawing({ modelFiles: [{ ...model, stepReady: false }] })])
    const pending = create('download'); await flushPromises()
    expect(pending.text()).toContain('STEP 待转换')
    expect(pending.findAll('button').some(button => button.text() === '下载 STEP')).toBe(false)
    expect(pending.findAll('button').some(button => button.text() === '下载 PDF')).toBe(true)
    pending.unmount()
  })
})
