export const projectPhasePersonnelRoles = [
  { key: 'ElectricalEngineer', label: '电气工程师', equipment: true, companyAccount: true },
  { key: 'ElectricalHardware', label: '硬件工程师', equipment: true, companyAccount: true, teamEngineering: true },
  { key: 'SoftwareEngineer', label: '软件工程师', equipment: true, companyAccount: true, teamEngineering: true },
  { key: 'StandardProcurement', label: '采购部负责人' },
  { key: 'NonStandardProcurement', label: '供应链负责人' },
  { key: 'NonStandardProduction', label: '生产负责人' },
  { key: 'MechanicalAssembly', label: '机械装配', equipment: true },
  { key: 'ElectricalAssembly', label: '电气装配', equipment: true },
  { key: 'ElectricalCommissioning', label: '调试工程师', companyAccount: true },
  { key: 'Acceptance', label: '质量' },
] as const

export type ProjectPhaseOwnerKey = typeof projectPhasePersonnelRoles[number]['key']
export const projectEquipmentPersonnelRoles = projectPhasePersonnelRoles.filter(role => 'equipment' in role)
export const projectTeamEngineeringRoles = projectPhasePersonnelRoles.filter(role => 'teamEngineering' in role)

export const projectPersonnelRoles = [
  { key: 'ProjectManager', label: '项目经理' },
  { key: 'CollaborativeProjectManager', label: '协同项目经理' },
  { key: 'DesignLead', label: '主设计' },
  { key: 'Designer', label: '设计人员' },
  { key: 'SalesPeople', label: '销售经理' },
  { key: 'PresalesPeople', label: '售前工程师' },
  ...projectPhasePersonnelRoles,
] as const
