import { optimizeMotion } from './motionOptimize'
import type { MotionStudy } from './motion'
import { compareGearRatios,type GearRatioTrialInput } from './motionGearRatio'

self.onmessage = ({ data }: MessageEvent<MotionStudy | GearRatioTrialInput>) => {
  try { self.postMessage('controls' in data ? {ratios:compareGearRatios(data)} : optimizeMotion(data)) }
  catch { self.postMessage(null) }
}
