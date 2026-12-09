import { requestJson } from './api'
import type { OrganizationUnitDeletionReadiness } from './types'

const unitPath = (unitId: string) => `/api/organization-units/${encodeURIComponent(unitId)}`

export function readOrganizationUnitDeletionReadiness(unitId: string, token: string, signal?: AbortSignal) {
  return requestJson<OrganizationUnitDeletionReadiness>(`${unitPath(unitId)}/deletion-readiness`, { signal }, token)
}

export function deleteOrganizationUnit(unitId: string, token: string) {
  return requestJson<void>(unitPath(unitId), { method: 'DELETE' }, token)
}
