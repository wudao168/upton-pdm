import { describe, expect, it } from 'vitest'
import { boardScale, appendStroke, cellCount, edgeKeys, gridHit, mapView, rectangleKeys, resizePlan, snappedHall, totalCells, validatePlan, worldEdges } from '../src/workshop/mapGeometry'
import type { WorkshopPlan } from '../src/workshop/types'

function sample(): WorkshopPlan {
  return {
    halls: ['a', 'b', 'c'].map((id, i) => ({ id, name: '车间' + i, x: 20 * i, y: 0, width: 20, height: 80 })),
    facilities: { 'v:a.10.3': 'wall', 'p:b.10.8': 'pier', 'c.2.4': 'fire', 'a.4.8': 'pass' },
    cellWidth: 2, cellHeight: 2, custom: [],
  }
}

describe('装配场地平面图', () => {
  it('文字注释随车间保留，不占格，缩小越界、重复位置和非法文本不允许保存', () => {
    const plan = sample()
    const note = { hallId: 'a', x: 5.5, y: 10, text: '装配区' }
    plan.annotations = [note]
    expect(validatePlan(plan)).toBe('')
    expect(totalCells(plan)).toBe(1200)
    const narrow = { ...plan, halls: plan.halls.map(h => ({ ...h, width: 10 })) }
    expect(resizePlan(plan, narrow, [])).toContain('注释')
    expect(validatePlan({ ...plan, annotations: [note, note] })).toContain('同一位置')
    expect(validatePlan({ ...plan, annotations: [{ ...note, text: '   ' }] })).toContain('注释')
    expect(validatePlan({ ...plan, annotations: [{ ...note, text: '字'.repeat(65) }] })).toContain('注释')
    expect(validatePlan({ ...plan, annotations: [{ ...note, x: 1.2 }] })).toContain('注释')
  })
  it('按米等比绘制，不把单格间隙纳入数据尺寸，支持负坐标与小数尺寸', () => {
    const plan = sample()
    expect(totalCells(plan)).toBe(1200)
    expect(cellCount(.3, .1)).toBe(3)
    plan.halls[2].x = -20
    plan.halls[2].y = 6.25
    expect(validatePlan(plan)).toBe('')
    for (const zoom of [1, 1.5, 3, 12]) {
      const view = mapView(plan, 460, 610, zoom, false), b = view.boxes[2]
      expect(view.sx).toBe(view.sy)
      expect(gridHit(view, { x: b.x + view.sx * 2.4, y: b.y + view.sy * 3.1 })).toMatchObject({ id: 'c', x: 2, y: 3 })
    }
  })
  it('独立移动时吸附接边但不允许重叠，保留原车间标识', () => {
    const plan = sample()
    const next = snappedHall(plan, plan.halls[2], -1.7, 23, 4)
    expect(next).toMatchObject({ id: 'c', x: 40, y: 6 })
    plan.halls[2] = { ...next, x: 39 }
    expect(validatePlan(plan)).toContain('重叠')
  })
  it('分隔线上墙和点位可共存，同一位置从两侧点选同一设施', () => {
    const plan = sample(), edges = worldEdges(plan)
    const fromB = { id: 'b', bx: 10, by: 8, x: 9, y: 8, direction: 'v' as const }
    const fromC = { ...fromB, id: 'c', bx: 0, x: 0 }
    expect(edgeKeys(plan, edges, 'c', true, fromC, fromC)).toEqual(['p:b.10.8'])
    expect(edgeKeys(plan, edges, 'c', false, fromB, { ...fromB, y: 10 })).toEqual(['v:c.0.8', 'v:c.0.9', 'v:c.0.10'])
    expect(edgeKeys(plan, edges, '', false, fromC, fromC)).toEqual(['v:b.10.8'])
    plan.facilities['p:c.0.8'] = 'pier'
    expect(validatePlan(plan)).toContain('边线设施重叠')
  })
  it('矩形追加合并时保留缺口，连续橡皮擦高速扫过仍逐格选中', () => {
    const a = { id: 'b', bx: 0, by: 0, x: 1, y: 8, direction: 'v' as const }
    const selected = new Set([
      ...rectangleKeys(a, { ...a, x: 3, y: 15 }),
      ...rectangleKeys({ ...a, y: 12 }, { ...a, x: 8, y: 15 }),
      ...rectangleKeys({ ...a, x: 7, y: 9 }, { ...a, x: 8, y: 10 }),
    ])
    expect(selected.size).toBe(48)
    expect(selected.has('b.6.11')).toBe(false)
    const stroke = new Set<string>()
    appendStroke(stroke, a, { ...a, x: 8 })
    expect(stroke.size).toBe(8)
    appendStroke(stroke, { ...a, x: 8 }, { ...a, x: 8, y: 12 })
    expect(stroke.size).toBe(12)
    expect(stroke.has('b.2.11')).toBe(false)
  })
  it('缩小车间和变更格宽前保护占用、设施及边缘归属', () => {
    const plan = sample(), next = sample()
    next.halls[0].width = 18
    expect(resizePlan(plan, next, [])).toMatchObject({ facilities: { 'v:a.9.3': 'wall', 'a.4.8': 'pass' } })
    expect(resizePlan(plan, next, ['a.9.7'])).toContain('项目占用')
    next.halls[0].width = 8
    expect(resizePlan(plan, next, [])).toContain('设施超出范围')
    expect(resizePlan(plan, { ...plan, cellHeight: 3 }, ['c.0.0'])).toContain('释放')
    expect(plan.facilities['v:a.10.3']).toBe('wall')
  })
  it('拒绝无效尺寸、空名、重复名、超限网格', () => {
    const plan = sample()
    expect(validatePlan({ ...plan, cellWidth: 0 })).toContain('尺寸')
    expect(validatePlan({ ...plan, cellWidth: 1.00001 })).toContain('尺寸')
    expect(validatePlan({ ...plan, cellWidth: .01 })).toContain('20000')
    plan.halls[0].name = ' '
    expect(validatePlan(plan)).toContain('名称')
    plan.halls[0].name = plan.halls[1].name
    expect(validatePlan(plan)).toContain('名称')
  })
  it('初始整面共墙按新格长重新分段，不覆盖门洞', () => {
    const plan = sample()
    plan.facilities = Object.fromEntries(Array.from({ length: 40 }, (_, y) => ['v:a.10.' + y, 'wall']))
    const change = resizePlan(plan, { ...plan, cellHeight: 4, cellWidth: 4 }, [])
    if (typeof change === 'string') throw new Error(change)
    expect(Object.keys(change.facilities)).toHaveLength(20)
    expect(change.facilities['v:a.5.19']).toBe('wall')
    expect(change.facilities['v:a.5.20']).toBeUndefined()
    plan.facilities['v:a.10.18'] = 'gate'
    expect(resizePlan(plan, { ...plan, cellHeight: 4 }, [])).toContain('设施超出范围')
    expect(plan.facilities['v:a.10.18']).toBe('gate')
  })
  it('错位相邻的车间也要拦截部分重叠的边线', () => {
    const plan = sample()
    plan.halls[1].y = 1
    plan.facilities['v:b.0.3'] = 'gate'
    expect(validatePlan(plan)).toContain('设施重叠')
    plan.halls[1].y = 2
    expect(validatePlan(plan)).toBe('')
  })
  it('调整尺寸预览仅平移贴合的右邻或下邻，可关闭连动，不改变原布局', () => {
    const old = sample()
    old.halls.push({ id: 'd', name: '备料', x: 0, y: 80, width: 20, height: 10 })
    old.halls.push({ id: 'e', name: '打包', x: 100, y: 20, width: 20, height: 10 })
    const requested = { ...old, halls: old.halls.map(h => h.id === 'a' ? { ...h, width: 26, height: 90 } : h) }
    const next = resizePlan(old, requested, [])
    if (typeof next === 'string') throw new Error(next)
    expect(next.halls.map(h => [h.x, h.y])).toEqual([[0, 0], [26, 0], [46, 0], [0, 90], [100, 20]])
    expect(old.halls[1].x).toBe(20)
    expect(resizePlan(old, requested, [], false)).toContain('重叠')
  })
})

it('电视按可用尺寸放大，普通桌面不变，车间标注保留上下边距', () => {
  expect(boardScale(1620, 920, false)).toBe(1)
  expect(boardScale(1900, 1050, true)).toBeGreaterThan(1)
  const scale = boardScale(3800, 2100, true)
  expect(scale).toBe(2.5)
  const view = mapView(sample(), 1780, 1800, 1, false, scale)
  const first = view.boxes[0]
  expect(first.y).toBeGreaterThanOrEqual(24 * scale)
  expect(view.height - first.y - first.h).toBeGreaterThanOrEqual(24 * scale)
  expect(gridHit(view, {x:first.x + view.sx / 2, y:first.y + view.sy / 2})).toMatchObject({ id:'a', x:0, y:0 })
})
