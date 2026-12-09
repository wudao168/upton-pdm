<script setup lang="ts">
import { onBeforeMount, onBeforeUnmount, provide, ref, type ComponentPublicInstance } from 'vue'
import { panelHeaderActionsKey } from '../panelHeaderActions'

const actionTarget = ref<HTMLElement>()
const panel = ref<HTMLElement>()
let opener: HTMLElement | null = null
onBeforeMount(() => {
  const active = document.activeElement
  opener = active instanceof HTMLElement && active !== document.body ? active : null
})
onBeforeUnmount(() => {
  if (opener?.isConnected && panel.value?.contains(document.activeElement)) opener.focus({ preventScroll: true })
})
provide(panelHeaderActionsKey, actionTarget)
function setActionTarget(element: Element | ComponentPublicInstance | null) {
  actionTarget.value = element instanceof HTMLElement ? element : undefined
}
</script>

<template>
  <section ref="panel" class="pdm-custom-drawer">
    <slot name="header" v-bind="{ setActionTarget }" />
    <slot />
  </section>
</template>
