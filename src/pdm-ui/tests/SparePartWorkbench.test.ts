import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { expect, it, vi } from 'vitest'
import { requestJson, getBomInstances } from '../src/api'
import SparePartWorkbench from '../src/components/SparePartWorkbench.vue'

vi.mock('../src/api', () => ({ getBomInstances: vi.fn(), readSparePartFile: vi.fn(), requestJson: vi.fn() }))

const project = { id: 'project', rootId: 'project', code: 'P001', name: '设备项目' }
const part = { id: 'part', projectId: project.id, materialCode: 'SP001', name: '测试备件', unit: '001',
  quantityPerSet: 10, quantity: 3, category: 'Spare', machined: false, drawings: [], rowVersion: 1 }
const item = { part, project, root: project, categoryName: '备件', currency: 'CNY', priceSource: '待定价', costStatus: '待同步' }

function mountWorkbench() {
  return mount(SparePartWorkbench, {
    props: { token: 'token' },
    global: { plugins: [ElementPlus], stubs: { teleport: true } },
  })
}

it('通过后台队列同步采购价，等待期间禁止再次提交，完成后刷新清单', async () => {
  const data = { items: [item], projects: [project], total: 1, page: 1, pageSize: 50, categories: [], canPrice: true }
  const syncPath = '/api/spare-parts/synchronize'
  vi.mocked(requestJson).mockReset().mockImplementation(async path => {
    if (path === syncPath + '?background=true') return { requestId: 'task', status: 'Queued', matched: 0 }
    if (path === syncPath + '/task') return { requestId: 'task', status: 'Succeeded', matched: 1 }
    return data
  })
  const wrapper = mountWorkbench()
  try {
    await flushPromises()
    const action = wrapper.findAll('button').find(button => button.text() === '同步采购价')!
    await action.trigger('click')
    await flushPromises()
    expect(action.text()).toBe('等待同步')
    expect(action.attributes('disabled')).toBeDefined()
    await action.trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('取得 1 个料号的采购单价'), { timeout: 3500 })
    expect(vi.mocked(requestJson).mock.calls.filter(([path]) => path === syncPath + '?background=true')).toHaveLength(1)
    expect(vi.mocked(requestJson).mock.calls.filter(([path]) => path.startsWith('/api/spare-parts?'))).toHaveLength(2)
  } finally { wrapper.unmount(); vi.mocked(requestJson).mockReset() }
})

it.each([true, false])('无料号手工备件按服务端返回的可补录状态展示，不依赖售价字段 %s', async canFillMaterialCode => {
  vi.mocked(requestJson).mockResolvedValueOnce({
    items: [{ ...item, part: { ...part, materialCode: '' }, canFillMaterialCode }],
    projects: [project], total: 1, page: 1, pageSize: 50, categories: [], canMaintain: true,
  })
  const wrapper = mountWorkbench()
  try {
    await flushPromises()
    await wrapper.get('tbody tr button').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('label').some(label => label.text() === '补充料号')).toBe(canFillMaterialCode)
    expect(wrapper.text().includes('暂不能补充料号')).toBe(!canFillMaterialCode)
  } finally { wrapper.unmount() }
})

it('备件表格与详情的数量去掉单位编码，保留零与空值显示', async () => {
  vi.mocked(requestJson).mockResolvedValueOnce({
    items: [item, { ...item, part: { ...part, id: 'part-2', quantityPerSet: null, quantity: 0 } }],
    projects: [project], total: 2, missingPrice: 2, missingDrawing: 0, page: 1, pageSize: 50, categories: [],
  })
  const wrapper = mountWorkbench()
  try {
    await flushPromises()

    const headings = wrapper.findAll('thead th').map(cell => cell.text())
    const quantityColumns = ['单套数量', '最小起订量'].map(heading => headings.indexOf(heading))
    const rows = wrapper.findAll('tbody tr')
    expect(rows.map(row => quantityColumns.map(column => row.findAll('td')[column]?.text()))).toEqual([
      ['10', '3'],
      ['—', '0'],
    ])

    await rows[0]!.get('button').trigger('click')
    await flushPromises()
    const detail = wrapper.get('.spare-parts__info')
    const detailHeadings = detail.findAll('dt').map(cell => cell.text())
    expect(['单套数量', '最小起订量'].map(heading => detail.findAll('dd')[detailHeadings.indexOf(heading)]?.text())).toEqual(['10', '3'])
  } finally {
    wrapper.unmount()
  }
})

it.each([
  { canViewPrice: false, canSeeCost: true },
  { canViewPrice: true, canSeeCost: false },
])('按独立权限显示备件售价、成本与清单入口 %o', async ({ canViewPrice, canSeeCost }) => {
  const priceSource = '手动设定'
  vi.mocked(requestJson).mockResolvedValueOnce({
    items: [{ ...item, price: 76.5, priceSource, cost: 19.25 }],
    projects: [project], total: 1, missingPrice: 0, missingDrawing: 0, page: 1, pageSize: 50, categories: [],
    canViewPrice, canSeeCost, canExport: true,
  })
  const wrapper = mountWorkbench()
  try {
    await flushPromises()

    const headings = wrapper.findAll('thead th').map(cell => cell.text())
    const buttons = wrapper.findAll('button').map(button => button.text())
    const metricTitles = wrapper.findAll('.spare-parts__metrics article span').map(label => label.text())
    const row = wrapper.get('tbody tr')
    expect(headings.includes('未税售价')).toBe(canViewPrice)
    expect(headings.includes('未税成本')).toBe(canSeeCost)
    expect(buttons.includes('报价清单')).toBe(canViewPrice)
    expect(buttons.includes('内部清单')).toBe(canSeeCost)
    expect(metricTitles.includes('待定价')).toBe(canViewPrice)
    expect(row.text().includes('76.50')).toBe(canViewPrice)
    expect(row.text().includes(priceSource)).toBe(canViewPrice)
    expect(row.text().includes('19.25')).toBe(canSeeCost)

    await row.get('button').trigger('click')
    await flushPromises()
    const detail = wrapper.get('.spare-parts__info')
    expect(detail.text().includes('未税售价')).toBe(canViewPrice)
    expect(detail.text().includes('76.50')).toBe(canViewPrice)
    expect(detail.text().includes(priceSource)).toBe(canViewPrice)
    expect(detail.text().includes('未税成本')).toBe(canSeeCost)
    expect(detail.text().includes('19.25')).toBe(canSeeCost)
  } finally {
    wrapper.unmount()
  }
})

it('从当前未发布 BOM 按项目和分类加入已保存的零件', async () => {
  const data = { items: [], projects: [project], total: 0, page: 1, pageSize: 50, categories: [], canMaintain: true }
  vi.mocked(requestJson).mockReset().mockResolvedValue(data)
  vi.mocked(getBomInstances).mockResolvedValue([
    { id: 'a', name: '未发布件', quantity: 2, isPublishedInBom: false },
    { id: 'b', name: '已移除', quantity: 1, pendingRemoval: true },
  ] as Awaited<ReturnType<typeof getBomInstances>>)
  const wrapper = mountWorkbench()
  await flushPromises()
  const click = async (text: string) => wrapper.findAll('button').find(button => button.text() === text)!.trigger('click')
  await click('新增')
  await click('从当前 BOM 选择')
  await wrapper.get('select[required]').setValue(project.id)
  await flushPromises()
  expect(wrapper.findAll('.spare-bom-list input')).toHaveLength(1)
  await wrapper.get('.spare-bom-list input').setValue(true)
  await wrapper.findAll('.spare-parts__fields select')[1]!.setValue('Electrical')
  await flushPromises()
  expect(wrapper.get<HTMLInputElement>('.spare-bom-list input').element.checked).toBe(false)
  await wrapper.get('.spare-bom-list input').setValue(true)
  vi.mocked(requestJson).mockResolvedValueOnce({ added: 1 })
  await wrapper.get('form.spare-parts__form').trigger('submit')
  await flushPromises()
  expect(requestJson).toHaveBeenCalledWith('/api/spare-parts/from-bom', {method:'POST', body:JSON.stringify({projectId:'project',kind:'Electrical',itemIds:['a']})}, 'token')
  wrapper.unmount()
})
