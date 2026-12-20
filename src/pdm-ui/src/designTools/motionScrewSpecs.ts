import type { Product } from './motionCatalog'

// 公称直径、导程、螺纹底径，单位 mm。每个组合只采用一条样本作试算，不能代替具体型号数据。
// https://tech.thk.com/en/products/pdf/en_a15_102.pdf#page=137 (BNT A15-238)
// THK 标准样本 A15-116、A15-118（SBK）及 A15-33（式 9-1～9-3，DN 除以滚珠中心径）。
// https://tech.thk.com/en/products/pdf_download.php?file=E_15_BallScrew.pdf#page=116
// https://tech.thk.com/en/products/pdfs/en_a15_240.pdf (JPF)
// https://www.thomsonlinear.com/en/product/KGS-1610-P3-RH-X-6000.00-X-R-0
// 同系列 KGS-1205-T7-RH-X-3000.00-X-R-0、KGS-1210-P5-RH-X-664.00-X-R-0。
type Sample = { shaft:number; lead:number; root:number; series:string; model?:string; dynamic?:number; dnRpm?:number }
// THK 精密 BNT 无预压，A15-238。多种循环数时只列一个对照型号，动载按 N 存储。
// A15-33 式 (14-3) 取滚珠中心径，不能改用公称直径或套用轧制 BNT 的 DN 值。
// https://tech.thk.com/en/products/pdf_download.php?file=E_15_BallScrew.pdf#page=33
function bnt(shaft:number,lead:number,root:number,model:string,center:number,dynamic:number):Sample {
  return {shaft,lead,root,series:'THK BNT',model:'THK 精密 BNT '+model,dynamic,dnRpm:70000/center}
}
function sbk(shaft:number,lead:number,root:number,model:string,center:number,dynamicKn:number,dn:number):Sample {
  return {shaft,lead,root,series:'THK SBK',model:'THK SBK'+model,dynamic:dynamicKn*1000,dnRpm:dn/center}
}
function sample(series:string, values:[number,number,number][]):Sample[] {
  return values.map(([shaft,lead,root])=>({shaft,lead,root,series}))
}
export const screwSamples:Sample[] = [
  // https://tech.thk.com/en/products/pdfs/en_a15_276.pdf
  ...sample('THK MTF',[[6,1,5.3],[8,1,7.3],[8,2,6.6],[8,5,6.6],[10,2,8.6],[10,4,8.2],[12,2,10.6],[14,2,12.6]]),
  // https://www.kssballscrew.com/us/pdf/catalog/04_v13.3_bs_o.pdf p.10、31
  ...sample('KSS BSR',[[10,3,8.2],[10,5,8.2],[10,6,8.2]]),
  ...sample('KSS FBS',[[12,4,9.8]]),
  // https://www.kuroda-precision.co.jp/products/bs/support/products-range/cat/AH-16.pdf
  ...sample('KURODA AH',[[16,20,12.7]]),
  // https://www.shuton.com/gestor/recursos/uploads/archivos/descargas/2020/shuton-2020-catalogo.pdf#page=14
  ...sample('SHUTON TD_-U',[[32,16,26.5]]),
  bnt(14,4,11.5,'1404-3.6',14.4,6800), bnt(14,5,11.2,'1405-2.6',14.5,7200),
  bnt(16,5,13.5,'1605-2.6',16.75,7800), bnt(18,8,14.4,'1808-3.6',19.3,18200),
  bnt(20,5,17.2,'2005-2.6',20.5,8700), bnt(20,10,16.4,'2010-2.6',21.25,14700),
  bnt(25,5,22.2,'2505-2.6',25.5,9600), bnt(25,10,20.2,'2510-5.3',26.8,43400),
  bnt(28,6,25.2,'2806-2.6',28.5,10100), bnt(32,10,27.2,'3210-2.6',33.75,27300),
  bnt(36,10,30.5,'3610-2.6',37,28700), bnt(45,12,39.2,'4512-5.3',46.5,68100),
  sbk(15,20,12.2,'1520-3.6',15.75,5.8,130000), sbk(16,16,13.5,'1616-3.6',16.65,4.6,130000),
  sbk(20,20,17.2,'2020-3.6',20.75,7,130000), sbk(20,30,17.2,'2030-3.6',20.75,6.9,130000),
  sbk(25,20,21.5,'2520-3.6',26,11,130000), sbk(25,25,21.5,'2525-3.6',26,10.8,130000),
  sbk(32,20,27.9,'3220-5.6',33.25,23.6,130000), sbk(32,32,27.9,'3232-5.6',33.25,23.1,130000),
  sbk(36,20,30.4,'3620-7.6',37.75,48.5,160000), sbk(36,36,31.4,'3636-5.6',37.75,36.6,210000),
  sbk(40,20,34.1,'4020-7.6',42,59.7,160000), sbk(40,30,34.1,'4030-7.6',42,59.2,160000),
  sbk(40,40,34.9,'4040-5.6',42,44.8,210000), sbk(50,20,44.1,'5020-7.6',52,66.8,160000),
  sbk(50,30,44.1,'5030-7.6',52,66.5,160000), sbk(50,36,44.1,'5036-7.6',52,65.9,160000),
  sbk(50,50,44.9,'5050-5.6',52,50.3,210000),
  ...sample('THK JPF',[[28,5,25.2],[40,10,35.2]]),
  // KGS-3205-P3-RH-X-6000-X-R-0、KGS-4005-P3-RH-X-6000-X-R-0
  ...sample('Thomson KGS',[[12,5,9.97],[12,10,10.1],[32,5,28.9],[40,5,36.9]]),
  // https://www.thomsonlinear.com/en/product/KGS-1610-P5-RH/0/00X/00X/5080/KGF-D-EE/S
  {shaft:16,lead:10,root:12.9,series:'Thomson KGS',model:'Thomson KGS + KGF-D-1610-RH-EE',dynamic:15400},
]
const distinct=(values:number[])=>[...new Set(values)].sort((a,b)=>a-b)
export const screwDiameters=distinct(screwSamples.map(s=>s.shaft))
const leads=distinct(screwSamples.map(s=>s.lead))
export function screwLeads(shaft?:number) {
  const matching=screwSamples.filter(s=>s.shaft===shaft)
  return matching.length ? distinct(matching.map(s=>s.lead)) : leads
}

// 参考 THK B15-69、B15-73～74 的 1000 mm 行程、1100 mm 支点间距算例。
// 项目初算余量，可按图纸覆盖。这里估算支撑跨距，不使用丝杠总长或电缸外形长度。
export const screwSpanAllowance=100
export function screwGeometry(p:Product['params'], stroke:number) {
  const sample=screwSamples.find(s=>s.shaft===p.shaft && s.lead===p.lead)
  const recommendedSpan=Number.isFinite(stroke) && stroke>0 && stroke<=1e6-screwSpanAllowance
    ? Number((stroke+screwSpanAllowance).toFixed(6)) : undefined
  // 仅保存手填值。未指定的尺寸跟随所属轴实时计算，个人库和历史方案不会固化自动值。
  const rootDiameter=p.rootDiameter??sample?.root
  const supportSpan=p.supportSpan??recommendedSpan
  const compressionSpan=p.compressionSpan??supportSpan
  const rootSource=p.rootDiameter!=null?'':sample?.series
  const autoLength=p.supportSpan==null && recommendedSpan!=null
  return {sample,recommendedSpan,rootDiameter,supportSpan,compressionSpan,rootSource,autoLength}
}
