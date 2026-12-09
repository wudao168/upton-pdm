import { requestJson } from './api'

export const bomTreatmentFields = [
  { key: 'surfaceTreatment', label: '表面处理' },
  { key: 'heatTreatment', label: '热处理' },
] as const

export type BomTreatmentField = typeof bomTreatmentFields[number]['key']
export type BomMaterialRule = { material: string; note: string } & Record<BomTreatmentField, string[]>
export type BomEntryOptions = { revision: number; material: string[]; materialRules?: BomMaterialRule[] | null }
  & Record<BomTreatmentField, string[]>

export const bomMaterialKey = (value?: string) => (value ?? '').trim().toLowerCase()
export const splitBomEntryOptions = (value: string) => [...new Set(value.split(/\r?\n/).map(item => item.trim()).filter(Boolean))]

export function readBomEntryOptions(projectId: string, token: string) {
  return requestJson<{ options: BomEntryOptions; canManage: boolean }>(`/api/bom-entry-options/${encodeURIComponent(projectId)}`, {}, token)
}

export function saveBomEntryOptions(projectId: string, token: string, options: BomEntryOptions) {
  return requestJson<BomEntryOptions>(`/api/bom-entry-options/${encodeURIComponent(projectId)}`, { method: 'PUT', body: JSON.stringify(options) }, token)
}
