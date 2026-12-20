import { describe, expect, it } from 'vitest'
import { previousSingleBox } from './heliumFixtures'
import { calculatorPdfTitle } from '../src/designTools/calculatorPdfTitle'
import { analyzeHelium, applyPumpPreset, newPumpGroup, sampleAt } from '../src/designTools/helium'
import { pipeRows } from '../src/designTools/heliumFields'
import { clonePlan, newPlan, converted, format, installedPower, overview, pumps, restorePlan, resultEntries } from '../src/designTools/heliumDisplay'

describe('氦检输入与报告',()=>{
  it('新方案和示例使用 Pa、bar 绝压和 Pa·m³/s，换算不改变实际输入',()=>{
    const s=newPlan(true)
    for(const plan of [newPlan(),s])expect(plan).toMatchObject({
      pressureUnit:'Pa',fillUnit:'bar 绝压',leakUnit:'Pa·m³/s',power:'',cost:'',
    })
    expect(converted(s,s.startPressure,'pressure')).toBe('101325')
    expect(converted(s,s.targetPressure,'pressure')).toBe('10')
    expect(converted(s,s.fillPressure,'fill')).toBe('3')
    expect(converted(s,s.leak,'leak')).toBe('1e-7')
    expect(converted(s,s.limit,'leak')).toBe('5e-7')
    expect(Number(converted(s,'5e-7','leak',true))).toBe(Number(s.limit))
    expect(converted(s,'10','pressure',true)).toBe(s.targetPressure)
  })
  it('旧记录沿用原单位，对比时统一换算至当前方案，历史数据保持不变',()=>{
    const s=newPlan(true)
    const old={...s,pressureUnit:'mbar',leakUnit:'mbar·L/s',fillUnit:'kPa 表压'}
    const restored=restorePlan(old)
    const r=analyzeHelium(s).result!
    const snap={study:restored,result:analyzeHelium(restored).result!}
    expect(snap.result.signal).toBe(r.signal)
    expect(snap.result.cycle).toBe(r.cycle)
    expect(resultEntries(snap)).toContainEqual(['判定上限','5e-6','mbar·L/s'])
    expect(resultEntries(snap)).toContainEqual(['回收后工件绝压','608','mbar'])
    const rows=overview(snap,s)
    expect(rows).toEqual(overview({study:s,result:r}))
    expect(rows).toContainEqual(['判定上限','5e-7','Pa·m³/s'])
    expect(rows).toContainEqual(['回收后工件绝压','60800','Pa'])
    for(const [label,value] of [['末端净氦信号',r.signal],['估算检出下限',r.detectionLimit],['分流补偿后净信号',r.signal/r.split]] as const){
      expect(rows).toContainEqual([label,format(value*.1),'Pa·m³/s'])
    }
    expect(restored).toEqual(old)
    const {pressureUnit,fillUnit,leakUnit,pumpGroups,mainConnection,...fields}=s
    for(const raw of [{...fields,...pumpGroups[0],revision:1,groups:'1'},{...fields,pumpGroups,mainConnection}]){
      expect(restorePlan(JSON.parse(JSON.stringify(raw)))).toMatchObject({pressureUnit:'mbar',leakUnit:'mbar·L/s',fillUnit:'bar 绝压'})
    }
  })
  it('旧版单组、分组记录不补加清扫时间，工件按原来的箱体时长复压',()=>{
    const s=newPlan(true)
    const {purgeTime,purgeFlow,partVentTime,...rest}=s
    const v2={...rest,...previousSingleBox,ventTime:'4'}
    const {pumpGroups,mainConnection,...v1}=v2
    for(const data of [v2,{...v1,...pumpGroups[0],groups:'1',revision:1}]){
      const old=restorePlan(JSON.parse(JSON.stringify(data)))
      expect(old).toMatchObject({purgeTime:'0',purgeFlow:'10',partVentTime:'4'})
      const r=analyzeHelium(old).result!
      expect(r.cycle).toBeCloseTo(31.41)
      expect(r.stages[8].duration).toBe(0)
      expect(r.stages[10].duration).toBe(4)
      expect(overview({study:old,result:r}).find(([k])=>k==='清扫耗氮')?.[1]).toBe('0')
    }
    expect(restorePlan({...s,purgeTime:'3',purgeFlow:'15',partVentTime:'3.5'})).toMatchObject({purgeTime:'3',purgeFlow:'15',partVentTime:'3.5'})
  })
  it('表压、绝压和漏率切换后仍按同一输入计算',()=>{
    const s = {...newPlan(true),fillUnit:'MPa 表压',pressureUnit:'Pa',leakUnit:'sccm'}
    expect(converted(s,s.targetPressure,'pressure')).toBe('10')
    expect(+converted(s,s.fillPressure,'fill')).toBeCloseTo(.198675,6)
    for(const [unit,value] of [['fill',s.fillPressure],['pressure',s.startPressure],['leak',s.limit]]){
      expect(+converted(s,converted(s,value,unit),unit,true)).toBeCloseTo(+value,11)
    }
  })
  it('多组装机参考值仅在所有组都有依据时求和',()=>{
    const s=newPlan(true)
    expect(installedPower(s)).toBe('')
    const g={...newPumpGroup(),sv:'SV 300 B',wau:'WAU 1001'}
    s.pumpGroups=[g,{...g,wau:'WAU 2001'}]
    expect(installedPower(s)).toBe('22.5')
    s.pumpGroups[1].sv='自定义'
    expect(installedPower(s)).toBe('')
  })
  it('旧记录的单组直连保留原管道和泵组，旧多组沿用共用主管，参数互不引用',()=>{
    const {mainConnection,pumpGroups,...fields}=newPlan(true)
    const old={...fields,...previousSingleBox,...pumpGroups[0],revision:1,sv:'SV 300 B',wau:'WAU 1001',svSpeed:'240',wauSpeed:'1000',
      mainPipe:'ISO100',mainDiameter:'100',testPipe:'KF40',testDiameter:'40',forePipe:'KF25',foreDiameter:'25',groups:'1'}
    const single=restorePlan(old)
    expect(single.mainConnection).toBe(mainConnection)
    expect(single.pumpGroups[0].mainDiameter).toBe('100')
    expect(analyzeHelium(single).result!.pumpTime).toBeCloseTo(3.19,2)
    expect(analyzeHelium(single).result!.t95).toBeCloseTo(26.27,2)
    const study=restorePlan({...old,groups:'2'})
    expect(study.mainConnection).toBe('共用主抽阀')
    expect(study.pumpGroups[0].mainLength).toBe('0')
    expect(study.mainLength).toBe('1')
    expect(study).not.toHaveProperty('groups')
    expect(study).not.toHaveProperty('sv')
    expect(pumps(study)).toBe('WAU 1001 + SV 300 B × 2')
    const result=analyzeHelium(study).result!
    expect(result.freeVolume).toBeCloseTo(40+Math.PI*2.5)
    expect(result.pumpTime).toBeLessThan(3.19)
    study.pumpGroups[0].svSpeed='333'
    expect(study.pumpGroups[1].svSpeed).toBe('240')
    expect(old.svSpeed).toBe('240')
    expect(()=>restorePlan({...old,groups:'2.5'})).toThrow()
    expect(()=>restorePlan({...old,groups:'50000'})).toThrow()
    expect(()=>restorePlan({...study,revision:3})).toThrow()
  })
  it('复制、记录回读、对比基线与各组支管独立',()=>{
    const original=newPlan(true)
    const study=clonePlan(original)
    study.pumpGroups.push(newPumpGroup())
    const g=study.pumpGroups[1]
    g.sv='SV 300 B'
    g.wau='无'
    applyPumpPreset(g,'sv')
    applyPumpPreset(g,'wau')
    expect(g.svSpeed).toBe('240')
    const lines=pipeRows(study)
    expect(lines.map(r=>r.name)).toEqual(['主抽 1','主抽 2','检漏','前级'])
    lines[1].size='ISO160'
    lines[1].fields[1].value='4'
    expect(g.mainDiameter).toBe('160')
    expect(g.mainLength).toBe('4')
    expect(study.pumpGroups[0].mainDiameter).toBe('63')
    expect(original.pumpGroups).toEqual([newPumpGroup()])
    const saved=restorePlan(JSON.parse(JSON.stringify(study)))
    expect(saved).toEqual(study)
    study.mainConnection='共用主抽阀'
    const changed=pipeRows(study)
    expect(changed[0].name).toBe('公共主管')
    changed[0].size='ISO200'
    expect(study.mainDiameter).toBe('200')
    expect(study.pumpGroups[0].mainDiameter).toBe('63')
    const result=analyzeHelium(study).result!
    expect(overview({study,result}).find(([k])=>k==='主抽支管')![1]).toContain('ISO160 / Ø160 × 4 m')
    expect(overview({study,result}).find(([k])=>k==='主抽泵组')![1]).toContain('第 2 组 · SV 300 B')
    expect(saved.mainConnection).toBe('分别接箱')
    expect(saved.mainDiameter).toBe('63')
  })
  it('串行预抽保持箱压，切换时序不改变主抽时长',()=>{
    const s=newPlan(true)
    const a=analyzeHelium(s).result!,b=analyzeHelium({...s,sequence:'先抽工件'}).result!
    expect(b.stages[2].start).toBe(b.stages[1].end)
    expect(b.pumpTime).toBeCloseTo(a.pumpTime,8)
    expect(b.cycle-a.cycle).toBeCloseTo(Math.min(a.pumpTime,a.stages[1].duration))
    const f=sampleAt(b,+s.loadTime+1)
    expect(f).toMatchObject({pressure:+s.startPressure,partVacuum:true,main:false})
    expect(b.samples.every((sample,i,all)=>!i||sample.time>=all[i-1].time)).toBe(true)
  })
  it('未接入仪器时不输出整机检出承诺',()=>{
    const study={...newPlan(true),targetPressure:'10'}
    const result=analyzeHelium(study).result!
    expect(result.compatible).toBe(false)
    expect(overview({study,result}).find(([key])=>key==='估算检出下限')?.[1]).toBe('—')
  })
  it('无模拟漏孔仍能显示工艺上限的响应曲线',()=>{
    const r=analyzeHelium({...newPlan(true),leak:'0'}).result!
    const sample=sampleAt(r,r.stages[6].start+5)
    expect(sample.signal).toBe(0)
    expect(sample.thresholdSignal).toBeGreaterThan(0)
    expect(r.verdict).toBe('低于检出下限')
  })
  it('使用报告日期与清理过的项目、产品和方案名',()=>{
    expect(calculatorPdfTitle('helium',{project:'P/01',detail:'试验:1',product:'壳体',date:'2026-12-17'}))
      .toBe('P-01_氦检分析_壳体_试验-1_2026-12-17')
  })
})
