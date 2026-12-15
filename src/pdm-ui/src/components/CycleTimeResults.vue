<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { clear, cyclePieceRange, cycleReference, render, type CycleTimeChartView } from '../designTools/cycleTimeChart'
import type { CycleTimeConfig, CycleTimeGanttRowOrder, CycleTimeResult } from '../designTools/cycleTimeEngine'
import { formatSeconds as fmt } from '../designTools/cycleTimeScheme'

const props = defineProps<{ config: CycleTimeConfig; result: CycleTimeResult | null; message: string; revision: number; mode: string; active: boolean; idSuffix?: string; rowOrder?: CycleTimeGanttRowOrder }>()
const emit = defineEmits<{ rowOrderChange: [order: CycleTimeGanttRowOrder] }>()
const idFor = (id: string) => props.idSuffix ? `${id}-${props.idSuffix}` : id
const mount = ref<HTMLElement>()
const legendMount = ref<HTMLElement>()
const view = ref<'resource' | 'step'>('resource')
const selectedCycle = ref(0)
const zoom = ref(1)
const expanded = new Set<string>()
function getPrintChart(): CycleTimeChartView {
  return { view: view.value, cycle: selectedCycle.value, zoom: zoom.value, expanded: new Set(expanded) }
}
defineExpose({ getPrintChart })
const extraCycles = ref<number[]>([])
const detailsOpen = ref(false)
const conflictsOpen = ref(false)
const detailPage = ref(0)
const conflictPage = ref(0)
const dropdownLimit = 300
const detailPageSize = 100
const conflictPageSize = 50

const partsPerCycle = computed(() => Number(props.config.feedQuantity) || 1)
const batched = computed(() => partsPerCycle.value > 1)
const cycles = computed(() => props.result?.cycles ?? [])
const cycleCount = computed(() => cycles.value.length)
const cycleOptions = computed(() => {
  const indexes = Array.from({ length: Math.min(dropdownLimit, cycleCount.value) }, (_, index) => index + 1)
  indexes.push(...extraCycles.value.filter(n => n <= cycleCount.value))
  const wanted = new Set(indexes)
  return cycles.value.filter(cycle => wanted.has(cycle.cycle)).sort((a, b) => a.cycle - b.cycle)
})
const hasStations = computed(() => Number(props.config.stations) > 1)
const detailStart = computed(() => detailPage.value * detailPageSize)
const detailEnd = computed(() => Math.min(detailStart.value + detailPageSize, cycleCount.value))
const detailRows = computed(() => {
  if (!detailsOpen.value || !props.result) return []
  const outputs = cycles.value
  return outputs.slice(detailStart.value, detailEnd.value).map((output, index) => {
    const previous = outputs[detailStart.value + index - 1]
    return { ...output, lead: output.time - output.arrival, interval: previous ? output.time - previous.time : null }
  })
})

const conflicts = computed(() => {
  const source = props.result?.conflicts ?? []
  const filtered = selectedCycle.value ? source.filter(item => item.cycle === selectedCycle.value || item.blockerCycle === selectedCycle.value) : [...source]
  return filtered.sort((a, b) => a.start - b.start || a.end - b.end || a.cycle - b.cycle)
})
const conflictStart = computed(() => conflictPage.value * conflictPageSize)
const conflictEnd = computed(() => Math.min(conflictStart.value + conflictPageSize, conflicts.value.length))
const conflictRows = computed(() => conflictsOpen.value ? conflicts.value.slice(conflictStart.value, conflictEnd.value) : [])
const conflictSummary = computed(() => {
  const first = conflicts.value[0]
  if (!first) return ''
  const partial = props.result?.conflictsTruncated ? '（仅列部分 / Partial list）' : ''
  return `模块争用已自动顺延 / Module waits rescheduled · ${conflicts.value.length} 段 / intervals${partial}　${first.resource} · ${cycleReference(first.cycle, batched.value)} ${first.name} 就绪 / Ready ${fmt(first.readyAt)} s → 实际开工 / Start ${fmt(first.actualStart)} s`
})

const metrics = [
  { key: 'total', label: '整批完成', en: 'Batch completion' },
  { key: 'mean', label: '平均出件间隔', en: 'Mean output interval' },
] as const
const meanExplanation = computed(() => batched.value
  ? '首末循环出料时间差 ÷ 首循环之后的出料件数 / Elapsed output time ÷ parts completed after the first output cycle'
  : '（末件－首件）÷（件数－1） / (Last − first) ÷ (quantity − 1)')
const steadyMetrics = [
  { id: 'steady-at-feed', result: 'steady', label: '当前供料稳态节拍', en: 'Steady cycle at current feed' },
  { id: 'steady', result: 'capacity', label: '供料充足稳态节拍', en: 'Capacity cycle estimate' },
] as const

const feedTargetStatus = computed(() => {
  const requiredCycle = Number(props.config.project.requiredCycleTime)
  const currentCycle = props.result?.steady?.value
  if (!Number.isFinite(requiredCycle) || requiredCycle <= 0 || currentCycle == null || !Number.isFinite(currentCycle)) return 'neutral'
  return currentCycle <= requiredCycle ? 'success' : 'danger'
})

const estimateHelp = computed(() => {
  const data = props.result
  if (!data) return ''
  const capacity = data.capacity
    ? `满供料模拟 ${fmt(data.capacity.period)} 秒出 ${data.capacity.count} 件 / Capacity simulation ${data.capacity.count} pc per ${fmt(data.capacity.period)} s.`
    : `满供料节拍暂无法估算 / No capacity estimate. ${data.capacityReason?.zh ?? ''} / ${data.capacityReason?.en ?? ''}`
  const steady = data.steady
  let feed = steady ? `${fmt(steady.value)} s/pc` : `暂无法估算 / No estimate. ${data.steadyReason?.zh ?? ''} / ${data.steadyReason?.en ?? ''}`
  if (steady && steady.cycleCount > 1) {
    const pattern = steady.intervals.slice(0, 8).map(fmt).join(' / ') + (steady.cycleCount > 8 ? ' / …' : '')
    feed += `（${batched.value ? '循环出料间隔 / Cycle output gaps' : '重复出件间隔 / Repeating gaps'} ${pattern} s）`
  }
  const nominal = batched.value ? `　单件节拍按每循环 ${partsPerCycle.value} 件折算 / ${partsPerCycle.value} pc per cycle.` : ''
  return `${capacity}　当前供料出件节拍 / At current feed ${feed}${nominal}`
})

function selectCycle(event: Event) {
  const select = event.target as HTMLSelectElement
  if (select.value !== 'choose') {
    selectedCycle.value = Number(select.value)
    return
  }
  const chosen = Number(window.prompt(`输入${batched.value ? '循环号' : '件号'}（1–${cycleCount.value}）`, String(dropdownLimit + 1)))
  const valid = Number.isInteger(chosen) && chosen >= 1 && chosen <= cycleCount.value
  const next = valid ? chosen : 0
  if (next > dropdownLimit && !extraCycles.value.includes(next)) extraCycles.value.push(next)
  selectedCycle.value = next
  if (next <= dropdownLimit) select.value = String(next)
}

watch(() => props.result, data => {
  if (!data) return
  detailPage.value = 0
  if (selectedCycle.value > data.cycles.length) selectedCycle.value = 0
  extraCycles.value = extraCycles.value.filter(n => n <= data.cycles.length)
})
watch(() => props.revision, () => {
  zoom.value = 1
  selectedCycle.value = 0
  expanded.clear()
})
watch([() => props.result, selectedCycle, zoom, view, () => props.mode], () => { conflictPage.value = 0 })
watch([mount, legendMount, () => props.active, () => props.mode, () => props.result, selectedCycle, zoom, view], () => {
  if (!mount.value) return
  if (!props.active || !props.result) {
    clear(mount.value)
    return
  }
  // Theme changes repaint chart colors. Scheme data already corresponds to the current result.
  render(mount.value, props.config, props.result, {
    cycle: selectedCycle.value, zoom: zoom.value, view: view.value, expanded, legendMount: legendMount.value,
    rowOrder: props.rowOrder, onRowOrderChange: order => emit('rowOrderChange', order),
  })
}, { flush: 'post' })
onBeforeUnmount(() => { if (mount.value) clear(mount.value) })
</script>

<template>
  <div class="metrics" aria-label="节拍指标 / Cycle metrics">
    <div v-for="metric in steadyMetrics" :key="metric.id" class="metric" :title="estimateHelp">
      <label>{{ metric.label }} <span class="en">{{ metric.en }}</span></label>
      <output
        :id="idFor(metric.id)"
        :data-target-status="metric.id === 'steady-at-feed' ? feedTargetStatus : undefined"
        :style="{ fontSize: result && !result[metric.result] ? '12px' : undefined }"
      >
        {{ result?.[metric.result] ? fmt(result[metric.result]!.value) : result ? '暂无法估算 / No estimate' : '—' }}<small v-if="result?.[metric.result]">s/pc</small>
        <span v-if="metric.id === 'steady-at-feed' && feedTargetStatus !== 'neutral'" class="metric-target-status">
          {{ feedTargetStatus === 'success' ? '达标' : '未达标' }}
        </span>
      </output>
    </div>
    <div v-for="metric in metrics" :key="metric.key" class="metric" :title="metric.key === 'mean' ? meanExplanation : undefined">
      <label>{{ metric.label }} <span class="en">{{ metric.en }}</span></label>
      <output :id="idFor(metric.key)">{{ result?.[metric.key] == null ? '—' : fmt(result[metric.key]!) }}<small v-if="result?.[metric.key] != null">{{ metric.key === 'mean' && batched ? 's/pc' : 's' }}</small></output>
    </div>
    <p class="metric-explanation">{{ estimateHelp }}</p>
  </div>

  <section class="section">
    <div class="section-bar">
      <h2>工序甘特图 <span class="en">/ Process Gantt Chart</span></h2>
      <div ref="legendMount" class="chart-legend"></div>
      <div class="chart-tools">
        <select v-model="view" aria-label="分行方式 / Group rows"><option value="resource">按模块或设备 / Module or equipment</option><option value="step">按步骤 / Steps</option></select>
        <select :value="selectedCycle" :aria-label="batched ? '查看循环 / Filter cycles' : '查看工件 / Filter parts'" @change="selectCycle">
          <option :value="0">{{ batched ? '全部循环 / All cycles' : '全部工件 / All parts' }}</option>
          <option v-for="option in cycleOptions" :key="option.cycle" :value="option.cycle">
            {{ batched ? `第 ${option.cycle} 循环 / C${option.cycle} · 第 ${cyclePieceRange(option)} 件` : `第 ${option.cycle} 件 / Part ${option.cycle}` }}{{ option.station ? ' · 工位 / Station ' + option.station : '' }}
          </option>
          <option v-if="cycleCount > dropdownLimit" value="choose">{{ batched ? '指定循环号… / Choose cycle…' : '指定件号… / Choose part…' }}</option>
        </select>
        <button type="button" aria-label="缩小 / Zoom out" :disabled="!result || zoom <= 1" @click="zoom = Math.max(1, zoom / 2)">−</button>
        <output>{{ Math.round(zoom * 100) }}%</output>
        <button type="button" aria-label="放大 / Zoom in" :disabled="!result || zoom >= 8" @click="zoom = Math.min(8, zoom * 2)">＋</button>
      </div>
    </div>
    <details v-show="conflicts.length" class="conflict-info" @toggle="conflictsOpen = ($event.currentTarget as HTMLDetailsElement).open">
      <summary>{{ conflictSummary }}</summary>
      <div class="out-wrap">
        <table class="out-table">
          <thead><tr><th>{{ batched ? '等待循环与工序 / Waiting operation' : '等待工件与工序 / Waiting operation' }}</th><th>占用模块 / Module</th><th>本模块阻塞时段 / Blocked interval (s)</th><th>就绪 / Ready (s)</th><th>实际开工 / Scheduled start (s)</th><th>占用方 / Held by</th></tr></thead>
          <tbody>
            <tr v-for="(row, index) in conflictRows" :key="index"><td>{{ cycleReference(row.cycle, batched) }} · {{ row.name }}</td><td>{{ row.resource }}</td><td>{{ fmt(row.start) }}–{{ fmt(row.end) }}</td><td>{{ fmt(row.readyAt) }}</td><td>{{ fmt(row.actualStart) }}</td><td>{{ cycleReference(row.blockerCycle, batched) }} · {{ row.blockerName }}</td></tr>
            <tr v-if="conflictsOpen && conflicts.length > conflictPageSize"><td colspan="6">
              <button type="button" :disabled="!conflictStart" @click="conflictPage--">上一页 / Prev</button>
              {{ conflictStart + 1 }}–{{ conflictEnd }} / {{ conflicts.length }}
              <button type="button" :disabled="conflictEnd >= conflicts.length" @click="conflictPage++">下一页 / Next</button>
            </td></tr>
          </tbody>
        </table>
      </div>
    </details>
    <div v-show="active && result" ref="mount" class="chart-host"></div>
    <p v-if="!result" class="empty">{{ message }}</p>
  </section>

  <details class="outputs" @toggle="detailsOpen = ($event.currentTarget as HTMLDetailsElement).open">
    <summary>{{ batched ? '循环出料明细' : '逐件出料明细' }} <span class="en">{{ batched ? '/ Output by cycle' : '/ Output by part' }}</span></summary>
    <div class="out-wrap">
      <table class="out-table">
        <thead><tr><th v-if="batched">循环 / Cycle</th><th>{{ batched ? '件号 / Parts' : '件号 / Part' }}</th><th v-if="hasStations">工位 / Station</th><th>到料 / Arrival (s)</th><th>出料 / Completion (s)</th><th>流经时间 / Lead time (s)</th><th>{{ batched ? '循环出料间隔 / Cycle output interval (s)' : '出件间隔 / Output interval (s)' }}</th></tr></thead>
        <tbody>
          <tr v-for="row in detailRows" :key="row.cycle"><td v-if="batched">{{ row.cycle }}</td><td>{{ cyclePieceRange(row) }}</td><td v-if="hasStations">{{ row.station ?? '—' }}</td><td>{{ fmt(row.arrival) }}</td><td>{{ fmt(row.time) }}</td><td>{{ fmt(row.lead) }}</td><td>{{ row.interval == null ? '—' : fmt(row.interval) }}</td></tr>
          <tr v-if="detailsOpen && cycleCount > detailPageSize"><td :colspan="5 + Number(hasStations) + Number(batched)">
            <button type="button" :disabled="!detailStart" @click="detailPage--">上一页 / Prev</button>
            {{ detailStart + 1 }}–{{ detailEnd }} / {{ cycleCount }}
            <button type="button" :disabled="detailEnd >= cycleCount" @click="detailPage++">下一页 / Next</button>
          </td></tr>
        </tbody>
      </table>
    </div>
  </details>
</template>
