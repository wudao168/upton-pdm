import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessage } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshMaterialStockPlans, setMaterialStockContext } from '../src/materialStockPlans'
import ProcurementTracking from '../src/components/ProcurementTracking.vue'
import { downloadProcurementWorkbook } from '../src/procurementWorkbook'

vi.mock('../src/procurementWorkbook', () => ({ downloadProcurementWorkbook: vi.fn() }))

const api = vi.hoisted(() => ({
  getProjectExportMetadata: vi.fn(),
  getProjectProcurementTracking: vi.fn(),
  getManufacturingVersion: vi.fn(),
  listBom: vi.fn(),
  readLiveProcurementList: vi.fn(),
  listMaterialInventory: vi.fn(),
  readProcurementFiles: vi.fn(),
  readProcurementFileBlob: vi.fn(),
}))

vi.mock('../src/api', () => api)

describe('ProcurementTracking', () => {
  afterEach(() => setMaterialStockContext(''))
  it('已取消物料保留在备料中，请购状态优先于常备件并与筛选导出一致',async()=>{
    const base=await api.getProjectProcurementTracking()
    const canceled={...base.items[0],materialName:'已取消接头',quantity:0,isDemandCanceled:true,purchaseRequisitionStatus:'已核准',hasDeliveryDelay:false}
    api.getProjectProcurementTracking.mockResolvedValue({...base,items:[canceled,{...base.items[0],sequence:2,materialCode:'ACTIVE',materialName:'继续购买接头'}]})
    setMaterialStockContext('procurement-cancel-test')
    await refreshMaterialStockPlans(async()=>({enterpriseCode:'01',organizationCode:'7',items:[{enterpriseCode:'01',organizationCode:'7',materialCode:canceled.materialCode,isEffective:true,safetyStockQuantity:15,reorderQuantity:50,unitName:'个',syncedAt:'2026-11-04T08:00:00Z'}]}))
    const wrapper=mount(ProcurementTracking,{props:{projectId:'project-1',token:'token',username:'engineer'},global:{plugins:[ElementPlus]}})
    await flushPromises()
    const table=wrapper.get('.el-table__body-wrapper');expect(table.text()).toContain('已取消接头');expect(table.text()).toContain('已取消');expect(table.text()).toContain('继续购买接头')
    expect(table.find('[title*="需求已在BOM正式发布中取消"]').exists()).toBe(true)
    await wrapper.get('[aria-label="筛选请购状态"]').trigger('click');await flushPromises()
    const options=document.body.querySelector('[aria-label="请购状态多选项"]')??wrapper.element.querySelector('[aria-label="请购状态多选项"]')
    expect(options?.textContent).toContain('已取消')
    await wrapper.findAll('button').find(button=>button.text()==='导出 Excel')!.trigger('click');await flushPromises()
    const args=vi.mocked(downloadProcurementWorkbook).mock.calls[0]!,headers=args[1],row=args[2][0]!
    expect(row[headers.indexOf('请购状态')]).toBe('已取消');expect(row[headers.indexOf('数量')]).toBe(0)
    expect(row[headers.indexOf('购买数')]).toBe(4);expect(row[headers.indexOf('到货数')]).toBe(2)
    wrapper.unmount()
  })
  it('常备件替换两列采购状态，筛选和导出一致且不修改采购数量', async () => {
    const base = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, items: [{ ...base.items[0], purchaseRequisitionNumbers: [], purchaseOrderNumbers: [], purchaseRequisitionStatus: '未请购', purchaseOrderStatus: '未采购' }] })
    setMaterialStockContext('procurement-test')
    await refreshMaterialStockPlans(async () => ({ enterpriseCode: '01', organizationCode: '7', items: [{ enterpriseCode: '01', organizationCode: '7', materialCode: '01020000089', isEffective: true, safetyStockQuantity: 15, reorderQuantity: 50, unitName: '个', syncedAt: '2026-10-23T08:00:00Z' }] }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const table = wrapper.get('.el-table__body-wrapper')
    expect(table.text()).toContain('常备件')
    expect(table.findAll('.pdm-stocked-material-highlight').map(cell => cell.text())).toEqual(['01020000089'])
    expect(table.text()).not.toContain('未请购')
    expect(table.text()).not.toContain('未采购')
    expect(table.find('.is-procurement-missing').exists()).toBe(false)
    await wrapper.get('[aria-label="筛选请购状态"]').trigger('click'); await flushPromises()
    expect(wrapper.text()).toContain('常备件')
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click'); await flushPromises()
    const args = vi.mocked(downloadProcurementWorkbook).mock.calls[0]!, headers = args[1], row = args[2][0]!
    expect(row[headers.indexOf('请购状态')]).toBe('常备件')
    expect(row[headers.indexOf('采购状态')]).toBe('常备件')
    expect(row[headers.indexOf('购买数')]).toBe(4)
    expect(row[headers.indexOf('到货数')]).toBe(2)
    expect(base.items[0].purchaseRequisitionStatus).toBe('已核准')
    wrapper.unmount()
  })
  it('同一用户续期时只凭发布包和行号恢复新授权数据，切换用户时关闭制造明细', async () => {
    const base = await api.getProjectProcurementTracking()
    const snapshot = (supplier: string) => ({
      ...base, manufacturingVersion: supplier,
      items: [{ ...base.items[0], bomKind: '非标件', manufacturing: {
        releasePackageId: 'release', lineId: 'line', status: '外协待交货', assignedQuantity: 10, qualifiedQuantity: 0,
        batches: [{id:'lot', route:'External', quantity:10, status:'外协待交货', supplier, qualifiedQuantity:0, history:[]}]
      }}]
    })
    api.getProjectProcurementTracking.mockResolvedValue(snapshot('原批次供应商'))
    const wrapper = mount(ProcurementTracking, { props: {projectId:'project-1',username:'engineer',token:'first'},
      global:{plugins:[ElementPlus],stubs:{teleport:true}} })
    await flushPromises()
    await wrapper.get('[aria-label="查看接头制造明细"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('.procurement-manufacturing-batch').text()).toContain('原批次供应商')
    let resolve!: (data: ReturnType<typeof snapshot>) => void
    api.getProjectProcurementTracking.mockReturnValueOnce(new Promise(done => { resolve = done }))
    await wrapper.setProps({token:'renewal'})
    expect(wrapper.find('.procurement-manufacturing-batch').exists()).toBe(false)
    resolve(snapshot('同步后的供应商'))
    await flushPromises()
    expect(wrapper.get('.procurement-manufacturing-batch').text()).toContain('同步后的供应商')
    await wrapper.setProps({username:'other',token:'other'})
    await flushPromises()
    expect(wrapper.find('.procurement-manufacturing-batch').exists()).toBe(false)
    wrapper.unmount()
  })
  it('备料版本未变时只查版本，网络中断后保留上次数据并自动恢复，权限失效后清空',async()=>{
    const base=await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockClear().mockResolvedValue({...base, manufacturingVersion:'old'})
    api.getManufacturingVersion.mockReset().mockResolvedValue({manufacturingVersion:'old'})
    const wrapper=mount(ProcurementTracking,{props:{projectId:'project-1',token:'token',username:'engineer'},global:{plugins:[ElementPlus]}})
    const check=async()=>{window.dispatchEvent(new Event('online'));await flushPromises()}
    try {
      await flushPromises()
      await check()
      expect(api.getManufacturingVersion).toHaveBeenCalledWith('project-1','token',expect.any(AbortSignal))
      expect(api.getProjectProcurementTracking).toHaveBeenCalledTimes(1)
      api.getManufacturingVersion.mockRejectedValueOnce(new Error('network'))
      await check()
      expect(wrapper.text()).toContain('制造进度暂未同步')
      expect(wrapper.text()).toContain('接头')
      api.getManufacturingVersion.mockResolvedValue({manufacturingVersion:'new'})
      api.getProjectProcurementTracking.mockResolvedValue({...base, manufacturingVersion:'new',items:[{...base.items[0],materialName:'更新后的物料'}]})
      await check()
      expect(wrapper.text()).toContain('更新后的物料')
      expect(wrapper.text()).not.toContain('制造进度暂未同步')
      expect(api.listBom).toHaveBeenCalledTimes(3)
      api.getManufacturingVersion.mockRejectedValueOnce({status:403})
      await check()
      expect(wrapper.text()).toContain('项目或查看权限已变化')
      expect(wrapper.text()).not.toContain('更新后的物料')
    } finally { wrapper.unmount() }
  })

  it('跨项目切换时丢弃迟到的制造结果，重叠的刷新信号只触发一次请求',async()=>{
    const base=await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockClear().mockResolvedValue({...base, manufacturingVersion:'old'})
    api.getManufacturingVersion.mockReset().mockResolvedValue({manufacturingVersion:'new'})
    const wrapper=mount(ProcurementTracking,{props:{projectId:'project-1',token:'token',username:'engineer'},global:{plugins:[ElementPlus]}})
    try {
      await flushPromises()
      let release!:(result:unknown)=>void
      api.getProjectProcurementTracking.mockImplementationOnce(()=>new Promise(resolve=>{release=resolve}))
      window.dispatchEvent(new Event('online'))
      window.dispatchEvent(new Event('focus'))
      await flushPromises()
      expect(api.getManufacturingVersion).toHaveBeenCalledTimes(1)
      api.getProjectProcurementTracking.mockResolvedValue({...base, projectId:'next', manufacturingVersion:'updated', items:[{...base.items[0],materialName:'新项目配件'}]})
      await wrapper.setProps({projectId:'next'})
      await flushPromises()
      release({...base, manufacturingVersion:'new'})
      await flushPromises()
      expect(wrapper.text()).toContain('新项目配件')
      expect(wrapper.text()).not.toContain('接头')
    } finally { wrapper.unmount() }
  })

  beforeEach(() => {
    vi.clearAllMocks()
    api.getProjectExportMetadata.mockResolvedValue({title:'清单',company:'公司',scope:'当前项目',versionLabel:'版本',version:'V1',exportedAt:'2026-10-14T09:00:00+08:00',exportedBy:'工程师',fields:[]})
    window.localStorage.clear()
    api.listMaterialInventory.mockReset().mockResolvedValue({ items: [], total: 0, lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z' })
    api.listBom.mockReset().mockResolvedValue([])
    api.readProcurementFiles.mockReset().mockResolvedValue([])
    api.getProjectProcurementTracking.mockResolvedValue({
      projectId: 'project-1', projectCode: 'P701911', subprojectCode: 'P701911-1', hasPublishedBom: true,
      lastSuccessfulRefreshAt: '2026-09-07T01:02:03Z', lastRefreshError: null,
      items: [{
        sequence: 1, projectCode: 'P701911', subprojectCode: 'P701911-1', materialCode: '01020000089',
        materialName: '接头', specification: 'HG-10-16MM', remark: '标准件', brand: 'UPTON', quantity: 4,
        bomKind: '标准件', releasePackageNumber: 'REL-001', purchaseRequisitionNumbers: ['PR2601130042'],
        purchaseRequisitionStatus: '已核准', purchaseRequisitionDeliveryDate: '2026-01-20T00:00:00Z',
        purchaseRequisitionCreatedAt: '2026-01-12T09:30:00+08:00', buyerName: '孟丹',
        purchaseOrderNumbers: ['PO2601130099'], purchaseOrderStatus: '执行中', purchaseQuantity: 4,
        arrivedQuantity: 2, purchaseRemark: '分批到货', purchaseDeliveryDate: '2026-01-25T00:00:00Z',
        latestDeliveryDate: '2026-01-28T00:00:00Z', requestedQuantity: 4, approvedQuantity: 4,
        details: [{ kind: '采购', documentNumber: 'PO2601130099', lineNumber: 10, lineStatus: '执行中',
          rawLineStatus: 3, isCanceled: false, quantity: 4, arrivedQuantity: 2, remark: '分批到货',
          deliveryDate: '2026-01-25T00:00:00Z', latestDeliveryDate: '2026-01-28T00:00:00Z', matchKind: '源请购行' }],
      }],
    })
    api.readLiveProcurementList.mockReset()
  })

  it('列设置可添加图纸附件，采购只读已发布文件并保留个人设置', async () => {
    const base = await api.getProjectProcurementTracking()
    const files = ['Drawing2D','Model3D','Document'].map((kind,index) => ({ id: `file-${index}`, materialId: 'material', kind, fileName: ['采购图纸.pdf','采购模型.step','技术协议.pdf'][index]!, versionNumber: kind === 'Document' ? 0 : 1, fileLength: 10, sha256: 'A'.repeat(64), uploadedBy: '标准化', uploadedAt: '', source: '标准物料', purpose: kind === 'Document' ? '技术协议' : '图纸' }))
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, items: [{ ...base.items[0], files }] })
    api.readProcurementFiles.mockResolvedValue(files)
    api.listBom.mockResolvedValue([{ drawingNumber: base.items[0].materialCode, files: [{ ...files[0], id: 'latest-only', fileName: '未发布新版.pdf', versionNumber: 2 }] }])
    const options = { props: { projectId: 'project-1', token: 'token', username: 'buyer' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } }
    let wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    expect(wrapper.findAll('.el-table__header-wrapper th').map(th => th.text())).not.toContain('图纸附件')
    await wrapper.findAll('button').find(button => button.text() === '列设置')!.trigger('click'); await flushPromises()
    const option = wrapper.findAll('.procurement-tracking__column-list label').find(label => label.text() === '图纸附件')!
    await option.get('input').setValue(true)
    await wrapper.findAll('button').find(button => button.text() === '保存')!.trigger('click'); await flushPromises()
    expect(wrapper.findAll('.el-table__header-wrapper th').map(th => th.text())).toContain('图纸附件')
    await wrapper.get('[aria-label="01020000089 · 图纸附件"]').trigger('click'); await flushPromises()
    expect(api.readProcurementFiles).toHaveBeenCalledWith('project-1', '01020000089', 'token')
    const dialog = wrapper.findComponent({ name: 'BomFilesDialog' })
    expect(dialog.text()).toContain('采购图纸.pdf')
    expect(dialog.text()).toContain('3D模型')
    expect(dialog.text()).toContain('技术协议')
    expect(dialog.text()).not.toContain('未发布新版.pdf')
    expect(dialog.find('input[type=file]').exists()).toBe(false)
    expect(dialog.findAll('button').some(button => ['移除','采用当前启用版本及资料'].includes(button.text()))).toBe(false)
    expect(window.localStorage.getItem('upton-plm:procurement-columns:buyer')).toContain('files')
    wrapper.unmount()
    wrapper = mount(ProcurementTracking, options); await flushPromises()
    expect(wrapper.findAll('.el-table__header-wrapper th').map(th => th.text())).toContain('图纸附件')
    wrapper.unmount()
  })

  it('备料补显当前BOM附件时明确说明来源且保持只读', async () => {
    const base = await api.getProjectProcurementTracking()
    const file = { id: 'supplement', materialId: 'material', kind: 'Drawing2D', fileName: '补充图纸.pdf', versionNumber: 1, fileLength: 10, sha256: 'A'.repeat(64), uploadedBy: '标准化', uploadedAt: '', source: '标准物料', purpose: '图纸' }
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, items: [{ ...base.items[0], files: [file], filesFromCurrentBom: true }] })
    api.readProcurementFiles.mockResolvedValue([file])
    localStorage.setItem('upton-pdm:procurement-columns:buyer', JSON.stringify({ version: 4, visible: ['materialCode', 'files'] }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'buyer' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    await flushPromises()
    await wrapper.get('[aria-label="01020000089 · 图纸附件"]').trigger('click'); await flushPromises()
    const dialog = wrapper.findComponent({ name: 'BomFilesDialog' })
    expect(dialog.text()).toContain('当前BOM补充附件')
    expect(dialog.text()).toContain('原发布快照保持不变')
    expect(dialog.text()).toContain('补充图纸.pdf')
    expect(dialog.text()).toContain('V01')
    expect(dialog.find('input[type=file]').exists()).toBe(false)
    expect(dialog.findAll('button').some(button => ['移除', '采用当前启用版本及资料'].includes(button.text()))).toBe(false)
    wrapper.unmount()
  })

  it('非标件仅查询制造数据，批次可展开，导出合格领用口径且刷新不访问U9C',async()=>{
    const base=await api.getProjectProcurementTracking()
    const movement={id:'move',requestId:'req',lotId:'lot',kind:'QualityReceived',quantity:8,actor:'worker',occurredAt:'2026-10-21T10:00:00+08:00',note:'分批交检'}
    const manufacturing={releasePackageId:'release',lineId:'line',revision:'A',publishedAt:'2026-10-20T10:00:00+08:00',receivedAt:'2026-10-21T09:00:00+08:00',status:'质检',assignedQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,responsible:'制造负责人',suppliers:'外协厂',requiredOn:'2026-10-24',forecastOn:'2026-10-26',qualifiedAt:'2026-10-21',issuedAt:'2026-10-21',batches:[{id:'lot',route:'External',quantity:10,status:'质检',supplier:'外协厂',assignee:'制造负责人',promisedOn:'2026-10-26',deliveredQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,history:[movement]}]}
    api.getProjectProcurementTracking.mockResolvedValue({...base,manufacturingReadAt:'2026-10-22T10:00:00+08:00',items:[{...base.items[0],bomKind:'非标件',quantity:10,manufacturing,purchaseQuantity:999,arrivedQuantity:999,purchaseOrderNumbers:[],purchaseRequisitionNumbers:[],warehouseMovements:[]}]})
    const wrapper=mount(ProcurementTracking,{props:{projectId:'project-1',token:'token',username:'engineer'},global:{plugins:[ElementPlus],stubs:{teleport:true}}});await flushPromises()
    expect(api.listMaterialInventory).not.toHaveBeenCalled()
    const originalHeaders=['库存','请购状态','请购日期','PO','采购状态','采购员','购买数','到货数','采购备注','预计交期','入库日期','入库数','出库日期','出库数']
    const headersBefore=wrapper.findAll('.el-table__header-wrapper th').map(h=>h.text())
    expect(headersBefore).toEqual(expect.arrayContaining(originalHeaders))
    expect(headersBefore.some(label=>/[／/]/.test(label))).toBe(false)
    expect(wrapper.get('[aria-label="筛选请购状态"]').text()).toBe('全部请购状态')
    expect(wrapper.get('[aria-label="筛选采购状态"]').text()).toBe('全部采购状态')
    expect(wrapper.get('[aria-label="筛选采购员"]').text()).toBe('全部采购员')
    expect(wrapper.find('[title="非标件显示已交检数量，尚不代表检验合格。"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('齐套进度');expect(wrapper.text()).not.toContain('无PO')
    await wrapper.get('[aria-label="查看接头制造明细"]').trigger('click');await flushPromises()
    expect(wrapper.text()).toContain('外协厂');expect(wrapper.text()).toContain('分批交检');expect(wrapper.text()).toContain('质检收料')
    await wrapper.findAll('button').find(b=>b.text()==='导出 Excel')!.trigger('click');await flushPromises()
    const args=vi.mocked(downloadProcurementWorkbook).mock.calls[0]!,headers=args[1],values=args[2][0]!
    expect(headers).toEqual(expect.arrayContaining(originalHeaders))
    expect(headers.some(label=>/[／/]/.test(label))).toBe(false)
    expect(values[headers.indexOf('到货数')]).toBe(8);expect(values[headers.indexOf('入库数')]).toBe(5)
    expect(values[headers.indexOf('库存')]).toBe(3);expect(values[headers.indexOf('出库数')]).toBe(2)
    await wrapper.get('.procurement-tracking__actions > button').trigger('click');await flushPromises()
    expect(api.readLiveProcurementList).not.toHaveBeenCalled();expect(api.listMaterialInventory).not.toHaveBeenCalled()
    const nonStandard={...base.items[0],bomKind:'非标件',quantity:10,manufacturing:{ ...manufacturing, issuedQuantity: 3 },purchaseQuantity:999,arrivedQuantity:999,warehouseMovements:[]}
    api.getProjectProcurementTracking.mockResolvedValue({...base,items:[base.items[0],nonStandard]})
    await wrapper.get('.procurement-tracking__actions > button').trigger('click');await flushPromises()
    expect(wrapper.findAll('.el-table__body tbody tr')).toHaveLength(1)
    expect(wrapper.findAll('.el-table__header-wrapper th').map(h=>h.text())).toEqual(expect.arrayContaining(originalHeaders))
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('非标件');await flushPromises()
    expect(wrapper.findAll('.el-table__header-wrapper th').map(h=>h.text())).toEqual(headersBefore)
    await wrapper.findAll('button').find(b=>b.text()==='列设置')!.trigger('click');await flushPromises()
    const settings=wrapper.get('.procurement-tracking__column-list')
    expect(settings.text()).toContain('PR');expect(settings.text()).toContain('采购员')
    expect(settings.text()).not.toContain('／');expect(settings.text()).not.toContain('制造负责人')
    wrapper.unmount()
  })

  it('使用当前BOM影响属性覆盖已发布备料快照且不改变其他字段', async () => {
    api.listBom.mockImplementation(async (_projectId: string, kind: string) => kind === 'Standard' ? [{
      drawingNumber: '01020000089', impactStage: 'Assembly', name: '当前名称', quantity: 99,
    }] : [])
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()

    const row = wrapper.get('.el-table__body tbody tr')
    expect(row.text()).toContain('装配')
    expect(row.text()).toContain('接头')
    expect(row.text()).toContain('4')
    expect(api.listBom).toHaveBeenCalledTimes(3)
    wrapper.unmount()
  })

  it('统计按有效需求行计算齐套率，购买数到齐但不足需求不能计齐套', async () => {
    const base = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockResolvedValue({
      ...base,
      items: [
        base.items[0],
        {
          ...base.items[0], sequence: 2, materialCode: '01021000019', materialName: '气缸',
          impactStage: 'Assembly', assemblyStartDate: '2026-01-10T00:00:00Z',
          purchaseQuantity: 2, arrivedQuantity: 2, isFullyReceived: true, latestDeliveryDate: '2026-01-30T00:00:00Z',
        },
      ],
    })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()

    const cards = wrapper.findAll('.procurement-stats-card')
    expect(cards).toHaveLength(4)
    expect(cards[0].text()).toContain('齐套进度')
    // 第二行虽已买齐2件，但需求为4件，两行都未齐套。
    expect(cards[0].text()).toContain('0%')
    expect(cards[0].attributes('data-metric')).toBe('ready')
    expect(cards[0].classes()).toContain('is-warning')
    expect(cards.map(card => card.get('.procurement-stats-card__value').text())).toEqual(['0%', '1', '2', '1'])
    expect(cards[2].text()).toContain('已超期 2 项')
    expect(cards[2].text()).toContain('晚于需求 2 项')
    wrapper.unmount()
  })

  it('混合BOM统计和卡片筛选共用需求范围，待确认单列显示', async () => {
    const base = await api.getProjectProcurementTracking()
    const purchased = { ...base.items[0], quantity: 4, arrivedQuantity: 4, impactStage: 'Assembly', assemblyStartDate: '2000-01-01' }
    const manufacturing = { receivedAt: null, assignedQuantity: 0, submittedQuantity: 100, qualifiedQuantity: 1, forecastOn: '2000-01-03', requiredOn: '2000-01-01', batches: [] }
    const manufactured = { ...purchased, sequence: 2, materialName: '制造底板', bomKind: '非标件', manufacturing, arrivedQuantity: 999 }
    const electrical = { ...purchased, sequence: 3, materialName: '采购电机', bomKind: '电气件', quantity: 10, purchaseQuantity: 0, arrivedQuantity: 0, purchaseOrderNumbers: [], purchaseRequisitionNumbers: [], latestDeliveryDate: null, purchaseDeliveryDate: null }
    const commissioning = { ...purchased, sequence: 4, materialName: '调试轴承', arrivedQuantity: 2, impactStage: 'Commissioning', commissioningStartDate: '2099-01-02', latestDeliveryDate: '2099-01-03', purchaseRequisitionDeliveryDate: '2099-01-01' }
    const overdueOnly = { ...purchased, sequence: 5, materialName: '逾期接头', arrivedQuantity: 2, impactStage: null, latestDeliveryDate: '2000-01-03', purchaseRequisitionDeliveryDate: '2000-01-04' }
    const qualified = { ...manufactured, sequence: 6, materialName: '合格支架', arrivedQuantity: 0, manufacturing: { ...manufacturing, qualifiedQuantity: 4 } }
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, items: [purchased, manufactured, electrical, commissioning, overdueOnly, qualified, { ...purchased, quantity: 0 }, { ...manufactured, isWarehouseMovementRow: true }, { ...electrical, isDemandCanceled: true }] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const labels = () => wrapper.findAll('.procurement-stats-card__label').map(card => card.text())
    const values = () => wrapper.findAll('.procurement-stats-card__value').map(card => card.text())
    const names = ['齐套进度', '节点缺料风险', '交期异常', '待落实物料']
    const card = (key: string) => wrapper.get(`[data-metric="${key}"]`)
    const main = (key: string) => card(key).get('.procurement-stats-card__action')
    const detailFilter = (key: string, label: string) => card(key).get(`button[aria-label^="筛选${label} "]`)
    const riskFilter = (label: string) => detailFilter('risk', label)
    const rows = () => wrapper.findAll('.el-table__body tbody tr')
    expect(labels()).toEqual(names)
    expect(values()).toEqual(['33.3%', '2', '3', '2'])
    await detailFilter('ready', '已齐套').trigger('click')
    expect(rows()).toHaveLength(2)
    expect(rows()[0].text()).toContain('接头')
    expect(rows()[1].text()).toContain('合格支架')
    await detailFilter('ready', '未齐套').trigger('click')
    expect(rows()).toHaveLength(4)
    expect(rows().some(row => row.text().includes('合格支架'))).toBe(false)
    await main('ready').trigger('click')
    expect(main('ready').attributes('aria-pressed')).toBe('true')
    expect(rows()).toHaveLength(6)
    await main('ready').trigger('click')
    expect(rows()).toHaveLength(6)
    expect(card('risk').text()).toContain('待确认 1 项')
    // 未接收且未分配只计一行；交检数、采购快照999均不算制造齐套。
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('非标件')
    expect(labels()).toEqual(names)
    expect(values()).toEqual(['50%', '1', '1', '1'])
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('标准件')
    expect(labels()).toEqual(names)
    expect(values()).toEqual(['33.3%', '1', '2', '0'])
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('电气件')
    expect(labels()).toEqual(names)
    expect(values()).toEqual(['0%', '待确认', '0', '1'])
    await riskFilter('待确认').trigger('click')
    expect(rows()).toHaveLength(1)
    expect(rows()[0].text()).toContain('采购电机')
    expect(rows()[0].get('[title="缺少交期"]').text()).toBe('待确认')
    expect((wrapper.get('select[aria-label="筛选物料分类"]').element as HTMLSelectElement).value).toBe('电气件')
    await riskFilter('待确认').trigger('click')
    expect(riskFilter('待确认').attributes('aria-pressed')).toBe('false')
    await wrapper.get('select[aria-label="筛选物料分类"]').setValue('')
    await wrapper.get('input[placeholder="搜索料号、名称、型号"]').setValue('不存在')
    expect(values()).toEqual(['33.3%', '2', '3', '2'])
    expect(rows()).toHaveLength(0)
    const requests = api.getProjectProcurementTracking.mock.calls.length
    for (const [label, material] of [['装配', '制造底板'], ['调试', '调试轴承'], ['待确认', '采购电机']]) {
      await riskFilter(label).trigger('click')
      expect(riskFilter(label).attributes('aria-pressed')).toBe('true')
      expect(main('risk').attributes('aria-pressed')).toBe('false')
      expect(rows()).toHaveLength(1)
      expect(rows()[0].text()).toContain(material)
    }
    await main('risk').trigger('click')
    expect(rows()).toHaveLength(3)
    expect(riskFilter('待确认').attributes('aria-pressed')).toBe('false')
    for (const [key, label, materials] of [
      ['exception', '已超期', ['制造底板', '逾期接头']],
      ['exception', '晚于需求', ['制造底板', '调试轴承']],
      ['pending', '采购', ['采购电机']],
      ['pending', '制造', ['制造底板']],
    ] as const) {
      const button = detailFilter(key, label)
      expect(button.text()).toBe(`${label} ${materials.length} 项`)
      await button.trigger('click')
      expect(button.attributes('aria-pressed')).toBe('true')
      expect(main(key).attributes('aria-pressed')).toBe('false')
      expect(rows()).toHaveLength(materials.length)
      materials.forEach((material, index) => expect(rows()[index].text()).toContain(material))
    }
    await detailFilter('pending', '制造').trigger('click')
    expect(detailFilter('pending', '制造').attributes('aria-pressed')).toBe('false')
    await main('exception').trigger('click')
    expect(rows()).toHaveLength(3)
    await main('pending').trigger('click')
    expect(rows()).toHaveLength(2)
    expect(card('pending').text()).toContain('采购 1 项')
    expect(card('pending').text()).toContain('制造 1 项')
    expect(api.getProjectProcurementTracking).toHaveBeenCalledTimes(requests)
    wrapper.unmount()
  })

  it('库存右侧显示项目计划主任务的装配、调试日期', async () => {
    const result = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockResolvedValue({
      ...result,
      items: [{ ...result.items[0], assemblyStartDate: '2026-09-20', commissioningStartDate: null }],
    })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()

    const headers = wrapper.findAll('.el-table__header th').map(header => header.text())
    expect(headers.indexOf('装配日期')).toBe(headers.indexOf('库存') + 1)
    expect(headers.indexOf('调试日期')).toBe(headers.indexOf('库存') + 2)
    const cells = wrapper.get('.el-table__body tbody tr').findAll('td')
    expect(cells[headers.indexOf('装配日期')].text()).toBe(new Date('2026-09-20').toLocaleDateString('zh-CN'))
    expect(cells[headers.indexOf('调试日期')].text()).toBe('—')
    wrapper.unmount()
  })

  it('导出文件优先用子项目号，日期按中国时区且流水刷新保留、次日重置', async () => {
    const date = vi.spyOn(Date.prototype, 'toLocaleDateString').mockReturnValue('2026-09-09')
    const options = { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } }
    let wrapper = mount(ProcurementTracking, options)
    const exportFile = async () => {
      await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
      await flushPromises()
      return vi.mocked(downloadProcurementWorkbook).mock.calls.at(-1)![0]
    }
    try {
      await flushPromises()
      expect(await exportFile()).toBe('P701911-1_物料状态清单_20260909_01.xlsx')
      expect(await exportFile()).toBe('P701911-1_物料状态清单_20260909_02.xlsx')
      wrapper.unmount()
      wrapper = mount(ProcurementTracking, options)
      await flushPromises()
      expect(await exportFile()).toBe('P701911-1_物料状态清单_20260909_03.xlsx')
      date.mockReturnValue('2026-09-10')
      expect(await exportFile()).toBe('P701911-1_物料状态清单_20260910_01.xlsx')
      expect(date).toHaveBeenCalledWith('sv-SE', { timeZone: 'Asia/Shanghai' })
      const result = await api.getProjectProcurementTracking()
      api.getProjectProcurementTracking.mockResolvedValue({ ...result, subprojectCode: null })
      await wrapper.setProps({ projectId: 'main-project' })
      await flushPromises()
      expect(await exportFile()).toBe('P701911_物料状态清单_20260910_01.xlsx')
    } finally { wrapper.unmount(); date.mockRestore() }
  })

  it('关键词支持料号、名称、型号，五项筛选组合且采购员可匹配合并姓名', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [
      { ...first, materialCode: '00123', materialName: '接头', specification: 'HG-10', buyerName: '孟丹；张永珊' },
      { ...first, sequence: 2, materialCode: '00456', materialName: '气缸', specification: 'ABC-20', brand: 'FESTO', purchaseRequisitionStatus: '开立', purchaseOrderStatus: '未采购', buyerName: '孙云启' },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const rows = () => wrapper.findAll('.el-table__body tbody tr')
    for (const keyword of [' 00123 ', '接头', 'hg-10']) {
      await wrapper.get('[aria-label="搜索料号、名称、型号"]').setValue(keyword)
      expect(rows()).toHaveLength(1)
      expect(rows()[0].text()).toContain('00123')
    }
    await wrapper.get('[aria-label="搜索料号、名称、型号"]').setValue('')
    const setMultiFilter = async (label: string, values: string[]) => {
      await wrapper.get(`[aria-label="筛选${label}"]`).trigger('click')
      await flushPromises()
      const options = Array.from(document.querySelectorAll<HTMLInputElement>(`[aria-label="${label}多选项"] input`))
      for (const option of options) if (values.includes(option.value) !== option.checked) option.click()
      await flushPromises()
      await wrapper.get(`[aria-label="筛选${label}"]`).trigger('click')
    }
    await wrapper.get('[aria-label="筛选品牌"]').setValue('UPTON')
    await setMultiFilter('请购状态', ['已核准'])
    await setMultiFilter('采购状态', ['执行中'])
    await setMultiFilter('采购员', ['张永珊'])
    expect(rows()).toHaveLength(1)
    expect(rows()[0].text()).toContain('00123')
    await wrapper.get('[aria-label="筛选品牌"]').setValue(' upt ')
    expect(rows()).toHaveLength(1)
    expect(rows()[0].text()).toContain('00123')
    await wrapper.get('[aria-label="筛选品牌"]').setValue('FESTO')
    expect(rows()).toHaveLength(0)
    expect(wrapper.text()).toContain('没有符合筛选条件的记录')
    expect(wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="筛选品牌"]').setValue('')
    await setMultiFilter('请购状态', ['已核准', '开立'])
    await setMultiFilter('采购状态', ['执行中', '未采购'])
    await setMultiFilter('采购员', ['张永珊', '孙云启'])
    expect(wrapper.get('[aria-label="筛选采购员"]').text()).toBe('张永珊、孙云启')
    expect(rows()).toHaveLength(2)
    await wrapper.findAll('button').find(button => button.text() === '重置筛选')!.trigger('click')
    expect(rows()).toHaveLength(2)
    expect(wrapper.get('[aria-label="筛选请购状态"]').text()).toContain('全部请购状态')
    expect(wrapper.get('[aria-label="筛选采购状态"]').text()).toContain('全部采购状态')
    expect(wrapper.get('[aria-label="筛选采购员"]').text()).toContain('全部采购员')
    expect(api.readLiveProcurementList).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('品牌后可按标准件、非标件、电气件筛选，兼容中英文类别值且重置生效', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [
      { ...first, sequence: 1, materialCode: 'STD-CN', bomKind: '标准件' },
      { ...first, sequence: 2, materialCode: 'NONSTD-EN', bomKind: 'NonStandard' },
      { ...first, sequence: 3, materialCode: 'ELEC-CN', bomKind: '电气件' },
      { ...first, sequence: 4, materialCode: 'MIXED', bomKind: '标准件、Electrical' },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const codes = () => wrapper.findAll('.el-table__body tbody tr').map(row => row.findAll('td')[1].text())
    const kind = wrapper.get('[aria-label="筛选物料分类"]')
    expect(kind.element.closest('label')?.previousElementSibling?.tagName).toBe('DATALIST')
    await kind.setValue('标准件')
    expect(codes()).toEqual(['STD-CN', 'MIXED'])
    await kind.setValue('非标件')
    expect(codes()).toEqual(['NONSTD-EN'])
    await kind.setValue('电气件')
    expect(codes()).toEqual(['ELEC-CN', 'MIXED'])
    await wrapper.findAll('button').find(button => button.text() === '重置筛选')!.trigger('click')
    expect((kind.element as HTMLSelectElement).value).toBe('')
    expect(codes()).toEqual(['STD-CN', 'NONSTD-EN', 'ELEC-CN', 'MIXED'])
    wrapper.unmount()
  })

  it('材料出库和杂发共用两列、独立两行，保留日期数量来源且导出不重复采购数量', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    const movementRow = { ...first, quantity: null, requestedQuantity: null, approvedQuantity: null,
      isWarehouseMovementRow: true, purchaseRequisitionStatus: '', purchaseOrderStatus: '', purchaseOrderNumbers: [],
      purchaseQuantity: 0, arrivedQuantity: 0 }
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [first,
      { ...movementRow, sequence: 2, warehouseMovements: [{ kind: 'ISSUE', documentNumber: 'CRKD-1', lineNumber: 10, date: '2026-09-09T03:28:38Z', quantity: 2, unit: '个' }] },
      { ...movementRow, sequence: 3, warehouseMovements: [{ kind: 'MISC', documentNumber: 'Mis1', lineNumber: 10, date: '2026-09-07T16:00:00Z', quantity: 1, unit: '盒' }] },
      { ...movementRow, sequence: 4, warehouseMovements: [{ kind: 'RCV', documentNumber: 'RCV1', lineNumber: 10, date: '2026-09-08T01:30:00Z', quantity: 5, unit: '个' }] },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const headers = wrapper.find('.el-table__header-wrapper').findAll('th .cell').map(cell => cell.text())
    expect(headers.filter(label => label === '出库日期')).toHaveLength(1)
    expect(headers).not.toContain('杂发日期')
    const rows = wrapper.findAll('.el-table__body tbody tr')
    expect(rows).toHaveLength(4)
    const cell = (row: number, label: string) => rows[row].findAll('td')[headers.indexOf(label)]
    expect(cell(1, '出库日期').text()).toBe('2026/9/9')
    expect(cell(1, '出库数').text()).toBe('2')
    expect(cell(1, '出库日期').get('span').attributes('title')).toContain('材料出库单·确认日期：CRKD-1')
    expect(cell(2, '出库日期').text()).toBe('2026/9/8')
    expect(cell(2, '出库数').text()).toBe('1')
    expect(cell(2, '出库日期').get('span').attributes('title')).toContain('杂发单·日期：Mis1')
    expect(cell(3, '入库日期').text()).toBe('2026/9/8')
    expect(cell(3, '入库数').text()).toBe('5')
    expect(cell(3, '出库日期').text()).toBe('—')
    expect(cell(1, '购买数').text()).toBe('—')
    expect(cell(2, '到货数').text()).toBe('—')
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    await flushPromises()
    const [, exportHeaders, exportRows] = vi.mocked(downloadProcurementWorkbook).mock.calls[0]
    expect(exportRows).toHaveLength(4)
    expect(exportRows[1][exportHeaders.indexOf('出库日期')]).toBe('2026/9/9')
    expect(exportRows[3][exportHeaders.indexOf('入库日期')]).toBe('2026/9/8')
    expect(exportRows[3][exportHeaders.indexOf('入库数')]).toBe(5)
    expect(exportRows[1][exportHeaders.indexOf('出库数')]).toBe(2)
    expect(exportRows[2][exportHeaders.indexOf('出库数')]).toBe(1)
    expect(exportRows[2][exportHeaders.indexOf('购买数')]).toBe('—')
    wrapper.unmount()
  })

  it('超期筛选沿用后端逐单判定，缺失交期不判超期且不重复计算数量', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [
      { ...first, sequence: 1, hasDeliveryDelay: false },
      { ...first, sequence: 2, hasDeliveryDelay: true, purchaseDeliveryDate: '2026-01-01', quantity: null },
      { ...first, sequence: 3, hasDeliveryDelay: undefined },
      { ...first, sequence: 4, hasDeliveryDelay: undefined, purchaseRequisitionDeliveryDate: null },
      { ...first, sequence: 5, hasDeliveryDelay: undefined, purchaseDeliveryDate: null },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.get('.procurement-tracking__delay-filter input').setValue(true)
    const rows = wrapper.findAll('.el-table__body tbody tr')
    expect(rows.map(row => row.find('td').text())).toEqual(['2', '3'])
    expect(rows[0].findAll('td')[7].text()).toBe('—')
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('共 2 条（全部 5 条）')
    wrapper.unmount()
  })

  it('未入库、未出库按当前行是否存在对应仓库记录筛选，下拉单选支持交集且可重置', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [
      { ...first, sequence: 1, warehouseMovements: [] },
      { ...first, sequence: 2, warehouseMovements: [{ kind: 'RCV', documentNumber: 'RCV1', lineNumber: 10, date: '2026-09-08T01:30:00Z', quantity: 4, unit: '个' }] },
      { ...first, sequence: 3, warehouseMovements: [{ kind: 'ISSUE', documentNumber: 'OUT1', lineNumber: 10, date: '2026-09-09T01:30:00Z', quantity: 4, unit: '个' }] },
      { ...first, sequence: 4, warehouseMovements: [
        { kind: 'RCV', documentNumber: 'RCV2', lineNumber: 10, date: '2026-09-08T01:30:00Z', quantity: 4, unit: '个' },
        { kind: 'MISC', documentNumber: 'MIS1', lineNumber: 10, date: '2026-09-09T01:30:00Z', quantity: 4, unit: '个' },
      ] },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const sequences = () => wrapper.findAll('.el-table__body tbody tr').map(row => row.find('td').text())
    const movement = wrapper.get<HTMLSelectElement>('select[aria-label="筛选出入库状态"]')
    await movement.setValue('unreceived')
    await flushPromises()
    expect(sequences()).toEqual(['1', '3'])
    await movement.setValue('both')
    await flushPromises()
    expect(sequences()).toEqual(['1'])
    await movement.setValue('unissued')
    await flushPromises()
    expect(sequences()).toEqual(['1', '2'])
    await wrapper.findAll('button').find(button => button.text() === '重置筛选')!.trigger('click')
    expect(sequences()).toEqual(['1', '2', '3', '4'])
    expect(movement.element.value).toBe('')
    wrapper.unmount()
  })

  it('默认保持原始顺序且移除关键物料筛选', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: [
      { ...first, sequence: 1, materialCode: 'NONE', impactStage: undefined },
      { ...first, sequence: 2, materialCode: 'DEBUG', impactStage: 'Commissioning' },
      { ...first, sequence: 3, materialCode: 'ASSEMBLY', impactStage: 'Assembly' },
    ] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const materialCodes = () => wrapper.findAll('.el-table__body tbody tr').map(row => row.findAll('td')[1].text())
    expect(materialCodes()).toEqual(['NONE', 'DEBUG', 'ASSEMBLY'])
    expect(wrapper.find('[aria-label="只看关键物料"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('筛选回首页，导出全部匹配记录并保留排序，切换项目清空条件', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items: Array.from({ length: 121 }, (_, i) => ({
      ...first, sequence: i + 1, materialCode: 'M-' + i, brand: i < 61 ? 'UPTON' : 'FESTO',
      latestDeliveryDate: i === 60 ? '2026-01-01' : first.latestDeliveryDate,
    })) })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    await wrapper.get('[aria-label="筛选品牌"]').setValue('UPTON')
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('1 / 2')
    wrapper.findComponent({ name: 'ElTable' }).vm.$emit('sort-change', { prop: 'latestDeliveryDate', order: 'ascending' })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    await flushPromises()
    const [, headers, rows] = vi.mocked(downloadProcurementWorkbook).mock.calls[0]
    expect(rows).toHaveLength(61)
    expect(rows[0][headers.indexOf('物料编码')]).toBe('M-60')
    expect(rows.every(row => row[headers.indexOf('品牌')] === 'UPTON')).toBe(true)
    await wrapper.setProps({ projectId: 'project-2' })
    await flushPromises()
    expect((wrapper.get('[aria-label="筛选品牌"]').element as HTMLInputElement).value).toBe('')
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('共 121 条')
    wrapper.unmount()
  }, 10_000)

  it('默认每页50条，翻页不重编序号，切换条数或项目回首页且筛选后限制页码', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    const items = Array.from({ length: 121 }, (_, i) => ({ ...first, sequence: i + 1, materialCode: `M-${i + 1}` }))
    api.getProjectProcurementTracking.mockResolvedValue({ ...result, items })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const rows = () => wrapper.findAll('.el-table__body tbody tr')
    expect(rows()).toHaveLength(50)
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('共 121 条')
    expect(wrapper.get('[aria-label="备料明细上一页"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    expect(rows()).toHaveLength(50)
    expect(rows()[0].find('td').text()).toBe('51')
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    expect(rows()).toHaveLength(21)
    expect(rows()[0].find('td').text()).toBe('101')
    expect(wrapper.get('[aria-label="备料明细下一页"]').attributes('disabled')).toBeDefined()
    await wrapper.get('[aria-label="备料明细每页条数"]').setValue('100')
    expect(rows()).toHaveLength(100)
    expect(rows()[0].find('td').text()).toBe('1')
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    await wrapper.setProps({ projectId: 'project-2' })
    await flushPromises()
    expect(rows()[0].find('td').text()).toBe('1')
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    wrapper.findComponent({ name: 'ElTable' }).vm.$emit('sort-change', { prop: 'purchaseDeliveryDate', order: 'ascending' })
    await flushPromises()
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('1 / 2')
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    await wrapper.get('[aria-label="搜索料号、名称、型号"]').setValue(items[0].materialCode)
    await vi.waitFor(() => expect(rows().length).toBeLessThan(100), { timeout: 4000 })
    expect(wrapper.get('[aria-label="备料明细分页"]').text()).toContain('1 / 1')
    wrapper.unmount()
  }, 20000)

  it('按确认顺序显示默认列和发布后的PR、PO状态', async () => {
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    const headers = wrapper.find('.el-table__header-wrapper').findAll('th .cell').map(item => item.text().trim()).filter(Boolean)
    expect(headers).toEqual([
      '序号', '物料编码', '物料名称', '关键', '型号', '备注', '品牌', '数量', '库存',
      '装配日期', '调试日期',
      '请购状态', '请购日期', '需求日期', 'PO', '采购状态', '采购员', '购买数',
      '到货数', '采购备注', '预计交期', '最新交期',
      '入库日期', '入库数', '出库日期', '出库数',
    ])
    expect(wrapper.text()).toContain('01020000089')
    expect(wrapper.text()).not.toContain('PR2601130042')
    expect(wrapper.text()).toContain('PO2601130099')
    expect(wrapper.text()).toContain('采购及出入库快照：')
    expect(wrapper.text()).toContain('2026/1/12')
    expect(wrapper.text()).toContain('孟丹')
    expect(wrapper.get('.procurement-tracking__heading').element.firstElementChild?.classList.contains('procurement-tracking__filters')).toBe(true)
    expect(wrapper.findAll('.procurement-tracking__actions > button').map(button => button.text())).toEqual(['同步'])
    const moreActions = wrapper.get('.procurement-tracking__actions .pdm-more-actions')
    expect(moreActions.get('summary').text()).toBe('更多操作')
    expect(moreActions.findAll('button').map(button => button.text())).toEqual(['列设置', '库存设置', '导出 Excel'])
    expect(wrapper.get('.procurement-tracking__heading').element.lastElementChild?.classList.contains('procurement-tracking__actions')).toBe(true)
    expect(wrapper.get('[aria-label="采购跟踪筛选"]').element.nextElementSibling).toBe(wrapper.get('.procurement-tracking__actions').element)
    const pagination = wrapper.get('[aria-label="备料明细分页"]')
    expect(pagination.element.firstElementChild).toBe(wrapper.get('.procurement-tracking__updated').element)
    expect(pagination.get('.procurement-tracking__updated').text()).toContain('采购及出入库快照：2026/9/7')
    expect(pagination.get('.procurement-tracking__updated').element.nextElementSibling?.textContent).toBe('共 1 条')
    expect(wrapper.findAll('.procurement-tracking__delay-filter').map(label => label.text())).toEqual(['延期'])
    expect(wrapper.get('[aria-label="筛选品牌"]').attributes('list')).toBe('procurement-brands-project-1')
    expect(wrapper.get('[aria-label="筛选物料分类"]').findAll('option').map(option => option.text())).toEqual(['全部分类', '标准件', '非标件', '电气件'])
    expect(wrapper.get('[aria-label="筛选物料分类"]').element.parentElement?.classList.contains('procurement-tracking__kind-filter')).toBe(true)
    expect(wrapper.get('.procurement-tracking__kind-filter').element.previousElementSibling?.tagName).toBe('DATALIST')
    expect(wrapper.get('datalist option').attributes('value')).toBe('UPTON')
    expect(wrapper.find('.procurement-tracking__heading h2').exists()).toBe(false)
    expect(wrapper.find('.procurement-tracking__heading p').exists()).toBe(false)
    expect(wrapper.find('.el-table__expand-icon').exists()).toBe(false)
    expect(wrapper.find('.procurement-tracking__details').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('价格')
    expect(wrapper.text()).not.toContain('税额')
  })

  it('日期、数量、状态和标识列使用指定固定宽度，其他列保持自适应', async () => {
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const column = (prop: string) => wrapper.findAllComponents({ name: 'ElTableColumn' }).find(item => item.props('prop') === prop)!
    for (const prop of ['purchaseRequisitionCreatedAt', 'purchaseRequisitionDeliveryDate', 'purchaseDeliveryDate', 'latestDeliveryDate', 'receiptDate', 'issueDate']) expect(column(prop).props('width')).toBe(70)
    for (const prop of ['quantity', 'inventoryQuantity', 'purchaseQuantity', 'arrivedQuantity', 'receiptQuantity', 'issueQuantity']) expect(column(prop).props('width')).toBe(40)
    for (const prop of ['purchaseRequisitionStatus', 'purchaseOrderStatus']) expect(column(prop).props('width')).toBe(60)
    expect(column('sequence').props('width')).toBe(40)
    expect(column('materialCode').props('width')).toBe(85)
    expect(column('materialName').props('width')).toBe(120)
    expect(column('buyerName').props('width')).toBe(50)
    expect(column('buyerName').props('minWidth')).toBeFalsy()
    wrapper.unmount()
  })

  it('导出全部分页记录，遵循固定列顺序及排序，补齐库存且保留数值', async () => {
    const result = await api.getProjectProcurementTracking()
    result.items = Array.from({ length: 61 }, (_, i) => ({ ...result.items[0], sequence: i + 1, materialCode: `0102000${i.toString().padStart(4, '0')}`, latestDeliveryDate: i === 60 ? '2026-01-01' : '2026-02-01' }))
    api.getProjectProcurementTracking.mockResolvedValue(result)
    const keys = ['materialCode', 'inventoryQuantity', 'quantity', 'latestDeliveryDate', 'purchaseRequisitionCreatedAt', 'buyerName']
    localStorage.setItem('upton-pdm:procurement-columns:engineer', JSON.stringify({ version: 3, order: keys, visible: keys }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenCalledTimes(50)
    wrapper.findComponent({ name: 'ElTable' }).vm.$emit('sort-change', { prop: 'latestDeliveryDate', order: 'ascending' })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenCalledTimes(61)
    expect(downloadProcurementWorkbook).toHaveBeenCalledTimes(1)
    const [filename, headers, rows] = vi.mocked(downloadProcurementWorkbook).mock.calls[0]
    expect(filename).toMatch(/^P701911-1_物料状态清单_\d{8}_01\.xlsx$/)
    expect(headers).toEqual(['物料编码', '数量', '库存', '请购日期', '采购员', '最新交期'])
    expect(rows).toHaveLength(61)
    expect(rows[0]).toEqual(['01020000060', 4, 0, '2026/1/12', '孟丹', '2026/1/1'])
    wrapper.unmount()
  })

  it('空记录禁用导出；库存失败不导出误导性空值', async () => {
    api.listMaterialInventory.mockRejectedValue(new Error('库存快照已变化'))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const button = () => wrapper.findAll('button').find(button => button.text() === '导出 Excel')!
    await button().trigger('click')
    await flushPromises()
    expect(downloadProcurementWorkbook).not.toHaveBeenCalled()
    api.getProjectProcurementTracking.mockResolvedValue({ items: [], hasPublishedBom: false })
    await wrapper.setProps({ projectId: 'empty' })
    await flushPromises()
    expect(button().attributes('disabled')).toBeDefined()
    wrapper.unmount()
  })

  it('等待库存期间切换项目则取消旧项目导出', async () => {
    let resolveStock!: (value: unknown) => void
    api.listMaterialInventory.mockImplementation(() => new Promise(resolve => { resolveStock = resolve }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    api.getProjectProcurementTracking.mockResolvedValue({ items: [], hasPublishedBom: false })
    await wrapper.setProps({ projectId: 'empty' })
    resolveStock({ items: [], total: 0, lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z' })
    await flushPromises()
    expect(downloadProcurementWorkbook).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('同料号多个PR批次保留分行，延续行不重复显示总量，单元格按显示日期着色', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    result.items = [first, { ...first, sequence: 2, quantity: null, requestedQuantity: null, approvedQuantity: null,
      purchaseOrderNumbers: ['PO2'], hasDeliveryDelay: true,
      purchaseDeliveryDate: '2026-09-10', purchaseRequisitionDeliveryDate: '2026-09-20' }]
    api.getProjectProcurementTracking.mockResolvedValue(result)
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const rows = wrapper.findAll('.el-table__body tbody tr')
    expect(rows).toHaveLength(2)
    expect(rows[0].findAll('td')[7].text()).toBe('4')
    expect(rows[1].findAll('td')[7].text()).toBe('—')
    expect(rows[1].findAll('td')[14].text()).toBe('PO2')
    expect(rows[1].findAll('td')[20].classes()).not.toContain('is-delivery-delay')
    wrapper.unmount()
  })

  it('五个标识列保留全文及溢出提示并按比例自适应列宽', async () => {
    const visible = ['sequence', 'projectCode', 'subprojectCode', 'materialCode', 'materialName', 'impactStage', 'specification']
    localStorage.setItem('upton-pdm:procurement-columns:engineer', JSON.stringify({ version: 4, visible }))
    const result = await api.getProjectProcurementTracking()
    Object.assign(result.items[0], {
      projectCode: 'P700005', subprojectCode: 'P700005-3', materialCode: '01020000087',
      materialName: '内六角圆柱头螺钉 M4x18（加长完整名称验证）',
      specification: 'SDBT-MSB-1L-PU-K-0.3-M8-超长型号完整显示验证',
    })
    api.getProjectProcurementTracking.mockResolvedValue(result)
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const allCells = wrapper.findAll('.el-table__body tbody tr:first-child td .cell')
    const cells = [allCells[1], allCells[2], allCells[3], allCells[4], allCells[6]]
    expect(cells.map(cell => cell.text())).toEqual([
      result.items[0].projectCode, result.items[0].subprojectCode, result.items[0].materialCode,
      result.items[0].materialName, result.items[0].specification,
    ])
    expect(cells.every(cell => cell.classes().includes('el-tooltip'))).toBe(true)
    expect(cells.every(cell => cell.get('span').attributes('title') === cell.text())).toBe(true)
    const columns = wrapper.findAll('.el-table__body colgroup col')
    expect(columns.slice(1, 4).map(column => Number(column.attributes('width')))).toEqual([70, 70, 85])
    expect(Number(columns[4].attributes('width'))).toBe(120)
    expect(Number(columns[6].attributes('width'))).toBe(104)
    wrapper.unmount()
  })

  it.each(['purchaseRequisitionDeliveryDate', 'purchaseDeliveryDate', 'latestDeliveryDate'] as const)('%s按日期排序，空日期始终置后，取消恢复原顺序', async prop => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    result.items = [
      { ...first, sequence: 1, [prop]: '2026-10-01' },
      { ...first, sequence: 2, [prop]: null },
      { ...first, sequence: 3, [prop]: '2026-02-01' },
    ]
    api.getProjectProcurementTracking.mockResolvedValue(result)
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    expect(wrapper.findAll('th.is-sortable')).toHaveLength(3)
    const table = wrapper.findComponent({ name: 'ElTable' })
    const sequences = () => wrapper.findAll('.el-table__body tbody tr').map(row => row.find('td').text())
    for (const [order, expected] of [['ascending', ['3', '1', '2']], ['descending', ['1', '3', '2']], [null, ['1', '2', '3']]] as const) {
      table.vm.$emit('sort-change', { prop, order })
      await flushPromises()
      expect(sequences()).toEqual(expected)
    }
    expect(result.items.map((item: { sequence: number }) => item.sequence)).toEqual([1, 2, 3])
    wrapper.unmount()
  })

  it('项目号、子项目号和PR默认隐藏，手动开启后保存偏好，恢复默认后重新隐藏', async () => {
    const options = {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus], stubs: { teleport: true } },
    }
    let wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().trim() === '列设置')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('.procurement-tracking__settings-note').text()).toContain('选择显示列')
    await wrapper.get('button[aria-label="上移项目号"]').trigger('click')
    const optionalLabels = ['项目号', '子项目号', 'PR']
    const headerText = () => wrapper.find('.el-table__header-wrapper').text()
    for (const label of optionalLabels) {
      const checkbox = wrapper.findAll('.procurement-tracking__column-list label').find(item => item.text() === label)!.find('input')
      expect((checkbox.element as HTMLInputElement).checked).toBe(false)
      await checkbox.setValue(true)
    }
    await wrapper.findAll('button').find(button => button.text().trim() === '保存')!.trigger('click')
    await flushPromises()
    for (const label of optionalLabels) expect(headerText()).toContain(label)
    const savedColumns = JSON.parse(window.localStorage.getItem('upton-plm:procurement-columns:engineer')!)
    expect(savedColumns.visible).toEqual(expect.arrayContaining(['projectCode', 'subprojectCode', 'purchaseRequisitionNumbers']))
    expect(savedColumns).toEqual(expect.objectContaining({ version: 6 }))
    expect(savedColumns.order.slice(0, 2)).toEqual(['projectCode', 'sequence'])
    expect(wrapper.findAll('.el-table__header-wrapper th').slice(0, 2).map(th => th.text())).toEqual(['项目号', '序号'])
    wrapper.unmount()
    wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    for (const label of optionalLabels) expect(headerText()).toContain(label)
    await wrapper.findAll('button').find(button => button.text().trim() === '列设置')!.trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().trim() === '恢复默认')!.trigger('click')
    await flushPromises()
    await wrapper.findAll('button').find(button => button.text().trim() === '保存')!.trigger('click')
    await flushPromises()
    for (const label of optionalLabels) expect(headerText()).not.toContain(label)
    expect(wrapper.find('.el-table__header-wrapper th').text()).toBe('序号')
    wrapper.unmount()
  })

  it('常备件已有单据时按单据列显示、筛选和导出', async () => {
    const base = await api.getProjectProcurementTracking()
    setMaterialStockContext('procurement-stock-with-documents')
    await refreshMaterialStockPlans(async () => ({ enterpriseCode: '01', organizationCode: '7', items: [{ enterpriseCode: '01', organizationCode: '7', materialCode: base.items[0].materialCode, isEffective: true, safetyStockQuantity: 15, reorderQuantity: 50, unitName: '个', syncedAt: '2026-10-23T08:00:00Z' }] }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const table = wrapper.get('.el-table__body-wrapper')
    expect(table.text()).toContain('已核准')
    expect(table.text()).toContain('执行中')
    await wrapper.get('[aria-label="筛选采购状态"]').trigger('click')
    await flushPromises()
    const options = document.body.querySelector('[aria-label="采购状态多选项"]') ?? wrapper.element.querySelector('[aria-label="采购状态多选项"]')
    expect(options?.textContent).toContain('执行中')
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    await flushPromises()
    const args = vi.mocked(downloadProcurementWorkbook).mock.calls[0]!, headers = args[1], row = args[2][0]!
    expect(row[headers.indexOf('请购状态')]).toBe('已核准')
    expect(row[headers.indexOf('采购状态')]).toBe('执行中')
    wrapper.unmount()
  })

  it.each([
    [{ procurementSyncStatus: 'Running' }, '后台正在同步'],
    [{ procurementSyncStatus: 'Interrupted', lastRefreshError: '采购刷新已中断或超时。' }, '已中断或超时'],
    [{ procurementSyncStatus: 'Failed', lastRefreshError: '未切换快照。' }, '未切换快照'],
    [{ snapshotPredatesRelease: true }, '早于本项目最近一次采购物料发布'],
    [{ lastSuccessfulRefreshAt: null }, '暂无完整采购快照'],
  ] as const)('采购同步异常或数据过旧时明确提示，不能误报刷新成功 %s', async (state, hint) => {
    const base = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, ...state })
    const success = vi.spyOn(ElMessage, 'success')
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    api.readLiveProcurementList.mockRejectedValueOnce(new Error('U9C 清单查询超时，已保留当前数据。'))
    await wrapper.get('.procurement-tracking__actions > button').trigger('click')
    await flushPromises()
    expect(wrapper.get('.el-alert').text()).toContain(hint)
    expect(wrapper.get('.el-alert').text()).toContain('出入库')
    expect(success).not.toHaveBeenCalled()
    success.mockRestore()
    wrapper.unmount()
  })

  it('实时同步只传当前项目筛选后的料号，包含其他分页并保留未选物料', async () => {
    const base = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockClear()
    const selected = Array.from({ length: 51 }, (_, index) => ({
      ...base.items[0], materialCode: `A-${index}`, materialName: '筛选物料', sequence: index + 1,
    }))
    const outside = { ...base.items[0], materialCode: 'B-0', materialName: '清单外原名称', sequence: 52 }
    api.getProjectProcurementTracking.mockResolvedValue({ ...base, items: [...selected, outside] })
    api.readLiveProcurementList.mockResolvedValueOnce({
      ...base, items: [...selected.map(row => ({ ...row, materialName: '筛选物料新名称' })), { ...outside, materialName: '清单外错误值' }],
    })
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const search = wrapper.get('[aria-label="搜索料号、名称、型号"]')
    await search.setValue('筛选物料')
    await wrapper.get('.procurement-tracking__actions > button').trigger('click')
    await flushPromises()
    expect(api.readLiveProcurementList).toHaveBeenCalledWith('project-1', 'token', selected.map(row => row.materialCode), expect.any(AbortSignal))
    expect(api.getProjectProcurementTracking.mock.calls).toEqual([['project-1', 'token']])
    expect(api.listBom.mock.calls).toHaveLength(3)
    await wrapper.get('[aria-label="备料明细下一页"]').trigger('click')
    expect(wrapper.get('.el-table__body-wrapper').text()).toContain('筛选物料新名称')
    await search.setValue('清单外')
    expect(wrapper.get('.el-table__body-wrapper').text()).toContain('清单外原名称')
    wrapper.unmount()
  })

  it('备料实时同步沿用已有库存查询结果，空清单禁止发请求', async () => {
    const result = await api.getProjectProcurementTracking()
    api.getProjectProcurementTracking.mockClear()
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    api.readLiveProcurementList.mockResolvedValueOnce(result)
    const sync = wrapper.get('.procurement-tracking__actions > button')
    await sync.trigger('click')
    await flushPromises()
    expect(api.listMaterialInventory.mock.calls.map(([query]) => query.materialCode)).toEqual(['01020000089'])
    await wrapper.get('[aria-label="搜索料号、名称、型号"]').setValue('无匹配物料')
    expect(sync.attributes('disabled')).toBeDefined()
    await sync.trigger('click')
    expect(api.readLiveProcurementList).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })

  it.each([false, true])('空数据只显示一条提示（已发布BOM：%s）', async hasPublishedBom => {
    api.getProjectProcurementTracking.mockResolvedValue({ hasPublishedBom, items: [] })
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const readiness = wrapper.get('[data-metric="ready"]')
    expect(readiness.classes()).not.toContain('is-success')
    expect(readiness.get('.procurement-stats-card__value').text()).toBe('—')
    expect(wrapper.findAll('.procurement-tracking__empty-tip')).toHaveLength(1)
    expect(wrapper.find('.el-table__empty-block').text()).toBe(hasPublishedBom
      ? '暂无采购跟踪数据'
      : '当前项目尚无已发布的标准件、非标件或电气件BOM，发布后将自动进入采购跟踪。')
    wrapper.unmount()
  })

  it.each([
    ['2026-09-08T00:00:00', '2026-09-07T00:00:00', true],
    ['2026-09-07T23:00:00', '2026-09-07T01:00:00', false],
    ['2026-09-06', '2026-09-07', false],
    [null, '2026-09-07', false],
    ['2026-09-08', null, false],
    ['invalid', '2026-09-07', false],
    ['2026-09-08', 'invalid', false],
  ])('仅预计交期晚于需求日期时标记该单元格（%s / %s）', async (expected, requested, delayed) => {
    const result = await api.getProjectProcurementTracking()
    result.items[0].purchaseDeliveryDate = expected
    result.items[0].purchaseRequisitionDeliveryDate = requested
    api.getProjectProcurementTracking.mockResolvedValue(result)
    const wrapper = mount(ProcurementTracking, {
      props: { projectId: 'project-1', token: 'token', username: 'engineer' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const cells = wrapper.findAll('.el-table__body tbody tr:first-child td')
    const headers = wrapper.findAll('.el-table__header-wrapper th').map(cell => cell.text().trim())
    expect(cells[headers.indexOf('预计交期')].classes().includes('is-delivery-delay')).toBe(delayed)
    expect(wrapper.findAll('td.is-delivery-delay')).toHaveLength(delayed ? 1 : 0)
    wrapper.unmount()
  })
  it.each([
    ['2026-09-09', '2026-09-12', '2026-09-13', 0, true, true],
    ['2026-09-09', '2026-09-12', '2026-09-08', 0, true, false],
    ['2026-09-09', '2026-09-12', '2026-09-11', 0, true, false],
    ['2026-09-09', '2026-09-12', '2026-09-12', 0, true, false],
    ['2026-09-09', '2026-09-07', '2026-09-08', 0, false, false],
    ['2026-09-09', '2026-09-12', '2026-09-13', 2, true, true],
    ['2026-09-09', '2026-09-12', '2026-09-13', 4, false, false],
    ['2026-09-09', '2026-09-12', '2026-09-13', 5, false, false],
    ['2026-09-09', null, '2026-09-13', 0, false, false],
    [null, '2026-09-12', '2026-09-13', 0, false, false],
    ['2026-09-09', '2026-09-12', 'invalid', 0, true, false],
  ])('按需求、预计和最新日期着色，实际全部入库才消除提示（%s/%s/%s/%s）', async (required, expected, latest, received, expectedRed, latestRed) => {
    const result = await api.getProjectProcurementTracking()
    Object.assign(result.items[0], { purchaseRequisitionDeliveryDate: required, purchaseDeliveryDate: expected,
      latestDeliveryDate: latest, arrivedQuantity: 4, hasDeliveryDelay: true,
      warehouseMovements: [{ kind: 'RCV', documentNumber: 'RCV1', lineNumber: 10, date: '2026-09-09', quantity: received }] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const cells = wrapper.findAll('.el-table__body tbody tr:first-child td')
    const headers = wrapper.findAll('.el-table__header-wrapper th').map(cell => cell.text().trim())
    expect(cells[headers.indexOf('预计交期')].classes().includes('is-delivery-delay')).toBe(expectedRed)
    expect(cells[headers.indexOf('最新交期')].classes().includes('is-delivery-delay')).toBe(latestRed)
    expect(wrapper.findAll('th').some(cell => cell.text() === '需求日期')).toBe(true)
    wrapper.unmount()
  })

  it.each([[false, 'TRANSFER'], [true, 'TRANSFER'], [false, 'STOCKIN'], [true, 'STOCKIN']] as const)('库存入库按服务端去重汇总结果决定全部完成（%s，%s）', async (complete, kind) => {
    const result = await api.getProjectProcurementTracking()
    Object.assign(result.items[0], { isFullyReceived: complete,
      warehouseMovements: [{ kind, lineId: '1002912015526560', documentNumber: 'Tra2026090001', lineNumber: 10,
        date: '2026-09-08T16:00:00Z', quantity: 1, unit: '个' }] })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const cells = wrapper.findAll('.el-table__body tbody tr:first-child td')
    expect(wrapper.findAll('.el-table__body tbody tr:first-child td.is-delivery-delay')).toHaveLength(complete ? 0 : 2)
    expect(cells.map(cell => cell.text())).toContain('2026/9/9')
    const hint = wrapper.findAll('[title]').find(node => node.attributes('title')?.includes('Tra2026090001'))
    expect(hint?.attributes('title')).toContain(kind === 'TRANSFER' ? '形态转换·转换后·日期' : '库存领用·视同入库·确认日期')
    expect(hint?.text()).not.toContain('个')
    const receiptCells = wrapper.findAll('.procurement-tracking__movement').filter(node => node.attributes('title')?.includes('Tra2026090001'))
    expect(receiptCells).toHaveLength(2)
    expect(receiptCells.every(node => node.classes().includes(kind === 'TRANSFER' ? 'is-transfer' : 'is-stockin'))).toBe(true)
    await wrapper.findAll('button').find(button => button.text() === '导出 Excel')!.trigger('click')
    await flushPromises()
    const exported = vi.mocked(downloadProcurementWorkbook).mock.calls.at(-1)
    expect(exported?.[2][0][exported[1].indexOf('入库数')]).toBe(1)
    expect(exported?.[2][0][exported[1].indexOf('入库日期')]).toBe('2026/9/9')
    wrapper.unmount()
  })

  it('累计同批次分次入库，重复收货不累加、其他采购批次和出库不用于取消红色', async () => {
    const result = await api.getProjectProcurementTracking()
    const first = result.items[0]
    const receipt = { kind: 'RCV', documentNumber: 'RCV1', lineNumber: 10, date: '2026-09-09', quantity: 2 }
    result.items = [
      { ...first, warehouseMovements: [receipt] },
      { ...first, sequence: 2, purchaseQuantity: 0, isWarehouseMovementRow: true, warehouseMovements: [receipt] },
      { ...first, sequence: 3, purchaseOrderNumbers: ['PO2'], details: [{ ...first.details[0], documentNumber: 'PO2' }],
        warehouseMovements: [{ ...receipt, documentNumber: 'RCV2', quantity: 20 }, { ...receipt, kind: 'ISSUE', quantity: 20 }] },
    ]
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const red = () => wrapper.findAll('.el-table__body tbody tr:first-child td.is-delivery-delay')
    expect(red()).toHaveLength(2)
    result.items[1].warehouseMovements = [{ ...receipt, documentNumber: 'RCV3' }]
    await wrapper.setProps({ projectId: 'reloaded' })
    await flushPromises()
    expect(red()).toHaveLength(0)
    wrapper.unmount()
  })
  it('库存逐页合计含负库存，同料号不同采购批次只查询一次', async () => {
    const result = await api.getProjectProcurementTracking()
    result.items.push({ ...result.items[0], sequence: 2, quantity: null })
    api.listMaterialInventory.mockImplementation(async ({ page }) => ({
      items: [{ materialCode: '01020000089', warehouseName: '2号常备仓', stockQuantity: page === 1 ? 8.5 : -2 }], total: 2,
      lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z',
    }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('.el-table__body tbody tr').map(row => row.findAll('td')[8].text())).toEqual(['6.5', '6.5'])
    expect(api.listMaterialInventory).toHaveBeenCalledTimes(2)
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith({ materialCode: '01020000089', positiveStockOnly: false, page: 2, pageSize: 200 }, 'token')
    expect(wrapper.findAll('.el-table__body tbody tr')[0].findAll('td')[8].get('span').attributes('title')).toContain('不可重复累加')
    wrapper.unmount()
  })

  it.each(['zero', 'missing', 'failure', 'partial'])('库存状态%s不把未知或不完整结果显示为零', async state => {
    if (state === 'missing') api.listMaterialInventory.mockResolvedValue({ items: [], total: 0 })
    if (state === 'failure') api.listMaterialInventory.mockRejectedValue(new Error('无权查询'))
    if (state === 'partial') api.listMaterialInventory.mockResolvedValue({ items: [], total: 1 })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('.el-table__body tbody tr')[0].findAll('td')[8].text()).toBe(state === 'zero' ? '0' : '—')
    wrapper.unmount()
  })

  it('旧列设置自动在数量后加入库存，用户隐藏后不再自动开启', async () => {
    const key = 'upton-pdm:procurement-columns:engineer'
    window.localStorage.setItem(key, JSON.stringify({ order: ['materialCode', 'quantity', 'brand'], visible: ['materialCode', 'quantity', 'brand'] }))
    const options = { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } }
    let wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    const headers = () => wrapper.findAll('th .cell').map(cell => cell.text().trim())
    expect(headers()).toEqual(['物料编码', '关键', '品牌', '数量', '库存', '装配日期', '调试日期', '请购日期', '采购员', '入库日期', '入库数', '出库日期', '出库数'])
    wrapper.unmount()
    window.localStorage.setItem(key, JSON.stringify({ version: 3, order: ['materialCode', 'quantity', 'inventoryQuantity', 'brand', 'impactStage', 'assemblyStartDate', 'commissioningStartDate', 'purchaseRequisitionCreatedAt', 'buyerName', 'receiptDate', 'receiptQuantity', 'issueDate', 'issueQuantity'], visible: ['materialCode', 'quantity', 'brand'] }))
    wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    expect(headers()).toEqual(['物料编码', '品牌', '数量'])
    wrapper.unmount()
  })

  it('切换项目后忽略上一项目未完成的库存响应', async () => {
    let finish!: (value: unknown) => void
    api.listMaterialInventory.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.setProps({ projectId: 'project-2' })
    await flushPromises()
    finish({ items: [{ materialCode: '01020000089', stockQuantity: 999 }], total: 1, lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z' })
    await flushPromises()
    expect(wrapper.findAll('.el-table__body tbody tr')[0].findAll('td')[8].text()).toBe('0')
    wrapper.unmount()
  })

  it('库存设置默认全选，取消不影响库存，保存勾选后更新并按账号记忆', async () => {
    api.listMaterialInventory.mockResolvedValue({ items: [
      { materialCode: '01020000089', warehouseName: '2号常备仓', stockQuantity: 10 },
      { materialCode: '01020000089', warehouseName: '昆山应急仓', stockQuantity: 3 },
    ], total: 2, warehouseNames: ['2号项目仓', '零成本呆滞仓', '2号常备仓', '项目退料仓', '昆山应急仓', '机加工仓库'], lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z' })
    const options = { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } }
    let wrapper = mount(ProcurementTracking, options)
    const stock = () => wrapper.findAll('.el-table__body tbody tr')[0].findAll('td')[8].text()
    const open = async () => { await wrapper.findAll('button').find(b => b.text() === '库存设置')!.trigger('click'); await flushPromises() }
    const dialog = () => wrapper.findAll('.el-dialog').find(d => d.text().includes('库存汇总设置'))!
    await flushPromises()
    expect(stock()).toBe('13')
    await open()
    expect(dialog().findAll('input:checked')).toHaveLength(5)
    expect(dialog().findAll('.el-checkbox')).toHaveLength(6)
    await dialog().findAll('.el-checkbox').find(c => c.text() === '2号常备仓')!.get('input').setValue(false)
    await dialog().findAll('button').find(b => b.text() === '取消')!.trigger('click')
    expect(stock()).toBe('13')
    await open()
    await dialog().findAll('.el-checkbox').find(c => c.text() === '2号常备仓')!.get('input').setValue(false)
    await dialog().findAll('button').find(b => b.text() === '保存')!.trigger('click')
    await flushPromises()
    expect(stock()).toBe('3')
    expect(api.listMaterialInventory).toHaveBeenCalledTimes(3)
    wrapper.unmount()
    wrapper = mount(ProcurementTracking, options)
    await flushPromises()
    expect(stock()).toBe('3')
    await wrapper.setProps({ username: 'other', token: 'other-token' })
    await flushPromises()
    expect(stock()).toBe('13')
    wrapper.unmount()
  })

  it('每次打开设置动态获取全部仓库，新出现的非默认仓库也可选择', async () => {
    api.listMaterialInventory.mockResolvedValue({ items: [], total: 0, warehouseNames: ['2号常备仓'], lastSuccessfulRefreshAt: '2026-09-08T01:00:00Z' })
    const wrapper = mount(ProcurementTracking, { props: { projectId: 'project-1', token: 'token', username: 'engineer' }, global: { plugins: [ElementPlus], stubs: { teleport: true } } })
    await flushPromises()
    const open = async () => { await wrapper.findAll('button').find(b => b.text() === '库存设置')!.trigger('click'); await flushPromises() }
    await open()
    expect(wrapper.get('[aria-label="库存汇总仓库"]').text()).toBe('2号常备仓')
    await wrapper.findAll('.el-dialog').find(d => d.text().includes('库存汇总设置'))!.findAll('button').find(b => b.text() === '取消')!.trigger('click')
    api.listMaterialInventory.mockResolvedValue({ items: [], total: 0, warehouseNames: ['2号常备仓', '新成品仓'] })
    await open()
    expect(wrapper.get('[aria-label="库存汇总仓库"]').text()).toContain('新成品仓')
    const newWarehouse = wrapper.get('[aria-label="库存汇总仓库"]').findAll('.el-checkbox').find(c => c.text() === '新成品仓')!
    expect((newWarehouse.get('input').element as HTMLInputElement).checked).toBe(false)
    await newWarehouse.get('input').setValue(true)
    expect((newWarehouse.get('input').element as HTMLInputElement).checked).toBe(true)
    wrapper.unmount()
  })
})
