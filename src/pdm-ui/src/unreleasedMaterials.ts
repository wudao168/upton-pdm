import { h } from 'vue'
import { ElMessageBox } from 'element-plus'
import { requestJson } from './api'
import { bomQuantityText, type BomQuantities } from './bomQuantities'
import type { BomItem, ElectricalApprovalDetail, ReleasePackageSummary } from './types'

export type PendingKind = 'Standard' | 'NonStandard' | 'Electrical'
export const materialLabels = { Standard: '标准件', NonStandard: '非标件', Electrical: '电气件' } as const
export interface MaterialPendingLine extends BomQuantities {
  key: string
  kind: PendingKind
  code: string
  name: string
  itemIds: string[]
  remaining: number
  locked: boolean
  reason: string
  since: string
  days: number
  level: number
  status: string
  engineers: string[]
  engineerIds: string[]
  deadline?: string | null
  deferredUntil?: string | null
  delayReason?: string | null
  canDefer: boolean
  packageId?: string | null
  historical: boolean
}
export interface ProjectMaterials {
  projectId: string
  projectCode: string
  department: string
  version: number
  rows: MaterialPendingLine[]
  totals: (BomQuantities & { kind: PendingKind })[]
}
export interface MaterialSetup {
  companyId: string
  version: number
  policy: { todoDays: number; popupDays: number; riskDays: number }
}

const path = (id: string) => '/api/projects/' + id + '/unreleased-materials'
export const setupPath = '/api/notification-reminders/unreleased-materials'
export async function getPending(id: string, token: string) {
  const current = await requestJson<ProjectMaterials>(path(id), {}, token)
  if (current?.projectId !== id || !Array.isArray(current.rows)) throw new Error('未能核实当前项目的待发布清单。')
  return current
}
export const deferPending = (project: ProjectMaterials, keys: string[], reason: string, until: string, token: string) =>
  requestJson<void>(path(project.projectId) + '/defer', { method: 'POST',
    body: JSON.stringify({ keys, reason: reason.trim(), until, version: project.version }) }, token)

// 与旧版接口短暂并行时，只显示已有的待发布量，不将缺失的整类需求或发布量填成零。
export const pendingQuantityText = (row: MaterialPendingLine) => row.targetQuantity != null
  ? bomQuantityText(row) : row.remaining != null ? '待发布数量 ' + row.remaining : ''

type MaterialRelease = {
  readonly scope: ReleasePackageSummary['scope'] | ElectricalApprovalDetail['scope']
  readonly selectedBomItemIds?: readonly string[]
  readonly standardBomSnapshot?: readonly Pick<BomItem, 'id'>[]
  readonly nonStandardBomSnapshot?: readonly Pick<BomItem, 'id'>[]
  readonly electricalBomSnapshot?: readonly Pick<BomItem, 'id'>[]
}

export function omissions(rows: readonly MaterialPendingLine[], pkg: MaterialRelease) {
  const scope = pkg.scope ?? ''
  if (!/^(Standard|NonStandard|Electrical(?!Drawing)|LegacyCombined)/.test(scope)) return []
  const ids = new Set(pkg.selectedBomItemIds?.length ? pkg.selectedBomItemIds :
    [pkg.standardBomSnapshot, pkg.nonStandardBomSnapshot, pkg.electricalBomSnapshot]
      .flatMap(items => items?.map(r => r.id) ?? []))
  return rows.filter(r => !r.locked && (scope === 'LegacyCombined' || scope.startsWith(r.kind)) && r.itemIds.some(id => !ids.has(id)))
}

export async function checkMaterials(projectId: string, token: string, pkg?: ReleasePackageSummary) {
  const action = pkg ? '继续提交' : '继续完成'
  let message
  try {
    const project = await getPending(projectId, token)
    const remaining = pkg ? omissions(project.rows, pkg) : project.rows.filter(row => !row.locked)
    if (!remaining.length) return true
    message = h('div', [
      h('p', pkg ? '本次还有 ' + remaining.length + ' 项同类物料未纳入发布，请核对是否计划分批下发。'
        : '该项目还有 ' + remaining.length + ' 项物料未发布，可核对后继续完成终验收。'),
      h('div', { style: 'max-height:42vh;overflow:auto;line-height:1.9;overflow-wrap:anywhere' },
        remaining.map(r => h('div', [materialLabels[r.kind], r.code, r.name, r.reason, pendingQuantityText(r), r.days + ' 个工作日'].filter(Boolean).join(' · '))))])
  } catch {
    message = '暂时无法核实未发布物料，请在 BOM 中核对。你仍可以' + action + '。'
  }
  return ElMessageBox.confirm(message, pkg ? '核对本次发布范围' : '终验收物料核对',
    { confirmButtonText: action, cancelButtonText: '返回核对', type: 'warning' }).then(() => true, () => false)
}
