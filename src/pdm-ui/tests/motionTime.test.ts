import { enableAutoUnmount, mount } from '@vue/test-utils'
import { reactive } from 'vue'
import { afterEach, describe, expect, it } from 'vitest'
import MotionTimeInput from '../src/components/MotionTimeInput.vue'
import { copy, motionAt, newMotion, profiles, schedule, validate } from '../src/designTools/motion'
import { axisControls } from '../src/designTools/motionVerification'
import { fullStrokeTime, motionFromTime } from '../src/designTools/motionTime'

enableAutoUnmount(afterEach)

describe('运动选型单程时间', () => {
  for (const profile of profiles) {
    it(profile + '默认三段等时，峰值加速度与半余弦系数一致', () => {
      const { values, flat } = motionFromTime(900, profile, 1.5)
      expect(flat).toBeCloseTo(.5)
      expect(values?.speed).toBeCloseTo(900)
      expect(values?.accel).toBeCloseTo(1.8 * (profile === '梯形' ? 1 : Math.PI / 2))
      expect(values?.decel).toEqual(values?.accel)
    })

    it.each([[1.7, .4, .2], [1, .5, .5], [.3, .1, .2]])(
      profile + '总时间 %d 秒，加速 %d 秒，减速 %d 秒，往返正算一致', (time, rise, fall) => {
        const s = newMotion(false)
        s.profile = profile
        const { values, flat } = motionFromTime(s.axes.X.stroke, profile, time, rise, fall)
        expect(values).toBeDefined()
        Object.assign(s.axes.X, values)
        validate(s)
        expect(fullStrokeTime(s.axes.X, profile)).toBeCloseTo(time, 10)
        for (const { ramps: { X: r } } of schedule(s)) {
          expect(r.duration).toBeCloseTo(time, 10)
          expect(r.t1).toBeCloseTo(rise, 10)
          expect(r.t2).toBeCloseTo(fall, 10)
          expect(r.flat).toBeCloseTo(flat!, 10)
          expect(Math.abs(motionAt(r, rise / 2, profile === 'S 曲线').accel)).toBeCloseTo(values!.accel, 8)
          expect(Math.abs(motionAt(r, time - fall / 2, profile === 'S 曲线').accel)).toBeCloseTo(values!.decel, 8)
        }
      })
  }

  it('按实际可达速度计算短行程耗时，拒绝无效现值', () => {
    const axis = newMotion(false).axes.X
    expect(fullStrokeTime(axis, '梯形')).toBeCloseTo(1.05)
    axis.stroke = 40
    expect(fullStrokeTime(axis, '梯形')).toBeCloseTo(.2)
    axis.speed = 0
    expect(fullStrokeTime(axis, '梯形')).toBeUndefined()
  })

  it.each([
    [NaN, 1, .3, .3], [0, 1, .3, .3], [20, Infinity, .3, .3], [20, 0, .3, .3],
    [20, 1, 0, .5], [20, 1, .3, -1], [20, 1, .5, .50001], [20, 1, NaN, .2],
    [900, 1e-5, 1e-6, 1e-6], [20, 1, 1e-10, .4], [1e-6, 100, 30, 30], [900, 86401, 1, 1],
  ])('拒绝无效输入或超限结果 %d mm，%d / %d / %d 秒', (stroke, total, rise, fall) => {
    const preview = motionFromTime(stroke, '梯形', total, rise, fall)
    expect(preview.error).toMatch(/[一-龥]/)
    expect(preview.values).toBeUndefined()
  })

  it('预览不写入，点击后只更新选定轴的三项参数，换轴后不带入前轴时间', async () => {
    const study = reactive(newMotion())
    const before = copy(study)
    const control = axisControls().X
    const wrapper = mount(MotionTimeInput, { props: { study, axis: 'X', control } })
    const [total, rise, fall] = wrapper.findAll<HTMLInputElement>('details input')
    const apply = wrapper.get('button[data-pdm-primary]')
    await total.setValue('1.5')
    expect(rise.element.valueAsNumber).toBeCloseTo(.5)
    await rise.setValue('.3')
    await fall.setValue('.6')
    expect(study).toEqual(before)
    await apply.trigger('click')
    expect(control).toMatchObject({autoSpeed:false,autoAccel:false,time:null})
    const expected = motionFromTime(900, '梯形', 1.5, .3, .6)
    Object.assign(before.axes.X, expected.values)
    expect(study).toEqual(before)
    await wrapper.setProps({ axis: 'Z' })
    expect(total.element.valueAsNumber).toBeCloseTo(fullStrokeTime(study.axes.Z, '梯形')!, 6)
    await total.setValue('1')
    await wrapper.findAll('button')[1].trigger('click')
    expect(wrapper.get('[role=status]').text()).toContain('无匀速段')
    await rise.setValue('.8')
    expect(apply.attributes('disabled')).toBeDefined()
    expect(wrapper.get('[role=status]').text()).toContain('不能超过')
    await total.setValue('')
    expect(apply.attributes('disabled')).toBeDefined()
    expect(study).toEqual(before)
  })

  it('历史方案保留保存值，重新输入时间或限速后恢复自动加减速', async () => {
    const study=reactive(newMotion())
    const control=axisControls(false).X
    const wrapper=mount(MotionTimeInput,{props:{study,axis:'X',control}})
    await wrapper.get('input[aria-label="速度上限 mm/s"]').setValue('200')
    expect(control).toMatchObject({autoSpeed:false,autoAccel:true})
    expect(study.axes.X.speed).toBe(200)
    control.autoAccel=false
    await wrapper.get('input[aria-label="目标单程时间 s"]').setValue('1')
    expect(control).toMatchObject({time:1,autoSpeed:false,autoAccel:true})
    expect(study.axes.X.speed).toBe(200)
  })
})
