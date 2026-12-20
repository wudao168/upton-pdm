import { flushPromises, mount } from '@vue/test-utils'
import { computed, defineComponent, h, inject, provide, ref, watchEffect, type InjectionKey, type Ref } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import DesignTools from '../src/components/DesignTools.vue'
import { readCycleTimeScheme, type CycleTimeSchemeIdentity } from '../src/designTools/cycleTimeHistory'
import { DRAFT_SUFFIX, schemeStorageKey } from '../src/designTools/cycleTimeScheme'

vi.mock('../src/api', () => ({ requestJson: vi.fn().mockResolvedValue(undefined) }))
vi.mock('../src/designTools/cycleTimeHistory', async importOriginal => ({
  ...await importOriginal<typeof import('../src/designTools/cycleTimeHistory')>(),
  readCycleTimeScheme: vi.fn(),
}))

const selection: InjectionKey<Ref<string | undefined>> = Symbol('selected tab')
const Tabs = defineComponent({
  props: { modelValue: String },
  emits: ['update:modelValue'],
  setup(props, { slots }) {
    provide(selection, computed(() => props.modelValue))
    return () => h('div', { 'data-selected': props.modelValue }, slots.default?.())
  },
})
const Pane = defineComponent({
  props: { name: String, lazy: Boolean },
  setup(props, { slots }) {
    const active = inject(selection)
    const loaded = ref(false)
    watchEffect(() => { if (!props.lazy || active?.value === props.name) loaded.value = true })
    return () => loaded.value ? h('div', { 'data-pane': props.name }, slots.default?.()) : null
  },
})
const History = defineComponent({ emits: ['open'], render: () => h('div') })
const Calculator = defineComponent({
  props: { initialRecord: Object },
  setup(props, { expose, slots }) {
    const id = ref((props.initialRecord as CycleTimeSchemeIdentity | undefined)?.id)
    expose({ getSchemeSnapshot: () => ({}), getRecordId: () => id.value, isSaving: () => false })
    return () => h('div', [h('button', { 'data-clear': '', onClick: () => { id.value = undefined } }, '清空'), slots['tab-actions']?.()])
  },
})

const id = '01234567-89ab-4567-89ab-0123456789ab'
const otherId = '23456789-abcd-4567-89ab-0123456789ab'
const scope = 'cycle-tab-test'
const snapshot = {
  id, savedAt: '2026-12-09T00:00:00Z', projectName: '测试项目', projectNumber: '',
  customer: '', productName: '', requiredCycleTime: null, author: '', scheme: {},
}
const read = vi.mocked(readCycleTimeScheme)
const schemeTabs = (view: ReturnType<typeof setup>) =>
  view.findAllComponents(Tabs).find(tab => tab.classes('design-tools__panes'))!
const showHistory = (view: ReturnType<typeof setup>) =>
  schemeTabs(view).vm.$emit('update:modelValue', 'scheme-history')

function setup() {
  return mount(DesignTools, {
    props: { scope, token: 'test', author: '测试', active: true },
    global: { stubs: { ElTabs: Tabs, ElTabPane: Pane, CycleTimeSchemeHistory: History, CycleTimeCalculator: Calculator, GageStudy: true } },
  })
}

beforeEach(() => {
  localStorage.clear()
  read.mockReset()
  read.mockResolvedValue(snapshot)
})
afterEach(() => localStorage.clear())

it('deduplicates rapid repeats and returns to the mounted editor without rereading', async () => {
  const wrapper = setup()
  try {
    await flushPromises()
    showHistory(wrapper)
    await flushPromises()
    const history = wrapper.getComponent(History)
    history.vm.$emit('open', id)
    history.vm.$emit('open', id.toUpperCase())
    expect(read).toHaveBeenCalledTimes(1)
    await flushPromises()
    const editor = wrapper.findAllComponents(Calculator).at(-1)!
    const editorPane = editor.element.parentElement!.getAttribute('data-pane')
    expect(editorPane).toMatch(/^calculator-/)

    showHistory(wrapper)
    await flushPromises()
    history.vm.$emit('open', id)
    await flushPromises()
    expect(schemeTabs(wrapper).props('modelValue')).toBe(editorPane)
    expect(wrapper.findAllComponents(Calculator).at(-1)!.element).toBe(editor.element)
    expect(read).toHaveBeenCalledTimes(1)

    await editor.get('[data-clear]').trigger('click')
    showHistory(wrapper)
    await flushPromises()
    history.vm.$emit('open', id)
    await flushPromises()
    expect(read).toHaveBeenCalledTimes(2)
    expect(schemeTabs(wrapper).props('modelValue')).not.toBe(editorPane)
  } finally {
    wrapper.unmount()
  }
})

it('closes a history tab without deleting its draft and reopens it at the current saved revision', async () => {
  const wrapper = setup()
  try {
    await flushPromises()
    showHistory(wrapper)
    await flushPromises()
    const history = wrapper.getComponent(History)
    history.vm.$emit('open', id)
    await flushPromises()
    const tabId = schemeTabs(wrapper).props('modelValue')!
    const pane = wrapper.get(`[data-pane="${tabId}"]`)
    const draftKey = schemeStorageKey(`${scope}:${tabId}`, DRAFT_SUFFIX)
    const draft = JSON.stringify({ record: { id, savedAt: snapshot.savedAt }, scheme: { notes: '未保存的备注' } })
    localStorage.setItem(draftKey, draft)
    expect(pane.findAll('button').map(button => button.text())).not.toContain('删除')
    await pane.findAll('button').find(button => button.text() === '关闭')!.trigger('click')
    expect(wrapper.find(`[data-pane="${tabId}"]`).exists()).toBe(false)
    expect(localStorage.getItem(draftKey)).toBe(draft)
    expect(read).toHaveBeenCalledTimes(1)

    showHistory(wrapper)
    await flushPromises()
    history.vm.$emit('open', id)
    await flushPromises()
    expect(read).toHaveBeenCalledTimes(2)
    expect(schemeTabs(wrapper).props('modelValue')).toBe(tabId)
    expect(localStorage.getItem(draftKey)).toBe(draft)
  } finally {
    wrapper.unmount()
  }
})

it('reactivates a restored, still inactive editor using its saved draft identity', async () => {
  const restoredId = 'calculator-1234'
  localStorage.setItem(schemeStorageKey(scope, 'tabs.v1'), JSON.stringify({
    tabs: [{ id: restoredId, title: '同名方案', fallbackTitle: '同名方案' }],
  }))
  localStorage.setItem(schemeStorageKey(`${scope}:${restoredId}`, DRAFT_SUFFIX),
    JSON.stringify({ record: { id, savedAt: snapshot.savedAt }, scheme: { notes: 'a'.repeat(250_000) } }))
  const wrapper = setup()
  try {
    await flushPromises()
    showHistory(wrapper)
    await flushPromises()
    expect(wrapper.find(`[data-pane="${restoredId}"]`).exists()).toBe(false)
    const history = wrapper.getComponent(History)
    history.vm.$emit('open', id.toUpperCase())
    await flushPromises()
    expect(schemeTabs(wrapper).props('modelValue')).toBe(restoredId)
    expect(read).not.toHaveBeenCalled()

    showHistory(wrapper)
    await flushPromises()
    read.mockResolvedValueOnce({ ...snapshot, id: otherId })
    history.vm.$emit('open', otherId)
    await flushPromises()
    expect(read).toHaveBeenCalledTimes(1)
    expect(schemeTabs(wrapper).props('modelValue')).not.toBe(restoredId)
  } finally {
    wrapper.unmount()
  }
})

it('切换工具分类保留节拍方案和质量工具的选择，只激活当前分析', async () => {
  const wrapper = setup()
  try {
    await flushPromises()
    const groups = wrapper.getComponent(Tabs)
    const editor = wrapper.getComponent(Calculator)
    expect(editor.attributes('active')).toBe('true')
    const switchGroup = async (name: string) => {
      groups.vm.$emit('update:modelValue', name)
      await flushPromises()
    }
    await switchGroup('quality')
    expect(editor.attributes('active')).toBe('false')
    const quality = wrapper.findAllComponents(Tabs).find(tab => tab.attributes('aria-label') === '质量工具')!
    expect(quality.props('modelValue')).toBe('gage')
    quality.vm.$emit('update:modelValue', 'machine')
    await switchGroup('design')
    expect(wrapper.getComponent(Calculator).element).toBe(editor.element)
    expect(editor.attributes('active')).toBe('true')
    await switchGroup('quality')
    expect(quality.props('modelValue')).toBe('machine')
  } finally {
    wrapper.unmount()
  }
})
