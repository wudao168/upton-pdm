import type { PermissionDefinition } from './types'

const editNameplate = 'project.nameplate.edit'
const nameplatePrerequisites = [editNameplate, 'project.content.write', 'project.tab.information.view']
const fields = new Map([
  ['project.nameplate.execution.edit', { name: '填写铭牌机械参数', description: '填写设备尺寸、重量、气源压力和出厂月份。' }],
  ['project.nameplate.hardware.edit', { name: '填写电气参数并确认发布铭牌', description: '填写电压、频率和电流。参数及机械资料齐全后可确认，系统将生成已发布的铭牌包。' }],
])

export const isNameplateFieldPermission = (code: string) => fields.has(code)

export function presentNameplatePermission(definition: PermissionDefinition) {
  const fieldDescription = fields.get(definition.code)
  if (fieldDescription) return {
    ...definition,
    catalogName: definition.name,
    name: fieldDescription.name,
    description: fieldDescription.description + '共用铭牌前置、信息页签及项目写入权限须覆盖同一项目。',
    dependencies: [...new Set([...(definition.dependencies ?? []), ...nameplatePrerequisites])],
  }
  if (definition.code === editNameplate) return {
    ...definition,
    catalogName: definition.name,
    name: '允许编辑铭牌（共用前置）',
    description: '铭牌机械、电气分项共用。还需信息页签、项目写入及对应分项，且适用范围须覆盖同一项目。',
  }
  if (definition.code === 'nameplate.template.manage') return {
    ...definition,
    catalogName: definition.name,
    description: '维护铭牌模板的标题和字段名称。',
  }
  return undefined
}
