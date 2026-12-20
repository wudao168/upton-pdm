import { angleOf, fmt, type Axis, type MotionResult, type MotionStudy } from './motion'
import { leadOf } from './motionSizing'

export type Requirement = { label: string; value: string; detail: string }
export type RequirementGroup = { part: '电机' | '丝杠' | '同步带' | '减速机'; items: Requirement[] }

function item(label: string, value: string, detail: string): Requirement {
  return { label, value, detail }
}

// 容量下限向上取整，误差上限向下取整，避免选取显示值后反而超限。
export function bound(value: number, unit = '', upper = false): string {
  if (!(value > 0) || !Number.isFinite(value)) return '待核实'
  const digits = Math.min(100, Math.max(3, 3 - Math.floor(Math.log10(value))))
  const scale = 10 ** digits
  const rounded = (upper ? Math.floor : Math.ceil)(Number((value * scale).toPrecision(14))) / scale
  return (upper ? '≤ ' : '≥ ') + fmt(rounded, digits) + (unit ? ' ' + unit : '')
}

export function peakRequirement(s:MotionStudy, r:MotionResult, k:Axis) {
  const axis=r.byAxis[k]
  return axis.speed>0 ? bound(axis.peak*s.safety,'N·m') : '待补动作'
}

// 折算负载惯量不含电机自身转子，但包括随本轴移动的上级部件。
function reflectedLoadKnown(r: MotionResult, k: Axis) {
  const x = r.byAxis[k]
  if (x.actuator.params.carriage == null || x.actuator.params.inertia == null ||
    (x.gear && x.gear.params.inertia == null)) return false
  return r.axes.slice(r.axes.indexOf(k) + 1).every(key => {
    const upper = r.byAxis[key]
    return upper.motor.params.mass != null && upper.actuator.params.mass != null &&
      (!upper.gear || upper.gear.params.mass != null)
  })
}

export function requiredDynamic(s:MotionStudy,r:MotionResult,k:Axis) {
  const x=r.byAxis[k]
  return s.safety * Math.cbrt(x.cubic * s.life * 3600 / (1e6 * leadOf(s.axes[k])! * r.cycle))
}

export function motionRequirements(s: MotionStudy, r: MotionResult, k: Axis, referenceRpm?:number): RequirementGroup[] {
  const a = s.axes[k], x = r.byAxis[k]
  if (!x) return []
  const screw = a.kind === 'screw'
  const linear = x.actuator.params, gear = x.gear?.params
  const lead = leadOf(a)!
  const ratio = gear?.ratio ?? 1
  const moving = x.speed > 0
  const motion = (value: number, unit: string) => moving ? bound(value, unit) : '待补动作'
  const margin = s.safety, factor = '含安全系数 ' + fmt(margin, 4)
  const sharing = x.motors === 2 ? '每台按 ' + fmt(x.share * 100) + '% 分担' : '每台承担整轴负载'
  const refRpm = x.motor.params.ratedRpm ?? referenceRpm
  const rated = x.rms * margin
  const inertiaKnown = reflectedLoadKnown(r, k)

  // 按周期有效扭矩初筛持续能力，瞬时机械功率不能替代电机额定功率。
  const motor = [
    item('额定扭矩', motion(rated, 'N·m'), '周期有效扭矩，' + sharing + '，' + factor + '。'),
    item('峰值扭矩', peakRequirement(s,r,k), moving
      ? '每台峰值点约 ' + fmt(x.atPeak, 1) + ' rpm，' + factor + '。复核短时过载曲线。'
      : '请在动作序列中设置本轴位移。'),
    item('最高转速', motion(x.rpm, 'rpm'), '按实际峰值速度与传动比计算。'),
    item('额定功率参考', !moving ? '待补动作' : !refRpm ? '待补参考转速'
      : rated > 0 ? '≈ ' + fmt(rated * refRpm * 2 * Math.PI / 60, 2) + ' W' : '待核实',
    refRpm ? '按额定扭矩需求和 ' + fmt(refRpm) + ' rpm 初筛，复核扭矩转速曲线。' : '请补充参考额定转速并核对连续运行曲线。'),
    item('转子惯量下限', inertiaKnown ? bound(x.inertia / s.maxInertia, 'kg·m²') : '待补参数',
      inertiaKnown ? '折算负载惯量除以惯量比上限 ' + fmt(s.maxInertia) + '，换电机后复算加速扭矩。'
        : '请补齐滑台、上级部件质量及传动件惯量。'),
  ]
  if (angleOf(s, k) > 0) motor.push(item('静态保持扭矩', bound(x.hold * margin, 'N·m'),
    '每台按静载折算，' + factor + '。另核抱闸和失电防坠。'))
  if (x.regen > 0) motor.push(item('周期回馈能量', '≈ ' + fmt(x.regen, 3) + ' J',
    '每台每周期机械回馈估算，按频次核对驱动器与制动电阻。'))
  const assumptions = x.checks.find(check => check.label === '质量与惯量依据')
  if (assumptions) motor.push(item('计算假设', '待复核', assumptions.need + '。'))

  const loadNote = x.motors === 2 ? '每列按 ' + fmt(x.share * 100) + '% 分担' :
    x.units === 2 ? '机械联动按单列承担全部推力' : '按单列驱动'
  const travel = [item(screw ? '单列推力' : '有效拉力', motion(x.force * margin, 'N'), loadNote + '，' + factor + '。')]
  const outputSpeed = motion(x.rpm / ratio, 'rpm')
  if (screw) {
    travel.push(item('丝杠导程', fmt(lead, 4) + ' mm/rev', '已选规格，用于换算传动侧转速和扭矩。'),
      item('丝杠转速', outputSpeed, '按实际支撑长度复核临界转速和抗压稳定性。'))
    if (x.screw?.minimumRoot) travel.push(item('螺纹底径',bound(x.screw.minimumRoot,'mm'),
      x.screw.support+'，按临界转速、屈曲和拉压三项反算。用型号样本的底径复核。'))
    if (s.life > 0) {
      // 与原寿命模型互逆。cubic 为沿运动距离积分的单列轴向力绝对值三次方，单位 N³·mm。
      const dynamic = requiredDynamic(s,r,k)
      travel.push(item('动额定载荷', motion(dynamic, 'N'), '目标 ' + fmt(s.life) + ' h，轴向力取绝对值，'
        + factor + '。另核预紧和冲击。'))
    }
  } else {
    const pulley = linear.pitch && linear.teeth ? '节距 ' + fmt(linear.pitch) + ' mm × ' + fmt(linear.teeth) + ' 齿。'
      : '当前每转位移，需用实际带轮齿数和节距复核。'
    travel.push(item('每转位移', fmt(lead, 4) + ' mm/rev', pulley),
      item('带轮节径', '≈ ' + fmt(lead / Math.PI, 3) + ' mm', '由每转位移除以 π 换算，按节圆核对带轮。'),
      item('带轮转速', outputSpeed, '按带速、啮合齿数和启停频次核对带宽与寿命。'),
      item('带速', motion(x.speed, 'mm/s'), moving && x.speed < a.speed
        ? '短行程按实际峰值，设定速度为 ' + fmt(a.speed) + ' mm/s。' : '按动作序列的最高运行速度。'))
  }

  const reducer = [
    gear
      ? item('减速比', fmt(ratio, 4) + '∶1', '当前输入转速与输出转速之比，变更后复算。')
      : item('减速比', '直连 · 1∶1', '以直连为基准显示传动侧需求。输入候选减速比可复算。'),
    item('输入转速', motion(x.rpm, 'rpm'), '按电机实际最高转速核对。'),
    item('额定输出扭矩', motion(x.outRms * margin, 'N·m'), '按输出扭矩均方根初筛，' + factor + '。另核厂家工况系数。'),
    item('峰值输出扭矩', motion(x.outPeak * margin, 'N·m'), '每台' + factor + '。按允许加速扭矩及重复次数复核。'),
  ]
  if (gear) {
    if (a.radial) reducer.push(item('输出径向力', bound(a.radial * margin, 'N'), factor + '，按实际悬伸距离复核。'))
    if (a.axial) reducer.push(item('输出轴向力', bound(a.axial * margin, 'N'), factor + '，复核轴承联合载荷。'))
  }
  return [{ part: '电机', items: motor }, { part: screw ? '丝杠' : '同步带', items: travel }, { part: '减速机', items: reducer }]
}
