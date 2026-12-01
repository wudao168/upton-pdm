import type { CycleTimeConfig, CycleTimeGanttRowOrder, CycleTimeResult } from './cycleTimeEngine.js'

export const cycleTimeReportTitle: string

export interface CycleTimeChartOptions {
  piece?: number
  zoom?: number
  view?: 'resource' | 'step'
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
  options?: { date?: string; companyName?: string },
): void

export function clear(mount: HTMLElement): void
