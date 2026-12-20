import { describe, expect, it } from 'vitest'
import { brands, catalog } from '../src/designTools/motionCatalog'
import { commonGearRatios, motorPresetGroups } from '../src/designTools/motionPresets'

describe('运动校核快捷选项', () => {
  it('电机品牌和快捷预设同源，优选型号在前，只提供物料清单中的 44 个订货号', () => {
    expect(brands.motor).toEqual(['汇川'])
    const options = motorPresetGroups.flatMap(g => g.options)
    expect(options.map(o => o.product)).toEqual(catalog.filter(p => p.kind === 'motor'))
    expect(motorPresetGroups.map(g => g.options.length)).toEqual([2, 2, 11, 13, 16])
    expect(motorPresetGroups.map(g => g.label.startsWith('★'))).toEqual([true, true, true, false, false])
    const expected = [
      'MS1H1-05B30CB-A330R', 'MS1H1-05B30CB-A332R',
      ...['MS1H2-10C30CD', 'MS1H2-10C30CB', 'MS1H2-15C30CD', 'MS1H2-20C30CD', 'MS1H2-25C30CD',
        'MS1H2-40C30CD', 'MS1H2-50C30CD', 'MS1H4-10B30CB', 'MS1H4-20B30CB', 'MS1H4-40B30CB',
        'MS1H4-75B30CB', 'MS1H4-10C30CB', 'MS1H3-85B15CB', 'MS1H3-85B15CD', 'MS1H3-13C15CD',
        'MS1H3-18C15CD', 'MS1H3-29C15CD', 'MS1H3-44C15CD', 'MS1H3-55C15CD', 'MS1H3-75C15CD']
        .flatMap(base => [base + '-A331R', base + '-A334R']),
      'MS1H2-30C30CD-A331R', 'MS1H4-55B30CB-A331R',
    ]
    expect(options.map(o => o.product.model).sort()).toEqual(expected.sort())
    for (const {label, product} of options) {
      const {model, params} = product
      expect(label).toContain(model)
      expect(label).toContain(params.power + ' W')
      expect(label).toContain(model.includes('CB-') ? '220 V' : '380 V')
      const braked = /[24]R$/.test(model)
      expect(label).toContain(braked ? '带抱闸' : '无抱闸')
      expect(params.brake! > 0).toBe(braked)
      expect(params.ratedRpm).toBe(model.startsWith('MS1H3') ? 1500 : 3000)
    }
  })

  it('保留目录速比，补入不绑定型号的多级速比，按数值升序去重', () => {
    const ratios = catalog.filter(p => p.kind === 'gear').map(p => p.params.ratio)
    const multiStage = [15, 20, 25, 30, 40, 50, 100]
    expect(commonGearRatios).toEqual([3, 4, 5, 6, 7, 8, 9, 10, ...multiStage])
    expect(new Set(commonGearRatios)).toEqual(new Set([...ratios, ...multiStage]))
  })
})
