import { flushPromises, mount } from '@vue/test-utils'
import type { VNode } from 'vue'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import BomHierarchyOverview from '../src/components/BomHierarchyOverview.vue'
import type { BomItem, ProjectSummary } from '../src/types'
import { PdmApiError } from '../src/api'
import { ElMessage } from '../src/statusMessage'

const api = vi.hoisted(() => ({
  listBom: vi.fn(), listBomVersions: vi.fn(), listProjectBomHeaders: vi.fn(), listReleasePackages: vi.fn(),
  previewProjectBomU9Sync: vi.fn(), executeProjectBomU9Sync: vi.fn(),
  retryProjectBomHeaderAutomatic: vi.fn(), listU9SyncBlockers: vi.fn(),
  readBomHierarchyOverview: vi.fn(), listProjectBomU9History: vi.fn(),
  applyMasterBomHeaders: vi.fn(),
}))

const masterPermissions = ['project.view', 'project.content.view', 'project.tab.bom.view', 'project.content.write', 'bom.master.apply']

vi.mock('../src/api', async importOriginal => ({ ...await importOriginal<typeof import('../src/api')>(), ...api }))

function project(input: Partial<ProjectSummary> & Pick<ProjectSummary, 'id' | 'code' | 'name'>): ProjectSummary {
  return {
    owner: 'admin', stage: '设计', vaultName: 'vault', vaultLocation: '', releaseLocation: '', quantity: 1,
    serialNumbers: [], responsibleUsers: [], collaborativeProjectManagers: [], designers: [],
    canAssignExecutionUnit: true, canManageMainStaffing: true, canAssignDesigners: true, canReadContent: true,
    effectiveProjectPermissions: ['bom.edit'], ...input,
  }
}

function item(drawingNumber: string, name: string): BomItem {
  return { id: drawingNumber, sequence: 1, drawingNumber, name, quantity: 1, unit: '001', revision: 'A1', complete: true }
}

describe('BomHierarchyOverview', () => {
  it('按需加载同步记录，展示待核对删除，切换账号立即清空', async () => {
    const root = project({ id: 'ledger', code: 'P-01', name: '历史核对', organizationName: '测试公司' })
    api.readBomHierarchyOverview.mockResolvedValue([{ projectId: root.id, categories: [], headers: [] }])
    api.listProjectBomU9History.mockResolvedValue([{ kind: 'Standard', status: 'Unknown', itemCode: 'H-01',
      packageNumbers: ['RP-01'], managedRows: [], pendingChanges: [{ sequence: 30, itemCode: 'B-01', isDelete: true, unit: '001', quantity: 0 }] }])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'one' },
      global: { stubs: { ElDrawer: { template: '<div><slot /></div>' }, ElSelect: true, ElOption: true, U9SyncBlockerDrawer: true } } })
    try {
      await flushPromises()
      expect(api.listProjectBomU9History).not.toHaveBeenCalled()
      expect(wrapper.get('.bom-overview__generation').text()).not.toMatch(/同步历史料号|同步记录/)
      await wrapper.get('th button[aria-label="查看同步记录"]').trigger('click')
      await flushPromises()
      expect(api.listProjectBomU9History).toHaveBeenCalledWith(root.id, 'one')
      for (const text of ['测试公司', 'RP-01', 'B-01', '待复核', '删除']) expect(wrapper.text()).toContain(text)
      await wrapper.setProps({ token: 'two' })
      expect(wrapper.text()).not.toContain('RP-01')
      expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('批量摘要保持各类数量和版本，隐藏时不加载，不预检查未显示的行', async () => {
    vi.useFakeTimers()
    const root = project({ id: 'batch', code: 'BATCH', name: '批量汇总' })
    api.readBomHierarchyOverview.mockResolvedValue([{ projectId: root.id, categories: [{ projectId: root.id, kind: 'Standard', itemCount: 42, effectiveCount: 41, unresolvedCount: 2, version: 'S-BATCH-V03', longLeadPublished: false }], headers: [{ projectId: root.id, kind: 'Standard', materialCode: '02010001', materialId: 'm', rowVersion: 1 }] }])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true, active: false }, global: { stubs: { U9SyncBlockerDrawer: true } } })
    try {
      await flushPromises()
      expect(api.readBomHierarchyOverview).not.toHaveBeenCalled()
      await wrapper.setProps({ active: true }); await flushPromises()
      expect(wrapper.text()).toContain('S-BATCH-V03')
      expect(wrapper.findAll('tbody tr').find(row => row.text().includes('标准件BOM'))?.text()).toContain('42')
      expect(api.listBom).not.toHaveBeenCalled()
      expect(api.previewProjectBomU9Sync).not.toHaveBeenCalled()
      await wrapper.setProps({ active: false }); await vi.advanceTimersByTimeAsync(60000)
      expect(api.readBomHierarchyOverview).toHaveBeenCalledTimes(1)
    } finally { wrapper.unmount(); vi.useRealTimers() }
  })
  it('可见U9预检查最多并行3项，隐藏后停止继续排队', async () => {
    vi.useFakeTimers()
    const root = project({ id: 'limited', code: 'LIMIT', name: '并发检查' })
    const children = [1, 2].map(index => project({ id: `limited-${index}`, code: `LIMIT-${index}`, name: '子项目', parentProjectId: root.id, rootProjectId: root.id }))
    api.readBomHierarchyOverview.mockResolvedValue([root, ...children].map(item => ({ projectId: item.id, categories: [], headers: ['Master', 'Standard', 'NonStandard', 'Electrical'].map(kind => ({ projectId: item.id, kind, materialCode: `${item.id}-${kind}`, materialId: kind, rowVersion: 1 })) })))
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue({ x: 0, y: 0, left: 0, top: 0, right: 800, bottom: 200, width: 800, height: 200, toJSON: () => ({}) })
    const finish: Array<(value: unknown) => void> = []
    api.previewProjectBomU9Sync.mockImplementation(() => new Promise(resolve => { finish.push(resolve) }))
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, ...children], token: 'token', editable: true, active: true }, global: { stubs: { U9SyncBlockerDrawer: true } } })
    try {
      await flushPromises(); await vi.advanceTimersByTimeAsync(150); await flushPromises()
      expect(api.previewProjectBomU9Sync).toHaveBeenCalledTimes(3)
      await wrapper.setProps({ active: false })
      finish.forEach(resolve => resolve({ state: 'UpToDate', componentCount: 1 }))
      await flushPromises(); await vi.advanceTimersByTimeAsync(60000)
      expect(api.previewProjectBomU9Sync).toHaveBeenCalledTimes(3)
    } finally { wrapper.unmount(); vi.useRealTimers() }
  })
  it.each([false, true])('停止无权限项目自动预览，403不继续请求阻塞项（editable=%s）', async editable => {
    vi.useFakeTimers()
    const root = project({ id: 'denied', code: 'P-DENIED', name: '只读项目' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([{ projectId: root.id, kind: 'Master', materialId: 'm', materialCode: 'CODE', rowVersion: 1 }])
    api.previewProjectBomU9Sync.mockRejectedValue(Object.assign(new Error('无权限'), { status: 403 }))
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable } })
    try {
      await flushPromises()
      await vi.advanceTimersByTimeAsync(90_000)
      await flushPromises()
      expect(api.previewProjectBomU9Sync).toHaveBeenCalledTimes(editable ? 1 : 0)
      expect(api.listU9SyncBlockers).not.toHaveBeenCalled()
      if (editable) expect(wrapper.text()).toContain('无检查权限')
    } finally { wrapper.unmount(); vi.useRealTimers() }
  })
  beforeEach(() => {
    Object.values(api).forEach(mock => mock.mockReset())
    api.readBomHierarchyOverview.mockRejectedValue(new PdmApiError('旧版接口', 404))
    api.listReleasePackages.mockResolvedValue([])
    api.listU9SyncBlockers.mockResolvedValue([])
    api.previewProjectBomU9Sync.mockImplementation(async (projectId: string, kind: string) => ({
      projectId, kind, itemCode: 'U9-CODE', componentCount: 0, state: 'UpToDate', writePreview: null,
    }))
  })
  afterEach(() => vi.restoreAllMocks())

  describe('项目主BOM一级料号', () => {
    const root = project({ id: 'root', code: 'ROOT', name: '产线', organizationId: 'company',
      bomItemCategoryCode: '0301', permissionSchemaVersion: 2,
      effectiveProjectPermissions: [...masterPermissions, 'bom.mechanical.row.view', 'bom.electrical.row.view'] })
    const child = { ...root, id: 'child', code: 'CHILD', parentProjectId: root.id, rootProjectId: root.id, bomItemCategoryCode: '0302' as const }
    const summary = (projectId: string, header: object = {}) => ({ projectId, categories: [], headers: [
      { projectId, kind: 'Master', rowVersion: 0, automaticStatus: 'NotRequested', automaticMessage: '待BOM发布后生成料号', ...header },
    ] })
    const batch = '.bom-overview__generation [data-pdm-primary]'
    const single = '.is-master-row td:nth-child(3) [data-pdm-primary]'
    const render = (project = root, projects: ProjectSummary[] = [project]) => mount(BomHierarchyOverview, {
      props: { project, projects, token: 'token', editable: false }, global: { stubs: { U9SyncBlockerDrawer: true, ElDrawer: true, ElSelect: true, ElOption: true } },
    })

    it('仅有独立申请权限、没有 BOM 编辑权限时可批量申请，四个空项目只提交一次并刷新一份摘要', async () => {
      const projects = [root, child, { ...child, id: 'c2', code: 'C2' }, { ...child, id: 'c3', code: 'C3' }]
      api.readBomHierarchyOverview.mockResolvedValue(projects.map(p => summary(p.id)))
      const confirm = vi.spyOn(ElMessageBox, 'confirm')
      let resolve!: (value: object) => void
      api.applyMasterBomHeaders.mockImplementation(() => new Promise(done => { resolve = done }))
      const wrapper = render(root, projects)
      try {
        await flushPromises()
        expect(wrapper.get('[role=status]').text()).toBe('缺少 4 个一级料号')
        expect(wrapper.findAll(single)).toHaveLength(4)
        expect(wrapper.findAll('tbody tr:not(.is-master-row) [data-pdm-primary]')).toHaveLength(0)
        expect(wrapper.get('tr[data-bom-type=ChildProject] + tr td:nth-child(3)').text()).toBe('待BOM发布')
        expect(wrapper.get(batch).text()).toBe('申请料号')
        expect(wrapper.findAll('.bom-overview__generation button').map(button => button.text())).toEqual(['申请料号', '折叠', '刷新'])
        await wrapper.get(batch).trigger('click')
        expect(wrapper.get(single).attributes('disabled')).toBeDefined()
        await wrapper.get(single).trigger('click')
        await wrapper.get(batch).trigger('click')
        expect(api.applyMasterBomHeaders).toHaveBeenCalledExactlyOnceWith('root', true, 'token')
        api.readBomHierarchyOverview.mockResolvedValue(projects.map(p => summary(p.id, { materialId: p.id, applicationId: 'a', automaticStatus: 'ApprovalQueued' })))
        resolve({ items: projects.map(p => ({ projectId: p.id, projectCode: p.code, status: 'Queued', message: '已提交' })) })
        await flushPromises()
        expect(confirm).not.toHaveBeenCalled()
        expect(api.readBomHierarchyOverview).toHaveBeenCalledTimes(2)
        expect(wrapper.get('[role=status]').text()).toBe('4 个一级料号处理中')
        expect(wrapper.find(single).exists()).toBe(false)
        expect(wrapper.get(batch).attributes('disabled')).toBeDefined()
        expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })

    it('主项目下只申请指定子项目，子项目顶部也仅申请本项目，保留历史核对提示', async () => {
      api.readBomHierarchyOverview.mockResolvedValue([summary('root'), summary('child')])
      api.applyMasterBomHeaders.mockResolvedValue({ items: [{ projectId: 'child', status: 'NeedsReview', message: '主料号不唯一，请人工核对。' }] })
      const wrapper = render(root, [root, child])
      try {
        await flushPromises()
        const childToggle = '[aria-label="折叠CHILD的三类BOM"]'
        expect(wrapper.get(childToggle).attributes('aria-expanded')).toBe('true')
        await wrapper.get('[aria-label="为CHILD申请料号"]').trigger('click')
        await flushPromises()
        expect(wrapper.get(childToggle).attributes('aria-expanded')).toBe('true')
        expect(api.applyMasterBomHeaders).toHaveBeenCalledExactlyOnceWith('child', false, 'token')
        expect(wrapper.get('[role=status]').text()).toContain('有历史料号需人工核对')
        expect(wrapper.get('[data-bom-type=ChildProject] td:nth-child(10)').text()).toBe('待人工核对')
        await wrapper.setProps({ project: child })
        await flushPromises()
        expect(wrapper.text()).not.toContain('ROOT')
        expect(wrapper.findAll(single)).toHaveLength(1)
        api.readBomHierarchyOverview.mockResolvedValue([summary('child', { materialId: 'm', materialCode: '03020001', automaticStatus: 'Completed' })])
        api.applyMasterBomHeaders.mockResolvedValue({ items: [{ projectId: 'child', status: 'Linked', message: '已关联历史料号 03020001。' }] })
        await wrapper.get(batch).trigger('click')
        await flushPromises()
        expect(api.applyMasterBomHeaders).toHaveBeenNthCalledWith(2, 'child', false, 'token')
        expect(wrapper.get('[role=status]').text()).toBe('一级料号已齐全')
        expect(wrapper.get('.is-master-row td:nth-child(3)').text()).toBe('03020001')
        expect(wrapper.find(single).exists()).toBe(false)
      } finally { wrapper.unmount() }
    })

    it.each(masterPermissions)('缺少或撤销 %s 时禁止申请，跨公司和不可读项目不展示', async code => {
      api.readBomHierarchyOverview.mockResolvedValue([summary('root'), summary('child')])
      const wrapper = render(root, [root, { ...child, organizationId: 'other' }, { ...child, id: 'unread', canReadContent: false }])
      try {
        await flushPromises()
        expect(wrapper.findAll(single)).toHaveLength(1)
        const revoked = { ...root, effectiveProjectPermissions: [...root.effectiveProjectPermissions!.filter(item => item !== code), 'bom.edit'] }
        await wrapper.setProps({ project: revoked, projects: [revoked], editable: true })
        await flushPromises()
        expect(wrapper.find(batch).exists()).toBe(false)
        expect(wrapper.find(single).exists()).toBe(false)
        expect(api.applyMasterBomHeaders).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })

    it('只保留 BOM 编辑权限时不能重试一级料号，三类重试仍按原权限处理', async () => {
      const project = { ...root, effectiveProjectPermissions: [
        ...root.effectiveProjectPermissions!.filter(code => code !== 'bom.master.apply'), 'bom.edit', 'bom.mechanical.row.update',
      ] }
      const retry = { applicationId: 'original', materialId: 'draft', automaticStatus: 'Failed', canRetryAutomatic: true }
      api.readBomHierarchyOverview.mockResolvedValue([{ projectId: root.id, categories: [], headers: [
        { projectId: root.id, kind: 'Master', ...retry }, { projectId: root.id, kind: 'Standard', ...retry },
      ] }])
      const wrapper = render(project)
      try {
        await wrapper.setProps({ editable: true })
        await flushPromises()
        expect(wrapper.find(batch).exists()).toBe(false)
        expect(wrapper.find(single).exists()).toBe(false)
        expect(wrapper.find('[aria-label="重试 ROOT Master 料号自动处理"]').exists()).toBe(false)
        expect(wrapper.find('[aria-label="重试 ROOT Standard 料号自动处理"]').exists()).toBe(true)
        expect(api.retryProjectBomHeaderAutomatic).not.toHaveBeenCalled()
      } finally { wrapper.unmount() }
    })

    it('按实际项目权限处理，已有、处理中、原申请失败、无分类及只读行均不能新建，退回的原草稿可再申请', async () => {
      const projects = [root, child, { ...child, id: 'retry' }, { ...child, id: 'missing', bomItemCategoryCode: undefined },
        { ...child, id: 'readonly', effectiveProjectPermissions: ['project.view', 'project.tab.bom.view', 'project.content.view'] },
        { ...child, id: 'rejected', code: 'DRAFT' }]
      api.readBomHierarchyOverview.mockResolvedValue([
        summary('root', { materialCode: '03010001', automaticStatus: 'Completed' }),
        summary('child', { applicationId: 'pending', automaticStatus: 'Running' }),
        summary('retry', { applicationId: 'old', automaticStatus: 'Failed', canRetryAutomatic: true }),
        summary('missing'), summary('readonly'),
        summary('rejected', { materialId: 'draft', approvalStatus: 'Draft', applicationStatus: 'Rejected', automaticStatus: 'Rejected' }),
      ])
      const wrapper = render(root, projects)
      try {
        await flushPromises()
        expect(wrapper.findAll(single).map(button => button.attributes('aria-label'))).toEqual(['为DRAFT申请料号'])
        expect(wrapper.get('[data-overview-key=retry-Master] td:nth-child(10) button').attributes('aria-label')).toContain('重试')
        expect(wrapper.get('[data-overview-key=missing-Master]').text()).toContain('待配置分类')
        expect(wrapper.get('[data-overview-key=readonly-Master] td:nth-child(3)').text()).toBe('待申请')
      } finally { wrapper.unmount() }
    })

    it('已有草稿且没有申请记录时允许申请，U9C 暂停后不重复提交，子项目分类非设备时提示配置', async () => {
      const message = vi.spyOn(ElMessage, 'success')
      api.readBomHierarchyOverview.mockResolvedValueOnce([
        summary('root', { materialId: 'draft', approvalStatus: 'Draft' }), summary('child'),
      ]).mockResolvedValue([
        summary('root', { materialId: 'draft', applicationId: 'a', automaticStatus: 'Paused', automaticMessage: '申请已保存，U9C 自动处理已暂停，恢复后继续。' }),
        summary('child'),
      ])
      api.applyMasterBomHeaders.mockResolvedValue({ items: [{ projectId: 'root', status: 'Queued' }], automaticProcessingPaused: true })
      const wrapper = render(root, [root, { ...child, bomItemCategoryCode: '0301' }])
      try {
        await flushPromises()
        expect(wrapper.findAll(single)).toHaveLength(1)
        expect(wrapper.get('[data-bom-type=ChildProject]').text()).toContain('待配置分类')
        await wrapper.get(single).trigger('click')
        await flushPromises()
        expect(api.applyMasterBomHeaders).toHaveBeenCalledExactlyOnceWith('root', false, 'token')
        expect(message).toHaveBeenCalledWith('已提交 1 项，等待 U9C 恢复')
        expect(wrapper.get('[role=status]').text()).toContain('1 个一级料号等待 U9C 恢复')
        expect(wrapper.get('[data-bom-type=MainProject] td:nth-child(3)').text()).toBe('等待 U9C 恢复')
        expect(wrapper.find(single).exists()).toBe(false)
        expect(wrapper.get(batch).attributes('disabled')).toBeDefined()
      } finally { wrapper.unmount() }
    })

    it('请求中断后核对持久化状态，切换账号后不展示旧请求返回的历史提示', async () => {
      const message = vi.spyOn(ElMessage, 'warning')
      api.readBomHierarchyOverview.mockResolvedValue([summary('root')])
      api.applyMasterBomHeaders.mockRejectedValueOnce(new PdmApiError('连接中断', 0))
      const wrapper = render()
      try {
        await flushPromises()
        api.readBomHierarchyOverview.mockResolvedValueOnce([summary('root', { materialId: 'm', applicationId: 'inflight', automaticStatus: 'Running' })])
        await wrapper.get(single).trigger('click')
        await flushPromises()
        expect(api.applyMasterBomHeaders).toHaveBeenCalledExactlyOnceWith('root', false, 'token')
        expect(wrapper.find(single).exists()).toBe(false)
        await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
        await flushPromises()
        let resolve!: (value: object) => void
        api.applyMasterBomHeaders.mockImplementation(() => new Promise(done => { resolve = done }))
        await wrapper.get(single).trigger('click')
        await wrapper.setProps({ token: 'new' })
        resolve({ items: [{ projectId: 'root', status: 'NeedsReview', message: '待核对历史料号' }] })
        await flushPromises()
        expect(message).not.toHaveBeenCalled()
        expect(wrapper.text()).not.toContain('待核对历史料号')
        expect(wrapper.get(batch).attributes('disabled')).toBeUndefined()
      } finally { wrapper.unmount() }
    })
  })

  it('历史 A1 只读，展示保护原因且不提供发起写入的入口', async () => {
    const root = project({ id: 'root', code: 'P701791', name: '测试历史' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([{ projectId: root.id, kind: 'Master', materialId: 'material', materialCode: '03021111111' }])
    api.previewProjectBomU9Sync.mockResolvedValue({ state: 'HistoricalReadOnly', componentCount: 0, writePreview: null })
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true } })
    try {
      await flushPromises()
      const cell = wrapper.get('.is-master-row td:last-child')
      expect(cell.text()).toBe('已关联历史料号')
      expect(cell.attributes('title')).toContain('后续新增明细经审批发布后同步')
      expect(cell.find('button').exists()).toBe(false)
      expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('选中子项目只显示并读取该项目，切回主项目恢复完整总览', async () => {
    const root = project({ id: 'root', code: 'ROOT', name: '主项目' })
    const first = project({ id: 'first', code: 'CHILD-1', name: '子项目一', parentProjectId: 'root', rootProjectId: 'root' })
    const second = project({ id: 'second', code: 'CHILD-2', name: '子项目二', parentProjectId: 'root', rootProjectId: 'root' })
    const unrelated = project({ id: 'other', code: 'OTHER', name: '其他主项目' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, first, second, unrelated], token: 'token', editable: true } })
    await flushPromises()
    expect(wrapper.findAll('.is-master-row')).toHaveLength(3)
    for (const selected of [first, second]) {
      api.listBom.mockClear()
      await wrapper.setProps({ project: selected })
      await flushPromises()
      expect(wrapper.findAll('tbody tr')).toHaveLength(4)
      expect(wrapper.findAll('.is-master-row').map(row => row.text())).toEqual([expect.stringContaining(selected.code)])
      expect(wrapper.text()).toContain('缺少 1 个一级料号')
      expect(api.listBom.mock.calls.map(call => call[0])).toEqual([selected.id, selected.id, selected.id])
      for (const label of ['标准件BOM', '非标件BOM', '电气件BOM']) {
        expect(wrapper.find(`button[aria-label="进入${selected.code}的${label}"]`).exists()).toBe(true)
      }
    }
    await wrapper.setProps({ project: root })
    await flushPromises()
    expect(wrapper.findAll('.is-master-row')).toHaveLength(3)
    expect(wrapper.findAll('tbody tr')).toHaveLength(12)
    expect(wrapper.text()).not.toContain('OTHER')
    wrapper.unmount()
  })

  it('快速切换子项目时，较晚返回的旧请求不覆盖当前项目状态', async () => {
    const root = project({ id: 'root', code: 'ROOT', name: '主项目' })
    const first = project({ id: 'first', code: 'CHILD-1', name: '子项目一', parentProjectId: 'root', rootProjectId: 'root' })
    const second = project({ id: 'second', code: 'CHILD-2', name: '子项目二', parentProjectId: 'root', rootProjectId: 'root' })
    let failFirst!: (reason: Error) => void
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockImplementation((id: string) => id === first.id ? new Promise<[]>((_resolve, reject) => { failFirst = reject }) : Promise.resolve([]))
    api.listProjectBomHeaders.mockResolvedValue([])
    const wrapper = mount(BomHierarchyOverview, { props: { project: first, projects: [root, first, second], token: 'token' } })
    await wrapper.setProps({ project: second })
    await flushPromises()
    expect(wrapper.get('[aria-label="刷新多级BOM"]').attributes('disabled')).toBeUndefined()
    failFirst(new Error('旧子项目读取失败'))
    await flushPromises()
    expect(wrapper.findAll('.is-master-row')).toHaveLength(1)
    expect(wrapper.get('.is-master-row').text()).toContain(second.code)
    expect(wrapper.text()).not.toContain(first.code)
    expect(wrapper.find('[role="alert"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('automatically refreshes failed applications and rechecks BOM after U9 recovers without browser writes', async () => {
    vi.useFakeTimers()
    const root = project({ id: 'root', code: 'P700013', name: '项目' })
    const header = { projectId: 'root', kind: 'Master', materialId: 'material', materialCode: '03011000001', rowVersion: 1, automaticStatus: 'Failed' }
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([header])
    api.previewProjectBomU9Sync.mockRejectedValue(new Error('U9不可达'))
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true } })
    try {
      await flushPromises()
      expect(wrapper.text()).toContain('检查失败')
      expect(wrapper.get('.bom-overview__reason').text()).toContain('U9不可达')
      expect(wrapper.find('.bom-overview__sync').exists()).toBe(false)
      api.listProjectBomHeaders.mockResolvedValue([{ ...header, automaticStatus: 'Completed' }])
      await vi.advanceTimersByTimeAsync(5000)
      await flushPromises()
      expect(wrapper.text()).toContain('已自动批准')
      api.previewProjectBomU9Sync.mockResolvedValue({ state: 'UpToDate', componentCount: 1 })
      await vi.advanceTimersByTimeAsync(25000)
      await flushPromises()
      expect(wrapper.text()).toContain('已同步')
      expect(wrapper.text()).not.toContain('检查失败')
      expect(api.retryProjectBomHeaderAutomatic).not.toHaveBeenCalled()
      expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    } finally {
      wrapper.unmount()
      vi.useRealTimers()
    }
  })

  it('keeps the healthy projects visible when one child BOM version request fails', async () => {
    const root = project({ id: 'root', code: 'P700004', name: '主项目' })
    const first = project({ id: 'first', code: 'P700004-1', name: '子项目一', parentProjectId: 'root', rootProjectId: 'root' })
    const second = project({ id: 'second', code: 'P700004-2', name: '子项目二', parentProjectId: 'root', rootProjectId: 'root' })
    api.listBom.mockResolvedValue([item('A', '物料')])
    api.listProjectBomHeaders.mockResolvedValue([])
    api.listBomVersions.mockImplementation(async (projectId: string) => {
      if (projectId === 'second') throw new Error('PLM服务发生内部错误')
      return []
    })
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, first, second], token: 'token', editable: true } })
    await flushPromises()

    expect(wrapper.text()).toContain('部分项目BOM读取失败：P700004-2')
    expect(wrapper.text()).toContain('P700004-2 · 子项目二：BOM版本：PLM服务发生内部错误')
    expect(wrapper.findAll('tbody tr')).toHaveLength(9)
    expect(wrapper.text()).toContain('P700004-1')
    expect(wrapper.text()).toContain('缺少 2 个一级料号')

    api.listBomVersions.mockResolvedValue([])
    await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
    await flushPromises()
    expect(wrapper.text()).not.toContain('部分项目BOM读取失败')
    expect(wrapper.text()).toContain('缺少 3 个一级料号')
    wrapper.unmount()
  })

  it('applies the toolbar action to every project and keeps it synchronized with individual row actions', async () => {
    const root = project({ id: 'root', code: 'ROOT', name: '主项目' })
    const child = project({ id: 'child', code: 'CHILD', name: '子项目', parentProjectId: 'root', rootProjectId: 'root' })
    const grandchild = project({ id: 'grandchild', code: 'GRANDCHILD', name: '下级项目', parentProjectId: 'child', rootProjectId: 'root' })
    api.listBom.mockResolvedValue([item('A', '物料')])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, child, grandchild], token: 'token', editable: true } })
    await flushPromises()
    expect(wrapper.findAll('tbody tr')).toHaveLength(12)
    expect(wrapper.findAll('.is-master-row')).toHaveLength(3)
    expect(wrapper.get('[aria-label="折叠CHILD的三类BOM"] .pdm-bom-structure-arrow').attributes('aria-hidden')).toBe('true')
    expect(wrapper.text()).toContain('缺少 3 个一级料号')
    expect(wrapper.find('[aria-label="进入CHILD的标准件BOM"]').exists()).toBe(true)
    const masterCell = (id: string) => wrapper.get(`[data-overview-key="${id}-Master"] td:nth-child(2)`)
    await masterCell('child').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(9)
    expect(wrapper.get('[aria-label="展开CHILD的三类BOM"]').attributes('aria-expanded')).toBe('false')
    const toolbarToggle = wrapper.get('[aria-label="折叠全部三类BOM"]')
    expect(toolbarToggle.element.nextElementSibling?.getAttribute('aria-label')).toBe('刷新多级BOM')
    expect(toolbarToggle.attributes('aria-expanded')).toBe('true')
    await toolbarToggle.trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    expect(wrapper.findAll('.is-master-row')).toHaveLength(3)
    expect(wrapper.get('[aria-label="展开全部三类BOM"]').attributes('aria-expanded')).toBe('false')
    await masterCell('root').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(6)
    expect(wrapper.get('[aria-label="折叠ROOT的三类BOM"]').attributes('aria-expanded')).toBe('true')
    expect(wrapper.get('[aria-label="展开CHILD的三类BOM"]').attributes('aria-expanded')).toBe('false')
    await masterCell('child').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(9)
    await wrapper.get('[aria-label="折叠ROOT的三类BOM"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(6)
    await masterCell('child').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    expect(api.readBomHierarchyOverview).toHaveBeenCalledTimes(1)
    await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    expect(wrapper.text()).toContain('缺少 3 个一级料号')
    await wrapper.get('[aria-label="展开全部三类BOM"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(12)
    expect(wrapper.get('[aria-label="折叠CHILD的三类BOM"]').attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('[aria-label="进入ROOT的标准件BOM"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="进入GRANDCHILD的电气件BOM"]').exists()).toBe(true)
    expect(api.readBomHierarchyOverview).toHaveBeenCalledTimes(2)
    for (const id of ['root', 'child', 'grandchild']) await masterCell(id).trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    await wrapper.get('[aria-label="展开全部三类BOM"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(12)
    await wrapper.get('[aria-label="折叠全部三类BOM"]').trigger('click')
    await masterCell('child').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(6)
    await wrapper.get('[aria-label="折叠全部三类BOM"]').trigger('click')
    expect(wrapper.findAll('tbody tr')).toHaveLength(3)
    expect(api.readBomHierarchyOverview).toHaveBeenCalledTimes(2)
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    expect(api.retryProjectBomHeaderAutomatic).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it.each(['Master', 'Standard'])('keeps a child expanded before and after its %s receives a material code', async kind => {
    const root = project({ id: 'root', code: 'ROOT', name: '主项目' })
    const child = project({ id: 'child', code: 'CHILD', name: '子项目', parentProjectId: 'root', rootProjectId: 'root' })
    let materialCode: string | undefined
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockImplementation(async (projectId: string) => projectId === 'child'
      ? [{ projectId, kind, materialId: 'draft', materialCode, rowVersion: 1 }] : [])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, child], token: 'token' } })
    await flushPromises()
    expect(wrapper.findAll('tbody tr')).toHaveLength(8)
    materialCode = '02011000001'
    await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('tbody tr')).toHaveLength(8)
    expect(wrapper.get('[aria-label="折叠CHILD的三类BOM"]').attributes('aria-expanded')).toBe('true')
    wrapper.unmount()
  })

  it.each([
    ['已发布', '2026-09-08T08:21:00Z', undefined, '2026-09-08T08:21:00Z'],
    ['已发布', '2026-09-08T08:21:00Z', '2026-09-09T08:00:00Z', '2026-09-09T08:00:00Z'],
    ['已发布', '2026-09-09T08:21:00Z', '2026-09-08T08:00:00Z', '2026-09-09T08:21:00Z'],
    ['审批中', '2026-09-08T08:21:00Z', undefined, undefined],
    ['发布失败', '2026-09-08T08:21:00Z', undefined, undefined],
    ['已发布', undefined, undefined, undefined],
  ])('shows 未发布/长交期发布/正式发布 and only completed long-lead release dates (%s, %s)', async (state, publishedAt, formalAt, expectedAt) => {
    const root = project({ id: 'root', code: 'P-ROOT', name: '设备' })
    api.listBom.mockResolvedValue([item('A', '测试物料')])
    api.listProjectBomHeaders.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue(formalAt ? [{ kind: 'Standard', state: 'Released', versionNumber: 1, label: 'S-V01', releasedAt: formalAt }] : [])
    api.listReleasePackages.mockResolvedValue([{ scope: 'StandardLongLead', state, publishedAt }])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token' } })
    await flushPromises()
    const rows = wrapper.findAll('tbody tr')
    const date = expectedAt ? new Date(expectedAt).toLocaleString('zh-CN', { hour12: false }) : '—'
    expect(rows[0].findAll('td')[8].text()).toBe(date)
    expect(rows[1].findAll('td')[8].text()).toBe(date)
    expect(rows[0].findAll('td')[6].text()).toBe('未发布')
    expect(rows[1].findAll('td')[6].text()).toBe(formalAt ? '正式发布' : state === '已发布' ? '长交期发布' : '未发布')
    expect(rows[2].findAll('td')[8].text()).toBe('—')
    expect(rows[3].findAll('td')[8].text()).toBe('—')
    wrapper.unmount()
  })

  it('aggregates 长交期发布 and 正式发布 across the three category BOMs for the master row', async () => {
    const root = project({ id: 'root', code: 'P-ROOT', name: '设备' })
    api.listBom.mockResolvedValue([item('A', '测试物料')])
    api.listProjectBomHeaders.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listReleasePackages.mockResolvedValue([
      { scope: 'StandardLongLead', state: '已发布', publishedAt: '2026-09-08T08:21:00Z' },
      { scope: 'NonStandardLongLead', state: '已发布', publishedAt: '2026-09-08T09:21:00Z' },
      { scope: 'ElectricalLongLead', state: '审批中', publishedAt: '2026-09-08T10:21:00Z' },
    ])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token' } })
    await flushPromises()
    let rows = wrapper.findAll('tbody tr')
    expect(rows[1].findAll('td')[6].text()).toBe('长交期发布')
    expect(rows[1].findAll('td')[8].text()).toBe(new Date('2026-09-08T08:21:00Z').toLocaleString('zh-CN', { hour12: false }))
    expect(rows[2].findAll('td')[6].text()).toBe('长交期发布')
    expect(rows[3].findAll('td')[6].text()).toBe('未发布')
    expect(rows[0].findAll('td')[6].text()).toBe('未发布')

    api.listReleasePackages.mockResolvedValue([
      { scope: 'StandardLongLead', state: '已发布', publishedAt: '2026-09-08T08:21:00Z' },
      { scope: 'NonStandardLongLead', state: '已发布', publishedAt: '2026-09-08T09:21:00Z' },
      { scope: 'ElectricalLongLead', state: '已发布', publishedAt: '2026-09-08T10:21:00Z' },
    ])
    await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
    await flushPromises()
    rows = wrapper.findAll('tbody tr')
    expect(rows[0].findAll('td')[6].text()).toBe('长交期发布')

    api.listBomVersions.mockResolvedValue([
      { kind: 'Standard', state: 'Released', versionNumber: 1, label: 'S-V01' },
      { kind: 'NonStandard', state: 'Released', versionNumber: 1, label: 'N-V01' },
      { kind: 'Electrical', state: 'Released', versionNumber: 1, label: 'E-V01' },
    ])
    await wrapper.get('[aria-label="刷新多级BOM"]').trigger('click')
    await flushPromises()
    rows = wrapper.findAll('tbody tr')
    expect(rows[0].findAll('td')[6].text()).toBe('正式发布')
    expect(rows[3].findAll('td')[6].text()).toBe('正式发布')
    wrapper.unmount()
  })

  it('opens the selected project and category even for an empty read-only BOM', async () => {
    const root = project({ id: 'root', code: 'P-ROOT', name: '产线' })
    const child = project({ id: 'child', code: 'P-CHILD', name: '设备', parentProjectId: 'root', rootProjectId: 'root' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, child], token: 'token', editable: false } })
    await flushPromises()
    expect(wrapper.get('button[aria-label="折叠P-CHILD的三类BOM"]').attributes('aria-expanded')).toBe('true')
    for (const [label, kind] of [['标准件BOM', 'Standard'], ['非标件BOM', 'NonStandard'], ['电气件BOM', 'Electrical']]) {
      await wrapper.get(`button[aria-label="进入P-CHILD的${label}"]`).trigger('click')
      expect(wrapper.emitted('openBom')?.at(-1)).toEqual(['child', kind])
    }
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('shows one status row per hierarchy BOM without rendering material details', async () => {
    const root = project({ id: 'root', code: 'P-0301', name: '装配产线', rootProjectId: 'root', bomItemCategoryCode: '0301' })
    const child = project({ id: 'child', code: 'P-0302-01', name: '上料设备', parentProjectId: 'root', rootProjectId: 'root', childSequence: 1, bomItemCategoryCode: '0302' })
    api.listBom.mockImplementation(async (projectId: string, kind: string) => kind === 'Standard' ? [item(`${projectId}-WORK`, '工作区物料')] : [])
    api.listBomVersions.mockImplementation(async (projectId: string) => projectId === 'root' ? [{
      id: 'released-standard', projectId: 'root', kind: 'Standard', versionNumber: 2, label: 'S-V02', state: 'Released',
      items: [item('STD-001', '正式版物料')], createdBy: 'admin', createdAt: '2026-08-22', updatedBy: 'admin', updatedAt: '2026-08-22', releasedAt: '2026-08-22T08:00:00Z',
    }] : [])
    api.listProjectBomHeaders.mockImplementation(async (projectId: string) => [
      { projectId, kind: 'Master', materialId: `${projectId}-master`, materialCode: `${projectId.toUpperCase()}-M`, materialName: '项目主BOM', categoryCode: projectId === 'root' ? '0301' : '0302', approvalStatus: 'Approved', rowVersion: 1 },
      { projectId, kind: 'Standard', parentKind: 'Master', materialId: `${projectId}-standard`, materialCode: `${projectId.toUpperCase()}-S`, materialName: '标准件BOM', categoryCode: '0201', approvalStatus: 'Approved', rowVersion: 1 },
      { projectId, kind: 'NonStandard', parentKind: 'Master', materialId: `${projectId}-non-standard`, materialName: '非标件BOM申请', categoryCode: '0201', approvalStatus: 'Draft', rowVersion: 1 },
      { projectId, kind: 'Electrical', parentKind: 'Master', rowVersion: 0 },
    ])

    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root, child], token: 'token' } })
    await flushPromises()

    expect(wrapper.get('[aria-label="BOM多级总览"]').text()).toContain('P-0301')
    expect(wrapper.text()).toContain('装配产线')
    expect(wrapper.text()).toContain('P-0302-01')
    expect(wrapper.text()).toContain('上料设备')
    expect(wrapper.text()).toContain('本级BOM料号')
    expect(wrapper.text()).toContain('上级BOM料号')
    expect(wrapper.text()).toContain('待同步')
    expect(wrapper.text()).toContain('待BOM发布')
    expect(wrapper.findAll('tbody tr')).toHaveLength(8)
    const rootMaster = wrapper.findAll('tbody tr').find(row => row.text().includes('P-0301') && row.text().includes('三类汇总'))
    expect(rootMaster?.text()).toContain('ROOT-M')
    expect(rootMaster?.text()).toContain('项目主BOM')
    expect(rootMaster?.findAll('td')[4].text()).toBe('2')
    expect(rootMaster?.findAll('td')[7].text()).toBe('正常')
    const rootStandard = wrapper.findAll('tbody tr').find(row => row.text().includes('标准件BOM') && row.text().includes('S-V02'))
    expect(rootStandard?.text()).toContain('0201')
    expect(rootStandard?.text()).toContain('1')
    expect(rootStandard?.text()).toContain('ROOT-S')
    expect(rootStandard?.text()).toContain('ROOT-M')
    expect(rootStandard?.text()).toContain('S-V02')
    expect(rootStandard?.text()).toContain('正式发布')
    const childStandard = wrapper.findAll('tbody tr').find(row => row.text().includes('标准件BOM') && row.text().includes('工作区'))
    expect(childStandard?.text()).toContain('工作区')
    expect(childStandard?.text()).toContain('未发布')
    expect(wrapper.text()).not.toContain('STD-001')
    expect(wrapper.text()).not.toContain('root-WORK')
    expect(wrapper.text()).not.toContain('正式版物料')
    expect(wrapper.text()).not.toContain('工作区物料')
    expect(wrapper.text()).not.toContain('归属主BOM')
    expect(wrapper.find('.bom-overview__header').exists()).toBe(false)
    expect(wrapper.find('input[type="search"]').exists()).toBe(false)
    expect(wrapper.findAll('.bom-overview__link')).toHaveLength(6)
    expect(wrapper.findAll('button')).toHaveLength(11)
    expect(wrapper.find('th button[aria-label="查看同步记录"]').exists()).toBe(true)
    expect(wrapper.get('button[aria-label="刷新多级BOM"]').text()).toBe('刷新')
  })

  it('refreshes cached BOM data and U9 state without writes and blocks repeat clicks', async () => {
    const root = project({ id: 'root', code: 'P-0302', name: '设备', rootProjectId: 'root' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([{ projectId: 'root', kind: 'Master', materialCode: 'ROOT-M', rowVersion: 1 }])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: false } })
    await flushPromises()
    const previews = api.previewProjectBomU9Sync.mock.calls.length
    let finish!: (value: BomItem[]) => void
    api.listBom.mockImplementationOnce(() => new Promise<BomItem[]>(resolve => { finish = resolve }))
    const button = wrapper.get('button[aria-label="刷新多级BOM"]')
    await button.trigger('click')
    expect(button.attributes('disabled')).toBeDefined()
    expect(button.text()).toBe('刷新')
    await button.trigger('click')
    expect(api.listBom).toHaveBeenCalledTimes(6)
    finish([item('NEW', '新物料')])
    await flushPromises()
    expect(button.attributes('disabled')).toBeUndefined()
    expect(api.listBomVersions).toHaveBeenCalledTimes(2)
    expect(api.listProjectBomHeaders).toHaveBeenCalledTimes(2)
    expect(api.previewProjectBomU9Sync.mock.calls.length).toBe(previews)
    expect(previews).toBe(0)
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    expect(wrapper.findAll('tbody tr')[1].findAll('td')[4].text()).toBe('1')
    api.listBom.mockRejectedValueOnce(new Error('刷新失败测试'))
    await button.trigger('click')
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toContain('部分项目BOM读取失败：P-0302')
    expect(wrapper.text()).toContain('P-0302 · 设备：标准件BOM：刷新失败测试')
    expect(button.attributes('disabled')).toBeUndefined()
  })

  it('does not reload the hierarchy when background summaries only replace non-hierarchy fields', async () => {
    const root = project({
      id: 'root', code: 'P-0302', name: '气密设备', rootProjectId: 'root',
      bomItemCategoryCode: '0302', documentCount: 7, modelDocumentCount: 4, drawingDocumentCount: 3,
    })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token' } })
    await flushPromises()
    expect(api.listBom).toHaveBeenCalledTimes(3)

    const refreshedSummary = { ...root, documentCount: 8, modelDocumentCount: 5 }
    await wrapper.setProps({ project: refreshedSummary, projects: [refreshedSummary] })
    await flushPromises()

    expect(api.listBom).toHaveBeenCalledTimes(3)
    expect(api.listBomVersions).toHaveBeenCalledTimes(1)
    expect(api.listProjectBomHeaders).toHaveBeenCalledTimes(1)
    expect(wrapper.findAll('tbody tr')).toHaveLength(4)
  })

  it('旧版权限摘要缺少写入授权时保留只读状态', async () => {
    const root = project({ id: 'root', code: 'P-0302', name: '气密设备', rootProjectId: 'root', bomItemCategoryCode: '0302' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([
      { projectId: 'root', kind: 'Master', rowVersion: 0 }, { projectId: 'root', kind: 'Standard', parentKind: 'Master', rowVersion: 0 },
      { projectId: 'root', kind: 'NonStandard', parentKind: 'Master', rowVersion: 0 }, { projectId: 'root', kind: 'Electrical', parentKind: 'Master', rowVersion: 0 },
    ])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()

    expect(wrapper.text()).toContain('缺少 1 个一级料号')
    expect(wrapper.text()).toContain('自动流程')
    expect(wrapper.findAll('tbody tr')[0].text()).toContain('设备 0302')
    expect(wrapper.findAll('tbody tr')[1].text()).toContain('0201')
    expect(wrapper.findAll('.bom-overview__generation button').map(button => button.text())).toEqual(['折叠', '刷新'])
  })

  it('excludes the main project category BOMs when child projects exist', async () => {
    const root = project({ id: 'root', code: 'P-0302', name: '气密设备', rootProjectId: 'root', bomItemCategoryCode: '0302' })
    const child = project({ id: 'child', code: 'P-0302-1', name: '泵组单元', parentProjectId: 'root', rootProjectId: 'root', childSequence: 1, bomItemCategoryCode: '0302' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockImplementation(async (projectId: string) => [
      { projectId, kind: 'Master', rowVersion: 0 },
      { projectId, kind: 'Standard', parentKind: 'Master', rowVersion: 0 },
      { projectId, kind: 'NonStandard', parentKind: 'Master', rowVersion: 0 },
      { projectId, kind: 'Electrical', parentKind: 'Master', rowVersion: 0 },
    ])
    const wrapper = mount(BomHierarchyOverview, {
      props: { project: root, projects: [root, child], token: 'token', editable: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('缺少 2 个一级料号')
    const rootRows = wrapper.findAll('tbody tr').slice(0, 4)
    expect(rootRows[0].text()).toContain('待申请')
    expect(rootRows.slice(1).every(row => row.text().includes('不生成'))).toBe(true)
    expect(wrapper.findAll('.bom-overview__generation button').map(button => button.text())).toEqual(['折叠', '刷新'])
  })

  it('shows an unfinished automatic empty-BOM creation without requiring a second manual operation', async () => {
    const root = project({ id: 'root', code: 'P700001', name: '气密设备', rootProjectId: 'root', bomItemCategoryCode: '0302' })
    api.listBom.mockImplementation(async (_projectId: string, kind: string) => kind === 'Standard' ? [item('01020000057', '阀岛')] : [])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([
      { projectId: 'root', kind: 'Master', materialId: 'material-master', materialCode: '03020000009', rowVersion: 1, applicationStatus: 'Approved' },
      { projectId: 'root', kind: 'Standard', parentKind: 'Master', materialId: 'material-standard', materialCode: '02010000101', rowVersion: 1, applicationStatus: 'Approved' },
      { projectId: 'root', kind: 'NonStandard', parentKind: 'Master', materialId: 'material-nonstandard', materialCode: '02010000116', rowVersion: 1, applicationStatus: 'Approved' },
      { projectId: 'root', kind: 'Electrical', parentKind: 'Master', materialId: 'material-electrical', materialCode: '02010000117', rowVersion: 1, applicationStatus: 'Approved' },
    ])
    api.previewProjectBomU9Sync.mockResolvedValue({ projectId: 'root', kind: 'Master', itemCode: '03020000009', componentCount: 0, state: 'CreateRequired', writePreview: {
      operation: 0, path: '/webapi/BOM/Create', requestPreview: '[]', requestSha256: 'sha-1', baselineSha256: 'base-1',
      requiredConfirmation: '创建 03020000009/A1', addedComponentCount: 0, retainedHistoricalComponentCount: 0, generatedAt: '2026-08-24T12:00:00Z',
    } })
    api.executeProjectBomU9Sync.mockResolvedValue({})
    vi.spyOn(ElMessageBox, 'confirm')
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()

    expect(wrapper.text()).toContain('U9C料品')
    expect(wrapper.text()).toContain('U9C BOM')
    expect(wrapper.text()).toContain('已回写')
    expect(wrapper.text()).toContain('待首个正式子件')
    expect(api.previewProjectBomU9Sync).toHaveBeenCalledWith('root', 'Master', 'token')
    await wrapper.find('button.bom-overview__sync').trigger('click')
    await flushPromises()
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    expect(ElMessageBox.confirm).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('待首个正式子件')
  })

  it('shows the automatic empty-BOM result without requiring a second operation', async () => {
    const root = project({ id: 'root', code: 'P700001', name: '气密设备', rootProjectId: 'root', bomItemCategoryCode: '0302' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([
      { projectId: 'root', kind: 'Master', materialId: 'material-master', materialCode: '03020000009', rowVersion: 1, applicationStatus: 'Approved' },
    ])
    api.previewProjectBomU9Sync.mockResolvedValue({
      projectId: 'root', kind: 'Master', itemCode: '03020000009', componentCount: 0,
      state: 'AwaitingApproval', writePreview: null,
    })
    const wrapper = mount(BomHierarchyOverview, {
      props: { project: root, projects: [root], token: 'token', editable: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    expect(api.previewProjectBomU9Sync).toHaveBeenCalledWith('root', 'Master', 'token')
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('待BOM审核')
  })

  it('shows the PLM total, U9C total, and upload delta before synchronization', async () => {
    const root = project({ id: 'root', code: 'P700005-3', name: '测试项目', rootProjectId: 'root', bomItemCategoryCode: '0302' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([
      { projectId: 'root', kind: 'Standard', parentKind: 'Master', materialId: 'material-standard', materialCode: '02011000000', rowVersion: 1, applicationStatus: 'Approved' },
    ])
    api.previewProjectBomU9Sync.mockImplementation(async (_projectId: string, kind: string) => kind === 'Standard' ? ({
      projectId: 'root', kind, itemCode: '02011000000', componentCount: 1, state: 'ModifyRequired',
      writePreview: {
        operation: 1, path: '/webapi/BOM/Modify', requestPreview: '[]', requestSha256: 'sha-1', baselineSha256: 'base-1',
        requiredConfirmation: '修改 02011000000/A1', addedComponentCount: 1, retainedHistoricalComponentCount: 1,
        quantityReconciliations: [{ itemCode: '01020000056', issueUomCode: '001', parentQty: 1, plmApprovedTotal: 4, u9ExistingTotal: 1, uploadDelta: 3 }],
        generatedAt: '2026-09-05T08:00:00Z',
      },
    }) : ({ projectId: 'root', kind, itemCode: '', componentCount: 0, state: 'UpToDate', writePreview: null }))
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue(new Error('cancel'))
    const wrapper = mount(BomHierarchyOverview, {
      props: { project: root, projects: [root], token: 'token', editable: true },
      global: { plugins: [ElementPlus] },
    })
    await flushPromises()

    await wrapper.get('button.bom-overview__sync').trigger('click')
    await flushPromises()

    expect(confirm).toHaveBeenCalledWith(
      expect.objectContaining({ type: expect.any(Object) }),
      '确认同步审核通过的子件', expect.any(Object),
    )
    const preview = mount({ render: () => confirm.mock.calls[0]![0] as VNode })
    expect(preview.get('table[aria-label="完整数量核对"] tbody tr').findAll('td').map(cell => cell.text())).toEqual(['01020000056', '001', '1', '4', '1', '+3'])
    expect(preview.get('details').attributes('open')).toBeDefined()
    preview.unmount()
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
  })

  it.each([true, false])('未核实的电气件首先展示复核原因，已允许手工预览 %s', async allowed => {
    const root = project({ id: 'root', code: 'P702248', name: '9625拧紧设备' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([{ projectId: 'root', kind: 'Electrical', materialCode: '02011000003', materialId: 'electrical', rowVersion: 1 }])
    const message = '上次 U9C 写入未获得完整回执。'
    api.previewProjectBomU9Sync.mockResolvedValue({ projectId: 'root', kind: 'Electrical', itemCode: '02011000003', componentCount: 34,
      state: 'ReviewRequired', message, writePreview: allowed ? { operation: 0, requestSha256: 'sha', requiredConfirmation: '创建 02011000003/A1' } : null })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue(new Error('cancel'))
    const alert = vi.spyOn(ElMessageBox, 'alert').mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.alert>>)
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true }, global: { plugins: [ElementPlus] } })
    try {
      await flushPromises()
      const button = wrapper.get('button.bom-overview__sync')
      expect(button.text()).toBe('待人工复核')
      expect(button.attributes('title')).toBe(message)
      await button.trigger('click')
      await flushPromises()
      expect(allowed ? confirm : alert).toHaveBeenCalledWith(expect.stringContaining(message), expect.stringContaining('02011000003'), expect.any(Object))
      expect(confirm).toHaveBeenCalledTimes(allowed ? 1 : 0)
      expect(button.text()).toBe('待人工复核')
      expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    } finally { wrapper.unmount() }
  })

  it('previews reductions and deletions and does not write when cancelled', async () => {
    const root = project({ id: 'root', code: 'P700005-3', name: '测试项目', rootProjectId: 'root' })
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([{ projectId: 'root', kind: 'Standard', materialCode: '02011000000', materialId: 'standard', rowVersion: 1 }])
    api.previewProjectBomU9Sync.mockResolvedValue({ projectId: 'root', kind: 'Standard', itemCode: '02011000000', componentCount: 1, state: 'ModifyRequired',
      writePreview: { requestSha256: 'sha', requiredConfirmation: '修改 02011000000/A1', quantityReconciliations: [],
        componentChanges: [{ sequence: 140, itemCode: '01021000007', change: '修改', previousQuantity: 12, quantity: 8 },
          { sequence: 10, itemCode: '01020000056', change: '删除', previousQuantity: 4, quantity: 0 }] } })
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue(new Error('cancel'))
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true } })
    await flushPromises()
    await wrapper.get('button.bom-overview__sync').trigger('click')
    await flushPromises()
    const preview = mount({ render: () => confirm.mock.calls[0]![0] as VNode })
    const rows = preview.findAll('table[aria-label="本次子件变更"] tbody tr')
    expect(rows[0]!.findAll('td').map(cell => cell.text())).toEqual(['修改', '140', '01021000007', '12', '8', '-4'])
    expect(rows[1]!.findAll('td').map(cell => cell.text())).toEqual(['删除', '10', '01020000056', '4', '0', '-4'])
    expect(preview.text()).toContain('不删除整张BOM')
    expect(preview.text()).toContain('减量/删除前记录快照')
    preview.unmount()
    expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    confirm.mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    await wrapper.get('button.bom-overview__sync').trigger('click')
    await flushPromises()
    expect(api.executeProjectBomU9Sync).toHaveBeenCalledWith('root', 'Standard', 'sha', '修改 02011000000/A1', 'token')
    wrapper.unmount()
  })

  it('失败状态显示原因，仅确认后重试原申请，取消和只读查看不发起写入', async () => {
    const root = project({ id: 'root', code: 'P700005-4', name: '项目', rootProjectId: 'root', effectiveProjectPermissions: masterPermissions })
    const header = { projectId: 'root', kind: 'Master', materialId: 'material', rowVersion: 1,
      applicationId: 'application', applicationStatus: 'Pending', applicationRowVersion: 3,
      automaticStatus: 'Failed', automaticMessage: 'U9C客户参照查询请求超时。', canRetryAutomatic: true }
    api.listBom.mockResolvedValue([])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([header])
    const confirm = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValue('cancel')
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true } })
    await flushPromises()
    expect(wrapper.text()).toContain('失败待重试')
    expect(wrapper.text()).toContain('未同步')
    expect(wrapper.text()).not.toContain('自动处理中')
    const retry = wrapper.get('[aria-label="重试 P700005-4 Master 料号自动处理"]')
    expect(retry.element.parentElement?.title).toContain('客户参照查询请求超时')
    await retry.trigger('click')
    await flushPromises()
    expect(api.retryProjectBomHeaderAutomatic).not.toHaveBeenCalled()
    confirm.mockResolvedValue('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
    api.retryProjectBomHeaderAutomatic.mockResolvedValue({ ...header, automaticStatus: 'Queued', automaticMessage: '已进入队列', canRetryAutomatic: false, applicationStatus: 'Approved' })
    await retry.trigger('click')
    await flushPromises()
    expect(api.retryProjectBomHeaderAutomatic).toHaveBeenCalledWith('root', 'Master', 'application', 3, 'token')
    expect(wrapper.text()).toContain('已批准待同步')
    expect(wrapper.find('[aria-label="重试 P700005-4 Master 料号自动处理"]').exists()).toBe(false)
    wrapper.unmount()
    const revoked = { ...root, effectiveProjectPermissions: [...masterPermissions.filter(code => code !== 'bom.master.apply'), 'bom.edit'] }
    const readonly = mount(BomHierarchyOverview, { props: { project: revoked, projects: [revoked], token: 'token', editable: false } })
    await flushPromises()
    expect(readonly.text()).toContain('失败待重试')
    expect(readonly.find('[aria-label="重试 P700005-4 Master 料号自动处理"]').exists()).toBe(false)
    readonly.unmount()
  })

  it('已发布版本缺料号时把U9C BOM状态显示为待补料号清单，不把原文报错挂成失败', async () => {
    const root = project({ id: 'root', code: 'P700010', name: '项目', rootProjectId: 'root' })
    const header = { projectId: 'root', kind: 'Standard', materialId: 'material', materialCode: '02011000003', rowVersion: 1 }
    api.listBom.mockResolvedValue([item('A', '测试物料')])
    api.listBomVersions.mockResolvedValue([])
    api.listProjectBomHeaders.mockResolvedValue([header])
    api.previewProjectBomU9Sync.mockRejectedValue(new Error('BOM子件 序号75 气缸 尚未完成分类或料号确认，不能同步到U9C。'))
    api.listU9SyncBlockers.mockResolvedValue([
      { sequence: 75, category: '标准件', materialCode: '01021000019', name: '气缸', reason: '尚未完成分类或料号确认' },
      { sequence: 1, category: '非标件', materialCode: '', name: '导杆立柱', reason: '尚未生成料品料号（缺料号）' },
    ])
    const wrapper = mount(BomHierarchyOverview, { props: { project: root, projects: [root], token: 'token', editable: true }, global: { plugins: [ElementPlus] } })
    await flushPromises()
    // 只统计该BOM流（标准件）的子件，非标件的缺料号不混进标准件行。
    const cell = wrapper.get('button.bom-overview__sync')
    expect(cell.text()).toBe('待补料号（1）')
    expect(cell.classes()).toContain('is-warning')
    await cell.trigger('click')
    await flushPromises()
    // 提醒以右侧抽屉 + 表格清单展示，不再用弹窗塞一大段文字。
   expect(api.executeProjectBomU9Sync).not.toHaveBeenCalled()
    const drawer = wrapper.get('.pdm-u9-blocker-drawer')
    const rows = drawer.findAll('tbody tr')
    expect(rows).toHaveLength(1)
    expect(rows[0].text()).toContain('75')
    expect(rows[0].text()).toContain('标准件')
    expect(rows[0].text()).toContain('01021000019')
    expect(rows[0].text()).toContain('气缸')
    expect(rows[0].text()).toContain('尚未完成分类或料号确认')
    expect(drawer.text()).not.toContain('导杆立柱')
    expect(drawer.text()).toContain('「U9C BOM」表头旁的同步记录图标')
    expect(drawer.text()).not.toContain('重新发布这张')
    wrapper.unmount()
  })
})
