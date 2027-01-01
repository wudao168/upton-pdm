import { requestJson } from './api'
import { u9UnitName } from './u9Units'

export const selfBoardTabs = ['生产总览', '排产分析', '交付分析', '质检分析', '资源组绩效'] as const
export type BoardTab = typeof selfBoardTabs[number]
export type Period = '日' | '周' | '月'
export interface Decision {
  date: string; kind: 'Pass' | 'Rework' | 'Scrap' | 'StageScrap'; quantity: number
  source: 'first' | 'again' | 'unknown' | 'stage'
}
export interface SelfLot {
  releaseId: string; lotId: string; projectId: string; project: string; package: string
  drawing: string; revision: string; name: string; unit: string; assigned: number; quantity: number; qualified: number
  required?: string | null; promised?: string | null; received?: string | null; passed?: string | null
  stage: string; blocked: boolean; pending: string[]; resource?: string | null
  schedule: { resourceGroupId: string; date: string; hours: number }[]; decisions: Decision[]
}
export interface SelfReport {
  today: string; lots: SelfLot[]
  capacity?: { resourceGroupId: string; date: string; availableHours: number }[] | null
}

export function readSelfBoard(token: string, signal: AbortSignal) {
  return requestJson<SelfReport>('/api/production-tracking/self-board', { signal }, token)
}
export interface Cell { text: string; lots: SelfLot[] }
export interface BoardTable { title: string; heads: string[]; lines: { label: string; cells: Cell[] }[] }
export const numberText = (value: number) => String(Number(value.toFixed(4)))
const cell = (lots: SelfLot[], text = String(lots.length)): Cell => ({ lots, text })
function ratio(good: number, total: number, lots: SelfLot[]) {
  return cell(lots, total ? (good * 100 / total).toFixed(1) + '%（' + numberText(good) + ' / ' + numberText(total) + '）' : '—')
}
function groupBy<T>(items: T[], key: (item: T) => string) {
  const groups = new Map<string, T[]>()
  for (const item of items) {
    const id = key(item)
    const group = groups.get(id)
    if (group) group.push(item)
    else groups.set(id, [item])
  }
  return [...groups].sort(([a], [b]) => a.localeCompare(b, 'zh-CN', { numeric: true }))
}
function groupByUnit(lots: SelfLot[]) {
  const groups = groupBy(lots, row => row.unit)
  const names = new Map<string, number>()
  for (const [code] of groups) {
    const name = u9UnitName(code)
    names.set(name, (names.get(name) ?? 0) + 1)
  }
  return groups.map(([code, rows]) => {
    const name = u9UnitName(code)
    const unit = (names.get(name) ?? 0) > 1 ? `${name}（${code}）` : name || '单位待核'
    return { unit, rows }
  })
}
function grouped(lots: SelfLot[], scope: '项目' | '资源组') {
  return groupBy(lots, row => scope === '项目' ? row.projectId : resource(row))
    .map(([key, rows]) => ({ label: scope === '项目' ? rows[0].project : key, rows }))
}
export function resource(lot: SelfLot) {
  const unique = [...new Set(lot.schedule.map(s => s.resourceGroupId))].sort()
  return unique.join(' + ') || lot.resource || '未指定'
}
export function dayOffset(day: string, delta: number) {
  const d = new Date(day + 'T00:00:00Z')
  d.setUTCDate(d.getUTCDate() + delta)
  return d.toISOString().slice(0, 10)
}
const pending = (row: SelfLot) => row.quantity > row.qualified
const due = (row: SelfLot) => row.promised || row.required
const inMonth = (date: string | null | undefined, month: string) => Boolean(date?.startsWith(month + '-'))
const overdue = (row: SelfLot, today: string) => pending(row) && (due(row) || today) < today
export function liveMetrics(lots: SelfLot[], today: string) {
  return [...['sign', 'plan', 'work', 'inspect', 'rework'].map(key => cell(lots.filter(l => l.pending.includes(key)))),
    cell(lots.filter(l => overdue(l, today)))]
}
export function liveTables(lots: SelfLot[], today: string): BoardTable[] {
  const next = dayOffset(today, 6)
  return (['项目', '资源组'] as const).map(scope => ({
    title: scope === '项目' ? '项目进度' : '资源组任务',
    heads: [scope, '总批次', '已合格', '待签收', '待排产', '加工中', '待质检', '返工中', '已逾期', '近7天到期', '暂停或冻结', '日期待定'],
    lines: grouped(lots, scope).map(({ label, rows }) => ({
      label, cells: [cell(rows), cell(rows.filter(l => l.quantity > 0 && !pending(l))), ...liveMetrics(rows, today),
        cell(rows.filter(l => pending(l) && (due(l) || '') >= today && due(l)! <= next)),
        cell(rows.filter(l => l.blocked && pending(l))), cell(rows.filter(l => !due(l) && pending(l)))]
    }))
  }))
}
function deliveryCells(rows: SelfLot[], month: string, today: string, receipt: boolean) {
  const target = (l: SelfLot) => receipt ? l.promised : l.required
  const actual = (l: SelfLot) => receipt ? l.received : l.passed
  const expected = rows.filter(l => l.quantity > 0 && inMonth(target(l), month))
  const done = expected.filter(l => actual(l) && actual(l)! <= today)
  const early = done.filter(l => actual(l)! <= target(l)!)
  const late = expected.filter(l => !actual(l) && target(l)! < today)
  const sample = done.concat(late)
  return [cell(expected), cell(done), cell(early), cell(done.filter(l => actual(l)! > target(l)!)), cell(late),
    ratio(early.length, sample.length, sample), cell(rows.filter(l => inMonth(actual(l), month))),
    cell(rows.filter(l => l.quantity > 0 && !target(l)))]
}
export function deliveryTables(lots: SelfLot[], month: string, today: string): BoardTable[] {
  return [true, false].map(receipt => ({
    title: receipt ? '生产交付 · 按承诺月核对质量收齐' : '合格交付 · 按需求月核对全部合格',
    heads: ['项目', '应完成', '已完成', '按期完成', '延期完成', '逾期未完成', '按期率', '本月实际完成', '无目标日期'],
    lines: [{ label: '全部', rows: lots }, ...grouped(lots, '项目')].map(({ label, rows }) => ({
      label, cells: deliveryCells(rows, month, today, receipt)
    }))
  }))
}
function qualityCells(rows: SelfLot[], month: string) {
  const events = rows.flatMap(lot => lot.decisions.filter(d => inMonth(d.date, month)).map(d => ({ ...d, lot })))
  function measure(source: Decision['source'] | '', kind?: Decision['kind']) {
    const selected = events.filter(d => (!source || d.source === source) && (!kind || d.kind === kind))
    const qty = selected.reduce((sum, d) => sum + d.quantity, 0)
    const lots = [...new Set(selected.map(d => d.lot))]
    return { qty, lots, metric: cell(lots, numberText(qty)) }
  }
  const first = measure('first'), pass = measure('first', 'Pass')
  const again = measure('again'), second = measure('again', 'Pass')
  return [first.metric, pass.metric, ratio(pass.qty, first.qty, first.lots), measure('first', 'Rework').metric,
    again.metric, second.metric, ratio(second.qty, again.qty, again.lots), measure('again', 'Rework').metric,
    measure('', 'Scrap').metric, measure('stage').metric, measure('unknown').metric]
}
export function qualityTables(lots: SelfLot[], month: string): BoardTable[] {
  return groupByUnit(lots.filter(l => l.decisions.some(d => inMonth(d.date, month)))).map(({ unit, rows: group }) => ({
    title: '按判定日期 · ' + unit,
    heads: ['资源组', '首检量', '首检合格', '首检合格率', '首检返工', '复检量', '复检合格', '复检合格率', '复检返工', '质检报废', '环节报废', '来源待核'],
    lines: [{ label: '全部', rows: group }, ...grouped(group, '资源组')].map(({ label, rows }) => ({ label, cells: qualityCells(rows, month) }))
  }))
}

export function scheduleTable(lots: SelfLot[], capacity: SelfReport['capacity'], month: string, period: Period,
  selectedGroup: string): BoardTable {
  type Day = { date: string; resource: string; plan: number; available?: number; lots: Set<SelfLot> }
  const days = new Map<string, Day>()
  function get(date: string, group: string) {
    const key = JSON.stringify([date, group])
    let row = days.get(key)
    if (!row) {
      row = { date, resource: group, plan: 0, lots: new Set() }
      days.set(key, row)
    }
    return row
  }
  const include = (group: string, date: string) => (!selectedGroup || selectedGroup === group) && inMonth(date, month)
  for (const day of capacity ?? []) {
    if (include(day.resourceGroupId, day.date)) get(day.date, day.resourceGroupId).available = day.availableHours
  }
  for (const lot of lots) {
    for (const slot of lot.schedule) {
      if (!include(slot.resourceGroupId, slot.date)) continue
      const day = get(slot.date, slot.resourceGroupId)
      day.plan += slot.hours
      day.lots.add(lot)
    }
  }
  function label(day: Day) {
    const monday = dayOffset(day.date, -((new Date(day.date).getUTCDay() + 6) % 7))
    const key = period === '月' ? month : period === '日' ? day.date : monday + ' 起'
    return key + ' · ' + day.resource
  }
  const buckets = groupBy([...days.values()], label)
  return { title: '资源负荷 · 按' + period, heads: ['周期 / 资源组', '已排批次', ...(capacity ? ['可用工时', '已排工时', '负荷率', '超负荷天数', '缺少日历'] : [])],
    lines: buckets.map(([label, data]) => {
      const from = (days: Day[]) => [...new Set(days.flatMap(d => [...d.lots]))]
      const rows = from(data)
      const planned = data.reduce((sum, d) => sum + d.plan, 0)
      const available = data.reduce((sum, d) => sum + (d.available ?? 0), 0)
      const missing = data.filter(d => d.available == null)
      const over = data.filter(d => d.available != null && d.plan > d.available + 1e-8)
      return { label, cells: [cell(rows), ...(capacity ? [
        cell(rows, missing.length ? '—' : numberText(available)), cell(rows, numberText(planned)),
        missing.length ? cell(rows, '—') : ratio(planned, available, rows),
        cell(from(over), String(over.length)), cell(from(missing), String(missing.length))
      ] : [])] }
    })
  }
}
export function performanceTables(lots: SelfLot[], month: string, today: string, capacity: SelfReport['capacity'], group: string): BoardTable[] {
  const result = groupByUnit(lots).map(({ unit, rows: byUnit }) => ({
    title: '资源组产出与质量 · ' + unit,
    heads: ['资源组', '完成批次', '合格产量', '按期率', '首检合格率', '返工量', '报废量', '延期完成', '逾期未完'],
    lines: grouped(byUnit, '资源组').map(({ label, rows }) => {
      const output = rows.filter(l => inMonth(l.passed, month))
      const amount = (kinds: Decision['kind'][]) => {
        const details = rows.map(l => ({ lot: l, value: l.decisions.reduce((sum, d) =>
          sum + (inMonth(d.date, month) && kinds.includes(d.kind) ? d.quantity : 0), 0) })).filter(d => d.value > 0)
        return cell(details.map(d => d.lot), numberText(details.reduce((total, d) => total + d.value, 0)))
      }
      const delivery = deliveryCells(rows, month, today, false)
      const quality = qualityCells(rows, month)
      return { label, cells: [cell(output), amount(['Pass']), delivery[5], quality[2], amount(['Rework']), amount(['Scrap', 'StageScrap']), delivery[3], delivery[4]] }
    })
  }))
  if (capacity) result.push(scheduleTable(lots, capacity, month, '月', group))
  return result
}
