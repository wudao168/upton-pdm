import { applyHeliumPreset, applyPumpPreset, mainConnections, type PumpGroup, backingModels, connectionOptions, detectorModels, detectorModes, grossMode, holdingModels, partModels, recoverModels, shapes, svModels, wauModels } from './helium'
import { fillUnits, leakUnits, pressureUnits, type Key, type Plan } from './heliumDisplay'

export const pipeFields=[['Diameter','内径 mm'],['Length','管长 m'],['Bends','弯头数'],['Extra','附加 m']] as const
type PipeId='main'|'test'|'fore'|'hold'
type PipeSuffix=typeof pipeFields[number][0]
function line<P extends PipeId>(name:string,id:P,target:Record<`${P}${PipeSuffix|'Pipe'}`,string>,preset:()=>void) {
  return {
    name,
    get size(){return target[`${id}Pipe` as const]},
    set size(value:string){target[`${id}Pipe` as const]=value;preset()},
    fields:pipeFields.map(([suffix,title])=>({
      title,
      get value(){return target[`${id}${suffix}` as const]},
      set value(text:string){target[`${id}${suffix}` as const]=text},
    })),
  }
}
export function pipeRows(s:Plan){
  const rows=s.pumpGroups.map((g,i)=>line('主抽 '+(i+1),'main',g,()=>applyPumpPreset(g,'mainPipe')))
  if(s.mainConnection==='共用主抽阀') rows.unshift(line('公共主管','main',s,()=>applyHeliumPreset(s,'mainPipe')))
  rows.push(line('检漏','test',s,()=>applyHeliumPreset(s,'testPipe')),line('前级','fore',s,()=>applyHeliumPreset(s,'forePipe')))
  if(s.holding!=='无') rows.push(line('维持','hold',s,()=>applyHeliumPreset(s,'holdPipe')))
  return rows
}
export function pumpFields(g:PumpGroup):Field<keyof PumpGroup>[] {
  return [
    ['sv','旋片泵',svModels],['wau','罗茨泵',wauModels],['svName','旋片泵名称','text',g.sv==='自定义'],['wauName','罗茨泵名称','text',g.wau==='自定义'],
    ['svSpeed','旋片抽速','m³/h'],['svUltimate','旋片极限压力','pressure'],
    ['wauSpeed','罗茨抽速','m³/h',g.wau!=='无'],['maxDelta','允许压差','pressure',g.wau!=='无'],
  ]
}
export type Field<K extends string=Key> = [K,string,(string|string[])?,boolean?]
type Section = {title:string; hint?:string; rows:Field[]}
export function sections(s:Plan):Section[] {
  const custom = (value:string)=>['自定义','其他'].includes(value)
  return [
    {title:'真空箱及工件',rows:[
      ['shape','箱体形式',shapes],['quantity','同测件数','件'],
      ['length','内长','mm',s.shape==='矩形'],['width','内宽','mm',s.shape==='矩形'],
      ['diameter','内径','mm',s.shape==='圆柱'],['height','内高','mm',s.shape!=='直接输入'],
      ['chamberVolume','箱体容积','L',s.shape==='直接输入'],['occupied','工件工装总占位','L'],
      ['partVolume','单件内容积','L'],['startPressure','初始绝压','pressure'],['targetPressure','抽空目标','pressure'],
      ['gasLoad','箱体总气载','leak'],['timeout','抽空超时','s'],['targetCycle','目标节拍','s'],
    ]},
    {title:'主抽泵组',rows:[['mainConnection','主抽接法',mainConnections]]},
    {title:'氦质谱检漏仪',rows:[
      ['detector','仪器型号',detectorModels],['mode','检测模式',detectorModes(s)],['detectorName','仪器名称','text',custom(s.detector)],
      ['heSpeed','氦抽速','L/s',!grossMode(s)],['maxInlet','入口压力上限','pressure'],['minLeak','仪器检出下限','leak'],
      ['maxFore','前级压力上限','pressure'],['response','仪器时间常数','s'],
    ],hint:grossMode(s)?'粗检模式的氦抽速按前级有效抽速估算。':'仪器检出下限与整机检出能力不同，按实际端口、转速和标定结果核对。'},
    {title:'仪器前级与维持泵',rows:[
      ['backing','前级泵',backingModels],['backingName','前级泵名称','text',custom(s.backing)],
      ['backingSpeed','前级抽速','m³/h'],['backingUltimate','前级极限压力','pressure'],
      ['holding','维持泵',holdingModels],['connection','维持泵接法',connectionOptions,s.holding!=='无'],['holdingName','维持泵名称','text',custom(s.holding)],
      ['holdingSpeed','维持抽速','m³/h',s.holding!=='无'],['holdingUltimate','维持极限压力','pressure',s.holding!=='无'],
    ]},
    {title:'真空管道与阀件',rows:[],hint:'规格带入近似内径，可按图纸修改。附加长度为三通、阀门、波纹管及过滤器折算的等效直管长度。'},
    {title:'工件预抽、充氦与回收',rows:[
      ['partPump','预抽泵',partModels],['partName','预抽泵名称','text',custom(s.partPump)],
      ['partSpeed','预抽抽速','m³/h',s.partPump!=='手动时长'],['partTime','预抽时间','s',s.partPump==='手动时长'],
      ['partTarget','预抽终压','pressure'],['fillPressure','充氦压力','fill'],['concentration','氦气浓度','%'],
      ['recoverPump','回收方式',recoverModels],['recoverName','回收机名称','text',custom(s.recoverPump)],
      ['recoverSpeed','回收标态流量','m³/h',s.recoverPump!=='手动时长'],['recoverTime','回收时间','s',s.recoverPump==='手动时长'],['recovery','回收率','%'],
    ]},
    {title:'漏率与判定',rows:[
      ['leak','模拟漏孔','leak'],['limit','判定上限','leak'],['background','氦本底','leak'],['noise','本底标准差','leak'],
    ],hint:'漏孔及上限按整箱、当前压力下的纯氦等效漏率填写。判定需用标准漏孔复核。'},
    {title:'工艺时序',rows:[
      ['sequence','抽空顺序',['并行预抽','先抽工件']],['loadTime','关箱装夹','s'],['stabilizeTime','大漏检查及本底','s'],['fillTime','充氦时间','s'],
      ['measureTime','检漏时间','s'],['purgeTime','氮气清扫时间','s'],['purgeFlow','氮气流量','L/min',+s.purgeTime>0],
      ['ventTime','箱体复压','s'],['partVentTime','工件复压时间','s'],['unloadTime','开箱下料','s'],
    ],hint:'并行预抽取较长时间，先抽工件按两段累加。回收后边充氮边主抽，清扫填 0 跳过。随后箱体与负压工件并行复压，取较长时间。'},
    {title:'单位及选型信息',rows:[
      ['pressureUnit','真空压力',pressureUnits],['fillUnit','充氦压力单位',fillUnits],['leakUnit','漏率单位',leakUnits],
      ['power','装机功率','kW'],['cost','设备成本','元'],
    ],hint:'真空侧均为绝压。充氦表压以初始绝压为基准。sccm 按 1013.25 mbar 同温折算。功率与成本选填。'},
  ]
}
