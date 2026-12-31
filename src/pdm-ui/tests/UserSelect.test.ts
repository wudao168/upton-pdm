import { afterEach, describe, expect, it } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, ref } from 'vue'
import ElementPlus from 'element-plus'
import UserSelect from '../src/components/UserSelect'

let wrapper: ReturnType<typeof mount>
afterEach(() => { wrapper?.unmount(); document.body.innerHTML = '' })
const people = [
  { username: 'engineer.01', displayName: '张明' },
  { username: 'engineer.02', displayName: '王一' },
]
function mountSelect(native = false, multiple = false, collapseTags = false) {
  wrapper = mount(defineComponent({
    components: { UserSelect },
    setup() { return { people, collapseTags, chosen: ref(multiple ? ['engineer.02'] : '') } },
    template: native
      ? '<UserSelect v-model="chosen" aria-label="人员"><option value="">全部人员</option><option v-for="person in people" :key="person.username" :value="person.username">{{ person.displayName }}</option></UserSelect>'
      : `<UserSelect v-model="chosen" aria-label="人员" ${multiple ? 'multiple' : ''} :collapse-tags="collapseTags"><el-option v-for="person in people" :key="person.username" :value="person.username" :label="person.displayName" /></UserSelect>`,
  }), { attachTo: document.body, global: { plugins: [ElementPlus] } })
  return wrapper.get('input[role="combobox"]')
}
const options = () => [...document.querySelectorAll('[role="option"]')].filter(node => (node as HTMLElement).style.display !== 'none')

describe('共用人员选择', () => {
  it.each([false, true])('多选后清空搜索，显示完整姓名并保留账号值（旧折叠参数：%s）', async collapseTags => {
    const input = mountSelect(false, true, collapseTags)
    await wrapper.get('.el-select__wrapper').trigger('click')
    await input.setValue('zm')
    await flushPromises()
    ;(options()[0] as HTMLElement).click()
    await flushPromises()
    expect((input.element as HTMLInputElement).value).toBe('')
    expect(input.attributes('aria-expanded')).toBe('false')
    expect(wrapper.findAll('.el-tag').map(tag => tag.text())).toEqual(['王一', '张明'])
    expect((wrapper.vm as unknown as { chosen: string[] }).chosen).toEqual(['engineer.02', 'engineer.01'])
  })

  it.each([false, true])('filters Chinese names by initials and returns the original account (native options: %s)', async native => {
    const input = mountSelect(native)
    if (native) expect(wrapper.get('.el-select__placeholder').text()).toBe('全部人员')
    await wrapper.get('.el-select__wrapper').trigger('click')
    await input.setValue('ZM')
    await flushPromises()
    expect(options().map(node => node.textContent?.trim())).toEqual(['张明'])
    expect(options()[0]?.querySelector('.pdm-person-initial')?.getAttribute('data-initial')).toBe('张')
    ;(options()[0] as HTMLElement).click()
    await flushPromises()
    expect((wrapper.vm as unknown as { chosen: string }).chosen).toBe('engineer.01')
    expect(wrapper.get('.el-select__placeholder').text()).toBe('张明')
    await wrapper.get('.el-select__wrapper').trigger('click')
    await input.setValue('ENGINEER.02')
    await flushPromises()
    expect(options().map(node => node.textContent?.trim())).toEqual(['王一'])
  })

  it('已选账号不在当前候选项中时使用中文姓名缺失提示', async () => {
    mountSelect(false, true)
    const state = wrapper.vm as unknown as { chosen: string[] }
    state.chosen = ['engineer.02', 'account-without-name']
    await flushPromises()
    expect(wrapper.findAll('.el-tag').map(tag => tag.text())).toEqual(['王一', '姓名待补充'])
    expect(state.chosen).toEqual(['engineer.02', 'account-without-name'])
  })

  it('retains selected people during filtering and resets the query after closing', async () => {
    const input = mountSelect(false, true)
    await wrapper.get('.el-select__wrapper').trigger('click')
    await input.setValue('zm')
    await flushPromises()
    expect(wrapper.get('.el-tag').text()).toContain('王一')
    await input.trigger('keydown', { code: 'Escape' })
    await flushPromises()
    await wrapper.get('.el-select__wrapper').trigger('click')
    await input.setValue('')
    await flushPromises()
    expect(options().map(node => node.textContent?.trim())).toEqual(['张明', '王一'])
    expect((wrapper.vm as unknown as { chosen: string[] }).chosen).toEqual(['engineer.02'])
  })

  it('兼容旧折叠参数，逐项显示和移除多名已选人员', async () => {
    const values = ['person-a', 'person-b', 'person-c', 'person-d', 'person-e']
    const names = ['王一', '张明', '杨莉', '赵强', '陈日华']
    const chosen = ref([...values])
    const options = values.map((value, index) => ({ value, label: names[index] }))
    wrapper = mount(defineComponent({
      components: { UserSelect },
      setup: () => ({ chosen, options }),
      template: '<UserSelect v-model="chosen" multiple collapse-tags><el-option v-for="item in options" :key="item.value" v-bind="item" /></UserSelect>',
    }), { attachTo: document.body, global: { plugins: [ElementPlus] } })
    await flushPromises()
    expect(wrapper.findAll('.el-tag').map(tag => tag.text())).toEqual(names)
    await wrapper.findAll('.el-tag__close')[2]!.trigger('click')
    expect(chosen.value).toEqual(values.filter(value => value !== 'person-c'))
    expect(wrapper.findAll('.el-tag').map(tag => tag.text())).toEqual(names.filter(name => name !== '杨莉'))
  })
})
