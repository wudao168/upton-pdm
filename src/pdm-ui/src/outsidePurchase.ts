import { canAccessBomRows, canReadGeneralReleases } from './projectCenterAccess'
import type { BomItem, OutsideKind, OutsidePurchase, OutsidePurchaseInput, OutsidePurchaseItem, PdmMaterial, ReleasePackageSummary } from './types'
import { isFractionalCount } from './u9Units'

export const outsideReasons: Record<string, string> = {
  repair: '维修', loss: '丢失补购', scrap: '报废补购', commissioning: '调试',
  customer: '客户备件', aftersales: '售后', tooling: '工装', trial: '试验', other: '其他',
}
export const outsideKinds: Record<OutsideKind, string> = {
  Standard: '标准件', NonStandard: '非标件', Electrical: '电气件',
}

export function outsidePurchaseKinds(permissions: readonly string[]) {
  if (!permissions.includes('release.outside.create') || !permissions.includes('release.view')
    || !canReadGeneralReleases(permissions)) return []
  return (Object.keys(outsideKinds) as OutsideKind[]).filter(kind => canAccessBomRows(permissions, kind))
}

// 发布查看权限可以只覆盖部分类别。不可用过滤后的清单覆盖原单或代表整单审批。
export function incompleteOutsidePurchase(release?: ReleasePackageSummary | null) {
  if (release?.scope !== 'PlannedOutsidePurchase') return false
  const count = release.plannedOutsidePurchase?.items.length ?? 0
  return count === 0 || count < release.selectedBomItemIds.length
}

export function canEditOutsidePurchase(purchase: OutsidePurchase | null | undefined, username: string, kinds: OutsideKind[]) {
  return !!username && purchase?.createdBy?.toLowerCase() === username.toLowerCase()
    && !!purchase.items.length && purchase.items.every(row => kinds.includes(row.kind))
}

export function fromOutsideBom(rows: BomItem[], kind: OutsideKind): OutsidePurchaseItem[] {
  return rows.flatMap(row => {
    const bomItemId = row.summaryItemIds?.[0] || row.id
    if (!bomItemId || row.deletedAt || row.pendingRemoval || row.manuallyExcluded || row.pendingClassification
      || row.manualUnmatched || row.releaseExcluded || !row.drawingNumber?.trim()) return []
    return [{ bomItemId, kind, materialCode: row.drawingNumber, materialName: row.name, unit: row.unit,
      model: row.specification, brand: row.brand, quantity: 1 }]
  })
}

export function fromOutsideMaster(rows: PdmMaterial[], kind: OutsideKind): OutsidePurchaseItem[] {
  if (kind === 'NonStandard') return []
  return rows.filter(row => !row.isArchived && row.approvalStatus === 'Approved' && row.kind === kind)
    .map(row => ({ materialId: row.id, kind, materialCode: row.materialCode, materialName: row.name,
      unit: row.unitCode, model: row.specification, brand: row.brand, quantity: 1 }))
}

export function outsideMaterialKey(row: OutsidePurchaseItem) {
  return row.materialCode.trim().toUpperCase()
}

export function outsidePurchaseProblem(input: OutsidePurchase, kinds: OutsideKind[]) {
  if (!outsideReasons[input.reasonCode]) return '请选择购买原因。'
  if (input.reasonCode === 'other' && !input.detail.trim()) return '选择其他时，请填写具体原因。'
  if (!input.items.length) return '请从项目 BOM 或料品主档添加物料。'
  const codes = new Set<string>()
  for (const row of input.items) {
    if (!kinds.includes(row.kind)) return '当前账号不能购买该分类物料，请核对项目权限。'
    if (!!row.bomItemId === !!row.materialId || row.kind === 'NonStandard' && !row.bomItemId)
      return '请重新选择物料，非标件须从项目 BOM 选取。'
    if (!Number.isFinite(row.quantity) || row.quantity <= 0) return `${row.materialCode} 的额外数量须大于 0。`
    if (row.quantity > 999999999999 || Number(row.quantity.toFixed(6)) !== row.quantity)
      return row.materialCode + ' 的额外数量最多保留 6 位小数，且不能超过 999999999999。'
    if (isFractionalCount(row.quantity, row.unit)) return `${row.materialCode} 的额外数量须为整数。`
    const code = outsideMaterialKey(row)
    if (codes.has(code)) return `物料 ${code} 已添加，请直接修改额外数量。`
    codes.add(code)
  }
  return ''
}

// 仅提交来源标识和额外数量，料号、名称与受控图纸由服务端重新核对。
export function outsidePurchaseInput(draft: OutsidePurchase): OutsidePurchaseInput {
  return {
    reasonCode: draft.reasonCode, costDepartment: draft.costDepartment.trim(), detail: draft.detail.trim(),
    items: draft.items.map(({ bomItemId, materialId, kind, quantity }) => ({
      ...(bomItemId ? { bomItemId } : { materialId }), kind, quantity,
    })),
  }
}
