import { describe, expect, it } from 'vitest'
import { boardCards, matchesWork, type TaskCenterRow } from '../src/taskBoard'
import { inboxCounts, projectTaskInbox } from '../src/taskInbox'
import type { MaterialCodeApplication, MyApprovalTask, UserNotification } from '../src/types'

function planRows(counts: number[], singleProject = false) {
  return counts.flatMap((count, group) => Array.from({ length: count }, (_, i): TaskCenterRow => {
    const key = group + '-' + i
    return {
      key, kind: 'todo', title: '任务' + key, status: '逾期', content: '', statusClass: '', createdAt: '2026-12-20',
      planTodo: { projectCode: 'P' + key, rootCode: singleProject ? 'P1' : 'P' + group,
        stage: '阶段' + group, daysLeft: -1, dueDate: '2026-12-25', taskName: '任务' + key, updatedAt: '2026-12-20',
        items: [{ projectCode: '子项目' + key, projectId: key, taskId: key }] },
    }
  }))
}

describe('待办统一分类', () => {
  it('多个主项目的 82 组计划保留全部明细，搜索包含折叠的子项目号', () => {
    const rows = planRows([19, 18, 17, 14, 14])
    const cards = boardCards(rows)
    expect(cards.map(c => c.bundle?.length)).toEqual([19, 18, 17, 14, 14])
    expect(cards.flatMap(c => c.bundle ?? c)).toHaveLength(82)
    expect(rows.filter(r => matchesWork(r, '子项目4-13'))).toHaveLength(1)
  })

  it('单一项目的 55 组计划按 7 个阶段收拢，小量计划直接展示', () => {
    const rows = planRows([12, 12, 9, 9, 9, 3, 1], true)
    expect(boardCards(rows)).toHaveLength(7)
    expect(boardCards(rows.slice(0, 6))).toHaveLength(6)
    for (const row of rows) row.planTodo!.rootCode = null
    expect(boardCards(rows)).toHaveLength(55)
  })

  it('同一申请兼岗重复下发只算一次，公共代批不计本人，已读不清除待处理', () => {
    const task = { id: 'step', assignedKind: 'material', releasePackageId: 'request', projectId: 'p' } as MyApprovalTask
    const todo = { id: 'one', category: 'ProjectTodo', sourceKey: 'project-todo:x', workKind: 'todo', readAt: '2026-12-25' } as UserNotification
    const inbox = projectTaskInbox({
      tasks: [task, task, { ...task, id: 'replace', releasePackageId: 'other', canDecide: false }],
      materialCodeTasks: [{ id: 'request' } as MaterialCodeApplication],
      notifications: [todo, todo, { ...todo, id: 'done', resolvedAt: '2026-12-26' }],
    })
    expect(inboxCounts(inbox, 0, 42)).toEqual({ all: 44, plan: 42, approval: 1, action: 1 })
    expect(inbox.substitutes).toHaveLength(1)
    expect(inbox.individualMaterials).toHaveLength(0)
  })

  it('料号审批按项目和节点区分，混合看板优先给每类留出一张卡', () => {
    const plans = planRows([8, 9])
    const items = Array.from({ length: 10 }, (_, i): TaskCenterRow => ({
      key: 'approval-' + i, kind: 'approval', status: '待审批', statusClass: '', title: '料号', content: '', createdAt: '2026-12-25',
      approval: { assignedKind: 'material', id: String(i), stepName: i < 8 ? '初审' : '复审', projectId: 'p', projectCode: 'P1' } as MyApprovalTask,
    }))
    const action: TaskCenterRow = { ...items[0], key: 'x', approval: undefined, kind: 'exception' }
    const cards = boardCards([...plans, ...items, action])
    expect(cards.slice(0,3).map(c => c.kind)).toEqual(['approval','exception','todo'])
    expect(cards.filter(c => c.approval).map(c => c.bundle?.length)).toEqual([8, 2])
    expect(cards.flatMap(c => c.bundle ?? c)).toHaveLength(28)
  })
  it('把大量归档、转图异常和编辑申请各自收拢，单项仍然可搜到', () => {
    const rows = ['ReleaseDeliveryResult', 'ReleasePreviewResult', 'EditLockRequested'].flatMap((category, k) =>
      Array.from({ length: [19, 4, 6][k] }, (_, i): TaskCenterRow => ({
        key: category + i, kind: k === 2 ? 'handoff' : 'exception', title: '需处理',
        content: 'RP-' + k + '-' + i, createdAt: '2026-12-24', status: '待处理', statusClass: '',
        notification: { category, id: category + i, content: 'RP-' + k + '-' + i } as UserNotification,
      })))
    const cards = boardCards(rows)
    expect(cards.map(c => c.bundle?.length).sort((a, b) => a! - b!)).toEqual([4, 6, 19])
    expect(cards.flatMap(c => c.bundle ?? c)).toHaveLength(29)
    const found = boardCards(rows.filter(r => matchesWork(r, 'rp-0-18')))
    expect(found[0].key).toBe('ReleaseDeliveryResult18')
    expect(found[0].bundle).toBeUndefined()
  })

})
