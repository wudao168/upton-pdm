import { flushPromises, mount } from '@vue/test-utils'
import { ElMessageBox } from 'element-plus'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProjectSettingsDrawer from '../src/components/ProjectSettingsDrawer.vue'
import type { ProjectCopyPlannedOutsideRow, ProjectSummary } from '../src/types'
import { userDisplayNameKey } from '../src/userDisplay'

const api = vi.hoisted(() => ({
  getProjectContentResetReadiness: vi.fn(), resetProjectContent: vi.fn(), restoreProjectContent: vi.fn(),
}))
vi.mock('../src/api', () => api)
vi.mock('../src/components/ProjectDingTalkBinding.vue', () => ({ default: { template: '<section data-test="dingtalk-binding">钉钉群绑定内容</section>' } }))

const target: ProjectSummary = {
  id: 'target-project', code: 'P700002', name: '新建目标项目', owner: 'admin', stage: '进行中', vaultName: 'P700002',
  vaultLocation: 'D:\\PDM\\P700002', releaseLocation: 'D:\\Release\\P700002', quantity: 1, serialNumbers: [],
  responsibleUsers: [], collaborativeProjectManagers: [], designers: [], canReadContent: true,
  canAssignExecutionUnit: false, canManageMainStaffing: false, canAssignDesigners: false,
}
const source: ProjectSummary = { ...target, id: 'source-project', code: 'P700001', name: '现有源项目', vaultName: 'P700001' }
const copyStubs = {
  ElAlert: { props: ['title', 'description'], template: '<div>{{ title }} {{ description }}<slot /></div>' },
  ElDrawer: { props: ['modelValue', 'title'], emits: ['update:modelValue'], template: '<section role="dialog"><h2>{{ title }}</h2><slot /><footer><slot name="footer" /></footer></section>' },
  ElInput: { props: ['modelValue'], template: '<input :value="modelValue" disabled>' },
  ElSelect: { name: 'ElSelect', props: ['modelValue', 'placeholder'], emits: ['update:modelValue', 'change'], template: '<div><slot /></div>' },
  ElOption: { props: ['label', 'value'], template: '<span>{{ label }}</span>' },
  ElCheckbox: { props: ['modelValue', 'value'], emits: ['update:modelValue', 'change'], template: '<label><slot /></label>' },
  ElCheckboxGroup: { props: ['modelValue'], emits: ['update:modelValue', 'change'], template: '<div><slot /></div>' },
}
const plannedOutsideRow: ProjectCopyPlannedOutsideRow = {
  sourceBomItemId: 'bom-1', materialCode: '0101', materialName: '方向阀', bomKind: 'Standard', sequence: 15, specification: 'X10', sourceConfiguration: '装配A',
  currentQuantity: 12, unitCode: '001', designQuantity: 10, requiresReview: false,
  releases: [{ releasePackageId: 'release-1', packageNumber: 'PB-1', publishedAt: '2026-12-07T02:00:00Z', reason: '丢失补订', publishedQuantity: 2, unitCode: '001' }],
}

describe('ProjectSettingsDrawer', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('在项目设置中按确认范围复制项目内容', async () => {
    const preview = vi.fn().mockResolvedValue({
      sourceProjectId: source.id, targetProjectId: target.id,
      modelCount: 2, drawingCount: 2, bomItemCount: 8, validationItemCount: 3, projectFileCount: 1, totalBytes: 2048,
      designReviewToken: 'frozen-preview', designSources: ['标准件 · 已定版 · S1', '非标件 · 未定版，采用最新正式版 · N2'], requiresDesignConfirmation: true,
      folders: [
        { id: 'gas-folder', name: '气路时序', path: '机械设计 / 气路时序', templateKey: 'mechanical.air-sequence', fileCount: 1, totalBytes: 512, defaultSelected: true },
        { id: 'other-folder', name: '其他资料', path: '机械设计 / 其他资料', templateKey: 'mechanical.other', fileCount: 2, totalBytes: 1024, defaultSelected: false },
      ],
      blockingReasons: [], warnings: [], canExecute: true, plannedOutsideRows: [plannedOutsideRow],
    })
    const copy = vi.fn().mockResolvedValue({ sourceProjectId: source.id, targetProjectId: target.id, documentCount: 4, bomItemCount: 8, validationItemCount: 3, projectFileCount: 1, totalBytes: 2048 })
    const wrapper = mount(ProjectSettingsDrawer, {
      props: {
        modelValue: true, project: target, projects: [target, source], canCopyContent: true, pending: false,
        onPreviewProjectCopy: preview, onCopyProjectContent: copy,
      },
      global: { stubs: copyStubs },
    })

    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '项目复制')!.trigger('click')
    expect(wrapper.text()).toContain('项目复制')
    expect(wrapper.text()).toContain('验证计划检查项目')
    const sourceSelect = wrapper.findAllComponents({ name: 'ElSelect' }).find(item => item.props('placeholder') === '选择已有项目')
    expect(sourceSelect).toBeDefined()
    sourceSelect!.vm.$emit('update:modelValue', source.id)
    sourceSelect!.vm.$emit('change', source.id)
    await flushPromises()

    expect(preview).toHaveBeenCalledWith(target.id, expect.objectContaining({
      sourceProjectId: source.id,
      copyModels: true,
      copyDrawings: true,
      copyBom: true,
      copyValidationItems: true,
      folderIds: null,
    }))
    expect(wrapper.text()).toContain('仅“气路时序”默认勾选')
    expect(wrapper.text()).toContain('验证检查项 3')
    expect(wrapper.text()).toContain('源 BOM 数量 12 个')
    expect(wrapper.text()).toContain('拟复制数量 10 个')
    expect(wrapper.text()).toContain('标准件 · 序号 15 · X10 · 装配A')
    expect(wrapper.get('summary').text()).toBe('丢失补订 · 2 个')
    expect(wrapper.get('details li').text()).toContain('PB-1')

    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    await wrapper.findAll('button').find(item => item.text() === '确认复制')!.trigger('click')
    await flushPromises()
    expect(ElMessageBox.confirm).toHaveBeenCalledWith(expect.stringContaining('标准件 · 已定版 · S1'), '确认复制项目内容',
      expect.objectContaining({ confirmButtonText: '确认采用最新正式版并复制' }))
    expect(copy).toHaveBeenCalledWith(target.id, expect.objectContaining({ folderIds: ['gas-folder'], designReviewToken: 'frozen-preview' }))
    expect(copy.mock.calls[0][1]).not.toHaveProperty('plannedOutsideConfirmations')
    expect(wrapper.emitted('update:modelValue')).toContainEqual([false])
    wrapper.unmount()
  })

  it('切换源项目后忽略迟到的旧预检，取消不复制，重试只发送新来源的定版凭据', async () => {
    const next = { ...source, id: 'new-source', code: 'P700003' }
    const base = { sourceProjectId: source.id, targetProjectId: target.id, modelCount: 0, drawingCount: 0,
      bomItemCount: 1, validationItemCount: 0, projectFileCount: 0, totalBytes: 0, folders: [], blockingReasons: [],
      warnings: [], canExecute: true, plannedOutsideRows: [], designReviewToken: 'old-token',
      designSources: ['电气件 · 已定版 · E1'], requiresDesignConfirmation: false }
    let finish!: (preview: typeof base) => void
    const preview = vi.fn().mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
      .mockResolvedValue({ ...base, sourceProjectId: next.id, designReviewToken: 'new-token', designSources: ['标准件 · 已定版 · S2'] })
    const copy = vi.fn().mockResolvedValue({ ...base, sourceProjectId: next.id, documentCount: 0 })
    const wrapper = mount(ProjectSettingsDrawer, {
      props: { modelValue: true, project: target, projects: [target, source, next], canCopyContent: true,
        pending: false, onPreviewProjectCopy: preview, onCopyProjectContent: copy }, global: { stubs: copyStubs } })
    try {
      await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '项目复制')!.trigger('click')
      const select = wrapper.findComponent({ name: 'ElSelect' })
      for (const id of [source.id, next.id]) {
        select.vm.$emit('update:modelValue', id)
        select.vm.$emit('change', id)
        await flushPromises()
      }
      finish(base)
      await flushPromises()
      expect(preview).toHaveBeenCalledTimes(2)
      expect(wrapper.text()).toContain('标准件 · 已定版 · S2')
      expect(wrapper.text()).not.toContain('电气件 · 已定版 · E1')
      vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce('confirm' as never)
      const submit = () => wrapper.findAll('button').find(item => item.text() === '确认复制')!.trigger('click')
      await submit()
      await flushPromises()
      expect(copy).not.toHaveBeenCalled()
      await submit()
      await flushPromises()
      expect(copy).toHaveBeenCalledTimes(1)
      expect(copy).toHaveBeenCalledWith(target.id, expect.objectContaining({ sourceProjectId: next.id, designReviewToken: 'new-token' }))
    } finally { wrapper.unmount() }
  })

  it('仅在操作人逐项核对有效数量后提交当前预检凭据和明确确认值', async () => {
    const unresolved = { ...plannedOutsideRow, designQuantity: null, requiresReview: true }
    const measured = { ...unresolved, sourceBomItemId: 'bom-2', materialCode: '0202', materialName: '气管', sequence: 16, unitCode: 'm' }
    const result = { sourceProjectId: source.id, targetProjectId: target.id, modelCount: 0, drawingCount: 0, bomItemCount: 2, validationItemCount: 0,
      projectFileCount: 0, totalBytes: 0, folders: [], blockingReasons: [], warnings: [], canExecute: true, plannedOutsideRows: [unresolved, measured] }
    const preview = vi.fn().mockResolvedValueOnce({ ...result, plannedOutsideReviewToken: 'old-token' }).mockResolvedValue({ ...result, plannedOutsideReviewToken: 'current-token' })
    const copy = vi.fn().mockResolvedValue({ ...result, documentCount: 0 })
    const wrapper = mount(ProjectSettingsDrawer, {
      props: { modelValue: true, project: target, projects: [target, source], canCopyContent: true, pending: false, onPreviewProjectCopy: preview, onCopyProjectContent: copy },
      global: { stubs: copyStubs },
    })
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '项目复制')!.trigger('click')
    const sourceSelect = wrapper.findComponent({ name: 'ElSelect' })
    sourceSelect.vm.$emit('update:modelValue', source.id)
    sourceSelect.vm.$emit('change', source.id)
    await flushPromises()

    const confirm = wrapper.findAll('button').find(item => item.text() === '确认复制')!
    const valveLabel = 'input[aria-label="0101 方向阀 标准件 · 序号 15 拟复制数量"]'
    const tubingLabel = 'input[aria-label="0202 气管 标准件 · 序号 16 拟复制数量"]'
    const valve = wrapper.get(valveLabel)
    const tubing = wrapper.get(tubingLabel)
    expect(confirm.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('2 项待核对')
    expect(valve.attributes('step')).toBe('1')
    expect(tubing.attributes('step')).toBe('any')
    await valve.setValue('1.5')
    await tubing.setValue('2.75')
    expect(valve.attributes('aria-invalid')).toBe('true')
    expect(confirm.attributes('disabled')).toBeDefined()
    await valve.setValue('0')
    expect(confirm.attributes('disabled')).toBeUndefined()

    await wrapper.findAll('button').find(item => item.text() === '重新预检')!.trigger('click')
    await flushPromises()
    expect(confirm.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('2 项待核对')
    await wrapper.get(valveLabel).setValue('0')
    await wrapper.get(tubingLabel).setValue('2.75')
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    await confirm.trigger('click')
    await flushPromises()

    expect(copy).toHaveBeenCalledWith(target.id, expect.objectContaining({
      plannedOutsideReviewToken: 'current-token', plannedOutsideConfirmations: [{ sourceBomItemId: 'bom-1', quantity: 0 }, { sourceBomItemId: 'bom-2', quantity: 2.75 }],
    }))
    wrapper.unmount()
  })

  it('项目复制和项目重置使用选项卡分页，并在打开重置页后检查范围', async () => {
    api.getProjectContentResetReadiness.mockResolvedValue({
      project: target, includeChildren: false, includedProjects: [target], canReset: false,
      blockers: ['存在已发布的BOM，项目内容不能重置'], counts: { 受控图档: 3, BOM物料: 8 },
      restorableSnapshots: [{ id: 'snapshot-1', projectId: target.id, projectCode: target.code, includedProjectIds: [target.id], reason: '误导入', counts: { 受控图档: 2 }, createdBy: 'admin', createdAt: '2026-09-14T01:00:00Z', expiresAt: '2026-10-14T01:00:00Z' }],
    })
    const wrapper = mount(ProjectSettingsDrawer, {
      props: { modelValue: true, project: target, projects: [target, source], token: 'token', canCopyContent: true, canResetContent: true, pending: false, onContentResetComplete: vi.fn() },
      global: { provide: { [userDisplayNameKey as symbol]: (username?: string | null) => username === 'admin' ? '系统管理员' : username ?? '—' }, stubs: {
        ...copyStubs,
        ElDrawer: { props: ['modelValue', 'title'], emits: ['update:modelValue'], template: '<section role="dialog"><h2>{{ title }}</h2><slot /><footer><slot name="footer" /></footer></section>' },
        ElInput: { props: ['modelValue'], template: '<input :value="modelValue">' }, ElAlert: { props: ['title', 'description'], template: '<div>{{ title }} {{ description }}<slot /></div>' },
        ElCheckbox: { props: ['modelValue'], emits: ['update:modelValue', 'change'], template: '<label><slot /></label>' },
      } },
    })
    expect(api.getProjectContentResetReadiness).not.toHaveBeenCalled()
    const tabs = wrapper.findAll('[role="tab"]')
    expect(tabs.map(tab => tab.text())).toEqual(['钉钉群绑定', '项目复制', '项目重置'])
    expect(tabs[0].attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[data-test="dingtalk-binding"]').exists()).toBe(true)
    expect(wrapper.find('[aria-labelledby="pdm-project-copy-settings-title"]').attributes('style')).toContain('display: none')
    expect(wrapper.find('[aria-labelledby="pdm-project-reset-settings-title"]').exists()).toBe(false)

    await tabs[2].trigger('click')
    await flushPromises()

    expect(api.getProjectContentResetReadiness).toHaveBeenCalledWith(target.id, false, 'token')
    expect(tabs[2].attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[aria-labelledby="pdm-project-copy-settings-title"]').attributes('style')).toContain('display: none')
    expect(wrapper.find('[aria-labelledby="pdm-project-reset-settings-title"]').attributes('style') ?? '').not.toContain('display: none')
    expect(wrapper.text()).toContain('存在已发布的BOM，项目内容不能重置')
    expect(wrapper.text()).toContain('30天内可恢复的快照')
    expect(wrapper.text()).toContain('误导入')
    expect(wrapper.text()).toContain('系统管理员')
    expect(wrapper.text()).not.toContain('admin')
    await wrapper.setProps({ modelValue: false })
    await wrapper.setProps({ modelValue: true })
    expect(tabs[0].attributes('aria-selected')).toBe('true')
    expect(wrapper.find('[data-test="dingtalk-binding"]').exists()).toBe(true)
    expect(api.getProjectContentResetReadiness).toHaveBeenCalledTimes(1)
    await tabs[1].trigger('click')
    await wrapper.setProps({ project: source })
    expect(tabs[0].attributes('aria-selected')).toBe('true')
    wrapper.unmount()
  })

  it('仅在阻断任务可中断时显示管理员强制重置并提交强制标记', async () => {
    api.getProjectContentResetReadiness.mockResolvedValue({
      project: target, includeChildren: false, includedProjects: [target], canReset: false, canForceReset: true,
      blockers: ['存在已签出的图档，请先存档或释放编辑权限。'], counts: { 受控图档: 2 }, restorableSnapshots: [],
    })
    api.resetProjectContent.mockResolvedValue({ id: 'snapshot-2' })
    const wrapper = mount(ProjectSettingsDrawer, {
      props: { modelValue: true, project: target, projects: [target], token: 'token', canCopyContent: false, canResetContent: true, pending: false },
      global: { stubs: {
        ...copyStubs,
        ElDrawer: { template: '<section><slot /><slot name="footer" /></section>' },
        ElAlert: { props: ['title'], template: '<div>{{ title }}<slot /></div>' },
        ElInput: { props: ['modelValue'], emits: ['update:modelValue'], template: '<textarea :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />' },
        ElCheckbox: { props: ['modelValue'], emits: ['update:modelValue', 'change'], template: '<label><input type="checkbox" :checked="modelValue" @change="$emit(\'update:modelValue\', $event.target.checked)" /><slot /></label>' },
      } },
    })
    await wrapper.findAll('[role="tab"]').find(tab => tab.text() === '项目重置')!.trigger('click')
    await flushPromises()

    const button = wrapper.findAll('button').find(item => item.text() === '重置项目内容')!
    expect(button.attributes('disabled')).toBeDefined()
    await wrapper.findAll('input[type="checkbox"]')[1].setValue(true)
    await wrapper.findAll('textarea')[0].setValue('清理测试项目')
    await wrapper.findAll('textarea')[1].setValue(target.code)
    vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue('confirm' as never)
    await wrapper.findAll('button').find(item => item.text() === '强制重置项目内容')!.trigger('click')
    await flushPromises()

    expect(api.resetProjectContent).toHaveBeenCalledWith(target.id, false, '清理测试项目', target.code, 'token', true)
    wrapper.unmount()
  })
})
