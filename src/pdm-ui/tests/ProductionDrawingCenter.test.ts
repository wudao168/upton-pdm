import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, afterEach, describe, expect, it, vi } from 'vitest'
import ProductionDrawingCenter from '../src/components/ProductionDrawingCenter.vue'
import * as api from '../src/api'
import type { ProductionDrawingItem } from '../src/types'
import { userDisplayNameKey } from '../src/userDisplay'

const current: ProductionDrawingItem = {
  projectId: 'project', projectCode: 'P-001', projectName: '测试项目', documentId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
  versionId: 'current', releasePackageId: 'package', releasePackageNumber: 'RP-2',
  drawingNumber: 'D-100', model: 'M-100', name: '装配图', revision: 'B', publishedAt: '2026-09-23T00:00:00Z',
  priority: 'Urgent', requiredOn: '2026-10-01', isCurrent: true, pdfReady: false, legacyUnverified: false,
}
const old: ProductionDrawingItem = { ...current, versionId: 'old', releasePackageId: 'package-old', releasePackageNumber: 'RP-1', revision: 'A', isCurrent: false, pdfReady: true, legacyUnverified: true }
function withQuantities(item: ProductionDrawingItem): ProductionDrawingItem {
  return { ...item, bomQuantities: item.bomItems?.map(bom => ({ materialKey: `${bom.drawingNumber}|001`, sourceBomItemIds: [bom.id!],
    singleSetQuantity: bom.quantity, wholeSetMultiplier: 1, totalQuantity: bom.quantity, priorReleasedQuantity: 0, netIssueQuantity: bom.quantity })) }
}

beforeEach(() => { vi.spyOn(api, 'getProjectExportMetadata').mockResolvedValue({title:'项目资料',company:'测试公司',scope:'当前项目',versionLabel:'资料版本',version:'—',exportedAt:'2026-10-14T09:00:00+08:00',exportedBy:'管理员',fields:Array.from({length:12},(_,i)=>({key:'字段'+i,value:'项目资料'}))}) })

describe('ProductionDrawingCenter', () => {  it('shows progress and blocks repeated package downloads until the request finishes', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, pdfReady: true }])
    let finish!: () => void
    const download = vi.spyOn(api, 'downloadProductionDrawingArchive').mockImplementation(async (...args) => {
      args[5]?.(50, 100)
      await new Promise<void>(resolve => { finish = resolve })
    })
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('.production-drawings__project').trigger('click')
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    const button = wrapper.findAll('button').find(item => item.text() === '下载PDF')!
    await button.trigger('click')
    expect(wrapper.text()).toContain('正在下载：50%')
    expect(wrapper.get('.production-drawings__toolbar-actions > [role="status"]').text()).toBe('正在下载：50%')
    expect(wrapper.find('.production-drawings > [role="status"]').exists()).toBe(false)
    expect(button.attributes('disabled')).toBeDefined()
    await button.trigger('click')
    expect(download).toHaveBeenCalledTimes(1)
    finish()
    await flushPromises()
    expect(button.attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })
  it('loads only an index initially and selects the entire package across pages', async () => {
    const items = Array.from({ length: 121 }, (_, index) => ({ ...current, pdfReady: true, versionId: `v-${index}`, drawingNumber: `D-${index}` }))
    const list = vi.spyOn(api, 'listProductionDrawings').mockResolvedValue(items)
    const download = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue(undefined)
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    expect(list).toHaveBeenCalledTimes(1)
    expect(list).toHaveBeenLastCalledWith('token', false, undefined, true)
    expect(wrapper.find('[aria-label="按项目号筛选"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('保存位置由浏览器选择')
    await wrapper.get('.production-drawings__project').trigger('click')
    await flushPromises()
    expect(list).toHaveBeenLastCalledWith('token', false, 'project', false, true)
    expect(wrapper.findAll('tbody tr')).toHaveLength(50)
    expect(wrapper.find('.production-drawings__content > .production-drawings__packages').exists()).toBe(false)
    expect(wrapper.find('.production-drawings__projects .production-drawings__packages').exists()).toBe(true)
    expect(wrapper.get('[aria-label="生产图纸每页条数"]').findAll('option').map(option => option.attributes('value'))).toEqual(['30', '50', '100', '200', '500'])
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    expect(wrapper.text()).toContain('已选 121 张')
    await wrapper.get('[aria-label="生产图纸下一页"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(50)
    expect(wrapper.text()).toContain('已选 121 张')
    await wrapper.findAll('button').find(button => button.text() === '下载PDF')!.trigger('click')
    expect(download.mock.calls[0]?.[1]).toHaveLength(121)
    await wrapper.get('[aria-label="生产图纸每页条数"]').setValue('30')
    expect(wrapper.findAll('tbody tr')).toHaveLength(30)
    expect(wrapper.text()).toContain('已选 121 张')
    wrapper.unmount()
  })
  it('exports the full package and cross-page selection as frozen BOM without requiring PDF conversion', async () => {
    const items = Array.from({ length: 51 }, (_, i) => withQuantities({ ...current, versionId: `v-${i}`, bomItems: [{ id: `bom-${i}`, sequence: i + 1, drawingNumber: `MAT-${i}`, name: `零件${i}`, quantity: i + 1, unit: '个', revision: 'B', complete: true }] }))
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue(items)
    const saved = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue(undefined)
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('.production-drawings__project').trigger('click')
    await flushPromises()
    const button = (name: string) => wrapper.findAll('button').find(item => item.text() === name)!
    expect(button('下载BOM').attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    await button('下载BOM').trigger('click')
    await flushPromises()
    expect(saved).toHaveBeenLastCalledWith(expect.any(Blob), 'RP-2-选中BOM.xlsx')
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    await wrapper.get('[aria-label="生产图纸下一页"]').trigger('click')
    await button('下载BOM').trigger('click')
    await flushPromises()
    expect(saved).toHaveBeenLastCalledWith(expect.any(Blob), 'RP-2-选中BOM.xlsx')
    const read = (blob: Blob) => new Promise<ArrayBuffer>(resolve => { const reader = new FileReader(); reader.onload = () => resolve(reader.result as ArrayBuffer); reader.readAsArrayBuffer(blob) })
    const { unzipSync, strFromU8 } = await import('three/examples/jsm/libs/fflate.module.js')
    const files = unzipSync(new Uint8Array(await read(saved.mock.calls[1]![0])))
    const sheet = strFromU8(files['xl/worksheets/sheet1.xml']!)
    expect(sheet.match(/<row /g)).toHaveLength(58)
    expect(sheet).toContain('MAT-50')
    wrapper.unmount()
  })
  afterEach(() => { vi.restoreAllMocks(); window.localStorage.removeItem('upton-plm:production-drawing-columns:tester') })

  it('shows frozen BOM fields by default and saves optional columns per user', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([withQuantities({
      ...current,
      bomItems: [{ id: 'bom', sequence: 1, drawingNumber: 'MAT-100', name: '机架', specification: 'MODEL-X', revision: 'B', remark: '先加工', material: '铝', surfaceTreatment: '阳极', heatTreatment: '无', quantity: 2, unit: '001', complete: true, brand: '自制' }],
    })])
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true, username: 'tester' } })
    await flushPromises()
    expect(wrapper.find('.production-drawings__header').exists()).toBe(false)
    expect(wrapper.get('.production-drawings__project-meta').text()).toBe('1 张图纸2026-09-23')
    expect(wrapper.get('.production-drawings__project').text()).not.toContain('发布')
    await wrapper.get('.production-drawings__project').trigger('click')
    expect(wrapper.findAll('thead th').map(cell => cell.text())).toEqual(['选择', '物料编码', '名称', '型号', '版本', '备注', '材质', '表面处理', '热处理', '单套数量 × 套数', '发布总量', '已提前发布', '本次新增下发', '图纸', '紧急程度', '需求货期'])
    expect(wrapper.get('tbody tr').text()).toContain('MAT-100')
    expect(wrapper.get('tbody tr').text()).toContain('先加工')
    expect(wrapper.get('tbody tr').text()).toContain('2')
    expect(wrapper.get('tbody tr').text()).toContain('紧急')
    expect(wrapper.get('tbody tr').text()).toContain('2026-10-01')
    await wrapper.get('.production-drawings__selection button.pdm-secondary-action').trigger('click')
    await wrapper.get('.pdm-column-settings-list input[value="brand"]').setValue(true)
    await wrapper.get('button[aria-label="上移名称"]').trigger('click')
    await wrapper.get('.production-drawings__column-dialog footer .pdm-primary-action').trigger('click')
    expect(wrapper.findAll('thead th').map(cell => cell.text())).toContain('品牌')
    wrapper.unmount()
    const restored = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true, username: 'tester' } })
    await flushPromises()
    await restored.get('.production-drawings__project').trigger('click')
    expect(restored.findAll('thead th').map(cell => cell.text())).toContain('品牌')
    expect(restored.findAll('thead th').slice(0, 3).map(cell => cell.text())).toEqual(['选择', '名称', '物料编码'])
    restored.unmount()
  })

  it('filters projects and release packages by publisher, division and project manager', async () => {
    const other = { ...current, projectId: 'other', projectCode: 'P-002', projectName: '其他项目',
      documentId: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', versionId: 'other-version',
      releasePackageId: 'other-package', releasePackageNumber: 'RP-3', publishedBy: 'li',
      division: '电气事业部', projectManager: 'manager-b', publishedAt: '2026-09-24T00:00:00Z' }
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([
      { ...current, publishedBy: 'wang', division: '机械事业部', projectManager: 'manager-a' },
      { ...old, publishedBy: 'li', division: '机械事业部', projectManager: 'manager-a' }, other,
    ])
    const wrapper = mount(ProductionDrawingCenter, {
      props: { token: 'token', canManage: false, canDownload: true },
      global: { provide: { [userDisplayNameKey as symbol]: (username?: string | null) => ({ wang: '王工', li: '李工', 'manager-a': '张经理', 'manager-b': '赵经理' }[username ?? ''] ?? username ?? '—') } },
    })
    await flushPromises()
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(2)
    await wrapper.get('input[aria-label="搜索生产图纸"]').setValue('P-002')
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(1)
    expect(wrapper.get('.production-drawings__project').text()).toContain('P-002')
    await wrapper.get('input[aria-label="搜索生产图纸"]').setValue('')
    await wrapper.get('input[aria-label="按发布日期筛选"]').setValue('2026-09-23')
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(1)
    expect(wrapper.get('.production-drawings__project').text()).toContain('P-001')
    await wrapper.get('input[aria-label="按发布日期筛选"]').setValue('')
    const userSelects = wrapper.findAllComponents({ name: 'ElSelect' })
    const [publisherSelect, managerSelect] = userSelects
    expect(publisherSelect.findAllComponents({ name: 'ElOption' }).find(option => option.props('value') === 'wang')?.props('label')).toBe('王工')
    expect(managerSelect.findAllComponents({ name: 'ElOption' }).find(option => option.props('value') === 'manager-a')?.props('label')).toBe('张经理')
    await wrapper.get('select[aria-label="按事业部筛选"]').setValue('机械事业部')
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(1)
    await wrapper.get('.production-drawings__project').trigger('click')
    expect(wrapper.findAll('.production-drawings__package')).toHaveLength(2)
    publisherSelect.vm.$emit('update:modelValue', 'li')
    await wrapper.vm.$nextTick()
    expect(wrapper.findAll('.production-drawings__package')).toHaveLength(1)
    expect(wrapper.get('.production-drawings__package').text()).toContain('RP-1')
    managerSelect.vm.$emit('update:modelValue', 'manager-b')
    await wrapper.vm.$nextTick()
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(0)
    wrapper.unmount()
  })

  it('shows only the current formal version by default and never offers an older PDF while conversion is pending', async () => {
    const list = vi.spyOn(api, 'listProductionDrawings').mockImplementation(async (_token, includeHistory) => includeHistory ? [current, old] : [current])
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    expect(list).toHaveBeenCalledWith('token', false, undefined, true)
    expect(wrapper.findAll('.production-drawings__project')).toHaveLength(1)
    expect(wrapper.findAll('tbody tr')).toHaveLength(0)
    await wrapper.get('.production-drawings__project').trigger('click')
    expect(wrapper.findAll('.production-drawings__package')).toHaveLength(1)
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    await wrapper.get('tbody tr').trigger('click')
    expect(wrapper.get('.production-drawings__actions button').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('PDF 待转换')
    await wrapper.get('input[type="checkbox"]').setValue(true)
    await flushPromises()
    expect(wrapper.findAll('.production-drawings__package')).toHaveLength(2)
    await wrapper.findAll('.production-drawings__package')[1].trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.text()).toContain('已被替代')
    wrapper.unmount()
  })

  it('同包同版次原件与副本分别扫码、勾选和下载', async () => {
    const releasePackageId = '12345678-1111-2222-3333-123456789abc'
    const deliveryId = '98765432-aaaa-bbbb-cccc-123456789abc'
    const qrContent = 'UPLM-BATCH|M-100|B|' + releasePackageId.replaceAll('-', '')
    const primary = { ...current, releasePackageId, qrContent, deliveryId: current.documentId, pdfReady: true }
    const copy = { ...primary, deliveryId, drawingNumber: 'COPY-2', materialCopyBomItemId: 'copy',
      qrContent: qrContent + '|' + deliveryId.replaceAll('-', '') }
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([primary, copy])
    const download = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue(undefined)
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    for (const item of [primary, copy]) {
      await wrapper.get('input[aria-label="扫描图纸二维码"]').setValue(item.qrContent)
      await wrapper.get('.production-drawings__filters form').trigger('submit')
      await flushPromises()
      expect(wrapper.findAll('tbody tr.is-selected')).toHaveLength(1)
      expect(wrapper.get('tbody tr.is-selected').text()).toContain(item.drawingNumber)
      await wrapper.get(`[aria-label="选择 ${item.drawingNumber} B"]`).setValue(true)
      expect(wrapper.findAll('tbody input:checked')).toHaveLength(1)
      await wrapper.findAll('button').find(button => button.text() === '下载PDF')!.trigger('click')
      await flushPromises()
      expect(download).toHaveBeenLastCalledWith('project', ['current'], 'Pdf', 'token', 'RP-2', expect.any(Function),
        [expect.objectContaining({ deliveryId: item.deliveryId })])
    }
    wrapper.unmount()
  })
  it('同一图号同一版次的副本扫码按发布包定位，旧码遇到多包提示核对', async () => {
    const id = '12345678-1111-2222-3333-123456789abc'
    const qrContent = 'UPLM-BATCH|M-100|B|' + id.replaceAll('-', '')
    const copy = { ...current, releasePackageId: id, releasePackageNumber: 'RP-COPY', qrContent, materialCopyBomItemId: 'copy' }
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([current, copy])
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('input[aria-label="扫描图纸二维码"]').setValue(qrContent)
    await wrapper.get('.production-drawings__filters form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('.production-drawings__package.is-selected').text()).toContain('RP-COPY')
    await wrapper.get('input[aria-label="扫描图纸二维码"]').setValue('UPLM-DRAWING|M-100|B|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa')
    await wrapper.get('.production-drawings__filters form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toContain('该二维码对应多份生产图纸')
    wrapper.unmount()
  })

  it('resolves a scanned model and revision to the immutable historical version', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockImplementation(async (_token, includeHistory) => includeHistory ? [current, old] : [current])
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('input[aria-label="扫描图纸二维码"]').setValue('UPLM-DRAWING|M-100|A|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa')
    await wrapper.get('.production-drawings__filters form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('.production-drawings__project').text()).toContain('P-001')
    expect(wrapper.get('.production-drawings__package.is-selected').text()).toContain('RP-1')
    expect(wrapper.get('.production-drawings__detail').text()).toContain('历史正式版，已被替代')
    expect(wrapper.get('.production-drawings__detail').text()).toContain('历史图面未校验')
    wrapper.unmount()
  })

  it('downloads selected formal STEP files as an archive and blocks pending PDFs', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, modelFiles: [{
      documentId: 'model-document', versionId: 'model-version', drawingNumber: 'M-100', name: '三维件', revision: 'A', stepReady: true,
    }] }])
    const download = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('.production-drawings__project').trigger('click')
    await wrapper.get('input[aria-label="全选本包图纸"]').setValue(true)
    await wrapper.findAll('.production-drawings__selection button')[0].trigger('click')
    await flushPromises()
    expect(download).toHaveBeenCalledWith('project', ['current'], 'Step', 'token', 'RP-2', expect.any(Function), [expect.objectContaining({ versionId: 'current', releasePackageId: 'package' })])
    await wrapper.findAll('.production-drawings__selection button')[1].trigger('click')
    expect(download).toHaveBeenCalledTimes(1)
    expect(wrapper.get('[role="alert"]').text()).toContain('PDF 待转换')
    wrapper.unmount()
  })

  it('shows pending STEP state and never falls back to the native SolidWorks source', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, modelFiles: [{
      documentId: 'model-document', versionId: 'model-version', drawingNumber: 'M-100', name: '三维件', revision: 'A', stepReady: false,
    }] }])
    const download = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('.production-drawings__project').trigger('click')
    expect(wrapper.get('tbody tr').text()).toContain('STEP待转换')
    await wrapper.get('input[aria-label="全选本包图纸"]').setValue(true)
    await wrapper.findAll('.production-drawings__selection button')[0].trigger('click')
    expect(download).not.toHaveBeenCalled()
    expect(wrapper.get('[role="alert"]').text()).toContain('不能用 SolidWorks 源文件替代')
    wrapper.unmount()
  })

  it('downloads the published model preview as STEP from the matching row', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, modelFiles: [{
      documentId: 'model-document', versionId: 'model-version', drawingNumber: 'M-100', name: '三维件', revision: 'A', stepReady: true,
    }] }])
    const download = vi.spyOn(api, 'downloadProductionDrawingFile').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises()
    await wrapper.get('.production-drawings__project').trigger('click')
    await wrapper.get('tbody tr').trigger('click')
    await wrapper.findAll('.production-drawings__actions button')[1].trigger('click')
    expect(download).toHaveBeenCalledWith(expect.objectContaining({ versionId: 'current' }), 'Step', 'token', expect.any(Function), expect.objectContaining({ documentId: 'model-document', versionId: 'model-version' }))
    wrapper.unmount()
  })
  it('places packages under the selected project and downloads STEP, PDF and full frozen BOM together', async () => {
    const ready = withQuantities({ ...current, pdfReady: true, modelFiles: [{ documentId: 'model', versionId: 'model-version', drawingNumber: 'M-100', name: '三维件', revision: 'B', stepReady: true }], bomItems: [{ id: 'bom', sequence: 1, drawingNumber: 'MAT-100', name: '零件', quantity: 2, unit: '个', revision: 'B', complete: true }] })
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([ready])
    const archive = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue(undefined)
    const generated = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue(undefined)
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    expect(wrapper.find('.production-drawings__projects .production-drawings__packages').exists()).toBe(true)
    expect(wrapper.find('.production-drawings__content .production-drawings__packages').exists()).toBe(false)
    await wrapper.findAll('button').find(button => button.text() === '下载本包')!.trigger('click'); await flushPromises()
    expect(archive.mock.calls.map(call => call[2])).toEqual(['Step', 'Pdf'])
    expect(archive.mock.calls.every(call => call[0] === 'project' && call[1].join() === 'current')).toBe(true)
    expect(generated).toHaveBeenCalledWith(expect.any(Blob), 'RP-2-本包BOM.xlsx')
    wrapper.unmount()
  })
  it('does not download a partial bundle when a same-package STEP is not ready', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, pdfReady: true }])
    const archive = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue(undefined)
    const generated = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue(undefined)
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '下载本包')!.trigger('click'); await flushPromises()
    expect(wrapper.text()).toContain('本包部分PDF或STEP尚未就绪')
    expect(archive).not.toHaveBeenCalled(); expect(generated).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('shows material-specific frozen totals and exports shared materials once without mixing units', async () => {
    const item: ProductionDrawingItem = { ...current, bomItems: [
      { id: 'part', sequence: 1, drawingNumber: 'MAT-100', name: '零件', quantity: 2, unit: '001', revision: 'B', complete: true },
      { id: 'box', sequence: 2, drawingNumber: 'MAT-100', name: '整盒', quantity: 1, unit: '004', revision: 'B', complete: true },
    ], bomQuantities: [
      { materialKey: 'MAT-100|001', sourceBomItemIds: ['part'], singleSetQuantity: 2, wholeSetMultiplier: 3, totalQuantity: 6, priorReleasedQuantity: 2, netIssueQuantity: 4 },
      { materialKey: 'MAT-100|004', sourceBomItemIds: ['box'], singleSetQuantity: 1, wholeSetMultiplier: 3, totalQuantity: 3, priorReleasedQuantity: 5, netIssueQuantity: 0 },
    ] }
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([item, { ...item, versionId: 'second', drawingNumber: 'D-101' }])
    const saved = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    expect(wrapper.get('tbody .production-drawings__column--quantity').text()).toBe('MAT-100：6 个；MAT-100：3 盒')
    expect(wrapper.get('tbody .production-drawings__column--quantityReference').text()).toBe('MAT-100：2 × 3 个；MAT-100：1 × 3 盒')
    expect(wrapper.get('tbody .production-drawings__column--netIssueQuantity').text()).toBe('MAT-100：4 个；MAT-100：0 盒')
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '下载BOM')!.trigger('click'); await flushPromises()
    const content = await new Promise<ArrayBuffer>(resolve => { const reader = new FileReader(); reader.onload = () => resolve(reader.result as ArrayBuffer); reader.readAsArrayBuffer(saved.mock.calls[0]![0]) })
    const { unzipSync, strFromU8 } = await import('three/examples/jsm/libs/fflate.module.js')
    const xml = strFromU8(unzipSync(new Uint8Array(content))['xl/worksheets/sheet1.xml']!)
    const rows = [...new DOMParser().parseFromString(xml, 'application/xml').querySelectorAll('row')].map(row => [...row.querySelectorAll('c')].map(cell => cell.textContent))
    const header = rows.find(row => row.includes('发布总量'))!
    const materials = rows.filter(row => row.includes('MAT-100'))
    expect(materials).toHaveLength(2)
    expect(materials.map(row => row[header.indexOf('发布总量')])).toEqual(['6', '3'])
    expect(materials.map(row => row[header.indexOf('已提前发布')])).toEqual(['2', '5'])
    expect(materials.map(row => row[header.indexOf('本次新增下发')])).toEqual(['4', '0'])
    expect(materials.every(row => row.includes('D-100、D-101'))).toBe(true)
    wrapper.unmount()
  })

  it('refuses to export raw single-set quantities when frozen quantity information is missing', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, bomItems: [{ id: 'bom', sequence: 1, drawingNumber: 'MAT-100', name: '零件', quantity: 2, unit: '个', revision: 'B', complete: true }] }])
    const saved = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '下载BOM')!.trigger('click'); await flushPromises()
    expect(saved).not.toHaveBeenCalled()
    expect(wrapper.get('[role="alert"]').text()).toContain('缺少发布包冻结的BOM数据')
    expect(wrapper.get('tbody .production-drawings__column--quantity').text()).toBe('—')
    wrapper.unmount()
  })

  it('shows the server obsolescence reason when cached drawings are no longer allowed for production', async () => {
    vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([{ ...current, pdfReady: true }])
    vi.spyOn(api, 'downloadProductionDrawingFile').mockRejectedValue(new api.PdmApiError('所选图纸已作废，禁止用于生产，请联系项目负责人。', 409))
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    await wrapper.get('[aria-label="下载 D-100 PDF"]').trigger('click'); await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toBe('所选图纸已作废，禁止用于生产，请联系项目负责人。')
    wrapper.unmount()
  })

  it.each(['下载BOM', '下载本包'])('rechecks cached drawings and blocks %s after obsolescence', async action => {
    const ready = withQuantities({ ...current, pdfReady: true,
      modelFiles: [{ documentId: 'model', versionId: 'model-version', drawingNumber: 'M-100', name: '三维件', revision: 'B', stepReady: true }],
      bomItems: [{ id: 'bom', sequence: 1, drawingNumber: 'MAT-100', name: '零件', quantity: 2, unit: '个', revision: 'B', complete: true }],
    })
    const list = vi.spyOn(api, 'listProductionDrawings').mockResolvedValue([ready])
    const generated = vi.spyOn(api, 'downloadGeneratedFile').mockResolvedValue()
    const archive = vi.spyOn(api, 'downloadProductionDrawingArchive').mockResolvedValue()
    const wrapper = mount(ProductionDrawingCenter, { props: { token: 'token', canManage: false, canDownload: true } })
    await flushPromises(); await wrapper.get('.production-drawings__project').trigger('click'); await flushPromises()
    await wrapper.get('[aria-label="全选本包图纸"]').setValue(true)
    list.mockResolvedValue([])
    await wrapper.findAll('button').find(button => button.text() === action)!.trigger('click'); await flushPromises()
    expect(list).toHaveBeenLastCalledWith('token', true, 'project')
    expect(wrapper.get('[role="alert"]').text()).toBe('所选图纸已作废、已删除或无法访问，不能导出生产BOM，请刷新列表。')
    expect(generated).not.toHaveBeenCalled()
    expect(archive).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})
