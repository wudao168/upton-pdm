<script setup lang="ts">
import { computed, inject, onBeforeUnmount, ref, shallowRef, watch, type ComputedRef } from 'vue'
import { ElMessageBox } from 'element-plus'
import SearchField from './SearchField.vue'
import { historyBomTargets, historyBomBatch, type HistoryBomRow } from '../api'

const props = defineProps<{ token: string; projectId?: string }>()
const emit = defineEmits<{ updated: [] }>()
const company = inject<ComputedRef<string | undefined>>('historicalBomCompany', computed(() => ''))
const open = ref(false)
const busy = ref(false)
const saving = ref(false)
const status = ref('')
const error = ref('')
const filter = ref('')
const query = ref('')
const records = shallowRef<HistoryBomRow[]>([])
const selected = ref(new Set<string>())
const labels = { ready: '可关联', same: '已一致', conflict: '需复核', missing: '未匹配', done: '已关联' }
const kinds = { Master: '主 BOM', Standard: '标准件', NonStandard: '非标件', Electrical: '电气件' }
const page = ref(1)
const size = 50
let batchSize = 0
let active: AbortController | undefined
const visible = computed(() => records.value.filter(row => (!filter.value || filter.value === row.state) &&
  [row.projectCode, row.name, ...Object.values(row.codes), ...Object.values(row.current)]
    .some(v => v.toLowerCase().includes(query.value.trim().toLowerCase()))))
const paged = computed(() => visible.value.slice((page.value - 1) * size, page.value * size))
const ready = computed(() => visible.value.filter(r => r.state === 'ready'))
const chosen = computed(() => ready.value.filter(r => selected.value.has(r.projectId)))
const total = computed(() => chosen.value.reduce((n, r) => n + r.count, 0))
function clear() {
  active?.abort()
  active = undefined
  busy.value = saving.value = false
  records.value = []
  error.value = status.value = filter.value = query.value = ''
  selected.value.clear()
  page.value = 1
}
watch([company, () => props.projectId, () => props.token], () => { open.value = false; clear() })
watch([filter, query], () => { page.value = 1; selected.value.clear() }, { flush: 'sync' })
onBeforeUnmount(clear)

function selectAll() {
  selected.value = new Set(chosen.value.length === ready.value.length ? [] : ready.value.map(r => r.projectId))
}
async function preview() {
  if (!company.value || busy.value) return
  clear()
  open.value = busy.value = true
  const run = active = new AbortController()
  try {
    status.value = '正在读取授权范围内的历史项目…'
    const scope = await historyBomTargets(company.value, props.projectId, props.token, run.signal)
    if (run.signal.aborted) return
    batchSize = scope.batchSize
    if (batchSize < 1) throw new Error('未取得每批项目数，请重新核对。')
    for (let i = 0; i < scope.projects.length; i += batchSize) {
      status.value = '正在核对 U9C，已查 ' + i + ' / ' + scope.projects.length + ' 个项目'
      const rows = await historyBomBatch(company.value, 'preview', scope.projects.slice(i, i + batchSize), props.token, run.signal)
      if (run.signal.aborted) return
      records.value = records.value.concat(rows)
    }
    status.value = records.value.length ? '已核对 ' + records.value.length + ' 个项目' : '没有符合条件的历史导入项目，请核对公司和项目权限。'
  } catch (reason) {
    if (run.signal.aborted) return
    status.value = '核对中断，尚未写入'
    error.value = reason instanceof Error ? reason.message : '未能完成核对，请重试。'
  } finally { if (active === run) busy.value = false }
}
async function confirm() {
  if (!company.value || busy.value || error.value || !chosen.value.length) return
  const run = active
  const items = chosen.value
  const count = total.value
  busy.value = saving.value = true
  let committed = 0
  try {
    try {
      await ElMessageBox.confirm('将为 ' + items.length + ' 个项目关联 ' + count +
        ' 个 U9C 既有料号。缺少的料品主档会同步至本地。每批最多 ' + batchSize +
        ' 个项目，已完成批次保留。不会写入 U9C 或导入 BOM 明细。', '确认关联历史料号', { confirmButtonText: '确认关联', cancelButtonText: '取消' })
    } catch { return }
    if (!run || run.signal.aborted) return
    for (let i = 0; i < items.length; i += batchSize) {
      status.value = '正在复核并关联，已完成 ' + i + ' / ' + items.length + ' 个项目'
      const rows = await historyBomBatch(company.value, 'confirm', items.slice(i, i + batchSize), props.token)
      if (run.signal.aborted) return
      const updated = new Map(rows.map(r => [r.projectId, r]))
      records.value = records.value.map(row => updated.get(row.projectId) ?? row)
      for (const r of rows) { selected.value.delete(r.projectId); committed += r.count }
      page.value = Math.min(page.value, Math.max(1, Math.ceil(visible.value.length / size)))
    }
    status.value = '本次新增关联 ' + committed + ' 个料号，未修改 U9C'
  } catch (reason) {
    if (run?.signal.aborted) return
    status.value = '已确认新增 ' + committed + ' 个料号，请重新核对剩余项目'
    error.value = reason instanceof Error ? reason.message : '未取得本批结果，请核对后重试。'
  } finally {
    if (run === active) {
      busy.value = saving.value = false
      if (committed || error.value) emit('updated')
    }
  }
}
</script>

<template>
  <el-button v-if="company" :disabled="!token || busy" @click="preview">历史料号</el-button>
  <el-drawer v-if="company" v-model="open" title="同步历史项目 BOM 料号" size="min(1180px, 96vw)" append-to-body destroy-on-close
    :close-on-click-modal="false" :show-close="!saving" :close-on-press-escape="!saving" @closed="clear">
    <div class="history-bom">
      <p>{{ projectId ? '当前历史项目及其子项目' : '当前公司可维护的历史项目' }} · 只关联 U9C 既有料号，不修改 U9C、BOM 明细和发布记录。父项目只关联主料号。</p>
      <div class="history-bom__actions">
        <SearchField><el-input v-model="query" clearable placeholder="项目号 / 名称 / 料号" aria-label="筛选历史项目" :disabled="saving" /></SearchField>
        <el-select v-model="filter" aria-label="核对结果" :disabled="saving">
          <el-option value="" :label="'全部 ' + records.length" />
          <el-option v-for="(label, key) in labels" :key="key" :value="key" :label="label + ' ' + records.filter(r => r.state === key).length" />
        </el-select>
        <el-button :disabled="busy" @click="preview">重新核对</el-button>
        <span aria-live="polite">{{ status }}</span>
      </div>
      <el-alert v-if="error" :title="error" type="error" :closable="false" />
      <div class="history-bom__grid">
        <table>
          <thead><tr>
            <th><input type="checkbox" aria-label="全选筛选结果中可关联的项目" :disabled="busy || !!error || !ready.length"
              :checked="!!ready.length && chosen.length === ready.length" :indeterminate="!!chosen.length && chosen.length < ready.length" @change="selectAll"></th>
            <th>项目号 / 名称</th><th v-for="label in kinds" :key="label">{{ label }}</th><th>结果</th><th>说明</th>
          </tr></thead>
          <tbody>
            <tr v-for="row in paged" :key="row.projectId">
              <td><input v-model="selected" type="checkbox" :value="row.projectId" :aria-label="'选择 ' + row.projectCode" :disabled="busy || !!error || row.state !== 'ready'"></td>
              <td><b>{{ row.projectCode }}</b><small>{{ row.name }}</small></td>
              <td v-for="(_, kind) in kinds" :key="kind">{{ row.codes[kind] || '—' }}
                <small v-if="row.current[kind] && row.current[kind] !== row.codes[kind]">现有 {{ row.current[kind] }}</small>
              </td>
              <td><el-tag :type="row.state === 'conflict' ? 'warning' : ['ready','done'].includes(row.state) ? 'success' : 'info'">{{ labels[row.state] }}</el-tag></td>
              <td>{{ row.message }}</td>
            </tr>
            <tr v-if="!paged.length"><td colspan="8">{{ busy ? '核对中…' : '暂无符合条件的项目' }}</td></tr>
          </tbody>
        </table>
      </div>
      <div class="history-bom__actions">
        <el-pagination v-model:current-page="page" :page-size="size" :total="visible.length" layout="total, prev, pager, next" />
        <span>已选 {{ chosen.length }} 个项目 · {{ total }} 个料号</span>
        <el-button type="danger" :disabled="saving" @click="open = false">{{ busy && !saving ? '停止核对' : '关闭' }}</el-button>
        <el-button type="primary" :disabled="!!error || busy || !chosen.length" :loading="saving" @click="confirm">确认关联</el-button>
      </div>
    </div>
  </el-drawer>
</template>

<style scoped>
.history-bom { height:100%; display:flex; flex-direction:column; gap:12px; font-size:var(--pdm-font-size-body); min-width:0; overflow:auto }
.history-bom p { margin:0; color:var(--pdm-text-muted) }
.history-bom__actions { display:flex; align-items:center; gap:8px; flex-wrap:wrap }
.history-bom__actions .el-select { width:138px }
.history-bom__actions span { flex:1; min-width:145px }
.history-bom__grid { flex:1; min-height:160px; overflow:auto; border:1px solid var(--pdm-container-border, var(--pdm-border)) }
.history-bom table { width:100%; min-width:950px; border-collapse:separate; border-spacing:0 }
.history-bom th,.history-bom td { padding:7px 5px; text-align:center; border-bottom:1px solid var(--pdm-border); vertical-align:middle }
.history-bom th { position:sticky; top:0; z-index:1; background:var(--pdm-surface); font-size:var(--pdm-font-size-heading) }
.history-bom td:nth-child(2),.history-bom td:last-child { text-align:left; max-width:210px; overflow-wrap:anywhere }
.history-bom td:nth-child(n+3):nth-child(-n+6) { min-width:106px; max-width:135px; overflow-wrap:anywhere; font-variant-numeric:tabular-nums }
.history-bom small { display:block; color:var(--pdm-text-muted); font-size:var(--pdm-font-size-caption) }
</style>
