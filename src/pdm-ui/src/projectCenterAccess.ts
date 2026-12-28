import { computed, inject, type ComputedRef, type InjectionKey } from 'vue'
import type { BomKind, ProjectSummary, ReleasePackageAction, ReleasePackageSummary } from './types'

export const projectCenterSchema = 'system.project-center-permissions.v1'
export const projectCenterAccessKey: InjectionKey<ComputedRef<readonly string[]>> = Symbol('project-center-permissions')

export function projectCenterPermissions(project: ProjectSummary, sessionPermissions: readonly string[]) {
  if ((project.permissionSchemaVersion ?? 0) < 2) return sessionPermissions
  return [projectCenterSchema, ...(project.effectiveProjectPermissions ?? [])]
}

export function canViewProjectTab(permissions: readonly string[], tab: string) {
  if (tab === 'summary') return permissions.includes('project.summary.view')
  if (tab === 'release') return canReadGeneralReleases(permissions) || canReadElectricalReleases(permissions) || canReadElectricalDrawingReleases(permissions)
  if (tab === 'gallery') return permissions.includes('project.tab.gallery.view')
  return !permissions.includes(projectCenterSchema) || permissions.includes(`project.tab.${tab}.view`)
}

export function canPerformProjectOperation(permissions: readonly string[], action: string) {
  return !permissions.includes(projectCenterSchema) || permissions.includes(`project.content.${action}`)
}

export function canAccessBomRows(permissions: readonly string[], kind: BomKind, action: 'view' | 'update' | 'export' = 'view') {
  if (!permissions.includes(projectCenterSchema)) return true
  const prefix = kind === 'Electrical' ? 'bom.electrical.row.' : 'bom.mechanical.row.'
  if (!canViewProjectTab(permissions, 'bom') || !permissions.includes(prefix + 'view')) return false
  if (action === 'view') return true
  return permissions.includes(prefix + action) && canPerformProjectOperation(permissions, action === 'export' ? 'export' : 'write')
}

export function canReadGeneralReleases(permissions: readonly string[]) {
  return !permissions.includes(projectCenterSchema)
    || permissions.includes('project.tab.release.view') && permissions.includes('release.view')
}

function canReadElectricalReleases(permissions: readonly string[]) {
  return permissions.includes('project.tab.release.view') && permissions.includes('release.electrical.view')
    && permissions.includes('project.content.view') && canAccessBomRows(permissions, 'Electrical')
}

function canReadElectricalDrawingReleases(permissions: readonly string[]) {
  return ['project.tab.release.view', 'project.content.view', 'release.electrical-drawing.view'].every(code => permissions.includes(code))
}

export function canPerformElectricalReleaseAction(permissions: readonly string[], action: ReleasePackageAction) {
  return canReadElectricalReleases(permissions) && canAccessBomRows(permissions, 'Electrical', 'update')
    && permissions.includes(`release.electrical.${action}`)
}

export function visibleReleasePackages(packages: ReleasePackageSummary[], permissions: readonly string[]) {
  if (canReadGeneralReleases(permissions)) return packages
  if (!canReadElectricalReleases(permissions)) return []
  return packages.filter(item => ['ElectricalLongLead', 'ElectricalFormal', 'ElectricalSupplement'].includes(item.scope))
}

export type PlanOperation = 'create' | 'update' | 'delete' | 'baseline' | 'submit' | 'progress' | 'stage'
  | 'reuse' | 'schedule' | 'change' | 'change-complete' | 'change-abandon'

export function canWritePlan(project: ProjectSummary) {
  if ((project.permissionSchemaVersion ?? 0) < 2) return true
  const permissions = project.effectiveProjectPermissions ?? []
  return permissions.includes('project.view') && permissions.includes('project.tab.project-plan.view')
    && permissions.includes('project.plan.view') && permissions.includes('project.content.write')
}

export function canPerformPlanOperation(project: ProjectSummary | undefined, action: PlanOperation, legacyEdit?: boolean) {
  if (!project) return false
  const permissions = project.effectiveProjectPermissions ?? []
  // 旧版结果只提供计划总权限，新版按实际项目和单项操作校验。
  if ((project.permissionSchemaVersion ?? 0) < 2) return legacyEdit ?? permissions.includes('project.plan.edit')
  return canWritePlan(project) && permissions.includes(`project.plan.${action}`)
}

export function canApproveReleaseNode(permissions: readonly string[]) {
  return (permissions.includes('release.node.approve') || permissions.includes('approval.decide'))
    && canPerformProjectOperation(permissions, 'write') && canReadGeneralReleases(permissions)
}

export function useProjectCenterAccess() {
  const permissions = inject(projectCenterAccessKey, computed<readonly string[]>(() => []))
  const allows = (action: string) => canPerformProjectOperation(permissions.value, action)
  return {
    canViewTab: (tab: string) => canViewProjectTab(permissions.value, tab),
    procurementReturnEdit: computed(() => canViewProjectTab(permissions.value, 'procurement')
      && allows('write') && permissions.value.includes('project.procurement.return.edit')),
    generalReleases: computed(() => canReadGeneralReleases(permissions.value)),
    electricalReleases: computed(() => canReadElectricalReleases(permissions.value)),
    electricalDrawingReleases: computed(() => canReadElectricalDrawingReleases(permissions.value)),
    projectFiles: computed(() => canViewProjectTab(permissions.value, 'files') && permissions.value.includes('project.file.view')),
    projectFileDownload: computed(() => allows('download') && (!permissions.value.includes(projectCenterSchema)
      || permissions.value.includes('project.file.download'))),
    planReadable: computed(() => canViewProjectTab(permissions.value, 'project-plan')
      && (!permissions.value.includes(projectCenterSchema) || permissions.value.includes('project.plan.view'))),
    canExportBom: (kind: BomKind) => canAccessBomRows(permissions.value, kind, 'export'),
    write: computed(() => allows('write')), download: computed(() => allows('download')),
    export: computed(() => allows('export')), print: computed(() => allows('print')),
  }
}
