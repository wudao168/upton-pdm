import { describe, expect, it } from 'vitest'
import { previousSingleBox } from './heliumFixtures'
import {
  analyzeHelium, applyHeliumPreset, detectorModels, detectorModes, newHelium, sampleAt,
  backingModels, holdingModels, isTwoStagePump, partModels, svModels,
  applyPumpPreset, newPumpGroup, maxPumpGroups, type HeliumStudy, type PumpGroup,
} from '../src/designTools/helium'

const input=(edit:Partial<HeliumStudy>={})=>({...newHelium(true),...edit})
const group=(change:Partial<PumpGroup>={})=>({...newPumpGroup(),...change})
function analyze(edit:Partial<HeliumStudy>={}){
  const r=analyzeHelium(input(edit))
  expect(r.error).toBe('')
  return r.result!
}

describe('双级旋片泵共用预设',()=>{
  const data=[['D8C','8.11'],['D16C','17.01'],['D30C','32.24'],['D40L','42'],['D63L','60']]
  it('主抽、前级、维持和工件预抽的双级选项顺序一致，原有特殊选项保留',()=>{
    for(const models of [svModels,backingModels,holdingModels,partModels]){
      expect(models.filter(isTwoStagePump)).toEqual(data.map(([name])=>name))
      expect(models.at(-1)).toBe('自定义')
      expect(new Set(models).size).toBe(models.length)
    }
    expect(svModels).toContain('SV 220 B')
    expect(partModels).toContain('SV 220 B')
    expect(holdingModels[0]).toBe('无')
    expect(partModels[0]).toBe('手动时长')
  })
  it.each(data)('%s 各入口按 50 Hz 带出参数并允许独立调整', (model,speed)=>{
    const g=group({sv:model,wau:'无'})
    const s=input({pumpGroups:[g,group()],backing:model,holding:model,partPump:model})
    applyPumpPreset(g,'sv')
    for(const key of ['backing','holding','partPump'] as const)applyHeliumPreset(s,key)
    expect(g).toMatchObject({svSpeed:speed,svUltimate:'0.003'})
    expect(s).toMatchObject({backingSpeed:speed,holdingSpeed:speed,partSpeed:speed,backingUltimate:'0.003',holdingUltimate:'0.003'})
    expect(s.pumpGroups[1]).toEqual(newPumpGroup())
    const r=analyze(s)
    expect(r.branches[0].speed).toBeGreaterThan(0)
    g.svSpeed=String(+speed/2)
    s.partSpeed=String(+speed/2)
    const changed=analyze(s)
    expect(changed.pumpTime).toBeGreaterThan(r.pumpTime)
    expect(changed.stages[1].duration).toBeCloseTo(2*r.stages[1].duration)
    expect(s.holdingSpeed).toBe(speed)
    s.holding='无'
    applyHeliumPreset(s,'holding')
    expect(s.holdingSpeed).toBe('0')
    expect(s.holdingUltimate).toBe('0')
    expect(s.backingSpeed).toBe(speed)
  })
})

describe('主抽泵组和管路',()=>{
  it('新方案使用独立数组、默认支管和两个 KF16 接口',()=>{
    const s=input()
    expect(s).toMatchObject({revision:2,mainConnection:'分别接箱',mainPipe:'ISO63',testPipe:'KF16',forePipe:'KF16'})
    expect(s.pumpGroups).toEqual([group()])
    const g=s.pumpGroups[0]
    expect(g).toMatchObject({sv:'SV 220 B',svSpeed:'180',wau:'WAU 501',wauSpeed:'505',mainPipe:'ISO63'})
    g.sv='SV 300 B'
    applyPumpPreset(g,'sv')
    g.wau='WAU 1001'
    applyPumpPreset(g,'wau')
    g.mainPipe='ISO100'
    applyPumpPreset(g,'mainPipe')
    expect(g).toMatchObject({svSpeed:'240',wauSpeed:'1000',mainDiameter:'100'})
    expect(input().pumpGroups[0]).toEqual(group())
    expect(s.mainDiameter).toBe('63')
  })
  it('分别接箱每条支路独立折算，数值与各自单独运行一致',()=>{
    const a=group(),b=group({mainDiameter:'25',mainLength:'2',wau:'无',wauSpeed:'',maxDelta:''})
    const one=analyze(),two=analyze({pumpGroups:[b]})
    const both=analyze({pumpGroups:[a,b],mainDiameter:'',mainLength:'-1'})
    expect(both.effectiveSpeed).toBeCloseTo(one.effectiveSpeed+two.effectiveSpeed,7)
    expect(both.conductance).toBeCloseTo(one.conductance+two.conductance,7)
    expect(both.freeVolume).toBeCloseTo(one.freeVolume+two.freeVolume-80)
    expect(both.branches).toEqual([one.branches[0],two.branches[0]])
    expect(two.stages[2].duration).toBe(two.pumpTime)
    expect(two.stages[3].duration).toBe(0)
    expect(two.samples.some(f=>f.roots||f.bypass)).toBe(false)
    expect(two.pumpTime).toBeGreaterThan(one.pumpTime)
    const narrow=analyze({pumpGroups:[group({mainDiameter:'25'})]})
    expect(narrow.lossPercent).toBeGreaterThan(one.lossPercent)
  })
  it('两组共用主抽阀，空支路复现旧版同泵并联，不额外累加管损与容积',()=>{
    const g=group({mainLength:'0',mainBends:'0',mainExtra:'0'})
    const s={...previousSingleBox,mainConnection:'共用主抽阀',pumpGroups:[g,g]}
    const together=analyze(s)
    expect(together.pumpTime).toBeCloseTo(3.22650383,6)
    expect(together.effectiveSpeed).toBeCloseTo(48.067451,5)
    expect(together.freeVolume).toBeCloseTo(analyze(previousSingleBox).freeVolume)
    const limited=analyze({...s,mainDiameter:'25'})
    expect(limited.effectiveSpeed).toBeLessThan(together.effectiveSpeed)
    expect(limited.lossPercent).toBeGreaterThan(together.lossPercent)
    const longer=analyze({...s,pumpGroups:[g,group({mainLength:'3'})]})
    expect(longer.freeVolume).toBeCloseTo(together.freeVolume+3*Math.PI*0.99225)
    expect(longer.branches[1].speed).toBeLessThan(longer.branches[0].speed)
  })
  it.each(['分别接箱','共用主抽阀'])('%s 异构泵组管路和旁通状态独立，逐帧贡献守恒',mainConnection=>{
    const groups=[group(), group({wau:'无',mainDiameter:'25'}), group({curve:'0.01,90\n0.1,150\n10,300\n1200,150'})]
    const r=analyze({mainConnection,pumpGroups:groups})
    const active=r.samples.filter(f=>f.main)
    expect(active[0].branches.map(b=>b.bypass)).toEqual([true,false,true])
    expect(active.some(f=>f.bypass && f.branches.some(b=>!b.bypass))).toBe(true)
    expect(r.branches.some(b=>b.bypass)).toBe(false)
    expect(r.branches.every(b=>b.speed>=0 && b.speed<=b.pumpSpeed)).toBe(true)
    // 共用阀时汇流点可能低于单独旋片泵的极限压力，按止回隔离、不再贡献抽速。
    if(mainConnection==='共用主抽阀') expect(r.branches[1].speed).toBe(0)
    expect(r.samples.every(f=>f.branches.length===3)).toBe(true)
    const frames=[...active, sampleAt(r,3.12), sampleAt(r,3.77)]
    expect(frames.every(f=>Math.abs(f.branches.reduce((a,b)=>a+b.speed,0)-f.speed)<1e-8)).toBe(true)
    const reverse=analyze({mainConnection,pumpGroups:[...groups].reverse()})
    expect(reverse.pumpTime).toBeCloseTo(r.pumpTime,6)
    expect(reverse.branches[2].speed).toBeCloseTo(r.branches[0].speed,6)
  })
  it('用户曲线仅覆盖对应单组，恒抽速和解析解一致，禁止低压外推',()=>{
    const g=group({curve:'1100,36\n0.001，36',mainLength:'0',mainExtra:'0',mainDiameter:'500',mainBends:'0'})
    const r=analyze({pumpGroups:[g],gasLoad:'0'})
    expect(r.pumpTime).toBeCloseTo(r.freeVolume*Math.log(1013.25/.1)/10,1)
    expect(analyze({pumpGroups:[{...g,svSpeed:'200'}],gasLoad:'0'}).pumpTime).toBe(r.pumpTime)
    const cutoff=group({curve:'1,36\n1100,36'})
    expect(analyze({pumpGroups:[cutoff]}).reached).toBe(false)
    const mixed=analyze({pumpGroups:[cutoff,group()]})
    expect(mixed.branches[0].speed).toBe(0)
    expect(mixed.branches[1].speed).toBeGreaterThan(0)
  })
  it('最多 100 组，空数组、超限和单组错误均返回中文提示',()=>{
    const groups=Array.from({length:maxPumpGroups},()=>group())
    expect(analyze({pumpGroups:groups}).branches).toHaveLength(100)
    expect(analyzeHelium(input({pumpGroups:[...groups,group()]})).error).toContain('100')
    for(const invalid of [{mainLength:'-1'},{curve:'1,200\n1,300'},{curve:'invalid'},{maxDelta:''}]){
      expect(analyzeHelium(input({pumpGroups:[group(),group(invalid)]})).error).toContain('第 2 组')
    }
  })
})

describe('单箱真空氦检',()=>{
  it('当前预设按 SV 40 B 并行预抽，箱体、时序和节拍与现场方案一致',()=>{
    const s=input()
    expect(s).toMatchObject({
      shape:'矩形',length:'600',width:'500',height:'300',occupied:'10',quantity:'1',partVolume:'5',
      partPump:'SV 40 B',partSpeed:'38.5',partTarget:'10',sequence:'并行预抽',stabilizeTime:'3',
      recoverPump:'手动时长',recoverTime:'5',measureTime:'10',purgeTime:'2',
    })
    const r=analyze()
    expect(r.volume).toBe(90)
    expect(r.freeVolume).toBeCloseTo(83.12)
    expect(r.stages[1].duration).toBeCloseTo(2.18)
    expect(r.stages[4].duration).toBe(3)
    expect(r.stages[7].duration).toBe(5)
    expect(r.t95).toBeCloseTo(117.43)
    expect(r.pumpTime).toBeCloseTo(10.43)
    expect(r.cycle).toBeCloseTo(40.43)
    expect(r.verdict).toBe('响应需复核')
  })
  it('旧版手动预抽并行，时序、气路与抽速一致',()=>{
    const r=analyze(previousSingleBox)
    expect(r.volume).toBe(60)
    expect(r.freeVolume).toBeCloseTo(40+Math.PI*0.99225)
    expect(r.verdict).toBe('响应需复核')
    expect(r.t95).toBeCloseTo(58.94)
    expect(r.pumpTime).toBeCloseTo(5.41)
    expect(r.cycle).toBeCloseTo(31.41)
    expect(r.stages[6].duration).toBeCloseTo(10)
    expect(newHelium().measureTime).toBe('10')
    const previous=analyze({...previousSingleBox,measureTime:'30',purgeTime:'0'})
    expect(previous.cycle).toBeCloseTo(49.41)
    expect(previous.t95).toBe(r.t95)
    expect(previous.signal).toBeGreaterThan(r.signal)
    expect(r.stages).toHaveLength(12)
    expect(r.stages[1].start).toBe(r.stages[2].start)
    expect(r.stages[4].start).toBeCloseTo(3+Math.max(3,r.pumpTime))
    expect(r.stages.at(-1)!.end).toBe(r.cycle)
    expect(r.samples.every((f,i,frames)=>i===0 || f.time>=frames[i-1].time)).toBe(true)
    expect(r.samples.every(f=>Object.values(f).every(v=>Array.isArray(v)||typeof v==='boolean'||Number.isFinite(v)))).toBe(true)
    expect(sampleAt(r,-1).time).toBe(0)
    expect(sampleAt(r,r.cycle+100).pressure).toBe(1013.25)
    expect(sampleAt(r,3.1)).toMatchObject({partVacuum:true,roots:true,main:true,bypass:true})
    expect(sampleAt(r,r.stages[3].start+0.1)).toMatchObject({main:true,bypass:false})
    const detecting=sampleAt(r,r.stages[6].end-1e-7)
    expect(detecting).toMatchObject({main:false,detector:true,partPressure:3000})
    expect(detecting.heliumPercent).toBeCloseTo(100*(1-10/3000))
    expect(detecting.signal/r.signal).toBeCloseTo(1,6)
    expect(sampleAt(r,r.stages[7].start+1).recovering).toBe(true)
    const slower=analyze({...previousSingleBox,partTime:'12'})
    expect(slower.stages[4].start).toBe(15)
    expect(sampleAt(slower,14).partVacuum).toBe(true)
  })
  it('圆柱按内径与内高，直接输入忽略不用的尺寸',()=>{
    const cylinder=analyze({shape:'圆柱',diameter:'400',height:'500',length:''})
    expect(cylinder.volume).toBeCloseTo(20*Math.PI)
    expect(analyze({shape:'直接输入',height:''}).pumpTime).toBeCloseTo(analyze().pumpTime)
  })
  it('超时、入口超压或前级压力超限时不接入仪器，不判为可检出',()=>{
    for(const edit of [{timeout:'0.1'},{targetPressure:'0.001'},{gasLoad:'200'},{maxInlet:'0.01'},{maxFore:'0.02'}]){
      const r=analyze(edit)
      expect(r.samples.some(f=>f.detector)).toBe(false)
      expect(r.detectable).toBe(false)
      expect(r.signal).toBe(0)
      expect(r.consumption).toBe(0)
    }
    const gross=analyze({leak:'100'})
    expect(gross.compatible).toBe(false)
    expect(gross.warnings.join()).toContain('大漏')
    for(const r of [gross,analyze({timeout:'0.1'}),analyze({maxInlet:'0.01'})]){
      expect(r.samples.some(f=>f.purging||f.partVenting||f.venting)).toBe(false)
      expect(r.nitrogenLitres).toBe(0)
      expect(r.afterRecovery).toBeNull()
    }
  })
  it('维持泵箱侧分流缩短响应、减弱信号，前级保压不分流',()=>{
    const s=input({holding:'D16C'})
    applyHeliumPreset(s,'holding')
    const base=analyze(),parallel=analyze(s),fore=analyze({...s,connection:'前级保压'})
    expect(parallel.split).toBeLessThan(1)
    expect(parallel.t95).toBeLessThan(base.t95)
    expect(parallel.signal).toBeLessThan(base.signal)
    expect(fore.split).toBe(1)
    expect(fore.forePressure).toBeLessThan(base.forePressure)
    expect(fore.signal).toBe(base.signal)
  })
  it('氦浓度、噪声和窗口影响整机检出能力，模拟漏孔超差单独判定',()=>{
    const r=analyze()
    const diluted=analyze({concentration:'10'})
    expect(diluted.detectionLimit/r.detectionLimit).toBeCloseTo(10)
    expect(diluted.netConsumption/r.netConsumption).toBeCloseTo(0.1)
    expect(analyze({noise:'1e-4'}).detectable).toBe(false)
    expect(analyze({background:'0.001'}).warnings.join()).toContain('本底')
    expect(analyze({leak:'1e-5'}).verdict).toBe('模拟超漏')
    expect(analyze({measureTime:'1'}).signal).toBeLessThan(r.signal)
    expect(analyze({leak:'0'}).signal).toBe(0)
  })
  it('按总工件容积算预抽和回收时间，每件耗氦扣除回收量',()=>{
    const s=input({partPump:'D16C',recoverPump:'自定义',recovery:'75'})
    applyHeliumPreset(s,'partPump')
    const one=analyze(s),two=analyze({...s,quantity:'2'})
    expect(one.consumption).toBeCloseTo(5*2990/1013.25)
    expect(one.netConsumption).toBeCloseTo(one.consumption/4)
    expect(two.netConsumption).toBe(one.netConsumption)
    expect(two.stages[1].duration).toBeCloseTo(2*one.stages[1].duration)
    expect(two.stages[7].duration).toBeCloseTo(2*one.stages[7].duration)
  })
  it('仪器转速与各模式分别取数，粗检按前级泵，管道可手工修改',()=>{
    const s=input()
    for(const detector of detectorModels.slice(0,2)){
      s.detector=detector
      applyHeliumPreset(s,'detector')
      for(const mode of detectorModes(s)){
        s.mode=mode
        applyHeliumPreset(s,'mode')
        expect(analyze(s).heEffective).toBeGreaterThan(0)
      }
    }
    s.mode='粗检'
    applyHeliumPreset(s,'mode')
    expect(analyze({...s,backingSpeed:'2'}).heEffective).toBeLessThan(analyze(s).heEffective)
    s.forePipe='KF25'
    applyHeliumPreset(s,'forePipe')
    expect(s.foreDiameter).toBe('25')
    expect(analyze({...s,foreDiameter:'12'}).heEffective).toBeLessThan(analyze(s).heEffective)
  })
  it.each([{occupied:'90'},{targetPressure:'4000'},{quantity:'1.5'},{pumpGroups:[]},{concentration:'0'},{recovery:'101'},
    {leak:'NaN'},{measureTime:'0'},{limit:''}])('错误输入返回中文提示 %o',edit=>{
    const r=analyzeHelium(input(edit))
    expect(r.result).toBeUndefined()
    expect(r.error).toMatch(/[\u4e00-\u9fff]/)
  })
})

describe('检漏后清扫和复压',()=>{
  it.each(['分别接箱','共用主抽阀'])('%s 清扫阶段与主泵同步，检漏支路隔离，不改变测量结果',mainConnection=>{
    const preset={mainConnection,pumpGroups:[group(),group({wau:'无',svSpeed:'40'})]}
    const a=analyze({...preset,purgeTime:'0',purgeFlow:''}),b=analyze({...preset,purgeTime:'3',purgeFlow:'20'})
    const sweep=b.stages[8]
    expect(sweep.start).toBe(b.stages[7].end)
    expect(sweep.end).toBe(b.stages[9].start)
    expect(b.cycle-a.cycle).toBeCloseTo(3)
    expect(b.nitrogenLitres).toBe(1)
    expect(a.nitrogenLitres).toBe(0)
    expect(a.samples.some(f=>f.purging)).toBe(false)
    expect(b.signal).toBe(a.signal)
    expect(b.t95).toBe(a.t95)
    expect(b.netConsumption).toBe(a.netConsumption)
    const f=sampleAt(b,sweep.start+1)
    expect(f).toMatchObject({main:true,purging:true,detector:false,venting:false,partVenting:false,charging:false,recovering:false})
    expect(f.partPressure).toBeCloseTo(608)
    expect(f.pressure).toBeGreaterThan(sampleAt(b,sweep.start).pressure)
    expect(f.branches[0].speed+f.branches[1].speed).toBeCloseTo(f.speed)
    expect(sampleAt(b,sweep.end)).toMatchObject({purging:false,main:false,venting:true,partVenting:true})
    expect(sampleAt(b,sweep.end).pressure).toBeCloseTo(sampleAt(b,sweep.end-1e-6).pressure,4)
    expect(b.samples.every((f,i,all)=>!i||f.time>=all[i-1].time)).toBe(true)
  })
  it.each([[1,4],[4,1],[2,2],[0,2],[2,0],[0,0]])('箱体 %s 秒，负压工件 %s 秒，各自到压后关闭', (box,part)=>{
    const base=analyze()
    const r=analyze({ventTime:String(box),partVentTime:String(part),unloadTime:'0'})
    const t=r.stages[9].start
    expect(r.cycle-t).toBeCloseTo(Math.max(box,part))
    expect(r.cycle-base.cycle).toBeCloseTo(Math.max(box,part)-5)
    expect(r.stages[10].start).toBe(t)
    expect(sampleAt(r,t)).toMatchObject({venting:!!box,partVenting:!!part,purging:false})
    if(part)expect(sampleAt(r,t+part/2).partPressure).toBeCloseTo((608+1013.25)/2)
    expect(sampleAt(r,t+part).partVenting).toBe(false)
    expect(sampleAt(r,t+box).venting).toBe(false)
    expect(sampleAt(r,r.cycle)).toMatchObject({pressure:1013.25,partPressure:1013.25,main:false,partVenting:false,venting:false})
  })
  it('回收后正压或等压时，工件补气阀关闭，且不额外计时',()=>{
    for(const fillPressure of ['3','1.01325']){
      const r=analyze({recovery:'0',fillPressure,partVentTime:'60'})
      expect(r.samples.some(f=>f.partVenting)).toBe(false)
      expect(r.stages[10].duration).toBe(0)
      expect(r.cycle).toBeCloseTo(40.43)
    }
  })
  it('不接受负时间、清扫时流量缺失或清扫超过初始压力',()=>{
    for(const edit of [{purgeTime:'-1'},{partVentTime:'-1'},{purgeFlow:''},{purgeFlow:'0'},{purgeFlow:'1000000'}])
      expect(analyzeHelium(input(edit)).error).toMatch(/清扫|氮气|工件复压/)
  })
})
