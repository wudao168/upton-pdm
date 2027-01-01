<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, shallowRef, watch } from 'vue'
import { ElPagination } from 'element-plus'
import { PdmDatePicker } from '../datePickers'
import { readSupplyDetail, readSupplyVisits, visitFilter, type SupplyBoard, type SupplyDetail,
  type SupplyVisitItem, type SupplyVisitReport } from '../productionSupply'
import ProductionSupplyDetail from './ProductionSupplyDetail.vue'
import SearchField from './SearchField.vue'
import SupplyDetailTable from './SupplyDetailTable.vue'

const props = defineProps<{ token: string; username: string; board: SupplyBoard; canFollow: boolean; canAssign: boolean }>()
const emit = defineEmits<{ back: []; changed: [] }>()
const filter = reactive(visitFilter())
const report = shallowRef<SupplyVisitReport>()
const selected = shallowRef<{ detail: SupplyDetail; id: string }>()
const loading = ref(false), error = ref(''), changed = ref(false)
const views = { byMonth: '月份', byOwner: '登记人', bySupplier: '供应商' } as const
const group = ref<keyof typeof views>('byMonth')
const groupFilter = computed(() => ({ byMonth: 'month', byOwner: 'owner', bySupplier: 'supplier' } as const)[group.value])
const groups = computed(() => report.value?.[group.value] ?? [])
let request: AbortController | undefined
let delay: number | undefined
function stop() { window.clearTimeout(delay); request?.abort() }
function begin() {
  stop()
  error.value = ''
  loading.value = true
  request = new AbortController()
  return request.signal
}
async function load(page = 1) {
  const signal = begin()
  try {
    const data = await readSupplyVisits(props.token, filter, page, signal)
    if (!signal.aborted) report.value = data
  } catch {
    if (!signal.aborted) {
      report.value = undefined
      error.value = '读取现场记录失败，请检查网络及项目附件权限后刷新。'
    }
  } finally { if (!signal.aborted) loading.value = false }
}
async function inspect(item: SupplyVisitItem) {
  const signal = begin()
  try {
    const detail = await readSupplyDetail(props.token, item, signal)
    if (signal.aborted) return
    if (!detail.visits.some(v => v.id === item.visit.id)) {
      error.value = '记录已移除、批次已改派或权限已变更，请刷新后重试。'
      report.value = undefined
      return
    }
    selected.value = { detail, id: item.visit.id }
  } catch {
    if (!signal.aborted) {
      report.value = undefined
      error.value = '无法读取该批次，请核对跟单及附件权限后刷新。'
    }
  } finally { if (!signal.aborted) loading.value = false }
}
function back() {
  selected.value = undefined
  if (changed.value) {
    changed.value = false
    emit('changed')
    void load(report.value?.page)
  }
}
function reset() {
  if (JSON.stringify(filter) === JSON.stringify(visitFilter())) void load()
  else Object.assign(filter, visitFilter())
}
watch(filter, () => {
  stop()
  loading.value = true
  delay = window.setTimeout(() => void load(), 220)
})
watch(() => props.token, () => { report.value = undefined; selected.value = undefined; void load() }, { immediate: true })
onBeforeUnmount(stop)
</script>

<template>
  <section v-show="!selected" class="supply-detail supply-visits" aria-label="外协现场追踪" :aria-busy="loading">
    <header class="pdm-toolbar">
      <button type="button" class="pdm-secondary-action" @click="emit('back')">返回</button>
      <h2>现场追踪</h2>
      <span>按现场日期统计当前分配的非标件外协记录，现场天数按日期去重。</span>
    </header>
    <div class="pdm-toolbar">
      <SearchField @search="load()"><input v-model="filter.search" type="search" aria-label="搜索现场记录"
        title="项目、图号、批次、地点、事由、进度或审批单号" placeholder="批次/地点/进度" @keydown.enter.prevent="load()"></SearchField>
      <PdmDatePicker v-model="filter.month" type="month" format="YYYY-MM" value-format="YYYY-MM" placeholder="全部月份" aria-label="现场月份" />
      <select v-model="filter.project" aria-label="现场项目"><option value="">全部项目</option>
        <option v-for="o in report?.projects" :key="o.key" :value="o.key">{{ o.label }}</option></select>
      <select v-model="filter.supplier" aria-label="现场供应商"><option value="">全部供应商</option>
        <option v-for="o in report?.suppliers" :key="o.key" :value="o.key">{{ o.label }}</option></select>
      <select v-model="filter.owner" aria-label="现场登记人"><option value="">全部登记人</option>
        <option v-for="o in report?.owners" :key="o.key" :value="o.key">{{ o.label }}</option></select>
      <button class="pdm-secondary-action" @click="reset">重置</button>
      <button class="pdm-secondary-action" :disabled="loading" @click="load(report?.page)">刷新</button>
    </div>
    <p v-if="error" role="alert" class="supply-detail-danger">{{ error }}</p>
    <p v-else-if="loading" role="status">正在读取现场记录…</p>
    <template v-if="report">
      <nav class="pdm-tabs" aria-label="现场统计维度">
        <button v-for="(label, key) in views" :key="key" :aria-current="key === group ? 'page' : undefined" @click="group = key">按{{ label }}</button>
      </nav>
      <SupplyDetailTable class="visits-stats" label="现场追踪统计" :columns="[views[group], '记录数', '现场天数', '项目数', '供应商数', '照片数']" :min-width="600">
        <tr v-for="row in [report.totals, ...groups]" :key="row.key">
          <td><button v-if="row.key" class="pdm-text-action" :aria-pressed="filter[groupFilter] === row.key"
            @click="filter[groupFilter] = filter[groupFilter] === row.key ? '' : row.key">{{ row.label }}</button>
            <strong v-else>合计</strong></td>
          <td>{{ row.visits }}</td><td>{{ row.days }}</td><td>{{ row.projects }}</td><td>{{ row.suppliers }}</td><td>{{ row.photos }}</td>
        </tr>
      </SupplyDetailTable>
      <h3>现场记录 · 共 {{ report.totals.visits }} 条</h3>
      <SupplyDetailTable label="现场记录明细" :columns="['现场日期','原批次','项目 / 发布包','图号 / 名称','供应商','登记人','地点','出差事由','进度及说明','审批单号','照片数']"
        :min-width="1190" :empty="!report.rows.length">
        <tr v-for="item in report.rows" :key="item.visit.id">
          <td>{{ item.visit.date }}</td>
          <td><button class="pdm-text-action" :disabled="loading" :title="item.lotId" @click="inspect(item)">{{ item.lotId.slice(0, 8) }}</button></td>
          <td>{{ item.project }}<br>{{ item.package }}</td><td>{{ item.drawing }}<br>{{ item.name }}</td>
          <td>{{ item.supplier }}</td><td>{{ item.visit.actor }}</td><td>{{ item.visit.place }}</td>
          <td>{{ item.visit.purpose || '—' }}</td><td>{{ item.visit.note }}</td><td>{{ item.visit.approvalRef || '—' }}</td><td>{{ item.photos }}</td>
        </tr>
      </SupplyDetailTable>
      <el-pagination v-if="report.totals.visits > report.pageSize" layout="total, prev, pager, next"
        :total="report.totals.visits" :current-page="report.page" :page-size="report.pageSize" :disabled="loading" @current-change="load" />
    </template>
  </section>
  <ProductionSupplyDetail v-if="selected" :items="[selected.detail.batch]" :preloaded="selected.detail" :focus-visit="selected.id"
    :board="board" :token="token" :username="username" :can-follow="canFollow" :can-assign="canAssign"
    initial-tab="催办记录" :bulk-contact="false" back-label="返回现场追踪" @back="back" @changed="changed = true" />
</template>

<style scoped>
.supply-visits h2 { font-size:var(--pdm-font-size-heading);margin:0 }
.supply-visits .pdm-toolbar { flex-wrap:wrap }
.supply-visits select { max-width:190px }
.supply-visits :deep(.supply-detail-grid) { flex:none;max-height:42vh }
.supply-visits .visits-stats { max-height:26vh }
.supply-visits :deep(th) { position:sticky;top:0 }
.supply-visits :deep(td) { overflow-wrap:anywhere;max-width:230px }
.supply-visits :deep(button[aria-pressed=true]) { text-decoration:underline }
</style>
