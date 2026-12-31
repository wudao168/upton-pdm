import type { OrganizationDirectory, ProjectSummary } from './types'

export function companyStaffingUsers(directory: OrganizationDirectory, companyId?: string) {
  return companyId ? directory.users.filter(user => user.isActive && user.companyId === companyId) : []
}

export function companyStaffingOptions(directory: OrganizationDirectory, companyId?: string, executionUnitId?: string) {
  const activeUnits = new Map(directory.units.filter(unit => unit.isActive && unit.organizationId === companyId).map(unit => [unit.id, unit]))
  const unitDivisions = new Map<string, string | undefined>()
  function divisionFor(id: string) {
    const seen = new Set<string>()
    let current = activeUnits.get(id)
    while (current && !seen.has(current.id)) {
      if (current.kind === 'BusinessDivision') return current.id
      if (unitDivisions.has(current.id)) return unitDivisions.get(current.id)
      seen.add(current.id)
      current = current.parentUnitId ? activeUnits.get(current.parentUnitId) : undefined
    }
  }
  const affiliations = new Map<string, { primary?: string; divisions: Set<string> }>()
  for (const item of directory.memberships) {
    if (!unitDivisions.has(item.unitId)) unitDivisions.set(item.unitId, divisionFor(item.unitId))
    const division = unitDivisions.get(item.unitId)
    if (!division) continue
    const username = item.username.toLowerCase()
    const affiliation = affiliations.get(username) ?? { primary: undefined, divisions: new Set<string>() }
    affiliation.divisions.add(division)
    if (item.isPrimary) affiliation.primary = division
    affiliations.set(username, affiliation)
  }
  return companyStaffingUsers(directory, companyId).map(user => {
    const affiliation = affiliations.get(user.username.toLowerCase())
    const divisionIds = [...(affiliation?.divisions ?? [])]
    if (affiliation?.primary) divisionIds.sort((left, right) => Number(right === affiliation.primary) - Number(left === affiliation.primary))
    const divisions = divisionIds.map(id => activeUnits.get(id)!.name).join('、')
    const displayName = user.displayName?.trim()
    const name = displayName && displayName.toLowerCase() !== user.username.toLowerCase() ? displayName : '姓名待补充'
    return { ...user, label: `${name} · ${divisions || '事业部待补充'}`, inExecutionDivision: Boolean(executionUnitId && affiliation?.divisions.has(executionUnitId)) }
  }).sort((left, right) => Number(right.inExecutionDivision) - Number(left.inExecutionDivision))
}

export function canChangeProjectManager(currentUsername: string, project: ProjectSummary | null) {
  if (!project || !currentUsername.trim() || !canManageMainProjectStaffing(project) || project.canReassignPrimaryManager !== true) return false
  return currentUsername.trim().toLowerCase() !== project.primaryProjectManager?.trim().toLowerCase()
    || project.effectiveProjectPermissions?.includes('project.staffing.replace-self') === true
}

export function staffingChangeError(currentUsername: string, project: ProjectSummary | null, primaryManager: string) {
  if (!project || !canManageMainProjectStaffing(project)) return '该项目的人员配置权限已变化，请刷新后重新确认。'
  if (primaryManager.trim().toLowerCase() === project.primaryProjectManager?.trim().toLowerCase()
    || canChangeProjectManager(currentUsername, project)) return ''
  return currentUsername.trim().toLowerCase() === project.primaryProjectManager?.trim().toLowerCase()
    ? '转交本人职责需要该项目的「转让项目经理权限」。'
    : '更换主项目经理需要公司或所管理执行单位范围内的人员配置权限。'
}

function canWriteProject(project: ProjectSummary) {
  return project.effectiveProjectPermissions?.includes('project.content.write') === true
}

export function canClaimMainProject(project: ProjectSummary) {
  return !project.parentProjectId && !!project.executionUnitId && !project.primaryProjectManager?.trim()
    && canWriteProject(project) && project.effectiveProjectPermissions?.includes('project.staffing.claim-self') === true
}

export function canManageMainProjectStaffing(project: ProjectSummary) {
  return !project.parentProjectId && project.canManageMainStaffing && canWriteProject(project)
}

export function canAssignChildProjectManager(project: ProjectSummary) {
  return Boolean(project.parentProjectId && project.canAssignChildProjectManager && canWriteProject(project))
}

export function canAssignProjectDesigners(project: ProjectSummary) {
  return project.canAssignDesigners && canWriteProject(project)
}

export function canManageProjectPhaseOwners(project: ProjectSummary) {
  return project.canManagePhaseOwners === true
}

export function canEditCustomProjectPositions(project: ProjectSummary) {
  return project.canAssignCustomProjectPositions === true
}
