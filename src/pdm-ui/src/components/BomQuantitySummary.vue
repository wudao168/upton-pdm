<script setup lang="ts">
import { computed } from 'vue'
import { bomQuantityColumns, sumBomQuantities, type BomQuantities } from '../bomQuantities'

const props = defineProps<{ rows: readonly BomQuantities[]; label?: string }>()
const totals = computed(() => sumBomQuantities(props.rows))
</script>

<template>
  <div class="bom-quantity-summary" role="group" :aria-label="label || '物料数量汇总'">
    <span v-if="label" class="summary-label">{{ label }}</span>
    <span v-for="{ key, label: title } in bomQuantityColumns" :key="key">
      {{ title }} <strong :class="{ reviewing: key === 'inReviewQuantity' && totals[key] > 0 }">{{ totals[key] }}</strong>
    </span>
  </div>
</template>

<style scoped>
.bom-quantity-summary {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 16px;
  min-width: 0;
  color: var(--pdm-muted);
  font: var(--pdm-font-size-body)/1.6 var(--pdm-font-ui);
}
.bom-quantity-summary span { white-space: nowrap; }
.bom-quantity-summary strong, .summary-label { color: var(--pdm-text); font-variant-numeric: tabular-nums; }
.bom-quantity-summary .reviewing { color: var(--pdm-orange); }
</style>
