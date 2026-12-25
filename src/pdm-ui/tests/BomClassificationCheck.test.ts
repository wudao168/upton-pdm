import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import BomClassificationCheck from '../src/components/BomClassificationCheck.vue'
import { requestJson } from '../src/api'
import { categoryLabel, mechanicalCategoryLabels } from '../src/mechanicalBomCategories'

vi.mock('../src/api', () => ({ requestJson: vi.fn() }))

const request = vi.mocked(requestJson)
const drawers = {
  ElDrawer: { props: ['modelValue'], template: '<div v-if="modelValue"><slot name="footer"/><slot /></div>' },
}
const options = { props: { projectId: 'project-1', token: 'session', pending: false }, global: { stubs: drawers } }
const report = {
  snapshotId: 'S1',
  roots: [{ documentId: 'root', fileName: '总装.SLDASM', classification: '部件图' }],
  items: [
    { status: '整件包含', instancePath: '设备/焊接总成/螺钉', fileName: '螺钉.SLDPRT', drawingNumber: 'B-1',
      classification: '标准件', sourceQuantity: 8, effectiveQuantity: 0, reason: '整件下级不单独计量' },
    { status: '待分类', instancePath: '设备/加工板', fileName: '加工板.SLDPRT', sourceQuantity: 2,
      effectiveQuantity: null, reason: '物料分类未填写' },
  ],
}

afterEach(() => { request.mockReset() })

describe('机械 BOM 分类异常检查', () => {
  it('机械分类只有四类，未分类是状态，电气件独立维护', () => {
    expect(Object.values(mechanicalCategoryLabels)).toEqual(['标准件', '非标件', '虚拟件', '部件图'])
    expect(categoryLabel('Unclassified')).toBe('待分类')
    expect(categoryLabel('Electrical')).toBe('电气件')
    expect(categoryLabel('Virtual')).toBe('虚拟件')
  })

  it('按需只读加载，显示总装和每个排除实例，区分零与未核实，筛选不重复请求', async () => {
    request.mockResolvedValue(report)
    const wrapper = mount(BomClassificationCheck, options)
    try {
      expect(request).not.toHaveBeenCalled()
      await wrapper.get('.pdm-bom-classification-trigger').trigger('click')
      await flushPromises()
      expect(request).toHaveBeenCalledWith('/api/projects/project-1/bom-classification-check', {}, 'session')
      expect(wrapper.get('.root-list').text()).toBe('总装.SLDASM部件图')
      expect(wrapper.get('.root-list').find('button').exists()).toBe(false)
      const rows = wrapper.findAll('tbody tr')
      expect(rows).toHaveLength(2)
      expect(rows[0]!.findAll('td').map(td => td.text())).toEqual(['整件包含', '螺钉.SLDPRT', 'B-1', '标准件', '8', '0', '整件下级不单独计量设备/焊接总成/螺钉'])
      expect(rows[1]!.findAll('td')[5]!.text()).toBe('—')
      await wrapper.get('select').setValue('待分类')
      expect(wrapper.findAll('tbody tr')).toHaveLength(1)
      await wrapper.get('input').setValue('B-1')
      expect(wrapper.get('tbody').text()).toContain('没有符合筛选条件')
      await wrapper.get('select').setValue('')
      expect(wrapper.get('tbody').text()).toContain('螺钉')
      await wrapper.get('input').setValue('焊接总成')
      expect(wrapper.findAll('tbody tr')).toHaveLength(1)
      expect(request).toHaveBeenCalledTimes(1)
    } finally { wrapper.unmount() }
  })

  it('限定所选装配体，切换范围后无快照时提示先存档', async () => {
    request.mockResolvedValueOnce(report).mockResolvedValueOnce({ snapshotId: null, roots: [], items: [] })
    const wrapper = mount(BomClassificationCheck, { ...options, props: { ...options.props, rootDocumentId: 'root-a' } })
    try {
      await wrapper.get('button').trigger('click')
      await flushPromises()
      expect(request).toHaveBeenCalledWith('/api/projects/project-1/bom-classification-check?rootDocumentId=root-a', {}, 'session')
      expect(wrapper.text()).toContain('所选总装')
      await wrapper.setProps({ rootDocumentId: '' })
      expect(wrapper.find('.classification-check').exists()).toBe(false)
      await wrapper.get('button').trigger('click')
      await flushPromises()
      expect(wrapper.text()).toContain('尚无可核对的存档结构')
      expect(wrapper.text()).not.toContain('没有分类异常')
    } finally { wrapper.unmount() }
  })

  it('切换项目和登录身份后，迟到的旧结果不能覆盖新项目', async () => {
    let resolve!: (data: typeof report) => void
    request.mockReturnValueOnce(new Promise(done => { resolve = done }))
      .mockResolvedValueOnce({ snapshotId: 'S2', roots: [], items: [] })
    const wrapper = mount(BomClassificationCheck, options)
    try {
      await wrapper.get('button').trigger('click')
      await wrapper.setProps({ projectId: 'project-2', token: 'other-session' })
      await wrapper.get('button').trigger('click')
      resolve(report)
      await flushPromises()
      expect(wrapper.text()).not.toContain('焊接总成')
      expect(wrapper.text()).toContain('当前项目没有分类异常或排除记录')
      expect(request).toHaveBeenLastCalledWith('/api/projects/project-2/bom-classification-check', {}, 'other-session')
    } finally { wrapper.unmount() }
  })

  it('读取失败显示中文并允许重试，大项目只渲染当前页', async () => {
    request.mockRejectedValueOnce(new Error('Failed to fetch'))
      .mockResolvedValueOnce({ ...report, items: Array.from({ length: 1000 }, (_, index) => ({ ...report.items[0], instancePath: '阵列/' + index })) })
    const wrapper = mount(BomClassificationCheck, options)
    try {
      await wrapper.get('button').trigger('click')
      await flushPromises()
      expect(wrapper.get('[role="alert"]').text()).toContain('无法连接服务器')
      await wrapper.get('[role="alert"] button').trigger('click')
      await flushPromises()
      expect(wrapper.findAll('tbody tr')).toHaveLength(50)
      await wrapper.get('.btn-next').trigger('click')
      expect(wrapper.get('tbody tr').text()).toContain('阵列/50')
      await wrapper.get('input').setValue('阵列/999')
      expect(wrapper.findAll('tbody tr')).toHaveLength(1)
      expect(wrapper.get('tbody tr').text()).toContain('阵列/999')
      expect(request).toHaveBeenCalledTimes(2)
    } finally { wrapper.unmount() }
  })
})
