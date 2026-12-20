import { afterEach, describe, expect, it, vi } from 'vitest'
import { effectScope, nextTick, ref, shallowRef } from 'vue'
import { analyze } from '../src/designTools/motionSizing'
import { optimizeMotion } from '../src/designTools/motionOptimize'
import { axisControls } from '../src/designTools/motionVerification'
import { compareGearRatios,type GearRatioComparison,type GearRatioTrialInput } from '../src/designTools/motionGearRatio'
import { useMotionOptimization } from '../src/designTools/useMotionOptimization'
import type { MotionResult } from '../src/designTools/motion'
import { ratedSpeedVerification } from './motionFixtures'

function setup() {
  vi.useFakeTimers()
  const tasks: TestWorker[] = []
  class TestWorker {
    onmessage?: (event: {data:ReturnType<typeof optimizeMotion>|{ratios:GearRatioComparison}}) => void
    postMessage = vi.fn()
    terminate = vi.fn()
    constructor() { tasks.push(this) }
  }
  vi.stubGlobal('Worker', TestWorker)
  const study = ratedSpeedVerification()
  const result = shallowRef<MotionResult>()
  const visible = ref(true)
  const ratioInput = shallowRef<GearRatioTrialInput>()
  const scope = effectScope()
  const state = scope.run(() => useMotionOptimization(() => study, () => result.value, () => visible.value,()=>ratioInput.value))!
  return { study, result, visible, ratioInput, state, tasks, scope }
}

afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals() })

describe('自动工况优化预览', () => {
  it('结果符合触发条件时自动试算，离开后回到同一结果复用建议', async () => {
    const { study, result, visible, state, tasks, scope } = setup()
    try {
      await vi.advanceTimersByTimeAsync(500)
      expect(tasks).toHaveLength(0)
      result.value = analyze(study)
      await nextTick()
      expect(state.running.value).toBe(true)
      await vi.advanceTimersByTimeAsync(500)
      expect(tasks).toHaveLength(1)
      expect(tasks[0].postMessage.mock.calls[0][0]).toEqual(study)
      const preview = optimizeMotion(study)
      tasks[0].onmessage?.({ data:preview })
      expect(state.preview.value).toBe(preview)
      expect(study.axes.X.speed).toBe(500)
      expect(state.confirmedChanges()).toEqual(preview.changes)
      visible.value = false
      await nextTick()
      expect(state.confirmedChanges()).toBeUndefined()
      visible.value = true
      await nextTick()
      await vi.advanceTimersByTimeAsync(500)
      expect(tasks).toHaveLength(1)
      expect(state.preview.value).toBe(preview)
    } finally { scope.stop() }
  })

  it('合并连续录入，丢弃旧请求并拒绝应用旧结果', async () => {
    const { study, result, state, tasks, scope } = setup()
    try {
      result.value = analyze(study)
      await nextTick()
      await vi.advanceTimersByTimeAsync(100)
      study.target = 9
      result.value = analyze(study)
      await nextTick()
      await vi.advanceTimersByTimeAsync(200)
      expect(tasks).toHaveLength(0)
      await vi.advanceTimersByTimeAsync(100)
      expect(tasks).toHaveLength(1)

      const stale = optimizeMotion(study)
      study.target = 8
      result.value = analyze(study)
      tasks[0].onmessage?.({ data:stale })
      expect(state.confirmedChanges()).toBeUndefined()
      await nextTick()
      expect(tasks[0].terminate).toHaveBeenCalledOnce()
      await vi.advanceTimersByTimeAsync(500)
      expect(tasks).toHaveLength(2)
      const fresh = optimizeMotion(study)
      tasks[1].onmessage?.({ data:fresh })
      tasks[0].onmessage?.({ data:stale })
      expect(state.preview.value?.target).toBe(8)
      expect(state.confirmedChanges()).toEqual(fresh.changes)

      result.value = undefined
      expect(state.confirmedChanges()).toBeUndefined()
      await nextTick()
      expect(state.preview.value).toBeUndefined()
      expect(state.running.value).toBe(false)
    } finally { scope.stop() }
  })

  it('减速比试算可确认指定轴，修改工况后拒绝采用旧行',async()=>{
    const {study,ratioInput,state,tasks,scope}=setup()
    try {
      study.axes.X.gear={kind:'gear',brand:'',model:'',series:'',source:'手动填写',params:{}}
      const probe={study,controls:axisControls()}
      ratioInput.value=probe
      await nextTick()
      await vi.advanceTimersByTimeAsync(500)
      const comparison=compareGearRatios(probe)
      expect(tasks[0].postMessage.mock.calls[0][0]).toEqual(probe)
      tasks[0].onmessage?.({data:{ratios:comparison}})
      expect(state.confirmedRatio('X',5)).toBe(5)
      expect(state.confirmedRatio('Y',5)).toBeUndefined()
      expect(state.confirmedRatio('X',6)).toBeUndefined()
      ratioInput.value={...probe,study:{...study,target:8}}
      expect(state.confirmedRatio('X',5)).toBeUndefined()
      expect(study.axes.X.gear.params.ratio).toBeUndefined()
    }finally{scope.stop()}
  })
})
