import type { PdmCustomer, ProjectNumberingOptions, ProjectOrganization, ProjectSummary } from './types'

export const maxProjectQuantity = 10_000
export const maxChildProjects = 99
export const bomRootNodeTypes = [
  { code: '0301', label: '0301 · 产线' },
  { code: '0302', label: '0302 · 设备（可独立作为根节点）' },
] as const

export function validProjectQuantity(quantity: number) {
  return Number.isInteger(quantity) && quantity >= 1 && quantity <= maxProjectQuantity
}

export function parseChildProjectPaste(text: string) {
  const rows: Array<{ name: string; quantity: number }> = []
  const errors: string[] = []
  let first = true
  for (const [index, raw] of text.replace(/^\uFEFF/, '').split(/\r\n|[\r\n]/).entries()) {
    if (!raw.trim()) continue
    const csv = raw.includes('\t') ? null : raw.match(/^\s*(?:"((?:""|[^"])*)"|([^,，"]*?))\s*[,，]\s*("?)([^,，"]*)\3\s*$/)
    const columns = raw.includes('\t') ? raw.split('\t') : csv ? [csv[1]?.replace(/""/g, '"') ?? csv[2], csv[4]] : []
    const [name = '', quantityText = ''] = columns.map(value => value.trim())
    if (first && columns.length === 2 && /^(名称|子项目名称|项目名称)$/.test(name) && quantityText === '数量') {
      first = false
      continue
    }
    first = false
    const quantity = quantityText.normalize('NFKC')
    if (columns.length !== 2) errors.push(`第 ${index + 1} 行需包含名称和数量两列。`)
    else if (!name || name.length > 200) errors.push(`第 ${index + 1} 行的名称须为 1 至 200 个字符。`)
    else if (!/^\d+$/.test(quantity) || !validProjectQuantity(Number(quantity)))
      errors.push(`第 ${index + 1} 行的数量须为 1 至 ${maxProjectQuantity} 的整数。`)
    else rows.push({ name, quantity: Number(quantity) })
  }
  return { rows, errors }
}

export function canEditProjectDetails(project: ProjectSummary) {
  const permissions = project.effectiveProjectPermissions
  return project.canReadContent && !!permissions?.includes('project.content.write') && permissions.includes('project.edit')
}

export function canCreateProjectChildren(project: ProjectSummary) {
  const permissions = project.effectiveProjectPermissions
  return !project.parentProjectId && !!project.deviceModel && project.canReadContent
    && !!permissions?.includes('project.content.write') && permissions.includes('project.child.create')
}

export function projectDetailLabels(project: ProjectSummary, options: ProjectNumberingOptions | undefined,
  organization: ProjectOrganization | undefined, customers: PdmCustomer[]) {
  const projectType = options?.projectTypes.find(item => item.code === project.projectTypeCode)
  const equipmentType = options?.equipmentTypes.find(item => item.code === project.equipmentTypeCode)
  const customerName = project.customerName || customers.find(item => item.code === project.customerCode)?.name
  return {
    organization: organization ? `${organization.name}（${organization.projectCompanyCode} / ${organization.modelCompanyCode}）` : project.organizationName || '—',
    projectType: projectType ? `${projectType.code} · ${projectType.name}` : project.projectTypeCode || '—',
    bomRootNode: bomRootNodeTypes.find(item => item.code === project.bomItemCategoryCode)?.label || '—',
    equipmentType: equipmentType ? `${equipmentType.code} · ${equipmentType.name}` : project.equipmentTypeCode ?? '—',
    customer: customerName && project.customerCode ? `${customerName}（${project.customerCode}）` : customerName || project.customerCode || '—',
  }
}
