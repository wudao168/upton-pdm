<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import designFinishIcon from '../assets/overview-design-finish.png'
import type { ProjectPlan } from '../types'

const props = defineProps<{ plan: ProjectPlan | null; baseline: ProjectPlan | null; baselineUnavailable: boolean; shippingDate?: string; progressTone?: 'success' | 'warning' | 'danger' }>()
const emit = defineEmits<{ openTask: [taskId?: string] }>()
const phases = [
  { name: '设计', codes: ['Design'], color: 'var(--pdm-timeline-green)', baselineColor: '#85bf32' },
  { name: '备料', codes: ['MaterialPreparation'], color: '#3392ff', baselineColor: '#4d8bd1' },
  { name: '装配', codes: ['Assembly'], color: '#c27aff', baselineColor: '#aa78d0' },
  { name: '调试', codes: ['Commissioning', 'ClientCommissioning'], color: '#fb64b6', baselineColor: '#dc70aa' },
  { name: '验收', codes: ['AcceptanceProgress', 'FinalAcceptance'], color: 'var(--pdm-timeline-amber)', baselineColor: '#d8ad28' },
]
const today = new Date().toLocaleDateString('sv-SE')
const markerGap = 4
const shippingMarkerWidth = 34
const designMarkerSize = 18
const progressLabel = computed(() => props.progressTone === 'danger' ? '已滞后' : props.progressTone === 'warning' ? '有风险' : props.progressTone === 'success' ? '正常' : '进度状态未知')
const day = (date: string) => Date.parse(`${date.slice(0, 10)}T00:00:00Z`) / 86400000
const designFinishDay = computed(() => {
  let latest: number | null = null
  for (const task of props.plan?.tasks ?? []) {
    if (task.stage !== 'Design' || !task.plannedFinish) continue
    const finish = day(task.plannedFinish)
    if (Number.isFinite(finish) && (latest === null || finish > latest)) latest = finish
  }
  return latest
})
const shippingDay = computed(() => {
  const value = props.shippingDate ? day(props.shippingDate) : NaN
  return Number.isFinite(value) ? value : null
})
const baselineTasks = computed(() => props.baseline?.tasks ?? [])
const bounds = computed(() => {
  const dates = [...[...(props.plan?.tasks ?? []), ...baselineTasks.value]
    .flatMap(task => [task.plannedStart, task.plannedFinish, task.baselineStart, task.baselineFinish, task.actualStart, task.actualFinish]), props.plan?.plannedStart, props.plan?.plannedFinish].filter((date): date is string => Boolean(date))
  const values = dates.map(day)
  if (shippingDay.value !== null) values.push(shippingDay.value)
  if (!values.length) return null
  if (props.plan?.tasks.some(task => task.actualStart && !task.actualFinish)) values.push(day(today))
  return { start: Math.min(...values), finish: Math.max(...values) + 1 }
})
function dayPosition(value: number) {
  const range = bounds.value!
  return Math.max(0, Math.min(100, (value - range.start) / (range.finish - range.start) * 100))
}
const position = (date: string) => dayPosition(day(date))
const designFinishOffset = computed(() => designFinishDay.value === null ? null : dayPosition(designFinishDay.value))
const shippingOffset = computed(() => shippingDay.value === null ? null : dayPosition(shippingDay.value))
const axis = ref<HTMLElement>()
const axisWidth = ref(0)
const designFinishIconRow = computed(() => {
  const design = designFinishOffset.value, shipping = shippingOffset.value
  if (design === null) return null
  if (shipping === null) return 'planned'
  const distance = (design - shipping) * axisWidth.value / 100
  return distance < -designMarkerSize - markerGap || distance > shippingMarkerWidth + markerGap ? 'actual' : 'planned'
})
watch(axis, (element, _, onCleanup) => {
  axisWidth.value = element?.clientWidth ?? 0
  if (!element) return
  const observer = new ResizeObserver(([entry]) => {
    if (entry) axisWidth.value = Math.floor(entry.contentRect.width)
  })
  observer.observe(element)
  onCleanup(() => observer.disconnect())
})
const crossesYear = computed(() => {
  const range = bounds.value
  return !!range && new Date(range.start * 86400000).getUTCFullYear() !== new Date((range.finish - 1) * 86400000).getUTCFullYear()
})
const labelSpacing = computed(() => crossesYear.value ? 72 : 44)
const timeAxis = computed(() => {
  const range = bounds.value
  if (!range) return { ticks: [], height: 22 }
  const last = range.finish - 1
  const dayWidth = axisWidth.value / (range.finish - range.start)
  const spacing = labelSpacing.value
  const reserved = [...new Set([range.start, last, shippingDay.value ?? last, designFinishDay.value ?? last])]
  const dates = [...reserved]
  if (dayWidth > 0) {
    const stride = Math.max(1, Math.ceil(spacing / (7 * dayWidth))) * 7
    for (let value = range.start + stride; value < last; value += stride) {
      if (reserved.every(dayNumber => Math.abs(value - dayNumber) * dayWidth >= spacing * 1.5)) dates.push(value)
    }
  }

  const laneRightEdges: number[] = []
  const ticks = dates.sort((left, right) => left - right).map(value => {
    const date = new Date(value * 86400000).toISOString().slice(0, 10)
    const first = value === range.start
    const lastTick = !first && value === last
    const x = (value - range.start) * dayWidth
    const labelStart = x - (first ? 0 : lastTick ? spacing : spacing / 2)
    const availableLane = laneRightEdges.findIndex(right => right + 4 <= labelStart)
    const lane = availableLane < 0 ? laneRightEdges.length : availableLane
    laneRightEdges[lane] = labelStart + spacing
    const shipping = value === shippingDay.value
    const designFinish = value === designFinishDay.value
    const descriptions = []
    if (designFinish) descriptions.push('计划设计完成日期')
    if (shipping) descriptions.push('计划发货日期')
    const title = descriptions.length ? `${descriptions.join('、')} ${date}` : date
    return { date, label: crossesYear.value ? date : date.slice(5), left: dayPosition(value), first, last: lastTick, shipping, designFinish, lane, title }
  })
  return { ticks, height: 22 + 14 * Math.max(0, laneRightEdges.length - 1) }
})
const rows = computed(() => ['actual', 'planned', 'baseline'].map(kind => {
  const tasks = kind === 'baseline' ? baselineTasks.value : props.plan?.tasks ?? []
  const segments = phases.flatMap(phase => {
    const members = tasks.filter(task => phase.codes.includes(task.stage))
    const starts = members.map(task => kind === 'actual' ? task.actualStart : kind === 'baseline' ? task.baselineStart : task.plannedStart).filter((date): date is string => Boolean(date)).sort()
    const finishes = members.map(task => kind === 'actual' ? task.actualStart ? task.actualFinish || today : undefined : kind === 'baseline' ? task.baselineFinish : task.plannedFinish).filter((date): date is string => Boolean(date)).sort()
    if (!starts.length || !finishes.length || !bounds.value) return []
    const start = starts[0]!, finish = finishes[finishes.length - 1]!
    const weight = members.reduce((sum, task) => sum + Math.max(1, task.weight || 1), 0)
    const completion = Math.round(members.reduce((sum, task) => sum + Math.max(1, task.weight || 1) * task.completionPercent, 0) / weight)
    if (kind === 'actual' && completion <= 0) return []
    const plannedStarts = members.map(task => task.plannedStart).filter((date): date is string => Boolean(date)).sort()
    const plannedFinishes = members.map(task => task.plannedFinish).filter((date): date is string => Boolean(date)).sort()
    const barStart = kind === 'actual' ? plannedStarts[0] || start : start
    const barFinish = kind === 'actual' ? plannedFinishes[plannedFinishes.length - 1] || finish : finish
    const fullWidth = Math.max(.6, position(barFinish) - position(barStart) + 100 / (bounds.value.finish - bounds.value.start))
    const taskId = [...members].sort((a, b) => a.sortOrder - b.sortOrder)[0]?.id
    return [{ ...phase, color: kind === 'baseline' ? phase.baselineColor : phase.color, start, finish, completion, taskId, left: position(barStart), width: fullWidth * (kind === 'actual' ? Math.min(100, completion) / 100 : 1) }]
  })
  return { kind, label: kind === 'actual' ? '实际进度' : kind === 'planned' ? '当前计划' : '初始基线', segments,
    empty: kind === 'actual' ? '未开始 / 未填报实际日期' : kind === 'baseline' ? props.baselineUnavailable ? '初始基线读取失败或历史缺失' : '未建立基线' : '未排程' }
}))
function segmentBackground(segment: { left: number; width: number; color: string }, segments: Array<{ left: number; width: number }>) {
  const end = segment.left + segment.width
  const overlaps = segments.filter(other => other !== segment && other.left < end && other.left + other.width > segment.left)
    .map(other => ({ start: Math.max(segment.left, other.left), end: Math.min(end, other.left + other.width) }))
  if (!overlaps.length) return segment.color
  const points = [...new Set([segment.left, end, ...overlaps.flatMap(range => [range.start, range.end])])].sort((a, b) => a - b)
  const stops = points.slice(0, -1).flatMap((start, index) => {
    const finish = points[index + 1]!
    const midpoint = (start + finish) / 2
    const color = overlaps.some(range => midpoint >= range.start && midpoint < range.end)
      ? `color-mix(in srgb, ${segment.color} 65%, transparent)` : segment.color
    return [`${color} ${(start - segment.left) / segment.width * 100}%`, `${color} ${(finish - segment.left) / segment.width * 100}%`]
  })
  return `linear-gradient(to right, ${stops.join(', ')})`
}
</script>

<template>
  <div class="pdm-overview-timeline" :class="{ 'has-shipping-date': shippingOffset !== null, 'has-design-finish': designFinishOffset !== null }"
    :style="{ '--overview-shipping-offset': shippingOffset === null ? undefined : shippingOffset + '%', '--overview-marker-gap': markerGap + 'px', '--overview-shipping-truck-width': shippingMarkerWidth + 'px', '--overview-design-icon-size': designMarkerSize + 'px' }"
    aria-label="三行项目进度">
    <div class="pdm-overview-timeline__chart">
      <div v-for="row in rows" :key="row.kind" class="pdm-overview-timeline__row" :aria-label="row.label">
        <strong>{{ row.label }}</strong>
        <div class="pdm-overview-timeline__track">
          <span v-if="!row.segments.length" class="pdm-overview-timeline__empty" :class="{ 'has-truck': row.kind === 'actual' && shippingOffset === null }">{{ row.empty }}</span>
          <button
            v-for="segment in row.segments"
            :key="segment.name"
            type="button"
            class="pdm-overview-timeline__segment"
            :class="{ 'is-baseline': row.kind === 'baseline' }"
            :style="{ left: `${segment.left}%`, width: `${Math.min(segment.width, 100 - segment.left)}%`, '--overview-stage-fill': segmentBackground(segment, row.segments) }"
            :title="`${segment.name}主任务 · ${segment.start} — ${segment.finish}${row.kind === 'actual' ? ` · 完成 ${segment.completion}%` : ''}`"
            @click="emit('openTask', segment.taskId)"
          >
            <i class="pdm-overview-timeline__fill" aria-hidden="true" />
            <span>{{ segment.name }}{{ row.kind === 'actual' ? ` ${segment.completion}%` : '' }}</span>
          </button>
          <i v-if="designFinishOffset !== null && designFinishDay !== shippingDay" class="pdm-overview-timeline__design-finish-line" :style="{ left: designFinishOffset + '%' }" aria-hidden="true" />
          <img v-if="designFinishOffset !== null && row.kind === designFinishIconRow" :src="designFinishIcon"
            class="pdm-overview-timeline__design-finish-icon" :style="{ left: `calc(${designFinishOffset}% + var(--overview-marker-gap))` }" alt="" aria-hidden="true">
          <i v-if="(row.kind === 'planned' || row.kind === 'actual' && row.segments.length) && bounds && day(today) >= bounds.start && day(today) < bounds.finish" class="pdm-overview-timeline__today-arrow" :class="props.progressTone && `is-${props.progressTone}`" :style="{ left: `${position(today)}%` }" aria-label="当前日期位置" :title="`${today} · ${progressLabel}`" />
          <div v-if="row.kind === 'actual'" class="pdm-overview-timeline__truck" :style="shippingOffset !== null ? undefined : { left: `min(calc(${Math.min(100, Math.max(0, ...row.segments.map(segment => segment.left + segment.width)))}% + var(--overview-marker-gap)), calc(100% - var(--overview-shipping-truck-width)))` }" role="img" :aria-label="shippingOffset !== null ? '计划发货日期 ' + props.shippingDate : progressLabel + '，货车行驶中'" :title="shippingOffset !== null ? '计划发货日期 ' + props.shippingDate : progressLabel">
            <div class="pdm-overview-truck__wrapper" aria-hidden="true">
              <svg class="pdm-overview-truck__body" viewBox="0 0 130 70"><rect x="1" y="5" width="81" height="49" rx="4" fill="#008c95" /><path d="M86 22H108L124 41V59H86Z" fill="#f59e0b" /><path d="M94 27H106L117 41H94Z" fill="#dbeafe" /><path d="M1 59H128" stroke="#282828" stroke-width="7" /><rect x="119" y="47" width="8" height="5" rx="1" fill="#fff" /></svg>
              <div class="pdm-overview-truck__tires"><svg v-for="wheel in 2" :key="wheel" viewBox="0 0 24 24"><circle cx="12" cy="12" r="11" fill="#282828" /><circle cx="12" cy="12" r="5" fill="#d1d5db" /><circle cx="12" cy="12" r="2" fill="#6b7280" /></svg></div>
              <svg class="pdm-overview-truck__lamp" viewBox="0 0 45 90"><path d="M9 90V12Q9 4 17 4H37" fill="none" stroke="#64748b" stroke-width="4" /><path d="M27 4H43V11H27Z" fill="#fbbf24" /></svg>
              <div class="pdm-overview-truck__road" />
            </div>
          </div>
        </div>
      </div>
    </div>
    <div v-if="bounds" class="pdm-overview-timeline__dates" aria-label="计划时间刻度">
      <div ref="axis" class="pdm-overview-timeline__axis" :style="timeAxis.height > 22 ? { height: timeAxis.height + 'px' } : undefined">
        <span v-for="tick in timeAxis.ticks" :key="tick.date" class="pdm-overview-timeline__tick" :class="{ 'is-first': tick.first, 'is-last': tick.last, 'is-shipping': tick.shipping, 'is-design-finish': tick.designFinish }" :style="{ left: tick.left + '%' }" :title="tick.title">
          <time :datetime="tick.date" :style="tick.lane ? { marginTop: tick.lane * 14 + 'px' } : undefined">{{ tick.label }}</time>
        </span>
      </div>
    </div>
  </div>
</template>

<style scoped>
.pdm-overview-timeline {
  --overview-timeline-label-width: 72px;
  --overview-marker-gutter: calc(var(--overview-marker-gap) + var(--overview-design-icon-size));
  --overview-design-finish-ink: color-mix(in srgb, var(--pdm-timeline-green) 35%, var(--pdm-text));
}
.pdm-overview-timeline.has-shipping-date {
  --overview-marker-gutter: calc(var(--overview-marker-gap) + var(--overview-shipping-truck-width));
  --overview-shipping-ink: color-mix(in srgb, var(--pdm-theme-accent, var(--pdm-green)) 50%, var(--pdm-text));
}
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__chart,
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__dates {
  padding-inline-end: var(--overview-marker-gutter);
}
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__row {
  grid-template-columns: var(--overview-timeline-label-width) minmax(0, 1fr);
}
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__dates {
  padding-inline-start: var(--overview-timeline-label-width);
}
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__track {
  isolation: isolate;
}
:is(.has-shipping-date, .has-design-finish) .pdm-overview-timeline__track::before {
  content: '';
  position: absolute;
  z-index: -1;
  inset-block: 0;
  inset-inline: 0 calc(-1 * var(--overview-marker-gutter));
  border-radius: inherit;
  background: inherit;
  pointer-events: none;
}
.has-shipping-date .pdm-overview-timeline__track::after {
  content: '';
  left: var(--overview-shipping-offset);
  color: var(--overview-shipping-ink);
}
.pdm-overview-timeline__design-finish-line {
  color: var(--overview-design-finish-ink);
}
.has-shipping-date .pdm-overview-timeline__track::after,
.pdm-overview-timeline__design-finish-line {
  position: absolute;
  z-index: 3;
  inset-block: 0;
  box-sizing: border-box;
  width: 1px;
  transform: translateX(-50%);
  border-inline-start: 1px dashed currentColor;
  pointer-events: none;
}
.has-shipping-date .pdm-overview-timeline__truck {
  left: calc(var(--overview-shipping-offset) + var(--overview-marker-gap));
  width: var(--overview-shipping-truck-width);
}
.pdm-overview-timeline__design-finish-icon {
  position: absolute;
  z-index: 2;
  top: 50%;
  width: var(--overview-design-icon-size);
  height: var(--overview-design-icon-size);
  transform: translateY(-50%);
  pointer-events: none;
}
.pdm-overview-timeline__tick.is-design-finish {
  color: var(--overview-design-finish-ink);
}
.pdm-overview-timeline__tick.is-shipping {
  color: var(--overview-shipping-ink);
}
.pdm-overview-timeline__tick:is(.is-shipping, .is-design-finish) {
  font-weight: 700;
}
.pdm-overview-timeline__tick:is(.is-shipping, .is-design-finish)::before { border-left-color: currentColor; }
</style>
