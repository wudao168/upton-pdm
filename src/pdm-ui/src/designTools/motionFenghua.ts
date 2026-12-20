import type { Product } from './motionCatalog'

// 锋桦传动的系列名称与英文参数表
// https://www.3fgearmotor.com/products/tzjj21.html
// https://www.planetaryreducer.com/plf-series-planetary-reducers.html
// https://www.3fgearmotor.com/products/tzgjm8.html
// https://www.planetaryreducer.com/vrl-helical-gear-precision-planetary-gearbox.html
// 按各系列网页的单级 P2 参数表和惯量表逐列读取，未将不同版本的尺寸表或其他品牌的参数混用。
const seriesData = {
  PLF: { ratios: [3, 4, 5, 7, 10], backlash: 5 },
  VRL: { ratios: [3, 4, 5, 6, 7, 8, 9, 10], backlash: 4 },
}
type Frame = { mass: number; radial: number; axial: number; rpm: number }
type Five = [number, number, number, number, number]
type Eight = [...Five, number, number, number]

function singleStage(model: `PLF${string}`, frame: Frame, torque: Five, j: Five): Product[]
function singleStage(model: `VRL${string}`, frame: Frame, torque: Eight, j: Eight): Product[]
function singleStage(model: string, frame: Frame, torque: number[], j: number[]): Product[] {
  const series = model.startsWith('PLF') ? 'PLF' : 'VRL'
  const { ratios, backlash } = seriesData[series]
  return ratios.map((ratio, i) => ({
    kind: 'gear', brand: '锋桦', series, model: model + ' · ' + ratio + '∶1 · P2',
    source: '锋桦 ' + series + ' 英文官网单级参数及惯量表。效率取下限，峰值取最大输出扭矩，反复加速须另核。订货前核对版本与安装尺寸。',
    params: {
      ...frame, ratio, backlash, efficiency: .97, rated: torque[i], peak: 3 * torque[i],
      // 样本为 kg·cm²，换算为 kg·m²。
      inertia: Number((j[i] / 10000).toPrecision(10)),
    },
  }))
}

export const fenghuaGears: Product[] = [
  ...singleStage('PLF040', { mass: 0.73, radial: 320, axial: 160, rpm: 5000 },
    [17, 15, 14, 13, 12], [0.16, 0.16, 0.16, 0.16, 0.16]),
  ...singleStage('PLF060', { mass: 0.99, radial: 460, axial: 230, rpm: 5000 },
    [28, 38, 40, 35, 25], [0.63, 0.6, 0.59, 0.59, 0.59]),
  ...singleStage('PLF080', { mass: 2.1, radial: 1300, axial: 660, rpm: 5000 },
    [112, 110, 108, 105, 100], [3.48, 3.31, 3.28, 3.27, 3.26]),
  ...singleStage('PLF120', { mass: 4.98, radial: 3200, axial: 1600, rpm: 5000 },
    [165, 146, 160, 149, 141], [12.84, 12.22, 12.1, 12.05, 12.03]),
  ...singleStage('PLF160', { mass: 18.2, radial: 6520, axial: 3260, rpm: 3600 },
    [423, 364, 423, 358, 293], [36.72, 34.63, 34.24, 34.07, 34.02]),
  ...singleStage('VRL050', { mass: 0.5, radial: 680, axial: 330, rpm: 10000 },
    [20, 19, 22, 20, 19, 17, 14, 14], [0.03, 0.03, 0.03, 0.03, 0.03, 0.03, 0.03, 0.03]),
  ...singleStage('VRL070', { mass: 1.2, radial: 1260, axial: 625, rpm: 10000 },
    [55, 50, 60, 55, 50, 45, 40, 40], [0.16, 0.14, 0.13, 0.13, 0.13, 0.13, 0.13, 0.13]),
  ...singleStage('VRL090', { mass: 3.5, radial: 2880, axial: 1250, rpm: 8000 },
    [130, 140, 160, 150, 140, 120, 100, 100], [0.61, 0.48, 0.47, 0.45, 0.45, 0.44, 0.44, 0.44]),
  ...singleStage('VRL120', { mass: 7.8, radial: 6000, axial: 2400, rpm: 8000 },
    [208, 290, 330, 310, 300, 260, 230, 230], [3.25, 2.74, 2.71, 2.65, 2.62, 2.58, 2.57, 2.57]),
  ...singleStage('VRL155', { mass: 14.5, radial: 8200, axial: 3890, rpm: 6000 },
    [342, 542, 650, 600, 550, 500, 450, 450], [9.21, 7.54, 7.42, 7.25, 7.14, 7.07, 7.04, 7.03]),
  ...singleStage('VRL205', { mass: 30, radial: 12800, axial: 6100, rpm: 6000 },
    [588, 1050, 1200, 1100, 1100, 1000, 900, 900], [28.98, 23.67, 23.29, 22.75, 22.48, 22.59, 22.53, 22.51]),
  ...singleStage('VRL235', { mass: 50, radial: 27800, axial: 15000, rpm: 4000 },
    [1140, 1700, 2000, 1900, 1800, 1600, 1500, 1500], [69.61, 54.37, 53.27, 51.72, 50.97, 50.84, 50.63, 50.56]),
]
