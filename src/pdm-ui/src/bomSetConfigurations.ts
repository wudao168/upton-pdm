import { createClientUuid } from './clientId'
import type { BomQuantities } from './bomQuantities'
import type { BomItem } from './types'
import { isFractionalCount } from './u9Units'

export interface BomSetConfigurationItem {
  bomItemId: string
  quantity: number
  drawingNumber?: string
  name?: string
  specification?: string
  brand?: string
  unit?: string
  bomQuantity?: number
}

export interface BomSetConfiguration {
  id: string
  name: string
  sets: number
  publishedSets?: number
  items: BomSetConfigurationItem[]
}

export interface BomSetConfigurationInput {
  revision: number
  demandSets: number
  bomFingerprint: string
  configurations: BomSetConfiguration[]
}

export interface BomSetConfigurationSheet extends BomSetConfigurationInput {
  availableItems: BomItem[]
  bomChanged?: boolean
}

export interface BomSetRequest {
  configurationId: string
  revision: number
  sets: number
  bomFingerprint: string
  previewKey?: string
}

export interface BomSetPreview {
  scope: string
  previewKey: string
  rows: BomSetPreviewRow[]
}

export interface BomSetPreviewRow extends BomQuantities {
  materialKey: string
  materialCode: string
  name: string
  unit: string
  creditedQuantity: number
  batchQuantity: number
  sourceBomItemIds: string[]
}

export function configurationFromBom(items: BomItem[], name: string, sets: number): BomSetConfiguration {
  return {
    id: createClientUuid(), name, sets,
    items: items.flatMap(item => item.id ? [{ bomItemId: item.id, quantity: item.quantity }] : []),
  }
}

export function copyConfiguration(source: BomSetConfiguration): BomSetConfiguration {
  return { ...source, items: source.items.map(item => ({ ...item })) }
}

export function remainingSets(configuration: BomSetConfiguration) {
  return Math.max(0, configuration.sets - (configuration.publishedSets ?? 0))
}

export function validateConfigurations(configurations: BomSetConfiguration[], demandSets: number, available: Map<string, BomItem>, selectedId?: string) {
  const names = new Set<string>()
  for (const config of configurations) {
    const name = config.name.trim().toUpperCase()
    if (!name) return '请填写配置名称。'
    if (config.name.trim().length > 100) return '配置名称最多填写 100 个字符。'
    if (names.has(name)) return `配置名称「${config.name}」重复，请使用不同的名称。`
    names.add(name)
    if (!Number.isInteger(config.sets) || config.sets < 1) return `「${config.name}」的套数须为正整数。`
    if (config.sets < (config.publishedSets ?? 0)) return `「${config.name}」的套数不能少于已按套发布的数量。`
    if (selectedId && config.id !== selectedId) continue
    if (!config.items.length) return `请为「${config.name}」至少选择一项物料。`
    for (const line of config.items) {
      const item = available.get(line.bomItemId)
      if (!item) return `「${config.name}」包含已移除的物料，请从 BOM 更新或取消勾选。`
      const label = item.drawingNumber || item.name
      if (line.quantity >= 100_000_000) return `「${config.name}」中 ${label} 的单套数量须小于一亿。`
      if (!Number.isFinite(line.quantity) || line.quantity <= 0 || Number(line.quantity.toFixed(4)) !== line.quantity)
        return `「${config.name}」中 ${label} 的单套数量须大于 0，最多保留 4 位小数。`
      if (isFractionalCount(line.quantity, item.unit))
        return `「${config.name}」中 ${label} 为计件物料，单套数量须为整数。`
    }
  }
  const total = configurations.reduce((sum, config) => sum + config.sets, 0)
  return total === demandSets ? '' : `已分配 ${total} 套，请将各配置套数合计调整为 ${demandSets} 套。`
}
