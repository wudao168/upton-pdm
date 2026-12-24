<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import UserSelect from './UserSelect'
import { PdmApiError } from '../api'
import { useProjectStaffingDirectory } from '../composables/useProjectStaffingDirectory'
import { canAssignChildProjectManager, canChangeProjectManager, canManageMainProjectStaffing, staffingChangeError, companyStaffingOptions } from '../projectStaffing'
import type { MainProjectStaffingInput, OrganizationDirectory, ProjectSummary } from '../types'
const props = defineProps<{ directory: OrganizationDirectory; projects?: ProjectSummary[]; token?: string; currentUsername: string; administrator: boolean; onSave: (id: string, input: MainProjectStaffingInput) => Promise<ProjectSummary>; onSaveChild?: (id: string, username: string) => Promise<ProjectSummary> }>()
const openedProject = ref<ProjectSummary | null>(null)
const project = computed(() => props.projects
  ? props.projects.find(item => item.id === openedProject.value?.id) ?? null : openedProject.value)
const isChild = computed(() => Boolean(project.value?.parentProjectId))
function canConfigure(value: ProjectSummary) {
  return value.parentProjectId ? Boolean(props.onSaveChild && canAssignChildProjectManager(value)) : canManageMainProjectStaffing(value)
}
const canStaff = computed(() => !!project.value && canConfigure(project.value))
const open = ref(false), saving = ref(false), error = ref('')
const collaborativeOnly = ref(false)
const form = reactive<MainProjectStaffingInput>({ primaryProjectManager: '', collaborativeProjectManagers: [], designLeads: [] })
const { directory, directoryReady, directoryLoading, directoryError, refreshDirectory } = useProjectStaffingDirectory(open, () => props.token, () => props.directory)
const candidates = computed(() => companyStaffingOptions(directory.value, project.value?.organizationId, project.value?.executionUnitId))
const canChangeManager = computed(() => canChangeProjectManager(props.currentUsername, project.value))
const collaboratorCandidates = computed(() => candidates.value.filter(user => user.username.toLowerCase() !== form.primaryProjectManager.toLowerCase()))
async function configure(value: ProjectSummary, editCollaborativeManagers = false) {
  if (saving.value || !canConfigure(value)) return
  openedProject.value = value
  collaborativeOnly.value = !value.parentProjectId && editCollaborativeManagers && Boolean(value.primaryProjectManager)
  const designLeads = value.designLeads?.length ? value.designLeads : value.designLead ? [value.designLead] : []
  Object.assign(form, { primaryProjectManager: value.primaryProjectManager ?? '', collaborativeProjectManagers: [...(value.collaborativeProjectManagers ?? [])], designLeads: [...designLeads] })
  error.value = ''; open.value = true
  await refreshDirectory()
}
async function save() {
  if (!project.value || !canStaff.value || !directoryReady.value || saving.value) return
  if (!form.primaryProjectManager) { error.value = isChild.value ? '请选择子项目负责人。' : '请选择项目经理，主设计可稍后分配。'; return }
  const activeAccounts = new Set(candidates.value.map(user => user.username.toLowerCase()))
  if (!activeAccounts.has(form.primaryProjectManager.toLowerCase())) {
    error.value = isChild.value || canChangeManager.value ? '请选择项目所属公司内的启用负责人。' : '现任项目经理的公司或账号状态已变化，请联系有更换权限的人员处理。'
    return
  }
  if (!isChild.value) {
    const unavailable = staffingChangeError(props.currentUsername, project.value, form.primaryProjectManager)
    if (unavailable) { error.value = unavailable; return }
    if (form.collaborativeProjectManagers.some(username => !activeAccounts.has(username.toLowerCase()))) {
      error.value = '协同项目经理须为项目所属公司的启用人员，请重新选择。'
      return
    }
    if (form.designLeads.some(username => !activeAccounts.has(username.toLowerCase()))) {
      error.value = collaborativeOnly.value
        ? '已选主设计的公司或账号状态已变化，请打开完整的人员分配更新。'
        : '主设计须为项目所属公司的启用人员，请重新选择。'
      return
    }
  }
  saving.value = true; error.value = ''
  try {
    if (isChild.value && props.onSaveChild) await props.onSaveChild(project.value.id, form.primaryProjectManager)
    else await props.onSave(project.value.id, { ...form, collaborativeProjectManagers: [...form.collaborativeProjectManagers], designLeads: [...form.designLeads] })
    open.value = false
  }
  catch (cause) { error.value = cause instanceof PdmApiError ? cause.message : '项目人员分配保存失败，请稍后重试。' }
  finally { saving.value = false }
}
defineExpose({ configure })
</script>
<template>
  <el-dialog v-model="open" :title="isChild ? '分配子项目负责人' : collaborativeOnly ? '分配协同项目经理' : '分配项目经理与主设计'" width="560px" append-to-body :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
    <p>{{ project?.code }} · {{ project?.name }}</p>
    <p v-if="directoryLoading" role="status">正在刷新人员名单…</p>
    <div v-else-if="directoryError">
      <p role="alert">{{ directoryError }}</p>
      <el-button @click="refreshDirectory">重试</el-button>
    </div>
    <p v-else-if="!canStaff" role="alert">该项目的人员配置权限已变化，请关闭并刷新。</p>
    <form v-else-if="directoryReady" class="pdm-project-form" @submit.prevent="save">
      <label v-if="!collaborativeOnly" :class="{ 'is-wide': isChild }">{{ isChild ? '子项目负责人' : '项目经理' }}<UserSelect v-model="form.primaryProjectManager" :aria-label="isChild ? '子项目负责人' : '项目经理'" :disabled="saving || (!isChild && !canChangeManager)"><el-option v-for="user in candidates" :key="user.username" :value="user.username" :label="user.label" /></UserSelect></label>
      <label v-if="!isChild" :class="{ 'is-wide': collaborativeOnly }">协同项目经理<UserSelect v-model="form.collaborativeProjectManagers" aria-label="协同项目经理" multiple clearable :disabled="saving"><el-option v-for="user in collaboratorCandidates" :key="user.username" :value="user.username" :label="user.label" /></UserSelect></label>
      <label v-if="!isChild && !collaborativeOnly">主设计<UserSelect v-model="form.designLeads" aria-label="主设计" multiple clearable :disabled="saving"><el-option v-for="user in candidates" :key="user.username" :value="user.username" :label="user.label" /></UserSelect></label>
      <p v-if="!candidates.length" class="is-wide">项目所属公司暂无可分配的启用人员。</p>
      <p v-else-if="!isChild && !collaborativeOnly && !canChangeManager" class="is-wide">当前可维护协同项目经理和主设计。转交本人职责需转让权限，更换他人需公司或所管理执行单位范围授权。</p>
      <p v-if="error" class="is-wide" role="alert">{{ error }}</p>
    </form>
    <template #footer><el-button :disabled="saving" @click="open = false">取消</el-button><el-button type="primary" :loading="saving" :disabled="!directoryReady || !canStaff" @click="save">保存</el-button></template>
  </el-dialog>
</template>
