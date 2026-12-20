import { cycleExceedsTarget, fmt, type Axis, type Check, type MotionResult, type MotionStudy } from './motion'
import { isScrewCheck, screwReferenceNote } from './motionScrew'

export type Risk = {
  axis: Axis | '整机'
  part: '电机' | '减速机' | '丝杠' | '同步带' | '整机' | '机构' | '接口'
  label: string
  state: Exclude<Check['state'], '满足'>
  need: string
  limit: string
  ratio?: number
  advice: string
}

// 分组和建议共用一张表。各项需求、限值及判定直接沿用运动校核结果。
type Rule = [part: Risk['part'], advice: string]
const rules: Record<string, Rule> = {
  电机峰值扭矩: ['电机', '降低加减速度，或选用峰值扭矩更高的电机并核对驱动器过载能力。'],
  周期有效扭矩: ['电机', '核对负载和工作周期，按持续扭矩及散热条件重新选型。'],
  最高转速: ['电机', '降低运行速度或调整减速比，再核对电机扭矩。'],
  连续过载时长: ['电机', '按实际扭矩核对电机和驱动器的过载时间曲线。'],
  负载惯量比: ['电机', '核对转子惯量、移动质量和传动比，按驱动器要求复核惯量匹配。'],
  周期制动回馈估算: ['电机', '按实际驱动器、制动电阻及重复周期核对回馈容量。'],
  静态保持扭矩: ['电机', '核对满载保持扭矩，检查抱闸规格和失电防坠措施。'],
  转速与扭矩包络: ['电机', '将各动作的转速和扭矩工作点与厂家连续及短时运行曲线逐一比对。'],
  减速机输入转速: ['减速机', '减小减速比或降低线速度，复核允许输入转速。'],
  减速机峰值扭矩: ['减速机', '核对允许加速扭矩与重复次数，必要时降低加速度或增大机型。'],
  减速机等效扭矩初筛: ['减速机', '按厂家工况系数及负载周期复核额定输出扭矩。'],
  输出径向力: ['减速机', '按实际悬伸距离核对径向力，必要时加设支撑。'],
  输出轴向力: ['减速机', '核对输出轴承允许的轴向力及联合载荷。'],
  电机与减速机法兰: ['接口', '按安装图核对两端止口和孔距，确认是否需要转接法兰。'],
  电机输出轴径: ['接口', '核对电机轴径、减速机输入孔及夹紧套规格。'],
  丝杠临界转速: ['丝杠', '缩短支撑跨距、增大底径或降低丝杠转速，另核厂家限速。'],
  丝杠轴向承载力: ['丝杠', '按最不利受压段复核支撑方式，增大底径或降低轴向载荷。'],
  丝杠轴身校核: ['丝杠', '按图纸填写有效跨距和螺纹底径，确认支撑方式。'],
  丝杠许用转速: ['丝杠', '按选定螺母型号核对样本许用转速或 DN 限值。'],
  轴向抗压稳定性: ['丝杠', '按实际受压长度、端部约束及支撑轴承规格核对允许轴向力。'],
  丝杠额定寿命: ['丝杠', '按丝杠动额定载荷、实际负载及运动周期复核寿命。'],
  同步带有效拉力: ['同步带', '核对带型、带宽及允许有效拉力，必要时降低加速度。'],
  同步带寿命: ['同步带', '按带速、负载和启停频次向厂家核实寿命。'],
  质量与惯量依据: ['机构', '补齐缺失的质量、惯量或效率，替换估算值后重新校核。'],
  同步轴转速: ['机构', '按同步轴长度、支撑和联轴器规格核对允许转速。'],
  同步轴传递扭矩: ['机构', '核对同步轴与联轴器允许扭矩及扭转变形。'],
  整机节拍: ['整机', '检查耗时最长的动作及等待时间，调整后重新校核各轴负载。'],
}

function rule(label: string): Rule {
  if (label === '丝杠额定寿命估算') return rules.丝杠额定寿命
  return rules[label] ?? ['机构', '按实际工况和厂家技术资料复核该项。']
}

export function checkPart(label: string): Risk['part'] {
  return rule(label)[0]
}

export function confirmationAdvice(label: string) {
  if (label === '丝杠临界转速') return '按丝杠样本与装配图确认螺纹底径、支撑方式和有效跨距。'
  if (label === '丝杠轴向承载力') return '确认螺纹底径和最不利受压长度，按实际支撑方式复算。'
  return rule(label)[1]
}

const missingLimits: Record<string, string> = {
  周期有效扭矩: '电机额定扭矩',
  最高转速: '电机允许最高转速',
  连续过载时长: '当前扭矩下的允许过载时间',
  周期制动回馈估算: '驱动器周期回馈容量',
  静态保持扭矩: '抱闸保持扭矩',
  减速机等效扭矩初筛: '减速机额定输出扭矩',
  轴向抗压稳定性: '丝杠抗压许用力',
}

function warningRisk(axis: Risk['axis'], text: string): Risk {
  const action = (part: Risk['part'], label: string, advice: string, need = text): Risk =>
    ({ axis, part, label, state: '待核实', need, limit: '待核实', advice })
  if (text.startsWith('末步未回到起点')) return action('整机', '循环返回', '补充返回起点的动作及等待时间，再核对完整节拍。', '当前时长未计返回行程')
  if (text.startsWith('升降或倾斜轴')) return action('机构', '升降防坠', '复核抱闸、失电防坠及制动工况。', '升降或倾斜安装')
  if (text.startsWith('偏载导致')) return action('机构', '支反力', '复核支撑和抗倾覆能力，检查重心位置与跨距。', '一侧支反力为负')
  if (text.startsWith('机械联动')) return action('机构', '机械联动', '核对同步轴的跨距与扭转刚度。', '按单列承担全部推力估算')
  if (text.startsWith('双驱按')) return action('机构', '双驱同步', '核对两侧负载分配、回零找正和同步偏差。', text.split('，')[0])
  if (text.startsWith('单侧驱动')) return action('机构', '单侧驱动', '复核导轨承载及横梁刚度。', '按单侧承担全部推力校核')
  return action(axis === '整机' ? '整机' : '机构', '工况复核', '核对上述工况和设备参数后重新校核。')
}

export function motionRisks(s: MotionStudy, r: MotionResult): Risk[] {
  const risks = new Map<string, Risk>()
  function add(item: Risk) {
    const key = [item.axis, item.part, item.label, item.need, item.limit].join('\n')
    const previous = risks.get(key)
    if (!previous || previous.state === '待核实' && item.state === '超限') risks.set(key, item)
  }

  if (cycleExceedsTarget(r.cycle,s.target)) {
    add({ axis: '整机', part: '整机', label: '整机节拍', state: '超限', need: fmt(r.cycle, 3) + ' s',
      limit: fmt(s.target, 3) + ' s', ratio: r.cycle / s.target, advice: rules.整机节拍[1] })
  }
  const axisWarnings = new Set<string>()
  function warn(axis: Risk['axis'], text: string) {
    // 短行程提示保留在原动作说明中，节拍已用计算值单独校核。
    if (text.startsWith('短行程') || text === '动作总时长超过目标节拍。') return
    if (text.startsWith('含教学参数')) {
      add({ axis: '整机', part: '整机', label: '教学参数', state: '待核实', need: '含教学参数',
        limit: '须用实际规格', advice: '替换为实际型号及厂家数据后重新校核，教学参数禁止作为采购依据。' })
      return
    }
    add(warningRisk(axis, text))
  }
  for (const axis of r.axes) {
    const result = r.byAxis[axis]
    for (const check of result.checks) {
      if (check.state === '满足') continue
      const [part, action] = rule(check.label)
      const advice = check.state==='待核实' && isScrewCheck(check) && result.screw?.estimated
        ? screwReferenceNote(result.screw)
        : check.limit === '缺参数'
        ? '按实际型号补录' + (missingLimits[check.label] ?? check.label + '限值') + '，再按当前工况复核。'
        : action
      add({ ...check, axis, part, state: check.state, advice })
    }
    for (const text of result.warnings) {
      axisWarnings.add(text)
      warn(axis, text)
    }
  }
  // 总表汇集了所有轴的提示，只补充整机独有项。
  for (const text of r.warnings) if (!axisWarnings.has(text)) warn('整机', text)
  return [...risks.values()].sort((a, b) => Number(b.state === '超限') - Number(a.state === '超限'))
}
