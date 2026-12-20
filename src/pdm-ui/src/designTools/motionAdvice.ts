import { fmt, ramp, type AxisInput, type MotionStudy } from './motion'
import { leadOf } from './motionSizing'
import { fullStrokeTime, motionFromTime } from './motionTime'

export type AdviceOptions = {
  autoSpeed?: boolean
  autoAccel?: boolean
  time?: number | null
  referenceRpm?: number
}
type Profile = MotionStudy['profile']
type Values = Pick<AxisInput, 'speed' | 'accel' | 'decel'>
export type MotionAdvice =
  | { values: Values; time: number; note: string; error?: never }
  | { values?: never; time?: never; note: string; error: string }

export const defaultReferenceRpm = 3000
const invalid = (error: string): MotionAdvice => ({ error, note: '' })
const positive = (n?: number): n is number => n != null && Number.isFinite(n) && n > 0
const inRange = (n: number) => n >= 1e-6 && n <= 1e6 && Number.isFinite(n)

/** 全行程从静止到静止。时间目标优先于部件能力，手动值保持原样。 */
export function motionAdvice(a: AxisInput, profile: Profile, options: AdviceOptions = {}): MotionAdvice {
  const { autoSpeed = true, autoAccel = true, time: target, referenceRpm = defaultReferenceRpm } = options
  const { stroke, accel, decel } = a
  if (!inRange(stroke)) return invalid('请填写有效的本轴行程。')
  if (!autoSpeed && !inRange(a.speed)) return invalid('请填写有效的手动速度。')
  if (!autoAccel && ![accel, decel].every(inRange)) return invalid('请填写有效的手动加速度和减速度。')
  if (target != null && (!positive(target) || target > 86400)) return invalid('单程时间须大于 0 且不超过 86400 秒。')
  const smooth = profile === 'S 曲线'
  const factor = (smooth ? Math.PI / 2 : 1) / 1000
  const notes: string[] = []
  let values: Values = { speed: a.speed, accel, decel }

  if (target != null && (autoSpeed || autoAccel)) {
    if (autoAccel) {
      // 固定峰值速度时，匀加速与减速段的平均速度均为峰值的一半。
      const rise = autoSpeed ? target / 3 : Math.min(target - stroke / a.speed, target / 2)
      if (rise <= 0) return invalid('手动速度不足以在目标时间内完成行程，请提高速度或延长单程时间。')
      const plan = motionFromTime(stroke, profile, target, rise, rise)
      if (!plan.values) return invalid(plan.error)
      values = { ...plan.values, speed: autoSpeed ? plan.values.speed : a.speed }
      notes.push(autoSpeed ? '按单程时间反算，加速、匀速、减速各占三分之一。' : '保留手动速度上限，按单程时间等分加减速时间。')
    } else {
      // T = L/v + k·v/2。取有非负匀速段的较小根，用有理化形式避免相减损失精度。
      const k = factor * (1 / accel + 1 / decel)
      const minimum = Math.sqrt(2 * stroke * k)
      if (target + 4 * Number.EPSILON * target < minimum) {
        return invalid('手动加减速度下单程至少约 ' + fmt(minimum, 4) + ' 秒，请延长时间或调整加减速度。')
      }
      values.speed = 2 * stroke / (target + Math.sqrt(Math.max(0, target ** 2 - 2 * stroke * k)))
      notes.push('按目标时间和手动加减速度反算速度。')
    }
    notes.push('保留工况需求，未按部件上限降速。')
  } else if (target == null && (autoSpeed || autoAccel)) {
    const motor = a.motor.params, gear = a.gear?.params, linear = a.actuator.params
    if (autoSpeed) {
      const ratio = gear ? gear.ratio : 1
      if (!positive(ratio) || ratio < 1) return invalid('请填写不小于 1 的减速比。')
      // 旧型号允许仅提供节距和每转位移。明确填写了齿数时始终核对节距与齿数。
      if (a.kind === 'belt' && ((linear.pitch != null && !positive(linear.pitch)) ||
          (linear.teeth != null && (!positive(linear.pitch) || !positive(linear.teeth) || !Number.isInteger(linear.teeth))))) {
        return invalid('请填写有效的带轮节距和正整数齿数。')
      }
      const lead = leadOf(a)
      if (!positive(lead)) return invalid(a.kind === 'screw' ? '请填写有效的丝杠导程。' : '请填写带轮节距和齿数或每转位移。')
      const rpm = motor.ratedRpm ?? referenceRpm
      if (!positive(rpm)) return invalid('请填写有效的电机额定转速或参考转速。')
      const perRpm = lead / (60 * ratio)
      let speed = rpm * perRpm
      let limiting = ''
      const limits: [string, number | undefined, number][] = [
        ['电机最高转速', motor.rpm, perRpm], ['减速机输入转速', gear?.rpm, perRpm],
        ['丝杠许用转速', a.kind === 'screw' ? linear.rpm : undefined, lead / 60],
      ]
      for (const [label, limit, scale] of limits) {
        if (limit == null) continue
        if (!positive(limit)) return invalid(label + '须为正数，未知请留空。')
        if (limit * scale < speed) { speed = limit * scale; limiting = label }
      }
      if (!autoAccel) {
        const reachable = ramp({ ...a, speed }, 0, stroke, smooth).v
        if (reachable < speed) { speed = reachable; limiting = '短行程可达速度' }
      }
      values.speed = speed
      notes.push((motor.ratedRpm == null ? '按可编辑参考转速 ' : '按电机额定转速 ') + fmt(rpm) +
        ' rpm、减速比 ' + fmt(ratio, 4) + ' 和每转 ' + fmt(lead, 4) + ' mm 试算。')
      if (limiting) notes.push('受' + limiting + '限制。')
    }
    if (autoAccel) {
      const plan = motionFromTime(stroke, profile, 1.5 * stroke / values.speed)
      if (!plan.values) return invalid(plan.error)
      values.accel = values.decel = plan.values.accel
      notes.push('加减速度按三段等时推荐。')
    } else notes.push('保留手动加减速度。')
  } else notes.push('速度和加减速度均按手动值正算。')

  const applied = { ...a, ...values }
  const time = fullStrokeTime(applied, profile)
  if (!positive(time) || time > 86400) return invalid('运动参数超出范围，请检查行程、速度和加减速度。')
  const reached = ramp(applied, 0, stroke, smooth).v
  if (reached < values.speed - 1e-7) notes.push('本行程实际峰值为 ' + fmt(reached, 3) + ' mm/s。')
  if (target != null && !autoSpeed && !autoAccel && Math.abs(time - target) > 1e-9) {
    notes.push('正算单程 ' + fmt(time, 4) + ' 秒，与目标 ' + fmt(target, 4) + ' 秒不同。')
  }
  return { values, time, note: notes.join('') }
}
