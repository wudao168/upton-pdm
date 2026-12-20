import { copy, cycleExceedsTarget, type Axis, type AxisInput, type MotionResult, type MotionStudy } from './motion'
import { analyzeDeadline, speedCeiling, type DeadlineAnalysis } from './motionDeadline'
import { issuesOf, trialCombination, type MotionCombination, type MotionIssue } from './motionCombination'
import { checkPart } from './motionRisk'
import { analyze } from './motionSizing'

type MotionSettings = Pick<AxisInput, 'speed' | 'accel' | 'decel'>
export type MotionChange = { axis: Axis; before: MotionSettings; after: MotionSettings }
export type MotionOptimization = {
  beforeCycle: number
  cycle: number
  target: number
  changes: MotionChange[]
  beforeIssues: MotionIssue[]
  issues: MotionIssue[]
  deadline?: DeadlineAnalysis
  combination?:MotionCombination
}

const readSettings = ({ speed, accel, decel }: AxisInput): MotionSettings => ({ speed, accel, decel })
const settingKeys = ['speed', 'accel', 'decel'] as const
const same = (a: MotionSettings, b: MotionSettings) => settingKeys.every(k => Math.abs(a[k] - b[k]) < 1e-8)
const issueKey = (i: MotionIssue) => i.axis + i.label
const tolerance = 1e-8
const speedFactors = [1, .85, .65, .45, .25, 1.25, 1.65, 2.15]
const accelFactors = [1, .8, .6, .4, .25, 1.25, 1.65, 2.2, 3]
const bounded = (n: number) => Math.min(1e6, Math.max(1e-6, Math.floor(n * 1e6) / 1e6))

function score(issues: MotionIssue[], cycle: number, target: number, change: number) {
  const hard = issues.filter(i => !i.reference), estimates = issues.filter(i => i.reference)
  const excess = (list: MotionIssue[]) => list.reduce((sum, i) => sum + Math.max(0, i.ratio - 1), 0)
  return [hard.length, excess(hard), estimates.length, excess(estimates),
    target > 0 ? Math.max(0, cycle - target) : 0, change, cycle]
}
function better(a: number[], b: number[]) {
  const first = a.findIndex((value, i) => Math.abs(value - b[i]) > tolerance)
  return first >= 0 && a[first] < b[first]
}

// 每次试算共用正式校核，只略过仿真曲线采样。保留动作位置、停留、载荷、部件和目标节拍。
export function optimizeMotion(input: MotionStudy): MotionOptimization {
  const s = copy(input)
  const evaluate = () => analyze(s, { sampleCurves: false })
  const before = evaluate(), beforeIssues = issuesOf(s, before)
  const target = s.target
  let selected = before, issues = beforeIssues, best = score(issues, before.cycle, target, 0)
  const permitted = new Set(beforeIssues.filter(i => !i.reference).map(issueKey))
  const original = Object.fromEntries(before.axes.map(k => [k, readSettings(s.axes[k])])) as Record<Axis, MotionSettings>
  const fastest = { ...original }
  const needsTime = cycleExceedsTarget(before.cycle,target)
  const canMove = before.axes.filter(k => before.byAxis[k].speed > 0)
  const adjustable = canMove.filter(k => needsTime || beforeIssues.some(i => i.axis === k))

  function trySettings(settings: Partial<Record<Axis, MotionSettings>>) {
    for (const k of adjustable) Object.assign(s.axes[k], settings[k] ?? fastest[k])
    let r: MotionResult
    try { r = evaluate() } catch { return }
    const next = issuesOf(s, r)
    if (next.some(i => !i.reference && !permitted.has(issueKey(i)))) return
    const change = adjustable.reduce((total, axis) => total + settingKeys.reduce((sum, key) =>
      sum + Math.abs(s.axes[axis][key] / original[axis][key] - 1), 0), 0)
    const ranked = score(next, r.cycle, target, change)
    if (!better(ranked, best)) return
    best = ranked
    issues = next
    selected = r
    for (const k of adjustable) fastest[k] = readSettings(s.axes[k])
  }

  const dimensions = adjustable.map(axis => {
    const a = s.axes[axis], initial = original[axis], cap = speedCeiling(s,axis,before.byAxis[axis])
    // 缺少实际驱动限值时仍可降载，提速或提高加减速需要可用的驱动规格。
    const canSpeedUp = needsTime && !!a.motor.params.rpm && !!a.motor.params.peak
    const canAccelUp = canSpeedUp && !!a.motor.params.rated
    const speed = (factor: number) => bounded(Math.min(initial.speed * factor, cap))
    return { axis, initial, speed, canSpeedUp, canAccelUp }
  })
  const setting = (speed: number, base: MotionSettings, factor: number) => ({
    speed, accel: factor === 1 ? base.accel : bounded(base.accel * factor),
    decel: factor === 1 ? base.decel : bounded(base.decel * factor),
  })

  // 先试整组调整，再逐轴微调。整组可处理并行动作同时受多个轴约束的情况。
  if (adjustable.length > 1) {
    for (const [v, a] of [[1, 1], [.75, .6], [.5, .4], [.3, .25], [1.25, 1.25], [1.65, 1.65], [2.15, 2.2]]) {
      trySettings(Object.fromEntries(dimensions.map(d => [d.axis,
        setting(d.speed(d.canSpeedUp ? v : Math.min(1, v)), d.initial, d.canAccelUp ? a : Math.min(1, a))])))
    }
  }
  for (const d of dimensions) {
    const speeds = new Set([fastest[d.axis].speed, d.speed(1),
      ...speedFactors.filter(v => v <= 1 || d.canSpeedUp).map(d.speed)])
    for (const speed of speeds) {
      for (const factor of accelFactors) {
        if (factor > 1 && !d.canAccelUp) continue
        const trial = setting(speed, d.initial, factor)
        if (!same(trial, fastest[d.axis])) trySettings({ [d.axis]: trial })
      }
    }
  }
  const changes = adjustable.filter(k => !same(original[k], fastest[k]))
    .map(axis => ({ axis, before: original[axis], after: fastest[axis] }))
  for (const {axis,after} of changes) Object.assign(s.axes[axis],after)
  for (const axis of adjustable) if (!changes.some(change=>change.axis===axis)) Object.assign(s.axes[axis],original[axis])
  const cycle=selected.cycle
  const deadline=cycleExceedsTarget(cycle,target) ? analyzeDeadline(s,selected) : undefined
  const overloaded=new Set(issues.filter(i=>{
    const part=checkPart(i.label)
    return !i.reference&&(part==='电机'||part==='减速机')
  }).map(i=>i.axis))
  const targets=deadline?.axes.length ? deadline.axes : [...overloaded].map(axis=>({axis,...fastest[axis]}))
  const combination=trialCombination(input,targets)
  return { beforeCycle: before.cycle, cycle, target, changes, beforeIssues, issues, deadline, combination }
}
