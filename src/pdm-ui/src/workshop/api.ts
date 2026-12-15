import { PdmApiError, requestJson } from '../api'
import type { WorkshopBoard, WorkshopPlan } from './types'

const url = '/api/workshop-layout'
const timeout = 30000
export type WorkshopCommand =
  | { plan: WorkshopPlan }
  | { projectId: string; all: boolean; cells: string[]; date: string }
  | { projectId: string; cells: string[]; startDate: string; expectedReleaseDate: string | null; color: string; remark: string; replaceCells?: string[] }
  | { undo: true }

export const readWorkshop = (token: string, date: string, signal: AbortSignal) =>
  requestJson<WorkshopBoard>(url + (date ? '?date=' + encodeURIComponent(date) : ''), { signal }, token, timeout, '读取场地超时，请稍后刷新。')

export function writeWorkshop(token: string, version: number, command: WorkshopCommand) {
  const path = 'plan' in command ? 'plan' : 'all' in command ? 'release' : 'undo' in command ? 'undo' : 'allocations'
  return requestJson<{ version: number }>(url + '/' + path, {
    method: path === 'plan' ? 'PUT' : 'POST',
    body: JSON.stringify('undo' in command ? { version } : { version, ...command }),
  }, token, timeout, '未收到场地保存回执，请刷新后核对最新记录。')
}

export function workshopError(error: unknown) {
  if (error instanceof PdmApiError && error.status < 500 && /[\u4e00-\u9fff]/.test(error.message)) return error.message
  return '场地操作未能完成，请刷新核对最新布局，仍有问题请联系管理员。'
}
