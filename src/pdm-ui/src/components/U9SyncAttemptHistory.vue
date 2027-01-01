<script setup lang="ts">
import { ref, watch } from 'vue'
import { requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'

interface Stage { name: string; elapsedMs: number; rows: number; requests: number; bytes: number }
interface Attempt {
  id: string
  job: { lane: string }
  startedAt: string
  finishedAt?: string
  status: 'Running' | 'Succeeded' | 'Failed' | 'Interrupted'
  automatic: boolean
  retryNumber: number
  error?: string
  stages: Stage[]
}
const props = defineProps<{ token: string; job: string; companyId?: string; refreshSeconds: number }>()
const attempts = ref<Attempt[]>([])
const open = ref(false)
const loading = ref(false)
const error = ref('')
const labels = { Running: '执行中', Succeeded: '已完成', Failed: '失败', Interrupted: '已中断' }
const stagesFor = (run: Attempt) => run.stages.filter(stage => stage.elapsedMs || stage.rows || stage.requests)
const lane = (run: Attempt) => ({
  ScheduledActive: '活跃项目', ScheduledOrdinary: '普通项目', Full: '全量核对', Project: '指定项目', Manual: '手动同步',
}[run.job.lane] ?? (run.job.lane || (run.automatic ? '自动同步' : '手动同步')))
const time = (value: string) => new Date(value).toLocaleString('zh-CN', { hour12: false, timeZone: 'Asia/Shanghai' })
const duration = (ms: number) => ms < 1000 ? `${ms} 毫秒` : `${(ms / 1000).toFixed(1)} 秒`

watch(() => [open.value, props.job, props.token, props.companyId, props.refreshSeconds], (_, __, cleanup) => {
  if (!open.value) return
  const stop = new AbortController()
  let timer: ReturnType<typeof setTimeout>
  attempts.value = []
  error.value = ''
  async function refresh() {
    loading.value = true
    try {
      const list = await requestJson<Attempt[]>(`/api/u9-sync-policy/${props.job}/attempts`, { signal: stop.signal }, props.token)
      if (!stop.signal.aborted) { attempts.value = list; error.value = '' }
    } catch (reason) {
      if (!stop.signal.aborted) error.value = userErrorMessage(reason instanceof Error ? reason.message : '同步记录读取失败。')
    } finally {
      if (!stop.signal.aborted) {
        loading.value = false
        timer = setTimeout(refresh, props.refreshSeconds * 1000)
      }
    }
  }
  void refresh()
  cleanup(() => { stop.abort(); clearTimeout(timer) })
})
</script>

<template>
  <details class="sync-attempt-history" @toggle="open = ($event.target as HTMLDetailsElement).open">
    <summary>同步记录与阶段耗时</summary>
    <el-alert v-if="error" :title="error" type="error" :closable="false" />
    <p v-else-if="attempts.length === 0">{{ loading ? '正在读取同步记录' : '暂无同步记录' }}</p>
    <details v-for="run in attempts" :key="run.id" class="attempt">
      <summary>
        {{ time(run.startedAt) }} · {{ lane(run) }} · {{ labels[run.status] }}
        <span v-if="run.retryNumber"> · 第 {{ run.retryNumber }} 次重试</span>
        <span v-if="run.finishedAt"> · {{ duration(new Date(run.finishedAt).getTime() - new Date(run.startedAt).getTime()) }}</span>
      </summary>
      <p v-if="run.error">{{ run.error }}</p>
      <el-table v-if="stagesFor(run).length" :data="stagesFor(run)" row-key="name" size="small">
        <el-table-column prop="name" label="阶段" min-width="130" />
        <el-table-column label="耗时" min-width="85"><template #default="{ row }">{{ duration(row.elapsedMs) }}</template></el-table-column>
        <el-table-column label="读取或处理行数" min-width="115"><template #default="{ row }">{{ row.rows.toLocaleString() }}</template></el-table-column>
        <el-table-column prop="requests" label="请求次数" min-width="75" />
        <el-table-column label="接收量" min-width="85"><template #default="{ row }">{{ row.bytes ? `${(row.bytes / 1024).toFixed(1)} KB` : '—' }}</template></el-table-column>
      </el-table>
    </details>
  </details>
</template>

<style scoped>
.sync-attempt-history{margin-block:8px}
.sync-attempt-history>summary{font-weight:600;cursor:pointer}
.attempt{padding:5px 0;border-bottom:1px solid var(--pdm-container-border,var(--pdm-border))}
.attempt>summary{cursor:pointer}
</style>
