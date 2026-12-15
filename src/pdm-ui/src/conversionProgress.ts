import type { ReleasePreviewItemResult } from './types'
import { releaseFailureMessage } from './releaseFailureMessage'

export interface Dispatch {
  id: string
  started: string
  finished?: string | null
  server: string
  documents: string[]
  message: string
  stage?: string
  events?: { at: string; stage: string }[]
  errors?: Record<string, string>
  durationMs?: Record<string, number>
  progress?: Record<string, string>
}

export interface ConversionProgress {
  id: string
  projectId: string
  number: string
  submitterName?: string
  previewState: string
  previewUpdatedAt?: string
  previewAttempts: number
  maxAttempts: number
  nextAttempt?: string
  waitingSince?: string
  canRetry: boolean
  reason?: string
  entries: Dispatch[]
}

export function duration(ms?: number) {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return '—'
  if (ms < 1000) return '<1 秒'
  const s = Math.floor(ms / 1000)
  return (s >= 3600 ? Math.floor(s / 3600) + ' 小时 ' : '') +
    (s >= 60 ? Math.floor(s / 60) % 60 + ' 分 ' : '') + s % 60 + ' 秒'
}

export function conversionRows(items: ReleasePreviewItemResult[], info: ConversionProgress) {
  const attempts = new Map<string, Dispatch[]>()
  for (const entry of info.entries) {
    for (const id of entry.documents) {
      if (!attempts.has(id)) attempts.set(id, [])
      attempts.get(id)!.push(entry)
    }
  }
  return items.map(item => {
    const id = item.documentId
    const history = attempts.get(id) ?? []
    const latest = history[0]
    const running = info.previewState === 'Running'
    const active = running && latest && !latest.finished && latest === info.entries[0]
    const live = active ? latest.progress?.[id] : undefined
    const skipped = item.error?.includes('没有随本次发布转为正式版本')
    const error = latest?.errors?.[id]
    const state = item.succeeded ? '已交付' : skipped ? '未随包发布' :
      live === '处理中' ? '转换中' : live === '成功' ? '待回传' : live === '失败' ? '转换异常' :
      live === '待处理' ? '待处理' : active ? '待主机确认' :
      info.previewState === 'WaitingForServer' ? '等待主机' : info.nextAttempt ? '待重试' :
      info.previewState === 'Pending' ? '排队中' : running && !error ? '待确认' :
      info.previewState === 'Failed' || error ? '失败' : '待核对'
    const reason = item.succeeded ? '' : skipped ? item.error : state === '失败' || state === '待核对' ?
      item.error || error || info.reason : live === '失败' ? '等待主机回传详细原因' : error
    return { item, history, latest, state, elapsed: latest?.durationMs?.[id],
      message: reason ? releaseFailureMessage(reason) : '' }
  })
}

// 仅使用本轮同格式已处理样本，估算剩余转换工时，不含排队、回传、校验及归档。
export function remainingWork(rows: ReturnType<typeof conversionRows>) {
  let total = 0
  for (const format of ['Pdf', 'Step']) {
    const current = rows.filter(r => r.item.format === format && !r.latest?.finished)
    const left = current.filter(r => ['转换中', '待处理'].includes(r.state)).length
    if (!left) continue
    const samples = current.filter(r => r.state === '待回传' && (r.elapsed ?? 0) > 0)
    if (samples.length < 3) return undefined
    total += samples.reduce((sum, r) => sum + r.elapsed!, 0) * left / samples.length
  }
  return total || undefined
}
