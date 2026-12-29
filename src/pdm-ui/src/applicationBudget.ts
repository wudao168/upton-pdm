import { budgetCategories, type BudgetAddition } from './projectBudget'

export type ApplicationBudgetAmounts = Record<string, number | null>
export const copyApplicationBudget = (amounts?: ApplicationBudgetAmounts | null): ApplicationBudgetAmounts =>
  Object.fromEntries(budgetCategories.map(category => [category.key, amounts?.[category.key] ?? null]))
export const completeApplicationBudget = (amounts?: ApplicationBudgetAmounts | null) => budgetCategories.every(category =>
  typeof amounts?.[category.key] === 'number' && Number.isFinite(amounts[category.key]) && amounts[category.key]! >= 0 && amounts[category.key]! <= 1_000_000_000)
export const applicationBudgetTotal = (amounts: ApplicationBudgetAmounts, labor?: boolean) => {
  const values = budgetCategories.filter(category => labor === undefined || category.labor === labor)
    .map(category => amounts[category.key]).filter((value): value is number => value != null && Number.isFinite(value))
  return values.length ? values.reduce((sum, value) => sum + Math.round(value * 100), 0) / 100 : null
}

export function applicationApprovalReserve(submitted: ApplicationBudgetAmounts | null | undefined, adjusted: ApplicationBudgetAmounts) {
  const baseline = applicationBudgetTotal(submitted ?? {})
  if (baseline == null) return null
  const allocated = applicationBudgetTotal({ ...adjusted, RiskReserve: null }) ?? 0
  return (Math.round(baseline * 100) - Math.round(allocated * 100)) / 100
}

export const budgetMoney = (value?: number | null) => value == null ? '—' : '¥ ' + value.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
export const budgetDelta = (value?: number | null) => !value ? '—' : (value > 0 ? '+' : '−') + budgetMoney(Math.abs(value))
export const budgetDifference = (left?: number | null, right?: number | null) =>
  (Math.round((left ?? 0) * 100) - Math.round((right ?? 0) * 100)) / 100

export function budgetComparison(original: ApplicationBudgetAmounts, entries: BudgetAddition[]) {
  const added: ApplicationBudgetAmounts = {}
  const latest = { ...original }
  for (const entry of entries) {
    const key = entry.category
    added[key] = budgetDifference(added[key], -entry.amount)
    latest[key] = budgetDifference(original[key], -added[key])
  }
  return { original, added, latest }
}
