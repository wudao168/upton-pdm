<script setup lang="ts">
import { ref, shallowRef } from 'vue'

const hours = defineModel<number | ''>({ required: true })
const shortcutMaxHours = 12
const reboundAt = ref<number>()
const gesture = shallowRef<{
  pointerId: number
  buttons: HTMLButtonElement[]
  edges: number[]
  previous: number | ''
  selected: number
}>()

function startSelection(event: PointerEvent) {
  if (gesture.value || !event.isPrimary || event.button !== 0 || !(event.target instanceof Element)) return
  const button = event.target.closest<HTMLButtonElement>('button[data-hours]')
  if (!button || button.matches(':disabled')) return

  const group = event.currentTarget as HTMLElement
  const buttons = Array.from(group.querySelectorAll<HTMLButtonElement>('button[data-hours]'))
  const bounds = buttons.map(item => item.getBoundingClientRect())
  const selected = Number(button.dataset.hours)
  group.setPointerCapture(event.pointerId)
  // Measure once per gesture. The animated boxes may move visually without shifting the hit zones.
  gesture.value = { pointerId: event.pointerId, buttons, previous: hours.value, selected,
    edges: bounds.slice(1).map((bound, index) => (bound.left + bounds[index]!.right) / 2) }
  reboundAt.value = undefined
  hours.value = selected
}

function moveSelection(event: PointerEvent) {
  const active = gesture.value
  if (!active || active.pointerId !== event.pointerId || active.buttons[0]?.matches(':disabled')) return
  const edge = active.edges.findIndex(right => event.clientX < right)
  const selected = edge === -1 ? shortcutMaxHours : edge + 1
  if (active.selected === selected) return
  active.selected = selected
  hours.value = selected
}

function finishSelection(event: PointerEvent) {
  const active = gesture.value
  if (!active || active.pointerId !== event.pointerId) return
  gesture.value = undefined
  const button = active.buttons[active.selected - 1]
  if (!button || button.matches(':disabled')) return
  if (event.type === 'pointerup') {
    reboundAt.value = active.selected
    if (event.pointerType === 'mouse') button.focus({ preventScroll: true })
  } else if (hours.value === active.selected) {
    hours.value = active.previous
  }
}

function selectWithKeyboard(event: MouseEvent, value: number) {
  // Pointer input is resolved by the captured gesture. Native keyboard activation still clicks.
  if (event.detail === 0) hours.value = value
}
</script>

<template>
  <div class="wh-day-hours-picker" role="group" aria-label="快捷填写工时"
    :style="{ '--wh-segments': shortcutMaxHours }" :class="{ 'is-dragging': gesture }"
    @pointerdown="startSelection" @pointermove="moveSelection"
    @pointerup="finishSelection" @pointercancel="finishSelection" @lostpointercapture="finishSelection">
    <button v-for="value in shortcutMaxHours" :key="value" class="wh-day-hours-segment" type="button"
      :data-hours="value" :aria-label="value + '小时'" :title="value + '小时'" :aria-pressed="hours === value"
      :class="{ 'is-filled': hours !== '' && value <= hours, 'is-rebounding': reboundAt === value }"
      @click="selectWithKeyboard($event, value)" @animationend.self="reboundAt = undefined">{{ value }}</button>
  </div>
</template>

<style scoped>
.wh-day-hours-picker {
  --pdm-control-gap: 2px;
  display: grid;
  min-width: 0;
  grid-template-columns: repeat(var(--wh-segments), minmax(0, 1fr));
  gap: var(--pdm-control-gap);
  touch-action: pan-y;
  user-select: none;
}
.wh-day-hours-picker .wh-day-hours-segment {
  box-sizing: border-box;
  display: grid;
  place-items: center;
  min-width: 0;
  min-height: 26px;
  padding: 0;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 10px;
  background: var(--pdm-table-header);
  color: var(--pdm-text);
  font: inherit;
  font-size: 11px;
  font-variant-numeric: tabular-nums;
  cursor: pointer;
}
.wh-day-hours-picker .wh-day-hours-segment.is-filled {
  background: #99d900;
  color: #222;
}
.wh-day-hours-picker .wh-day-hours-segment:is([aria-pressed="true"], :hover:not(:disabled)) {
  border-color: var(--pdm-theme-accent);
}
.wh-day-hours-segment[aria-pressed="true"] {
  font-weight: 700;
}
.wh-day-hours-segment:focus-visible {
  outline: 2px solid var(--pdm-theme-accent);
  outline-offset: 1px;
}
.wh-day-hours-picker:has(.wh-day-hours-segment:disabled) {
  opacity: .55;
}
.wh-day-hours-picker .wh-day-hours-segment:disabled {
  cursor: default;
}
.wh-day-hours-picker.is-dragging .wh-day-hours-segment:not(:disabled) {
  cursor: grabbing;
}
@media (prefers-reduced-motion: no-preference) {
  .wh-day-hours-picker.is-dragging .wh-day-hours-segment[aria-pressed="true"] {
    transform: scale(.92);
  }
  .wh-day-hours-segment.is-rebounding {
    animation: work-hour-release 320ms ease-out;
  }
  @keyframes work-hour-release {
    0% { transform: scale(.92); }
    45% { transform: translateY(-3px) scale(1.07); }
    72% { transform: translateY(1px) scale(.98); }
    100% { transform: none; }
  }
}
</style>
