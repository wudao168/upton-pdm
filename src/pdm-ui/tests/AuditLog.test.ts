import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { describe, expect, it, vi } from 'vitest'
import AuditLog from '../src/components/AuditLog.vue'
import type { AuditEntry } from '../src/types'

const apiMocks = vi.hoisted(() => ({ addProjectManagerNote: vi.fn(), createProjectTodo: vi.fn() }))

vi.mock('../src/api', () => apiMocks)
vi.mock('../src/statusMessage', () => ({ ElMessage: { success: vi.fn(), error: vi.fn(), warning: vi.fn() } }))

describe('AuditLog', () => {
  it('按目标项目权限维护记录与推送待办，撤销授权后停止保存', async () => {
    apiMocks.addProjectManagerNote.mockResolvedValue({})
    const wrapper = mount(AuditLog, { props: {
      entries: [], projectId: 'project-1', token: 'token', projectRecordsOnly: true,
      projects: [{ id: 'project-1', code: 'P01', name: '主项目' }, { id: 'project-2', code: 'P01-1', name: '子项目' }],
      canAddManagerNote: projectId => projectId === 'project-2',
    }, global: { plugins: [ElementPlus] } })

    await wrapper.findAll('button').find(button => button.text() === '新增记录')!.trigger('click')
    const note = document.querySelector<HTMLTextAreaElement>('[aria-label="项目备注内容"]')!
    note.value = '采购风险已同步'
    note.dispatchEvent(new Event('input', { bubbles: true }))
    Array.from(document.querySelectorAll('button')).find(button => button.textContent?.trim() === '保存记录')!.click()
    await flushPromises()

    expect(apiMocks.addProjectManagerNote).toHaveBeenCalledWith('project-2', '采购风险已同步', 'token')
    expect(wrapper.emitted('refresh')).toEqual([[]])

    await wrapper.findAll('button').find(button => button.text() === '新增记录')!.trigger('click')
    await wrapper.setProps({ canAddManagerNote: () => false })
    expect(wrapper.text()).not.toContain('新增记录')
    const save = Array.from(document.querySelectorAll('button')).find(button => button.textContent?.trim() === '保存记录')!
    expect(save.disabled).toBe(true)
    save.click()
    expect(apiMocks.addProjectManagerNote).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })

  it('项目记录只显示备注、待办推送、BOM发布和已完成任务', () => {
    const wrapper = mount(AuditLog, { props: {
      projectRecordsOnly: true,
      projects: [
        { id: 'project-1', code: 'P700001', name: '主项目' },
        { id: 'project-2', code: 'P700001-1', name: '子项目' },
      ],
      entries: [
        { id: 'note', projectId: 'project-1', actor: 'manager', action: 'project.manager-note', entityType: 'Project', entityId: 'project-1', detail: '客户已确认方案', occurredAt: '2026-09-25T08:30:00Z' },
        { id: 'todo', projectId: 'project-1', actor: 'manager', action: 'project.todo.create', entityType: 'Project', entityId: 'project-1', detail: '创建待办并推送给 工程师甲、采购乙；截止 2026-09-30：确认物料到货计划', occurredAt: '2026-09-25T08:30:30Z' },
        { id: 'published', projectId: 'project-2', actor: 'manager', action: 'release-package.publish', entityType: 'ReleasePackage', entityId: 'release-1', detail: 'BOM正式发布', occurredAt: '2026-09-25T08:31:00Z' },
        { id: 'completed', projectId: 'project-2', actor: 'engineer', action: 'project-plan.progress', entityType: 'ProjectPlanTask', entityId: 'task-1', detail: 'P700001；图纸审核；100%', occurredAt: '2026-09-25T08:32:00Z' },
        { id: 'excluded', projectId: 'project-2', actor: 'engineer', action: 'bom.replace', entityType: 'BomItem', entityId: 'bom-1', detail: 'Standard:7', occurredAt: '2026-09-25T08:33:00Z' },
      ],
    } })

    expect(wrapper.text()).toContain('项目经理备注')
    expect(wrapper.text()).toContain('待办推送')
    expect(wrapper.text()).toContain('待办人：工程师甲、采购乙')
    expect(wrapper.text()).toContain('截止日期：2026-09-30')
    expect(wrapper.text()).toContain('确认物料到货计划')
    expect(wrapper.text()).toContain('BOM发布')
    expect(wrapper.text()).toContain('任务完成')
    expect(wrapper.text()).toContain('P700001-1')
    expect(wrapper.text()).not.toContain('Standard:7')
    expect(wrapper.findAll('tbody tr')).toHaveLength(4)
  })

  it('可按关键词筛选主项目及子项目的统一记录', async () => {
    const wrapper = mount(AuditLog, { props: { projectRecordsOnly: true, projects: [
      { id: 'root', code: 'P700001', name: '主项目' },
      { id: 'child', code: 'P700001-1', name: '子项目' },
    ], entries: [
      { id: 'root-note', projectId: 'root', actor: 'manager', action: 'project.manager-note', entityType: 'Project', entityId: 'root', detail: '主项目风险', occurredAt: '2026-09-25T08:30:00Z' },
      { id: 'child-note', projectId: 'child', actor: 'engineer', action: 'project.manager-note', entityType: 'Project', entityId: 'child', detail: '子项目已完成', occurredAt: '2026-09-25T08:31:00Z' },
    ] } })

    await wrapper.get('[aria-label="搜索项目记录"]').setValue('子项目')
    expect(wrapper.text()).toContain('子项目已完成')
    expect(wrapper.text()).not.toContain('主项目风险')
  })

  it('项目日志分列显示内容、待办人和截止日期，只折叠明确关联或唯一同秒的备注与待办', async () => {
    const note = (id: string, detail: string, at: string, projectId = 'root', actor = 'manager'): AuditEntry => ({
      id, actor, entityType: 'Project', entityId: projectId, action: 'project.manager-note', detail, occurredAt: `2026-12-08T08:00:${at}Z`,
    })
    const todo = (id: string, content: string, at: string, relatedProjectNoteId?: string, projectId?: string, actor?: string): AuditEntry => ({
      ...note(id, `创建待办并推送给 采购同事；截止 2026-12-10：${content}`, at, projectId, actor),
      action: 'project.todo.create', relatedProjectNoteId,
    })
    const wrapper = mount(AuditLog, { props: {
      projectRecordsOnly: true, projectLogOnly: true,
      projects: [{ id: 'root', code: 'P700012', name: '主项目' }, { id: 'other', code: 'P700013', name: '其他项目' }],
      entries: [
        note('linked-note', '新记录', '00.000'), todo('linked-todo', '新记录', '03.000', 'linked-note'),
        note('old-note', '旧记录', '04.1000001'), todo('old-todo', '旧记录', '04.2000002'),
        note('ambiguous-note-1', '重复内容', '05.100'), note('ambiguous-note-2', '重复内容', '05.200'), todo('ambiguous-todo', '重复内容', '05.300'),
        note('other-note', '同文跨项目', '06.100', 'other'), todo('other-todo', '同文跨项目', '06.200'),
        note('actor-note', '同文不同人', '07.100', 'root', 'engineer'), todo('actor-todo', '同文不同人', '07.200'),
        note('later-note', '顺序相反', '08.1000002'), todo('earlier-todo', '顺序相反', '08.1000001'),
        note('delayed-note', '跨秒记录', '09.999'), todo('delayed-todo', '跨秒记录', '10.001'),
        note('standalone-note', '仅备注', '11.000'),
        { ...note('no-due-todo', '创建待办并推送给 张三、李四：未填截止日期的待办', '12.000'), action: 'project.todo.create' },
      ],
    } })

    expect(wrapper.findAll('thead th').map(th => th.text())).toEqual(['提交时间', '项目号', '项目名称', '内容', '待办人', '截止日期', '提交人', '记录类型'])
    const rows = wrapper.findAll('tbody tr')
    expect(rows).toHaveLength(15)
    for (const content of ['新记录', '旧记录']) {
      const linked = rows.filter(row => row.text().includes(content))
      expect(linked).toHaveLength(1)
      const cells = linked[0].findAll('td').map(td => td.text())
      expect(cells.slice(1, 6)).toEqual(['P700012', '主项目', content, '采购同事', '2026-12-10'])
      expect(cells[7]).toBe('待办推送')
    }
    const detailCells = (content: string) => rows.find(row => row.text().includes(content))!
      .findAll('td').slice(3, 6).map(td => td.text())
    expect(detailCells('仅备注')).toEqual(['仅备注', '—', '—'])
    expect(detailCells('未填截止日期的待办')).toEqual(['未填截止日期的待办', '张三、李四', '未设置'])
    await wrapper.get('[aria-label="搜索项目记录"]').setValue('采购同事')
    expect(wrapper.findAll('tbody tr')).toHaveLength(7)
    await wrapper.setProps({ entries: [] })
    expect(wrapper.get('tbody td').attributes('colspan')).toBe('8')
    wrapper.unmount()
  })
})
