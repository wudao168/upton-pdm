import { copy } from '../src/designTools/motion'
import { calculationModes, newDemand } from '../src/designTools/motionDemand'
import { adviseAxes, applyAdvice, axisControls, newVerification } from '../src/designTools/motionVerification'

// 保留原双伺服龙门的测试工况，覆盖历史方案的同步带、减速机和未指定电机。
export function beltVerification() {
  const s = newDemand()
  calculationModes().change(s, false)
  applyAdvice(s, adviseAxes(s, axisControls()))
  return s
}

// 用原方案的各轴负载和 750 W 电机验证减速建议，X 轴按额定转速运行。
export function ratedSpeedVerification() {
  const s=newVerification()
  s.payload=10
  s.tool=2
  s.axes.X.motor=copy(s.axes.Y.motor)
  s.axes.X.mass=12
  s.axes.Y.mass=4
  s.axes.Z.mass=1
  applyAdvice(s,adviseAxes(s,axisControls()))
  return s
}
