import type { Product } from './motionCatalog'

// 苏州云雀机器人科技有限公司（WSKY）。规格按手册印刷页码，以下为选型规格，采购时另核完整订货号。
// 2025 模组选型手册公开副本 https://www.scribd.com/document/885340745/
// 产品系列交叉核对 https://c.chuandong.com/19531/product_219994.html
// https://cdn1.npcdn.net/userfiles/26631/attachment/6131183/20251008022345_6b036f9d626727a658562db702a0de29/云雀画册英文版-薄.pdf#page=12
const brand = '云雀'
const manual = '云雀 WSKY《模组选型手册》2025 版'
type Size = [stroke: number, mass: number]

// BC 直连外置，C7 级。只选未超过手册共振降速起点的规格，机身长度和不含电机的重量取 BC 尺寸表。
// 水平、垂直允许载荷不同，额定推力还取决于电机，均不可当作当前组合的通用上限。
function screw(series: string, pages: string, offset: number, sizes: Size[], leads: number[]): Product[] {
  return leads.flatMap(lead => sizes.map(([stroke, mass]): Product => ({
    brand, series, kind: 'screw',
    model: series + ' · 导程 ' + lead + ' · ' + stroke + ' mm',
    source: manual + '第 ' + pages + ' 页，C7 外置直连，速度按 3000 rpm，质量不含电机。载荷、推力、滑台质量、惯量及安装接口待核实。',
    params: { lead, stroke, mass, length: stroke + offset, accuracy: .01, speed: lead * 3000 / 60 },
  })))
}

// L176 是带轮每转行程。样本的 176/5 和 176/10 已含减速比，计算器会单独折算减速机。
// 1760 mm/s 是样本中最高线速度，不将特定电机功率、减速比下的载荷和推力移作其他组合的额定值。
function belt(series: string, pages: string, sizes: Size[]): Product[] {
  return sizes.map(([stroke, mass]) => ({
    brand, series, kind: 'belt',
    model: series + ' · ' + stroke + ' mm',
    source: manual + '第 ' + pages + ' 页，L176，质量不含电机。样本 5∶1 时最高 1760 mm/s，10∶1 时 880 mm/s。请按所选减速机复核速度、载荷、推力、滑台质量、惯量及接口。',
    params: { lead: 176, stroke, mass, length: stroke + 470, accuracy: .05, speed: 1760 },
  }))
}

export const yunqueActuators: Product[] = [
  ...screw('EH13', '91–93', 243, [[200, 8], [400, 10.4], [600, 12.8]], [5, 10]),
  ...screw('EH17', '97–99', 265, [[200, 11.1], [400, 14.3], [600, 17.5], [800, 20.6]], [10, 20]),
  ...belt('B8', '145–147', [[400, 15.4], [600, 16.8], [900, 18.8], [1000, 19.5], [1500, 22.8], [2000, 26.2]]),
  ...belt('B8H', '149–151', [[400, 17.5], [600, 19], [900, 21.4], [1000, 22.2], [1500, 26.2], [2000, 30.2]]),
]
