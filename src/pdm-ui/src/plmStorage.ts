export const activeCompanyKey = 'plm_active_organization'
export const sessionKey = 'upton-plm-session'

export function legacyPlmKey(key: string): string {
  return key.replace(/^upton-plm(?=[:-])/, 'upton-pdm').replace(/^plm(?=[_.])/, 'pdm')
}

export function currentPlmKey(key: string): string {
  return key.replace(/^upton-pdm(?=[:-])/, 'upton-plm').replace(/^pdm(?=[_.])/, 'plm')
}

export function readPlmStorage(storage: Storage, key: string): string | null {
  const current = storage.getItem(key)
  const legacy = legacyPlmKey(key)
  return current ?? (key === legacy ? null : storage.getItem(legacy))
}

export function clearPlmStorage(storage: Storage, key: string): void {
  storage.removeItem(key)
  const legacy = legacyPlmKey(key)
  if (key !== legacy) storage.removeItem(legacy)
}
