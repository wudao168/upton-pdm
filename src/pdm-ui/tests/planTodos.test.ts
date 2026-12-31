import { mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import MyTasks from '../src/components/MyTasks.vue'
import { currentPlanTodo, planTodoStatus, type PlanTodoGroup } from '../src/taskNotifications'
import { useNotificationPopups } from '../src/notificationReminders'
import type { ProjectPlan } from '../src/types'

const one = { projectCode: 'P1-1', projectId: 'child', taskId: 't1' }
const two = { projectCode: 'P1-2', projectId: 'other', taskId: 't2' }
const group: PlanTodoGroup = { projectCode: 'P1', items: [one, two], taskName: '机械设计', updatedAt: '2026-12-26T00:00:00Z', daysLeft: 0, dueDate: '2026-12-26' }
const old = { id: 'old', title: '计划到期旧提醒', sourceKey: 'project-plan:t1:d0:20261226', recipient: 'pm', category: 'project-plan', content: '原内容', createdAt: group.updatedAt }
const change = { ...old, id: 'new', sourceKey: 'project-plan-change-stage:r:1', title: '计划变更' }
const render = (groups: PlanTodoGroup[]) => mount(MyTasks, {
  props: { planTodos: groups, notifications: [old, change], tasks: [], locks: [], materialCodeTasks: [], passwordResetTasks: [], pending: false, onRequestRelease: vi.fn(), onForceRelease: vi.fn(), onResetPassword: vi.fn() },
  global: { stubs: { ElDialog: { template: '<div><slot /></div>' } } },
})

describe('计划待办', () => {
  it('到期不弹窗，变更仍按规则提醒', () => {
    const alerts = useNotificationPopups()
    alerts.receive({ notifications: [], popupNotificationIds: [] })
    alerts.receive({ notifications: [old, change], popupNotificationIds: ['old', 'new'] })
    expect(alerts.messages.value.map(m => m.title)).toEqual(['计划变更'])
  })
  it('分组计数、选中具体子项目、组内完工后单项直达、全部完成移出', async () => {
    const wrapper = render([group])
    expect(wrapper.text()).toContain('全部待办（1）')
    expect(wrapper.text()).toContain('计划任务（1）')
    expect(wrapper.text()).not.toContain('计划变更')
    expect(wrapper.text()).not.toContain(old.title)
    await wrapper.get('tbody tr').trigger('click')
    await wrapper.findAll('button').find(b => b.text().includes('P1-2'))!.trigger('click')
    expect(wrapper.emitted('openPlanTask')).toEqual([[two]])
    await wrapper.setProps({ planTodos: [{ ...group, projectCode: one.projectCode, items: [one] }] })
    await wrapper.findAll('[role=tab]').find(b => b.text().startsWith('计划任务'))!.trigger('click')
    await wrapper.get('tbody tr').trigger('click')
    expect(wrapper.emitted('openPlanTask')).toEqual([[two], [one]])
    await wrapper.setProps({ planTodos: [] })
    await wrapper.setProps({ messagesFirst: true })
    await wrapper.get('.pdm-history-toggle input').setValue(true)
    expect(wrapper.text()).not.toContain(old.title)
    expect(wrapper.text()).not.toContain('今天到期')
    expect(wrapper.text()).toContain('计划变更')
    wrapper.unmount()
  })
  it('计划任务按阶段汇总，计数独立于消息，展开后无分页', async () => {
    const wrapper = render(Array.from({ length: 55 }, (_, i) => ({ ...group, rootCode: 'P1', stage: i < 35 ? '设计' : '装配', items: [{ ...one, taskId: String(i) }] })))
    expect(wrapper.text()).toContain('全部待办（55）')
    expect(wrapper.text()).toContain('计划任务（55）')
    expect(wrapper.findAll('.opl-board-card')).toHaveLength(2)
    await wrapper.get('.opl-board-card').trigger('click')
    expect(wrapper.findAll('.opl-board-card')).toHaveLength(35)
    expect(wrapper.find('.pdm-task-pagination').exists()).toBe(false)
    await wrapper.get('.task-drill-heading button').trigger('click')
    expect(wrapper.text()).not.toContain('计划变更')
    await wrapper.setProps({ messagesFirst: true })
    expect(wrapper.text()).toContain('计划变更')
    wrapper.unmount()
  })
  it('副计划待办卡片标明计划名称，打开时按副计划 ID 区分同号任务', async () => {
    const item = { ...one, auxiliaryId: 'extra' }
    const wrapper = render([{ ...group, auxiliaryName: '现场整改', items: [item] }])
    const card = wrapper.get('.opl-board-card')
    expect(card.text()).toContain('现场整改 · 机械设计')
    await card.trigger('click')
    expect(wrapper.emitted('openPlanTask')).toEqual([[item]])
    const plan = { id: 'extra', projectId: one.projectId, approvalStatus: 'Approved',
      tasks: [{ id: one.taskId, status: 'NotStarted', assignee: 'pm' }] } as unknown as ProjectPlan
    expect(currentPlanTodo(plan, item, 'pm')?.task.id).toBe(one.taskId)
    expect(currentPlanTodo({ ...plan, id: 'other' }, item, 'pm')).toBeUndefined()
    wrapper.unmount()
  })
  it('区分逾期、今天、临近和普通计划', () => {
    expect([-2, 0, 3, 7].map(daysLeft => planTodoStatus({ ...group, daysLeft }).statusClass))
      .toEqual(['is-alert', 'is-remind is-due-today', 'is-remind', ''])
  })
  it('变更期间定位生效版，不打开已完工、转派或其他项目的同号任务', () => {
    const task = { id: 't1', name: '生效任务', status: 'InProgress', assignee: 'PM' }
    const effective = { projectId: 'child', approvalStatus: 'Approved', tasks: [task] } as unknown as ProjectPlan
    const plan = { ...effective, tasks: [], changeDraftSource: effective }
    expect(currentPlanTodo(plan, one, 'pm')?.task.name).toBe('生效任务')
    expect(currentPlanTodo(plan, { ...one, projectId: 'wrong' }, 'pm')).toBeUndefined()
    expect(currentPlanTodo(plan, one, 'other')).toBeUndefined()
    task.status = 'Completed'
    expect(currentPlanTodo(plan, one, 'pm')).toBeUndefined()
  })
})
