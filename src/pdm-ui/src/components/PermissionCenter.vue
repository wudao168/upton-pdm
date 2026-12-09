<script setup lang="ts">
import DepartmentSelectField from './DepartmentSelectField.vue'
import PersonName from './PersonName.vue'
import { computed, ref, watch } from 'vue'
import { ChevronRight } from '@lucide/vue'
import { ElMessageBox } from 'element-plus'
import { ElMessage } from '../statusMessage'
import { diagnosticRequestId } from '../clientDiagnostics'
import { getAuthorization, saveAuthorization, previewAuthorization, type AuthorizationAssignment, type AuthorizationDirectory, type AuthorizationSettings, type AuthorizationDecision } from '../authorization'
import { compareRoleNames } from '../roleOrder'
import {
  applyProjectRelationMode, authorizationProjectRelationModes, authorizationRelationGroups, authorizationRelationLabel,
  authorizationRoleProjectScopes, createRelationDraft, isNamedCompanyScope, isRoleProjectScope, presentedRoleScopes,
  relationOptionSelection, resolveRoleScopeSelection, scopesForRelationOptions, type ProjectRelationMode,
} from '../authorizationRelations'
import { authorizationNavigationGroups, permissionNavigationLocation, workbenchViewPermissionDescription } from '../authorizationNavigation'
import { displayPermissionGroups, sortPermissionRows } from '../authorizationPermissionGroups'
import { presentBudgetPermission } from '../authorizationBudgetPresentation'
import AuthorizationRelationChoices from './AuthorizationRelationChoices.vue'
import type { RolePermissionSettings } from '../types'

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
let generation = 0
let checkRequest = 0

function matches(query: string, ...labels: (string | undefined)[]) {
  return labels.join(' ').toLowerCase().includes(query.trim().toLowerCase())
}

const template = computed(() => draft.value?.templates.find(t => t.key === selected.value))
const changed = computed(() => JSON.stringify(draft.value) !== JSON.stringify(data.value?.settings))
const roleChanged = computed(() => JSON.stringify(draft.value?.templates) !== JSON.stringify(data.value?.settings.templates))
const editable = computed(() => data.value?.canEdit && !saving.value && !loading.value)
const deleteBlockedReason = computed(() => {
  const role = props.roles?.find(item => item.role === template.value?.roleCode)
  if (role?.isSystem) return '系统预置角色不能删除。'
  if (role?.userCount) return '请先在用户设置中解除该角色的分配。'
  if (draft.value?.assignments.some(assignment => assignment.templateKey === selected.value)) return '请先撤销该角色的指定授权。'
  return ''
})
const filteredTemplates = computed(() =>
  (draft.value?.templates ?? [])
    .filter(role => matches(templateSearch.value, role.name))
    .sort(compareRoleNames),
)
const filteredUsers = computed(() => data.value?.users.filter(u => matches(userSearch.value, u.displayName, u.username)) ?? [])
const filteredProjects = computed(() => data.value?.projects.filter(p => matches(projectSearch.value, p.code, p.name)) ?? [])
const projectById = computed(() => new Map(data.value?.projects.map(project => [project.id, project])))
const currentProject = computed(() => projectById.value.get(projectId.value))
const projectContext = computed(() => currentProject.value ? `${currentProject.value.code} · ${currentProject.value.name}` : '公司级操作')
const permissionDefinitions = computed(() => (data.value?.permissions ?? []).map(definition => {
  const description = workbenchViewPermissionDescription(definition.code)
  return description ? { ...definition, description, catalogName: definition.name } : presentBudgetPermission(definition)
}))
const permissionRows = computed(() => sortPermissionRows(permissionDefinitions.value, permissionNavigationLocation))
const matchingPermissions = computed(() => {
  const terms = permissionSearch.value.split(/[\s/／→>＞]+/).filter(Boolean)
  return permissionRows.value.filter(p => terms.every(term =>
    matches(term, p.name, p.catalogName, p.catalogName ? p.description ?? undefined : undefined,
      p.module, p.code, p.location.groupLabel, p.location.path, p.businessGroup.label)))
})
function inCategory(location: ReturnType<typeof permissionNavigationLocation>, key: string) {
  return !key || location.entryKey === key || location.sectionKey === key
}
const activeCategory = computed(() => permissionSearch.value.trim() &&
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
  const granted = new Set(template.value?.grants.filter(g => g.scopes.length).map(g => g.permission))
  const entries = new Map<string, PermissionCount & { children: Map<string, SectionCount> }>()
  const all = { total: 0, enabled: 0 }
  for (const permission of matchingPermissions.value) {
    const { entryKey, sectionKey, sectionLabel } = permission.location
    const entry = entries.get(entryKey) ?? { total: 0, enabled: 0, children: new Map<string, SectionCount>() }
    const enabled = granted.has(permission.code) ? 1 : 0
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
const assignmentTemplates = computed(() => draft.value?.templates.filter(t => t.isActive) ?? [])
const canAddAssignment = computed(() => Boolean(editable.value && selectedUser.value && assignmentTemplates.value.some(t => t.key === assignmentTemplateKey.value)))
const showInherited = computed(() => assignmentSource.value !== 'direct')
const showDirect = computed(() => assignmentSource.value !== 'inherited')
const permissionByCode = computed(() => new Map(permissionDefinitions.value.map(p => [p.code, p])))
const relationPermission = computed(() => relationEdit.value ? permissionByCode.value.get(relationEdit.value.code) : undefined)
const savedRelationScopes = computed(() => relationEdit.value ? grant(relationEdit.value.code)?.scopes ?? [] : [])
const supportsRoleProjectScopes = computed(() => Boolean(data.value?.roleProjectPositions))
const rolePositionKeys = computed(() => {
  const role = template.value
  return role?.projectPositionKeys ?? (role && data.value?.suggestedRoleProjectPositions?.[role.key]) ?? []
})
const rolePositionOptions = computed(() => {
  const options = data.value?.roleProjectPositions ?? []
  return [...options, ...rolePositionKeys.value.filter(key => !options.some(option => option.key === key))
    .map(key => ({ key, name: '已停用项目分工', isActive: false }))]
})
const rolePositionChoices = computed(() => rolePositionOptions.value.map(position => ({
  key: position.key,
  label: position.name,
  description: position.isActive ? '' : '该项目分工已停用。',
  disabled: !position.isActive && !rolePositionKeys.value.includes(position.key),
})))
const activeRolePositions = computed(() => rolePositionOptions.value.filter(option => option.isActive && rolePositionKeys.value.includes(option.key)))
const rolePositionNames = computed(() => activeRolePositions.value.map(option => option.name).join('、'))
const chooseProjectRelationMode = computed(() => relationPermission.value?.scope === 'project'
  && Boolean(scopes.value.company) && !savedRelationScopes.value.some(isNamedCompanyScope))
const roleScopeEditor = computed(() => supportsRoleProjectScopes.value && chooseProjectRelationMode.value)
const showRoleScopeOptions = computed(() => roleScopeEditor.value && relationEdit.value?.mode === 'restricted')
const relationReady = computed(() => !chooseProjectRelationMode.value || Boolean(relationEdit.value?.scopes.length))
const relationGroups = computed(() => relationPermission.value && (!chooseProjectRelationMode.value || relationEdit.value?.mode === 'restricted')
  ? authorizationRelationGroups(relationPermission.value, scopes.value, draft.value?.positions ?? [], savedRelationScopes.value,
    data.value?.editableCompanyScope, roleScopeEditor.value ? rolePositionKeys.value : undefined)
  : [])
const selectedRelationOptions = computed(() => {
  const chosen = relationEdit.value?.scopes ?? []
  return relationOptionSelection(roleScopeEditor.value ? presentedRoleScopes(chosen, rolePositionKeys.value) : chosen)
})
const roleScopeOptions = computed(() => authorizationRoleProjectScopes.map(scope => ({
  ...scope, disabled: activeRolePositions.value.length === 0 && !selectedRelationOptions.value.includes(scope.key),
})))
const previewRows = computed(() => decisions.value
  .filter(d => resultFilter.value === 'all' || d.allowed === (resultFilter.value === 'allowed'))
  .map(d => ({ ...d, definition: permissionByCode.value.get(d.permission) }))
  .filter(d => matches(resultSearch.value, d.definition?.name, d.definition?.catalogName, d.definition?.module, d.permission)))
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
  relationEdit.value = undefined
  draft.value = data.value ? JSON.parse(JSON.stringify(data.value.settings)) : undefined
  if (!draft.value?.templates.some(role => role.key === selected.value)) selected.value = draft.value?.templates[0]?.key ?? ''
}
async function load() {
  const run = ++generation
  relationEdit.value = undefined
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
function grant(code: string) { return template.value?.grants.find(g => g.permission === code) }
function openRelations(code: string) {
  const current = grant(code)
  if (current) relationEdit.value = { code, ...createRelationDraft(current.scopes) }
}
function editProjectRelationMode(mode: ProjectRelationMode) {
  if (editable.value && relationEdit.value) applyProjectRelationMode(relationEdit.value, mode)
}
function setRoleProjectPositions(keys: string[]) {
  if (editable.value && template.value) template.value.projectPositionKeys = keys
}
function setRelationScopes(options: string[]) {
  const edit = relationEdit.value
  if (!edit) return
  const selected = scopesForRelationOptions(options)
  const next = roleScopeEditor.value ? resolveRoleScopeSelection(selected, edit.scopes, rolePositionKeys.value) : selected
  const added = next.find(key => !edit.scopes.includes(key))
  edit.scopes = added ? next.filter(key => isNamedCompanyScope(key) === isNamedCompanyScope(added)) : next
}
function finishRelations() {
  if (!relationReady.value) return
  const edit = relationEdit.value
  if (editable.value && edit) {
    const current = grant(edit.code)
    if (current) {
      current.scopes = [
        ...current.scopes.filter(key => edit.scopes.includes(key)),
        ...edit.scopes.filter(key => !current.scopes.includes(key)),
      ]
      if (current.scopes.some(isRoleProjectScope) && template.value?.projectPositionKeys == null)
        setRoleProjectPositions([...rolePositionKeys.value])
    }
  }
  relationEdit.value = undefined
}
function toggle(code: string, enabled: boolean) {
  if (!editable.value || !template.value || !data.value) return
  const target = template.value
  if (enabled) {
    const seen = new Set<string>()
    const add = (key: string) => {
      const permission = permissionByCode.value.get(key)
      if (!permission || seen.has(key)) return
      seen.add(key)
      if (!target.grants.some(grant => grant.permission === key)) target.grants.push({ permission: key, scopes: ['company'] })
      permission.dependencies?.forEach(add)
    }
    add(code)
  } else {
    const removed = new Set([code]); let expanded = true
    while (expanded) { expanded = false; for (const p of data.value.permissions) if (!removed.has(p.code) && p.dependencies?.some(d => removed.has(d))) { removed.add(p.code); expanded = true } }
    target.grants = target.grants.filter(g => !removed.has(g.permission))
  }
}
function addRole(mode: 'new' | 'copy' | 'project') {
  if (!editable.value || !draft.value || changed.value) return
  const source = mode === 'new' ? undefined : template.value
  const projectOnly = mode === 'project'
  const baseName = source ? `${source.name.slice(0, 69)}${projectOnly ? '项目角色' : '副本'}` : '新角色'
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
    projectPositionKeys: source ? [...rolePositionKeys.value] : undefined,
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
function scopeLabel(key: string, permissionScope?: string) {
  return authorizationRelationLabel(key, permissionScope, scopes.value)
}
function displayedScopes(code: string, permissionScope?: string) {
  const chosen = grant(code)?.scopes ?? []
  return relationOptionSelection(permissionScope === 'project' && supportsRoleProjectScopes.value
    ? presentedRoleScopes(chosen, rolePositionKeys.value) : chosen)
}
function relationSummary(code: string, permissionScope?: string) {
  const chosen = displayedScopes(code, permissionScope)
  if (!chosen.length) return '选择适用关系'
  if (permissionScope === 'project' && chosen.includes('company')) return scopeLabel('company', permissionScope)
  const first = scopeLabel(chosen[0]!, permissionScope)
  return chosen.length > 1 ? first + ' +' + (chosen.length - 1) : first
}
const changes = computed(() => {
  if (!draft.value || !data.value) return []
  const rows: string[] = []
  for (const t of draft.value.templates) {
    const old = data.value.settings.templates.find(o => o.key === t.key)
    if (!old) { rows.push(`新增角色：${t.name}`); continue }
    if (t.name !== old.name || t.description !== old.description) rows.push(`更新角色名称或说明：${old.name} → ${t.name}`)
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
        const describeScopes = (keys: string[]) => keys.map(key => scopeLabel(key, permission?.scope)).join('、') || '未授权'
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
    const templates = draft.value.templates.map(role => role.roleCode ? role : {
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
watch(() => [props.token, props.companyId], () => { void load() }, { immediate: true })
</script>

<template>
  <section class="pdm-project-manager authorization-center" data-pdm-native-scroll aria-label="权限中心" :aria-busy="loading || saving">
    <el-dialog :model-value="!!relationEdit" :title="relationPermission ? '适用关系 · ' + relationPermission.name : '适用关系'"
      width="min(820px, calc(100vw - 24px))" append-to-body @close="relationEdit = undefined">
      <div v-if="relationEdit" class="authorization-scope-picker">
        <fieldset v-if="chooseProjectRelationMode" class="authorization-scope-group">
          <legend>适用范围</legend>
          <div class="authorization-scope-mode-options">
            <label v-for="mode in authorizationProjectRelationModes" :key="mode.key" class="authorization-scope-mode">
              <input type="radio" name="authorization-project-relation-mode" :checked="relationEdit.mode === mode.key"
                :disabled="!editable" :aria-label="mode.label" @change="editProjectRelationMode(mode.key)" />
              <span><strong>{{ mode.label }}</strong><small>{{ mode.description }}</small></span>
            </label>
          </div>
        </fieldset>
        <fieldset v-if="showRoleScopeOptions" class="authorization-scope-group">
          <legend>按本角色的项目分工</legend>
          <p class="authorization-note">{{ rolePositionNames || '请先在角色设置中选择对应的项目分工。' }}</p>
          <AuthorizationRelationChoices :model-value="selectedRelationOptions" :options="roleScopeOptions" :disabled="!editable" @update:model-value="setRelationScopes" />
        </fieldset>
        <component :is="showRoleScopeOptions ? 'details' : 'div'" v-if="relationGroups.length" class="authorization-advanced-scopes">
          <summary v-if="showRoleScopeOptions">高级条件</summary>
          <fieldset v-for="group in relationGroups" :key="group.title" class="authorization-scope-group">
            <legend>{{ group.title }}</legend>
            <AuthorizationRelationChoices :model-value="selectedRelationOptions" :options="group.options" :disabled="!editable" @update:model-value="setRelationScopes" />
          </fieldset>
        </component>
      </div>
      <template #footer>
        <div class="authorization-scope-footer">
          <span v-if="editable">完成后请在权限中心保存生效。</span>
          <el-button :class="{ 'pdm-danger-action': editable }" @click="relationEdit = undefined">{{ editable ? '取消' : '关闭' }}</el-button>
          <el-button v-if="editable" type="primary" data-pdm-primary :disabled="!relationReady" @click="finishRelations">完成</el-button>
        </div>
      </template>
    </el-dialog>
    <header class="authorization-intro">
      <div>
        <h2>权限中心</h2>
      </div>
      <span v-if="draft">配置版本 {{ draft.revision }}</span>
      <button class="pdm-secondary-action" :disabled="loading || saving || changed" @click="load">刷新</button>
    </header>
    <p v-if="error" role="alert">{{ error }}</p>
    <p v-if="loading" role="status">正在读取权限配置…</p>
    <template v-if="draft && data">
      <nav class="pdm-tabs authorization-tabs" aria-label="权限中心功能">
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

      <div class="authorization-grid" :class="{ 'authorization-grid--templates': tab === 'templates', 'authorization-grid--preview': tab === 'preview' }">
        <section v-if="tab === 'templates'" class="authorization-pane" aria-label="角色列表">
          <div class="authorization-detail-head">
            <h3>角色列表</h3>
            <button class="pdm-primary-action" :disabled="!editable || changed" @click="addRole('new')">新增角色</button>
          </div>
          <input v-model="templateSearch" type="search" aria-label="搜索角色" placeholder="搜索角色" />
          <div class="authorization-list">
            <button
              v-for="item in filteredTemplates"
              :key="item.key"
              type="button"
              class="authorization-pick"
              :aria-pressed="selected === item.key"
              :disabled="roleChanged && selected !== item.key"
              @click="selected = item.key"
            >
              <span>{{ item.name }}</span>
              <small v-if="!item.isActive">已停用</small>
            </button>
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
          <p class="authorization-note">已授权／权限项</p>
          <nav class="authorization-list authorization-categories" aria-label="权限分类">
            <button type="button" class="authorization-pick" :aria-pressed="!activeCategory" @click="selectCategory('')">
              <span>全部模块</span><small class="authorization-count">{{ permissionNavigation.all.enabled }}/{{ permissionNavigation.all.total }}</small>
            </button>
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
              <label class="authorization-description">说明<input v-model="template.description" :disabled="!editable" maxlength="300" /></label>
            </div>
            <details v-if="supportsRoleProjectScopes" class="authorization-role-positions">
              <summary>项目分工 <small>{{ rolePositionNames || '未配置' }}</small></summary>
              <AuthorizationRelationChoices :model-value="rolePositionKeys" :options="rolePositionChoices" :disabled="!editable"
                @update:model-value="setRoleProjectPositions" />
            </details>
            <div class="authorization-filters">
              <label class="authorization-check"><input v-model="template.isActive" type="checkbox" :disabled="!editable" />启用</label>
              <button class="pdm-secondary-action" :disabled="!editable || changed" @click="addRole('copy')">复制角色</button>
              <button class="pdm-secondary-action" :disabled="!editable || changed" @click="addRole('project')">项目副本</button>
              <button class="pdm-secondary-action" :disabled="!editable || changed || Boolean(deleteBlockedReason)" :title="deleteBlockedReason || undefined" @click="removeRole">删除角色</button>
            </div>
            <div v-if="activeCategory === 'project-center/文件' && permissionByCode.has(projectDownloadPermission)" class="authorization-note" aria-label="文件下载权限说明">
              下载需要同时授权项目文件下载、项目中心通用下载，并允许下载实际目录的文件。
              <button type="button" class="pdm-link-button" @click="openProjectDownloadPermission">
                {{ grant(projectDownloadPermission) ? '通用下载已勾选，查看权限' : '通用下载未勾选，前往设置' }}
              </button>
            </div>
            <div class="authorization-table">
              <table class="authorization-permission-table pdm-fit-columns">
                <colgroup><col class="authorization-operation-col" /><col /><col class="authorization-grant-col" /><col class="authorization-relationship-col" /></colgroup>
                <thead><tr><th scope="col">操作</th><th scope="col">说明</th><th scope="col">授权</th><th scope="col">适用关系</th></tr></thead>
                <tbody v-for="group in permissionGroups" :key="group.key">
                  <tr v-if="group.label" class="authorization-permission-group">
                    <th scope="rowgroup" colspan="4">{{ group.label }}</th>
                  </tr>
                  <tr v-for="p in group.rows" :key="p.code">
                    <td data-label="操作" :title="p.description || undefined">{{ p.name }}</td>
                    <td data-label="说明">
                      <div>
                        <small v-if="p.location.sectionKey !== selectedCategory">{{ p.location.path }}</small>
                        <small v-else-if="p.location.sectionLabel && p.module !== p.location.sectionLabel">{{ p.module }}</small>
                        <small v-if="p.catalogName">{{ p.description }}</small>
                        <small v-if="p.sensitive">敏感操作</small>
                      </div>
                    </td>
                    <td data-label="授权">
                      <input type="checkbox" :aria-label="`授权${p.name}`" :checked="Boolean(grant(p.code))" :disabled="!editable" @change="toggle(p.code, ($event.target as HTMLInputElement).checked)" />
                    </td>
                    <td data-label="适用关系">
                      <el-button v-if="grant(p.code)" link type="primary" aria-haspopup="dialog"
                        :aria-label="p.name + '适用关系'" :title="displayedScopes(p.code, p.scope).map(key => scopeLabel(key, p.scope)).join('、')"
                        class="authorization-scope-trigger" @click="openRelations(p.code)">
                        <span>{{ relationSummary(p.code, p.scope) }}</span>
                      </el-button>
                      <span v-else class="authorization-muted">未授权</span>
                    </td>
                  </tr>
                </tbody>
                <tbody v-if="!permissionGroups.length">
                  <tr><td colspan="4" class="authorization-empty">没有符合条件的权限。</td></tr>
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
        <button class="pdm-secondary-action" :disabled="!changed || saving" @click="reset">撤销修改</button>
        <button v-if="data.canEdit" class="pdm-primary-action" :disabled="!changed || !editable" @click="save">{{ saving ? '保存中' : '保存生效' }}</button>
      </footer>
    </template>
  </section>
</template>

<style scoped>
.authorization-scope-trigger { max-width: 100%; }
.authorization-scope-trigger :deep(span) {
  overflow: hidden;
  text-overflow: ellipsis;
}
.authorization-scope-picker { display: grid; gap: 10px; }
.authorization-advanced-scopes > summary { color: var(--pdm-theme-accent); cursor: pointer; }
.authorization-advanced-scopes > .authorization-scope-group + .authorization-scope-group,
.authorization-advanced-scopes > summary + .authorization-scope-group { margin-top: 8px; }
.authorization-role-positions > summary { cursor: pointer; }
.authorization-role-positions > summary > small { margin-inline-start: 6px; color: var(--pdm-muted); }
.authorization-role-positions[open] { padding: 6px 10px; border: 1px solid var(--pdm-border-soft); border-radius: 8px; }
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
.authorization-intro,
.authorization-detail-head,
.authorization-filters,
.authorization-footer {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.authorization-intro > div,
.authorization-detail-head > div,
.authorization-footer > span {
  flex: 1;
  min-width: 0;
}
.authorization-intro h2 {
  margin: 0;
  font-size: 18px;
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
  color: var(--pdm-muted);
  font-size: 12px;
}
.authorization-category-label {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-weight: 600;
}
.authorization-category-entry svg {
  flex-shrink: 0;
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
.authorization-permission-table .authorization-relationship-col { width: clamp(130px, 28%, 320px); }
.authorization-result-table .authorization-operation-col { width: clamp(150px, 17cqi, 240px); }
.authorization-table .authorization-grant-col { width: 56px; }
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
  .authorization-categories {
    grid-template-columns: minmax(0, 1fr);
    max-height: 176px;
  }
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
