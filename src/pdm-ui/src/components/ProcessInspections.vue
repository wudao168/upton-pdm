<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { inspectionKinds, readInspectionProject, type InspectionKind, type InspectionProject, type InspectionTemplate } from '../processInspectionApi'
import { userErrorMessage } from '../userErrorMessage'
import type { ProjectSummary } from '../types'
import QualityInspectionPanel from './QualityInspectionPanel.vue'
import ProcessInspectionRecords from './ProcessInspectionRecords.vue'
import ProcessInspectionTemplates from './ProcessInspectionTemplates.vue'

const props = defineProps<{
  projectId: string
  projects: ProjectSummary[]
  token: string
  active: boolean
  writable: Record<InspectionKind, string[]>
  refreshVersion: number
}>()
const files = defineModel<boolean>('files', { required: true })
const emit = defineEmits<{ saved: []; openIssue: [projectId: string, issueId: string] }>()
const readable = computed(() => props.projects.filter(p => p.canReadContent))
const filter = ref('')
const selected = computed(() => readable.value.filter(p => !filter.value || p.id === filter.value))
const context = computed(() => JSON.stringify([props.projectId, props.token, readable.value.map(p => [p.id, p.effectiveProjectPermissions])]))
const data = ref<Record<string, InspectionProject>>({})
const records = computed(() => selected.value.flatMap(project => data.value[project.id]?.records ?? []))
const manageable = computed(() => selected.value.filter(p => data.value[p.id]?.canManage))
const busy = ref(false)
const error = ref('')
const editKind = ref<InspectionKind>()
const revision = ref(0)
function refresh() {
  if (files.value) emit('saved')
  else revision.value++
}
function savedTemplate(projectId: string, template: InspectionTemplate) {
  const list = data.value[projectId]?.templates
  if (!list) return
  const index = list.findIndex(t => t.id === template.id)
  if (index < 0) list.push(template)
  else list[index] = template
}

watch(context, () => { filter.value = ''; data.value = {}; editKind.value = undefined; error.value = '' })
watch([context, () => props.active && !files.value, revision], async ([, active], _, onCleanup) => {
  let current = true
  onCleanup(() => { current = false })
  if (!active || !props.token) return
  const token = props.token
  const queue = [...readable.value]
  const next: Record<string, InspectionProject> = {}
  const failures: string[] = []
  busy.value = true
  error.value = ''
  // 两栏共享同一份项目快照，子项目多时限制同时发出的请求数。
  async function worker() {
    while (current && queue.length) {
      const project = queue.shift()!
      try { next[project.id] = await readInspectionProject(project.id, token) }
      catch (e) { failures.push(`${project.code} · ${userErrorMessage(e instanceof Error ? e.message : '读取过程检验失败，请重试。')}`) }
    }
  }
  await Promise.all(Array.from({ length: Math.min(queue.length, 4) }, worker))
  if (!current) return
  data.value = next
  error.value = failures.join('；')
  busy.value = false
}, { immediate: true })
</script>

<template>
  <div class="quality-manager__sections process-inspections">
    <div class="process-controls">
      <nav class="pdm-tabs" role="tablist" aria-label="过程检验记录类型">
        <button role="tab" :aria-selected="!files" :class="{ 'is-active': !files }" @click="files = false">现场记录</button>
        <button role="tab" :aria-selected="files" :class="{ 'is-active': files }" @click="files = true">检验资料</button>
      </nav>
      <select v-if="readable.length > 1" v-model="filter" aria-label="筛选检验项目">
        <option value="">主项目及子项目</option>
        <option v-for="p in readable" :key="p.id" :value="p.id">{{ p.code }} · {{ p.name }}</option>
      </select>
      <button type="button" class="pdm-secondary-action" :disabled="!files && busy" @click="refresh">刷新</button>
      <span v-if="!files && error" role="alert">{{ error }}</span>
    </div>
    <QualityInspectionPanel v-for="(name, kind) in inspectionKinds" :key="kind" :kind="kind" :projects="selected" :project-id="projectId"
      :active="active && files" :token="token" :can-edit="false" :writable-project-ids="writable[kind]" :refresh-version="refreshVersion" @saved="emit('saved')">
      <template v-if="!files" #actions>
        <button v-if="manageable.length" type="button" class="pdm-secondary-action" :aria-label="name + '模板管理'" :disabled="busy" @click="editKind = kind">模板管理</button>
      </template>
      <template v-if="!files" #onsite>
        <ProcessInspectionRecords :kind="kind" :token="token" :projects="selected" :records="records" :loading="busy" :incomplete="!!error"
          @open-issue="(id, issueId) => emit('openIssue', id, issueId)" />
      </template>
    </QualityInspectionPanel>
    <ProcessInspectionTemplates v-if="editKind && manageable.length" :kind="editKind" :project-id="projectId" :projects="manageable" :data="data"
      :token="token" @saved="savedTemplate" @close="editKind = undefined" />
  </div>
</template>

<style scoped>
.quality-manager__sections.process-inspections { grid-template-rows: auto repeat(2, minmax(0, 1fr)); min-width: 0; }
.process-controls { display: flex; align-items: center; flex-wrap: wrap; gap: var(--pdm-control-gap); padding-block: 2px; }
.process-controls select { width: 190px; max-width: 100%; }
.process-controls [role="alert"] { color: var(--pdm-danger); max-height: 3em; overflow: auto; }
</style>
