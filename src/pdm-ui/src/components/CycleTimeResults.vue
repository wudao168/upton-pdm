<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { clear, render } from '../designTools/cycleTimeChart'
import { cycleTimeArrivalTime, type CycleTimeConfig, type CycleTimeGanttRowOrder, type CycleTimeResult } from '../designTools/cycleTimeEngine'
import { formatSeconds as fmt } from '../designTools/cycleTimeScheme'

const props = defineProps<{ config: CycleTimeConfig; result: CycleTimeResult | null; message: string; revision: number; mode: string; active: boolean; idSuffix?: string; rowOrder?: CycleTimeGanttRowOrder }>()
const emit = defineEmits<{ rowOrderChange: [order: CycleTimeGanttRowOrder] }>()
const idFor = (id: string) => props.idSuffix ? `${id}-${props.idSuffix}` : id
const mount = ref<HTMLElement>()
const legendMount = ref<HTMLElement>()
const view = ref<'resource' | 'step'>('resource')
const piece = ref(0)
const zoom = ref(1)
const extraPieces = ref<number[]>([])
const detailsOpen = ref(false)
const conflictsOpen = ref(false)
const detailPage = ref(0)
const conflictPage = ref(0)
const dropdownLimit = 300
const detailPageSize = 100
const conflictPageSize = 50

const pieceOptions = computed(() => {
  const outputs = props.result?.outputs ?? []
  const indexes = Array.from({ length: Math.min(dropdownLimit, outputs.length) }, (_, index) => index + 1)
  indexes.push(...extraPieces.value.filter(n => n <= outputs.length))
  const stations = new Map(outputs.map(output => [output.piece, output.station]))
  return indexes.map(number => ({ number, station: stations.get(number) }))
})
const outputsCount = computed(() => props.result?.outputs.length ?? 0)
const hasStations = computed(() => Number(props.config.stations) > 1)
const detailStart = computed(() => detailPage.value * detailPageSize)
const detailEnd = computed(() => Math.min(detailStart.value + detailPageSize, outputsCount.value))
const detailRows = computed(() => {
  if (!detailsOpen.value || !props.result) return []
  const outputs = props.result.outputs
  return outputs.slice(detailStart.value, detailEnd.value).map((output, index) => {
    const arrival = cycleTimeArrivalTime(output.piece, props.config.feed, props.config.feedQuantity)
    const previous = outputs[detailStart.value + index - 1]
    return { ...output, arrival, lead: output.time - arrival, interval: previous ? output.time - previous.time : null }
  })
})

const conflicts = computed(() => {
  const source = props.result?.conflicts ?? []
  const filtered = piece.value ? source.filter(item => item.piece === piece.value || item.blockerPiece === piece.value) : [...source]
  return filtered.sort((a, b) => a.start - b.start || a.end - b.end || a.piece - b.piece)
})
const conflictStart = computed(() => conflictPage.value * conflictPageSize)
const conflictEnd = computed(() => Math.min(conflictStart.value + conflictPageSize, conflicts.value.length))
const conflictRows = computed(() => conflictsOpen.value ? conflicts.value.slice(conflictStart.value, conflictEnd.value) : [])
const conflictSummary = computed(() => {
  const first = conflicts.value[0]
  if (!first) return ''
  const partial = props.result?.conflictsTruncated ? '（仅列部分 / Partial list）' : ''
  return `模块争用已自动顺延 / Module waits rescheduled · ${conflicts.value.length} 段 / intervals${partial}　${first.resource} · P${first.piece} ${first.name} 就绪 / Ready ${fmt(first.readyAt)} s → 实际开工 / Start ${fmt(first.actualStart)} s`
})

const metrics = [
  { key: 'total', label: '整批完成', en: 'Batch completion' },
  { key: 'mean', label: '平均出件间隔', en: 'Mean output interval', title: '（末件－首件）÷（件数－1） / (Last − first) ÷ (quantity − 1)' },
] as const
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
  if (steady && steady.count > 1) {
    const pattern = steady.intervals.slice(0, 8).map(fmt).join(' / ') + (steady.count > 8 ? ' / …' : '')
    feed += `（重复出件间隔 / Repeating gaps ${pattern} s）`
  }
  return `${capacity}　当前供料出件节拍 / At current feed ${feed}`
})

function selectPiece(event: Event) {
  const select = event.target as HTMLSelectElement
  if (select.value !== 'choose') {
    piece.value = Number(select.value)
    return
  }
  const chosen = Number(window.prompt(`输入件号（1–${outputsCount.value}）`, String(dropdownLimit + 1)))
  const valid = Number.isInteger(chosen) && chosen >= 1 && chosen <= outputsCount.value
  const next = valid ? chosen : 0
  if (next > dropdownLimit && !extraPieces.value.includes(next)) extraPieces.value.push(next)
  piece.value = next
  if (next <= dropdownLimit) select.value = String(next)
}

watch(() => props.result, data => {
  if (!data) return
  detailPage.value = 0
  if (piece.value > data.outputs.length) piece.value = 0
  extraPieces.value = extraPieces.value.filter(n => n <= data.outputs.length)
})
watch(() => props.revision, () => {
  zoom.value = 1
  piece.value = 0
})
watch([() => props.result, piece, zoom, view, () => props.mode], () => { conflictPage.value = 0 })
watch([mount, legendMount, () => props.active, () => props.mode, () => props.result, piece, zoom, view], () => {
  if (!mount.value) return
  if (!props.active || !props.result) {
    clear(mount.value)
    return
  }
  // Theme changes repaint chart colors. Scheme data already corresponds to the current result.
  render(mount.value, props.config, props.result, {
    piece: piece.value, zoom: zoom.value, view: view.value, legendMount: legendMount.value,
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
    <div v-for="metric in metrics" :key="metric.key" class="metric" :title="'title' in metric ? metric.title : undefined">
      <label>{{ metric.label }} <span class="en">{{ metric.en }}</span></label>
      <output :id="idFor(metric.key)">{{ result?.[metric.key] == null ? '—' : fmt(result[metric.key]!) }}<small v-if="result?.[metric.key] != null">s</small></output>
    </div>
    <p class="metric-explanation">{{ estimateHelp }}</p>
  </div>

  <section class="section">
    <div class="section-bar">
      <h2>工序甘特图 <span class="en">/ Process Gantt Chart</span></h2>
      <div ref="legendMount" class="chart-legend"></div>
      <div class="chart-tools">
        <select v-model="view" aria-label="分行方式 / Group rows"><option value="resource">按模块或设备 / Module or equipment</option><option value="step">按步骤 / Steps</option></select>
        <select :value="piece" aria-label="查看工件 / Filter parts" @change="selectPiece">
          <option :value="0">全部工件 / All parts</option>
          <option v-for="option in pieceOptions" :key="option.number" :value="option.number">第 {{ option.number }} 件 / Part {{ option.number }}{{ option.station ? ' · 工位 / Station ' + option.station : '' }}</option>
          <option v-if="outputsCount > dropdownLimit" value="choose">指定件号… / Choose part…</option>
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
          <thead><tr><th>等待工件与工序 / Waiting operation</th><th>占用模块 / Module</th><th>本模块阻塞时段 / Blocked interval (s)</th><th>就绪 / Ready (s)</th><th>实际开工 / Scheduled start (s)</th><th>占用方 / Held by</th></tr></thead>
          <tbody>
            <tr v-for="(row, index) in conflictRows" :key="index"><td>P{{ row.piece }} · {{ row.name }}</td><td>{{ row.resource }}</td><td>{{ fmt(row.start) }}–{{ fmt(row.end) }}</td><td>{{ fmt(row.readyAt) }}</td><td>{{ fmt(row.actualStart) }}</td><td>P{{ row.blockerPiece }} · {{ row.blockerName }}</td></tr>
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
    <summary>逐件出料明细 <span class="en">/ Output by part</span></summary>
    <div class="out-wrap">
      <table class="out-table">
        <thead><tr><th>件号 / Part</th><th v-if="hasStations">工位 / Station</th><th>到料 / Arrival (s)</th><th>出料 / Completion (s)</th><th>流经时间 / Lead time (s)</th><th>出件间隔 / Output interval (s)</th></tr></thead>
        <tbody>
          <tr v-for="row in detailRows" :key="row.piece"><td>{{ row.piece }}</td><td v-if="hasStations">{{ row.station ?? '—' }}</td><td>{{ fmt(row.arrival) }}</td><td>{{ fmt(row.time) }}</td><td>{{ fmt(row.lead) }}</td><td>{{ row.interval == null ? '—' : fmt(row.interval) }}</td></tr>
          <tr v-if="detailsOpen && outputsCount > detailPageSize"><td :colspan="hasStations ? 6 : 5">
            <button type="button" :disabled="!detailStart" @click="detailPage--">上一页 / Prev</button>
            {{ detailStart + 1 }}–{{ detailEnd }} / {{ outputsCount }}
            <button type="button" :disabled="detailEnd >= outputsCount" @click="detailPage++">下一页 / Next</button>
          </td></tr>
        </tbody>
      </table>
    </div>
  </details>
</template>
