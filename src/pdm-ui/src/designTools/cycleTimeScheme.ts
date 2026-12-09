import type { CycleTimeConfig, CycleTimeGanttRowOrder, CycleTimeStep } from './cycleTimeEngine'
import { defaultCycleTimeFeedQuantity, maxCycleTimeJobs } from './cycleTimeEngine'

export const SCHEME_FORMAT_VERSION = 2
export const MAX_SCHEME_BYTES = 16 * 1024 * 1024
export const DRAFT_SUFFIX = 'upton.ct-calculator.v1'

export const formatSeconds = (value: number) =>
  Number(value.toFixed(6)).toLocaleString('en-US', { maximumFractionDigits: 6, useGrouping: false })

export const schemeStorageKey = (scope: string, suffix: string) => `pdm:design-tools:${scope}:${suffix}`

export function readStoredCycleTimeRecordId(scope: string, savedAt?: string): string | undefined {
  try {
    // Drafts store the record identity before the scheme, which can contain up to 16 MB of data.
    const header = localStorage.getItem(schemeStorageKey(scope, DRAFT_SUFFIX))?.slice(0, 256)
    const record = header?.match(/^\{"record":(\{"id":"([a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})"[^{}]*\}),"scheme":/i)
    if (!record || (savedAt !== undefined && JSON.parse(record[1]).savedAt !== savedAt)) return
    return record[2]
  } catch {
    return undefined
  }
}

export function stepModuleNames(step: Pick<CycleTimeStep, 'resources' | 'resource'>) {
  const values = Array.isArray(step.resources) ? step.resources : [step.resource]
  return [...new Set(values.map(value => value?.trim()).filter(Boolean))]
}

export function makeBlankStep(id: string, preds: string[] = []): CycleTimeStep {
  return { id, name: '', resource: '', resources: [], duration: '', preds, sync: '', handoff: 'none', target: '', buffer: '' }
}

export function newCycleTimeScheme(author: string): CycleTimeConfig {
  return {
    project: { number: '', name: '', customer: '', author, notes: '', productName: '', requiredCycleTime: '', projectId: '', customerId: '' },
    resources: [],
    quantity: 2,
    feed: 0,
    feedQuantity: defaultCycleTimeFeedQuantity,
    stations: 1,
    sharedResources: [],
    steps: [makeBlankStep('initial-step')],
  }
}

function invalidScheme(): never {
  throw new Error('方案文件格式无效。')
}

function text(value: unknown): string {
  if (value == null) return ''
  return typeof value === 'string' ? value : invalidScheme()
}

function names(value: unknown): string[] {
  if (!Array.isArray(value) || value.some(entry => typeof entry !== 'string')) invalidScheme()
  return [...new Set<string>(value.map(entry => entry.trim()).filter(Boolean))]
}

function numeric(value: unknown): number | string {
  return typeof value === 'number' || typeof value === 'string' ? value : invalidScheme()
}

function object(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== 'object' || Array.isArray(value)) invalidScheme()
  return value as Record<string, unknown>
}

function readGanttRowOrder(value: unknown): CycleTimeGanttRowOrder | undefined {
  if (value == null) return undefined
  const order = object(value)
  function rowKeys(input: unknown): string[] {
    if (input == null) return []
    if (!Array.isArray(input) || input.length > maxCycleTimeJobs
      || input.some(key => typeof key !== 'string' || !key.trim() || key.length > 512)) invalidScheme()
    return [...new Set<string>(input)]
  }
  const module = rowKeys(order.module)
  const step = rowKeys(order.step)
  return module.length || step.length ? { module, step } : undefined
}

export function readScheme(input: unknown, author: string) {
  const raw = object(input)
  if (raw.version !== undefined && raw.version !== 1 && raw.version !== SCHEME_FORMAT_VERSION) {
    throw new Error('不支持此方案文件版本。')
  }
  if (!Array.isArray(raw.steps) || raw.steps.length > maxCycleTimeJobs) invalidScheme()
  const project = object(raw.project)
  text(project.author)
  const steps: CycleTimeStep[] = raw.steps.map(inputStep => {
    const step = object(inputStep)
    if (typeof step.id !== 'string' || !step.id.trim() || !Array.isArray(step.preds) || step.preds.some(id => typeof id !== 'string')) invalidScheme()
    const resources = step.resources === undefined ? names([text(step.resource)]) : names(step.resources)
    return {
      id: step.id, name: text(step.name), resource: resources[0] || '', resources,
      duration: numeric(step.duration), preds: step.preds.slice(), sync: text(step.sync),
      handoff: text(step.handoff) || 'none', target: text(step.target), buffer: text(step.buffer),
    }
  })
  if (new Set(steps.map(step => step.id)).size !== steps.length) invalidScheme()
  const config: CycleTimeConfig = {
    project: {
      number: text(project.number), name: text(project.name), customer: text(project.customer), author, notes: text(project.notes),
      productName: text(project.productName), requiredCycleTime: project.requiredCycleTime == null ? '' : numeric(project.requiredCycleTime),
      projectId: text(project.projectId), customerId: text(project.customerId),
    },
    resources: names(raw.resources ?? []),
    quantity: numeric(raw.quantity),
    feed: numeric(raw.feed),
    feedQuantity: raw.feedQuantity == null ? defaultCycleTimeFeedQuantity : numeric(raw.feedQuantity),
    stations: raw.stations === undefined ? 1 : numeric(raw.stations),
    sharedResources: names(raw.sharedResources ?? []),
    steps,
    ganttRowOrder: readGanttRowOrder(raw.ganttRowOrder),
  }
  return { config, draft: raw.version === SCHEME_FORMAT_VERSION && raw.draft === true }
}

export function safeFilename(filename: string) {
  return filename.replace(/[<>:"/\\|?*]/g, '_').slice(0, 120) || '生产节拍方案'
}
