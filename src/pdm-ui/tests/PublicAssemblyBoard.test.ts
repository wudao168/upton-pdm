import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import PublicAssemblyBoard from '../src/components/PublicAssemblyBoard.vue'

function renderBoard(active = true) {
  return mount(PublicAssemblyBoard, { props: { active }, attrs: { 'data-company': '内部标记' } })
}

describe('生产看板公开工艺演示', () => {
  let board: ReturnType<typeof renderBoard>
  const stage = () => board.get('h2').text()
  const advance = (cycles = 1) => vi.advanceTimersByTimeAsync(cycles * 15_000)
  beforeEach(() => {
    vi.useFakeTimers()
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false)
  })
  afterEach(() => {
    board?.unmount()
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('全周期只展示固定工艺，忽略外部属性，不接入业务请求或内部导航', async () => {
    const fetchSpy = vi.spyOn(window, 'fetch').mockClear()
    const xhrSpy = vi.spyOn(XMLHttpRequest.prototype, 'open')
    board = renderBoard()
    for (const name of ['机械装配', '电气接线', '整机联调', '功能验证', '完工确认']) {
      expect(stage()).toBe(name)
      expect(board.get('[aria-current="step"]').text()).toContain(name)
      expect(board.text()).toContain('公开展示 · 工艺演示')
      expect(board.html()).not.toMatch(/内部标记|客户|项目|报价|预算|工时|图纸|产能|延期|缺料|实时/)
      expect(board.find('a, img, iframe, input, form, video, [href], [src]').exists()).toBe(false)
      await advance()
    }
    expect(stage()).toBe('机械装配')
    expect(fetchSpy).not.toHaveBeenCalled()
    expect(xhrSpy).not.toHaveBeenCalled()
  })

  it('手动选择刷新轮播间隔，暂停后仍可选择工序，继续从选中项播放', async () => {
    board = renderBoard()
    const steps = board.findAll('ol button')
    await vi.advanceTimersByTimeAsync(14_000)
    await steps[3].trigger('click')
    await vi.advanceTimersByTimeAsync(1_000)
    expect(stage()).toBe('功能验证')
    expect(board.text()).toContain('验证记录确认')
    await board.get('header button').trigger('click')
    await steps[4].trigger('click')
    await advance()
    expect(stage()).toBe('完工确认')
    expect(board.text()).toContain('流程结束')
    await board.get('header button').trigger('click')
    await advance()
    expect(stage()).toBe('机械装配')
  })

  it('未激活、页面隐藏和组件卸载均停止定时切换', async () => {
    board = renderBoard(false)
    await advance()
    expect(stage()).toBe('机械装配')
    await board.setProps({ active: true })
    await advance()
    expect(stage()).toBe('电气接线')
    const hidden = vi.spyOn(document, 'hidden', 'get')
    for (const value of [true, false]) {
      hidden.mockReturnValue(value)
      document.dispatchEvent(new Event('visibilitychange'))
      await nextTick()
      await advance()
      expect(stage()).toBe(value ? '电气接线' : '整机联调')
    }
    await board.setProps({ active: false })
    await advance()
    expect(stage()).toBe('整机联调')
    await board.setProps({ active: true })
    board.unmount()
    expect(vi.getTimerCount()).toBe(0)
  })

  it('系统偏好减少动态效果时只允许手动选择', async () => {
    vi.spyOn(window, 'matchMedia').mockReturnValue({ matches: true } as MediaQueryList)
    board = renderBoard()
    expect(board.text()).not.toContain('轮播')
    await board.findAll('ol button')[2].trigger('click')
    await advance(2)
    expect(stage()).toBe('整机联调')
  })

  it('全屏不可用时显示中文处理建议并保留工序', async () => {
    board = renderBoard()
    await board.findAll('header button').at(-1)!.trigger('click')
    expect(board.get('[role="status"]').text()).toContain('全屏')
    expect(stage()).toBe('机械装配')
  })
})
