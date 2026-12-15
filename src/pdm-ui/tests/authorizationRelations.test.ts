import { describe, expect, it } from 'vitest'
import {
  applyProjectRelationMode, assignedProjectScope, authorizationRelationGroups, authorizationRelationLabel, createRelationDraft, projectRelationDisplayScopes,
  relationOptionSelection, scopesForRelationOptions,
  presentedRoleScopes, resolveRoleScopeSelection,
} from '../src/authorizationRelations'

describe('指定公司适用关系', () => {
  const permission = { code: 'production.flow.control', scope: 'project' }
  const local = 'company:70000000-0000-0000-0000-000000000001'
  const foreign = 'company:70000000-0000-0000-0000-000000000002'
  const scopes = { [local]: '仅限当前公司', [foreign]: '已保留的其他公司范围', company: '授权范围内的所有项目' }

  it('当前公司的单一指定授权可以改为通用范围', () => {
    const [{ options }] = authorizationRelationGroups(permission, scopes, [], [local], local)
    expect(options.map(option => option.key)).toEqual([local, 'company'])
  })

  it('保留其他公司的限定，且不能在当前公司转换成通用授权', () => {
    const [{ options }] = authorizationRelationGroups(permission, scopes, [], [local, foreign], local)
    expect(options.map(option => option.key)).toEqual([local, foreign])
    expect(options.find(option => option.key === foreign)?.disabled).toBe(true)
  })

  it('普通项目权限不提供指定公司选项', () => {
    const groups = authorizationRelationGroups(permission, { ...scopes, MainDesigner: '主设计' }, [], ['company'], local)
    expect(groups.flatMap(group => group.options.map(option => option.key))).toEqual(['MainDesigner'])
    expect(authorizationRelationLabel('company', 'project', scopes)).toBe('不限项目分工')
    expect(authorizationRelationLabel('company', 'system', scopes)).toBe('授权公司内')
  })
})

describe('项目适用范围模式', () => {
  it('切换模式只保存单一范围，历史细项收起为一个标签', () => {
    const draft = createRelationDraft(['MainDesigner', 'ChildManager'])
    expect(draft.mode).toBe('restricted')
    expect(projectRelationDisplayScopes(draft.scopes)).toEqual([assignedProjectScope])
    applyProjectRelationMode(draft, 'unrestricted')
    expect(draft.scopes).toEqual(['company'])
    applyProjectRelationMode(draft, 'restricted')
    expect(draft.scopes).toEqual([assignedProjectScope])
  })

  it('打开旧的混合授权时保持原有范围，主动切换时才应用单一模式', () => {
    const draft = createRelationDraft(['MainDesigner', 'company'])
    expect(draft.mode).toBe('unrestricted')
    expect(draft.scopes).toEqual(['MainDesigner', 'company'])
    applyProjectRelationMode(draft, 'restricted')
    expect(draft.scopes).toEqual([assignedProjectScope])
    applyProjectRelationMode(draft, 'unrestricted')
    expect(draft.scopes).toEqual(['company'])
  })
})

describe('按项目分工的选项', () => {
  const permission = { code: 'project.tab.budget.view', scope: 'project' }
  const scopes = Object.fromEntries([
    'company', 'MainManager', 'ChildManager', 'project-manager', 'primary-project-manager', 'root-primary-manager',
    'MainDesigner', 'project-lead', 'root-design-lead', 'Engineer', 'current-designer', 'current-hardware',
    'project-designer', 'division-manager', 'sales-contact', 'Other',
  ].map(key => [key, key]))

  it('项目经理合并为一项，设计和其他条件直接显示', () => {
    const groups = authorizationRelationGroups(permission, scopes, [], ['company'])
    expect(groups.map(group => group.title)).toEqual(['项目经理', '主设计', '设计与电气', '事业部范围', '销售与售前'])
    expect(groups[0]?.options.map(option => option.label)).toEqual(['负责的主项目或子项目'])
    expect(groups[2]?.options.map(option => option.key)).toEqual(['current-designer', 'current-hardware', 'project-designer'])
    const selected = groups[0]!.options.map(option => option.key)
    expect(scopesForRelationOptions(selected)).toEqual(['MainManager', 'ChildManager'])
    expect(relationOptionSelection(['MainManager', 'ChildManager'])).toEqual(selected)
  })

  it('旧条件只在已保存时回显，单独的主项目或子项目负责人维持原范围', () => {
    const saved = ['MainManager', 'project-lead', 'Engineer', 'Other']
    const groups = authorizationRelationGroups(permission, scopes, [], saved)
    expect(groups.at(-1)?.title).toBe('已保存的旧条件')
    expect(groups.at(-1)?.options.map(option => option.key)).toEqual(saved)
    expect(scopesForRelationOptions(relationOptionSelection(saved))).toEqual(saved)
    expect(scopesForRelationOptions(relationOptionSelection(['ChildManager']))).toEqual(['ChildManager'])
    const both = authorizationRelationGroups(permission, scopes, [], ['MainManager', 'ChildManager'])
    expect(both.some(group => group.title === '已保存的旧条件')).toBe(false)
  })

  it('销售和售前只通过角色分工的统一范围添加，保留等效的已保存范围', () => {
    const available = { ...scopes, 'presales-contact': '售前工程师' }
    const main = 'role-project.main-and-children'
    expect(authorizationRelationGroups(permission, available, [], [], null, ['sales'])
      .some(group => group.title === '销售与售前')).toBe(false)
    expect(presentedRoleScopes(['sales-contact'], ['sales'])).toEqual([main])
    expect(presentedRoleScopes(['presales-contact'], ['presales'])).toEqual([main])
    expect(resolveRoleScopeSelection([main], ['sales-contact'], ['sales'])).toEqual(['sales-contact'])
    expect(resolveRoleScopeSelection([main], [], ['sales'])).toEqual([main])
  })

  it('主项目和直接项目独立选择，单独的旧子项目条件仍然可核对', () => {
    const main = 'role-project.main-and-children'
    const direct = 'role-project.direct'
    const saved = ['MainManager', 'ChildManager']
    expect(presentedRoleScopes(saved, ['project-manager'])).toEqual([main, 'ChildManager'])
    expect(authorizationRelationGroups(permission, scopes, [], saved, null, ['project-manager'])
      .at(-1)?.options.map(option => option.key)).toEqual(['ChildManager'])
    expect(resolveRoleScopeSelection([main, direct], saved, ['project-manager'])).toEqual(['MainManager', direct])
  })
})
