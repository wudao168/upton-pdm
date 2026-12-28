<script setup lang="ts">
import SearchField from './SearchField.vue'
import { computed, ref, watch } from 'vue'
import { readProjectOpl } from '../api'
import type { OplIssue, OplView } from '../projectOpl'

const props = withDefaults(defineProps<{ projectId: string; token?: string; modelValue: string[]; disabled?: boolean; readonly?: boolean }>(), { token: '', disabled: false, readonly: false })
const emit = defineEmits<{ 'update:modelValue': [ids: string[]] }>()
const view = ref<OplView>({ rows: [], people: [] })
const query = ref(''), state = ref('未完成'), loading = ref(false), error = ref('')
const ownerFilter = ref<string | null>(null)
let generation = 0
async function load() {
  const current = ++generation
  view.value = { rows: [], people: [] }; error.value = ''
  if (!props.projectId || !props.token) return
  loading.value = true
  try { const data = await readProjectOpl(props.projectId, props.token); if (generation === current) view.value = data }
  catch { if (generation === current) error.value = 'OPL问题加载失败，请重试；已选关联仍保留。' }
  finally { if (generation === current) loading.value = false }
}
watch([() => props.projectId, () => props.token], () => {
  ownerFilter.value = null
  void load()
}, { immediate: true })
const ownerKey = (username?: string) => username?.trim().toLowerCase() || ''
const people = computed(() => new Map(view.value.people.map(person => [ownerKey(person.username), person.displayName?.trim()])))
const projectCodes = computed(() => {
  const codes = new Map(view.value.subprojects?.map(project => [project.id, project.code]))
  const root = view.value.rootProject
  if (root) codes.set(root.id, root.code)
  return codes
})
const personName = (owner: string) => owner ? people.value.get(owner) || '姓名待补充' : '待分派'
const projectCode = (issue: OplIssue) => projectCodes.value.get(issue.relatedProjectId ?? view.value.rootProject?.id ?? issue.projectId) || '项目号待补充'
const candidates = computed(() => view.value.rows.filter(({ issue }) => (props.readonly || issue.status !== '已作废')
  && (!view.value.rootProject || view.value.rootProject.id === props.projectId || !issue.relatedProjectId || issue.relatedProjectId === props.projectId)))
const ownerOptions = computed(() => [...new Set(candidates.value.map(({ issue }) => ownerKey(issue.owner)))]
  .map(value => ({ value, name: personName(value) }))
  .sort((a, b) => a.name.localeCompare(b.name, 'zh-CN')))
const selectedIds = computed(() => new Set(props.modelValue))
const filtered = computed(() => {
  const keyword = query.value.trim().toLowerCase()
  return candidates.value.filter(({ issue }) => {
    const selected = selectedIds.value.has(issue.id)
    if (props.readonly) return selected
    const owner = ownerKey(issue.owner)
    if (ownerFilter.value !== null && ownerFilter.value !== owner) return false
    const matchesState = selected || !state.value || (state.value === '未完成' ? issue.status !== '已完成' : state.value === issue.status)
    return matchesState && (!keyword || `${issue.number} ${issue.description} ${personName(owner)} ${projectCode(issue)}`.toLowerCase().includes(keyword))
  })
})
const missing = computed(() => {
  const availableIds = new Set(candidates.value.map(({ issue }) => issue.id))
  return props.modelValue.filter(id => !availableIds.has(id))
})
function toggle(id: string, checked: boolean) {
  emit('update:modelValue', checked ? [...new Set([...props.modelValue, id])] : props.modelValue.filter(item => item !== id))
}
</script>

<template>
  <details class="release-opl-picker" aria-label="关联OPL问题">
    <summary>关联 OPL 问题<span>已选 {{ modelValue.length }} 项{{ readonly ? '' : ' · 选填，可多选' }}</span></summary>
    <p class="release-opl-note">每条关联问题均记录本发布包的图纸总数；发布成功后保留历史，问题仍需人工确认完成。</p>
    <div v-if="!readonly" class="release-opl-filters">
      <SearchField><input v-model="query" aria-label="搜索关联OPL问题" placeholder="编号、问题、项目号或责任人"></SearchField>
      <select v-model="state" aria-label="关联OPL问题状态"><option value="未完成">未完成</option><option value="">全部有效状态</option><option value="已完成">已完成</option></select>
      <select v-model="ownerFilter" aria-label="关联OPL问题责任人">
        <option :value="null">全部责任人</option>
        <option v-for="owner in ownerOptions" :key="owner.value" :value="owner.value">{{ owner.name }}</option>
      </select>
    </div>
    <p v-if="loading" role="status">正在加载OPL问题…</p>
    <p v-else-if="error" role="alert">{{ error }} <button type="button" class="pdm-text-action" @click="load">重试</button></p>
    <div v-else class="release-opl-rows">
      <label v-for="{ issue } in filtered" :key="issue.id" :title="issue.description">
        <input v-if="!readonly" type="checkbox" :checked="selectedIds.has(issue.id)" :disabled="disabled" :aria-label="`关联OPL ${issue.number}`" @change="toggle(issue.id, ($event.target as HTMLInputElement).checked)">
        <strong>#{{ issue.number }}</strong>
        <span class="release-opl-description">{{ issue.description }}</span>
        <small>{{ projectCode(issue) }} · {{ personName(ownerKey(issue.owner)) }} · {{ issue.status }}</small>
      </label>
      <p v-if="!filtered.length && !missing.length">暂无符合条件的OPL问题。</p>
      <label v-for="id in missing" :key="id"><input v-if="!readonly" type="checkbox" checked :disabled="disabled" aria-label="移除不可用OPL关联" @change="toggle(id, false)"><span>已关联问题当前不可用，请刷新核对。</span></label>
    </div>
  </details>
</template>

<style scoped>
.release-opl-picker{min-width:0;border:1px solid var(--pdm-border);border-radius:6px;padding:8px;background:var(--pdm-surface)}
summary{cursor:pointer;font-weight:600}summary span{margin-left:12px;font-weight:400;color:var(--pdm-muted)}
.release-opl-note { margin: 8px 0; color: var(--pdm-muted); }
.release-opl-filters { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; margin-bottom: 8px; }
.release-opl-filters > .pdm-search-field { grid-column: 1 / -1; min-width: 0; }
.release-opl-filters select {
  box-sizing: border-box; min-width: 0; height: 28px; padding: 0 8px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 999px; background: var(--pdm-surface); color: var(--pdm-text);
}
.release-opl-rows{max-height:180px;overflow:auto}.release-opl-rows label{display:flex;align-items:center;gap:8px;padding:6px 0;border-bottom:1px solid var(--pdm-border)}.release-opl-rows input{flex:0 0 14px;width:14px;height:14px;margin:0}.release-opl-rows label{cursor:pointer}.release-opl-rows .release-opl-description{min-width:0}.release-opl-description{flex:1;min-width:80px;white-space:pre-wrap;overflow-wrap:anywhere}.release-opl-rows small{color:var(--pdm-muted);max-width:40%;overflow-wrap:anywhere}
@media(max-width:600px){.release-opl-rows label{flex-wrap:wrap}.release-opl-rows small{max-width:100%;width:100%;padding-left:24px}}
</style>
