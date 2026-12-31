import { requestJson } from './api'
import { deliveryRate } from './supplyDeliveryOverview'
import type { SupplyTraceTarget } from './productionSupply'

export type MonthValues = Record<string, number>
interface Option { key: string; label: string }
export interface MonthGroup extends Option {
  counts: MonthValues; units: Record<string, MonthValues>
  owner?: string; collaborators: string[]; categories: string[]
}
export interface MonthSummary {
  filters: { projects: Option[]; suppliers: Option[]; owners: { username: string; displayName: string }[]
    categories: string[]; directoryVisible: boolean }
  total: MonthGroup; projects: MonthGroup[]; suppliers: MonthGroup[]; trend: MonthGroup[]
  delays: { issueType: string; party: string; batches: number }[]
}
export interface MonthRow extends SupplyTraceTarget {
  project: string; package: string; drawing: string; revision: string; name: string; supplier: string; unit: string
  quantity: number; original?: string; promise?: string; fullReceipt?: string; reworkPromise?: string
  stage: string; review?: string; canTrace: boolean; values: MonthValues
  movement?: { id?: string; date: string; result: string; quantity: number; roundId?: string; round?: number; reason?: string }
}
export interface MonthPage { page: number; pageSize: number; total: number; rows: MonthRow[] }
export interface MonthReport { month: string; cutoff: string; summary?: MonthSummary; details?: MonthPage }
export type MonthFilters = { project: string; supplier: string; category: string; owner: string; priority: string; search: string }
export type Drill = { metric: string; project?: string; supplier?: string; unit?: string; issueType?: string; party?: string }
export function readSupplyMonth(token: string, month: string, filters: MonthFilters, signal: AbortSignal, drill?: Drill, page = 1) {
  const params = new URLSearchParams({ month: month + '-01' })
  for (const [key, value] of Object.entries({ ...filters, ...drill })) if (value) params.set(key, value)
  if (drill) params.set('page', String(page))
  return requestJson<MonthReport>('/api/production-tracking/supply/monthly?' + params, { signal }, token)
}

export const monthTabs = ['月度交付', '逾期分析', '质检分析', '供应商绩效'] as const
export type MonthTab = typeof monthTabs[number]
export const titles: Record<string, string> = {
  projects: '下发项目', urgentProjects: '加急项目', normalProjects: '普通项目', batches: '关联批次',
  due: '应交批次', deliveredBatches: '首交批次', receivedBatches: '首收批次', full: '首收齐套',
  delivered: '首交', received: '首收', redelivered: '重交', rereceived: '重收',
  originalRate: '原承诺兑现率', latestRate: '最新承诺兑现率', originalSample: '原承诺样本', latestSample: '最新承诺样本',
  originalOnTime: '原承诺准时', latestOnTime: '最新承诺准时', missingPromise: '收齐缺交期',
  pending: '待交批次', overdue: '逾期未交', initialOverdue: '首交逾期', reworkOverdue: '返工逾期',
  unconfirmed: '交期待确认', awaitingReceipt: '已交待收', late: '延期完成', avgDelay: '平均延期', maxDelay: '最大延期',
  inspected: '首检数量', reinspected: '复检数量', firstPass: '首检合格', repass: '复检合格',
  firstRate: '首检合格率', reRate: '复检合格率', pass: '普通合格', conceded: '让步接收', returned: '退货',
  rework: '返工数量', firstRework: '首检返工', rejectedAgain: '复检再返工', scrap: '质检报废', unclear: '判定来源待核',
  rounds: '退回轮次', reworkBatches: '返工批次', judged: '质检判定', problems: '问题判定', problemRate: '质量问题率',
  contacts: '催办次数', changes: '改期次数', issues: '未关闭异常', urgentPending: '加急未交',
  unlinked: '供应商待核对', unknownSource: '流水来源待核对', review: '历史待核对',
}
export const ratios: Record<string, [string, string]> = {
  firstRate: ['firstPass', 'inspected'], reRate: ['repass', 'reinspected'],
  originalRate: ['originalOnTime', 'originalSample'], latestRate: ['latestOnTime', 'latestSample'],
  problemRate: ['problems', 'judged'],
}
export const quantityMetrics = new Set(['delivered', 'received', 'redelivered', 'rereceived', 'pass', 'inspected', 'firstPass',
  'firstRate', 'reinspected', 'repass', 'reRate', 'firstRework', 'rejectedAgain', 'conceded', 'returned', 'scrap', 'rework', 'unclear'])
export const columns: Record<MonthTab, string[]> = {
  月度交付: ['due', 'deliveredBatches', 'full', 'originalRate', 'latestRate', 'delivered', 'received', 'redelivered', 'rereceived', 'pass'],
  逾期分析: ['pending', 'overdue', 'initialOverdue', 'reworkOverdue', 'unconfirmed', 'awaitingReceipt', 'late', 'avgDelay', 'maxDelay'],
  质检分析: ['inspected', 'firstRate', 'firstRework', 'reinspected', 'reRate', 'rejectedAgain', 'conceded', 'returned', 'scrap', 'problemRate'],
  供应商绩效: ['due', 'full', 'originalRate', 'latestRate', 'overdue', 'avgDelay', 'inspected', 'firstRate', 'reworkBatches', 'rounds',
    'conceded', 'returned', 'reRate', 'scrap', 'changes', 'contacts', 'issues', 'unconfirmed', 'urgentPending'],
}
export function metricValue(values: MonthValues, metric: string) {
  if (metric === 'avgDelay') return values.late ? values.delayDays / values.late : undefined
  if (metric === 'maxDelay') return values.maxDelay
  const ratio = ratios[metric]
  if (ratio) return values[ratio[1]] ? (values[ratio[0]] || 0) / values[ratio[1]] : undefined
  return values[metric] || 0
}
export function metricText(values: MonthValues, metric: string) {
  const ratio = ratios[metric]
  if (ratio) return deliveryRate(values[ratio[0]] || 0, values[ratio[1]] || 0)
  const value = metricValue(values, metric)
  if (value == null) return '—'
  return metric === 'avgDelay' ? value.toFixed(1) + ' 天' : String(value) + (metric === 'maxDelay' ? ' 天' : '')
}
export const detailKey = (key: string) => ratios[key]?.[1] || (key === 'avgDelay' ? 'late' : key)
export function rankedSuppliers(groups: MonthGroup[], metric: string, unit: string, ascending: boolean) {
  const value = (g: MonthGroup) => metricValue(quantityMetrics.has(metric) ? g.units[unit] ?? {} : g.counts, metric)
  return [...groups].sort((a, b) => {
    if (a.key === 'unlinked' || b.key === 'unlinked') return Number(a.key === 'unlinked') - Number(b.key === 'unlinked')
    const left = value(a), right = value(b)
    if (left == null || right == null) return Number(left == null) - Number(right == null)
    return (ascending ? left - right : right - left) || a.label.localeCompare(b.label, 'zh-CN', { numeric: true })
  })
}
