import type { CycleTimeConfig, CycleTimeGanttRowOrder, CycleTimeResult } from './cycleTimeEngine.js'

export const cycleTimeReportTitle: string
export function cyclePieceRange(cycle: { firstPiece: number; pieceCount: number }): string
export function cycleReference(cycle: number, batched: boolean): string

export interface CycleTimeChartView {
  cycle?: number
  zoom?: number
  view?: 'resource' | 'step'
  expanded?: Set<string>
}

export interface CycleTimeChartOptions extends CycleTimeChartView {
  legendMount?: HTMLElement
  rowOrder?: CycleTimeGanttRowOrder
  onRowOrderChange?: (order: CycleTimeGanttRowOrder) => void
}

export function render(
  mount: HTMLElement,
  config: CycleTimeConfig,
  result: CycleTimeResult | null,
  options?: CycleTimeChartOptions,
): void

export function preparePrint(
  mount: HTMLElement,
  config: CycleTimeConfig,
  result: CycleTimeResult | null,
  options?: { date?: string; companyName?: string; chart?: CycleTimeChartView },
): void

export function clear(mount: HTMLElement): void
