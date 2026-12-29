<script setup lang="ts">
import { computed, inject, reactive, ref, shallowRef, watch, type ComputedRef } from 'vue'
import { ElMessageBox } from 'element-plus'
import { CircleCheck, CircleHelp, CircleX, FolderTree, Link, Puzzle } from '@lucide/vue'
import { downloadGeneratedFile, type HistoryBomJob, type HistoryBomRow, type HistoryBomSelection } from '../api'
import {
  defaultFilters, filterHistory, historyMessage, historyWorkbook, isException, isSelectable,
  kindLabels, kinds, projectNumbers, resultLabels, type HistoryEntry, type HistoryStatus,
} from '../historyBomWorkspace'
import { useHistoryBomJobs } from '../useHistoryBomJobs'
import { userErrorMessage } from '../userErrorMessage'
import HistoricalBomReview from './HistoricalBomReview.vue'
import SearchField from './SearchField.vue'

const props = defineProps<{ token: string; projectId?: string }>()
const emit = defineEmits<{ updated: [] }>()
const company = inject<ComputedRef<string | undefined>>('historicalBomCompany', computed(() => ''))
const context = inject('historicalBomExportContext', computed(() => ({ company: '当前公司', exportedBy: '姓名待补充' })))
const {
  open, targets, job, taskIds, results, maxBatch, batchSize, busy, error, locked, running, load, start, refresh,
} = useHistoryBomJobs(company, props, () => emit('updated'))

const filters = reactive(defaultFilters())
const pasteOpen = ref(false)
const pasted = ref('')
const review = shallowRef<HistoryEntry>()
const confirming = ref(false)
const exporting = ref(false)
const exportError = ref('')
const manualChoices = reactive(new Map<string, HistoryBomSelection['choices']>())
const selection = reactive(new Map<string, boolean>())
const page = ref(1)
const size = 50
const grid = ref<HTMLElement>()
const jobLabels: Record<HistoryBomJob['status'], string> = {
  queued: '排队中', running: '执行中', pausing: '本批完成后暂停', paused: '已暂停', completed: '已完成', failed: '执行失败',
}
const scopeLabel = computed(() => {
  if (!props.projectId) return context.value.company
  const target = targets.value.find(p => p.projectId === props.projectId)
  return (target?.projectCode || '当前项目') + (target?.hasChildren ? ' 及子项目' : '')
})
const entries = computed<HistoryEntry[]>(() => targets.value.map(target => {
  const result = results.value.get(target.projectId)
  return { ...target, result, state: result?.state === 'done' ? 'same' : result?.state || 'pending' }
}))
const divisions = computed(() => [...new Set(targets.value.map(t => t.division || '未分配'))].sort((a, b) => a.localeCompare(b, 'zh-CN')))
const counts = computed(() => {
  const values = { pending: 0, ready: 0, partial: 0, missing: 0, same: 0, conflict: 0, failed: 0 }
  for (const entry of entries.value) values[entry.state]++
  return values
})
const cards = [
  { state: '', label: '历史项目总数', icon: FolderTree },
  { state: 'ready', label: resultLabels.ready, icon: Link },
  { state: 'same', label: resultLabels.same, icon: CircleCheck },
  { state: 'partial', label: resultLabels.partial, icon: Puzzle },
  { state: 'missing', label: resultLabels.missing, icon: CircleHelp },
  { state: 'conflict', label: resultLabels.conflict, icon: CircleX },
] as const
const visible = computed(() => filterHistory(entries.value, filters, taskIds.value))
const paged = computed(() => visible.value.slice((page.value - 1) * size, page.value * size))
const exceptions = computed(() => visible.value.filter(isException))
const canAct = computed(() => !locked.value && !confirming.value && !review.value && !exporting.value)
const hasScope = computed(() => !!job.value && taskIds.value.size > 0 && taskIds.value.size < targets.value.length)
const progress = computed(() => job.value?.total ? Math.round(job.value.processed / job.value.total * 100) : 0)
const taskTime = computed(() => job.value?.updatedAt ? new Date(job.value.updatedAt).toLocaleString('zh-CN', { hour12: false }) : '')
const matches = computed(() => {
  const codes = projectNumbers(filters.query)
  if (!filters.exactNumbers && codes.size < 2) return ''
  for (const t of targets.value) codes.delete(t.projectCode.toUpperCase())
  return codes.size ? '当前范围未找到 ' + codes.size + ' 个项目号，' + [...codes].slice(0, 6).join('、') + (codes.size > 6 ? '…' : '') : ''
})

// 只有完整、唯一匹配默认选中。筛选范围内跨页全选永远不包含部分匹配或手选候选。
function automatic(entry: HistoryEntry) {
  return entry.state === 'ready' && !manualChoices.has(entry.projectId) && isSelectable(entry)
}
function checked(entry: HistoryEntry) {
  return isSelectable(entry) && (selection.get(entry.projectId) ?? automatic(entry))
}
const eligible = computed(() => visible.value.filter(automatic))
const autoCount = computed(() => eligible.value.filter(checked).length)
const chosen = computed(() => visible.value.filter(checked))
const codeCount = computed(() => chosen.value.reduce((n, entry) => n + entry.result!.count, 0))
const reviewedCount = computed(() => chosen.value.filter(entry => !automatic(entry)).length)

function selectAll(event: Event) {
  const value = (event.target as HTMLInputElement).checked
  for (const entry of eligible.value) selection.set(entry.projectId, value)
}
function toggle(entry: HistoryEntry) {
  if (canAct.value && isSelectable(entry)) selection.set(entry.projectId, !checked(entry))
}
function clearFilters() {
  Object.assign(filters, defaultFilters())
  pasteOpen.value = false
  pasted.value = ''
}
function applyPaste(value: string) {
  const numbers = projectNumbers(value)
  if (!numbers.size) return
  filters.exactNumbers = true
  filters.query = [...numbers].join('、')
  pasteOpen.value = false
}
function pasteQuery(event: ClipboardEvent) {
  const value = event.clipboardData?.getData('text') || ''
  if (!/[\n\r\t]/.test(value) && ![...projectNumbers(value)].every(code => /^[A-Z]+\d[\dA-Z_.-]*$/.test(code))) return
  event.preventDefault()
  applyPaste(value)
}
function chooseCard(state: '' | HistoryStatus) {
  clearFilters()
  filters.state = state
}
function updateReview(row: HistoryBomRow, choices: HistoryBomSelection['choices']) {
  const entry = review.value
  if (!entry || entry.projectId !== row.projectId) return
  results.value = new Map(results.value).set(row.projectId, row)
  if (choices && Object.keys(choices).length) manualChoices.set(row.projectId, choices)
  else manualChoices.delete(row.projectId)
  selection.set(row.projectId, false)
  if (row.state !== 'conflict' && filters.state === 'conflict') filters.state = ''
}
watch(filters, () => { page.value = 1 })
watch(visible, rows => { page.value = Math.min(page.value, Math.max(1, Math.ceil(rows.length / size))) })
watch(page, () => { if (grid.value) grid.value.scrollTop = 0 })
watch(() => job.value?.id, id => {
  if (!id) {
    // 刷新会重新读取服务端的任务快照，不能沿用旧快照上人工确认的勾选和候选料号。
    selection.clear()
    manualChoices.clear()
    filters.jobOnly = false
    return
  }
  // 重开后定位到最近任务，用户清空筛选即可回到全部授权项目。
  if (hasScope.value && !filters.query && !filters.level && !filters.dates && !filters.division) filters.jobOnly = true
})
watch(open, opened => {
  if (opened) return
  review.value = undefined
  selection.clear()
  manualChoices.clear()
  exportError.value = ''
  clearFilters()
}, { flush: 'sync' })

function preview() {
  if (!canAct.value || !visible.value.length) return
  const projects = visible.value.map(({ projectId }) => ({ projectId }))
  if (filters.state || filters.jobOnly) {
    filters.state = ''
    filters.jobOnly = projects.length < targets.value.length
  }
  for (const { projectId } of projects) {
    selection.delete(projectId)
    manualChoices.delete(projectId)
  }
  void start('preview', projects)
}
async function confirm(retry = false) {
  if (!canAct.value || !job.value) return
  const current = job.value
  const items: HistoryBomSelection[] = retry ? [] : chosen.value.map(entry => ({
    projectId: entry.projectId, stamp: entry.result!.stamp, choices: manualChoices.get(entry.projectId),
  }))
  const retryCount = current.failed + current.total - current.processed
  if (retry ? current.status !== 'failed' || !retryCount : !items.length) return
  const write = !retry || current.action === 'confirm'
  const summary = retry ? '仅重试 ' + retryCount + ' 个失败或尚未处理的项目。' :
    '将为当前筛选范围内选中的 ' + items.length + ' 个项目同步 ' + codeCount.value + ' 个既有料号。' +
      (reviewedCount.value ? '其中 ' + reviewedCount.value + ' 个由人工勾选，缺少的类型保持空白。' : '')
  confirming.value = true
  try {
    await ElMessageBox.confirm(summary + (write ?
      '提交时再次核对，补齐本地缺少的料品主档和绑定。已完成批次保留，不修改 U9C，不导入 BOM 明细，不替换现有绑定。' :
      '只重新读取 U9C，不写入项目。'), retry ? '重试失败项目' : '确认同步历史 BOM 料号',
    { type: 'warning', confirmButtonText: retry ? '确认重试' : '确认同步', cancelButtonText: '取消' })
  } catch { return }
  finally { confirming.value = false }
  if (!canAct.value || !open.value || current !== job.value) return
  if (retry) await refresh('retry')
  else {
    filters.state = ''
    await start('confirm', items)
  }
}
async function exportResults(onlyExceptions: boolean) {
  const rows = onlyExceptions ? exceptions.value : visible.value
  if (!rows.length || exporting.value || error.value) return
  exporting.value = true
  exportError.value = ''
  try {
    const project = props.projectId ? targets.value.find(p => p.projectId === props.projectId)?.projectCode : undefined
    const { blob, filename } = historyWorkbook(rows, context.value.company, context.value.exportedBy, project, onlyExceptions, job.value?.updatedAt)
    await downloadGeneratedFile(blob, filename)
  } catch (cause) {
    if (!(cause instanceof Error && cause.name === 'AbortError')) exportError.value = '未能导出 Excel，请检查保存位置后重试。'
  } finally { exporting.value = false }
}
</script>

<template>
  <el-button v-if="company" :disabled="!token || busy" @click="load">{{ projectId ? '同步历史料号' : '历史 BOM 批量同步' }}</el-button>
  <el-drawer v-if="company" v-model="open" title="历史 BOM 料号同步" size="min(1380px, 96vw)" append-to-body destroy-on-close
    :close-on-click-modal="false">
    <div class="history-bom">
      <p><b>{{ scopeLabel }}</b> · 只关联 U9C 既有料号。父项目仅关联主 BOM，独立项目与子项目按实际类型核对。不会修改 U9C 或导入 BOM 明细。</p>
      <div class="history-bom__cards">
        <button v-for="card in cards" :key="card.state" type="button" class="pdm-stat-card"
          :class="{ 'is-danger': card.state === 'conflict' && counts.conflict, 'is-warning': ['partial', 'missing'].includes(card.state) }"
          :aria-pressed="filters.state === card.state" @click="chooseCard(card.state)">
          <span class="pdm-stat-card__label"><i class="pdm-stat-card__icon"><component :is="card.icon" :size="15" color="white" /></i>{{ card.label }}</span>
          <strong>{{ card.state ? counts[card.state] : targets.length }}</strong>
        </button>
      </div>
      <div class="history-bom__actions">
        <SearchField :show-action="false"><el-input v-model="filters.query" clearable aria-label="筛选历史项目"
          placeholder="项目号 / 名称 / 料号" @input="filters.exactNumbers = false" @paste="pasteQuery" /></SearchField>
        <el-button :aria-expanded="pasteOpen" @click="pasteOpen = !pasteOpen">粘贴项目号</el-button>
        <el-select v-model="filters.division" aria-label="事业部" placeholder="全部事业部" clearable>
          <el-option v-for="division in divisions" :key="division" :value="division" :label="division" />
        </el-select>
        <el-select v-model="filters.level" aria-label="项目层级" placeholder="全部层级" clearable>
          <el-option value="root" label="主项目" /><el-option value="child" label="子项目" />
        </el-select>
        <el-select v-model="filters.dateField" aria-label="日期口径" title="建项日期为 UPLM 中的创建日期，历史项目通常为导入日">
          <el-option value="date" label="建项日期" /><el-option value="orderDate" label="订单日期" />
        </el-select>
        <el-date-picker v-model="filters.dates" type="daterange" format="YYYY-MM-DD" value-format="YYYY-MM-DD"
          start-placeholder="开始日期" end-placeholder="结束日期" range-separator="至" />
        <el-select v-model="filters.state" aria-label="核对结果" placeholder="全部状态" clearable>
          <el-option v-for="(label, key) in resultLabels" :key="key" :value="key" :label="label + ' ' + counts[key]" />
        </el-select>
        <el-button @click="clearFilters">清空筛选</el-button>
      </div>
      <div v-if="pasteOpen" class="history-bom__actions">
        <el-input v-model="pasted" type="textarea" :rows="2" placeholder="从 Excel 粘贴项目号，换行、空格、逗号或分号分隔" aria-label="批量项目号" />
        <el-button type="primary" :disabled="!pasted.trim()" @click="applyPaste(pasted)">应用筛选</el-button>
      </div>
      <p v-if="matches" role="status" class="is-warning">{{ matches }}</p>
      <div class="history-bom__actions">
        <el-checkbox v-if="hasScope" v-model="filters.jobOnly">仅本次任务</el-checkbox>
        <span>筛选 {{ visible.length }} 个项目</span>
        <label>每批项目数 <el-input-number v-model="batchSize" :min="1" :max="maxBatch" :precision="0"
          controls-position="right" aria-label="每批项目数" :disabled="!canAct" /></label>
        <el-button type="primary" data-pdm-primary :disabled="!canAct || !visible.length || !batchSize" @click="preview">核对筛选范围</el-button>
        <el-button :disabled="busy || confirming" title="重新载入项目和最近任务，未提交的手选候选将清空" @click="load">刷新任务</el-button>
        <span class="history-bom__grow">{{ filters.dateField === 'date' ? '建项日期一般为历史导入日' : '订单日期沿用原历史订单' }}</span>
        <el-button :disabled="!visible.length || exporting || !!error" @click="exportResults(false)">导出 Excel</el-button>
        <el-button :disabled="!exceptions.length || exporting || !!error" @click="exportResults(true)">导出异常（{{ exceptions.length }}）</el-button>
      </div>
      <section v-if="job" class="history-bom__progress" aria-live="polite">
        <div class="history-bom__actions">
          <b>{{ job.action === 'preview' ? '只读核对' : '确认同步' }} · {{ jobLabels[job.status] }}</b>
          <el-progress :percentage="progress" :status="job.failed ? 'exception' : undefined" :stroke-width="7" />
          <span>{{ job.processed }} / {{ job.total }} 个项目</span><span>成功 {{ job.succeeded }}</span>
          <b :class="{ 'is-danger': job.failed }">失败 {{ job.failed }}</b><span>剩余 {{ job.total - job.processed }}</span>
          <span class="history-bom__grow">{{ taskTime }}</span>
          <el-button v-if="running" :disabled="busy || !!error || job.status === 'pausing'" @click="refresh('pause')">暂停</el-button>
          <el-button v-else-if="job.status === 'paused'" :disabled="busy || !!error" @click="refresh('resume')">继续</el-button>
          <el-button v-else-if="job.status === 'failed'" :disabled="!canAct" @click="confirm(true)">重试失败项</el-button>
        </div>
        <p v-if="job.message || running" :class="{ 'is-danger': job.status === 'failed' }">
          {{ job.message ? userErrorMessage(job.message) : '' }} {{ running ? '关闭抽屉后任务仍在后台执行，可重新打开查看进度。' : '' }}
        </p>
      </section>
      <el-alert v-if="error || exportError" :title="error || exportError" type="error" :closable="false" />
      <div ref="grid" class="history-bom__grid">
        <table aria-label="历史 BOM 料号核对结果" data-pdm-column-layout="custom" data-pdm-min-width="1070"
          data-pdm-column-minimums="36,102,122,82,104,104,104,104,92,145,60">
          <colgroup>
            <col style="width:38px"><col style="width:112px"><col><col style="width:90px">
            <col v-for="kind in kinds" :key="kind" style="width:106px">
            <col style="width:100px"><col style="width:18%"><col style="width:64px">
          </colgroup>
          <thead><tr>
            <th><input type="checkbox" aria-label="跨页全选筛选结果中的完整唯一匹配项" :disabled="!canAct || !eligible.length"
              :checked="!!eligible.length && autoCount === eligible.length" :indeterminate="!!autoCount && autoCount < eligible.length" @change="selectAll"></th>
            <th>项目号</th><th>项目名称</th><th>事业部</th><th v-for="kind in kinds" :key="kind">{{ kindLabels[kind] }}</th>
            <th>同步状态</th><th>说明</th><th>操作</th>
          </tr></thead>
          <tbody>
            <tr v-for="entry in paged" :key="entry.projectId" :class="{ 'is-error': ['failed', 'conflict'].includes(entry.state) }">
              <td><input type="checkbox" :aria-label="'选择 ' + entry.projectCode" :checked="checked(entry)"
                :disabled="!canAct || !isSelectable(entry)" @change="toggle(entry)"></td>
              <td><b>{{ entry.projectCode }}</b><small>{{ entry.parentProjectId ? '子项目' : '主项目' }}</small></td>
              <td>{{ entry.name }}<small>{{ entry[filters.dateField] || '—' }}</small></td>
              <td>{{ entry.division || '未分配' }}</td>
              <td v-for="kind in kinds" :key="kind">
                {{ entry.result?.codes[kind] || entry.result?.candidates?.[kind]?.join('、') || '—' }}
                <small v-if="entry.result?.current[kind] && entry.result.current[kind] !== entry.result.codes[kind]">已有 {{ entry.result.current[kind] }}</small>
              </td>
              <td>
                <el-tag :type="['conflict', 'failed'].includes(entry.state) ? 'danger' : ['missing','partial'].includes(entry.state) ? 'warning' : entry.state === 'pending' ? 'info' : 'success'">
                  {{ resultLabels[entry.state] }}
                </el-tag>
                <small v-if="manualChoices.has(entry.projectId)">人工选择</small>
              </td>
              <td>{{ historyMessage(entry.result) }}</td>
              <td>
                <el-button v-if="entry.result && !['pending', 'failed'].includes(entry.state)" link type="primary" :disabled="!canAct"
                  :aria-label="'复核 ' + entry.projectCode" @click="review = entry">复核</el-button>
                <template v-else>—</template>
              </td>
            </tr>
            <tr v-if="!paged.length"><td colspan="11">{{ busy ? '正在读取项目和任务…' : '没有符合条件的历史项目，请检查筛选条件或项目授权。' }}</td></tr>
          </tbody>
        </table>
      </div>
      <p>默认勾选完整且唯一的匹配项，部分匹配和人工选择须逐项勾选。同步仅提交当前筛选范围内的已选项目。缺少旧料号请点「复核」。</p>
      <div class="history-bom__actions">
        <el-pagination v-model:current-page="page" :page-size="size" :total="visible.length" :pager-count="5" layout="total, prev, pager, next" />
        <b class="history-bom__grow">已选 {{ chosen.length }} 个项目 · {{ codeCount }} 个料号</b>
        <el-button type="danger" @click="open = false">关闭</el-button>
        <el-button type="primary" data-pdm-primary :disabled="!canAct || !chosen.length || !batchSize" @click="confirm()">同步所选</el-button>
      </div>
      <HistoricalBomReview v-if="review" :company-id="company" :token="token" :entry="review" :initial-choices="manualChoices.get(review.projectId)"
        @reviewed="updateReview" @closed="review = undefined" @updated="emit('updated')" />
    </div>
  </el-drawer>
</template>

<style scoped>
.history-bom { height:100%; display:flex; flex-direction:column; gap:10px; min-width:0; overflow:auto; font-size:var(--pdm-font-size-body); font-family:var(--pdm-font-ui) }
.history-bom > * { flex-shrink:0 }
.history-bom p { margin:0; color:var(--pdm-text-soft) }
.history-bom__cards { display:grid; grid-template-columns:repeat(6,minmax(138px,1fr)); gap:12px; padding:4px 8px 16px; overflow-x:auto }
:root body .history-bom__cards > .pdm-stat-card { min-height:96px; cursor:pointer; --pdm-stat-value-size:24px }
:root body .history-bom__cards > .pdm-stat-card > span { font-size:var(--pdm-font-size-heading); white-space:nowrap }
:root body .history-bom__cards > .pdm-stat-card > strong { margin:0; line-height:30px }
.history-bom__cards .pdm-stat-card__icon :deep(svg[data-pdm-leading-icon]) { display:block !important }
.history-bom__cards button:hover, .history-bom__cards button:focus-visible, .history-bom__cards button[aria-pressed=true] { outline:2px solid var(--pdm-theme-accent); outline-offset:-2px }
.history-bom__actions { display:flex; align-items:center; gap:8px; flex-wrap:wrap }
.history-bom__actions .el-button { margin-left:0 }
.history-bom__actions .el-select { width:125px }
.history-bom__actions .el-input-number { width:86px }
.history-bom__actions :deep(.el-date-editor) { width:245px; flex:0 1 245px }
.history-bom__actions .pdm-search-field { --pdm-search-width:210px }
.history-bom__actions .el-textarea { flex:1; min-width:160px }
.history-bom__grow { flex:1; min-width:115px; color:var(--pdm-text-soft) }
.history-bom__progress { display:grid; gap:6px; padding:8px 12px; background:var(--pdm-table-header); border-radius:8px }
.history-bom__progress .el-progress { width:210px }
.history-bom .is-warning { color:var(--pdm-orange) }
.history-bom .is-danger, .history-bom__grid .is-error td { color:var(--pdm-danger) }
.history-bom__grid { flex:1 0 180px; min-height:180px; overflow:auto; border:1px solid var(--pdm-container-border, var(--pdm-border)) }
.history-bom table { width:100%; min-width:1070px; table-layout:fixed; border-collapse:separate; border-spacing:0 }
.history-bom th,.history-bom td { padding:4px 5px; text-align:center; border-bottom:1px solid var(--pdm-border); vertical-align:middle; overflow-wrap:anywhere }
.history-bom th { position:sticky; top:0; z-index:1; background:var(--pdm-table-header); font-size:var(--pdm-font-size-heading) }
.history-bom td:nth-child(n+5):nth-child(-n+8) { font-variant-numeric:tabular-nums }
.history-bom small { display:block; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption) }
</style>
