import { defineComponent, ref } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useProjectActivityFeed } from '../src/composables/useProjectActivityFeed'
import type { ProjectActivity } from '../src/projectActivity'
const { read, notify, close } = vi.hoisted(() => ({ read: vi.fn(), notify: vi.fn(), close: vi.fn() }))
vi.mock('../src/api', () => ({ listProjectActivities: read }))
vi.mock('element-plus', () => ({ ElNotification: notify }))
let wrapper: ReturnType<typeof mount> | undefined
const now = Date.parse('2026-11-07T02:00:00Z')
function item(id: string): ProjectActivity { return { id, projectId: 'project', projectCode: 'P700017', releasePackageId: null, title: '项目计划变更已生效', content: '日期调整', createdAt: new Date(now).toISOString(), expiresAt: new Date(now + 86400000).toISOString(), important: true, kind: 'Plan', target: 'project-plan' } }
beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(now); read.mockReset(); notify.mockReset().mockReturnValue({ close }); close.mockReset(); sessionStorage.clear() })
afterEach(() => { wrapper?.unmount(); vi.useRealTimers(); vi.restoreAllMocks() })
it('polls and notifies only new important events once, keeping the initial visit quiet', async () => {
  read.mockResolvedValue([item('old')])
  const open = vi.fn()
  wrapper = mount(defineComponent({ setup() { useProjectActivityFeed(() => 'token', () => 'company:user', open); return () => null } }))
  await flushPromises()
  expect(read).toHaveBeenCalledTimes(1)
  expect(notify).not.toHaveBeenCalled()
  read.mockResolvedValue([item('new')])
  await vi.advanceTimersByTimeAsync(30000); await flushPromises()
  expect(notify).toHaveBeenCalledTimes(1)
  notify.mock.calls[0]![0].onClick()
  expect(open).toHaveBeenCalledWith(item('new'))
  await vi.advanceTimersByTimeAsync(30000); await flushPromises()
  expect(notify).toHaveBeenCalledTimes(1)
})
it('discards an in-flight response from the old company and stops polling on logout', async () => {
  const token = ref('token'), scope = ref('A')
  let resolveOld!: (items: ProjectActivity[]) => void
  read.mockReturnValueOnce(new Promise(resolve => { resolveOld = resolve })).mockResolvedValue([item('B')])
  wrapper = mount(defineComponent({ setup() { useProjectActivityFeed(() => token.value, () => scope.value, vi.fn()); return () => null } }))
  const oldRequest = read.mock.calls[0]![1] as AbortSignal
  scope.value = 'B'; await flushPromises()
  expect(oldRequest.aborted).toBe(true)
  resolveOld([item('A')]); await flushPromises()
  expect(sessionStorage.getItem('plm.project-activity.seen:B')).toBe('["B"]')
  expect(notify).not.toHaveBeenCalled()
  token.value = ''; await flushPromises()
  await vi.advanceTimersByTimeAsync(30000)
  expect(read).toHaveBeenCalledTimes(2)
})
it('recovers after a failed poll and ignores activities that expired during it', async () => {
  read.mockResolvedValue([])
  wrapper = mount(defineComponent({ setup() { useProjectActivityFeed(() => 'token', () => 'company:user', vi.fn()); return () => null } }))
  await flushPromises()
  read.mockRejectedValueOnce(new Error('network'))
  vi.spyOn(console, 'warn').mockImplementation(() => {})
  await vi.advanceTimersByTimeAsync(30000); await flushPromises()
  read.mockResolvedValue([{ ...item('expired'), expiresAt: new Date(now + 10000).toISOString() }])
  await vi.advanceTimersByTimeAsync(30000); await flushPromises()
  expect(read).toHaveBeenCalledTimes(3)
  expect(notify).not.toHaveBeenCalled()
})
