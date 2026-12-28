import { flushPromises, mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import ReleaseOplPicker from '../src/components/ReleaseOplPicker.vue'

const read = vi.hoisted(() => vi.fn())
vi.mock('../src/api', () => ({ readProjectOpl: read }))
const rows = [
  { id: 'a', number: 1, description: '相机支架松动', status: '待处理', owner: 'engineer', relatedProjectId: null },
  { id: 'b', number: 2, description: '电气接线变更', status: '已完成', owner: 'engineer', relatedProjectId: 'child' },
  { id: 'c', number: 3, description: '其他子项目', status: '处理中', relatedProjectId: 'sibling' },
  { id: 'd', number: 4, description: '作废问题', status: '已作废' },
].map(issue => ({ issue, canEdit: true, canComplete: true }))
const data = { rows, people: [{ username: 'engineer', displayName: '王工' }], rootProject: { id: 'root', code: 'P' }, subprojects: [{ id: 'child', code: 'P-1' }] }

describe('release OPL picker', () => {
  it('supports multiple issues, search and completed issues while restricting sibling project scope', async () => {
    read.mockResolvedValue(data)
    const wrapper = mount(ReleaseOplPicker, { props: { projectId: 'child', token: 'token', modelValue: [] } })
    await flushPromises()
    expect(wrapper.findAll('input[type=checkbox]')).toHaveLength(1)
    await wrapper.get('[aria-label="关联OPL 1"]').setValue(true)
    expect(wrapper.emitted('update:modelValue')?.[0]).toEqual([['a']])
    await wrapper.setProps({ modelValue: ['a'] })
    await wrapper.get('[aria-label="关联OPL问题状态"]').setValue('')
    await wrapper.get('[aria-label="关联OPL 2"]').setValue(true)
    expect(wrapper.emitted('update:modelValue')?.[1]).toEqual([['a', 'b']])
    expect(wrapper.text()).not.toContain('其他子项目')
    expect(wrapper.text()).not.toContain('作废问题')
    await wrapper.get('[aria-label="搜索关联OPL问题"]').setValue('接线')
    expect(wrapper.findAll('input[type=checkbox]')).toHaveLength(1)
    expect(wrapper.text()).toContain('王工')
    wrapper.unmount()
  })
  it('shows actual project codes and plain names, and combines owner, status and search without changing saved selections', async () => {
    const extraRows = [
      { issue: { id: 'e', number: 5, description: '到货确认', owner: 'other', status: '待处理', relatedProjectId: 'child' } },
      { issue: { id: 'f', number: 6, description: '安装确认', owner: '', status: '待处理', relatedProjectId: 'child' } },
      { issue: { id: 'g', number: 7, description: '到货说明', owner: 'retired', status: '待处理', relatedProjectId: 'child' } },
    ]
    read.mockResolvedValue({ ...data, rows: [...rows, ...extraRows], people: [...data.people, { username: 'other', displayName: '王工' }] })
    const wrapper = mount(ReleaseOplPicker, { props: { projectId: 'child', token: 'token', modelValue: ['a'] } })
    await flushPromises()
    expect(wrapper.findAll('.release-opl-rows small').map(row => row.text())).toEqual([
      'P · 王工 · 待处理', 'P-1 · 王工 · 待处理', 'P-1 · 待分派 · 待处理', 'P-1 · 姓名待补充 · 待处理',
    ])
    expect(wrapper.find('.pdm-person-names').exists()).toBe(false)
    const owner = wrapper.get<HTMLSelectElement>('[aria-label="关联OPL问题责任人"]')
    expect(owner.findAll('option').filter(option => option.text() === '王工')).toHaveLength(2)
    await owner.setValue('other')
    expect(wrapper.findAll('.release-opl-rows label').map(row => row.text())).toEqual(['#5到货确认P-1 · 王工 · 待处理'])
    await owner.setValue('')
    expect(wrapper.get('.release-opl-rows label').text()).toContain('#6')
    await owner.setValue('engineer')
    await wrapper.get('[aria-label="关联OPL问题状态"]').setValue('已完成')
    await wrapper.get('[aria-label="搜索关联OPL问题"]').setValue('P-1')
    expect(wrapper.findAll('.release-opl-rows small').map(row => row.text())).toEqual(['P-1 · 王工 · 已完成'])
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    await wrapper.setProps({ projectId: 'root' })
    await flushPromises()
    expect(owner.element.selectedIndex).toBe(0)
    wrapper.unmount()
  })
  it('preserves saved selections on load failure and displays readonly historical associations', async () => {
    read.mockRejectedValueOnce(new Error('network failed'))
    const wrapper = mount(ReleaseOplPicker, { props: { projectId: 'root', token: 'token', modelValue: ['a'] } })
    await flushPromises()
    expect(wrapper.get('[role=alert]').text()).toContain('已选关联仍保留')
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    read.mockResolvedValue(data)
    await wrapper.findAll('button').find(button => button.text() === '重试')!.trigger('click'); await flushPromises()
    await wrapper.setProps({ readonly: true, modelValue: ['a', 'b', 'd'] })
    expect(wrapper.findAll('input[type=checkbox]')).toHaveLength(0)
    expect(wrapper.find('[aria-label="关联OPL问题责任人"]').exists()).toBe(false)
    await vi.waitFor(() => expect(wrapper.text()).toContain('相机支架松动'))
    expect(wrapper.text()).toContain('电气接线变更')
    expect(wrapper.text()).toContain('作废问题')
    wrapper.unmount()
  })
})
