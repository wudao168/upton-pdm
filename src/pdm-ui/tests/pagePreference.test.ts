import { mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { afterEach, describe, expect, it } from 'vitest'
import { pagePreferenceScopeKey, rememberedPageSize, rememberedTab } from '../src/pagePreference'

afterEach(() => { window.localStorage.clear(); window.sessionStorage.clear() })
const Page = defineComponent({ setup() { const tab = rememberedTab('example', 'first', ['first','second']); return () => h('button',{ onClick: () => { tab.value = tab.value === 'first' ? 'second' : 'first' } },tab.value) } })
describe('页面页签记忆', () => {
  it('刷新后恢复页签，账号和公司之间互不影响', async () => {
    const scope=ref(JSON.stringify(['alice','company']))
    const options={global:{provide:{[pagePreferenceScopeKey as symbol]:scope}}}
    let wrapper=mount(Page,options)
    await wrapper.get('button').trigger('click');expect(wrapper.text()).toBe('second');wrapper.unmount()
    window.localStorage.setItem(`upton-pdm-page-tab:v1:${scope.value}:example`,'first')
    wrapper=mount(Page,options);expect(wrapper.text()).toBe('second')
    scope.value=JSON.stringify(['bob','company']);await wrapper.vm.$nextTick();expect(wrapper.text()).toBe('first')
    scope.value=JSON.stringify(['alice','other-company']);await wrapper.vm.$nextTick();expect(wrapper.text()).toBe('first')
    scope.value=JSON.stringify(['alice','company']);await wrapper.vm.$nextTick();expect(wrapper.text()).toBe('second')
    wrapper.unmount()
  })
  it('忽略不再支持的旧页签', () => {
    const scope=ref(JSON.stringify(['alice','company']))
    window.localStorage.setItem(`upton-pdm-page-tab:v1:${scope.value}:example`,'removed-tab')
    const wrapper=mount(Page,{global:{provide:{[pagePreferenceScopeKey as symbol]:scope}}})
    expect(wrapper.text()).toBe('first');wrapper.unmount()
  })
})

it('按账号和公司恢复每页条数，初次使用或保存值无效时为 50 条', async () => {
  const PageSize = defineComponent({
    setup() {
      const size = rememberedPageSize('production', 50, [50, 100, 200, 500])
      return () => h('button', { onClick: () => { size.value = 200 } }, String(size.value))
    },
  })
  const scope = ref(JSON.stringify(['alice', 'company']))
  const options = { global: { provide: { [pagePreferenceScopeKey as symbol]: scope } } }
  let wrapper = mount(PageSize, options)
  expect(wrapper.text()).toBe('50')
  await wrapper.get('button').trigger('click')
  expect(wrapper.text()).toBe('200')
  wrapper.unmount()

  window.sessionStorage.clear()
  wrapper = mount(PageSize, options)
  expect(wrapper.text()).toBe('200')
  scope.value = JSON.stringify(['bob', 'company'])
  await wrapper.vm.$nextTick()
  expect(wrapper.text()).toBe('50')
  scope.value = JSON.stringify(['alice', 'other-company'])
  await wrapper.vm.$nextTick()
  expect(wrapper.text()).toBe('50')
  scope.value = JSON.stringify(['alice', 'company'])
  await wrapper.vm.$nextTick()
  expect(wrapper.text()).toBe('200')
  wrapper.unmount()

  window.sessionStorage.clear()
  window.localStorage.setItem(`upton-plm-page-size:v1:${scope.value}:production`, '250')
  wrapper = mount(PageSize, options)
  expect(wrapper.text()).toBe('50')
  wrapper.unmount()
})
