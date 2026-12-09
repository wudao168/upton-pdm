export const requestIdHeader = 'X-PLM-Request-ID'
export const folderIdHeader = 'X-PLM-Folder-ID'
export const documentViewHeader = 'X-PLM-Document-View'
export const nameplateViewHeader = 'X-PLM-Nameplate-View'
export const sessionExpiredEvent = 'plm-session-expired'
export const clientVersionEvent = 'plm-client-version'
export const legacyClientVersionEvent = 'pdm-client-version'

export function setPlmHeader(headers: Headers, name: string, value: string) {
  headers.set(name, value)
  // One request can be read by either version during coordinated server and client upgrades.
  headers.set(legacyHeader(name), value)
}

export function plmHeader(name: string, value: string): Record<string, string> {
  return { [name]: value, [legacyHeader(name)]: value }
}

function legacyHeader(name: string): string {
  return name.replace('X-PLM-', 'X-PDM-')
}
