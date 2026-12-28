import type { PermissionDefinition, ProjectPositionDefinition } from './types'

export interface RelationOption {
  key: string
  label: string
  description: string
  summary?: string
  disabled?: boolean
}

interface RelationGroup {
  title: string
  options: RelationOption[]
}

export const assignedProjectScope = 'role-project.assigned'
export const bomMasterApplyPermission = 'bom.master.apply'

const projectStaffingRecommendations = new Set([
  // 图档、BOM 与发布包
  'document.register', 'document.checkout', 'document.archive', 'document.archive.submit', 'document.restore',
  'document.recycle', 'document.obsolete', 'drawing-review.submit', 'bom.edit', bomMasterApplyPermission,
  'bom.mechanical.row.create', 'bom.mechanical.row.update', 'bom.mechanical.row.delete', 'bom.mechanical.row.restore', 'bom.mechanical.row.import',
  'bom.electrical.row.create', 'bom.electrical.row.update', 'bom.electrical.row.delete', 'bom.electrical.row.restore', 'bom.electrical.row.import',
  'release.create', 'release.edit', 'release.delete', 'release.submit', 'release.withdraw', 'release.mechanical',
  'release.electrical.view', 'release.electrical.create', 'release.electrical.edit', 'release.electrical.submit',
  'release.electrical.withdraw', 'release.electrical.delete',
  // 项目计划、分工与信息
  'project.delete', 'project.plan.create', 'project.plan.update', 'project.plan.progress',
  'project.plan.stage', 'project.plan.reuse', 'project.plan.schedule',
  'project.plan.delete', 'project.plan.baseline', 'project.plan.submit',
  'project.plan.change', 'project.plan.change-complete', 'project.plan.change-abandon',
  'project.phase-owners.manage', 'project.contact.edit', 'project.record.manage', 'project.opl.manage',
  'project.nameplate.edit', 'project.nameplate.execution.edit', 'project.nameplate.hardware.edit',
  // 项目文件和业务单据
  'folder.upload', 'folder.edit', 'project.file.move', 'project.file.delete', 'project.file.relocate', 'project.file.recycle', 'project.file.restore',
  'project.file.sample-demand.edit', 'project.file.sample-demand.archive', 'project.file.customer-change.edit', 'project.file.customer-change.archive',
  'project.file.pre-acceptance.edit', 'project.file.pre-acceptance.archive', 'project.file.final-acceptance.edit', 'project.file.final-acceptance.archive',
  // 项目质量资料、问题处置与总结编制
  'quality.incoming.upload', 'quality.assembly.upload', 'quality.inspection.upload', 'quality.pre-acceptance.upload', 'quality.final-acceptance.upload',
  'project.quality.manage', 'project.quality.close', 'project.quality.reopen', 'project.quality.void', 'project.summary.manage',
  // 项目执行预算、预算评估与费用提交
  'project.budget.edit', 'project.budget.execution.edit', 'project.budget.assessment.edit', 'financial.budget.maintain',
  'project.budget.summary.material.budget.edit', 'project.budget.summary.labor.budget.edit', 'project.expense.submit',
])

export function recommendsProjectStaffingRestriction(permission: Pick<PermissionDefinition, 'code' | 'scope'>) {
  return permission.scope === 'project' && projectStaffingRecommendations.has(permission.code)
}

export const authorizationProjectRelationModes = [
  { key: 'unrestricted', scope: 'company', label: '不限项目分工', description: '仅在角色已获授权的公司和项目范围内生效。' },
  { key: 'restricted', scope: assignedProjectScope, label: '按项目分工限制', description: '仅适用于本人实际承担分工的项目。项目经理、设计、阶段岗位、业务联系人等任一有效分工均可匹配。' },
] as const

export const mainDesignerMode = {
  key: 'main-designer', scope: 'MainDesigner', label: '本人担任主设计（含子项目）',
  description: '本人是主项目的主设计时，适用于主项目及其子项目。本人是子项目的主设计时，只适用于该子项目。',
} as const
const masterApplicationModes = [...authorizationProjectRelationModes, mainDesignerMode] as const
export type ProjectRelationMode = typeof masterApplicationModes[number]['key']

export function projectRelationModesFor(code?: string) {
  return code === bomMasterApplyPermission ? masterApplicationModes : authorizationProjectRelationModes
}

export function projectScopeForMode(mode: ProjectRelationMode) {
  return masterApplicationModes.find(option => option.key === mode)!.scope
}

export const authorizationRoleProjectScopes = [
  { key: 'role-project.main-and-children', label: '负责的主项目及其子项目', description: '本人在主项目承担该角色对应分工时，权限覆盖该主项目及其子项目。' },
  { key: 'role-project.direct', label: '仅直接分工的项目', description: '只覆盖本人实际被分配的项目。主项目的分工不自动覆盖子项目。' },
] as const

export const isRoleProjectScope = (key: string) => authorizationRoleProjectScopes.some(scope => scope.key === key)

function equivalentRoleScope(key: string, positions: readonly string[]) {
  if (positions.length !== 1) return key
  if (key === 'MainManager' && positions[0] === 'project-manager') return authorizationRoleProjectScopes[0].key
  if ((key === 'sales-contact' && positions[0] === 'sales') || (key === 'presales-contact' && positions[0] === 'presales'))
    return authorizationRoleProjectScopes[0].key
  if ((key === 'current-designer' && positions[0] === 'designer')
    || (key === 'current-hardware' && positions[0] === 'phase:ElectricalHardware'))
    return authorizationRoleProjectScopes[1].key
  return key
}

export function presentedRoleScopes(scopes: readonly string[], positions: readonly string[]) {
  return [...new Set(scopes.map(key => equivalentRoleScope(key, positions)))]
}

export function resolveRoleScopeSelection(selection: readonly string[], previous: readonly string[], positions: readonly string[]) {
  return selection.flatMap(option => {
    const existing = previous.filter(key => equivalentRoleScope(key, positions) === option)
    return existing.length ? existing : [option]
  })
}

interface RelationDraft {
  scopes: string[]
  mode: ProjectRelationMode
}

export function createRelationDraft(scopes: readonly string[], code?: string): RelationDraft {
  return {
    scopes: [...scopes],
    mode: projectRelationMode(scopes, code),
  }
}

export function applyProjectRelationMode(draft: RelationDraft, mode: ProjectRelationMode) {
  draft.mode = mode
  draft.scopes = [projectScopeForMode(mode)]
}

function projectRelationMode(scopes: readonly string[], code?: string): ProjectRelationMode {
  if (code === bomMasterApplyPermission && scopes.length === 1 && scopes[0] === mainDesignerMode.scope)
    return mainDesignerMode.key
  return scopes.includes('company') ? 'unrestricted' : 'restricted'
}

export function projectRelationDisplayScopes(scopes: readonly string[], code?: string) {
  if (!scopes.length || scopes.some(isNamedCompanyScope)) return [...scopes]
  return [projectScopeForMode(projectRelationMode(scopes, code))]
}

export function historicalScopeDescription(
  scopes: readonly string[], positions: readonly string[], labels: Record<string, string>, code?: string,
) {
  if (projectRelationMode(scopes, code) === mainDesignerMode.key) return ''
  if (scopes.some(scope => scope === 'company' || scope === assignedProjectScope || isNamedCompanyScope(scope))) return ''
  return scopes.map(scope => {
    if (scope === 'project-manager') return '本人担任项目经理或协同项目经理的当前项目'
    if (scope === 'division-manager') return '本人主管或协管的执行单位及其下级单位负责的项目'
    if (scope === 'MainDesigner') return '主设计负责的项目（含主项目下的子项目）'
    if (scope === 'current-designer') return '本人被分配为设计人员的项目'
    if (scope === 'current-hardware') return '本人实际担任硬件工程师的项目（主项目分工不自动覆盖子项目）'
    if (scope === 'role-project.main-and-children') return `在主项目担任${positions.join('或') || '原角色分工'}时，覆盖主项目及其子项目`
    if (scope === 'role-project.direct') return `仅本人直接担任${positions.join('或') || '原角色分工'}的项目`
    return authorizationRelationLabel(scope, 'project', labels)
  }).join('或')
}

const managedProjectScopes = ['MainManager', 'ChildManager']
const managedProjects: RelationOption = {
  key: 'managed-main-or-child-projects',
  label: '负责的主项目或子项目',
  description: '本人是主项目的项目经理或协同项目经理时，适用于该主项目及其子项目。本人仅负责子项目时，适用于本人负责的子项目。',
  summary: '项目经理（负责的主项目或子项目）',
}

export function relationOptionSelection(scopes: readonly string[]) {
  if (!managedProjectScopes.every(scope => scopes.includes(scope))) return [...scopes]
  return [...new Set(scopes.map(scope => managedProjectScopes.includes(scope) ? managedProjects.key : scope))]
}

export function scopesForRelationOptions(options: readonly string[]) {
  return [...new Set(options.flatMap(key => key === managedProjects.key ? managedProjectScopes : [key]))]
}

const groups: RelationGroup[] = [
  { title: '主设计', options: [
    { key: mainDesignerMode.scope, label: '本人负责的项目', description: mainDesignerMode.description, summary: '主设计（负责的项目）' },
  ] },
  { title: '设计与电气', options: [
    { key: 'current-designer', label: '仅本项目设计人员', description: '只看正在操作的项目的设计人员名单。' },
    { key: 'current-hardware', label: '仅本项目硬件工程师', description: '只看当前打开项目的「硬件工程师」。' },
    { key: 'project-designer', label: '本项目的主设计或设计人员', description: '匹配正在操作的项目中这两类分工。' },
  ] },
  { title: '事业部范围', options: [
    { key: 'division-manager', label: '我管理的事业部项目', description: '项目由本人管理的事业部或其下级单位执行。' },
    { key: 'division-member', label: '我所在的事业部项目', description: '本人是项目执行单位或其下级单位的成员。' },
  ] },
  { title: '销售与售前', options: [
    { key: 'sales-contact', label: '销售经理', description: '以所属主项目的「销售经理」为准。' },
    { key: 'presales-contact', label: '售前工程师', description: '以所属主项目的「售前工程师」为准。' },
  ] },
  { title: '文件目录', options: [
    { key: 'commercial-folder', label: '仅售前资料或客户资料目录', description: '只在操作项目的售前资料或客户资料目录时匹配。' },
    { key: 'release-folder', label: '仅发布资料目录', description: '只在操作项目的发布资料目录时匹配。' },
  ] },
]
const existingOnly: RelationOption[] = [
  { key: 'MainManager', label: '项目经理（负责的主项目及其子项目）', description: '根据所属主项目的项目经理和协同项目经理匹配。' },
  { key: 'ChildManager', label: '项目经理（仅负责的子项目）', description: '根据当前子项目的项目经理和协同项目经理匹配。' },
  { key: 'project-manager', label: '项目经理（仅当前项目，含协同）', description: '' },
  { key: 'primary-project-manager', label: '项目经理（仅当前项目，不含协同）', description: '' },
  { key: 'root-primary-manager', label: '项目经理（负责的主项目及其子项目，不含协同）', description: '' },
  { key: 'project-lead', label: '主设计（仅当前项目）', description: '' },
  { key: 'root-design-lead', label: '主设计（仅主项目）', description: '' },
  { key: 'Engineer', label: '设计人员、电气工程师或硬件工程师', description: '匹配当前项目的这三类人员，并包含所属主项目的电气和硬件分工。' },
  { key: 'Other', label: '未分配项目岗位的人员', description: '' },
]
const labels = new Map([...groups.flatMap(group => group.options), ...existingOnly, managedProjects]
  .map(option => [option.key, option.summary ?? option.label] as const))
const roleSpecificLegacyScopes = new Set(['MainDesigner', 'current-designer', 'current-hardware', 'project-designer',
  'sales-contact', 'presales-contact', managedProjects.key])
const folderPermissions = new Set(['folder.view', 'folder.download', 'folder.upload', 'folder.edit', 'folder.manage'])
export const isApplicationBudgetPermission = (code: string) => applicationBudgetPermissions.has(code)
const companyDivisionManagerScope = 'company-division-manager'
const applicationBudgetPermissions = new Set(['project.application.budget.view', 'project.application.budget.edit'])
export const isNamedCompanyScope = (key: string) => key.startsWith('company:')

export function authorizationRelationLabel(key: string, permissionScope: string | undefined, available: Record<string, string>, code?: string) {
  if (code === bomMasterApplyPermission && key === mainDesignerMode.scope) return mainDesignerMode.label
  if (key === 'company') return permissionScope === 'project' ? authorizationProjectRelationModes[0].label : '授权公司内'
  if (key === assignedProjectScope) return authorizationProjectRelationModes[1].label
  return authorizationRoleProjectScopes.find(scope => scope.key === key)?.label ?? labels.get(key) ?? available[key] ?? key
}

export function authorizationRelationGroups(permission: { code: string; scope?: string }, available: Record<string, string>,
  positions: ProjectPositionDefinition[], saved: string[], editableCompanyScope?: string | null,
  rolePositions?: readonly string[]): RelationGroup[] {
  if (permission.scope !== 'project') {
    const options = available.company ? [
      { key: 'company', label: '授权公司内', description: '在已授予该角色的公司范围内适用。' },
    ] : []
    if (applicationBudgetPermissions.has(permission.code) && available[companyDivisionManagerScope]) {
      options.push({
        key: companyDivisionManagerScope, label: available[companyDivisionManagerScope],
        description: '本人是当前公司有效事业部的负责人或协同负责人时适用。',
      })
    }
    return [{ title: '授权范围', options }]
  }

  if (saved.some(isNamedCompanyScope)) {
    const options: RelationOption[] = saved.filter(isNamedCompanyScope).map(key => ({
      key, label: available[key] ?? '指定公司', description: '按项目实际归属的公司匹配。', disabled: key !== editableCompanyScope,
    }))
    if (available.company && saved.length === 1 && saved[0] === editableCompanyScope) {
      options.push({
        ...authorizationProjectRelationModes[0], key: 'company',
      })
    }
    return [{ title: '已保存的指定公司范围', options }]
  }

  const namedCompanies = Object.entries(available)
    .filter(([key]) => isNamedCompanyScope(key) && (saved.includes(key) || key === editableCompanyScope))
    .map(([key, label]) => ({ key, label, description: '按项目实际归属的公司匹配。', disabled: key !== editableCompanyScope }))
  if (saved.some(isNamedCompanyScope)) return [{ title: '授权范围', options: namedCompanies }]

  const hasFolder = folderPermissions.has(permission.code)
  const availableOptions = (options: RelationOption[]) => options.filter(option => Object.hasOwn(available, option.key))
  const result = groups.map(group => {
    const options = availableOptions(group.options)
    return {
      ...group,
      options: group.title === '文件目录' && !hasFolder
        ? options.filter(option => saved.includes(option.key))
          .map(option => ({ ...option, description: '此操作不涉及文件目录，保留显示以便核对已有配置。' }))
        : options,
    }
  }).filter(group => group.options.length > 0)
  if (managedProjectScopes.every(scope => Object.hasOwn(available, scope))) {
    result.unshift({ title: '项目经理', options: [managedProjects] })
  }
  const custom = positions.filter(position => !position.isSystem && Object.hasOwn(available, position.key))
  if (custom.length) {
    result.push({
      title: '自定义项目岗位',
      options: custom.map(position => ({
        key: position.key,
        label: position.name + (position.isActive ? '' : '（已停用）'),
        description: position.isActive
          ? position.scope === 'subtree' ? '按项目岗位分工匹配，主项目的分工也覆盖子项目。' : '仅按当前项目的岗位分工匹配。'
          : '该项目岗位已停用，目前不匹配。',
      })),
    })
  }
  const known = new Set(['company', companyDivisionManagerScope, assignedProjectScope, ...labels.keys(), ...authorizationRoleProjectScopes.map(scope => scope.key),
    ...custom.map(position => position.key)])
  const additional = Object.entries(available).filter(([key]) => !known.has(key) && !isNamedCompanyScope(key))
  if (additional.length) {
    result.push({ title: '其他关系',
      options: additional.map(([key, label]) => ({ key, label, description: '' })) })
  }
  const savedOptions = relationOptionSelection(rolePositions ? presentedRoleScopes(saved, rolePositions) : saved)
  const savedExisting = existingOnly.filter(option => savedOptions.includes(option.key))
  if (savedExisting.length) result.push({ title: '已保存的旧条件', options: savedExisting })
  if (!rolePositions) return result

  const legacy = result.flatMap(group => group.options.filter(option => roleSpecificLegacyScopes.has(option.key)
    && equivalentRoleScope(option.key, rolePositions) === option.key && savedOptions.includes(option.key)))
  const advanced = result.map(group => ({
    ...group,
    options: group.options.filter(option => equivalentRoleScope(option.key, rolePositions) === option.key
      && !roleSpecificLegacyScopes.has(option.key)),
  })).filter(group => group.options.length > 0)
  if (legacy.length) {
    const group = advanced.find(item => item.title === '已保存的旧条件')
    if (group) group.options.push(...legacy)
    else advanced.push({ title: '已保存的旧条件', options: legacy })
  }
  return advanced
}
