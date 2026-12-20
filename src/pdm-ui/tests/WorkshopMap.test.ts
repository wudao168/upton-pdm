import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import { ElMessageBox } from 'element-plus'
import { afterEach, expect, it, vi } from 'vitest'
import WorkshopMap from '../src/workshop/WorkshopMap.vue'
import { mapView } from '../src/workshop/mapGeometry'
import { breathCycleMs } from '../src/workshop/tourTiming'
import type { WorkshopMode, WorkshopOccupant, WorkshopPlan } from '../src/workshop/types'

let wrapper: ReturnType<typeof mount>

function setup(mode: WorkshopMode) {
  const plan: WorkshopPlan = {
    halls: ['A', 'B', 'C'].map((id, i) => ({ id, name: id + ' 车间', x: i * 20, y: 0, width: 20, height: 80 })),
    facilities: {}, custom: [], cellWidth: 2, cellHeight: 2,
  }
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(740)
  vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(625)
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(null)
  wrapper = mount(WorkshopMap, {
    props: {
      plan, mode, occupied: new Map([['C.0.0', { label: '已占用', color: '#aaaaaa' }]]),
    },
  })
  const view = mapView(plan, 740, 625, 1, mode === 'arrange')
  const at = (x: number, y: number) => ({ clientX: view.boxes[0].x + x * view.sx, clientY: view.boxes[0].y + y * view.sy })
  const pointer = (type: string, x: number, y: number) =>
    wrapper.get('canvas').trigger(type, { pointerId: 3, button: 0, ...at(x, y) })
  const stroke = async (fromX: number, fromY: number, toX = fromX, toY = fromY) => {
    await pointer('pointerdown', fromX, fromY)
    await pointer('pointermove', toX, toY)
    await pointer('pointerup', toX, toY)
  }
  return { at, pointer, stroke, plan }
}
afterEach(() => { wrapper?.unmount(); vi.restoreAllMocks(); vi.unstubAllGlobals() })

it('在设施上框选添加注释，修改和删除不改变格子或面积', async () => {
  const { stroke, plan } = setup('facility')
  const confirm = (value: string) => ({ action: 'confirm', value } as Awaited<ReturnType<typeof ElMessageBox.prompt>>)
  const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValueOnce(confirm(' 办公室 '))
    .mockResolvedValueOnce(confirm('办公区'))
    .mockRejectedValueOnce('cancel')
  const original = { ...plan, facilities: { 'A.1.2': 'pass' } }
  await wrapper.setProps({ plan: original })
  await wrapper.findAll('button').find(b => b.text() === '文字注释')!.trigger('click')
  await stroke(1.5, 2.5, 4.5, 4.5)
  const latest = () => wrapper.emitted('update:plan')!.at(-1)![0] as WorkshopPlan
  expect(latest()).toEqual({ ...original, annotations: [{ hallId: 'A', x: 3, y: 3.5, text: '办公室' }] })
  await wrapper.setProps({ plan: latest() })
  await wrapper.get('[title="编辑注释 办公室"]').trigger('click')
  await nextTick()
  expect(latest().annotations?.[0]?.text).toBe('办公区')
  await wrapper.setProps({ plan: latest() })
  await stroke(8, 9)
  expect(prompt).toHaveBeenCalledTimes(3)
  expect(wrapper.emitted('update:plan')).toHaveLength(2)
  await wrapper.get('[aria-label="删除注释 办公区"]').trigger('click')
  expect(latest()).toEqual({ ...original, annotations: [] })
  expect(wrapper.emitted('pick')).toBeUndefined()
})

it('默认格间距为 2 px，切换页签保留手动设置', async () => {
  setup('view')
  const slider = wrapper.get<HTMLInputElement>('.wm-actions input[type="range"]')
  expect(slider.element.value).toBe('2')
  await slider.setValue('4')
  await wrapper.setProps({ mode: 'facility' })
  expect(wrapper.get('.wm-bottom label').text()).toContain('4 px')
  expect(wrapper.find('.wm-facility-panels .wm-statistics').exists()).toBe(true)
})

const clickText = (label: string) => wrapper.findAll('button').find(b => b.text() === label)!.trigger('click')

it('修改内置设施统一更新已有位置、图例与统计的外观，恢复后保留位置', async () => {
  const { stroke } = setup('facility')
  await wrapper.get('[data-tool="pass"]').trigger('click')
  await stroke(2.5, 1.5, 3.5, 1.5)
  const plan = wrapper.emitted('update:plan')![0][0] as WorkshopPlan
  await wrapper.setProps({ plan })
  expect(wrapper.findAll('.wm-pencil')).toHaveLength(8)
  await wrapper.get('[aria-label="编辑过道"]').trigger('click')
  await wrapper.get('.wm-editor input[type="text"]').setValue('通道')
  await wrapper.get('.wm-editor input[type="color"]').setValue('#10409f')
  await clickText('斜纹')
  await clickText('应用修改')
  const styled = wrapper.emitted('update:plan')![1][0] as WorkshopPlan
  expect(styled.overrides).toEqual([{ id: 'pass', kind: 'cell', name: '通道', color: '#10409f', appearance: 'hatch' }])
  expect(styled.facilities).toEqual(plan.facilities)
  expect(plan.overrides).toBeUndefined()
  await wrapper.setProps({ plan: styled })
  for (const selector of ['.wm-legend', '.wm-option', '.wm-statistics']) {
    const chip = wrapper.get(selector + ' [data-tool="pass"]')
    expect(chip.attributes('data-appearance')).toBe('hatch')
    expect(chip.attributes('style')).toContain('#10409f')
  }
  expect(wrapper.get('.wm-statistics').text()).toContain('通道2 格')
  await wrapper.get('[aria-label="编辑通道"]').trigger('click')
  await clickText('恢复默认')
  expect(wrapper.emitted('update:plan')![2][0]).toEqual({ ...plan, overrides: [] })
})

it('旧自定义设施支持编辑和取消，禁止同名，重选布置方式不沿用无效外观', async () => {
  const { plan } = setup('facility')
  const old = { id: 'guard', name: '护栏', kind: 'line', color: '#c1352c' }
  await wrapper.setProps({ plan: { ...plan, custom: [old] } })
  await wrapper.get('[aria-label="编辑护栏"]').trigger('click')
  await clickText('双线')
  await clickText('取消')
  expect(wrapper.emitted('update:plan')).toBeUndefined()
  await wrapper.get('[aria-label="编辑护栏"]').trigger('click')
  const input = wrapper.get('.wm-editor input[type="text"]')
  await input.setValue('墙体')
  await clickText('应用修改')
  expect(wrapper.get('[role="alert"]').text()).toContain('不重复')
  await input.setValue('隔离护栏')
  await clickText('虚线')
  await clickText('应用修改')
  const styled = wrapper.emitted('update:plan')![0][0] as WorkshopPlan
  expect(styled.custom).toEqual([{ ...old, name: '隔离护栏', appearance: 'dashed' }])
  await wrapper.setProps({ plan: styled })
  await clickText('自定义设施')
  await clickText('斜纹')
  await wrapper.get('.wm-editor select').setValue('point')
  expect(wrapper.get('.wm-patterns [aria-pressed="true"]').text()).toBe('方柱')
  await clickText('圆点')
  await wrapper.get('.wm-editor input[type="text"]').setValue('气源')
  await clickText('添加并使用')
  const added = wrapper.emitted('update:plan')![1][0] as WorkshopPlan
  expect(added.custom[1]).toMatchObject({ name: '气源', kind: 'point', appearance: 'circle' })
  await wrapper.setProps({ mode: 'view', plan: added })
  expect(wrapper.find('.wm-pencil').exists()).toBe(false)
})

async function focusFixture(reduced = false, count = 0, supported = true) {
  let now = 1234.5, serial = 0
  const callbacks = new Map<number, FrameRequestCallback>()
  vi.spyOn(performance, 'now').mockImplementation(() => now)
  vi.stubGlobal('matchMedia', () => ({ matches: reduced, addEventListener() {}, removeEventListener() {} }))
  vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => { callbacks.set(++serial, cb); return serial })
  vi.stubGlobal('cancelAnimationFrame', (key: number) => callbacks.delete(key))
  vi.stubGlobal('Path2D', class {
    cells: number[][] = []
    roundRect(...args: number[]) { this.cells.push(args) }
    rect(...args: number[]) { this.cells.push(args) }
    moveTo() {}
    lineTo() {}
  })
  const flush = (ms = 0) => {
    now += ms
    for (const [id, cb] of [...callbacks]) if (callbacks.delete(id)) cb(now)
  }
  const { plan } = setup('view')
  const base = {
    setTransform() {}, clearRect() {}, translate() {}, beginPath() {}, fillRect() {}, clip() {},
    moveTo() {}, lineTo() {}, fillText() {}, save() {}, restore() {}, stroke() {},
    setLineDash() {}, strokeRect() {}, measureText: () => ({ width: 15 }), fill() {},
  }
  const active = { ...base, fill: vi.fn(), stroke: vi.fn() }
  const animations: { cancel: ReturnType<typeof vi.fn>; startTime: number | null }[] = []
  const animate = vi.fn((_frames: Keyframe[], _options: KeyframeAnimationOptions) => {
    const animation = { cancel: vi.fn(), startTime: null }
    animations.push(animation)
    return animation
  })
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(function (this: HTMLCanvasElement) {
    const layer = this.classList.contains('wm-layer')
    if (layer) Object.defineProperty(this, 'animate', { configurable: true, value: supported ? animate : undefined })
    return (layer ? active : base) as unknown as CanvasRenderingContext2D
  })
  const item = (projectId?: string): WorkshopOccupant => ({ label: projectId || '已占用', projectId, color: '#519eec' })
  const occupied = new Map<string, WorkshopOccupant>([
    ['A.1.0', item('p1')], ['C.1.1', item('p1')], ['A.1.2', item('p1')], ['A.2.1', item('p2')],
    ['A.3.3', item()], ['A.4.4', { label: '已预约', color: '#aaaaaa' }],
  ])
  if (count) {
    occupied.clear()
    for (let i = count - 1; i >= 0; i--) occupied.set('B.' + (i % 3) + '.' + Math.floor(i / 3), item('p1'))
  }
  await wrapper.setProps({ occupied, focusProjectId: 'p1' })
  flush()
  await nextTick()
  const cells = (): number[][] => active.fill.mock.calls.at(-1)![0].cells
  const phase = () => wrapper.get('.wm-layer').attributes('data-phase')
  return { active, animate, animations, callbacks, flush, cells, phase, occupied, plan }
}

it('首帧完整高亮跨车间的非连续选区，整片同步呼吸，期间不逐帧重绘', async () => {
  const { active, animate, callbacks, cells, phase, flush, plan } = await focusFixture()
  expect(phase()).toBe('breathe')
  expect(active.fill).toHaveBeenCalledTimes(1)
  expect(active.stroke).toHaveBeenCalled()
  expect(cells()).toHaveLength(3)
  const [x1, x2, x3] = cells().map(([x]) => x).sort((a, b) => a - b)
  expect(x1).toBe(x2)
  expect(x3 - x1).toBeCloseTo(20 * mapView(plan, 740, 625, 1, false).sx)
  expect(animate).toHaveBeenCalledTimes(1)
  expect(animate.mock.contexts[0]).toBe(wrapper.get('.wm-layer').element)
  expect(active.fill.mock.invocationCallOrder[0]).toBeLessThan(animate.mock.invocationCallOrder[0])
  expect(callbacks.size).toBe(0)
  flush(900)
  flush(1800)
  expect(active.fill).toHaveBeenCalledTimes(1)
  expect(callbacks.size).toBe(0)
})

it('亮度和透明度每 1.8 秒平滑往返，项目未切换时持续呼吸且不重新绘制', async () => {
  const { animate, animations, active, flush, phase } = await focusFixture()
  expect(breathCycleMs).toBe(1800)
  const [frames, options] = animate.mock.calls[0]
  expect(frames).toMatchObject([
    { filter: 'brightness(1)', opacity: 1, easing: 'ease-in-out' },
    { filter: 'brightness(1.28)', opacity: .76, easing: 'ease-in-out' },
    { filter: 'brightness(1)', opacity: 1 },
  ])
  expect(options).toMatchObject({ duration: breathCycleMs, iterations: Infinity })
  expect(options.delay ?? 0).toBe(0)
  expect(animations[0].startTime).toBe(performance.now())
  expect(animations[0]).not.toHaveProperty('onfinish')
  flush(2 * breathCycleMs)
  expect(phase()).toBe('breathe')
  flush(30000)
  expect(phase()).toBe('breathe')
  expect(animations[0].cancel).not.toHaveBeenCalled()
  expect(animate).toHaveBeenCalledTimes(1)
  expect(active.fill).toHaveBeenCalledTimes(1)
})

it('长时间播放后静默刷新和缩放只重建可见选区，始终沿用项目卡片的呼吸起点', async () => {
  const { animate, animations, flush, cells, phase, occupied, plan } = await focusFixture(false, 72)
  const started = animations[0].startTime
  expect(started).toBe(performance.now())
  await wrapper.setProps({ fullscreen: true })
  expect(cells()).toHaveLength(72)
  flush(30000)
  await wrapper.setProps({ plan: { ...plan }, occupied: new Map(occupied) })
  flush()
  expect(cells()).toHaveLength(72)
  expect(animations[0].cancel).toHaveBeenCalledOnce()
  expect(animations[1].startTime).toBe(started)
  await wrapper.get('[aria-label="放大"]').trigger('click')
  flush(350)
  expect(cells().length).toBeLessThan(72)
  expect(animations[1].cancel).toHaveBeenCalledOnce()
  expect(animations[2].startTime).toBe(started)
  await wrapper.get('[aria-label="适合窗口"]').trigger('click')
  flush(250)
  expect(cells()).toHaveLength(72)
  expect(animations[2].cancel).toHaveBeenCalledOnce()
  expect(animations[3].startTime).toBe(started)
  expect(phase()).toBe('breathe')
  flush(3_600_100)
  await wrapper.setProps({ occupied: new Map(occupied) })
  flush()
  expect(animations[3].cancel).toHaveBeenCalledOnce()
  expect(phase()).toBe('breathe')
  await nextTick()
  expect(animations[4].startTime).toBe(started)
  for (const [, options] of animate.mock.calls) expect(options.delay ?? 0).toBe(0)
})

it('切换项目、暂停、离开和卸载均取消呼吸，手选、隐藏项目和预约不播放', async () => {
  const { animate, animations, flush, cells, phase } = await focusFixture()
  flush(5000)
  await wrapper.setProps({ focusProjectId: 'p2' })
  expect(cells()).toHaveLength(1)
  expect(animations[0].cancel).toHaveBeenCalledOnce()
  expect(phase()).toBe('breathe')
  expect(animations[1].startTime).toBe(performance.now())
  await wrapper.setProps({ animateFocus: false })
  expect(animations[1].cancel).toHaveBeenCalledOnce()
  expect(phase()).toBe('settled')
  for (const focusProjectId of ['已占用', '已预约']) {
    await wrapper.setProps({ focusProjectId })
    expect(wrapper.find('.wm-layer[hidden]').exists()).toBe(true)
  }
  await wrapper.setProps({ focusProjectId: 'p1' })
  expect(cells()).toHaveLength(3)
  expect(phase()).toBe('settled')
  expect(animate).toHaveBeenCalledTimes(2)
  flush(4500)
  await wrapper.setProps({ animateFocus: true })
  expect(phase()).toBe('breathe')
  expect(animations[2].startTime).toBe(performance.now())
  await wrapper.setProps({ mode: 'assign' })
  flush()
  expect(animations[2].cancel).toHaveBeenCalledOnce()
  expect(wrapper.find('.wm-layer').exists()).toBe(false)
  await wrapper.setProps({ mode: 'view' })
  flush()
  expect(phase()).toBe('breathe')
  wrapper.unmount()
  expect(animations[3].cancel).toHaveBeenCalledOnce()
})

it.each([
  { reason: '偏好减少动态', reduced: true, supported: true },
  { reason: '环境不支持元素动画', reduced: false, supported: false },
])('$reason 时保留静态高亮，轮巡切换和缩放均不播放呼吸', async ({ reduced, supported }) => {
  const { animate, callbacks, cells, flush, phase } = await focusFixture(reduced, 0, supported)
  expect(phase()).toBe('settled')
  expect(cells()).toHaveLength(3)
  await wrapper.setProps({ focusProjectId: 'p2' })
  expect(cells()).toHaveLength(1)
  expect(phase()).toBe('settled')
  await wrapper.setProps({ focusProjectId: 'p1' })
  await wrapper.get('[aria-label="放大"]').trigger('click')
  flush(30)
  expect(phase()).toBe('settled')
  expect(animate).not.toHaveBeenCalled()
  expect(callbacks.size).toBe(0)
})

it('框选只提交一次，释放笔刷补齐快速划过的单格，移动可跨车间', async () => {
  const { stroke } = setup('assign')
  await stroke(1.5, 8.5, 3.5, 15.5)
  expect(wrapper.emitted('pick')).toHaveLength(1)
  expect(wrapper.emitted('pick')![0][0]).toHaveLength(24)
  await wrapper.setProps({ action: 'erase' })
  await stroke(2.5, 1.5, 2.5, 5.5)
  expect(wrapper.emitted('pick')![1].slice(0, 2)).toEqual([['A.2.1', 'A.2.2', 'A.2.3', 'A.2.4', 'A.2.5'], 'stroke'])
  await wrapper.setProps({ action: 'move' })
  await stroke(2.5, 2.5, 15.5, 5.5)
  expect(wrapper.emitted('pick')![2].slice(0, 2)).toEqual([['A.2.2', 'B.5.5'], 'box'])
})

it('取消、切换权限、进入只读时不提交未完成的拖动', async () => {
  const { pointer, at } = setup('assign')
  await pointer('pointerdown', 1, 1)
  await wrapper.get('canvas').trigger('keydown', { key: 'Escape' })
  await pointer('pointerup', 5, 5)
  await pointer('pointerdown', 1, 1)
  await wrapper.setProps({ disabled: true })
  await pointer('pointerup', 5, 5)
  await wrapper.get('canvas').trigger('contextmenu', at(2.5, 3.5))
  expect(wrapper.emitted('pick')).toBeUndefined()
  await wrapper.setProps({ mode: 'view', disabled: false })
  await wrapper.get('canvas').trigger('contextmenu', at(2.5, 3.5))
  expect(wrapper.emitted('pick')![0].slice(0, 2)).toEqual([['A.2.3'], 'context'])
  expect(wrapper.emitted('update:plan')).toBeUndefined()
})

it('平面图各模式以图例和缩放工具栏收尾，不再显示底部说明行', async () => {
  setup('facility')
  for (const mode of ['facility', 'arrange', 'sizes', 'assign', 'view'] as const) {
    await wrapper.setProps({ mode })
    const drawing = wrapper.get('.wm-drawing')
    expect(drawing.find('.wm-help').exists()).toBe(false)
    expect(drawing.find('footer:last-child [aria-label="适合窗口"]').exists()).toBe(true)
  }
})

it('边线立柱按归属车间定位，过道不覆盖已有的项目占用', async () => {
  const { stroke } = setup('facility')
  await wrapper.get('select').setValue('C')
  await stroke(20, 14)
  const next = wrapper.emitted('update:plan')![0][0] as WorkshopPlan
  expect(next.facilities).toEqual({ 'p:C.0.14': 'pier' })
  await wrapper.setProps({ plan: next })
  await wrapper.get('[data-tool="pass"]').trigger('click')
  await stroke(20.5, .5, 22.5, .5)
  const result = wrapper.emitted('update:plan')![1][0] as WorkshopPlan
  expect(result.facilities).toEqual({ 'p:C.0.14': 'pier', 'C.1.0': 'pass', 'C.2.0': 'pass' })
  expect(wrapper.text()).toContain('跳过')
})
