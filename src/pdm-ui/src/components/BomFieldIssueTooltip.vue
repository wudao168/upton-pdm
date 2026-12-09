<script setup lang="ts">
import { computed, shallowRef } from 'vue'
import { ElTooltip } from 'element-plus'

const active = shallowRef<{ cell: HTMLElement; message: () => string }>()
const text = computed(() => active.value?.message())

function show(cell: HTMLElement, message: () => string) {
  active.value = { cell, message }
}

function hide() {
  active.value = undefined
}

defineExpose({ show, hide })
</script>

<template>
  <ElTooltip v-if="active && text" virtual-triggering :virtual-ref="active.cell" :visible="true"
    :enterable="false" :persistent="false" transition="" placement="top" :content="text" popper-class="pdm-bom-field-tooltip" />
</template>

<style>
.pdm-bom-field-tooltip { max-width: min(360px, 90vw); white-space: pre-line; overflow-wrap: anywhere; pointer-events: none; }
</style>
