<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue'

const root = ref<HTMLDetailsElement>()
const panel = ref<HTMLDivElement>()
let observer: ResizeObserver | undefined

// 滚动工具栏会裁切绝对定位的菜单。保持菜单在 details 内，保留键盘导航和表单焦点。
function positionPanel() {
  const menu = panel.value
  const trigger = root.value?.querySelector('summary')
  if (!root.value?.open || !trigger || !menu) return
  const rect = trigger.getBoundingClientRect()
  const margin = 8
  const gap = 4
  const below = window.innerHeight - rect.bottom - gap - margin
  const above = rect.top - gap - margin
  const up = below < menu.scrollHeight + 2 && above > below
  const left = Math.max(margin, Math.min(rect.left, window.innerWidth - menu.offsetWidth - margin))
  menu.style.left = `${left}px`
  menu.style.maxHeight = `${Math.max(0, up ? above : below)}px`
  menu.style.top = up ? 'auto' : `${rect.bottom + gap}px`
  menu.style.bottom = up ? `${window.innerHeight - rect.top + gap}px` : 'auto'
}

function onScroll(event: Event) {
  if (event.target !== panel.value) positionPanel()
}

function cleanup() {
  document.removeEventListener('pointerdown', outside)
  document.removeEventListener('scroll', onScroll, true)
  window.removeEventListener('resize', positionPanel)
  observer?.disconnect()
  observer = undefined
}
function close(restoreFocus = false) {
  if (!root.value?.open) return
  root.value.open = false
  if (restoreFocus) root.value.querySelector('summary')?.focus()
}
function outside(event: PointerEvent) {
  if (!root.value?.contains(event.target as Node)) close()
}
function toggle() {
  cleanup()
  if (!root.value?.open) return
  document.addEventListener('pointerdown', outside)
  if (!panel.value) return
  positionPanel()
  document.addEventListener('scroll', onScroll, true)
  window.addEventListener('resize', positionPanel)
  observer = new ResizeObserver(positionPanel)
  observer.observe(root.value)
  observer.observe(panel.value)
}
function activate(event: MouseEvent) {
  const button = (event.target as Element).closest('button')
  if (button && !button.disabled && button.getAttribute('aria-disabled') !== 'true') close()
}
onBeforeUnmount(cleanup)
</script>

<template>
  <details ref="root" class="pdm-more-actions" @toggle="toggle" @keydown.esc.stop.prevent="close(true)">
    <summary>更多操作</summary>
    <div ref="panel" class="is-floating" @click="activate"><slot /></div>
  </details>
</template>

<style scoped>
.pdm-more-actions[open] > .is-floating {
  position: fixed;
  right: auto;
  box-sizing: border-box;
  max-width: calc(100vw - 16px);
  overflow-y: auto;
  overscroll-behavior: contain;
}
.is-floating > :slotted(*) { flex-shrink: 0; }
</style>
