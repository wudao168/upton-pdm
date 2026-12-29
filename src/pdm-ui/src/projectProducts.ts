import { createClientUuid } from './clientId'
import type { ProjectSummary } from './types'

export interface ProductCategory { id: string; name: string; enabled: boolean }
export interface ProductCatalog { revision: number; categories: ProductCategory[]; tags: string[] }
export interface ProductFilterRow { name?: string | null; categoryId: string | null; categoryName: string; categoryOrder?: number | null; tags: string[] }
export interface ProjectProduct extends ProductFilterRow { id: string; name: string; model: string }
export interface ProductFilter { categoryId: string; tag: string }

export function newProjectProduct(): ProjectProduct {
  return { id: createClientUuid(), name: '', model: '', categoryId: null, categoryName: '', tags: [] }
}

export function productError(rows: ProjectProduct[] | null | undefined, submit: boolean) {
  if (!rows?.length) return submit ? '请在售前资料中至少填写一个产品。' : ''
  for (const [index, row] of rows.entries()) {
    if (submit && !row.name.trim()) return `请填写第 ${index + 1} 行的产品名称。`
    if (submit && !row.categoryId) return `请选择第 ${index + 1} 行的产品分类。`
    if (submit && !row.tags.some(tag => tag.trim())) return `请为第 ${index + 1} 行产品至少添加一个标签。`
    if (row.tags.some(tag => tag.trim().length > 40)) return '每个产品标签最多 40 字。'
  }
  return ''
}

export function productTags(values: string[]) {
  const tags = new Map<string, string>()
  for (const value of values) {
    const tag = value.trim()
    if (tag && !tags.has(tag.toUpperCase())) tags.set(tag.toUpperCase(), tag)
  }
  return Array.from(tags.values())
}

export function matchesProduct(rows: ProductFilterRow[] | undefined, filter?: ProductFilter, normalizedName = '') {
  if (!filter?.categoryId && !filter?.tag && !normalizedName) return true
  return !!rows?.some(row => (!filter?.categoryId || row.categoryId === filter.categoryId)
    && (!filter?.tag || row.tags.includes(filter.tag))
    && (!normalizedName || row.name?.toLocaleLowerCase().includes(normalizedName)))
}

export function productFilterOptions(projects: ProjectSummary[]) {
  const categories = new Map<string, ProductFilterRow>()
  const tags = new Set<string>()
  for (const project of projects) for (const row of project.productFilters ?? []) {
    if (row.categoryId) categories.set(row.categoryId, row)
    for (const tag of row.tags) tags.add(tag)
  }
  return { categories: [...categories].sort(([, a], [, b]) =>
    (a.categoryOrder ?? Number.MAX_SAFE_INTEGER) - (b.categoryOrder ?? Number.MAX_SAFE_INTEGER)
    || a.categoryName.localeCompare(b.categoryName, 'zh-CN')).map(([id, row]) => [id, row.categoryName] as const),
    tags: [...tags].sort((a,b) => a.localeCompare(b, 'zh-CN')) }
}
