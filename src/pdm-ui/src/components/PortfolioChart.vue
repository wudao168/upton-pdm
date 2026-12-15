<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { chartMaximum, chartNumber, chartSegments } from '../reportCharts'
import { blue, percent, type BoardChart } from '../portfolio'

const props = defineProps<{ chart: BoardChart; filter: number }>()
defineEmits<{ choose: [index: number] }>()
const plot = ref<HTMLElement>()
const width = ref(400), height = ref(144)
let observer: ResizeObserver | undefined
onMounted(() => {
  if (!plot.value || typeof ResizeObserver === 'undefined') return
  observer = new ResizeObserver(([{contentRect}]) => {
    width.value = Math.max(1, Math.floor(contentRect.width))
    height.value = Math.max(1, Math.floor(contentRect.height))
  })
  observer.observe(plot.value)
})
onBeforeUnmount(() => observer?.disconnect())

const row = computed(() => props.chart.rows[0])
const values = computed(() => props.chart.rows.flat().filter((v): v is number => v != null))
const peak = computed(() => Math.max(1,...values.value))
const total = computed(() => values.value.reduce((s,v) => s + v,0))
const color = (i:number) => props.chart.colors?.[i] ?? blue
const display = (v:number|null) => v == null ? '—' : props.chart.unit === '%' ? percent(v) : chartNumber(v)
const tip = (i:number,j:number,v:number|null) =>
  [props.chart.labels[i],props.chart.legend?.[j],v == null ? '暂无数据' : display(v) + (props.chart.unit === '%' ? '' : props.chart.unit)].filter(Boolean).join(' · ')

const axes = computed(() => {
  const { labels, rows, unit, kind } = props.chart
  const isBar = kind === 'bars'
  const max = unit === '%' ? 100 : 2 * Math.ceil(chartMaximum(values.value) / 2)
  const min = unit === '%' ? Math.min(80,Math.floor(Math.min(...values.value) / 20) * 20) : 0
  const ticks = [max, (max+min)/2, min]
  const left = 10 + Math.max(...ticks.map(v => display(v).length)) * 7
  const right = width.value - (isBar ? 3 : 18)
  const bottom = height.value - 24
  const range = Math.max(1, bottom-17)
  const step = (right - left) / (labels.length - (isBar ? 0 : 1))
  const x = (i:number) => left + (i + (isBar ? 0.5 : 0)) * step
  const y = (v:number) => bottom - range * (v-min)/(max-min)
  const bar = Math.max(1,Math.min(42, step * (rows.length > 1 ? 0.72 : 0.5) / rows.length - 2))
  const center = (i:number,j:number) => x(i) + (j - (rows.length-1)/2) * (bar+2)
  return { ticks, left, right, bottom, x, y, bar, center }
})
const arcs = computed(() => {
  let offset = 0
  return row.value.map((value,i) => {
    const size = total.value ? 100 * (value ?? 0) / total.value : 0
    const arc = { size, offset, color:color(i) }
    offset += size
    return arc
  })
})
function cellStyle(v:number|null) {
  if (v == null) return
  const strength = v / peak.value
  return {
    backgroundColor: 'color-mix(in srgb, ' + (props.chart.risk ? '#e95f3a' : '#009f82') + ' ' +
      (6 + strength*87) + '%, var(--pdm-surface))',
    color: strength > 0.7 ? '#fff' : undefined,
  }
}
</script>

<template>
  <section class="portfolio-chart" :aria-label="chart.name">
    <header>
      <h2 :title="chart.description">{{ chart.name }}</h2>
      <div v-if="chart.options" class="portfolio-filter" role="group" :aria-label="chart.name">
        <button v-for="(option,i) in chart.options" :key="option" type="button" :aria-pressed="filter === i"
          @click="$emit('choose',i)">{{ option }}</button>
      </div>
      <div v-else-if="chart.legend" class="portfolio-legend">
        <span v-for="(label,i) in chart.legend" :key="label"><i :class="{ line:chart.kind === 'line' }" :style="{ background:color(i) }" />{{ label }}</span>
      </div>
      <span v-else>{{ chart.note ?? (chart.kind === 'bars' ? '单位 ' + chart.unit : '') }}</span>
    </header>
    <div class="portfolio-plot" ref="plot">
      <div v-if="!values.length" class="board-empty">{{ chart.unit === '%' ? '暂无可计算样本' : '暂无可用数据' }}</div>
      <svg v-else-if="chart.kind === 'bars' || chart.kind === 'line'" class="portfolio-axes" :viewBox="[0,0,width,height].join(' ')" :aria-label="chart.name">
        <g v-for="tick in axes.ticks" :key="tick">
          <line :x1="axes.left" :x2="axes.right" :y1="axes.y(tick)" :y2="axes.y(tick)" :stroke-dasharray="axes.bottom === axes.y(tick) ? 'none' : '3 4'" />
          <text :x="axes.left-6" :y="axes.y(tick)+4" text-anchor="end">{{ chartNumber(tick) }}{{ chart.unit === '%' ? '%' : '' }}</text>
        </g>
        <text v-for="(label,i) of chart.labels" :key="label" :x="axes.x(i)" :y="height-4" text-anchor="middle">{{ label }}</text>
        <g v-for="(series,j) in chart.rows" :key="j">
          <template v-if="chart.kind === 'line'">
            <path v-for="(path,k) in chartSegments(series,axes.x,axes.y)" :key="k" :d="path" fill="none" :stroke="color(j)" stroke-width="2.3" />
            <template v-for="(v,i) in series" :key="i">
              <circle v-if="v != null" :cx="axes.x(i)" :cy="axes.y(v)" :r="j ? 3 : 4.3" :stroke="color(j)" stroke-width="2">
                <title>{{ tip(i,j,v) }}</title>
              </circle>
            </template>
          </template>
          <template v-else>
            <g v-for="(v,i) in series" :key="i" text-anchor="middle">
              <template v-if="v != null">
                <rect :x="axes.center(i,j) - axes.bar/2" :y="axes.y(v)" :width="axes.bar"
                  :height="axes.bottom - axes.y(v)" :fill="color(j)" :rx="axes.bar * .31">
                  <title>{{ tip(i,j,v) }}</title>
                </rect>
                <text v-if="v || chart.rows.length === 1" class="bar-value" :x="axes.center(i,j)" :y="axes.y(v)-5">{{ display(v) }}</text>
              </template>
            </g>
          </template>
        </g>
      </svg>
      <div v-else-if="chart.kind === 'ring' || chart.kind === 'gauge'" class="portfolio-radial">
        <svg v-if="chart.kind === 'ring'" viewBox="0 0 140 140">
          <g fill="none" stroke-width="18" transform="rotate(-90 70 70)">
            <circle cx="70" cy="70" r="55" stroke="var(--board-track)" />
            <circle v-for="(arc,i) in arcs" :key="i" cx="70" cy="70" r="55" pathLength="100"
              :stroke="arc.color" :stroke-dasharray="arc.size + ' 100'" :stroke-dashoffset="-arc.offset">
              <title>{{ tip(i,0,row[i]) }}</title>
            </circle>
          </g>
          <text x="70" y="70" class="dial-value">{{ chartNumber(total) }}</text>
          <text x="70" y="91">{{ chart.caption }}</text>
        </svg>
        <svg v-else viewBox="0 0 200 128">
          <g fill="none" stroke-width="15" stroke-linecap="round">
            <path d="M18 96 A82 82 0 0 1 182 96" stroke="var(--board-track)" />
            <path v-if="chart.value" d="M18 96 A82 82 0 0 1 182 96" pathLength="100" :stroke="color(0)" :stroke-dasharray="chart.value + ' 100'" />
          </g>
          <text x="100" y="79" class="dial-value">{{ percent(chart.value ?? null) }}</text>
          <text x="100" y="100">{{ chart.caption }}</text>
          <text x="18" y="121">0%</text><text x="182" y="121">100%</text>
        </svg>
        <div class="portfolio-key">
          <span v-for="(label,i) in chart.labels" :key="label">
            <i :style="{ background:color(i) }" />{{ label }}<b>{{ display(row[i]) }}</b>
          </span>
        </div>
      </div>
      <div v-else-if="chart.kind === 'progress'" class="portfolio-track-list">
        <div v-for="(label,i) in chart.labels" :key="label">
          <span><component :is="chart.icons?.[i]" :size="15" />{{ label }}</span>
          <div><i :style="{ background:color(0),width: ((row[i] ?? 0) / (chart.unit === '%' ? 100 : peak) * 100) + '%' }" /></div>
          <b>{{ display(row[i]) }}</b>
        </div>
      </div>
      <div v-else class="portfolio-heat" :style="{gridTemplateColumns:'auto repeat(' + chart.columns?.length + ',1fr)'}">
        <span />
        <span v-for="col in chart.columns" :key="col">{{ col }}</span>
        <template v-for="(series,j) in chart.rows" :key="j">
          <span class="heat-row">{{ chart.labels[j] }}</span>
          <b v-for="(v,i) in series" :key="i" :style="cellStyle(v)"
            :title="[chart.labels[j],chart.columns?.[i], display(v) + (v == null ? '' : chart.unit)].join(' · ')">{{ display(v) }}</b>
        </template>
      </div>
    </div>
  </section>
</template>
