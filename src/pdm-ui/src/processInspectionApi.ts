import { apiBase, authenticatedHeaders, downloadGeneratedFile, requestJson } from './api'

export type InspectionKind = 'incoming' | 'assembly'
export interface InspectionItem {
  name: string
  type: 'max' | 'range' | 'spread' | 'check'
  min: number | null
  max: number | null
  unit: string
  attachmentRequired: boolean
}
export interface InspectionTemplate {
  id: string
  name: string
  station: string
  kind: InspectionKind
  version: number
  items: InspectionItem[]
}
export type InspectionDraft = Omit<InspectionTemplate, 'id'> & { id: string | null }
export interface InspectionFile { id: string; name: string }
export interface InspectionValue {
  numbers: number[]
  passed: boolean | null
  files: InspectionFile[]
  qualified: boolean
}
export interface InspectionRecord {
  id: string
  projectId: string
  kind: InspectionKind
  template: InspectionTemplate | null
  station: string
  values: InspectionValue[]
  files: InspectionFile[]
  remark: string
  releasePackageId: string | null
  lotId: string | null
  workstationId: string | null
  quantity: number
  failedQuantity: number
  disposition: 'rework' | 'scrap' | ''
  qualified: boolean
  actorName: string
  createdAt: string
  originalId: string | null
  issueId: string | null
  issuePending: boolean
  drawingNumber: string
  partName: string
  revision?: string
  packageNumber?: string
  route: 'Self' | 'External' | ''
}
export interface InspectionProject {
  canManage: boolean
  canAssemble: boolean
  templates: InspectionTemplate[]
  records: InspectionRecord[]
}

const base = (projectId: string) => `/api/production-mobile/inspections/projects/${encodeURIComponent(projectId)}`
export function readInspectionProject(projectId: string, token: string) {
  return requestJson<InspectionProject>(base(projectId), {}, token)
}
export function saveInspectionTemplate(projectId: string, draft: InspectionDraft, token: string) {
  return requestJson<InspectionTemplate>(`${base(projectId)}/templates`, { method: 'PUT', body: JSON.stringify(draft) }, token)
}
export async function downloadInspectionFile(record: InspectionRecord, file: InspectionFile, token: string) {
  const path = `${base(record.projectId)}/records/${encodeURIComponent(record.id)}/files/${encodeURIComponent(file.id)}`
  const response = await fetch(apiBase + path, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new Error(response.status === 403 ? '没有下载该检验附件的权限。' : '读取检验附件失败，请刷新后重试。')
  await downloadGeneratedFile(await response.blob(), file.name)
}

export const inspectionKinds = { incoming: '来料检验', assembly: '装配验收' }
export const inspectionTypes = { max: '单值上限', range: '数值范围', spread: '多值极差', check: '勾选确认' }
export function inspectionStandard(item: InspectionItem) {
  if (item.type === 'check') return '勾选通过'
  const upper = item.type === 'range' ? `${item.min} 至 ${item.max}` : `≤ ${item.max}`
  return `${item.type === 'spread' ? '极差 ' : ''}${upper} ${item.unit || ''}`.trim()
}
