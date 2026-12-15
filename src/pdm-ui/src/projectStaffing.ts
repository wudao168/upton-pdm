import type { OrganizationDirectory, ProjectSummary } from './types'

export function companyStaffingUsers(directory: OrganizationDirectory, companyId?: string) {
  return companyId ? directory.users.filter(user => user.isActive && user.companyId === companyId) : []
}

export function divisionStaffingUsers(directory: OrganizationDirectory, divisionId?: string) {
  if (!divisionId) return []
  const activeUnits = new Map(directory.units.filter(unit => unit.isActive).map(unit => [unit.id, unit]))
  const membershipScope = new Map<string, boolean>()
  function inDivision(id: string) {
    const seen = new Set<string>()
    let current = activeUnits.get(id)
    while (current && !seen.has(current.id)) {
      if (current.id === divisionId) return true
      if (membershipScope.has(current.id)) return membershipScope.get(current.id)!
      seen.add(current.id)
      current = current.parentUnitId ? activeUnits.get(current.parentUnitId) : undefined
    }
    return false
  }
  const members = new Set<string>()
  for (const item of directory.memberships) {
    if (!membershipScope.has(item.unitId)) membershipScope.set(item.unitId, inDivision(item.unitId))
    if (membershipScope.get(item.unitId)) members.add(item.username.toLowerCase())
  }
  return directory.users.filter(user => user.isActive && members.has(user.username.toLowerCase()))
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

export function canManageMainProjectStaffing(project: ProjectSummary) {
  return !project.parentProjectId && project.canManageMainStaffing && canWriteProject(project)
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
