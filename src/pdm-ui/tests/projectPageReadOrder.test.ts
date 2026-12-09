import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { afterEach, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import { usePdmWorkspace } from '../src/composables/usePdmWorkspace'
import type { AuditEntry, DrawingReviewCandidate, DrawingReviewPackage } from '../src/types'

async function createWorkspace() {
  let workspace!: ReturnType<typeof usePdmWorkspace>
  await renderToString(createSSRApp({ setup() {
    workspace = usePdmWorkspace()
    return () => h('div')
  } }))
  workspace.project.value = { ...workspace.project.value, id: 'a', canReadContent: true }
  return workspace
}

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(done => { resolve = done })
  return { promise, resolve }
}

function projectAuditResult(projectId: string, status = 200, entryId = projectId): api.ProjectRecordAuditResult {
  const entry: AuditEntry = { id: entryId, occurredAt: '2026-12-03T01:00:00Z', actor: '测试人员', action: 'project.update', entityType: 'Project', entityId: projectId, detail: '' }
  return { projectId, status, entries: status === 200 ? [entry] : [] }
}

afterEach(() => vi.restoreAllMocks())

it('切换项目后只显示新项目的审核单和候选图档', async () => {
  const workspace = await createWorkspace()
  const first = deferred<DrawingReviewPackage[]>()
  vi.spyOn(api, 'listDrawingReviews').mockImplementation(id => id === 'a' ? first.promise : Promise.resolve([{ id }] as DrawingReviewPackage[]))
  vi.spyOn(api, 'listDrawingReviewCandidates').mockImplementation(async id => [{ candidateId: id }] as DrawingReviewCandidate[])
  const earlier = workspace.refreshDrawingReviews()
  workspace.project.value = { ...workspace.project.value, id: 'b' }
  await workspace.refreshDrawingReviews()
  first.resolve([{ id: 'a' }] as DrawingReviewPackage[])
  await earlier
  expect(workspace.drawingReviews.value.map(item => item.id)).toEqual(['b'])
  expect(workspace.drawingReviewCandidates.value.map(item => item.candidateId)).toEqual(['b'])
  workspace.closeProject()
  expect(workspace.drawingReviewCandidates.value).toEqual([])
})

it('切换后先到的新项目记录不会被旧项目的慢回包覆盖', async () => {
  const workspace = await createWorkspace()
  const first = deferred<api.ProjectRecordAuditResult[]>()
  const read = vi.spyOn(api, 'readProjectRecordAudits').mockImplementation(id => id === 'a' ? first.promise : Promise.resolve([projectAuditResult(id)]))
  const earlier = workspace.loadProjectAuditEntries()
  workspace.project.value = { ...workspace.project.value, id: 'b' }
  await workspace.loadProjectAuditEntries()
  first.resolve([projectAuditResult('a')])
  await earlier
  expect(read).toHaveBeenNthCalledWith(1, 'a', ['a'], expect.any(String))
  expect(read).toHaveBeenNthCalledWith(2, 'b', ['b'], expect.any(String))
  expect(workspace.projectAuditEntries.value.map(item => item.projectId)).toEqual(['b'])
  expect(workspace.projectAuditProjects.value.map(item => item.id)).toEqual(['b'])
})

it('项目记录请求中断时反馈读取失败，恢复后可重新读取', async () => {
  const workspace = await createWorkspace()
  vi.spyOn(api, 'readProjectRecordAudits')
    .mockResolvedValueOnce([projectAuditResult('a', 503)])
    .mockResolvedValue([projectAuditResult('a', 200, 'ok')])
  await expect(workspace.loadProjectAuditEntries()).rejects.toThrow(/记录.*重试/)
  expect(workspace.projectAuditError.value).toContain('重试')
  await workspace.loadProjectAuditEntries()
  expect(workspace.projectAuditEntries.value.map(item => item.id)).toEqual(['ok'])
  expect(workspace.projectAuditError.value).toBe('')
})

it('使用本次导航刚读到的审核单，手动刷新仍回读清单和候选', async () => {
  const workspace = await createWorkspace()
  workspace.drawingReviews.value = [{ id: 'loaded', projectId: 'a' }] as DrawingReviewPackage[]
  const list = vi.spyOn(api, 'listDrawingReviews').mockResolvedValue([{ id: 'updated', projectId: 'a' }] as DrawingReviewPackage[])
  const candidates = vi.spyOn(api, 'listDrawingReviewCandidates').mockResolvedValue([])
  await workspace.refreshDrawingReviews(true)
  expect(list).not.toHaveBeenCalled()
  expect(workspace.drawingReviews.value[0]?.id).toBe('loaded')
  await workspace.refreshDrawingReviews()
  expect(list).toHaveBeenCalledTimes(1)
  expect(candidates).toHaveBeenCalledTimes(2)
  expect(workspace.drawingReviews.value[0]?.id).toBe('updated')
})

it('旧项目操作的回执不会把审核单或候选写入切换后的项目', async () => {
  const workspace = await createWorkspace()
  const write = deferred<DrawingReviewPackage>()
  vi.spyOn(api, 'withdrawDrawingReview').mockReturnValue(write.promise)
  const candidates = vi.spyOn(api, 'listDrawingReviewCandidates').mockResolvedValue([])
  const previous = workspace.withdrawDrawingReview('review-a', '退回测试')
  workspace.project.value = { ...workspace.project.value, id: 'b' }
  write.resolve({ id: 'review-a', projectId: 'a' } as DrawingReviewPackage)
  await previous
  expect(workspace.drawingReviews.value).toEqual([])
  expect(candidates).not.toHaveBeenCalled()
})

it('同项目审核操作成功后回读候选并保留其他审核单', async () => {
  const workspace = await createWorkspace()
  workspace.drawingReviews.value = [{ id: 'keep', projectId: 'a' }] as DrawingReviewPackage[]
  vi.spyOn(api, 'withdrawDrawingReview').mockResolvedValue({ id: 'review-a', projectId: 'a' } as DrawingReviewPackage)
  vi.spyOn(api, 'listDrawingReviewCandidates').mockResolvedValue([{ candidateId: 'candidate-a' }] as DrawingReviewCandidate[])
  await workspace.withdrawDrawingReview('review-a', '退回测试')
  expect(workspace.drawingReviews.value.map(item => item.id)).toEqual(['review-a', 'keep'])
  expect(workspace.drawingReviewCandidates.value[0]?.candidateId).toBe('candidate-a')
})

it('部分子项目中断时保留成功结果，重试后补齐；明确无权的子项目按授权范围显示', async () => {
  const workspace = await createWorkspace()
  const parent = workspace.project.value
  workspace.projects.value = [parent, { ...parent, id: 'child', parentProjectId: parent.id }]
  let childStatus = 503
  const read = vi.spyOn(api, 'readProjectRecordAudits').mockImplementation(async (_id, ids) =>
    ids.map(id => projectAuditResult(id, id === 'child' ? childStatus : 200)))
  await expect(workspace.loadProjectAuditEntries()).rejects.toThrow(/重试/)
  expect(workspace.projectAuditEntries.value.map(item => item.projectId)).toEqual(['a'])
  childStatus = 200
  await workspace.loadProjectAuditEntries('retry')
  expect(read).toHaveBeenLastCalledWith('a', ['child'], expect.any(String))
  expect(workspace.projectAuditEntries.value.map(item => item.projectId)).toEqual(['a', 'child'])
  childStatus = 403
  await workspace.loadProjectAuditEntries()
  expect(workspace.projectAuditEntries.value.map(item => item.projectId)).toEqual(['a'])
  expect(workspace.projectAuditError.value).toBe('')
  workspace.project.value = workspace.projects.value[1]!
  await expect(workspace.loadProjectAuditEntries()).rejects.toThrow(/没有查看此项目记录的权限/)
})
