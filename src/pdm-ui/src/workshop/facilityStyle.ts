import { facilityTypes } from './mapGeometry'
import type { FacilityAppearance, WorkshopFacilityType, WorkshopPlan } from './types'

const defaults = new Map(facilityTypes.map(t => [t.id, t]))
const nightColors: Record<string, string> = {
  pass: '#685739', block: '#747f90', column: '#aab0ba', fire: '#eb7662', machine: '#657291',
  wall: '#c9cfd8', gate: '#4bd5c8', pier: '#c9cfd8',
}
export const patterns = {
  cell: { solid: '实色', hatch: '斜纹', ring: '圆环', bar: '横杠', frame: '方框' },
  line: { line: '实线', dashed: '虚线', double: '双线', gate: '门形' },
  point: { pier: '方柱', circle: '圆点', square: '方块' },
} as const

export function facilityAppearance(t: WorkshopFacilityType): FacilityAppearance {
  return t.appearance ?? defaults.get(t.id)?.appearance ?? (t.kind === 'cell' ? 'solid' : t.kind === 'line' ? 'line' : 'pier')
}

export function facilityInk(color: string) {
  const rgb = Number.parseInt(color.slice(1), 16)
  const brightness = (rgb >> 16) * .299 + (rgb >> 8 & 255) * .587 + (rgb & 255) * .114
  return brightness > 145 ? '#172033' : '#fff'
}

export function facilityChip(t: WorkshopFacilityType) {
  return {
    'data-tool': t.id, 'data-appearance': facilityAppearance(t), 'data-kind': t.kind,
    style: { '--swatch': t.color, '--ink': facilityInk(t.color) },
  }
}

export function defaultFacility(id: string, dark: boolean) {
  const base = defaults.get(id)
  return base && dark ? { ...base, color: nightColors[id] ?? base.color } : base
}

export function facilityTools(plan: WorkshopPlan, dark: boolean) {
  const tools = new Map(facilityTypes.map(t => [t.id, defaultFacility(t.id, dark)!]))
  for (const t of plan.overrides ?? []) tools.set(t.id, t)
  for (const t of plan.custom) tools.set(t.id, t)
  return tools
}

export function withFacility(plan: WorkshopPlan, item: WorkshopFacilityType, reset = false): WorkshopPlan {
  if (defaults.has(item.id)) {
    const overrides = (plan.overrides ?? []).filter(t => t.id !== item.id)
    if (!reset) overrides.push(item)
    return { ...plan, overrides }
  }
  const custom = plan.custom.some(t => t.id === item.id)
    ? plan.custom.map(t => t.id === item.id ? item : t)
    : [...plan.custom, item]
  return { ...plan, custom }
}
