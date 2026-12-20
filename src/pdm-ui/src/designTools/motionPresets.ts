import { catalog } from './motionCatalog'
export { motorPresetGroups } from './motionCatalog'

// 多级速比仅供快捷输入，不绑定型号或额定能力。手填速比仍按原校核规则处理。
const multiStageRatios = [15, 20, 25, 30, 40, 50, 100]
const catalogRatios = catalog
  .filter(p => p.kind === 'gear')
  .map(p => p.params.ratio)
  .filter((n): n is number => n != null && Number.isFinite(n) && n > 1)
export const commonGearRatios: number[] = [...new Set([...catalogRatios, ...multiStageRatios])].sort((a, b) => a - b)
