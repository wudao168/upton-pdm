import { canAccessBomRows, canReadGeneralReleases, canViewProjectTab, projectCenterPermissions, visibleReleasePackages } from './projectCenterAccess'
import { classifyVersionAlignment } from './drawingRevision'
import type { CalculatorReportType } from './designTools/calculatorPdfTitle'
import type { MaterialKind, U9MaterialCodeSyncRow } from './types'
import { documentViewHeader, folderIdHeader, nameplateViewHeader, plmHeader, requestIdHeader, sessionExpiredEvent, setPlmHeader } from './plmProtocol'
import { activeCompanyKey, legacyPlmKey, readPlmStorage } from './plmStorage'
import { forwardAbortSignal } from './requestCancellation'
import type { BonusView, BonusSettings, BonusSettingsView, BonusPerson, BonusEvidence, BonusScore, BonusBook } from './projectBonus'
export const getProjectBonus = (id: string, token: string) => requestJson<BonusView>(`/api/projects/${id}/bonus`, {}, token)
export const getProjectBonusHistory = (id: string, token: string) => requestJson<BonusBook[]>(`/api/projects/${id}/bonus/history`, {}, token)
export const getProjectBonusSettings = (token: string) => requestJson<BonusSettingsView>('/api/settings/project-bonus', {}, token)
export const saveProjectBonusSettings = (input: BonusSettings, token: string) => requestJson<BonusSettingsView>('/api/settings/project-bonus', { method: 'PUT', body: JSON.stringify(input) }, token)
export const saveProjectBonus = (id: string, phase: string, input: { expectedRowVersion: number; people: BonusPerson[]; evidence: BonusEvidence[]; milestoneEvidence: string; startScoring: boolean }, token: string) => requestJson<BonusView>(`/api/projects/${id}/bonus/${phase}`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const scoreProjectBonus = (id: string, phase: string, expectedRowVersion: number, scores: BonusScore[], token: string) => requestJson<BonusView>(`/api/projects/${id}/bonus/${phase}/scores`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, scores }) }, token)
export const actProjectBonus = (id: string, phase: string, action: string, expectedRowVersion: number, comment: string, token: string) => requestJson<BonusView>(`/api/projects/${id}/bonus/${phase}/${action}`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, comment }) }, token)
export const payProjectBonus = (id: string, phase: string, input: { expectedRowVersion: number; amount: number; date: string; voucher: string }, token: string) => requestJson<BonusView>(`/api/projects/${id}/bonus/${phase}/payment`, { method: 'POST', body: JSON.stringify(input) }, token)
import type { ExpenseDirectory, ExpenseView, SaveExpense } from './expenseRequests'
export const getExpenseRequests = (projectId: string, token: string) => requestJson<ExpenseDirectory>(`/api/projects/${projectId}/expense-requests`, {}, token)
export const previewExpenseRequest = (projectId: string, input: SaveExpense, token: string) => requestJson<{ steps: string[]; totalAmount: number }>(`/api/projects/${projectId}/expense-requests/preview`, { method: 'POST', body: JSON.stringify(input) }, token)
export const saveExpenseRequest = (projectId: string, id: string, input: SaveExpense, token: string) => requestJson<ExpenseView>(`/api/projects/${projectId}/expense-requests/${id}`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const decideExpenseRequest = (projectId: string, id: string, input: { expectedRowVersion: number; approve: boolean; comment: string; businessNote?: string }, token: string) => requestJson<ExpenseView>(`/api/projects/${projectId}/expense-requests/${id}/decision`, { method: 'POST', body: JSON.stringify(input) }, token)
export const withdrawExpenseRequest = (projectId: string, id: string, expectedRowVersion: number, token: string) => requestJson<ExpenseView>(`/api/projects/${projectId}/expense-requests/${id}/withdraw`, { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
import type { ProductionSupplierCatalog, ProductionSupplierChoices, SaveProductionSupplier } from './productionSuppliers'
import type { WorkHoursView, SaveWorkHours, MoveWorkHoursDay, WorkHourRevision, WorkHoursManagement, WorkHoursSheet, WorkHoursProject, SaveWorkHoursGroupSettings, WorkHoursAdjustmentView } from './workHours'
import type { BrowserCadCapability, BrowserCadTarget, BrowserCadTicket } from './browserCadArchive'
export const readBrowserCadCapability = (projectId: string | undefined, token: string) => requestJson<BrowserCadCapability>(`/api/browser-archives/capabilities${projectId ? `?projectId=${encodeURIComponent(projectId)}` : ''}`, {}, token)
export const setBrowserCadEnabled = (enabled: boolean, token: string) => requestJson<{ enabled: boolean }>('/api/browser-archives/settings', { method: 'PUT', body: JSON.stringify({ enabled }) }, token)
export const readBrowserCadTicket = (id: string, token: string) => requestJson<BrowserCadTicket>(`/api/browser-archives/${id}`, {}, token)
export const startBrowserCadArchive = (id: string, rootPath: string, token: string) => requestJson<BrowserCadTicket>(`/api/browser-archives/${id}/start`, { method: 'POST', body: JSON.stringify({ rootPath }) }, token)
export const retryBrowserCadPreviews = (id: string, token: string) => requestJson<BrowserCadTicket>(`/api/browser-archives/${id}/previews/retry`, { method: 'POST' }, token)
export async function stageBrowserCadArchive(id: string, target: BrowserCadTarget, files: File[], token: string, signal?: AbortSignal) {
  const body = new FormData(); body.append('target', JSON.stringify(target))
  files.forEach(file => body.append('files', file, file.webkitRelativePath || file.name))
  let response: Response
  try { response = await fetch(`${apiBase}/api/browser-archives/${id}/files${target.projectId ? `?projectId=${encodeURIComponent(target.projectId)}` : ''}`, { method: 'POST', headers: authenticatedHeaders(token), body, signal }) }
  catch { throw new Error('文件接收结果尚未确认，请保留原文件，重新打开存档窗口核对任务。') }
  if (!response.ok) { const detail = await response.json().catch(() => ({})); throw new Error(detail.message || '文件接收失败，请检查权限及文件大小后重试。') }
  return await response.json() as BrowserCadTicket
}
export const readWorkHours = (from: string, to: string, report: boolean, token: string, summaryOnly = false) => requestJson<WorkHoursView>(`/api/work-hours?${new URLSearchParams({ from, to, report: String(report), ...(summaryOnly ? { summaryOnly: 'true' } : {}) })}`, {}, token)
export const saveWorkHours = (input: SaveWorkHours, token: string) => requestJson<WorkHoursView>('/api/work-hours', { method: 'PUT', body: JSON.stringify(input) }, token)
export const moveWorkHoursDay = (input: MoveWorkHoursDay, token: string) => requestJson<WorkHoursView>('/api/work-hours/move-day', { method: 'POST', body: JSON.stringify(input) }, token)
export const readWorkHoursHistory = (month: string, token: string) => requestJson<WorkHourRevision[]>(`/api/work-hours/history?month=${encodeURIComponent(month)}`, {}, token)
export const readWorkHoursSettings = (token: string) => requestJson<WorkHoursManagement>('/api/work-hours/settings', {}, token)
export const saveWorkHoursSettings = (input: SaveWorkHoursGroupSettings, token: string) => requestJson<WorkHoursManagement>('/api/work-hours/settings', { method: 'PUT', body: JSON.stringify(input) }, token)
export const readWorkHoursAdjustments = (username: string, token: string) => requestJson<WorkHoursAdjustmentView>(`/api/work-hours/adjustments?username=${encodeURIComponent(username)}`, {}, token)
export const setWorkHoursException = (input: { username: string; from: string; to: string; kind: string; hours: number | null; reason: string; rowVersion: number }, token: string) => requestJson<WorkHoursAdjustmentView>('/api/work-hours/adjustments', { method: 'POST', body: JSON.stringify(input) }, token)
export const removeWorkHoursException = (input: { id: string; reason: string; rowVersion: number }, token: string) => requestJson<WorkHoursAdjustmentView>('/api/work-hours/adjustments/remove', { method: 'POST', body: JSON.stringify(input) }, token)
export const readWorkHoursCorrection = (username: string, month: string, token: string) => requestJson<{ sheet: WorkHoursSheet; projects: WorkHoursProject[]; canSubmit: boolean; submissionBlockReason?: string | null }>(`/api/work-hours/correction?${new URLSearchParams({ username, month })}`, {}, token)
export const correctWorkHours = (input: { username: string; sheet: SaveWorkHours; reason: string }, token: string) => requestJson<void>('/api/work-hours/correction', { method: 'PUT', body: JSON.stringify(input) }, token)
export const remindWorkHours = (usernames: string[], token: string) => requestJson<{ sent: number; skipped: number; results?: Array<{username: string; displayName: string; sent: boolean; reason: string}> }>('/api/work-hours/remind', { method: 'POST', body: JSON.stringify({ usernames }) }, token)
import type { WorkflowNotificationCatalog, WorkflowNotificationRecipient, WorkflowNoticeRecord } from './workflowNotifications'
export const readWorkflowNotifications = (token: string) => requestJson<WorkflowNotificationCatalog>('/api/workflow-notifications', {}, token)
export const saveWorkflowNotification = (flowCode: string, input: { enabled: boolean; recipients: WorkflowNotificationRecipient[]; expectedRowVersion: number; companyId: string }, token: string) => requestJson<WorkflowNotificationCatalog>(`/api/workflow-notifications/flows/${flowCode}`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const readWorkflowNotificationRecords = (flowCode: string, token: string) => requestJson<WorkflowNoticeRecord[]>(`/api/workflow-notifications/flows/${flowCode}/records`, {}, token)
export const readProductionSuppliers = (token: string) => requestJson<ProductionSupplierCatalog>('/api/production-suppliers', {}, token)
export const readProductionSupplierChoices = (token: string) => requestJson<ProductionSupplierChoices>('/api/production-suppliers/choices', {}, token)
export const saveProductionSupplierCategory = (id: string, input: { name: string; isActive: boolean; expectedRowVersion: number }, token: string) => requestJson<ProductionSupplierCatalog>(`/api/production-suppliers/categories/${id}`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const saveProductionSupplier = (id: string, input: SaveProductionSupplier, token: string) => requestJson<ProductionSupplierCatalog>(`/api/production-suppliers/${id}`, { method: 'PUT', body: JSON.stringify(input) }, token)
import type { ProjectExportMetadata } from './exportFormat'
import type { ReleaseExecutionView } from './releaseDelivery'
import type { ProductionProject, ProductionReleaseRecord, ProductionCapacityView, ProductionScanResult, ProductionScheduleSlot, ProductionMovementKind, ProductionRoute } from './productionTracking'
import { mapReleaseScope } from './releaseScope'
import { productionRequestId } from './productionTracking'
import type { ProductionPackageAction, ProductionPackageControl, ProductionPackagePreview, ProductionTrackingSettings } from './productionTracking'
export const readProductionTrackingSettings = (token: string) =>
  requestJson<ProductionTrackingSettings>('/api/production-tracking/settings', {}, token)
export const saveProductionTrackingSettings = (enabled: boolean, expectedRowVersion: number, token: string) =>
  requestJson<ProductionTrackingSettings>('/api/production-tracking/settings', { method: 'PUT', body: JSON.stringify({ enabled, expectedRowVersion }) }, token)
export const previewProductionPackage = (id: string, action: ProductionPackageAction, token: string, signal?: AbortSignal) =>
  requestJson<ProductionPackagePreview>(`/api/production-tracking/releases/${id}/control-preview`, { method: 'POST', body: JSON.stringify({ action }), signal }, token)
export const controlProductionPackage = (id: string, input: ProductionPackageControl, token: string) =>
  requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/control`, { method: 'POST', body: JSON.stringify(input) }, token)
const productionStatusQuery = (selfOnly: boolean, externalOnly: boolean) => externalOnly ? '?externalOnly=true' : selfOnly ? '?selfOnly=true' : ''
export const listProductionTrackingProjects = (token: string, selfOnly = false, externalOnly = false, executionOnly = false) => requestJson<ProductionProject[]>('/api/production-tracking/projects' + (executionOnly ? '?executionOnly=true' : productionStatusQuery(selfOnly, externalOnly)), {}, token)
export const readProductionStatusRelease = (id: string, token: string, selfOnly = false, externalOnly = false) => requestJson<ProductionReleaseRecord>('/api/production-tracking/status/releases/' + id + productionStatusQuery(selfOnly, externalOnly), {}, token)
export const readProductionStatusSupplierChoices = (id: string, token: string, externalOnly = false) => requestJson<ProductionSupplierChoices>('/api/production-tracking/status/releases/' + id + '/external-suppliers' + productionStatusQuery(false, externalOnly), {}, token)
export const readProductionTrackingRelease = (id: string, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}`, {}, token)
export const readProductionScanSettings = (token: string) => requestJson<import('./productionTracking').ProductionScanCatalog>('/api/production-tracking/scan-settings', {}, token)
export const readProductionScanOptions = (token: string) => requestJson<{ users: Array<{ username: string; displayName: string }>; roles: Array<{ role: string; name: string }> }>('/api/production-tracking/scan-settings/options', {}, token)
export const saveProductionScanSettings = (input: { workstations: import('./productionTracking').ProductionWorkstation[]; bindings: import('./productionTracking').ProductionPostBinding[]; expectedRowVersion: number; flowMode?: string; flowNodes?: import('./productionTracking').ProductionFlowNode[] | null; controlRoleCodes?: string[]; labelWidthMm?: number; labelHeightMm?: number }, token: string) => requestJson<import('./productionTracking').ProductionScanCatalog>('/api/production-tracking/scan-settings', { method: 'PUT', body: JSON.stringify(input) }, token)
export const readProductionActions = (id: string, token: string) => requestJson<import('./productionTracking').ProductionScanContext>(`/api/production-tracking/releases/${id}/actions`, {}, token)
export const readProductionBatchControlActions = (id: string, token: string, signal?: AbortSignal) =>
  requestJson<import('./productionTracking').ProductionScanContext>(`/api/production-tracking/releases/${id}/batch-control-actions`, { signal }, token)
export const receiveProductionTrackingRelease = (id: string, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/receive`, { method: 'POST', body: JSON.stringify({ requestId: productionRequestId() }) }, token)
export const assignProductionLot = (id: string, input: { lineId: string; route: ProductionRoute; quantity: number; supplier?: string; supplierId?: string | null; assignee?: string; promisedOn?: string | null; requestId: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/lots`, { method: 'POST', body: JSON.stringify(input) }, token)
export const updateProductionLotAllocation = (id: string, input: import('./productionTracking').UpdateProductionAllocation, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/lot-allocation`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const batchAllocateProduction = (id: string, input: import('./productionTracking').BatchProductionAllocation, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/lot-allocations`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const updateProductionLineDelivery = (id: string, input: { lineId: string; priority: string; requiredOn: string | null; reason: string; requestId: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/delivery`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const updateProductionLotPromise = (id: string, input: { lotId: string; promisedOn: string; reason: string; requestId: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/lot-promise`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const recordProductionMovement = (id: string, input: { lotId: string; kind: ProductionMovementKind; quantity: number; requestId: string; workstationId?: string; note?: string; recipient?: string; sourceKind?: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/movements`, { method: 'POST', body: JSON.stringify(input) }, token)
export const recordProductionBatchControls = (id: string, input: import('./productionTracking').ProductionBatchControlInput, token: string) =>
  requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/batch-controls`, { method: 'POST', body: JSON.stringify(input) }, token)
export const cancelUnassignedProductionDemand = (id: string, input: { lineId: string; quantity: number; reason: string; requestId: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/cancel-unassigned-demand`, { method: 'POST', body: JSON.stringify(input) }, token)
export const resolveProductionRevision = (id: string, input: { lotId: string; changedReleasePackageId: string; action: 'ContinueOld' | 'CancelRemaining' | 'TransferNew'; reason: string; requestId: string; quantity?: number }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/revision-decisions`, { method: 'POST', body: JSON.stringify(input) }, token)
export const scheduleProductionLot = (id: string, input: { lotId: string; slots: ProductionScheduleSlot[]; promisedOn: string; requestId: string; changeReason?: string }, token: string) => requestJson<ProductionReleaseRecord>(`/api/production-tracking/releases/${id}/schedule`, { method: 'POST', body: JSON.stringify(input) }, token)
export const readProductionCapacity = (token: string) => requestJson<ProductionCapacityView>('/api/production-tracking/capacity', {}, token)
export const saveProductionCapacity = (input: { resourceGroupId: string; date: string; availableHours: number; expectedRowVersion: number }, token: string) => requestJson<ProductionCapacityView['calendar']>('/api/production-tracking/capacity', { method: 'PUT', body: JSON.stringify(input) }, token)
export const resolveProductionScan = (code: string, token: string) => requestJson<ProductionScanResult[]>(`/api/production-tracking/scan?code=${encodeURIComponent(code)}`, {}, token)
export async function readProductionLotQr(releasePackageId: string, lotId: string, token: string): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/production-tracking/releases/${releasePackageId}/lots/${lotId}/card-qr`,
    { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError('批次流转卡二维码读取失败，请刷新批次后重试。', response.status)
  return response.blob()
}
export const readReleaseExecution = (id: string, token: string) => requestJson<ReleaseExecutionView>(`/api/release-packages/${id}/execution`, {}, token)
export const acknowledgeReleaseDepartment = (id: string, receiptId: string, executed: boolean, note: string, token: string) => requestJson(`/api/release-packages/${id}/department-acknowledgements`, { method: 'POST', body: JSON.stringify({ receiptId, executed, note }) }, token)
export const retryReleaseNotification = (id: string, deliveryId: string, confirmUnknownOutcome: boolean, token: string) => requestJson(`/api/release-packages/${id}/notification-retries`, { method: 'POST', body: JSON.stringify({ deliveryId, confirmUnknownOutcome }) }, token)
export function getProjectExportMetadata(projectId: string, token: string, releasePackageId?: string): Promise<ProjectExportMetadata> { return requestJson(`/api/projects/${projectId}/export-metadata${releasePackageId ? `?releasePackageId=${encodeURIComponent(releasePackageId)}` : ''}`, {}, token) }
import type { ProjectBudget, BudgetLine } from './projectBudget'
import { diagnosticRequestId, recordClientDiagnostic } from './clientDiagnostics'

export interface ClientLogRow {
  id: string; deviceId: string; machine: string; username: string; component: string; kind: string
  version: string; uiVersion: string; startedAt: string; endedAt: string; receivedAt: string; entryCount: number; bytes: number
}
export interface ClientLogPage { items: ClientLogRow[]; total: number; pageSize: number; runtimeDays: number; errorDays: number }
export const readClientLogs = (query: URLSearchParams, token: string) => requestJson<ClientLogPage>(`/api/client-logs?${query}`, {}, token)
export async function downloadClientLogs(query: URLSearchParams, token: string) {
  let response: Response
  try { response = await fetch(`${apiBase}/api/client-logs/download?${query}`, { headers: authenticatedHeaders(token), cache: 'no-store' }) }
  catch { throw new Error('无法连接日志服务器，请检查网络后重试。') }
  if (!response.ok) {
    if (response.status === 403) throw new Error('当前账号无权下载客户端日志，请联系管理员核对客户端诊断日志查看权限。')
    if (response.status === 401) throw new Error('登录已过期，请重新登录。')
    if (response.status === 404) throw new Error('没有符合条件的日志，请调整筛选条件。')
    if (response.status === 400) throw new Error('日志包过大或筛选条件无效，请选择一台计算机并缩小时间范围。')
    throw new Error('日志下载失败，请稍后重试或联系管理员检查日志存储。')
  }
  try { await saveDownload(await response.blob(), `UPLM-客户端诊断-${new Date().toISOString().slice(0, 10)}.zip`, null) }
  catch { throw new Error('诊断包保存失败，请检查浏览器下载设置后重试。') }
}
import type { OplInput, OplIssue, OplView } from './projectOpl'
import type { DingTalkSettings, DingTalkBinding } from './dingtalk'

export const readDingTalkSettings = (token: string) => requestJson<DingTalkSettings>('/api/settings/dingtalk', {}, token)
export const saveDingTalkSettings = (input: { robotCode?: string; notificationTemplate?: string; enabled: boolean; corpId: string; appKey: string; appSecret: string; publicUrl: string; expectedRowVersion: number }, token: string) => requestJson<DingTalkSettings>('/api/settings/dingtalk', { method: 'PUT', body: JSON.stringify(input) }, token)
export const readDingTalkBinding = (id: string, token: string) => requestJson<DingTalkBinding>(`/api/projects/${id}/dingtalk`, {}, token)
export const saveDingTalkBinding = (id: string, input: { groupId: string | null; expectedRowVersion: number }, token: string) => requestJson<DingTalkBinding>(`/api/projects/${id}/dingtalk`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const publishDingTalkEntry = (id: string, token: string) => requestJson<{ sent: boolean; message: string }>(`/api/projects/${id}/dingtalk/entry`, { method: 'POST' }, token)

export function previewProjectOplImport(projectId: string, file: File, token: string, signal?: AbortSignal) {
  const form = new FormData()
  form.append('file', file)
  return requestJson<import('./projectOpl').OplImportPreview>(`/api/projects/${projectId}/opl/import/preview`,
    { method: 'POST', body: form, signal }, token, 60_000, '导入预览超时，请重新上传。')
}

export function commitProjectOplImport(projectId: string, previewId: string, token: string) {
  return requestJson<import('./projectOpl').OplImportResult>(`/api/projects/${projectId}/opl/import/${previewId}/commit`,
    { method: 'POST' }, token, 60_000, '导入结果暂未返回，请使用当前预览重试。')
}

export function readProjectOpl(projectId: string, token: string, includePeople = true) {
  return requestJson<OplView>(`/api/projects/${projectId}/opl${includePeople ? '' : '?includePeople=false'}`, {}, token)
}
export function readProjectOplAssignees(projectId: string, token: string, signal: AbortSignal) {
  return requestJson<OplView['people']>(`/api/projects/${projectId}/opl/assignees`, { signal }, token)
}
export function markProjectOplViewed(projectId: string, id: string, token: string) {
  return requestJson<void>(`/api/projects/${projectId}/opl/${id}/view`, { method: 'POST' }, token)
}
export function completeProjectOpl(projectId: string, id: string, expectedRowVersion: number, token: string, notifyGroup = false) {
  return requestJson<OplIssue>(`/api/projects/${projectId}/opl/${id}/complete`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, notifyGroup }) }, token)
}
export function saveProjectOpl(projectId: string, id: string | null, input: OplInput, files: File[], token: string) {
  const body = new FormData()
  body.append('data', JSON.stringify(input))
  files.forEach(file => body.append('files', file))
  return requestJson<OplIssue>(`/api/projects/${projectId}/opl${id ? `/${id}` : ''}`, { method: id ? 'PUT' : 'POST', body }, token)
}
export async function transcribeProjectOpl(projectId: string, id: string | null, relatedProjectId: string | null, wave: Blob, token: string, signal: AbortSignal) {
  const scope = relatedProjectId ? `?relatedProjectId=${encodeURIComponent(relatedProjectId)}` : ''
  const result = await requestJson<{ text: string }>(`/api/projects/${projectId}/opl${id ? `/${id}` : ''}/speech/transcribe${scope}`, {
    method: 'POST', body: wave, headers: { 'Content-Type': 'audio/wav' }, signal,
  }, token, 110000, '录音识别等待超时，录音已保留，可重试。')
  return result.text
}
export async function readOplAttachment(projectId: string, issueId: string, attachmentId: string, token: string, preview = false) {
  let response: Response
  try { response = await fetch(`${apiBase}/api/projects/${projectId}/opl/${issueId}/attachments/${attachmentId}${preview ? '?preview=true' : ''}`, { headers: authenticatedHeaders(token) }) }
  catch { throw new Error('无法读取附件，请检查网络后重试。') }
  if (!response.ok) throw new Error(response.status === 401 ? '登录已过期，请重新登录后查看附件。' : '附件读取失败，请刷新清单或联系管理员检查文件。')
  return response.blob()
}
import type { OutsidePurchaseInput, AddDrawingReviewMarkupInput, ApprovalStep, ApprovalU9AutomationResult, AuditEntry, BatchUpdateBomItemsInput, BomClassification, BomEmptyDeclaration, BomGenerationResult, BomHeaderKind, BomItem, BomKind, BomValidationRules, BomVersion, BomVersionState, CreateProjectInput, CreateReleasePackageInput, CreateRoleInput, CreateSubprojectInput, CrmConnectionTestResult, CrmCustomerSyncResult, CrmIntegrationSettings, DocumentKind, DocumentModelDrawingRelation, DocumentNode, DocumentVersionComparison, DocumentVersionSummary, DocumentWhereUsed, DrawingReviewCandidate, DrawingReviewDecision, DrawingReviewPackage, DrawingReviewTarget, EditLockSummary, EngineeringKit, EngineeringKitExpansion, EquipmentTypeDefinition, FolderPermissionRule, MainProjectStaffingUpdate, ManagedDocument, ManufacturingBomBaseline, MaterialApprovalRule, MaterialAttachment, MaterialAttachmentKind, MaterialCategory, MaterialCodeApplication, MaterialCodeApplicationStatus, MaterialCodeDecisionResult, MaterialCodeResolution, MaterialDuplicateRule, MaterialImportPreview, MaterialImportResult, MaterialNumberingSettings, MaterialPage, MaterialRemovalReadiness, MaterialRemovalResult, MaterialSyncExecutionResult, MaterialSyncTask, MyApprovalTask, OrganizationDirectory, OrganizationUnit, PasswordResetTask, PdmCustomer, PdmMaterial, PdmSystemSettings, PdmUser, PdmUserProfile, ProgramTemplate, ProgramTemplateApprovalDecision, ProgramTemplateAttachmentKind, ProgramTemplateDraftInput, ProgramTemplateRevision, ProgramTemplateTask, ProgramTemplateVersionBump, ProjectBomHeader, ProjectBomU9SyncExecution, ProjectBomU9SyncPreview, ProjectFile, ProjectFileVersion, ProjectFolder, ProjectFolderTemplateNode, ProjectNumberingOptions, ProjectOrganization, ProjectProcurementTrackingResult, ProjectSummary, ReferenceStatus, ReleaseItemComment, ReleasePackageSummary, RolePermissionDirectory, SaveMaterialInput, SaveOrganizationUnitInput, SavePdmUserInput, SaveProjectOrganizationInput, StandardLibraryCategory, StandardLibraryMaterialPage, U9BomQueryExecution, U9BomQueryInput, U9BomWriteExecution, U9BomWriteInput, U9BomWritePreview, U9ConnectionTestResult, U9InventoryFilters, U9InventoryPage, U9InventorySyncSettings, U9InventorySyncStatusResponse, U9ItemQueryResult, U9MaterialFullSyncStatusResponse, U9MaterialIntegrationSettings, U9MaterialSampleImportResult, U9MaterialSamplePreview, U9ProcurementSyncSettings, U9ProcurementSyncStatusResponse, UpdateCrmIntegrationInput, UpdateProjectInput, UpdateReleasePackageDraftInput, UpdateU9MaterialIntegrationInput } from './types'
import type { CadPropertyWritebackVersion } from './types'
import type { DrawingDeliveryOverride, ProductionDrawingItem } from './types'
import type { MaterialSyncBatch } from './types'
import type { ProgramTemplateOptionCatalog } from './types'
import type { ReleasePreviewItemResult } from './types'
import type { ControlledDocumentRecycleReadiness } from './types'
import type { ApprovalTransferCandidate, UserNotification } from './types'
import type { ProjectCopyOptionsInput, ProjectCopyPreview, ProjectCopyResult } from './types'

import type { BomSourceReclassificationPreview } from './types'
import type { MaterialRelationCompleteness, MaterialRelationTemplate, SaveMaterialRelationTemplateInput } from './types'
import type { PreviewAgentProbeResult, PreviewServer, PreviewServerInput, PreviewServerStatus } from './types'
import type { AppendProjectValidationPlanItemsInput, ConfirmValidationPlanExecutionInput, ProjectValidationPlan, SaveProjectValidationPlanInput, SaveValidationCheckCategoryInput, SaveValidationCheckItemInput, UpdateProjectValidationPlanStandardsInput, ValidationCheckCatalog, ValidationCheckCategory, ValidationCheckItem, ValidationPlanAttachment, ValidationPlanApprovalTaskSummary, ValidationPlanExecutionRecord, ValidationPlanRecognitionDraft } from './types'
import { sha256Hex } from './fileHash'
import type { ProjectNameplate, ProjectNameplateView } from './projectNameplate'
import type { ProjectContactInformation, ProjectContactInformationView } from './projectContactInformation'
import type { ProjectApplication, ProjectApplicationInput, ProjectApplicationDetail, ProjectApplicationView, ProjectApplicationApprovalInput, ProjectApplicationContract, ProjectApplicationPresalesFile, ProjectApplicationPresalesItem } from './projectApplications'

import type { ProductCatalog } from './projectProducts'
export const saveProductCategories = (input: Pick<ProductCatalog, 'categories' | 'revision'>, token: string) =>
  requestJson<ProductCatalog>('/api/project-applications/product-categories', { method: 'PUT', body: JSON.stringify(input) }, token)
export const readProjectApplications = (token: string) => requestJson<ProjectApplicationView>('/api/project-applications', {}, token)
export const saveApplicationProjectOrderDate = (id: string, input: { orderDate: string | null; expectedOrderDate: string | null }, token: string) => requestJson<{ id: string; signedDate: string | null }>(`/api/project-applications/projects/${id}/order-date`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const readProjectApplication = (id: string, token: string) => requestJson<ProjectApplicationDetail>(`/api/project-applications/${id}`, {}, token)
export const saveProjectApplication = (id: string | undefined, input: { data: ProjectApplicationInput; expectedRowVersion: number; submit: boolean; presalesFileIds?: string[]; presalesItems?: ProjectApplicationPresalesItem[]; presalesReviewed?: boolean }, token: string) => requestJson<ProjectApplication>(`/api/project-applications${id ? `/${id}` : ''}`, { method: id ? 'PUT' : 'POST', body: JSON.stringify(input) }, token)
export const saveProjectApplicationPresales = (id: string, input: { expectedRowVersion: number; items: ProjectApplicationPresalesItem[]; addedFileIds: string[] }, token: string) =>
  requestJson<ProjectApplicationDetail>(`/api/project-applications/${id}/presales`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const supplementProjectApplicationPresales = (id: string, key: string, input: { expectedRowVersion: number; fileIds: string[]; newItemName?: string }, token: string) =>
  requestJson<ProjectApplicationDetail>(`/api/project-applications/${id}/presales/${encodeURIComponent(key)}/supplement`, { method: 'POST', body: JSON.stringify(input) }, token)
export const supplementProjectApplicationContract = (id: string, input: { expectedRowVersion: number; contract: ProjectApplicationContract }, token: string) => requestJson<ProjectApplication>(`/api/project-applications/${id}/contract`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const actProjectApplication = (id: string, action: 'withdraw' | 'return', input: { expectedRowVersion: number; comment?: string }, token: string) => requestJson<ProjectApplication>(`/api/project-applications/${id}/${action}`, { method: 'POST', body: JSON.stringify(input) }, token)
export const approveProjectApplication = (id: string, input: ProjectApplicationApprovalInput, token: string) => requestJson<ProjectApplication>(`/api/project-applications/${id}/approve`, { method: 'POST', body: JSON.stringify(input) }, token)

export function readProjectContactInformation(projectId: string, token: string) {
  return requestJson<ProjectContactInformationView>(`/api/projects/${projectId}/contact-information`, {}, token)
}
export function saveProjectContactInformation(value: ProjectContactInformation, token: string) {
  return requestJson<ProjectContactInformationView>(`/api/projects/${value.projectId}/contact-information`, { method: 'PUT', body: JSON.stringify({ ...value, expectedRowVersion: value.rowVersion }) }, token)
}

export type ProjectNameplateAccessSummary = Pick<ProjectNameplateView, 'nameplate' | 'canEdit'> & { projectId: string }
export function readProjectNameplate(projectId: string, token: string): Promise<ProjectNameplateView>
export function readProjectNameplate(projectId: string, token: string, familyAccess: true): Promise<ProjectNameplateView | ProjectNameplateAccessSummary[]>
export function readProjectNameplate(projectId: string, token: string, familyAccess = false) {
  return requestJson<ProjectNameplateView | ProjectNameplateAccessSummary[]>(`/api/projects/${projectId}/nameplate`, familyAccess ? { headers: plmHeader(nameplateViewHeader, 'family-access') } : {}, token)
}
export const readMaterialNotificationPermission = (token: string) => requestJson<{ enabled: boolean }>('/api/materials/notification-permission', {}, token)
export function saveProjectNameplate(value: ProjectNameplate, token: string) {
  return requestJson<ProjectNameplateView>(`/api/projects/${value.projectId}/nameplate`, { method: 'PUT', body: JSON.stringify({ ...value, expectedRowVersion: value.rowVersion }) }, token)
}
export function confirmProjectNameplate(value: ProjectNameplate, token: string) {
  return requestJson<ProjectNameplateView>(`/api/projects/${value.projectId}/nameplate/confirm`, { method: 'POST', body: JSON.stringify({ expectedRowVersion: value.rowVersion }) }, token)
}
export const apiBase = (import.meta.env.VITE_PLM_API_BASE ?? import.meta.env.VITE_PDM_API_BASE ?? (import.meta.env.MODE === 'test' ? 'http://127.0.0.1:5080' : '')).replace(/\/$/, '')

export function startPurchaseCollection(token: string, signal?: AbortSignal) {
  return requestJson<{ started: boolean }>('/api/purchase-analysis/synchronize', { method: 'POST', signal }, token)
}

export async function exportPurchaseAnalysis(filter: import('./purchaseAnalysis').PurchaseFilter, token: string): Promise<void> {
  const headers = authenticatedHeaders(token)
  headers.set('Content-Type', 'application/json')
  const response = await fetch(`${apiBase}/api/purchase-analysis/export`, { method: 'POST', headers, body: JSON.stringify(filter) })
  if (!response.ok) throw new PdmApiError('采购分析导出失败，请核对权限和筛选范围。', response.status)
  const url = URL.createObjectURL(await response.blob())
  const link = document.createElement('a'); link.href = url; link.download = '采购分析.xlsx'; link.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
}

export const readStandardStructures = (token: string) => requestJson<import('./standardStructure').StructureView>('/api/standard-structures', {}, token)
export const changeStandardStructureState = (id: string, action: 'Disable' | 'Enable' | 'Delete' | 'Restore', expectedRowVersion: number, token: string) => requestJson<import('./standardStructure').StructureCatalog>(`/api/standard-structures/${id}/state`, { method: 'POST', body: JSON.stringify({ action, expectedRowVersion }) }, token)
export const listStandardStructureReferences = (id: string, token: string) => requestJson<import('./standardStructure').StructureReference[]>(`/api/standard-structures/${id}/references`, {}, token)
export const saveStructureCategory = (id: string, input: Omit<import('./standardStructure').StructureCategory, 'id'> & { expectedRowVersion: number }, token: string) => requestJson<import('./standardStructure').StructureCatalog>(`/api/standard-structures/categories/${id}`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const deleteStructureCategory = (id: string, expectedRowVersion: number, token: string) => requestJson<import('./standardStructure').StructureCatalog>(`/api/standard-structures/categories/${id}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
export const moveStructureCategory = (id: string, direction: number, expectedRowVersion: number, token: string) => requestJson<import('./standardStructure').StructureCatalog>(`/api/standard-structures/categories/${id}/move`, { method: 'POST', body: JSON.stringify({ direction, expectedRowVersion }) }, token)
export const classifyStandardStructures = (structureIds: string[], categoryId: string, expectedRowVersion: number, token: string) => requestJson<import('./standardStructure').StructureCatalog>('/api/standard-structures/classifications', { method: 'POST', body: JSON.stringify({ structureIds, categoryId, expectedRowVersion }) }, token)
export const readStructureStorage = (token: string) => requestJson<{ storageRoot: string; rowVersion: number }>('/api/standard-structures/storage', {}, token)
export const saveStructureStorage = (storageRoot: string, expectedRowVersion: number, token: string) => requestJson<{ storageRoot: string; rowVersion: number }>('/api/standard-structures/storage', { method: 'PUT', body: JSON.stringify({ storageRoot, expectedRowVersion }) }, token)
export const referenceStandardStructure = (input: { revisionId: string; projectId: string; kind: 'Standard' | 'NonStandard'; quantity: number; requestId: string }, token: string) => requestJson<{ addedCount: number; revisionId: string; version: number }>('/api/standard-structures/references', { method: 'POST', body: JSON.stringify(input) }, token)
export async function readStructurePreview(revisionId: string, fileKey: string, token: string): Promise<Blob> {
  let response: Response
  try { response = await fetch(`${apiBase}/api/standard-structures/revisions/${revisionId}/preview/${encodeURIComponent(fileKey)}`, { headers: authenticatedHeaders(token), cache: 'no-store' }) }
  catch { throw new Error('无法连接预览服务器，请检查网络后重试。') }
  if (!response.ok) throw new PdmApiError(response.status === 401 ? '登录已过期，请重新登录后查看预览。' : response.status === 404 ? '预览文件缺失，请由标准化人员重新存档补全。' : '预览读取失败，请刷新分类后重试。', response.status)
  return response.blob()
}

export class PdmApiError extends Error {
  constructor(message: string, public readonly status: number, public readonly code?: string) {
    super(message)
  }
}

function withApiContext<T>(label: string, request: Promise<T>): Promise<T> {
  return request.catch(error => {
    if (error instanceof PdmApiError) throw new PdmApiError(`${label}：${error.message}`, error.status)
    throw error
  })
}

export interface AuthSession {
  desktopHandoff?: boolean
  accessToken: string
  expiresAt: string
  resumeToken: string
  username: string
  displayName: string
  role: string
  roles?: string[]
  permissions: string[]
  primaryCompanyId: string
  activeCompanyId: string
  activeCompanyName: string
  crossCompanyView: boolean
  accessibleCompanies: Array<{ id: string; name: string; code: string }>
}

export function listProgramTemplates(token: string, mine = false): Promise<ProgramTemplate[]> {
  return requestJson<ProgramTemplate[]>(`/api/program-templates${mine ? '?mine=true' : ''}`, {}, token)
}

export function getProgramTemplate(templateId: string, token: string): Promise<ProgramTemplate> {
  return requestJson<ProgramTemplate>(`/api/program-templates/${templateId}`, {}, token)
}

export function getProgramTemplateOptions(token: string): Promise<ProgramTemplateOptionCatalog> {
  return requestJson<ProgramTemplateOptionCatalog>('/api/program-templates/options', {}, token)
}

export function saveProgramTemplateOptions(catalog: ProgramTemplateOptionCatalog, token: string): Promise<ProgramTemplateOptionCatalog> {
  return requestJson<ProgramTemplateOptionCatalog>('/api/program-templates/options', { method: 'PUT', body: JSON.stringify(catalog) }, token)
}

export function createProgramTemplate(input: ProgramTemplateDraftInput, token: string): Promise<ProgramTemplate> {
  return requestJson<ProgramTemplate>('/api/program-templates', { method: 'POST', body: JSON.stringify(input) }, token)
}

export function updateProgramTemplateDraft(revisionId: string, input: ProgramTemplateDraftInput, expectedRowVersion: number, token: string): Promise<ProgramTemplateRevision> {
  const { assetType: _, ...draft } = input
  return requestJson<ProgramTemplateRevision>(`/api/program-templates/revisions/${revisionId}`, {
    method: 'PUT', body: JSON.stringify({ ...draft, expectedRowVersion }),
  }, token)
}

export function deleteProgramTemplateDraft(revisionId: string, expectedRowVersion: number, token: string): Promise<void> {
  return requestJson<void>(`/api/program-templates/revisions/${revisionId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function createProgramTemplateRevision(templateId: string, bump: ProgramTemplateVersionBump, token: string): Promise<ProgramTemplateRevision> {
  return requestJson<ProgramTemplateRevision>(`/api/program-templates/${templateId}/revisions`, {
    method: 'POST', body: JSON.stringify({ bump }),
  }, token)
}

export async function uploadProgramTemplateFile(
  revisionId: string,
  kind: ProgramTemplateAttachmentKind,
  file: File,
  expectedRowVersion: number,
  token: string,
  onProgress?: (percent: number) => void,
): Promise<ProgramTemplateRevision> {
  onProgress?.(0)
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(`/api/program-templates/revisions/${revisionId}/uploads`, {
    method: 'POST', body: JSON.stringify({ kind, fileName: file.name, totalLength: file.size, sha256 }),
  }, token)
  const chunks = Math.ceil(file.size / session.chunkSize)
  for (let index = 0; index < chunks; index++) {
    const body = file.slice(index * session.chunkSize, Math.min(file.size, (index + 1) * session.chunkSize))
    const response = await fetch(`${apiBase}/api/program-templates/uploads/${session.id}/chunks/${index}`, {
      method: 'PUT', headers: authenticatedHeaders(token), body,
    })
    if (!response.ok) throw new PdmApiError(`程序模板分块${index + 1}上传失败（${response.status}）`, response.status)
    onProgress?.(Math.round(((index + 1) / chunks) * 100))
  }
  return requestJson<ProgramTemplateRevision>(`/api/program-templates/uploads/${session.id}/complete`, {
    method: 'POST', body: JSON.stringify({ expectedRowVersion }),
  }, token)
}

export function submitProgramTemplateRevision(revisionId: string, expectedRowVersion: number, token: string): Promise<ProgramTemplateRevision> {
  return requestJson<ProgramTemplateRevision>(`/api/program-templates/revisions/${revisionId}/submit`, {
    method: 'POST', body: JSON.stringify({ expectedRowVersion }),
  }, token)
}

export function withdrawProgramTemplateRevision(revisionId: string, expectedRowVersion: number, token: string): Promise<ProgramTemplateRevision> {
  return requestJson<ProgramTemplateRevision>(`/api/program-templates/revisions/${revisionId}/withdraw`, {
    method: 'POST', body: JSON.stringify({ expectedRowVersion }),
  }, token)
}

export function transferProgramTemplateTask(taskId: string, newAssignee: string, expectedRowVersion: number, token: string): Promise<unknown> {
  return requestJson(`/api/program-templates/tasks/${taskId}/transfer`, {
    method: 'POST', body: JSON.stringify({ newAssignee, expectedRowVersion }),
  }, token)
}

export function listProgramTemplateTasks(token: string): Promise<ProgramTemplateTask[]> {
  return requestJson<ProgramTemplateTask[]>('/api/program-templates/tasks/mine', {}, token)
}

export function decideProgramTemplateTask(
  taskId: string,
  decision: ProgramTemplateApprovalDecision,
  comment: string,
  checklistItems: string[],
  expectedRowVersion: number,
  token: string,
): Promise<{ revision: ProgramTemplateRevision }> {
  return requestJson(`/api/program-templates/tasks/${taskId}/decision`, {
    method: 'POST', body: JSON.stringify({ decision, comment, checklistItems, expectedRowVersion }),
  }, token)
}

export async function downloadProgramTemplate(templateId: string, fileName: string, token: string): Promise<void> {
  const response = await fetch(`${apiBase}/api/program-templates/${templateId}/download`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError(`程序模板下载失败（${response.status}）`, response.status)
  const url = URL.createObjectURL(await response.blob())
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = fileName
  anchor.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
}

export interface ProjectWorkspaceData {
  project: ProjectSummary
  moduleErrors: Array<{ module: string; tab: 'documents' | 'files' | 'bom' | 'release'; message: string; status?: number }>
  root: DocumentNode
  hasDocuments: boolean
  documents: ManagedDocument[]
  documentRelations: DocumentModelDrawingRelation[]
  folders: ProjectFolder[]
  standardBom: BomItem[]
  nonStandardBom: BomItem[]
  unclassifiedBom: BomItem[]
  electricalBom: BomItem[]
  bomSourceData: BomItem[]
  bomEmptyDeclarations: BomEmptyDeclaration[]
  bomVersions: BomVersion[]
  bomBaselines: ManufacturingBomBaseline[]
  drawingReviews: DrawingReviewPackage[]
  materialCodeApplications: MaterialCodeApplication[]
  releasePackages: ReleasePackageSummary[]
  releasePackage: ReleasePackageSummary | null
}

export interface ProjectDocumentWorkspaceData {
  root: DocumentNode
  hasDocuments: boolean
  documents: ManagedDocument[]
  documentRelations: DocumentModelDrawingRelation[]
}

interface ApiProject {
  productFilters?: ProjectSummary['productFilters']
  permissionSchemaVersion?: number
  id: string
  code: string
  name: string
  owner: string
  vaultLocation: string
  releaseLocation: string
  isActive: boolean
  projectAlias?: string | null
  organizationId?: string | null
  organizationName?: string | null
  projectTypeCode?: string | null
  equipmentTypeCode?: number | null
  customerCode?: string | null
  customerName?: string | null
  customerProjectSequence?: number | null
  deviceModel?: string | null
  createdAt?: string | null
  signedDate?: string | null
  isSpecialInitiation?: boolean
  sourceApplicationId?: string | null
  sourceApplicationNumber?: string | null
  deliveryDate?: string | null
  historicalUpdatedDate?: string | null
  historicalRemarks?: string | null
  quantity?: number
  parentProjectId?: string | null
  rootProjectId?: string | null
  childSequence?: number | null
  bomItemCategoryCode?: '0301' | '0302' | null
  serialNumbers?: string[]
  responsibleUsers?: string[]
  executionUnitId?: string | null
  executionUnitName?: string | null
  primaryProjectManager?: string | null
  collaborativeProjectManagers?: string[]
  designLead?: string | null
  designLeads?: string[]
  designers?: string[]
  phaseOwners?: import('./types').ProjectPhaseOwners
  documentCount?: number | null
  modelDocumentCount?: number | null
  drawingDocumentCount?: number | null
  hasUnreceivedNonStandardRelease?: boolean
  latestPurchasedBomPublishedAt?: string | null
  hasReleaseAttention?: boolean
  latestPublishedAt?: string | null
  businessStatus?: string | null
  rootDocumentCheckedOutBy?: string | null
  canAssignExecutionUnit?: boolean
  canManageMainStaffing?: boolean
  canReassignPrimaryManager?: boolean
  canAssignDesigners?: boolean
  canManagePhaseOwners?: boolean
  canAssignChildProjectManager?: boolean
  canAssignCustomProjectPositions?: boolean
  canReadContent?: boolean
  effectiveProjectPermissions?: string[]
}

interface ApiRevision {
  baseRevision?: string | null
  workIteration?: number
  isReleased?: boolean
  display?: string
}

interface ApiDocument {
  drawingVersion?: string
  drawingVersionNumber?: number | null
  publishedVersion?: string
  id: string
  projectId: string
  folderId?: string | null
  drawingNumber: string
  name: string
  fileName: string
  kind: number | string
  revision?: ApiRevision | null
  rowVersion?: number
  checkedOutBy?: string | null
  checkedOutAt?: string | null
  checkoutSessionId?: string | null
  checkoutMachine?: string | null
  checkoutLastHeartbeatAt?: string | null
  checkoutLeaseExpiresAt?: string | null
  checkoutReleaseRequestedBy?: string | null
  checkoutReleaseRequestedAt?: string | null
  lifecycleState?: number | string
  state?: number | string
  storedVersionCount?: number | null
  updatedAt?: string
  deletedAt?: string | null
  deletedBy?: string | null
  deleteReason?: string | null
  purgedAt?: string | null
}

interface ApiReferenceNode {
  role?: number | string
  structureIndexPending?: boolean
  nodeId: string
  documentId?: string | null
  instancePath: string
  fileName: string
  displayName: string
  kind: number | string
  configuration: string
  quantity: number
  status: number | string
  revision?: ApiRevision | null
  checkedOutBy?: string | null
  children?: ApiReferenceNode[]
}

interface ApiBomItem {
  copiedFromBomItemId?: string | null
  copiedFromReleasePackageId?: string | null
  isSummaryQuantity?: boolean
  isPublishedInBom?: boolean | null
  historicalBaselineUnchanged?: boolean | null
  bomPublishedVersion?: string | null
  relationOptionId?: string | null
  files?: import('./bomFiles').BomFileReference[] | null
  nameplateContent?: import('./projectNameplate').NameplateContent | null
  displayRevision?: string | null
  maintainedItem?: ApiBomItem | null
  summaryItemIds?: string[] | null
  masterFilledFields?: number
  summaryFingerprint?: string | null
  releaseTrackingId?: string | null
  id?: string
  kind?: string | number
  sequence: number
  drawingNumber: string
  name: string
  quantity: number
  unit: string
  material?: string | null
  specification?: string | null
  remark?: string | null
  brand?: string | null
  surfaceTreatment?: string | null
  heatTreatment?: string | null
  weight?: string | null
  inventoryReplacementMaterialCode?: string | null
  inventoryReplacementOriginalMaterialCode?: string | null
  inventoryReplacementOriginalMaterialCodes?: string[] | null
  isWearPart?: boolean
  impactStage?: string | null
  revision: string
  isComplete: boolean
  sourceDocumentId?: string | null
  sourceConfiguration?: string | null
  sourceInstancePath?: string | null
  isHistoricalRestricted?: boolean
  historicalRestrictionLabel?: string | null
  sourceQuantityState?: BomItem['sourceQuantityState']
  source?: string | null
  isManuallyOverridden?: boolean
  isPendingRemoval?: boolean
  isPendingClassification?: boolean
  isManualUnmatched?: boolean
  isManuallyRetained?: boolean
  isManuallyExcluded?: boolean
  isReleaseExcluded?: boolean
  releaseReviewTokens?: Record<string, string>
  releaseConfirmation?: BomItem['releaseConfirmation']
  releaseExclusionReason?: string | null
  reconciliationStatus?: string | null
  reconciliationNote?: string | null
  reconciliationUpdatedBy?: string | null
  reconciliationUpdatedAt?: string | null
  deletedAt?: string | null
  deletedBy?: string | null
  deleteReason?: string | null
  propertyWritebackStatus?: string | number | null
  relationMainBomItemId?: string | null
  relationAllocations?: BomItem['relationAllocations']
  engineeringKitRelationAllocations?: BomItem['engineeringKitRelationAllocations']
  engineeringKitReferenceId?: string | null
  engineeringKitId?: string | null
  engineeringKitRevisionId?: string | null
  engineeringKitCode?: string | null
  engineeringKitVersionNumber?: number | null
  engineeringKitComponentId?: string | null
  engineeringKitComponentOptional?: boolean
}

interface ApiApprovalTask {
  participants?: ApprovalStep['participants']
  isSubmitterSkipped?: boolean
  id: string
  stage: number | string
  assignee: string
  decisionBy?: string | null
  decision?: number | string | null
  decidedAt?: string | null
  comment?: string | null
  stepOrder?: number
  stepName?: string | null
  isEmergencySubstitute?: boolean
  emergencyReason?: string | null
}

interface ApiReleasePackage {
  electricalDraftEditBase?: string | null
  setSelection?: ReleasePackageSummary['setSelection']
  mechanicalBomSnapshot?: ApiBomItem[]
  plannedOutsidePurchase?: ReleasePackageSummary['plannedOutsidePurchase']
  drawingReview?: ReleasePackageSummary['drawingReview']
  versionBindings?: ReleasePackageSummary['versionBindings']
  includedInAssessment?: boolean
  drawingDocumentCount?: number
  relatedOplIssueIds?: string[]
  rootDocumentId?: string | null
  id: string
  number: string
  state: number | string
  approvalTasks?: ApiApprovalTask[]
  publishedAt?: string | null
  publishedPath?: string | null
  publishError?: string | null
  executionPhase?: string | null
  previewState?: string | null
  previewError?: string | null
  previewAttempts?: number
  canResumePreviewRetry?: boolean
  previewUpdatedAt?: string | null
  changeNumber?: string | null
  changeReason?: string | null
  effectiveSerialFrom?: string | null
  effectiveSerialTo?: string | null
  standardBomRevision?: string | null
  nonStandardBomRevision?: string | null
  electricalBomRevision?: string | null
  scope?: string | number
  workflowCode?: string | null
  workflowVersion?: number
  selectedBomItemIds?: string[]
  confirmedRemovedBomItemIds?: string[]
  createsManufacturingBaseline?: boolean
  locksDocuments?: boolean
  wholeSetMultiplier?: number
  drawingPriority?: ReleasePackageSummary['drawingPriority']
  drawingRequiredOn?: string | null
  drawingDeliveryOverrides?: ReleasePackageSummary['drawingDeliveryOverrides']
  bomItemDeliveryOverrides?: ReleasePackageSummary['bomItemDeliveryOverrides']
  changeReasonSelections?: ReleasePackageSummary['changeReasonSelections']
  formalSupplementPolicySnapshotted?: boolean
  formalSupplementMaximumCount?: number | null
  formalSupplementValidDays?: number | null
  standardBomVersionId?: string | null
  nonStandardBomVersionId?: string | null
  electricalBomVersionId?: string | null
  standardBomSnapshot?: ApiBomItem[]
  nonStandardBomSnapshot?: ApiBomItem[]
  electricalBomSnapshot?: ApiBomItem[]
  createdAt?: string | null
}

interface ApiBomVersion extends Omit<BomVersion, 'kind' | 'state' | 'items'> {
  kind: string | number
  state: string | number
  items: ApiBomItem[]
}

interface ApiDrawingReviewPackage extends Omit<DrawingReviewPackage, 'state' | 'items' | 'markups'> {
  state: string | number
  items: Array<Omit<DrawingReviewPackage['items'][number], 'modelState' | 'drawingState'> & { modelState: string | number; drawingState: string | number }>
  markups: Array<Omit<DrawingReviewPackage['markups'][number], 'target' | 'severity' | 'state'> & { target: string | number; severity: string | number; state: string | number }>
}

interface ApiDrawingReviewCandidate extends Omit<DrawingReviewCandidate, 'state' | 'bomKinds'> {
  state: string | number
  bomKinds: Array<string | number>
}

const pendingJsonReads = new Map<string, Promise<unknown>>()

export function readUserTablePreferences(token: string, company: string): Promise<{ preferences: Record<string, string> }> {
  return requestJson('/api/me/table-preferences?keyFormat=plm', { headers: company ? { 'X-Company-Id': company } : {} }, token, 10000, '个人列设置读取超时，暂时使用本机缓存。')
}

export function saveUserTablePreference(key: string, value: string, token: string, company: string): Promise<void> {
  return requestJson('/api/me/table-preferences', { method: 'PUT', headers: company ? { 'X-Company-Id': company } : {}, body: JSON.stringify({ key: legacyPlmKey(key), plmKey: key, value }) }, token, 10000, '列设置同步超时，请保留当前选择并重试。')
}

export const listMaterialStockPlans = (token: string) => requestJson<import('./materialStockPlans').MaterialStockPlanSnapshot>('/api/material-stock-plans', {}, token)

export async function requestJson<T>(path: string, init: RequestInit = {}, token?: string, timeoutMs = 0, timeoutMessage = 'BOM保存等待超时，服务端保存结果尚未确认。当前修改已保留在页面中，请勿刷新或关闭页面，请核对保存结果后再操作。'): Promise<T> {
  if (timeoutMs > 0) {
    const controller = new AbortController()
    const releaseAbortListener = forwardAbortSignal(init.signal, controller)
    let timer: ReturnType<typeof setTimeout> | undefined
    const timeout = new Promise<never>((_, reject) => {
      timer = setTimeout(() => {
        reject(new PdmApiError(timeoutMessage, 0))
        controller.abort()
      }, timeoutMs)
    })
    try {
      // Bound the complete response, including a stalled response body, not only headers.
      return await Promise.race([requestJson<T>(path, { ...init, signal: controller.signal }, token), timeout])
    } finally {
      clearTimeout(timer)
      releaseAbortListener?.()
    }
  }
  if (init.method && init.method.toUpperCase() !== 'GET') pendingJsonReads.clear()
  if ((!init.method || init.method.toUpperCase() === 'GET') && Object.keys(init).every(key => key === 'headers' || key === 'method')) {
    const key = JSON.stringify([path, token, readPlmStorage(window.localStorage, activeCompanyKey), [...new Headers(init.headers)].sort(([left], [right]) => left.localeCompare(right))])
    const pending = pendingJsonReads.get(key) ?? performJsonRequest<T>(path, init, token)
    pendingJsonReads.set(key, pending)
    try { return structuredClone(await pending) as T }
    finally { if (pendingJsonReads.get(key) === pending) pendingJsonReads.delete(key) }
  }
  return performJsonRequest<T>(path, init, token)
}

async function performJsonRequest<T>(path: string, init: RequestInit, token?: string): Promise<T> {
  const headers = new Headers(init.headers)
  const diagnosticId = diagnosticRequestId()
  setPlmHeader(headers, requestIdHeader, diagnosticId)
  const requestStarted = performance.now()
  headers.set('Accept', 'application/json')
  if (init.body && !(init.body instanceof FormData) && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json')
  if (token) headers.set('Authorization', `Bearer ${token}`)
  const activeCompanyId = readPlmStorage(window.localStorage, activeCompanyKey)
  if (activeCompanyId && (token || path === '/api/auth/resume') && !headers.has('X-Company-Id')) headers.set('X-Company-Id', activeCompanyId)

  let response: Response
  try {
    response = await fetch(`${apiBase}${path}`, { ...init, headers, cache: 'no-store' })
  } catch {
    if (!init.signal?.aborted) recordClientDiagnostic('error', '接口连接失败', `${init.method ?? 'GET'} ${path.split('?')[0]}`, diagnosticId)
    throw new PdmApiError('无法连接 PLM 服务。请检查网络连接或联系管理员确认服务是否运行。', 0)
  }
  recordClientDiagnostic(response.status >= 500 ? 'error' : 'runtime', '接口结果', `${init.method ?? 'GET'} ${path.split('?')[0]}；状态=${response.status}；耗时=${Math.round(performance.now() - requestStarted)}毫秒`, diagnosticId)
  if (!response.ok) {
    if (response.status === 401 && path !== '/api/auth/login' && path !== '/api/auth/resume') {
      const final = response.headers.get('X-UPLM-Session-Final') === 'true'
      const problem = await response.json().catch(() => ({})) as { message?: string }
      const message = problem.message && /[\u3400-\u9fff]/.test(problem.message) ? problem.message : '登录已过期，请重新登录。'
      window.dispatchEvent(new CustomEvent(sessionExpiredEvent, { detail: { token, final, message } }))
      throw new PdmApiError(message, response.status)
    }
    let message = `PLM API请求失败（${response.status}）`
    let code: string | undefined
    try {
      const problem = await response.json() as { title?: string; detail?: string; message?: string; code?: string; errors?: Record<string, string[]> }
      const validation = problem.errors ? Object.values(problem.errors).flat().join('；') : ''
      message = problem.detail || problem.message || validation || problem.title || message
      code = problem.code
    } catch {
      // Keep the status-based message when the response has no JSON body.
    }
    throw new PdmApiError(message, response.status, code)
  }

  if (response.status === 204) return undefined as T
  const responseBody = await response.text()
  return (responseBody ? JSON.parse(responseBody) : null) as T
}

export function authenticatedHeaders(token: string): Headers {
  const headers = new Headers({ Authorization: `Bearer ${token}` })
  const activeCompanyId = readPlmStorage(window.localStorage, activeCompanyKey)
  if (activeCompanyId) headers.set('X-Company-Id', activeCompanyId)
  return headers
}

export async function readSparePartFile(path: string, token: string): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/spare-parts/${path}`, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError(response.status === 403 ? '当前账号没有此项权限。' : '读取文件失败，请刷新后重试。', response.status)
  return response.blob()
}

export function readValidationCheckCatalog(token: string, includeInactive = false, scope = ''): Promise<ValidationCheckCatalog> {
  return requestJson<ValidationCheckCatalog>(`/api${scope}/validation-check-catalog${includeInactive ? '?includeInactive=true' : ''}`, {}, token)
}

export function saveValidationCheckCategory(categoryId: string | null, input: SaveValidationCheckCategoryInput, token: string, scope = ''): Promise<ValidationCheckCategory> {
  return requestJson<ValidationCheckCategory>(categoryId ? `/api${scope}/validation-check-catalog/categories/${categoryId}` : `/api${scope}/validation-check-catalog/categories`, {
    method: categoryId ? 'PUT' : 'POST',
    body: JSON.stringify(input),
  }, token)
}

export function deleteValidationCheckCategory(categoryId: string, expectedRowVersion: number, token: string, scope = ''): Promise<void> {
  return requestJson<void>(`/api${scope}/validation-check-catalog/categories/${categoryId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function saveValidationCheckItem(itemId: string | null, input: SaveValidationCheckItemInput, token: string, scope = ''): Promise<ValidationCheckItem> {
  return requestJson<ValidationCheckItem>(itemId ? `/api${scope}/validation-check-catalog/items/${itemId}` : `/api${scope}/validation-check-catalog/items`, {
    method: itemId ? 'PUT' : 'POST',
    body: JSON.stringify(input),
  }, token)
}

export function deleteValidationCheckItem(itemId: string, expectedRowVersion: number, token: string, scope = ''): Promise<void> {
  return requestJson<void>(`/api${scope}/validation-check-catalog/items/${itemId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function readProjectValidationPlan(projectId: string, token: string, scope = ''): Promise<ProjectValidationPlan | null> {
  return requestJson<ProjectValidationPlan | null>(`/api${scope}/projects/${projectId}/validation-plan`, {}, token)
}

export const validationPlanSummaryBatchSize = 500

export function readProjectValidationPlanSummaries(projectIds: readonly string[], token: string, scope = '', signal?: AbortSignal) {
  return requestJson<{ plans: import('./types').ProjectValidationPlanSummary[]; deniedProjectIds: string[] }>(
    `/api${scope}/validation-plan-summaries`, { method: 'POST', body: JSON.stringify({ projectIds }), signal },
    token, 15_000, '计划列表读取超时，请重试。')
}

export function saveProjectValidationPlan(projectId: string, input: SaveProjectValidationPlanInput, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function appendProjectValidationPlanItems(projectId: string, input: AppendProjectValidationPlanItemsInput, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan/items`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function updateProjectValidationPlanStandards(projectId: string, input: UpdateProjectValidationPlanStandardsInput, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan/standards`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function createProjectValidationPlanRevision(projectId: string, expectedRowVersion: number, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan/revisions?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function submitProjectValidationPlan(projectId: string, expectedRowVersion: number, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan/submit?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function withdrawProjectValidationPlan(projectId: string, expectedRowVersion: number, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/projects/${projectId}/validation-plan/withdraw?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function transferValidationPlanApproval(taskId: string, newAssignee: string, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/validation-plan-approval-tasks/${taskId}/transfer`, { method: 'POST', body: JSON.stringify({ newAssignee }) }, token)
}

export function decideValidationPlanApproval(taskId: string, decision: 'Approved' | 'Rejected', comment: string, token: string, scope = '', businessNote?: string): Promise<ProjectValidationPlan> {
  return requestJson<ProjectValidationPlan>(`/api${scope}/validation-plan-approval-tasks/${taskId}/decision`, { method: 'POST', body: JSON.stringify({ decision: decision === 'Approved' ? 0 : 1, comment, businessNote }) }, token)
}

export function listMyValidationPlanApprovalTasks(token: string, scope = ''): Promise<ValidationPlanApprovalTaskSummary[]> {
  return requestJson<ValidationPlanApprovalTaskSummary[]>(`/api${scope}/validation-plan-approval-tasks/mine`, {}, token)
}

export async function uploadValidationPlanAttachment(planId: string, kind: 'PlanDocument' | 'Evidence', file: File, token: string, scope = ''): Promise<ValidationPlanAttachment> {
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(`/api${scope}/validation-plans/${planId}/attachment-uploads`, {
    method: 'POST', body: JSON.stringify({ kind, fileName: file.name, totalLength: file.size, sha256 }),
  }, token)
  const chunks = Math.ceil(file.size / session.chunkSize)
  for (let index = 0; index < chunks; index++) {
    const body = file.slice(index * session.chunkSize, Math.min(file.size, (index + 1) * session.chunkSize))
    const response = await fetch(`${apiBase}/api/uploads/sessions/${session.id}/chunks/${index}`, { method: 'PUT', headers: authenticatedHeaders(token), body })
    if (!response.ok) throw new PdmApiError(`验证计划文件上传失败（${response.status}）`, response.status)
  }
  return requestJson<ValidationPlanAttachment>(`/api${scope}/validation-plans/${planId}/attachment-uploads/${session.id}/complete`, { method: 'POST', body: JSON.stringify({ kind }) }, token)
}

export async function downloadValidationPlanAttachment(attachmentId: string, fileName: string, token: string, scope = ''): Promise<void> {
  const response = await fetch(`${apiBase}/api${scope}/validation-plan-attachments/${attachmentId}/download`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError(`验证计划附件下载失败（${response.status}）`, response.status)
  const url = URL.createObjectURL(await response.blob())
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = fileName
  anchor.click()
  URL.revokeObjectURL(url)
}

export function recognizeValidationPlanAttachment(attachmentId: string, token: string, scope = ''): Promise<ValidationPlanRecognitionDraft> {
  return requestJson<ValidationPlanRecognitionDraft>(`/api${scope}/validation-plan-attachments/${attachmentId}/recognize`, { method: 'POST' }, token)
}

export function readValidationPlanExecutionRecords(planId: string, token: string, scope = ''): Promise<ValidationPlanExecutionRecord[]> {
  return requestJson<ValidationPlanExecutionRecord[]>(`/api${scope}/validation-plans/${planId}/execution-records`, {}, token)
}

export function confirmValidationPlanExecution(planId: string, input: ConfirmValidationPlanExecutionInput, token: string, scope = ''): Promise<ValidationPlanExecutionRecord> {
  return requestJson<ValidationPlanExecutionRecord>(`/api${scope}/validation-plans/${planId}/execution-records`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export async function exportProjectValidationPlan(projectId: string, projectCode: string, token: string, scope = ''): Promise<void> {
  const response = await fetch(`${apiBase}/api${scope}/projects/${projectId}/validation-plan/export`, { headers: authenticatedHeaders(token) })
  if (!response.ok) {
    let message = `验证计划导出失败（${response.status}）`
    try {
      const problem = await response.json() as { title?: string; detail?: string }
      message = problem.detail || problem.title || message
    } catch { /* 保留状态码信息。 */ }
    throw new PdmApiError(message, response.status)
  }
  const url = URL.createObjectURL(await response.blob())
  const disposition = response.headers.get('content-disposition') ?? ''
  const encodedName = /filename\*=UTF-8''([^;]+)/i.exec(disposition)?.[1]
  const fileName = encodedName ? decodeURIComponent(encodedName) : `${projectCode}_验证计划.xlsx`
  const link = document.createElement('a')
  link.href = url
  link.download = fileName
  link.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
}

export function listMaterialBrands(token: string, query = ''): Promise<string[]> {
  return requestJson<string[]>(`/api/materials/brands?query=${encodeURIComponent(query.trim())}`, {}, token)
}

export function listMaterials(token: string, query = '', includeArchived = false, limit = 100, categoryCode = '', signal?: AbortSignal): Promise<PdmMaterial[]> {
  const parameters = new URLSearchParams()
  if (query.trim()) parameters.set('query', query.trim())
  if (includeArchived) parameters.set('includeArchived', 'true')
  if (limit !== 100) parameters.set('limit', String(limit))
  if (categoryCode.trim()) parameters.set('categoryCode', categoryCode.trim())
  const queryString = parameters.toString()
  const suffix = queryString ? `?${queryString}` : ''
  return requestJson<PdmMaterial[]>(`/api/materials${suffix}`, { signal }, token)
}

export function matchApprovedMaterials(token: string, field: 'drawingNumber' | 'specification' | 'name', value: string): Promise<PdmMaterial[]> {
  const parameters = new URLSearchParams({ field, value: value.trim() })
  return requestJson<PdmMaterial[]>(`/api/materials/matches?${parameters}`, {}, token, 5000, '匹配料品查询超时，请重试。')
}

export function listPendingMasterMaterials(token: string): Promise<PdmMaterial[]> {
  return requestJson<PdmMaterial[]>('/api/materials/pending-approval', {}, token)
}

export type HistoryBomKind = BomHeaderKind
export type HistoryBomSelection = {
  projectId: string
  stamp?: string | null
  choices?: Partial<Record<HistoryBomKind, string>>
}
export interface HistoryBomTarget {
  projectId: string
  projectCode: string
  name: string
  division: string
  date: string | null
  orderDate: string | null
  parentProjectId: string | null
  hasChildren: boolean
}
export interface HistoryBomRow {
  projectId: string
  projectCode: string
  name: string
  state: 'ready' | 'partial' | 'same' | 'conflict' | 'missing' | 'done' | 'failed'
  message: string
  codes: Record<string, string>
  current: Record<string, string>
  candidates?: Partial<Record<HistoryBomKind, string[]>>
  missingKinds?: HistoryBomKind[]
  count: number
  stamp?: string | null
}
export type HistoryBomScope = { companyId: string; projectId?: string | null }
export interface HistoryBomJob extends HistoryBomScope {
  id: string
  action: 'preview' | 'confirm'
  batchSize: number
  status: 'queued' | 'running' | 'pausing' | 'paused' | 'completed' | 'failed'
  total: number
  processed: number
  succeeded: number
  failed: number
  version: number
  message: string
  updatedAt: string
  incremental?: boolean
  projectIds: string[] | null
  rows: HistoryBomRow[] | null
}
export interface HistoryBomProtection {
  kind: HistoryBomKind
  state: 'missing' | 'conflict' | 'linked' | 'existing' | 'confirmed'
  currentCode: string | null
  sourceCode: string | null
  message: string
  stamp: string | null
}
function historyBomRequest<T>(operation: string, body: unknown, token: string, signal?: AbortSignal) {
  return requestJson<T>('/api/materials/bom-headers/history/' + operation,
    { method: 'POST', body: JSON.stringify(body), signal }, token)
}
export function historyBomTargets(companyId: string, projectId: string | undefined, token: string, signal: AbortSignal) {
  return historyBomRequest<{ batchSize: number; projects: HistoryBomTarget[] }>('targets', { companyId, projectId }, token, signal)
}
export function previewHistoryBomChoice(companyId: string, selection: HistoryBomSelection, token: string, signal: AbortSignal) {
  return historyBomRequest<HistoryBomRow[]>('preview', { companyId, projects: [selection] }, token, signal)
}
export function startHistoryBomJob(scope: HistoryBomScope, action: HistoryBomJob['action'], batchSize: number,
  projects: HistoryBomSelection[], token: string, signal: AbortSignal) {
  return historyBomRequest<{ job: HistoryBomJob }>('jobs', { ...scope, action, batchSize, projects }, token, signal)
}
export function readHistoryBomJob(scope: HistoryBomScope, token: string, signal: AbortSignal, id?: string, knownVersion?: number) {
  return historyBomRequest<{ job: HistoryBomJob | null }>('jobs/' + (id ? encodeURIComponent(id) : 'latest'),
    knownVersion === undefined ? scope : { ...scope, knownVersion, incremental: true }, token, signal)
}
export function controlHistoryBomJob(scope: HistoryBomScope, id: string, action: 'pause' | 'resume' | 'retry', token: string, signal: AbortSignal) {
  return historyBomRequest<{ job: HistoryBomJob }>('jobs/' + encodeURIComponent(id) + '/' + action, scope, token, signal)
}
export function checkHistoryBomProtection(companyId: string, projectId: string, token: string, signal: AbortSignal,
  confirmation?: { kind: HistoryBomKind; stamp: string; linkCode?: string }) {
  return historyBomRequest<HistoryBomProtection[]>(confirmation ? 'protection/confirm' : 'protection/preview',
    { companyId, projectId, ...(confirmation && { ...confirmation, confirmed: true }) }, token, signal)
}

export function listBomHeaderMaterialDirectory(token: string): Promise<import('./types').BomHeaderMaterialDirectoryItem[]> {
  return requestJson('/api/materials/bom-headers', {}, token)
}

export function previewBomHeaderRemoval(target: import('./types').BomHeaderRemovalTarget, token: string, signal?: AbortSignal) {
  return requestJson<import('./types').BomHeaderRemovalPreview>('/api/materials/bom-headers/removal-preview',
    { method: 'POST', body: JSON.stringify(target), signal }, token)
}

export function removeBomHeader(target: import('./types').BomHeaderRemovalTarget & { stamp: string; materialCode: string }, token: string) {
  return requestJson<{ message: string }>('/api/materials/bom-headers/remove', { method: 'POST', body: JSON.stringify(target) }, token)
}

export function listMaterialPage(token: string, input: { query?: string; nameFilter?: string; specificationFilter?: string; codeFilter?: string; categoryCode?: string; brand?: string; includeArchived?: boolean; page?: number; pageSize?: number; createdAtOrder?: 'asc' | 'desc'; sortBy?: 'materialCode' | 'name' | 'specification' | 'brand' | 'createdBy' | 'createdAt'; sortOrder?: 'asc' | 'desc'; ordinaryOnly?: boolean; picker?: { type: 'bomReference'; kind: Exclude<PdmMaterial['kind'], 'Product'> } | { type: 'stockedMaterial' } }, signal?: AbortSignal): Promise<MaterialPage> {
  const parameters = new URLSearchParams()
  if (input.query?.trim()) parameters.set('query', input.query.trim())
  if (input.nameFilter?.trim()) parameters.set('nameFilter', input.nameFilter.trim())
  if (input.specificationFilter?.trim()) parameters.set('specificationFilter', input.specificationFilter.trim())
  if (input.codeFilter?.trim()) parameters.set('codeFilter', input.codeFilter.trim())
  if (input.categoryCode?.trim()) parameters.set('categoryCode', input.categoryCode.trim())
  if (input.brand?.trim()) parameters.set('brand', input.brand.trim())
  if (input.includeArchived) parameters.set('includeArchived', 'true')
  if (input.page && input.page !== 1) parameters.set('page', String(input.page))
  if (input.pageSize && input.pageSize !== 50) parameters.set('pageSize', String(input.pageSize))
  if (input.createdAtOrder) parameters.set('createdAtOrder', input.createdAtOrder)
  if (input.sortBy) parameters.set('sortBy', input.sortBy)
  if (input.sortOrder) parameters.set('sortOrder', input.sortOrder)
  if (input.ordinaryOnly) parameters.set('ordinaryOnly', 'true')
  if (input.picker) {
    parameters.set('picker', input.picker.type)
    if (input.picker.type === 'bomReference') parameters.set('bomKind', input.picker.kind)
  }
  const queryString = parameters.toString()
  const suffix = queryString ? `?${queryString}` : ''
  const read = () => requestJson<MaterialPage>(`/api/materials/page${suffix}`, { signal }, token, 15_000, '料品主档查询超时，请重试或缩小查询范围。')
  return input.picker?.type === 'bomReference' ? readBomData(read, signal) : read()
}

export function getMaterialDuplicateRules(token: string): Promise<MaterialDuplicateRule[]> {
  return requestJson<MaterialDuplicateRule[]>('/api/material-duplicate-rules', {}, token)
}

export function updateMaterialDuplicateRules(rules: MaterialDuplicateRule[], token: string): Promise<MaterialDuplicateRule[]> {
  return requestJson<MaterialDuplicateRule[]>('/api/material-duplicate-rules', { method: 'PUT', body: JSON.stringify({ rules }) }, token)
}

export function listProjectBomHeaders(projectId: string, token: string): Promise<ProjectBomHeader[]> {
  return requestJson<ProjectBomHeader[]>(`/api/projects/${projectId}/bom-headers`, {}, token)
}

export type MasterBomApplicationItem = {
  projectId: string
  projectCode: string
  status: 'Queued' | 'Linked' | 'Existing' | 'Processing' | 'RetryRequired' | 'NeedsReview' | 'VerificationFailed' | 'Skipped' | 'Failed'
  message: string
}

export function applyMasterBomHeaders(projectId: string, includeChildren: boolean, token: string) {
  return requestJson<{ items: MasterBomApplicationItem[]; automaticProcessingPaused?: boolean }>(`/api/projects/${projectId}/bom-headers/apply-master`, {
    method: 'POST', body: JSON.stringify({ includeChildren }),
  }, token)
}

export function retryProjectBomHeaderAutomatic(projectId: string, kind: BomHeaderKind, applicationId: string, expectedRowVersion: number, token: string): Promise<ProjectBomHeader> {
  return requestJson<ProjectBomHeader>(`/api/projects/${projectId}/bom-headers/${kind}/retry-automatic`, {
    method: 'POST', body: JSON.stringify({ applicationId, expectedRowVersion, confirmation: '确认重试料号自动处理' }),
  }, token)
}

export function createMaterial(input: SaveMaterialInput, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>('/api/materials', { method: 'POST', body: JSON.stringify(input) }, token)
}

export function previewMaterialImport(file: File, token: string): Promise<MaterialImportPreview> {
  const body = new FormData()
  body.append('file', file)
  return requestJson<MaterialImportPreview>('/api/materials/import/preview', { method: 'POST', body }, token)
}

export function importMaterials(file: File, token: string): Promise<MaterialImportResult> {
  const body = new FormData()
  body.append('file', file)
  return requestJson<MaterialImportResult>('/api/materials/import', { method: 'POST', body }, token)
}

export function updateMaterial(materialId: string, input: SaveMaterialInput, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function changeApprovedMaterial(materialId: string, input: SaveMaterialInput, token: string): Promise<{ material: PdmMaterial; task?: MaterialSyncTask | null }> {
  return requestJson(`/api/materials/${materialId}/change`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function deleteMaterial(materialId: string, expectedRowVersion: number, token: string): Promise<MaterialRemovalResult> {
  return requestJson<MaterialRemovalResult>(`/api/materials/${materialId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function getMaterialRemovalReadiness(materialId: string, token: string): Promise<MaterialRemovalReadiness> {
  return requestJson<MaterialRemovalReadiness>(`/api/materials/${materialId}/removal-readiness`, {}, token)
}

export function archiveMaterial(materialId: string, expectedRowVersion: number, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}/archive?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function reactivateMaterial(materialId: string, expectedRowVersion: number, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}/reactivate?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function reconcileMaterialMaster(materialId: string, expectedRowVersion: number, synchronize: boolean, token: string): Promise<{ material: PdmMaterial; task: MaterialSyncTask | null }> {
  return requestJson(`/api/materials/${materialId}/reconcile-u9?expectedRowVersion=${expectedRowVersion}&synchronize=${synchronize}`, { method: 'POST' }, token)
}

export function saveEngineeringKitLibraryMetadata(kitId: string, input: { remark?: string | null; selectionAdvice?: string | null; referencePrice?: number | null; isRecommended: boolean; coverImageAttachmentId?: string | null; expectedRowVersion: number }, token: string): Promise<EngineeringKit> {
  return requestJson<ApiEngineeringKit>(`/api/engineering-kits/${kitId}/library-metadata`, { method: 'PUT', body: JSON.stringify(input) }, token).then(mapApiEngineeringKit)
}

export function listMaterialAttachments(materialId: string, token: string, kind?: MaterialAttachmentKind): Promise<MaterialAttachment[]> {
  const query = kind ? `?kind=${encodeURIComponent(kind)}` : ''
  return requestJson<MaterialAttachment[]>(`/api/materials/${materialId}/attachments${query}`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
}

export function deleteMaterialAttachment(materialId: string, attachmentId: string, token: string): Promise<void> {
  return requestJson<void>(`/api/materials/${materialId}/attachments/${attachmentId}`, { method: 'DELETE' }, token)
}

export function enableMaterialDrawing(materialId: string, attachmentId: string, expectedEnabledId: string | null, token: string): Promise<MaterialAttachment> {
  return requestJson(`/api/materials/${materialId}/attachments/${attachmentId}/enable`, { method: 'POST', body: JSON.stringify({ expectedEnabledId }) }, token)
}

export function readBomFiles(projectId: string, itemId: string, token: string, bomVersionId?: string): Promise<import('./bomFiles').BomFileView> {
  return requestJson(`/api/projects/${projectId}/bom-files/${itemId}${bomVersionId ? `?bomVersionId=${encodeURIComponent(bomVersionId)}` : ''}`, {}, token)
}
export function adoptBomLibraryFiles(projectId: string, itemId: string, expectedVersion: number, token: string): Promise<import('./bomFiles').BomFileView> {
  return requestJson(`/api/projects/${projectId}/bom-files/${itemId}/adopt-library`, { method: 'POST', body: JSON.stringify({ expectedVersion }) }, token)
}
export function removeBomFile(projectId: string, itemId: string, fileId: string, expectedVersion: number, token: string): Promise<void> {
  return requestJson(`/api/projects/${projectId}/bom-files/${itemId}/${fileId}?expectedVersion=${expectedVersion}`, { method: 'DELETE' }, token)
}
export async function uploadBomFile(projectId: string, itemId: string, file: File, purpose: string, token: string, progress: (value: number) => void): Promise<import('./bomFiles').BomFileView> {
  const base = `/api/projects/${projectId}/bom-files/${itemId}`
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(`${base}/uploads`, { method: 'POST', body: JSON.stringify({ fileName: file.name, totalLength: file.size, sha256 }) }, token)
  const chunks = Math.ceil(file.size / session.chunkSize)
  for (let index = 0; index < chunks; index++) {
    const response = await fetch(`${apiBase}${base}/uploads/${session.id}/chunks/${index}`, { method: 'PUT', headers: authenticatedHeaders(token), body: file.slice(index * session.chunkSize, (index + 1) * session.chunkSize) })
    if (!response.ok) throw new PdmApiError(`附件分块上传失败（${response.status}），请重新上传。`, response.status)
    progress(Math.round((index + 1) / chunks * 100))
  }
  return requestJson(`${base}/uploads/${session.id}/complete`, { method: 'POST', body: JSON.stringify({ purpose }) }, token)
}
export async function readBomFileBlob(projectId: string, itemId: string, fileId: string, token: string, bomVersionId?: string, preview = false): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/projects/${projectId}/bom-files/${itemId}/${fileId}/file?preview=${preview}${bomVersionId ? `&bomVersionId=${encodeURIComponent(bomVersionId)}` : ''}`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError(`文件读取失败（${response.status}），请刷新后重试。`, response.status)
  return response.blob()
}

export async function uploadMaterialAttachment(materialId: string, kind: MaterialAttachmentKind, file: File, token: string, onProgress?: (percent: number) => void): Promise<MaterialAttachment> {
  onProgress?.(0)
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(`/api/materials/${materialId}/attachments/uploads`, {
    method: 'POST', body: JSON.stringify({ kind, fileName: file.name, totalLength: file.size, sha256 }),
  }, token)
  const chunks = Math.ceil(file.size / session.chunkSize)
  for (let index = 0; index < chunks; index++) {
    const body = file.slice(index * session.chunkSize, Math.min(file.size, (index + 1) * session.chunkSize))
    const response = await fetch(`${apiBase}/api/material-attachment-uploads/${session.id}/chunks/${index}`, { method: 'PUT', headers: authenticatedHeaders(token), body })
    if (!response.ok) throw new PdmApiError(`附件分块${index + 1}上传失败（${response.status}）`, response.status)
    onProgress?.(Math.round(((index + 1) / chunks) * 100))
  }
  return requestJson<MaterialAttachment>(`/api/material-attachment-uploads/${session.id}/complete`, { method: 'POST' }, token)
}

export async function downloadMaterialAttachment(materialId: string, attachment: MaterialAttachment, token: string): Promise<void> {
  const url = URL.createObjectURL(await readMaterialAttachmentBlob(materialId, attachment.id, token))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = attachment.originalFileName
  anchor.click()
  URL.revokeObjectURL(url)
}

export async function readMaterialAttachmentBlob(materialId: string, attachmentId: string, token: string, signal?: AbortSignal): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/materials/${materialId}/attachments/${attachmentId}/file`, { headers: authenticatedHeaders(token), signal })
  if (!response.ok) throw new PdmApiError(`附件加载失败（${response.status}）`, response.status)
  return response.blob()
}

export async function materialAttachmentObjectUrl(materialId: string, attachmentId: string, token: string, thumbnailMaxSize?: number): Promise<string> {
  let imageBlob = await readMaterialAttachmentBlob(materialId, attachmentId, token)
  if (thumbnailMaxSize && typeof createImageBitmap === 'function') {
    try {
      const bitmap = await createImageBitmap(imageBlob)
      const scale = Math.min(1, thumbnailMaxSize / Math.max(bitmap.width, bitmap.height))
      const canvas = document.createElement('canvas')
      canvas.width = Math.max(1, Math.round(bitmap.width * scale))
      canvas.height = Math.max(1, Math.round(bitmap.height * scale))
      canvas.getContext('2d')?.drawImage(bitmap, 0, 0, canvas.width, canvas.height)
      const thumbnail = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/webp', 0.82))
      bitmap.close()
      if (thumbnail) imageBlob = thumbnail
    } catch {
      // Older browsers can still display the original authenticated image.
    }
  }
  return URL.createObjectURL(imageBlob)
}

export function setMaterialCover(materialId: string, attachmentId: string | null, expectedRowVersion: number, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}/cover`, {
    method: 'PUT', body: JSON.stringify({ attachmentId, expectedRowVersion }),
  }, token)
}

export function replaceMaterialImages(materialId: string, attachmentIds: string[], coverAttachmentId: string | null, expectedRowVersion: number, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}/images`, { method: 'PUT', body: JSON.stringify({ attachmentIds, coverAttachmentId, expectedRowVersion }) }, token)
}

export function listStandardLibraryCategories(token: string, includeInactive = false): Promise<StandardLibraryCategory[]> {
  return requestJson<StandardLibraryCategory[]>(`/api/standard-library/categories${includeInactive ? '?includeInactive=true' : ''}`, {}, token)
}

export function saveStandardLibraryCategory(input: { name: string; code?: string | null; iconKey?: string | null; parentId?: string | null; sortOrder: number; isActive: boolean; isHidden?: boolean; expectedRowVersion?: number | null }, token: string, categoryId?: string): Promise<StandardLibraryCategory> {
  return requestJson<StandardLibraryCategory>(categoryId ? `/api/standard-library/categories/${categoryId}` : '/api/standard-library/categories', {
    method: categoryId ? 'PUT' : 'POST', body: JSON.stringify(input),
  }, token)
}

export function reorderStandardLibraryCategories(parentId: string | null, order: Array<Pick<StandardLibraryCategory, 'id' | 'rowVersion'>>, token: string) {
  return requestJson<void>('/api/standard-library/categories/reorder', { method: 'PUT', body: JSON.stringify({ parentId, order }) }, token)
}

export function deleteStandardLibraryCategory(categoryId: string, expectedRowVersion: number, token: string): Promise<void> {
  return requestJson<void>(`/api/standard-library/categories/${categoryId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function listStandardLibraryMaterials(token: string, input: { categoryId?: string; query?: string; brand?: string; recommendedOnly?: boolean; page?: number; pageSize?: number; includeInactive?: boolean }): Promise<StandardLibraryMaterialPage> {
  const parameters = new URLSearchParams()
  if (input.categoryId) parameters.set('categoryId', input.categoryId)
  if (input.query?.trim()) parameters.set('query', input.query.trim())
  if (input.brand?.trim()) parameters.set('brand', input.brand.trim())
  if (input.recommendedOnly) parameters.set('recommendedOnly', 'true')
  if (input.includeInactive) parameters.set('includeInactive', 'true')
  if (input.page) parameters.set('page', String(input.page))
  if (input.pageSize) parameters.set('pageSize', String(input.pageSize))
  return requestJson<StandardLibraryMaterialPage>(`/api/standard-library/materials?${parameters}`, {}, token).then(result => ({ ...result, items: result.items.map(row => ({ ...row, kit: row.kit ? mapApiEngineeringKit(row.kit as ApiEngineeringKit) : null })) }))
}

export function addStandardLibraryMaterials(categoryIds: string[], materialIds: string[], token: string): Promise<void> {
  return requestJson<void>('/api/standard-library/memberships', { method: 'POST', body: JSON.stringify({ categoryIds, materialIds }) }, token)
}

export function importStandardLibraryMaterials(materialCodes: string[], token: string) {
  return requestJson<import('./types').StandardLibraryImportResult>('/api/standard-library/imports', { method: 'POST', body: JSON.stringify({ materialCodes }) }, token)
}

const standardLibraryExcelRoute = '/api/standard-library/imports/excel'

export async function downloadStandardLibraryTemplate(token: string) {
  const response = await fetch(`${apiBase}${standardLibraryExcelRoute}/template`, {
    headers: authenticatedHeaders(token), cache: 'no-store',
  })
  if (!response.ok) throw new PdmApiError('标准物料导入模板下载失败，请检查权限后重试。', response.status)
  const encodedName = /filename\*=UTF-8''([^;]+)/i.exec(response.headers.get('content-disposition') ?? '')?.[1]
  const fileName = encodedName ? decodeURIComponent(encodedName) : '标准物料导入模板.xlsx'
  await downloadGeneratedFile(await response.blob(), fileName)
}

export function previewStandardLibraryExcel(file: File, token: string) {
  const form = new FormData()
  form.append('file', file)
  return requestJson<import('./types').StandardLibraryExcelPreview>(`${standardLibraryExcelRoute}/preview`, { method: 'POST', body: form }, token)
}

export function commitStandardLibraryExcel(previewId: string, token: string) {
  return requestJson<import('./types').StandardLibraryExcelRow[]>(`${standardLibraryExcelRoute}/${previewId}/commit`, { method: 'POST' }, token)
}

export function readStandardLibraryImportFile(file: File, token: string) {
  const form = new FormData(); form.append('file', file)
  return requestJson<{ materialCodes: string[] }>('/api/standard-library/imports/parse', { method: 'POST', body: form }, token)
}

export function removeStandardLibraryMaterial(categoryId: string, materialId: string, token: string): Promise<void> {
  return requestJson<void>(`/api/standard-library/categories/${categoryId}/materials/${materialId}`, { method: 'DELETE' }, token)
}

export function setStandardLibraryRecommendation(materialId: string, isRecommended: boolean, expectedRowVersion: number, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/standard-library/materials/${materialId}/recommended`, {
    method: 'PUT', body: JSON.stringify({ isRecommended, expectedRowVersion }),
  }, token)
}

type ApiEngineeringKit = Omit<EngineeringKit, 'modelMode' | 'revisions'> & {
  modelMode?: EngineeringKit['modelMode'] | 0 | 1
  revisions: Array<Omit<EngineeringKit['revisions'][number], 'state'> & { state: 'Draft' | 'Released' | 0 | 1 }>
}

function mapApiEngineeringKit(kit: ApiEngineeringKit): EngineeringKit {
  return {
    ...kit,
    isActive: kit.isActive ?? true,
    modelMode: kit.modelMode === 1 || kit.modelMode === 'Manual' ? 'Manual' : 'Auto',
    revisions: kit.revisions.map(revision => ({
      ...revision,
      state: revision.state === 1 || revision.state === 'Released' ? 'Released' : 'Draft',
    })),
  }
}

export async function listEngineeringKits(token: string, releasedOnly = true): Promise<EngineeringKit[]> {
  const kits = await requestJson<ApiEngineeringKit[]>(`/api/engineering-kits?releasedOnly=${releasedOnly}`, {}, token)
  return kits.map(mapApiEngineeringKit)
}

export async function listStandardLibraryKits(token: string, input: { categoryId?: string; query?: string; brand?: string }): Promise<EngineeringKit[]> {
  const parameters = new URLSearchParams()
  if (input.categoryId) parameters.set('categoryId', input.categoryId)
  if (input.query) parameters.set('query', input.query)
  if (input.brand) parameters.set('brand', input.brand)
  const kits = await requestJson<ApiEngineeringKit[]>(`/api/engineering-kits/library?${parameters}`, {}, token)
  return kits.map(mapApiEngineeringKit)
}

export async function setEngineeringKitActive(kitId: string, isActive: boolean, expectedRowVersion: number, token: string): Promise<EngineeringKit> {
  const kit = await requestJson<ApiEngineeringKit>(`/api/engineering-kits/${kitId}/active`, {
    method: 'PUT', body: JSON.stringify({ isActive, expectedRowVersion }),
  }, token)
  return mapApiEngineeringKit(kit)
}

export async function moveEngineeringKitCategory(kitId: string, categoryId: string, expectedRowVersion: number, token: string): Promise<EngineeringKit> {
  const kit = await requestJson<ApiEngineeringKit>(`/api/engineering-kits/${kitId}/category`, {
    method: 'PUT', body: JSON.stringify({ categoryId, expectedRowVersion }),
  }, token)
  return mapApiEngineeringKit(kit)
}

export async function saveEngineeringKit(input: {
  name: string
  brand: string
  description?: string
  changeNote?: string
  modelMode?: 'Auto' | 'Manual'
  standardLibraryCategoryId?: string
  model?: string
  standardName?: string
  standardCode?: string
  categoryName?: string
  categoryCode?: string
  components: Array<{ materialId: string; quantity: number; isOptional: boolean; sortOrder: number }>
  expectedRowVersion?: number
}, token: string, kitId?: string): Promise<EngineeringKit> {
  const kit = await requestJson<ApiEngineeringKit>(kitId ? `/api/engineering-kits/${kitId}` : '/api/engineering-kits', {
    method: kitId ? 'PUT' : 'POST', body: JSON.stringify(input),
  }, token)
  return mapApiEngineeringKit(kit)
}

export async function publishEngineeringKit(kitId: string, expectedRowVersion: number, token: string): Promise<EngineeringKit> {
  const kit = await requestJson<ApiEngineeringKit>(`/api/engineering-kits/${kitId}/publish`, {
    method: 'POST', body: JSON.stringify({ expectedRowVersion }),
  }, token)
  return mapApiEngineeringKit(kit)
}

export function expandEngineeringKit(kitId: string, input: { revisionId?: string; quantity: number; selectedOptionalComponentIds: string[] }, token: string): Promise<EngineeringKitExpansion> {
  return requestJson<EngineeringKitExpansion>(`/api/engineering-kits/${kitId}/expand`, {
    method: 'POST', body: JSON.stringify(input),
  }, token)
}

export function listMaterialRelationTemplates(token: string, includeDraft = false): Promise<MaterialRelationTemplate[]> {
  return requestJson<MaterialRelationTemplate[]>(`/api/material-relations/templates${includeDraft ? '?includeDraft=true' : ''}`, {}, token)
}

export function setMaterialRelationActive(templateId: string, isActive: boolean, expectedRowVersion: number, token: string) {
  return requestJson<MaterialRelationTemplate>(`/api/material-relations/templates/${templateId}/active`, {
    method: 'PUT', body: JSON.stringify({ isActive, expectedRowVersion }),
  }, token)
}

export function deleteMaterialRelationDraft(templateId: string, expectedRowVersion: number, token: string) {
  return requestJson<void>(`/api/material-relations/templates/${templateId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}

export function deleteEngineeringKitDraft(kitId: string, expectedRowVersion: number, token: string) {
  return requestJson<void>(`/api/engineering-kits/${kitId}?expectedRowVersion=${expectedRowVersion}`, { method: 'DELETE' }, token)
}
export const listMaterialRelationMainOptions = (token: string, query = '') => requestJson<import('./types').MaterialRelationMainMaterial[]>(`/api/material-relations/main-options?${new URLSearchParams({ query })}`, {}, token)
export const listMaterialRelationCategories = (token: string) => requestJson<StandardLibraryCategory[]>('/api/material-relations/categories', {}, token)
export const getMaterialRelationCategories = (materialId: string, token: string) => requestJson<StandardLibraryCategory[]>(`/api/material-relations/materials/${materialId}/categories`, {}, token)
export const assignMaterialRelationCategory = (materialId: string, categoryId: string, token: string) => requestJson<StandardLibraryCategory[]>(`/api/material-relations/materials/${materialId}/categories`, { method: 'PUT', body: JSON.stringify({ categoryId }) }, token)

export function saveMaterialRelationTemplate(input: SaveMaterialRelationTemplateInput, token: string, templateId?: string): Promise<MaterialRelationTemplate> {
  return requestJson<MaterialRelationTemplate>(templateId ? `/api/material-relations/templates/${templateId}/draft` : '/api/material-relations/templates', {
    method: templateId ? 'PUT' : 'POST', body: JSON.stringify(input),
  }, token)
}

export function publishMaterialRelationTemplate(templateId: string, revisionId: string, expectedRowVersion: number, token: string): Promise<MaterialRelationTemplate> {
  return requestJson<MaterialRelationTemplate>(`/api/material-relations/templates/${templateId}/publish`, {
    method: 'POST', body: JSON.stringify({ revisionId, expectedRowVersion }),
  }, token)
}

function normalizedRelationAllocations(values?: import('./types').MaterialRelationAllocation[] | null) {
  return values?.map(allocation=>({...allocation,groups:allocation.groups.map(group=>({...group,options:group.options?.map(option=>({...option,
    quantityMode:option.quantityMode===1||option.quantityMode==='Fixed'?'Fixed' as const:'PerMainQuantity' as const}))}))}))
}
function normalizedRelationCompleteness(value:MaterialRelationCompleteness):MaterialRelationCompleteness {
  return {...value,mainMaterials:value.mainMaterials.map(main=>({...main,allocations:normalizedRelationAllocations(main.allocations),groups:main.groups.map(group=>({...group,
    selectionMode:(group.selectionMode as unknown)===1||group.selectionMode==='Multiple'?'Multiple':'Single',
    reviewDecision:group.reviewDecision==null?null:(group.reviewDecision as unknown)===1||group.reviewDecision==='NoAccessory'?'NoAccessory':'Selected',
    options:group.options.map(option=>({...option,
      materialKind:typeof option.materialKind==='number'?(['Electrical','Standard','NonStandard','Product'] as const)[option.materialKind]??'Standard':option.materialKind,
      quantityMode:(option.quantityMode as unknown)===1||option.quantityMode==='Fixed'?'Fixed':'PerMainQuantity'}))
  }))}))}
}
export function getMaterialRelationCompleteness(projectId: string, token: string, releasePackageId?: string): Promise<MaterialRelationCompleteness> {
  const query = releasePackageId ? `?releasePackageId=${encodeURIComponent(releasePackageId)}` : ''
  return requestJson<MaterialRelationCompleteness>(`/api/material-relations/projects/${projectId}/completeness${query}`, {}, token).then(normalizedRelationCompleteness)
}

export function applyMaterialRelations(projectId: string, mainMaterials: Array<{ mainBomItemId: string; expectedSelectionVersion?: string; choices: Array<{ groupId: string; optionIds: string[]; confirmNoAccessory?: boolean; noAccessoryReason?: string | null }>; allocations?: Array<{ id: string; name: string; quantity: number; choices: Array<{ groupId: string; optionIds: string[]; confirmNoAccessory?: boolean; noAccessoryReason?: string | null }> }> }>, token: string): Promise<MaterialRelationCompleteness> {
  return requestJson<MaterialRelationCompleteness>(`/api/material-relations/projects/${projectId}/apply`, {
    method: 'POST', body: JSON.stringify({ mainMaterials }),
  }, token).then(normalizedRelationCompleteness)
}

export function linkBomMaterials(projectId: string, bomItemIds: string[], materialId: string, token: string): Promise<PdmMaterial> {
  return requestJson('/api/materials/link-bom-batch', { method: 'POST', body: JSON.stringify({ projectId, bomItemIds, materialId, requireMatchingCode: true }) }, token)
}

export function linkBomMaterial(projectId: string, bomItemId: string, materialId: string, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>('/api/materials/link-bom', { method: 'POST', body: JSON.stringify({ projectId, bomItemId, materialId, requireMatchingCode: true }) }, token)
}

export function resolveBomMaterialCodes(projectId: string, bomItemIds: string[], token: string, applyMatches = false): Promise<MaterialCodeResolution[]> {
  return requestJson('/api/material-code/resolve', { method: 'POST', body: JSON.stringify({ projectId, bomItemIds, applyMatches }) }, token)
}

export function validateBomMaterialCodes(projectId: string, items: BomItem[], token: string, kind: 'Standard' | 'Electrical'): Promise<MaterialCodeResolution[]> {
  return requestJson('/api/material-code/validate', { method: 'POST', body: JSON.stringify({ projectId, kind, items: items.map(item => ({
    id: item.id, sequence: item.sequence, drawingNumber: item.drawingNumber, name: item.name,
    quantity: item.quantity, unit: item.unit, material: item.material, specification: item.specification,
    revision: item.revision, isComplete: item.complete, brand: item.brand,
  })) }) }, token)
}

export function getReleaseItemIssues(projectId: string, kind: BomKind, token: string, draftId?: string, longLead = false): Promise<Record<string, string[]>> {
  const query = new URLSearchParams()
  if (draftId) query.set('draftId', draftId)
  if (longLead) query.set('longLead', 'true')
  const suffix = query.size ? `?${query}` : ''
  return requestJson(`/api/projects/${projectId}/release-packages/formal-issues/${kind}${suffix}`, {}, token)
}

export function applyForBomMaterialCodes(projectId: string, bomItemIds: string[], token: string): Promise<MaterialCodeResolution[]> {
  return requestJson('/api/material-code/applications', { method: 'POST', body: JSON.stringify({ projectId, bomItemIds }) }, token)
}

export async function listMaterialCodeApplications(token: string, projectId?: string, status?: MaterialCodeApplicationStatus): Promise<MaterialCodeApplication[]> {
  const parameters = new URLSearchParams()
  if (projectId) parameters.set('projectId', projectId)
  if (status) parameters.set('status', status)
  const queryString = parameters.toString()
  return requestJson<MaterialCodeApplication[]>(`/api/material-code/applications${queryString ? `?${queryString}` : ''}`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
}

export function decideMaterialCodeApplication(applicationId: string, expectedRowVersion: number, approved: boolean, comment: string, token: string, categoryCode?: string, emergencySubstitute = false, emergencyReason?: string, businessNote?: string): Promise<MaterialCodeDecisionResult> {
  return requestJson(`/api/material-code/applications/${applicationId}/decision`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, approved, comment, categoryCode, emergencySubstitute, emergencyReason, businessNote }) }, token)
}

export function withdrawMaterialCodeApplication(applicationId: string, expectedRowVersion: number, token: string): Promise<MaterialCodeApplication> {
  return requestJson(`/api/material-code/applications/${applicationId}/withdraw`, { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
}

export function approveMaterial(materialId: string, expectedRowVersion: number, token: string): Promise<{ material: PdmMaterial; task: MaterialSyncTask }> {
  return requestJson(`/api/materials/${materialId}/approve?expectedRowVersion=${expectedRowVersion}`, { method: 'POST' }, token)
}

export function rejectMaterial(materialId: string, expectedRowVersion: number, comment: string, token: string): Promise<PdmMaterial> {
  return requestJson<PdmMaterial>(`/api/materials/${materialId}/reject`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, comment }) }, token)
}

export function listMaterialCategories(token: string, includeHidden = false): Promise<MaterialCategory[]> {
  return requestJson<MaterialCategory[]>(`/api/material-categories?includeHidden=${includeHidden}`, {}, token)
}

export function getMaterialNumberingSettings(token: string): Promise<MaterialNumberingSettings> {
  return requestJson<MaterialNumberingSettings>('/api/material-numbering-settings', {}, token)
}

export function updateMaterialNumberingSettings(startSequence: number, token: string): Promise<MaterialNumberingSettings> {
  return requestJson<MaterialNumberingSettings>('/api/material-numbering-settings', {
    method: 'PUT', body: JSON.stringify({ startSequence }),
  }, token)
}

export function getMaterialApprovalRules(token: string): Promise<MaterialApprovalRule[]> {
  return requestJson<MaterialApprovalRule[]>('/api/material-approval-rules', {}, token)
}

export function updateMaterialApprovalRules(rules: MaterialApprovalRule[], token: string): Promise<MaterialApprovalRule[]> {
  return requestJson<MaterialApprovalRule[]>('/api/material-approval-rules', {
    method: 'PUT', body: JSON.stringify({ rules }),
  }, token)
}

export function saveMaterialCategory(category: MaterialCategory, token: string, creating = false): Promise<MaterialCategory> {
  const method = creating ? 'POST' : 'PUT'
  const path = creating ? '/api/material-categories' : `/api/material-categories/${encodeURIComponent(category.code)}`
  return requestJson<MaterialCategory>(path, { method, body: JSON.stringify({ ...category, expectedRowVersion: creating ? null : category.rowVersion }) }, token)
}

export function calibrateMaterialCategoryCounter(code: string, lastMaterialCode: string, token: string): Promise<MaterialCategory> {
  return requestJson<MaterialCategory>(`/api/material-categories/${encodeURIComponent(code)}/counter`, {
    method: 'PUT', body: JSON.stringify({ lastMaterialCode }),
  }, token)
}

export function listMaterialSyncTasks(token: string, ordinaryOnly = false): Promise<MaterialSyncTask[]> {
  return requestJson<MaterialSyncTask[]>(`/api/material-sync-tasks${ordinaryOnly ? '?ordinaryOnly=true' : ''}`, {}, token)
}

export function retryMaterialSyncTask(taskId: string, token: string): Promise<MaterialSyncTask> {
  return requestJson<MaterialSyncTask>(`/api/material-sync-tasks/${taskId}/retry`, { method: 'POST' }, token)
}

export function executeMaterialSyncTask(taskId: string, token: string, attributes?: string[]): Promise<MaterialSyncExecutionResult> {
  return requestJson<MaterialSyncExecutionResult>(`/api/material-sync-tasks/${taskId}/execute`, { method: 'POST', ...(attributes ? { body: JSON.stringify({ attributes }) } : {}) }, token)
}

export function createMaterialSyncBatch(taskIds: string[], token: string): Promise<MaterialSyncBatch> {
  return requestJson<MaterialSyncBatch>('/api/material-sync-batches', { method: 'POST', body: JSON.stringify({ taskIds }) }, token)
}

export function getMaterialSyncBatch(batchId: string, token: string): Promise<MaterialSyncBatch> {
  return requestJson<MaterialSyncBatch>(`/api/material-sync-batches/${batchId}`, {}, token)
}

export function listMaterialSyncBatches(token: string): Promise<MaterialSyncBatch[]> {
  return requestJson<MaterialSyncBatch[]>('/api/material-sync-batches', {}, token)
}

export function getU9MaterialIntegration(token: string): Promise<U9MaterialIntegrationSettings> {
  return requestJson<U9MaterialIntegrationSettings>('/api/u9-material-integration', {}, token)
}

export async function downloadU9MaterialDifferences(runId: string, token: string, signal: AbortSignal) {
  const response = await fetch(`${apiBase}/api/u9-material-full-sync/differences/${encodeURIComponent(runId)}`, {
    headers: authenticatedHeaders(token), cache: 'no-store', signal,
  })
  if (!response.ok) {
    const message = response.status === 403 ? '当前账号没有导出对账差异的权限。'
      : response.status === 401 ? '登录已失效，请重新登录。'
      : response.status === 409 ? '接口、分类范围或最近任务有变化，请刷新并重新对账后导出。'
      : '料品对账差异导出失败，请刷新后重试。'
    throw new PdmApiError(message, response.status)
  }
  const name = /filename\*=UTF-8''([^;]+)/i.exec(response.headers.get('content-disposition') ?? '')?.[1]
  const blob = await response.blob()
  if (!signal.aborted) await saveDownload(blob, name ? decodeURIComponent(name) : 'U9C_料品对账差异.xlsx', null)
}

export function getU9MaterialFullSyncStatus(token: string): Promise<U9MaterialFullSyncStatusResponse> {
  return requestJson<U9MaterialFullSyncStatusResponse>('/api/u9-material-full-sync/status', {}, token)
}

export function updateU9MaterialFullSyncSettings(settings: U9MaterialFullSyncStatusResponse['settings'], token: string): Promise<U9MaterialFullSyncStatusResponse['settings']> {
  return requestJson('/api/u9-material-full-sync/settings', { method: 'PUT', body: JSON.stringify(settings) }, token)
}

export function listMaterialInventory(filters: U9InventoryFilters, token: string, signal?: AbortSignal): Promise<U9InventoryPage> {
  const params = new URLSearchParams()
  if (filters.query?.trim()) params.set('query', filters.query.trim())
  if (filters.similarSpecification !== undefined) params.set('similarSpecification', filters.similarSpecification.trim())
  if (filters.materialCode?.trim()) params.set('materialCode', filters.materialCode.trim())
  if (filters.itemName?.trim()) params.set('itemName', filters.itemName.trim())
  if (filters.specification?.trim()) params.set('specification', filters.specification.trim())
  if (filters.brand?.trim()) params.set('brand', filters.brand.trim())
  if (filters.warehouse?.trim()) params.set('warehouse', filters.warehouse.trim())
  if (filters.projectCode?.trim()) params.set('projectCode', filters.projectCode.trim())
  if (filters.subproject?.trim()) params.set('subproject', filters.subproject.trim())
  params.set('positiveStockOnly', String(filters.positiveStockOnly ?? true))
  params.set('page', String(filters.page ?? 1))
  params.set('pageSize', String(filters.pageSize ?? 50))
  return requestJson<U9InventoryPage>(`/api/material-inventory?${params.toString()}`, { signal }, token)
}

export function refreshMaterialInventory(materialCode: string, token: string): Promise<U9InventoryPage> {
  return requestJson<U9InventoryPage>(`/api/material-inventory/${encodeURIComponent(materialCode)}/refresh`, { method: 'POST' }, token)
}

export function getU9InventorySyncStatus(token: string): Promise<U9InventorySyncStatusResponse> {
  return requestJson<U9InventorySyncStatusResponse>('/api/u9-inventory-sync/status', {}, token)
}

export function updateU9InventorySyncSettings(settings: Pick<U9InventorySyncSettings, 'autoSyncEnabled' | 'syncIntervalMinutes' | 'queryPath'>, token: string): Promise<U9InventorySyncSettings> {
  return requestJson<U9InventorySyncSettings>('/api/u9-inventory-sync/settings', { method: 'PUT', body: JSON.stringify(settings) }, token)
}

export function startU9InventoryFullSync(token: string): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/u9-inventory-sync/run', { method: 'POST' }, token)
}

export function getProjectProcurementTracking(projectId: string, token: string, signal?: AbortSignal): Promise<ProjectProcurementTrackingResult> {
  return requestJson<ProjectProcurementTrackingResult>(`/api/projects/${projectId}/procurement-tracking`, signal ? { signal } : {}, token)
}

export function readLiveProcurementList(projectId: string, token: string, materialCodes: string[], signal: AbortSignal) {
  return requestJson<ProjectProcurementTrackingResult>(`/api/projects/${projectId}/procurement-tracking/sync`, {
    method: 'POST', body: JSON.stringify({ materialCodes }), signal,
  }, token)
}

export function getManufacturingVersion(projectId: string, token: string, signal: AbortSignal) {
  return requestJson<{ manufacturingVersion?: string }>(`/api/projects/${projectId}/procurement-tracking?manufacturingVersionOnly=true`, { signal, cache: 'no-store' }, token)
}

export function saveProcurementReturn(projectId: string, input: import('./types').ProcurementReturnInput, token: string) {
  return requestJson<void>(`/api/projects/${projectId}/procurement-tracking/returns`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function readProcurementFiles(projectId: string, materialCode: string, token: string): Promise<import('./bomFiles').BomFileReference[]> {
  return requestJson(`/api/projects/${projectId}/procurement-files?materialCode=${encodeURIComponent(materialCode)}`, {}, token)
}

export async function readProcurementFileBlob(projectId: string, materialCode: string, fileId: string, token: string, preview = false): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/projects/${projectId}/procurement-files/${fileId}/file?materialCode=${encodeURIComponent(materialCode)}&preview=${preview}`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError(`采购件图纸附件读取失败（${response.status}），请刷新后重试。`, response.status)
  return response.blob()
}

export function getU9ProcurementSyncStatus(token: string): Promise<U9ProcurementSyncStatusResponse> {
  return requestJson<U9ProcurementSyncStatusResponse>('/api/u9-procurement-sync/status', {}, token)
}

export function updateU9ProcurementSyncSettings(settings: Pick<U9ProcurementSyncSettings, 'autoSyncEnabled' | 'syncIntervalMinutes' | 'queryPath'>, token: string): Promise<U9ProcurementSyncSettings> {
  return requestJson<U9ProcurementSyncSettings>('/api/u9-procurement-sync/settings', { method: 'PUT', body: JSON.stringify(settings) }, token)
}

export function startU9ProcurementFullSync(token: string, mode = '', projectCode = '', runId = ''): Promise<{ message: string }> {
  const query = new URLSearchParams({ mode, projectCode, runId })
  return requestJson<{ message: string }>(`/api/u9-procurement-sync/run?${query}`, { method: 'POST' }, token)
}

export function startU9MaterialFullSync(token: string): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/u9-material-full-sync/run', { method: 'POST' }, token)
}

export function synchronizeU9MaterialCodes(materialCodes: string[], token: string) {
  return requestJson<U9MaterialCodeSyncRow[]>('/api/u9-material-full-sync/by-code', { method: 'POST', body: JSON.stringify({ materialCodes }) }, token)
}

export function classifyU9Material(id: string, kind: MaterialKind, expectedRowVersion: number, token: string) {
  return requestJson<PdmMaterial>(`/api/materials/${id}/classify-u9`, { method: 'POST', body: JSON.stringify({ kind, expectedRowVersion }) }, token)
}

export function updateU9MaterialIntegration(input: UpdateU9MaterialIntegrationInput, token: string): Promise<U9MaterialIntegrationSettings> {
  return requestJson<U9MaterialIntegrationSettings>('/api/u9-material-integration', { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function testU9MaterialIntegration(token: string): Promise<U9ConnectionTestResult> {
  return requestJson<U9ConnectionTestResult>('/api/u9-material-integration/test', { method: 'POST' }, token)
}

export function queryU9Material(materialCode: string, token: string): Promise<U9ItemQueryResult> {
  return requestJson<U9ItemQueryResult>(`/api/u9-material-query/${encodeURIComponent(materialCode)}`, {}, token)
}

export function queryU9Bom(input: U9BomQueryInput, token: string): Promise<U9BomQueryExecution> {
  return requestJson<U9BomQueryExecution>('/api/u9-boms/query', {
    method: 'POST', body: JSON.stringify(input),
  }, token)
}

export function previewU9BomWrite(input: U9BomWriteInput, token: string): Promise<U9BomWritePreview> {
  return requestJson<U9BomWritePreview>('/api/u9-boms/write-preview', {
    method: 'POST', body: JSON.stringify(input),
  }, token)
}

export function executeU9BomWrite(input: U9BomWriteInput, requestSha256: string, confirmation: string, token: string): Promise<U9BomWriteExecution> {
  return requestJson<U9BomWriteExecution>('/api/u9-boms/write-execute', {
    method: 'POST', body: JSON.stringify({ command: input, requestSha256, confirmation }),
  }, token)
}

export function previewProjectBomU9Sync(projectId: string, kind: BomHeaderKind, token: string): Promise<ProjectBomU9SyncPreview> {
  return requestJson<ProjectBomU9SyncPreview>(`/api/projects/${projectId}/bom-headers/${kind}/u9-preview`, { method: 'POST' }, token)
}

export function executeProjectBomU9Sync(projectId: string, kind: BomHeaderKind, requestSha256: string, confirmation: string, token: string): Promise<ProjectBomU9SyncExecution> {
  return requestJson<ProjectBomU9SyncExecution>(`/api/projects/${projectId}/bom-headers/${kind}/u9-execute`, {
    method: 'POST', body: JSON.stringify({ requestSha256, confirmation }),
  }, token)
}

export function continueProjectBomU9Automation(projectId: string, token: string): Promise<ApprovalU9AutomationResult> {
  return requestJson<ApprovalU9AutomationResult>(`/api/material-code/projects/${projectId}/u9-continue`, { method: 'POST' }, token)
}

export function previewU9MaterialSample(categoryCodes: string[], limitPerCategory: number, token: string): Promise<U9MaterialSamplePreview> {
  return requestJson<U9MaterialSamplePreview>('/api/u9-material-sample/preview', {
    method: 'POST', body: JSON.stringify({ categoryCodes, limitPerCategory }),
  }, token)
}

export function importU9MaterialSample(categoryCodes: string[], limitPerCategory: number, token: string): Promise<U9MaterialSampleImportResult> {
  return requestJson<U9MaterialSampleImportResult>('/api/u9-material-sample/import', {
    method: 'POST', body: JSON.stringify({ categoryCodes, limitPerCategory }),
  }, token)
}

export function listDocumentVersions(documentId: string, token: string): Promise<DocumentVersionSummary[]> {
  return requestJson<DocumentVersionSummary[]>(`/api/documents/${documentId}/versions`, {}, token)
}

export async function decideReleaseDrawing(packageId: string, input: { documentId: string; token: string; status: string; comment: string; emergencyReason?: string; approvalTaskId?: string; roundId?: string; businessNote?: string }, token: string, emergency = false) {
  return mapReleasePackage(await requestJson<ApiReleasePackage>(`/api/release-packages/${packageId}/drawing-review${emergency ? '/emergency' : ''}`, { method: 'POST', body: JSON.stringify(input) }, token))
}
export async function generateReleaseDrawingPreview(packageId: string, documentId: string, token: string) {
  return mapReleasePackage(await requestJson<ApiReleasePackage>(`/api/release-packages/${packageId}/drawing-review/${documentId}/preview`, { method: 'POST' }, token))
}
export async function readReleaseDrawingPreview(packageId: string, documentId: string, token: string): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/release-packages/${packageId}/drawing-review/${documentId}/preview`, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError(response.status === 403 ? '当前账号没有查看此审批图纸的权限。' : '此版本的PDF预览尚未就绪，可生成审核预览后重试。', response.status)
  return response.blob()
}

export async function readElectricalApprovalDrawing(taskId: string, versionId: string, token: string) {
  const response = await fetch(`${apiBase}/api/electrical-approval-tasks/${taskId}/drawings/${versionId}`, {
    headers: authenticatedHeaders(token), cache: 'no-store',
  })
  if (!response.ok) throw new PdmApiError('无法读取本次审批的图纸，请刷新审批后重试。', response.status)
  return response.blob()
}

export async function downloadElectricalApprovalDrawing(taskId: string, versionId: string, fileName: string, token: string) {
  await downloadGeneratedFile(await readElectricalApprovalDrawing(taskId, versionId, token), fileName)
}

export async function readDocumentPreviewFile(documentId: string, versionId: string, token: string, download = false): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/documents/${documentId}/versions/${versionId}/preview${download ? '?download=true' : ''}`, {
    headers: authenticatedHeaders(token),
    cache: 'no-store',
  })
  if (!response.ok) throw new PdmApiError(response.status === 404 ? '该版本尚未生成网页预览文件。' : `预览文件读取失败（${response.status}）`, response.status)
  return response.blob()
}


export type DownloadProgress = (received: number, total: number) => void
async function receiveDownload(response: Response, progress: DownloadProgress): Promise<Blob> {
  const total = Number(response.headers.get('Content-Length')) || 0
  progress(0, total)
  if (!response.body) { const blob = await response.blob(); progress(blob.size, blob.size); return blob }
  const reader = response.body.getReader()
  const chunks: Uint8Array<ArrayBuffer>[] = []
  let received = 0
  while (true) {
    const { done, value } = await reader.read()
    if (done) break
    chunks.push(new Uint8Array(value))
    received += value.byteLength
    progress(received, total)
  }
  return new Blob(chunks, { type: response.headers.get('Content-Type') || 'application/octet-stream' })
}
async function chooseDownloadFile(fileName: string) {
  const picker = (window as Window & { showSaveFilePicker?: (options: { suggestedName: string }) => Promise<{ createWritable: () => Promise<{ write: (blob: Blob) => Promise<void>; close: () => Promise<void> }> }> }).showSaveFilePicker
  if (!picker) return null
  return picker.call(window, { suggestedName: fileName })
}
async function saveDownload(blob: Blob, fileName: string, handle: Awaited<ReturnType<typeof chooseDownloadFile>>) {
  if (handle) { const writer = await handle.createWritable(); await writer.write(blob); await writer.close(); return }
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = fileName
  anchor.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 60000)
}

export async function downloadGeneratedFile(blob: Blob, fileName: string): Promise<void> {
  await saveDownload(blob, fileName, await chooseDownloadFile(fileName))
}

export async function fetchCalculatorReportPdf(
  report: CalculatorReportType,
  root: HTMLElement,
  token: string,
  signal: AbortSignal,
): Promise<Blob> {
  const headers = authenticatedHeaders(token)
  headers.set('Content-Type', 'application/json')
  headers.set('Accept', 'application/pdf')
  const body = JSON.stringify({ markup: new XMLSerializer().serializeToString(root) })
  let response: Response
  try {
    response = await fetch(`${apiBase}/api/design-tools/${report}/print`, { method: 'POST', headers, body, signal, cache: 'no-store' })
  } catch {
    throw new PdmApiError('无法连接报告导出服务，请检查网络连接后重试。', 0)
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null) as { detail?: string; message?: string } | null
    const message = problem?.detail || problem?.message
    if (message && /[\u3400-\u9fff]/.test(message)) throw new PdmApiError(message, response.status)
    if (response.status === 401) throw new PdmApiError('登录已过期，请重新登录。', 401)
    if (response.status === 403) throw new PdmApiError('当前账号没有导出此报告的权限。', 403)
    throw new PdmApiError('报告导出失败，请稍后重试。', response.status)
  }
  if (!response.headers.get('Content-Type')?.toLowerCase().startsWith('application/pdf')) {
    throw new PdmApiError('报告导出服务未返回 PDF，请刷新页面后重试。', response.status)
  }
  return response.blob()
}

export async function downloadDocumentPreviewFile(documentId: string, versionId: string, fileName: string, token: string, progress?: DownloadProgress): Promise<void> {
  if (progress) {
    const handle = await chooseDownloadFile(fileName)
    const response = await fetch(`${apiBase}/api/documents/${documentId}/versions/${versionId}/preview?download=true`, { headers: authenticatedHeaders(token), cache: 'no-store' })
    if (!response.ok) throw new PdmApiError(`图纸下载失败（${response.status}），请稍后重试。`, response.status)
    await saveDownload(await receiveDownload(response, progress), fileName, handle)
    return
  }
  const blob = await readDocumentPreviewFile(documentId, versionId, token, true)
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = fileName
  anchor.click()
  URL.revokeObjectURL(url)
}

function productionDrawingQuery(item: ProductionDrawingItem) {
  const query = new URLSearchParams({ releasePackageId: item.releasePackageId })
  if (item.deliveryId) query.set('deliveryId', item.deliveryId)
  if (!item.isCurrent) query.set('historyConfirmed', 'true')
  return query
}

export async function readProductionDrawingPreview(item: ProductionDrawingItem, token: string): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/production-drawings/${item.documentId}/versions/${item.versionId}/preview?${productionDrawingQuery(item)}`, {
    headers: authenticatedHeaders(token), cache: 'no-store',
  })
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { detail?: string; message?: string } | null
    throw new PdmApiError(body?.detail || body?.message || '正式图纸预览读取失败，请刷新后重试。', response.status)
  }
  return response.blob()
}

export async function downloadProductionDrawingFile(item: ProductionDrawingItem, format: 'Pdf' | 'Step', token: string,
  progress?: DownloadProgress, model?: { documentId: string; versionId?: string | null; drawingNumber: string }): Promise<void> {
  const query = productionDrawingQuery(item)
  if (format === 'Step') {
    if (!model?.versionId) throw new Error('该图纸没有可用的同包正式 STEP。')
    query.set('modelDocumentId', model.documentId)
    query.set('modelVersionId', model.versionId)
  }
  const fileName = `${item.isCurrent ? '' : '历史版-' + item.revision + '-'}${format === 'Step' ? model!.drawingNumber : item.drawingNumber}.${format === 'Step' ? 'step' : 'pdf'}`
  const handle = await chooseDownloadFile(fileName)
  const response = await fetch(`${apiBase}/api/production-drawings/${item.documentId}/versions/${item.versionId}/preview?${query}`,
    { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { detail?: string; message?: string } | null
    throw new PdmApiError(body?.detail || body?.message || `生产图纸下载失败（${response.status}），请刷新后重试。`, response.status)
  }
  await saveDownload(await receiveDownload(response, progress ?? (() => {})), fileName, handle)
}

export function compareDocumentVersions(documentId: string, left: string, right: string, token: string): Promise<DocumentVersionComparison> {
  return requestJson<DocumentVersionComparison>(`/api/documents/${documentId}/versions/compare?left=${encodeURIComponent(left)}&right=${encodeURIComponent(right)}`, {}, token)
}

export interface RestoreDocumentVersionInput {
  changeNote: string
  operationId: string
  expectedVersionId: string
  checkoutSessionId?: string | null
}

export function restoreDocumentVersion(documentId: string, versionId: string, input: RestoreDocumentVersionInput, token: string): Promise<unknown> {
  return requestJson(`/api/documents/${documentId}/versions/${versionId}/restore`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export async function readDocumentVersionFile(documentId: string, versionId: string, token: string, download: boolean): Promise<Blob> {
  const response = await fetch(`${apiBase}/api/documents/${documentId}/versions/${versionId}/file?download=${download}`, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError(`历史版本文件读取失败（${response.status}）`, response.status)
  return response.blob()
}

export async function checkHealth(signal?: AbortSignal): Promise<boolean> {
  try {
    const response = await fetch(`${apiBase}/health`, { signal })
    return response.ok
  } catch {
    return false
  }
}

export function login(username: string, password: string, newPassword?: string): Promise<AuthSession> {
  return requestJson<AuthSession>('/api/auth/login', {
    method: 'POST',
    body: JSON.stringify({ username: username.trim(), password, newPassword, clientInstanceId: browserLoginInstance(), clientType: window.chrome?.webview ? 'desktop' : 'web' }),
  })
}

export const readDingTalkOfficeBootstrap = (companyId?: string) => requestJson<{ enabled: boolean; companyId: string; corpId: string; appKey: string }>(`/api/integrations/dingtalk/office/bootstrap${companyId ? `?companyId=${encodeURIComponent(companyId)}` : ''}`)
export const readMobileOfficeLayout = (token: string) => requestJson<import('./mobileOfficeLayout').MobileOfficeLayoutView>('/api/settings/dingtalk/office-layout', { cache: 'no-store' }, token)
export const saveMobileOfficeLayoutDraft = (layout: import('./mobileOfficeLayout').MobileOfficeLayout, expectedRowVersion: number, token: string) => requestJson<import('./mobileOfficeLayout').MobileOfficeLayoutView>('/api/settings/dingtalk/office-layout/draft', { method: 'PUT', body: JSON.stringify({ layout, expectedRowVersion }) }, token)
export const publishMobileOfficeLayout = (expectedRowVersion: number, token: string) => requestJson<import('./mobileOfficeLayout').MobileOfficeLayoutView>('/api/settings/dingtalk/office-layout/publish', { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
export const rollbackMobileOfficeLayout = (version: number, expectedRowVersion: number, token: string) => requestJson<import('./mobileOfficeLayout').MobileOfficeLayoutView>('/api/settings/dingtalk/office-layout/rollback', { method: 'POST', body: JSON.stringify({ version, expectedRowVersion }) }, token)
export const readPublishedMobileOfficeLayout = (token: string) => requestJson<import('./mobileOfficeLayout').PublishedMobileOfficeLayout>('/api/integrations/dingtalk/office/layout', { cache: 'no-store' }, token, 10000, '移动端布局读取超时，请检查网络后重试。')
export const loginDingTalkOffice = (companyId: string, code: string) => requestJson<AuthSession>('/api/integrations/dingtalk/office/login', {
  method: 'POST', body: JSON.stringify({ companyId, code, clientInstanceId: browserLoginInstance() }),
})
export const readDingTalkEmployees = (token: string) => requestJson<import('./dingtalk').DingTalkEmployees>('/api/settings/dingtalk/employees', {}, token)
export const saveDingTalkEmployees = (bindings: import('./dingtalk').DingTalkEmployeeBinding[], expectedRowVersion: number, token: string) => requestJson<import('./dingtalk').DingTalkEmployees>('/api/settings/dingtalk/employees', { method: 'PUT', body: JSON.stringify({ bindings, expectedRowVersion }) }, token)

export function resumeSession(resumeToken: string, desktopHandoff = false): Promise<AuthSession> {
  return requestJson<AuthSession>('/api/auth/resume', {
    method: 'POST',
    body: JSON.stringify({ resumeToken, clientInstanceId: browserLoginInstance(), desktopHandoff, clientType: window.chrome?.webview ? 'desktop' : 'web' }),
  })
}

function browserLoginInstance(): string {
  const key = 'upton-plm-browser-instance'
  let id = window.localStorage.getItem(key)
  if (!id) {
    // 内网 HTTP 不能依赖仅安全上下文提供的 crypto.randomUUID。
    id = window.localStorage.getItem(legacyPlmKey(key)) ?? 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, c => {
      const n = Math.floor(Math.random() * 16)
      return (c === 'x' ? n : (n & 3) | 8).toString(16)
    })
    window.localStorage.setItem(key, id)
  }
  return id
}

export function heartbeatSession(token: string): Promise<boolean> {
  return requestJson('/api/auth/heartbeat', { method: 'POST' }, token)
}

export function logoutSession(token: string): Promise<boolean> {
  return requestJson('/api/auth/logout', { method: 'POST' }, token)
}

export interface LoginSecurityPolicy {
  singleSessionEnabled: boolean
  deviceBindingEnabled: boolean
  version: string
}
export interface LoginSecurityDevice {
  id: string; machine: string; mac: string; approved: boolean
  requestedAt: string; approvedAt?: string; lastSeenAt: string
}
export interface LoginSecuritySession {
  id: string; type: string; machine: string; version: string; revoked: boolean
  createdAt: string; lastSeenAt: string
}
export interface LoginSecurityDirectory {
  policy: LoginSecurityPolicy
  canEditPolicy: boolean
  users: Array<{ username: string; devices: LoginSecurityDevice[]; sessions: LoginSecuritySession[] }>
}
export function getLoginSecurity(token: string): Promise<LoginSecurityDirectory> {
  return requestJson('/api/login-security', {}, token)
}
export function saveLoginSecurityPolicy(input: Pick<LoginSecurityPolicy, 'singleSessionEnabled' | 'deviceBindingEnabled'>, token: string): Promise<LoginSecurityPolicy> {
  return requestJson('/api/login-security/policy', { method: 'PUT', body: JSON.stringify(input) }, token)
}
export function approveLoginDevice(username: string, id: string, approved: boolean, token: string): Promise<boolean> {
  return requestJson(`/api/login-security/users/${encodeURIComponent(username)}/devices/${encodeURIComponent(id)}`, { method: 'PUT', body: JSON.stringify({ approved }) }, token)
}
export function revokeLoginSession(username: string, id: string, token: string): Promise<boolean> {
  return requestJson(`/api/login-security/users/${encodeURIComponent(username)}/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' }, token)
}

export function requestPasswordReset(username: string, displayName: string): Promise<boolean> {
  return requestJson('/api/auth/password-reset-request', { method: 'POST', body: JSON.stringify({ username: username.trim(), displayName: displayName.trim() }) })
}

export function getMyProfile(token: string): Promise<PdmUserProfile> {
  return requestJson('/api/auth/me', {}, token)
}

export function updateMyProfile(profile: Pick<PdmUserProfile, 'landline' | 'mobilePhone' | 'email' | 'gender' | 'nickname'> & { theme?: string }, token: string): Promise<PdmUserProfile> {
  return requestJson('/api/auth/profile', { method: 'PUT', body: JSON.stringify(profile) }, token)
}

export function changeMyPassword(currentPassword: string, password: string, token: string): Promise<AuthSession> {
  return requestJson('/api/auth/password', { method: 'PUT', body: JSON.stringify({ currentPassword, password }) }, token)
}

export function listPasswordResetTasks(token: string): Promise<PasswordResetTask[]> {
  return requestJson('/api/password-reset-requests', {}, token)
}

export function resetRequestedPassword(taskId: string, token: string): Promise<boolean> {
  return requestJson(`/api/password-reset-requests/${taskId}/reset`, { method: 'PUT' }, token)
}

export async function listProjects(token: string): Promise<ProjectSummary[]> {
  const projects = await requestJson<ApiProject[]>('/api/projects', {}, token)
  return projects.map(mapProject)
}

export async function downloadProjectDetails(mainProjectIds: string[], token: string): Promise<void> {
  const headers = authenticatedHeaders(token)
  headers.set('Content-Type', 'application/json')
  const response = await fetch(`${apiBase}/api/projects/details/export`, {
    method: 'POST', headers, body: JSON.stringify({ mainProjectIds }), cache: 'no-store',
  })
  if (!response.ok) {
    const message = response.status === 403 ? '所选主项目的导出权限已变化，请刷新项目列表后重新选择。'
      : response.status === 401 ? '登录已失效，请重新登录后导出。'
      : '项目明细导出失败，请刷新后重试。'
    throw new PdmApiError(message, response.status)
  }
  const encodedName = /filename\*=UTF-8''([^;]+)/i.exec(response.headers.get('content-disposition') ?? '')?.[1]
  await saveDownload(await response.blob(), encodedName ? decodeURIComponent(encodedName) : '项目明细.xlsx', null)
}

export function importHistoricalProjects(organizationId: string, file: File, preview: boolean, token: string, signal?: AbortSignal) {
  const query = new URLSearchParams({ organizationId, preview: String(preview) })
  const body = new FormData()
  body.set('file', file)
  return requestJson<import('./types').HistoricalProjectImportResult>('/api/projects/history/import?' + query, {
    method: 'POST', body, signal,
  }, token)
}

export function getProjectNumberingOptions(token: string): Promise<ProjectNumberingOptions> {
  return requestJson('/api/project-numbering/options', {}, token)
}

export function listCustomers(token: string): Promise<PdmCustomer[]> {
  return requestJson('/api/customers', {}, token)
}

export function getCrmIntegrationSettings(token: string): Promise<CrmIntegrationSettings> {
  return requestJson('/api/crm-integration', {}, token)
}

export function updateCrmIntegrationSettings(input: UpdateCrmIntegrationInput, token: string): Promise<CrmIntegrationSettings> {
  return requestJson('/api/crm-integration', { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function testCrmIntegration(token: string): Promise<CrmConnectionTestResult> {
  return requestJson('/api/crm-integration/test', { method: 'POST' }, token)
}

export function syncCrmCustomers(token: string): Promise<CrmCustomerSyncResult> {
  return requestJson('/api/crm-integration/sync', { method: 'POST' }, token)
}

export function readUserManagementAccess(token: string, companyId: string, signal: AbortSignal, rolesOnly = false) {
  const query = new URLSearchParams({ companyId })
  if (rolesOnly) query.set('rolesOnly', 'true')
  return requestJson<import('./types').UserManagementAccess>(`/api/users/management-access?${query}`, { signal }, token, 15000, '账号维护权限读取超时，请重试。')
}

export function setCompanyPasswordChangeSchedule(token: string, companyId: string, enabled: boolean, expectedVersion: number) {
  return requestJson<import('./types').CompanyPasswordChangeSchedule>('/api/users/password-change-schedule', {
    method: 'PUT',
    body: JSON.stringify({ companyId, enabled, expectedVersion }),
  }, token, 15000, '改密要求保存超时，请刷新后核对。')
}

export function listUserAccountOperations(token: string, checkDeleteReferences: boolean, signal: AbortSignal, username?: string): Promise<import('./types').ManagedPdmUser[]> {
  const path = checkDeleteReferences ? '/api/users?includeAccountOperations=true' : '/api/users?includeAccountOperations=true&checkDeleteReferences=false'
  return requestJson(username ? `${path}&deletionUsername=${encodeURIComponent(username)}` : path,
    { signal }, token, checkDeleteReferences ? 65_000 : 15_000, '请求超时，请重新打开用户设置后重试。')
}

export function createUser(input: SavePdmUserInput, token: string): Promise<PdmUser> {
  return requestJson('/api/users', {
    method: 'POST', body: JSON.stringify(input),
  }, token)
}

export function updateUser(input: SavePdmUserInput, token: string): Promise<PdmUser> {
  return requestJson(`/api/users/${encodeURIComponent(input.username)}`, {
    method: 'PUT', body: JSON.stringify({ displayName: input.displayName, role: input.role, roles: input.roles, isActive: input.isActive, companyId: input.companyId, crossCompanyView: input.crossCompanyView, accessibleCompanyIds: input.accessibleCompanyIds }),
  }, token)
}

export function resetUserPassword(username: string, token: string): Promise<PdmUser> {
  return requestJson(`/api/users/${encodeURIComponent(username)}/reset-password`, { method: 'PUT' }, token)
}

export function deactivateUser(username: string, token: string): Promise<PdmUser> {
  return requestJson(`/api/users/${encodeURIComponent(username)}/deactivate`, { method: 'PUT' }, token)
}

export function deleteUser(username: string, token: string, detachUnitIds: string[] = []): Promise<void> {
  const query = new URLSearchParams(detachUnitIds.map(id => ['detachUnitIds', id]))
  return requestJson(`/api/users/${encodeURIComponent(username)}${query.size ? `?${query}` : ''}`, { method: 'DELETE' }, token)
}

export async function getOrganizationDirectory(token: string, signal?: AbortSignal): Promise<OrganizationDirectory> {
  const directory = await requestJson<Omit<OrganizationDirectory, 'units'> & { units: Array<Omit<OrganizationUnit, 'kind'> & { kind: string | number }> }>('/api/organization-directory', signal ? { signal } : {}, token)
  return { ...directory, units: directory.units.map(mapOrganizationUnit) }
}

export function getRolePermissionDirectory(token: string): Promise<RolePermissionDirectory> {
  return requestJson('/api/role-permissions', {}, token)
}

export function getProjectPermissionSettings(token: string): Promise<import('./types').ProjectPermissionSettings> {
  return requestJson('/api/project-permissions', {}, token)
}

export function getProjectPositionMembers(projectId: string, token: string): Promise<{ positions: import('./types').ProjectPositionDefinition[]; members: Record<string, string[]> }> {
  return requestJson(`/api/projects/${projectId}/position-members`, {}, token)
}

export function updateProjectPositionMembers(projectId: string, members: Record<string, string[]>, token: string): Promise<ProjectSummary> {
  return requestJson(`/api/projects/${projectId}/position-members`, { method: 'PUT', body: JSON.stringify({ members }) }, token)
}

export function updateProjectPermissionSettings(settings: import('./types').ProjectPermissionSettings, token: string): Promise<import('./types').ProjectPermissionSettings> {
  return requestJson('/api/project-permissions', { method: 'PUT', body: JSON.stringify(settings) }, token)
}

export function updateRolePermissions(role: string, permissions: string[], token: string): Promise<RolePermissionDirectory> {
  return requestJson(`/api/role-permissions/${encodeURIComponent(role)}`, {
    method: 'PUT', body: JSON.stringify({ permissions, schemaVersion: 3 }),
  }, token)
}

export function createRole(input: CreateRoleInput, token: string): Promise<RolePermissionDirectory> {
  return requestJson('/api/role-permissions', { method: 'POST', body: JSON.stringify(input) }, token)
}

export function deleteRole(role: string, token: string): Promise<RolePermissionDirectory> {
  return requestJson(`/api/role-permissions/${encodeURIComponent(role)}`, { method: 'DELETE' }, token)
}

export function saveProjectOrganization(input: SaveProjectOrganizationInput, token: string): Promise<ProjectOrganization> {
  return requestJson(input.id ? `/api/organizations/${input.id}` : '/api/organizations', {
    method: input.id ? 'PUT' : 'POST', body: JSON.stringify(input),
  }, token)
}

export async function saveOrganizationUnit(input: SaveOrganizationUnitInput, token: string): Promise<OrganizationUnit> {
  const kind = ({ BusinessDivision: 0, Department: 1, Team: 2 } as const)[input.kind]
  const saved = await requestJson<Omit<OrganizationUnit, 'kind'> & { kind: string | number }>(input.id ? `/api/organization-units/${input.id}` : '/api/organization-units', {
    method: input.id ? 'PUT' : 'POST', body: JSON.stringify({ ...input, parentUnitId: input.parentUnitId || null, kind }),
  }, token)
  return mapOrganizationUnit(saved)
}

function mapOrganizationUnit(unit: Omit<OrganizationUnit, 'kind'> & { kind: string | number }): OrganizationUnit {
  return { ...unit, kind: typeof unit.kind === 'string' ? unit.kind as OrganizationUnit['kind'] : ['BusinessDivision', 'Department', 'Team'][unit.kind] as OrganizationUnit['kind'] }
}

export function listCompanyBusinessDetails(token: string) {
  return requestJson<import('./companyBusinessDetails').CompanyBusinessDetailsStatus[]>('/api/organizations/business-details', {}, token)
}

export function readCompanyBusinessDetails(companyId: string, kind: import('./companyBusinessDetails').CompanyBusinessDetailsKind, token: string) {
  return requestJson<import('./companyBusinessDetails').CompanyBusinessDetails>(`/api/organizations/${companyId}/business-details/${kind}`, {}, token)
}

export function saveCompanyBusinessDetails(companyId: string, kind: import('./companyBusinessDetails').CompanyBusinessDetailsKind, input: import('./companyBusinessDetails').CompanyBusinessDetails, token: string) {
  return requestJson<import('./companyBusinessDetails').CompanyBusinessDetails>(`/api/organizations/${companyId}/business-details/${kind}`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function updateOrganizationMemberships(username: string, unitIds: string[], primaryUnitId: string | null, token: string): Promise<OrganizationDirectory> {
  return requestJson(`/api/organization-users/${encodeURIComponent(username)}/memberships`, {
    method: 'PUT', body: JSON.stringify({ unitIds, primaryUnitId }),
  }, token)
}

export function updateOrganizationUnitManagers(unitId: string, primaryManager: string, collaborativeManagers: string[], token: string): Promise<OrganizationDirectory> {
  return requestJson(`/api/organization-units/${unitId}/managers`, {
    method: 'PUT', body: JSON.stringify({ primaryManager, collaborativeManagers }),
  }, token)
}

export async function updateProjectExecutionUnit(projectId: string, executionUnitId: string, token: string): Promise<ProjectSummary> {
  return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/execution-unit`, { method: 'PUT', body: JSON.stringify({ executionUnitId }) }, token))
}

export async function updateProject(projectId: string, input: UpdateProjectInput, token: string): Promise<ProjectSummary> {
  return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/details`, { method: 'PUT', body: JSON.stringify(input) }, token))
}

export async function updateMainProjectStaffing(projectId: string, input: MainProjectStaffingUpdate, token: string): Promise<ProjectSummary> {
  if (input === 'claim-self')
    return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/staffing/claim`, { method: 'POST' }, token))
  return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/staffing`, { method: 'PUT', body: JSON.stringify(input) }, token))
}

export async function updateChildProjectDesigners(projectId: string, designers: string[], token: string): Promise<ProjectSummary> {
  return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/designers`, { method: 'PUT', body: JSON.stringify({ designers }) }, token))
}

export async function updateProjectPhaseOwners(projectId: string, phaseOwners: import('./types').ProjectPhaseOwners, token: string, scope?: import('./types').ProjectPhaseOwnerUpdateScope): Promise<ProjectSummary> {
  const selected = scope === 'selected'
  const url = `/api/projects/${projectId}/phase-owners${scope && !selected ? '/' + encodeURIComponent(scope) : ''}`
  return mapProject(await requestJson<ApiProject>(url, { method: selected ? 'PATCH' : 'PUT', body: JSON.stringify({ phaseOwners }) }, token))
}

export async function updateChildProjectManager(projectId: string, projectManager: string, token: string): Promise<ProjectSummary> {
  return mapProject(await requestJson<ApiProject>(`/api/projects/${projectId}/manager`, { method: 'PUT', body: JSON.stringify({ projectManager }) }, token))
}

export function getSystemSettings(token: string): Promise<PdmSystemSettings> {
  return requestJson('/api/system-settings', {}, token)
}

export const readServerStorage = (token: string) => requestJson<import('./serverStorage').ServerStorageView>('/api/system-settings/storage', {}, token)
export const saveServerStorage = (settings: import('./serverStorage').ServerStorageSettings, token: string) =>
  requestJson<import('./serverStorage').ServerStorageView>('/api/system-settings/storage', { method: 'PUT', body: JSON.stringify(settings) }, token)
export const readStorageBackupPlan = (token: string) => requestJson<import('./serverStorage').StorageBackupPlan>('/api/system-settings/storage/backup-plan', {}, token)

export function getBomValidationRules(token: string): Promise<BomValidationRules> {
  return requestJson('/api/bom-validation-rules', {}, token)
}

export function updateSystemSettings(settings: PdmSystemSettings, token: string): Promise<PdmSystemSettings> {
  return requestJson('/api/system-settings', { method: 'PUT', body: JSON.stringify(settings) }, token)
}

const previewServersPath = '/api/system-settings/preview-servers'

export interface PreviewEnrollment { id: string; name: string; agentUrl: string; agentId: string; seen: string }

export function listPreviewEnrollments(token: string, signal: AbortSignal): Promise<{ company: string; requests: PreviewEnrollment[] }> {
  return requestJson(previewServersPath + '/requests', { signal }, token)
}

export function decidePreviewEnrollment(token: string, id: string, approve: boolean) {
  return requestJson(previewServersPath + '/requests/' + encodeURIComponent(id) + '?approve=' + approve, { method: 'POST' }, token)
}

export function listPreviewServers(token: string): Promise<PreviewServer[]> {
  return requestJson(previewServersPath, {}, token)
}

export function getPreviewServerStatuses(token: string, signal: AbortSignal): Promise<PreviewServerStatus[]> {
  return requestJson(previewServersPath + '/status', { signal }, token, 15_000, '获取转图服务器连接状态超时。')
}

export function savePreviewServer(server: PreviewServerInput, token: string): Promise<PreviewServer> {
  return requestJson(previewServersPath, {
    method: server.originalUrl ? 'PUT' : 'POST',
    body: JSON.stringify(server),
  }, token)
}

export function removePreviewServer(agentUrl: string, token: string): Promise<void> {
  return requestJson(previewServersPath + '?agentUrl=' + encodeURIComponent(agentUrl), { method: 'DELETE' }, token)
}

export function testPreviewServer(agentUrl: string, token: string): Promise<PreviewAgentProbeResult> {
  return requestJson(previewServersPath + '/test', {
    method: 'POST',
    body: JSON.stringify({ agentUrl }),
  }, token)
}

export function listEquipmentTypes(token: string): Promise<EquipmentTypeDefinition[]> {
  return requestJson('/api/system-settings/equipment-types', {}, token)
}

export function saveEquipmentType(input: EquipmentTypeDefinition, token: string): Promise<EquipmentTypeDefinition> {
  return requestJson(`/api/system-settings/equipment-types/${input.code}`, {
    method: 'PUT',
    body: JSON.stringify({ name: input.name, isActive: input.isActive !== false }),
  }, token)
}

export function setEquipmentTypesActive(codes: number[], isActive: boolean, token: string): Promise<EquipmentTypeDefinition[]> {
  return requestJson('/api/system-settings/equipment-types/active-status', {
    method: 'PUT',
    body: JSON.stringify({ codes, isActive }),
  }, token)
}

export function updateOrganizationCounters(organizationId: string, currentProjectSequence: number, currentSerialSequence: number, token: string): Promise<ProjectNumberingOptions> {
  return requestJson(`/api/project-numbering/organizations/${organizationId}/counters`, {
    method: 'PUT',
    body: JSON.stringify({ currentProjectSequence, currentSerialSequence }),
  }, token)
}

export async function createProject(input: CreateProjectInput, token: string): Promise<ProjectSummary> {
  const project = await requestJson<ApiProject>('/api/projects', {
    method: 'POST',
    body: JSON.stringify(input),
  }, token)
  return mapProject(project)
}

export async function createSubproject(parentProjectId: string, items: CreateSubprojectInput[], token: string): Promise<ProjectSummary[]> {
  const projects = await requestJson<ApiProject[]>(`/api/projects/${parentProjectId}/children`, {
    method: 'POST',
    body: JSON.stringify({ items }),
  }, token)
  return projects.map(mapProject)
}

export async function previewChildProjectCodes(
  scope: { parentProjectId: string } | { organizationId: string; projectTypeCode: string },
  childCount: number,
  token: string,
  signal: AbortSignal,
): Promise<string[]> {
  const parameters = new URLSearchParams({ childCount: String(childCount) })
  let path = '/api/projects/numbering/preview'
  if ('parentProjectId' in scope) {
    path = `/api/projects/${scope.parentProjectId}/children/numbering/preview`
  } else {
    parameters.set('organizationId', scope.organizationId)
    parameters.set('projectTypeCode', scope.projectTypeCode)
  }
  const preview = await requestJson<{ childCodes: string[] }>(`${path}?${parameters}`, { signal }, token)
  return preview.childCodes
}

export async function deleteProject(projectId: string, token: string): Promise<void> {
  await requestJson(`/api/projects/${projectId}`, { method: 'DELETE' }, token)
}

export function previewProjectCopy(targetProjectId: string, input: ProjectCopyOptionsInput, token: string): Promise<ProjectCopyPreview> {
  return requestJson(`/api/projects/${targetProjectId}/copy-preview`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function copyProjectContent(targetProjectId: string, input: ProjectCopyOptionsInput, token: string): Promise<ProjectCopyResult> {
  return requestJson(`/api/projects/${targetProjectId}/copy`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export async function getBomInstances(projectId: string, kind: BomKind, token: string): Promise<BomItem[]> {
  return (await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/${kind}`, {}, token)).map(mapBomItem)
}

export interface CopyNonStandardBomItemInput {
  sourceBomItemId: string
  requestId: string
  name: string
  specification: string
  material: string
  surfaceTreatment: string
  heatTreatment: string
  processConfirmed: boolean
  quantity: number
}
export async function copyNonStandardBomItem(projectId: string, input: CopyNonStandardBomItemInput, token: string): Promise<BomItem> {
  return mapBomItem(await requestJson<ApiBomItem>(`/api/projects/${projectId}/boms/non-standard/copies`, {
    method: 'POST', body: JSON.stringify(input),
  }, token))
}

export async function saveBomMultiplier(projectId: string, kind: BomKind, multiplier: number, expectedMultiplier: number, token: string): Promise<BomVersion> {
  return mapBomVersion(await requestJson<ApiBomVersion>(`/api/projects/${projectId}/boms/${kind}/multiplier`, {
    method: 'PUT', body: JSON.stringify({ multiplier, expectedMultiplier }),
  }, token))
}

export async function previewBomConfigurationQuantity(projectId: string, changes: import('./types').BomConfigurationQuantityChange[], token: string) {
  const result = await requestJson<{changes: import('./types').BomQuantityDifference[]; items: ApiBomItem[];confirmationToken?:string}>(`/api/material-relations/projects/${projectId}/quantity-preview`, {method:'POST',body:JSON.stringify(changes)}, token)
  return {changes:result.changes,items:result.items.map(mapBomItem),confirmationToken:result.confirmationToken}
}
// Keep the edit base on the exact row set it describes, including an empty working BOM.
// Summary reads for reports still return plain arrays and do not advance an editor's base.
export type BomWorkingRows = BomItem[] & { editBase?: string; createdIds?: string[] }
type BomWorkingResult = { items: ApiBomItem[]; editBase?: string; createdIds?: string[] }
const bomEditHeaders = { 'X-UPLM-Bom-Edit': '1' }
function mapWorkingRows(result: BomWorkingResult | ApiBomItem[]): BomWorkingRows {
  if (Array.isArray(result)) return result.map(mapBomItem)
  const rows: BomWorkingRows = result.items.map(mapBomItem)
  if (result.editBase !== undefined) rows.editBase = result.editBase
  if (result.createdIds) rows.createdIds = result.createdIds
  return rows
}

// Only idempotent reads may retry once after a transient server or query timeout.
async function readBomData<T>(read: () => Promise<T>, signal?: AbortSignal): Promise<T> {
  try { return await read() }
  catch (error) {
    if (signal?.aborted || !(error instanceof PdmApiError)
      || (![500, 502, 503, 504].includes(error.status) && !(error.status === 0 && error.message.includes('查询超时')))) throw error
    return read()
  }
}

export async function loadBomSummary(projectId: string, kind: BomKind, token: string) {
  const path = `/api/projects/${projectId}/boms/${kind}${kind === 'Unclassified' ? '' : '?summary=true'}`
  const rows = await readBomData(() => requestJson<BomWorkingResult | ApiBomItem[]>(path, { headers: bomEditHeaders }, token))
  return mapWorkingRows(rows)
}
export async function saveBom(projectId: string, kind: BomKind, items: BomItem[], token: string, editBase?: string): Promise<{ items: BomWorkingRows; draftVersion?: BomVersion | null; relatedQuantitiesChanged?: boolean }> {
  const headers = editBase === undefined ? undefined : bomEditHeaders
  const configurationQuantities = items.flatMap(item => item.configurationQuantities ?? [])
  if (!items.length || items.some(item => item.summaryItemIds)) {
    const saved = await requestJson<BomWorkingResult & { draft: ApiBomVersion | null }>(
      `/api/projects/${projectId}/boms/${kind}?summary=true`, {
        method: 'PUT', headers, body: JSON.stringify({
          editBase,
          ...(configurationQuantities.length ? {configurationQuantities} : {}),
          items: items.filter(item => !item.id).map(item => ({ ...item, isComplete: item.complete })),
          summaryOrder: items.filter(item => item.id && !item.editedFields?.includes('removeEngineeringKit')).map(item => item.id),
          summaryRows: items.filter(item => item.summaryItemIds && item.editedFields?.length).map(item => ({
            itemIds: item.summaryItemIds, fingerprint: item.summaryFingerprint, fields: item.editedFields,
            quantityAllocations: item.quantityAllocations,
            values: { ...item, isComplete: item.complete },
          })),
        }),
      }, token, 60_000)
    return { items: mapWorkingRows(saved), draftVersion: saved.draft ? mapBomVersion(saved.draft) : null,
      ...(configurationQuantities.length ? {relatedQuantitiesChanged:true} : {}) }
  }
  const saved = await requestJson<ApiBomItem[] | BomWorkingResult & {
    draft: ApiBomVersion | null; draftItemIds: string[]; draftItemOverrides: ApiBomItem[]
  }>(`/api/projects/${projectId}/boms/${kind}?includeDraft=true`, {
    method: 'PUT', headers,
    body: JSON.stringify({ editBase, items: items.map(item => ({ ...item, isComplete: item.complete })), ...(configurationQuantities.length ? {configurationQuantities} : {}) }),
  }, token, 60_000)
  // Older servers still return the item array; the workspace then refreshes versions normally.
  if (Array.isArray(saved)) return { items: saved.map(mapBomItem) }
  const mappedItems = mapWorkingRows(saved)
  if (!saved.draft) return { items: mappedItems, draftVersion: null }
  const byId = new Map(mappedItems.map(item => [item.id, item]))
  for (const item of saved.draftItemOverrides) byId.set(item.id, mapBomItem(item))
  const draftItems = saved.draftItemIds.map(id => byId.get(id))
  // A missing reference must trigger a full refresh rather than silently truncate a version.
  if (draftItems.some(item => !item)) return { items: mappedItems }
  return { items: mappedItems, draftVersion: { ...mapBomVersion(saved.draft), items: (draftItems as BomItem[]).map(item => ({ ...item })) } }
}

export async function listBom(projectId: string, kind: BomKind, token: string): Promise<BomItem[]> {
  const items = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/${kind}?summary=true`, {}, token)
  return items.map(mapBomItem)
}

export type BomImportReview = { version: string; hasConflicts: boolean; rows: Array<{
  sequence:number; code:string; name:string; before:number|null; after:number|null; action:string; detail:string
}> }
export type BomImportConfirmation = { version: string; replace: boolean }
export function previewBomImport(projectId: string, kind: BomKind, file: File, token: string, replace: boolean) {
  const form = new FormData()
  form.append('file', file, file.name)
  return requestJson<BomImportReview>(`/api/projects/${projectId}/boms/${kind}/import?preview=true&replace=${replace}`, { method: 'POST', body: form }, token)
}

export async function importBom(projectId: string, kind: BomKind, file: File, token: string, confirmation: BomImportConfirmation): Promise<BomItem[]> {
  const form = new FormData()
  form.append('file', file, file.name)
  const imported = await requestJson<BomWorkingResult | ApiBomItem[]>(`/api/projects/${projectId}/boms/${kind}/import?summary=true&replace=${confirmation.replace}&version=${encodeURIComponent(confirmation.version)}`, { method: 'POST', headers: bomEditHeaders, body: form }, token)
  return mapWorkingRows(imported)
}

export async function exportBom(projectId: string, kind: BomKind, token: string): Promise<{ blob: Blob; fileName: string }> {
  const response = await fetch(`${apiBase}/api/projects/${projectId}/boms/${kind}/export`, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError(`BOM导出失败（${response.status}）`, response.status)
  const disposition = response.headers.get('content-disposition') ?? ''
  const encodedName = disposition.match(/filename\*=UTF-8''([^;]+)/i)?.[1]
  const plainName = disposition.match(/filename="?([^";]+)"?/i)?.[1]
  let fileName = `${kind.toLocaleLowerCase()}-bom.xlsx`
  try {
    fileName = encodedName ? decodeURIComponent(encodedName) : plainName ?? fileName
  } catch {
    fileName = plainName ?? fileName
  }
  return { blob: await response.blob(), fileName }
}

export async function exportWearPartBom(projectId: string, includeDrawings: boolean, token: string): Promise<{ blob: Blob; fileName: string; hasDrawings: boolean }> {
  const query = new URLSearchParams({ includeDrawings: String(includeDrawings) })
  const response = await fetch(`${apiBase}/api/projects/${projectId}/boms/wear-parts/export?${query}`, { headers: authenticatedHeaders(token), cache: 'no-store' })
    .catch(() => { throw new PdmApiError('无法连接 PLM 服务，请检查网络后重新导出。', 0) })
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { detail?: string; message?: string } | null
    const detail = body?.detail || body?.message || ''
    throw new PdmApiError(response.status < 500 && /[\u3400-\u9fff]/.test(detail) ? detail : '易损件 BOM 导出失败，请稍后重试。', response.status)
  }
  const hasDrawings = response.headers.get('content-type')?.split(';')[0].trim() === 'application/zip'
  const disposition = response.headers.get('content-disposition') ?? ''
  const encodedName = disposition.match(/filename\*=UTF-8''([^;]+)/i)?.[1]
  const plainName = disposition.match(/filename="?([^";]+)"?/i)?.[1]
  let fileName = hasDrawings ? '易损件BOM_含图纸.zip' : '易损件BOM.xlsx'
  try {
    fileName = encodedName ? decodeURIComponent(encodedName) : plainName ?? fileName
  } catch {
    fileName = plainName ?? fileName
  }
  const blob = await response.blob().catch(() => { throw new PdmApiError('下载中断，请重新导出易损件 BOM。', 0) })
  return { blob, fileName, hasDrawings }
}

export async function generateMechanicalBom(projectId: string, token: string): Promise<BomGenerationResult> {
  const result = await requestJson<{ standardItems: ApiBomItem[]; nonStandardItems: ApiBomItem[]; electricalItems: ApiBomItem[]; unclassifiedItems: ApiBomItem[]; virtualItems: ApiBomItem[]; componentDrawingItems: ApiBomItem[]; virtualCount: number; unclassifiedCount: number; pendingRemovalCount: number; manualUnmatchedCount: number; applied: boolean }>(`/api/projects/${projectId}/boms/generate?apply=false`, { method: 'POST' }, token)
  return { ...result, standardItems: result.standardItems.map(mapBomItem), nonStandardItems: result.nonStandardItems.map(mapBomItem), electricalItems: result.electricalItems.map(mapBomItem), unclassifiedItems: result.unclassifiedItems.map(mapBomItem), virtualItems: result.virtualItems.map(mapBomItem), componentDrawingItems: (result.componentDrawingItems ?? []).map(mapBomItem) }
}

export function resolveBomSourceQuantity(projectId: string, itemId: string, action: 'quantity-retain' | 'quantity-follow' | 'quantity-pending',
  expectedToken: string, reason: string, token: string): Promise<BomItem[]> {
  return requestJson(`/api/projects/${projectId}/boms/items/${itemId}/resolve`, {
    method: 'POST', body: JSON.stringify({ action, expectedToken, reason }),
  }, token)
}

export function resolveBomItem(projectId: string, itemId: string, action: 'classify' | 'retain' | 'remove' | 'merge-source', targetKind: BomKind | undefined, token: string): Promise<BomItem[]> {
  return requestJson(`/api/projects/${projectId}/boms/items/${itemId}/resolve`, {
    method: 'POST', body: JSON.stringify({ action, targetKind }),
  }, token)
}

export async function batchUpdateBomItems(projectId: string, input: BatchUpdateBomItemsInput, token: string): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/batch`, {
    method: 'PATCH', body: JSON.stringify(input),
  }, token)
  return saved.map(mapBomItem)
}

export async function batchDeleteBomItems(projectId: string, itemIds: string[], reason: string, token: string, editBases?: Partial<Record<BomKind, string>>): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/batch-delete`, {
    method: 'POST', body: JSON.stringify({ itemIds, reason, editBases }),
  }, token)
  // Reads that started during the write may still contain the pre-delete rows.
  pendingJsonReads.clear()
  return saved.map(mapBomItem)
}

export async function batchRestoreBomItems(projectId: string, itemIds: string[], mode: 'Original' | 'AsManual', token: string, editBases?: Partial<Record<BomKind, string>>): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/batch-restore`, {
    method: 'POST', body: JSON.stringify({ itemIds, mode, editBases }),
  }, token)
  pendingJsonReads.clear()
  return saved.map(mapBomItem)
}

export async function permanentlyDeleteManualBomItems(projectId: string, itemIds: string[], token: string, editBases?: Partial<Record<BomKind, string>>): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/permanently-delete-manual`, {
    method: 'POST', body: JSON.stringify({ itemIds, editBases }),
  }, token)
  pendingJsonReads.clear()
  return saved.map(mapBomItem)
}

export async function setBomReleaseExclusion(projectId: string, itemIds: string[], excluded: boolean, reason: string, token: string): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/release-exclusion`, {
    method: 'POST', body: JSON.stringify({ itemIds, excluded, reason }),
  }, token)
  return saved.map(mapBomItem)
}

export function confirmBomRelease(projectId: string, tokens: Record<string, string>, confirmed: boolean, reason: string, token: string) {
  return requestJson(`/api/projects/${projectId}/boms/items/release-confirmation`, {
    method: 'POST', body: JSON.stringify({ tokens, confirmed, reason }),
  }, token)
}

export async function restoreBomItemsFromSource(projectId: string, itemIds: string[], token: string): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/restore-source`, {
    method: 'POST', body: JSON.stringify({ itemIds }),
  }, token)
  return saved.map(mapBomItem)
}

export function previewBomSourceReclassification(projectId: string, itemIds: string[], targetKind: 'Standard' | 'NonStandard', token: string): Promise<BomSourceReclassificationPreview> {
  return requestJson(`/api/projects/${projectId}/boms/items/reclassify-source/preview`, {
    method: 'POST', body: JSON.stringify({ itemIds, targetKind }),
  }, token)
}

export async function reclassifyBomItemsFromSource(projectId: string, itemIds: string[], targetKind: 'Standard' | 'NonStandard', token: string): Promise<BomItem[]> {
  const saved = await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/boms/items/reclassify-source`, {
    method: 'POST', body: JSON.stringify({ itemIds, targetKind }),
  }, token)
  return saved.map(mapBomItem)
}

export function setBomEmptyDeclaration(projectId: string, kind: BomKind, declaredEmpty: boolean, token: string): Promise<BomEmptyDeclaration> {
  return requestJson(`/api/projects/${projectId}/boms/${kind}/empty-declaration`, { method: 'PUT', body: JSON.stringify({ declaredEmpty }) }, token)
}

export async function listDrawingReviews(projectId: string, token: string): Promise<DrawingReviewPackage[]> {
  const packages = await requestJson<ApiDrawingReviewPackage[]>(`/api/projects/${projectId}/drawing-reviews`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
  return packages.map(mapDrawingReviewPackage)
}

export async function listDrawingReviewCandidates(projectId: string, token: string): Promise<DrawingReviewCandidate[]> {
  const states = ['Ready', 'InReview', 'ApprovedCurrent', 'Unavailable'] as const
  const bomKinds = ['Unclassified', 'Electrical', 'Standard', 'NonStandard', 'Unclassified'] as const
  const candidates = await requestJson<ApiDrawingReviewCandidate[]>(`/api/projects/${projectId}/drawing-review-candidates`, {}, token)
  return candidates.map(candidate => ({
    ...candidate,
    state: drawingReviewEnum(candidate.state, states),
    bomKinds: candidate.bomKinds.map(kind => drawingReviewEnum(kind, bomKinds)),
  }))
}

export function listDrawingReviewers(projectId: string, token: string): Promise<ApprovalTransferCandidate[]> {
  return requestJson<ApprovalTransferCandidate[]>(`/api/projects/${projectId}/drawing-reviewers`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
}

export async function createDrawingReview(projectId: string, modelDocumentIds: string[] | null, assignedReviewers: string[], token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/projects/${projectId}/drawing-reviews`, {
    // assignedReviewer 是旧版服务端的单值字段，保留它以便前端在服务端尚未升级时仍能发起审核。
    method: 'POST', body: JSON.stringify({ modelDocumentIds, assignedReviewers, assignedReviewer: assignedReviewers[0] ?? null }),
  }, token))
}

export async function withdrawDrawingReview(packageId: string, reason: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/withdraw`, {
    method: 'POST', body: JSON.stringify({ reason }),
  }, token))
}

export async function abandonDrawingReviewWritebacks(packageId: string, reason: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/abandon-writebacks`, {
    method: 'POST', body: JSON.stringify({ reason }),
  }, token))
}

export async function addDrawingReviewMarkup(packageId: string, input: AddDrawingReviewMarkupInput, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/markups`, {
    method: 'POST', body: JSON.stringify(input),
  }, token))
}

export async function resolveDrawingReviewMarkup(packageId: string, markupId: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/markups/${markupId}/resolve`, { method: 'POST' }, token))
}

export async function decideDrawingReviewTarget(packageId: string, itemId: string, target: DrawingReviewTarget, decision: DrawingReviewDecision, comment: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/items/${itemId}/decision`, {
    method: 'POST', body: JSON.stringify({ target, decision, comment }),
  }, token))
}

/** 退回后设计者已按新版本存档：把该图档重新提交给审图人（只影响这一张图）。 */
export async function resubmitDrawingReviewItem(packageId: string, itemId: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/items/${itemId}/resubmit`, {
    method: 'POST',
  }, token))
}

export async function decideDrawingReviewSupervisor(packageId: string, decision: DrawingReviewDecision, comment: string, token: string): Promise<DrawingReviewPackage> {
  return mapDrawingReviewPackage(await requestJson<ApiDrawingReviewPackage>(`/api/drawing-reviews/${packageId}/supervisor-decision`, {
    method: 'POST', body: JSON.stringify({ decision, comment }),
  }, token))
}

export function readReleaseChangeOverview(projectId: string, token: string, signal: AbortSignal) {
  return requestJson<import('./types').ReleaseChangeOverviewGroup[]>('/api/projects/' + projectId + '/release-packages/change-overview', { signal }, token)
}

export function readProjectMemberWorkload(projectId: string, token: string, signal: AbortSignal) {
  return requestJson<import('./types').ProjectMemberWorkloadRow[]>(`/api/projects/${projectId}/member-workload`, { signal }, token)
}

export async function listReleasePackages(projectId: string, token: string, permissions: readonly string[] = []): Promise<ReleasePackageSummary[]> {
  const records = await requestJson<ApiReleasePackage[]>(`/api/projects/${projectId}/release-packages`, {}, token)
  return visibleReleasePackages(records.map(mapReleasePackage), permissions)
}

export interface ProductionBomImpact {
  sourceBomItemIds: string[]
  sourceTrackingIds: string[]
  materialCode: string
  required: number
  assigned: number
  issued: number
  frozen: number
  excess: number
}
export function listProductionBomImpact(projectId: string, token: string): Promise<ProductionBomImpact[]> {
  return requestJson('/api/production-tracking/projects/' + encodeURIComponent(projectId) + '/bom-impact', {}, token)
}

export function listProductionDrawings(token: string, includeHistory = false, projectId?: string, indexOnly = false, compact = false): Promise<ProductionDrawingItem[]> {
  return requestJson(`/api/production-drawings?includeHistory=${includeHistory}&indexOnly=${indexOnly}${compact ? '&compact=true' : ''}${projectId ? `&projectId=${encodeURIComponent(projectId)}` : ''}`, {}, token)
}

export async function downloadProductionDrawingArchive(projectId: string, versionIds: string[], format: 'Pdf' | 'Step', token: string, releasePackageNumber = '生产图纸', progress?: DownloadProgress, drawings?: ProductionDrawingItem[]): Promise<void> {
  const packageName = (drawings?.some(row => !row.isCurrent) ? "含历史版-" : "") + releasePackageNumber.replace(/[<>:"/\\|?*\x00-\x1f]/g, '_')
  const fileName = `${packageName}-${format === 'Pdf' ? 'PDF' : 'STEP'}.zip`
  const handle = await chooseDownloadFile(fileName)
  const headers = authenticatedHeaders(token)
  headers.set('Content-Type', 'application/json')
  const response = await fetch(`${apiBase}/api/projects/${projectId}/production-drawings/archive`, {
    method: 'POST',
    headers,
    body: JSON.stringify({ versionIds, format, items: drawings?.map(item => ({ releasePackageId: item.releasePackageId, documentId: item.documentId, versionId: item.versionId, deliveryId: item.deliveryId, historyConfirmed: !item.isCurrent })) }),
  })
  if (!response.ok) {
    const body = await response.json().catch(() => null)
    throw new PdmApiError(body?.detail || `生产图纸批量下载失败（${response.status}）。`, response.status)
  }
  const blob = progress ? await receiveDownload(response, progress) : await response.blob()
  await saveDownload(blob, fileName, handle)
}

export function updateProductionDrawingDelivery(item: ProductionDrawingItem, delivery: DrawingDeliveryOverride, token: string): Promise<unknown> {
  return requestJson(`/api/production-drawings/${item.releasePackageId}/${item.documentId}/delivery`,
    { method: 'PUT', body: JSON.stringify(delivery) }, token)
}

// OutsidePurchaseInputLine.Kind 使用服务端 BomKind 的数字枚举。
const outsideKindCode = { Electrical: 1, Standard: 2, NonStandard: 3 } as const

export async function saveOutsidePurchase(
  projectId: string, input: OutsidePurchaseInput, token: string, draftId?: string,
): Promise<ReleasePackageSummary> {
  const path = `/api/projects/${projectId}/planned-outside-purchases`
  const result = await requestJson<ApiReleasePackage>(draftId ? `${path}/${draftId}` : path, {
    method: draftId ? 'PUT' : 'POST',
    body: JSON.stringify({ ...input, items: input.items.map(item => ({ ...item, kind: outsideKindCode[item.kind] })) }),
  }, token)
  return mapReleasePackage(result)
}

export function createReleasePackage(projectId: string, input: CreateReleasePackageInput, token: string): Promise<ApiReleasePackage> {
  return requestJson('/api/release-packages', { method: 'POST', body: JSON.stringify({ projectId, referenceSnapshotId: null, ...input }) }, token)
}

export function updateReleasePackageDraft(releasePackageId: string, input: UpdateReleasePackageDraftInput, token: string): Promise<ApiReleasePackage> {
  return requestJson(`/api/release-packages/${releasePackageId}/draft`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function deleteReleasePackageDraft(releasePackageId: string, token: string): Promise<void> {
  return requestJson(`/api/release-packages/${releasePackageId}/draft`, { method: 'DELETE' }, token)
}

export async function listBomVersions(projectId: string, token: string): Promise<BomVersion[]> {
  const versions = await requestJson<ApiBomVersion[]>(`/api/projects/${projectId}/bom-versions?summary=true`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
  return versions.map(mapBomVersion)
}

export async function listBomBaselines(projectId: string, token: string): Promise<ManufacturingBomBaseline[]> {
  return requestJson<ManufacturingBomBaseline[]>(`/api/projects/${projectId}/bom-baselines`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
}

/** 属性回写产生的版本（只写属性、几何未变），用于 BOM 对比区分“版本变化”与“真实修改”。 */
export async function listCadPropertyWritebackVersions(projectId: string, token: string): Promise<CadPropertyWritebackVersion[]> {
  return requestJson<CadPropertyWritebackVersion[]>(`/api/projects/${projectId}/cad-property-writeback-versions`, {}, token).catch(error => {
    if (error instanceof PdmApiError && error.status === 404) return []
    throw error
  })
}

export async function submitReleasePackage(releasePackageId: string, token: string): Promise<ReleasePackageSummary> {
  return mapReleasePackage(await requestJson<ApiReleasePackage>(`/api/release-packages/${releasePackageId}/submit`, { method: 'POST' }, token))
}

export function withdrawReleasePackage(releasePackageId: string, comment: string, token: string): Promise<ApiReleasePackage> {
  return requestJson(`/api/release-packages/${releasePackageId}/withdraw`, { method: 'POST', body: JSON.stringify({ comment }) }, token)
}

export function retryLongLeadU9(releasePackageId: string, token: string): Promise<{ releasePackageId: string; releasePackageNumber: string; headerApplications: { generatedCount: number; existingCount: number }; automation: ApprovalU9AutomationResult }> {
  return requestJson(`/api/release-packages/${releasePackageId}/u9-retry`, { method: 'POST' }, token)
}

/** 转图（发布预览生成）与发布解耦：手动把该发布包的转图事项重新排队到后台。 */
export function retryReleasePreview(releasePackageId: string, token: string): Promise<{ message: string }> {
  return requestJson(`/api/release-packages/${releasePackageId}/preview/retry`, { method: 'POST' }, token)
}

/** 图纸转出明细：可按发布包筛选（不传则返回该项目所有有转图记录的发布包明细）。 */
export function readConversionProgress(projectId: string, packageId: string, token: string, signal: AbortSignal) {
  return requestJson<import('./conversionProgress').ConversionProgress>(
    `/api/projects/${projectId}/release-preview-items/${packageId}/progress`, { cache: 'no-store', signal }, token)
}

export function listReleasePreviewItems(projectId: string, releasePackageId: string | undefined, token: string, signal?: AbortSignal): Promise<ReleasePreviewItemResult[]> {
  const query = releasePackageId ? `?releasePackageId=${encodeURIComponent(releasePackageId)}` : ''
  return requestJson<ReleasePreviewItemResult[]>(`/api/projects/${projectId}/release-preview-items${query}`, signal ? { signal } : {}, token)
}

/** 图纸转出批量重试：多个图档合成一次转换请求（引用树只下发一次），比逐条重试快得多。 */
export function retryReleasePreviewItems(releasePackageId: string, documentIds: string[], token: string): Promise<{ ok: boolean; items: ReleasePreviewItemResult[]; message: string }> {
  return requestJson(`/api/release-packages/${releasePackageId}/preview-items/retry`, { method: 'POST', body: JSON.stringify({ documentIds }) }, token)
}

/** 图纸转出打包下载：把选中的（或全部）STEP/PDF 打成 zip 下载。 */
export async function downloadReleasePreviewArchive(projectId: string, releasePackageId: string | undefined, documentIds: string[], token: string): Promise<void> {
  const headers = authenticatedHeaders(token)
  headers.set('Content-Type', 'application/json')
  const response = await fetch(`${apiBase}/api/projects/${projectId}/release-preview-items/archive`, {
    method: 'POST',
    headers,
    body: JSON.stringify({ releasePackageId: releasePackageId ?? null, documentIds }),
  })
  if (!response.ok) throw new PdmApiError('图纸转出文件打包下载失败。', response.status)
  const blob = await response.blob()
  const disposition = response.headers.get('Content-Disposition') ?? ''
  const matched = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)
  const fileName = matched ? decodeURIComponent(matched[1]) : '图纸转出.zip'
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = fileName
  anchor.click()
  URL.revokeObjectURL(url)
}

/** 发布前提醒：列出发布后无法自动同步到U9C的BOM子件（不拦截发布）。 */
export interface U9SyncBlocker { sequence: number; category: string; materialCode: string; name: string; reason: string; kind?: string; releasePackageId?: string; bomItemId?: string }
export type U9HistoryItem = { sequence: number; itemCode: string; quantity: number; unit: string; isDelete: boolean }
export interface U9BomHistoryRow {
  kind: BomHeaderKind | 'Configuration'
  itemCode: string
  status: 'Verified' | 'Unknown' | 'NotConfigured' | 'Failed' | 'Unverified' | 'Pending'
  message: string
  verifiedAt?: string
  organization: string
  version: string
  packageNumbers: string[]
  managedRows: U9HistoryItem[]
  pendingChanges: U9HistoryItem[]
}
export function listProjectBomU9History(projectId: string, token: string): Promise<U9BomHistoryRow[]> {
  return requestJson(`/api/projects/${projectId}/u9-sync-history`, {}, token)
}
export function listU9SyncBlockers(projectId: string, token: string, releasePackageId?: string): Promise<U9SyncBlocker[]> {
  const query = releasePackageId ? `?releasePackageId=${encodeURIComponent(releasePackageId)}` : ''
  return requestJson(`/api/projects/${projectId}/u9-sync-blockers${query}`, {}, token)
}

export function listReleaseItemComments(releasePackageId: string, token: string): Promise<ReleaseItemComment[]> {
  return requestJson(`/api/release-packages/${releasePackageId}/item-comments`, {}, token)
}

export function addReleaseItemComment(releasePackageId: string, bomItemId: string, comment: string, token: string): Promise<ReleaseItemComment> {
  return requestJson(`/api/release-packages/${releasePackageId}/item-comments`, {
    method: 'POST', body: JSON.stringify({ bomItemId, comment }),
  }, token)
}

export function listDocumentWhereUsed(documentId: string, token: string): Promise<DocumentWhereUsed[]> {
  return requestJson(`/api/documents/${documentId}/where-used`, {}, token)
}

export function obsoleteDocument(documentId: string, comment: string, token: string): Promise<ManagedDocument> {
  return requestJson(`/api/documents/${documentId}/obsolete`, { method: 'POST', body: JSON.stringify({ comment }) }, token)
}

export function readElectricalApproval(taskId: string, token: string) {
  return requestJson<import('./types').ElectricalApprovalDetail>(`/api/electrical-approval-tasks/${encodeURIComponent(taskId)}`, { cache: 'no-store' }, token)
}

export function decideElectricalApproval(taskId: string, decision: 'Approved' | 'Rejected', comment: string, token: string) {
  return requestJson<void>(`/api/electrical-approval-tasks/${encodeURIComponent(taskId)}/decision`, {
    method: 'POST', body: JSON.stringify({ decision, comment }),
  }, token)
}

export function decideApproval(taskId: string, decision: 'Approved' | 'Rejected', comment: string, token: string, businessNote?: string): Promise<ApiReleasePackage> {
  return requestJson(`/api/approval-tasks/${taskId}/decision`, { method: 'POST', body: JSON.stringify({ decision: decision === 'Approved' ? 0 : 1, comment, businessNote }) }, token)
}

export function listApprovalTransferCandidates(taskId: string, token: string): Promise<ApprovalTransferCandidate[]> {
  return requestJson(`/api/approval-tasks/${taskId}/transfer-candidates`, {}, token)
}

export function transferApproval(taskId: string, targetUsername: string, comment: string, token: string): Promise<ApiReleasePackage> {
  return requestJson(`/api/approval-tasks/${taskId}/transfer`, { method: 'POST', body: JSON.stringify({ targetUsername, comment }) }, token)
}

export function emergencyDecideApproval(taskId: string, decision: 'Approved' | 'Rejected', reason: string, token: string): Promise<ApiReleasePackage> {
  return requestJson(`/api/approval-tasks/${taskId}/emergency-decision`, { method: 'POST', body: JSON.stringify({ decision, reason }) }, token)
}

export async function uploadReleaseFile(projectId: string, packageNumber: string, file: File, token: string, onProgress?: (percent: number) => void): Promise<void> {
  const extension = file.name.split('.').pop()?.toLocaleLowerCase()
  if (extension !== 'pdf') throw new PdmApiError('生产发包只允许上传PDF。', 400)
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(`/api/uploads/sessions`, { method: 'POST', body: JSON.stringify({ projectId, fileName: file.name, totalLength: file.size, sha256 }) }, token)
  const chunks = Math.ceil(file.size / session.chunkSize)
  for (let index = 0; index < chunks; index++) {
    const body = file.slice(index * session.chunkSize, Math.min(file.size, (index + 1) * session.chunkSize))
    const response = await fetch(`${apiBase}/api/uploads/sessions/${session.id}/chunks/${index}`, { method: 'PUT', headers: authenticatedHeaders(token), body })
    if (!response.ok) throw new PdmApiError(`发布文件分块${index + 1}上传失败（${response.status}）`, response.status)
    onProgress?.(Math.round(((index + 1) / chunks) * 100))
  }
  const safeName = file.name.replace(/[\\/:*?"<>|]/g, '_')
  await requestJson(`/api/uploads/sessions/${session.id}/complete`, { method: 'POST', body: JSON.stringify({ relativeTargetPath: `.release-staging/${packageNumber}/drawings/${safeName}` }) }, token)
}

export function listAudit(token: string): Promise<AuditEntry[]> {
  return requestJson('/api/audit?take=200', {}, token)
}

// 每类待办独立处理。登录失效仍由统一会话处理，拒绝访问时不沿用历史数据。
export async function readInboxList<T>(label: string, request: Promise<T[]>, previous: readonly T[], unavailable: (label: string) => void): Promise<T[]> {
  try {
    const rows = await request
    if (Array.isArray(rows)) return rows
  } catch (error) {
    if (error instanceof PdmApiError) {
      if (error.status === 401) throw error
      if (error.status === 403 || error.status === 404) return []
    }
  }
  unavailable(label)
  return [...previous]
}

export function inboxRefreshNotice(unavailable: readonly string[]) {
  return unavailable.length ? `${unavailable.join('、')}暂未更新，现有结果可能不完整，请稍后刷新。` : ''
}

export async function listMyApprovalTasks(token: string, previous: readonly MyApprovalTask[] = [], unavailable: (label: string) => void = () => {}): Promise<MyApprovalTask[]> {
  const validation = (quality: boolean) => listMyValidationPlanApprovalTasks(token, quality ? '/quality' : '').then(tasks =>
    tasks.map(task => ({
      id: task.id,
      kind: 'validationPlan' as const,
      assignedKind: task.assignedKind,
      qualityAcceptance: quality || task.qualityAcceptance,
      projectId: task.projectId,
      projectCode: task.projectCode,
      projectName: task.projectName,
      validationPlanId: task.planId,
      validationPlanRevision: task.revisionNumber,
      initiatorName: task.initiatorName,
      stage: task.stage,
      stepName: task.stepName,
      packageState: 'PendingApproval',
      createdAt: task.createdAt,
    })))
  const groups = await Promise.all([
    readInboxList<MyApprovalTask>('发布审批', requestJson<MyApprovalTask[]>('/api/approval-tasks/mine', {}, token)
      .then(tasks => tasks.map(task => ({ ...task, kind: 'release' as const }))), previous.filter(task => task.kind !== 'validationPlan'), unavailable),
    readInboxList<MyApprovalTask>('验证计划审批', validation(false), previous.filter(task => task.kind === 'validationPlan' && !task.qualityAcceptance), unavailable),
    readInboxList<MyApprovalTask>('质量验收审批', validation(true), previous.filter(task => task.kind === 'validationPlan' && task.qualityAcceptance), unavailable),
  ])
  return groups.flat()
}

type NotificationInboxWithPopups = import('./notificationReminders').NotificationInboxWithPopups
type NotificationReminderRule = import('./notificationReminders').NotificationReminderRule
type NotificationReminderSettings = import('./notificationReminders').NotificationReminderSettings

export function getNotificationReminderSettings(token: string, companyId: string): Promise<NotificationReminderSettings> {
  return requestJson('/api/notification-reminders/popup', { headers: { 'X-Company-Id': companyId } }, token)
}

export function saveNotificationReminderSettings(
  token: string, companyId: string, scope: 'company' | 'personal', expectedRowVersion: number, rule: NotificationReminderRule | null,
): Promise<NotificationReminderSettings> {
  return requestJson('/api/notification-reminders/popup/' + scope, {
    method: 'PUT',
    headers: { 'X-Company-Id': companyId },
    body: JSON.stringify({ companyId, expectedRowVersion, rule }),
  }, token)
}

export async function listUserNotificationInbox(token: string, includePopups = true): Promise<NotificationInboxWithPopups> {
  const data = await requestJson<UserNotification[] | NotificationInboxWithPopups>(`/api/notifications/mine?take=200&includePopups=${includePopups}&persistentPopups=${includePopups}&groupStockAlerts=true&includePlanTodos=true&includeWorkItems=true`, {}, token)
  if (Array.isArray(data)) return { notifications: data, popupNotificationIds: [] }
  if (!Array.isArray(data?.notifications) || !Array.isArray(data.popupNotificationIds)) {
    throw new PdmApiError('系统消息返回格式无效。', 502)
  }
  return data
}

export function completeUserTodo(todo: UserNotification, token: string): Promise<void> {
  return requestJson('/api/notifications/' + todo.id + '/complete?createdAt=' + encodeURIComponent(todo.createdAt), { method: 'POST' }, token)
}

export function markUserNotificationRead(notificationId: string, token: string): Promise<void> {
  return requestJson(`/api/notifications/${notificationId}/read`, { method: 'POST' }, token)
}

export function dismissNotificationPopup(notificationId: string, companyId: string, token: string): Promise<void> {
  return requestJson(`/api/notification-reminders/popup/${notificationId}/dismiss`, {
    method: 'POST', headers: { 'X-Company-Id': companyId },
  }, token)
}

export function listStockAlertsForDay(day: string, token: string): Promise<UserNotification[]> {
  return requestJson(`/api/notifications/stock-alerts/${encodeURIComponent(day)}`, {}, token)
}

export function markStockAlertsRead(day: string, through: string, materialKey: string | undefined, token: string): Promise<UserNotification[]> {
  return requestJson(`/api/notifications/stock-alerts/${encodeURIComponent(day)}/read`, {
    method: 'POST', body: JSON.stringify({ through, materialKey }),
  }, token)
}

export function markAllUserNotificationsRead(token: string): Promise<void> {
  return requestJson('/api/notifications/read-all', { method: 'POST' }, token)
}

export function listProjectPlanTemplates(token: string, includeInactive = false, projectId?: string): Promise<import('./types').ProjectPlanTemplate[]> {
  const query = new URLSearchParams()
  if (includeInactive) query.set('includeInactive', 'true')
  if (projectId) query.set('projectId', projectId)
  return requestJson(`/api/project-plan-templates${query.size ? `?${query}` : ''}`, {}, token)
}

export function saveProjectPlanTemplate(templateId: string | null, input: import('./types').SaveProjectPlanTemplateInput, token: string): Promise<import('./types').ProjectPlanTemplate> {
  return requestJson(templateId ? `/api/project-plan-templates/${templateId}` : '/api/project-plan-templates', {
    method: templateId ? 'PUT' : 'POST',
    body: JSON.stringify(input),
  }, token)
}

export function replaceSystemDefaultProjectPlanTemplate(templateId: string, expectedSourceRowVersion: number, token: string): Promise<import('./types').ProjectPlanTemplate> {
  return requestJson(`/api/project-plan-templates/${templateId}/replace-system-default`, {
    method: 'POST', body: JSON.stringify({ expectedSourceRowVersion }),
  }, token)
}

type PlanTarget = string | { projectId: string; auxiliaryId: string }
function planPath(target: PlanTarget) {
  return typeof target === 'string' ? '/api/projects/' + target + '/plan'
    : '/api/projects/' + target.projectId + '/plan/auxiliary/' + target.auxiliaryId
}

export function createAuxiliaryPlan(projectId: string, input: import('./types').AuxiliaryPlanDetails & {
  rootProjectId: string; copySchedule: boolean; templateId?: string; startDate?: string; totalDurationDays?: number
}, token: string) {
  return requestJson<import('./types').ProjectPlan>(planPath(projectId) + '/auxiliary', { method: 'POST', body: JSON.stringify(input) }, token)
}

export function updateAuxiliaryPlan(plan: import('./types').ProjectPlan, input: import('./types').AuxiliaryPlanDetails & { projectId: string }, token: string) {
  const path = planPath({ projectId: plan.projectId, auxiliaryId: plan.id })
  return requestJson<import('./types').ProjectPlan>(path + '/details', {
    method: 'PUT', body: JSON.stringify({ ...input, expectedRowVersion: plan.rowVersion }),
  }, token)
}

export function readProjectPlan(projectId: PlanTarget, token: string): Promise<import('./types').ProjectPlan | null> {
  return requestJson(`${planPath(projectId)}`, {}, token)
}

export function readProjectPlanAssignees(projectId: string, token: string, signal: AbortSignal, forCreation = false): Promise<Array<{ username: string; displayName: string }>> {
  return requestJson(`/api/projects/${projectId}/plan/assignees` + (forCreation ? '?forCreation=true' : ''), { signal }, token)
}

export function readProjectPlanPortfolio(projectId: string, token: string): Promise<import('./types').ProjectPlanPortfolio> {
  return requestJson(`/api/projects/${projectId}/plan/portfolio`, {}, token)
}

export async function readProjectWorkbench(view: string, token: string, scope = '', options: { summaryOnly?: boolean; projectId?: string } = {}): Promise<import('./projectWorkbench').WorkbenchData> {
  type Data = import('./projectWorkbench').WorkbenchData
  const data = await requestJson<Omit<Data, 'projects'> & { projects: Array<Omit<Data['projects'][number], 'project'> & { project: ApiProject }> }>(`/api/workbench?view=${encodeURIComponent(view)}${scope ? `&scope=${encodeURIComponent(scope)}` : ''}${options.summaryOnly ? '&summaryOnly=true' : ''}${options.projectId ? `&projectId=${encodeURIComponent(options.projectId)}` : ''}`, {}, token)
  return { ...data, projects: data.projects.map(item => ({ ...item, project: mapProject(item.project) })) }
}

export async function readProjectCalendar(token: string, signal?: AbortSignal): Promise<import('./projectWorkbench').WorkbenchData> {
  type Data = import('./projectWorkbench').WorkbenchData
  const data = await requestJson<Omit<Data, 'projects'> & { projects: Array<Omit<Data['projects'][number], 'project'> & { project: ApiProject }> }>('/api/project-calendar', { signal }, token)
  return { ...data, projects: data.projects.map(item => ({ ...item, project: mapProject(item.project) })) }
}

export function listProjectPlanVersions(projectId: PlanTarget, token: string): Promise<import('./types').ProjectPlanVersion[]> {
  return requestJson(`${planPath(projectId)}/versions`, {}, token)
}

export function generateProjectPlan(projectId: string, input: { templateId: string; startDate: string; totalDurationDays: number; replaceExisting: boolean; changeReason?: string; independentStages?: Array<{ stage: string; startDate: string; durationDays: number }>; deferredStages?: string[] }, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`/api/projects/${projectId}/plan/generate`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function saveProjectPlan(projectId: PlanTarget, input: { tasks: import('./types').ProjectPlanTask[]; changeReason: string; expectedRowVersion: number; stages?: import('./types').ProjectPlanStageDefinition[]; createMissingFollowers?: boolean }, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function saveProjectPlanHolidays(projectId: PlanTarget, holidays: import('./types').ProjectPlanHoliday[], expectedRowVersion: number, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}/holidays`, { method: 'PUT', body: JSON.stringify({ holidays, expectedRowVersion }) }, token)
}

export function deleteProjectPlan(projectId: PlanTarget, expectedRowVersion: number, includeIndependentChildren: boolean, token: string): Promise<void> {
  return requestJson<void>(`${planPath(projectId)}?expectedRowVersion=${expectedRowVersion}&includeIndependentChildren=${includeIndependentChildren}`, { method: 'DELETE' }, token)
}

export function supplementProjectPlanStageSchedule(projectId: string, input: { startDate: string; totalDurationDays: number; expectedRowVersion: number }, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`/api/projects/${projectId}/plan/stage-schedule`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function submitProjectPlanBaseline(projectId: PlanTarget, expectedRowVersion: number, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}/submit-baseline`, { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
}

export function submitProjectPlanChange(projectId: PlanTarget, input: { tasks: NonNullable<import('./types').ProjectPlan['changeRequest']>['tasks']; reason: string; expectedRowVersion: number }, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}/change-request`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function abandonProjectPlanChange(projectId: PlanTarget, expectedRowVersion: number, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}/change-abandon`, { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
}

export function updateProjectPlanTaskProgress(projectId: PlanTarget, taskId: string, input: { completionPercent: number; actualStart?: string; actualFinish?: string; expectedRowVersion: number }, token: string): Promise<import('./types').ProjectPlan> {
  return requestJson(`${planPath(projectId)}/tasks/${taskId}/progress`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function readProjectWorkControl(projectId: string, token: string, signal?: AbortSignal): Promise<import('./types').ProjectWorkControl> {
  return requestJson(`/api/projects/${projectId}/work-control`, { signal }, token)
}

export function setProjectWorkControl(projectId: string, input: { stage: import('./types').ProjectPlanStage | null; reason: string; expectedRowVersion: number; notifyGroup?: boolean }, token: string): Promise<import('./types').ProjectWorkControl> {
  return requestJson(`/api/projects/${projectId}/work-control`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function reuseProjectPlan(rootProjectId: string, input: { sourceProjectId: string; targetProjectIds: string[]; replaceExisting: boolean; changeReason: string }, token: string): Promise<import('./types').ProjectPlan[]> {
  return requestJson(`/api/projects/${rootProjectId}/plan/reuse`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function listEditLocks(token: string, documentId?: string, signal?: AbortSignal): Promise<EditLockSummary[]> {
  const query = documentId ? `?documentId=${encodeURIComponent(documentId)}` : ''
  return requestJson(`/api/edit-locks${query}`, signal ? { signal } : {}, token)
}

export function requestEditLockRelease(documentId: string, reason: string, token: string): Promise<EditLockSummary> {
  return requestJson(`/api/documents/${documentId}/request-release`, { method: 'POST', body: JSON.stringify({ reason }) }, token)
}

export function forceReleaseEditLock(documentId: string, reason: string, token: string, expected?: { sessionId: string; checkedOutAt: string }): Promise<void> {
  return requestJson(`/api/documents/${documentId}/force-release`, { method: 'POST', body: JSON.stringify({ reason, ...expected }) }, token)
}

export function emergencyReleaseEditLock(documentId: string, sessionId: string, checkedOutAt: string, reason: string, token: string): Promise<void> {
  return requestJson(`/api/documents/${documentId}/emergency-release`, { method: 'POST', body: JSON.stringify({ sessionId, checkedOutAt, reason }) }, token)
}

export function listProjectAudit(projectId: string, token: string): Promise<AuditEntry[]> {
  return requestJson(`/api/projects/${projectId}/audit?take=200`, {}, token)
}

export interface ProjectRecordAuditResult {
  projectId: string
  status: number
  entries: AuditEntry[]
}

export async function readProjectRecordAudits(projectId: string, projectIds: readonly string[], token: string): Promise<ProjectRecordAuditResult[]> {
  const result: ProjectRecordAuditResult[] = []
  const batchSize = 64
  const failed = (id: string, cause: unknown): ProjectRecordAuditResult => ({
    projectId: id, status: cause instanceof PdmApiError ? cause.status : 503, entries: [],
  })
  for (let i = 0; i < projectIds.length; i += batchSize) {
    const batch = projectIds.slice(i, i + batchSize)
    const query = new URLSearchParams(batch.map(id => ['projectIds', id]))
    try {
      const rows = await requestJson<ProjectRecordAuditResult[]>(`/api/projects/${projectId}/record-audits?${query}`, {}, token)
      const byProject = new Map(rows.map(row => [row.projectId, row]))
      for (const id of batch) result.push(byProject.get(id) ?? failed(id, null))
    } catch (cause) {
      if (cause instanceof PdmApiError && (cause.status === 404 || cause.status === 403)) {
        // An older server has no batch route. A denied anchor can still have individually readable siblings.
        const individual = await Promise.all(batch.map(async id => {
          try { return { projectId: id, status: 200, entries: await listProjectAudit(id, token) } }
          catch (error) { return failed(id, error) }
        }))
        result.push(...individual)
      } else result.push(...batch.map(id => failed(id, cause)))
    }
  }
  return result
}

export function readProjectOverviewRecords(projectId: string, token: string): Promise<AuditEntry[]> {
  return requestJson(`/api/projects/${projectId}/overview-records`, {}, token)
}

export interface ProjectShortTermGoal { content: string; dueDate: string; rowVersion: number }

export async function readProjectShortTermGoal(projectId: string, token: string, signal: AbortSignal) {
  const result = await requestJson<{ goal: ProjectShortTermGoal | null }>(`/api/projects/${projectId}/short-term-goal`, { signal }, token)
  return result.goal
}

export function saveProjectShortTermGoal(projectId: string, input: { content: string; dueDate: string; expectedRowVersion: number }, token: string) {
  return requestJson<ProjectShortTermGoal>(`/api/projects/${projectId}/short-term-goal`, {
    method: 'PUT', body: JSON.stringify(input),
  }, token)
}

export function addProjectManagerNote(projectId: string, content: string, token: string): Promise<AuditEntry> {
  return requestJson(`/api/projects/${projectId}/manager-notes`, { method: 'POST', body: JSON.stringify({ content }) }, token)
}

export function createProjectTodo(projectId: string, input: { content: string; dueDate?: string; recipientUsernames: string[]; sourceNoteId?: string }, token: string): Promise<UserNotification[]> {
  return requestJson(`/api/projects/${projectId}/todos`, { method: 'POST', body: JSON.stringify(input) }, token)
}

export function getStorageStatus(projectId: string, token: string): Promise<{ vaultAvailable: boolean; releaseAvailable: boolean }> {
  return requestJson(`/api/projects/${projectId}/storage-status`, {}, token)
}

export async function listProjectFolders(projectId: string, token: string): Promise<ProjectFolder[]> {
  return (await requestJson<Array<Omit<ProjectFolder, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }>>(`/api/projects/${projectId}/folders`, {}, token)).map(mapProjectFolder)
}

export async function updateProjectFolderPermissions(projectId: string, folderId: string, permissions: FolderPermissionRule[], token: string): Promise<ProjectFolder[]> {
  const result = await requestJson<Array<Omit<ProjectFolder, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }>>(`/api/projects/${projectId}/folders/${folderId}/permissions`, {
    method: 'PUT',
    body: JSON.stringify({ permissions: permissions.map(({ principalType, principalKey, access }) => ({ principalType: principalType === 'Role' ? 0 : 1, principalKey, access })) }),
  }, token)
  return result.map(mapProjectFolder)
}

export function listProjectFiles(projectId: string, folderId: string | undefined, includeDeleted: boolean, token: string, signal?: AbortSignal): Promise<ProjectFile[]> {
  const folderQuery = folderId ? `folderId=${encodeURIComponent(folderId)}&` : ''
  return requestJson(`/api/projects/${projectId}/files?${folderQuery}includeDeleted=${includeDeleted}`, signal ? { signal } : {}, token)
}

const projectGalleryPath = (projectId: string) => `/api/projects/${encodeURIComponent(projectId)}/gallery`

export function listProjectGallery(projectId: string, page: number, pageSize: number,
  kind: import('./types').ProjectGalleryMediaKind | undefined, token: string, signal?: AbortSignal) {
  const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (kind) query.set('kind', kind)
  return requestJson<import('./types').ProjectGalleryPage>(`${projectGalleryPath(projectId)}?${query}`, { signal }, token,
    15000, '项目图库读取超时，请重试。')
}

export function projectGalleryMediaUrl(projectId: string, item: Pick<import('./types').ProjectGalleryItem, 'id' | 'versionId'>, thumbnail = false) {
  return `${apiBase}${projectGalleryPath(projectId)}/${encodeURIComponent(item.id)}/${encodeURIComponent(item.versionId)}/${thumbnail ? 'thumbnail' : 'media'}`
}

export function batchProjectGallery(projectId: string, action: import('./types').ProjectGalleryBatchAction,
  selection: import('./types').ProjectGallerySelection, token: string, signal?: AbortSignal) {
  return requestJson<import('./types').ProjectGalleryBatchResult>(`${projectGalleryPath(projectId)}/${action}`, {
    method: 'POST', body: JSON.stringify(selection), signal,
  }, token)
}

export async function listControlledDocumentRecycleBin(projectId: string, token: string): Promise<ManagedDocument[]> {
  return (await requestJson<ApiDocument[]>(`/api/projects/${projectId}/documents/recycle-bin`, {}, token)).map(mapManagedDocument)
}

export async function getControlledDocumentRecycleReadiness(projectId: string, documentId: string, token: string): Promise<ControlledDocumentRecycleReadiness> {
  const result = await requestJson<Omit<ControlledDocumentRecycleReadiness, 'document'> & { document: ApiDocument }>(`/api/projects/${projectId}/documents/${documentId}/recycle-readiness`, {}, token)
  return { ...result, document: mapManagedDocument(result.document) }
}

export function recycleControlledDocument(projectId: string, documentId: string, expectedRowVersion: number, reason: string, confirmation: string, token: string): Promise<ManagedDocument> {
  return requestJson(`/api/projects/${projectId}/documents/${documentId}/recycle`, { method: 'POST', body: JSON.stringify({ expectedRowVersion, reason, confirmation }) }, token)
}

export function recycleControlledDocumentsBatch(projectId: string, items: Array<{ documentId: string; expectedRowVersion: number }>, reason: string, token: string): Promise<import('./types').ControlledDocumentRecycleBatchResult> {
  return requestJson(`/api/projects/${projectId}/documents/recycle-batch`, { method: 'POST', body: JSON.stringify({ items, reason }) }, token)
}

export function restoreControlledDocument(projectId: string, documentId: string, expectedRowVersion: number, token: string): Promise<ManagedDocument> {
  return requestJson(`/api/projects/${projectId}/documents/${documentId}/restore`, { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token)
}

export interface ArchiveRecycleBatch { batchId: string; committedAt: string; actor: string; fileCount: number; projectCode: string }
export interface ArchiveRecycleMember { document: { id: string; fileName: string; drawingNumber: string }; versionId: string }
export interface ArchiveRecyclePreview { batchId: string; members: ArchiveRecycleMember[]; retainedFiles: string[]; blockers: string[]; scopeHash: string; canRecycle: boolean }
export interface ArchiveRecycleSet { id: string; batchId: string; reason: string; actor: string; createdAt: string; expiresAt: string; restoredAt?: string | null; members: ArchiveRecycleMember[] }
export const listRecycleArchiveBatches = (projectId: string, token: string) => requestJson<ArchiveRecycleBatch[]>(`/api/projects/${projectId}/documents/archive-batches`, {}, token)
export const previewRecycleArchive = (projectId: string, batchId: string, token: string) => requestJson<ArchiveRecyclePreview>(`/api/projects/${projectId}/documents/archive-batches/${batchId}/recycle-preview`, {}, token)
export const recycleArchiveSet = (projectId: string, batchId: string, scopeHash: string, reason: string, token: string) => requestJson<ArchiveRecycleSet>(`/api/projects/${projectId}/documents/archive-batches/${batchId}/recycle`, { method: 'POST', body: JSON.stringify({ scopeHash, reason }) }, token)
export const listArchiveRecycleSets = (projectId: string, token: string) => requestJson<ArchiveRecycleSet[]>(`/api/projects/${projectId}/documents/recycle-sets`, {}, token)
export const restoreArchiveSet = (projectId: string, id: string, token: string) => requestJson<ArchiveRecycleSet>(`/api/projects/${projectId}/documents/recycle-sets/${id}/restore`, { method: 'POST' }, token)

export function getProjectContentResetReadiness(projectId: string, includeChildren: boolean, token: string): Promise<import('./types').ProjectContentResetReadiness> {
  return requestJson(`/api/projects/${projectId}/content-reset/readiness?includeChildren=${includeChildren}`, {}, token)
}

export function resetProjectContent(projectId: string, includeChildren: boolean, reason: string, confirmation: string, token: string, force = false): Promise<import('./types').ProjectContentResetSnapshotSummary> {
  return requestJson(`/api/projects/${projectId}/content-reset`, { method: 'POST', body: JSON.stringify({ includeChildren, reason, confirmation, force }) }, token)
}

export function restoreProjectContent(projectId: string, snapshotId: string, confirmation: string, token: string): Promise<import('./types').ProjectContentResetSnapshotSummary> {
  return requestJson(`/api/projects/${projectId}/content-reset/${snapshotId}/restore`, { method: 'POST', body: JSON.stringify({ confirmation }) }, token)
}

export class ProjectFileUploadReceiptUnknownError extends PdmApiError {
  constructor() { super('暂未收到项目文件提交结果，请恢复网络后刷新文件列表，确认版本再上传。', 0) }
}

export async function uploadProjectFile(projectId: string, folderId: string, file: File, token: string, comment = '', onProgress?: (percent: number) => void, signal?: AbortSignal, electricalDrawings = false): Promise<ProjectFile> {
  const operation = electricalDrawings ? 'electrical-drawing-uploads' : 'file-uploads'
  return uploadChunkedProjectFile<ProjectFile>(file, token, `/api/projects/${projectId}/folders/${folderId}/${operation}`,
    '/api/project-file-uploads', comment, onProgress, signal)
}

const presalesUploadsPath = (applicationId?: string) => `/api/project-applications${applicationId ? `/${applicationId}` : ''}/presales-uploads`

export async function uploadProjectApplicationPresalesFile(file: File, token: string, onProgress?: (percent: number) => void, signal?: AbortSignal, applicationId?: string): Promise<ProjectApplicationPresalesFile> {
  try {
    const path = presalesUploadsPath(applicationId)
    return await uploadChunkedProjectFile<ProjectApplicationPresalesFile>(file, token, path, path, '', onProgress, signal)
  } catch (error) {
    if (error instanceof ProjectFileUploadReceiptUnknownError)
      throw new PdmApiError('暂未收到售前资料上传结果，请恢复网络后重新选择该文件。', 0)
    throw error
  }
}

export const cancelProjectApplicationPresalesUpload = (id: string, token: string, applicationId?: string) =>
  requestJson<void>(`${presalesUploadsPath(applicationId)}/${id}`, { method: 'DELETE' }, token)

export async function downloadProjectApplicationPresalesFile(applicationId: string, file: ProjectApplicationPresalesFile, token: string) {
  const target = await chooseDownloadFile(file.fileName)
  const response = await fetch(`${apiBase}/api/project-applications/${applicationId}/presales/files/${file.id}`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError('售前资料下载失败，请核对访问权限或文件状态。', response.status)
  await saveDownload(await response.blob(), file.fileName, target)
}

async function uploadChunkedProjectFile<T extends { id: string }>(file: File, token: string, startPath: string,
  uploadPath: string, comment: string, onProgress?: (percent: number) => void, signal?: AbortSignal): Promise<T> {
  onProgress?.(0)
  const sha256 = await sha256Hex(await file.arrayBuffer())
  const session = await requestJson<{ id: string; chunkSize: number }>(startPath, {
    method: 'POST', body: JSON.stringify({ fileName: file.name, totalLength: file.size, sha256 }), signal,
  }, token)
  let submitting = false
  try {
    const chunks = Math.ceil(file.size / session.chunkSize)
    for (let index = 0; index < chunks; index++) {
      const response = await fetch(`${apiBase}${uploadPath}/${session.id}/chunks/${index}`, {
        method: 'PUT', headers: authenticatedHeaders(token), body: file.slice(index * session.chunkSize, Math.min(file.size, (index + 1) * session.chunkSize)), signal,
      })
      if (!response.ok) throw new PdmApiError(`文件分块${index + 1}上传失败（${response.status}）`, response.status)
      onProgress?.(Math.round(((index + 1) / chunks) * 95))
    }
    const completion = `${uploadPath}/${session.id}/complete`
    const complete = async () => {
      const receipt = await requestJson<T>(completion, { method: 'POST', body: JSON.stringify({ comment }), signal }, token)
      if (!receipt?.id) throw new PdmApiError('项目文件提交结果不完整。', 0)
      return receipt
    }
    const resultUncertain = (error: unknown) => !signal?.aborted && (error instanceof TypeError || error instanceof SyntaxError ||
      error instanceof PdmApiError && (error.status === 0 || error.status >= 500))
    submitting = true
    let saved: T
    try {
      saved = await complete()
    } catch (error) {
      if (!resultUncertain(error)) throw error
      try {
        saved = await complete()
      } catch (retryError) {
        const receiptUnavailable = !signal?.aborted && retryError instanceof PdmApiError && retryError.status === 404
        if (!resultUncertain(retryError) && !receiptUnavailable) throw retryError
        throw new ProjectFileUploadReceiptUnknownError()
      }
    }
    onProgress?.(100)
    return saved
  } catch (error) {
    if (!submitting) await requestJson<void>(`${uploadPath}/${session.id}`, { method: 'DELETE' }, token).catch(() => undefined)
    throw error
  }
}

export function createProjectFolder(projectId: string, parentFolderId: string, name: string, token: string): Promise<ProjectFolder> {
  return requestJson(`/api/projects/${projectId}/folders/${parentFolderId}/children`, { method: 'POST', body: JSON.stringify({ name }) }, token)
}
export function renameProjectFolder(projectId: string, folderId: string, name: string, token: string): Promise<ProjectFolder> {
  return requestJson(`/api/projects/${projectId}/folders/${folderId}`, { method: 'PATCH', body: JSON.stringify({ name }) }, token)
}
export function moveProjectFolder(projectId: string, folderId: string, targetFolderId: string, token: string): Promise<ProjectFolder> {
  return requestJson(`/api/projects/${projectId}/folders/${folderId}/move`, { method: 'POST', body: JSON.stringify({ folderId: targetFolderId }) }, token)
}
export function deleteProjectFolder(projectId: string, folderId: string, token: string): Promise<void> {
  return requestJson(`/api/projects/${projectId}/folders/${folderId}`, { method: 'DELETE' }, token)
}
export function renameProjectFile(projectId: string, fileId: string, name: string, token: string): Promise<ProjectFile> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}`, { method: 'PATCH', body: JSON.stringify({ name }) }, token)
}
export function updateProjectFileDescription(projectId: string, fileId: string, description: string, token: string): Promise<ProjectFile> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}/description`, { method: 'PUT', body: JSON.stringify({ description }) }, token)
}
export function moveProjectFile(projectId: string, fileId: string, folderId: string, token: string): Promise<ProjectFile> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}/move`, { method: 'POST', body: JSON.stringify({ folderId }) }, token)
}
export function deleteProjectFile(projectId: string, fileId: string, token: string): Promise<ProjectFile> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}`, { method: 'DELETE' }, token)
}
export function restoreProjectFile(projectId: string, fileId: string, token: string): Promise<ProjectFile> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}/restore`, { method: 'POST' }, token)
}
export function listProjectFileVersions(projectId: string, fileId: string, token: string): Promise<ProjectFileVersion[]> {
  return requestJson(`/api/projects/${projectId}/files/${fileId}/versions`, {}, token)
}
export async function readProjectFileContent(projectId: string, fileId: string, token: string, versionId?: string): Promise<Blob> {
  const versionQuery = versionId ? `?${new URLSearchParams({ versionId })}` : ''
  const response = await fetch(`${apiBase}/api/projects/${projectId}/files/${fileId}/preview${versionQuery}`, { headers: authenticatedHeaders(token) })
  if (!response.ok) throw new PdmApiError(`项目文件读取失败（${response.status}）`, response.status)
  return response.blob()
}
export interface ProjectSpreadsheetPreviewPage {
  sheets: string[]
  sheet: number
  columns: number[]
  rows: { number: number; cells: ({ text: string; rowSpan: number; columnSpan: number } | null)[] }[]
  previousRow: number | null
  nextRow: number | null
  previousColumn: number | null
  nextColumn: number | null
}
export function readProjectSpreadsheetPreview(projectId: string, fileId: string, token: string,
  input: { sheet: number; firstRow: number; firstColumn: number; expectedVersionId?: string; versionId?: string },
  signal: AbortSignal): Promise<ProjectSpreadsheetPreviewPage> {
  const query = new URLSearchParams({ sheet: String(input.sheet), firstRow: String(input.firstRow), firstColumn: String(input.firstColumn) })
  if (input.expectedVersionId) query.set('expectedVersionId', input.expectedVersionId)
  if (input.versionId) query.set('versionId', input.versionId)
  return requestJson(`/api/projects/${projectId}/files/${fileId}/preview?${query}`, { signal }, token,
    30_000, 'Excel 预览加载超时，请稍后重试。')
}
export async function downloadExteriorSupplyFile(releaseId: string, lotId: string, fileId: string, name: string, token: string) {
  const target = await chooseDownloadFile(name)
  const path = '/api/production-tracking/supply/' + encodeURIComponent(releaseId) + '/lots/' + encodeURIComponent(lotId)
  const response = await fetch(apiBase + path + '/attachments/' + encodeURIComponent(fileId), { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError('无法读取外协附件，请核对项目授权后刷新。', response.status)
  await saveDownload(await response.blob(), name, target)
}

export async function downloadProjectFile(projectId: string, file: ProjectFile, token: string, versionId?: string, preview = false, signal?: AbortSignal): Promise<void> {
  const query = new URLSearchParams({ download: preview ? 'false' : 'true' })
  if (versionId) query.set('versionId', versionId)
  const response = await fetch(`${apiBase}/api/projects/${projectId}/files/${file.id}/content?${query}`, { headers: authenticatedHeaders(token), signal })
  if (!response.ok) throw new PdmApiError(`项目文件读取失败（${response.status}）`, response.status)
  const blob = await response.blob()
  if (signal?.aborted) return
  const url = URL.createObjectURL(blob)
  if (preview) window.open(url, '_blank', 'noopener,noreferrer')
  else { const link = document.createElement('a'); link.href = url; link.download = file.fileName; link.click() }
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
}

export async function listFolderTemplate(token: string): Promise<ProjectFolderTemplateNode[]> {
  const nodes = await requestJson<Array<Omit<ProjectFolderTemplateNode, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }>>('/api/folder-template', {}, token)
  return nodes.map(mapFolderTemplateNode)
}

export async function saveFolderTemplate(nodes: ProjectFolderTemplateNode[], token: string): Promise<ProjectFolderTemplateNode[]> {
  const saved = await requestJson<Array<Omit<ProjectFolderTemplateNode, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }>>('/api/folder-template', {
    method: 'PUT',
    body: JSON.stringify({ nodes: nodes.map(({ folderKey, name, sortOrder, inheritPermissions, permissions }) => ({ folderKey, name, sortOrder, inheritPermissions, permissions: permissions.map(rule => ({ ...rule, principalType: rule.principalType === 'Role' ? 0 : 1 })) })) }),
  }, token)
  return saved.map(mapFolderTemplateNode)
}

function mapFolderPurpose(value: string | number): ProjectFolder['purpose'] {
  return typeof value === 'string' ? value as ProjectFolder['purpose'] : ['Root', 'MechanicalRoot', 'ElectricalRoot', 'ProjectContainer', 'Release', 'Standard'][value] as ProjectFolder['purpose']
}

function mapFolderPermission(rule: Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }): FolderPermissionRule {
  return { ...rule, principalType: rule.principalType === 0 || rule.principalType === 'Role' ? 'Role' : 'User' }
}

function mapProjectFolder(folder: Omit<ProjectFolder, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }): ProjectFolder {
  return { ...folder, purpose: mapFolderPurpose(folder.purpose), permissions: (folder.permissions ?? []).map(mapFolderPermission) }
}

function mapFolderTemplateNode(node: Omit<ProjectFolderTemplateNode, 'purpose' | 'permissions'> & { purpose: string | number; permissions?: Array<Omit<FolderPermissionRule, 'principalType'> & { principalType: string | number }> }): ProjectFolderTemplateNode {
  return { ...node, purpose: mapFolderPurpose(node.purpose), permissions: (node.permissions ?? []).map(mapFolderPermission) }
}

export async function loadBomSourceData(projectId: string, token: string): Promise<BomItem[]> {
  return (await requestJson<ApiBomItem[]>(`/api/projects/${projectId}/bom-source-data`, {}, token)).map(mapBomItem)
}

export type BomHierarchyMetric = { projectId: string; kind: 'Standard' | 'NonStandard' | 'Electrical'; itemCount: number; effectiveCount: number; unresolvedCount: number; version?: string; releasedAt?: string; longLeadPublishedAt?: string; longLeadPublished?: boolean }
export function readBomHierarchyOverview(projectId: string, token: string) {
  return requestJson<Array<{ projectId: string; categories: BomHierarchyMetric[]; headers: import('./types').ProjectBomHeader[]; error?: string }>>(`/api/projects/${projectId}/bom-headers/overview`, {}, token)
}

export async function loadProjectWorkspace(projectId: string, token: string, includeSourceData = true, permissions: readonly string[] = [], tabs?: readonly string[], knownProject?: ProjectSummary): Promise<ProjectWorkspaceData> {
  const mappedProject = knownProject ?? mapProject(await withApiContext('项目详情', requestJson<ApiProject>(`/api/projects/${projectId}`, {}, token)))
  const project = { id: projectId }
  const resourcePermissions = projectCenterPermissions(mappedProject, permissions)
  const canView = (tab: string) => (!tabs || tabs.includes(tab)) && canViewProjectTab(resourcePermissions, tab)
  if (!mappedProject.canReadContent) {
    return { project: mappedProject, moduleErrors: [], root: emptyProjectRoot(project), hasDocuments: false, documents: [], documentRelations: [], folders: [], standardBom: [], nonStandardBom: [], unclassifiedBom: [], electricalBom: [], bomSourceData: [], bomEmptyDeclarations: [], bomVersions: [], bomBaselines: [], drawingReviews: [], materialCodeApplications: [], releasePackages: [], releasePackage: null }
  }

  const mechanical = canView('bom') && canAccessBomRows(resourcePermissions, 'Standard')
  const electricalAllowed = canView('bom') && canAccessBomRows(resourcePermissions, 'Electrical')
  const anyBom = mechanical || electricalAllowed
  const generalReleases = canView('release') && canReadGeneralReleases(resourcePermissions)
  const moduleErrors: ProjectWorkspaceData['moduleErrors'] = []
  async function recover<T>(module: string, tab: ProjectWorkspaceData['moduleErrors'][number]['tab'], request: Promise<T>, fallback: T): Promise<T> {
    try {
      return await request
    } catch (error) {
      if (error instanceof PdmApiError && error.status === 401) throw error
      moduleErrors.push({ module, tab, message: error instanceof Error ? error.message : '读取失败', status: error instanceof PdmApiError ? error.status : undefined })
      return fallback
    }
  }
  const [documentWorkspace, folders, standard, nonStandard, unclassified, electrical, sourceData, bomEmptyDeclarations, bomVersions, bomBaselines, drawingReviews, materialCodeApplications, releasePackages] = await Promise.all([
    canView('documents') ? recover('图档工作区', 'documents', withApiContext('图档工作区', loadProjectDocumentWorkspace(project.id, token)), { root: emptyProjectRoot(project), hasDocuments: false, documents: [], documentRelations: [] } as ProjectDocumentWorkspaceData) : Promise.resolve({ root: emptyProjectRoot(project), hasDocuments: false, documents: [], documentRelations: [] } as ProjectDocumentWorkspaceData),
    canView('files') ? recover('项目文件夹', 'files', listProjectFolders(project.id, token), [] as ProjectFolder[]) : Promise.resolve([]),
    mechanical ? recover('标准件BOM', 'bom', loadBomSummary(project.id, 'Standard', token), [] as BomItem[]) : Promise.resolve([]),
    mechanical ? recover('非标件BOM', 'bom', loadBomSummary(project.id, 'NonStandard', token), [] as BomItem[]) : Promise.resolve([]),
    mechanical ? recover('待分类BOM', 'bom', loadBomSummary(project.id, 'Unclassified', token), [] as BomItem[]) : Promise.resolve([]),
    electricalAllowed ? recover('电气件BOM', 'bom', loadBomSummary(project.id, 'Electrical', token), [] as BomItem[]) : Promise.resolve([]),
    includeSourceData && mechanical ? recover('BOM源数据', 'bom', requestJson<ApiBomItem[]>(`/api/projects/${project.id}/bom-source-data`, {}, token), [] as ApiBomItem[]) : Promise.resolve([] as ApiBomItem[]),
    anyBom ? recover('空BOM声明', 'bom', requestJson<BomEmptyDeclaration[]>(`/api/projects/${project.id}/boms/empty-declarations`, {}, token), [] as BomEmptyDeclaration[]) : Promise.resolve([]),
    anyBom ? recover('BOM版本', 'bom', listBomVersions(project.id, token), [] as BomVersion[]) : Promise.resolve([]),
    generalReleases ? recover('制造基线', 'release', listBomBaselines(project.id, token), [] as ManufacturingBomBaseline[]) : Promise.resolve([]),
    canView('documents') ? recover('图纸审核', 'documents', listDrawingReviews(project.id, token), [] as DrawingReviewPackage[]) : Promise.resolve([]),
    generalReleases ? recover('料号申请', 'release', listMaterialCodeApplications(token, project.id), [] as MaterialCodeApplication[]) : Promise.resolve([]),
    canView('release') ? recover('发布记录', 'release', listReleasePackages(project.id, token, resourcePermissions), [] as ReleasePackageSummary[]) : Promise.resolve([]),
  ])

  return {
    project: mappedProject,
    moduleErrors,
    ...documentWorkspace,
    folders,
    standardBom: standard,
    nonStandardBom: nonStandard,
    unclassifiedBom: unclassified,
    electricalBom: electrical,
    bomSourceData: sourceData.map(mapBomItem).filter(item => electricalAllowed || item.kind !== 'Electrical'),
    bomEmptyDeclarations: bomEmptyDeclarations.filter(item => item.kind === 'Electrical' ? electricalAllowed : mechanical),
    bomVersions: bomVersions.filter(item => item.kind === 'Electrical' ? electricalAllowed : mechanical),
    bomBaselines,
    drawingReviews,
    materialCodeApplications,
    releasePackages,
    releasePackage: releasePackages[0] ?? null,
  }
}

export async function loadProjectDocumentWorkspace(projectId: string, token: string): Promise<ProjectDocumentWorkspaceData> {
  const index = await withApiContext('图档工作区', requestJson<ApiDocument[] | {
    currentDocuments: ApiDocument[]; libraryDocuments: ApiDocument[]; documentRelations: DocumentModelDrawingRelation[]; referenceRoot: ApiReferenceNode | null
  }>(`/api/projects/${projectId}/folder-documents`, { headers: plmHeader(documentViewHeader, 'workspace') }, token))
  // 兼容尚未更新的服务端；新服务端一次返回当前工作区索引，不传整族目录。
  const [documents, libraryDocuments, documentRelations, referenceRoot] = !Array.isArray(index)
    ? [index.currentDocuments, index.libraryDocuments, index.documentRelations, index.referenceRoot] as const
    : await Promise.all([
    withApiContext('项目图档', requestJson<ApiDocument[]>(`/api/projects/${projectId}/documents`, {}, token)),
    Promise.resolve(index),
    withApiContext('图档关系', requestJson<DocumentModelDrawingRelation[]>(`/api/projects/${projectId}/document-relations`, {}, token)),
    withApiContext('引用结构', requestJson<ApiReferenceNode | null>(`/api/projects/${projectId}/reference-tree`, {}, token).catch(error => {
      if (error instanceof PdmApiError && error.status === 404) return null
      throw error
    })),
  ])
  const documentsById = new Map([...documents, ...libraryDocuments].map((document) => [document.id, document]))
  const documentsByFileName = uniqueDocumentsByFileName(documentsById.values())
  const snapshotVersionsByFileName = referenceRoot ? uniqueSnapshotVersionsByFileName(referenceRoot) : new Map<string, string>()
  const referenceTree = referenceRoot
    ? reconcileCurrentReferenceTree(mapReferenceNode(referenceRoot, documentsById, documentsByFileName, snapshotVersionsByFileName, true), documentsById, documentRelations)
    : emptyProjectRoot({ id: projectId })
  return {
    root: referenceTree,
    hasDocuments: documents.length > 0,
    documents: libraryDocuments.map(mapManagedDocument),
    documentRelations,
  }
}

export async function readFolderDocumentIndex(projectId: string, token: string): Promise<{ documentCounts: Record<string, number>; legacyDocuments?: ManagedDocument[] }> {
  const value = await requestJson<ApiDocument[] | { documentCounts: Record<string, number> }>(`/api/projects/${projectId}/folder-documents`, { headers: plmHeader(documentViewHeader, 'counts') }, token)
  if (!Array.isArray(value)) return value
  const documentCounts: Record<string, number> = {}
  value.forEach(item => { if (item.folderId) documentCounts[item.folderId] = (documentCounts[item.folderId] ?? 0) + 1 })
  return { documentCounts, legacyDocuments: value.map(mapManagedDocument) }
}

export async function readFolderDocuments(projectId: string, folderId: string, token: string): Promise<ManagedDocument[]> {
  return (await requestJson<ApiDocument[]>(`/api/projects/${projectId}/folder-documents`, { headers: plmHeader(folderIdHeader, folderId) }, token)).map(mapManagedDocument)
}

function mapManagedDocument(document: ApiDocument): ManagedDocument {
  return {
    drawingVersion: document.drawingVersion,
    drawingVersionNumber: document.drawingVersionNumber,
    publishedVersion: document.publishedVersion,
    id: document.id,
    projectId: document.projectId,
    folderId: document.folderId ?? undefined,
    drawingNumber: document.drawingNumber,
    name: document.name,
    fileName: document.fileName,
    kind: mapDocumentKind(document.kind),
    state: document.state ?? document.lifecycleState ?? 'Work',
    revision: document.storedVersionCount === 0 ? '—' : revisionDisplay(document.revision),
    rowVersion: document.rowVersion ?? 1,
    storedVersionCount: document.storedVersionCount ?? undefined,
    checkedOutBy: document.checkedOutBy ?? undefined,
    checkoutSessionId: document.checkoutSessionId ?? undefined,
    checkedOutAt: document.checkedOutAt ?? undefined,
    checkoutMachine: document.checkoutMachine ?? undefined,
    checkoutLastHeartbeatAt: document.checkoutLastHeartbeatAt ?? undefined,
    checkoutLeaseExpiresAt: document.checkoutLeaseExpiresAt ?? undefined,
    checkoutReleaseRequestedBy: document.checkoutReleaseRequestedBy ?? undefined,
    checkoutReleaseRequestedAt: document.checkoutReleaseRequestedAt ?? undefined,
    updatedAt: document.updatedAt,
    deletedAt: document.deletedAt ?? undefined,
    deletedBy: document.deletedBy ?? undefined,
    deleteReason: document.deleteReason ?? undefined,
    purgedAt: document.purgedAt ?? undefined,
  }
}

function emptyProjectRoot(project: Pick<ApiProject, 'id'>): DocumentNode {
  return {
    id: `project-${project.id}`,
    drawingNumber: '—',
    name: '尚未关联SolidWorks图档',
    fileName: '',
    kind: 'Assembly',
    configuration: '—',
    quantity: 0,
    version: '—',
    status: 'Normal',
    children: [],
  }
}

function mapProject(project: ApiProject): ProjectSummary {
  const locationParts = project.vaultLocation.split(/[\\/]/).filter(Boolean)
  return {
    permissionSchemaVersion: project.permissionSchemaVersion,
    id: project.id,
    code: project.code,
    name: project.name,
    owner: project.owner,
    stage: project.isActive ? '进行中' : '已停用',
    vaultName: locationParts.slice(-1)[0] ?? project.vaultLocation,
    vaultLocation: project.vaultLocation,
    releaseLocation: project.releaseLocation,
    projectAlias: project.projectAlias ?? undefined,
    organizationId: project.organizationId ?? undefined,
    organizationName: project.organizationName ?? undefined,
    projectTypeCode: project.projectTypeCode ?? undefined,
    equipmentTypeCode: project.equipmentTypeCode ?? undefined,
    customerCode: project.customerCode ?? undefined,
    customerName: project.customerName ?? undefined,
    customerProjectSequence: project.customerProjectSequence ?? undefined,
    deviceModel: project.deviceModel ?? undefined,
    signedDate: project.signedDate ?? undefined,
    isSpecialInitiation: project.isSpecialInitiation ?? false,
    ...(project.productFilters ? { productFilters: project.productFilters } : {}),
    sourceApplicationId: project.sourceApplicationId ?? undefined,
    sourceApplicationNumber: project.sourceApplicationNumber ?? undefined,
    deliveryDate: project.deliveryDate ?? undefined,
    historicalUpdatedDate: project.historicalUpdatedDate ?? undefined,
    historicalRemarks: project.historicalRemarks ?? undefined,
    createdAt: project.createdAt ?? undefined,
    quantity: project.quantity ?? 1,
    parentProjectId: project.parentProjectId ?? undefined,
    rootProjectId: project.rootProjectId ?? undefined,
    childSequence: project.childSequence ?? undefined,
    bomItemCategoryCode: project.bomItemCategoryCode ?? undefined,
    serialNumbers: project.serialNumbers ?? [],
    responsibleUsers: project.responsibleUsers ?? (project.owner ? [project.owner] : []),
    executionUnitId: project.executionUnitId ?? undefined,
    executionUnitName: project.executionUnitName ?? undefined,
    primaryProjectManager: project.primaryProjectManager ?? undefined,
    collaborativeProjectManagers: project.collaborativeProjectManagers ?? [],
    designLead: project.designLead ?? undefined,
    designLeads: project.designLeads?.length ? project.designLeads : project.designLead ? [project.designLead] : [],
    designers: project.designers ?? [],
    phaseOwners: project.phaseOwners ?? {},
    effectiveProjectPermissions: project.effectiveProjectPermissions ?? [],
    documentCount: project.documentCount ?? undefined,
    modelDocumentCount: project.modelDocumentCount ?? undefined,
    drawingDocumentCount: project.drawingDocumentCount ?? undefined,
    hasUnreceivedNonStandardRelease: project.hasUnreceivedNonStandardRelease ?? false,
    latestPurchasedBomPublishedAt: project.latestPurchasedBomPublishedAt ?? undefined,
    hasReleaseAttention: project.hasReleaseAttention ?? false,
    latestPublishedAt: project.latestPublishedAt ?? undefined,
    businessStatus: project.businessStatus ?? undefined,
    rootDocumentCheckedOutBy: project.rootDocumentCheckedOutBy ?? undefined,
    canAssignExecutionUnit: project.canAssignExecutionUnit ?? false,
    canManageMainStaffing: project.canManageMainStaffing ?? false,
    canReassignPrimaryManager: project.canReassignPrimaryManager ?? false,
    canAssignDesigners: project.canAssignDesigners ?? false,
    canManagePhaseOwners: project.canManagePhaseOwners ?? false,
    canAssignChildProjectManager: project.canAssignChildProjectManager ?? false,
    canAssignCustomProjectPositions: project.canAssignCustomProjectPositions ?? false,
    canReadContent: project.canReadContent ?? true,
  }
}

function mapReferenceNode(
  node: ApiReferenceNode,
  documentsById: Map<string, ApiDocument>,
  documentsByFileName: Map<string, ApiDocument>,
  snapshotVersionsByFileName: Map<string, string>,
  isRoot = false,
): DocumentNode {
  const referenceStatus = mapReferenceStatus(node.status)
  const embedded = !isRoot && referenceStatus === 'Virtual'
  const document = embedded ? undefined : node.documentId
    ? documentsById.get(node.documentId)
    : documentsByFileName.get(normalizedFileName(node.fileName))
  const documentId = embedded ? undefined : node.documentId ?? document?.id
  const hasStoredVersion = document?.storedVersionCount !== 0
  const latestVersion = document && hasStoredVersion ? revisionDisplay(document.revision) : '—'
  const capturedVersion = revisionDisplay(node.revision)
  const structureVersion = isRoot && document
    ? latestVersion
    : capturedVersion === '—'
      ? snapshotVersionsByFileName.get(normalizedFileName(node.fileName)) ?? '—'
      : capturedVersion
  const seenInstancePaths = new Set<string>()
  const auxiliaryIds = new Set<string>()
  const physicalIds = new Set((node.children ?? []).filter(child => child.role !== 1 && child.role !== 'ExternalFileDependency').map(child => child.documentId).filter(Boolean))
  const children = (node.children ?? [])
    .filter((child) => {
      if ((child.role === 1 || child.role === 'ExternalFileDependency') && child.documentId) {
        if (physicalIds.has(child.documentId) || auxiliaryIds.has(child.documentId)) return false
        auxiliaryIds.add(child.documentId)
      }
      const instancePath = child.instancePath.trim().toLocaleLowerCase('zh-CN')
      if (!instancePath) return true
      if (seenInstancePaths.has(instancePath)) return false
      seenInstancePaths.add(instancePath)
      return true
    })
    .map((child) => mapReferenceNode(child, documentsById, documentsByFileName, snapshotVersionsByFileName, false))
  return {
    id: node.nodeId || node.instancePath,
    structureIndexPending: node.structureIndexPending,
    instancePath: node.instancePath,
    isVirtualGroup: isRoot && !node.documentId && node.instancePath === 'project' && !node.fileName,
    documentId: documentId ?? undefined,
    drawingNumber: document?.drawingNumber ?? node.fileName.replace(/\.[^.]+$/, ''),
    name: isRoot && !node.documentId && node.instancePath === 'project' && !node.fileName ? '项目装配体（汇总）' : document?.name || meaningfulReferenceName(node.displayName, node.fileName),
    fileName: node.fileName,
    kind: mapDocumentKind(node.kind),
    configuration: node.configuration || '默认',
    quantity: node.quantity,
    version: document ? latestVersion : structureVersion,
    drawingVersion: document?.drawingVersion,
    drawingVersionNumber: document?.drawingVersionNumber,
    publishedVersion: document?.publishedVersion,
    snapshotVersion: structureVersion,
    versionAlignment: document && hasStoredVersion ? classifyVersionAlignment(latestVersion, structureVersion) : undefined,
    // A reference snapshot records the checkout owner at capture time. It is
    // historical metadata and must not be presented as the current edit state.
    checkedOutBy: document?.checkedOutBy ?? undefined,
    lifecycleState: document?.state ?? document?.lifecycleState ?? 'Work',
    status: embedded ? 'Virtual' : documentId ? hasStoredVersion ? referenceStatus : 'Unarchived' : 'Unregistered',
    children,
  }
}

function meaningfulReferenceName(displayName: string, fileName: string) {
  const fallback = fileName.replace(/\.[^.]+$/, '')
  const name = displayName?.trim()
  return !name || name.includes('/') || name.includes('\\') ? fallback : name
}

function uniqueDocumentsByFileName(documents: Iterable<ApiDocument>): Map<string, ApiDocument> {
  const unique = new Map<string, ApiDocument>()
  const ambiguous = new Set<string>()
  for (const document of documents) {
    const key = normalizedFileName(document.fileName)
    if (!key || ambiguous.has(key)) continue
    const existing = unique.get(key)
    if (existing && existing.id !== document.id) {
      unique.delete(key)
      ambiguous.add(key)
    } else {
      unique.set(key, document)
    }
  }
  return unique
}

function uniqueSnapshotVersionsByFileName(root: ApiReferenceNode): Map<string, string> {
  const versions = new Map<string, Set<string>>()
  const visit = (node: ApiReferenceNode) => {
    const key = normalizedFileName(node.fileName)
    const version = revisionDisplay(node.revision)
    if (key && version !== '—') {
      const candidates = versions.get(key) ?? new Set<string>()
      candidates.add(version)
      versions.set(key, candidates)
    }
    for (const child of node.children ?? []) visit(child)
  }
  visit(root)
  return new Map([...versions]
    .filter(([, candidates]) => candidates.size === 1)
    .map(([key, candidates]) => [key, [...candidates][0]]))
}

function normalizedFileName(value: string): string {
  return (value ?? '').trim().replace(/\\/g, '/').split('/').slice(-1)[0]?.toLocaleLowerCase('zh-CN') ?? ''
}

function reconcileCurrentReferenceTree(
  root: DocumentNode,
  documentsById: Map<string, ApiDocument>,
  relations: DocumentModelDrawingRelation[],
): DocumentNode {
  const drawingsByModelId = new Map<string, ApiDocument[]>()
  for (const relation of relations) {
    const drawing = documentsById.get(relation.drawingDocumentId)
    if (!drawing || mapDocumentKind(drawing.kind) !== 'Drawing') continue
    const drawings = drawingsByModelId.get(relation.modelDocumentId) ?? []
    if (!drawings.some(candidate => candidate.id === drawing.id)) drawings.push(drawing)
    drawingsByModelId.set(relation.modelDocumentId, drawings)
  }

  const visit = (node: DocumentNode): DocumentNode => {
    const drawingIds = new Set<string>()
    let children = node.children.map(visit).filter(child => {
      if (child.kind !== 'Drawing' || !child.documentId) return true
      if (drawingIds.has(child.documentId)) return false
      drawingIds.add(child.documentId)
      return true
    })
    if (node.documentId && node.kind !== 'Drawing') {
      const relatedDrawings = drawingsByModelId.get(node.documentId) ?? []
      const relatedDrawingsById = new Map(relatedDrawings.map(drawing => [drawing.id, drawing]))
      children = children.map((child) => {
        const drawing = child.kind === 'Drawing' && child.documentId
          ? relatedDrawingsById.get(child.documentId)
          : undefined
        if (!drawing) return child

        const hasStoredVersion = drawing.storedVersionCount !== 0
        const drawingVersion = hasStoredVersion ? revisionDisplay(drawing.revision) : '—'
        return {
          ...child,
          drawingNumber: drawing.drawingNumber,
          name: drawing.name,
          fileName: drawing.fileName,
          version: drawingVersion,
          drawingVersion: drawing.drawingVersion,
          drawingVersionNumber: drawing.drawingVersionNumber,
          publishedVersion: drawing.publishedVersion,
          snapshotVersion: drawingVersion,
          versionAlignment: hasStoredVersion ? 'Synced' : undefined,
          checkedOutBy: drawing.checkedOutBy ?? undefined,
          lifecycleState: drawing.state ?? drawing.lifecycleState ?? 'Work',
          status: hasStoredVersion ? 'Normal' : 'Unarchived',
        }
      })
      const existingDrawingIds = new Set(children
        .filter(child => child.kind === 'Drawing' && child.documentId)
        .map(child => child.documentId))
      for (const drawing of relatedDrawings) {
        if (existingDrawingIds.has(drawing.id)) continue
        const hasStoredVersion = drawing.storedVersionCount !== 0
        const drawingVersion = hasStoredVersion ? revisionDisplay(drawing.revision) : '—'
        children.push({
          id: `drawing:${node.id}:${drawing.id}`,
          documentId: drawing.id,
          drawingNumber: drawing.drawingNumber,
          name: drawing.name,
          fileName: drawing.fileName,
          kind: 'Drawing',
          configuration: '工程图',
          quantity: 1,
          version: drawingVersion,
          drawingVersion: drawing.drawingVersion,
          drawingVersionNumber: drawing.drawingVersionNumber,
          publishedVersion: drawing.publishedVersion,
          snapshotVersion: drawingVersion,
          versionAlignment: hasStoredVersion ? 'Synced' : undefined,
          checkedOutBy: drawing.checkedOutBy ?? undefined,
          lifecycleState: drawing.state ?? drawing.lifecycleState ?? 'Work',
          status: hasStoredVersion ? 'Normal' : 'Unarchived',
          children: [],
        })
      }
    }
    return { ...node, children }
  }

  return visit(root)
}

function mapBomItem(item: ApiBomItem): BomItem {
  return {
    copiedFromBomItemId: item.copiedFromBomItemId ?? undefined,
    copiedFromReleasePackageId: item.copiedFromReleasePackageId ?? undefined,
    isSummaryQuantity:item.isSummaryQuantity ?? false,
    isPublishedInBom: item.isPublishedInBom ?? undefined,
    historicalBaselineUnchanged: item.historicalBaselineUnchanged ?? undefined,
    bomPublishedVersion: item.bomPublishedVersion ?? undefined,
    relationOptionId: item.relationOptionId ?? undefined,
    files: item.files ?? undefined,
    nameplateContent: item.nameplateContent ?? undefined,
    displayRevision: item.displayRevision ?? undefined,
    maintainedItem: item.maintainedItem ? mapBomItem(item.maintainedItem) : undefined,
    summaryItemIds: item.summaryItemIds ?? undefined,
    masterFilledFields: item.masterFilledFields ?? undefined,
    summaryFingerprint: item.summaryFingerprint ?? undefined,
    releaseTrackingId: item.releaseTrackingId ?? undefined,
    id: item.id,
    kind: typeof item.kind === 'number'
      ? ([undefined, 'Electrical', 'Standard', 'NonStandard', 'Unclassified', 'Virtual', 'ComponentDrawing'] as const)[item.kind]
      : item.kind as BomClassification | undefined,
    sequence: item.sequence,
    drawingNumber: item.drawingNumber,
    name: item.name,
    quantity: item.quantity,
    unit: item.unit,
    material: item.material ?? undefined,
    specification: item.specification ?? undefined,
    remark: item.remark ?? undefined,
    brand: item.brand ?? undefined,
    surfaceTreatment: item.surfaceTreatment ?? undefined,
    heatTreatment: item.heatTreatment ?? undefined,
    weight: item.weight ?? undefined,
    isWearPart: item.isWearPart ?? false,
    inventoryReplacementMaterialCode: item.inventoryReplacementMaterialCode ?? undefined,
    inventoryReplacementOriginalMaterialCode: item.inventoryReplacementOriginalMaterialCode ?? undefined,
    inventoryReplacementOriginalMaterialCodes: item.inventoryReplacementOriginalMaterialCodes ?? undefined,
    impactStage: item.impactStage === 'Assembly' || item.impactStage === 'Commissioning' ? item.impactStage : undefined,
    revision: item.revision,
    complete: item.isComplete,
    sourceDocumentId: item.sourceDocumentId ?? undefined,
    sourceConfiguration: item.sourceConfiguration ?? undefined,
    sourceInstancePath: item.sourceInstancePath ?? undefined,
    isHistoricalRestricted: item.isHistoricalRestricted,
    historicalRestrictionLabel: item.historicalRestrictionLabel ?? undefined,
    sourceQuantityState: item.sourceQuantityState ?? undefined,
    source: ['U9History', 'Auto', 'MaterialRelation', 'EngineeringKit', 'Summary', 'MaterialCopy'].includes(item.source ?? '') ? item.source as BomItem['source'] : 'Manual',
    relationMainBomItemId: item.relationMainBomItemId ?? undefined,
    relationAllocations: normalizedRelationAllocations(item.relationAllocations),
    engineeringKitRelationAllocations: normalizedRelationAllocations(item.engineeringKitRelationAllocations),
    engineeringKitReferenceId: item.engineeringKitReferenceId ?? undefined,
    engineeringKitId: item.engineeringKitId ?? undefined,
    engineeringKitRevisionId: item.engineeringKitRevisionId ?? undefined,
    engineeringKitCode: item.engineeringKitCode ?? undefined,
    engineeringKitVersionNumber: item.engineeringKitVersionNumber ?? undefined,
    engineeringKitComponentId: item.engineeringKitComponentId ?? undefined,
    engineeringKitComponentOptional: item.engineeringKitComponentOptional ?? false,
    manuallyOverridden: item.isManuallyOverridden ?? false,
    pendingRemoval: item.isPendingRemoval ?? false,
    pendingClassification: item.isPendingClassification ?? false,
    manualUnmatched: item.isManualUnmatched ?? false,
    manuallyRetained: item.isManuallyRetained ?? false,
    manuallyExcluded: item.isManuallyExcluded ?? false,
    releaseExcluded: item.isReleaseExcluded ?? false,
    releaseReviewTokens: item.releaseReviewTokens,
    releaseConfirmation: item.releaseConfirmation,
    releaseExclusionReason: item.releaseExclusionReason ?? undefined,
    reconciliationStatus: item.reconciliationStatus ?? undefined,
    reconciliationNote: item.reconciliationNote ?? undefined,
    reconciliationUpdatedBy: item.reconciliationUpdatedBy ?? undefined,
    reconciliationUpdatedAt: item.reconciliationUpdatedAt ?? undefined,
    deletedAt: item.deletedAt ?? undefined,
    deletedBy: item.deletedBy ?? undefined,
    deleteReason: item.deleteReason ?? undefined,
    propertyWritebackStatus: typeof item.propertyWritebackStatus === 'string' ? item.propertyWritebackStatus as BomItem['propertyWritebackStatus'] : undefined,
  }
}

function drawingReviewEnum<T extends string>(value: string | number, values: readonly T[]): T {
  return typeof value === 'number' ? values[value] : value as T
}

function mapDrawingReviewPackage(review: ApiDrawingReviewPackage): DrawingReviewPackage {
  const packageStates = ['InReview', 'PendingSupervisorApproval', 'ChangesRequested', 'WritingProperties', 'Approved', 'Stale', 'Withdrawn'] as const
  const targetStates = ['Pending', 'ChangesRequested', 'Approved', 'Marked', 'NotRequired'] as const
  const targets = ['Model3D', 'Drawing2D'] as const
  const severities = ['Note', 'Blocking'] as const
  const markupStates = ['Open', 'Resolved'] as const
  return {
    ...review,
    state: drawingReviewEnum(review.state, packageStates),
    items: review.items.map(item => ({
      ...item,
      modelState: drawingReviewEnum(item.modelState, targetStates),
      drawingState: drawingReviewEnum(item.drawingState, targetStates),
      effectiveModelVersionId: item.effectiveModelVersionId || item.modelResultVersionId || item.modelVersionId,
      effectiveDrawingVersionId: item.effectiveDrawingVersionId || item.drawingResultVersionId || item.drawingVersionId,
    })),
    markups: review.markups.map(markup => ({
      ...markup,
      target: drawingReviewEnum(markup.target, targets),
      severity: drawingReviewEnum(markup.severity, severities),
      state: drawingReviewEnum(markup.state, markupStates),
    })),
  }
}

export async function readAssignedBomRelease(task: MyApprovalTask, token: string) {
  const path = task.electricalApproval ? `/api/electrical-approval-tasks/${encodeURIComponent(task.id)}`
    : `/api/assigned-approvals/release/${encodeURIComponent(task.releasePackageId ?? '')}/${encodeURIComponent(task.id)}`
  const detail = await requestJson<{ release?: ApiReleasePackage; version?: number; removedItems?: ApiBomItem[] }>(path, { cache: 'no-store' }, token)
  if (!detail.release || detail.release.id !== task.releasePackageId) throw new Error('当前审批单已变化，请刷新待办。')
  return { path, version: detail.version, release: mapReleasePackage(detail.release), removedItems: (detail.removedItems ?? []).map(mapBomItem) }
}

function mapReleasePackage(releasePackage: ApiReleasePackage): ReleasePackageSummary {
  const state = releaseState(releasePackage.state)
  const approvalTasks = [...(releasePackage.approvalTasks ?? [])].sort((left, right) => (left.stepOrder ?? 0) - (right.stepOrder ?? 0))
  const currentTaskId = approvalTasks.find(task => !(task.decidedAt || task.decisionBy || task.decision !== null && task.decision !== undefined))?.id
  const decisionOf = (task: ApiApprovalTask) => typeof task.decision === 'number'
    ? (task.decision === 0 ? 'Approved' : task.decision === 1 ? 'Rejected' : undefined)
    : task.decision
  const rejectedOrder = approvalTasks.find(task => decisionOf(task) === 'Rejected')?.stepOrder
  const steps: ApprovalStep[] = approvalTasks.map((task) => {
    const stage = task.stepName?.trim() || '审批节点（名称待补充）'
    const done = Boolean(task.decidedAt || task.decisionBy || task.decision !== null && task.decision !== undefined)
    const current = !done && currentTaskId === task.id && ['审批中', '工艺审核', '待批准'].includes(state)
    const decision = decisionOf(task)
    const skipped = !done && rejectedOrder !== undefined && (task.stepOrder ?? 0) > rejectedOrder
    const autoSkipped = decision === 'Approved' && task.isSubmitterSkipped === true
    const status = autoSkipped ? 'auto-skipped' : decision === 'Approved' ? 'approved' : decision === 'Rejected' ? 'rejected' : skipped ? 'skipped' : current ? 'current' : 'waiting'
    const decisionTime = task.decidedAt ? formatDate(task.decidedAt) : ''
    const at = decisionTime ? ` · ${decisionTime}` : ''
    return {
      id: task.id,
      stage,
      assignee: task.assignee,
      participants: task.participants,
      status,
      detail: autoSkipped ? `${task.comment?.trim() || '发起人与审批人相同，自动跳过'}${at}`
        : decision === 'Approved' ? `已同意${at}`
        : decision === 'Rejected' ? `已退回${at}`
          : skipped ? '本轮未到达' : '待处理',
      decision: task.decision ?? undefined,
      decisionBy: task.decisionBy ?? undefined,
      // 自动跳过的原因已在节点详情中展示，不作为人工处理意见重复显示。
      comment: autoSkipped ? undefined : task.comment ?? undefined,
      stepOrder: task.stepOrder,
      emergencySubstitute: task.isEmergencySubstitute ?? false,
      emergencyReason: task.emergencyReason ?? undefined,
    }
  })

  steps.push({
    id: 'production-release',
    stage: '生产发包',
    assignee: '生产部',
    status: state === '已发布' ? 'done' : state === '发布中' ? 'current' : state === '已退回' ? 'skipped' : 'waiting',
    detail: state === '已退回' ? '本轮未到达' : releasePackage.publishedAt ? formatDate(releasePackage.publishedAt) : '审批后自动推送',
  })

  return {
    plannedOutsidePurchase: releasePackage.plannedOutsidePurchase && {
      ...releasePackage.plannedOutsidePurchase,
      items: releasePackage.plannedOutsidePurchase.items.map(row => ({ ...row, kind: mapBomVersionKind(row.kind) })),
    },
    drawingReview: releasePackage.drawingReview,
    id: releasePackage.id, number: releasePackage.number, state, steps,
    rootDocumentId: releasePackage.rootDocumentId,
    publishedPath: releasePackage.publishedPath ?? undefined, publishError: releasePackage.publishError ?? undefined,
    executionPhase: releasePackage.executionPhase ?? undefined,
    previewState: releasePackage.previewState ?? undefined, previewError: releasePackage.previewError ?? undefined,
    previewAttempts: releasePackage.previewAttempts ?? 0, previewUpdatedAt: releasePackage.previewUpdatedAt ?? undefined,
    canResumePreviewRetry: releasePackage.canResumePreviewRetry === true,
    changeNumber: releasePackage.changeNumber ?? undefined, changeReason: releasePackage.changeReason ?? undefined,
    effectiveSerialFrom: releasePackage.effectiveSerialFrom ?? undefined, effectiveSerialTo: releasePackage.effectiveSerialTo ?? undefined,
    standardBomRevision: releasePackage.standardBomRevision ?? undefined, nonStandardBomRevision: releasePackage.nonStandardBomRevision ?? undefined,
    electricalBomRevision: releasePackage.electricalBomRevision ?? undefined,
    scope: mapReleaseScope(releasePackage.scope),
    workflowCode: releasePackage.workflowCode ?? undefined,
    workflowVersion: releasePackage.workflowVersion ?? 0,
    selectedBomItemIds: releasePackage.selectedBomItemIds ?? [],
    versionBindings: releasePackage.versionBindings,
    includedInAssessment: releasePackage.includedInAssessment,
    drawingDocumentCount: releasePackage.drawingDocumentCount,
    confirmedRemovedBomItemIds: releasePackage.confirmedRemovedBomItemIds ?? [],
    relatedOplIssueIds: releasePackage.relatedOplIssueIds ?? [],
    setSelection: releasePackage.setSelection,
    createsManufacturingBaseline: releasePackage.createsManufacturingBaseline ?? true,
    locksDocuments: releasePackage.locksDocuments ?? true,
    wholeSetMultiplier: releasePackage.wholeSetMultiplier ?? 1,
    drawingPriority: releasePackage.drawingPriority ?? 'Normal',
    drawingRequiredOn: releasePackage.drawingRequiredOn ?? null,
    drawingDeliveryOverrides: releasePackage.drawingDeliveryOverrides ?? {},
    bomItemDeliveryOverrides: releasePackage.bomItemDeliveryOverrides ?? {},
    electricalDraftEditBase: releasePackage.electricalDraftEditBase,
    changeReasonSelections: releasePackage.changeReasonSelections ?? [],
    formalSupplementPolicySnapshotted: releasePackage.formalSupplementPolicySnapshotted ?? false,
    formalSupplementMaximumCount: releasePackage.formalSupplementMaximumCount ?? null,
    formalSupplementValidDays: releasePackage.formalSupplementValidDays ?? null,
    standardBomVersionId: releasePackage.standardBomVersionId ?? undefined,
    nonStandardBomVersionId: releasePackage.nonStandardBomVersionId ?? undefined,
    electricalBomVersionId: releasePackage.electricalBomVersionId ?? undefined,
    standardBomSnapshot: mapReleaseMechanicalSnapshot(releasePackage, 'Standard'),
    nonStandardBomSnapshot: mapReleaseMechanicalSnapshot(releasePackage, 'NonStandard'),
    electricalBomSnapshot: (releasePackage.electricalBomSnapshot ?? []).map(mapBomItem),
    createdAt: releasePackage.createdAt ?? undefined,
    publishedAt: releasePackage.publishedAt ?? undefined,
  }
}

function mapReleaseMechanicalSnapshot(packageData: ApiReleasePackage, kind: 'Standard' | 'NonStandard') {
  const snapshot = kind === 'Standard' ? packageData.standardBomSnapshot : packageData.nonStandardBomSnapshot
  if (snapshot?.length || mapReleaseScope(packageData.scope) !== 'LegacyCombined') return (snapshot ?? []).map(mapBomItem)
  return (packageData.mechanicalBomSnapshot ?? []).flatMap(item => {
    const mapped = mapBomItem(item)
    const historicalKind = item.kind === 0 || item.kind === 'Mechanical' ? 'NonStandard' : mapped.kind
    return historicalKind === kind ? [{ ...mapped, kind }] : []
  })
}

function mapBomVersionState(value: string | number): BomVersionState {
  if (typeof value === 'string') return value as BomVersionState
  return ['Draft', 'InReview', 'Released', 'Obsolete'][value] as BomVersionState
}

function mapBomVersionKind(value: string | number): Exclude<BomKind, 'Unclassified'> {
  if (typeof value === 'string') return value as Exclude<BomKind, 'Unclassified'>
  return value === 2 ? 'Standard' : value === 3 ? 'NonStandard' : 'Electrical'
}

function mapBomVersion(version: ApiBomVersion): BomVersion {
  return { ...version, kind: mapBomVersionKind(version.kind), state: mapBomVersionState(version.state), items: version.items.map(mapBomItem) }
}

export function mapApiReleasePackage(releasePackage: ApiReleasePackage): ReleasePackageSummary {
  return mapReleasePackage(releasePackage)
}

function revisionDisplay(revision?: ApiRevision | null): string {
  if (!revision) return '—'
  if (revision.display) return revision.display
  if (revision.isReleased && revision.baseRevision) return revision.baseRevision
  const work = `W${revision.workIteration ?? 1}`
  return revision.baseRevision ? `${revision.baseRevision}-${work}` : work
}

function mapDocumentKind(value: number | string): DocumentKind {
  if (typeof value === 'string') return value === 'Drawing' ? 'Drawing' : value === 'Part' ? 'Part' : 'Assembly'
  return value === 1 ? 'Part' : value === 2 ? 'Drawing' : 'Assembly'
}

function mapReferenceStatus(value: number | string): ReferenceStatus {
  if (typeof value === 'string') return value as ReferenceStatus
  return (['Normal', 'Suppressed', 'Hidden', 'Lightweight', 'Virtual', 'Missing'][value] ?? 'Normal') as ReferenceStatus
}

function releaseState(value: number | string): string {
  const name = typeof value === 'number'
    ? ['草稿', '审批中', '审批中', '已退回', '发布中', '已发布', '发布失败'][value]
    : ({ Draft: '草稿', ProcessReview: '审批中', Approval: '审批中', Rejected: '已退回', Publishing: '发布中', Published: '已发布', PublishFailed: '发布失败' } as Record<string, string>)[value]
  return name ?? String(value)
}

function formatDate(value: string): string {
  return new Intl.DateTimeFormat('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' }).format(new Date(value))
}

export function postDesktopMessage(type: string, payload?: unknown): void {
  window.chrome?.webview?.postMessage({ type, payload })
}

export function supplementProjectSettlement(projectId: string, input: { lines: import('./projectBudget').SettlementLine[]; expectedRowVersion: number }, token: string): Promise<ProjectBudget> {
  return requestJson<ProjectBudget>(`/api/projects/${projectId}/budget/settlement`, { method: 'PUT', body: JSON.stringify(input) }, token)
}
export function saveProjectBonusRate(projectId: string, input: { rate: number; expectedRowVersion: number }, token: string): Promise<ProjectBudget> {
  return requestJson<ProjectBudget>(`/api/projects/${projectId}/budget/bonus-rate`, { method: 'PUT', body: JSON.stringify(input) }, token)
}
export function addProjectBudgetNote(projectId: string, input: { category: string; content: string; expectedRowVersion: number }, token: string): Promise<ProjectBudget> {
  return requestJson<ProjectBudget>(`/api/projects/${projectId}/budget/notes`, { method: 'POST', body: JSON.stringify(input) }, token)
}
export function getProjectBudget(projectId: string, token: string): Promise<ProjectBudget> {
  return requestJson<ProjectBudget>(`/api/projects/${projectId}/budget`, {}, token)
}
export function submitBudgetAddition(id: string, body: FormData, token: string) {
  return requestJson<import('./projectBudget').BudgetAdditionView>(`/api/project-applications/${id}/budget-additions`, { method: 'POST', body }, token)
}
export async function downloadBudgetAddition(source: { applicationId: string } | { projectId: string }, id: string, fileName: string, token: string) {
  const target = await chooseDownloadFile(fileName)
  const path = 'applicationId' in source ? `project-applications/${source.applicationId}/budget-additions` : `projects/${source.projectId}/budget/additions`
  const response = await fetch(`${apiBase}/api/${path}/${id}/file`, { headers: authenticatedHeaders(token), cache: 'no-store' })
  if (!response.ok) throw new PdmApiError('追加预算附件下载失败，请核对权限或文件状态。', response.status)
  await saveDownload(await response.blob(), fileName, target)
}
export function saveProjectBudget(projectId: string, input: { lines: BudgetLine[]; expectedRowVersion: number; orderCategories: Record<string, string>; adjustThroughId?: string }, token: string): Promise<ProjectBudget> {
  return requestJson<ProjectBudget>(`/api/projects/${projectId}/budget`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export interface QualityInspectionRecord { id: string; projectId: string; kind: 'incoming' | 'assembly' | 'preAcceptance' | 'finalAcceptance'; station: string; title: string; remark: string | null; fileName: string; fileLength: number; sha256: string; uploadedBy: string; uploadedAt: string }
export function readQualityInspections(projectId: string, token: string): Promise<QualityInspectionRecord[]> {
 return requestJson<QualityInspectionRecord[]>(`/api/projects/${projectId}/quality-inspections`, {}, token)
}
export async function uploadQualityInspection(projectId: string, kind: string, station: string, title: string, remark: string, file: File, token: string): Promise<QualityInspectionRecord> {
 const sha256 = await sha256Hex(await file.arrayBuffer())
 const session = await requestJson<{ id: string; chunkSize: number }>(`/api/projects/${projectId}/quality-inspection-uploads`, { method: 'POST', body: JSON.stringify({ fileName: file.name, totalLength: file.size, sha256, kind }) }, token)
 for (let index = 0; index < Math.ceil(file.size / session.chunkSize); index++) {
  const response = await fetch(`${apiBase}/api/uploads/sessions/${session.id}/chunks/${index}`, { method: 'PUT', headers: authenticatedHeaders(token), body: file.slice(index * session.chunkSize, (index + 1) * session.chunkSize) })
  if (!response.ok) throw new PdmApiError('检验文件上传失败', response.status)
 }
 return requestJson<QualityInspectionRecord>(`/api/projects/${projectId}/quality-inspection-uploads/${session.id}/complete`, { method: 'POST', body: JSON.stringify({ kind, station, title, remark }) }, token)
}
export async function readQualityInspectionFile(id: string, token: string, preview = false): Promise<Blob> {
 const response = await fetch(`${apiBase}/api/quality-inspections/${id}/download?preview=${preview}`, { headers: authenticatedHeaders(token) })
 if (!response.ok) throw new PdmApiError('检验文件读取失败', response.status)
 return response.blob()
}
export function getBudgetAssessments(projectId: string, token: string): Promise<import('./projectBudget').AssessmentDirectory> {
  return requestJson(`/api/projects/${projectId}/budget/assessments`, {}, token)
}
export function saveBudgetAssessment(projectId: string, input: import('./projectBudget').SaveBudgetAssessmentInput, token: string): Promise<import('./projectBudget').AssessmentDirectory> {
  return requestJson(`/api/projects/${projectId}/budget/assessments`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function readQualityUploadAccess(projectId: string, token: string): Promise<string[]> {
 return requestJson<string[]>(`/api/projects/${projectId}/quality-upload-access`, {}, token)
}

export function saveAssessmentLaborRates(projectId: string, input: { rates: Record<string, number | null>; expectedRowVersion: number }, token: string): Promise<import('./projectBudget').AssessmentDirectory> {
  return requestJson(`/api/projects/${projectId}/budget/assessments/labor-rates`, { method: 'PUT', body: JSON.stringify(input) }, token)
}

export function getApprovalEmergencyCapability(taskId: string, token: string): Promise<{ canDecide: boolean }> {
  return requestJson(`/api/approval-tasks/${taskId}/emergency-capability`, {}, token)
}
export function getValidationEmergencyCapability(taskId: string, token: string, scope = ''): Promise<{ canDecide: boolean }> {
  return requestJson(`/api${scope}/validation-plan-approval-tasks/${taskId}/emergency-capability`, {}, token)
}
export function emergencyDecideValidationPlan(taskId: string, decision: 'Approved' | 'Rejected', reason: string, token: string, scope = ''): Promise<ProjectValidationPlan> {
  return requestJson(`/api${scope}/validation-plan-approval-tasks/${taskId}/emergency-decision`, { method: 'POST', body: JSON.stringify({ decision: decision === 'Approved' ? 0 : 1, reason }) }, token)
}

export async function readCalendarTodos(from: string, to: string, token: string): Promise<UserNotification[]> {
  return requestJson(`/api/calendar-todos?${new URLSearchParams({ from, to })}`, {}, token)
}
export async function createUserTodo(input: { content: string; dueDate?: string; recipientUsernames: string[] }, token: string): Promise<UserNotification> {
  return requestJson('/api/todos', { method: 'POST', body: JSON.stringify(input) }, token)
}

export const listStockedMaterials = (input: { lowOnly?: boolean; cycle?: string; categoryId?: string; query?: string; brand?: string; page: number; pageSize: number }, token: string) =>
  requestJson<import('./stockedMaterials').StockedMaterialPage>(`/api/stocked-materials/?${new URLSearchParams(Object.entries(input).filter(([, value]) => value !== '' && value !== undefined).map(([key, value]) => [key, String(value)]))}`, {}, token)
export const addStockedMaterials = (categoryIds: string[], materialIds: string[], token: string) =>
  requestJson<void>('/api/stocked-materials/memberships', { method: 'POST', body: JSON.stringify({ categoryIds, materialIds }) }, token)
export const removeStockedMaterial = (materialId: string, categoryId: string | undefined, token: string) =>
  requestJson<void>(`/api/stocked-materials/${materialId}${categoryId ? `?categoryId=${encodeURIComponent(categoryId)}` : ''}`, { method: 'DELETE' }, token)
export const maintainStockedMaterial = (materialId: string, input: { safetyStockQuantity: number; reorderQuantity: number; expectedSyncedAt: string | null }, token: string) =>
  requestJson<import('./stockedMaterials').StockedMaterialSnapshot>(`/api/stocked-materials/${materialId}/plan`, { method: 'PUT', body: JSON.stringify(input) }, token)
export const refreshStockedMaterials = (token: string) => requestJson('/api/stocked-materials/refresh', { method: 'POST' }, token)
export const readStockedMaterialPlan = (materialId: string, token: string) => requestJson<import('./stockedMaterials').StockedMaterialSnapshot>(`/api/stocked-materials/${materialId}/read-plan`, { method: 'POST' }, token)
export const readStockedMaterialSettings = (token: string) => requestJson<import('./stockedMaterials').StockedMaterialSettingsView>('/api/stocked-materials/settings', {}, token)
export const saveStockedMaterialSettings = (settings: import('./stockedMaterials').StockedMaterialSettings, expectedRowVersion: number, token: string) =>
  requestJson<import('./stockedMaterials').StockedMaterialSettingsView>('/api/stocked-materials/settings', { method: 'PUT', body: JSON.stringify({ settings, expectedRowVersion }) }, token)

export interface ArchiveWarningPolicy { revision: number; blockAll: boolean; blockingCodes: string[]; maxBatchRequestMiB?: number | null }
export interface ArchiveWarningDefinition { code: string; name: string; source: string; supported: boolean; alwaysBlocks: boolean; diagnosticOnly?: boolean }
export const getArchiveWarningPolicy = (token: string) => requestJson<ArchiveWarningPolicy>('/api/archive-warning-policy', {}, token)
export const getArchiveWarningCatalog = (token: string) => requestJson<ArchiveWarningDefinition[]>('/api/archive-warning-policy/catalog', {}, token)
export const saveArchiveWarningPolicy = (policy: ArchiveWarningPolicy, token: string) => requestJson<ArchiveWarningPolicy>('/api/archive-warning-policy', { method: 'PUT', body: JSON.stringify(policy) }, token)

export interface MaterialBrand { id: string; name: string; isActive: boolean; rowVersion: number; previousNames: string[] }
export const listMaterialBrandCatalog = (token: string) => requestJson<MaterialBrand[]>('/api/material-brands', {}, token)
export const saveMaterialBrand = (id: string | undefined, input: { name: string; isActive: boolean; rowVersion?: number }, token: string) => requestJson<MaterialBrand>(id ? '/api/material-brands/' + id : '/api/material-brands', { method: id ? 'PUT' : 'POST', body: JSON.stringify(input) }, token)

export const listProjectActivities = (token: string, signal?: AbortSignal) => requestJson<import("./projectActivity").ProjectActivity[]>("/api/project-activities/mine", { signal }, token, 15000, "项目动态暂未更新，请稍后重试。")

export const readProjectReporting = (token: string, signal?: AbortSignal, refresh = false) =>
  requestJson<import('./projectReporting').ReportingData>(refresh ? '/api/project-report?refresh=true' : '/api/project-report', { signal }, token,
    120000, '项目报表读取失败，请稍后刷新重试。')

const projectFileFormPath = (projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, id?: string) =>
  '/api/projects/' + projectId + '/files/' + kind + (id ? '/' + id : '')

export async function downloadProjectFileFormTemplate(projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, fileName: string, token: string, signal?: AbortSignal) {
  const response = await fetch(`${apiBase}${projectFileFormPath(projectId, kind)}/template`, { headers: authenticatedHeaders(token), signal })
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    throw new PdmApiError(problem?.detail || '单据模板下载失败，请核对项目导出权限后重试。', response.status)
  }
  const blob = await response.blob()
  if (!signal?.aborted) await saveDownload(blob, fileName, null)
}

export async function downloadProjectAcceptanceExcel(projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, id: string, fileName: string, token: string) {
  const response = await fetch(`${apiBase}/api/projects/${projectId}/files/${kind}/${id}/excel`, { headers: authenticatedHeaders(token) })
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    throw new PdmApiError(problem?.detail || '验收单下载失败，请核对填写内容和项目导出权限。', response.status)
  }
  const url = URL.createObjectURL(await response.blob())
  const link = document.createElement('a')
  link.href = url
  link.download = fileName
  link.click()
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000)
}

export const listProjectFileForms = (projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, token: string, signal?: AbortSignal) =>
  requestJson<import('./projectFileForms').ProjectFileFormIndex>(projectFileFormPath(projectId, kind), { signal }, token)

export const readProjectFileForm = (projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, id: string, token: string) =>
  requestJson<import('./projectFileForms').ProjectFileForm>(projectFileFormPath(projectId, kind, id), {}, token)

export const saveProjectFileForm = (projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, id: string,
  input: { expectedRowVersion: number; data: import('./projectFileForms').ProjectFileFormData }, token: string) =>
  requestJson<import('./projectFileForms').ProjectFileForm>(projectFileFormPath(projectId, kind, id),
    { method: 'PUT', body: JSON.stringify(input) }, token, 60000, '草稿保存失败，请保留当前内容并重试。')

export const archiveProjectFileForm = (projectId: string, kind: import('./projectFileForms').ProjectFileFormKind, id: string,
  expectedRowVersion: number, token: string) =>
  requestJson<import('./projectFileForms').ProjectFileFormSummary>(projectFileFormPath(projectId, kind, id) + '/archive',
    { method: 'POST', body: JSON.stringify({ expectedRowVersion }) }, token, 120000, '生成存档失败，请检查项目文件目录后重试。')

export async function listReleaseDrawingReviews(projectId: string, token: string): Promise<ReleasePackageSummary[]> {
  return (await requestJson<ApiReleasePackage[]>(`/api/projects/${projectId}/release-drawing-reviews`, {}, token)).map(mapReleasePackage)
}
export async function decideReleaseDrawingNode(packageId: string, input: { approvalTaskId: string; roundId?: string; decision: 'Approved' | 'Rejected'; comment: string; businessNote?: string; emergencyReason?: string }, token: string, emergency = false) {
  return mapReleasePackage(await requestJson<ApiReleasePackage>(`/api/release-packages/${packageId}/drawing-review/node${emergency ? '/emergency' : ''}`, { method: 'POST', body: JSON.stringify({ ...input, decision: input.decision === 'Approved' ? 0 : 1 }) }, token))
}
