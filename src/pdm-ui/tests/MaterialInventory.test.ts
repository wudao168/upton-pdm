import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import MaterialInventory from '../src/components/MaterialInventory.vue'
import { copyText } from '../src/copyText'

const api = vi.hoisted(() => ({
  listMaterialInventory: vi.fn(),
  refreshMaterialInventory: vi.fn(),
}))

vi.mock('../src/api', () => api)
vi.mock('../src/copyText', () => ({ copyText: vi.fn() }))

const inventoryRow = {
  organizationCode: '7',
  warehouseCode: '01',
  warehouseName: '1号常备仓',
  materialCode: '01020141559',
  itemName: 'LED背光板',
  brand: '国优',
  specification: '60W5件套',
  projectCode: 'P700005',
  projectName: '测试项目',
  subproject: 'P700005-6',
  stockQuantity: 16,
  availableQuantity: 16,
  reservedQuantity: 0,
  unavailableQuantity: 0,
  refreshedAt: '2026-09-05T01:02:03Z',
}

describe('MaterialInventory', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    api.listMaterialInventory.mockResolvedValue({
      items: [inventoryRow], total: 1, page: 1, pageSize: 50,
      warehouseNames: ['1号常备仓', '2号常备仓'],
      brandNames: ['FESTO', '国优'],
      projectCodes: ['P700005', 'P700006'],
      subprojectOptions: [
        { projectCode: 'P700005', subproject: 'P700005-6' },
        { projectCode: 'P700006', subproject: 'P700006-1' },
      ],
      lastSuccessfulRefreshAt: '2026-09-05T01:02:03Z',
    })
    api.refreshMaterialInventory.mockResolvedValue({
      items: [inventoryRow], total: 1, page: 1, pageSize: 50,
      warehouseNames: ['1号常备仓', '2号常备仓'],
      brandNames: ['FESTO', '国优'],
      projectCodes: ['P700005', 'P700006'],
      subprojectOptions: [{ projectCode: 'P700005', subproject: 'P700005-6' }],
      lastSuccessfulRefreshAt: '2026-09-05T01:02:03Z',
    })
  })

  it('按确认顺序显示库存快照字段和最近刷新时间', async () => {
    const wrapper = mount(MaterialInventory, {
      props: { token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    const headers = wrapper.findAll('.el-table__header-wrapper th .cell').map(item => item.text().trim())
    expect(headers).toEqual([
      '存储地点名称', '料号', '品名', '品牌', '规格', '项目号', '项目名称', '子项目',
      '现存量（库存单位）', '最近刷新时间',
    ])
    expect(wrapper.text()).toContain('1号常备仓')
    expect(wrapper.text()).toContain('01020141559')
    expect(wrapper.text()).toContain('LED背光板')
    expect(wrapper.text()).toContain('国优')
    expect(wrapper.text()).toContain('16.00')
    expect(wrapper.text()).toContain('最近全量刷新')
    const columns = wrapper.findAllComponents({ name: 'ElTableColumn' })
    expect(columns).toHaveLength(10)
    expect(columns.every(column => column.props('align') === 'center')).toBe(true)
    for (const selector of ['.el-table__header-wrapper th', '.el-table__body-wrapper td', '.el-table__footer-wrapper td']) {
      const cells = wrapper.findAll(selector)
      expect(cells).toHaveLength(10)
      expect(cells.every(cell => cell.classes().includes('is-center'))).toBe(true)
    }
    const searchPanel = wrapper.get('[aria-label="库存搜索"]')
    expect(searchPanel.text()).toContain('库存搜索')
    const indexedSelects = searchPanel.findAllComponents({ name: 'ElSelect' })
    expect(indexedSelects).toHaveLength(4)
    expect(indexedSelects[0].props('filterable')).toBe(true)
    expect(indexedSelects[1].props('filterable')).toBe(true)
    expect(indexedSelects[2].props('filterable')).toBe(true)
    expect(indexedSelects[3].props('filterable')).toBe(true)
    expect(searchPanel.find('input[aria-label="库存项目号"]').exists()).toBe(true)
    expect(searchPanel.find('input[aria-label="库存子项目号"]').exists()).toBe(true)
    expect(searchPanel.findAll('input[aria-label="搜索库存料品"]')).toHaveLength(1)
    expect(searchPanel.find('[aria-label="相似库存查询"]').exists()).toBe(false)
    expect(searchPanel.find('.el-table').exists()).toBe(false)
    expect(wrapper.get('.material-inventory__results').find('.el-table').exists()).toBe(true)
  })

  it('点击料号和规格复制原值，空规格只显示占位符', async () => {
    const response = await api.listMaterialInventory()
    api.listMaterialInventory.mockResolvedValue({
      ...response,
      items: [inventoryRow, { ...inventoryRow, materialCode: '01020141560', specification: '' }],
      total: 2,
    })
    const wrapper = mount(MaterialInventory, {
      props: { token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.get('button[aria-label="复制料号 01020141559"]').trigger('click')
    await wrapper.get('button[aria-label="复制规格 60W5件套"]').trigger('click')
    expect(vi.mocked(copyText).mock.calls).toEqual([['01020141559', '料号'], ['60W5件套', '规格']])
    expect(wrapper.findAll('button[aria-label^="复制规格 "]')).toHaveLength(1)
    expect(wrapper.findAll('.el-table__body-wrapper tr')[1].findAll('td')[4].text()).toBe('—')
    wrapper.unmount()
  })

  it('修改筛选条件后应用搜索时才请求库存', async () => {
    const wrapper = mount(MaterialInventory, {
      props: { token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const callsAfterInitialLoad = api.listMaterialInventory.mock.calls.length

    const warehouseSelect = wrapper.findComponent({ name: 'ElSelect' })
    warehouseSelect.vm.$emit('update:modelValue', '2号常备仓')
    warehouseSelect.vm.$emit('change', '2号常备仓')
    const indexedSelects = wrapper.get('[aria-label="库存搜索"]').findAllComponents({ name: 'ElSelect' })
    const brandSelect = indexedSelects[1]
    const projectSelect = indexedSelects[2]
    const subprojectSelect = indexedSelects[3]
    brandSelect.vm.$emit('update:modelValue', '国优')
    projectSelect.vm.$emit('update:modelValue', 'P700005')
    projectSelect.vm.$emit('change', 'P700005')
    subprojectSelect.vm.$emit('update:modelValue', 'P700005-6')
    await wrapper.get('input[aria-label="库存项目号"]').trigger('keydown.enter')
    await flushPromises()

    expect(api.listMaterialInventory).toHaveBeenCalledTimes(callsAfterInitialLoad)

    wrapper.findComponent({ name: 'ElPagination' }).vm.$emit('current-change', 2)
    await flushPromises()

    expect(api.listMaterialInventory).toHaveBeenCalledTimes(callsAfterInitialLoad + 1)
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({
      warehouse: '',
      projectCode: '',
      subproject: '',
    }), 'token')

    await wrapper.findAll('button').find(button => button.text().trim() === '搜索')!.trigger('click')
    await flushPromises()

    expect(api.listMaterialInventory).toHaveBeenCalledTimes(callsAfterInitialLoad + 2)
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({
      warehouse: '2号常备仓',
      brand: '国优',
      projectCode: 'P700005',
      subproject: 'P700005-6',
    }), 'token')
  })

  it('品牌和项目索引可检索并按项目联动子项目', async () => {
    const wrapper = mount(MaterialInventory, {
      props: { token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()
    const callsAfterInitialLoad = api.listMaterialInventory.mock.calls.length
    const indexedSelects = wrapper.get('[aria-label="库存搜索"]').findAllComponents({ name: 'ElSelect' })
    const brandSelect = indexedSelects[1]
    const projectSelect = indexedSelects[2]
    const subprojectSelect = indexedSelects[3]

    expect(brandSelect.findAllComponents({ name: 'ElOption' })).toHaveLength(2)
    expect(projectSelect.findAllComponents({ name: 'ElOption' })).toHaveLength(2)
    expect(subprojectSelect.findAllComponents({ name: 'ElOption' })).toHaveLength(2)

    subprojectSelect.vm.$emit('update:modelValue', 'P700006-1')
    projectSelect.vm.$emit('update:modelValue', 'P700005')
    await flushPromises()
    projectSelect.vm.$emit('change', 'P700005')
    await flushPromises()

    expect(subprojectSelect.props('modelValue')).toBe('')
    expect(subprojectSelect.findAllComponents({ name: 'ElOption' })).toHaveLength(1)
    expect(api.listMaterialInventory).toHaveBeenCalledTimes(callsAfterInitialLoad)
  })

  it('在同一个入口提交型号和筛选，分页沿用已提交的关键词，清空时恢复默认', async () => {
    const wrapper = mount(MaterialInventory, { props: { token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    const result = { ...(await api.listMaterialInventory()), total: 60 }
    api.listMaterialInventory.mockResolvedValue(result)
    const keyword = wrapper.get('input[aria-label="搜索库存料品"]')
    await keyword.setValue('60W5')
    const [warehouseSelect, brandSelect] = wrapper.get('[aria-label="库存搜索"]').findAllComponents({ name: 'ElSelect' })
    warehouseSelect.vm.$emit('update:modelValue', '1号常备仓')
    brandSelect.vm.$emit('update:modelValue', '国优')
    await keyword.trigger('keyup.enter')
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({
      query: '60W5', warehouse: '1号常备仓', brand: '国优', positiveStockOnly: true, page: 1,
    }), 'token')
    expect(api.listMaterialInventory.mock.lastCall?.[0]).not.toHaveProperty('similarSpecification')
    await keyword.setValue('OTHER')
    const pagination = wrapper.findComponent({ name: 'ElPagination' })
    pagination.vm.$emit('update:current-page', 2)
    pagination.vm.$emit('current-change', 2)
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({ query: '60W5', page: 2 }), 'token')
    await wrapper.findAll('button').find(button => button.text() === '清空')!.trigger('click')
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({ query: '', materialCode: '', page: 1 }), 'token')
    expect(wrapper.find('.el-table__header-wrapper').text()).not.toContain('相似度')
    expect(api.refreshMaterialInventory).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('短型号仍可提交给服务端进行完整匹配', async () => {
    const wrapper = mount(MaterialInventory, { props: { token: 'token' }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    await wrapper.get('input[aria-label="搜索库存料品"]').setValue('A-1')
    await wrapper.findAll('button').find(button => button.text() === '搜索')!.trigger('click')
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({ query: 'A-1' }), 'token')
    wrapper.unmount()
  })

  it('收到料品行查询请求后实时刷新该料号并显示零库存', async () => {
    const wrapper = mount(MaterialInventory, {
      props: { token: 'token' },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.setProps({ requestedMaterialCode: '01020141559', requestKey: 1 })
    await flushPromises()

    expect(api.refreshMaterialInventory).toHaveBeenCalledWith('01020141559', 'token')
    const keyword = wrapper.get('input[aria-label="搜索库存料品"]')
    expect(keyword.element).toHaveProperty('value', '01020141559')
    await keyword.trigger('keyup.enter')
    await flushPromises()
    expect(api.listMaterialInventory).toHaveBeenLastCalledWith(expect.objectContaining({
      materialCode: '01020141559', query: '', positiveStockOnly: false,
    }), 'token')
  })
})
