const referencePriceFormat = new Intl.NumberFormat('zh-CN', {
  minimumFractionDigits: 2,
  maximumFractionDigits: 2,
})

export function formatMaterialReferencePrice(value: number | null | undefined): string {
  return value == null ? '—' : referencePriceFormat.format(value)
}
