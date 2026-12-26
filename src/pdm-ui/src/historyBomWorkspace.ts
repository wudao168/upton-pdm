import type { HistoryBomKind, HistoryBomRow, HistoryBomTarget } from './api'
import { createProcurementWorkbook } from './procurementWorkbook'
import { userErrorMessage } from './userErrorMessage'

export const kindLabels: Record<HistoryBomKind, string> = {
  Master: '主 BOM', Standard: '标准件', NonStandard: '非标件', Electrical: '电气件',
}
export const kinds = Object.keys(kindLabels) as HistoryBomKind[]
export const resultLabels = {
  pending: '待核对', ready: '可同步', same: '已同步', partial: '部分匹配', missing: '未匹配',
  conflict: '存在冲突', failed: '处理失败',
}
export type HistoryStatus = keyof typeof resultLabels
export type HistoryEntry = HistoryBomTarget & { result?: HistoryBomRow; state: HistoryStatus }
export type HistoryFilters = {
  query: string
  exactNumbers: boolean
  division: string
  level: '' | 'root' | 'child'
  dateField: 'date' | 'orderDate'
  dates: [string, string] | null
  state: '' | HistoryStatus
  jobOnly: boolean
}

export function defaultFilters(): HistoryFilters {
  return { query: '', exactNumbers: false, division: '', level: '', dateField: 'date', dates: null, state: '', jobOnly: false }
}

export function projectNumbers(value: string) {
  return new Set(value.trim().toUpperCase().split(/[\s,，;；、]+/).filter(Boolean))
}

export function filterHistory(entries: HistoryEntry[], filters: HistoryFilters, taskIds: Set<string>) {
  const query = filters.query.trim().toUpperCase()
  const numbers = projectNumbers(query)
  const batch = filters.exactNumbers || /[\t\n\r,，;；、]/.test(query) || (numbers.size > 1 && [...numbers].every(n => /^[A-Z0-9_.-]+$/.test(n)))
  return entries.filter(entry => {
    if (filters.jobOnly && !taskIds.has(entry.projectId)) return false
    if (filters.division && (entry.division || '未分配') !== filters.division) return false
    if (filters.level && (filters.level === 'child') !== !!entry.parentProjectId) return false
    if (filters.dates?.length) {
      const date = entry[filters.dateField]
      if (!date || date < filters.dates[0] || date > filters.dates[1]) return false
    }
    if (filters.state && entry.state !== filters.state) return false
    if (!query) return true
    if (batch) return numbers.has(entry.projectCode.toUpperCase())
    return [entry.projectCode, entry.name, ...Object.values(entry.result?.codes ?? {}), ...Object.values(entry.result?.current ?? {})]
      .some(v => v?.toUpperCase().includes(query))
  })
}

export function isSelectable(entry: HistoryEntry) {
  return (entry.state === 'ready' || entry.state === 'partial') && !!entry.result?.stamp && entry.result.count > 0
}

export function isException(entry: HistoryEntry) {
  return ['conflict', 'failed', 'missing', 'partial'].includes(entry.state)
}

export function historyMessage(result?: HistoryBomRow) {
  return result?.message ? userErrorMessage(result.message) : '—'
}

export function historyWorkbook(entries: HistoryEntry[], company: string, exportedBy: string, projectCode: string | undefined,
  exceptionsOnly: boolean, checkedAt?: string) {
  const title = exceptionsOnly ? '历史BOM料号异常清单' : '历史BOM料号核对清单'
  const formatTime = (value: Date) => value.toLocaleString('sv-SE', { timeZone: 'Asia/Shanghai' })
  const exportedAt = formatTime(new Date())
  const date = checkedAt ? formatTime(new Date(checkedAt)) : exportedAt
  const headers = ['项目号', '项目名称', '项目层级', '事业部', '建项日期', '订单日期',
    ...kinds.map(k => 'U9C ' + kindLabels[k]), ...kinds.map(k => '现有 ' + kindLabels[k]),
    '同步状态', '缺少类型', '说明']
  const lines = entries.map(r => [
    r.projectCode, r.name, r.parentProjectId ? '子项目' : '主项目', r.division || '未分配', r.date || '—', r.orderDate || '—',
    ...kinds.map(k => r.result?.codes[k] || r.result?.candidates?.[k]?.join('、') || '—'),
    ...kinds.map(k => r.result?.current[k] || '—'),
    resultLabels[r.state], r.result?.missingKinds?.map(k => kindLabels[k]).join('、') || '—', historyMessage(r.result),
  ])
  const bytes = createProcurementWorkbook(headers, lines, title, {
    title, company, exportedBy, exportedAt, scope: (projectCode || company) + ' · 筛选结果', versionLabel: '任务时间',
    version: checkedAt ? date : '—', fields: [
      { key: '项目数', value: String(entries.length) },
      { key: '异常项目', value: String(entries.filter(isException).length) },
      { key: '操作人', value: exportedBy },
      { key: '数据范围', value: 'BOM 表头料号' },
    ],
  })
  return {
    blob: new Blob([new Uint8Array(bytes)], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' }),
    filename: [projectCode || company, title, date.slice(0, 10)].join('_').replace(/[\\/:*?"<>|]/g, '_') + '.xlsx',
  }
}
