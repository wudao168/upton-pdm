import { requestJson } from './api'
import type { ValidationCheckGroup } from './types'

function groupPath(scope: string, groupId?: string) {
  const path = `/api${scope}/validation-check-catalog/groups`
  return groupId ? `${path}/${encodeURIComponent(groupId)}` : path
}

export function saveValidationCheckGroup(groupId: string | undefined, name: string, expectedRowVersion: number | null, token: string, scope = '') {
  return requestJson<ValidationCheckGroup>(groupPath(scope, groupId), {
    method: groupId ? 'PUT' : 'POST',
    body: JSON.stringify({ name, expectedRowVersion }),
  }, token)
}

export function deleteValidationCheckGroup(groupId: string, expectedRowVersion: number, token: string, scope = '') {
  return requestJson<void>(`${groupPath(scope, groupId)}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}
