import { isNonStandardProduction } from './releaseScope'
import { u9UnitName } from './u9Units'

export type ProductionRoute = 'Self' | 'External'
export type ProductionMovementKind = 'ProductionReceived' | 'MachiningReceived' | 'Trace' | 'Pause' | 'Resume' | 'Cancelled' | 'TaskCancelled' | 'StageScrap' | 'Start' | 'MachiningCompleted' | 'PackingStarted' | 'Packed' | 'OutsideSent' | 'OutsideReturned'
  | 'ExternalDelivered' | 'ReworkDelivered' | 'ReworkReceived' | 'QualityReceived' | 'Pass' | 'ConcessionAccepted' | 'SupplierReturned' | 'Rework' | 'Scrap' | 'ReworkCompleted' | 'Issue' | `Step:${string}`

export interface ProductionLine {
  nameplateContent?: import('./projectNameplate').NameplateContent | null
  displayRevision?: string | null
  id: string
  materialKey: string
  drawingNumber: string
  materialCode?: string
  name: string
  revision: string
  unit: string
  requiredQuantity: number
  releaseDemandLimit?: number | null
  reductionPackageId?: string | null
  priority: string
  requiredOn?: string | null
  material?: string | null
  surfaceTreatment?: string | null
  heatTreatment?: string | null
  sourceDocumentId?: string | null
  sourceVersionId?: string | null
  sourceUnassignedQuantity?: number | null
  sourceBomItemIds?: string[]
}
export interface ProductionScheduleSlot { resourceGroupId: string; date: string; hours: number }
export interface ProductionLot {
  id: string
  lineId: string
  route: ProductionRoute
  quantity: number
  supplier?: string | null
  supplierId?: string | null
  assignee?: string | null
  promisedOn?: string | null
  paused: boolean
  frozen: boolean
  freezeReason?: string | null
  frozenByReleasePackageId?: string | null
  schedule: ProductionScheduleSlot[]
}
export interface ProductionMovement {
  cancelledPauseQuantity?: number
  id: string
  requestId: string
  lotId: string
  kind: string
  quantity: number
  actor: string
  occurredAt: string
  actorName?: string | null
  actorRoles?: string | null
  bindingId?: string | null
  post?: string | null
  workstationId?: string | null
  workstationName?: string | null
  resourceGroup?: string | null
  fromStage?: string | null
  toStage?: string | null
  resetsFlow?: boolean
  note?: string | null
  recipient?: string | null
  operationName?: string | null
  sourceKind?: string | null
  flowCredits?: { kind: string; quantity: number; resourceGroup?: string | null }[]
}
export type ProductionPackageFlow = 'Active' | 'Paused' | 'Offline' | 'Cancelled'
export type ProductionPackageAction = 'Pause' | 'Resume' | 'Offline' | 'Reopen' | 'Cancel'
export interface ProductionPackageEvent {
  action: ProductionPackageAction
  reason: string
  disposition?: string | null
  actorName?: string | null
  occurredAt: string
  remainingQuantity: number
  issuedQuantity: number
}
export interface ProductionPackagePreview {
  targetStatus: ProductionPackageFlow
  releasePackageId: string
  packageNumber: string
  action: ProductionPackageAction
  rowVersion: number
  lineCount: number
  lotCount: number
  remainingQuantity: number
  issuedQuantity: number
  requiresDisposition: boolean
  blockers: string[]
}
export interface ProductionPackageControl {
  action: ProductionPackageAction
  expectedRowVersion: number
  requestId: string
  reason: string
  disposition?: string
}
export interface ProductionTrackingSettings { enabled: boolean; rowVersion: number }
export const packageActionLabel: Record<ProductionPackageAction, string> = {
  Pause: '整包暂停', Resume: '整包恢复', Offline: '转线下执行', Reopen: '恢复跟踪', Cancel: '取消剩余生产需求',
}
export function packageFlowLabel(flow?: ProductionPackageFlow) {
  switch (flow) {
    case undefined: case 'Active': return ''
    case 'Paused': return '已暂停'
    case 'Offline': return '线下执行'
    case 'Cancelled': return '已取消'
    default: return '状态待核实'
  }
}
export interface ProductionReleaseState {
  flowStatus?: ProductionPackageFlow
  packageEvents?: ProductionPackageEvent[] | null
  flowMode?: 'ResourceOperations' | 'DepartmentHandover'
  flowNodes?: ProductionFlowNode[] | null
  releasePackageId: string
  projectId: string
  companyId: string
  projectCode: string
  projectName: string
  packageNumber: string
  scope: string | number
  publishedAt: string
  lines: ProductionLine[]
  lots: ProductionLot[]
  movements: ProductionMovement[]
  receivedBy?: string | null
  receivedAt?: string | null
  formalReleasePackageId?: string | null
  demandCancellations?: { requestId: string; reductionPackageId?: string | null; lineId: string; quantity: number; reason: string; actor: string; occurredAt: string }[]
}
export interface ProductionReleaseRecord { state: ProductionReleaseState; rowVersion: number }
export interface ProductionWorkstation { id: string; name: string; resourceGroup: string; isActive: boolean }
export interface ProductionPostBinding { id: string; subjectType: 'User' | 'Role'; subject: string; post: string; workstationIds: string[]; isActive: boolean; flowNodeId?: string | null }
export interface ProductionFlowNode { id: string; name: string; stage: string; post: string; kind: string; required: boolean; afterNodeId?: string | null }
export interface ProductionScanCatalog { companyId: string; workstations: ProductionWorkstation[]; bindings: ProductionPostBinding[]; rowVersion: number; flowMode?: 'ResourceOperations' | 'DepartmentHandover'; flowNodes?: ProductionFlowNode[] | null; controlRoleCodes?: string[]; labelWidthMm?: number; labelHeightMm?: number }
export interface ProductionScanAction { lotId: string; kind: ProductionMovementKind; label: string; remainingQuantity: number; bindingId: string; post: string; workstationId: string; workstationName: string; resourceGroup: string; sourceKind?: string | null; sourceName?: string | null; pausedQuantity?: number }
export interface ProductionScanContext { actions: ProductionScanAction[]; hint: string; relatedDemands?: ProductionScanResult[]; canControl?: boolean; canCancelUnassignedDemand?: boolean; controlCancellationHint?: string; canPrintLabels?: boolean; labelWidthMm?: number; labelHeightMm?: number }

export type ProductionBatchControlKind = 'Pause' | 'Resume' | 'TaskCancelled' | 'Cancelled'
export interface ProductionBatchControlInput {
  kind: ProductionBatchControlKind
  items: { lotId: string; sourceKind: string | null; quantity: number }[]
  reason: string
  requestId: string
  expectedRowVersion: number
}
export const productionPosts: Record<string, string> = { Reception: '生产签收', Machining: '机加', Packing: '包装', QualityReceiving: '质检收料', Inspection: '质量检验', Issue: '领用', SupplyChain: '供应链流转', MachiningReception: '机加主管接图', Trace: '资源组追溯（非必经）', Control: '流程管理' }
// 旧分配记录把路线编码写进了备注。其他环节的人工原文保持不变。
export function productionMovementNote(note?: string | null, kind = 'Assigned', displayName?: (account: string) => string) {
  if (kind === 'Assigned') return note === 'External' ? '外协分配' : note === 'Self' ? '自制分配' : note
  if (!note || kind !== 'AllocationChanged') return note
  // 仅处理由 AllocationNote 写入的固定字段。供应商、日期和手填原因均保留原文。
  const name = (value: string) => value === '—' ? value : displayName?.(value) || '姓名待补充'
  return note.replace(/^(\S+ [\d.,]+ → \S+ [\d.,]+；供应商：[^；]*；负责人：)([^；]*?) → ([^；]*)(?=；承诺日期：)/,
    (_, prefix, before, after) => `${prefix}${name(before)} → ${name(after)}`)
}

export const productionMovementLabels: Record<string, string> = { MachiningReceived: '机加主管接图', Trace: '资源组扫码追溯', Pause: '暂停流程', Resume: '恢复流程', ProductionReceived: '生产签收', Start: '机加开工', MachiningCompleted: '机加完工', PackingStarted: '包装接收', Packed: '包装完成／交检', QualityReceived: '质检收料', Pass: '检验合格', ConcessionAccepted: '让步接收', SupplierReturned: '供应商退货', Rework: '检验返工', Scrap: '检验报废', ReworkCompleted: '返工完成', ReworkDelivered: '重新交货', ReworkReceived: '重新收货', ReworkPromiseChanged: '调整返工交期', Issue: '确认领用', OutsideSent: '中间委外送出', OutsideReturned: '中间委外返回', ExternalDelivered: '外协交货', Assigned: '分配批次', Scheduled: '确认排程', AllocationChanged: '修改分配', PromiseChanged: '调整承诺日期', Cancelled: '取消业务需求', TaskCancelled: '取消加工任务', StageScrap: '环节报废', Transferred: '转新版' }
export function selfProductionState(state: ProductionReleaseState, matches: (lot: ProductionLot) => boolean = () => true): ProductionReleaseState | undefined {
  return routeProductionState(state, 'Self', matches)
}
export function externalProductionState(state: ProductionReleaseState, matches: (lot: ProductionLot) => boolean = () => true): ProductionReleaseState | undefined {
  return routeProductionState(state, 'External', matches)
}
function routeProductionState(state: ProductionReleaseState, route: ProductionRoute, matches: (lot: ProductionLot) => boolean = () => true): ProductionReleaseState | undefined {
  const lots = state.lots.filter(lot => lot.route === route && matches(lot))
  if (!lots.length) return undefined
  const quantities = new Map<string, number>()
  for (const lot of lots) quantities.set(lot.lineId, (quantities.get(lot.lineId) ?? 0) + lot.quantity
    - movementTotal(state, lot.id, 'Scrap') - movementTotal(state, lot.id, 'TaskCancelled'))
  const lotIds = new Set(lots.map(lot => lot.id))
  return { ...state, lots, lines: state.lines.filter(line => quantities.has(line.id))
    .map(line => ({ ...line, requiredQuantity: quantities.get(line.id)!, sourceUnassignedQuantity: unassignedQuantity(state, line) })),
  movements: state.movements.filter(item => lotIds.has(item.lotId)) }
}
export interface UpdateProductionAllocation {
  lotId: string; route: ProductionRoute; quantity: number; supplier?: string; supplierId?: string | null
  assignee?: string; promisedOn?: string | null; reason: string; requestId: string; expectedRowVersion: number
}
export interface BatchProductionAllocation extends Omit<UpdateProductionAllocation, 'lotId' | 'quantity'> { lineIds: string[] }
export function allocationChangeBlockReason(state: ProductionReleaseState, lot: ProductionLot) {
  if (lot.frozen || lot.paused) return '该批次已冻结或暂停，请先处理后再修改分配。'
  return state.movements.some(item => item.lotId === lot.id && !['Assigned', 'Scheduled', 'PromiseChanged', 'AllocationChanged', 'ProductionReceived'].includes(item.kind))
    ? '该批次已有加工、交付、取消或转版记录，不能修改分配。' : ''
}
export interface ProductionReleaseSummary {
  flowStatus?: ProductionPackageFlow
  allowedPackageActions?: ProductionPackageAction[]
  releasePackageId: string
  projectId: string
  projectCode: string
  projectName: string
  packageNumber: string
  scope: ProductionReleaseState['scope']
  publishedAt: string
  receivedAt?: string | null
  hasReleaseAttention?: boolean
  hasUnscheduledProduction?: boolean
  drawingDocumentCount?: number | null
  status: string
  totalLines: number
  totalQuantity: number
  qualifiedLines: number
  issuedLines: number
  urgentLines: number
  priorityLines: number
  firstRequiredOn?: string | null
  forecastOn?: string | null
  atRiskLines: number
  unplannedLines: number
}
export interface ProductionProject { id: string; code: string; name: string; packages: ProductionReleaseSummary[] }

export interface ProductionCapacityDay { resourceGroupId: string; date: string; availableHours: number }
export interface ProductionCapacityUsage extends ProductionCapacityDay { committedHours: number }
export interface ProductionCapacityView {
  calendar: { companyId: string; rowVersion: number; days: ProductionCapacityDay[] }
  usage: ProductionCapacityUsage[]
}
export interface ProductionScanResult {
  releasePackageId: string
  lineId: string
  lotId?: string | null
  packageNumber: string
  drawingNumber: string
  name: string
  revision: string
  status: string
  requiredQuantity?: number | null
  unassignedQuantity?: number | null
  lotQuantity?: number | null
  unit?: string | null
  isSupplement?: boolean
  relatedToLineId?: string | null
}

/** 最近记录和完整流水按同一客户端时区显示，业务日期不在此转换。 */
export function productionEventTime(value: string, format: 'full' | 'short' = 'full') {
  const date = new Date(value)
  if (!Number.isFinite(date.getTime())) return '—'
  if (format === 'full') return date.toLocaleString('zh-CN', { hour12: false })
  const two = (part: number) => String(part).padStart(2, '0')
  return `${two(date.getMonth() + 1)}-${two(date.getDate())} ${two(date.getHours())}:${two(date.getMinutes())}`
}

export function productionScanQuantityLabel(item: ProductionScanResult) {
  if (item.requiredQuantity == null) return ''
  const quantity = item.lotQuantity != null ? `批次数量 ${item.lotQuantity}` : `${item.isSupplement ? '增补需求' : '原需求'} ${item.requiredQuantity}`
  return `${quantity}${item.unit ? ` ${u9UnitName(item.unit)}` : ''}${item.unassignedQuantity ? `；待分配 ${item.unassignedQuantity}` : ''}；${item.status}`
}

/** 可在内网 HTTP 页面使用；此处不能依赖仅安全上下文可用的 randomUUID。 */
export function productionRequestId() {
  const bytes = new Uint8Array(16)
  if (globalThis.crypto?.getRandomValues) globalThis.crypto.getRandomValues(bytes)
  else for (let i = 0; i < bytes.length; i++) bytes[i] = Math.floor(Math.random() * 256)
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

export function movementTotal(state: ProductionReleaseState, lotId: string, kind: string) {
  return activeProductionMovements(state, lotId).filter(item => item.kind === kind || kind === 'Scrap' && item.kind === 'StageScrap')
    .reduce((total, item) => total + item.quantity, 0)
}
function activeProductionMovements(state: ProductionReleaseState, lotId: string) {
  let reset = -1
  for (let index = state.movements.length - 1; index >= 0; index--)
    if (state.movements[index]!.lotId === lotId && state.movements[index]!.resetsFlow) { reset = index; break }
  return state.movements.slice(reset + 1).filter(item => item.lotId === lotId)
}
export function lotStage(state: ProductionReleaseState, lot: ProductionLot) {
  if (state.flowStatus === 'Cancelled') return '已取消'
  const sum = (kind: string) => movementTotal(state, lot.id, kind)
  const reworkSettled = sum('ReworkCompleted') + activeProductionMovements(state, lot.id)
    .reduce((total, item) => total + (item.flowCredits || []).filter(credit => credit.kind === 'ReworkCompleted').reduce((value, credit) => value + credit.quantity, 0), 0)
  const demand = lot.quantity - sum('Cancelled') - sum('Transferred') - sum('TaskCancelled')
  const held = new Map<string, number>()
  for (const movement of activeProductionMovements(state, lot.id)) {
    if (!movement.sourceKind) continue
    const delta = movement.kind === 'Pause' ? movement.quantity
      : movement.kind === 'Resume' ? -movement.quantity : -(movement.cancelledPauseQuantity ?? 0)
    if (delta) held.set(movement.sourceKind, Math.max(0, (held.get(movement.sourceKind) ?? 0) + delta))
  }
  const paused = [...held.values()].reduce((total, quantity) => total + quantity, 0)
  if (state.flowMode === 'DepartmentHandover' && lot.route === 'Self') {
    const nodes = state.flowNodes?.filter(node => node.required), terminal = nodes?.[nodes.length - 1]
    const outstanding = Math.max(0, demand - sum(terminal?.kind || 'Issue') - sum('Scrap'))
    if (demand <= 0) return sum('TaskCancelled') > 0 ? '加工任务已取消' : sum('Transferred') > 0 ? '已转版' : '已取消'
    if (outstanding <= 0) return sum('Scrap') >= demand ? '已报废' : sum('Scrap') > 0 ? '批次结束／含报废'
      : sum('TaskCancelled') > 0 ? '批次结束／含任务取消' : sum('Cancelled') > 0 ? '已取消剩余流程' : terminal?.stage || '领料完成'
    if (lot.paused) return '已暂停'
    if (paused > 0) return '部分暂停'
    if (lot.frozen) return '变更待处理'
    if (nodes?.length) {
      if (sum('Rework') > reworkSettled) return '返工中'
      const completed = (kind: string) => kind === 'ProductionReceived' ? Math.max(sum(kind), sum('Start'))
        : kind === 'MachiningReceived' ? Math.max(sum(kind), sum('Start')) : kind === 'PackingStarted' ? Math.max(sum(kind), sum('Packed')) : sum(kind)
      return [...nodes].reverse().find(node => completed(node.kind) > 0)?.stage || `待${nodes[0]!.name}`
    }
    if (qualifiedQuantity(state, lot) + sum('Scrap') >= demand) return '质检完成'
    if (sum('Rework') > reworkSettled) return '返工中'
    if (sum('QualityReceived') > 0) return '质检'
    if (sum('PackingStarted') > 0 || sum('Packed') > 0) return '包装'
    if (sum('MachiningReceived') > 0 || sum('Start') > 0) return '机加'
    return sum('ProductionReceived') > 0 ? '排产' : '待生产经理接图'
  }
  if (demand <= 0) return sum('TaskCancelled') > 0 ? '加工任务已取消' : '已取消／转版'
  if (lot.frozen) return '变更待处理'
  if (lot.paused) return '已暂停'
  if (paused > 0) return '部分暂停'
  if (sum('Scrap') >= demand) return '已报废'
  if (sum('Issue') + sum('Scrap') >= demand) return sum('Scrap') > 0 ? '已领用／含报废' : '已领用'
  if (qualifiedQuantity(state, lot) + sum('Scrap') >= demand) return sum('Scrap') > 0 ? '质检完成／含报废' : '质检完成／合格待领'
  if (lot.route === 'External' && isNonStandardProduction(state.scope) && !state.lines.find(line => line.id === lot.lineId)?.nameplateContent) {
    const used = (source: string) => activeProductionMovements(state, lot.id)
      .filter(m => m.sourceKind === source && !['Pause', 'Resume'].includes(m.kind))
      .reduce((total, m) => total + m.quantity, 0)
    if (sum('Rework') > reworkSettled + sum('ReworkDelivered')) return '返工待交货'
    if (sum('ReworkDelivered') > sum('ReworkReceived') + used('ReworkDelivered')) return '返工待收货'
    if (sum('ReworkReceived') > used('ReworkReceived')) return '待复检'
  } else if (sum('Rework') > reworkSettled) return '返工中'
  if (sum('QualityReceived') > 0) return '质检中'
  if (sum('Packed') > 0 || sum('ExternalDelivered') > 0) return '待质检收料'
  if (sum('PackingStarted') > 0) return '包装中'
  if (lot.route === 'External') return '外协待交货'
  const groups = [...new Set(lot.schedule.map(slot => slot.resourceGroupId))]
  const groupSum = (kind: string, group: string) => activeProductionMovements(state, lot.id)
    .filter(item => item.kind === kind && (!item.resourceGroup || item.resourceGroup.toLocaleLowerCase() === group.toLocaleLowerCase())).reduce((total, item) => total + item.quantity, 0)
  if (Math.min(...(groups.length ? groups : ['']).map(group => groupSum('MachiningCompleted', group))) >= demand) return '待包装'
  if (sum('Start') > 0) return '机加中'
  if (lot.schedule.length) return '已排产／待开工'
  return sum('ProductionReceived') > 0 ? '生产已签收／待排产' : '待生产签收'
}
export function lineTotal(state: ProductionReleaseState, lineId: string, kind: string) {
  return state.lots.filter(lot => lot.lineId === lineId)
    .reduce((total, lot) => total + (kind === 'Pass' ? qualifiedQuantity(state, lot) : movementTotal(state, lot.id, kind)), 0)
}

export function qualifiedQuantity(state: ProductionReleaseState, lot: ProductionLot) {
  const removed = activeProductionMovements(state, lot.id).filter(item => item.sourceKind === 'Pass'
    && ['Scrap', 'StageScrap', 'TaskCancelled', 'Cancelled', 'Transferred'].includes(item.kind)).reduce((total, item) => total + item.quantity, 0)
  return Math.max(0, Math.min(lot.quantity - movementTotal(state, lot.id, 'Cancelled') - movementTotal(state, lot.id, 'Transferred') - movementTotal(state, lot.id, 'TaskCancelled'),
    movementTotal(state, lot.id, 'Pass') - removed))
}

export function unassignedQuantity(state: ProductionReleaseState, line: ProductionLine) {
  if (state.flowStatus === 'Cancelled') return 0
  if (line.sourceUnassignedQuantity != null) return line.sourceUnassignedQuantity
  return Math.max(0, effectiveDemand(state, line) - assignedQuantity(state, line))
}
export function assignedLotQuantity(state: ProductionReleaseState, lot: ProductionLot) {
  if (state.flowStatus === 'Cancelled') return movementTotal(state, lot.id, 'Issue')
  return Math.max(0, lot.quantity - movementTotal(state, lot.id, 'Scrap') - movementTotal(state, lot.id, 'TaskCancelled')
    - movementTotal(state, lot.id, 'Transferred') - movementTotal(state, lot.id, 'Cancelled'))
}
function assignedQuantity(state: ProductionReleaseState, line: ProductionLine) {
  return state.lots.filter(lot => lot.lineId === line.id).reduce((sum, lot) => sum + assignedLotQuantity(state, lot), 0)
}
export function isProductionLineOpen(state: ProductionReleaseState, line: ProductionLine) {
  const remaining = effectiveDemand(state, line)
  return remaining - lineTotal(state, line.id, 'Issue') > 1e-9
    || state.lots.some(lot => lot.lineId === line.id && lot.frozen)
    || (line.releaseDemandLimit != null && assignedQuantity(state, line) > remaining)
}
export function isProductionLotOpen(state: ProductionReleaseState, lot: ProductionLot) {
  if (state.flowStatus === 'Cancelled') return false
  const remaining = Math.max(0, lot.quantity - movementTotal(state, lot.id, 'Cancelled') - movementTotal(state, lot.id, 'Transferred')
    - movementTotal(state, lot.id, 'TaskCancelled') - movementTotal(state, lot.id, 'Scrap'))
  return remaining - movementTotal(state, lot.id, 'Issue') > 1e-9
}
export function lineState(state: ProductionReleaseState, line: ProductionLine) {
  if (state.flowStatus === 'Cancelled') return '已取消'
  if (state.lots.some(lot => lot.lineId === line.id && lot.frozen)) return '变更待处理'
  if (line.releaseDemandLimit != null) {
    const required = effectiveDemand(state, line)
    if (assignedQuantity(state, line) > required) return '变更待处理'
    if (required === 0) return '变更已结案'
    if (lineTotal(state, line.id, 'Issue') >= required) return '已领用'
  }
  if (unassignedQuantity(state, line) > 0 && state.lots.some(lot => lot.lineId === line.id
    && movementTotal(state, lot.id, 'Scrap') + movementTotal(state, lot.id, 'TaskCancelled') > 0)) return '数量不足，待补齐'
  const demand = effectiveDemand(state, line)
  if ((state.demandCancellations || []).some(item => item.lineId === line.id) && lineTotal(state, line.id, 'Issue') >= demand) return '变更已结案'
  if (state.flowMode === 'DepartmentHandover' && lineTotal(state, line.id, 'Issue') >= demand)
    return lineTotal(state, line.id, 'Cancelled') + lineTotal(state, line.id, 'Transferred') > 0 ? '变更已结案' : '领料完成'
  if (state.flowMode === 'DepartmentHandover') {
    const stages = [...new Set(state.lots.filter(lot => lot.lineId === line.id).map(lot => lotStage(state, lot)))]
    return stages.length > 1 ? '分批流转' : stages[0] || '待分配'
  }
  if (lineTotal(state, line.id, 'Issue') >= line.requiredQuantity) return '已领用'
  if (lineTotal(state, line.id, 'Issue') + lineTotal(state, line.id, 'Transferred')
    + lineTotal(state, line.id, 'Cancelled') >= line.requiredQuantity)
    return lineTotal(state, line.id, 'Transferred') > 0 ? '已转新版'
      : lineTotal(state, line.id, 'Issue') > 0 ? '变更后已领用' : '已取消剩余需求'
  if (lineTotal(state, line.id, 'Pass') >= demand) return '质检完成／合格待领'
  const lots = state.lots.filter(lot => lot.lineId === line.id)
  if (lots.some(lot => lot.frozen)) return '变更待处理'
  const stages = [...new Set(lots.map(lot => lotStage(state, lot)))]
  return stages.length > 1 ? '分批流转' : stages[0] || '待分配'
}

export function effectiveDemand(state: ProductionReleaseState, line: ProductionLine) {
  if (state.flowStatus === 'Cancelled') return lineTotal(state, line.id, 'Issue')
  const limit = line.releaseDemandLimit != null && line.sourceUnassignedQuantity == null
    ? line.releaseDemandLimit - (state.demandCancellations || []).filter(item => item.lineId === line.id
      && item.reductionPackageId === line.reductionPackageId).reduce((sum, item) => sum + item.quantity, 0)
    : line.requiredQuantity
  return Math.max(0, Math.min(limit, line.requiredQuantity - lineTotal(state, line.id, 'Cancelled') - lineTotal(state, line.id, 'Transferred')
    - (line.sourceUnassignedQuantity != null ? 0 : (state.demandCancellations || []).filter(item => item.lineId === line.id).reduce((sum, item) => sum + item.quantity, 0))))
}

export function productionPriority(value: string) {
  return value === 'Urgent' ? '紧急' : value === 'Priority' ? '加急' : '普通'
}
