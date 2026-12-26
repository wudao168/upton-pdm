import { computed, onBeforeUnmount, ref, shallowRef, watch, type Ref } from 'vue'
import {
  controlHistoryBomJob, historyBomTargets, readHistoryBomJob, startHistoryBomJob,
  type HistoryBomJob, type HistoryBomRow, type HistoryBomSelection, type HistoryBomTarget,
} from './api'
import { userErrorMessage } from './userErrorMessage'

// 一次只保留一个状态请求。关闭界面只取消浏览器等待，后台批次仍由服务端管理。
export function useHistoryBomJobs(company: Ref<string | undefined>, props: { token: string; projectId?: string }, onUpdated: () => void) {
  const open = ref(false)
  const targets = shallowRef<HistoryBomTarget[]>([])
  const job = shallowRef<HistoryBomJob>()
  const taskIds = shallowRef(new Set<string>())
  const results = shallowRef(new Map<string, HistoryBomRow>())
  const busy = ref(false)
  const error = ref('')
  const maxBatch = ref(1)
  const batchSize = ref(1)
  const running = computed(() => !!job.value && ['queued', 'running', 'pausing'].includes(job.value.status))
  const locked = computed(() => busy.value || !!error.value || running.value || job.value?.status === 'paused')
  let pending: AbortController | undefined
  let timer: ReturnType<typeof setTimeout> | undefined
  const scope = () => ({ companyId: company.value!, projectId: props.projectId })

  function stopWaiting() {
    clearTimeout(timer)
    pending?.abort()
    pending = undefined
  }
  function clear() {
    stopWaiting()
    busy.value = false
    targets.value = []
    results.value = new Map()
    job.value = undefined
    taskIds.value = new Set()
    error.value = ''
  }
  watch([company, () => props.projectId, () => props.token], () => { open.value = false }, { flush: 'sync' })
  watch(open, value => { if (!value) clear() }, { flush: 'sync' })
  onBeforeUnmount(stopWaiting)

  function receive(data: HistoryBomJob, initial = false) {
    if (data.companyId !== company.value || (data.projectId || '') !== (props.projectId || ''))
      throw new Error('公司或项目已切换，请重新打开历史料号核对。')
    const previous = job.value
    const changed = previous?.id !== data.id
    const ids = data.projectIds ? new Set(data.projectIds) : changed ? new Set<string>() : taskIds.value
    if (data.rows || changed) {
      // 替换本任务的快照时，保留本次打开期间其他项目的核对结果。旧结果不能替代当前任务待处理的行。
      const next = new Map(results.value)
      if (changed || !data.incremental) for (const id of ids) next.delete(id)
      for (const result of data.rows ?? []) next.set(result.projectId, result)
      results.value = next
    }
    taskIds.value = ids
    job.value = data
    if (changed) batchSize.value = Math.min(maxBatch.value, data.batchSize)
    if (data.action === 'confirm' && !running.value && data.succeeded &&
        (initial || changed || previous?.status !== data.status)) onUpdated()
    if (running.value) timer = setTimeout(() => void refresh('poll'), 2000)
  }

  async function request(action: (signal: AbortSignal) => Promise<HistoryBomJob | null>, poll = false, initial = false) {
    if (!company.value || !props.token || !open.value || busy.value) return
    stopWaiting()
    if (!poll) busy.value = true
    error.value = ''
    const current = pending = new AbortController()
    try {
      const data = await action(current.signal)
      if (current.signal.aborted) return
      if (data) receive(data, initial)
      else if (!initial) throw new Error('未取得当前任务，请刷新任务状态。')
    } catch (cause) {
      if (current.signal.aborted) return
      if (cause instanceof Error && 'status' in cause && [401, 403].includes(Number(cause.status))) clear()
      error.value = cause instanceof Error ? userErrorMessage(cause.message) : '获取任务失败，请刷新任务状态。'
    } finally {
      if (pending === current) busy.value = false
    }
  }

  async function load() {
    if (!company.value || !props.token || busy.value) return
    clear()
    open.value = true
    await request(async signal => {
      const [list, state] = await Promise.all([
        historyBomTargets(company.value!, props.projectId, props.token, signal),
        readHistoryBomJob(scope(), props.token, signal),
      ])
      if (signal.aborted) return null
      if (!Number.isInteger(list.batchSize) || list.batchSize < 1) throw new Error('每批项目数无效，请重新核对。')
      maxBatch.value = batchSize.value = list.batchSize
      targets.value = list.projects
      return state.job
    }, false, true)
  }

  function start(action: HistoryBomJob['action'], projects: HistoryBomSelection[]) {
    if (locked.value || !projects.length || !batchSize.value) return
    return request(async signal => (await startHistoryBomJob(scope(), action, batchSize.value, projects, props.token, signal)).job)
  }

  function refresh(action: 'poll' | 'pause' | 'resume' | 'retry') {
    const current = job.value
    if (!current) return
    return request(async signal => {
      if (action === 'poll') return (await readHistoryBomJob(scope(), props.token, signal, current.id, current.version)).job
      return (await controlHistoryBomJob(scope(), current.id, action, props.token, signal)).job
    }, action === 'poll')
  }
  return { open, targets, job, results, taskIds, maxBatch, batchSize, busy, error, running, locked, load, start, refresh }
}
