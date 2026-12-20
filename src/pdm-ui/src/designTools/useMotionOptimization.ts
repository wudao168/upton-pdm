import { onScopeDispose, ref, shallowRef, watch } from 'vue'
import { copy, type Axis, type MotionResult, type MotionStudy } from './motion'
import type { MotionChange, MotionOptimization } from './motionOptimize'
import type { GearRatioComparison,GearRatioTrialInput } from './motionGearRatio'

const editDelay = 240

export function useMotionOptimization(
  study: () => MotionStudy,
  result: () => MotionResult | undefined,
  visible: () => boolean,
  ratioInput?: () => GearRatioTrialInput | undefined,
) {
  const preview = shallowRef<MotionOptimization>()
  const ratios = shallowRef<GearRatioComparison>()
  const running = ref(false)
  const error = ref('')
  const request=()=>ratioInput?.()??result()
  let basis:ReturnType<typeof request>
  let timer: ReturnType<typeof setTimeout> | undefined
  let worker: Worker | undefined

  function stop() {
    clearTimeout(timer)
    timer = undefined
    worker?.terminate()
    worker = undefined
    running.value = false
  }
  function failed() {
    stop()
    error.value = '暂未生成试算结果。参数变更后会重新试算。'
  }
  function start(expected:NonNullable<typeof basis>) {
    timer = undefined
    if (request() !== expected || !visible()) { stop(); return }
    try {
      const task = new Worker(new URL('./motionOptimizeWorker.ts', import.meta.url), { type:'module' })
      worker = task
      task.onmessage = ({ data }: MessageEvent<MotionOptimization | {ratios:GearRatioComparison} | null>) => {
        if (worker !== task || request() !== expected || !visible()) return
        if (data) {
          stop()
          if('ratios' in data)ratios.value=data.ratios
          else preview.value=data
        } else failed()
      }
      task.onerror = () => { if (worker === task && request() === expected) failed() }
      task.postMessage('controls' in expected ? expected : copy(study()))
    } catch {
      failed()
    }
  }
  watch([request, visible], ([current, show]) => {
    if (current !== basis) {
      stop()
      basis = current
      preview.value = undefined
      ratios.value = undefined
      error.value = ''
    }
    if (!current || !show) { stop(); return }
    if (running.value || preview.value || ratios.value || error.value) return
    running.value = true
    timer = setTimeout(() => start(current), editDelay)
  }, { immediate:true })
  onScopeDispose(stop)

  function currentPreview() {
    if (visible() && basis === request()) return preview.value
  }
  function confirmedChanges(): MotionChange[] | undefined {
    const changes=currentPreview()?.changes
    if(changes?.length)return changes
  }
  function confirmedRatio(axis:Axis, ratio:number) {
    if(visible()&&basis===request()&&ratios.value?.axes
      .find(row=>row.axis===axis)?.rows.some(row=>row.ratio===ratio&&row.performance)) return ratio
  }
  return { preview, ratios, running, error, confirmedChanges, confirmedRatio, confirmedCombination:()=>currentPreview()?.combination }
}
