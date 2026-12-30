<script setup lang="ts">
import { computed, inject, onBeforeUnmount, ref, watch, type ComputedRef } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ token: string; projectId?: string; disabled?: boolean }>()
const emit = defineEmits<{ updated: [] }>()
const company = inject<ComputedRef<string | undefined>>('historicalDetailCompany', computed(() => ''))
type Target = { projectId: string; code: string; name: string }
type Line = {
  code: string; name: string; unit: string; local?: number; total?: number; original?: number
  action: string; message: string; sequences: string; specification?: string; brand?: string
  material?: string; remark?: string; surfaceTreatment?: string; historicalRestrictionLabel?: string | null
}
type Preview = {
  kind: number; mother?: string; localCount: number; sourceCount: number; stamp?: string
  rows: Line[]; issue?: string; lastBatchId?: string; lastSync?: string
}
type Sheet = Preview & { projectId: string; code: string; selected: string[] }
type Job = { id: string; status: string; processed: number; total: number; failed: number; message: string
  rows?: { projectCode: string; message: string; state: string }[] }
const labels: Record<number, string> = { 1: '电气件', 2: '标准件', 3: '非标件' }
const visible = ref(false)
const targets = ref<Target[]>([])
const picked = ref<string[]>([])
const sheets = ref<Sheet[]>([])
const busy = ref(false)
const message = ref('')
const job = ref<Job>()
const running = computed(() => !!job.value && ['queued','running','pausing','paused'].includes(job.value.status))
const total = computed(() => sheets.value.reduce((sum, sheet) => sum + sheet.selected.length, 0))
const selectedRestricted = computed(() => sheets.value.reduce((sum, sheet) => {
  const codes = new Set(sheet.selected)
  return sum + sheet.rows.filter(r => r.historicalRestrictionLabel && codes.has(r.code)).length
}, 0))
const mutable = (s: Sheet, r: Line) => !!s.stamp && ['新增', '变化'].includes(r.action)
const additions = (s: Preview) => s.stamp ? s.rows.filter(r => r.action === '新增').map(r => r.code) : []
const describe = (e: unknown) => userErrorMessage(e instanceof Error ? e.message : '操作未完成，请重试。')
let scope = 0
let timer: ReturnType<typeof setTimeout> | undefined
let controller = new AbortController()
function clear() {
  scope++
  controller.abort()
  controller = new AbortController()
  clearTimeout(timer)
  busy.value = false
  message.value = ''
  sheets.value = []
  picked.value = []
  job.value = undefined
}
function post<T>(path: string, body: object = {}) {
  return requestJson<T>('/api/bom-history/details/' + path, { method: 'POST',
    signal: controller.signal, body: JSON.stringify({ ...body, companyId: company.value }) }, props.token)
}
async function loadTargets() {
  const current = scope
  const result = await post<Target[]>('targets', { projectId: props.projectId })
  if (current === scope) targets.value = result
}
watch([company, () => props.projectId, () => props.token], () => {
  clear()
  visible.value = false
  targets.value = []
  if (company.value && props.projectId && props.token) void loadTargets().catch(() => {})
}, { immediate: true })
onBeforeUnmount(clear)
async function progress(command?: string) {
  const current = scope
  clearTimeout(timer)
  try {
    const result = await post<{job: Job | null}>('progress', { id: job.value?.id, command })
    if (scope !== current) return
    job.value = result.job ?? undefined
    if (running.value && job.value?.status !== 'paused') timer = setTimeout(() => progress(), 3000)
  } catch (e) { if (current === scope) message.value = describe(e) }
}
async function show() {
  clear()
  visible.value = true
  if (props.projectId) { picked.value = [props.projectId]; await preview(); return }
  const current = scope
  busy.value = true
  try { await Promise.all([loadTargets(), progress()]) }
  catch (e) { if (current === scope) message.value = describe(e) }
  finally { if (current === scope) busy.value = false }
}
async function preview() {
  const current = scope
  sheets.value = []
  busy.value = true
  message.value = ''
  const errors: string[] = []
  try {
    for (const id of picked.value) {
      const code = targets.value.find(t => t.projectId === id)?.code ?? ''
      try {
        const views = await post<Preview[]>('preview', { projectId: id })
        if (scope !== current) return
        sheets.value.push(...views.map(v => ({ ...v, projectId: id, code, selected: additions(v) })))
      } catch (e) {
        if (current !== scope) return
        errors.push(code + ' ' + describe(e))
      }
    }
    message.value = errors.join('；')
  } finally { if (current === scope) busy.value = false }
}
async function submit(undo?: Sheet) {
  if (props.disabled || busy.value || running.value) return
  const current = scope
  const batch = !props.projectId
  const count = total.value
  const projects = picked.value.map(projectId => ({ projectId, companyId: company.value,
    choices: sheets.value.filter(s => s.projectId === projectId && s.selected.length)
      .map(s => ({ kind: s.kind, stamp: s.stamp, codes: [...s.selected] })) })).filter(p => p.choices.length)
  if (!undo && !projects.length) return
  busy.value = true
  try {
    await ElMessageBox.confirm(undo ? '撤销 ' + undo.code + ' ' + labels[undo.kind] + ' 最近一次同步？已补入的料品主档保留。'
      : '将 ' + projects.length + ' 个项目的 ' + count + ' 行写入历史基线。按 U9 原始总量维护，不乘套数，不触发发布。'
        + (selectedRestricted.value ? `其中 ${selectedRestricted.value} 行受限，禁止采购和正式发布。` : ''), undo ? '撤销明细同步' : '确认同步明细',
      { confirmButtonText: undo ? '确认撤销' : '确认同步', cancelButtonText: '取消', type: 'warning' })
    if (current !== scope || props.disabled) return
    if (undo) await post('undo', { projectId: undo.projectId, kinds: [undo.kind], batchId: undo.lastBatchId })
    else if (batch) {
      const result = await post<Job>('jobs', { projects })
      if (scope !== current) return
      job.value = result
      void progress()
    } else await post('confirm', projects[0]!)
    if (current !== scope) return
    ElMessage.success(undo ? '已撤销本次明细同步。' : batch ? '批量同步任务已提交。' : '历史明细已同步。')
    emit('updated')
    sheets.value = []
    if (!batch) visible.value = false
  } catch (e) { if (current === scope && e !== 'cancel' && e !== 'close') message.value = describe(e) }
  finally { if (current === scope) busy.value = false }
}
</script>

<template>
  <button v-if="company && token && (!projectId || targets.length)" class="pdm-secondary-action history-detail-trigger" type="button"
    :disabled="disabled" :title="disabled ? '请先保存当前修改' : '从 U9 读取历史项目三类 BOM 明细'" @click="show">
    {{ projectId ? '从 U9 同步明细' : '批量同步明细' }}
  </button>
  <el-drawer v-model="visible" title="从 U9 同步历史 BOM 明细" size="min(1120px, 98vw)" append-to-body destroy-on-close @close="clear">
    <div class="history-detail">
      <p>历史基线留存 U9 物料明细和原始总量，2D 工程图和 3D 模型均不适用。数量不乘套数。默认只选新增行，已手工维护和来源缺失的行保留。不会写入 U9。</p>
      <p v-if="sheets.some(s => s.rows.some(r => r.historicalRestrictionLabel))" class="pdm-inline-warning">已归档物料和虚拟件可纳入历史基线，禁止采购和正式发布。</p>
      <div class="history-actions">
        <el-select v-if="!projectId" v-model="picked" multiple filterable collapse-tags clearable :disabled="busy || running"
          placeholder="选择历史项目" aria-label="历史项目" @change="sheets = []">
          <el-option v-for="t in targets" :key="t.projectId" :value="t.projectId" :label="t.code + ' · ' + t.name" />
        </el-select>
        <b v-else>{{ targets[0]?.code }} · {{ targets[0]?.name }}</b>
        <button type="button" class="pdm-secondary-action" :disabled="busy || running || !picked.length" @click="preview">核对明细</button>
      </div>
      <div v-if="!projectId" class="history-actions">
        <span v-if="job">{{ job.message }} · {{ job.processed }}/{{ job.total }}，失败 {{ job.failed }}</span>
        <button type="button" class="pdm-secondary-action" @click="progress()">刷新进度</button>
        <button v-if="running && job?.status !== 'pausing'" type="button" class="pdm-secondary-action"
          @click="progress(job?.status === 'paused' ? 'resume' : 'pause')">{{ job?.status === 'paused' ? '继续' : '暂停' }}</button>
        <button v-if="job?.status === 'failed'" type="button" class="pdm-secondary-action" @click="progress('retry')">重试失败</button>
      </div>
      <details v-if="job?.rows?.length"><summary>查看批次结果</summary>
        <p v-for="r in job.rows" :key="r.projectCode">{{ r.projectCode }} · {{ r.message }}</p>
      </details>
      <el-alert v-if="message" type="warning" :closable="false" :title="message" />
      <p v-if="busy" role="status">正在处理，请稍候…</p>
      <p v-if="!busy && !targets.length && !message">暂无可维护的历史项目。</p>
      <section v-for="s in sheets" :key="s.projectId + s.kind">
        <div class="history-actions">
          <el-checkbox :model-value="s.selected.length > 0" :disabled="busy || !s.stamp"
            @change="s.selected = $event ? additions(s) : []">{{ s.code }} · {{ labels[s.kind] }}</el-checkbox>
          <span>U9 {{ s.sourceCount }} 行 · 本地 {{ s.localCount }} 行 · 已选 {{ s.selected.length }} 行</span>
          <span v-if="s.rows.some(r => r.historicalRestrictionLabel)" class="history-restricted">受限 {{ s.rows.filter(r => r.historicalRestrictionLabel).length }} 行</span>
          <span v-if="s.mother">{{ s.mother }} / A1</span>
          <span v-if="s.lastSync">上次操作 {{ new Date(s.lastSync).toLocaleString('zh-CN') }}</span>
          <button v-if="s.lastBatchId" type="button" class="pdm-danger-action" :disabled="busy || running" @click="submit(s)">撤销同步</button>
        </div>
        <p v-if="s.issue" role="alert">{{ s.issue }}</p>
        <details v-if="s.rows.length">
          <summary>查看明细 · 新增 {{ s.rows.filter(r => r.action === '新增').length }} · 变化 {{ s.rows.filter(r => r.action === '变化').length }} · 异常 {{ s.rows.filter(r => r.action === '异常').length }}</summary>
          <div class="history-grid"><table data-pdm-min-width="1100">
            <thead><tr><th>选择</th><th>处理</th><th>项次</th><th>物料编码</th><th>名称</th><th>受限状态</th><th>单位</th><th>原基线</th><th>本地</th><th>U9 总量</th><th>型号</th><th>品牌</th><th>材质</th><th>表面处理</th><th>备注</th><th>说明</th></tr></thead>
            <tbody><tr v-for="(r,i) in s.rows" :key="i">
              <td><input v-model="s.selected" type="checkbox" :aria-label="'选择 ' + r.code" :value="r.code" :disabled="busy || !mutable(s,r)" /></td>
              <td>{{ r.action }}</td><td>{{ r.sequences }}</td><td>{{ r.code }}</td><td>{{ r.name }}</td>
              <td><span v-if="r.historicalRestrictionLabel" class="history-restricted">{{ r.historicalRestrictionLabel }}</span><template v-else>—</template></td>
              <td>{{ r.unit }}</td>
              <td>{{ r.original ?? '—' }}</td><td>{{ r.local ?? '—' }}</td><td>{{ r.total ?? '—' }}</td><td>{{ r.specification }}</td>
              <td>{{ r.brand }}</td><td>{{ r.material }}</td><td>{{ r.surfaceTreatment }}</td><td>{{ r.remark }}</td><td>{{ r.message }}</td>
            </tr></tbody>
          </table></div>
        </details>
      </section>
    </div>
    <template #footer>
      <span>已选 {{ total }} 行<template v-if="selectedRestricted">，含受限 {{ selectedRestricted }} 行</template>　</span>
      <button type="button" class="pdm-secondary-action" @click="visible = false">关闭</button>
      <button type="button" data-pdm-primary :disabled="disabled || busy || running || !total" @click="submit()">确认同步</button>
    </template>
  </el-drawer>
</template>

<style scoped>
.history-detail-trigger { min-width: 108px; }
.history-detail { font-size: var(--pdm-font-size-body); display: grid; gap: 12px; grid-template-columns: minmax(0, 1fr); }
.history-actions { display:flex; flex-wrap:wrap; align-items:center; gap: 8px 16px; }
.history-actions .el-select { flex:1; min-width: 180px; max-width: 480px; }
.history-detail section { border-top:1px solid var(--pdm-container-border, var(--pdm-border)); padding-top:8px; }
.history-detail p { margin:4px 0; overflow-wrap:anywhere; }
.history-detail summary { cursor:pointer; line-height:28px; }
.history-grid { max-height:42vh; overflow:auto; }
.history-grid table { width:max-content; min-width:100%; table-layout:auto; border-collapse:collapse; }
.history-grid td,.history-grid th { text-align:center; vertical-align:middle; white-space:nowrap; padding:5px 8px; border-bottom:1px solid var(--pdm-border); }
.history-grid th { position:sticky; top:0; background:var(--pdm-surface); font-size:var(--pdm-font-size-heading); }
.history-restricted { color:var(--pdm-orange); font-weight:600; }
.history-grid td:nth-child(5),.history-grid td:nth-child(n+11) { white-space:normal; overflow-wrap:anywhere; max-width:300px; }
</style>
