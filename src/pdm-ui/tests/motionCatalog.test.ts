import { describe, expect, it } from 'vitest'
import { brands, catalog, demo } from '../src/designTools/motionCatalog'

function paramsOf(model: string) {
  const entries = catalog.filter(p => p.model === model)
  expect(entries).toHaveLength(1)
  return entries[0].params
}

describe('运动选型产品目录', () => {
  it('按品牌、类型和规格唯一定位，每款保留来源，未知成本留空', () => {
    expect(new Set(catalog.map(p => [p.kind, p.brand, p.model].join('/'))).size).toBe(catalog.length)
    for (const p of catalog) {
      expect(brands[p.kind]).toContain(p.brand)
      expect(p.source && p.series && p.model).toBeTruthy()
      expect(p.params.cost).toBeUndefined()
      expect(Object.values(p.params).every(n => Number.isFinite(n) && n >= 0)).toBe(true)
    }
  })

  it('教学样例与产品目录分离，保留示例搭配次序和非采购标识', () => {
    expect(demo.every(d => d.source.includes('教学') && d.source.includes('禁止作为采购依据')
      && !catalog.some(p => p.brand === d.brand))).toBe(true)
    expect(demo.map(p => p.params.power ?? p.params.ratio ?? p.params.lead)).toEqual([400, 750, 1500, 3, 5, 10, 120])
  })

  it('伺服的额定功率、转速、扭矩一致，转子与带抱闸总惯量分开', () => {
    const motors = catalog.filter(p => p.kind === 'motor')
    expect(new Set(motors.map(p => p.brand))).toEqual(new Set(brands.motor))
    for (const { params: p } of motors) {
      expect(p.rpm).toBeGreaterThanOrEqual(p.ratedRpm!)
      expect(p.peak).toBeGreaterThanOrEqual(p.rated!)
      expect(p.inertia).toBeGreaterThan(0)
      expect(Math.abs(p.rated! * p.ratedRpm! * Math.PI / 30 / p.power! - 1)).toBeLessThan(.03)
    }
    expect(paramsOf('MS1H1-05B30CB-A330R')).toMatchObject({ brake: 0, inertia: .0000018, mass: .26 })
    expect(paramsOf('MS1H1-05B30CB-A332R')).toMatchObject({ brake: .32, inertia: .00000208, mass: .43 })
    expect(paramsOf('MS1H4-75B30CB-A331R')).toMatchObject({ power: 750, inertia: .000146, peak: 8.37, brake: 0 })
    expect(paramsOf('MS1H4-75B30CB-A334R')).toMatchObject({ power: 750, inertia: .000151, brake: 3.2 })
    expect(paramsOf('MS1H2-10C30CD-A334R')).toMatchObject({ power: 1000, inertia: .00026, brake: 8, rpm: 6000 })
    expect(paramsOf('MS1H3-85B15CD-A334R')).toMatchObject({ ratedRpm: 1500, rated: 5.39, inertia: .00158, brake: 16.5 })
    expect(paramsOf('MS1H3-75C15CD-A334R')).toMatchObject({ power: 7500, shaft: 42, brake: 55, mass: 33.2 })
  })

  it('减速机取加速允许值而非急停扭矩，仅给出惯量区间时保留空值', () => {
    expect(paramsOf('AB060 · 5∶1 · P2')).toMatchObject({ rated: 60, peak: 108, ratio: 5, inertia: .000013 })
    expect(paramsOf('AB060 · 3∶1 · P2')).toMatchObject({ ratio: 3, inertia: .000016 })
    expect(paramsOf('PLE060 · 5∶1').inertia).toBeUndefined()
    for (const { params: p } of catalog.filter(p => p.kind === 'gear')) {
      expect(p.peak).toBeGreaterThan(p.rated!)
      expect(p.efficiency).toBeLessThanOrEqual(1)
      expect(p.efficiency).toBeGreaterThan(0)
    }
  })

  it('行程联动长度、总质量及惯量，同步带每转位移等于节距乘齿数', () => {
    for (const p of catalog.filter(p => ['Festo','上银'].includes(p.brand) && (p.kind === 'belt' || p.kind === 'screw'))) {
      const axis = p.params
      expect(axis.mass).toBeGreaterThan(axis.carriage!)
      expect(axis.inertia).toBeGreaterThan(0)
      if (p.kind === 'belt') {
        expect(Number.isInteger(axis.teeth)).toBe(true)
        expect(axis.pitch! * axis.teeth!).toBe(axis.lead)
      }
    }
    expect(paramsOf('HM060S S · 导程 10 · 400 mm')).toMatchObject({
      length: 725, mass: 5.878, inertia: .0000346, carriage: 1.05, force: 1989, dynamic: 10800,
    })
    expect(paramsOf('HM060B S · 1000 mm')).toMatchObject({ length: 1376, mass: 8.96, inertia: .000192 })
  })

  it('锋桦按机座和速比读取惯量，云雀带轮每转行程不预除减速比', () => {
    expect(paramsOf('PLF060 · 5∶1 · P2')).toMatchObject({ratio:5,rated:40,inertia:.000059,mass:.99})
    expect(paramsOf('VRL070 · 5∶1 · P2')).toMatchObject({ratio:5,rated:60,inertia:.000013,mass:1.2})
    expect(paramsOf('B8 · 900 mm')).toMatchObject({lead:176,mass:18.8,stroke:900})
    expect(paramsOf('EH17 · 导程 20 · 400 mm')).toMatchObject({lead:20,speed:1000,stroke:400})
    for (const p of catalog.filter(p=>p.brand==='云雀')) {
      expect(p.params.mass).toBeGreaterThan(0)
      expect(p.params.lead).toBeGreaterThan(0)
      expect(p.params.inertia).toBeUndefined()
      expect(p.params.carriage).toBeUndefined()
      expect(p.source).toContain('惯量')
    }
  })

  it('Festo 滑台单独计入移动质量后仍还原样本整轴空载惯量', () => {
    const unloaded = (model: string) => {
      const p = paramsOf(model)
      return p.inertia! + p.carriage! * (p.lead! / (2000 * Math.PI)) ** 2
    }
    expect(unloaded('ELGA-TB-KF-80 · 1000 mm')).toBeCloseTo((982 + 93) * 1e-6, 12)
    expect(unloaded('ELGC-BS-KF-45 · 导程 10 · 200 mm')).toBeCloseTo((.008 + .2 * .051) * 1e-4, 12)
  })
})
