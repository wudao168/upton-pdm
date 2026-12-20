import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import PressFitResults from '../src/components/PressFitResults.vue'
import { applyMaterial, applyYield, analyzePressFit, atStroke, materials, newPressFit, recommendFriction, standardFit, updateFriction, type PressFit } from '../src/designTools/pressFit'
import { calculatorPdfTitle } from '../src/designTools/calculatorPdfTitle'

// Keep the original calculation benchmark independent of changes to the suggested values.
const run = (fields: Partial<PressFit> = {}) => analyzePressFit({...newPressFit(true),hubMaterial:'钢',hubE:'210',hubNu:'0.30',hubYield:'235',spread:'5',shaftHigh:'25',holeHigh:'5',frictionMode:'manual',friction:'0.12',frictionSpread:'0.02',...fields})
describe('压装摩擦系数推荐',()=>{
  it.each([
    ['钢','钢','0.115','0.045','0.09','0.04'],
    ['钢','铸钢','0.11','0','0.07','0'],
    ['钢','结构钢','0.1','0','0.08','0'],
    ['钢','优质结构钢','0.11','0','0.07','0'],
    ['钢','青铜','0.175','0.025','0.045','0.015'],
    ['钢','灰铸铁 HT250','0.135','0.015','0.075','0.025'],
    ['铸铁','灰铸铁 HT250','0.2','0.05','0.075','0.025'],
  ])('%s 与 %s 按无润滑和有润滑的中点与半宽建议', (a,b,dry,dryWidth,wet,wetWidth)=>{
    for (const [shaftMaterial,hubMaterial] of [[a,b],[b,a]]) {
      const get = (lube:string) => recommendFriction({shaftMaterial,hubMaterial,lube})
      for (const lube of ['干装','无润滑']) expect(get(lube)).toMatchObject({friction:dry,frictionSpread:dryWidth})
      for (const lube of ['轻油润滑','涂脂','有润滑']) expect(get(lube)).toMatchObject({friction:wet,frictionSpread:wetWidth})
    }
  })
  it('新方案及示例默认钢定位销压入压铸铝合金，干装',()=>{
    const s=newPressFit(true)
    for(const study of [s,newPressFit()]) expect(study).toMatchObject({
      shaftMaterial:'钢',shaftGrade:'40Cr',shaftTemper:'调质',hubMaterial:'压铸铝合金',hubGrade:'A380.0',
      hubTemper:'F（压铸态）',lube:'干装',spread:'0',friction:'0.07',frictionSpread:'0.02',
    })
    expect(s.spread).toBe('0')
    for (const mode of ['diameters','direct','limits'] as const) {
      expect(analyzePressFit({...s,mode}).result?.g).toMatchObject({min:20,max:20,delta:20})
    }
    expect(s).toMatchObject({frictionMode:'auto',friction:'0.07',frictionSpread:'0.02'})
    const result=analyzePressFit(s).result!
    expect(result.typical.pressure).toBeCloseTo(31.791,3)
    expect(result.typical.force).toBeCloseTo(2.7965,4)
    expect(result.low.mu).toBeCloseTo(.05)
    expect(result.high.mu).toBeCloseTo(.09)
  })
  it('钢轴铝套自动估算，金属预设组合均有值并标明来源',()=>{
    const s={...newPressFit(true),lube:'轻油润滑',hubMaterial:'铝合金',hubE:'70',hubNu:'0.33'}
    updateFriction(s)
    expect(s).toMatchObject({friction:'0.05',frictionSpread:'0.01'})
    expect(analyzePressFit(s).result?.typical.force).toBeCloseTo(1.97,2)
    expect(recommendFriction({...s,lube:'干装'})).toMatchObject({friction:'0.07',frictionSpread:'0.02'})
    for(const shaftMaterial of Object.keys(materials)) for(const hubMaterial of Object.keys(materials)) {
      if(/POM|PA66/.test(shaftMaterial+hubMaterial)) continue
      for(const lube of ['干装','轻油润滑','涂脂']){
        const ref=recommendFriction({shaftMaterial,hubMaterial,lube})!
        expect(ref.source).toBeTruthy()
        expect(+ref.friction).toBeGreaterThan(+ref.frictionSpread)
      }
    }
  })
  it('未匹配时清除自动带入的旧值，允许手动录入',()=>{

    for (const change of [{shaftMaterial:'自定义轴'},{hubMaterial:'自定义套'},{lube:'专用油'},{lube:'未指定'}]) {
      const s={...newPressFit(true),...change}
      updateFriction(s)
      expect(s.friction).toBe('')
      expect(s.frictionSpread).toBe('0')
      expect(analyzePressFit(s).result?.typical.force).toBeNaN()
      expect(analyzePressFit({...s,friction:'0.1',frictionMode:'manual'}).error).toBe('')
    }
  })
  it.each(['manual','saved'] as const)('只在明确恢复推荐时替换 %s 数值',frictionMode=>{
    const s={...newPressFit(true),lube:'轻油润滑',frictionMode,friction:'0.123',frictionSpread:'0.01',hubMaterial:'青铜'}
    updateFriction(s)
    expect(s).toMatchObject({frictionMode,friction:'0.123',frictionSpread:'0.01'})
    updateFriction(s,true)
    expect(s).toMatchObject({frictionMode:'auto',friction:'0.045',frictionSpread:'0.015'})
  })
})
describe('圆柱压装力', () => {
  it('separates diameter interference, pressure and axial force and follows travel',()=>{
    const r = run().result!
    expect(r.g).toMatchObject({min:15,delta:20,max:25})
    expect(r.typical.pressure).toBeCloseTo(78.75,8)
    expect(r.typical.force).toBeCloseTo(11.87522,4)
    expect(r.low.force).toBeCloseTo(7.422,3)
    expect(r.high.force).toBeCloseTo(17.318,3)
    expect(atStroke(r.typical,0)).toBe(0)
    expect(atStroke(r.typical,.6)).toBeCloseTo(7.12513,4)
    expect(atStroke(r.typical,2)).toBe(r.typical.force)
    expect(run({mode:'direct'}).result?.cases).toEqual(r.cases)
    expect(run({mode:'limits'}).result?.cases).toEqual(r.cases)
    expect(r.impact?.interference).toBeCloseTo(2.97,2)
    expect(r.impact?.friction).toBeCloseTo(1.98,2)
  })
  it('pairs opposite limits, including zero and negative interference without negative pressure',()=>{
    const r = run({mode:'limits',shaftLow:'-5',shaftHigh:'19',holeLow:'-4',holeHigh:'12'}).result!
    expect(r.g).toMatchObject({min:-17,max:23,delta:3})
    expect(r.low.force).toBe(0)
    expect(r.warnings.join()).toContain('间隙')
    const loose = run({outer:'19.900'}).result!
    expect(loose.high.force).toBe(0)
    expect(loose.warnings.join()).toContain('无法形成压配')
  })
  it('uses upper-inclusive ISO size bands and fails closed outside them',()=>{
    expect(standardFit(3,'s6')).toBeUndefined()
    expect(standardFit(18,'p6')).toEqual({holeLow:0,holeHigh:18,shaftLow:18,shaftHigh:29})
    expect(standardFit(20,'p6')).toEqual({holeLow:0,holeHigh:21,shaftLow:22,shaftHigh:35})
    expect(standardFit(30,'r6')?.shaftHigh).toBe(41)
    expect(standardFit(30.001,'s6')?.shaftHigh).toBe(59)
    expect(standardFit(250,'s6')?.shaftLow).toBe(140)
    expect(standardFit(250.001,'n6')).toBeUndefined()
    expect(run({mode:'iso',fit:'p6'}).result?.g).toMatchObject({min:1,max:35,delta:18})
  })
  it('handles hollow shafts, different materials and separate pressure-only results',()=>{
    const hollow=run({inner:'10'}).result!
    expect(hollow.typical.pressure).toBeCloseTo(63)
    expect(hollow.typical.shaftStress).toBeCloseTo(168)
    expect(run({hubNu:'0.33',hubE:'70'}).result?.typical.pressure).toBeCloseTo(31.39013,4)
    const partial=run({friction:''})
    expect(partial.error).toContain('摩擦系数')
    expect(partial.result?.typical.pressure).toBeCloseTo(78.75)
    expect(partial.result?.typical.force).toBeNaN()
    expect(run({frictionSpread:'0.12'}).error).toContain('摩擦系数')
    expect(run({limit:''}).error).toBe('')
  })
  it('warns at high-case material and equipment limits without treating pressure as equivalent stress',()=>{
    const r = run({hubYield:'200',shaftYield:'95',limit:'15'}).result!
    expect(r.warnings.length).toBe(3)
    expect(r.high.hubStress).toBeCloseTo(229.6875)
    expect(run({shaftYield:'100',hubYield:'230',limit:'18'}).result?.warnings).toEqual([])
  })
  it.each([{inner:'20'},{length:'-1'},{hub:'20.01'},{outer:'abc'},{spread:'-1'},{mode:'limits',holeLow:'9'},
    {shaftNu:'0.5'},{hubE:'0'},{shaftE:'Infinity'},{hubYield:'0'},{limit:'-5'}] as Partial<PressFit>[])('rejects invalid values %j',fields=>{
    expect(run(fields).error).not.toBe('')
  })
  it('压装分析屏幕与打印页眉使用同一标题',async()=>{
    const study=newPressFit(true)
    const wrapper=mount(PressFitResults,{props:{study,result:analyzePressFit(study).result!,documentNumber:'PF-20260101'}})
    expect(wrapper.get('.gs-line h3').text()).toBe('压装分析报告')
    await wrapper.setProps({printing:true})
    expect(wrapper.get('.ct-paper-header h1').text()).toBe('压装分析报告')
    expect(wrapper.get('.gs-line h3').text()).toBe('项目及方案信息')
    wrapper.unmount()
  })
  it('压装分析 PDF 使用业务日期并清理文件名非法字符',()=>{
    expect(calculatorPdfTitle('press-fit',{project:'A/01',product:'轴套',detail:'H7/p6',date:'2026-01-01'})).toBe('A-01_压装分析_轴套_H7-p6_2026-01-01')
    expect(calculatorPdfTitle('press-fit',{project:'',detail:'方案1',date:'2026-01-01'})).toBe('无项目号_压装分析_方案1_2026-01-01')
  })
})

describe('屈服强度参考',()=>{
  it('轴套独立赋值，手动值不受另一侧影响',()=>{
    const s=newPressFit(true)
    expect([s.shaftYield,s.hubYield]).toEqual(['785','159'])
    s.shaftYield='123'
    s.shaftYieldBasis=''
    for(const name of Object.keys(materials)){
      s.hubMaterial=name
      applyMaterial(s,'hub')
      expect(+s.hubYield).toBeGreaterThan(0)
      expect(s.hubYieldBasis).toBeTruthy()
      expect(s.shaftYield).toBe('123')
    }
    s.hubMaterial='其他'
    applyYield(s,'hub')
    expect(s.hubYield).toBe('')
    expect(s.hubYieldBasis).toBe('')
    applyYield(s,'shaft')
    expect(s.shaftYield).toBe('785')
  })
})
it('按牌号和热处理状态分别更新轴套，保留手动摩擦系数',()=>{
  const s=newPressFit(true)
  for (const [name,rows] of Object.entries(materials)) for (const [grade,temper,strength,e,nu] of rows) {
    Object.assign(s,{shaftMaterial:name,shaftGrade:grade,shaftTemper:temper})
    applyMaterial(s,'shaft','Temper')
    expect([s.shaftYield,s.shaftE,s.shaftNu]).toEqual([strength,e,nu])
    expect(s.hubYield).toBe('159')
    expect(analyzePressFit({...s,friction:'0.12'}).error).toBe('')
  }
  s.hubMaterial='铝合金'
  applyMaterial(s,'hub')
  expect(s.hubGrade).toBe('6061')
  Object.assign(s,{frictionMode:'manual',friction:'0.12',hubGrade:'7075'})
  applyMaterial(s,'hub','Grade')
  expect(s.hubYield).toBe('503')
  s.hubTemper='T73'
  applyMaterial(s,'hub','Temper')
  expect(s.hubYield).toBe('435')
  expect(s.friction).toBe('0.12')
  s.hubTemper='其他'
  applyMaterial(s,'hub','Temper')
  expect(s.hubYield).toBe('')
  expect(s.hubE).toBe('')
})

it.each([['聚甲醛 POM','0.17'],['尼龙 PA66','0.39']])('%s 不沿用金属摩擦系数', (name,mu)=>{
  const s=newPressFit(true)
  s.hubMaterial=name
  applyMaterial(s,'hub')
  expect(s.friction).toBe(mu)
  expect(analyzePressFit(s).result?.warnings.join()).toContain('蠕变')
  s.lube='涂脂'
  updateFriction(s)
  expect(s.friction).toBe('')
  expect(analyzePressFit(s).error).toContain('摩擦系数')
  expect(analyzePressFit({...s,friction:'0.12'}).error).toBe('')
  expect(recommendFriction({...s,lube:'干装',shaftMaterial:'压铸铝合金'})).toBeUndefined()
})
