export interface CycleTimeProject {
  number: string
  name: string
  customer: string
  author: string
  notes: string
  productName?: string
  requiredCycleTime?: number | string
  projectId?: string
  customerId?: string
}

export interface CycleTimeStep {
  id: string
  name: string
  resource: string
  resources: string[]
  duration: number | string
  preds: string[]
  sync: string
  handoff: string
  target: string
  buffer: string
}

export interface CycleTimeGanttRowOrder {
  module: string[]
  step: string[]
}

export interface CycleTimeConfig {
  project: CycleTimeProject
  resources: string[]
  steps: CycleTimeStep[]
  quantity: number | string
  feed: number | string
  feedQuantity?: number | string
  stations: number | string
  sharedResources: string[]
  ganttRowOrder?: CycleTimeGanttRowOrder
}

export interface CycleTimeIssue {
  stepId?: string | null
  relatedStepIds?: string[]
  message: string
  en?: string
  code?: string
}

interface CycleTimeInterval {
  /** Compatibility alias for the production cycle number. */
  piece: number
  cycle: number
  stepId: string
  resource: string
  name: string
  start: number
  end: number
  station?: number
}

export interface CycleTimeEvent extends CycleTimeInterval {
  kind: 'work' | 'hold' | 'buffer'
}

export interface CycleTimeConflict extends CycleTimeInterval {
  kind: 'conflict'
  readyAt: number
  actualStart: number
  blockerPiece: number
  blockerCycle: number
  blockerStepId: string
  blockerName: string
}

export interface CycleTimeOutput {
  piece: number
  cycle: number
  time: number
  station?: number
}

export interface CycleTimeCompletedCycle {
  cycle: number
  firstPiece: number
  pieceCount: number
  arrival: number
  time: number
  station?: number
}

export interface CycleTimeSteadyEstimate {
  value: number
  period: number
  /** Piece count for a recurring period with nominal cycle loads. */
  count: number
  cycleCount: number
  /** Time between cycle completions, in seconds. */
  intervals: number[]
}

interface CycleTimeEstimateReason {
  zh: string
  en: string
}

export interface CycleTimeResult {
  events: CycleTimeEvent[]
  cycles: CycleTimeCompletedCycle[]
  outputs: CycleTimeOutput[]
  conflicts: CycleTimeConflict[]
  conflictsTruncated: boolean
  first: number
  total: number
  mean: number | null
  steady: CycleTimeSteadyEstimate | null
  steadyReason: CycleTimeEstimateReason | null
  capacity: CycleTimeSteadyEstimate | null
  capacityReason: CycleTimeEstimateReason | null
}

export type CycleTimeWorkerResponse =
  | { data: CycleTimeResult; error?: never }
  | { data?: never; error: string }

export const maxCycleTimeJobs: number
export const maxCycleTimeStations: number
export const defaultCycleTimeFeedQuantity: number

export function run(config: CycleTimeConfig): CycleTimeResult
export function validate(config: CycleTimeConfig): CycleTimeIssue[]
export function cycleTimeArrivalTime(piece: number, feed: number | string, feedQuantity?: number | string): number
export function savedSyncGroups(config: CycleTimeConfig): [string, { step: CycleTimeStep; label: string }[]][]

declare const engine: { run: typeof run; validate: typeof validate; savedSyncGroups: typeof savedSyncGroups }
export default engine
