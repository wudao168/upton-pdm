import { onBeforeUnmount } from 'vue'
import { requestJson } from './api'
import type { GageSummary } from './gageStudy'

export type ProjectReport = GageSummary & { ownerId: string }
export type ProjectReportPage = { items: ProjectReport[]; more: boolean }

const pageSize = 15
const maxConcurrent = 4

// 两列共用一个可见范围和请求队列，避免一次加载整个项目树的所有报告。
export function useProjectGageReports() {
  const waiting = new Map<Element, () => void>()
  const observer = typeof IntersectionObserver === 'undefined' ? undefined : new IntersectionObserver(entries => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue
      const start = waiting.get(entry.target)
      observer?.unobserve(entry.target)
      waiting.delete(entry.target)
      start?.()
    }
  })
  onBeforeUnmount(() => observer?.disconnect())

  function whenVisible(element: Element, start: () => void) {
    if (!observer) { start(); return }
    waiting.set(element, start)
    observer.observe(element)
    return () => {
      observer.unobserve(element)
      waiting.delete(element)
    }
  }

  let active = 0
  const queue: Array<() => void> = []
  async function read(url: string, page: number, token: string, signal: AbortSignal) {
    if (active >= maxConcurrent) await new Promise<void>(resolve => queue.push(resolve))
    else active++
    try {
      if (signal.aborted) return
      return await requestJson<ProjectReportPage>(url + '?offset=' + page * pageSize, { cache: 'no-store', signal }, token)
    } finally {
      const next = queue.shift()
      if (next) next()
      else active--
    }
  }
  return { whenVisible, read }
}
