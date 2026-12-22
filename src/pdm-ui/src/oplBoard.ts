import type { OplRow } from './projectOpl'
export const oplStates = ['待处理', '处理中', '待确认', '已完成', '已作废'] as const
export const oplBoardStates = oplStates.filter(status => status !== '待确认')

/** 历史待确认仍是未完成事项，合并到看板处理中列。 */
export const oplBoardState = (status: string) => status === '待确认' ? '处理中' : status

/** 看板只放行服务端已有权限，确认完成继续走专用接口。 */
export function canMoveOpl(row: OplRow, target: string): boolean {
  if (!(oplBoardStates as readonly string[]).includes(target) || target === oplBoardState(row.issue.status)) return false
  if (target === '已完成') return row.canComplete && !['已完成', '已作废'].includes(row.issue.status)
  return row.canEdit
}
