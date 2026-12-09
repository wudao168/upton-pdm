import type { PdmCustomer, ProjectNumberingOptions, ProjectOrganization, ProjectSummary } from './types'

export const maxProjectQuantity = 10_000
export const bomRootNodeTypes = [
  { code: '0301', label: '0301 · 产线' },
  { code: '0302', label: '0302 · 设备（可独立作为根节点）' },
] as const

export function validProjectQuantity(quantity: number) {
  return Number.isInteger(quantity) && quantity >= 1 && quantity <= maxProjectQuantity
}

export function canEditProjectDetails(project: ProjectSummary) {
  const permissions = project.effectiveProjectPermissions
  return project.canReadContent && !!permissions?.includes('project.content.write') && permissions.includes('project.edit')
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
