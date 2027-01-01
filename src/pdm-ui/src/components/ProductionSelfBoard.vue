<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { CalendarClock, CircleAlert, ClipboardCheck, Factory, Layers3, PackageCheck } from '@lucide/vue'
import { readProductionStatusRelease } from '../api'
import { PdmDatePicker } from '../datePickers'
import { productionEventTime, productionMovementLabels, type ProductionMovement } from '../productionTracking'
import { deliveryTables, liveMetrics, liveTables, performanceTables, qualityTables, readSelfBoard, resource,
  scheduleTable, selfBoardTabs, type BoardTab, type Cell, type Period, type SelfLot, type SelfReport } from '../selfProductionBoard'
import { u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'
import SearchField from './SearchField.vue'
import SupplyDetailTable from './SupplyDetailTable.vue'
import '../styles/production-lists.css'
import '../styles/production-supply-month.css'

const props = defineProps<{ token: string; active: boolean; canCapacity: boolean }>()
const tab = ref<BoardTab>('生产总览'), month = ref(''), period = ref<Period>('日')
const project = ref(''), group = ref(''), search = ref(''), term = ref(''), revision = ref(0)
const data = shallowRef<SelfReport>(), error = ref(''), loading = ref(false)
const drill = shallowRef<{ title: string; rows: SelfLot[] }>(), batch = shallowRef<SelfLot>()
const history = shallowRef<ProductionMovement[]>([]), detailError = ref(''), reading = ref(false)
const page = ref(1), pageSize = 50
const pages = computed(() => Math.max(1, Math.ceil((drill.value?.rows.length || 0) / pageSize)))
const pageRows = computed(() => drill.value?.rows.slice((page.value - 1) * pageSize, page.value * pageSize))
const projects = computed(() => [...new Map(data.value?.lots.map(l => [l.projectId, l.project])).entries()]
  .sort((a, b) => a[1].localeCompare(b[1], 'zh-CN', { numeric: true })))
const capacity = computed(() => props.canCapacity ? data.value?.capacity : null)
const groups = computed(() => [...new Set([...(data.value?.lots.flatMap(l => l.schedule.length
  ? l.schedule.map(s => s.resourceGroupId) : [resource(l)]) ?? []), ...(capacity.value?.map(d => d.resourceGroupId) ?? [])])].sort())
const lots = computed(() => (data.value?.lots ?? []).filter(l =>
  (!project.value || l.projectId === project.value) &&
  (!group.value || resource(l) === group.value || l.schedule.some(s => s.resourceGroupId === group.value)) &&
  (!term.value || [l.package, l.drawing, l.name, l.lotId].join(' ').toLowerCase().includes(term.value))))
const live = computed(() => lots.value.filter(l => l.quantity > 0))
const cards = [
  { title: '待签收', detail: '等待生产接图', icon: PackageCheck },
  { title: '待排产', detail: '已签收，尚未排程', icon: CalendarClock },
  { title: '加工中', detail: '已排产至包装', icon: Factory },
  { title: '待质检', detail: '待收料、待检或待复检', icon: ClipboardCheck },
  { title: '返工中', detail: '已判返工，尚未完成', icon: Layers3 },
  { title: '已逾期', detail: '超过预计完成日仍未合格', icon: CircleAlert }
]
const metrics = computed(() => liveMetrics(live.value, data.value!.today))
const tables = computed(() => {
  const today = data.value!.today
  switch (tab.value) {
    case '生产总览': return liveTables(live.value, today)
    case '排产分析': return [scheduleTable(lots.value, capacity.value, month.value, period.value, group.value)]
    case '交付分析': return deliveryTables(lots.value, month.value, today)
    case '质检分析': return qualityTables(lots.value, month.value)
    case '资源组绩效': return performanceTables(lots.value, month.value, today, capacity.value, group.value)
  }
})
const hints: Record<BoardTab, string> = {
  生产总览: '按当前有效批次统计。分批流转可同时处于多个环节，环节数不能相加。逾期优先按预计完成日，缺失时按需求日。近7天含今天。',
  排产分析: '未排产指当前无排程的未完成批次，含待签收和暂停批次。表内按计划日期归月，每周从周一算起，仅计当月天数。负荷率按筛选批次已排工时除以资源组可用工时。缺日历不估算。',
  交付分析: '按最新有效批量和目标日统计至今天。按期率分母为已完成和逾期未完成的批次。实际完成按发生月另列，无目标日期单列。',
  质检分析: '首检和复检按当月判定数量分别计算。混合待检且来源不明的判定单列，不计入两种合格率。环节报废另列。',
  资源组绩效: '完成批次按全批合格月，产量、返工和报废按发生月，按期率按需求月。跨组批次按组合单列，工时按实际排程组拆分。'
}
function find() { term.value = search.value.trim().toLowerCase() }
function reset() { project.value = group.value = search.value = term.value = '' }
function open(title: string, metric: Cell) {
  if (!metric.lots.length) return
  page.value = 1
  drill.value = { title, rows: metric.lots }
}
function scheduleStatus(planned: boolean) {
  const rows = live.value.filter(l => l.quantity > l.qualified && Boolean(l.schedule.length) === planned)
  return { text: String(rows.length), lots: rows }
}
const planCounts = computed(() => [{ name: '未排产', metric: scheduleStatus(false) }, { name: '已排产', metric: scheduleStatus(true) }])
watch(() => [props.token, props.active, props.canCapacity, revision.value], async (_, previous, cleanup) => {
  const controller = new AbortController()
  cleanup(() => controller.abort())
  data.value = undefined
  drill.value = batch.value = undefined
  error.value = ''
  if (previous && previous[0] !== props.token) reset()
  if (!props.active || !props.token) return
  loading.value = true
  try {
    const report = await readSelfBoard(props.token, controller.signal)
    if (controller.signal.aborted) return
    if (!month.value) month.value = report.today.slice(0, 7)
    data.value = report
    if (!projects.value.some(([id]) => id === project.value)) project.value = ''
    if (!groups.value.includes(group.value)) group.value = ''
  } catch (cause) {
    if (!controller.signal.aborted) error.value = userErrorMessage(cause instanceof Error ? cause.message : '读取生产看板失败，请刷新重试。')
  } finally { if (!controller.signal.aborted) loading.value = false }
}, { immediate: true })
watch(batch, async (lot, _, cleanup) => {
  let current = true
  cleanup(() => { current = false })
  history.value = []
  detailError.value = ''
  if (!lot) return
  reading.value = true
  try {
    const { state } = await readProductionStatusRelease(lot.releaseId, props.token, true, false)
    if (!current) return
    if (state.releasePackageId !== lot.releaseId || state.projectId !== lot.projectId ||
      !state.lots.some(l => l.id === lot.lotId && l.route === 'Self')) throw new Error('自制批次已变更，请返回并刷新看板。')
    history.value = state.movements.filter(m => m.lotId === lot.lotId)
  } catch (cause) {
    if (current) detailError.value = userErrorMessage(cause instanceof Error ? cause.message : '查询批次记录失败，请重试。')
  } finally { if (current) reading.value = false }
})
</script>

<template>
  <section class="production-list supply-month self-board" aria-label="自制生产看板" :aria-busy="loading">
    <template v-if="drill">
      <header class="pdm-toolbar">
        <button type="button" class="pdm-secondary-action" @click="batch ? batch = undefined : drill = undefined">{{ batch ? '返回明细' : '返回看板' }}</button>
        <h3>{{ tab }} · {{ drill.title }}</h3>
        <span v-if="!batch">共 {{ drill.rows.length }} 个原批次</span>
      </header>
      <template v-if="batch">
        <h3>{{ batch.project }} · {{ batch.package }} · {{ batch.drawing }} · {{ batch.name }} · {{ batch.revision }}</h3>
        <div>自制批次 {{ batch.lotId }} · {{ resource(batch) }} · {{ batch.stage }} · 合格 {{ batch.qualified }} / {{ batch.quantity }} {{ u9UnitName(batch.unit) }}</div>
        <p v-if="reading" role="status">正在读取原批次…</p>
        <p v-else-if="detailError" role="alert">{{ detailError }}</p>
        <template v-else>
          <SupplyDetailTable class="pdm-column-scroll supply-month__table" :readable-width="900" label="原批次流转记录" :columns="['发生时间','操作','数量','资源组','工位','操作人','说明']" :empty="!history.length">
            <tr v-for="m in history" :key="m.id">
              <td>{{ productionEventTime(m.occurredAt) }}</td><td>{{ m.operationName || productionMovementLabels[m.kind] || '流程办理' }}</td>
              <td>{{ m.quantity }} {{ u9UnitName(batch.unit) }}</td><td>{{ m.resourceGroup || '—' }}</td><td>{{ m.workstationName || '—' }}</td>
              <td>{{ m.actorName || '姓名待补充' }}</td><td>{{ m.note || '—' }}</td>
            </tr>
          </SupplyDetailTable>
          <h3 v-if="batch.schedule.length">排产明细</h3>
          <SupplyDetailTable v-if="batch.schedule.length" class="pdm-column-scroll supply-month__table" :readable-width="380" label="批次排产" :columns="['资源组','日期', ...(capacity ? ['计划工时'] : [])]">
            <tr v-for="(slot, i) in batch.schedule" :key="i"><td>{{ slot.resourceGroupId }}</td><td>{{ slot.date }}</td><td v-if="capacity">{{ slot.hours }}</td></tr>
          </SupplyDetailTable>
        </template>
      </template>
      <template v-else>
        <SupplyDetailTable class="pdm-column-scroll supply-month__table" :readable-width="1420" label="自制原批次明细" :columns="['原批次','项目','发布包','图号 / 版次','名称','资源组','合格 / 有效批量','当前环节','承诺日期','需求日期','质量收齐','全部合格']">
          <tr v-for="r in pageRows" :key="r.releaseId + r.lotId">
            <td><button type="button" class="pdm-text-action" :title="r.lotId" @click="batch = r">{{ r.lotId.slice(0, 8) }}</button></td>
            <td>{{ r.project }}</td><td>{{ r.package }}</td><td>{{ r.drawing }} · {{ r.revision }}</td><td>{{ r.name }}</td><td>{{ resource(r) }}</td>
            <td :title="'原批量 ' + r.assigned">{{ r.qualified }} / {{ r.quantity }} {{ u9UnitName(r.unit) }}</td>
            <td>{{ r.stage }}</td><td>{{ r.promised || '—' }}</td><td>{{ r.required || '—' }}</td><td>{{ r.received || '—' }}</td><td>{{ r.passed || '—' }}</td>
          </tr>
        </SupplyDetailTable>
        <nav v-if="pages > 1" class="pdm-toolbar" aria-label="看板明细分页">
          <button type="button" class="pdm-secondary-action" :disabled="page === 1" @click="page--">上一页</button>{{ page }} / {{ pages }}
          <button type="button" class="pdm-secondary-action" :disabled="page >= pages" @click="page++">下一页</button>
        </nav>
      </template>
    </template>
    <template v-else>
      <header class="pdm-toolbar">
        <nav class="pdm-tabs" aria-label="自制分析页签">
          <button v-for="name in selfBoardTabs" :key="name" type="button" :aria-current="tab === name ? 'page' : undefined" @click="tab = name">{{ name }}</button>
        </nav>
        <PdmDatePicker v-if="tab !== '生产总览'" v-model="month" type="month" value-format="YYYY-MM" format="YYYY-MM" :clearable="false" aria-label="统计月份" />
        <span v-if="data" class="supply-month__caption">非标件自制 · 截至 {{ data.today }}</span>
      </header>
      <div class="pdm-toolbar">
        <SearchField @search="find"><input v-model="search" type="search" aria-label="搜索自制图号或批次" placeholder="图号/名称/批次"
          @keydown.enter.prevent="find" @input="!($event.target as HTMLInputElement).value && (term = '')"></SearchField>
        <select v-model="project" aria-label="看板项目"><option value="">全部项目</option><option v-for="[id, name] in projects" :key="id" :value="id">{{ name }}</option></select>
        <select v-model="group" aria-label="看板资源组"><option value="">全部资源组</option><option v-for="name in groups" :key="name">{{ name }}</option></select>
        <select v-if="tab === '排产分析'" v-model="period" aria-label="统计周期"><option v-for="p in ['日','周','月']" :key="p" :value="p">按{{ p }}</option></select>
        <button type="button" class="pdm-secondary-action" @click="reset">重置</button>
        <button type="button" class="pdm-secondary-action" :disabled="loading" @click="revision++">刷新</button>
      </div>
      <p v-if="loading" role="status">正在读取生产看板…</p>
      <p v-else-if="error" role="alert">{{ error }}</p>
      <template v-else-if="data">
        <div v-if="tab === '生产总览'" class="supply-month__cards pdm-stat-row--100">
          <button v-for="(card, i) in cards" :key="card.title" type="button" class="pdm-stat-card" :class="{ 'is-danger': i === 5 && metrics[i].lots.length }"
            :disabled="!metrics[i].lots.length" @click="open(card.title, metrics[i])">
            <span class="pdm-stat-card__label"><i class="pdm-stat-card__icon"><component :is="card.icon" :size="15" /></i>{{ card.title }}</span>
            <strong>{{ metrics[i].text }}<small>批</small></strong>
            <em class="pdm-stat-card__detail">{{ card.detail }}</em>
          </button>
        </div>
        <div v-if="tab === '排产分析'" class="self-board__links">
          <strong>当前未完成批次</strong>
          <button v-for="plan in planCounts" :key="plan.name" type="button" class="pdm-text-action" :disabled="!plan.metric.lots.length"
            @click="open(plan.name, plan.metric)">{{ plan.name }} {{ plan.metric.text }} 批</button>
          <span v-if="!capacity">查看工时和负荷需产能权限</span>
        </div>
        <span class="supply-month__caption">{{ hints[tab] }} 点击数字查看批次。</span>
        <template v-for="table in tables" :key="table.title">
          <h3>{{ table.title }}</h3>
          <SupplyDetailTable class="pdm-column-scroll supply-month__table" :readable-width="table.heads.length * 93 + 95" :columns="table.heads" :label="table.title" :empty="!table.lines.length">
            <tr v-for="(line, j) in table.lines" :key="j"><td :title="line.label">{{ line.label }}</td>
              <td v-for="(metric, i) in line.cells" :key="i">
                <button v-if="metric.lots.length" type="button" class="pdm-text-action"
                  @click="open([table.title, line.label, table.heads[i+1]].join(' · '), metric)">{{ metric.text }}</button>
                <span v-else>{{ metric.text }}</span>
              </td>
            </tr>
          </SupplyDetailTable>
        </template>
        <p v-if="!tables.length" class="pdm-empty-info">所选月份和筛选条件下暂无记录。</p>
      </template>
    </template>
  </section>
</template>

<style scoped>
.self-board .pdm-toolbar select { width: min(170px, 100%); }
.self-board .supply-detail-grid { max-height: min(50vh, 560px); overflow: auto; }
.self-board :deep(table :is(th, td)) { box-sizing: border-box; text-align: center; vertical-align: middle; }
.self-board :deep(table tbody td:first-child) { overflow: hidden; text-overflow: ellipsis; }
.self-board :deep(table .pdm-text-action) { height: 24px; width: auto; min-width: 0; white-space: nowrap; }
.self-board__links { display: flex; align-items: center; flex-wrap: wrap; gap: 12px; }
.self-board [role=alert] { color: var(--pdm-danger); }
</style>
