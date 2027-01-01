<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, shallowRef, watch } from 'vue'
import { CalendarClock, CircleAlert, ClipboardList, Clock3, PhoneCall, Truck } from '@lucide/vue'
import { ElPagination } from 'element-plus'
import { u9UnitName } from '../u9Units'
import { readSupply, supplyFilter, type SupplyBoard, type SupplyRow, type SupplyTraceTarget } from '../productionSupply'
import ProductionSupplyDetail from './ProductionSupplyDetail.vue'
import ProductionSupplyVisits from './ProductionSupplyVisits.vue'
import { PdmDatePicker } from '../datePickers'
import SearchField from './SearchField.vue'

const props = defineProps<{ token: string; username: string; initialProject?: string; initialBatch?: SupplyTraceTarget; returnLabel?: string;
  active: boolean; canFollow: boolean; canAssign: boolean }>()
const emit = defineEmits<{ returnTrace: [] }>()

const filter = reactive({ ...supplyFilter(), project: props.initialProject || '', search: props.initialBatch?.lotId || '' })
watch(() => props.initialProject, value => { filter.project = value || '' })
const board = shallowRef<SupplyBoard>()
const loading = ref(false), error = ref(''), checked = ref<string[]>([])
const selected = shallowRef<SupplyRow[]>([])
const bulk = computed(() => (board.value?.rows ?? []).filter(item => checked.value.includes(item.lotId)))
const open = ref(false), detail = ref('物料'), bulkContact = ref(false)
const changed = ref(false)
const visiting = ref(false), more = ref(false), analysis = ref(false)
const categories = computed(() => Object.keys(board.value?.templates ?? {}).filter(k => !k.startsWith('加急-')))
const filtered = computed(() => !!(filter.dueRange?.length || filter.priority || filter.completeness || filter.sort))
const dayText = (n?: number) => n == null ? '—' : n + ' 天'
const variance = (n?: number) => n == null ? '—' : n === 0 ? '当日' : n > 0 ? '晚 ' + n + ' 天' : '早 ' + -n + ' 天'
let pendingBatch = props.initialBatch
const cards = [
  ['待交货', Truck, '', '有效外协批次'], ['待跟进', PhoneCall, '', '今日需催办'],
  ['已延期', Clock3, 'is-danger', '超过承诺日'], ['今日到期', CalendarClock, 'is-warning', '当日待交'],
  ['3天内到期', ClipboardList, '', '未来 1–3 天'], ['未结异常', CircleAlert, 'is-warning', '仍待处理']
] as const
// 表格和公共列宽偏好共用同一组最小值，窄屏保留日期与数量。
const minimums = computed(() => [
  ...(props.canFollow ? [50] : []), 88, 116, 122, 104, 100,
  ...(analysis.value ? [96, 96, 96, 96, 94, 86, 100, 130] : [90, 96, 96, 96, 100, 74, 60, 104]), 122
])
const tableWidth = computed(() => minimums.value.reduce((sum, width) => sum + width, 0))
const allowWrite = (r: SupplyRow) => props.canFollow && r.canEdit
const canBatch = (r: SupplyRow) => allowWrite(r) && r.pending &&
  (!bulk.value.length || bulk.value[0]?.releaseId === r.releaseId)
let current: AbortController | undefined
let delay: number | undefined
function clearTimer() { window.clearTimeout(delay) }
function stop() { current?.abort(); clearTimer() }
async function load(page = 1) {
  stop()
  if (!props.active || !props.token) return
  const request = current = new AbortController()
  checked.value = []; loading.value = true; error.value = ''
  try {
    const result = await readSupply(props.token, filter, page, request.signal)
    if (!request.signal.aborted) {
      board.value = result
      if (pendingBatch) {
        const target = pendingBatch
        const matching = result.rows.find(row => row.lotId === target.lotId && row.releaseId === target.releaseId)
        pendingBatch = undefined
        if (matching) {
          detail.value = '分批交付'
          selected.value = [matching]
          open.value = true
        }
      }
    }
  } catch {
    if (!request.signal.aborted) { board.value = undefined; error.value = '加载失败，请检查网络及项目跟单权限后刷新。' }
  } finally { if (!request.signal.aborted) loading.value = false }
}
watch(() => [props.token, props.active, props.canFollow, props.canAssign], () => {
  stop(); board.value = undefined; open.value = false; selected.value = []
  visiting.value = false
  if (props.active) void load()
}, { immediate: true })
watch(filter, () => {
  stop(); checked.value = []; loading.value = true
  delay = window.setTimeout(() => void load(), 220)
})
onBeforeUnmount(stop)
function closeVisits() {
  visiting.value = false
  if (!open.value && changed.value) void load(board.value?.page)
}
function reset() {
  pendingBatch = undefined
  more.value = false
  if (JSON.stringify(filter) === JSON.stringify(supplyFilter())) void load()
  else Object.assign(filter, supplyFilter())
}
function inspect(items: SupplyRow[], kind = '', tab = '物料') {
  if (loading.value || !items.length) return
  changed.value = false
  detail.value = tab
  bulkContact.value = kind === 'Contact'
  selected.value = items
  open.value = true
}

function back() {
  if (props.initialBatch) { emit('returnTrace'); return }
  open.value = false
  selected.value = []
  if (changed.value) void load(board.value?.page)
}
</script>

<template>
  <section v-show="!open && !visiting" class="supply" aria-label="非标件外协跟单" :aria-busy="loading">
    <div class="supply-controls pdm-toolbar">
      <button v-if="initialBatch" class="pdm-secondary-action" @click="emit('returnTrace')">{{ returnLabel || '返回追溯' }}</button>
      <SearchField @search="load()"><input v-model="filter.search" type="search" aria-label="搜索项目、图号、物料或发布包"
        title="搜索批次、项目、图号、物料、发布包、供应商或分管人员" placeholder="图号/名称/批次" @keydown.enter.prevent="load()"></SearchField>
      <select v-model="filter.project" aria-label="筛选项目"><option value="">全部项目</option><option v-for="p in board?.projects" :key="p">{{ p }}</option></select>
      <select v-model="filter.supplierKey" aria-label="筛选供应商"><option value="">全部供应商</option><option v-for="s in board?.supplierOptions" :key="s.key" :value="s.key">{{ s.label }}</option></select>
      <select v-model="filter.owner" aria-label="筛选分管人员">
        <option value="">{{ board?.directoryVisible ? '分管及协同人员' : '全部分管人员' }}</option>
        <option value="@mine">{{ board?.directoryVisible ? '我分管或协同' : '我分管的' }}</option><option value="@none">未分管</option>
        <option v-for="o in board?.owners" :key="o.username" :value="o.username">{{ o.displayName }}</option>
      </select>
      <select v-model="filter.category" aria-label="筛选加工类别"><option value="">全部类别</option><option>未分类</option><option v-for="key in categories" :key="key">{{ key }}</option></select>
      <select v-model="filter.metric" aria-label="筛选跟单状态"><option v-for="(count, key) in board?.counts" :key="key" :value="key">{{ key }} ({{ count }})</option></select>
      <button class="pdm-secondary-action" :aria-expanded="more" @click="more = !more">{{ more ? '收起筛选' : filtered ? '筛选中' : '更多筛选' }}</button>
      <button class="pdm-secondary-action" @click="reset">重置</button>
      <button class="pdm-secondary-action" :disabled="loading" @click="load(board?.page)">刷新</button>
      <button v-if="board?.canReadVisits" class="pdm-secondary-action" :disabled="loading" @click="visiting = true">现场追踪</button>
    </div>
    <div v-if="more" class="supply-controls pdm-toolbar">
      <PdmDatePicker v-model="filter.dueRange" type="daterange" value-format="YYYY-MM-DD" range-separator="至" start-placeholder="承诺交期起" end-placeholder="承诺交期止" />
      <select v-model="filter.priority" aria-label="筛选紧急程度"><option value="">全部紧急程度</option><option value="normal">普通</option><option value="urgent">加急</option></select>
      <select v-model="filter.completeness" aria-label="筛选资料完整性"><option value="">全部资料状态</option>
        <option v-for="key in ['完整','缺承诺交期','缺分管人员','缺确认日期','缺首收齐套日期','暂停或变更中']" :key="key">{{ key }}</option></select>
      <select v-model="filter.sort" aria-label="交期排序"><option value="">风险优先</option><option value="due">承诺交期从早到晚</option>
        <option value="follow">跟进日期从早到晚</option><option value="variance">首收偏差从大到小</option><option value="issued">最近下发优先</option></select>
      <span>交期按当前待交的首交或返工承诺筛选。</span>
    </div>
    <div v-if="board" class="supply-cards pdm-stat-row--100">
      <button v-for="[key, icon, tone, hint] in cards" :key="key" class="pdm-stat-card"
        :class="board.counts[key] ? tone : ''" :aria-pressed="filter.metric === key" @click="filter.metric = filter.metric === key ? '全部' : key">
        <span class="pdm-stat-card__label">{{ key }}<i class="pdm-stat-card__icon" aria-hidden="true"><component :is="icon" :size="15" /></i></span>
        <strong>{{ board.counts[key] ?? 0 }}<small>批</small></strong><em class="pdm-stat-card__detail">{{ hint }}</em>
      </button>
    </div>
    <div class="supply-summary">
      <strong>非标件外协 · 交期跟踪</strong>
      <template v-if="board">
        <button class="supply-link pdm-text-action" :aria-pressed="filter.metric === '已验收'"
          @click="filter.metric = filter.metric === '已验收' ? '全部' : '已验收'">已验收 {{ board.readyLines }}/{{ board.lines }} 批</button>
        <button v-for="key in ['返工待交货','返工逾期','返工待收货','待复检','7天内到期','加急','节点逾期','风险','待确认']" :key="key" class="supply-link pdm-text-action"
          :aria-pressed="filter.metric === key" @click="filter.metric = filter.metric === key ? '全部' : key">{{ key }} {{ board.counts[key] ?? 0 }}</button>
        <span v-if="loading">更新中…</span>
        <button class="pdm-secondary-action" :aria-pressed="analysis" @click="analysis = !analysis">{{ analysis ? '跟单进度' : '交期分析' }}</button>
        <button v-if="canFollow" class="pdm-secondary-action" :disabled="!bulk.length || loading" title="选择同一发布包内的待交货批次" @click="inspect(bulk, 'Contact')">批量催办</button>
      </template>
    </div>
    <p v-if="error" class="supply-error" role="alert">{{ error }}</p>
    <div v-else class="supply-table">
      <table :key="String(analysis)" :data-pdm-min-width="tableWidth" :data-pdm-column-minimums="minimums.join(',')"
        :style="{ minWidth: tableWidth + 'px' }" aria-label="非标件外协跟单批次">
        <thead><tr>
          <th v-if="canFollow">选择</th><th>交期状态</th><th>供应商 / 分管人</th><th>项目号 / 发布包</th><th>图号 / 版本</th><th>物料名称</th>
          <template v-if="analysis">
            <th>图纸下发</th><th>原承诺</th><th>最新承诺</th><th>首收齐套</th><th>首收偏差</th>
            <th>改期 / 周期</th><th>最近确认</th><th>资料完整性</th>
          </template>
          <template v-else><th>加工节点</th><th>承诺交期</th><th>需求日期</th><th>下次跟进</th><th>交货 / 分配</th><th>返工中</th><th>合格</th><th>制造状态</th></template><th>操作</th>
        </tr></thead>
        <tbody><tr v-for="r in board?.rows" :key="r.lotId">
          <td v-if="canFollow"><input v-model="checked" type="checkbox" :aria-label="'选择批次 ' + r.drawing" :value="r.lotId" :disabled="!canBatch(r)" /></td>
          <td :class="{ 'supply-error': r.risk }">{{ r.returning ? (r.rework?.overdue ? '返工逾期' : '返工待交货') : r.alert }}<small v-if="r.returning && r.pending">首交 {{ r.alert }}</small><small v-if="r.issues" class="supply-error">{{ r.issues }} 项异常</small></td>
          <td>{{ r.supplier }}<small>{{ r.ownerName }}</small></td>
          <td :title="r.projectName">{{ r.project }}<small>{{ r.package }}</small></td>
          <td>{{ r.drawing || r.materialCode }}<small>{{ r.revision }}</small></td><td>{{ r.name }}<small v-if="r.urgent" class="supply-error">加急</small></td>
          <template v-if="analysis">
            <td>{{ r.progress?.issued || '—' }}</td><td>{{ r.log.original || '—' }}</td>
            <td><button class="supply-link" @click="inspect([r], '', '交期留痕')">{{ r.promise || '待确认' }}</button></td>
            <td>{{ r.progress?.fullReceipt || '未齐套' }}<small>已收 {{ r.progress?.received ?? 0 }} / {{ r.quantity }}</small></td>
            <td :class="{ 'supply-error': (r.progress?.varianceDays ?? 0) > 0 }">
              <template v-if="r.progress?.fullReceipt">{{ variance(r.progress.varianceDays) }}</template>
              <template v-else-if="r.progress?.varianceDays != null">{{ r.progress.varianceDays > 0 ? '超期 ' : '还剩 ' }}{{ dayText(Math.abs(r.progress.varianceDays)) }}</template>
              <template v-else>—</template>
            </td>
            <td>{{ r.progress?.changes ?? 0 }} 次<small>{{ dayText(r.progress?.leadDays) }}</small></td>
            <td :title="r.progress?.lastProgress"><button class="supply-link" @click="inspect([r], '', '催办记录')">{{ r.last || '未确认' }}</button>
              <small class="progress-note">{{ r.progress?.lastProgress }}</small></td><td>{{ r.progress?.dataStatus || '—' }}</td>
          </template>
          <template v-else>
            <td><button class="supply-link" :class="{ 'supply-error': r.nodeLate }" @click="inspect([r], '', '工序节点')">{{ r.node }}</button><small>{{ r.log.category }}</small></td>
            <td>{{ r.promise || '待确认' }}<small v-if="r.returning">返工 {{ r.rework?.promise || '待确认' }}</small></td><td>{{ r.required || '—' }}</td>
            <td><button class="supply-link" @click="inspect([r], '', '催办记录')">{{ r.next || r.rework?.next || '—' }}</button><small v-if="r.next && r.rework?.next">返工 {{ r.rework.next }}</small></td>
            <td><button class="supply-link" @click="inspect([r], '', '分批交付')">{{ r.delivered }} / {{ r.quantity }} {{ u9UnitName(r.unit) }}</button></td>
            <td>{{ r.rework?.toDeliver || 0 }}</td><td>{{ r.qualified }}<small v-if="r.conceded">让步 {{ r.conceded }}</small></td><td>{{ r.stage }}</td>
          </template>
          <td><button v-if="r.returning && canAssign" class="supply-link" :disabled="loading" @click="inspect([r], '', '返工记录')">重新交货</button>
            <button class="supply-link" :disabled="loading" @click="inspect([r])">{{ allowWrite(r) ? '跟单' : '详情' }}</button><small :title="r.lotId">{{ r.lotId.slice(0, 8) }}</small></td>
        </tr></tbody>
      </table>
      <p v-if="!board?.rows.length" class="pdm-empty-info">{{ loading ? '正在读取外协批次…' : '暂无符合条件的非标件外协批次' }}</p>
    </div>
    <el-pagination v-if="board" layout="total, prev, pager, next" :total="board.total" :current-page="board.page" :page-size="board.pageSize"
      :disabled="loading" @current-change="load" />
  </section>
  <ProductionSupplyVisits v-if="visiting && board" :token="token" :username="username" :board="board" :can-follow="canFollow" :can-assign="canAssign"
    @back="closeVisits" @changed="changed = true" />
  <ProductionSupplyDetail v-if="!visiting && open && board && selected.length" :key="selected[0]?.lotId" :items="selected"
    :token="token" :username="username" :board="board" :initial-tab="detail" :bulk-contact="bulkContact"
    @visits="detail = '催办记录'; visiting = true"
    :back-label="initialBatch ? returnLabel || '返回追溯' : undefined"
    :can-follow="canFollow" :can-assign="canAssign" @back="back" @changed="changed = true" />
</template>

<style scoped>
.supply{font:var(--pdm-font-size-body)/1.5 var(--pdm-font-ui);color:var(--pdm-text);display:flex;flex-direction:column;min-width:0;min-height:0;gap:10px}
.supply{flex:1;overflow:auto;padding:5px;container-type:inline-size}
.supply .supply-cards>.pdm-stat-card{min-height:118px;height:auto}
.supply .supply-cards>.pdm-stat-card>span{font-size:15px}
.supply .supply-cards>.pdm-stat-card>strong{line-height:32px}
.supply .supply-cards>.pdm-stat-card>em{margin:0}
.supply-summary>span,.supply-table small{color:var(--pdm-text-soft)}
.supply-controls,.supply-summary{display:flex;align-items:center;flex-wrap:wrap;gap:6px}
.supply-controls select{max-width:170px}
.supply-controls :deep(.el-date-editor--daterange){max-width:300px}
.supply-summary>.supply-link + .pdm-secondary-action,.supply-summary>span + .pdm-secondary-action{margin-left:auto}
.progress-note{max-width:124px;overflow:hidden;text-overflow:ellipsis}
.supply-cards{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:10px;padding:4px}
.supply .pdm-stat-card__icon{order:-1}
.supply-cards button{cursor:pointer;width:100%}
.supply-cards button:hover,.supply-cards button[aria-pressed=true],.supply-actions button[aria-pressed=true]{outline:2px solid var(--pdm-stat-accent,var(--pdm-green));outline-offset:1px}
.supply-table{flex:1;min-width:0;min-height:180px;overflow:auto}
.supply-table table{table-layout:auto;border-collapse:separate;border-spacing:0;width:100%;white-space:nowrap}
.supply-table :is(td,th){text-align:center;vertical-align:middle;padding:6px 10px;border-bottom:1px solid var(--pdm-border-soft);font-size:var(--pdm-font-size-body);background:var(--pdm-surface)}
.supply-table tr:hover td{background:var(--pdm-table-header)}
.supply-table th{position:sticky;top:0;z-index:1;background:var(--pdm-table-header);font-size:var(--pdm-font-size-heading)}
.supply-table :is(td,th):last-child{position:sticky;right:0}
.supply-table th:last-child{z-index:2}
.supply-table td:last-child{background:var(--pdm-surface)}
.supply-table small{display:block;font-size:var(--pdm-font-size-caption)}
.supply-link{border:0;background:transparent;font:inherit;color:var(--pdm-green);padding:0 5px;height:24px;cursor:pointer}
.supply-link:hover,.supply-link[aria-pressed=true]{text-decoration:underline}
.supply-link:disabled{color:var(--pdm-muted);cursor:default}
.supply .supply-error{color:var(--pdm-danger)}
@container (max-width:980px){.supply-cards{grid-template-columns:repeat(3,minmax(0,1fr))}}
@container (max-width:525px){.supply-cards{grid-template-columns:repeat(2,minmax(0,1fr))}}
</style>
