<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, shallowRef, watch } from 'vue'
import { CalendarClock, CircleAlert, ClipboardList, Clock3, PhoneCall, Truck } from '@lucide/vue'
import { ElDrawer, ElPagination } from 'element-plus'
import { PdmDatePicker as ElDatePicker } from '../datePickers'
import { ElMessage } from '../statusMessage'
import { useUserDisplayName } from '../userDisplay'
import { u9UnitName } from '../u9Units'
import { openIssues, readSupply, saveSupply, supplyCommands, supplyFilter, supplyPlan,
  type SupplyBoard, type SupplyRow, type SupplyNode } from '../productionSupply'
import { productionMovementLabels } from '../productionTracking'
import ProductionLotAction from './ProductionLotAction.vue'
import SearchField from './SearchField.vue'

const props = defineProps<{ token: string; username: string; initialProject?: string; active: boolean; canFollow: boolean; canAssign: boolean }>()

const displayName = useUserDisplayName()
const filter = reactive({ ...supplyFilter(), project: props.initialProject || '' })
watch(() => props.initialProject, value => { filter.project = value || '' })
const board = shallowRef<SupplyBoard>()
const loading = ref(false), saving = ref(false), error = ref(''), checked = ref<string[]>([])
const selected = shallowRef<SupplyRow[]>([])
const row = computed(() => selected.value[0])
const detail = ref('物料')
const detailTabs = ['物料', '工序节点', '分批交付', '交期留痕', '催办记录', '异常', '变更', '质检']
const logKinds: Record<string, string[]> = { 工序节点: ['Plan'], 交期留痕: ['Promise'], 催办记录: ['Contact'], 异常: ['Issue', 'Resolve'] }
const eventKinds: Record<string, string[]> = {
  分批交付: ['ExternalDelivered'], 质检: ['QualityReceived','Pass','Rework','ReworkCompleted','Scrap','StageScrap'],
  变更: ['Cancelled','Transferred','TaskCancelled','Pause','Resume'],
}
const entries = computed(() => row.value?.log.entries.filter(e => logKinds[detail.value]?.includes(e.kind)).reverse() || [])
const events = computed(() => row.value?.events?.filter(e => eventKinds[detail.value]?.includes(e.kind)).reverse() || [])
const bulk = computed(() => (board.value?.rows ?? []).filter(item => checked.value.includes(item.lotId)))
const open = ref(false), action = ref(''), text = ref(''), party = ref(''), date = ref(''), channel = ref('')
const nodes = ref<SupplyNode[]>([]), category = ref(''), issueId = ref(''), message = ref('')
const actions: Record<string,string> = { Contact: '登记催办', Plan: '加工节点', Promise: '调整交期', Issue: '登记异常', Resolve: '解决异常' }
const cards = [
  ['待交货', Truck, '', '有效外协批次'], ['待跟进', PhoneCall, '', '今日需催办'],
  ['已延期', Clock3, 'is-danger', '超过承诺日'], ['今日到期', CalendarClock, 'is-warning', '当日待交'],
  ['3天内到期', ClipboardList, '', '未来 1–3 天'], ['未结异常', CircleAlert, 'is-warning', '仍待处理']
] as const
// 表格和公共列宽偏好共用同一组最小值，窄屏保留日期与数量。
const minimums = computed(() => [
  ...(props.canFollow ? [50] : []), 88, 116, 122, 104, 100, 90, 96, 96, 96, 100, 60, 104, 64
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
    if (!request.signal.aborted) board.value = result
  } catch {
    if (!request.signal.aborted) { board.value = undefined; error.value = '加载失败，请检查网络及项目跟单权限后刷新。' }
  } finally { if (!request.signal.aborted) loading.value = false }
}
watch(() => [props.token, props.active, props.canFollow, props.canAssign], () => {
  stop(); board.value = undefined; open.value = false; selected.value = []
  if (props.active) void load()
}, { immediate: true })
watch(filter, () => {
  stop(); checked.value = []; loading.value = true
  delay = window.setTimeout(() => void load(), 220)
})
onBeforeUnmount(stop)
function reset() {
  if (JSON.stringify(filter) === JSON.stringify(supplyFilter())) void load()
  else Object.assign(filter, supplyFilter())
}
function plan() {
  if (row.value && board.value) nodes.value = supplyPlan(board.value.templates[category.value] ?? [], board.value.today, row.value.promise)
}
function start(kind: string, issue = '') {
  const r = row.value
  if (!r || !board.value) return
  action.value = kind; issueId.value = issue; text.value = ''; message.value = ''; party.value = ''
  channel.value = board.value.channels[0] || '电话'
  date.value = kind === 'Promise' ? r.promise || '' : ''
  category.value = r.log.category || (r.urgent ? '加急' : '机加工')
  nodes.value = r.log.nodes.map(n => ({ ...n }))
  if (!nodes.value.length) plan()
}
function inspect(items: SupplyRow[], kind = '') {
  if (loading.value || !items.length) return
  detail.value = '物料'; selected.value = items; start(kind); open.value = true
}
const locked = (node: SupplyNode) => !!row.value?.log.nodes.find(n => n.name === node.name)?.actual
const hasCompleted = computed(() => !!row.value?.log.nodes.some(n => n.actual))
let retry: { key: string; commands: ReturnType<typeof supplyCommands> } | undefined
async function submit() {
  const r = row.value
  if (!r || !allowWrite(r) || saving.value || !action.value) return
  if (action.value !== 'Plan' && !text.value.trim()) { message.value = '请填写办理内容。'; return }
  if (action.value === 'Promise' && (!date.value || date.value === r.promise)) { message.value = '请填写新的承诺交期。'; return }
  if (action.value === 'Issue' && !party.value.trim()) { message.value = '请填写责任方。'; return }
  if (action.value === 'Plan' && (!nodes.value.length || nodes.value.some(n => !n.planned || !n.name.trim()))) {
    message.value = '请补全节点名称和计划日期。'; return
  }
  const input = { kind: action.value, text: text.value.trim(), date: date.value || null, channel: channel.value,
    category: category.value, party: party.value.trim(), issueId: issueId.value || null,
    nodes: action.value === 'Plan' ? nodes.value.map(n => ({ ...n, actual: n.actual || null })) : undefined }
  const key = JSON.stringify([selected.value.map(s => [s.lotId, s.version]), input])
  if (retry?.key !== key) retry = { key, commands: supplyCommands(selected.value, input) }
  saving.value = true; message.value = ''
  try {
    await saveSupply(props.token, r.releaseId, retry.commands)
    retry = undefined; open.value = false
    ElMessage.success('跟单记录已保存')
    await load(board.value?.page)
  } catch (cause) {
    const detail = cause instanceof Error ? cause.message : ''
    message.value = /^[\u4e00-\u9fff]/.test(detail) ? detail : '保存未确认，请核对网络后重试，或刷新查看批次最新状态。'
  } finally { saving.value = false }
}
</script>

<template>
  <section class="supply" aria-label="非标件外协跟单" :aria-busy="loading">
    <div class="supply-controls pdm-toolbar">
      <SearchField><input v-model="filter.search" type="search" aria-label="搜索项目、图号、物料或发布包" title="搜索项目、图号、物料或发布包" placeholder="项目/图号/物料"></SearchField>
      <select v-model="filter.project" aria-label="筛选项目"><option value="">全部项目</option><option v-for="p in board?.projects" :key="p">{{ p }}</option></select>
      <select v-model="filter.supplier" aria-label="筛选供应商"><option value="">全部供应商</option><option v-for="s in board?.suppliers" :key="s">{{ s }}</option></select>
      <select v-model="filter.owner" aria-label="筛选分管人员">
        <option value="">全部分管人员</option><option value="@mine">我分管的</option><option value="@none">未分管</option>
        <option v-for="o in board?.owners" :key="o.username" :value="o.username">{{ o.displayName }}</option>
      </select>
      <select v-model="filter.category" aria-label="筛选加工类别"><option value="">全部类别</option><option v-for="(_, key) in board?.templates" :key="key">{{ key }}</option></select>
      <select v-model="filter.metric" aria-label="筛选跟单状态"><option v-for="(count, key) in board?.counts" :key="key" :value="key">{{ key }} ({{ count }})</option></select>
      <button class="pdm-secondary-action" @click="reset">重置</button>
      <button class="pdm-secondary-action" :disabled="loading" @click="load(board?.page)">刷新</button>
    </div>
    <div v-if="board" class="supply-cards pdm-stat-row--100">
      <button v-for="[key, icon, tone, hint] in cards" :key="key" class="pdm-stat-card"
        :class="board.counts[key] ? tone : ''" :aria-pressed="filter.metric === key" @click="filter.metric = filter.metric === key ? '全部' : key">
        <span class="pdm-stat-card__label">{{ key }}<i class="pdm-stat-card__icon" aria-hidden="true"><component :is="icon" :size="15" /></i></span>
        <strong>{{ board.counts[key] }}<small>批</small></strong><em class="pdm-stat-card__detail">{{ hint }}</em>
      </button>
    </div>
    <div class="supply-summary">
      <strong>非标件外协 · 交期跟踪</strong>
      <template v-if="board">
        <span>检验合格 {{ board.readyLines }}/{{ board.lines }} 批</span>
        <button v-for="key in ['7天内到期','加急','节点逾期','风险','待确认']" :key="key" class="supply-link pdm-text-action"
          :aria-pressed="filter.metric === key" @click="filter.metric = filter.metric === key ? '全部' : key">{{ key }} {{ board.counts[key] }}</button>
        <span v-if="loading">更新中…</span>
        <button v-if="canFollow" class="pdm-secondary-action" :disabled="!bulk.length || loading" title="选择同一发布包内的待交货批次" @click="inspect(bulk, 'Contact')">批量催办</button>
      </template>
    </div>
    <p v-if="error" class="supply-error" role="alert">{{ error }}</p>
    <div v-else class="supply-table">
      <table :data-pdm-min-width="tableWidth" :data-pdm-column-minimums="minimums.join(',')"
        :style="{ minWidth: tableWidth + 'px' }" aria-label="非标件外协跟单批次">
        <thead><tr>
          <th v-if="canFollow">选择</th><th>交期状态</th><th>供应商 / 分管人</th><th>项目号 / 发布包</th><th>图号 / 版本</th><th>物料名称</th>
          <th>加工节点</th><th>承诺交期</th><th>需求日期</th><th>下次跟进</th><th>交货 / 分配</th><th>合格</th><th>制造状态</th><th>操作</th>
        </tr></thead>
        <tbody><tr v-for="r in board?.rows" :key="r.lotId">
          <td v-if="canFollow"><input v-model="checked" type="checkbox" :aria-label="'选择批次 ' + r.drawing" :value="r.lotId" :disabled="!canBatch(r)" /></td>
          <td :class="{ 'supply-error': r.risk }">{{ r.alert }}<small v-if="r.issues" class="supply-error">{{ r.issues }} 项异常</small></td>
          <td>{{ r.supplier }}<small>{{ r.ownerName }}</small></td>
          <td :title="r.projectName">{{ r.project }}<small>{{ r.package }}</small></td>
          <td>{{ r.drawing || r.materialCode }}<small>{{ r.revision }}</small></td><td>{{ r.name }}<small v-if="r.urgent" class="supply-error">加急</small></td>
          <td :class="{ 'supply-error': r.nodeLate }">{{ r.node }}<small>{{ r.log.category }}</small></td>
          <td>{{ r.promise || '待确认' }}</td><td>{{ r.required || '—' }}</td><td>{{ r.next || '—' }}</td>
          <td>{{ r.delivered }} / {{ r.quantity }} {{ u9UnitName(r.unit) }}</td><td>{{ r.qualified }}</td><td>{{ r.stage }}</td>
          <td><button class="supply-link" :disabled="loading" @click="inspect([r])">{{ allowWrite(r) ? '跟单' : '详情' }}</button></td>
        </tr></tbody>
      </table>
      <p v-if="!board?.rows.length" class="pdm-empty-info">{{ loading ? '正在读取外协批次…' : '暂无符合条件的非标件外协批次' }}</p>
    </div>
    <el-pagination v-if="board" layout="total, prev, pager, next" :total="board.total" :current-page="board.page" :page-size="board.pageSize"
      :disabled="loading" @current-change="load" />
    <el-drawer v-model="open" append-to-body destroy-on-close :close-on-click-modal="false" :show-close="!saving" :close-on-press-escape="!saving"
      :title="selected.length > 1 ? '批量催办 · ' + selected.length + ' 批' : '外协跟单 · ' + row?.name" size="min(640px, 100vw)">
      <div v-if="row && board" class="supply-detail">
        <header><strong>{{ row.project }} · {{ row.projectName }}</strong>　{{ row.package }}</header>
        <div v-for="item in selected" :key="item.lotId" class="supply-line">
          {{ item.supplier }} · {{ item.drawing || item.materialCode }} {{ item.revision }} · {{ item.name }}　{{ item.quantity }} {{ u9UnitName(item.unit) }}
        </div>
        <template v-if="selected.length === 1">
          <nav class="supply-tabs pdm-tabs" aria-label="外协跟单详情">
            <button v-for="key in detailTabs" :key="key" :aria-current="detail === key ? 'page' : undefined"
              :disabled="saving" @click="detail = key; action = ''">{{ key }}{{ key === '异常' && row.issues ? ' (' + row.issues + ')' : '' }}</button>
          </nav>
          <template v-if="detail === '物料'">
          <div>物料编码　{{ row.materialCode || '—' }}　批次　{{ row.lotId }}</div>
          <dl><dt>分管人员</dt><dd>{{ row.ownerName }}</dd><dt>制造状态</dt><dd>{{ row.stage }}</dd>
            <dt>初次承诺</dt><dd>{{ row.log.original || '—' }}</dd><dt>最新承诺</dt><dd>{{ row.promise || '待确认' }}</dd>
            <dt>需求日期</dt><dd>{{ row.required || '—' }}</dd><dt>最近交货</dt><dd>{{ row.deliveredOn || '—' }}</dd>
            <dt>上次催办</dt><dd>{{ row.last || '—' }}</dd><dt>下次跟进</dt><dd>{{ row.next || '—' }}</dd></dl>
          </template>
          <div v-if="detail === '交期留痕'">初次承诺　{{ row.log.original || '—' }}　最新承诺　{{ row.promise || '待确认' }}</div>
          <div v-if="detail === '分批交付' || detail === '质检'">
            交货 {{ row.delivered }} / {{ row.quantity }} {{ u9UnitName(row.unit) }}　已合格 {{ row.qualified }}　{{ row.stage }}
          </div>
          <template v-if="detail === '变更'">
            <div>{{ row.changeReason || '正式变更在接图分配中按原发布包处理。' }}</div>
            <details v-for="archive in row.archives" :key="archive.at"><summary>改派前 · {{ archive.supplier }} · {{ archive.at.slice(0, 10) }}</summary>
              <p v-for="entry in archive.log.entries" :key="entry.requestId">{{ actions[entry.kind] }} · {{ entry.text }}</p>
            </details>
          </template>
          <template v-if="eventKinds[detail]">
            <p v-if="!events.length">暂无本批次{{ detail }}流水</p>
            <div v-for="(event, index) in events" :key="index" class="supply-line">
              {{ event.date }}　{{ productionMovementLabels[event.kind] || '流程变更' }}　{{ event.quantity }} {{ u9UnitName(row.unit) }}
            </div>
          </template>
          <ProductionLotAction v-if="username && detail === '分批交付' && canAssign && row.pending" :token="token" :username="username"
            :release-id="row.releaseId" :lot-id="row.lotId" :kinds="['ExternalDelivered']" @updated="load(board.page); open = false" />
          <div v-if="detail === '质检'">质量收货与检验由质量岗位在共用队列办理。</div>
          <template v-if="detail === '异常' || detail === '物料'">
          <div v-for="issue in openIssues(row.log)" :key="issue.requestId" class="supply-line">
            <strong class="supply-error">未解决 · {{ issue.party }}</strong>　{{ issue.text }}　{{ issue.next }}
            <button v-if="allowWrite(row)" class="supply-link" :disabled="saving" @click="start('Resolve', issue.requestId)">解决异常</button>
          </div>
          </template>
          <nav v-if="allowWrite(row) && !eventKinds[detail]" class="supply-actions">
            <button v-for="key in (row.pending ? ['Contact','Plan','Issue', ...(row.canPromise && canAssign ? ['Promise'] : [])] : ['Issue'])"
              :key="key" class="pdm-secondary-action" :aria-pressed="action === key" :disabled="saving" @click="start(key)">{{ actions[key] }}</button>
          </nav>
        </template>
        <form v-if="action && allowWrite(row)" class="supply-form" @submit.prevent="submit">
          <strong>{{ actions[action] }}</strong>
          <template v-if="action === 'Plan'">
            <label>加工类别<select v-model="category" :disabled="hasCompleted" @change="plan"><option v-for="(_, key) in board.templates" :key="key">{{ key }}</option></select></label>
            <div class="node-grid"><b>节点</b><b>计划日期</b><b>实际日期</b><b /></div>
            <div v-for="(node,index) in nodes" :key="index" class="node-grid">
              <input v-model="node.name" aria-label="节点名称" maxlength="24" :disabled="locked(node)" />
              <el-date-picker v-model="node.planned" type="date" value-format="YYYY-MM-DD" :disabled="locked(node)" placeholder="计划日期" />
              <el-date-picker v-model="node.actual" type="date" value-format="YYYY-MM-DD" :disabled="locked(node)" placeholder="尚未完成" />
              <button type="button" class="supply-link" :disabled="locked(node)" @click="nodes.splice(index,1)">移除</button>
            </div>
            <button type="button" class="pdm-secondary-action" :disabled="nodes.length >= 24" @click="nodes.push({ name: '', planned: nodes.at(-1)?.planned || board.today })">新增节点</button>
          </template>
          <template v-else>
            <label v-if="action === 'Contact'">催办方式<select v-model="channel"><option v-for="v in board.channels" :key="v">{{ v }}</option></select></label>
            <label v-if="action === 'Issue'">责任方<input v-model="party" maxlength="60" placeholder="供应商、设计、质量等" /></label>
            <label v-if="action !== 'Resolve'">{{ action === 'Promise' ? '新承诺日期' : action === 'Issue' ? '预计恢复' : '下次跟进' }}
              <el-date-picker v-model="date" type="date" value-format="YYYY-MM-DD" :placeholder="action === 'Contact' ? '按交期自动安排' : '选择日期'" />
            </label>
            <textarea v-model="text" aria-label="办理内容" rows="3" maxlength="500" :placeholder="({ Contact: '催办内容及供应商反馈', Issue: '异常说明及临时措施', Promise: '改期原因', Resolve: '解决措施' } as Record<string,string>)[action]" />
          </template>
          <p v-if="message" role="alert" class="supply-error">{{ message }}</p>
          <div class="supply-actions"><button type="submit" data-pdm-primary class="pdm-primary-action" :disabled="saving">保存</button>
            <button type="button" class="pdm-secondary-action" :disabled="saving" @click="selected.length > 1 ? open = false : start('')">取消</button></div>
        </form>
        <template v-if="selected.length === 1">
          <p v-if="detail === '工序节点' && !row.log.nodes.length">尚未安排加工节点</p>
          <template v-if="detail === '工序节点' && action !== 'Plan' && row.log.nodes.length">
            <strong>加工节点 · {{ row.log.category }}</strong>
            <div v-for="node in row.log.nodes" :key="node.name" class="supply-line">{{ node.name }}　计划 {{ node.planned }}　{{ node.actual ? '完成 ' + node.actual : '实际日期未登记' }}</div>
          </template>
          <p v-if="logKinds[detail] && !entries.length">暂无{{ detail }}记录</p>
          <article v-for="entry in entries" :key="entry.requestId" class="supply-line">
            <strong>{{ actions[entry.kind] }}</strong>　{{ displayName(entry.actor) }} · {{ new Date(entry.at).toLocaleString('zh-CN') }}
            <div>{{ entry.channel || entry.party }} {{ entry.before ? entry.before + ' → ' + entry.after : '' }} {{ entry.text }}</div>
            <div v-if="entry.next">{{ entry.kind === 'Issue' ? '预计恢复' : '下次跟进' }} {{ entry.next }}</div>
          </article>
        </template>
      </div>
    </el-drawer>
  </section>
</template>

<style scoped>
.supply-detail .supply-tabs.pdm-tabs{display:flex;flex:0 0 auto;flex-wrap:wrap;width:100%}
.supply-tabs button{font-size:var(--pdm-font-size-body);padding:6px 4px;color:var(--pdm-text-soft);background:none;border:0}
.supply-tabs button[aria-current=page]{color:var(--pdm-blue);box-shadow:inset 0 -2px currentColor;font-weight:600}
.supply,.supply-detail{font:var(--pdm-font-size-body)/1.5 var(--pdm-font-ui);color:var(--pdm-text);display:flex;flex-direction:column;min-width:0;min-height:0;gap:10px}
.supply{flex:1;overflow:auto;padding:5px;container-type:inline-size}
.supply-controls :is(.pdm-secondary-action,.pdm-primary-action),.supply-actions button,.supply-form .pdm-secondary-action,.supply-summary .pdm-secondary-action{width:80px;height:28px;min-height:28px;border-radius:999px!important}
.supply .supply-cards>.pdm-stat-card{min-height:118px;height:auto}
.supply .supply-cards>.pdm-stat-card>span{font-size:15px}
.supply .supply-cards>.pdm-stat-card>strong{line-height:32px}
.supply .supply-cards>.pdm-stat-card>em{margin:0}
.supply-controls,.supply-summary,.supply-actions,.supply-form label{display:flex;align-items:center;flex-wrap:wrap;gap:8px}
.supply-summary>span,.supply-table small,.supply-detail dt{color:var(--pdm-text-soft)}
.supply-summary>.pdm-secondary-action{margin-left:auto}
.supply select,.supply-form :is(input[aria-label=节点名称],input[placeholder="供应商、设计、质量等"],select){font:inherit;color:inherit;background:var(--pdm-surface);border:1px solid var(--pdm-container-border,var(--pdm-border));padding:0 9px;min-width:0;height:28px;box-sizing:border-box;border-radius:8px}
.supply select,.supply-form select{max-width:170px;border-radius:999px}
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
.supply .supply-error,.supply-detail .supply-error{color:var(--pdm-danger)}
.supply-detail{overflow-wrap:anywhere}
.supply-detail dl{display:grid;grid-template-columns:auto 1fr auto 1fr;gap:8px 16px;margin:0}
.supply-detail dd{margin:0}
.supply-line{padding:6px 0;border-bottom:1px solid var(--pdm-border-soft)}
.supply-form{display:grid;gap:10px;padding:12px;background:var(--pdm-table-header);border-radius:12px}
.supply-form textarea{box-sizing:border-box;width:100%;min-height:calc(4.5em + 18px);padding:8px;resize:vertical;line-height:1.5;font-family:inherit;font-size:inherit;color:inherit;background:var(--pdm-surface);border:1px solid var(--pdm-container-border,var(--pdm-border));border-radius:8px}
.node-grid{display:grid;grid-template-columns:minmax(76px,1fr) repeat(2,minmax(100px,1fr)) 40px;align-items:center;gap:6px}
.node-grid :deep(.el-date-editor){width:100%;min-width:0}
@container (max-width:980px){.supply-cards{grid-template-columns:repeat(3,minmax(0,1fr))}}
@container (max-width:525px){.supply-cards{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media(max-width:520px){.supply-detail dl{grid-template-columns:auto 1fr}.node-grid{grid-template-columns:1fr 1fr}.supply-form{padding:6px}.supply-cards{grid-template-columns:repeat(2,minmax(0,1fr))}}
</style>
