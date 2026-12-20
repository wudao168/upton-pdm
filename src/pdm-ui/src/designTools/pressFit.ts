import { createClientUuid } from '../clientId'
import limits from '../../../Pdm.Application/PressFitLimits.json'

export const pressFitApi = '/api/design-tools/press-fit'
export const modes = { diameters: '按轴孔直径', direct: '直接填过盈量', limits: '轴孔上下偏差', iso: '标准配合' }
export const fits = ['n6', 'p6', 'r6', 's6'] as const
// 牌号、状态、屈服强度 MPa、弹性模量 GPa、泊松比、适用条件。每类首项为默认值。
type Preset = readonly [grade:string, temper:string, strength:string, e:string, nu:string, note?:string]
// GB/T 24595-2025 表 3 钢棒试样。弹性参数沿用钢类近似值。
const steels = [
  ['45','正火','355','210','0.30'],
  ['45','调质','355','210','0.30','标准下限'],
  ['40Cr','调质','785','210','0.30'],
  ['35CrMo','调质','835','210','0.30'],
  ['42CrMo','调质','930','210','0.30'],
  ['AISI 4140','退火','415','205','0.29','Ø25'],
  ['AISI 4140','正火','655','205','0.29','Ø25'],
  ['AISI 4140','调质（540℃ 回火）','986','205','0.29','Ø25'],
] as const
// 4140、316L、铝合金状态参考 MatWeb / ASM 对应牌号与状态的数据表。
// MatWeb 牌号数据表，塑料采用短时拉伸屈服值。
const plastics = {
  '聚甲醛 POM': [['Delrin 500P BK602','注塑','71','3.1','0.37']],
  '尼龙 PA66': [['Zytel 101F BKB009','注塑干态','82','3.1','0.37']],
} as const
export const materials = {
  ...plastics,
  '压铸铝合金': [['A380.0','F（压铸态）','159','71','0.33','典型值']],
  '钢': [['S235JR','热轧','235','210','0.30','≤16 mm'],...steels],
  '不锈钢': [['304','退火','205','193','0.30','板材'],['316L','退火','205','193','0.30','棒材']],
  '铝合金': [
    ['6061','T6','276','70','0.33','典型值'],['6061','T4','145','68.9','0.33','典型值'],
    ['6061','O（退火）','55.2','68.9','0.33','典型值'],['7075','T6','503','71.7','0.33','典型值'],
    ['7075','T73','435','71.7','0.33','典型值'],
  ],
  '黄铜': [['C26000','OS050','105','100','0.34']],
  '青铜': [['C93200','铸态','95','110','0.34']],
  '钛合金': [['Ti-6Al-4V','退火','827','110','0.34','棒材']],
  '铸钢': [['ASTM A27 65-35','标准供货','240','210','0.30']],
  '结构钢': [['S355JR','正火交货 +N','355','210','0.30','5～16 mm'],...steels],
  '优质结构钢': [['S45C','正火','343','210','0.30'],...steels],
  '灰铸铁 HT250': [['HT250','铸态','165','115','0.25','Rp0.1 下限']],
} as const satisfies Record<string,readonly Preset[]>
type MaterialSide = 'shaft' | 'hub'
type MaterialFields = Record<`${MaterialSide}${'Material'|'Grade'|'Temper'|'Yield'|'YieldBasis'|'E'|'Nu'}`, string>
function presets(name:string): readonly Preset[] {
  return Object.hasOwn(materials,name) ? materials[name as keyof typeof materials] : []
}
export function materialOptions(s:MaterialFields,side:MaterialSide,field:'Grade'|'Temper') {
  const rows = presets(s[`${side}Material`])
  return field==='Grade' ? [...new Set(rows.map(r=>r[0]))]
    : rows.filter(r=>r[0]===s[`${side}Grade`]).map(r=>r[1])
}
export function selectedPreset(s:MaterialFields,side:MaterialSide) {
  return presets(s[`${side}Material`]).find(r=>r[0]===s[`${side}Grade`] && r[1]===s[`${side}Temper`])
}
export function applyYield(s:MaterialFields, side:MaterialSide) {
  const p = selectedPreset(s,side)
  s[`${side}Yield`] = p?.[2] ?? ''
  s[`${side}YieldBasis`] = p ? [p[0],p[1],p[5]].filter(Boolean).join(' ') : ''
}
export function applyMaterial(s: MaterialFields & FrictionSettings, side:MaterialSide, field:'Material'|'Grade'|'Temper'='Material') {
  if(field==='Material') s[`${side}Grade`] = materialOptions(s,side,'Grade')[0] ?? ''
  if(field!=='Temper') s[`${side}Temper`] = materialOptions(s,side,'Temper')[0] ?? ''
  const p = selectedPreset(s,side)
  s[`${side}E`] = p?.[3] ?? ''
  s[`${side}Nu`] = p?.[4] ?? ''
  applyYield(s,side)
  updateFriction(s)
}
export const frictionReference = 'GB 50231-2009 表 G.0.1-1'
const lubricationClasses = new Map([
  ['未指定', ''], ['轻油润滑', '有润滑'], ['干装', '无润滑'], ['涂脂', '有润滑'],
  ['有润滑', '有润滑'], ['无润滑', '无润滑'],
])
export const lubricationOptions = [...lubricationClasses.keys()]
type FrictionInputs = { shaftMaterial: string; hubMaterial: string; lube: string }
type FrictionRange = readonly [number, number]
// 纵向压入配合的材料对、无润滑和有润滑区间。单值按零浮动处理。
const frictionTable: readonly [string, string, FrictionRange, FrictionRange][] = [
  ['钢','钢',          [0.07,0.16], [0.05,0.13]],
  ['钢','铸钢',        [0.11,0.11], [0.07,0.07]],
  ['钢','结构钢',      [0.10,0.10], [0.08,0.08]],
  ['钢','优质结构钢',  [0.11,0.11], [0.07,0.07]],
  ['钢','青铜',        [0.15,0.20], [0.03,0.06]],
  ['钢','铸铁',        [0.12,0.15], [0.05,0.10]],
  ['铸铁','铸铁',      [0.15,0.25], [0.05,0.10]],
]
function frictionMaterial(name: string) {
  const material = name.trim()
  if (material === '压铸铝合金') return '铝合金'
  return material === '灰铸铁 HT250' ? '铸铁' : material
}
export function recommendFriction(s: FrictionInputs) {
  const category = lubricationClasses.get(s.lube.trim())
  if (!category) return
  const shaft = frictionMaterial(s.shaftMaterial), hub = frictionMaterial(s.hubMaterial)
  const row = frictionTable.find(([a,b]) => (a===shaft && b===hub) || (a===hub && b===shaft))
  const dry = category === '无润滑'
  let source = frictionReference
  let range: FrictionRange
  if (Object.hasOwn(plastics,shaft) || Object.hasOwn(plastics,hub)) {
    // POKETONE 技术手册表 3.4.2，0.4 MPa、0.12 m/s 的滑动试验，仅作试算。
    if (!dry) return
    const pair = [shaft,hub]
    const pom = pair.includes('聚甲醛 POM')
    const steel = pair.some(m=>['钢','结构钢','优质结构钢'].includes(m))
    if (!steel && shaft !== hub) return
    const mu = steel ? (pom ? 0.17 : 0.39) : (pom ? 0.29 : 0.35)
    range = [mu,mu]
    source = 'POKETONE 表 3.4.2 滑动试验初估' + (pom ? '（借用 POM-C）' : '')
  } else if (row) {
    range = dry ? row[2] : row[3]
  } else if (['钢','结构钢','优质结构钢','铸钢'].includes(shaft) && hub === '铝合金') {
    // MITCalc, Force couplings of shafts with hubs, longitudinal press, steel shaft.
    range = dry ? [0.05,0.09] : [0.04,0.06]
    source = 'MITCalc 钢轴与铝合金套初估' + (s.lube.trim()==='轻油润滑' ? '（借用涂脂数据）' : '')
  } else {
    if (!Object.hasOwn(materials,s.shaftMaterial.trim()) || !Object.hasOwn(materials,s.hubMaterial.trim())) return
    // The pooled range is for sensitivity analysis only, not a specific material property.
    const ranges = frictionTable.map(item => dry ? item[2] : item[3])
    range = [Math.min(...ranges.map(r=>r[0])), Math.max(...ranges.map(r=>r[1]))]
    source = '通用试算，取 GB 表各组合总范围，缺少该材料对数据'
  }
  const [min,max] = range
  return { friction: short((min+max)/2), frictionSpread: short((max-min)/2), source, estimated: !row,
    range: min === max ? short(min) : short(min)+'～'+short(max), category }
}
type FrictionSettings = FrictionInputs & {
  friction: string; frictionSpread: string; frictionMode: 'auto' | 'manual' | 'saved'
}
// Only run on a new study, a user change of material/lubrication, or an explicit reset.
// Merely opening a report must never replace the recorded coefficient.
export function updateFriction(s: FrictionSettings, restore = false) {
  if (!restore && s.frictionMode !== 'auto') return
  const reference = recommendFriction(s)
  s.frictionMode = 'auto'
  s.friction = reference?.friction ?? ''
  s.frictionSpread = reference?.frictionSpread ?? '0'
}
export const conditions = ['低值', '典型', '高值']
export const assumptions = '常温同轴圆柱冷压，按线弹性和恒定动摩擦估算。未计入粗糙度压平、倒角、偏心、塑性变形及碰底冲击，量产限值需试装验证。'
export function newPressFit(example = false) {
  const today = new Date()
  const study = {
    id: createClientUuid(), revision: 1, date: new Date(+today - today.getTimezoneOffset() * 60000).toISOString().slice(0,10),
    projectId: '', project: '', projectName: '', customer: '', product: '', item: example ? '示例 · 钢定位销压入压铸铝合金' : '方案1',
    company: '', tester: '', mode: 'diameters' as keyof typeof modes, fit: 'p6' as typeof fits[number],
    outer: example ? '20.020' : '', bore: example ? '20.000' : '', diameter: example ? '20' : '', delta: example ? '20' : '',
    inner: '0', hub: example ? '40' : '', length: example ? '20' : '', spread: '0',
    shaftLow: example ? '20' : '', shaftHigh: example ? '20' : '', holeLow: '0', holeHigh: example ? '0' : '',
    shaftMaterial: '钢', hubMaterial: '压铸铝合金', shaftGrade: '40Cr', hubGrade: '', shaftTemper: '', hubTemper: '',
    shaftE: '', hubE: '', shaftNu: '', hubNu: '',
    shaftYield: '', hubYield: '', shaftYieldBasis: '', hubYieldBasis: '', friction: '', frictionSpread: '0', frictionMode: 'auto' as FrictionSettings['frictionMode'],
    limit: example ? '20' : '', lube: '干装',
  }
  applyMaterial(study,'shaft','Grade')
  applyMaterial(study,'hub')
  return study
}
export type PressFit = ReturnType<typeof newPressFit>
export type NumericKey = Exclude<keyof PressFit, 'revision' | 'mode' | 'fit' | 'frictionMode'>
export type Deviations = { shaftLow: number; shaftHigh: number; holeLow: number; holeHigh: number }
export function fmt(n?: number, digits = 2): string {
  if (n === undefined || !Number.isFinite(n)) return '—'
  return n !== 0 && (Math.abs(n) >= 1e6 || Math.abs(n) < Math.pow(10,-digits)) ? n.toExponential(2) : n.toFixed(digits)
}
export function short(n: number) { return Number.isFinite(n) ? String(+n.toFixed(6)) : '—' }
function read(text: string) {
  const s = text.trim()
  return /^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?$/i.test(s) && Math.abs(+s) <= 1e9 ? +s : NaN
}

// ISO 286-2, 3 < d ≤ 250 mm. Table rows are inclusive upper endpoints, deviations in µm.
export function standardFit(d: number, fit: PressFit['fit']): Deviations | undefined {
  const band = d > 3 && limits.find(row => d <= row.max)
  if (!band || !fits.includes(fit)) return
  return { holeLow: 0, holeHigh: band.H7, shaftLow: band[fit], shaftHigh: band[fit] + band.IT6 }
}

export function dimensions(s: PressFit) {
  const d = read(s.mode === 'diameters' ? s.bore : s.diameter)
  const D = read(s.hub), inner = read(s.inner), length = read(s.length)
  if (!(d > 0)) throw new Error('请输入有效的配合直径或套内径。')
  let offsets: Deviations
  if (s.mode === 'iso') {
    const row = standardFit(d, s.fit)
    if (!row) throw new Error('标准配合适用于大于 3 至 250 mm 的直径，其他尺寸请手动填写偏差。')
    offsets = row
  } else if (s.mode === 'limits') {
    offsets = { shaftLow: read(s.shaftLow), shaftHigh: read(s.shaftHigh), holeLow: read(s.holeLow), holeHigh: read(s.holeHigh) }
  } else {
    const delta = s.mode === 'direct' ? read(s.delta) : +((read(s.outer) - d) * 1000).toFixed(8)
    const spread = read(s.spread)
    if (!Number.isFinite(delta) || !(spread >= 0)) throw new Error('请填写轴外径或直径过盈量，过盈量浮动应为非负数。')
    offsets = { shaftLow: delta - spread, shaftHigh: delta + spread, holeLow: 0, holeHigh: 0 }
  }
  const { shaftLow, shaftHigh, holeLow, holeHigh } = offsets
  if (!(shaftLow <= shaftHigh && holeLow <= holeHigh)) throw new Error('请填齐轴孔偏差，上偏差不能小于下偏差。')
  if (!(inner >= 0 && inner < d && d < D && d + Math.min(shaftLow,holeLow)/1000 > inner && d + Math.max(shaftHigh,holeHigh)/1000 < D))
    throw new Error('请检查轴内径、套外径和公差极限。各极限尺寸下均须保留正壁厚。')
  if (!(length > 0)) throw new Error('有效压合长度须大于 0。')
  const min = +(shaftLow - holeHigh).toFixed(8), max = +(shaftHigh - holeLow).toFixed(8)
  return { d, D, length, inner, offsets, min, max, delta: (min+max)/2 }
}
export type Geometry = ReturnType<typeof dimensions>
export type PressCase = { label: string; delta: number; mu: number; pressure: number; force: number; shaftStress: number; hubStress: number }
export const atStroke = (row: PressCase, ratio: number) => row.force * Math.min(1, Math.max(0, ratio))

function calculate(s: PressFit) {
  const g = dimensions(s)
  const { d, D, inner, length, min, max, delta } = g
  const shaftE = read(s.shaftE)*1000, hubE = read(s.hubE)*1000, shaftNu = read(s.shaftNu), hubNu = read(s.hubNu)
  if (!(shaftE > 0 && hubE > 0 && shaftNu >= 0 && shaftNu < .5 && hubNu >= 0 && hubNu < .5))
    throw new Error('弹性模量须为正，泊松比请填写 0 至 0.5 之间的数值，不含 0.5。')
  // Lamé plane stress solution. Diameter interference in µm, lengths in mm, moduli and pressure in MPa.
  const hubFactor = (D*D + d*d)/(D*D - d*d)
  const shaftFactor = (d*d + inner*inner)/(d*d - inner*inner)
  const compliance = (hubFactor + hubNu)/hubE + (shaftFactor - shaftNu)/shaftE
  const friction = read(s.friction), spread = read(s.frictionSpread)
  const frictionValid = spread >= 0 && friction > spread
  const cases = [min,delta,max].map((interference,i): PressCase => {
    const pressure = Math.max(0,interference) / (1000 * d * compliance)
    const mu = frictionValid ? friction + (i-1)*spread : NaN
    // Maximum von Mises under radial pressure alone: solid shaft or hollow shaft bore, sleeve bore.
    return { label: conditions[i], delta: interference, mu, pressure, force: mu * Math.PI * d * length * pressure / 1000,
      shaftStress: pressure * (inner === 0 ? 1 : shaftFactor + 1),
      hubStress: pressure * Math.sqrt(hubFactor*hubFactor + hubFactor + 1) }
  })
  const [low, typical, high] = cases
  if (!Number.isFinite(high.hubStress + high.shaftStress) || frictionValid && !Number.isFinite(high.force))
    throw new Error('计算结果超出范围，请核对单位与输入精度。')
  const warnings: string[] = []
  if ([s.shaftMaterial,s.hubMaterial].some(m=>Object.hasOwn(plastics,m.trim())))
    warnings.push('塑料仅作短时压入估算，未考虑温湿度、蠕变和应力松弛。请按实际工况试装，另行验证长期保持力。')
  if ([s.shaftMaterial,s.hubMaterial].includes('灰铸铁 HT250')) warnings.push('灰铸铁的等效应力仅供初筛，请另行校核脆性断裂。')
  let error = frictionValid ? '' : '请填写动摩擦系数和非负浮动值，摩擦系数下限须大于 0。'
  if (max <= 0) warnings.push('全部工况均无正过盈，无法形成压配。')
  else if (min <= 0) warnings.push('最小过盈量不大于零，存在间隙或零过盈的可能。该工况压配阻力按零计。')
  const limit = read(s.limit)
  if (s.limit.trim() && !(limit > 0)) error = '设备参考力须为正数，或留空。'
  if (high.force > limit) warnings.push('高值压入力超过设备参考力，请复核设备能力。')
  for (const [name, strength, stress] of [['轴', s.shaftYield, high.shaftStress], ['套', s.hubYield, high.hubStress]] as const) {
    if (!strength.trim()) continue
    if (!(read(strength) > 0)) error = name + '的屈服强度须为正数，或留空。'
    else if (stress >= read(strength)) warnings.push(name + '的估算等效应力达到或超过屈服强度，线弹性估算可能失效。')
  }
  const check = !s.shaftYield.trim() && !s.hubYield.trim() ? '未校核屈服' : !s.shaftYield.trim() ? '轴未校核屈服'
    : !s.hubYield.trim() ? '套未校核屈服' : s.shaftYieldBasis || s.hubYieldBasis ? '屈服初核含参考值' : '已按输入强度初核'
  const impact = frictionValid && min > 0 ? {
    interference: typical.force * (max - min) / (2 * delta), friction: typical.force * spread / friction,
  } : undefined
  return { g, cases, low, typical, high, check, impact, limit, warnings, error }
}
export type PressResult = ReturnType<typeof calculate>
export function analyzePressFit(s: PressFit): { result?: PressResult; error: string } {
  try {
    const result = calculate(s)
    return {result, error: result.error}
  } catch (e) {
    return {error: e instanceof Error && /[\u3400-\u9fff]/.test(e.message) ? e.message : '请核对压装参数与单位。'}
  }
}
export function describeMode(s: PressFit) {
  return s.mode === 'iso' ? 'ISO 286 · H7/' + s.fit : modes[s.mode]
}
