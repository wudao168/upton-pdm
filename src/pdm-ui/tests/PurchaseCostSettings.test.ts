import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { expect, it, vi } from 'vitest'
import PurchaseCostSettings from '../src/components/PurchaseCostSettings.vue'

const api = vi.hoisted(() => ({ requestJson: vi.fn() }))
vi.mock('../src/api', () => api)

it('浏览器接受 1.2，界面显示 1.20 并可保存', async () => {
  const settings = { rowVersion: 1, displayMultiplier: 1.19, u9OrganizationCode: 'QA', currency: 'CNY',
    autoSyncEnabled: false, intervalMinutes: 1439, batchSize: 75, startTime: '02:00:00' }
  api.requestJson.mockResolvedValueOnce({ settings }).mockResolvedValueOnce({ settings: { ...settings, rowVersion: 2, displayMultiplier: 1.2 } })
  const wrapper = mount(PurchaseCostSettings, { attachTo: document.body, props: { active: true, token: 'test' }, global: { plugins: [ElementPlus] } })
  try {
    await flushPromises()
    const multiplier = wrapper.get<HTMLInputElement>('input[aria-label="成本显示倍率"]')
    await multiplier.setValue('1.2')
    await multiplier.trigger('change')
    expect(multiplier.element.value).toBe('1.20')
    expect(multiplier.element.validity.stepMismatch).toBe(false)
    expect(wrapper.text()).toContain('120.00 CNY')
    expect(wrapper.text()).toContain('超过后自动分批查完')
    const form = wrapper.get<HTMLFormElement>('form')
    expect(form.element.checkValidity()).toBe(true)
    form.element.requestSubmit()
    await flushPromises()
    expect(api.requestJson.mock.calls[1][1].method).toBe('PUT')
    expect(JSON.parse(api.requestJson.mock.calls[1][1].body).displayMultiplier).toBe(1.2)
  } finally {
    wrapper.unmount()
  }
})
