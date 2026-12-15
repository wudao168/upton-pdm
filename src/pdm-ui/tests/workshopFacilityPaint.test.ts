import { describe, expect, it } from 'vitest'
import { facilityInk } from '../src/workshop/facilityStyle'
import { mapView } from '../src/workshop/mapGeometry'
import { paintMap } from '../src/workshop/mapPaint'
import type { WorkshopFacilityType, WorkshopPlan } from '../src/workshop/types'

type Facility = WorkshopFacilityType
type Mark = { type: string; color: string; lines: number; dash: number[] }
const tint = '#285b91'

function render(tool: Facility, keys: string[], preview = false, dark = false, erase = false) {
  const marks: Mark[] = []
  const record = (type: string, color: string) => marks.push({ type, color, lines: ctx.lines, dash: ctx.dash })
  const ctx = {
    dash: [] as number[], lines: 0, fillStyle: '', strokeStyle: '', globalAlpha: 1, arcPath: false,
    setTransform() {}, clearRect() {}, translate() {}, moveTo() {}, fillText() {},
    measureText: () => ({ width: 10 }),
    setLineDash(value: number[]) { this.dash = value },
    beginPath() { this.lines = 0; this.arcPath = false },
    lineTo() { this.lines++ },
    arc() { this.arcPath = true },
    fill() { record(this.arcPath ? 'dot' : 'fill', this.fillStyle) },
    stroke() { record(this.arcPath ? 'circle' : 'line', this.strokeStyle) },
    fillRect() { record('fill', this.fillStyle) },
    strokeRect() { record('outline', this.strokeStyle) },
  }
  const canvas = document.createElement('canvas')
  Object.defineProperty(canvas, 'getContext', { value: () => ctx })
  const plan: WorkshopPlan = {
    halls: [{ id: 'A', name: '装配', x: 0, y: 0, width: 8, height: 8 }],
    facilities: preview && !erase ? {} : Object.fromEntries(keys.map(key => [key, tool.id])),
    custom: [], cellWidth: 2, cellHeight: 2,
  }
  paintMap(canvas, {
    plan, mode: preview ? 'facility' : 'view', view: mapView(plan, 180, 210, 1, false), dark,
    selected: new Set(), occupied: new Map(), preview: new Set(preview ? keys : []), gap: 3,
    erase, active: '', scroll: { x: 0, y: 0 }, tools: new Map([[tool.id, tool]]), tool: erase ? undefined : tool,
  })
  return marks
}

describe('设施外观绘制', () => {
  it.each(['solid', 'hatch', 'ring', 'bar', 'frame'] as const)('占格设施 %s 预览与落位使用相同颜色、图案', appearance => {
    const tool: Facility = { id: 'fire', name: '消防栓', kind: 'cell', color: tint, appearance }
    const keys = ['A.1.1']
    const marks = render(tool, keys)
    expect(render(tool, keys, true)).toEqual(marks)
    expect(render({ ...tool, id: 'custom' }, keys)).toEqual(marks)
    expect(marks.some(m => m.color === tint && m.type === 'fill')).toBe(true)
    const accents = marks.filter(m => m.type !== 'fill' && m.color === facilityInk(tint))
    if (appearance === 'solid') expect(accents).toHaveLength(0)
    if (appearance === 'hatch') expect(accents[0].lines).toBeGreaterThan(1)
    if (appearance === 'ring') expect(accents[0].type).toBe('circle')
    if (appearance === 'bar') expect(accents[0]).toMatchObject({ type: 'line', lines: 1 })
    if (appearance === 'frame') expect(accents[0].type).toBe('outline')
  })

  it.each(['line', 'dashed', 'double', 'gate'] as const)('沿边设施 %s 横纵预览一致，门形只绘制整段的两个端头', appearance => {
    const tool: Facility = { id: 'wall', name: '墙体', kind: 'line', color: tint, appearance }
    for (const keys of [['h:A.1.1', 'h:A.2.1'], ['v:A.1.1', 'v:A.1.2']]) {
      const marks = render(tool, keys)
      expect(render(tool, keys, true)).toEqual(marks)
      expect(render({ ...tool, id: 'custom' }, keys)).toEqual(marks)
      const strokes = marks.filter(m => m.color === tint && m.type === 'line')
      expect(strokes).toHaveLength(appearance === 'gate' || appearance === 'double' ? 4 : 2)
      expect(strokes.every(m => m.dash.length > 0)).toBe(appearance === 'dashed')
    }
  })

  it.each(['pier', 'circle', 'square'] as const)('沿边点位 %s 内置和自定义外观一致', appearance => {
    const tool: Facility = { id: 'pier', name: '立柱', kind: 'point', color: tint, appearance }
    const keys = ['p:A.4.1']
    const marks = render(tool, keys)
    expect(render(tool, keys, true)).toEqual(marks)
    expect(render({ ...tool, id: 'custom' }, keys)).toEqual(marks)
    const fills = marks.filter(m => m.color === tint)
    expect(fills).toHaveLength(appearance === 'pier' ? 2 : 1)
    expect(fills[0].type).toBe(appearance === 'circle' ? 'dot' : 'fill')
  })

  it('低反差色保留原色并增加轮廓，擦除预览用危险色', () => {
    for (const [dark, color] of [[false, '#ffffff'], [true, '#000000'], [true, '#264069']] as const) {
      const tool: Facility = { id: 'zone', name: '隔离区', color, kind: 'cell', appearance: 'solid' }
      const marks = render(tool, ['A.2.2'], false, dark)
      expect(marks.some(m => m.type === 'fill' && m.color === tool.color)).toBe(true)
      expect(marks.filter(m => m.type === 'outline')).toHaveLength(2)
    }
    const gate: Facility = { id: 'gate', name: '大门', color: tint, kind: 'line', appearance: 'line' }
    const erased = render(gate, ['v:A.1.1'], true, false, true)
    expect(erased.some(m => m.color === tint)).toBe(false)
    expect(erased.some(m => m.type === 'line' && m.color === '#c52b3f')).toBe(true)
  })
})
