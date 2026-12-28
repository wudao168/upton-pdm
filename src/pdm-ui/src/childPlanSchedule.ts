import { requestJson } from './api'
import type { ProjectPlan } from './types'

export interface ChildPlanDateEdit {
  projectId: string
  expectedRowVersion: number
  startDate?: string
  tasks?: { taskId: string; plannedStart: string; plannedFinish: string }[]
}

export interface BatchEditChildPlanDatesInput {
  expectedRootRowVersion: number
  projects: ChildPlanDateEdit[]
}

interface ScheduleDifference {
  originalStart: string
  originalFinish: string
  plannedStart: string
  plannedFinish: string
}

export interface ChildPlanDatePreview extends ScheduleDifference {
  projectId: string
  projectCode: string
  tasks: (ScheduleDifference & { taskId: string; name: string })[]
}

export function previewChildPlanDates(projectId: string, input: BatchEditChildPlanDatesInput, token: string) {
  return requestJson<ChildPlanDatePreview[]>(`/api/projects/${projectId}/plan/child-schedules/preview`,
    { method: 'POST', body: JSON.stringify(input) }, token)
}

export function saveChildPlanDates(projectId: string, input: BatchEditChildPlanDatesInput, token: string) {
  return requestJson<ProjectPlan[]>(`/api/projects/${projectId}/plan/child-schedules`,
    { method: 'PUT', body: JSON.stringify(input) }, token)
}
