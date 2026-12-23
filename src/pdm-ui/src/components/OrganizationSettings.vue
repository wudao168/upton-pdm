<script setup lang="ts">
import { activeCompanyKey, readPlmStorage } from '../plmStorage'
import DepartmentName from './DepartmentName.vue'
import CompanyName from './CompanyName.vue'
import CompanyNameField from './CompanyNameField.vue'
import UserSelect from './UserSelect'
import CompanyBusinessDetailsDialog from './CompanyBusinessDetailsDialog.vue'
import { listCompanyBusinessDetails } from '../api'
import type { CompanyBusinessDetailsKind, CompanyBusinessDetailsStatus } from '../companyBusinessDetails'
import { readOrganizationUnitDeletionReadiness } from '../organizationUnitDeletionApi'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import { computed, onBeforeUnmount, reactive, ref, shallowRef, watch } from 'vue'
import type { OrganizationDirectory, OrganizationUnit, OrganizationUnitDeletionReadiness, PdmUser, ProjectOrganization, SaveOrganizationUnitInput, SaveProjectOrganizationInput } from '../types'

interface UnitTreeNode extends OrganizationUnit {
  label: string
  children: UnitTreeNode[]
}

const props = defineProps<{
  directory: OrganizationDirectory
  embedded?: boolean
  mode?: 'organization' | 'companies'
  activeCompanyId?: string
  token?: string
  pending: boolean
  userRoleNames?: (user: PdmUser) => string
  canEditUserMemberships: (username: string) => boolean
  canClearUserMemberships?: (username: string) => boolean
  onClearMemberships?: (user: PdmUser) => Promise<boolean>
  canDeleteUnit?: boolean
  onSaveOrganization: (input: SaveProjectOrganizationInput) => Promise<ProjectOrganization>
  onSaveUnit: (input: SaveOrganizationUnitInput) => Promise<OrganizationUnit>
  onDeleteUnit?: (unitId: string) => Promise<void>
  onUpdateMemberships: (username: string, unitIds: string[], primaryUnitId: string | null) => Promise<OrganizationDirectory>
  onUpdateManagers: (unitId: string, primaryManager: string, collaborativeManagers: string[]) => Promise<OrganizationDirectory>
}>()
const emit = defineEmits<{ 'update:activeCompanyId': [companyId: string] }>()

const activeView = ref<'organization' | 'companies'>(props.mode ?? 'organization')
const companyDialog = ref(false)
const businessDialog = ref<{ company: ProjectOrganization; kind: CompanyBusinessDetailsKind; id: number }>()
const businessStatuses = ref<CompanyBusinessDetailsStatus[]>([])
const businessByCompany = computed(() => new Map(businessStatuses.value.map(item => [item.organizationId, item])))
let statusRequest = 0
let dialogSequence = 0
function openBusinessDialog(company: ProjectOrganization, kind: CompanyBusinessDetailsKind) {
  businessDialog.value = { company, kind, id: ++dialogSequence }
}
function closeBusinessDialog(id: number) {
  if (businessDialog.value?.id === id) businessDialog.value = undefined
}
async function loadBusinessStatuses() {
  const request = ++statusRequest
  if (!props.token || activeView.value !== 'companies') return
  try {
    const items = await listCompanyBusinessDetails(props.token)
    if (request === statusRequest) businessStatuses.value = items
  } catch {
    if (request === statusRequest) ElMessage.error('公司资料状态读取失败，请刷新后重试。')
  }
}
const unitDialog = ref(false)
const membershipDialog = ref(false)
const managerDialog = ref(false)
const addMemberDialog = ref(false)
const currentCompanyId = ref(props.activeCompanyId ?? readPlmStorage(localStorage, activeCompanyKey) ?? '')
const selectedUnitId = ref('')
const showingUnassigned = ref(false)
const showingCompanyRoot = ref(false)
const deletionTarget = shallowRef<OrganizationUnit>()
const committingDeletion = shallowRef<OrganizationUnit>()
const deletionReadiness = shallowRef<OrganizationUnitDeletionReadiness>()
const deletionError = ref('')
const checkingDeletion = ref(false)
let deletionRequest: AbortController | undefined
const deletionGuidance: Record<string, string> = {
  members: '请在人员列表使用「设置归属」，将相关人员转至同公司的其他组织。',
  children: '请先调整下级组织的上级，或处理无需保留的下级空组织。',
  managers: '请在「设置负责人」中清空该组织的负责人。',
  projects: '请先调整相关项目的执行部门。',
  authorization: '请在权限中心处理引用该组织的部门授权。',
  approvals: '请先调整引用该组织的审批配置。',
  notifications: '请先调整引用该组织的流程通知及部门岗位。',
  'work-hours': '请先核对该组织的工时设置及授权。',
}
const selectedUser = ref<PdmUser | null>(null)
const selectedUnit = ref<OrganizationUnit | null>(null)
const companyForm = reactive<SaveProjectOrganizationInput>({ name: '', projectCompanyCode: '', modelCompanyCode: '', isActive: true })
const unitForm = reactive<SaveOrganizationUnitInput>({ organizationId: '', parentUnitId: undefined, code: '', name: '', kind: 'BusinessDivision', canArchiveStandardLibrary: false, canManufacture: false, isActive: true, sortOrder: 0 })
const membershipUnits = ref<string[]>([])
const primaryUnit = ref('')
const primaryManager = ref('')
const collaborativeManagers = ref<string[]>([])
const membersToAdd = ref<string[]>([])
const membershipCompanyId = ref('')
const addMemberUnitId = ref('')
const submittingMemberships = ref(false)
const membershipsBusy = computed(() => props.pending || submittingMemberships.value)

const sortedCompanies = computed(() => [...props.directory.organizations].sort((left, right) => Number(right.isActive !== false) - Number(left.isActive !== false) || left.name.localeCompare(right.name, 'zh-CN')))
const selectableCompanies = computed(() => sortedCompanies.value.filter(company => company.isActive !== false))
const currentCompany = computed(() => props.directory.organizations.find(company => company.id === currentCompanyId.value))
const companyUnits = computed(() => props.directory.units
  .filter(unit => unit.organizationId === currentCompanyId.value)
  .sort((left, right) => left.code.localeCompare(right.code, 'zh-CN')))
const currentUnit = computed(() => companyUnits.value.find(unit => unit.id === selectedUnitId.value))
const canOpenDeletion = computed(() => Boolean(activeView.value === 'organization' && currentUnit.value && props.canDeleteUnit && props.token && props.onDeleteUnit))
const deletingUnit = computed(() => Boolean(deletionTarget.value && committingDeletion.value === deletionTarget.value))
const companyUnitIds = computed(() => new Set(companyUnits.value.map(unit => unit.id)))
const unassignedUsers = computed(() => props.directory.users.filter(user => {
  const memberships = props.directory.memberships.filter(item => item.username === user.username)
  return (user.companyId === currentCompanyId.value || (!user.companyId && memberships.length === 0))
    && !memberships.some(item => companyUnitIds.value.has(item.unitId))
}))
const companyAssignableUsers = computed(() => props.directory.users.filter(user => user.isActive
  && (effectiveCompanyId(user) === currentCompanyId.value || (!user.companyId && userMemberships(user.username).length === 0))))
const treeData = computed<UnitTreeNode[]>(() => {
  const nodes = new Map(companyUnits.value.map(unit => [unit.id, { ...unit, label: unit.name, children: [] as UnitTreeNode[] }]))
  const roots: UnitTreeNode[] = []
  for (const node of nodes.values()) {
    const parent = node.parentUnitId ? nodes.get(node.parentUnitId) : undefined
    if (parent) parent.children.push(node)
    else roots.push(node)
  }
  const sortNodes = (items: UnitTreeNode[]) => {
    items.sort((left, right) => left.code.localeCompare(right.code, 'zh-CN'))
    items.forEach(item => sortNodes(item.children))
  }
  sortNodes(roots)
  return roots
})
const selectedMembers = computed(() => {
  if (!currentUnit.value) return []
  const usernames = new Set(props.directory.memberships.filter(item => isWithin(item.unitId, currentUnit.value!.id)).map(item => item.username))
  return props.directory.users.filter(user => usernames.has(user.username))
})
const editableMembershipUsernames = computed(() => {
  if (!currentCompany.value || currentCompany.value.isActive === false) return new Set<string>()
  const otherCompanyMembers = new Set(props.directory.memberships
    .filter(item => !companyUnitIds.value.has(item.unitId)).map(item => item.username))
  return new Set(props.directory.users.filter(user => {
    if (!user.isActive) return false
    const companyId = effectiveCompanyId(user)
    const inCompany = companyId ? companyId === currentCompanyId.value : !otherCompanyMembers.has(user.username)
    return inCompany && props.canEditUserMemberships(user.username)
  }).map(user => user.username))
})
function canClearMembership(user: PdmUser) {
  return Boolean(props.onClearMemberships && currentCompanyId.value === effectiveCompanyId(user)
    && props.canClearUserMemberships?.(user.username))
}
function canOpenMembership(user: PdmUser) {
  return editableMembershipUsernames.value.has(user.username) || canClearMembership(user)
}
const addableUsers = computed(() => {
  const selectedUsernames = new Set(selectedMembers.value.map(user => user.username))
  return props.directory.users.filter(user => editableMembershipUsernames.value.has(user.username) && !selectedUsernames.has(user.username))
})
const addableUsernames = computed(() => new Set(addableUsers.value.map(user => user.username)))
const canEditMembershipDraft = computed(() => activeView.value === 'organization'
  && membershipCompanyId.value === currentCompanyId.value
  && Boolean(selectedUser.value && editableMembershipUsernames.value.has(selectedUser.value.username)))
const canClearMembershipDraft = computed(() => activeView.value === 'organization'
  && membershipCompanyId.value === currentCompanyId.value && Boolean(selectedUser.value && canClearMembership(selectedUser.value)))
const addMemberTarget = computed(() => activeView.value === 'organization' && currentUnit.value?.isActive
  && currentUnit.value.id === addMemberUnitId.value ? currentUnit.value : undefined)
const invalidMembersToAdd = computed(() => membersToAdd.value.some(username => !addableUsernames.value.has(username)))
const currentManagers = computed(() => currentUnit.value ? props.directory.managers.find(item => item.unitId === currentUnit.value!.id) : undefined)
const unitOptions = computed(() => companyUnits.value.filter(unit => unit.isActive && unit.id !== unitForm.id && (!unitForm.id || !isWithin(unit.id, unitForm.id))))
const unitParent = computed(() => unitForm.parentUnitId ? companyUnits.value.find(unit => unit.id === unitForm.parentUnitId) : undefined)
const unitCodePrefix = computed(() => unitForm.kind === 'BusinessDivision' || !unitParent.value ? '' : `${unitParent.value.code.trim().toUpperCase()}-`)
const completeUnitCode = computed(() => `${unitCodePrefix.value}${localUnitCode(unitForm.code, unitParent.value)}`)
const unitCodeMaxLength = computed(() => Math.max(1, 40 - unitCodePrefix.value.length))

watch(sortedCompanies, companies => {
  if (companies.some(company => company.id === currentCompanyId.value && company.isActive !== false)) return
  currentCompanyId.value = companies.find(company => company.isActive !== false)?.id ?? companies[0]?.id ?? ''
}, { immediate: true })

watch(() => props.mode, mode => { if (mode) activeView.value = mode }, { immediate: true })
watch([activeView, () => Boolean(props.token), () => props.activeCompanyId], () => {
  businessStatuses.value = []
  businessDialog.value = undefined
  void loadBusinessStatuses()
}, { immediate: true })
watch(() => props.directory.organizations.map(company => company.id).join(','), () => void loadBusinessStatuses())
watch(() => props.activeCompanyId, companyId => { if (companyId && companyId !== currentCompanyId.value) currentCompanyId.value = companyId }, { immediate: true })

watch(currentCompanyId, companyId => {
  if (companyId) localStorage.setItem(activeCompanyKey, companyId)
  if (companyId && companyId !== props.activeCompanyId) emit('update:activeCompanyId', companyId)
  showingUnassigned.value = false
  showingCompanyRoot.value = false
  membershipDialog.value = false
  addMemberDialog.value = false
  membershipCompanyId.value = ''
  addMemberUnitId.value = ''
  membersToAdd.value = []
  if (!companyUnits.value.some(unit => unit.id === selectedUnitId.value)) selectedUnitId.value = companyUnits.value[0]?.id ?? ''
})

watch(companyUnits, units => {
  if (!showingUnassigned.value && !showingCompanyRoot.value && !units.some(unit => unit.id === selectedUnitId.value)) selectedUnitId.value = units[0]?.id ?? ''
}, { immediate: true })

watch([currentCompanyId, activeView, () => props.token, () => props.canDeleteUnit], closeDeletion)
watch(selectedUnitId, () => { if (!deletingUnit.value) closeDeletion() })
onBeforeUnmount(closeDeletion)

function companyName(id: string) { return props.directory.organizations.find(item => item.id === id)?.name ?? '未知公司' }
function unitName(id: string) { return props.directory.units.find(item => item.id === id)?.name ?? '未设置' }
function effectiveCompanyId(user: PdmUser) {
  if (user.companyId) return user.companyId
  const primary = props.directory.memberships.find(item => item.username === user.username && item.isPrimary)
  return props.directory.units.find(item => item.id === primary?.unitId)?.organizationId
}
function userName(username?: string) { const user = props.directory.users.find(item => item.username === username); return user?.displayName || (username ? '姓名待补充' : '未设置') }
function kindName(kind: OrganizationUnit['kind']) { return ({ BusinessDivision: '部门', Department: '下级部门', Team: '团队' })[kind] }
function unitPathNames(unitId: string) {
  const names: string[] = []
  let current = props.directory.units.find(unit => unit.id === unitId)
  while (current) {
    names.unshift(current.name)
    current = current.parentUnitId ? props.directory.units.find(unit => unit.id === current!.parentUnitId) : undefined
  }
  return names
}
function unitPath(unitId: string) { return unitPathNames(unitId).join(' / ') }
function isWithin(unitId: string, ancestorId: string) {
  let current = props.directory.units.find(unit => unit.id === unitId)
  while (current) {
    if (current.id === ancestorId) return true
    current = current.parentUnitId ? props.directory.units.find(unit => unit.id === current!.parentUnitId) : undefined
  }
  return false
}
function userMemberships(username: string) { return props.directory.memberships.filter(item => item.username === username && companyUnitIds.value.has(item.unitId)) }
function primaryUnitName(username: string) { return unitName(userMemberships(username).find(item => item.isPrimary)?.unitId ?? '') }
function otherUnitNames(username: string) { return userMemberships(username).filter(item => !item.isPrimary).map(item => unitName(item.unitId)) }
function managerCandidates() { return companyAssignableUsers.value }
function selectCompany(companyId: string) {
  currentCompanyId.value = companyId
  activeView.value = 'organization'
}
function selectTreeNode(node: OrganizationUnit) {
  showingUnassigned.value = false
  showingCompanyRoot.value = false
  selectedUnitId.value = node.id
}
function selectCompanyRoot() {
  showingUnassigned.value = false
  showingCompanyRoot.value = true
  selectedUnitId.value = ''
}
function showUnassigned() {
  selectedUnitId.value = ''
  showingCompanyRoot.value = false
  showingUnassigned.value = true
}

function closeDeletion() {
  deletionRequest?.abort()
  deletionRequest = undefined
  deletionTarget.value = undefined
  deletionReadiness.value = undefined
  deletionError.value = ''
  checkingDeletion.value = false
}

function updateDeletionVisibility(open: boolean) {
  if (!open && !deletingUnit.value) closeDeletion()
}

function showDeletion() {
  const unit = currentUnit.value
  if (!unit || !canOpenDeletion.value || props.pending || deletionTarget.value) return
  deletionTarget.value = { ...unit }
  void checkDeletion()
}

async function checkDeletion() {
  const unit = deletionTarget.value
  const token = props.token
  if (!unit || !token || !canOpenDeletion.value || currentUnit.value?.id !== unit.id || checkingDeletion.value || deletingUnit.value) return
  const request = new AbortController()
  deletionRequest = request
  deletionReadiness.value = undefined
  deletionError.value = ''
  checkingDeletion.value = true
  try {
    const readiness = await readOrganizationUnitDeletionReadiness(unit.id, token, request.signal)
    if (deletionRequest !== request || request.signal.aborted) return
    if (readiness.unitId !== unit.id) throw new Error('检查结果与当前组织不一致，请重新检查。')
    deletionReadiness.value = readiness
  } catch (error) {
    if (deletionRequest === request && !request.signal.aborted)
      deletionError.value = error instanceof Error ? userErrorMessage(error.message) : '删除检查失败，请重试。'
  } finally {
    if (deletionRequest === request) {
      deletionRequest = undefined
      checkingDeletion.value = false
    }
  }
}

async function confirmDeletion() {
  const unit = deletionTarget.value
  const remove = props.onDeleteUnit
  if (!unit || !remove || !canOpenDeletion.value || currentUnit.value?.id !== unit.id || props.pending || checkingDeletion.value || deletingUnit.value
    || deletionReadiness.value?.unitId !== unit.id || !deletionReadiness.value.canDelete || deletionReadiness.value.blockers.length) return
  committingDeletion.value = unit
  try {
    await remove(unit.id)
    if (deletionTarget.value !== unit) return
    closeDeletion()
    const parent = companyUnits.value.find(candidate => candidate.id === unit.parentUnitId)
    if (parent) selectTreeNode(parent)
    else selectCompanyRoot()
    ElMessage.success('组织已删除。')
  } catch (error) {
    if (deletionTarget.value !== unit) return
    deletionReadiness.value = undefined
    deletionError.value = error instanceof Error ? userErrorMessage(error.message) : '删除组织失败，请重新检查后重试。'
  } finally {
    if (committingDeletion.value === unit) committingDeletion.value = undefined
  }
}

function openCompany(item?: ProjectOrganization) {
  Object.assign(companyForm, item ? { id: item.id, name: item.name, projectCompanyCode: item.projectCompanyCode, modelCompanyCode: item.modelCompanyCode, isActive: item.isActive !== false } : { id: undefined, name: '', projectCompanyCode: '', modelCompanyCode: '', isActive: true })
  companyDialog.value = true
}
function openUnit(item?: OrganizationUnit, parent?: OrganizationUnit) {
  const organizationId = item?.organizationId ?? currentCompanyId.value
  const parentUnit = item?.parentUnitId ? props.directory.units.find(unit => unit.id === item.parentUnitId) : parent
  Object.assign(unitForm, item ? { ...item, code: localUnitCode(item.code, parentUnit), parentUnitId: item.parentUnitId, canArchiveStandardLibrary: item.canArchiveStandardLibrary === true, canManufacture: item.canManufacture === true } : {
    id: undefined,
    organizationId,
    parentUnitId: parent?.id,
    code: '',
    name: '',
    kind: parent ? (parent.kind === 'BusinessDivision' ? 'Department' : 'Team') : 'BusinessDivision',
    canArchiveStandardLibrary: false, canManufacture: false,
    isActive: true,
    sortOrder: nextSortOrder(parent?.id),
  })
  unitDialog.value = true
}
function localUnitCode(code: string, parent?: OrganizationUnit) {
  const normalized = code.trim().toUpperCase()
  if (!parent) return normalized
  const prefix = `${parent.code.trim().toUpperCase()}-`
  return normalized.startsWith(prefix) ? normalized.slice(prefix.length) : normalized
}
function nextSortOrder(parentUnitId?: string) {
  return companyUnits.value.filter(unit => unit.parentUnitId === parentUnitId).reduce((maximum, unit) => Math.max(maximum, unit.sortOrder), -1) + 1
}
function openMembership(user: PdmUser) {
  if (membershipsBusy.value || !canOpenMembership(user)) return
  selectedUser.value = user
  membershipCompanyId.value = currentCompanyId.value
  const memberships = userMemberships(user.username)
  membershipUnits.value = memberships.map(item => item.unitId)
  if (!membershipUnits.value.length && currentUnit.value?.isActive) membershipUnits.value = [currentUnit.value.id]
  primaryUnit.value = memberships.find(item => item.isPrimary)?.unitId ?? membershipUnits.value[0] ?? ''
  membershipDialog.value = true
}
function openManagers(unit: OrganizationUnit) {
  selectedUnit.value = unit
  const managers = props.directory.managers.find(item => item.unitId === unit.id)
  primaryManager.value = managers?.primaryManager ?? ''
  collaborativeManagers.value = [...(managers?.collaborativeManagers ?? [])]
  managerDialog.value = true
}
function openAddMember() {
  if (membershipsBusy.value || !currentUnit.value?.isActive || !addableUsers.value.length) return
  addMemberUnitId.value = currentUnit.value.id
  membersToAdd.value = []
  addMemberDialog.value = true
}

function updateMembershipUnits(unitIds: string[]) {
  if (canEditMembershipDraft.value && !membershipsBusy.value && unitIds.every(id => companyUnitIds.value.has(id))) membershipUnits.value = unitIds
}

function updatePrimaryUnit(unitId: string) {
  if (canEditMembershipDraft.value && !membershipsBusy.value && membershipUnits.value.includes(unitId)) primaryUnit.value = unitId
}

function updateMembersToAdd(usernames: string[]) {
  if (!addMemberTarget.value || membershipsBusy.value || usernames.some(username => !addableUsernames.value.has(username))) return
  membersToAdd.value = [...new Set(usernames)]
}

async function saveCompany() {
  if (!companyForm.name.trim() || !companyForm.projectCompanyCode.trim() || !companyForm.modelCompanyCode.trim()) return ElMessage.warning('请完整填写公司名称和两类代码')
  try {
    const saved = await props.onSaveOrganization({ ...companyForm })
    companyDialog.value = false
    if (saved.isActive !== false) currentCompanyId.value = saved.id
    ElMessage.success('公司设置已保存')
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '公司保存失败') }
}
async function saveUnit() {
  if (!unitForm.organizationId || !unitForm.code.trim() || !unitForm.name.trim()) return ElMessage.warning('请完整填写组织资料')
  if (unitForm.kind !== 'BusinessDivision' && !unitForm.parentUnitId) return ElMessage.warning('部门或团队必须选择上级组织')
  try {
    const saved = await props.onSaveUnit({ ...unitForm, code: completeUnitCode.value, parentUnitId: unitForm.kind === 'BusinessDivision' ? undefined : unitForm.parentUnitId, canManufacture: unitForm.kind === 'BusinessDivision' && unitForm.canManufacture })
    unitDialog.value = false
    currentCompanyId.value = saved.organizationId
    selectedUnitId.value = saved.id
    showingUnassigned.value = false
    showingCompanyRoot.value = false
    ElMessage.success('组织单元已保存')
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '组织保存失败') }
}
async function saveMemberships() {
  if (membershipsBusy.value) return
  const user = selectedUser.value
  if (!user || !canEditMembershipDraft.value) return ElMessage.warning('当前无权修改该人员的组织归属，请核对公司及权限后重试。')
  const companyId = membershipCompanyId.value
  const unitIds = [...membershipUnits.value]
  const primaryUnitId = primaryUnit.value
  if (!unitIds.length || !unitIds.includes(primaryUnitId) || unitIds.some(id => !companyUnitIds.value.has(id))) return ElMessage.warning('请选择当前公司的所属组织和主组织。')
  submittingMemberships.value = true
  try {
    await props.onUpdateMemberships(user.username, unitIds, primaryUnitId)
    if (membershipCompanyId.value === companyId) {
      membershipDialog.value = false
      ElMessage.success('人员归属已保存')
    }
  } catch {
    if (membershipCompanyId.value === companyId) ElMessage.error('人员归属保存失败，请确认账号权限及网络后重试。')
  } finally { submittingMemberships.value = false }
}
async function clearMemberships() {
  const user = selectedUser.value
  const companyId = membershipCompanyId.value
  if (membershipsBusy.value || !user || !canClearMembershipDraft.value || !props.onClearMemberships) return
  submittingMemberships.value = true
  try {
    if (await props.onClearMemberships(user) && membershipCompanyId.value === companyId) membershipDialog.value = false
  } finally { submittingMemberships.value = false }
}
async function saveManagers() {
  if (!selectedUnit.value) return
  if (!primaryManager.value && collaborativeManagers.value.length) return ElMessage.warning('清除主负责人时不能保留协同负责人')
  try {
    await props.onUpdateManagers(selectedUnit.value.id, primaryManager.value, collaborativeManagers.value)
    managerDialog.value = false
    ElMessage.success(primaryManager.value ? '部门负责人已保存' : '部门负责人已清除')
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '负责人保存失败') }
}
async function addMember() {
  if (membershipsBusy.value) return
  const unit = addMemberTarget.value
  const usernames = [...membersToAdd.value]
  if (!unit || !usernames.length) return ElMessage.warning('请选择当前组织和要添加的人员。')
  if (invalidMembersToAdd.value) return ElMessage.warning('部分人员已不可添加，请移除后重试。')
  submittingMemberships.value = true
  try {
    const results = await Promise.allSettled(usernames.map(async username => {
      const memberships = userMemberships(username)
      const unitIds = [...new Set([...memberships.map(item => item.unitId), unit.id])]
      const primaryUnitId = memberships.find(item => item.isPrimary)?.unitId ?? unit.id
      return props.onUpdateMemberships(username, unitIds, primaryUnitId)
    }))
    if (addMemberUnitId.value !== unit.id) return
    const failed = usernames.filter((_, index) => results[index].status === 'rejected')
    membersToAdd.value = failed
    if (failed.length) {
      ElMessage.error(`${usernames.length - failed.length} 人已添加，${failed.length} 人未添加，请确认账号权限及网络后重试。`)
    } else {
      addMemberDialog.value = false
      ElMessage.success(`${usernames.length} 人已添加到本组织`)
    }
  } finally { submittingMemberships.value = false }
}
</script>

<template>
  <section class="pdm-project-manager pdm-organization-settings">
    <header v-if="!embedded" class="pdm-pagebar">
      <div><div class="pdm-breadcrumb">系统管理 <span>/</span> 组织结构</div><h1>公司与组织结构</h1><p>多个公司分别维护独立组织树；可承接项目的部门直属公司，下级部门和团队最多10级。</p></div>
      <div class="pdm-page-actions"><button v-if="activeView === 'organization'" class="pdm-primary-action" type="button" :disabled="!currentCompany || currentCompany.isActive === false" @click="openUnit()">新建部门</button><button v-else class="pdm-primary-action" type="button" @click="openCompany()">新增公司</button></div>
    </header>
    <div v-else class="org-embedded-heading"><div><strong>{{ activeView === 'organization' ? '组织关系' : '公司管理' }}</strong><small>{{ activeView === 'organization' ? '维护部门、人员归属及部门负责人' : '维护公司及项目号、设备型号代码' }}</small></div><div class="pdm-page-actions"><button v-if="activeView === 'organization'" class="pdm-primary-action" type="button" :disabled="!currentCompany || currentCompany.isActive === false" @click="openUnit()">新建部门</button><button v-else class="pdm-primary-action" type="button" @click="openCompany()">新增公司</button></div></div>

    <nav v-if="!embedded" class="org-view-tabs pdm-tabs" aria-label="公司与组织管理"><button type="button" :class="{ 'is-active': activeView === 'organization' }" @click="activeView='organization'">组织架构</button><button type="button" :class="{ 'is-active': activeView === 'companies' }" @click="activeView='companies'">公司管理</button></nav>

    <template v-if="activeView === 'organization'">
      <section v-if="!embedded" class="pdm-panel org-company-switcher" aria-label="当前公司">
        <div><strong>当前公司</strong><small>切换后仅显示该公司的组织与人员</small></div>
        <CompanyNameField :name="currentCompany?.name"><select v-model="currentCompanyId" aria-label="选择当前公司"><option v-for="company in selectableCompanies" :key="company.id" :value="company.id">{{ company.name }}</option></select></CompanyNameField>
        <div v-if="currentCompany" class="org-company-codes"><span>项目号代码 <b>{{ currentCompany.projectCompanyCode }}</b></span><span>设备型号代码 <b>{{ currentCompany.modelCompanyCode }}</b></span></div>
      </section>

      <div class="org-workspace">
        <aside class="pdm-panel org-tree-panel" aria-label="公司组织树">
          <header class="pdm-panel-heading"><div><h2><CompanyName :name="currentCompany?.name || '请选择公司'" /></h2><small>{{ companyUnits.length }} 个组织单元</small></div></header>
          <el-tree v-if="treeData.length" class="org-tree" :data="treeData" node-key="id" default-expand-all highlight-current :expand-on-click-node="false" :current-node-key="selectedUnitId" aria-label="组织架构树" @node-click="selectTreeNode">
            <template #default="{ data, node }">
              <span class="org-tree-node">
                <span class="org-node-kind">{{ kindName(data.kind) }}</span>
                <DepartmentName :name="data.name" :plain="node.level !== 1" :highlight="node.level === 1" :class="{ 'org-root-department': node.level === 1 }" />
                <em v-if="data.canManufacture" class="is-manufacturing">制造部门</em>
                <em v-if="data.isActive === false">停用</em>
              </span>
            </template>
          </el-tree>
          <p v-else class="pdm-empty-info">当前公司尚未创建部门。</p>
          <button type="button" class="org-unassigned-button" :class="{ 'is-active': showingUnassigned }" @click="showUnassigned"><span>未分配人员</span><b>{{ unassignedUsers.length }}</b></button>
        </aside>

        <section class="pdm-panel org-detail-panel" aria-label="组织详情">
          <template v-if="showingUnassigned">
            <header class="org-detail-heading"><div><div class="org-detail-eyebrow">人员归属</div><h2>未分配人员</h2><p>仅显示主公司为当前公司、但尚未加入当前公司部门的账号。</p></div></header>
            <div class="org-table-scroll"><table class="pdm-project-table" data-pdm-min-width="680"><thead><tr><th>姓名</th><th>系统角色</th><th>状态</th><th>操作</th></tr></thead><tbody><tr v-for="user in unassignedUsers" :key="user.username"><td :title="user.displayName || '姓名待补充'">{{ user.displayName || '姓名待补充' }}</td><td>{{ userRoleNames?.(user) || '角色名称待补充' }}</td><td><span class="pdm-status" :class="user.isActive ? 'is-ok' : 'is-warn'">{{ user.isActive ? '启用' : '停用' }}</span></td><td><button class="pdm-text-action" type="button" :disabled="membershipsBusy || !editableMembershipUsernames.has(user.username) || !companyUnits.length" @click="openMembership(user)">设置归属</button></td></tr></tbody></table></div>
            <p v-if="!unassignedUsers.length" class="pdm-empty-info">所有账号均已分配组织。</p>
          </template>

          <template v-else-if="currentUnit">
            <header class="org-detail-heading">
              <div><div class="org-detail-eyebrow"><DepartmentName plain :names="unitPathNames(currentUnit.id)" separator=" / " /></div><h2><DepartmentName plain :name="currentUnit.name" /></h2><p>{{ kindName(currentUnit.kind) }} · {{ currentUnit.code }}</p></div>
              <div class="pdm-page-actions">
                <button type="button" class="pdm-secondary-action" @click="openManagers(currentUnit)">设置负责人</button>
                <button type="button" class="pdm-secondary-action" @click="openUnit(currentUnit)">编辑</button>
                <button v-if="canOpenDeletion" type="button" class="pdm-danger-action" :disabled="pending || Boolean(deletionTarget)" @click="showDeletion">删除组织</button>
                <button type="button" class="pdm-primary-action" :disabled="currentUnit.isActive === false" @click="openUnit(undefined, currentUnit)">新增下级</button>
              </div>
            </header>
            <dl class="org-unit-summary"><div><dt>所属公司</dt><dd><CompanyName :name="companyName(currentUnit.organizationId)" /></dd></div><div><dt>组织类型</dt><dd>{{ kindName(currentUnit.kind) }}</dd></div><div><dt>上级组织</dt><dd><DepartmentName plain :name="currentUnit.parentUnitId ? unitName(currentUnit.parentUnitId) : '公司直属'" /></dd></div><div><dt>状态</dt><dd><span class="pdm-status" :class="currentUnit.isActive ? 'is-ok' : 'is-warn'">{{ currentUnit.isActive ? '启用' : '停用' }}</span></dd></div></dl>
            <section class="org-manager-summary"><div><small>主负责人</small><strong>{{ userName(currentManagers?.primaryManager) }}</strong></div><div><small>协同负责人</small><strong>{{ currentManagers?.collaborativeManagers.map(userName).join('、') || '未设置' }}</strong></div></section>
            <header class="org-members-heading"><div><h3>本组织及下级人员</h3><small>{{ selectedMembers.length }} 人；一个账号可有多个归属，但仅有一个主组织</small></div><button type="button" class="pdm-primary-action" :disabled="membershipsBusy || currentUnit.isActive === false || !addableUsers.length" @click="openAddMember">添加人员</button></header>
            <div class="org-table-scroll"><table class="pdm-project-table" data-pdm-min-width="680"><thead><tr><th>姓名</th><th>系统角色</th><th>主组织</th><th>其他组织</th><th>操作</th></tr></thead><tbody><tr v-for="user in selectedMembers" :key="user.username"><td :title="user.displayName || '姓名待补充'">{{ user.displayName || '姓名待补充' }}</td><td>{{ userRoleNames?.(user) || '角色名称待补充' }}</td><td><DepartmentName plain :name="primaryUnitName(user.username)" /></td><td><DepartmentName plain :names="otherUnitNames(user.username)" /></td><td><button class="pdm-text-action" type="button" :disabled="membershipsBusy || !canOpenMembership(user)" @click="openMembership(user)">设置归属</button></td></tr></tbody></table></div>
            <p v-if="!selectedMembers.length" class="pdm-empty-info">该组织及下级尚未分配人员。可从“未分配人员”开始设置。</p>
          </template>

          <div v-else class="org-detail-empty">
            <strong v-if="showingCompanyRoot"><CompanyName :name="currentCompany?.name" /></strong>
            <strong v-else>请选择组织单元</strong>
            <span>从左侧组织树选择部门或团队。</span>
          </div>
        </section>
      </div>
    </template>

    <section v-else class="pdm-panel org-section" aria-label="公司管理">
      <header class="pdm-panel-heading"><div><h2>公司管理</h2><small>公司代码参与项目号和设备型号生成；已有业务数据的公司仅允许停用。</small></div></header>
      <div class="org-table-scroll">
        <table class="pdm-project-table">
          <thead><tr><th>公司</th><th>项目号代码</th><th>设备型号代码</th><th>开票资料</th><th>收货信息</th><th>状态</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="company in sortedCompanies" :key="company.id">
              <td><CompanyName :name="company.name" /></td><td>{{ company.projectCompanyCode }}</td><td>{{ company.modelCompanyCode }}</td>
              <td><button v-if="businessByCompany.has(company.id)" class="pdm-text-action" type="button" :aria-label="`维护${company.name}的开票资料`" @click="openBusinessDialog(company, 'invoice')">{{ businessByCompany.get(company.id)?.invoiceConfigured ? '已维护' : '待维护' }}</button><span v-else>—</span></td>
              <td><button v-if="businessByCompany.has(company.id)" class="pdm-text-action" type="button" :aria-label="`维护${company.name}的收货信息`" @click="openBusinessDialog(company, 'receiving')">{{ businessByCompany.get(company.id)?.receivingConfigured ? '已维护' : '待维护' }}</button><span v-else>—</span></td>
              <td><span class="pdm-status" :class="company.isActive === false ? 'is-warn' : 'is-ok'">{{ company.isActive === false ? '停用' : '启用' }}</span></td>
              <td><button v-if="!embedded" class="pdm-text-action" type="button" @click="selectCompany(company.id)">组织架构</button><button class="pdm-text-action" type="button" @click="openCompany(company)">编辑</button></td>
            </tr>
          </tbody>
        </table>
      </div>
      <CompanyBusinessDetailsDialog v-if="businessDialog && token" :key="businessDialog.id" :dialog-id="businessDialog.id" :company="businessDialog.company" :kind="businessDialog.kind" :token="token" @saved="loadBusinessStatuses" @close="closeBusinessDialog" />
    </section>

    <el-dialog v-model="companyDialog" :title="companyForm.id ? '编辑公司' : '新增公司'" width="520px"><div class="org-form"><label>公司名称<input v-model="companyForm.name" maxlength="200"></label><label>项目号公司代码<input v-model="companyForm.projectCompanyCode" maxlength="1" placeholder="如 7"></label><label>设备型号公司代码<input v-model="companyForm.modelCompanyCode" maxlength="8" placeholder="如 AK"></label><label class="org-form-check"><input v-model="companyForm.isActive" type="checkbox"><span>启用</span></label></div><template #footer><button class="pdm-secondary-action" type="button" @click="companyDialog=false">取消</button><button class="pdm-primary-action" type="button" :disabled="pending" @click="saveCompany">保存</button></template></el-dialog>
    <el-dialog v-model="unitDialog" :title="unitForm.id ? '编辑组织' : unitForm.parentUnitId ? '新增下级组织' : '新建部门'" width="560px" :close-on-click-modal="!pending"><div class="org-form"><label>所属公司<CompanyNameField :name="companyName(unitForm.organizationId)"><input :value="companyName(unitForm.organizationId)" disabled></CompanyNameField></label><label>类型<select v-model="unitForm.kind" :disabled="!unitForm.parentUnitId"><option v-if="!unitForm.parentUnitId" value="BusinessDivision">部门（公司直属）</option><option value="Department">下级部门</option><option value="Team">团队</option></select></label><label v-if="unitForm.kind !== 'BusinessDivision'">上级组织<select v-model="unitForm.parentUnitId"><option value="" disabled>请选择</option><option v-for="unit in unitOptions" :key="unit.id" :value="unit.id">{{ unitPath(unit.id) }}</option></select></label><label>{{ unitForm.kind === 'BusinessDivision' ? '组织编码' : '本级编码' }}<span class="org-code-input" :class="{ 'has-prefix': unitCodePrefix }"><span v-if="unitCodePrefix">{{ unitCodePrefix }}</span><input v-model="unitForm.code" :maxlength="unitCodeMaxLength" aria-label="本级组织编码"></span><small v-if="unitCodePrefix" class="org-code-preview">完整编码：{{ completeUnitCode || '—' }}</small></label><label>组织名称<input v-model="unitForm.name" maxlength="160"></label><label v-if="unitForm.kind === 'BusinessDivision'" class="org-form-check"><input v-model="unitForm.canManufacture" type="checkbox"><span>制造部门（可承接项目）</span></label><label class="org-form-check"><input v-model="unitForm.canArchiveStandardLibrary" type="checkbox"><span>标准库存档授权（本部门及下级成员）</span></label><label class="org-form-check"><input v-model="unitForm.isActive" type="checkbox"><span>启用</span></label><small class="org-form-note">组织编码按上级完整编码逐级拼接，仅最终完整编码不能重复；下级部门和团队最多10级。</small></div><template #footer><button class="pdm-secondary-action" type="button" @click="unitDialog=false">取消</button><button class="pdm-primary-action" type="button" :disabled="pending" @click="saveUnit">{{ pending ? '保存中…' : '保存组织' }}</button></template></el-dialog>
    <el-dialog :model-value="Boolean(deletionTarget)" title="删除组织" width="560px"
      :close-on-click-modal="!deletingUnit" :close-on-press-escape="!deletingUnit" :show-close="!deletingUnit"
      @update:model-value="updateDeletionVisibility">
      <div v-if="deletionTarget" class="org-deletion">
        <strong><DepartmentName plain :name="deletionReadiness?.unitName || deletionTarget.name" /></strong>
        <p v-if="checkingDeletion" role="status">正在检查组织关联…</p>
        <p v-else-if="deletionError" role="alert">{{ deletionError }}</p>
        <p v-else-if="deletionReadiness?.canDelete && !deletionReadiness.blockers.length">确认删除此组织？删除后无法恢复。</p>
        <template v-else-if="deletionReadiness">
          <p>此组织仍有关联，暂时无法删除。</p>
          <ul v-if="deletionReadiness.blockers.length" aria-label="删除阻止原因">
            <li v-for="blocker in deletionReadiness.blockers" :key="blocker.code">
              <strong>{{ blocker.label }}（{{ blocker.count }}）</strong>
              <small v-if="deletionGuidance[blocker.code]">{{ deletionGuidance[blocker.code] }}</small>
            </li>
          </ul>
          <p v-if="deletionTarget.isActive">如果只需停止使用，可在「编辑」中取消启用并保存，保留已有业务记录。</p>
          <p v-else>此组织已停用，仍保留与其关联的业务记录。</p>
        </template>
      </div>
      <template #footer>
        <button class="pdm-secondary-action" type="button" :disabled="deletingUnit" @click="closeDeletion">取消</button>
        <button v-if="deletionError" class="pdm-secondary-action" type="button" :disabled="pending || checkingDeletion" @click="checkDeletion">重新检查</button>
        <button v-if="deletionReadiness?.canDelete && !deletionReadiness.blockers.length" class="pdm-danger-action" type="button"
          :disabled="pending || deletingUnit" @click="confirmDeletion">{{ deletingUnit ? '删除中…' : '确认删除' }}</button>
      </template>
    </el-dialog>
    <el-dialog v-model="membershipDialog" :title="`人员归属 · ${selectedUser?.displayName ?? ''}`" width="600px"
      :close-on-click-modal="!membershipsBusy" :close-on-press-escape="!membershipsBusy" :show-close="!membershipsBusy">
      <div class="org-form">
        <label>主公司<CompanyNameField :name="currentCompany?.name"><input :value="currentCompany?.name || ''" disabled></CompanyNameField></label>
        <label>所属组织
          <el-select :model-value="membershipUnits" multiple filterable style="width:100%" :disabled="membershipsBusy || !canEditMembershipDraft" @update:model-value="updateMembershipUnits">
            <template #label="{ value }"><DepartmentName plain :names="unitPathNames(String(value))" separator=" / " /></template>
            <el-option v-for="unit in companyUnits.filter(item => item.isActive)" :key="unit.id" :label="unitPath(unit.id)" :aria-label="unitPath(unit.id)" :value="unit.id"><DepartmentName plain :names="unitPathNames(unit.id)" separator=" / " /></el-option>
          </el-select>
        </label>
        <label>主组织
          <el-select :model-value="primaryUnit" style="width:100%" :disabled="membershipsBusy || !canEditMembershipDraft" @update:model-value="updatePrimaryUnit">
            <template #label="{ value }"><DepartmentName plain :names="unitPathNames(String(value))" separator=" / " /></template>
            <el-option v-for="unitId in membershipUnits" :key="unitId" :label="unitPath(unitId)" :aria-label="unitPath(unitId)" :value="unitId"><DepartmentName plain :names="unitPathNames(unitId)" separator=" / " /></el-option>
          </el-select>
        </label>
        <small v-if="canEditMembershipDraft" class="org-form-note">可加入主公司内的多个组织。已分配组织时须指定一个主组织。</small>
        <small v-else-if="canClearMembershipDraft" class="org-form-note">可清除该账号的现有部门归属。</small>
        <small v-else class="org-form-note" role="status">当前无权修改该人员的组织归属。请确认公司及权限后重试。</small>
      </div>
      <template #footer>
        <button v-if="canClearMembershipDraft" class="pdm-danger-action" type="button" :disabled="membershipsBusy" @click="clearMemberships">清除部门归属</button>
        <button class="pdm-secondary-action" type="button" :disabled="membershipsBusy" @click="membershipDialog=false">取消</button>
        <button class="pdm-primary-action" type="button" :disabled="membershipsBusy || !canEditMembershipDraft" @click="saveMemberships">保存</button>
      </template>
    </el-dialog>
    <el-dialog v-model="addMemberDialog" :title="`添加人员 · ${addMemberTarget?.name ?? ''}`" width="520px"
      :close-on-click-modal="!membershipsBusy" :close-on-press-escape="!membershipsBusy" :show-close="!membershipsBusy">
      <div class="org-form">
        <label>选择人员
          <UserSelect plain :model-value="membersToAdd" multiple filterable clearable placeholder="请选择" aria-label="选择要添加的人员" style="width:100%"
            :disabled="membershipsBusy || !addMemberTarget" @update:model-value="updateMembersToAdd">
            <el-option v-for="user in addableUsers" :key="user.username" :label="user.displayName" :value="user.username" />
          </UserSelect>
        </label>
        <small v-if="!addMemberTarget || invalidMembersToAdd" class="org-form-note" role="status">当前组织或人员权限已变化，请核对范围并移除不可添加的人员。</small>
        <small v-else class="org-form-note">可多选并按姓名筛选；将人员添加到当前组织时，已有的其他组织归属和主组织保持不变。</small>
      </div>
      <template #footer>
        <button class="pdm-secondary-action" type="button" :disabled="membershipsBusy" @click="addMemberDialog=false">取消</button>
        <button class="pdm-primary-action" type="button" :disabled="membershipsBusy || !addMemberTarget || !membersToAdd.length || invalidMembersToAdd" @click="addMember">添加到本组织</button>
      </template>
    </el-dialog>
    <el-dialog v-model="managerDialog" :title="`部门负责人 · ${selectedUnit?.name ?? ''}`" width="600px" :close-on-click-modal="!pending"><div class="org-form"><label>主负责人<UserSelect plain v-model="primaryManager" clearable filterable style="width:100%" @clear="collaborativeManagers=[]"><el-option v-for="user in managerCandidates()" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label><label>协同负责人<UserSelect plain v-model="collaborativeManagers" multiple filterable style="width:100%"><el-option v-for="user in managerCandidates().filter(item => item.username !== primaryManager)" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect></label><small class="org-form-note">每级部门都可设置负责人；清空主负责人并保存，即删除该组织的全部负责人。</small></div><template #footer><button v-if="primaryManager || collaborativeManagers.length" class="org-clear-manager" type="button" @click="primaryManager=''; collaborativeManagers=[]">清空负责人</button><button class="pdm-secondary-action" type="button" @click="managerDialog=false">取消</button><button class="pdm-primary-action" type="button" :disabled="pending" @click="saveManagers">{{ pending ? '保存中…' : '保存负责人' }}</button></template></el-dialog>
  </section>
</template>

<style scoped>
.pdm-organization-settings { min-height: 0; flex: 1 1 auto; }
.org-embedded-heading { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 10px; }.org-embedded-heading > div:first-child { display: grid; gap: 3px; }.org-embedded-heading strong { font-size: 14px; }.org-embedded-heading small { color: var(--pdm-muted); }
.org-view-tabs { display: inline-flex; gap: 3px; margin-bottom: 12px; padding: 3px; border: 1px solid var(--pdm-border); border-radius: 7px; background: var(--pdm-surface-muted); }
.org-view-tabs button { min-width: 88px; min-height: var(--pdm-tab-secondary); border: 0; border-radius: 5px; background: transparent; color: var(--pdm-muted); cursor: pointer; }
.org-view-tabs button.is-active { background: var(--pdm-surface); color:var(--pdm-text); box-shadow: 0 1px 4px var(--pdm-shadow); }
.org-company-switcher { display: grid; grid-template-columns: minmax(190px, auto) minmax(260px, 390px) minmax(260px, 1fr); align-items: center; gap: 18px; margin-bottom: 12px; padding: 13px 16px; }
.org-company-switcher > div:first-child { display: grid; gap: 3px; }.org-company-switcher small { color: var(--pdm-muted); }
.org-company-switcher select { min-height: 36px; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 10px; background: var(--pdm-surface); color: var(--pdm-text); }
.org-company-codes { display: flex; justify-content: flex-end; gap: 22px; color: var(--pdm-muted); font-size: 11px; }.org-company-codes b { margin-left: 5px; color: var(--pdm-text); font-size: 12px; }
.org-workspace { min-height: 0; display: grid; flex: 1 1 auto; grid-template-columns: 300px minmax(0, 1fr); gap: 12px; }
.org-tree-panel, .org-detail-panel { min-width: 0; min-height: 0; padding: 15px; }
.org-tree-panel { display: flex; flex-direction: column; overflow: hidden; }.org-tree-panel .pdm-panel-heading { margin-bottom: 10px; }.org-tree-panel .pdm-panel-heading small { color: var(--pdm-muted); }
.org-tree { flex: 1 1 auto; min-height: 180px; margin: 7px 0; overflow: auto; background: transparent; --el-tree-node-hover-bg-color: var(--pdm-blue-soft); }
.org-root-department { font-weight: 700; }
.org-tree-node { min-width: 0; display: inline-flex; align-items: center; gap: 7px; }.org-tree-node > span:nth-child(2) { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }.org-tree-node em { color: var(--pdm-danger); font-size: 11px; font-style: normal; }.org-tree-node em.is-manufacturing { color: var(--pdm-text-soft); }
.org-node-kind { flex: 0 0 auto; min-width: 35px; padding: 2px 5px; border-radius: 4px; background: var(--pdm-surface-muted); color: var(--pdm-text-soft); font-size: 11px; text-align: center; }
.org-unassigned-button { min-height: 38px; display: flex; align-items: center; justify-content: space-between; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 11px; background: var(--pdm-surface); color: var(--pdm-text); cursor: pointer; }.org-unassigned-button:hover, .org-unassigned-button.is-active { border-color: var(--pdm-blue); background: var(--pdm-blue-soft); color:var(--pdm-text); }.org-unassigned-button b { min-width: 22px; padding: 2px 6px; border-radius: 10px; background: var(--pdm-surface-muted); }
.org-detail-panel { display: flex; flex-direction: column; overflow: hidden; }.org-detail-heading { flex: 0 0 auto; display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; padding-bottom: 14px; border-bottom: 1px solid var(--pdm-border); }.org-detail-heading h2 { margin: 3px 0; font-size: var(--pdm-font-size-heading); }.org-detail-heading p { margin: 0; color: var(--pdm-muted); font-size: 11px; }.org-detail-eyebrow { max-width: 620px; overflow: hidden; color:var(--pdm-text); font-size: 11px; text-overflow: ellipsis; white-space: nowrap; }
.org-unit-summary { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; margin: 14px 0; }.org-unit-summary div, .org-manager-summary div { min-width: 0; padding: 10px; border-radius: 6px; background: var(--pdm-surface-muted); }.org-unit-summary dt, .org-manager-summary small { display: block; margin-bottom: 4px; color: var(--pdm-muted); font-size: 11px; }.org-unit-summary dd { margin: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 12px; }
.org-manager-summary { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }.org-manager-summary strong { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 12px; font-weight: 500; }
.org-members-heading { display: flex; justify-content: space-between; margin: 4px 0 8px; }.org-members-heading h3 { margin: 0 0 3px; font-size: 12px; }.org-members-heading small { color: var(--pdm-muted); }
.org-table-scroll { width: 100%; min-height: 0; flex: 1 1 auto; overflow: auto; }.org-table-scroll table { width: 100%; min-width: 680px; }
.org-detail-empty { min-height: 360px; display: grid; place-content: center; gap: 6px; color: var(--pdm-muted); text-align: center; }.org-detail-empty strong { color: var(--pdm-text); }
.org-deletion { display: grid; gap: 10px; overflow-wrap: anywhere; }
.org-deletion p { margin: 0; }
.org-deletion p[role='alert'] { color: var(--pdm-danger); }
.org-deletion ul { display: grid; gap: 8px; margin: 0; padding-inline-start: 20px; }
.org-deletion small { display: block; color: var(--pdm-muted); }
.org-section { min-height: 0; display: flex; flex: 1 1 auto; flex-direction: column; overflow: hidden; padding: 15px; }.org-section .pdm-panel-heading { flex: 0 0 auto; margin-bottom: 10px; }.org-section .pdm-panel-heading small { color: var(--pdm-muted); }
.org-form { display: grid; gap: 14px; }.org-form label { display: grid; gap: 7px; color: var(--pdm-text-soft); font-size: 12px; }.org-form label.org-form-check { display: inline-flex; width: fit-content; min-height: 24px; align-items: center; justify-self: start; gap: 8px; cursor: pointer; }.org-form-check input[type='checkbox'] { width: 15px; height: 15px; flex: 0 0 auto; margin: 0; accent-color: var(--pdm-blue); }.org-form-check span { line-height: 15px; }.org-form input:not([type='checkbox']), .org-form select { min-height: 38px; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 10px; background: var(--pdm-surface); }.org-form input:disabled, .org-form select:disabled { background: var(--pdm-surface-muted); color: var(--pdm-muted); }.org-form-note { color: var(--pdm-muted); line-height: 1.4; }
.org-code-input { display: grid; grid-template-columns: auto minmax(0, 1fr); }.org-code-input > span { display: flex; align-items: center; border: 1px solid var(--pdm-border); border-right: 0; border-radius: 6px 0 0 6px; padding: 0 10px; background: var(--pdm-surface-muted); color: var(--pdm-text-soft); font-family: var(--pdm-font-mono); }.org-form .org-code-input.has-prefix input { border-radius: 0 6px 6px 0; }.org-code-preview { color: var(--pdm-muted); font-weight: 400; }
.org-clear-manager { float: left; min-height: var(--pdm-button-default); border: 1px solid var(--pdm-danger-border); border-radius: 5px; padding: 0 11px; background: var(--pdm-danger-soft); color: var(--pdm-danger); cursor: pointer; }
@media (max-width: 1050px) { .org-company-switcher { grid-template-columns: minmax(180px, 1fr) minmax(240px, 1fr); }.org-company-codes { grid-column: 1 / -1; justify-content: flex-start; }.org-workspace { grid-template-columns: 260px minmax(0, 1fr); }.org-unit-summary { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
@media (max-width: 760px) { .org-company-switcher, .org-workspace { grid-template-columns: 1fr; }.org-workspace { min-height: 0; overflow-y: auto; }.org-tree-panel { min-height: 300px; }.org-detail-heading { flex-direction: column; }.org-manager-summary, .org-unit-summary { grid-template-columns: 1fr; } }
</style>
