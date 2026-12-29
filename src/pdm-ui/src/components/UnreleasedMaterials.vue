<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { requestJson } from '../api'
import { ElMessage } from '../statusMessage'
import { bomQuantityColumns } from '../bomQuantities'
import BomQuantitySummary from './BomQuantitySummary.vue'
import { deferPending, materialLabels, type ProjectMaterials, type MaterialPendingLine } from '../unreleasedMaterials'

const props = defineProps<{ token?: string; project?: ProjectMaterials; report?: boolean; active?: boolean; companyId?: string }>()
const emit = defineEmits<{ locate: [projectId: string, line: MaterialPendingLine]; refresh: [] }>()
const projects = ref<ProjectMaterials[]>([])
const pending = ref(false)
const error = ref('')
const department = ref('')
const person = ref('')
const search = ref('')
const age = ref(0)
const selected = ref<string[]>([])
const showDelay = ref(false)
const reason = ref('')
const until = ref('')
const other = ref('')
const reasons = ['设计未完成','等待客户确认','等待选型','等待图纸','计划分批发布','其他']
const limit = ref(100)
let revision = 0
async function load() {
  const id = ++revision
  if (!props.report || !props.token || props.active === false) return
  error.value = ''
  pending.value = true
  try {
    const items = await requestJson<ProjectMaterials[]>('/api/project-reports/unreleased-materials', {}, props.token)
    if (id === revision) projects.value = items
  } catch {
    if (id === revision) { projects.value = []; error.value = '未能读取未发布物料统计，请核对权限后重新读取。' }
  } finally { if (id === revision) pending.value = false }
}
watch(() => [props.companyId, props.token, props.active], () => {
  projects.value = []
  department.value = person.value = search.value = ''
  void load()
}, { immediate: true })
watch(() => props.project, () => { selected.value = []; showDelay.value = false })
const all = computed(() => (props.project ? [props.project] : projects.value).flatMap(p => p.rows.map(row => ({ p, row }))))
const departments = computed(() => [...new Set(all.value.map(a => a.p.department))].sort())
const engineers = computed(() => {
  const people = new Map<string,string>()
  for (const { row } of all.value) row.engineerIds.forEach((id,i) => people.set(id, row.engineers[i] || '姓名待补充'))
  return Array.from(people, ([id, name]) => ({ id, name })).sort((a,b) => a.name.localeCompare(b.name, 'zh-CN') || a.id.localeCompare(b.id))
})
const matching = computed(() => {
  const term = search.value.trim().toLowerCase()
  return all.value.filter(({ p, row }) => (!department.value || department.value === p.department)
    && (!person.value || row.engineerIds.includes(person.value))
    && (!term || [p.projectCode, row.name, row.code].some(s => s?.toLowerCase().includes(term))))
})
const visible = computed(() => matching.value.filter(a => a.row.days >= age.value))
const visibleRows = computed(() => visible.value.map(item => item.row))
watch(visible, () => { limit.value = 100; selected.value = [] })
const canSelect = computed(() => !props.report && !!props.project?.rows.some(row => row.canDefer))
const choices = computed(() => visible.value.filter(a => a.row.canDefer).map(a => a.row.key))
const toggle = () => { selected.value = selected.value.length === choices.value.length ? [] : choices.value }
function startDelay() {
  reason.value = other.value = until.value = ''
  showDelay.value = true
}
async function save() {
  if (!props.project || !props.token || !selected.value.length || pending.value) return
  const text = reason.value === '其他' ? other.value.trim() : reason.value
  if (!text || !until.value) { ElMessage.warning('请填写延期原因及预计发布日期。'); return }
  const project = props.project
  pending.value = true
  try {
    await deferPending(project, selected.value, text, until.value, props.token)
    if (props.project !== project) return
    showDelay.value = false
    ElMessage.success('已延期，到期后将重新提醒。')
    emit('refresh')
  } catch {
    ElMessage.warning('延期未保存，请选择今天之后的日期。若物料或权限已变化，请刷新后重新选择。')
  } finally { pending.value = false }
}
</script>

<template>
  <section class="material-watch pdm-panel" :class="{ report }" aria-label="未发布物料清单">
    <div class="watch-toolbar">
      <strong>未发布物料 {{ visible.length }} 项</strong>
      <input v-model="search" type="search" aria-label="搜索未发布物料" placeholder="项目号、料号或名称">
      <select v-if="report" v-model="department" aria-label="部门"><option value="">全部部门</option>
        <option v-for="unit in departments" :key="unit">{{ unit }}</option></select>
      <select v-model="person" aria-label="责任工程师"><option value="">全部工程师</option>
        <option v-for="engineer in engineers" :key="engineer.id" :value="engineer.id">{{ engineer.name }}</option></select>
      <button v-if="canSelect" type="button" :disabled="pending || !selected.length" class="pdm-secondary-action" @click="startDelay">延期提醒</button>
      <button type="button" :disabled="pending" class="pdm-secondary-action" @click="report ? load() : emit('refresh')">刷新</button>
    </div>
    <div class="pdm-tabs watch-ages" role="group" aria-label="未发布工作日">
      <button v-for="d in [0,7,15,30]" :key="d" type="button" :aria-pressed="age === d" :class="{ 'is-active': age === d }" @click="age = d">
        {{ d ? d + ' 个工作日及以上' : '全部' }} {{ matching.filter(a => a.row.days >= d).length }}
      </button>
    </div>
    <div v-if="project?.totals?.length" class="watch-totals" role="group" aria-label="项目完整需求，含已发布和审批中物料">
      <BomQuantitySummary v-if="project.totals.length > 1" label="项目合计" :rows="project.totals" />
      <BomQuantitySummary v-for="total in project.totals" :key="total.kind" :label="materialLabels[total.kind] + '合计'" :rows="[total]" />
    </div>
    <BomQuantitySummary v-if="(report || age || person || search.trim()) && visibleRows.length && visibleRows.every(row => row.targetQuantity != null)"
      label="当前清单合计" :rows="visibleRows" />
    <p v-if="error" role="alert">{{ error }}</p>
    <p v-else-if="pending && !visible.length" role="status">正在读取待发布清单…</p>
    <p v-else-if="!visible.length">当前范围内没有待发布物料</p>
    <div v-else class="watch-scroll">
      <table class="pdm-project-table" data-pdm-min-width>
        <thead><tr><th v-if="canSelect"><input type="checkbox" aria-label="全选可延期物料" :checked="choices.length > 0 && selected.length === choices.length" @change="toggle"></th>
          <th v-if="report">项目号</th><th v-if="report">部门</th><th>类别</th><th>物料编码</th><th>物料名称</th><th>责任工程师</th>
          <th v-for="column in bomQuantityColumns" :key="column.key">{{ column.label }}</th>
          <th>待处理原因</th><th>工作日</th><th>状态</th><th>计划下发</th><th>延期至</th><th>延期原因</th><th>操作</th>
        </tr></thead>
        <tbody>
          <tr v-for="{p,row} in visible.slice(0, limit)" :key="p.projectId + row.key">
            <td v-if="canSelect"><input v-if="row.canDefer" v-model="selected" type="checkbox" :value="row.key" :aria-label="'选择 ' + (row.code || row.name)"></td>
            <td v-if="report" :title="p.projectCode">{{ p.projectCode }}</td><td v-if="report" :title="p.department">{{ p.department }}</td>
            <td>{{ materialLabels[row.kind] }}</td><td :title="row.code">{{ row.code || '待分配' }}</td><td :title="row.name">{{ row.name || '—' }}</td>
            <td :title="row.engineers.join('、')">{{ row.engineers.join('、') || '未分配' }}</td>
            <td v-for="{ key } in bomQuantityColumns" :key="key" class="watch-quantity">
              {{ row[key] ?? (key === 'quantity' ? row.remaining : '—') }}
            </td>
            <td>{{ row.reason }}</td>
            <td :title="row.historical ? '自历史清理期开始计时' : '首次待处理 ' + row.since">{{ row.days }}</td>
            <td :title="row.status"><span :data-level="row.level">{{ row.status }}</span></td>
            <td>{{ row.deadline || '—' }}</td><td>{{ row.deferredUntil || '—' }}</td><td :title="row.delayReason || ''">{{ row.delayReason || '—' }}</td>
            <td><button type="button" class="pdm-text-action" :disabled="row.locked" :title="row.locked ? row.status : undefined" @click="emit('locate', p.projectId, row)">立即处理</button></td>
          </tr>
        </tbody>
      </table>
      <button v-if="visible.length > limit" class="pdm-secondary-action" @click="limit += 100">加载更多</button>
    </div>
    <el-dialog v-model="showDelay" title="延期提醒" width="min(410px,94vw)" append-to-body>
      <div class="watch-delay">
        <p>已选择 {{ selected.length }} 项，到期后恢复提醒，保留原待处理天数。</p>
        <label>延期原因<select v-model="reason" aria-label="延期原因"><option value="">请选择</option><option v-for="r in reasons" :key="r">{{ r }}</option></select></label>
        <input v-if="reason === '其他'" v-model="other" maxlength="300" placeholder="填写其他原因" aria-label="其他延期原因">
        <label>预计发布日期<el-date-picker v-model="until" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD" placeholder="选择预计发布日期" /></label>
      </div>
      <template #footer><button class="pdm-secondary-action" :disabled="pending" @click="showDelay=false">取消</button>
        <button data-pdm-primary :disabled="pending" @click="save">确认延期</button></template>
    </el-dialog>
  </section>
</template>

<style scoped>
.material-watch { display:flex; flex-direction:column; gap:10px; padding:12px; min-height:0; max-height:65vh; min-width:0; overflow:auto; font-size:var(--pdm-font-size-body); color:var(--pdm-text) }
.material-watch.report { flex:1; max-height:none; overflow:auto }
.watch-toolbar,.watch-ages { display:flex; flex-wrap:wrap; align-items:center; gap:8px }
.watch-toolbar select,.watch-toolbar input,.watch-delay select,.watch-delay input { height:28px; border:1px solid var(--pdm-container-border,var(--pdm-border)); padding:0 10px; background:var(--pdm-surface); color:inherit; border-radius:999px; max-width:185px }
.watch-toolbar strong { margin-right:auto; font-size:var(--pdm-font-size-heading) }
.watch-totals { display:grid; gap:4px; min-width:0 }
.watch-quantity { font-variant-numeric:tabular-nums }
.watch-scroll { overflow:auto; min-height:72px; max-width:100% }
.material-watch.report .watch-scroll table { min-width:1690px }
.watch-scroll :is(th,td):last-child { position:sticky; right:0; background:var(--pdm-surface) }
.watch-scroll table { min-width:1490px; width:100%; table-layout:auto; white-space:nowrap; border-collapse:separate; border-spacing:0 }
.watch-scroll th,.watch-scroll td { text-align:center; height:32px; max-width:190px; overflow:hidden; text-overflow:ellipsis; padding:0 10px }
.watch-scroll th { position:sticky; top:0; z-index:1; background:var(--pdm-surface) }
.watch-scroll input { width:14px; height:14px; vertical-align:middle }
[data-level="2"] { color:var(--el-color-warning) }
[data-level="3"] { color:var(--el-color-danger); font-weight:600 }
.watch-delay { display:grid; gap:12px }
.watch-delay label { display:flex; justify-content:space-between; align-items:center }
.watch-delay select,.watch-delay input { border-radius:8px }
</style>
