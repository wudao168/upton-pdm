<script setup lang="ts">
import type { Portfolio } from '../portfolio'
import PortfolioChart from './PortfolioChart.vue'

defineProps<{ data: Portfolio; filter: number }>()
defineEmits<{ 'update:filter': [index: number] }>()
</script>

<template>
  <div v-if="data.empty" role="status" :class="data.metrics.length ? 'board-note' : 'board-empty'">{{ data.empty }}</div>
  <div v-if="data.metrics.length" class="portfolio-metrics">
    <article v-for="item in data.metrics" :key="item.label" class="pdm-stat-card" :class="item.tone && 'is-' + item.tone">
      <span class="pdm-stat-card__label">
        <i class="pdm-stat-card__icon"><component :is="item.icon" :size="15" aria-hidden="true" /></i>
        {{ item.label }}
      </span>
      <strong v-if="item.value == null">—</strong>
      <strong v-else-if="item.unit === '%'">{{ item.value.toFixed(1) }}%</strong>
      <strong v-else>{{ item.value }}<small>{{ item.unit }}</small></strong>
      <em class="pdm-stat-card__detail">{{ item.detail }}</em>
    </article>
  </div>
  <div v-if="data.charts.length" class="portfolio-grid">
    <PortfolioChart v-for="chart in data.charts" :key="chart.name" :chart="chart"
      :filter="filter" @choose="$emit('update:filter',$event)" />
  </div>
</template>
