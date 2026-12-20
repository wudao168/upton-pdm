import { calculationModes, newDemand } from '../src/designTools/motionDemand'
import { adviseAxes, applyAdvice, axisControls, newVerification } from '../src/designTools/motionVerification'

// 保留原双伺服龙门的测试工况，覆盖历史方案的同步带、减速机和未指定电机。
export function beltVerification() {
  const s = newDemand()
  calculationModes().change(s, false)
  applyAdvice(s, adviseAxes(s, axisControls()))
  return s
}

// X 轴按额定转速运行，用于核对减速建议和参考限速不足的场景。
export function ratedSpeedVerification() {
  const s=newVerification()
  s.payload=10
  s.tool=2
  applyAdvice(s,adviseAxes(s,axisControls()))
  return s
}
