<script setup lang="ts">
import { projectEquipmentPersonnelRoles, projectPhasePersonnelRoles, projectTeamEngineeringRoles } from '../projectPersonnelRoles'
import UserSelect from './UserSelect'
import { computed, nextTick, reactive, ref } from 'vue'
import { clearGlobalStatus, ElMessage } from '../statusMessage'
import { getProjectPositionMembers, updateProjectPositionMembers, PdmApiError } from '../api'
import { useProjectStaffingDirectory } from '../composables/useProjectStaffingDirectory'
import type { MainProjectStaffingInput, OrganizationDirectory, ProjectPhaseOwners, ProjectPhaseOwnerUpdateScope, ProjectPositionDefinition, ProjectSummary } from '../types'
import { canAssignProjectDesigners, canChangeProjectManager, canEditCustomProjectPositions, canManageMainProjectStaffing, canManageProjectPhaseOwners, staffingChangeError, companyStaffingOptions } from '../projectStaffing'
import { useUserDisplayName } from '../userDisplay'

const props = defineProps<{
  token?: string
  administrator?: boolean
  projects?: ProjectSummary[]
  selectedProject?: ProjectSummary
  currentUsername: string; root: ProjectSummary; directory: OrganizationDirectory; canMaintainTeam: boolean
  commercialStaff: { salesPeople: string; presalesPeople: string }; canEditCommercial: boolean
  onSaveCommercial: (value: { salesPeople: string; presalesPeople: string }) => Promise<boolean | undefined>
  onUpdateMainStaffing: (id: string, input: MainProjectStaffingInput) => Promise<ProjectSummary>
  onUpdateDesigners: (id: string, users: string[]) => Promise<ProjectSummary>
  onUpdatePhaseOwners: (id: string, owners: ProjectPhaseOwners, scope?: ProjectPhaseOwnerUpdateScope) => Promise<ProjectSummary>
}>()
const emit = defineEmits<{ positionsUpdated: [project: ProjectSummary]; phaseOwnersUpdated: [project: ProjectSummary] }>()
const open = ref(false)
const openedTarget = ref<ProjectSummary | null>(null)
const currentProjects = computed(() => props.projects && new Map(props.projects.map(project => [project.id, project])))
const currentProject = (project: ProjectSummary) => currentProjects.value ? currentProjects.value.get(project.id) : project
const target = computed(() => openedTarget.value ? currentProject(openedTarget.value) : null)
const position = ref<keyof ProjectPhaseOwners | null>(null)
const openedTeamProjectId = ref('')
const selectedProject = computed(() => props.selectedProject ?? props.root)
const teamProject = computed(() => selectedProject.value.id === openedTeamProjectId.value ? currentProject(selectedProject.value) : undefined)
const allowCustomPositions = computed(() => !!teamProject.value && canEditCustomProjectPositions(teamProject.value))
const showRootTeam = computed(() => props.canMaintainTeam || teamProject.value?.id === props.root.id)
const batch = ref(false)
const batchMode = ref<'replace' | 'clear'>('replace')
const batchClearing = computed(() => batch.value && batchMode.value === 'clear')
type BatchRole = 'designers' | keyof ProjectPhaseOwners
const batchProjects = ref<ProjectSummary[]>([])
const batchTotal = ref(0)
const batchOriginal = ref<Partial<Record<BatchRole, string[] | null>>>({})
const batchMismatches = ref<Partial<Record<BatchRole, { id: string; code: string; name: string; members: string[] }[]>>>({})
const openBatchPicker = ref<BatchRole>()
const displayName = useUserDisplayName()
const batchSelections = ref<Partial<Record<BatchRole, string[]>>>({})
const batchClearRoles = ref<BatchRole[]>([])
const batchDesignersSavedFor = ref<string>()
function allowedForBatch(check: (project: ProjectSummary) => boolean, completedId?: string) {
  return batchProjects.value.every(item => {
    if (item.id === completedId) return true
    const project = currentProject(item)
    return !!project && check(project)
  })
}
const batchAllowsOwners = computed(() => allowedForBatch(canManageProjectPhaseOwners))
const batchAllowsDesigners = computed(() => allowedForBatch(canAssignProjectDesigners))
const batchCompleted = computed(() => batchTotal.value - batchProjects.value.length)
const batchLocked = computed(() => batchCompleted.value > 0 || !!batchDesignersSavedFor.value)
const accessChanged = computed(() => batch.value
  ? (!batchLocked.value && !batchAllowsDesigners.value && !batchAllowsOwners.value)
    || (batchUpdates.value.designers !== undefined && !allowedForBatch(canAssignProjectDesigners, batchDesignersSavedFor.value))
    || (batchUpdates.value.hasOwners && !batchAllowsOwners.value)
  : openedTarget.value ? !target.value || (position.value ? !canManageProjectPhaseOwners(target.value) : !canAssignProjectDesigners(target.value))
    : !teamProject.value || (!props.canMaintainTeam && !allowCustomPositions.value))
const saving = ref(false)
const error = ref('')
const customPositions = ref<ProjectPositionDefinition[]>([])
const customMembers = ref<Record<string, string[]>>({})
const originalMembers = ref('')
const positionsLoading = ref(false)
let positionGeneration = 0
const { directory, directoryReady, directoryLoading, directoryError, refreshDirectory } = useProjectStaffingDirectory(open, () => props.token, () => props.directory)
const staffing = reactive<MainProjectStaffingInput>({ primaryProjectManager: '', collaborativeProjectManagers: [], designLeads: [] })
const originalStaffing = ref('')
const commercial = reactive({ salesPeople: [] as string[], presalesPeople: [] as string[] })
function commercialUsers(value: string) { return value.split('、').filter(Boolean).map(name => directory.value.users.find(user => user.username === name || user.displayName === name)?.username ?? name) }
const engineers = ref<string[]>([])
const originalEngineers = ref('[]')
const phases = reactive<Partial<Record<keyof ProjectPhaseOwners, string[]>>>({})
const definitions = projectPhasePersonnelRoles
const otherTeamPhaseRoles = definitions.filter(role => !('teamEngineering' in role))
const batchRoles = computed<Array<{ key: BatchRole; label: string }>>(() => [
  ...(batchAllowsDesigners.value ? [{ key: 'designers' as const, label: '设计人员' }] : []),
  ...(batchAllowsOwners.value ? projectEquipmentPersonnelRoles : []),
])
function readBatchMembers(project: ProjectSummary, key: BatchRole) {
  const members = key === 'designers' ? project.designers : (project.phaseOwners?.[key] ?? '').split('、')
  return members.map(username => username.trim()).filter(Boolean)
}
function sameMembers(left: string[], right: string[]) {
  const ids = (members: string[]) => new Set(members.map(username => username.toLowerCase()))
  const expected = ids(left)
  const actual = ids(right)
  return expected.size === actual.size && [...expected].every(username => actual.has(username))
}
const batchUpdates = computed(() => {
  const members = (key: BatchRole) => {
    const original = batchOriginal.value[key]
    if (batchClearing.value)
      return batchClearRoles.value.includes(key) && (original === null || original?.length) ? [] : undefined
    const selected = batchSelections.value[key] ?? []
    if (original === null) return selected.length ? selected : undefined
    return sameMembers(original ?? [], selected) ? undefined : selected
  }
  const owners: ProjectPhaseOwners = {}
  for (const { key } of projectEquipmentPersonnelRoles) {
    const selected = members(key)
    if (selected) owners[key] = selected.join('、')
  }
  return { designers: members('designers'), owners, hasOwners: Object.keys(owners).length > 0 }
})
const willClearBatchMembers = computed(() => batchUpdates.value.designers?.length === 0 ||
  Object.values(batchUpdates.value.owners).includes(''))
const allowMainStaffing = computed(() => canManageMainProjectStaffing(props.root))
const allowRootDesigners = computed(() => canAssignProjectDesigners(props.root))
const allowRootPhaseOwners = computed(() => canManageProjectPhaseOwners(props.root))
const engineeringCandidates = computed(() => companyStaffingOptions(directory.value, props.root.organizationId, props.root.executionUnitId))
const companyUsers = computed(() => {
  const units = new Set(directory.value.units.filter(unit => unit.organizationId === props.root.organizationId && unit.isActive).map(unit => unit.id))
  const members = new Set(directory.value.memberships.filter(item => units.has(item.unitId)).map(item => item.username))
  return directory.value.users.filter(user => user.isActive && members.has(user.username))
})
function phaseCandidates(key: keyof ProjectPhaseOwners | 'designers') {
  if (key === 'designers' || definitions.some(role => role.key === key && 'companyAccount' in role)) return engineeringCandidates.value
  return companyUsers.value.map(user => ({ ...user, label: user.displayName }))
}
const positionCandidates = computed(() => {
  if (!position.value) return []
  const candidates = phaseCandidates(position.value)
  const selected = position.value ? phases[position.value] ?? [] : []
  const usernames = new Set(candidates.map(user => user.username.toLowerCase()))
  const historical = new Set(selected.map(username => username.toLowerCase()).filter(username => !usernames.has(username)))
  return [...candidates.map(user => ({ ...user, disabled: false })), ...directory.value.users.filter(user => historical.has(user.username.toLowerCase()))
    .map(user => ({ ...user, label: user.displayName, disabled: true }))]
})

async function refreshCandidates() {
  const generation = positionGeneration
  if (!await refreshDirectory() || generation !== positionGeneration || !open.value || target.value) return
  if (teamProject.value?.id === props.root.id && allowRootPhaseOwners.value && !phases.Acceptance?.length) {
    const qualityUnits = new Set(directory.value.units.filter(unit => unit.isActive && unit.organizationId === props.root.organizationId && /质量部|品质部|质检部/.test(unit.name)).map(unit => unit.id))
    const activeUsers = new Set(companyUsers.value.map(user => user.username))
    phases.Acceptance = [...new Set(directory.value.managers.filter(item => qualityUnits.has(item.unitId)).flatMap(item => [item.primaryManager, ...item.collaborativeManagers]).filter(user => activeUsers.has(user)))]
  }
  commercial.salesPeople = commercialUsers(props.commercialStaff.salesPeople)
  commercial.presalesPeople = commercialUsers(props.commercialStaff.presalesPeople)
}

async function configure(project?: ProjectSummary, phase?: keyof ProjectPhaseOwners) {
  if (saving.value) return
  const assignedProject = project ? undefined : currentProject(selectedProject.value)
  if (!project && (!assignedProject || (!props.canMaintainTeam && !canEditCustomProjectPositions(assignedProject)))) return
  if (project && !(phase ? canManageProjectPhaseOwners(project) : canAssignProjectDesigners(project))) return
  clearGlobalStatus()
  batch.value = false
  openedTeamProjectId.value = assignedProject?.id ?? ''
  openedTarget.value = project ?? null
  position.value = phase ?? null
  error.value = ''
  staffing.primaryProjectManager = props.root.primaryProjectManager ?? ''
  staffing.collaborativeProjectManagers = [...props.root.collaborativeProjectManagers]
  staffing.designLeads = [...(props.root.designLeads?.length ? props.root.designLeads : props.root.designLead ? [props.root.designLead] : [])]
  originalStaffing.value = JSON.stringify(staffing)
  for (const phase of definitions) phases[phase.key] = (props.root.phaseOwners?.[phase.key] ?? '').split('、').filter(Boolean)
  engineers.value = [...(project?.designers ?? props.root.designers)]
  originalEngineers.value = JSON.stringify(engineers.value)
  open.value = true
  const generation = ++positionGeneration
  positionsLoading.value = false
  const candidatesRead = refreshCandidates()
  if (project && phase) {
    phases[phase] = (project.phaseOwners?.[phase] ?? '').split('、').filter(Boolean)
    await candidatesRead
    return
  }
  customPositions.value = []
  customMembers.value = {}
  originalMembers.value = ''
  await Promise.all([candidatesRead, assignedProject ? loadPositions(assignedProject, generation) : undefined])
}

async function loadPositions(project: ProjectSummary, generation: number) {
  if (!props.token || !project.effectiveProjectPermissions?.includes('project.tab.information.view')) return
  positionsLoading.value = true
  try {
    const value = await getProjectPositionMembers(project.id, props.token)
    if (generation !== positionGeneration) return
    customPositions.value = value.positions
    customMembers.value = Object.fromEntries(value.positions.map(position => [position.key, [...(value.members[position.key] ?? [])]]))
    originalMembers.value = JSON.stringify(customMembers.value)
  } catch (cause) { if (generation === positionGeneration) error.value = cause instanceof PdmApiError ? cause.message : '读取项目岗位失败，请关闭后重试。' }
  finally { if (generation === positionGeneration) positionsLoading.value = false }
}
async function configureMany(projects: ProjectSummary[]) {
  if (saving.value || !projects.length) return
  const assignDesigners = projects.every(canAssignProjectDesigners)
  const assignOwners = projects.every(canManageProjectPhaseOwners)
  if (!assignDesigners && !assignOwners) return
  clearGlobalStatus()
  ++positionGeneration
  batch.value = true
  openedTeamProjectId.value = ''
  batchMode.value = 'replace'
  batchProjects.value = [...projects]
  batchTotal.value = projects.length
  const original: typeof batchOriginal.value = {}
  const mismatches: typeof batchMismatches.value = {}
  const selections: typeof batchSelections.value = {}
  for (const { key } of batchRoles.value) {
    const rows = projects.map(project => ({
      id: project.id, code: project.code, name: project.name, members: readBatchMembers(project, key),
    }))
    const members = rows[0]!.members
    const same = rows.every(row => sameMembers(members, row.members))
    original[key] = same ? members : null
    selections[key] = same ? [...members] : []
    if (!same) mismatches[key] = rows
  }
  batchOriginal.value = original
  batchMismatches.value = mismatches
  openBatchPicker.value = undefined
  batchSelections.value = selections
  batchClearRoles.value = []
  batchDesignersSavedFor.value = undefined
  openedTarget.value = projects[0]!
  position.value = null
  customPositions.value = []
  customMembers.value = {}
  originalMembers.value = ''
  positionsLoading.value = false
  error.value = ''
  open.value = true
  await refreshCandidates()
}
function setBatchPickerOpen(key: BatchRole, visible: boolean) {
  if (visible) openBatchPicker.value = key
  else if (openBatchPicker.value === key) openBatchPicker.value = undefined
}
function changedRootPhaseOwners() {
  const previous = props.root.phaseOwners ?? {}
  const changes = definitions.flatMap(({ key }) => {
    const value = (phases[key] ?? []).join('、')
    return value === (previous[key] ?? '') ? [] : [[key, value] as const]
  })
  return changes.length ? Object.fromEntries(changes) : undefined
}
async function saveBatch() {
  const { designers, owners } = batchUpdates.value
  while (batchProjects.value.length) {
    const item = batchProjects.value[0]!
    const project = currentProject(item)
    if (!project || accessChanged.value) throw new PdmApiError('项目分配权限已变化，请刷新后重新选择。', 403)
    if (designers && batchDesignersSavedFor.value !== item.id && !sameMembers(readBatchMembers(project, 'designers'), designers)) {
      const saved = await props.onUpdateDesigners(item.id, [...designers])
      batchDesignersSavedFor.value = item.id
      emit('positionsUpdated', saved)
    }
    const changes: ProjectPhaseOwners = {}
    for (const { key } of projectEquipmentPersonnelRoles) {
      const value = owners[key]
      if (value !== undefined && !sameMembers(readBatchMembers(project, key), value ? value.split('、') : []))
        changes[key] = value
    }
    if (Object.keys(changes).length) {
      if (!allowedForBatch(canManageProjectPhaseOwners)) throw new PdmApiError('项目分配权限已变化，请刷新后重新选择。', 403)
      emit('phaseOwnersUpdated', await props.onUpdatePhaseOwners(item.id, changes, 'selected'))
    }
    batchProjects.value.shift()
    batchDesignersSavedFor.value = undefined
  }
}

async function save() {
  if (!directoryReady.value || saving.value || positionsLoading.value || accessChanged.value) return
  if (batch.value && !batchUpdates.value.designers && !batchUpdates.value.hasOwners) {
    error.value = batchClearing.value && !batchClearRoles.value.length ? '请勾选要取消分配的岗位。' : '暂无需要保存的人员变更。'
    return
  }
  const staffingChanged = !batch.value && !openedTarget.value && showRootTeam.value && JSON.stringify(staffing) !== originalStaffing.value
  const validateStaffing = () => {
    error.value = staffingChangeError(props.currentUsername, props.root, staffing.primaryProjectManager)
    return !error.value
  }
  if (staffingChanged && !validateStaffing()) return
  if (staffingChanged && !staffing.primaryProjectManager) { error.value = '请选择项目经理，主设计可稍后分配。'; return }
  const customPositionsChanged = !position.value && originalMembers.value !== '' && JSON.stringify(customMembers.value) !== originalMembers.value
  if (customPositionsChanged && !allowCustomPositions.value) { error.value = '当前账号无权修改此项目的自定义岗位人员，请重新核对权限。'; return }
  saving.value = true
  error.value = ''
  try {
    if (batch.value) await saveBatch()
    else if (target.value && position.value) {
      const value = (phases[position.value] ?? []).join('、')
      if (canManageProjectPhaseOwners(target.value) && value !== (target.value.phaseOwners?.[position.value] ?? '')) {
        const saved = await props.onUpdatePhaseOwners(target.value.id, { [position.value]: value }, position.value)
        emit('phaseOwnersUpdated', saved)
      }
    }
    else if (target.value) {
      if (canAssignProjectDesigners(target.value) && JSON.stringify(engineers.value) !== originalEngineers.value) {
        const saved = await props.onUpdateDesigners(target.value.id, [...engineers.value])
        originalEngineers.value = JSON.stringify(engineers.value)
        emit('positionsUpdated', saved)
      }
    }
    else if (showRootTeam.value) {
      const value = { salesPeople: commercial.salesPeople.join('、'), presalesPeople: commercial.presalesPeople.join('、') }
      if (props.canEditCommercial && (value.salesPeople !== props.commercialStaff.salesPeople || value.presalesPeople !== props.commercialStaff.presalesPeople)) {
        if (!await props.onSaveCommercial(value)) { error.value = '销售经理、售前工程师保存失败，请检查客户信息提示。'; return }
      }
      if (staffingChanged) {
        if (!validateStaffing()) return
        await props.onUpdateMainStaffing(props.root.id, { ...staffing, collaborativeProjectManagers: [...staffing.collaborativeProjectManagers], designLeads: [...staffing.designLeads] })
        originalStaffing.value = JSON.stringify(staffing)
      }
      if (allowRootDesigners.value && JSON.stringify(engineers.value) !== originalEngineers.value) {
        const saved = await props.onUpdateDesigners(props.root.id, [...engineers.value])
        originalEngineers.value = JSON.stringify(engineers.value)
        emit('positionsUpdated', saved)
      }
      const owners = allowRootPhaseOwners.value ? changedRootPhaseOwners() : undefined
      if (owners) emit('phaseOwnersUpdated', await props.onUpdatePhaseOwners(props.root.id, owners, 'selected'))
    }
    if (customPositionsChanged && (accessChanged.value || !allowCustomPositions.value)) {
      error.value = '自定义岗位权限已变化，请刷新后重新确认。'
      return
    }
    if (customPositionsChanged && teamProject.value && props.token)
      emit('positionsUpdated', await updateProjectPositionMembers(teamProject.value.id, customMembers.value, props.token))
    open.value = false
    await nextTick()
    ElMessage.success(batch.value ? `已完成 ${batchTotal.value} 个项目的人员分配` : '人员分配已保存')
  } catch (cause) {
    const message = cause instanceof PdmApiError ? cause.message : '人员分配保存失败，请检查网络后重试。'
    error.value = batch.value ? `已保存 ${batchCompleted.value} 个项目，剩余 ${batchProjects.value.length} 个项目待完成（从 ${batchProjects.value[0]?.code} 开始）。${batchDesignersSavedFor.value ? '当前项目的设计人员已保存。' : ''}${message}` : message
  }
  finally { saving.value = false }
}
defineExpose({ configure, configureMany })
</script>

<template>
  <el-dialog v-model="open" :title="batch ? `批量分配人员 · ${batchTotal} 个项目` : target ? `分配${position ? definitions.find(item => item.key === position)?.label : '设计人员'} · ${target.code}` : '分配项目团队'" width="560px" append-to-body :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
    <p v-if="openedTeamProjectId && openedTeamProjectId !== selectedProject.id" role="alert">当前选中的项目已变化，请关闭后重新分配。</p>
    <p v-else-if="accessChanged" role="alert">项目人员分配权限已变化，请关闭并刷新。</p>
    <p v-else-if="directoryLoading" role="status">正在刷新人员名单…</p>
    <div v-else-if="directoryError">
      <p role="alert">{{ directoryError }}</p>
      <el-button @click="refreshCandidates">重试</el-button>
    </div>
    <div v-else-if="directoryReady" class="personnel-assignment">
      <template v-if="batch">
        <div class="personnel-assignment__batch-summary"><p>待处理项目：{{ batchProjects.map(item => item.code).join('、') || '全部已完成' }}</p><p v-if="saving || batchLocked" role="status">已保存 {{ batchCompleted }} / {{ batchTotal }} 个项目</p></div>
        <div class="batch-actions" role="radiogroup" aria-label="批量操作" @change="error = ''">
          <label><input v-model="batchMode" type="radio" value="replace" :disabled="saving || batchLocked" />分配／修改</label>
          <label><input v-model="batchMode" type="radio" value="clear" :disabled="saving || batchLocked" />取消分配</label>
        </div>
        <template v-if="batchClearing">
          <small>勾选的岗位将在所选项目中清空人员。</small>
          <div class="batch-clear-roles" role="group" aria-label="待清空的岗位" @change="error = ''">
            <label v-for="role in batchRoles" :key="role.key">
              <input v-model="batchClearRoles" type="checkbox" :value="role.key" :disabled="saving || batchLocked" />{{ role.label }}
            </label>
          </div>
        </template>
        <template v-else>
          <small>仅保存有变更的岗位。为「人员不一致」的岗位选人后，将统一所选项目的人员。</small>
          <label v-for="role in batchRoles" :key="role.key">
            {{ role.label }}
            <el-tooltip :disabled="!batchMismatches[role.key] || !!batchSelections[role.key]?.length || openBatchPicker === role.key"
              :trigger="['hover', 'focus']" :show-after="200" :persistent="false" effect="light" placement="top-start">
              <template #content>
                <dl class="personnel-assignment__comparison" :aria-label="role.label + '各项目分配情况'">
                  <div v-for="item in batchMismatches[role.key]" :key="item.id">
                    <dt>{{ item.code }}<template v-if="item.name"> · {{ item.name }}</template></dt>
                    <dd>{{ item.members.length ? item.members.map(name => displayName(name)).join('、') : '未分配' }}</dd>
                  </div>
                </dl>
              </template>
              <UserSelect v-model="batchSelections[role.key]" :aria-label="role.label"
                :placeholder="batchMismatches[role.key] ? '人员不一致' : '请选择人员'" multiple filterable clearable
                :disabled="saving || batchLocked" @visible-change="setBatchPickerOpen(role.key, $event)" @update:model-value="error = ''">
                <el-option v-for="user in phaseCandidates(role.key)"
                  :key="user.username" :label="user.label" :value="user.username" />
              </UserSelect>
            </el-tooltip>
          </label>
          <small v-if="willClearBatchMembers">保存后将清空已移除全部人员的岗位。</small>
        </template>
      </template>
      <label v-else-if="position">{{ definitions.find(item => item.key === position)?.label }}<UserSelect v-model="phases[position]" :aria-label="definitions.find(item => item.key === position)?.label" multiple filterable clearable :disabled="saving"><el-option v-for="user in positionCandidates" :key="user.username" :label="user.label" :value="user.username" :disabled="user.disabled" /></UserSelect></label>
      <template v-else-if="!target && showRootTeam">
        <strong v-if="teamProject?.id !== root.id">主项目团队 · {{ root.code }}</strong>

          <label>项目经理<UserSelect v-model="staffing.primaryProjectManager" aria-label="项目经理" filterable :disabled="saving || !allowMainStaffing || !canChangeProjectManager(currentUsername, root)"><el-option v-for="user in engineeringCandidates" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
          <label>协同项目经理<UserSelect v-model="staffing.collaborativeProjectManagers" aria-label="协同项目经理" multiple filterable :disabled="saving || !allowMainStaffing"><el-option v-for="user in engineeringCandidates.filter(item => item.username.toLowerCase() !== staffing.primaryProjectManager.toLowerCase())" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
          <label>主设计<UserSelect v-model="staffing.designLeads" aria-label="主设计" multiple filterable :disabled="saving || !allowMainStaffing"><el-option v-for="user in engineeringCandidates" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>

        <label v-for="phase in projectTeamEngineeringRoles" :key="phase.key">{{ phase.label }}<UserSelect v-model="phases[phase.key]" :aria-label="phase.label" multiple filterable clearable :disabled="saving || !allowRootPhaseOwners"><el-option v-for="user in engineeringCandidates" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
        <label>设计人员<UserSelect v-model="engineers" aria-label="设计人员" multiple filterable clearable :disabled="saving || !allowRootDesigners"><el-option v-for="user in engineeringCandidates" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
        <label>销售经理<UserSelect v-model="commercial.salesPeople" aria-label="团队销售经理" multiple filterable :disabled="saving || !canEditCommercial"><el-option v-for="user in companyUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label>售前工程师<UserSelect v-model="commercial.presalesPeople" aria-label="团队售前工程师" multiple filterable :disabled="saving || !canEditCommercial"><el-option v-for="user in companyUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label v-for="phase in otherTeamPhaseRoles" :key="phase.key">{{ phase.label }}<UserSelect v-model="phases[phase.key]" :aria-label="phase.label" multiple filterable clearable :disabled="saving || !allowRootPhaseOwners"><el-option v-for="user in phaseCandidates(phase.key)" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
      </template>
      <label v-else-if="target">设计人员<UserSelect v-model="engineers" aria-label="设计人员" multiple filterable clearable :disabled="saving || !canAssignProjectDesigners(target)"><el-option v-for="user in engineeringCandidates" :key="user.username" :label="user.label" :value="user.username" /></UserSelect></label>
      <strong v-if="teamProject && (customPositions.length || teamProject.id !== root.id)">自定义岗位 · {{ teamProject.code }}</strong>
      <p v-if="positionsLoading" role="status">正在读取自定义岗位…</p>
      <span v-else-if="teamProject && allowCustomPositions && !customPositions.length && !error">当前项目暂无自定义岗位。</span>
      <template v-for="customPosition in position ? [] : customPositions" :key="customPosition.key">
        <label>{{ customPosition.name }}{{ customPosition.isActive ? '' : '（已停用）' }}<UserSelect v-model="customMembers[customPosition.key]" :aria-label="`自定义岗位${customPosition.name}`" multiple filterable clearable :disabled="saving || !allowCustomPositions"><el-option v-for="user in companyUsers" :disabled="!customPosition.isActive && !customMembers[customPosition.key]?.includes(user.username)" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <small>{{ customPosition.scope === 'subtree' ? '适用于所分配项目及其子项目' : '仅适用于所分配项目' }}</small>
      </template>
      <p v-if="error" role="alert">{{ error }}</p>
    </div>
    <template #footer><el-button aria-label="取消人员分配" :disabled="saving" @click="open = false">取消</el-button><el-button :aria-label="batchClearing ? '确认取消分配' : '保存人员分配'" :class="{ 'pdm-danger-action': batchClearing }" :type="batchClearing ? 'danger' : 'primary'" :loading="saving" :disabled="!directoryReady || positionsLoading || accessChanged" @click="save">{{ batch && batchLocked ? '重试未完成项目' : batchClearing ? '确认取消分配' : '保存' }}</el-button></template>
  </el-dialog>
</template>

<style scoped>
.batch-actions,.batch-clear-roles{display:flex;flex-wrap:wrap;gap:8px 24px}
.personnel-assignment :is(.batch-actions,.batch-clear-roles) label{display:flex;gap:6px;cursor:pointer}
.personnel-assignment{display:grid;gap:12px}.personnel-assignment label{display:grid;grid-template-columns:110px minmax(0,1fr);align-items:center;gap:12px}.personnel-assignment p{color:var(--pdm-danger,var(--pdm-danger))}
.personnel-assignment__batch-summary p{margin:0 0 6px;color:var(--pdm-muted);overflow-wrap:anywhere}
.personnel-assignment__comparison{display:grid;gap:6px;margin:0;max-height:min(45vh,280px);max-width:min(400px,calc(100vw - 48px));overflow:auto;font-size:var(--pdm-font-size-body)}
.personnel-assignment__comparison>div{display:grid;grid-template-columns:minmax(150px,2fr) minmax(72px,1fr);gap:12px;overflow-wrap:anywhere}
.personnel-assignment__comparison dd{margin:0}
</style>
