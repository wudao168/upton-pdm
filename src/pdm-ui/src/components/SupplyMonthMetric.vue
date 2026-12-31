<script setup lang="ts">
import { computed } from 'vue'
import { detailKey, metricText, ratios, titles, type MonthValues } from '../supplyMonth'
const props = defineProps<{ values: MonthValues; metric: string }>()
defineEmits<{ open: [metric: string] }>()
const ratio = computed(() => ratios[props.metric])
</script>

<template>
  <span class="supply-month__metric">
    <button type="button" :disabled="!values[detailKey(metric)]" :title="'查看' + titles[metric] + '明细'"
      @click="$emit('open', detailKey(metric))">{{ metricText(values, metric) }}</button>
    <small v-if="ratio && values[ratio[1]]">(
      <button type="button" :title="titles[ratio[0]]" :aria-label="titles[ratio[0]] + '明细'" :disabled="!values[ratio[0]]"
        @click="$emit('open', ratio[0])">{{ values[ratio[0]] || 0 }}</button> /
      <button type="button" :title="titles[ratio[1]]" :aria-label="titles[ratio[1]] + '明细'"
        @click="$emit('open', ratio[1])">{{ values[ratio[1]] }}</button>
    )</small>
  </span>
</template>
