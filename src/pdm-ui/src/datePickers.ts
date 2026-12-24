import { ElDatePicker, datePickerProps, type DatePickerInstance, type DatePickerProps } from 'element-plus'
import { defineComponent, h, ref, type App } from 'vue'

const dateTypes = new Set(['date', 'datetime-local', 'month', 'week', 'time'])

export const PdmDatePicker = defineComponent({
  name: 'PdmDatePicker',
  inheritAttrs: false,
  props: {
    ...datePickerProps,
    placement: { ...datePickerProps.placement, default: 'bottom-start' as const },
    // 视口边缘优先换对齐边，垂直空间不足时再向上展开。
    fallbackPlacements: {
      ...datePickerProps.fallbackPlacements,
      default: (): DatePickerProps['fallbackPlacements'] => ['bottom-end', 'top-start', 'top-end'],
    },
  },
  setup(props, { attrs, slots, expose }) {
    const picker = ref<DatePickerInstance>()
    expose({
      focus: () => picker.value?.focus(),
      blur: () => picker.value?.blur(),
      handleOpen: () => picker.value?.handleOpen(),
      handleClose: () => picker.value?.handleClose(),
    })
    return () => h(ElDatePicker, { ...attrs, ...props, ref: picker }, slots)
  },
})

export function installDatePickers(app: App, owner: Document = document) {
  app.component('ElDatePicker', PdmDatePicker)
  function openPicker(event: MouseEvent) {
    const input = event.target
    if (!(input instanceof HTMLInputElement) || !dateTypes.has(input.type)
      || event.defaultPrevented || event.button !== 0 || event.detail === 0
      || input.readOnly || input.matches(':disabled, [aria-disabled="true"]')
      || typeof input.showPicker !== 'function') return
    try {
      input.focus({ preventScroll: true })
      input.showPicker()
      // 避免原生选择器图标再执行一次默认操作，导致刚打开的面板被关闭。
      event.preventDefault()
    } catch {
      // 浏览器不允许打开时保留原有交互，不拦截键盘或原生选择器图标。
    }
  }
  owner.addEventListener('click', openPicker, true)
  app.onUnmount(() => owner.removeEventListener('click', openPicker, true))
}
