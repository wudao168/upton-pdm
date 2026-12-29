<script setup lang="ts">
import { bomQuantityColumns, bomQuantityText, type BomQuantities } from '../bomQuantities'

defineProps<{ row?: BomQuantities }>()
</script>

<template>
  <td v-for="{ key } in bomQuantityColumns" :key="key" class="is-release-centered"
    :class="{ reviewing: key === 'inReviewQuantity' && row?.inReviewQuantity }"
    :title="row ? bomQuantityText(row) : '当前行未计入已保存的物料需求。'">{{ row ? row[key] ?? 0 : '—' }}</td>
</template>

<style scoped>
.reviewing { color: var(--pdm-orange); font-weight: 600; }
</style>
