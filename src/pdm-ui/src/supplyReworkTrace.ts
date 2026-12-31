import type { SupplyEntry, SupplyEvent, SupplyRow } from './productionSupply'
import { productionMovementLabels } from './productionTracking'

interface Round {
  id: string
  title: string
  promise?: string
  contacts: number
  returns: SupplyEvent[]
  entries: SupplyEntry[]
  steps: SupplyEvent[]
}

const newRound = (id: string, title: string): Round =>
  ({ id, title, contacts: 0, returns: [], entries: [], steps: [] })

// 流水只用于确定本批退回顺序。交期和催办只能用服务端的退回标识关联，不能按日期或条数配对。
export function supplyReworkTrace(row?: Pick<SupplyRow, 'events' | 'log'>) {
  const rounds = new Map<string, Round>()
  const unknown = newRound('', '未明确轮次')
  const resolve = (id?: string | null) => id && rounds.get(id) || unknown
  for (const event of row?.events ?? []) {
    const id = event.reworkId
    if (event.kind === 'Rework') {
      const previous = resolve(event.previousReworkId)
      if (id && !rounds.has(id)) rounds.set(id, newRound(id, '第 ' + (rounds.size + 1) + ' 轮'))
      const current = resolve(id)
      current.returns.push(event)
      // 复检退回是上轮结果，同时是本轮起点。未交完时并入原承诺，不重复展示同一笔。
      if ((event.reinspection || event.sourceUnclear) && previous !== current) previous.steps.push(event)
    } else if (id || event.reinspection || event.sourceUnclear || ['ReworkDelivered', 'ReworkReceived', 'ReworkCompleted'].includes(event.kind)
      || ['Rework', 'ReworkDelivered', 'ReworkReceived'].includes(event.sourceKind || '')) {
      resolve(id).steps.push(event)
    }
  }
  for (const entry of row?.log.entries ?? []) {
    if (entry.kind !== 'ReworkPromise' && entry.kind !== 'ReworkContact') continue
    const round = resolve(entry.reworkId)
    round.entries.push(entry)
    if (entry.kind === 'ReworkContact') round.contacts++
    else round.promise = entry.after
  }
  const groups = [...rounds.values()].reverse()
  if (unknown.returns.length || unknown.steps.length || unknown.entries.length) groups.push(unknown)

  function movement(event: SupplyEvent, within?: Round) {
    const label = productionMovementLabels[event.disposition || event.kind] || '流程变更'
    const result = event.reinspection ? '复检' + label.replace(/^检验/, '') : label
    if (event.sourceUnclear) return result + '（来源未明确）'
    const current = resolve(event.reworkId)
    if (event.kind === 'Rework' && event.reinspection) {
      const prior = resolve(event.previousReworkId)
      if (prior !== current) {
        if (within === current) return prior.title + (event.disposition === 'SupplierReturned' ? '复检退货，等待补交' : '复检不合格，退回返工')
        return (within ? '' : prior.title + ' · ') + result + ' → ' + current.title
      }
    }
    if (within) return result
    return event.reworkId || event.reinspection || event.kind.startsWith('Rework')
      ? current.title + ' · ' + result : result
  }

  return { groups, movement, title: (entry: SupplyEntry) =>
    entry.kind.startsWith('Rework') ? resolve(entry.reworkId).title : '' }
}
