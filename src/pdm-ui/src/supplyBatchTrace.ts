import type { SupplyBatchTrace, SupplyEvent } from './productionSupply'
import { supplyReworkTrace } from './supplyReworkTrace'

const firstKinds = ['ExternalDelivered', 'QualityReceived', 'Pass', 'Scrap', 'Rework']
const removedKinds = ['Scrap', 'StageScrap', 'Cancelled', 'TaskCancelled', 'Transferred']
const sum = (events: SupplyEvent[], matches: (event: SupplyEvent) => boolean) =>
  Number(events.reduce((total, event) => total + (matches(event) ? event.quantity : 0), 0).toFixed(6))

export function supplyBatchTrace(batch: SupplyBatchTrace) {
  const trace = supplyReworkTrace({ events: batch.events, log: { nodes: [], category: '', entries: batch.reworkEntries } })
  const first = batch.events.filter(event => firstKinds.includes(event.kind) && !event.reinspection && !event.sourceUnclear)
  const firstSet = new Set(first)
  const byChronology = new Map(batch.events.map((event, index) => [event, index]))
  const unknown = trace.groups.find(round => !round.id)
  const unknownEvents = [...new Set([...(unknown?.returns ?? []), ...(unknown?.steps ?? [])])]
  const knownRoundEvents = new Set(trace.groups.flatMap(round => [...round.returns, ...round.steps]))
  const other = batch.events.filter(event => !firstSet.has(event) && !knownRoundEvents.has(event))
  const canResolveBalances = !unknownEvents.length && !batch.events.some(event => event.kind === 'ReworkCompleted')
  const rounds = trace.groups.filter(round => round.id).reverse().map(round => {
    const events = [...new Set([...round.returns, ...round.steps])].sort((left, right) => byChronology.get(left)! - byChronology.get(right)!)
    const returned = sum(round.returns, () => true)
    const delivered = sum(round.steps, event => event.kind === 'ReworkDelivered')
    const received = sum(round.steps, event => event.kind === 'ReworkReceived')
    const passed = sum(round.steps, event => event.kind === 'Pass' && !event.disposition)
    const conceded = sum(round.steps, event => event.disposition === 'ConcessionAccepted')
    const reinspected = sum(events, event => event.reinspection === true && (event.kind === 'Rework' || event.kind === 'Pass')
      && (event.previousReworkId || event.reworkId) === round.id)
    const deducted = (source: string) => sum(round.steps, event => event.sourceKind === source && removedKinds.includes(event.kind))
    return {
      ...round, events, returned, delivered, received, passed, conceded,
      remaining: canResolveBalances ? [
        Math.max(0, returned - delivered - deducted('Rework')),
        Math.max(0, delivered - received - deducted('ReworkDelivered')),
        Math.max(0, received - reinspected - deducted('ReworkReceived')),
      ] : undefined,
    }
  })
  return { first, rounds, unknown, unknownEvents, other, movement: trace.movement }
}
