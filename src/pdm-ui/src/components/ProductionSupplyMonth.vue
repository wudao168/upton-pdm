<script setup lang="ts">
import { computed, reactive, ref, shallowRef, watch } from 'vue'
import { CalendarClock, ChartNoAxesCombined, CircleAlert, CircleCheck, ClipboardCheck, Clock3, Factory, Layers3, PackageCheck, Truck } from '@lucide/vue'
import { PdmDatePicker as ElDatePicker } from '../datePickers'
import { u9UnitName } from '../u9Units'
import { columns, detailKey, metricText, monthTabs, quantityMetrics, rankedSuppliers, ratios, readSupplyMonth,
  titles, type Drill, type MonthFilters, type MonthGroup, type MonthRow, type MonthSummary, type MonthTab } from '../supplyMonth'
import ProductionSupplyTrace from './ProductionSupplyTrace.vue'
import SupplyMonthMetric from './SupplyMonthMetric.vue'
import SupplyMonthRows from './SupplyMonthRows.vue'
import SearchField from './SearchField.vue'
import '../styles/production-lists.css'
import '../styles/production-supply-month.css'

const props = defineProps<{ token: string; active: boolean }>()
const month = ref(new Date(Date.now() + 8 * 3600000).toISOString().slice(0, 7))
const tab = ref<MonthTab>('月度交付'), refresh = ref(0), search = ref('')
const defaults = (): MonthFilters => ({ project: '', supplier: '', category: '', owner: '', priority: '', search: '' })
const filters = reactive(defaults())
const summary = shallowRef<MonthSummary>(), cutoff = ref(''), loading = ref(false), error = ref('')
const drill = shallowRef<Drill>(), trace = shallowRef<MonthRow>()
const options = shallowRef<MonthSummary['filters']>()
const onlyIssues = ref(false), qualityDrill = computed(() => ({ metric: onlyIssues.value ? 'problems' : 'judged' }))
const sort = ref('overdue'), asc = ref(false), sortUnit = ref('')
const bySupplier = computed(() => tab.value === '供应商绩效' || tab.value === '质检分析' || tab.value === '逾期分析')
const groups = computed(() => {
  if (!summary.value) return []
  if (!bySupplier.value) return summary.value.projects
  const suppliers = summary.value.suppliers.filter(g => tab.value !== '质检分析' || g.counts.judged)
  return rankedSuppliers(suppliers, tab.value === '质检分析' ? 'problemRate' : tab.value === '逾期分析' ? 'overdue' : sort.value,
    sortUnit.value, tab.value === '供应商绩效' && asc.value)
})
const total = computed(() => summary.value?.total)
const units = computed(() => Object.keys(total.value?.units ?? {}))
const peak = computed(() => Math.max(1, ...(summary.value?.trend.map(m => m.counts.deliveredBatches || 0) ?? [])))
function reset() { search.value = ''; Object.assign(filters, defaults()) }
function find() { filters.search = search.value.trim() }
function show(metric: string, group?: MonthGroup, unit?: string) {
  const selected = group?.key ? (bySupplier.value ? { supplier: group.key } : { project: group.key }) : {}
  drill.value = { metric: detailKey(metric), ...selected, unit }
}
function setSort(key: string) {
  asc.value = sort.value === key ? !asc.value : false
  sort.value = key
}
watch(() => props.token, () => { options.value = undefined; reset() })
watch(() => [props.token, props.active, month.value, ...Object.values(filters), refresh.value], async (_, __, cleanup) => {
  drill.value = trace.value = undefined
  error.value = ''
  summary.value = undefined
  loading.value = false
  if (!props.token || !props.active || !month.value) return
  const request = new AbortController()
  cleanup(() => request.abort())
  loading.value = true
  try {
    const data = await readSupplyMonth(props.token, month.value, filters, request.signal)
    if (request.signal.aborted || !data.summary) return
    summary.value = data.summary
    options.value = data.summary.filters
    cutoff.value = data.cutoff
    if (!units.value.includes(sortUnit.value)) sortUnit.value = units.value[0] || ''
  } catch {
    if (!request.signal.aborted) error.value = '读取外协月度看板失败，请核对项目跟单权限和网络后刷新。'
  } finally {
    if (!request.signal.aborted) loading.value = false
  }
}, { immediate: true })

const cards = computed(() => {
  const c = total.value?.counts ?? {}
  function card(key: string, icon: typeof Truck, unit: string, hint: string, danger = false) {
    const ratio = ratios[key]
    return { key, icon, unit, danger: danger && !!c[detailKey(key)], value: metricText(c, key),
      hint: ratio ? hint + ' ' + (c[ratio[0]] || 0) + ' / ' + (c[ratio[1]] || 0) : hint }
  }
  const latest = card('latestRate', CircleCheck, '', '准时 / 有效批次')
  const overdue = card('overdue', Clock3, '批', '首交、重交按原批去重', true)
  const problems = card('problemRate', CircleAlert, '', '问题 / 判定笔数')
  switch (tab.value) {
    case '月度交付': return [
      card('projects', Layers3, '个', '按图纸下发月去重'), card('due', CalendarClock, '批', '按最新承诺交期'),
      card('deliveredBatches', Truck, '批', '分批交货按原批去重'), card('full', PackageCheck, '批', '当月首次累计收齐'),
      card('originalRate', ClipboardCheck, '', '准时 / 有效批次'), latest]
    case '逾期分析': return [overdue, card('reworkOverdue', CircleAlert, '批', '按待交轮次交期', true),
      card('unconfirmed', CalendarClock, '批', '仍待交且缺少交期'), card('late', Truck, '批', '本月收齐且晚于最新承诺'),
      card('avgDelay', Clock3, '', '仅计延期完成批次'), card('maxDelay', ChartNoAxesCombined, '', '本月最长延期')]
    case '质检分析': return [card('judged', ClipboardCheck, '笔', '首检、复检按判定流水计'), problems,
      card('reworkBatches', Factory, '批', '当月发生返工的原批次'), card('rounds', Layers3, '轮', '当月新开返工或退货轮次'),
      card('unknownSource', CircleAlert, '笔', '检验或轮次来源不明确', true)]
    default: return [card('batches', Layers3, '批', '当月统计涉及的原批次'), latest, overdue, problems,
      card('contacts', ClipboardCheck, '次', '原批及各轮催办'), card('issues', CircleAlert, '条', '截至统计日仍未关闭', true)]
  }
})
const metrics = computed(() => {
  switch (tab.value) {
    case '月度交付': return ['delivered', 'received', 'redelivered', 'rereceived', 'pass', 'conceded']
    case '质检分析': return ['inspected', 'firstRate', 'firstRework', 'reinspected', 'reRate', 'rejectedAgain', 'conceded', 'returned', 'scrap', 'unclear']
    default: return []
  }
})
const secondary = computed(() => tab.value === '月度交付'
  ? ['normalProjects', 'urgentProjects', 'receivedBatches', 'missingPromise']
  : tab.value === '逾期分析' ? ['initialOverdue', 'awaitingReceipt', 'urgentPending'] : [])
const scope = computed(() => {
  if (!drill.value) return ''
  const d = drill.value
  return [options.value?.projects.find(p => p.key === (d.project || filters.project))?.label,
    options.value?.suppliers.find(s => s.key === (d.supplier || filters.supplier))?.label, filters.search, d.issueType, d.party]
    .filter(Boolean).join(' · ')
})
</script>

<template>
  <ProductionSupplyTrace v-if="trace" :token="token" :active="active" :target="trace" read-only
    :round-id="trace.movement?.roundId" :event-id="trace.movement?.id" @back="trace = undefined" />
  <section v-show="!trace && !drill" class="production-list supply-month" aria-label="外协月度看板" :aria-busy="loading">
    <header class="pdm-toolbar">
      <nav class="pdm-tabs" aria-label="月度分析页签">
        <button v-for="name in monthTabs" :key="name" type="button" :aria-current="tab === name ? 'page' : undefined"
          @click="tab = name">{{ name }}</button>
      </nav>
      <el-date-picker v-model="month" type="month" value-format="YYYY-MM" format="YYYY-MM" :clearable="false" aria-label="业务月份" />
      <span class="supply-month__caption">非标件外协 <template v-if="summary">· 截至 {{ cutoff }}{{ month > cutoff.slice(0, 7) ? ' · 未来月份仅列计划' : '' }}</template></span>
    </header>
    <div class="pdm-toolbar">
      <SearchField @search="find"><input v-model="search" type="search" aria-label="搜索图号或批次" placeholder="图号/名称/批次"
        @keydown.enter.prevent="find" @input="!($event.target as HTMLInputElement).value && (filters.search = '')"></SearchField>
      <select v-model="filters.project" aria-label="筛选月度项目"><option value="">全部项目</option>
        <option v-for="item in options?.projects" :key="item.key" :value="item.key">{{ item.label }}</option></select>
      <select v-model="filters.supplier" aria-label="筛选月度供应商"><option value="">全部供应商</option>
        <option v-for="item in options?.suppliers" :key="item.key" :value="item.key">{{ item.label }}</option></select>
      <select v-model="filters.owner" aria-label="筛选分管及协同人员"><option value="">全部分管人员</option><option value="@none">未分管</option>
        <option v-for="p in options?.owners" :key="p.username" :value="p.username">{{ p.displayName || '姓名待补充' }}</option></select>
      <select v-model="filters.category" aria-label="筛选采购类别"><option value="">全部采购类别</option>
        <option v-for="item in options?.categories" :key="item">{{ item }}</option></select>
      <select v-model="filters.priority" aria-label="筛选紧急程度"><option value="">全部紧急程度</option>
        <option value="normal">普通</option><option value="urgent">加急</option></select>
      <button class="pdm-secondary-action" @click="reset">重置</button>
      <button class="pdm-secondary-action" :disabled="loading" @click="refresh++">刷新</button>
    </div>
    <p v-if="error" role="alert">{{ error }}</p>
    <p v-else-if="loading" role="status">正在汇总交付与检验流水…</p>
    <template v-if="summary && total">
      <div class="supply-month__cards pdm-stat-row--100">
        <button v-for="card in cards" :key="card.key" type="button" class="pdm-stat-card" :class="{ 'is-danger': card.danger }"
          :disabled="!total.counts[detailKey(card.key)]" @click="show(card.key)">
          <span class="pdm-stat-card__label"><i class="pdm-stat-card__icon"><component :is="card.icon" :size="15" /></i>{{ titles[card.key] }}</span>
          <strong>{{ card.value }}<small v-if="card.unit">{{ card.unit }}</small></strong>
          <em class="pdm-stat-card__detail">{{ card.hint }}</em>
        </button>
      </div>
      <div class="supply-month__scope">
        <template v-for="key in [...secondary, 'unlinked', 'review']" :key="key">
          <button v-if="total.counts[key] || secondary.includes(key)" class="pdm-text-action" :disabled="!total.counts[key]"
            @click="show(key)">{{ titles[key] }} {{ total.counts[key] || 0 }}</button>
        </template>
        <span v-if="tab === '月度交付'">按首收齐套月计算兑现率，提前或当天收齐均算准时。返工交接单列。</span>
        <span v-else-if="tab === '逾期分析'">逾期按截点仍待交的数量判定。已交待收不计待交逾期，首交和返工可能重叠。</span>
        <span v-else-if="tab === '质检分析'">合格率按同单位普通合格量计算。让步、返工、退货、质检报废均计问题，待检不计判定。</span>
        <span v-else>按当前供应商档案关联。点击分子、分母可分别核对明细。{{ options?.directoryVisible ? '' : '查看分类和协同人员需供应商库权限。' }}</span>
      </div>

      <section v-if="tab === '月度交付'" class="supply-month__trend" aria-label="近12个月交付趋势">
        <h3>近12个月首交批次 <span>点击月份查看当月交货</span></h3>
        <div>
          <button v-for="point in summary.trend" :key="point.key" type="button" class="pdm-chart-row-button" :title="point.key + ' · ' + (point.counts.deliveredBatches || 0) + ' 批'"
            :aria-current="point.key === month ? 'date' : undefined" @click="point.key === month ? show('deliveredBatches') : month = point.key">
            <span>{{ point.counts.deliveredBatches || 0 }}</span>
            <i :style="{ height: (point.counts.deliveredBatches || 0) / peak * 52 + 'px' }"></i>
            <small>{{ point.key }}</small>
          </button>
        </div>
      </section>
      <div v-if="metrics.length && units.length" class="pdm-column-scroll supply-month__table">
        <table :data-pdm-min-width="metrics.length * 100 + 60" aria-label="按计量单位汇总"><thead><tr><th>单位</th><th v-for="key in metrics" :key="key">{{ titles[key] }}</th></tr></thead>
          <tbody><tr v-for="unit in units" :key="unit"><th>{{ u9UnitName(unit) }}</th>
            <td v-for="key in metrics" :key="key"><SupplyMonthMetric :values="total.units[unit]" :metric="key"
              @open="show($event, undefined, unit)" /></td></tr></tbody>
        </table>
      </div>
      <div v-if="tab === '逾期分析'" class="supply-month__scope">
        <h3>逾期未交 · 最近关联异常</h3>
        <button v-for="d in summary.delays" :key="d.issueType + d.party" class="pdm-text-action"
          @click="drill = { metric: 'overdue', issueType: d.issueType, party: d.party }">
          {{ d.issueType }} · {{ d.party }} {{ d.batches }} 批</button>
        <span v-if="!summary.delays.length">无逾期未交批次</span>
      </div>
      <div class="pdm-toolbar">
        <h3>{{ tab === '月度交付' ? '项目交付明细' : tab === '质检分析' ? '供应商质量排名' : tab === '逾期分析' ? '供应商逾期分析' : '供应商绩效排名' }}</h3>
        <template v-if="tab === '供应商绩效'">
          <select v-model="sort" aria-label="绩效排序指标"><option v-for="key in columns[tab]" :key="key" :value="key">{{ titles[key] }}</option></select>
          <select v-if="quantityMetrics.has(sort) && units.length > 1" v-model="sortUnit" aria-label="排序计量单位">
            <option v-for="unit in units" :key="unit" :value="unit">{{ u9UnitName(unit) }}</option></select>
          <button class="pdm-secondary-action" @click="asc = !asc">{{ asc ? '升序 ↑' : '降序 ↓' }}</button>
        </template>
        <span class="supply-month__caption">点击数字查看原批次，比例右侧显示样本。</span>
      </div>
      <div v-if="groups.length" class="pdm-column-scroll supply-month__table">
        <table :key="tab" aria-label="月度分组统计" :data-pdm-min-width="tab === '供应商绩效' ? 2320 : 1280">
          <thead><tr><th>{{ bySupplier ? '供应商' : '项目' }}</th>
            <th v-if="tab === '供应商绩效'">分类 / 主分管 / 协同</th>
            <th v-for="key in columns[tab]" :key="key">
              <button v-if="tab === '供应商绩效'" @click="setSort(key)">{{ titles[key] }}{{ sort === key ? (asc ? ' ↑' : ' ↓') : '' }}</button>
              <template v-else>{{ titles[key] }}</template>
            </th></tr></thead>
          <tbody><tr v-for="group in [total, ...groups]" :key="group.key">
            <td :title="group.label"><button type="button" :disabled="!group.counts.batches" @click="show('batches', group)">{{ group.label }}</button></td>
            <td v-if="tab === '供应商绩效'" class="supply-month__note"><template v-if="group.key">
              <span :title="group.categories.join('、')">{{ group.categories.join('、') || '—' }}</span>
              <small :title="[group.owner || '未分管', ...group.collaborators].join(' · ')">{{ group.owner || '未分管' }} · {{ group.collaborators.join('、') || '—' }}</small>
            </template></td>
            <td v-for="key in columns[tab]" :key="key">
              <template v-if="quantityMetrics.has(key)">
                <div v-for="(values, unit) in group.units" :key="unit" class="supply-month__amount">
                  <SupplyMonthMetric :values="values" :metric="key" @open="show($event, group, String(unit))" />
                  <span v-if="!ratios[key] || Object.keys(group.units).length > 1">{{ u9UnitName(String(unit)) }}</span>
                </div>
                <span v-if="!Object.keys(group.units).length">—</span>
              </template>
              <SupplyMonthMetric v-else :values="group.counts" :metric="key" @open="show($event, group)" />
            </td>
          </tr></tbody>
        </table>
      </div>
      <p v-else class="pdm-empty-info">所选月份和条件下没有对应的外协记录</p>
      <SupplyMonthRows v-if="tab === '质检分析'" :active="active" :token="token" :month="month" :filters="filters" inline
        :drill="qualityDrill" @trace="trace = $event">
        <label><input v-model="onlyIssues" type="checkbox"> 只看问题</label>
      </SupplyMonthRows>
    </template>
  </section>
  <section v-if="drill" v-show="!trace" class="production-list supply-month">
    <SupplyMonthRows :active="active" :token="token" :month="month" :filters="filters" :drill="drill"
      @back="drill = undefined" @trace="trace = $event"><span>{{ scope }}</span></SupplyMonthRows>
  </section>
</template>
