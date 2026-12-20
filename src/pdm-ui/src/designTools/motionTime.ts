import { ramp, type AxisInput, type MotionStudy } from './motion'

type Profile = MotionStudy['profile']
type Preview =
  | { values: Pick<AxisInput, 'speed' | 'accel' | 'decel'>; flat: number; error?: never }
  | { values?: never; flat?: never; error: string }

// 与运动方案的行程、速度和加减速度校验范围一致。
const inRange = (n: number) => Number.isFinite(n) && n >= 1e-6 && n <= 1e6

export function fullStrokeTime(axis: AxisInput, profile: Profile): number | undefined {
  if (![axis.stroke, axis.speed, axis.accel, axis.decel].every(inRange)) return
  return ramp(axis, 0, axis.stroke, profile === 'S 曲线').duration
}

/** 全行程静止到静止，行程为 mm，三段时间为 s，不包含停留或等待其他轴的时间。 */
export function motionFromTime(stroke: number, profile: Profile, total: number, rise = total / 3, fall = total / 3): Preview {
  if (!inRange(stroke)) return { error: '请先填写有效的本轴行程。' }
  if (!Number.isFinite(total) || total <= 0 || total > 86400) return { error: '单程时间须大于 0 且不超过 86400 秒。' }
  if (![rise, fall].every(t => Number.isFinite(t) && t > 0)) return { error: '加速时间和减速时间都须大于 0。' }
  const transitions = rise + fall
  const tolerance = 4 * Number.EPSILON * total
  if (transitions - total > tolerance) return { error: '加速与减速时间之和不能超过单程时间。' }

  // 梯形和半余弦过渡段的平均速度均为峰值的一半。S 曲线使用峰值加速度。
  const flat = total - transitions > tolerance ? total - transitions : 0
  const speed = stroke / ((total + flat) / 2)
  const factor = (profile === 'S 曲线' ? Math.PI / 2 : 1) / 1000
  const values = { speed, accel: speed * factor / rise, decel: speed * factor / fall }
  if (!Object.values(values).every(inRange)) return { error: '所需速度或加减速度超出可输入范围，请调整时间或行程。' }
  return { values, flat }
}
