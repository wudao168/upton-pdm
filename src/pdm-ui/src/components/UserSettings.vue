<script setup lang="ts">
import DepartmentName from './DepartmentName.vue'
import CompanyName from './CompanyName.vue'
import CompanyNameField from './CompanyNameField.vue'
import PersonName from './PersonName.vue'
import SearchField from './SearchField.vue'
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import { matchesUserSearch } from '../userSearch'
import { ElMessageBox } from 'element-plus'
import { listUserAccountOperations, PdmApiError, readUserManagementAccess, setCompanyPasswordChangeSchedule } from '../api'
import type { UserManagementAccess } from '../types'
import { userAccountPermissions } from '../navigationAccess'
import { compareRoleNames } from '../roleOrder'
import { userErrorMessage } from '../userErrorMessage'
import OrganizationSettings from './OrganizationSettings.vue'

import type { CreateRoleInput, ManagedPdmUser, OrganizationDirectory, OrganizationUnit, PdmUser, RolePermissionDirectory, SaveOrganizationUnitInput, SavePdmUserInput, SaveProjectOrganizationInput, ProjectOrganization } from '../types'

const props = withDefaults(defineProps<{
  directory: OrganizationDirectory
  roleDirectory: RolePermissionDirectory
  activeOrganizationId: string
  token?: string
  active?: boolean
  permissions: string[]
  currentUsername: string
  platformAdministrator?: boolean
  pending: boolean
  onSaveUser: (input: SavePdmUserInput, creating: boolean) => Promise<PdmUser>
  onResetPassword: (username: string) => Promise<PdmUser>
  onDeactivateUser: (username: string) => Promise<void>
  onDeleteUser: (username: string, detachUnitIds?: string[]) => Promise<void>
  onSaveRolePermissions: (role: string, permissions: string[]) => Promise<RolePermissionDirectory>
  onCreateRole: (input: CreateRoleInput) => Promise<RolePermissionDirectory>
  onDeleteRole: (role: string) => Promise<RolePermissionDirectory>
  onSaveOrganization: (input: SaveProjectOrganizationInput) => Promise<ProjectOrganization>
  onSaveUnit: (input: SaveOrganizationUnitInput) => Promise<OrganizationUnit>
  onDeleteUnit?: (unitId: string) => Promise<void>
  onUpdateMemberships: (username: string, unitIds: string[], primaryUnitId: string | null) => Promise<OrganizationDirectory>
  onUpdateManagers: (unitId: string, primaryManager: string, collaborativeManagers: string[]) => Promise<OrganizationDirectory>
}>(), { active: true })
const emit = defineEmits<{ updateActiveOrganizationId: [organizationId: string] }>()

type Section = 'users' | 'roles' | 'organization' | 'companies'
const activeSection = ref<Section>('users')
const query = ref('')
const userDialog = ref(false)
const membershipDialog = ref(false)
const clearingMemberships = ref(false)
const editingUsername = ref('')
const selectedUser = ref<PdmUser | null>(null)
const membershipUnits = ref<string[]>([])
const primaryUnitId = ref('')
const userForm = reactive<SavePdmUserInput>({ username: '', displayName: '', role: '', roles: [], isActive: true, companyId: '', crossCompanyView: false, accessibleCompanyIds: [], password: '' })
const userCapabilities = ref(new Map<string, ManagedPdmUser>())
const statusActionPending = ref(false)
const statusRefresh = ref(0)
const deleteReferencesPending = ref(false)
const deactivateLoadError = ref('')
const deleteLoadError = ref('')
const statusLoadError = computed(() => [deactivateLoadError.value, deleteLoadError.value].filter(Boolean).join(' '))

const canManageOrganization = computed(() => props.permissions.includes('settings.organization.manage'))
const canDeleteOrganizationUnit = computed(() => props.active && canManageOrganization.value && props.permissions.includes('settings.organization.delete'))
const canViewRoles = computed(() => props.permissions.includes('system.role.view'))
const canEditRoles = computed(() => props.permissions.includes('system.role.edit'))
const canManageUsers = computed(() => canManageOrganization.value && canEditRoles.value)
const hasDeactivatePermission = computed(() => props.permissions.includes(userAccountPermissions.deactivate))
const hasDeletePermission = computed(() => props.permissions.includes(userAccountPermissions.delete))
const showStatusActions = computed(() => hasDeactivatePermission.value || hasDeletePermission.value)
const activeCompany = computed(() => props.directory.organizations.find(item => item.id === props.activeOrganizationId))
const activeCompanyUnits = computed(() => props.directory.units.filter(unit => unit.organizationId === props.activeOrganizationId))
const activeCompanyUnitIds = computed(() => new Set(activeCompanyUnits.value.map(unit => unit.id)))
const membershipsByUsername = computed(() => {
  const grouped = new Map<string, OrganizationDirectory['memberships']>()
  for (const membership of props.directory.memberships) {
    if (!activeCompanyUnitIds.value.has(membership.unitId)) continue
    const key = membership.username.toLocaleLowerCase('zh-CN')
    const entries = grouped.get(key)
    if (entries) entries.push(membership)
    else grouped.set(key, [membership])
  }
  return grouped
})
const managementAccess = ref<UserManagementAccess | null>(null)
const managementLoading = ref(false)
const managementError = ref('')
const managementAttempt = ref(0)
const accountAccess = computed(() => new Map(managementAccess.value?.accounts.filter(account => account.canViewAccount)
  .map(account => [account.username.toLowerCase(), account])))
const scopedUsers = computed(() => props.directory.users.filter(user =>
  userCompanyId(user) === props.activeOrganizationId && accountAccess.value.has(user.username.toLowerCase())))
const activeCompanies = computed(() => props.directory.organizations.filter(item => item.isActive !== false))
const destinationAccess = ref<UserManagementAccess | null>(null)
const destinationError = ref('')
const destinationAttempt = ref(0)
const formAccess = computed(() => {
  if (!userDialog.value || userForm.companyId === props.activeOrganizationId) return managementAccess.value
  return destinationAccess.value?.companyId === userForm.companyId ? destinationAccess.value : null
})
const assignableCodes = computed(() => new Set(formAccess.value?.assignableRoleCodes.map(code => code.toLowerCase())))
const roleLabels = computed(() => new Map(props.roleDirectory.roles.map(item => [item.role.toLowerCase(), item.name])))
const assignableRoles = computed(() => props.roleDirectory.roles
  .filter(role => assignableCodes.value.has(role.role.toLowerCase()))
  .sort(compareRoleNames))
const unavailableFormRoles = computed(() => formAccess.value
  ? userForm.roles.filter(role => !assignableCodes.value.has(role.toLowerCase())).map(roleName) : [])
const passwordChangeSchedule = computed(() => managementAccess.value?.passwordChangeSchedule)
const savingPasswordChangeSchedule = ref(false)
const canCreateAccount = computed(() => canManageUsers.value && managementAccess.value?.canCreateAccount === true)
const canSaveEditedAccount = computed(() => editingUsername.value
  ? canManageUsers.value && accountAccess.value.get(editingUsername.value.toLowerCase())?.canEditAccount === true
  : canCreateAccount.value)
const manageableCompanies = computed(() => new Set(managementAccess.value?.manageableCompanyIds ?? []))
const adjustableCompanies = computed(() => new Set(formAccess.value?.adjustableScopeCompanyIds ?? []))
const originalUser = computed(() => props.directory.users.find(user => user.username === editingUsername.value))
const savedScope = computed(() => originalUser.value?.accessibleCompanyIds ?? [])
const lockedScope = computed(() => savedScope.value.filter(id => id !== userForm.companyId && !adjustableCompanies.value.has(id)))
const homeCompanyOptions = computed(() => activeCompanies.value.filter(company =>
  company.id === userForm.companyId || manageableCompanies.value.has(company.id)))
const canSubmitUser = computed(() => canSaveEditedAccount.value && formAccess.value !== null
  && (userForm.companyId === props.activeOrganizationId || manageableCompanies.value.has(userForm.companyId))
  && (Boolean(editingUsername.value) || formAccess.value.canCreateAccount) && !unavailableFormRoles.value.length)
function canEditUserMemberships(username: string) {
  return canManageOrganization.value && accountAccess.value.get(username.toLowerCase())?.canEditMemberships === true
}
function canClearUserMemberships(username: string) {
  return canManageOrganization.value && accountAccess.value.get(username.toLowerCase())?.canClearMemberships === true
    && memberships(username).length > 0
}
function canOpenMembership(user: PdmUser) {
  return canClearUserMemberships(user.username) || (user.isActive && activeUnits.value.length > 0 && canEditUserMemberships(user.username))
}
const accessibleCompanyOptions = computed(() => {
  const options = props.directory.organizations.filter(company => company.id !== userForm.companyId
    && (company.isActive !== false && adjustableCompanies.value.has(company.id) || lockedScope.value.includes(company.id)))
    .map(({ id, name }) => ({ id, name }))
  for (const id of lockedScope.value) {
    if (!options.some(option => option.id === id)) options.push({ id, name: '原有授权公司（名称未提供）' })
  }
  return options
})
function setAccessibleCompanies(ids: string[]) {
  userForm.accessibleCompanyIds = [...new Set([...lockedScope.value, ...ids.filter(id => adjustableCompanies.value.has(id) && id !== userForm.companyId)])]
}
const availableSections = computed<Section[]>(() => [
  'users',
  canViewRoles.value && 'roles',
  canManageOrganization.value && 'organization',
  canManageOrganization.value && 'companies',
].filter((item): item is Section => Boolean(item)))
const filteredUsers = computed(() => {
  const normalized = query.value.trim().toLocaleLowerCase('zh-CN')
  if (!normalized) return scopedUsers.value
  return scopedUsers.value.filter(user => matchesUserSearch(user.displayName, normalized, user.username)
    || `${user.username} ${user.displayName} ${roleNames(user)} ${primaryUnitName(user.username)}`.toLocaleLowerCase('zh-CN').includes(normalized))
})
const filteredUserRows = computed(() => filteredUsers.value.map(user => ({
  user, capability: userCapabilities.value.get(user.username), access: accountAccess.value.get(user.username.toLowerCase()),
})))
const activeUnits = computed(() => activeCompanyUnits.value.filter(unit => unit.isActive))
const canToggleUserActive = computed(() => {
  const editedUser = scopedUsers.value.find(user => user.username === editingUsername.value)
  return !editedUser?.isActive || hasDeactivatePermission.value && userCapabilities.value.get(editedUser.username)?.canDeactivate === true
})

watch(availableSections, sections => { if (!sections.includes(activeSection.value)) activeSection.value = sections[0] ?? 'users' }, { immediate: true })
const needsManagementAccess = computed(() => props.active !== false && ['users', 'organization'].includes(activeSection.value))
function refreshManagementAccess() {
  userCapabilities.value = new Map()
  managementAttempt.value++
}
onMounted(() => window.addEventListener('pdm-authorization-changed', refreshManagementAccess))
onBeforeUnmount(() => window.removeEventListener('pdm-authorization-changed', refreshManagementAccess))
watch([needsManagementAccess, () => props.token, () => props.activeOrganizationId, () => props.currentUsername,
  () => props.permissions, () => props.directory.users, () => props.roleDirectory.roles, managementAttempt],
async ([needed, token, companyId, username], previous, onCleanup) => {
  managementAccess.value = null
  managementError.value = ''
  managementLoading.value = false
  if (!needed || token !== previous[1] || companyId !== previous[2] || username !== previous[3]) {
    userDialog.value = false
    membershipDialog.value = false
  }
  if (!needed || !token || !companyId) return
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  managementLoading.value = true
  try {
    const access = await readUserManagementAccess(token, companyId, controller.signal)
    if (controller.signal.aborted) return
    if (access.companyId !== companyId) throw new Error('返回的维护范围与当前公司不一致，请重试。')
    managementAccess.value = access
    if (userDialog.value && !canSaveEditedAccount.value) userDialog.value = false
    if (membershipDialog.value && (!selectedUser.value || !canOpenMembership(selectedUser.value))) membershipDialog.value = false
  } catch (error) {
    if (controller.signal.aborted) return
    if (error instanceof PdmApiError && (error.status === 401 || error.status === 403)) {
      userDialog.value = false
      membershipDialog.value = false
      managementError.value = error.status === 401 ? '登录已过期，请重新登录。' : '当前账号没有查看此公司账号维护范围的权限。'
    } else {
      managementError.value = error instanceof PdmApiError && error.status === 404
        ? '当前服务版本未提供账号维护权限，请更新服务后重试。'
        : userErrorMessage(error instanceof Error ? error.message : '无法读取账号维护权限，请重试。')
    }
  } finally {
    if (!controller.signal.aborted) managementLoading.value = false
  }
}, { immediate: true })
const destinationCompany = computed(() => userDialog.value && props.platformAdministrator && managementAccess.value &&
  userForm.companyId !== props.activeOrganizationId ? userForm.companyId : '')
watch([destinationCompany, () => props.token, managementAttempt, destinationAttempt], async ([companyId, token], _, onCleanup) => {
  destinationAccess.value = null
  destinationError.value = ''
  if (!companyId || !token) return
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  try {
    const access = await readUserManagementAccess(token, companyId, controller.signal, true)
    if (controller.signal.aborted) return
    if (access.companyId !== companyId) throw new Error('返回的角色范围与目标公司不一致，请重试。')
    destinationAccess.value = access
  } catch (error) {
    if (!controller.signal.aborted) destinationError.value = userErrorMessage(error instanceof Error ? error.message : '无法读取目标公司的角色范围，请重试。')
  }
})
watch(() => userForm.companyId, companyId => {
  userForm.accessibleCompanyIds = userForm.accessibleCompanyIds.filter(id => id !== companyId)
})
const visibleSection = computed(() => props.active === false ? undefined : activeSection.value)
watch([visibleSection, () => props.token, () => props.activeOrganizationId, hasDeactivatePermission, hasDeletePermission,
  () => props.directory.users, statusRefresh, managementAttempt], ([section, token, companyId, canDeactivate, canDelete], previous, onCleanup) => {
  if (section !== previous[0] || token !== previous[1] || companyId !== previous[2] || canDeactivate !== previous[3] || canDelete !== previous[4]) {
    userCapabilities.value = new Map()
  }
  deactivateLoadError.value = ''
  deleteLoadError.value = ''
  deleteReferencesPending.value = false
  if (section !== 'users' || !token || !companyId || (!canDeactivate && !canDelete)) return

  const controller = new AbortController()
  const { signal } = controller
  onCleanup(() => controller.abort())
  deleteReferencesPending.value = canDelete
  let fullResultReceived = false

  async function load(checkDeleteReferences: boolean, accessToken: string) {
    try {
      const accounts = await listUserAccountOperations(accessToken, checkDeleteReferences, signal)
      if (signal.aborted || (!checkDeleteReferences && fullResultReceived)) return
      const scoped = accounts.filter(account => account.companyId === companyId)
      if (checkDeleteReferences) {
        fullResultReceived = true
        deactivateLoadError.value = ''
        userCapabilities.value = new Map(scoped.map(account => [account.username, account]))
      } else {
        const confirmed = userCapabilities.value
        userCapabilities.value = new Map(scoped.map(account => {
          const previous = account.deleteReason ? undefined : confirmed.get(account.username)
          return [account.username, { ...account, canDelete: previous?.canDelete === true,
            deleteReason: account.deleteReason ?? previous?.deleteReason, deleteMemberships: previous?.deleteMemberships,
            canCheckDelete: previous?.canCheckDelete }]
        }))
      }
    } catch (error) {
      if (signal.aborted || (!checkDeleteReferences && fullResultReceived)) return
      const reason = error instanceof Error ? userErrorMessage(error.message) : '请重新打开用户设置后重试。'
      if (checkDeleteReferences) {
        deleteLoadError.value = `无法检查账号的删除引用。${reason}`
        for (const [username, account] of userCapabilities.value) userCapabilities.value.set(username, { ...account, canDelete: false, canCheckDelete: false })
      } else {
        deactivateLoadError.value = `无法读取账号的停用状态。${reason}`
        for (const [username, account] of userCapabilities.value) userCapabilities.value.set(username, { ...account, canDeactivate: false })
      }
    } finally {
      if (!signal.aborted && checkDeleteReferences) deleteReferencesPending.value = false
    }
  }

  if (canDeactivate) void load(false, token)
  if (canDelete) void load(true, token)
}, { immediate: true })

function roleName(role: string) { return roleLabels.value.get(role.toLowerCase()) || '角色名称待补充' }
function roleNames(user: PdmUser) {
  const names = accountAccess.value.get(user.username.toLowerCase())?.roleNames
  return names?.length ? names.join('、') : (user.roles?.length ? user.roles : [user.role]).map(roleName).join('、')
}
function unitById(id?: string) { return props.directory.units.find(item => item.id === id) }
function companyName(id?: string) { return props.directory.organizations.find(item => item.id === id)?.name ?? '—' }
function unitPathNames(id: string) {
  const names: string[] = []
  let current = unitById(id)
  while (current) { names.unshift(current.name); current = unitById(current.parentUnitId) }
  return names
}
function unitPath(id: string) { return unitPathNames(id).join(' / ') }
function memberships(username: string) { return membershipsByUsername.value.get(username.toLocaleLowerCase('zh-CN')) ?? [] }
function primaryMembership(username: string) { return memberships(username).find(item => item.isPrimary) }
function userCompanyId(user: PdmUser) { return user.companyId ?? unitById(primaryMembership(user.username)?.unitId)?.organizationId }
function primaryUnitName(username: string) { const item = primaryMembership(username); return item ? unitPath(item.unitId) : '未分配' }
function otherMemberships(username: string) { return memberships(username).filter(item => !item.isPrimary) }
function isCurrentUser(user: PdmUser) { return user.username.toLocaleLowerCase('zh-CN') === props.currentUsername.toLocaleLowerCase('zh-CN') }

async function changeCompanyPasswordSchedule(enabled: boolean) {
  const { token, activeOrganizationId } = props
  const access = managementAccess.value
  const status = access?.passwordChangeSchedule
  if (!token || access?.companyId !== activeOrganizationId || !status?.accountCount || savingPasswordChangeSchedule.value) return
  if (enabled === (status.pendingCount > 0)) return

  savingPasswordChangeSchedule.value = true
  try {
    try {
      const company = companyName(activeOrganizationId)
      const message = enabled
        ? `“${company}”当前已有 ${status.accountCount} 个账号。确认要求这些账号在下次登录时修改密码？当前会话可继续使用。`
        : `确认取消“${company}”尚有 ${status.pendingCount} 个账号待完成的改密要求？`
      await ElMessageBox.confirm(message, enabled ? '启用下次登录改密' : '取消下次登录改密', {
        type: 'warning', confirmButtonText: enabled ? '确认启用' : '确认取消', cancelButtonText: '返回',
      })
    } catch { return }

    if (props.token !== token || props.activeOrganizationId !== activeOrganizationId || managementAccess.value !== access) return
    const result = await setCompanyPasswordChangeSchedule(token, activeOrganizationId, enabled, status.version)
    if (props.token === token && props.activeOrganizationId === activeOrganizationId && managementAccess.value === access)
      managementAccess.value = { ...access, passwordChangeSchedule: result }
    ElMessage.success(enabled ? `已设置 ${result.pendingCount} 个账号下次登录改密` : '已取消本次尚未完成的改密要求')
  } catch (error) {
    if (props.token === token && props.activeOrganizationId === activeOrganizationId) refreshManagementAccess()
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '保存改密要求失败，请重试。'))
  } finally {
    savingPasswordChangeSchedule.value = false
  }
}

function openUser(user?: PdmUser) {
  if (user ? !canManageUsers.value || !accountAccess.value.get(user.username.toLowerCase())?.canEditAccount : !canCreateAccount.value) return
  editingUsername.value = user?.username ?? ''
  Object.assign(userForm, user
    ? { username: user.username, displayName: user.displayName, role: user.role, roles: [...(user.roles ?? [user.role])], isActive: user.isActive, companyId: user.companyId ?? props.activeOrganizationId, crossCompanyView: Boolean(user.crossCompanyView), accessibleCompanyIds: [...(user.accessibleCompanyIds ?? [])], password: '' }
    : { username: '', displayName: '', role: '', roles: [], isActive: true, companyId: props.activeOrganizationId, crossCompanyView: false, accessibleCompanyIds: [], password: '' })
  userDialog.value = true
}

async function saveUser() {
  if (unavailableFormRoles.value.length) return ElMessage.warning('请先移除当前公司不可分配的角色。')
  if (!canSubmitUser.value) return ElMessage.warning('账号维护权限已变化，请重新读取后再保存。')
  if (!userForm.username.trim() || !userForm.displayName.trim()) return ElMessage.warning('请填写账号和姓名')
  if (!userForm.roles.length) return ElMessage.warning('请至少选择一个系统角色')
  if (!userForm.companyId) return ElMessage.warning('请选择主公司')
  if (!editingUsername.value && !userForm.password) return ElMessage.warning('请为新账号设置密码。')
  try {
    const updatedScope = userForm.crossCompanyView ? [...new Set(userForm.accessibleCompanyIds.filter(id => id !== userForm.companyId))] : []
    const accessibleCompanyIds = props.platformAdministrator ? updatedScope : [...savedScope.value]
    const changedScope = [...accessibleCompanyIds.filter(id => !savedScope.value.includes(id)), ...savedScope.value.filter(id => id !== userForm.companyId && !accessibleCompanyIds.includes(id))]
    if (changedScope.some(id => !adjustableCompanies.value.has(id))) return ElMessage.warning('可调整的公司范围已变化，请重新打开表单核对。')
    const crossCompanyView = props.platformAdministrator ? accessibleCompanyIds.length > 0 : Boolean(originalUser.value?.crossCompanyView)
    await props.onSaveUser({ ...userForm, role: userForm.roles[0], crossCompanyView, accessibleCompanyIds }, !editingUsername.value)
    userDialog.value = false
    ElMessage.success(editingUsername.value ? '用户资料已保存' : '用户已创建')
  } catch (error) { ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '用户保存失败')) }
}

function openMembership(user: PdmUser) {
  if (!canOpenMembership(user)) return
  selectedUser.value = user
  const current = memberships(user.username)
  membershipUnits.value = current.map(item => item.unitId)
  primaryUnitId.value = current.find(item => item.isPrimary)?.unitId ?? membershipUnits.value[0] ?? ''
  membershipDialog.value = true
}

async function saveMemberships() {
  if (!canEditUserMemberships(selectedUser.value?.username ?? '')) return ElMessage.warning('当前没有维护此用户组织关系的权限。')
  if (!selectedUser.value || !membershipUnits.value.length || !primaryUnitId.value || !membershipUnits.value.includes(primaryUnitId.value)) return ElMessage.warning('请选择所属部门和主部门')
  const companies = new Set(membershipUnits.value.map(id => unitById(id)?.organizationId).filter(Boolean))
  if (companies.size > 1) return ElMessage.warning('一个用户的组织关系必须在同一公司内')
  try {
    await props.onUpdateMemberships(selectedUser.value.username, membershipUnits.value, primaryUnitId.value)
    membershipDialog.value = false
    ElMessage.success('组织关系已保存')
  } catch (error) { ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '组织关系保存失败')) }
}

async function clearMemberships(user: PdmUser) {
  if (clearingMemberships.value || props.pending || !canClearUserMemberships(user.username)) return false
  const { token, activeOrganizationId } = props
  clearingMemberships.value = true
  try {
    await ElMessageBox.confirm(`确认清除“${user.displayName || '姓名待补充'}”的全部部门归属？该账号将显示为未分配。`, '清除部门归属',
      { type: 'warning', confirmButtonText: '确认清除', cancelButtonText: '取消', confirmButtonClass: 'pdm-danger-confirm' })
    if (props.pending || props.token !== token || props.activeOrganizationId !== activeOrganizationId || !canClearUserMemberships(user.username)) return false
    await props.onUpdateMemberships(user.username, [], null)
    statusRefresh.value++
    ElMessage.success('部门归属已清除')
    return true
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '部门归属清除失败'))
    return false
  } finally { clearingMemberships.value = false }
}

async function clearSelectedMemberships() {
  if (selectedUser.value && await clearMemberships(selectedUser.value)) membershipDialog.value = false
}

async function resetPassword(user: PdmUser) {
  if (!canManageUsers.value || isCurrentUser(user) || !accountAccess.value.get(user.username.toLowerCase())?.canResetPassword) return
  try {
    await ElMessageBox.confirm(`确认将“${user.displayName}”的密码重置为 11111111？该账号当前登录状态将立即失效。`, '重置密码', { type: 'warning', confirmButtonText: '确认重置', cancelButtonText: '取消' })
    if (!accountAccess.value.get(user.username.toLowerCase())?.canResetPassword) return
    await props.onResetPassword(user.username)
    ElMessage.success('密码已重置为 11111111')
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '密码重置失败'))
  }
}

async function changeUserStatus(user: PdmUser, action: 'deactivate' | 'delete') {
  const isDelete = action === 'delete'
  const { token, activeOrganizationId } = props
  const allowed = (allowPrecheck = false) => {
    const capability = userCapabilities.value.get(user.username)
    return props.active && activeSection.value === 'users' && props.token === token && props.activeOrganizationId === activeOrganizationId
      && accountAccess.value.has(user.username.toLowerCase()) && !isCurrentUser(user)
      && (isDelete ? hasDeletePermission.value && (capability?.canDelete || allowPrecheck && capability?.canCheckDelete)
        : hasDeactivatePermission.value && capability?.canDeactivate)
  }
  if (props.pending || statusActionPending.value || !allowed(true)) return
  const actionName = isDelete ? '删除' : '停用'
  const name = user.displayName || '姓名待补充'
  statusActionPending.value = true
  try {
    if (isDelete && token && userCapabilities.value.get(user.username)?.canCheckDelete) {
      const [checked] = await listUserAccountOperations(token, true, new AbortController().signal, user.username)
      if (!allowed(true)) return
      if (!checked || checked.username.toLowerCase() !== user.username.toLowerCase() || checked.companyId !== activeOrganizationId)
        throw new Error('无法核对该账号的删除条件，请刷新后重试。')
      userCapabilities.value.set(user.username, checked)
      if (!checked.canDelete) {
        ElMessage.warning(checked.deleteReason || '当前无法删除此账号，请刷新后重试。')
        return
      }
    }
    if (!allowed()) return
    const deleteMemberships = isDelete ? userCapabilities.value.get(user.username)?.deleteMemberships ?? [] : []
    const confirmedIds = deleteMemberships.map(item => item.unitId)
    const explanation = isDelete
      ? (confirmedIds.length ? `将解除以下部门归属：${deleteMemberships.map(item => unitById(item.unitId) ? unitPath(item.unitId) : item.name).join('、')}。该账号及其角色分配、账号偏好将一并删除，无法恢复。`
        : '该账号及其角色分配、账号偏好将一并删除，无法恢复。')
      : '该账号将无法登录，已登录的会话将失效，角色和授权配置将保留。'
    await ElMessageBox.confirm(`确认${actionName}“${name}”的账号？${explanation}`, `${actionName}用户`, {
      type: 'warning', confirmButtonText: confirmedIds.length ? '解除并删除' : `确认${actionName}`, cancelButtonText: '取消', confirmButtonClass: 'pdm-danger-confirm',
    })
    if (!allowed()) return
    if (isDelete) {
      const currentIds = userCapabilities.value.get(user.username)?.deleteMemberships?.map(item => item.unitId) ?? []
      if (currentIds.length !== confirmedIds.length || confirmedIds.some(id => !currentIds.includes(id))) {
        ElMessage.warning('部门归属已变化，请重新确认删除。')
        return
      }
      if (confirmedIds.length) await props.onDeleteUser(user.username, confirmedIds)
      else await props.onDeleteUser(user.username)
    } else await props.onDeactivateUser(user.username)
    ElMessage.success(`用户已${actionName}`)
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    statusRefresh.value++
    ElMessage.error(error instanceof Error ? userErrorMessage(error.message) : `用户${actionName}失败，请刷新后重试。`)
  } finally {
    statusActionPending.value = false
  }
}
</script>

<template>
  <section class="pdm-project-manager pdm-user-settings" aria-label="用户设置">
    <nav class="user-settings-tabs pdm-tabs" aria-label="用户设置功能">
      <button type="button" :class="{ 'is-active': activeSection === 'users' }" @click="activeSection='users'">用户</button>
      <button v-if="availableSections.includes('roles')" type="button" :class="{ 'is-active': activeSection === 'roles' }" @click="activeSection='roles'">权限中心</button>
      <button v-if="availableSections.includes('organization')" type="button" :class="{ 'is-active': activeSection === 'organization' }" @click="activeSection='organization'">组织关系</button>
      <button v-if="availableSections.includes('companies')" type="button" :class="{ 'is-active': activeSection === 'companies' }" @click="activeSection='companies'">公司管理</button>
    </nav>

    <section v-if="activeSection !== 'roles'" class="pdm-panel user-company-context" aria-label="当前公司主体">
      <CompanyNameField :name="activeCompany?.name"><select :value="activeOrganizationId" aria-label="选择当前公司主体" @change="emit('updateActiveOrganizationId', ($event.target as HTMLSelectElement).value)">
        <option v-for="company in directory.organizations.filter(item => item.isActive !== false)" :key="company.id" :value="company.id">{{ company.name }}</option>
      </select></CompanyNameField>
    </section>

    <div v-if="needsManagementAccess && managementError" class="user-permission-note" role="alert">
      {{ managementError }} <button type="button" class="pdm-secondary-action" @click="refreshManagementAccess">重试</button>
    </div>
    <p v-else-if="managementLoading" class="user-permission-note" role="status">正在读取账号维护范围…</p>
    <section v-if="activeSection === 'users'" class="pdm-panel user-directory" data-pdm-native-scroll aria-label="用户列表">
      <header class="user-directory-heading">
        <div><h2>用户</h2><p>仅显示主公司为当前公司的账号；平台级账号可授权用户访问其他公司。</p></div>
        <div class="user-directory-actions">
          <SearchField><input v-model="query" type="search" placeholder="搜索账号、姓名、角色或部门" aria-label="搜索用户"></SearchField>
          <template v-if="canCreateAccount">
            <el-checkbox v-if="passwordChangeSchedule" :model-value="passwordChangeSchedule.pendingCount > 0"
              :disabled="savingPasswordChangeSchedule || !passwordChangeSchedule.accountCount"
              @click.capture.prevent="changeCompanyPasswordSchedule(passwordChangeSchedule.pendingCount === 0)">
              当前公司账号下次登录须改密<span v-if="passwordChangeSchedule.pendingCount">（待改 {{ passwordChangeSchedule.pendingCount }}）</span>
            </el-checkbox>
            <button type="button" class="pdm-primary-action" @click="openUser()">新建用户</button>
          </template>
        </div>
      </header>
      <div class="user-table-scroll">
        <table class="pdm-project-table" :class="{ 'user-table--status-actions': showStatusActions }" :data-pdm-min-width="showStatusActions ? 920 : 820">
          <colgroup><col v-for="column in (canManageUsers ? 6 : 5)" :key="column"><col class="user-status-column"><col class="user-actions-column"></colgroup>
          <thead><tr><th v-if="canManageUsers">账号</th><th>姓名</th><th>角色</th><th>公司</th><th>主部门</th><th>兼任部门</th><th aria-label="状态">状态<small v-if="deleteReferencesPending" class="user-delete-check" role="status">检查删除引用…</small></th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="{ user, capability, access } in filteredUserRows" :key="user.username">
              <td v-if="canManageUsers" :title="user.username">{{ user.username }}</td>
              <td><PersonName :name="user.displayName || '姓名待补充'" /></td>
              <td class="user-role-names" :title="roleNames(user)">{{ roleNames(user) }}</td>
              <td :title="companyName(user.companyId ?? undefined)"><CompanyName :name="companyName(user.companyId ?? undefined)" /></td>
              <td :title="primaryUnitName(user.username)"><DepartmentName :names="unitPathNames(primaryMembership(user.username)?.unitId ?? '')" separator=" / " fallback="未分配" /></td>
              <td :title="otherMemberships(user.username).map(item => unitPath(item.unitId)).join('、')">
                <template v-for="(item, index) in otherMemberships(user.username)" :key="item.unitId"><template v-if="index">、</template><DepartmentName :names="unitPathNames(item.unitId)" separator=" / " /></template>
                <template v-if="!otherMemberships(user.username).length">—</template>
              </td>
              <td>
                <div class="user-row-actions user-status-actions">
                  <span class="pdm-status" :class="user.isActive ? 'is-ok' : 'is-warn'">{{ user.isActive ? '启用' : '停用' }}</span>
                  <template v-if="!isCurrentUser(user)">
                    <button v-if="hasDeactivatePermission && user.isActive && capability?.canDeactivate" type="button" class="pdm-text-action" :disabled="pending || statusActionPending" @click="changeUserStatus(user, 'deactivate')">停用</button>
                    <span v-else-if="hasDeactivatePermission && user.isActive && capability?.deactivateReason" :title="capability.deactivateReason">
                      <button type="button" class="pdm-text-action" disabled :aria-label="`停用不可用。${capability.deactivateReason}`">停用</button>
                    </span>
                    <button v-if="hasDeletePermission && (capability?.canDelete || capability?.canCheckDelete)" type="button" class="pdm-text-action pdm-danger-action" :disabled="pending || statusActionPending" @click="changeUserStatus(user, 'delete')">删除</button>
                    <span v-else-if="hasDeletePermission && capability?.deleteReason" :title="capability.deleteReason">
                      <button type="button" class="pdm-text-action pdm-danger-action" disabled :aria-label="`删除不可用。${capability.deleteReason}`">删除</button>
                    </span>
                  </template>
                </div>
              </td>
              <td><div class="user-row-actions">
                <button v-if="canManageUsers && access?.canEditAccount" type="button" class="pdm-text-action" @click="openUser(user)">编辑</button>
                <button v-if="canOpenMembership(user)" type="button" class="pdm-text-action" @click="openMembership(user)">组织关系</button>
                <button v-if="canManageUsers && access?.canResetPassword && !isCurrentUser(user)" type="button" class="pdm-text-action" @click="resetPassword(user)">重置密码</button>
              </div></td>
            </tr>
          </tbody>
        </table>
      </div>
      <p v-if="managementAccess && !filteredUsers.length" class="pdm-empty-info">没有符合条件的用户。</p>
      <p v-if="statusLoadError" class="user-permission-note" role="status">{{ statusLoadError }}</p>
      <p v-if="!canManageUsers" class="user-permission-note">当前账号可查看用户；新建、编辑及角色分配需要同时拥有组织维护和角色修改权限。</p>
    </section>

    <slot v-else-if="activeSection === 'roles'" name="permissions" />

    <OrganizationSettings v-else-if="activeSection === 'organization'" :can-edit-user-memberships="canEditUserMemberships" :user-role-names="roleNames" embedded mode="organization"
      :can-clear-user-memberships="canClearUserMemberships" :on-clear-memberships="clearMemberships"
      :active-company-id="activeOrganizationId" :directory="directory" :token="token" :pending="pending" :can-delete-unit="canDeleteOrganizationUnit"
      :on-save-organization="onSaveOrganization" :on-save-unit="onSaveUnit" :on-delete-unit="onDeleteUnit"
      :on-update-memberships="onUpdateMemberships" :on-update-managers="onUpdateManagers" @update:active-company-id="emit('updateActiveOrganizationId', $event)" />
    <OrganizationSettings v-else :can-edit-user-memberships="canEditUserMemberships" embedded mode="companies" :active-company-id="activeOrganizationId" :directory="directory" :token="token" :pending="pending" :on-save-organization="onSaveOrganization" :on-save-unit="onSaveUnit" :on-update-memberships="onUpdateMemberships" :on-update-managers="onUpdateManagers" @update:active-company-id="emit('updateActiveOrganizationId', $event)" />

    <el-dialog v-model="userDialog" :title="editingUsername ? '编辑用户' : '新建用户'" width="560px">
      <div class="user-form">
        <label>账号<input v-model="userForm.username" :disabled="Boolean(editingUsername)" maxlength="100" autocomplete="off"></label>
        <label>姓名<input v-model="userForm.displayName" maxlength="100"></label>
        <p v-if="destinationError" role="alert">{{ destinationError }} <button type="button" class="pdm-secondary-action" @click="destinationAttempt++">重试</button></p>
        <p v-else-if="destinationCompany && !formAccess" role="status">正在读取目标公司的角色范围…</p>
        <p v-if="unavailableFormRoles.length" class="user-permission-note" role="status">请移除当前公司不可分配的角色（{{ unavailableFormRoles.join('、') }}）后再保存。</p>
        <label>系统角色<el-select aria-label="系统角色" v-model="userForm.roles" :disabled="!formAccess" multiple filterable style="width:100%"><el-option v-for="role in assignableRoles" :key="role.role" :label="role.name" :value="role.role" /></el-select><small>可多选；第一个角色作为兼容主角色，实际权限按所有角色合并。</small></label>
        <label>主公司<CompanyNameField :name="activeCompanies.find(company => company.id === userForm.companyId)?.name"><select v-model="userForm.companyId" :disabled="!platformAdministrator || homeCompanyOptions.length < 2"><option v-for="company in homeCompanyOptions" :key="company.id" :value="company.id">{{ company.name }}</option></select></CompanyNameField></label>
        <template v-if="platformAdministrator">
          <label class="user-checkbox"><input v-model="userForm.crossCompanyView" type="checkbox" :disabled="!formAccess || lockedScope.length > 0 || !accessibleCompanyOptions.length"> 允许跨公司访问</label>
          <label v-if="userForm.crossCompanyView">可访问公司<el-select :model-value="userForm.accessibleCompanyIds" :disabled="!formAccess" multiple filterable @update:model-value="setAccessibleCompanies" style="width:100%"><template #label="{ label }"><CompanyName :name="label" /></template><el-option v-for="company in accessibleCompanyOptions" :key="company.id" :label="company.name" :value="company.id" :disabled="!adjustableCompanies.has(company.id)"><CompanyName :name="company.name" /></el-option></el-select></label>
          <small v-if="userForm.crossCompanyView && lockedScope.length">已授权但当前无权调整的公司将保留。</small>
          <small v-if="userForm.crossCompanyView">主公司始终可访问。其他公司的访问范围由权限中心和此处配置共同决定。</small>
        </template>
        <label v-if="!editingUsername">初始密码<input v-model="userForm.password" type="password" minlength="8" autocomplete="new-password"></label>
        <label class="user-checkbox"><input v-model="userForm.isActive" type="checkbox" :disabled="!canToggleUserActive"> 启用账号</label>
        <small v-if="!editingUsername">请单独设置密码。至少 8 位，须包含字母和数字，不得包含 upton（不区分大小写）。</small>
      </div>
      <template #footer><button type="button" class="pdm-secondary-action" @click="userDialog=false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending || !canSubmitUser" @click="saveUser">{{ pending ? '保存中…' : '保存' }}</button></template>
    </el-dialog>

    <el-dialog v-model="membershipDialog" :title="`组织关系 · ${selectedUser?.displayName ?? ''}`" width="620px">
      <div class="user-form"><label>所属部门<el-select v-model="membershipUnits" :disabled="clearingMemberships || !selectedUser || !canEditUserMemberships(selectedUser.username)" multiple filterable style="width:100%"><template #label="{ value }"><DepartmentName :names="unitPathNames(String(value))" separator=" / " /></template><el-option v-for="unit in activeUnits" :key="unit.id" :label="`${companyName(unit.organizationId)} / ${unitPath(unit.id)}`" :value="unit.id"><CompanyName :name="companyName(unit.organizationId)" /> / <DepartmentName :names="unitPathNames(unit.id)" separator=" / " /></el-option></el-select></label><label>主部门<el-select v-model="primaryUnitId" :disabled="clearingMemberships || !selectedUser || !canEditUserMemberships(selectedUser.username)" style="width:100%"><template #label="{ value }"><DepartmentName :names="unitPathNames(String(value))" separator=" / " /></template><el-option v-for="unitId in membershipUnits" :key="unitId" :label="unitPath(unitId)" :aria-label="unitPath(unitId)" :value="unitId"><DepartmentName :names="unitPathNames(unitId)" separator=" / " /></el-option></el-select></label><small>已分配部门时须指定一个主部门。</small></div>
      <template #footer><button v-if="selectedUser && canClearUserMemberships(selectedUser.username)" type="button" class="pdm-danger-action" :disabled="pending || clearingMemberships" @click="clearSelectedMemberships">清除部门归属</button><button type="button" class="pdm-secondary-action" @click="membershipDialog=false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending || clearingMemberships || !canEditUserMemberships(selectedUser?.username ?? '')" @click="saveMemberships">保存</button></template>
    </el-dialog>
  </section>
</template>

<style scoped>
.pdm-user-settings { min-height: 0; }
.user-settings-tabs { display: flex; gap: 28px; margin-bottom: 12px; padding: 0 16px; border: 1px solid var(--pdm-border); border-radius: 7px; background: var(--pdm-surface); }
.user-settings-tabs button { min-width: 74px; min-height: var(--pdm-tab-primary); border: 0; border-bottom: 2px solid transparent; border-radius: 0; background: transparent; color: var(--pdm-text); cursor: pointer; }
.user-settings-tabs button:hover { color:var(--pdm-text); }.user-settings-tabs button:focus-visible { outline: 2px solid var(--pdm-theme-accent-focus); outline-offset: -3px; }
.user-settings-tabs button.is-active { border-bottom-color: var(--pdm-blue); background: transparent; color:var(--pdm-text); font-weight: 500; }
.user-company-context { display: grid; grid-template-columns: minmax(0, 390px); margin-bottom: 12px; padding: 12px 16px; }
.user-company-context select { min-height: 36px; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 10px; background: var(--pdm-surface); color: var(--pdm-text); }
.user-directory { min-height: 0; display: flex; flex: 1 1 auto; flex-direction: column; padding: 16px; overflow: hidden; }
.user-table-scroll td.user-role-names { white-space: normal; overflow-wrap: anywhere; text-overflow: clip; }
.user-directory-heading { display: flex; align-items: center; justify-content: space-between; gap: 16px; margin-bottom: 12px; }.user-directory-heading h2 { margin: 0 0 4px; font-size: var(--pdm-font-size-heading); }.user-directory-heading p { margin: 0; color: var(--pdm-muted); font-size: 11px; }
.user-directory-actions { display: flex; align-items: center; gap: 8px; }.user-directory-actions input { width: 280px; min-height: 36px; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 11px; background: var(--pdm-surface); color: var(--pdm-text); }
.user-table-scroll { width: 100%; min-height: 0; flex: 1 1 auto; overflow: auto; }.user-table-scroll table { width: 100%; min-width: 820px; table-layout: fixed; }.user-table-scroll table:not(.pdm-columns-resized) > colgroup > col.user-actions-column { width: 200px !important; }.user-table-scroll td { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.user-table-scroll .user-table--status-actions { min-width: 920px; }
.user-table-scroll .user-table--status-actions:not(.pdm-columns-resized) > colgroup > .user-status-column { width: 152px !important; }
.user-row-actions { display: flex; align-items: center; justify-content: center; gap: 8px; white-space: nowrap; }.user-row-actions > button { flex: none; }.user-permission-note { margin: 12px 0 0; color: var(--pdm-muted); font-size: 11px; }
.user-status-actions { gap: 4px; flex-wrap: wrap; }
.user-delete-check { margin-inline-start: 6px; color: var(--pdm-muted); font-weight: normal; white-space: nowrap; }
.user-form { display: grid; gap: 14px; }.user-form label { display: grid; gap: 7px; color: var(--pdm-text-soft); font-size: 12px; }.user-form input:not([type='checkbox']), .user-form select { min-height: 38px; border: 1px solid var(--pdm-border); border-radius: 6px; padding: 0 10px; background: var(--pdm-surface); }.user-form input:disabled { background: var(--pdm-surface-muted); color: var(--pdm-muted); }.user-form small { color: var(--pdm-muted); line-height: 1.4; }.user-form .user-checkbox { display: flex; align-items: center; gap: 8px; }
@media (max-width: 900px) { .user-directory-heading { align-items: stretch; flex-direction: column; }.user-directory-actions input { width: 100%; }.user-directory-actions { align-items: stretch; }.user-settings-tabs button { min-width: 0; flex: 1; } }
</style>
