<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { downloadInspectionFile, inspectionKinds, inspectionStandard, type InspectionFile, type InspectionKind, type InspectionRecord, type InspectionValue } from '../processInspectionApi'
import { useProjectCenterAccess, canPerformProjectOperation, canViewProjectTab, projectCenterPermissions } from '../projectCenterAccess'
import { ElMessage } from '../statusMessage'
import type { ProjectSummary } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import PersonName from './PersonName.vue'

const props = defineProps<{ kind: InspectionKind; token: string; projects: ProjectSummary[]; records: InspectionRecord[]; loading: boolean; incomplete: boolean }>()
const emit = defineEmits<{ openIssue: [projectId: string, issueId: string] }>()
const incoming = computed(() => props.kind === 'incoming')
const { download } = useProjectCenterAccess()
const projectMap = computed(() => new Map(props.projects.map(p => [p.id, p])))
const sortTime = (a: InspectionRecord, b: InspectionRecord) => Date.parse(a.createdAt) - Date.parse(b.createdAt)
const rows = computed(() => props.records.filter(r => r.kind === props.kind && projectMap.value.has(r.projectId)).sort((a, b) => sortTime(b, a)))
const focusId = ref('')
const focus = computed(() => rows.value.find(r => r.id === focusId.value))
const showDetails = computed({ get: () => !!focus.value, set: open => { if (!open) focusId.value = '' } })
const permissions = computed(() => {
  const p = focus.value && projectMap.value.get(focus.value.projectId)
  return p && projectCenterPermissions(p, [])
})
const canDownload = computed(() => download.value && !!permissions.value && canPerformProjectOperation(permissions.value, 'download'))
const canViewIssue = computed(() => !!permissions.value && canViewProjectTab(permissions.value, 'opl'))
const filter = ref('')
const failedOnly = ref(false)
const label = (r: InspectionRecord) => r.kind === 'assembly' ? r.station : r.route === 'Self' ? '自制' : r.route === 'External' ? '外协' : ''
const options = computed(() => [...new Set(rows.value.map(label).filter(Boolean))])
const visible = computed(() => rows.value.filter(r => (!filter.value || label(r) === filter.value) && (!failedOnly.value || !r.qualified)))
watch(options, next => { if (!next.includes(filter.value)) filter.value = '' })
watch(() => [props.token, props.projects], () => { focusId.value = '' })
const time = (r: InspectionRecord) => new Date(r.createdAt).toLocaleString('zh-CN', { hour12: false })
const subject = (r: InspectionRecord) => [r.drawingNumber, r.partName].filter(Boolean).join(' · ') || r.template?.name || '直接检验'
function status(r: InspectionRecord) {
  if (r.qualified) return r.kind === 'incoming' ? '合格待领料' : '自检合格'
  return (r.failedQuantity > 0 && r.failedQuantity < r.quantity ? '部分' : '') +
    (r.disposition === 'rework' ? '返工' : r.disposition === 'scrap' ? '报废' : '不合格')
}
function measured(v: InspectionValue, index: number) {
  const item = focus.value?.template?.items[index]
  if (item?.type === 'check') return v.passed == null ? '—' : v.passed ? '通过' : '未通过'
  if (!v.numbers.length) return '—'
  const values = v.numbers.join('、')
  if (item?.type !== 'spread' || v.numbers.length < 2) return values
  const delta = Math.max(...v.numbers) - Math.min(...v.numbers)
  return `${values}（极差 ${Number(delta.toPrecision(12))}）`
}
// originalId 指向上一次检验。按实际关联追溯，不能仅按工站或批次拼接。
const history = computed(() => {
  if (!focus.value) return []
  const related = rows.value.filter(r => r.projectId === focus.value!.projectId)
  const byId = new Map(related.map(r => [r.id, r]))
  const byPrevious = new Map<string, InspectionRecord[]>()
  for (const r of related) {
    if (!r.originalId) continue
    if (!byPrevious.has(r.originalId)) byPrevious.set(r.originalId, [])
    byPrevious.get(r.originalId)!.push(r)
  }
  const group = new Set([focus.value])
  for (const r of group) {
    const parent = r.originalId && byId.get(r.originalId)
    if (parent) group.add(parent)
    for (const child of byPrevious.get(r.id) ?? []) group.add(child)
  }
  return [...group].sort(sortTime)
})
const attachments = computed(() => {
  const r = focus.value
  if (!r) return []
  const files = new Map(r.files.map(file => [file.id, { file, source: '整单' }]))
  r.values.forEach((value, i) => value.files.forEach(file => files.set(file.id, { file, source: r.template?.items[i]?.name || `第 ${i + 1} 项` })))
  return [...files.values()]
})
const pending = ref(false)
async function getAttachment(record: InspectionRecord, file: InspectionFile) {
  if (pending.value || !canDownload.value) return
  pending.value = true
  try { await downloadInspectionFile(record, file, props.token) }
  catch (e) {
    if (!(e instanceof Error && e.name === 'AbortError')) ElMessage.error(userErrorMessage(e instanceof Error ? e.message : '下载失败，请重试。'))
  } finally { pending.value = false }
}
</script>

<template>
  <div class="inspection-records">
    <div class="record-controls">
      <select v-if="options.length" v-model="filter" :aria-label="incoming ? '筛选来源' : '筛选工站'">
        <option value="">{{ incoming ? '全部来源' : '全部工站' }}</option>
        <option v-for="item in options" :key="item" :value="item">{{ item }}</option>
      </select>
      <label><input v-model="failedOnly" type="checkbox"> 仅异常</label>
      <span>共 {{ visible.length }} 条</span>
    </div>
    <div class="record-scroll">
      <table class="process-table" data-pdm-min-width="770">
        <thead><tr>
          <th>项目</th><th>{{ incoming ? '来源' : '工站' }}</th><th>{{ incoming ? '图号 / 名称' : '验收模板' }}</th>
          <th>{{ incoming ? '合格 / 检验数' : '通过 / 检查项' }}</th><th>结论</th><th>{{ incoming ? '质检人' : '自检人' }}</th><th>提交时间</th><th>操作</th>
        </tr></thead>
        <tbody>
          <tr v-if="loading || !visible.length"><td colspan="8" class="record-empty">{{ loading ? '正在加载…' : incomplete ? '部分记录未能加载，请刷新重试。' : rows.length ? '没有符合筛选条件的记录' : '暂无' + inspectionKinds[kind] + '现场记录' }}</td></tr>
          <tr v-for="r in loading ? [] : visible" :key="r.id">
            <td>{{ projectMap.get(r.projectId)?.code }}</td>
            <td>{{ label(r) || '—' }}</td><td>{{ incoming ? subject(r) : r.template?.name || '—' }}</td>
            <td>{{ incoming ? r.quantity - r.failedQuantity : r.values.filter(v => v.qualified).length }} / {{ incoming ? r.quantity : r.values.length }}</td>
            <td><span class="pdm-status" :class="r.qualified ? 'is-ok' : 'is-alert'">{{ status(r) }}</span> <small v-if="r.originalId">复检</small></td>
            <td><PersonName :name="r.actorName || '姓名待补充'" /></td>
            <td>{{ time(r) }}</td>
            <td><button class="pdm-text-action" @click="focusId = r.id">详情</button></td>
          </tr>
        </tbody>
      </table>
    </div>
    <el-dialog v-if="focus" v-model="showDetails" append-to-body destroy-on-close width="min(880px, 94vw)" :title="inspectionKinds[kind] + '详情'">
      <div class="inspection-detail">
        <div class="record-meta">
          <strong>{{ projectMap.get(focus.projectId)?.code }} · {{ label(focus) }}</strong>
          <span v-if="incoming">{{ subject(focus) }}</span>
          <span class="pdm-status" :class="focus.qualified ? 'is-ok' : 'is-alert'">{{ status(focus) }}</span>
          <PersonName :name="focus.actorName || '姓名待补充'" /><span>{{ time(focus) }}</span>
        </div>
        <div v-if="incoming && (focus.packageNumber || focus.revision)" class="record-meta">
          <span v-if="focus.packageNumber">发布包 {{ focus.packageNumber }}</span>
          <span v-if="focus.revision">图纸版本 {{ focus.revision }}</span>
        </div>
        <div v-if="incoming">检验数 {{ focus.quantity }}，合格数 {{ focus.quantity - focus.failedQuantity }}，不合格数 {{ focus.failedQuantity }}</div>
        <div v-if="focus.template"><strong>{{ focus.template.name }}</strong> · 版本 {{ focus.template.version }}</div>
        <div v-if="focus.values.length" class="record-scroll">
          <table class="process-table" data-pdm-min-width="490">
            <thead><tr><th>检查项</th><th>验收标准</th><th>实测 / 确认</th><th>结果</th></tr></thead>
            <tbody><tr v-for="(value, i) in focus.values" :key="i">
              <td>{{ focus.template?.items[i]?.name || '第 ' + (i + 1) + ' 项' }}</td>
              <td>{{ focus.template?.items[i] ? inspectionStandard(focus.template.items[i]!) : '—' }}</td>
              <td>{{ measured(value, i) }}</td>
              <td><span class="pdm-status" :class="value.qualified ? 'is-ok' : 'is-alert'">{{ value.qualified ? '合格' : '不合格' }}</span></td>
            </tr></tbody>
          </table>
        </div>
        <div v-if="focus.remark" class="record-remark">{{ focus.qualified ? '备注' : '异常说明' }}　{{ focus.remark }}</div>
        <div v-if="focus.issueId || focus.issuePending" class="record-meta">
          <button v-if="focus.issueId && canViewIssue" class="pdm-secondary-action" @click="emit('openIssue', focus.projectId, focus.issueId)">质量问题</button>
          <span v-else>{{ focus.issueId ? '已关联质量问题' : '质量问题待关联' }}</span>
        </div>
        <div v-for="{ file, source } in attachments" :key="file.id" class="record-meta">
          <strong>{{ source }}附件</strong><span>{{ file.name }}</span>
          <button v-if="canDownload" class="pdm-secondary-action" :disabled="pending" @click="getAttachment(focus, file)">下载</button>
        </div>
        <template v-if="history.length > 1">
          <strong>复检历史</strong>
          <div class="record-scroll">
            <table class="process-table" data-pdm-min-width="490">
              <thead><tr><th>检验</th><th>时间</th><th>人员</th><th>结果</th><th>操作</th></tr></thead>
              <tbody><tr v-for="r in history" :key="r.id">
                <td>{{ r.originalId ? '复检' : '初检' }}</td><td>{{ time(r) }}</td><td><PersonName :name="r.actorName || '姓名待补充'" /></td>
                <td>{{ status(r) }}</td><td><span v-if="focus.id === r.id">当前记录</span><button v-else class="pdm-text-action" @click="focusId = r.id">查看</button></td>
              </tr></tbody>
            </table>
          </div>
        </template>
      </div>
    </el-dialog>
  </div>
</template>

<style scoped>
.inspection-records { flex: 1; min-height: 0; display: flex; flex-direction: column; gap: 6px; }
.record-controls, .record-meta { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.record-controls { font-size: var(--pdm-font-size-body); color: var(--pdm-muted); }
.record-controls label { display: inline-flex; align-items: center; gap: 3px; }
.record-controls select { width: 140px; max-width: 100%; }
.record-scroll { overflow: auto; border: 1px solid var(--pdm-container-border); border-radius: 8px; }
.inspection-records > .record-scroll { flex: 1; }
.process-table { width: 100%; min-width: 490px; border-collapse: collapse; font-size: var(--pdm-font-size-body); }
.inspection-records > .record-scroll .process-table { min-width: 770px; }
.process-table th, .process-table td { text-align: center; vertical-align: middle; padding: 5px 7px; border-bottom: 1px solid var(--pdm-border-soft); overflow-wrap: anywhere; }
.process-table th { position: sticky; top: 0; background: var(--pdm-table-header); z-index: 1; white-space: nowrap; font-size: var(--pdm-font-size-heading); }
.process-table td:last-child, .process-table .pdm-status { white-space: nowrap; }
.process-table td.record-empty { color: var(--pdm-muted); padding: 16px; border: none; }
.inspection-detail { display: grid; grid-template-columns: minmax(0, 1fr); gap: 12px; overflow-wrap: anywhere; font-size: var(--pdm-font-size-body); }
.record-remark { white-space: pre-wrap; }
</style>
