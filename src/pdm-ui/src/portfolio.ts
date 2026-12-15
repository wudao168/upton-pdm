import type { Component } from 'vue'
import { reportChartColors as palette } from './reportCharts'

export type Period = 'current' | 'previous'
export type Values = (number | null)[]
export type Metric = {
  label: string; icon: Component; value: number | null; detail: string
  unit?: string; tone?: 'warning' | 'danger'
}
export type BoardChart = {
  kind: 'bars' | 'line' | 'ring' | 'gauge' | 'progress' | 'heat'
  name: string; labels: string[]; rows: Values[]; unit: string
  colors?: string[]; note?: string; description?: string; options?: string[]
  legend?: string[]; icons?: Component[]; columns?: string[]
  value?: number | null; caption?: string; risk?: boolean
}
export interface Portfolio {
  metrics: Metric[]
  charts: BoardChart[]
  scope: string
  empty?: string
}
export const [blue, lime, teal, purple] = palette
export const orange = '#f59b34', red = '#e64b4b'
export const weekdays = ['周一','周二','周三','周四','周五','周六','周日']
export const dueDays = ['今天','明天','后天','+3天','+4天','+5天','+6天']
export const sum = (a: number[]) => a.reduce((s, x) => s + x, 0)
export const ratio = (n: number, total: number) => total > 0 ? 100 * n / total : null
export const percent = (value: number | null) => value == null ? '—' : value.toFixed(1) + '%'
export const metric = (icon: Component, label: string, value: number | null, detail: string, unit = '', tone?: Metric['tone']): Metric =>
  ({ icon, label, value, detail, unit, tone: value != null && value > 0 ? tone : undefined })
export const bars = (name: string, labels: string[], row: Values, unit: string, opts: Partial<BoardChart> = {}): BoardChart =>
  ({ kind: 'bars', name, labels, rows: [row], unit, ...opts })
export const lines = (name: string, rows: Values[], legend: string[], unit: string, description?: string): BoardChart =>
  ({ kind: 'line', name, labels: weekdays, rows, legend, unit, description, colors: [blue,unit === '%' ? lime : teal] })
export const ring = (name: string, labels: string[], row: Values, caption: string, unit: string, opts: Partial<BoardChart> = {}): BoardChart =>
  ({ kind: 'ring', name, labels, rows: [row], caption, unit, colors: [...palette], ...opts })
export const gauge = (name: string, value: number | null, caption: string, labels: string[], row: Values, unit: string, description?: string): BoardChart =>
  ({ kind: 'gauge', name, labels, rows: [row], value, caption, colors:[teal,orange], unit, description })
export const progress = (name: string, labels: string[], icons: Component[], row: Values, unit: string, color: string, description?: string): BoardChart =>
  ({ kind: 'progress', name, labels, rows: [row], icons, unit, colors:[color], description })
export const heat = (name: string, labels: string[], rows: Values[], unit: string, opts: Partial<BoardChart> = {}): BoardChart =>
  ({ kind: 'heat', name, labels, rows, columns: weekdays, unit, ...opts })
export function checkedArray(a: unknown, length: number, check: (x: unknown) => boolean): boolean {
  return Array.isArray(a) && a.length === length && a.every(check)
}
export const noValues = (n: number): Values => Array(n).fill(null)
export function periodText(weekStart: string) {
  const start = new Date(weekStart)
  const end = new Date(start)
  end.setUTCDate(start.getUTCDate() + 6)
  const short = (d:Date) => d.toISOString().slice(5,10).replace('-', '/')
  return short(start) + ' — ' + short(end)
}
