import { mount, flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import Progress from '../src/components/ReleaseReviewProgress.vue'
import { entry, progress } from './reviewProgressFixture'
import * as api from '../src/api'
import { reviewTime, type ReviewProgress } from '../src/releaseReviewProgress'

vi.mock('../src/api', () => ({ requestJson: vi.fn(), postDesktopMessage: vi.fn(), readElectricalApprovalDrawing: vi.fn() }))
const request = vi.mocked(api.requestJson)
const calls = () => request.mock.calls.map(([_, init]) => JSON.parse(String(init?.body)))
const drawing = { documentId: 'd1', versionId: 'v1', ready: true }
const first = { ...entry('d1','drawing'), versionId: 'v1' }
const showSheet = (page: number, versionId = 'v1', active = true) => window.dispatchEvent(new CustomEvent('pdm-review-sheet', {
  detail: { documentId: 'd1', versionId, active, page, pageCount: 2, idleSeconds: 0 },
}))
let hit: Element | null
let view: ReturnType<typeof launch>
const launch = (props = {}) => mount(Progress, { attachTo: document.body, props: { taskId: 'task', token: 'session', ...props } })
const rect = { left: 5, right: 205, top: 40, bottom: 80, width: 200, height: 40 } as DOMRect

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] })
  vi.resetAllMocks()
  vi.spyOn(document, 'hasFocus').mockReturnValue(true)
  vi.spyOn(HTMLElement.prototype, 'getClientRects').mockReturnValue([rect] as unknown as DOMRectList)
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(rect)
  Object.defineProperty(document, 'elementFromPoint', { configurable: true, value: () => hit })
  Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', { configurable: true, value: vi.fn() })
  hit = null
})
afterEach(() => {
  view?.unmount()
  vi.restoreAllMocks()
  vi.useRealTimers()
  Reflect.deleteProperty(document, 'elementFromPoint')
  Reflect.deleteProperty(HTMLElement.prototype, 'scrollIntoView')
})

describe('发布审核服务端进度', () => {
  it('原图按版本与实际图页计时，不把旧客户端或其他图的信号当成已查看', async () => {
    request.mockResolvedValue(progress([first, entry('b1')]))
    view = launch({ drawing, emergency: true })
    hit = view.element
    await flushPromises()
    showSheet(1, 'stale')
    await vi.advanceTimersByTimeAsync(1000)
    expect(calls()).toHaveLength(1)
    expect(view.text()).toContain('未收到原图页码')
    expect(view.vm.drawingReady).toBe(false)
    showSheet(0, 'v1', false)
    await flushPromises()
    expect(view.text()).toContain('原图暂未显示有效页码')
    expect(calls()).toHaveLength(1)
    vi.mocked(document.hasFocus).mockReturnValue(false)
    showSheet(1)
    await flushPromises()
    expect(calls().at(-1)).toMatchObject({ key: 'd1', revision: 'rev1', page: 1, pageCount: 2, emergency: true })
    const next = view.findAll('button').find(b => b.text() === '下一页')!
    await next.trigger('click')
    expect(api.postDesktopMessage).toHaveBeenCalledWith('preview-review-sheet', { documentId: 'd1', versionId: 'v1', page: 2 })
    showSheet(2)
    await flushPromises()
    expect(calls().at(-1).page).toBe(2)
    await vi.advanceTimersByTimeAsync(3000)
    expect(calls().at(-1).key).toBeUndefined()
    expect(view.vm.complete).toBe(false)
  })

  it('整单计时不依赖行的位置、翻页或展开，空闲和后台显示暂停原因', async () => {
    const data = progress([{ ...entry('items'), requiredMs: 102000 }])
    data.details = Array.from({ length: 51 }, (_, i) => entry('b' + i))
    data.timing.idleSeconds = 3
    request.mockResolvedValue(data)
    view = launch({ assigned: true })
    await flushPromises()
    expect(view.text()).toContain('明细 51 条 × 2 秒')
    expect(view.text()).toContain('总时长 102 秒 · 剩余 01:42')
    expect(view.text()).toContain('明细计时中')
    expect(view.text()).not.toContain('定位未审')
    expect(calls().at(-1)).toMatchObject({ key: 'items', assigned: true })
    await view.findAll('button').find(b => b.text() === '审核明细')!.trigger('click')
    expect(view.findAll('li')).toHaveLength(50)
    expect(view.text()).not.toContain('还需')
    await view.findAll('button').find(b => b.text() === '下一页')!.trigger('click')
    expect(view.get('li').text()).toContain('b50')
    await vi.advanceTimersByTimeAsync(2000)
    expect(calls().at(-1).key).toBe('items')
    await vi.advanceTimersByTimeAsync(1000)
    expect(view.text()).toContain('长时间无操作')
    expect(calls().at(-1).idle).toBe(true)
    window.dispatchEvent(new Event('keydown'))
    await flushPromises()
    expect(calls().at(-1).key).toBe('items')
    vi.mocked(document.hasFocus).mockReturnValue(false)
    await vi.advanceTimersByTimeAsync(1000)
    expect(calls().at(-1).key).toBeUndefined()
    expect(view.text()).toContain('已暂停 · 请将审核窗口切回前台')
    expect(view.vm.complete).toBe(false)
    view.unmount()
    const count = request.mock.calls.length
    await vi.advanceTimersByTimeAsync(5000)
    expect(request).toHaveBeenCalledTimes(count)
  })

  it('半秒时长按服务端结果结束，空闲为零时不暂停', async () => {
    const data = progress([{ ...entry('items'), requiredMs: 500 }])
    data.timing.itemSeconds = 0.5
    data.timing.idleSeconds = 0
    request.mockResolvedValue(data)
    view = launch()
    await flushPromises()
    expect(view.text()).toContain('剩余 00:00.5')
    await vi.advanceTimersByTimeAsync(499)
    expect(calls()).toHaveLength(2)
    expect(view.vm.complete).toBe(false)
    request.mockResolvedValue({ ...data, complete: true, elapsedMs: 500, remainingMs: 0 })
    await vi.advanceTimersByTimeAsync(1)
    expect(view.vm.complete).toBe(true)
    expect(view.text()).toContain('计时完成')
  })

  it('零秒图纸仍提示未查看的页码', async () => {
    const data = progress([{ ...first, pageCount: 2, pagesMs: [0, 0], viewedPages: [true, false], requiredMs: 0 }])
    data.timing.sheetSeconds = 0
    request.mockResolvedValue(data)
    view = launch({ drawing })
    hit = view.element
    await flushPromises()
    showSheet(1)
    await flushPromises()
    expect(view.text()).toContain('第 2 页还需查看')
    expect(view.vm.drawingReady).toBe(false)
  })

  it('服务器允许逐张确认且保留未完成的BOM，节点通过须等待全量完成', async () => {
    const base = progress([first, entry('b1')])
    const done = { ...first, elapsedMs: 5000, complete: true }
    request.mockResolvedValueOnce(base).mockResolvedValueOnce({
      ...progress([done, entry('b1')]), entries: [done], delta: true,
    }).mockResolvedValue(progress([done, entry('b1')]))
    view = launch({ drawing })
    hit = view.element
    await flushPromises()
    showSheet(1)
    await flushPromises()
    expect(view.vm.drawingReady).toBe(true)
    expect(view.vm.complete).toBe(false)
    expect(view.text()).toContain('明细 1 条 × 2 秒')
    await view.findAll('button').find(b => b.text() === '审核明细')!.trigger('click')
    await flushPromises()
    hit = view.get('li').element
    request.mockResolvedValue({ ...progress([done, entry('b1', 'item', true)]), delta: true })
    await vi.advanceTimersByTimeAsync(1000)
    expect(view.vm.complete).toBe(true)
    expect(view.text()).toContain('计时完成')
  })

  it('切换账号或审批节点后丢弃旧服务器响应；失败不允许通过，重试后恢复进度', async () => {
    let finish!: (data: ReviewProgress) => void
    request.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
      .mockRejectedValueOnce(new Error('Network Error')).mockResolvedValue(progress([entry('b', 'item', true)]))
    view = launch()
    await view.setProps({ token: 'other' })
    await flushPromises()
    finish(progress())
    await flushPromises()
    expect(view.vm.complete).toBe(false)
    expect(view.text()).not.toContain('Network Error')
    expect(view.text()).toContain('未同步')
    await view.get('button').trigger('click')
    await flushPromises()
    expect(view.vm.complete).toBe(true)
    expect(calls()[0].sessionId).not.toBe(calls()[1].sessionId)
    expect(reviewTime(630000)).toBe('10:30')
  })
})
