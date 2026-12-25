import type { PurchaseCostDetail } from './types'

const referencePriceFormat = new Intl.NumberFormat('zh-CN', {
  minimumFractionDigits: 2,
  maximumFractionDigits: 2,
})

export function formatMaterialReferencePrice(value: number | null | undefined): string {
  return value == null ? '—' : referencePriceFormat.format(value)
}

export function formatPurchaseCost(value?: PurchaseCostDetail | null): string {
  return value?.amount != null ? [formatMaterialReferencePrice(value.amount), value.currency].filter(Boolean).join(' ') : '—'
}

export function purchaseCostHint(value?: PurchaseCostDetail | null): string {
  if (!value) return '暂无 U9C 采购成本'
  return [
    value.status,
    value.originalUnitPrice == null ? '' : `U9C 原始未税单价 ${formatMaterialReferencePrice(value.originalUnitPrice)} ${value.currency}${value.originalUnit ? ` / ${value.originalUnit}` : ''}`,
    value.purchaseDocument ? `采购单 ${value.purchaseDocument}` : '',
    value.purchasedAt ? `采购日期 ${value.purchasedAt.slice(0, 10)}` : '',
    value.synchronizedAt ? `同步时间 ${new Date(value.synchronizedAt).toLocaleString('zh-CN', { hour12: false })}` : '',
  ].filter(Boolean).join(' · ')
}
