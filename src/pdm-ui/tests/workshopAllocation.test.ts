import { ref, shallowRef } from 'vue'
import { describe, expect, it } from 'vitest'
import { connectedArea, indexBoard, translateArea, utilisation } from '../src/workshop/allocation'
import type { WorkshopAllocation, WorkshopBoard, WorkshopMode } from '../src/workshop/types'
import { useWorkshopAllocation } from '../src/workshop/useWorkshopAllocation'

const today = '2026-12-12'
const origin = 'A.1.1'
const elbow = [origin, 'A.1.2', 'A.1.3', 'A.2.3', 'A.3.3']
const otherArea = ['A.4.3', 'A.4.4', 'B.1.1']
const reserved = 'B.4.4'
const anonymous = 'A.7.4'
const viewOnly = 'B.0.4'

function data(): WorkshopBoard {
  const entry = (id: string, projectId: string | null, cells: string[], color: string, due: string | null): WorkshopAllocation => ({
    id, projectId, cells, color, startDate: '2026-12-05', expectedReleaseDate: due, remark: projectId === 'alpha' ? '总装北侧' : '',
  })
  return {
    version: 8, today, canAssign: true, canManage: false, canUndo: true, history: [],
    plan: {
      cellWidth: 2, cellHeight: 2, custom: [],
      halls: ['A', 'B', 'C'].map((id, i) => ({ id, name: id + ' 车间', x: i * 20, y: 0, width: 20, height: 80 })),
      facilities: { 'v:A.4.3': 'wall', 'p:A.4.3': 'pier', 'h:A.4.4': 'gate', 'A.2.2': 'pass', 'C.8.8': 'column' },
    },
    projects: [
      { id: 'alpha', code: 'P-01', name: '总装', managerName: '张伟', canAssign: true, deliveryDate: '2026-12-20' },
      { id: 'beta', code: '', name: '工装', managerName: '张伟', canAssign: false },
      { id: 'gamma', code: 'P-03', name: '调试', managerName: '李明', canAssign: true, deliveryDate: '2026-12-26' },
    ],
    allocations: [
      entry('one', 'alpha', [...elbow], '#64b7a7', '2026-12-28'),
      entry('two', 'alpha', [...otherArea], '#64b7a7', '2026-12-11'),
      entry('three', 'beta', [viewOnly], '#E7A475', null),
      entry('four', null, [anonymous], '#999999', null),
    ],
    reservedCells: [reserved],
  }
}

function session(initialMode: WorkshopMode = 'assign', day = today) {
  const board = shallowRef<WorkshopBoard | undefined>(data())
  const mode = ref<WorkshopMode>(initialMode), date = ref(day)
  const model = useWorkshopAllocation(board, mode, date)
  model.reset()
  return { ...model, board, mode, date }
}

describe('占用索引和场地面积', () => {
  it('按项目合并多个车间，预约和匿名占用不泄露项目信息，逾期仍计为占用', () => {
    const board = data()
    const { totals, occupied, reserved: future, cells, nextColor } = indexBoard(board)
    expect(totals.get('alpha')).toEqual({ color: '#64b7a7', cells: [...elbow, ...otherArea], due: true })
    expect(totals.get('beta')?.due).toBe(false)
    expect(totals.size).toBe(2)
    expect(occupied.get(origin)?.label).toBe('P-01')
    expect(occupied.get(viewOnly)?.label).toBe('工装')
    expect(occupied.get(anonymous)).toMatchObject({ label: '已占用', projectId: undefined })
    expect(occupied.get(reserved)).toMatchObject({ label: '已预约' })
    expect(occupied.get(reserved)?.projectId).toBeUndefined()
    expect(future.has(reserved)).toBe(true)
    expect(cells.has(reserved)).toBe(false)
    expect(nextColor.toUpperCase()).not.toBe('#64B7A7')
    expect(nextColor.toUpperCase()).not.toBe('#E7A475')
    expect(nextColor).toMatch(/^#[a-f0-9]{6}$/i)
  })

  it('只扣占格设施，部分边缘、墙门和边线立柱不多计或重复扣减', () => {
    const board = data()
    const { occupied } = indexBoard(board)
    const sums = utilisation(board.plan, occupied)
    expect(sums).toMatchObject({ total: 4800, capacity: 1198, used: 11 })
    expect(sums.halls.map(h => [h.used, h.capacity])).toEqual([[8, 399], [3, 400], [0, 399]])
    board.plan.halls[2].width = 21
    expect(utilisation(board.plan, occupied)).toMatchObject({ total: 4880, capacity: 1198 })
  })

  it('四邻域只穿过门，不跨墙、不跨车间、不跨角点或填补缺口', () => {
    const { plan } = data(), all = [...elbow, ...otherArea]
    expect(connectedArea(plan, all, origin)).toEqual(elbow)
    expect(connectedArea(plan, all, 'A.4.4')).toEqual(['A.4.4', 'A.4.3'])
    expect(connectedArea(plan, all, 'A.2.2')).toEqual([])
    expect(connectedArea(plan, all, 'B.1.1')).toEqual(['B.1.1'])
    plan.facilities['v:A.4.3'] = 'gate'
    expect(connectedArea(plan, all, origin)).toEqual([...elbow, 'A.4.3', 'A.4.4'])
    plan.facilities['h:A.4.4'] = 'wall'
    expect(connectedArea(plan, all, 'A.4.4')).toEqual(['A.4.4'])
  })
})

describe('组合选区、项目分配与撤销', () => {
  it('多框追加、单格反选、减选、重叠去重与一次一撤销，保留跨车间选区', () => {
    const m = session()
    m.pick(['C.0.0', 'C.0.1', 'C.0.2'], 'box')
    m.pick(['C.0.2', 'C.1.2', 'C.2.2', 'C.2.2'], 'box')
    m.pick(['A.8.8'], 'click')
    const combined = ['C.0.0', 'C.0.1', 'C.0.2', 'C.1.2', 'C.2.2', 'A.8.8']
    expect(m.selected.value).toEqual(combined)
    m.pick(['C.0.2'], 'click')
    expect(m.selected.value).not.toContain('C.0.2')
    m.action.value = 'subtract'
    m.pick(['C.0.0', 'C.0.1', 'C.9.9'], 'box')
    expect(m.selected.value).toEqual(['C.1.2', 'C.2.2', 'A.8.8'])
    m.undoPick()
    m.undoPick()
    expect(m.selected.value).toEqual(combined)
    m.reset()
    expect(m.dirty.value).toBe(false)
    expect(m.undo.value).toEqual([])
    expect(m.action.value).toBe('add')
  })

  it('框选跳过设施、其他项目、预约、匿名占用；单击预约时保留原选区', () => {
    const m = session()
    m.pick(['C.1.1', reserved, viewOnly, anonymous, 'C.8.8', origin], 'box')
    expect(m.selected.value).toEqual(['C.1.1'])
    expect(m.notice.value).toContain('5')
    m.pick([reserved], 'click')
    expect(m.notice.value).toContain('预约')
    expect(m.selected.value).toEqual(['C.1.1'])
    expect(m.undo.value).toHaveLength(1)
  })

  it('新分配仅可使用主项目，历史子项目保留原授权、颜色、移动与释放范围', () => {
    const m = session()
    const current = m.board.value!
    m.board.value = { ...current, projects: current.projects.map(p => p.id === 'alpha'
      ? { ...p, isSubproject:true, rootProjectId:'gamma' } : p) }
    m.pick(['C.1.1'], 'click')
    m.choose('alpha')
    expect(m.chosen.value).toBeUndefined()
    expect(m.allocation()).toBeUndefined()
    m.choose('gamma')
    expect(m.form.color).toBe('#64b7a7')
    expect(m.allocation()).toMatchObject({projectId:'gamma'})
    m.reset(origin)
    m.start('resize')
    m.pick(['C.1.1'], 'click')
    expect(m.allocation()).toBeUndefined()
    expect(m.notice.value).toContain('主项目')
    m.start('move')
    m.pick([origin,'C.1.1'], 'box')
    expect(m.allocation()).toMatchObject({projectId:'alpha'})
    m.start('release',true)
    expect(m.selected.value).toHaveLength(elbow.length)
    expect(m.projectId.value).toBe('alpha')
  })

  it('已有项目沿用颜色，另一个项目自动换色；分配时核实项目权限和日期顺序', () => {
    const m = session()
    m.pick(['C.1.1', 'C.1.2'], 'box')
    expect(m.allocation()).toBeUndefined()
    m.choose('beta')
    expect(m.allocation()).toBeUndefined()
    expect(m.notice.value).toContain('权限')
    m.choose('alpha')
    expect(m.form.color).toBe('#64b7a7')
    expect(m.form.expectedReleaseDate).toBe('2026-12-20')
    m.choose('gamma')
    expect(m.form.color).toBe(m.index.value!.nextColor)
    m.form.startDate = '2026-12-11'
    expect(m.allocation()).toBeUndefined()
    m.form.startDate = '2026-12-27'
    expect(m.allocation()).toBeUndefined()
    m.choose('gamma')
    expect(m.form.expectedReleaseDate).toBeNull()
    m.form.color = '#124578'
    m.form.remark = '待调试'
    expect(m.allocation()).toEqual({
      projectId: 'gamma', color: '#124578', cells: ['C.1.1', 'C.1.2'],
      startDate: '2026-12-27', expectedReleaseDate: null, remark: '待调试',
    })
  })

  it('连续操作只保留最近四十次撤销，撤销后清除冲突提示', () => {
    const m = session()
    for (let i = 0; i < 41; i++) m.pick(['C.1.1'], 'click')
    expect(m.undo.value).toHaveLength(40)
    m.pick([reserved], 'click')
    for (let i = 0; i < 42; i++) m.undoPick()
    expect(m.undo.value).toEqual([])
    expect(m.notice.value).toBe('')
    expect(m.selected.value).toEqual(['C.1.1'])
  })
})

describe('项目操作菜单和释放', () => {
  it('右键定位受窗口约束，历史、匿名和仅查看项目没有编辑菜单', () => {
    const m = session('view')
    const point = { x: window.innerWidth + 40, y: window.innerHeight + 40 }
    m.pick([origin], 'context', point)
    expect(m.menu.value?.x).toBeLessThan(window.innerWidth)
    expect(m.menu.value?.y).toBeLessThan(window.innerHeight)
    expect(m.projectId.value).toBe('alpha')
    for (const key of [anonymous, viewOnly]) {
      m.pick([key], 'context', point)
      expect(m.menu.value).toBeUndefined()
      expect(m.editable.value).toBe(false)
      m.start('release')
      expect(m.mode.value).toBe('view')
    }
    m.date.value = '2026-12-11'
    m.pick([origin], 'context', point)
    expect(m.menu.value).toBeUndefined()
    expect(m.editable.value).toBe(false)
    m.start('resize')
    expect(m.task.value).toBe('allocate')
  })

  it('右键不会替换未确认的选区，关闭详情后可重新分配', () => {
    const m = session()
    m.pick(['C.1.1'], 'click')
    m.pick([origin], 'context', { x: 0, y: 0 })
    expect(m.menu.value).toBeUndefined()
    expect(m.notice.value).toContain('选区')
    expect(m.selected.value).toEqual(['C.1.1'])
    m.reset()
    m.pick([origin], 'click')
    expect(m.detail.value?.id).toBe('one')
    m.pick(['C.1.2'], 'click')
    expect(m.detail.value).toBeUndefined()
    expect(m.selected.value).toEqual(['C.1.2'])
  })

  it('切换到预约格时收起之前项目的释放入口，编辑期间的未确认选区仍保留', () => {
    const m = session('view')
    m.pick([origin], 'click')
    expect(m.editable.value).toBe(true)
    m.pick([reserved], 'click')
    expect(m.detail.value).toBeUndefined()
    expect(m.editable.value).toBe(false)
    expect(m.notice.value).toContain('预约')
    m.pick([origin], 'click')
    m.start('release', true)
    m.pick([reserved], 'click')
    expect(m.selected.value).toEqual(elbow)
    expect(m.projectId.value).toBe('alpha')
  })

  it('整项目、当前连通区、部分笔刷释放边界不同，选中不直接修改存储数据', () => {
    const m = session('view')
    m.pick([origin], 'context', { x: 60, y: 100 })
    m.start('release', true)
    expect(m.menu.value).toBeUndefined()
    expect(m.mode.value).toBe('assign')
    expect(m.total.value).toEqual([...elbow, ...otherArea])
    expect(m.selected.value).toEqual(elbow)
    m.start('release')
    expect(m.selected.value).toEqual([])
    expect(m.action.value).toBe('erase')
    m.pick([origin, 'A.1.2', anonymous, viewOnly, 'A.2.2', reserved], 'stroke')
    expect(m.selected.value).toEqual([origin, 'A.1.2'])
    expect(m.notice.value).toContain('4')
    m.pick(['A.1.2', 'A.1.3', 'B.1.1'], 'box')
    expect(m.selected.value).toEqual([origin, 'A.1.2', 'A.1.3', 'B.1.1'])
    m.undoPick()
    expect(m.selected.value).toEqual([origin, 'A.1.2'])
    expect(m.allocation()).toBeUndefined()
    expect(m.board.value).toEqual(data())
  })
})

describe('调整范围和移动位置', () => {
  it('调整仅替换原连通区，保留日期、颜色和备注；已撤销或完全清空的选区不可提交', () => {
    const m = session()
    m.pick([origin], 'click')
    m.start('resize')
    expect(m.different.value).toBe(false)
    expect(m.allocation()).toBeUndefined()
    m.pick(['A.1.3'], 'click')
    m.pick(['A.2.1', 'A.4.3', 'A.2.2', reserved], 'box')
    expect(m.allocation()).toEqual({
      projectId: 'alpha', replaceCells: elbow, cells: [origin, 'A.1.2', 'A.2.3', 'A.3.3', 'A.2.1'],
      startDate: '2026-12-05', expectedReleaseDate: '2026-12-28', color: '#64b7a7', remark: '总装北侧',
    })
    m.undoPick()
    m.undoPick()
    expect(m.allocation()).toBeUndefined()
    m.action.value = 'subtract'
    m.pick(elbow, 'box')
    expect(m.allocation()).toBeUndefined()
  })

  it('跨间拖动保持原形，冲突、越界或起点错误都不改动上一次有效预览', () => {
    const m = session()
    m.pick([origin], 'click')
    m.start('move')
    m.pick(['A.2.3', 'C.3.4'], 'box')
    const valid = ['C.2.2', 'C.2.3', 'C.2.4', 'C.3.4', 'C.4.4']
    expect(m.allocation()).toMatchObject({ replaceCells: elbow, cells: valid })
    for (const target of ['C.9.38', 'C.7.6', 'B.4.2', 'A.7.4', 'B.0.4', 'B.1.1', 'X.1.1']) {
      m.pick([origin, target], 'box')
      expect(m.notice.value).toContain('空闲范围')
      expect(m.selected.value).toEqual(valid)
    }
    m.pick(['A.0.1', 'C.0.1'], 'box')
    expect(m.notice.value).toContain('原区域')
    m.pick(['C.3.5'], 'click')
    expect(m.selected.value).toEqual(['C.3.5', 'C.3.6', 'C.3.7', 'C.4.7', 'C.5.7'])
    expect(translateArea(m.board.value!.plan, [...elbow, 'B.1.1'], origin, 'C.2.2', m.index.value!.occupied)).toBeUndefined()
  })

  it('撤销授权或缺少账号项目后，调整命令不再生成', () => {
    const m = session()
    m.pick([origin], 'click')
    m.start('resize')
    m.pick(['A.1.4'], 'click')
    expect(m.allocation()).toBeDefined()
    const board = m.board.value!
    m.board.value = { ...board, canAssign: false, projects: board.projects.map(p => ({ ...p, canAssign: false })) }
    expect(m.editable.value).toBe(false)
    expect(m.allocation()).toBeUndefined()
    m.board.value = undefined
    expect(m.index.value).toBeUndefined()
    expect(m.allocation()).toBeUndefined()
  })
})
