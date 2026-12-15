<script setup lang="ts">
import { computed, ref } from 'vue'
import { ElMessageBox } from 'element-plus'
import { inspectionKinds, inspectionTypes, saveInspectionTemplate, type InspectionDraft, type InspectionItem,
  type InspectionKind, type InspectionProject, type InspectionTemplate } from '../processInspectionApi'
import { ElMessage } from '../statusMessage'
import type { ProjectSummary } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import PanelActions from './PanelActions.vue'

const props = defineProps<{
  kind: InspectionKind
  projectId: string
  projects: ProjectSummary[]
  data: Record<string, InspectionProject>
  token: string
}>()
const emit = defineEmits<{ saved: [projectId: string, template: InspectionTemplate]; close: [] }>()
const current = ref(props.projects.find(p => p.id === props.projectId)?.id ?? props.projects[0]!.id)
const templates = computed(() => props.data[current.value]?.templates.filter(t => t.kind === props.kind) ?? [])
const assembly = computed(() => props.kind === 'assembly')
const busy = ref(false)
const error = ref('')
const draft = ref<InspectionDraft>()
const baseline = ref('')
const dirty = computed(() => JSON.stringify(draft.value) !== baseline.value)
const maxItems = 100
const shortcuts = [
  { name: '导轨平行度', type: 'max' },
  { name: '转盘跳动', type: 'max' },
  { name: '托盘一致性', type: 'spread' },
] as const
function reset(template?: InspectionTemplate) {
  draft.value = template ? { ...template, items: template.items.map(i => ({ ...i })) } :
    { id: null, version: 0, kind: props.kind, name: '', station: '', items: [] }
  baseline.value = JSON.stringify(draft.value)
  error.value = ''
}
reset(templates.value[0])
async function mayDiscard() {
  if (busy.value) return false
  if (!dirty.value) return true
  return ElMessageBox.confirm('检验模板有未保存的修改，确定放弃？', '放弃修改', {
    type: 'warning', cancelButtonText: '继续编辑', confirmButtonText: '放弃修改',
  }).then(() => true, () => false)
}
async function close() {
  if (await mayDiscard()) emit('close')
}
async function choose(event: Event, project: boolean) {
  const input = event.target as HTMLSelectElement
  const id = input.value
  input.value = project ? current.value : draft.value?.id ?? ''
  if (!await mayDiscard()) return
  if (project) current.value = id
  reset(project ? templates.value[0] : templates.value.find(t => t.id === id))
}
function addItem(name = '', type: InspectionItem['type'] = 'max') {
  if (!draft.value || busy.value || draft.value.items.length >= maxItems) return
  draft.value.items.push({ name, type, min: null, max: null, unit: type === 'check' ? '' : 'mm', attachmentRequired: false })
}
function validate(value: InspectionDraft) {
  if (!value.name) return '请填写模板名称。'
  if (assembly.value && !value.station) return '请填写装配工站。'
  if (!value.items.length) return '请添加检查项。'
  for (const [index, item] of value.items.entries()) {
    const hint = `第 ${index + 1} 项`
    if (!item.name) return `${hint}请填写检查项名称。`
    if (item.type === 'check') continue
    if (!Number.isFinite(item.max)) return `${hint}请填写上限。`
    if (item.type === 'spread' && item.max! < 0) return `${hint}的极差上限不能小于零。`
    if (item.type === 'range' && (!Number.isFinite(item.min) || item.min! > item.max!)) return `${hint}请填写不大于上限的下限。`
  }
  return ''
}
async function save() {
  const value = draft.value
  if (busy.value || !value || !props.data[current.value]?.canManage) return
  const input = {
    ...value, name: value.name.trim(), station: value.station.trim(),
    items: value.items.map(item => ({
      ...item, name: item.name.trim(), min: item.type === 'range' ? item.min : null,
      max: item.type === 'check' ? null : item.max, unit: item.type === 'check' ? '' : item.unit.trim(),
    })),
  }
  error.value = validate(input)
  if (error.value) return
  busy.value = true
  try {
    const result = await saveInspectionTemplate(current.value, input, props.token)
    emit('saved', current.value, result)
    reset(result)
    ElMessage.success('检验模板已保存。')
  } catch (e) {
    error.value = userErrorMessage(e instanceof Error ? e.message : '保存检验模板失败，请重试。')
  } finally { busy.value = false }
}
</script>

<template>
  <el-dialog :model-value="true" :title="inspectionKinds[kind] + '模板管理'" width="min(960px, 96vw)" append-to-body destroy-on-close
    :close-on-click-modal="false" :show-close="!busy" :before-close="close">
    <div v-if="draft" class="inspection-template">
      <PanelActions><footer>
        <button type="button" class="pdm-secondary-action" :disabled="busy" @click="close">关闭</button>
        <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="busy || !dirty" @click="save">{{ busy ? '保存中…' : '保存模板' }}</button>
      </footer></PanelActions>
      <p v-if="error" role="alert">{{ error }}</p>
      <div class="template-fields">
        <label>适用项目
          <select aria-label="适用项目" :value="current" :disabled="busy || projects.length < 2" @change="choose($event, true)">
            <option v-for="p in projects" :key="p.id" :value="p.id">{{ p.code }} · {{ p.name }}</option>
          </select>
        </label>
        <label>选择模板
          <select aria-label="选择模板" :value="draft.id || ''" :disabled="busy" @change="choose($event, false)">
            <option value="">新建模板</option>
            <option v-for="t in templates" :key="t.id" :value="t.id">{{ t.name }} · {{ t.station ? t.station + ' · ' : '' }}版本 {{ t.version }}</option>
          </select>
        </label>
        <label>模板名称
          <input v-model="draft.name" :disabled="busy" maxlength="100" required aria-label="模板名称" placeholder="填写模板名称">
        </label>
        <label>工站{{ assembly ? '' : '（选填）' }}
          <input v-model="draft.station" :disabled="busy" maxlength="100" :required="assembly" aria-label="工站" placeholder="填写工站名称">
        </label>
      </div>
      <div class="template-actions">
        <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="busy || draft.items.length >= maxItems" @click="addItem()">添加检查项</button>
        <template v-if="assembly">
          <button v-for="item in shortcuts" :key="item.name" type="button" class="pdm-secondary-action"
            :disabled="busy || draft.items.length >= maxItems" @click="addItem(item.name, item.type)">{{ item.name }}</button>
        </template>
        <button type="button" class="pdm-secondary-action" :disabled="busy || draft.items.length >= maxItems" @click="addItem('', 'check')">勾选确认</button>
        <span>{{ draft.items.length }} / {{ maxItems }} 项</span>
      </div>
      <div class="template-scroll">
        <table data-pdm-min-width="730" data-pdm-column-layout="custom">
          <thead><tr><th>序号</th><th>检查项</th><th>判定方式</th><th>下限</th><th>上限</th><th>单位</th><th>附件必填</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-if="!draft.items.length"><td colspan="8">请添加检查项，并按实际验收标准填写限值。</td></tr>
            <tr v-for="(item, i) in draft.items" :key="i">
              <td>{{ i + 1 }}</td>
              <td><input v-model="item.name" :aria-label="'检查项 ' + (i + 1)" maxlength="100" :disabled="busy" placeholder="名称"></td>
              <td><select v-model="item.type" :aria-label="'判定方式 ' + (i + 1)" :disabled="busy">
                <option v-for="(label, key) in inspectionTypes" :key="key" :value="key">{{ label }}</option>
              </select></td>
              <td><input v-if="item.type === 'range'" v-model.number="item.min" type="number" step="any" :aria-label="'下限 ' + (i + 1)" :disabled="busy"><span v-else>—</span></td>
              <td><input v-if="item.type !== 'check'" v-model.number="item.max" type="number" step="any" :aria-label="'上限 ' + (i + 1)" :disabled="busy"><span v-else>—</span></td>
              <td><input v-if="item.type !== 'check'" v-model="item.unit" :aria-label="'单位 ' + (i + 1)" maxlength="20" :disabled="busy"><span v-else>—</span></td>
              <td><input v-model="item.attachmentRequired" type="checkbox" :aria-label="'附件必填 ' + (i + 1)" :disabled="busy"></td>
              <td><button type="button" class="pdm-danger-action" :disabled="busy" @click="draft.items.splice(i, 1)">移除</button></td>
            </tr>
          </tbody>
        </table>
      </div>
      <p>极差为最大实测值与最小实测值之差。未勾选「附件必填」时可不上传附件。已提交的记录保留当时的验收标准。</p>
    </div>
  </el-dialog>
</template>

<style scoped>
.inspection-template { display: grid; grid-template-columns: minmax(0, 1fr); gap: 12px; font-size: var(--pdm-font-size-body); }
.template-fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
.template-fields label { min-width: 0; display: grid; gap: 4px; }
.inspection-template input:not([type="checkbox"]), .inspection-template select { width: 100%; min-width: 0; height: var(--pdm-control-height); }
.inspection-template input:not([type="checkbox"]) { border: 1px solid var(--pdm-container-border, var(--pdm-border)); background: var(--pdm-surface); color: var(--pdm-text); padding-inline: 8px; }
.inspection-template input:not([type="checkbox"]):is(:hover, :focus-visible) { border-color: var(--pdm-theme-accent); }
.template-actions { display: flex; gap: var(--pdm-control-gap); align-items: center; flex-wrap: wrap; }
.template-scroll { overflow: auto; border: 1px solid var(--pdm-container-border); border-radius: 8px; }
.template-scroll table { table-layout: fixed; border-collapse: collapse; width: 100%; min-width: 730px; }
.template-scroll th, .template-scroll td { padding: 5px; text-align: center; vertical-align: middle; border-bottom: 1px solid var(--pdm-border-soft); }
.template-scroll th { background: var(--pdm-table-header); font-size: var(--pdm-font-size-heading); }
.template-scroll th:first-child { width: 7%; }
.template-scroll th:nth-child(2) { width: 22%; }
.template-scroll th:nth-child(3) { width: 16%; }
.template-scroll input:not([type="checkbox"]), .template-scroll select { height: var(--pdm-button-compact); text-align: center; }
.inspection-template p { font-size: var(--pdm-font-size-caption); color: var(--pdm-muted); margin: 0; }
.inspection-template [role="alert"] { color: var(--pdm-danger); font-size: var(--pdm-font-size-body); }
@media (max-width: 540px) { .template-fields { grid-template-columns: minmax(0, 1fr); } }
</style>
