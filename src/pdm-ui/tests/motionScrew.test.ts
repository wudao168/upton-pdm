import { beltVerification } from './motionFixtures'
import { describe, expect, it } from 'vitest'
import { copy, makeSteps, setMode, type AxisResult } from '../src/designTools/motion'
import { calculationModes, demandNotes, newDemand, restoreMotion } from '../src/designTools/motionDemand'
import { motionRequirements } from '../src/designTools/motionRequirements'
import { motionRisks } from '../src/designTools/motionRisk'
import { analyze, studyResult } from '../src/designTools/motionSizing'
import { screwSamples, screwGeometry, screwLeads, screwDiameters } from '../src/designTools/motionScrewSpecs'
import { newVerification } from '../src/designTools/motionVerification'

function screwStudy() {
  const s = beltVerification()
  Object.assign(s.axes.Z.actuator.params, { shaft: 20, rootDiameter: 16, supportSpan: 1000, lead: 10 })
  return s
}

function state(z: AxisResult, label: string) {
  return z.checks.find(c => c.label === label)?.state
}

describe('丝杠临界转速与轴向承载力', () => {
  // HIWIN 样本 M29～M32。底径 16 mm，支撑跨距和受压长度均为 1000 mm。
  it.each([
    [1, '固定－支撑', 2987.504, 2390.0032, 6538.133504],
    [2, '固定－固定', 4336, 3468.8, 13076.267008],
    [3, '固定－自由', 680.752, 544.6016, 817.266688],
    [4, '支撑－支撑', 1912.176, 1529.7408, 3269.066752],
  ] as const)('支撑方式 %i %s，转速以 rpm、载荷以 N 给出，两个折减各计一次', (supportType, _, critical, safe, load) => {
    const s = screwStudy()
    s.axes.Z.actuator.params.supportType = supportType
    const q = analyze(s).byAxis.Z.screw!
    expect(q.estimated).toBe(false)
    expect(q.criticalRpm).toBeCloseTo(critical, 6)
    expect(q.safeRpm).toBeCloseTo(safe, 6)
    expect(q.buckling).toBeCloseTo(load, 6)
    expect(q.stressLimit).toBeCloseTo(29556.103685, 5)
    expect(q.axialLimit).toBeCloseTo(load, 6)
  })

  it('缺省固定－支撑，受压段缩短仅提高抗屈曲能力，轴向允许值仍受 147 MPa 约束', () => {
    const s = screwStudy(), p = s.axes.Z.actuator.params
    delete p.supportType
    delete p.compressionSpan
    const initial = analyze(s).byAxis.Z.screw!
    expect(initial.buckling).toBeCloseTo(6538.133504, 6)
    p.compressionSpan = 250
    const shorter = analyze(s).byAxis.Z.screw!
    expect(shorter.criticalRpm).toBeCloseTo(initial.criticalRpm, 6)
    expect(shorter.buckling).toBeCloseTo(initial.buckling * 16, 6)
    expect(shorter.axialLimit).toBeCloseTo(147 * Math.PI * 16 ** 2 / 4, 6)
    s.axes.Z.external = 30000
    expect(state(analyze(s).byAxis.Z, '丝杠轴向承载力')).toBe('超限')
  })

  it('按短行程实际峰值计算丝杠转速，减速比只改变电机转速，安全系数只放大载荷需求', () => {
    const s = screwStudy(), z = s.axes.Z
    setMode(s, '垂直单轴')
    Object.assign(s, { safety: 1.6, tool: 1, payload: 6, profile: '梯形' })
    Object.assign(z, { stroke: 20, speed: 1000, accel: 2, decel: 2, mass: 2, external: 15 })
    z.actuator.params.carriage = 1
    z.gear = copy(s.axes.X.gear!)
    z.gear.params.ratio = 5
    s.steps = makeSteps(s, false)
    const out = analyze(s).byAxis.Z
    expect(out.speed).toBeCloseTo(200, 6)
    expect(out.rpm).toBeCloseTo(6000, 6)
    expect(out.screw!.speedNeed).toBeCloseTo(1200, 6)
    expect(out.screw!.forceNeed).toBeCloseTo((10 * (9.80665 + 2) + 15) * 1.6, 6)
    expect(state(out, '丝杠临界转速')).toBe('满足')
    expect(state(out, '丝杠轴向承载力')).toBe('满足')
  })

  it('双伺服运行时按单列最不利分担力校核', () => {
    const s = newDemand(), x = s.axes.X
    setMode(s, '双列同步轴')
    s.drive = '双伺服同步'
    s.share = 70
    s.safety = 1.5
    x.kind = 'screw'
    x.actuator = copy(s.axes.Z.actuator)
    Object.assign(x.actuator.params, { shaft: 20, rootDiameter: 16, supportSpan: 1000 })
    Object.assign(x, { friction: 0, external: 100, accel: 2, decel: 2 })
    s.steps = makeSteps(s, false)
    const out = analyze(s).byAxis.X
    expect(out.screw!.forceNeed).toBeCloseTo((out.mass * 2 + 100) * .7 * 1.5, 6)
  })

  it('厂家限值与几何校核独立，任一项超限均保留', () => {
    const s = screwStudy(), z = s.axes.Z, p = z.actuator.params
    z.speed = 200
    Object.assign(p, { rpm: 1000, buckling: 10 })
    const a = analyze(s).byAxis.Z
    expect(state(a, '丝杠许用转速')).toBe('超限')
    expect(state(a, '轴向抗压稳定性')).toBe('超限')
    expect(state(a, '丝杠临界转速')).toBe('满足')
    expect(state(a, '丝杠轴向承载力')).toBe('满足')
    Object.assign(p, { rpm: 5000, buckling: 20000 })
    Object.assign(z, { speed: 500, external: 7000, accel: 4, decel: 4 })
    const b = analyze(s).byAxis.Z
    expect(state(b, '丝杠许用转速')).toBe('满足')
    expect(state(b, '轴向抗压稳定性')).toBe('满足')
    expect(state(b, '丝杠临界转速')).toBe('超限')
    expect(state(b, '丝杠轴向承载力')).toBe('超限')
    expect(b.verdict).toBe('超限')
  })

  it('自定义规格无参考底径时，公称径只给出上界，低于上界时待核实，超过上界时仍判超限', () => {
    const s = newDemand(), z = s.axes.Z, p = z.actuator.params
    delete p.rootDiameter
    Object.assign(p, { shaft: 20, supportSpan: 1000, lead: 10.1 })
    z.speed = 100
    const a = analyze(s).byAxis.Z
    expect(a.screw!.estimated).toBe(true)
    expect(a.screw!.safeRpm).toBeCloseTo(2987.504, 6)
    expect(state(a, '丝杠临界转速')).toBe('待核实')
    expect(state(a, '丝杠轴向承载力')).toBe('待核实')
    Object.assign(z, { speed: 600, accel: 4, decel: 4, external: 20000 })
    const b = analyze(s).byAxis.Z
    expect(state(b, '丝杠临界转速')).toBe('超限')
    expect(state(b, '丝杠轴向承载力')).toBe('超限')
  })

  it('选定支撑后实时反算底径，切换计算方式、保存和回读均保留轴身校核依据', () => {
    const s=screwStudy(), p=s.axes.Z.actuator.params
    p.supportType=1
    p.compressionSpan=800
    const a=analyze(s)
    expect(a.byAxis.Z.screw!.minimumRoot).toBeCloseTo(16*3000/2390.0032,6)
    expect(motionRisks(s,a)).toContainEqual(expect.objectContaining({
      axis:'Z',part:'丝杠',label:'丝杠临界转速',state:'超限',
    }))
    const modes=calculationModes()
    modes.change(s,true)
    const restored=restoreMotion(copy(s)), b=analyze(restored)
    expect(b.byAxis.Z.screw).toEqual(a.byAxis.Z.screw)
    expect(demandNotes(restored,b).join('')).toContain('Z 轴丝杠临界转速超限')
    const minimum=motionRequirements(restored,b,'Z')[1].items.find(i=>i.label==='螺纹底径')
    expect(minimum?.value).toBe('≥ 20.084 mm')
    s.axes.Z.actuator.params.supportType=2
    expect(state(analyze(s).byAxis.Z,'丝杠临界转速')).toBe('满足')
    modes.change(s,false)
    expect(analyze(s).byAxis.Z.screw).toEqual(a.byAxis.Z.screw)
  })

  it('长度不变时直径加倍，许用转速变两倍、屈曲力变十六倍，未给底径仍不判满足', () => {
    const s=screwStudy(),p=s.axes.Z.actuator.params
    delete p.rootDiameter
    p.lead=9.9
    p.shaft=12
    const a=analyze(s).byAxis.Z
    p.shaft=24
    const b=analyze(s).byAxis.Z
    expect(b.screw!.safeRpm).toBeCloseTo(a.screw!.safeRpm*2,6)
    expect(b.screw!.buckling).toBeCloseTo(a.screw!.buckling*16,6)
    expect(state(a,'丝杠临界转速')).toBe('超限')
    expect(state(b,'丝杠临界转速')).toBe('待核实')
  })

  it('旧记录缺跨距时按行程推荐，不写入报告原值，仍独立使用厂家限值', () => {
    const s = beltVerification(), p = s.axes.Z.actuator.params
    delete p.rootDiameter
    delete p.supportType
    delete p.supportSpan
    delete p.compressionSpan
    Object.assign(p, { shaft: 20, length: 1000, rpm: 500, buckling: 10000 })
    const restored = restoreMotion(copy(s))
    const out = analyze(restored)
    expect(restored.axes.Z.actuator.params).toEqual(p)
    expect(out.byAxis.Z.screw).toMatchObject({supportSpan:300,compressionSpan:300,autoLength:true,diameter:16.4})
    expect(state(out.byAxis.Z,'丝杠临界转速')).toBe('待核实')
    expect(out.byAxis.X.screw).toBeUndefined()
    expect(state(out.byAxis.Z, '丝杠许用转速')).toBe('超限')
    expect(state(out.byAxis.Z, '轴向抗压稳定性')).toBe('满足')
  })

  it.each([
    ['shaft', 0], ['rootDiameter', 0], ['rootDiameter', 21], ['supportSpan', 0],
    ['supportSpan', NaN], ['compressionSpan', -10], ['compressionSpan', 0],
    ['supportType', 0], ['supportType', 2.5], ['supportType', 5],
  ] as const)('无效输入 %s = %s 时阻止计算并指出问题轴', (key, value) => {
    const s = screwStudy()
    s.axes.Z.actuator.params[key] = value
    const result = studyResult(s)
    expect(result.result).toBeUndefined()
    expect(result.error).toContain('Z 轴')
  })
})


describe('自动推荐和独立手填',()=>{
  it('每个组合对应一条底径样本，常用规格与样本一一对应，非标不会套用近似规格',()=>{
    const pairs=new Set<string>()
    for(const item of screwSamples){
      const {shaft,lead,root,series}=item
      expect(screwDiameters).toContain(shaft)
      expect(screwLeads(shaft)).toContain(lead)
      expect(root).toBeGreaterThan(0)
      expect(root).toBeLessThan(shaft)
      expect(screwGeometry({shaft,lead},900)).toMatchObject({rootDiameter:root,rootSource:series})
      pairs.add(shaft+'x'+lead)
    }
    expect(pairs.size).toBe(screwSamples.length)
    expect(screwLeads(20)).toEqual([5,10,20,30])
    expect(screwGeometry({shaft:20,lead:10.001},900).rootDiameter).toBeUndefined()
    expect(screwGeometry({shaft:20,lead:10},0).supportSpan).toBeUndefined()
    expect(screwGeometry({shaft:20,lead:10},NaN).supportSpan).toBeUndefined()
  })

  it.each([newVerification,newDemand])('两种计算方式下直径、导程、行程独立联动，结果与保存复开一致',make=>{
    const s=make(), z=s.axes.Z, p=z.actuator.params
    Object.assign(p,{shaft:20,lead:10})
    const initial=analyze(s).byAxis.Z
    expect(initial.screw).toMatchObject({diameter:16.4,rootSource:'THK BNT',supportSpan:300})
    expect(state(initial,'丝杠临界转速')).toBe('待核实')
    expect(motionRisks(s,analyze(s)).some(r=>r.advice.includes('THK BNT'))).toBe(true)
    expect(demandNotes(s,analyze(s)).join('')).toContain('跨距按行程估算')
    p.lead=5
    expect(analyze(s).byAxis.Z.screw?.diameter).toBe(17.2)
    p.shaft=16
    z.stroke=900
    const second=analyze(s).byAxis.Z.screw!
    expect(second.diameter).toBe(13.5)
    expect(second.safeRpm).toBeCloseTo(2.71e8*.689*.8*13.5/1000**2,5)
    expect(p).not.toHaveProperty('rootDiameter')
    expect(p).not.toHaveProperty('supportSpan')
    expect(analyze(restoreMotion(copy(s))).byAxis.Z.screw).toEqual(second)
    expect(state(analyze(s).byAxis.Z,'丝杠临界转速')).toBe('超限')
  })

  it('受压长度与底径已知时，只有转速依赖于参考跨距。手动值同推荐值也要生效，清空后恢复跟随',()=>{
    const s=newVerification(),z=s.axes.Z,p=z.actuator.params
    Object.assign(p,{shaft:20,lead:10,rootDiameter:16.4,compressionSpan:260})
    const out=analyze(s).byAxis.Z
    expect(state(out,'丝杠临界转速')).toBe('待核实')
    expect(state(out,'丝杠轴向承载力')).toBe('满足')
    p.supportSpan=300
    z.stroke=235
    p.lead=5
    const manual=analyze(restoreMotion(copy(s))).byAxis.Z
    expect(manual.screw).toMatchObject({diameter:16.4,estimated:false,supportSpan:300,compressionSpan:260})
    expect(state(manual,'丝杠临界转速')).toBe('满足')
    delete p.rootDiameter
    expect(analyze(s).byAxis.Z.screw).toMatchObject({diameter:17.2,estimated:true,supportSpan:300})
    delete p.supportSpan
    expect(analyze(s).byAxis.Z.screw).toMatchObject({diameter:17.2,supportSpan:335,compressionSpan:260})
    delete p.compressionSpan
    expect(analyze(s).byAxis.Z.screw?.compressionSpan).toBe(335)
  })
})
