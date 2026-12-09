<script setup lang="ts">
import { computed } from 'vue'
import { fmt, type Analysis } from '../gageStudy'

const props = defineProps<{ a: Analysis; unit: string }>()
const chart = computed(() => {
  const { values, x, width, n, mean, sd } = props.a
  const lo = x - width / 2, hi = x + width / 2
  const min = Math.min(lo, ...values), max = Math.max(hi, ...values)
  const y = (value: number) => 100 * (1 - (value - min) / (max - min || sd))
  const points = values.map((v, i) => ({ x: 100 * i / (n - 1), y: y(v), v }))
  const levels = [hi, x, lo].map(v => ({ text: fmt(v), y: y(v) }))

  const bins = Math.ceil(Math.sqrt(n))
  const from = Math.min(...values, mean - 3.5 * sd), to = Math.max(...values, mean + 3.5 * sd)
  const step = (to - from) / bins
  const counts = Array<number>(bins).fill(0)
  for (const v of values) counts[Math.min(bins - 1, Math.floor((v - from) / step))]++
  const peak = n * step / sd / Math.sqrt(2 * Math.PI)
  const ceil = Math.ceil(Math.max(peak, ...counts))
  const h = (v: number) => 100 * v / ceil
  const curve = Array.from({ length: 101 }, (_, i) =>
    [i, 100 - h(peak * Math.exp(-0.5 * ((from + i / 100 * (to - from) - mean) / sd) ** 2))]).join(' ')
  const gutter = Math.max(String(ceil).length, ...levels.map(level => level.text.length)) + 1
  return { points, line: points.map(p => [p.x, p.y]).join(' '), levels, counts, curve, h, ceil, from, to, step, gutter }
})
</script>
<template>
<div class="gs-charts" :style="{ '--gs-axis-gutter': chart.gutter + 'ch' }">
  <section>
    <h3>测量运行图 · {{unit}} <small>实线为参考值，虚线为允许偏差界限</small></h3>
    <div class="gs-chart-frame gs-run-frame"><div class="gs-plot">
      <svg class="gs-axes" role="img" aria-label="按测量次序显示读数和允许偏差">
        <g v-for="(level,i) in chart.levels" :key="i">
          <line x1="0" x2="100%" :y1="level.y+'%'" :y2="level.y+'%'" :stroke="i===1?'var(--pdm-action-confirm)':'var(--pdm-orange)'" :stroke-dasharray="i===1?'':'5 4'"/>
          <text dx="-5" :y="level.y+'%'" dominant-baseline="central" text-anchor="end">{{level.text}}</text>
        </g>
        <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
          <polyline :points="chart.line" fill="none" stroke="var(--pdm-theme-accent)" stroke-width="1.8" vector-effect="non-scaling-stroke"/>
        </svg>
        <circle v-for="(p,i) in chart.points" :key="i" :cx="p.x+'%'" :cy="p.y+'%'" :r="a.n>100?1.5:3" fill="var(--pdm-theme-accent)"><title>第 {{i+1}} 次 · {{p.v}} {{unit}}</title></circle>
        <text v-for="i in 6" :key="i" :x="20*(i-1)+'%'" y="100%" dy="1.35em" :text-anchor="i===1?'start':i===6?'end':'middle'">{{1+Math.round((a.n-1)*(i-1)/5)}}</text>
        <text x="50%" y="100%" dy="2.65em" text-anchor="middle">测量序号</text>
      </svg>
    </div></div>
  </section>
  <section>
    <h3>测量值分布 · {{unit}} <small>频数与正态拟合曲线</small></h3>
    <div class="gs-chart-frame"><div class="gs-plot">
      <svg class="gs-axes" role="img" aria-label="测量频数直方图与正态拟合曲线">
        <g v-for="tick in [0,Math.round(chart.ceil/2),chart.ceil]" :key="tick">
          <line x1="0" x2="100%" :y1="100-chart.h(tick)+'%'" :y2="100-chart.h(tick)+'%'" stroke="var(--pdm-border)"/>
          <text dx="-5" :y="100-chart.h(tick)+'%'" dominant-baseline="central" text-anchor="end">{{tick}}</text>
        </g>
        <rect v-for="(count,i) in chart.counts" :key="i" :x="100*i/chart.counts.length+'%'" :width="100/chart.counts.length+'%'" :height="chart.h(count)+'%'" :y="100-chart.h(count)+'%'" fill="var(--pdm-theme-accent)" fill-opacity=".43" stroke="var(--pdm-surface)" stroke-width="1"><title>{{fmt(chart.from+i*chart.step)}} ～ {{fmt(chart.from+(i+1)*chart.step)}} · {{count}} 次</title></rect>
        <svg viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
          <polyline :points="chart.curve" fill="none" stroke="var(--pdm-theme-accent)" stroke-width="2" vector-effect="non-scaling-stroke"/>
        </svg>
        <text v-for="i in 5" :key="i" :class="{ 'gs-minor-tick': i % 2 === 0 }" :x="25*(i-1)+'%'" y="100%" dy="1.35em" :text-anchor="i===1?'start':i===5?'end':'middle'">{{fmt(chart.from+(chart.to-chart.from)*(i-1)/4,6)}}</text>
      </svg>
    </div></div>
  </section>
</div>
</template>
