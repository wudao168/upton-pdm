import type { ProjectSummary } from '../types'

const referenceSuggestionLimit = 30
type ReferenceOption = Pick<ProjectSummary, 'id' | 'code' | 'name' | 'customerCode' | 'customerName'>
export type ReferenceSuggestion = ReferenceOption & { value: string }

export function matchingReferences(references: readonly ReferenceOption[] | undefined, query: string, valueField: 'code' | 'name') {
  const keyword = query.trim().toLocaleLowerCase()
  const matches: ReferenceSuggestion[] = []
  for (const entry of references ?? []) {
    if (!entry.code.toLocaleLowerCase().includes(keyword) && !entry.name.toLocaleLowerCase().includes(keyword)) continue
    matches.push({ id: entry.id, code: entry.code, name: entry.name, value: entry[valueField],
      customerCode: entry.customerCode, customerName: entry.customerName })
    if (matches.length === referenceSuggestionLimit) break
  }
  return matches
}
