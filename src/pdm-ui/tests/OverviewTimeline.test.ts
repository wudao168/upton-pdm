import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import OverviewTimeline from '../src/components/OverviewTimeline.vue'
import type { ProjectPlan } from '../src/types'

const task = { id: 'design', name: '设计确认', stage: 'Design', plannedStart: '2026-09-01', plannedFinish: '2026-09-12', baselineStart: '2026-09-01', baselineFinish: '2026-09-10', actualStart: '2026-09-02', actualFinish: '2026-09-11', completionPercent: 100, weight: 1, sortOrder: 1, isMilestone: true }
const plan = { tasks: [task] } as unknown as ProjectPlan

describe('overview timeline', () => {
  afterEach(() => vi.restoreAllMocks())
  it('fills 82% of the planned stage width regardless of actual date duration', () => {
    const progressPlan = { plannedStart: '2026-09-01', plannedFinish: '2026-09-30', tasks: [
      { ...task, weight: 9, completionPercent: 80, actualStart: '2026-09-02', actualFinish: '2026-09-03' },
      { ...task, id: 'design-2', weight: 1, completionPercent: 100, actualStart: '2026-09-02', actualFinish: '2026-09-03' },
    ] } as unknown as ProjectPlan
    const wrapper = mount(OverviewTimeline, { props: { plan: progressPlan, baseline: null, baselineUnavailable: false } })
    const actual = wrapper.get('[aria-label="实际进度"] .pdm-overview-timeline__segment')
    const planned = wrapper.get('[aria-label="当前计划"] .pdm-overview-timeline__segment')
    const actualStyle = (actual.element as HTMLElement).style
    const plannedStyle = (planned.element as HTMLElement).style
    expect(actual.text()).toContain('82%')
    expect(actualStyle.left).toBe(plannedStyle.left)
    expect(parseFloat(actualStyle.width) / parseFloat(plannedStyle.width)).toBeCloseTo(.82)
    wrapper.unmount()
  })
  it.each([
    ['2026-09-24', '2026-09-24', 1],
    ['2026-09-24', '2026-11-26', 10],
    ['2026-01-01', '2026-12-31', 53],
    ['2026-12-30', '2027-01-02', 2],
  ])('shows weekly ticks when the full planned range %s to %s has room', async (plannedStart, plannedFinish, count) => {
    vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(3840)
    const wrapper = mount(OverviewTimeline, { props: { plan: { tasks: [], plannedStart, plannedFinish } as unknown as ProjectPlan, baseline: null, baselineUnavailable: false } })
    await nextTick()
    const ticks = wrapper.get('[aria-label="计划时间刻度"]').findAll('time')
    const dates = ticks.map(tick => tick.attributes('datetime')!)
    expect(dates[0]).toBe(plannedStart)
    expect(dates.at(-1)).toBe(plannedFinish)
    expect(dates).toHaveLength(count)
    for (let index = 1; index < dates.length - 1; index++) expect((Date.parse(dates[index]!) - Date.parse(dates[index - 1]!)) / 86400000).toBe(7)
    wrapper.unmount()
  })
  it('keeps overlapping phases in one translucent row without shortening their date ranges', () => {
    const overlapping = { tasks: [task, { ...task, id: 'material', stage: 'MaterialPreparation', plannedStart: '2026-09-08', plannedFinish: '2026-09-15' }, { ...task, id: 'assembly', stage: 'Assembly', plannedStart: '2026-09-16', plannedFinish: '2026-09-20' }] } as unknown as ProjectPlan
    const wrapper = mount(OverviewTimeline, { props: { plan: overlapping, baseline: null, baselineUnavailable: false } })
    const bars = wrapper.get('[aria-label="当前计划"]').findAll('.pdm-overview-timeline__segment')
    expect((bars[0]!.element as HTMLElement).style.top).toBe((bars[1]!.element as HTMLElement).style.top)
    expect(bars[1]!.attributes('style')).toContain('transparent')
    expect((bars[0]!.element as HTMLElement).style.top).toBe((bars[2]!.element as HTMLElement).style.top)
    expect(bars[0]!.attributes('title')).toContain('2026-09-01 — 2026-09-12')
    expect(bars[1]!.attributes('title')).toContain('2026-09-08 — 2026-09-15')
  })

  it.each([['success', '正常'], ['warning', '有风险'], ['danger', '已滞后']] as const)('aligns actual and planned date arrows with %s progress status', (progressTone, label) => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-09-06T12:00:00'))
    try {
      const wrapper = mount(OverviewTimeline, { props: { plan, baseline: plan, baselineUnavailable: false, progressTone } })
      const arrows = wrapper.findAll('.pdm-overview-timeline__today-arrow')
      expect(arrows).toHaveLength(2)
      expect(arrows[0]!.attributes('style')).toBe(arrows[1]!.attributes('style'))
      for (const arrow of arrows) {
        expect(arrow.classes()).toContain(`is-${progressTone}`)
        expect(arrow.attributes('title')).toBe(`2026-09-06 · ${label}`)
      }
      expect(wrapper.get('[aria-label="初始基线"]').find('.pdm-overview-timeline__today-arrow').exists()).toBe(false)
      expect(wrapper.find('.pdm-overview-timeline__truck').exists()).toBe(true)
      expect(wrapper.find('.pdm-overview-timeline__today').exists()).toBe(false)
      wrapper.unmount()
    } finally { vi.useRealTimers() }
  })

  it('compares all rows on the same scale and opens the selected stage', async () => {
    vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(768)
    const wrapper = mount(OverviewTimeline, { props: { plan, baseline: plan, baselineUnavailable: false } })
    await nextTick()
    expect(wrapper.findAll('.pdm-overview-timeline__row').map(row => row.attributes('aria-label'))).toEqual(['实际进度', '当前计划', '初始基线'])
    expect(wrapper.find('.pdm-overview-timeline__legend').exists()).toBe(false)
    expect(wrapper.find('[aria-label="每日时间轴"]').exists()).toBe(false)
    expect(wrapper.find('.pdm-overview-timeline__day-line').exists()).toBe(false)
    expect(wrapper.get('[aria-label="计划时间刻度"]').findAll('time').map(tick => tick.attributes('datetime'))).toEqual(['2026-09-01', '2026-09-08', '2026-09-12'])
    const actual = wrapper.get('[aria-label="实际进度"] .pdm-overview-timeline__segment')
    expect(actual.attributes('title')).toContain('2026-09-02 — 2026-09-11')
    expect(actual.text()).toContain('100%')
    expect(wrapper.get('[aria-label="初始基线"] .pdm-overview-timeline__segment').attributes('title')).toContain('2026-09-01 — 2026-09-10')
    expect(wrapper.text()).not.toContain('设计确认')
    expect(wrapper.text()).not.toContain('今天')
    expect(wrapper.findAll('.pdm-overview-timeline__milestone')).toHaveLength(0)
    await wrapper.get('[aria-label="当前计划"] .pdm-overview-timeline__segment').trigger('click')
    expect(wrapper.emitted('openTask')).toEqual([['design']])
  })

  it.each(['success', 'warning', 'danger'] as const)('hides the actual arrow without actual dates even when progress is %s', (progressTone) => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-09-06T12:00:00'))
    try {
      const wrapper = mount(OverviewTimeline, { props: { plan: { tasks: [{ ...task, actualStart: undefined, actualFinish: undefined }] } as unknown as ProjectPlan, baseline: null, baselineUnavailable: false, progressTone } })
      expect(wrapper.get('[aria-label="实际进度"]').find('.pdm-overview-timeline__today-arrow').exists()).toBe(false)
      expect(wrapper.get('[aria-label="当前计划"]').find('.pdm-overview-timeline__today-arrow').exists()).toBe(true)
      wrapper.unmount()
    } finally { vi.useRealTimers() }
  })

  it('pins the exact shipping day once and exposes the same offset to the progress tracks', async () => {
    vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(240)
    const wrapper = mount(OverviewTimeline, { props: { plan, baseline: plan, baselineUnavailable: false, shippingDate: '2026-09-08' } })
    await nextTick()
    const tick = '.pdm-overview-timeline__tick.is-shipping'
    expect(wrapper.classes()).toContain('has-shipping-date')
    expect(wrapper.findAll('time[datetime="2026-09-08"]')).toHaveLength(1)
    expect(wrapper.get(tick).get('time').attributes('datetime')).toBe('2026-09-08')
    expect(wrapper.get(tick).attributes('style')).toContain((wrapper.element as HTMLElement).style.getPropertyValue('--overview-shipping-offset'))
    expect(wrapper.get('.pdm-overview-timeline__truck').attributes('aria-label')).toBe('计划发货日期 2026-09-08')

    await wrapper.setProps({ shippingDate: undefined })
    expect(wrapper.classes()).not.toContain('has-shipping-date')
    expect(wrapper.find(tick).exists()).toBe(false)
    expect(wrapper.get('.pdm-overview-timeline__truck').attributes('aria-label')).toContain('货车行驶中')
    wrapper.unmount()
  })

  it('marks the last planned design completion date on the axis and all three tracks', async () => {
    vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(175)
    const current = { tasks: [
      task,
      { ...task, id: 'final-design', plannedFinish: '2026-09-18' },
      { ...task, id: 'assembly', stage: 'Assembly', plannedFinish: '2026-09-21' },
    ] } as unknown as ProjectPlan
    const wrapper = mount(OverviewTimeline, { props: { plan: current, baseline: plan, baselineUnavailable: false, shippingDate: '2026-09-19' } })
    await nextTick()
    const design = wrapper.get('.pdm-overview-timeline__tick.is-design-finish')
    expect(design.get('time').attributes('datetime')).toBe('2026-09-18')
    expect(design.attributes('title')).toBe('计划设计完成日期 2026-09-18')
    const lines = wrapper.findAll('.pdm-overview-timeline__design-finish-line')
    expect(lines).toHaveLength(3)
    expect(lines.every(line => line.attributes('style') === design.attributes('style'))).toBe(true)
    const icon = '.pdm-overview-timeline__design-finish-icon'
    expect(wrapper.findAll(icon)).toHaveLength(1)
    expect(wrapper.get('[aria-label="当前计划"]').find(icon).exists()).toBe(true)
    expect(wrapper.get(icon).attributes('src')).toContain('overview-design-finish.png')
    const shipment = wrapper.get('.pdm-overview-timeline__tick.is-shipping')
    expect(shipment.get('time').attributes('style')).not.toBe(design.get('time').attributes('style'))
    await wrapper.setProps({ shippingDate: '2026-10-18' })
    expect(wrapper.get('[aria-label="实际进度"]').find(icon).exists()).toBe(true)
    await wrapper.setProps({ shippingDate: '2026-09-18' })
    const shared = wrapper.get('.pdm-overview-timeline__tick.is-shipping.is-design-finish')
    expect(shared.attributes('title')).toBe('计划设计完成日期、计划发货日期 2026-09-18')
    expect(wrapper.findAll('time[datetime="2026-09-18"]')).toHaveLength(1)
    expect(wrapper.findAll('.pdm-overview-timeline__design-finish-line')).toHaveLength(0)
    expect(wrapper.get('[aria-label="当前计划"]').find(icon).exists()).toBe(true)
    wrapper.unmount()
  })

  it('does not mark the historical design date when the current plan has no design tasks', () => {
    const current = { tasks: [{ ...task, stage: 'Assembly' }] } as unknown as ProjectPlan
    const wrapper = mount(OverviewTimeline, { props: { plan: current, baseline: plan, baselineUnavailable: false } })
    expect(wrapper.find('.pdm-overview-timeline__tick.is-design-finish').exists()).toBe(false)
    expect(wrapper.find('.pdm-overview-timeline__design-finish-line').exists()).toBe(false)
    expect(wrapper.find('.pdm-overview-timeline__design-finish-icon').exists()).toBe(false)
    wrapper.unmount()
  })

  it('does not invent dates for missing actuals or missing initial baseline', () => {
    const wrapper = mount(OverviewTimeline, { props: { plan: { tasks: [{ ...task, actualStart: undefined, actualFinish: undefined }] } as unknown as ProjectPlan, baseline: null, baselineUnavailable: true, progressTone: 'danger' } })
    expect(wrapper.find('.pdm-overview-timeline__truck').exists()).toBe(true)
    expect(wrapper.get('[aria-label="实际进度"]').text()).toContain('未填报实际日期')
    expect(wrapper.get('[aria-label="初始基线"]').text()).toContain('历史缺失')
    expect(wrapper.get('[aria-label="初始基线"]').findAll('button')).toHaveLength(0)
  })
})
