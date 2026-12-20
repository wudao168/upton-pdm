<script setup lang="ts">
import { ChevronDown } from '@lucide/vue'

const value = defineModel<string>({ required: true })
defineProps<{
  field: { label: string; unit: string; options?: readonly number[] }
  disabled: boolean
  list?: boolean
}>()
</script>

<template>
  <div class="power-number" :class="{ 'in-list': list, 'has-options': field.options }">
    <input type="number" min="0" step="any" :aria-label="(list ? '列表' : '') + field.label"
      :disabled="disabled" :value="value" @input="value = ($event.target as HTMLInputElement).value">
    <span v-if="field.options && !disabled" class="presets">
      <ChevronDown :size="14" aria-hidden="true" />
      <select :aria-label="(list ? '列表' : '') + '常用' + field.label" :value="value"
        @change="value = ($event.target as HTMLSelectElement).value">
        <option value="" disabled>常用{{ field.label }}</option>
        <option v-for="number in field.options" :key="number" :value="String(number)">{{ number }} {{ field.unit }}</option>
      </select>
    </span>
  </div>
</template>

<style scoped>
.power-number{position:relative;width:100%;min-width:0}
.in-list{max-width:220px;margin-inline:auto}
.power-number input{box-sizing:border-box;width:100%;min-width:0;height:24px;padding:0 3px;border:1px solid var(--pdm-container-border,var(--pdm-border));border-radius:999px;text-align:center;appearance:textfield;background:var(--pdm-surface);color:var(--pdm-text);font:inherit}
.power-number:not(.in-list) input{font-size:16px;font-weight:600}
.power-number input::-webkit-inner-spin-button,.power-number input::-webkit-outer-spin-button{-webkit-appearance:none;margin:0}
.power-number input:disabled{background:var(--el-disabled-bg-color);color:var(--el-disabled-text-color)}
.has-options input:enabled{padding-right:19px}
.in-list.has-options input:enabled{padding-left:19px}
.presets{position:absolute;inset:1px 1px 1px auto;display:grid;place-items:center;width:20px;color:var(--pdm-muted)}
.presets select{position:absolute;inset:0;width:100%!important;min-width:0!important;height:100%!important;opacity:0;cursor:pointer}
.presets:focus-within,.power-number input:focus-visible{outline:1px solid var(--pdm-theme-accent);border-radius:999px}
</style>
