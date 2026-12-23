import type { ReleasePackageSummary } from './types'
import { userErrorMessage } from './userErrorMessage'
import { requiresReleasePreview } from './releasePreviewState'

export function releaseFailureMessage(error?: string | null): string {
  const message = error?.trim() ?? ''
  const phase = /^失败环节：([^。]+)。(.*)$/s.exec(message)
  if (phase) return `${phase[1]}失败：${releaseFailureMessage(phase[2])}`
  if (message.startsWith('逐项转图结果：')) {
    const reasons = new Map<string, number>()
    for (const line of message.split(/\r?\n/).slice(1)) {
      if (!line.trim()) continue
      const separator = line.indexOf('：')
      const reason = userErrorMessage(line.slice(separator < 0 ? 0 : separator + 1).trim())
      reasons.set(reason, (reasons.get(reason) ?? 0) + 1)
    }
    if (reasons.size) {
      const summary = [...reasons].slice(0, 2).map(([reason, count]) => `${count} 项：${reason}`).join('；')
      return summary + (reasons.size > 2 ? '；另有其他原因。' : '。') + '逐张结果见图纸转出列表。'
    }
  }
  if (/80080005|CO_E_SERVER_EXEC_FAILURE/i.test(message)) {
    return '转图服务器无法启动 SolidWorks（错误码 80080005）。请管理员检查转图服务器上的 SolidWorks 启动状态，恢复后重试。'
  }
  if (/800706BA|RPC.*(unavailable|不可用)/i.test(message)) {
    return '转图服务器与 SolidWorks 的连接已中断（错误码 800706BA）。请检查转图电脑上的 SolidWorks 状态，恢复后重试。'
  }
  if (/Deadlock found when trying to get lock/i.test(message)) {
    return '数据库事务发生死锁，本次发布被中止。请稍后重试；如反复出现，请联系管理员排查。'
  }
  if (/Out of sort memory/i.test(message)) {
    return '数据库读取发布数据时排序内存不足，本次发布未完成。可退回草稿处理，或联系管理员核对数据库后重试。'
  }
  if (/Command Timeout expired|query.*timed out/i.test(message)) {
    return '数据库执行超时，本次发布未完成。请管理员核对发布记录和数据库负载后重试。'
  }
  return message ? userErrorMessage(message) : '服务端未返回失败原因，请打开发布单查看详情。'
}

export function releasePublishingMessage(release: ReleasePackageSummary): string {
  if (release.state !== '发布中') return ''
  if (release.executionPhase && !['WaitingForServer', 'Failed'].includes(release.previewState ?? ''))
    return `当前环节：${release.executionPhase}。`
  if (!requiresReleasePreview(release)) return '当前状态：后台正在生成BOM发布资料。'
  const phase = release.previewState === 'Failed' ? '图纸转换失败，自动重试已暂停。恢复转图服务器后请重试转图，无需重新审批。'
    : release.previewState === 'WaitingForServer' ? '当前环节：等待转图服务器恢复或空闲，不消耗失败次数。'
    : release.previewState === 'Pending' ? '当前环节：等待图纸转换。'
    : release.previewState === 'Running' ? '当前环节：图纸转换中，正在生成正式图纸及发布资料。'
      : '当前状态：后台发布处理中，服务端尚未返回具体环节。'
  const error = release.previewError?.trim()
  return error ? `${phase}最近一次转图错误：${releaseFailureMessage(error)}` : phase
}
