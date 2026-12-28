<script setup lang="ts">
import DepartmentSelectField from './DepartmentSelectField.vue'
import PersonName from './PersonName.vue'
import { computed, ref, toRaw, watch } from 'vue'
import { ChevronRight } from '@lucide/vue'
import { ElMessageBox } from 'element-plus'
import { ElMessage } from '../statusMessage'
import { PdmApiError } from '../api'
import { diagnosticRequestId } from '../clientDiagnostics'
import { getAuthorization, saveAuthorization, previewAuthorization, previewAuthorizationScope, type AuthorizationScopePreview, type AuthorizationAssignment, type AuthorizationDirectory, type AuthorizationSettings, type AuthorizationDecision, type AuthorizationGrant, type AuthorizationRoleCategory } from '../authorization'
import { compareRoleNames } from '../roleOrder'
import {
  applyProjectRelationMode, assignedProjectScope, authorizationRelationGroups, authorizationRelationLabel, bomMasterApplyPermission,
  createRelationDraft, historicalScopeDescription, isApplicationBudgetPermission, isNamedCompanyScope, isRoleProjectScope, projectRelationDisplayScopes,
  mainDesignerMode, projectRelationModesFor, projectScopeForMode,
  recommendsProjectStaffingRestriction, relationOptionSelection, scopesForRelationOptions, type ProjectRelationMode,
} from '../authorizationRelations'
import { authorizationNavigationGroups, permissionNavigationLocation } from '../authorizationNavigation'
import { displayPermissionGroups, sortPermissionRows } from '../authorizationPermissionGroups'
import { displayPrerequisites, presentAuthorizationPermission } from '../authorizationPermissionPresentation'
import { isNameplateFieldPermission } from '../authorizationNameplatePresentation'
import AuthorizationRelationChoices from './AuthorizationRelationChoices.vue'
import type { PermissionDefinition, RolePermissionSettings } from '../types'

const props = defineProps<{ token: string; companyId: string; roles?: readonly Pick<RolePermissionSettings, 'role' | 'isSystem' | 'userCount'>[] }>()
const pages = [
  { key: 'templates', label: '角色管理' },
  { key: 'assignments', label: '人员授权' },
  { key: 'preview', label: '权限检查' },
] as const
const assignmentSources = [
  { key: 'all', label: '全部授权' },
  { key: 'inherited', label: '公司角色' },
  { key: 'direct', label: '指定授权' },
] as const
const resultFilters = [
  { key: 'all', label: '全部结果' },
  { key: 'allowed', label: '允许' },
  { key: 'denied', label: '未授权' },
] as const
const projectDownloadPermission = 'project.content.download'
const data = ref<AuthorizationDirectory>()
const draft = ref<AuthorizationSettings>()
const loading = ref(false)
const saving = ref(false)
const error = ref('')
const tab = ref<typeof pages[number]['key']>('templates')
const selected = ref('')
const selectedCategory = ref('')
const expandedEntry = ref('')
const templateSearch = ref('')
const uncategorizedRole = ':uncategorized'
const roleCategoryFilter = ref('')
const categoryEditor = ref<AuthorizationRoleCategory[]>()
const categoryEditorError = ref('')
const pendingRoleCategories = ref(new Map<string, string>())
const categoryRolePicker = ref<{ categoryId: string; query: string; roleKeys: string[] }>()
const permissionSearch = ref('')
const userSearch = ref('')
const username = ref('')
const assignmentSource = ref<typeof assignmentSources[number]['key']>('all')
const assignmentTemplateKey = ref('')
const projectSearch = ref('')
const projectId = ref('')
const resultSearch = ref('')
const resultFilter = ref<typeof resultFilters[number]['key']>('all')
const decisions = ref<AuthorizationDecision[]>([])
const checking = ref(false)
const checkError = ref('')
const relationEdit = ref<{ code: string } & ReturnType<typeof createRelationDraft>>()
const scopePreview = ref<AuthorizationScopePreview>()
const scopeLoading = ref(false)
const scopeError = ref('')
const readOnlyPreview = ref<ReturnType<typeof buildReadOnlyPreview>>()
const copyPermissionsOpen = ref(false)
const copySourceKey = ref('')
let generation = 0
let checkRequest = 0

function matches(query: string, ...labels: (string | undefined)[]) {
  return labels.join(' ').toLowerCase().includes(query.trim().toLowerCase())
}

const template = computed(() => draft.value?.templates.find(t => t.key === selected.value))
const grantsByCode = computed(() => new Map(template.value?.grants.map(grant => [grant.permission, grant])))
const changed = computed(() => JSON.stringify(draft.value) !== JSON.stringify(data.value?.settings))
const roleChanged = computed(() => JSON.stringify(draft.value?.templates) !== JSON.stringify(data.value?.settings.templates))
const editable = computed(() => data.value?.canEdit && !saving.value && !loading.value)
const deleteBlockedReason = computed(() => {
  const selectedTemplate = template.value
  if (!selectedTemplate) return ''
  const canRetire = data.value?.removableLegacyRoleKeys?.includes(selectedTemplate.key)
  if (selectedTemplate.automaticRelationship && !canRetire) return '自动授权角色可停用。'
  const role = props.roles?.find(item => item.role === selectedTemplate.roleCode)
  if (role?.isSystem && !canRetire) return '系统预置角色不能删除。'
  if (role?.userCount) return '请先在用户设置中解除该角色的分配。'
  if (draft.value?.assignments.some(assignment => assignment.templateKey === selected.value)) return '请先撤销该角色的指定授权。'
  return ''
})
const roleCategories = computed(() => draft.value?.roleCategories ?? [])
const roleCategoryNames = computed(() => new Map(roleCategories.value.map(category => [category.id, category.name])))
const editorCategoryNames = computed(() => new Map(categoryEditor.value?.map(category => [category.id, category.name])))
const pickerCategoryName = computed(() => editorCategoryNames.value.get(categoryRolePicker.value?.categoryId ?? '')?.trim())
const pickerRoles = computed(() => {
  const picker = categoryRolePicker.value
  if (!picker) return []
  return (draft.value?.templates ?? []).flatMap(role => {
    const categoryId = pendingRoleCategories.value.get(role.key) ?? role.categoryId
    const categoryName = editorCategoryNames.value.get(categoryId ?? '') || '未分类'
    return categoryId === picker.categoryId || !matches(picker.query, role.name, categoryName)
      ? [] : [{ key: role.key, name: role.name, categoryName }]
  }).sort((a, b) => compareRoleNames(a, b))
})
const categoryFilterValue = (categoryId?: string | null) => categoryId || uncategorizedRole
const filteredTemplates = computed(() =>
  (draft.value?.templates ?? [])
    .filter(role => (!roleCategoryFilter.value || categoryFilterValue(role.categoryId) === roleCategoryFilter.value) &&
      matches(templateSearch.value, role.name, roleCategoryNames.value.get(role.categoryId ?? '')))
    .sort((a, b) => compareRoleNames(a, b)),
)
const roleGroups = computed(() => {
  const groups = [...roleCategories.value, { id: uncategorizedRole, name: '未分类' }]
    .map(category => ({ ...category, roles: [] as typeof filteredTemplates.value }))
  const byId = new Map(groups.map(group => [group.id, group]))
  for (const role of filteredTemplates.value) byId.get(categoryFilterValue(role.categoryId))?.roles.push(role)
  return groups.filter(group => group.roles.length)
})
const roleCategory = computed({
  get: () => template.value?.categoryId ?? '',
  set: (id: string) => {
    if (!editable.value || !template.value) return
    template.value.categoryId = id || null
    if (roleCategoryFilter.value) roleCategoryFilter.value = categoryFilterValue(id)
  },
})
const filteredUsers = computed(() => data.value?.users.filter(u => matches(userSearch.value, u.displayName, u.username)) ?? [])
const filteredProjects = computed(() => data.value?.projects.filter(p => matches(projectSearch.value, p.code, p.name)) ?? [])
const projectById = computed(() => new Map(data.value?.projects.map(project => [project.id, project])))
const currentProject = computed(() => projectById.value.get(projectId.value))
const projectContext = computed(() => currentProject.value ? `${currentProject.value.code} · ${currentProject.value.name}` : '公司级操作')
const permissionDefinitions = computed(() => (data.value?.permissions ?? [])
  .filter(definition => !template.value?.automaticRelationship || isApplicationBudgetPermission(definition.code))
  .map(presentAuthorizationPermission))
const permissionRows = computed(() => sortPermissionRows(permissionDefinitions.value, permissionNavigationLocation))
const matchingPermissions = computed(() => {
  const terms = permissionSearch.value.split(/[\s/／→>＞]+/).filter(Boolean)
  return permissionRows.value.filter(p => terms.every(term =>
    matches(term, p.name, p.catalogName, p.description ?? undefined,
      p.module, p.code, p.location.groupLabel, p.location.path, p.businessGroup.label)))
})
function inCategory(location: ReturnType<typeof permissionNavigationLocation>, key: string) {
  return !key || location.entryKey === key || location.sectionKey === key
}
const activeCategory = computed(() => (permissionSearch.value.trim() || template.value?.automaticRelationship) &&
  !matchingPermissions.value.some(p => inCategory(p.location, selectedCategory.value)) ? '' : selectedCategory.value)
const permissions = computed(() => matchingPermissions.value.filter(p => inCategory(p.location, activeCategory.value)))
const permissionGroups = computed(() => displayPermissionGroups(permissions.value, activeCategory.value))
const categoryPath = computed(() => {
  const selected = activeCategory.value
  const section = permissionRows.value.find(p => p.location.sectionKey === selected)
  if (section) return section.location.path
  return authorizationNavigationGroups.flatMap(group => group.items).find(item => item.key === selected)?.label ?? '全部模块'
})
type PermissionCount = { total: number; enabled: number }
type SectionCount = PermissionCount & { key: string; label: string }
const permissionNavigation = computed(() => {
  const entries = new Map<string, PermissionCount & { children: Map<string, SectionCount> }>()
  const all = { total: 0, enabled: 0 }
  for (const permission of matchingPermissions.value) {
    const { entryKey, sectionKey, sectionLabel } = permission.location
    const entry = entries.get(entryKey) ?? { total: 0, enabled: 0, children: new Map<string, SectionCount>() }
    const enabled = grant(permission.code)?.scopes.length ? 1 : 0
    entry.total++
    entry.enabled += enabled
    all.total++
    all.enabled += enabled
    if (sectionKey !== entryKey) {
      const section = entry.children.get(sectionKey) ?? { key: sectionKey, label: sectionLabel, total: 0, enabled: 0 }
      section.total++
      section.enabled += enabled
      entry.children.set(sectionKey, section)
    }
    entries.set(entryKey, entry)
  }
  const groups = authorizationNavigationGroups.map(group => ({
    key: group.key,
    label: group.label,
    entries: group.items.flatMap(item => {
      const entry = entries.get(item.key)
      return entry ? [{ key: item.key, label: item.label, total: entry.total, enabled: entry.enabled, sections: [...entry.children.values()] }] : []
    }),
  })).filter(group => group.entries.length)
  return { all, groups }
})
const visibleExpandedEntry = computed(() => {
  if (permissionSearch.value.trim() && !activeCategory.value) {
    const entries = permissionNavigation.value.groups.flatMap(group => group.entries)
    if (entries.length === 1 && entries[0]!.key !== expandedEntry.value) return entries[0]!.key
  }
  return expandedEntry.value
})
const scopes = computed(() => ({ ...data.value?.scopes, ...Object.fromEntries((draft.value?.positions ?? []).filter(p => !p.isSystem).map(p => [p.key, `${p.name}（项目分工）`])) }))
const selectedUser = computed(() => data.value?.users.find(u => u.username === username.value))
const directAssignments = computed(() => draft.value?.assignments.filter(a => a.companyId === props.companyId && a.username === username.value) ?? [])
const inherited = computed(() => {
  const user = selectedUser.value
  if (!user) return []
  const roles = new Set((user.roles?.length ? user.roles : [user.role]).map(role => role.toLowerCase()))
  return draft.value?.templates.filter(t => t.roleCode && roles.has(t.roleCode.toLowerCase())) ?? []
})
const sourceCounts = computed(() => ({
  all: inherited.value.length + directAssignments.value.length,
  inherited: inherited.value.length,
  direct: directAssignments.value.length,
}))
const assignmentTemplates = computed(() => draft.value?.templates.filter(t => t.isActive && !t.automaticRelationship) ?? [])
const canAddAssignment = computed(() => Boolean(editable.value && selectedUser.value && assignmentTemplates.value.some(t => t.key === assignmentTemplateKey.value)))
const showInherited = computed(() => assignmentSource.value !== 'direct')
const showDirect = computed(() => assignmentSource.value !== 'inherited')
const permissionByCode = computed(() => new Map(permissionDefinitions.value.map(p => [p.code, p])))
const missingPrerequisites = computed(() => new Map(permissionDefinitions.value
  .filter(permission => grant(permission.code)?.scopes.some(isEditableScope))
  .map(permission => [permission.code, displayPrerequisites(permission).filter(code =>
    permissionByCode.value.has(code) && !grant(code)?.scopes.some(isEditableScope))])))
const relationPermission = computed(() => relationEdit.value ? permissionByCode.value.get(relationEdit.value.code) : undefined)
const savedRelationScopes = computed(() => relationEdit.value ? grant(relationEdit.value.code)?.scopes ?? [] : [])
const chooseProjectRelationMode = computed(() => relationPermission.value?.scope === 'project'
  && !savedRelationScopes.value.some(isNamedCompanyScope))
const relationReady = computed(() => !chooseProjectRelationMode.value ||
  Boolean(relationEdit.value?.scopes.length && !scopeLoading.value && !scopeError.value))
const relationGroups = computed(() => {
  if (!relationPermission.value || chooseProjectRelationMode.value) return []
  return authorizationRelationGroups(relationPermission.value, scopes.value, draft.value?.positions ?? [], savedRelationScopes.value,
    data.value?.editableCompanyScope)
})
const savedGrants = computed(() => data.value?.settings.templates.find(role => role.key === selected.value)?.grants ?? [])
const savedByPermission = computed(() => new Map(savedGrants.value.map(grant => [grant.permission, grant.scopes])))
const historicalScopes = computed(() => {
  const positions = template.value?.projectPositionKeys?.map(key =>
    data.value?.roleProjectPositions?.find(position => position.key === key)?.name ?? '已停用分工') ?? []
  const descriptions = new Map<string, string>()
  for (const current of template.value?.grants ?? []) {
    if (permissionByCode.value.get(current.permission)?.scope !== 'project') continue
    const text = historicalScopeDescription(current.scopes, positions, scopes.value, current.permission)
    if (text) descriptions.set(current.permission, text)
  }
  return descriptions
})
const scopeChange = computed(() => {
  const edit = relationEdit.value
  const settings = data.value?.settings
  if (!edit || !settings || !chooseProjectRelationMode.value || !editable.value) return
  const previous = savedByPermission.value.get(edit.code)
  if (!previous?.length || previous.join() === edit.scopes.join()) return
  return { templateKey: selected.value, permission: edit.code, scopes: [...edit.scopes], revision: settings.revision }
})
watch(scopeChange, async (change, _, invalidate) => {
  scopePreview.value = undefined
  scopeError.value = ''
  scopeLoading.value = Boolean(change)
  if (!change) return
  const controller = new AbortController()
  const { signal } = controller
  invalidate(() => controller.abort())
  try {
    const result = await previewAuthorizationScope(change, props.token, signal)
    if (!signal.aborted) scopePreview.value = result
  } catch (failure) {
    if (signal.aborted) return
    scopeError.value = failure instanceof PdmApiError && failure.status === 409
      ? '授权版本已变化，请取消本次选择，刷新权限中心后重新核对。'
      : '项目范围预览失败，请检查网络连接和权限后重试。'
  } finally {
    if (!signal.aborted) scopeLoading.value = false
  }
})
const projectOnlyRole = computed(() => Boolean(template.value?.projectAssignable || draft.value?.assignments.some(
  assignment => assignment.templateKey === selected.value && assignment.scope !== 'company',
)))
const hasVisibleReadOnly = computed(() => permissions.value.some(permission => permission.isReadOnly))
const hasVisibleEditableGrant = computed(() => permissions.value.some(
  permission => grant(permission.code)?.scopes.some(isEditableScope),
))

function isEditableScope(scope: string) {
  return !isNamedCompanyScope(scope) || scope === data.value?.editableCompanyScope
}

function canGrantInRole(permission: PermissionDefinition) {
  return !projectOnlyRole.value || permission.scope === 'project' || permission.code === 'account.dingtalk.bind'
}

const copySources = computed(() => (data.value?.settings.templates ?? [])
  .filter(role => role.key !== selected.value && !role.automaticRelationship)
  .sort((a, b) => compareRoleNames(a, b)))
const permissionCopy = computed(() => {
  const target = template.value
  const source = copySources.value.find(role => role.key === copySourceKey.value)
  if (!target || !source || target.automaticRelationship || !data.value) return

  const editableCompanyScope = data.value.editableCompanyScope
  const grants = new Map<string, AuthorizationGrant>()
  for (const grant of savedGrants.value) {
    const scopes = grant.scopes.filter(scope => isNamedCompanyScope(scope) && scope !== editableCompanyScope)
    if (scopes.length) grants.set(grant.permission, { permission: grant.permission, scopes })
  }
  let restricted = 0
  for (const grant of source.grants.filter(grant => grant.scopes.length)) {
    const permission = permissionByCode.value.get(grant.permission)
    const existing = savedByPermission.value.get(grant.permission) ?? []
    const fixed = existing.some(isNamedCompanyScope)
    if (!permission || !canGrantInRole(permission)) {
      restricted++
      continue
    }
    const allowed = grant.scopes.filter(scope => isNamedCompanyScope(scope) ? scope === editableCompanyScope : !fixed)
    if (allowed.length < grant.scopes.length) restricted++
    const retained = grants.get(grant.permission)?.scopes ?? []
    const scopes = [...new Set([...retained, ...allowed])]
    if (!allowed.length && fixed && grant.scopes.some(scope => !isNamedCompanyScope(scope))) {
      grants.set(grant.permission, { permission: grant.permission, scopes: [...existing] })
    } else if (scopes.length) {
      grants.set(grant.permission, { permission: grant.permission, scopes })
    }
  }
  return { grants: [...grants.values()], restricted }
})
const selectedRelationOptions = computed(() => {
  const chosen = relationEdit.value?.scopes ?? []
  return relationOptionSelection(chosen)
})
const previewRows = computed(() => decisions.value
  .filter(d => resultFilter.value === 'all' || d.allowed === (resultFilter.value === 'allowed'))
  .map(d => ({ ...d, definition: permissionByCode.value.get(d.permission) }))
  .filter(d => matches(resultSearch.value, d.definition?.name, d.definition?.catalogName, d.definition?.description ?? undefined, d.definition?.module, d.permission)))
const canCheck = computed(() => Boolean(selectedUser.value && data.value && !loading.value && !saving.value && !changed.value))

function selectCategory(entry: string, section = entry) {
  const collapse = entry === section && visibleExpandedEntry.value === entry
  selectedCategory.value = section
  expandedEntry.value = collapse ? '' : entry
}

function openProjectDownloadPermission() {
  const permission = permissionByCode.value.get(projectDownloadPermission)
  if (!permission) return
  const location = permissionNavigationLocation(permission)
  selectCategory(location.entryKey, location.sectionKey)
  permissionSearch.value = ''
}

function reset() {
  readOnlyPreview.value = undefined
  relationEdit.value = undefined
  categoryEditor.value = undefined
  copyPermissionsOpen.value = false
  copySourceKey.value = ''
  draft.value = data.value ? JSON.parse(JSON.stringify(data.value.settings)) : undefined
  if (roleCategoryFilter.value !== uncategorizedRole && !roleCategoryNames.value.has(roleCategoryFilter.value)) roleCategoryFilter.value = ''
  if (!draft.value?.templates.some(role => role.key === selected.value)) selected.value = draft.value?.templates[0]?.key ?? ''
}
async function load() {
  const run = ++generation
  readOnlyPreview.value = undefined
  relationEdit.value = undefined
  categoryEditor.value = undefined
  copyPermissionsOpen.value = false
  loading.value = true
  error.value = ''
  data.value = undefined
  draft.value = undefined
  try {
    const value = await getAuthorization(props.token)
    if (run !== generation) return
    data.value = value
    reset()
    if (!value.settings.templates.some(t => t.key === assignmentTemplateKey.value && t.isActive)) assignmentTemplateKey.value = ''
    if (!permissionRows.value.some(p => inCategory(p.location, selectedCategory.value))) selectCategory('')
    if (!value.users.some(u => u.username === username.value)) username.value = ''
    if (!value.projects.some(p => p.id === projectId.value)) projectId.value = ''
  }
  catch { if (run === generation) error.value = '权限配置读取失败，请重试；未读取成功时不会使用默认授权。' }
  finally { if (run === generation) loading.value = false }
}
function grant(code: string) { return grantsByCode.value.get(code) }
// 仅跟随本次申请权限自动补入的前置。已有授权和用户单独编辑过的前置保留原范围。
const masterDraftPrerequisites = new WeakSet<AuthorizationGrant>()
function openRelations(code: string) {
  const current = grant(code)
  if (current) relationEdit.value = { code, ...createRelationDraft(current.scopes, code) }
}
function editProjectRelationMode(mode: ProjectRelationMode) {
  const edit = relationEdit.value
  if (!editable.value || !edit) return
  if (!scopeError.value && edit.mode === mode && edit.scopes.length === 1
    && edit.scopes[0] === projectScopeForMode(mode)) return
  applyProjectRelationMode(edit, mode)
}
function setRelationScopes(options: string[]) {
  const edit = relationEdit.value
  if (!edit) return
  const next = scopesForRelationOptions(options)
  const added = next.find(key => !edit.scopes.includes(key))
  edit.scopes = added ? next.filter(key => isNamedCompanyScope(key) === isNamedCompanyScope(added)) : next
}
function finishRelations() {
  if (!relationReady.value) return
  const edit = relationEdit.value
  if (editable.value && edit) {
    const current = grant(edit.code)
    if (current) {
      if (current.scopes.join() !== edit.scopes.join()) {
        masterDraftPrerequisites.delete(toRaw(current))
        if (edit.code === bomMasterApplyPermission) {
          for (const item of template.value?.grants ?? [])
            if (masterDraftPrerequisites.has(toRaw(item))) item.scopes = [...edit.scopes]
        }
      }
      current.scopes = [
        ...current.scopes.filter(key => edit.scopes.includes(key)),
        ...edit.scopes.filter(key => !current.scopes.includes(key)),
      ]
    } else enablePermissions([edit.code], canGrantInRole, { permission: edit.code, scopes: edit.scopes })
  }
  relationEdit.value = undefined
}
function defaultPermissionScopes(code: string): string[] {
  const relationship = template.value?.automaticRelationship
  if (relationship) return isApplicationBudgetPermission(code) ? [relationship] : []
  const saved = savedByPermission.value.get(code) ?? []
  if (saved.some(isNamedCompanyScope)) return saved.filter(scope => isNamedCompanyScope(scope) && isEditableScope(scope))
  const permission = permissionByCode.value.get(code)
  if (code === bomMasterApplyPermission) return saved.length ? saved : [mainDesignerMode.scope]
  if (permission && recommendsProjectStaffingRestriction(permission)) return saved.length ? saved : [assignedProjectScope]
  return ['company']
}

function enablePermissions(codes: string[], include: (permission: PermissionDefinition) => boolean = () => true,
  explicit?: AuthorizationGrant, target = template.value) {
  if (!target) return 0
  const currentGrants = new Map(target.grants.map(item => [item.permission, item]))
  const seen = new Set<string>()
  const additions: AuthorizationGrant[] = []
  let activated = 0
  const add = (code: string, projectScopes?: string[], masterPrerequisite = false) => {
    const permission = permissionByCode.value.get(code)
    if (!permission || !include(permission) || seen.has(code)) return
    seen.add(code)
    const current = currentGrants.get(code)
    let grantedScopes = current?.scopes.filter(isEditableScope) ?? []
    if (!current?.scopes.some(isEditableScope)) {
      const usesInheritedScopes = projectScopes && permission.scope === 'project'
        && !savedByPermission.value.get(code)?.some(isNamedCompanyScope)
      const selectedScopes = explicit?.permission === code ? explicit.scopes
        : usesInheritedScopes ? projectScopes : defaultPermissionScopes(code)
      if (!selectedScopes.length) return
      if (!current) {
        const item = { permission: code, scopes: [...selectedScopes] }
        additions.push(item)
        if (masterPrerequisite && usesInheritedScopes) masterDraftPrerequisites.add(item)
      }
      else {
        current.scopes = [...current.scopes, ...selectedScopes]
        activated++
      }
      grantedScopes = selectedScopes.filter(isEditableScope)
    }
    const master = code === bomMasterApplyPermission
    const dependencyScopes = master || isNameplateFieldPermission(code) ? grantedScopes : projectScopes
    permission.dependencies?.forEach(dependency => add(dependency, dependencyScopes, master || masterPrerequisite))
  }
  codes.forEach(code => add(code))
  if (additions.length) target.grants.push(...additions)
  return additions.length + activated
}

function createPermissionCheck(allowNew: boolean, grants = grantsByCode.value) {
  const checked = new Map<string, boolean>()
  function check(code: string): boolean {
    const previous = checked.get(code)
    if (previous !== undefined) return previous
    checked.set(code, false)
    const permission = permissionByCode.value.get(code)
    const granted = grants.get(code)?.scopes.some(isEditableScope)
    const available = granted || (allowNew && permission && canGrantInRole(permission) && defaultPermissionScopes(code).length)
    const dependencies = permission && !allowNew ? displayPrerequisites(permission) : permission?.dependencies
    const allowed = Boolean(permission && available && (dependencies ?? []).every(check))
    checked.set(code, allowed)
    return allowed
  }
  return check
}

function removeVisibleGrants(nonReadOnly = false, target = template.value) {
  if (!target) return 0
  const visible = new Set(permissions.value
    .filter(permission => !nonReadOnly || !permission.isReadOnly)
    .map(permission => permission.code))
  let removed = 0
  const remaining: AuthorizationGrant[] = []
  for (const current of target.grants) {
    if (!visible.has(current.permission) || !current.scopes.some(isEditableScope)) {
      remaining.push(current)
      continue
    }
    const scopes = current.scopes.filter(scope => !isEditableScope(scope))
    if (scopes.length) remaining.push({ permission: current.permission, scopes })
    removed++
  }
  if (removed) target.grants = remaining
  return removed
}

function clearVisiblePermissions() {
  if (!editable.value) return
  const removed = removeVisibleGrants()
  if (removed) ElMessage.success(`已清空当前显示范围内的 ${removed} 项授权`)
}

function selectVisiblePermissions() {
  if (!editable.value || !template.value || !data.value) return
  const check = createPermissionCheck(true)
  const selected: string[] = []
  let scopeRestricted = 0
  for (const permission of permissions.value) {
    if (grant(permission.code)?.scopes.some(isEditableScope)) continue
    if (check(permission.code)) selected.push(permission.code)
    else scopeRestricted++
  }
  const added = enablePermissions(selected, canGrantInRole)
  const prerequisites = Math.max(0, added - selected.length)
  const messages: string[] = []
  if (selected.length) messages.push(`已勾选 ${selected.length} 项权限${prerequisites ? `，补选 ${prerequisites} 项前置权限` : ''}`)
  if (scopeRestricted) messages.push(`已跳过 ${scopeRestricted} 项适用范围受限的权限`)
  if (scopeRestricted) ElMessage.warning(messages.join('。'))
  else if (selected.length) ElMessage.success(messages[0]!)
  else ElMessage.info('当前显示范围内没有需要勾选的权限')
}

function buildReadOnlyPreview() {
  if (!editable.value || !template.value) return
  const target = { ...template.value, grants: template.value.grants.map(item => ({ ...item, scopes: [...item.scopes] })) }
  removeVisibleGrants(true, target)
  const readOnly = permissions.value.filter(permission => permission.isReadOnly)
  const selected = readOnly.filter(permission => grant(permission.code)?.scopes.some(isEditableScope)
    || (canGrantInRole(permission) && defaultPermissionScopes(permission.code).length))
  enablePermissions(selected.map(permission => permission.code),
    permission => !!permission.isReadOnly && canGrantInRole(permission), undefined, target)
  const after = new Map(target.grants.map(item => [item.permission, item]))
  const check = createPermissionCheck(false, after)
  const added: string[] = []
  const removed: string[] = []
  const sensitive: string[] = []
  const pending: string[] = []
  const visible = new Set(selected.map(permission => permission.code))
  for (const permission of permissionDefinitions.value) {
    const before = grant(permission.code)?.scopes.some(isEditableScope)
    const next = after.get(permission.code)?.scopes.some(isEditableScope)
    if (before && !next) removed.push(permission.name)
    if (!next || before && !visible.has(permission.code)) continue
    if (!before) added.push(permission.name)
    if (permission.sensitive) sensitive.push(permission.name)
    if (!check(permission.code)) pending.push(permission.name)
  }
  return { key: target.key, grants: target.grants, count: selected.length, added, removed, sensitive, pending,
    restricted: readOnly.length - selected.length }
}

function applyReadOnlyPreview() {
  const plan = readOnlyPreview.value
  if (!plan || !editable.value || template.value?.key !== plan.key) return
  template.value.grants = plan.grants
  readOnlyPreview.value = undefined
  const messages = [`当前范围已勾选 ${plan.count} 项只读权限`]
  if (plan.removed.length) messages.push(`已取消 ${plan.removed.length} 项非只读授权`)
  if (plan.pending.length) messages.push(`其中 ${plan.pending.length} 项需单独授予前置权限后生效`)
  if (plan.restricted) messages.push(`已跳过 ${plan.restricted} 项适用范围受限的权限`)
  if (plan.pending.length || plan.restricted) ElMessage.warning(messages.join('。'))
  else ElMessage.success(messages.join('。'))
}

function toggle(code: string, input: HTMLInputElement) {
  if (!editable.value || !template.value || !data.value) return
  const target = template.value
  // 直接选择项目操作时沿用批量勾选的范围约束，避免为项目模板自动补入公司操作。
  if (input.checked) enablePermissions([code], permission => permission.code === code || canGrantInRole(permission))
  else {
    const removed = new Set([code]); let expanded = true
    while (expanded) { expanded = false; for (const p of data.value.permissions) if (!removed.has(p.code) && p.dependencies?.some(d => removed.has(d))) { removed.add(p.code); expanded = true } }
    target.grants = target.grants.filter(g => !removed.has(g.permission))
  }
}
function openCopyPermissions() {
  if (!editable.value || template.value?.automaticRelationship || !copySources.value.length) return
  copySourceKey.value = ''
  copyPermissionsOpen.value = true
}

function applyPermissionCopy() {
  if (!editable.value || !template.value || !permissionCopy.value) return
  template.value.grants = permissionCopy.value.grants
  copyPermissionsOpen.value = false
}

function openRoleCategories() {
  if (!editable.value) return
  categoryEditor.value = roleCategories.value.map(category => ({ ...category }))
  categoryEditorError.value = ''
  pendingRoleCategories.value.clear()
  categoryRolePicker.value = undefined
}

function toggleCategoryRolePicker(categoryId: string) {
  if (!editable.value) return
  categoryRolePicker.value = categoryRolePicker.value?.categoryId === categoryId
    ? undefined : { categoryId, query: '', roleKeys: [] }
}

function addRolesToCategory() {
  const picker = categoryRolePicker.value
  if (!editable.value || !picker || !pickerCategoryName.value) return
  for (const key of picker.roleKeys) pendingRoleCategories.value.set(key, picker.categoryId)
  categoryRolePicker.value = undefined
}

function addRoleCategory() {
  if (!categoryEditor.value || categoryEditor.value.length >= 500) return
  categoryEditor.value.push({ id: `category-${diagnosticRequestId()}`, name: '' })
}

function applyRoleCategories() {
  if (!editable.value || !draft.value || !categoryEditor.value) return
  const categories = categoryEditor.value.map(category => ({ ...category, name: category.name.trim() }))
  const names = categories.map(category => category.name.toLowerCase())
  if (names.some(name => !name || name === '未分类') || new Set(names).size !== names.length) {
    categoryEditorError.value = '分类名称不能为空、重复或使用「未分类」。'
    return
  }
  const ids = new Set(categories.map(category => category.id))
  for (const role of draft.value.templates) {
    const categoryId = pendingRoleCategories.value.get(role.key) ?? role.categoryId
    if (categoryId) role.categoryId = ids.has(categoryId) ? categoryId : null
  }
  draft.value.roleCategories = categories
  if (roleCategoryFilter.value !== uncategorizedRole && !ids.has(roleCategoryFilter.value)) roleCategoryFilter.value = ''
  categoryEditor.value = undefined
}

function addRole(mode: 'new' | 'copy' | 'project') {
  if (!editable.value || !draft.value || changed.value) return
  const source = mode === 'new' ? undefined : template.value
  if (source?.automaticRelationship) return
  const projectOnly = mode === 'project'
  const baseName = source ? mode === 'project' ? `${source.name.slice(0, 69)}项目角色` : `${source.name.slice(0, 69)}副本` : '新角色'
  const names = new Set(draft.value.templates.map(role => role.name.toLowerCase()))
  let name = baseName
  for (let number = 2; names.has(name.toLowerCase()); number++) name = `${baseName}${number}`
  const key = `role-${diagnosticRequestId()}`
  const presets = data.value?.defaultRoleGrants ?? []
  const inherited = (source?.grants ?? []).filter(grant => !presets.some(preset => preset.permission === grant.permission)
    && (!projectOnly || permissionByCode.value.get(grant.permission)?.scope === 'project'))
  draft.value.templates.push({
    key, name, description: source?.description ?? '',
    grants: [...presets, ...inherited].map(grant => ({ permission: grant.permission, scopes: [...grant.scopes] })),
    roleCode: null, isActive: true, projectAssignable: projectOnly || Boolean(source?.projectAssignable),
    projectPositionKeys: source?.projectPositionKeys ? [...source.projectPositionKeys] : undefined,
    categoryId: source?.categoryId ?? (roleCategoryNames.value.has(roleCategoryFilter.value) ? roleCategoryFilter.value : null),
  })
  templateSearch.value = ''
  selected.value = key
}

function removeRole() {
  if (!editable.value || !draft.value || !template.value || changed.value || deleteBlockedReason.value) return
  draft.value.templates = draft.value.templates.filter(role => role.key !== selected.value)
}
function addAssignment() {
  const templateKey = assignmentTemplateKey.value
  if (!canAddAssignment.value || !draft.value) return
  if (directAssignments.value.some(a => a.templateKey === templateKey && a.scope === 'company')) return ElMessage.warning('该人员已有相同的公司范围授权')
  const raw = diagnosticRequestId().replaceAll('-', '')
  const id = `${raw.slice(0,8)}-${raw.slice(8,12)}-${raw.slice(12,16)}-${raw.slice(16,20)}-${raw.slice(20,32)}`
  draft.value.assignments.push({ id, username: username.value, templateKey, companyId: props.companyId, scope: 'company', targetId: null })
  assignmentSource.value = 'direct'
}
function revokeAssignment(id: string) {
  if (editable.value && draft.value) draft.value.assignments = draft.value.assignments.filter(a => a.id !== id)
}
function assignmentTarget(a: AuthorizationAssignment) {
  if (!a.targetId) return ''
  if (a.scope === 'department') return data.value?.departments.find(d => d.id === a.targetId)?.name ?? ''
  const project = projectById.value.get(a.targetId)
  return project ? `${project.code} · ${project.name}` : ''
}
function scopeLabel(key: string, permissionScope?: string, code?: string) {
  return authorizationRelationLabel(key, permissionScope, scopes.value, code)
}
function displayedScopes(code: string, permissionScope?: string) {
  const chosen = grant(code)?.scopes ?? []
  return permissionScope === 'project' ? projectRelationDisplayScopes(chosen, code) : relationOptionSelection(chosen)
}
function relationSummary(code: string, permissionScope?: string) {
  const chosen = displayedScopes(code, permissionScope)
  if (!chosen.length) return '选择适用关系'
  if (permissionScope === 'project' && chosen.includes('company')) return scopeLabel('company', permissionScope)
  const first = scopeLabel(chosen[0]!, permissionScope, code)
  return chosen.length > 1 ? first + ' +' + (chosen.length - 1) : first
}
const changes = computed(() => {
  if (!draft.value || !data.value) return []
  const rows: string[] = []
  const oldCategories = new Map(data.value.settings.roleCategories?.map(category => [category.id, category.name]))
  for (const category of roleCategories.value) {
    const previousName = oldCategories.get(category.id)
    if (!previousName) rows.push(`新增角色分类：${category.name}`)
    else if (previousName !== category.name) rows.push(`重命名角色分类：${previousName} → ${category.name}`)
    oldCategories.delete(category.id)
  }
  for (const name of oldCategories.values()) rows.push(`删除角色分类：${name}`)
  for (const t of draft.value.templates) {
    const old = data.value.settings.templates.find(o => o.key === t.key)
    if (!old) { rows.push(`新增角色：${t.name}`); continue }
    if (t.name !== old.name || t.description !== old.description) rows.push(`更新角色名称或说明：${old.name} → ${t.name}`)
    if ((t.categoryId ?? null) !== (old.categoryId ?? null)) rows.push(`角色分类：${t.name} → ${roleCategoryNames.value.get(t.categoryId ?? '') ?? '未分类'}`)
    if (t.projectAssignable !== old.projectAssignable) rows.push(`${t.projectAssignable ? '允许' : '禁止'}在项目中分配角色：${t.name}`)
    if (t.isActive !== old.isActive) rows.push(`${t.isActive ? '启用' : '停用'}角色：${t.name}`)
    if (JSON.stringify(t.projectPositionKeys ?? null) !== JSON.stringify(old.projectPositionKeys ?? null)) {
      const describePositions = (keys: string[]) => keys.map(key =>
        data.value?.roleProjectPositions?.find(position => position.key === key)?.name ?? '已停用项目分工').join('、') || '未配置'
      const before = old.projectPositionKeys ?? data.value.suggestedRoleProjectPositions?.[old.key] ?? []
      const affected = t.grants.filter(grant => grant.scopes.some(isRoleProjectScope)).length
      rows.push(`${t.name} · 项目分工：${describePositions(before)} → ${describePositions(t.projectPositionKeys ?? [])}（关联 ${affected} 项权限）`)
    }
    const codes = new Set([...t.grants, ...old.grants].map(g => g.permission))
    for (const code of codes) {
      const before = old.grants.find(g => g.permission === code)?.scopes ?? []; const after = t.grants.find(g => g.permission === code)?.scopes ?? []
      if (JSON.stringify(before) !== JSON.stringify(after)) {
        const permission = permissionByCode.value.get(code)
        const describeScopes = (keys: string[]) => keys.map(key => scopeLabel(key, permission?.scope, code)).join('、') || '未授权'
        rows.push(`${t.name} · ${permission?.name ?? code}：${describeScopes(before)} → ${describeScopes(after)}`)
      }
    }
  }
  for (const role of data.value.settings.templates)
    if (!draft.value.templates.some(item => item.key === role.key)) rows.push(`删除角色：${role.name}`)
  const describe = (a: AuthorizationSettings['assignments'][number]) => {
    const name = data.value?.users.find(u => u.username === a.username)?.displayName || '姓名待补充'
    const title = draft.value?.templates.find(t => t.key === a.templateKey)?.name ?? a.templateKey
    const target = a.scope === 'company' ? '当前公司' : a.scope === 'department' ? data.value?.departments.find(d => d.id === a.targetId)?.name : data.value?.projects.find(p => p.id === a.targetId)?.code
    return name + ' · ' + title + ' · ' + (target ?? '未选目标') + (a.scope === 'subtree' ? '及子项目' : '')
  }
  for (const a of draft.value.assignments) { const old = data.value.settings.assignments.find(x => x.id === a.id); if (!old) rows.push('新增授权：' + describe(a)); else if (JSON.stringify(a) !== JSON.stringify(old)) rows.push('调整授权：' + describe(old) + ' → ' + describe(a)) }
  for (const a of data.value.settings.assignments) if (!draft.value.assignments.some(x => x.id === a.id)) rows.push('撤销授权：' + describe(a))
  return rows
})
async function save() {
  if (!draft.value || !editable.value || !changed.value) return
  const run = generation; const token = props.token
  const deletedRole = data.value?.settings.templates.find(role => !draft.value?.templates.some(item => item.key === role.key))
  const message = deletedRole ? `保存后将删除角色「${deletedRole.name}」。` : `将保存 ${changes.value.length} 项配置变化。请核对待保存变更。`
  try { await ElMessageBox.confirm(message, '确认权限变更', { confirmButtonText: '保存生效', cancelButtonText: '继续核对', type: 'warning' }) } catch { return }
  if (run !== generation) return
  saving.value = true
  try {
    const presets = data.value?.defaultRoleGrants ?? []
    const templates = draft.value.templates.map(role => role.roleCode || role.automaticRelationship ? role : {
      ...role,
      grants: [...role.grants, ...presets
        .filter(preset => !role.grants.some(grant => grant.permission === preset.permission))
        .map(preset => ({ permission: preset.permission, scopes: [] }))],
    })
    const saved = await saveAuthorization({ ...draft.value, templates }, token)
    if (run !== generation) return
    if (data.value) data.value.settings = saved
    reset()
    decisions.value = []
    window.dispatchEvent(new Event('pdm-authorization-changed'))
    ElMessage.success('权限配置已保存并生效')
  }
  catch (e) { ElMessage.error(e instanceof Error ? e.message : '权限保存失败，请刷新配置后重试') }
  finally { saving.value = false }
}
async function check() {
  if (!canCheck.value || tab.value !== 'preview') return
  const request = ++checkRequest
  const person = username.value
  const project = projectId.value
  checking.value = true
  checkError.value = ''
  decisions.value = []
  try {
    const result = await previewAuthorization(person, project, props.token)
    if (request === checkRequest) decisions.value = result
  } catch (e) {
    if (request === checkRequest) checkError.value = e instanceof Error ? e.message : '权限检查失败，请重试。'
  } finally {
    if (request === checkRequest) checking.value = false
  }
}
watch([tab, username, projectId, canCheck], () => {
  if (tab.value === 'preview' && canCheck.value) void check()
  else {
    checkRequest++
    checking.value = false
    checkError.value = ''
    decisions.value = []
  }
})
watch(roleCategoryFilter, () => {
  if (!roleChanged.value && !filteredTemplates.value.some(role => role.key === selected.value))
    selected.value = filteredTemplates.value[0]?.key ?? ''
})
watch(() => [props.token, props.companyId], () => { void load() }, { immediate: true })
</script>

<template>
  <section class="pdm-project-manager authorization-center" data-pdm-native-scroll aria-label="权限中心" :aria-busy="loading || saving">
    <el-dialog v-if="categoryEditor" :model-value="true" title="角色分类维护" width="min(480px, calc(100vw - 24px))" append-to-body @close="categoryEditor = undefined">
      <div v-if="categoryEditor" class="authorization-role-category-editor">
        <div v-for="(category, index) in categoryEditor" :key="category.id">
          <div class="authorization-role-category-row">
            <input v-model="category.name" :aria-label="`分类名称 ${index + 1}`" placeholder="分类名称" maxlength="80" />
            <button type="button" class="pdm-secondary-action" :aria-label="`添加角色到${category.name}`" :disabled="!editable || !category.name.trim()"
              :aria-expanded="categoryRolePicker?.categoryId === category.id" @click="toggleCategoryRolePicker(category.id)">添加角色</button>
            <button type="button" class="pdm-secondary-action pdm-danger-action" :aria-label="`删除分类 ${category.name || index + 1}`"
              @click="categoryEditor.splice(index, 1)">删除</button>
          </div>
          <div v-if="categoryRolePicker?.categoryId === category.id && pickerCategoryName" class="authorization-category-role-picker" :aria-label="`添加角色到${pickerCategoryName}`" role="group">
            <input v-model="categoryRolePicker.query" type="search" aria-label="搜索可添加角色" placeholder="搜索角色或分类" />
            <div class="authorization-category-role-options">
              <label v-for="role in pickerRoles" :key="role.key" class="authorization-category-role-option">
                <input v-model="categoryRolePicker.roleKeys" type="checkbox" :value="role.key" :aria-label="`选择角色 ${role.name}`" />
                <span>{{ role.name }}</span><small>{{ role.categoryName }}</small>
              </label>
              <p v-if="!pickerRoles.length" class="authorization-empty">没有符合条件的角色。</p>
            </div>
            <div class="authorization-category-role-confirm">
              <span>已选 {{ categoryRolePicker.roleKeys.length }} 个角色</span>
              <button type="button" class="pdm-primary-action" :disabled="!editable || !categoryRolePicker.roleKeys.length" @click="addRolesToCategory">加入分类</button>
            </div>
          </div>
        </div>
        <p v-if="categoryEditorError" role="alert">{{ categoryEditorError }}</p>
        <p class="authorization-note">删除分类后，该分类下的角色移入「未分类」。</p>
        <button type="button" class="pdm-primary-action" :disabled="categoryEditor.length >= 500" @click="addRoleCategory">新增分类</button>
      </div>
      <template #footer>
        <el-button @click="categoryEditor = undefined">取消</el-button>
        <el-button type="primary" :disabled="!editable" @click="applyRoleCategories">应用到草稿</el-button>
      </template>
    </el-dialog>
    <el-dialog v-if="copyPermissionsOpen" v-model="copyPermissionsOpen" title="复制权限" width="min(460px, calc(100vw - 24px))" append-to-body>
      <div class="authorization-copy-permissions">
        <p>复制到当前角色 <strong>{{ template?.name }}</strong></p>
        <label>来源角色
          <select v-model="copySourceKey" aria-label="来源角色">
            <option disabled value="">请选择来源角色</option>
            <option v-for="role in copySources" :key="role.key" :value="role.key">{{ role.name }}</option>
          </select>
        </label>
        <p>复制会替换当前角色可编辑的权限和适用关系。点击「保存生效」提交。</p>
        <p v-if="permissionCopy?.restricted">有 {{ permissionCopy.restricted }} 项受公司范围或项目分配规则限制。</p>
      </div>
      <template #footer>
        <el-button @click="copyPermissionsOpen = false">取消</el-button>
        <el-button type="primary" :disabled="!editable || !permissionCopy" @click="applyPermissionCopy">复制到草稿</el-button>
      </template>
    </el-dialog>
    <el-dialog v-if="readOnlyPreview" :model-value="true" title="仅保留当前列表的只读权限"
      width="min(660px, calc(100vw - 24px))" append-to-body @close="readOnlyPreview = undefined">
      <div class="authorization-impact authorization-bulk-impact">
        <p>{{ template?.name }} · {{ categoryPath }}<span v-if="permissionSearch.trim()"> · 筛选“{{ permissionSearch.trim() }}”</span></p>
        <p>将取消当前列表中可修改的非只读授权，勾选只读权限并补选所需的只读前置。保存后才会生效。</p>
        <p>新增 {{ readOnlyPreview.added.length }} 项 · 取消 {{ readOnlyPreview.removed.length }} 项 · 涉及敏感只读 {{ readOnlyPreview.sensitive.length }} 项</p>
        <p v-if="readOnlyPreview.added.length"><strong>新增授权</strong> {{ readOnlyPreview.added.join('、') }}</p>
        <p v-if="readOnlyPreview.removed.length"><strong>取消授权</strong> {{ readOnlyPreview.removed.join('、') }}</p>
        <p v-if="readOnlyPreview.sensitive.length"><strong>敏感只读</strong> {{ readOnlyPreview.sensitive.join('、') }}</p>
        <p v-if="readOnlyPreview.pending.length"><strong>缺少前置</strong> {{ readOnlyPreview.pending.join('、') }}</p>
        <p v-if="readOnlyPreview.restricted">受适用范围限制，跳过 {{ readOnlyPreview.restricted }} 项。</p>
      </div>
      <template #footer>
        <el-button @click="readOnlyPreview = undefined">取消</el-button>
        <el-button type="primary" data-pdm-primary :disabled="!editable || !readOnlyPreview" @click="applyReadOnlyPreview">应用到草稿</el-button>
      </template>
    </el-dialog>
    <el-dialog :model-value="!!relationEdit" :title="relationPermission ? '适用关系 · ' + relationPermission.name : '适用关系'"
      width="min(820px, calc(100vw - 24px))" append-to-body @close="relationEdit = undefined">
      <div v-if="relationEdit" class="authorization-scope-picker">
        <fieldset v-if="chooseProjectRelationMode" class="authorization-scope-group">
          <legend>适用范围</legend>
          <div class="authorization-scope-mode-options">
            <label v-for="mode in projectRelationModesFor(relationEdit.code)" :key="mode.key" class="authorization-scope-mode">
              <input type="radio" name="authorization-project-relation-mode" :checked="relationEdit.mode === mode.key"
                :disabled="!editable" :aria-label="mode.label" @click="editProjectRelationMode(mode.key)" @change="editProjectRelationMode(mode.key)" />
              <span><strong>{{ mode.label }}</strong><small>{{ mode.description }}</small></span>
            </label>
          </div>
        </fieldset>
        <div v-if="chooseProjectRelationMode && historicalScopes.has(relationEdit.code)" class="authorization-impact">
          <p>历史规则按{{ historicalScopes.get(relationEdit.code) }}匹配。重新选择范围将替换此规则。</p>
        </div>
        <div v-if="scopeChange" class="authorization-impact" aria-live="polite" :aria-busy="scopeLoading">
          <p>以本公司该角色的在职人员为准，仅比较已保存规则与本次范围。统计已考虑其他授权，同一项目可能有人获得权限、有人失去权限。</p>
          <p v-if="scopeLoading">正在核对受影响的项目…</p>
          <p v-else-if="scopeError" role="alert">{{ scopeError }}
            <button type="button" class="pdm-link-button" @click="editProjectRelationMode(relationEdit.mode)">重试</button>
          </p>
          <template v-else-if="scopePreview">
            <p><strong>新增 {{ scopePreview.added.length }} 个项目</strong> {{ scopePreview.added.map(item => item.code).join('、') }}</p>
            <p><strong>减少 {{ scopePreview.removed.length }} 个项目</strong> {{ scopePreview.removed.map(item => item.code).join('、') }}</p>
          </template>
        </div>
        <div v-if="relationGroups.length">
          <fieldset v-for="group in relationGroups" :key="group.title" class="authorization-scope-group">
            <legend>{{ group.title }}</legend>
            <AuthorizationRelationChoices :model-value="selectedRelationOptions" :options="group.options" :disabled="!editable" @update:model-value="setRelationScopes" />
          </fieldset>
        </div>
      </div>
      <template #footer>
        <div class="authorization-scope-footer">
          <span v-if="editable">完成后请在权限中心保存生效。</span>
          <el-button :class="{ 'pdm-danger-action': editable }" @click="relationEdit = undefined">{{ editable ? '取消' : '关闭' }}</el-button>
          <el-button v-if="editable" type="primary" data-pdm-primary :disabled="!relationReady" @click="finishRelations">完成</el-button>
        </div>
      </template>
    </el-dialog>
    <header class="authorization-toolbar">
      <nav v-if="draft && data" class="pdm-tabs authorization-tabs" aria-label="权限中心功能">
        <button
          v-for="page in pages"
          :key="page.key"
          type="button"
          :class="{ 'is-active': tab === page.key }"
          :aria-pressed="tab === page.key"
          :disabled="roleChanged && page.key !== 'templates'"
          @click="tab = page.key"
        >{{ page.label }}</button>
      </nav>
      <div class="authorization-toolbar-actions">
        <span v-if="draft">配置版本 {{ draft.revision }}</span>
        <button type="button" class="pdm-secondary-action" :disabled="loading || saving || changed" @click="load">刷新</button>
      </div>
    </header>
    <p v-if="error" role="alert">{{ error }}</p>
    <p v-if="loading" role="status">正在读取权限配置…</p>

    <template v-if="draft && data">
      <div class="authorization-grid" :class="{ 'authorization-grid--templates': tab === 'templates', 'authorization-grid--preview': tab === 'preview' }">
        <section v-if="tab === 'templates'" class="authorization-pane" aria-label="角色列表">
          <div class="authorization-detail-head">
            <h3>角色列表</h3>
            <button class="pdm-primary-action" :disabled="!editable || changed" @click="addRole('new')">新增角色</button>
          </div>
          <input v-model="templateSearch" type="search" aria-label="搜索角色" placeholder="搜索角色" />
          <div class="authorization-role-category-controls">
            <select v-model="roleCategoryFilter" aria-label="筛选角色分类" :disabled="roleChanged">
              <option value="">全部分类</option>
              <option v-for="category in roleCategories" :key="category.id" :value="category.id">{{ category.name }}</option>
              <option :value="uncategorizedRole">未分类</option>
            </select>
            <button v-if="data.canEdit" type="button" class="pdm-secondary-action" :disabled="!editable" @click="openRoleCategories">分类维护</button>
          </div>
          <div class="authorization-list authorization-role-list">
            <div v-for="group in roleGroups" :key="group.id" class="authorization-category-group" role="group" :aria-label="group.name">
              <p class="authorization-category-heading">{{ group.name }}</p>
              <button v-for="item in group.roles" :key="item.key" type="button" class="authorization-pick"
                :aria-pressed="selected === item.key" :disabled="roleChanged && selected !== item.key" @click="selected = item.key">
                <span>{{ item.name }}</span>
                <small v-if="!item.isActive">已停用</small>
              </button>
            </div>
            <p v-if="!filteredTemplates.length" class="authorization-empty">没有符合条件的角色。</p>
          </div>
        </section>

        <section v-else class="authorization-pane" aria-label="人员列表">
          <h3>人员</h3>
          <input v-model="userSearch" type="search" aria-label="搜索人员" placeholder="姓名／账号" />
          <div class="authorization-list">
            <button
              v-for="user in filteredUsers"
              :key="user.username"
              type="button"
              class="authorization-pick"
              :aria-pressed="username === user.username"
              @click="username = user.username"
            >
              <span><PersonName :name="user.displayName" /></span>
              <small v-if="!user.isActive">已停用</small>
            </button>
            <p v-if="!filteredUsers.length" class="authorization-empty">没有符合条件的人员。</p>
          </div>
        </section>

        <section v-if="tab === 'templates'" class="authorization-pane" aria-label="权限模块">
          <h3>按导航分类</h3>
          <input v-model="permissionSearch" type="search" aria-label="搜索权限" placeholder="搜索权限" />
          <button type="button" class="authorization-pick" title="已授权／权限项" :aria-pressed="!activeCategory" @click="selectCategory('')">
            <span>全部模块</span><small class="authorization-count">{{ permissionNavigation.all.enabled }}/{{ permissionNavigation.all.total }}</small>
          </button>
          <nav class="authorization-list authorization-categories" aria-label="权限分类">
            <div v-for="group in permissionNavigation.groups" :key="group.key" class="authorization-category-group">
              <p v-if="group.label" class="authorization-category-heading">{{ group.label }}</p>
              <div v-for="entry in group.entries" :key="entry.key">
                <button
                  type="button"
                  class="authorization-pick authorization-category-entry"
                  :aria-pressed="activeCategory === entry.key"
                  :aria-expanded="entry.sections.length ? visibleExpandedEntry === entry.key : undefined"
                  @click="selectCategory(entry.key)"
                >
                  <span class="authorization-category-label"><ChevronRight v-if="entry.sections.length" :size="13" aria-hidden="true" />{{ entry.label }}</span>
                  <small class="authorization-count">{{ entry.enabled }}/{{ entry.total }}</small>
                </button>
                <div v-if="entry.sections.length && visibleExpandedEntry === entry.key" class="authorization-category-children" role="group" :aria-label="entry.label + '子页'">
                  <button v-for="section in entry.sections" :key="section.key" type="button" class="authorization-pick" :aria-pressed="activeCategory === section.key" @click="selectCategory(entry.key, section.key)">
                    <span>{{ section.label }}</span><small class="authorization-count">{{ section.enabled }}/{{ section.total }}</small>
                  </button>
                </div>
              </div>
            </div>
          </nav>
        </section>

        <section v-else-if="tab === 'assignments'" class="authorization-pane" aria-label="授权来源">
          <h3>授权来源</h3>
          <div class="authorization-list">
            <button
              v-for="source in assignmentSources"
              :key="source.key"
              type="button"
              class="authorization-pick"
              :aria-pressed="assignmentSource === source.key"
              @click="assignmentSource = source.key"
            ><span>{{ source.label }}</span><small class="authorization-count">{{ sourceCounts[source.key] }}</small></button>
          </div>
        </section>

        <section v-else class="authorization-pane" aria-label="检查范围">
          <h3>检查范围</h3>
          <input v-model="projectSearch" type="search" aria-label="搜索项目" placeholder="项目号／名称" />
          <div class="authorization-list">
            <button type="button" class="authorization-pick" :aria-pressed="!projectId" @click="projectId = ''">公司级操作</button>
            <button
              v-for="project in filteredProjects"
              :key="project.id"
              type="button"
              class="authorization-pick"
              :aria-pressed="projectId === project.id"
              @click="projectId = project.id"
            ><span>{{ project.code }}<small>{{ project.name }}</small></span></button>
            <p v-if="!filteredProjects.length" class="authorization-empty">没有符合条件的项目。</p>
          </div>
        </section>

        <section v-if="tab === 'templates'" class="authorization-pane authorization-detail" aria-label="权限设置">
          <div class="authorization-detail-head">
            <div>
              <h3>{{ categoryPath }} · 权限设置</h3>
              <p v-if="template" class="authorization-note">{{ template.name }}</p>
            </div>
          </div>
          <template v-if="template">
            <div class="authorization-filters authorization-template-fields">
              <label>角色名称<input v-model="template.name" :disabled="!editable" maxlength="80" /></label>
              <label>分类
                <select v-model="roleCategory" aria-label="角色分类" :disabled="!editable">
                  <option value="">未分类</option>
                  <option v-for="category in roleCategories" :key="category.id" :value="category.id">{{ category.name }}</option>
                </select>
              </label>
              <label class="authorization-description">说明<input v-model="template.description" :disabled="!editable" maxlength="300" /></label>
            </div>
            <div class="authorization-filters">
              <label class="authorization-check"><input v-model="template.isActive" type="checkbox" :disabled="!editable" />启用</label>
              <button v-if="!template.automaticRelationship" class="pdm-secondary-action" :disabled="!editable || changed" @click="addRole('copy')">复制角色</button>
              <button v-if="!template.automaticRelationship" type="button" class="pdm-secondary-action" :disabled="!editable || !copySources.length" @click="openCopyPermissions">复制权限</button>
              <button type="button" class="pdm-secondary-action" :disabled="!editable || !permissions.length" @click="selectVisiblePermissions">全选</button>
              <button type="button" class="pdm-secondary-action" title="仅保留当前列表的只读权限" :disabled="!editable || !hasVisibleReadOnly" @click="readOnlyPreview = buildReadOnlyPreview()">仅保留只读</button>
              <button type="button" class="pdm-secondary-action pdm-danger-action" :disabled="!editable || !hasVisibleEditableGrant" @click="clearVisiblePermissions">清空</button>
              <label v-if="!template.automaticRelationship" class="authorization-check"><input v-model="template.projectAssignable" type="checkbox" :disabled="!editable" />允许项目分配</label>
              <button class="pdm-secondary-action" :disabled="!editable || changed" @click="addRole('project')">项目副本</button>
              <button class="pdm-secondary-action" :disabled="!editable || changed || Boolean(deleteBlockedReason)" :title="deleteBlockedReason || undefined" @click="removeRole">删除角色</button>
              <button type="button" class="pdm-secondary-action" :disabled="!changed || saving" @click="reset">撤销修改</button>
              <button v-if="data.canEdit" type="button" class="pdm-primary-action" :disabled="!changed || !editable" @click="save">{{ saving ? '保存中' : '保存生效' }}</button>
            </div>
            <div v-if="activeCategory === 'project-center/文件' && permissionByCode.has(projectDownloadPermission)" class="authorization-note" aria-label="文件下载权限说明">
              下载需要同时授权项目文件下载、项目中心通用下载，并允许下载实际目录的文件。
              <button type="button" class="pdm-link-button" @click="openProjectDownloadPermission">
                {{ grant(projectDownloadPermission) ? '通用下载已勾选，查看权限' : '通用下载未勾选，前往设置' }}
              </button>
            </div>
            <div class="authorization-table">
              <table class="authorization-permission-table pdm-fit-columns">
                <colgroup><col class="authorization-operation-col" /><col class="authorization-grant-col" /><col class="authorization-relationship-col" /><col class="authorization-read-only-col" /><col class="authorization-sensitive-col" /><col /></colgroup>
                <thead><tr><th scope="col">操作</th><th scope="col">授权</th><th scope="col">适用关系</th><th scope="col">只读</th><th scope="col">敏感操作</th><th scope="col">说明</th></tr></thead>
                <tbody v-for="group in permissionGroups" :key="group.key">
                  <tr v-if="group.label" class="authorization-permission-group">
                    <th scope="rowgroup" colspan="6">{{ group.label }}</th>
                  </tr>
                  <tr v-for="p in group.rows" :key="p.code">
                    <td data-label="操作" :title="p.description || undefined">{{ p.name }}</td>
                    <td data-label="授权">
                      <input type="checkbox" :aria-label="`授权${p.name}`" :checked="Boolean(grant(p.code)?.scopes.length)" :disabled="!editable" @change="toggle(p.code, $event.target as HTMLInputElement)" />
                    </td>
                    <td data-label="适用关系">
                      <span v-if="template.automaticRelationship && grant(p.code)?.scopes.length">{{ scopeLabel(template.automaticRelationship, p.scope) }}</span>
                      <el-button v-else-if="grant(p.code)" link type="primary" aria-haspopup="dialog"
                        :aria-label="p.name + '适用关系'" :title="displayedScopes(p.code, p.scope).map(key => scopeLabel(key, p.scope, p.code)).join('、')"
                        class="authorization-scope-trigger" @click="openRelations(p.code)">
                        <span>{{ relationSummary(p.code, p.scope) }}</span>
                      </el-button>
                      <span v-else class="authorization-muted">未授权</span>
                      <small v-if="historicalScopes.has(p.code)">历史规则 · {{ historicalScopes.get(p.code) }}</small>
                    </td>
                    <td data-label="只读"><span v-if="p.isReadOnly" class="authorization-badge">只读</span></td>
                    <td data-label="敏感操作"><span v-if="p.sensitive" class="authorization-badge">敏感操作</span></td>
                    <td data-label="说明">
                      <small v-if="p.description">{{ p.description }}</small>
                      <div v-if="!grant(p.code) && !savedByPermission.has(p.code) && recommendsProjectStaffingRestriction(p)">
                        <small v-if="p.code === bomMasterApplyPermission">勾选时默认仅限本人担任主设计的项目（含子项目）</small>
                        <small v-else>勾选时默认按项目分工限制</small>
                      </div>
                      <div v-if="missingPrerequisites.get(p.code)?.length">
                        <small>本角色缺少：{{ missingPrerequisites.get(p.code)?.map(code => permissionByCode.get(code)?.name).join('、') }}</small>
                        <button v-if="editable && (isNameplateFieldPermission(p.code) || p.code === bomMasterApplyPermission)" type="button" class="pdm-text-action" @click="enablePermissions([p.code], canGrantInRole)">补齐前置</button>
                      </div>
                    </td>
                  </tr>
                </tbody>
                <tbody v-if="!permissionGroups.length">
                  <tr><td colspan="6" class="authorization-empty">没有符合条件的权限。</td></tr>
                </tbody>
              </table>
            </div>
          </template>
          <p v-else class="authorization-empty">{{ roleChanged ? '已标记删除。请选择保存生效或撤销修改。' : '请选择角色。' }}</p>
        </section>

        <section v-else-if="tab === 'assignments'" class="authorization-pane authorization-detail" aria-label="授权明细">
          <div class="authorization-detail-head">
            <div>
              <h3>{{ selectedUser ? `${selectedUser.displayName} · 授权明细` : '授权明细' }}</h3>
              <p v-if="selectedUser" class="authorization-note"><PersonName :name="selectedUser.displayName" />{{ selectedUser.isActive ? '' : ' · 已停用' }}</p>
            </div>
          </div>
          <template v-if="selectedUser">
            <div v-if="showDirect && data.canEdit" class="authorization-filters">
              <label class="authorization-assignment-template">
                授权角色
                <select v-model="assignmentTemplateKey" aria-label="授权角色" :disabled="!editable">
                  <option value="">请选择角色</option>
                  <option v-for="item in assignmentTemplates" :key="item.key" :value="item.key">{{ item.name }}</option>
                </select>
              </label>
              <button class="pdm-primary-action" :disabled="!canAddAssignment" @click="addAssignment">新增授权</button>
            </div>
            <p class="authorization-note">公司角色来自「用户设置」中的系统角色。指定授权按下表的范围和目标生效，两种来源可以叠加。</p>
            <div class="authorization-table">
              <table class="authorization-assignment-table pdm-fit-columns">
                <colgroup>
                  <col class="authorization-template-col" /><col class="authorization-scope-col" /><col /><col class="authorization-action-col" />
                </colgroup>
                <thead><tr><th scope="col">角色</th><th scope="col">范围</th><th scope="col">授权目标</th><th scope="col">操作</th></tr></thead>
                <tbody>
                  <template v-if="showInherited">
                    <tr v-for="item in inherited" :key="item.key">
                      <td data-label="角色"><div>{{ item.name }}<small>公司角色{{ item.isActive ? '' : ' · 已停用' }}</small></div></td>
                      <td data-label="范围">公司范围</td>
                      <td data-label="授权目标">当前公司</td>
                      <td data-label="操作"><span class="authorization-muted">随岗位</span></td>
                    </tr>
                  </template>
                  <template v-if="showDirect">
                    <tr v-for="a in directAssignments" :key="a.id">
                      <td data-label="角色"><div>{{ draft.templates.find(t => t.key === a.templateKey)?.name ?? a.templateKey }}<small>指定授权</small></div></td>
                      <td data-label="范围">
                        <select v-model="a.scope" :disabled="!editable" aria-label="授权范围" @change="a.targetId = null">
                          <option value="company">当前公司</option>
                          <option value="department">执行部门及下级</option>
                          <option value="project">仅指定项目</option>
                          <option value="subtree">项目及子项目</option>
                        </select>
                      </td>
                      <td data-label="授权目标">
                        <span v-if="a.scope === 'company'">当前公司</span>
                        <div v-else>
                          <DepartmentSelectField :name="a.scope === 'department' ? assignmentTarget(a) : ''"><select v-model="a.targetId" :disabled="!editable" aria-label="授权目标" :title="assignmentTarget(a)">
                            <option :value="null">请选择</option>
                            <template v-if="a.scope === 'department'">
                              <option v-for="d in data.departments" :key="d.id" :value="d.id">{{ d.name }}</option>
                            </template>
                            <template v-else>
                              <option v-for="p in data.projects" :key="p.id" :value="p.id">{{ p.code }} · {{ p.name }}</option>
                            </template>
                          </select></DepartmentSelectField>
                          <small v-if="assignmentTarget(a).length > 20">{{ assignmentTarget(a) }}</small>
                        </div>
                      </td>
                      <td data-label="操作">
                        <button type="button" class="pdm-text-action" :disabled="!editable" @click="revokeAssignment(a.id)">撤销</button>
                      </td>
                    </tr>
                  </template>
                  <tr v-if="!sourceCounts[assignmentSource]">
                    <td colspan="4" class="authorization-empty">{{ assignmentSource === 'inherited' ? '暂无公司角色授权。' : '暂无指定范围授权。' }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </template>
          <p v-else class="authorization-empty">请选择人员查看授权。</p>
        </section>

        <section v-else class="authorization-pane authorization-detail" aria-label="检查结果">
          <div class="authorization-detail-head">
            <div>
              <h3>{{ selectedUser ? `${selectedUser.displayName} · 检查结果` : '检查结果' }}</h3>
              <p class="authorization-note">{{ projectContext }}</p>
            </div>
            <button class="pdm-secondary-action" :disabled="!canCheck || checking" @click="check">{{ checking ? '检查中' : '检查权限' }}</button>
          </div>
          <div class="authorization-filters authorization-result-filters">
            <div class="authorization-result-options" aria-label="结果筛选">
              <button
                v-for="filter in resultFilters"
                :key="filter.key"
                type="button"
                :aria-pressed="resultFilter === filter.key"
                @click="resultFilter = filter.key"
              >{{ filter.label }}</button>
            </div>
            <input v-model="resultSearch" type="search" aria-label="搜索检查结果" placeholder="权限名称／模块" />
          </div>
          <p class="authorization-note">
            {{ changed ? '请先保存或撤销当前修改。' : '按已保存的配置检查。目录权限、文件锁定及审批任务状态在执行时核验。' }}
          </p>
          <p v-if="checkError" class="authorization-empty" role="alert">{{ checkError }}</p>
          <div v-else class="authorization-table" :aria-busy="checking">
            <table class="authorization-result-table pdm-fit-columns">
              <colgroup><col class="authorization-operation-col" /><col class="authorization-result-col" /><col /></colgroup>
              <thead><tr><th scope="col">操作</th><th scope="col">结果</th><th scope="col">原因／来源</th></tr></thead>
              <tbody>
                <tr v-for="d in previewRows" :key="d.permission">
                  <td data-label="操作"><div>{{ d.definition?.name ?? d.permission }}<small v-if="d.definition">{{ d.definition.module }}</small></div></td>
                  <td data-label="结果"><span class="authorization-badge" :class="{ 'is-allowed': d.allowed }">{{ d.allowed ? '允许' : '未授权' }}</span></td>
                  <td data-label="原因／来源">
                    <div>
                      {{ d.reason }}
                      <small v-if="d.sources.length">{{ d.sources.join('、') }}</small>
                    </div>
                  </td>
                </tr>
                <tr v-if="!previewRows.length">
                  <td colspan="3" class="authorization-empty" role="status">
                    {{ checking ? '正在检查权限…' : !selectedUser ? '请选择人员和检查范围。' : changed ? '保存或撤销修改后可检查权限。' : '没有符合条件的检查结果。' }}
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </section>
      </div>

      <details v-if="changed" class="authorization-changes">
        <summary>待保存变更（{{ changes.length }}项）</summary>
        <ul><li v-for="(change, i) in changes" :key="i">{{ change }}</li></ul>
      </details>
      <footer class="authorization-footer">
        <span>{{ changed ? '有未保存的修改' : data.canEdit ? '配置已保存' : '当前账号仅可查看' }}</span>
        <template v-if="tab !== 'templates'">
          <button type="button" class="pdm-secondary-action" :disabled="!changed || saving" @click="reset">撤销修改</button>
          <button v-if="data.canEdit" type="button" class="pdm-primary-action" :disabled="!changed || !editable" @click="save">{{ saving ? '保存中' : '保存生效' }}</button>
        </template>
      </footer>
    </template>
  </section>
</template>

<style scoped>
.authorization-role-category-controls,
.authorization-role-category-row { display: flex; align-items: center; gap: 6px; }
.authorization-role-category-controls select,
.authorization-role-category-row input { flex: 1; min-width: 0; width: 0; }
.authorization-role-category-controls select,
.authorization-template-fields select { height: 28px; max-width: 100%; border-radius: 999px; }
.authorization-role-category-row input { height: 28px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; padding-inline: 8px; }
.authorization-role-category-controls button,
.authorization-role-category-row button { flex: 0 0 80px; }
.authorization-role-category-editor { display: grid; gap: 8px; max-height: min(55vh, 420px); overflow: auto; }
.authorization-role-category-editor [role='alert'] { margin: 0; color: var(--pdm-danger); }
.authorization-category-role-picker { display: grid; gap: 6px; margin-block: 6px; padding: 8px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; }
.authorization-category-role-picker > input { min-width: 0; height: 28px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 999px; padding-inline: 8px; }
.authorization-category-role-options { max-height: 180px; overflow: auto; }
.authorization-category-role-option, .authorization-category-role-confirm { display: flex; align-items: center; gap: 8px; min-height: 28px; }
.authorization-category-role-option > span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
.authorization-category-role-option small, .authorization-category-role-confirm span { color: var(--pdm-muted); }
.authorization-category-role-confirm { justify-content: space-between; }
.authorization-copy-permissions { display: grid; gap: 10px; }
.authorization-copy-permissions p { margin: 0; }
.authorization-copy-permissions label { display: grid; gap: 4px; }
.authorization-copy-permissions select { min-width: 0; width: 100%; height: 28px; border-radius: 999px; }
.authorization-scope-trigger { max-width: 100%; }
.authorization-scope-trigger :deep(span) {
  overflow: hidden;
  text-overflow: ellipsis;
}
.authorization-scope-picker { display: grid; gap: 10px; }
.authorization-impact {
  display: grid;
  gap: 8px;
  max-height: 48vh;
  overflow: auto;
  font-size: var(--pdm-font-size-body);
  line-height: 1.6;
  overflow-wrap: anywhere;
}
.authorization-impact p { margin: 0; }
.authorization-bulk-impact { max-height: max(160px, calc(100vh - 220px)); }
.authorization-impact strong { margin-inline-end: 6px; }
.authorization-advanced-scopes > summary { color: var(--pdm-theme-accent); cursor: pointer; }
.authorization-advanced-scopes > .authorization-scope-group + .authorization-scope-group,
.authorization-advanced-scopes > summary + .authorization-scope-group { margin-top: 8px; }
.authorization-scope-mode-options { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(245px, 100%), 1fr)); gap: 4px 12px; }
.authorization-scope-mode { display: flex; gap: 8px; align-items: flex-start; padding: 6px; border-radius: 6px; cursor: pointer; }
.authorization-scope-mode:hover { background: var(--pdm-theme-accent-soft); }
.authorization-scope-mode input { flex: 0 0 auto; margin-top: 3px; }
.authorization-scope-mode strong, .authorization-scope-mode small { display: block; }
.authorization-scope-mode small { color: var(--pdm-muted); margin-top: 3px; line-height: 1.5; }
.authorization-scope-group { min-width: 0; border: 1px solid var(--pdm-border-soft); border-radius: 8px; margin: 0; padding: 6px 10px 10px; }
.authorization-scope-group legend { padding-inline: 4px; font-weight: 600; color: var(--pdm-text); }
.authorization-scope-footer { display: flex; flex-wrap: wrap; align-items: center; justify-content: flex-end; gap: 8px; }
.authorization-scope-footer span { color: var(--pdm-muted); margin-inline-end: auto; }
.authorization-scope-footer :deep(.el-button + .el-button) { margin-left: 0; }
.authorization-center {
  container-type: inline-size;
  min-height: 0;
  gap: 10px;
  overflow: auto;
}
.authorization-toolbar,
.authorization-toolbar-actions,
.authorization-detail-head,
.authorization-filters,
.authorization-footer {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.authorization-detail-head > div,
.authorization-footer > span {
  flex: 1;
  min-width: 0;
}
.authorization-toolbar-actions {
  margin-inline-start: auto;
}
.authorization-note,
.authorization-muted,
.authorization-empty {
  color: var(--pdm-muted);
}
.authorization-note {
  margin: 3px 0;
  font-size: 12px;
  line-height: 1.5;
  overflow-wrap: anywhere;
}
.authorization-tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.authorization-tabs button,
.authorization-result-options button {
  width: 80px;
  height: 28px;
  border: 1px solid var(--pdm-border);
  border-radius: 999px;
  background: var(--pdm-surface);
  color: var(--pdm-text);
}
.authorization-tabs button[aria-pressed='true'],
.authorization-result-options button[aria-pressed='true'] {
  border-color: var(--pdm-theme-accent);
  color: var(--pdm-theme-accent);
}
.authorization-grid {
  display: grid;
  grid-template-columns: clamp(200px, 16cqi, 224px) clamp(144px, 12cqi, 176px) minmax(0, 1fr);
  grid-template-rows: minmax(0, 1fr);
  gap: 10px;
  flex: 1 1 auto;
  min-height: 0;
}
.authorization-grid--preview {
  grid-template-columns: clamp(200px, 16cqi, 224px) clamp(216px, 18cqi, 248px) minmax(0, 1fr);
}
.authorization-grid--templates {
  grid-template-columns: clamp(200px, 16cqi, 224px) clamp(168px, 14cqi, 200px) minmax(0, 1fr);
}
.authorization-pane {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
  min-height: 0;
  padding: 10px;
  overflow: hidden;
  border: 1px solid var(--pdm-border);
  border-radius: 10px;
  background: var(--pdm-surface);
}
.authorization-pane h3 {
  margin: 0;
  font-size: 14px;
  overflow-wrap: anywhere;
}
.authorization-grid--templates > .authorization-pane:not(.authorization-detail) {
  --pdm-control-gap: 8px;
}
.authorization-grid--templates > .authorization-pane:not(.authorization-detail) > :is(h3, .authorization-detail-head, .authorization-role-category-controls, .authorization-pick) {
  min-height: 28px;
  flex-shrink: 0;
}
.authorization-grid--templates > .authorization-pane > h3 {
  display: flex;
  align-items: center;
}
.authorization-list {
  min-height: 0;
  display: grid;
  grid-auto-rows: max-content;
  gap: 3px;
  overflow: auto;
  scrollbar-gutter: stable;
}
.authorization-category-group,
.authorization-category-children {
  display: grid;
  gap: 2px;
}
.authorization-category-heading {
  margin: 6px 8px 0;
  color: var(--pdm-text);
  font-size: var(--pdm-font-size-heading);
  font-weight: 700;
}
.authorization-list :is(.authorization-category-group > .authorization-pick, .authorization-category-entry) {
  padding-inline-start: 22px;
}
.authorization-category-label {
  position: relative;
  display: inline-flex;
  align-items: center;
}
.authorization-category-entry svg {
  position: absolute;
  inset-inline-start: -16px;
  color: var(--pdm-theme-accent);
}
.authorization-category-entry[aria-expanded='true'] svg {
  transform: rotate(90deg);
}
.authorization-category-children {
  margin-inline-start: 15px;
}
.authorization-pick {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  width: 100%;
  min-height: 28px;
  padding: 4px 8px;
  border: 1px solid transparent;
  border-radius: 999px;
  background: transparent;
  color: var(--pdm-text);
  font: inherit;
  text-align: left;
  overflow-wrap: anywhere;
}
.authorization-pick:hover {
  background: var(--pdm-table-header);
}
.authorization-pick[aria-pressed='true'] {
  color: var(--pdm-theme-accent);
  background: var(--pdm-blue-soft);
}
.authorization-pick > span {
  min-width: 0;
}
.authorization-pick small,
.authorization-table small {
  display: block;
  margin-top: 2px;
  color: var(--pdm-muted);
  font-size: 12px;
  overflow-wrap: anywhere;
}
.authorization-pick > small {
  flex-shrink: 0;
  margin: 0;
}
.authorization-count {
  font-variant-numeric: tabular-nums;
}
.authorization-filters label {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.authorization-template-fields label:first-child {
  flex: 1 1 150px;
}
.authorization-description {
  flex: 2 1 220px;
}
.authorization-assignment-template {
  flex: 0 1 300px;
}
.authorization-template-fields input,
.authorization-assignment-template select {
  flex: 1;
  min-width: 0;
}
.authorization-check {
  white-space: nowrap;
}
.authorization-result-filters input {
  width: min(200px, 100%);
}
.authorization-result-options {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.authorization-center input:not([type=checkbox]),
.authorization-center select {
  height: 28px;
  border-radius: 999px;
  border: 1px solid var(--pdm-border);
  background: var(--pdm-surface);
  color: var(--pdm-text);
  padding: 0 10px;
}
.authorization-center input[type=search] {
  min-width: 0;
  box-shadow: none !important;
}
.authorization-center button.pdm-primary-action,
.authorization-center button.pdm-secondary-action {
  width: 80px;
  height: 28px;
  border-radius: 999px;
}
.authorization-table {
  overflow: auto;
  flex: 1 1 auto;
  min-height: 0;
  border: 1px solid var(--pdm-border);
  border-radius: 8px;
}
.authorization-table table {
  width: 100%;
  table-layout: fixed;
  border-collapse: separate;
  border-spacing: 0;
}
.authorization-table .authorization-operation-col { width: clamp(160px, 19cqi, 280px); }
.authorization-permission-table .authorization-relationship-col { width: clamp(126px, 17%, 220px); }
.authorization-result-table .authorization-operation-col { width: clamp(150px, 17cqi, 240px); }
.authorization-table .authorization-grant-col { width: 56px; }
.authorization-table .authorization-read-only-col { width: 64px; }
.authorization-table .authorization-sensitive-col { width: 80px; }
.authorization-table .authorization-template-col { width: clamp(120px, 12cqi, 180px); }
.authorization-table .authorization-scope-col { width: 120px; }
.authorization-table .authorization-action-col { width: 80px; }
.authorization-table .authorization-result-col { width: 72px; }
.authorization-table th,
.authorization-table td {
  text-align: center;
  vertical-align: middle;
  padding: 6px 8px;
  border-bottom: 1px solid var(--pdm-border);
  overflow-wrap: anywhere;
}
.authorization-table th {
  position: sticky;
  top: 0;
  background: var(--pdm-table-header);
  z-index: 1;
}
.authorization-permission-group > th {
  position: static;
  background: var(--pdm-surface-muted, var(--pdm-table-header));
  color: var(--pdm-text);
  font-weight: 650;
}
.authorization-table select {
  width: 100%;
  min-width: 0;
}
.authorization-table select {
  height: 24px;
  text-overflow: ellipsis;
  padding-inline: 6px;
}
.authorization-table button {
  height: 24px;
  border-radius: 999px;
}
.authorization-badge {
  display: inline-block;
  padding: 1px 6px;
  border-radius: 999px;
  white-space: nowrap;
  color: var(--pdm-muted);
  background: var(--pdm-table-header);
}
.authorization-badge.is-allowed {
  color: var(--pdm-theme-accent);
  background: var(--pdm-blue-soft);
}
.authorization-empty {
  text-align: center;
  padding: 10px;
}
.authorization-footer {
  border-top: 1px solid var(--pdm-border);
  padding-top: 8px;
  color: var(--pdm-muted);
}
.authorization-changes {
  max-height: 150px;
  overflow: auto;
  padding: 8px;
  border: 1px solid var(--pdm-border);
  border-radius: 8px;
  font-size: 12px;
}
@container (width < 1000px) {
  .authorization-grid,
  .authorization-grid--preview,
  .authorization-grid--templates {
    grid-template-columns: repeat(2, minmax(0, 1fr));
    grid-template-rows: auto auto;
    flex: 0 0 auto;
  }
  .authorization-detail { grid-column: 1 / -1; }
  .authorization-list { max-height: 144px; }
  .authorization-table { max-height: min(52vh, 520px); }
  .authorization-footer {
    position: sticky;
    bottom: 0;
    z-index: 2;
    flex-shrink: 0;
    background: var(--pdm-surface);
  }
}
@container (width < 520px) {
  .authorization-grid,
  .authorization-grid--preview,
  .authorization-grid--templates {
    grid-template-columns: minmax(0, 1fr);
    grid-template-rows: auto;
  }
  .authorization-list {
    grid-template-columns: repeat(2, minmax(0, 1fr));
    max-height: 112px;
  }
  .authorization-categories,
  .authorization-role-list {
    grid-template-columns: minmax(0, 1fr);
    max-height: 176px;
  }
  .authorization-table { --pdm-detail-row-height: auto; }
  .authorization-table table,
  .authorization-table tbody,
  .authorization-table tr { display: block; }
  .authorization-table thead,
  .authorization-table colgroup { display: none; }
  .authorization-table tr {
    border-bottom: 1px solid var(--pdm-border);
    padding: 4px 0;
  }
  .authorization-permission-group > th { display: block; }
  .authorization-table td {
    display: grid;
    grid-template-columns: 5em minmax(0, 1fr);
    align-items: center;
    column-gap: 6px;
    border: 0;
  }
  .authorization-table td[data-label]::before {
    content: attr(data-label);
    color: var(--pdm-muted);
    font-size: 12px;
  }
  .authorization-table td > * { min-width: 0; }
  .authorization-table td > :is(button, input, .authorization-badge) { justify-self: center; }
  .authorization-table td.authorization-empty { display: block; }
}
</style>
