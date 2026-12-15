<script setup lang="ts">
import { computed, ref, onBeforeUnmount, watch, nextTick } from 'vue'
import { listReleasePreviewItems, readConversionProgress, retryReleasePreviewItems, PdmApiError } from '../api'
import { conversionRows, remainingWork, duration, type ConversionProgress } from '../conversionProgress'
import type { ReleasePreviewItemResult } from '../types'
import { releaseFailureMessage } from '../releaseFailureMessage'

const props = defineProps<{ token: string; projectId: string; packageId: string; canManage?: boolean; label?: string }>()
const emit = defineEmits<{ changed: [] }>()
const opened = ref(false)
const panel = ref<HTMLDialogElement>()
const info = ref<ConversionProgress>()
const items = ref<ReleasePreviewItemResult[]>([])
const filter = ref('')
const search = ref('')
const selected = ref('')
const error = ref('')
const notice = ref('')
const loading = ref(false)
const retrying = ref(false)
const now = ref(0)
let request: AbortController | undefined
let timer: ReturnType<typeof setTimeout> | undefined
let checked = ''
const rows = computed(() => info.value ? conversionRows(items.value, info.value) : [])
const stats = computed(() => ['Pdf', 'Step'].map(format => {
  const targets = rows.value.filter(row => row.item.format === format)
  return { format: format.toUpperCase(), count: targets.length, done: targets.filter(row => row.item.succeeded).length }
}))
const done = computed(() => stats.value.reduce((sum, s) => sum + s.done, 0))
const active = computed(() => rows.value.find(row => row.state === '转换中'))
const focused = computed(() => rows.value.find(row => row.item.documentId === selected.value))
const visible = computed(() => rows.value.filter(row => (!filter.value || filter.value === row.state) &&
  (row.item.drawingNumber + ' ' + row.item.fileName).toLowerCase().includes(search.value.trim().toLowerCase())))
const latest = computed(() => info.value?.entries[0])
const labels: Record<string, string> = { WaitingForServer: '等待主机', Failed: '处理异常', Pending: '排队中', Succeeded: '处理结束', None: '暂无任务' }
const phase = computed(() => {
  const state = info.value?.previewState ?? ''
  if (state !== 'Running') return labels[state] ?? '待核实'
  const run = latest.value
  return run?.finished ? '核对交付' : run?.stage || run?.events?.at(-1)?.stage || '处理中'
})
const estimate = computed(() => remainingWork(rows.value))
const allowRetry = computed(() => props.canManage && info.value?.canRetry && info.value.previewState !== 'Running')
const failures = computed(() => rows.value.filter(row => row.state === '失败' || row.state === '待核对'))
function stamp(value?: string | null) {
  return value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '—'
}
function close() {
  clearTimeout(timer)
  document.removeEventListener('visibilitychange', resume)
  request?.abort()
  opened.value = loading.value = retrying.value = false
  items.value = []
  info.value = undefined
  search.value = selected.value = filter.value = checked = error.value = notice.value = ''
}
watch(() => [props.projectId, props.packageId, props.token], close)
onBeforeUnmount(close)
async function open() {
  opened.value = true
  await nextTick()
  if (!opened.value) return
  panel.value?.showModal()
  document.addEventListener('visibilitychange', resume)
  await refresh(true)
}
function resume() {
  if (document.hidden) clearTimeout(timer)
  else void refresh()
}
async function refresh(force = false) {
  if (!opened.value || loading.value || retrying.value || document.hidden) return
  clearTimeout(timer)
  const { projectId, packageId, token } = props
  const controller = request = new AbortController()
  const { signal } = controller
  loading.value = true
  let delay = 0
  try {
    const result = await readConversionProgress(projectId, packageId, token, signal)
    if (signal.aborted) return
    if (result.id !== packageId || result.projectId !== projectId) { close(); return }
    const signature = JSON.stringify([result.previewState, result.previewState === 'WaitingForServer' ? null : result.previewUpdatedAt, result.entries[0]?.id, result.entries[0]?.finished])
    if (force || signature !== checked) {
      const files = await listReleasePreviewItems(projectId, packageId, token, signal)
      if (signal.aborted) return
      items.value = files.filter(item => item.releasePackageId === packageId)
      checked = signature
    }
    info.value = result
    now.value = Date.now()
    error.value = ''
    if (!rows.value.some(row => row.state === filter.value)) filter.value = ''
    if (result.previewState === 'Running') delay = 5000
    else if (['WaitingForServer', 'Pending'].includes(result.previewState) || result.nextAttempt) delay = 15000
  } catch (e) {
    if (signal.aborted) return
    const denied = e instanceof PdmApiError && [401, 403, 404].includes(e.status)
    if (denied) { items.value = []; info.value = undefined; checked = '' }
    error.value = denied ? '无法查看此发布包，请核对项目范围及发布页签权限。' : '进度更新中断，请核对网络。15 秒后自动重试。'
    if (!denied) delay = 15000
  } finally {
    if (!signal.aborted) {
      loading.value = false
      if (delay && !document.hidden) timer = setTimeout(() => refresh(), delay)
    }
  }
}
async function retry(ids: string[]) {
  if (!allowRetry.value || retrying.value || loading.value || !ids.length || error.value) return
  const previous = request
  clearTimeout(timer)
  retrying.value = true
  notice.value = ''
  try {
    const result = await retryReleasePreviewItems(props.packageId, ids, props.token)
    if (request === previous && opened.value)
      notice.value = '已返回 ' + result.items.length + ' 项结果，成功 ' + result.items.filter(item => item.succeeded).length + ' 项。'
  } catch {
    if (request === previous && opened.value) notice.value = '未取得完整重试回执，请先核对最新状态。'
  } finally {
    if (request === previous && opened.value) {
      retrying.value = false
      emit('changed')
      await refresh(true)
    }
  }
}
</script>

<template>
  <button type="button" :class="label ? 'pdm-text-action' : 'pdm-secondary-action'" :title="label ? '查看转图详情 · ' + label : undefined" @click="open">{{ label || '转图详情' }}</button>
  <Teleport v-if="opened" to="body">
    <dialog ref="panel" aria-label="转图详情" class="conversion-detail" @close="close">
      <header>
        <strong>转图详情</strong><b>{{ info?.number }}</b><span v-if="info">提交人　{{ info.submitterName || '姓名待补充' }}</span>
        <span class="spacer" />
        <button type="button" class="pdm-secondary-action" :disabled="loading || retrying" @click="refresh(true)">{{ loading ? '刷新中' : '刷新' }}</button>
        <button type="button" class="pdm-secondary-action" @click="panel?.close()">关闭</button>
      </header>
      <div class="body">
        <p v-if="error" role="alert">{{ error }}</p>
        <p v-if="notice || retrying" role="status">{{ retrying ? '正在补转，请等待回执…' : notice }}</p>
        <p v-if="!info && loading">正在核对派单和交付记录…</p>
        <template v-if="info">
          <section class="summary">
            <div class="line"><strong>{{ phase }}</strong><span>{{ latest?.server ? '最近派单 · ' + latest.server : '暂无派单记录' }}</span>
              <span v-if="info.waitingSince">已观察等待至少 {{ duration(now - Date.parse(info.waitingSince)) }}</span>
              <span v-if="latest && !latest.finished && info.previewState === 'Running'">本轮已用 {{ duration(now - Date.parse(latest.started)) }}</span>
              <small class="spacer">更新于 {{ stamp(new Date(now).toISOString()) }}</small>
            </div>
            <div class="line"><b>交付 {{ done }} / {{ rows.length }}</b>
              <progress :max="rows.length || 1" :value="done" aria-label="交付进度" />
              <span v-for="s in stats" :key="s.format">{{ s.format }}　{{ s.done }} / {{ s.count }}</span>
            </div>
            <div v-if="info.previewState === 'Running'" class="line">
              <span>当前文件　{{ active?.item.fileName || '等待主机报告' }}</span>
              <span>{{ estimate ? '预计剩余转换工时约 ' + duration(estimate) + '（不含回传）' : '暂无可靠估时' }}</span>
            </div>
            <div v-if="info.previewState === 'WaitingForServer'">{{ latest ? '等待原主机恢复或空闲' : '等待可用主机' }}，不消耗失败次数。</div>
            <div v-if="info.nextAttempt">已尝试 {{ info.previewAttempts }} / {{ info.maxAttempts }} 次，最早可于 {{ stamp(info.nextAttempt) }} 重试。</div>
            <div v-else-if="info.previewState === 'Failed'">自动重试已暂停，请核对失败原因。</div>
            <div v-if="info.reason && info.previewState !== 'Succeeded'">{{ releaseFailureMessage(info.reason) }}</div>
          </section>
          <div class="line tools">
            <input type="search" v-model="search" placeholder="图号/文件名" aria-label="图号或文件名">
            <select v-model="filter" aria-label="转图状态"><option value="">全部状态</option>
              <option v-for="state in new Set(rows.map(row => row.state))" :key="state">{{ state }}</option>
            </select>
            <small>{{ visible.length }} 项</small><span class="spacer" />
            <small v-if="allowRetry && failures.length">本包异常 {{ failures.length }} 项</small>
            <button v-if="allowRetry && failures.length" type="button" class="pdm-secondary-action" data-pdm-primary :disabled="retrying || loading || !!error" :title="'重试本包全部 ' + failures.length + ' 个异常项'" @click="retry(failures.map(row => row.item.documentId))">批量重试</button>
          </div>
          <div class="grid">
            <table><thead><tr><th>图号 / 文件</th><th>格式</th><th>状态</th><th>主机</th><th>单件耗时</th><th>重派</th><th>原因 / 操作</th></tr></thead>
              <tbody><tr v-for="row in visible" :key="row.item.documentId" :class="{ chosen: focused === row }">
                <td><button class="pdm-text-action file" type="button" @click="selected = row.item.documentId">{{ row.item.drawingNumber || '查看记录' }}</button><small>{{ row.item.fileName }}</small></td>
                <td>{{ row.item.format.toUpperCase() }}</td><td :class="{ bad: ['失败','转换异常'].includes(row.state), good: row.item.succeeded }">{{ row.state }}</td>
                <td>{{ row.latest?.server || '—' }}</td><td>{{ duration(row.elapsed) }}</td><td>{{ row.history.length ? row.history.length - 1 : '—' }}</td>
                <td>{{ row.message || '—' }} <button v-if="allowRetry && failures.includes(row)" type="button" class="pdm-text-action" :disabled="loading || retrying || !!error" @click="retry([row.item.documentId])">重试</button></td>
              </tr><tr v-if="!visible.length"><td colspan="7">{{ rows.length ? '没有匹配的图纸' : '暂无转图明细' }}</td></tr></tbody>
            </table>
          </div>
          <details open>
            <summary>派单与恢复记录 · {{ focused?.item.fileName || '全包' }}　<small>最近 100 次派单，点击图号查看单件</small></summary>
            <button v-if="focused" type="button" class="pdm-text-action" @click="selected = ''">查看全包</button>
            <div v-for="entry in focused?.history ?? info.entries" :key="entry.id" class="attempt">
              <b>{{ stamp(entry.started) }}　{{ entry.server }}</b>　{{ entry.finished ? entry.message : entry.stage || '暂无结束回执' }}
              <span v-if="entry.finished"> · {{ duration(Date.parse(entry.finished) - Date.parse(entry.started)) }}</span>
              <small v-for="step in entry.events" :key="step.at + step.stage">{{ stamp(step.at) }}　{{ step.stage }}</small>
              <small v-if="focused && entry.errors?.[selected]" class="bad">{{ releaseFailureMessage(entry.errors[selected]) }}</small>
            </div>
            <small v-if="!(focused?.history ?? info.entries).length">暂无派单记录，历史任务可能未记录单件耗时。</small>
          </details>
        </template>
      </div>
    </dialog>
  </Teleport>
</template>
<style scoped>
.conversion-detail{padding:0;border:0;border-radius:var(--pdm-stat-card-radius,20px);width:min(990px,96vw);max-width:96vw;max-height:92vh;background:var(--pdm-bg);color:var(--pdm-text);font:var(--pdm-font-size-body)/1.55 var(--pdm-font-ui);overflow:hidden;overflow-wrap:anywhere}
.conversion-detail[open]{display:flex;flex-direction:column}
.conversion-detail::backdrop{background:rgb(18 27 46 / 38%)}
header,.line{display:flex;align-items:center;flex-wrap:wrap;gap:8px 14px}
header button,.tools button{width:80px;height:28px;border-radius:999px;white-space:nowrap;padding-inline:6px}
header{padding:12px 16px;background:var(--pdm-surface);border-bottom:1px solid var(--pdm-border)}
strong,th,summary{font-size:var(--pdm-font-size-heading);font-weight:600}
.body{overflow:auto;padding:16px}
.spacer{margin-left:auto}
.summary,details{padding:16px;display:grid;gap:8px;background:var(--pdm-surface);border-radius:var(--pdm-stat-card-radius,20px);box-shadow:var(--pdm-stat-card-shadow)}
.summary strong,.good{color:var(--pdm-theme-accent)}
progress{flex:1;min-width:90px;accent-color:var(--pdm-theme-accent);height:12px}
small{display:block;font-size:var(--pdm-font-size-caption);color:var(--pdm-muted)}
.tools{margin:16px 0 8px}
input,select{height:28px;border-radius:999px;background:var(--pdm-surface);border:1px solid var(--pdm-container-border,var(--pdm-border));color:inherit;padding:0 12px;width:150px}
select{width:120px}
input:focus,select:focus{outline:1px solid var(--pdm-theme-accent)}
.grid{overflow:auto;max-height:42vh;background:var(--pdm-surface)}
table{table-layout:fixed;width:100%;min-width:760px;border-spacing:0}
th,td{text-align:center;vertical-align:middle;padding:7px 4px;border-bottom:1px solid var(--pdm-border)}
th{position:sticky;top:0;background:var(--pdm-surface);z-index:1}
th:first-child,th:last-child{width:24%}
.chosen,tbody tr:hover{background:var(--pdm-selection-bg)}
table button{height:24px;border:none}
button.file{color:var(--pdm-theme-accent);text-decoration:underline;text-underline-offset:3px;width:auto;max-width:100%;white-space:normal;height:auto;min-height:24px}
.bad,[role=alert]{color:var(--pdm-danger)}
details{display:block;margin-top:14px}
summary{cursor:pointer}
summary small{display:inline}
.attempt{border-top:1px solid var(--pdm-border);margin-top:8px;padding-top:8px}
@media(max-width:600px){.body,header{padding:10px}.line{gap:6px}.summary{padding:12px}.spacer{margin-left:0}header b{width:100%;order:4}}
</style>
