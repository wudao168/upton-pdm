<script setup lang="ts">
import type { BomItem } from '../types'
import { computed } from 'vue'
import { sharedDrawingLabel } from '../materialCopy'
const props = defineProps<{ rows: { item: BomItem; quantity: number }[]; netChange?: boolean; label: string }>()
const processLabel = computed(() => sharedDrawingLabel(props.rows.map(row => row.item)))
</script>

<template>
  <table class="release-review-bom-table pdm-fit-columns" :aria-label="label">
    <colgroup><col style="width:83.333333%"><col style="width:16.666667%"></colgroup>
    <thead><tr><th>物料 / 型号</th><th>{{ netChange ? '变更' : '总量' }}</th></tr></thead>
    <tbody><tr v-for="(row,index) in rows" :key="row.item.id || index" :data-review-item="[row.item.id, ...(row.item.summaryItemIds ?? [])].join(' ')">
      <td>{{ row.item.name }}<small>{{ row.item.specification || row.item.drawingNumber }}</small>
        <small v-if="processLabel(row.item)">{{ processLabel(row.item) }} · {{ row.item.drawingNumber || '待分配料号' }}</small>
      </td><td>{{ netChange && row.quantity > 0 ? '+' + row.quantity : row.quantity }}</td>
    </tr></tbody>
  </table>
</template>

<style scoped>
.release-review-bom-table{width:100%;table-layout:fixed}
.release-review-bom-table th,.release-review-bom-table td{padding:6px 4px;text-align:left;vertical-align:middle;overflow-wrap:anywhere}
.release-review-bom-table small{display:block;overflow-wrap:anywhere}
</style>
