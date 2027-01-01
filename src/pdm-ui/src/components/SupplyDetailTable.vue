<script setup lang="ts">
defineProps<{ columns: string[]; empty?: boolean; minWidth?: number; label?: string; readableWidth?: number }>()
</script>

<template>
  <div class="supply-detail-grid">
    <table :aria-label="label" :data-pdm-min-width="readableWidth" :style="minWidth ? { minWidth: minWidth + 'px' } : undefined">
      <thead><tr><th v-for="(column, i) in columns" :key="i" scope="col">{{ column }}</th></tr></thead>
      <tbody><tr v-if="empty"><td :colspan="columns.length" class="pdm-empty-info">暂无记录</td></tr><slot v-else /></tbody>
    </table>
  </div>
</template>
