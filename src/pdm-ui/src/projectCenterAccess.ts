import { computed, inject, type ComputedRef, type InjectionKey } from 'vue'
import type { ProjectSummary } from './types'

export const projectCenterSchema = 'system.project-center-permissions.v1'
export const projectCenterAccessKey: InjectionKey<ComputedRef<readonly string[]>> = Symbol('project-center-permissions')

export function projectCenterPermissions(project: ProjectSummary, sessionPermissions: readonly string[]) {
  if ((project.permissionSchemaVersion ?? 0) < 2) return sessionPermissions
  return [projectCenterSchema, ...(project.effectiveProjectPermissions ?? [])]
}

export function canViewProjectTab(permissions: readonly string[], tab: string) {
  if (tab === 'summary') return permissions.includes('project.summary.view')
  if (tab === 'gallery') return permissions.includes('project.tab.gallery.view')
  return !permissions.includes(projectCenterSchema) || permissions.includes(`project.tab.${tab}.view`)
}

export function canPerformProjectOperation(permissions: readonly string[], action: string) {
  return !permissions.includes(projectCenterSchema) || permissions.includes(`project.content.${action}`)
}

export function useProjectCenterAccess() {
  const permissions = inject(projectCenterAccessKey, computed<readonly string[]>(() => []))
  const allows = (action: string) => canPerformProjectOperation(permissions.value, action)
  return {
    canViewTab: (tab: string) => canViewProjectTab(permissions.value, tab),
    write: computed(() => allows('write')), download: computed(() => allows('download')),
    export: computed(() => allows('export')), print: computed(() => allows('print')),
  }
}
