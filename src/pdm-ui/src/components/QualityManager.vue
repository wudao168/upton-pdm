<script setup lang="ts">
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable } = useProjectCenterAccess()
import { computed, ref, watch } from 'vue'
import ValidationPlanManager from './ValidationPlanManager.vue'
import QualityInspectionPanel from './QualityInspectionPanel.vue'
import ProcessInspections from './ProcessInspections.vue'
import ProjectFileForms from './ProjectFileForms.vue'
import ProjectQualityIssues from './ProjectQualityIssues.vue'
import { readQualityUploadAccess } from '../api'
import { ElMessage } from '../statusMessage'
import type { ProjectSummary } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ projectId: string; projectCode: string; projectName: string; projects: ProjectSummary[]; token: string; currentUsername: string; currentDisplayName: string; canEdit: boolean; canManageCatalog: boolean; canDecideApproval?: boolean; requestedQualityAcceptance?: boolean; requestedProjectId?: string; requestedSection?: string; formPermissions?: readonly string[]; showCompanyReviewEntry?: boolean; companyReviewRevision?: number; canGrr?: boolean }>()
const emit = defineEmits<{ requestHandled: []; locateArchive: [folderId: string, fileId: string]; openIssue: [projectId: string, issueId: string]; openCompanyReview: [] }>()
const inspectionRevision = ref(0)
const processFiles = ref(false)
const activeDetail = ref('')
const activeTab = ref('quality')
const visitedTabs = ref(new Set<string>())
watch(activeTab, tab => visitedTabs.value.add(tab), { immediate: true })
const qualityTabs = computed(() => [
  { key: 'quality', label: '质量检验' }, { key: 'process', label: '过程检验' }, { key: 'customer', label: '预/终验收' },
  ...(props.formPermissions?.includes('project.quality.view') ? [{ key: 'issues', label: '质量问题' }] : []),
])
const access = ref<Record<string, string[]>>({})
let accessGeneration = 0
function writableIds(kind: string) { if (!projectWritable.value) return []; return familyProjects.value.filter(x => access.value[x.id]?.includes(kind)).map(x => x.id) }
const canEditValidation = computed(() => projectWritable.value && props.canEdit)
const canEditQuality = computed(() => projectWritable.value && (access.value[props.projectId]?.includes('quality') ?? false))
watch([() => props.requestedProjectId, () => props.requestedSection], ([id]) => { if (id) activeTab.value = props.requestedSection || 'quality' }, { immediate: true })
function selectTab(tab: string) { activeTab.value = tab }

const familyProjects = computed(() => {
  let root = props.projects.find(x => x.id === props.projectId)
  const seen = new Set<string>()
  while (root?.parentProjectId && !seen.has(root.id)) {
    seen.add(root.id)
    root = props.projects.find(x => x.id === root?.parentProjectId) ?? root
  }
  const ids = new Set([root?.id ?? props.projectId])
  let changed = true
  while (changed) {
    changed = false
    for (const project of props.projects) if (project.parentProjectId && ids.has(project.parentProjectId) && !ids.has(project.id)) { ids.add(project.id); changed = true }
  }
  return props.projects.filter(x => ids.has(x.id))
})
const readableProjectIds = computed(() => familyProjects.value.filter(project => project.canReadContent).map(project => project.id))
const accessScope = computed(() => JSON.stringify([props.token, readableProjectIds.value]))
const requiredAccessIds = computed(() => {
  if (!projectWritable.value || !props.token) return []
  if (activeTab.value === 'quality') return readableProjectIds.value.filter(id => id === props.projectId)
  return (activeTab.value === 'process' && processFiles.value) || activeTab.value === 'customer' ? readableProjectIds.value : []
})
watch([accessScope, () => requiredAccessIds.value.join('|')], async ([scope], [previousScope]) => {
  const generation = ++accessGeneration
  if (scope !== previousScope) access.value = {}
  const missing = requiredAccessIds.value.filter(id => !Object.hasOwn(access.value, id))
  const token = props.token
  const results = await Promise.allSettled(missing.map(async id => [id, await readQualityUploadAccess(id, token)] as const))
  if (generation !== accessGeneration) return
  for (const result of results) {
    if (result.status === 'fulfilled') access.value[result.value[0]] = result.value[1]
  }
  const failure = results.find(result => result.status === 'rejected')
  if (failure) ElMessage.error(userErrorMessage(failure.reason instanceof Error ? failure.reason.message : '上传权限加载失败，请重试。'))
}, { immediate: true })
function changeView(section: string, view: string) { activeDetail.value = view === 'detail' ? section : '' }
</script>

<template>
  <div class="quality-manager" :class="{ 'has-detail': activeTab === 'quality' && activeDetail }" aria-label="项目质量">
    <nav class="quality-manager__tabs pdm-project-subtabs pdm-segmented" aria-label="质量分类" role="tablist">
      <button v-for="tab in qualityTabs" :key="tab.key" type="button" :class="{ 'is-active': activeTab === tab.key }" :aria-pressed="activeTab === tab.key" role="tab" :aria-selected="activeTab === tab.key" @click="selectTab(tab.key)">{{ tab.label }}</button>
    </nav>
    <ProjectQualityIssues :show-company-review-entry="showCompanyReviewEntry" :company-review-revision="companyReviewRevision" @open-company-review="emit('openCompanyReview')" v-if="activeTab === 'issues' && formPermissions?.includes('project.quality.view')" :key="projectId" :project-id="projectId" :token="token" @open-issue="(id, issueId) => emit('openIssue', id, issueId)" />
    <div v-show="activeTab === 'quality'" class="quality-manager__sections">
      <ValidationPlanManager v-show="!activeDetail || activeDetail === 'validation'" v-bind="props" :can-edit="canEditValidation" :requested-project-id="requestedQualityAcceptance ? undefined : requestedProjectId" class="quality-manager__plan" @view-changed="changeView('validation', $event)" @request-handled="emit('requestHandled')" />
      <ValidationPlanManager v-show="!activeDetail || activeDetail === 'acceptance'" v-bind="props" :can-edit="canEditQuality" :requested-project-id="requestedQualityAcceptance ? requestedProjectId : undefined" quality-acceptance class="quality-manager__plan" @view-changed="changeView('acceptance', $event)" @request-handled="emit('requestHandled')" />
    </div>
    <ProcessInspections v-if="visitedTabs.has('process')" v-show="activeTab === 'process'" v-model:files="processFiles"
      :active="activeTab === 'process'" :projects="familyProjects" :project-id="projectId" :token="token"
      :writable="{ incoming: writableIds('incoming'), assembly: writableIds('assembly') }"
      :refresh-version="inspectionRevision" @saved="inspectionRevision++" @open-issue="(id, issueId) => emit('openIssue', id, issueId)" />
    <div v-if="visitedTabs.has('customer')" v-show="activeTab === 'customer'" class="quality-manager__sections">
      <QualityInspectionPanel v-for="kind in ['preAcceptance', 'finalAcceptance'] as const" :key="kind" :kind="kind" :active="activeTab === 'customer'" :projects="familyProjects" :project-id="projectId" :token="token" :can-edit="canEdit" :writable-project-ids="writableIds(kind)" :refresh-version="inspectionRevision" @saved="inspectionRevision++">
        <template #actions>
          <ProjectFileForms v-if="activeTab === 'customer' && formPermissions?.length" :project-id="projectId" :token="token" :permissions="formPermissions"
            :only-kind="kind === 'preAcceptance' ? 'pre-acceptance' : 'final-acceptance'" show-archive-link @archived="(folderId, fileId) => emit('locateArchive', folderId, fileId)" />
        </template>
      </QualityInspectionPanel>
    </div>
  </div>
</template>

<style scoped>
.quality-manager :deep(.quality-inspection){gap:12px}
.quality-manager :deep(.quality-section__toolbar){height:32px;min-height:32px;flex-shrink:0;display:flex;align-items:center;justify-content:space-between;gap:12px}
.quality-manager :deep(.quality-section__heading){display:flex;align-items:center;justify-content:flex-start;gap:12px;flex:1;min-width:0}
.quality-manager :deep(.quality-section__heading h2){display:flex;align-items:center;gap:7px;flex-shrink:0;margin:0;font-size:var(--pdm-font-size-heading);white-space:nowrap}
.quality-manager :deep(.quality-section__heading p){margin:0;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--pdm-muted);font-size:12px}
.quality-manager :deep(.quality-section__actions){flex-shrink:0}
.quality-manager :deep(.quality-section__toolbar .validation-plan__actions>button){box-sizing:border-box;width:80px;min-width:80px;max-width:80px;height:30px;min-height:30px;flex:0 0 80px;padding:0;white-space:nowrap}
.quality-manager :deep(.quality-inspection__footer),.quality-manager :deep(.validation-plan__footer){font-size:11px;line-height:16px;min-height:16px;flex-shrink:0}

.quality-manager{display:flex;flex-direction:column;gap:var(--pdm-container-gap);flex:1;min-height:0;overflow:hidden}.quality-manager__sections{display:grid;grid-template-rows:repeat(2,minmax(0,1fr));gap:var(--pdm-container-gap);flex:1;min-height:0}.quality-manager__plan{min-height:0;overflow:hidden}.quality-manager.has-detail .quality-manager__sections{display:flex;flex-direction:column}.quality-manager.has-detail .quality-manager__plan{flex:1}.quality-manager :deep(.validation-plan-summary__table){min-width:980px}.quality-manager :deep(.validation-plan__toolbar),.quality-manager :deep(.validation-plan__footer){flex-shrink:0}.quality-manager :deep(.validation-plan__empty){padding:12px}
@media(max-width:900px){.quality-manager{overflow:auto}.quality-manager__sections{flex:none;min-height:600px}}
</style>
