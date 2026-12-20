<script setup lang="ts">
import { projectPhasePersonnelRoles } from '../projectPersonnelRoles'
import UserSelect from './UserSelect'
import { computed, nextTick, reactive, ref } from 'vue'
import { clearGlobalStatus, ElMessage } from '../statusMessage'
import { getProjectPositionMembers, updateProjectPositionMembers, PdmApiError } from '../api'
import { useProjectStaffingDirectory } from '../composables/useProjectStaffingDirectory'
import type { MainProjectStaffingInput, OrganizationDirectory, ProjectPhaseOwners, ProjectPositionDefinition, ProjectSummary } from '../types'
import { canAssignProjectDesigners, canChangeProjectManager, canEditCustomProjectPositions, canManageMainProjectStaffing, canManageProjectPhaseOwners, staffingChangeError, companyStaffingUsers, divisionStaffingUsers } from '../projectStaffing'

const props = defineProps<{
  token?: string
  administrator?: boolean
  projects?: ProjectSummary[]
  currentUsername: string; root: ProjectSummary; directory: OrganizationDirectory; canMaintainTeam: boolean
  commercialStaff: { salesPeople: string; presalesPeople: string }; canEditCommercial: boolean
  onSaveCommercial: (value: { salesPeople: string; presalesPeople: string }) => Promise<boolean | undefined>
  onUpdateMainStaffing: (id: string, input: MainProjectStaffingInput) => Promise<ProjectSummary>
  onUpdateDesigners: (id: string, users: string[]) => Promise<ProjectSummary>
  onUpdatePhaseOwners: (id: string, owners: ProjectPhaseOwners, phase?: keyof ProjectPhaseOwners) => Promise<ProjectSummary>
}>()
const emit = defineEmits<{ positionsUpdated: [project: ProjectSummary]; phaseOwnersUpdated: [project: ProjectSummary] }>()
const open = ref(false)
const openedTarget = ref<ProjectSummary | null>(null)
const currentProjects = computed(() => props.projects && new Map(props.projects.map(project => [project.id, project])))
const currentProject = (project: ProjectSummary) => currentProjects.value ? currentProjects.value.get(project.id) : project
const target = computed(() => openedTarget.value ? currentProject(openedTarget.value) : null)
const position = ref<keyof ProjectPhaseOwners | null>(null)
const batch = ref(false)
const batchMode = ref<'replace' | 'clear'>('replace')
const batchClearing = computed(() => batch.value && batchMode.value === 'clear')
const batchProjects = ref<ProjectSummary[]>([])
const batchTotal = ref(0)
function allowedForBatch(check: (project: ProjectSummary) => boolean) {
  return batchProjects.value.every(item => {
    const project = currentProject(item)
    return !!project && check(project)
  })
}
const batchAllowsOwners = computed(() => allowedForBatch(canManageProjectPhaseOwners))
const batchAllowsDesigners = computed(() => allowedForBatch(canAssignProjectDesigners))
const accessChanged = computed(() => batch.value
  ? !(position.value ? batchAllowsOwners.value : batchAllowsDesigners.value)
  : openedTarget.value ? !target.value || (position.value ? !canManageProjectPhaseOwners(target.value)
    : !canAssignProjectDesigners(target.value) && !canEditCustomProjectPositions(target.value)) : !props.canMaintainTeam)
const batchCompleted = computed(() => batchTotal.value - batchProjects.value.length)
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
const batchPhaseRoles = definitions.filter(item => ['ElectricalEngineer', 'ElectricalHardware', 'MechanicalAssembly', 'ElectricalAssembly'].includes(item.key))
const allowMainStaffing = computed(() => canManageMainProjectStaffing(props.root))
const allowRootDesigners = computed(() => canAssignProjectDesigners(props.root))
const allowRootPhaseOwners = computed(() => canManageProjectPhaseOwners(props.root))
const allowCustomPositions = computed(() => canEditCustomProjectPositions(target.value ?? props.root))
const divisionUsers = computed(() => divisionStaffingUsers(directory.value, props.root.executionUnitId))
const designCandidates = computed(() => companyStaffingUsers(directory.value, props.root.organizationId))
const companyUsers = computed(() => {
  const units = new Set(directory.value.units.filter(unit => unit.organizationId === props.root.organizationId && unit.isActive).map(unit => unit.id))
  const members = new Set(directory.value.memberships.filter(item => units.has(item.unitId)).map(item => item.username))
  return directory.value.users.filter(user => user.isActive && members.has(user.username))
})
const hardwareUsers = computed(() => companyUsers.value)
const electricalUsers = computed(() => companyUsers.value)
const positionCandidates = computed(() => {
  const candidates = position.value === 'ElectricalEngineer' ? electricalUsers.value : position.value === 'ElectricalHardware' ? hardwareUsers.value : companyUsers.value
  const selected = position.value ? phases[position.value] ?? [] : []
  const usernames = new Set([...candidates.map(user => user.username), ...selected])
  return directory.value.users.filter(user => usernames.has(user.username))
})

async function refreshCandidates() {
  const generation = positionGeneration
  if (!await refreshDirectory() || generation !== positionGeneration || !open.value || target.value) return
  if (allowRootPhaseOwners.value && !phases.Acceptance?.length) {
    const qualityUnits = new Set(directory.value.units.filter(unit => unit.isActive && unit.organizationId === props.root.organizationId && /质量部|品质部|质检部/.test(unit.name)).map(unit => unit.id))
    const activeUsers = new Set(companyUsers.value.map(user => user.username))
    phases.Acceptance = [...new Set(directory.value.managers.filter(item => qualityUnits.has(item.unitId)).flatMap(item => [item.primaryManager, ...item.collaborativeManagers]).filter(user => activeUsers.has(user)))]
  }
  commercial.salesPeople = commercialUsers(props.commercialStaff.salesPeople)
  commercial.presalesPeople = commercialUsers(props.commercialStaff.presalesPeople)
}

async function configure(project?: ProjectSummary, phase?: keyof ProjectPhaseOwners) {
  if (saving.value) return
  if (!project && !props.canMaintainTeam) return
  if (project && (phase ? !canManageProjectPhaseOwners(project) : !canAssignProjectDesigners(project) && !canEditCustomProjectPositions(project))) return
  clearGlobalStatus()
  batch.value = false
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
  await Promise.all([candidatesRead, loadPositions(project ?? props.root, generation)])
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
  batchMode.value = 'replace'
  batchProjects.value = [...projects]
  batchTotal.value = projects.length
  openedTarget.value = projects[0]!
  position.value = assignDesigners ? null : batchPhaseRoles[0]!.key
  engineers.value = []
  for (const phase of definitions) phases[phase.key] = []
  customPositions.value = []
  customMembers.value = {}
  originalMembers.value = ''
  positionsLoading.value = false
  error.value = ''
  open.value = true
  await refreshCandidates()
}
function changedRootPhaseOwners() {
  const previous = props.root.phaseOwners ?? {}
  const changes = definitions.flatMap(({ key }) => {
    const value = (phases[key] ?? []).join('、')
    return value === (previous[key] ?? '') ? [] : [[key, value] as const]
  })
  return changes.length ? { ...previous, ...Object.fromEntries(changes) } : undefined
}
async function save() {
  if (!directoryReady.value || saving.value || positionsLoading.value || accessChanged.value) return
  if (batch.value && !batchClearing.value && !(position.value ? phases[position.value]?.length : engineers.value.length)) { error.value = '请选择至少一名人员。'; return }
  const staffingChanged = !target.value && JSON.stringify(staffing) !== originalStaffing.value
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
    if (batch.value) {
      while (batchProjects.value.length) {
        const project = currentProject(batchProjects.value[0]!)
        if (!project || (position.value ? !canManageProjectPhaseOwners(project) : !canAssignProjectDesigners(project))) {
          error.value = '项目分配权限已变化，未继续提交剩余项目。请刷新后重新选择。'
          return
        }
        const phase = position.value
        const selected = batchClearing.value ? [] : phase ? phases[phase] ?? [] : engineers.value
        const saved = phase
          ? await props.onUpdatePhaseOwners(project.id, { [phase]: selected.join('、') }, phase)
          : await props.onUpdateDesigners(project.id, [...selected])
        emit('positionsUpdated', saved)
        batchProjects.value.shift()
      }
    }
    else if (target.value && position.value) {
      const value = (phases[position.value] ?? []).join('、')
      if (canManageProjectPhaseOwners(target.value) && value !== (target.value.phaseOwners?.[position.value] ?? '')) {
        const saved = await props.onUpdatePhaseOwners(target.value.id, { ...target.value.phaseOwners, [position.value]: value })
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
    else {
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
      if (owners) emit('phaseOwnersUpdated', await props.onUpdatePhaseOwners(props.root.id, owners))
    }
    if (customPositionsChanged && (accessChanged.value || !allowCustomPositions.value)) {
      error.value = '自定义岗位权限已变化，请刷新后重新确认。'
      return
    }
    if (customPositionsChanged && props.token)
      emit('positionsUpdated', await updateProjectPositionMembers(target.value?.id ?? props.root.id, customMembers.value, props.token))
    open.value = false
    await nextTick()
    ElMessage.success(batch.value ? `已完成 ${batchTotal.value} 个项目的人员分配` : '人员分配已保存')
  } catch (cause) {
    const message = cause instanceof PdmApiError ? cause.message : '人员分配保存失败，请检查网络后重试。'
    error.value = batch.value ? `已保存 ${batchCompleted.value} 个项目，剩余 ${batchProjects.value.length} 个未保存（从 ${batchProjects.value[0]!.code} 开始）。${message}` : message
  }
  finally { saving.value = false }
}
defineExpose({ configure, configureMany })
</script>

<template>
  <el-dialog v-model="open" :title="batch ? `批量分配人员 · ${batchTotal} 个项目` : target ? `分配${position ? definitions.find(item => item.key === position)?.label : canAssignProjectDesigners(target) ? '设计人员' : '自定义岗位'} · ${target.code}` : '分配项目团队'" width="560px" append-to-body :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
    <p v-if="accessChanged" role="alert">项目人员分配权限已变化，请关闭并刷新。</p>
    <p v-else-if="directoryLoading" role="status">正在刷新人员名单…</p>
    <div v-else-if="directoryError">
      <p role="alert">{{ directoryError }}</p>
      <el-button @click="refreshCandidates">重试</el-button>
    </div>
    <div v-else-if="directoryReady" class="personnel-assignment">
      <template v-if="batch">
        <div class="personnel-assignment__batch-summary"><p>仅修改勾选项目的指定岗位，其他岗位保持不变。</p><p>待处理项目：{{ batchProjects.map(item => item.code).join('、') || '全部已完成' }}</p><p v-if="saving || batchCompleted" role="status">已保存 {{ batchCompleted }} / {{ batchTotal }} 个项目</p></div>
        <div class="batch-actions" role="radiogroup" aria-label="批量操作" @change="error = ''">
          <label><input v-model="batchMode" type="radio" value="replace" :disabled="saving || batchCompleted > 0" />分配／修改</label>
          <label><input v-model="batchMode" type="radio" value="clear" :disabled="saving || batchCompleted > 0" />取消分配</label>
        </div>
        <label>分配岗位<el-select :model-value="position || 'designers'" aria-label="批量分配岗位" :disabled="saving || batchCompleted > 0" @update:model-value="position = $event === 'designers' ? null : $event; error = ''"><el-option v-if="batchAllowsDesigners" label="设计人员" value="designers" /><template v-if="batchAllowsOwners"><el-option v-for="phase in batchPhaseRoles" :key="phase.key" :label="phase.label" :value="phase.key" /></template></el-select></label>
        <small v-if="!batchClearing">所选人员将替换该岗位的原有人员。</small>
      </template>
      <p v-if="batchClearing" role="alert">将移除上述项目中「{{ position ? definitions.find(item => item.key === position)?.label : '设计人员' }}」的全部已分配人员。</p>
      <label v-else-if="position">{{ definitions.find(item => item.key === position)?.label }}<UserSelect v-model="phases[position]" :aria-label="definitions.find(item => item.key === position)?.label" multiple filterable clearable :disabled="saving || (batch && batchCompleted > 0)"><el-option v-for="user in positionCandidates" :key="user.username" :label="user.displayName" :value="user.username" :disabled="!user.isActive" /></UserSelect></label>
      <template v-else-if="!target">

          <label>项目经理<UserSelect v-model="staffing.primaryProjectManager" aria-label="项目经理" filterable :disabled="saving || !allowMainStaffing || !canChangeProjectManager(currentUsername, root)"><el-option v-for="user in divisionUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
          <label>协同项目经理<UserSelect v-model="staffing.collaborativeProjectManagers" aria-label="协同项目经理" multiple filterable :disabled="saving || !allowMainStaffing"><el-option v-for="user in divisionUsers.filter(item => item.username !== staffing.primaryProjectManager)" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
          <label>主设计<UserSelect v-model="staffing.designLeads" aria-label="主设计" multiple filterable :disabled="saving || !allowMainStaffing"><el-option v-for="user in designCandidates" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>

        <label>硬件工程师<UserSelect v-model="phases.ElectricalHardware" aria-label="硬件工程师" multiple filterable clearable :disabled="saving || !allowRootPhaseOwners"><el-option v-for="user in hardwareUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label>设计人员<UserSelect v-model="engineers" aria-label="设计人员" multiple filterable clearable :disabled="saving || !allowRootDesigners"><el-option v-for="user in designCandidates" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label>销售经理<UserSelect v-model="commercial.salesPeople" aria-label="团队销售经理" multiple filterable :disabled="saving || !canEditCommercial"><el-option v-for="user in companyUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label>售前工程师<UserSelect v-model="commercial.presalesPeople" aria-label="团队售前工程师" multiple filterable :disabled="saving || !canEditCommercial"><el-option v-for="user in companyUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <label v-for="phase in definitions.filter(item => item.key !== 'ElectricalHardware')" :key="phase.key">{{ phase.label }}<UserSelect v-model="phases[phase.key]" :aria-label="phase.label" multiple filterable clearable :disabled="saving || !allowRootPhaseOwners"><el-option v-for="user in phase.key === 'ElectricalEngineer' ? electricalUsers : companyUsers" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
      </template>
      <label v-else>设计人员<UserSelect v-model="engineers" aria-label="设计人员" multiple filterable :clearable="!batch" :disabled="saving || !canAssignProjectDesigners(target) || (batch && batchCompleted > 0)"><el-option v-for="user in designCandidates" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
      <p v-if="positionsLoading" role="status">正在读取自定义岗位…</p>
      <template v-for="customPosition in position ? [] : customPositions" :key="customPosition.key">
        <label>{{ customPosition.name }}{{ customPosition.isActive ? '' : '（已停用）' }}<UserSelect v-model="customMembers[customPosition.key]" :aria-label="`自定义岗位${customPosition.name}`" multiple filterable clearable :disabled="saving || !allowCustomPositions"><el-option v-for="user in companyUsers" :disabled="!customPosition.isActive && !customMembers[customPosition.key]?.includes(user.username)" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label>
        <small>{{ customPosition.scope === 'subtree' ? '适用于所分配项目及其子项目' : '仅适用于所分配项目' }}</small>
      </template>
      <p v-if="error" role="alert">{{ error }}</p>
    </div>
    <template #footer><el-button aria-label="取消人员分配" :disabled="saving" @click="open = false">取消</el-button><el-button :aria-label="batchClearing ? '确认取消分配' : '保存人员分配'" :class="{ 'pdm-danger-action': batchClearing }" :type="batchClearing ? 'danger' : 'primary'" :loading="saving" :disabled="!directoryReady || positionsLoading || accessChanged" @click="save">{{ batch && batchCompleted ? '重试未完成项目' : batchClearing ? '确认取消分配' : '保存' }}</el-button></template>
  </el-dialog>
</template>

<style scoped>
.batch-actions{display:flex;gap:24px}.personnel-assignment .batch-actions label{display:flex;gap:6px;cursor:pointer}
.personnel-assignment{display:grid;gap:12px}.personnel-assignment label{display:grid;grid-template-columns:110px minmax(0,1fr);align-items:center;gap:12px}.personnel-assignment p{color:var(--pdm-danger,var(--pdm-danger))}
.personnel-assignment__batch-summary p{margin:0 0 6px;color:var(--pdm-muted);overflow-wrap:anywhere}
</style>
