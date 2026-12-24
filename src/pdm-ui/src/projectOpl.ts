export interface OplAttachment { id: string; name: string; length: number }
export interface OplIssue {
  id: string; projectId: string; number: number; description: string; priority: string; status: string
  owner: string; dueDate: string | null; solution: string; createdBy: string; createdAt: string
  expectedCompletionDate?: string | null
  createdByDisplayName?: string | null
  completedAt: string | null; updatedBy: string; updatedAt: string; rowVersion: number; attachments: OplAttachment[]; relatedProjectId?: string | null
  notification?: { sent: boolean; message: string }
}
export interface OplReleaseRecord { releasePackageId: string; projectId: string; packageNumber: string; bomType: string; drawingCount: number; publishedAt: string }
export interface OplRow { issue: OplIssue; canEdit: boolean; canComplete: boolean; isNew?: boolean; releases?: OplReleaseRecord[]; projectWorkStage?: string | null }
export interface OplProject { id: string; code: string; name: string }
export interface OplView { rows: OplRow[]; people: Array<{ username: string; displayName: string; canReceiveAssignment?: boolean }>; rootProject?: OplProject; subprojects?: OplProject[]; projectWorkStage?: string | null }

export function oplProjectWorkLabel(stage?: string | null) {
  if (stage === 'Paused') return '项目已暂停'
  if (stage === 'Cancelled') return '项目已取消'
  if (stage === 'Terminated') return '项目已终止'
  return ''
}
export interface OplImportPreview {
  previewId: string
  canCommit: boolean
  rows: Array<{ line: number; state: 'add' | 'skip' | 'error'; project: string; description: string; owner: string; message: string }>
}
export interface OplImportResult { added: number; skipped: number }

export interface OplInput {
  description: string; priority: string; status: string; owner: string; dueDate: string | null
  solution: string; expectedRowVersion: number; attachmentIds: string[]; relatedProjectId: string | null
  notifyGroup?: boolean
  expectedCompletionDate?: string | null
}
