import { fenghuaGears } from './motionFenghua'
import { yunqueActuators } from './motionYunque'

export type Kind = 'motor' | 'gear' | 'screw' | 'belt'
export type Param =
  | 'rootDiameter' | 'supportSpan' | 'supportType' | 'compressionSpan'
  | 'mass' | 'cost' | 'length' | 'flange' | 'shaft'
  | 'power' | 'rated' | 'peak' | 'ratedRpm' | 'rpm' | 'inertia' | 'brake' | 'peakTime' | 'regen'
  | 'ratio' | 'efficiency' | 'backlash' | 'radial' | 'axial' | 'inFlange' | 'inShaft'
  | 'lead' | 'stroke' | 'speed' | 'accel' | 'force' | 'momentX' | 'momentY' | 'momentZ'
  | 'load' | 'accuracy' | 'dynamic' | 'buckling' | 'tension' | 'pitch' | 'teeth' | 'carriage'
type Params = Partial<Record<Param, number>>
export type Product = { brand: string; series: string; model: string; source: string; kind: Kind; params: Params }

// 品牌用于筛选和自行录入。只有可核实到具体规格的数据才进入选型库。
const axisBrands = ['上银', 'THK', 'IAI', 'Festo', '米思米', '舍勒', '云雀', '国产常用模组']
export const brands: Record<Kind, string[]> = {
  motor: ['汇川'],
  gear: ['纽氏达特', '精锐', '锋桦', '摩多利', '利茗'],
  screw: [...axisBrands],
  belt: [...axisBrands],
}

function teaching(kind: Kind, model: string, params: Params): Product {
  return { kind, model, brand: '教学示例', series: '模拟规格', source: '教学假设值，仅供试算，禁止作为采购依据。', params }
}

// 与厂商规格完全分开。教学例假设 60 mm 连接法兰、14 mm 轴径，仅用于演示接口校核。
const motorDemo = { ratedRpm: 3000, rpm: 6000, peakTime: 1, flange: 60, shaft: 14 }
const gearDemo = { inFlange: 60, inShaft: 14, flange: 60, shaft: 14, rpm: 6000, efficiency: .95,
  backlash: 3, radial: 1000, axial: 500, mass: 1.5, length: 95, inertia: .000015 }
const axisDemo = { inFlange: 60, inShaft: 14, momentX: 60, momentY: 120, momentZ: 120, load: 100 }
export const demo: Product[] = [
  teaching('motor', '伺服 400 W', { ...motorDemo, power: 400, rated: 1.27, peak: 3.82, inertia: .00004,
    mass: 1.5, length: 130, brake: 1.5, regen: 30, cost: 1000 }),
  teaching('motor', '伺服 750 W', { ...motorDemo, power: 750, rated: 2.39, peak: 7.16, inertia: .00012,
    mass: 2.5, length: 160, brake: 2.5, regen: 50, cost: 1500 }),
  teaching('motor', '伺服 1500 W', { ...motorDemo, power: 1500, rated: 4.77, peak: 14.32, inertia: .00035,
    mass: 5, length: 185, brake: 5, regen: 100, cost: 2500, flange: 100, shaft: 22 }),
  teaching('gear', '行星 3∶1', { ...gearDemo, ratio: 3, rated: 25, peak: 50, cost: 800 }),
  teaching('gear', '行星 5∶1', { ...gearDemo, ratio: 5, rated: 30, peak: 60, cost: 900 }),
  teaching('screw', '丝杠 · 导程 10 mm', { ...axisDemo, lead: 10, stroke: 400, speed: 500, accel: 10,
    force: 1500, accuracy: .02, efficiency: .9, rpm: 3000, inertia: .00004, dynamic: 10000,
    buckling: 3000, carriage: 1, mass: 6, length: 700, cost: 2500 }),
  teaching('belt', '同步带 · 每转 120 mm', { ...axisDemo, lead: 120, pitch: 5, teeth: 24, stroke: 1000,
    speed: 3000, accel: 20, force: 800, accuracy: .05, efficiency: .95, rpm: 1500, inertia: .00015,
    tension: 800, carriage: 1.5, mass: 10, length: 1400, cost: 3000 }),
]

const rounded = (value: number) => Number(value.toPrecision(10))
// 厂商表内转动惯量统一换算为 kg·m²。1 kg·cm² = 10⁻⁴ kg·m²。
const inertia = (kgCm2: number) => rounded(kgCm2 * 1e-4)
// 完整订货号及优选标记取自指定的物料清单。按汇川 MS1-R 样本 19120516-CY A00
// 第 4、5、8～10 页的 23 位编码器规格，惯量及质量分别用无闸、带闸数据。
// https://portal-file.inovance.com/owfile/ProdDoc/CY/19120516-CY/A00/19120516-CY_A00%E3%80%8AMS1-R-INT%20Series%20Servo%20Motor%20Brochure-EN%E3%80%8B20241230_Web.pdf?response-content-disposition=attachment#page=5
type ServoRow = [
  code: string, watts: number, rated: number, peak: number, flange: number, shaft: number,
  inertiaKgCm2: number, massKg: number, braked?: [inertiaKgCm2: number, massKg: number, holdingNm: number]
]

function servoGroup(series: 'MS1H1'|'MS1H2'|'MS1H3'|'MS1H4', preferred: boolean, rows: ServoRow[]) {
  const category = series === 'MS1H1' || series === 'MS1H2' ? '低惯量' : '中惯量'
  const ratedRpm = series === 'MS1H3' ? 1500 : 3000
  const rpm = { MS1H1: 7000, MS1H2: 6000, MS1H3: 4500, MS1H4: 7000 }[series]
  const label = (preferred ? '★ ' : '') + '汇川 ' + series + ' · ' + category
  const options = rows.flatMap(([code, power, rated, peak, flange, shaft, j, mass, braked]) => {
    const voltage = code.endsWith('CB') ? '220 V' : '380 V'
    // 此清单只有 50 W 电机不带油封。未列出的带闸型号不推断生成。
    const [plain, withBrake] = series === 'MS1H1' ? ['A330R', 'A332R'] : ['A331R', 'A334R']
    function variant(suffix: string, rotor: number, kg: number, brake: number) {
      const model = series + '-' + code + '-' + suffix
      const description = voltage + ' · ' + (brake ? '带抱闸' : '无抱闸')
      const product: Product = {
        kind: 'motor', brand: '汇川', series: 'MS1-R ' + series, model,
        source: '汇川 MS1-R 样本 19120516-CY A00 第 4、5、8～10 页，23 位编码器，' + description
          + '。保持扭矩仅用于静态校核，峰值扭矩和转速需结合配套驱动器曲线复核。',
        params: { power, rated, peak, ratedRpm, rpm, flange, shaft, inertia: inertia(rotor), mass: kg, brake },
      }
      return { label: model + ' · ' + power + ' W · ' + description, product }
    }
    const list = [variant(plain, j, mass, 0)]
    if (braked) list.push(variant(withBrake, ...braked))
    return list
  })
  return { label, options }
}

export const motorPresetGroups = [
  servoGroup('MS1H1', true, [
    ['05B30CB', 50, .16, .56, 40, 8, .018, .26, [.0208, .43, .32]],
  ]),
  servoGroup('MS1H2', true, [
    ['10C30CD', 1000, 3.18, 9.54, 100, 24, 1.78, 3.85, [2.6, 4.9, 8]],
  ]),
  servoGroup('MS1H4', true, [
    ['10B30CB', 100, .32, 1.12, 40, 8, .072, .34, [.074, .50, .32]],
    ['20B30CB', 200, .64, 2.24, 60, 14, .22, .78, [.23, 1.16, 1.5]],
    ['40B30CB', 400, 1.27, 4.45, 60, 14, .43, 1.11, [.44, 1.48, 1.5]],
    ['55B30CB', 550, 1.75, 6.13, 80, 19, 1.12, 1.85],
    ['75B30CB', 750, 2.39, 8.37, 80, 19, 1.46, 2.18, [1.51, 2.82, 3.2]],
    ['10C30CB', 1000, 3.18, 11.13, 80, 19, 1.87, 2.55, [1.97, 2.9, 3.2]],
  ]),
  servoGroup('MS1H2', false, [
    ['10C30CB', 1000, 3.18, 9.54, 100, 24, 1.78, 3.85, [2.6, 4.9, 8]],
    ['15C30CD', 1500, 4.9, 14.7, 100, 24, 2.35, 4.65, [3.17, 5.75, 8]],
    ['20C30CD', 2000, 6.36, 19.1, 100, 24, 2.92, 5.5, [3.74, 6.55, 8]],
    ['25C30CD', 2500, 7.96, 23.9, 100, 24, 3.49, 6.3, [4.3, 7.35, 8]],
    ['30C30CD', 3000, 9.8, 29.4, 130, 28, 6.4, 10],
    ['40C30CD', 4000, 12.6, 37.8, 130, 28, 9, 13.2, [11.98, 15.1, 16.5]],
    ['50C30CD', 5000, 15.8, 47.4, 130, 28, 11.6, 16.5, [14.58, 18.25, 16.5]],
  ]),
  servoGroup('MS1H3', false, [
    ['85B15CB', 850, 5.39, 13.5, 130, 22, 13.56, 5.8, [15.8, 7.7, 16.5]],
    ['85B15CD', 850, 5.39, 13.5, 130, 22, 13.56, 5.8, [15.8, 7.7, 16.5]],
    ['13C15CD', 1300, 8.34, 20.85, 130, 22, 19.25, 7.1, [21.5, 8.9, 16.5]],
    ['18C15CD', 1800, 11.5, 28.75, 130, 22, 24.9, 8.5, [27.2, 10.3, 16.5]],
    ['29C15CD', 2900, 18.6, 46.5, 180, 35, 44.7, 13.8, [52.35, 17.9, 55]],
    ['44C15CD', 4400, 28.4, 71.1, 180, 35, 64.9, 17.4, [72.55, 21.6, 55]],
    ['55C15CD', 5500, 35, 87.6, 180, 42, 86.9, 21.7, [94.55, 25.9, 55]],
    ['75C15CD', 7500, 48, 119, 180, 42, 127.5, 29, [135.15, 33.2, 55]],
  ]),
]
const motorCatalog = motorPresetGroups.flatMap(group => group.options.map(option => option.product))

// https://www.apexdyna.com/download/catalog/ABABR-Eng.pdf#page=4
// AB 表注 2 给出的最大加速转矩为 T2B = 0.6 T2NOT = 1.8 T2N，不能直接采用紧急停止转矩。
type Eight = [number, number, number, number, number, number, number, number]
function apex(frame: string, common: Params, torque: Eight, j: Eight): Product[] {
  return [3, 4, 5, 6, 7, 8, 9, 10].map((ratio, i) => ({
    kind: 'gear', brand: '精锐', series: 'AB', model: frame + ' · ' + ratio + '∶1 · P2',
    source: '精锐 APEX AB/ABR 单级规格表。峰值取加速转矩，效率取下限。轴载荷按轴伸中点、输出 100 r/min 复核。',
    params: { ...common, ratio, rated: torque[i], peak: rounded(torque[i] * 1.8),
      inertia: inertia(j[i]), efficiency: .97, backlash: 5 },
  }))
}

// https://www.neugart.com/fileadmin/user_upload/Downloads/Catalog_Chapters/05_2026/PLE/PLE_2026_05_EN.pdf#page=3
// 质量或惯量仅给出区间时不代入任意代表值，待选定电机适配器后核实。
type Six = [number, number, number, number, number, number]
function ple(frame: string, common: Params, torque: Six, peak: Six): Product[] {
  return [3, 4, 5, 7, 8, 10].map((ratio, i) => ({
    kind: 'gear', brand: '纽氏达特', series: 'PLE', model: frame + ' · ' + ratio + '∶1',
    source: '纽氏达特 PLE 样本 05/2026 第 20～22 页。单级标准背隙，额定按连续转矩 T2D，峰值按 T2max。惯量随适配器而异。',
    params: { ...common, ratio, rated: torque[i], peak: peak[i], efficiency: .98 },
  }))
}
const gearCatalog: Product[] = [
  ...apex('AB042', { mass: .6, radial: 780, axial: 390, rpm: 10000 },
    [20, 19, 22, 20, 19, 17, 14, 14], [.03, .03, .03, .03, .03, .03, .03, .03]),
  ...apex('AB060', { mass: 1.3, radial: 1530, axial: 765, rpm: 10000 },
    [55, 50, 60, 55, 50, 45, 40, 40], [.16, .14, .13, .13, .13, .13, .13, .13]),
  ...apex('AB090', { mass: 3.7, radial: 3250, axial: 1625, rpm: 8000 },
    [130, 140, 160, 150, 140, 120, 100, 100], [.61, .48, .47, .45, .45, .44, .44, .44]),
  ...apex('AB115', { mass: 7.8, radial: 6700, axial: 3350, rpm: 8000 },
    [208, 290, 330, 310, 300, 260, 230, 230], [3.25, 2.74, 2.71, 2.65, 2.62, 2.58, 2.57, 2.57]),
  ...ple('PLE040', { mass: .4, radial: 200, axial: 240, rpm: 18000, backlash: 15, shaft: 10 },
    [3.5, 12.5, 11.5, 7, 5, 4], [11, 24, 22, 13.5, 9.5, 8]),
  ...ple('PLE060', { mass: .9, radial: 700, axial: 800, rpm: 13000, backlash: 10, shaft: 14 },
    [22, 23, 24, 19.5, 15, 12.5], [44, 60, 61, 40, 28, 24]),
  ...ple('PLE080', { radial: 1000, axial: 1450, rpm: 7000, backlash: 7, shaft: 20 },
    [37, 82, 84, 55, 42, 32], [105, 140, 175, 104, 80, 60]),
]

// 机型与行程、导程的组合是样本规格，采购时还需确认安装方向、连接套和完整订货号。
type AxisFamily = { kind: 'screw' | 'belt'; brand: string; series: string; source: string; strokes: number[] }
type MassData = { m0: number; mPerM: number; j0: number; jPerM: number; l0?: number }
type AxisParams = Params & { lead: number; carriage: number }
function axes(family: AxisFamily, frame: string, dimensions: MassData, common: AxisParams): Product[] {
  const { brand, series, kind, source, strokes } = family
  const { m0, mPerM, j0, jPerM, l0 } = dimensions
  return strokes.map(stroke => {
    const m = stroke / 1000
    // 上银给出纯旋转惯量。Festo 的整轴空载惯量含标准滑台，扣除已在移动质量中单独计入的滑台折算值。
    const slideJ = brand === 'Festo' ? common.carriage * (common.lead / (2000 * Math.PI)) ** 2 : 0
    const params: Params = { ...common, stroke, mass: rounded(m0 + mPerM * m),
      inertia: rounded(inertia(j0 + jPerM * m) - slideJ) }
    if (l0 != null) params.length = stroke + l0
    if (common.pitch) params.teeth = common.lead / common.pitch
    const model = frame + (kind === 'screw' ? ' · 导程 ' + common.lead : '') + ' · ' + stroke + ' mm'
    return { brand, series, kind, source, model, params }
  })
}
const moments = (momentX: number, momentY: number, momentZ: number) => ({ momentX, momentY, momentZ })

// https://www.hiwin.de/medias/sys_master/hiwinDocumentMedia/hdb/hc4/14749991796766/HIWIN%20CATALOGUE%20LINEAR%20AXES%20AND%20LINEAR%20AXIS%20SYSTEMS/HIWIN-CATALOGUE-LINEAR-AXES-AND-LINEAR-AXIS-SYSTEMS.PDF?attachment=true
// 表内的典型载荷不等于最大允许载荷，不写入 load。
const hmB: AxisFamily = { brand: '上银', series: 'HM-B', kind: 'belt', strokes: [200, 400, 600, 1000, 1500],
  source: '上银 HIWIN 直线轴样本表 5.1～5.18。S 单滑台、无盖带，力矩按 2 万 km。高速推力须查降额曲线。' }
const hmS: AxisFamily = { brand: '上银', series: 'HM-S', kind: 'screw', strokes: [200, 400, 600],
  source: '上银 HIWIN 直线轴样本表 6.1～6.18。S 单滑台、无盖带。速度为系列上限，须按实际行程核对临界转速。' }
const hmBData = { speed: 5000, accel: 50, accuracy: .05 }
const hmSData = { accel: 15, accuracy: .02 }
const hm040 = { l0: 253, mPerM: 3.65, j0: .07, jPerM: .16 }
const hm060 = { l0: 325, mPerM: 5.92, j0: .19, jPerM: .39 }
const hm080 = { l0: 410, mPerM: 10.67, j0: .82, jPerM: 1.23 }
const hiwinCatalog: Product[] = [
  ...axes(hmB, 'HM040B S', { l0: 294, m0: 1.45, mPerM: 3.1, j0: .34, jPerM: 0 },
    { ...hmBData, ...moments(7.8, 35, 35), carriage: .35, lead: 111, pitch: 3, force: 300 }),
  ...axes(hmB, 'HM060B S', { l0: 376, m0: 3.48, mPerM: 5.48, j0: 1.92, jPerM: 0 },
    { ...hmBData, ...moments(21, 98, 81), carriage: .79, lead: 155, pitch: 5, force: 895 }),
  ...axes(hmB, 'HM080B S', { l0: 487, m0: 7.46, mPerM: 9.94, j0: 6.03, jPerM: 0 },
    { ...hmBData, ...moments(48, 357, 220), carriage: 1.61, lead: 190, pitch: 5, force: 1253 }),
  ...axes(hmS, 'HM040S S', { ...hm040, m0: 1.58 },
    { ...hmSData, ...moments(12, 80, 80), carriage: .44, lead: 5, force: 1271, dynamic: 6900, speed: 250 }),
  ...axes(hmS, 'HM040S S', { ...hm040, m0: 1.57 },
    { ...hmSData, ...moments(12, 80, 80), carriage: .44, lead: 10, force: 792, dynamic: 4300, speed: 500 }),
  ...axes(hmS, 'HM060S S', { ...hm060, m0: 3.51 },
    { ...hmSData, ...moments(28, 239, 191), carriage: 1.05, lead: 5, force: 2541, dynamic: 13800, speed: 250 }),
  ...axes(hmS, 'HM060S S', { ...hm060, m0: 3.51 },
    { ...hmSData, ...moments(28, 239, 191), carriage: 1.05, lead: 10, force: 1989, dynamic: 10800, speed: 500 }),
  ...axes(hmS, 'HM060S S', { ...hm060, m0: 3.60 },
    { ...hmSData, ...moments(28, 239, 191), carriage: 1.14, lead: 16, force: 1915, dynamic: 10400, speed: 800 }),
  ...axes(hmS, 'HM080S S', { ...hm080, m0: 7.36 },
    { ...hmSData, ...moments(67, 766, 353), carriage: 1.97, lead: 5, force: 3186, dynamic: 17300, speed: 250 }),
  ...axes(hmS, 'HM080S S', { ...hm080, m0: 7.5 },
    { ...hmSData, ...moments(67, 766, 353), carriage: 2.11, lead: 10, force: 3149, dynamic: 17100, speed: 500 }),
  ...axes(hmS, 'HM080S S', { ...hm080, m0: 7.58 },
    { ...hmSData, ...moments(67, 766, 353), carriage: 2.2, lead: 20, force: 1620, dynamic: 8800, speed: 1000 }),
]

// https://ftp.festo.com/Public/PNEUMATIC/SOFTWARE_SERVICE/Documentation/2024/EN/ELGC-BS_EN.PDF#page=5
// https://ftp.festo.com/Public/PNEUMATIC/SOFTWARE_SERVICE/Documentation/2025/EN/ELGA_TB_EN.PDF#page=13
const elgc: AxisFamily = { brand: 'Festo', series: 'ELGC-BS-KF', kind: 'screw',
  strokes: [100, 200, 300, 400, 500, 600, 800],
  source: 'Festo ELGC-BS 2024 规格表。力矩取整轴强度上限，速度和转速须按行程复核。已扣除滑台折算惯量。' }
const elga: AxisFamily = { brand: 'Festo', series: 'ELGA-TB-KF', kind: 'belt',
  strokes: [200, 400, 600, 1000, 1500],
  source: 'Festo ELGA-TB 2025/11 第 13～16 页。标准单滑台，力矩按 5000 km。已扣除滑台折算惯量。' }
const elgaData = { speed: 5000, accel: 50, accuracy: .08 }
const festoCatalog: Product[] = [
  ...axes(elgc, 'ELGC-BS-KF-32', { m0: .296, mPerM: 1.8, j0: .003, jPerM: .022 },
    { ...moments(1.3, 1.1, 1.1), carriage: .0834, lead: 8, force: 40, speed: 600, rpm: 4500, accel: 15, accuracy: .015 }),
  ...axes(elgc, 'ELGC-BS-KF-45', { m0: .724, mPerM: 3.6, j0: .008, jPerM: .051 },
    { ...moments(5.5, 4.7, 4.7), carriage: .22, lead: 10, force: 100, speed: 600, rpm: 3600, accel: 15, accuracy: .015 }),
  ...axes(elgc, 'ELGC-BS-KF-60', { m0: 1.682, mPerM: 5.1, j0: .022, jPerM: .108 },
    { ...moments(29.1, 31.8, 31.8), carriage: .525, lead: 12, force: 200, speed: 800, rpm: 4000, accel: 15, accuracy: .01 }),
  ...axes(elgc, 'ELGC-BS-KF-80', { m0: 2.942, mPerM: 8.8, j0: .079, jPerM: .353 },
    { ...moments(59.8, 56.2, 56.2), carriage: .978, lead: 16, force: 350, speed: 1000, rpm: 3750, accel: 15, accuracy: .01 }),
  // ELGA 表中单位为 kg·mm²，先换成与其他系列一致的 kg·cm²。
  ...axes(elga, 'ELGA-TB-KF-70', { m0: 2.97, mPerM: 3.94, j0: 2.43, jPerM: .19 },
    { ...elgaData, ...moments(16, 132, 132), carriage: .90, lead: 90, pitch: 3, force: 350 }),
  ...axes(elga, 'ELGA-TB-KF-80', { m0: 4.70, mPerM: 5.13, j0: 9.82, jPerM: .93 },
    { ...elgaData, ...moments(36, 228, 228), carriage: 1.90, lead: 125, pitch: 5, force: 800 }),
  ...axes(elga, 'ELGA-TB-KF-120', { m0: 15.68, mPerM: 10.64, j0: 40.99, jPerM: 2.15 },
    { ...elgaData, ...moments(104, 680, 680), carriage: 4.19, lead: 165, pitch: 5, force: 1300 }),
  ...axes(elga, 'ELGA-TB-KF-150', { m0: 32.83, mPerM: 17.22, j0: 154.26, jPerM: 5.86 },
    { ...elgaData, ...moments(167, 1150, 1150), carriage: 7.24, lead: 232, pitch: 8, force: 2000 }),
]

export const catalog: Product[] = [
  ...motorCatalog, ...gearCatalog, ...fenghuaGears, ...hiwinCatalog, ...festoCatalog, ...yunqueActuators,
]
