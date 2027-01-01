<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { PdmApiError, requestJson, startPurchaseCollection } from '../api'
import type { PurchaseCollectionActivity } from '../purchaseAnalysis'

const props = defineProps<{ token: string; configured: boolean; settingsBusy: boolean }>()
const activity = ref<PurchaseCollectionActivity>()
const reading = ref(false)
const starting = ref(false)
const statusError = ref('')
const startError = ref('')
const status = computed(() => activity.value?.status)
const running = computed(() => activity.value?.running === true)
const result = computed(() => {
  if (!status.value) return '—'
  if (status.value.error) return '失败'
  return status.value.lastSuccess ? '成功' : '尚未采集'
})
const lastCompleted = computed(() => status.value?.error ? status.value.lastAttempt : status.value?.lastSuccess)
const snapshotRange = computed(() => status.value?.from && status.value.through ? `${status.value.from} 至 ${status.value.through}` : '—')
const formatTime = (value?: string | null) =>
  value ? new Date(value).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false }) : '—'

let controller: AbortController
let timer: ReturnType<typeof setTimeout> | undefined
watch(() => props.token, (token, _, onCleanup) => {
  controller = new AbortController()
  const session = controller
  activity.value = undefined
  statusError.value = ''
  startError.value = ''
  starting.value = false
  reading.value = false
  onCleanup(() => { session.abort(); clearTimeout(timer) })
  if (token) void refresh()
}, { immediate: true })

async function refresh() {
  if (reading.value) return
  const { signal } = controller
  clearTimeout(timer)
  reading.value = true
  statusError.value = ''
  let retry = false
  try {
    const value = await requestJson<PurchaseCollectionActivity>('/api/purchase-analysis/status', { signal }, props.token)
    if (!signal.aborted) activity.value = value
  } catch (error) {
    if (signal.aborted) return
    statusError.value = '采购采集状态读取失败，请刷新重试。'
    if (error instanceof PdmApiError && [401, 403].includes(error.status)) activity.value = undefined
    retry = true
  } finally {
    if (!signal.aborted) {
      reading.value = false
      if (running.value) timer = setTimeout(() => void refresh(), retry ? 10000 : 5000)
    }
  }
}

async function start() {
  const previous = activity.value
  if (!previous?.canSynchronize || !props.configured || props.settingsBusy || reading.value || starting.value || running.value) return
  const { signal } = controller
  starting.value = true
  startError.value = ''
  try {
    await startPurchaseCollection(props.token, signal)
    if (signal.aborted) return
    activity.value = { ...previous, running: true }
    await refresh()
  } catch (error) {
    if (signal.aborted) return
    startError.value = error instanceof PdmApiError && /[\u3400-\u9fff]/.test(error.message)
      ? error.message : '采购采集启动失败，请检查连接后重试。'
    await refresh()
  } finally {
    if (!signal.aborted) starting.value = false
  }
}
</script>

<template>
  <section class="purchase-collection-activity" aria-label="采购采集状态">
    <div class="purchase-collection-activity__actions">
      <button v-if="activity?.canSynchronize" type="button" class="pdm-primary-action" data-pdm-primary
        :disabled="!configured || settingsBusy || reading || starting || running"
        :title="configured ? '按已保存的采集设置执行' : '请先保存采集组织编码'"
        @click="start">{{ starting || running ? '采集中…' : '立即采集' }}</button>
      <button type="button" class="pdm-secondary-action" :disabled="reading || starting" @click="refresh">刷新状态</button>
      <span v-if="running" class="pdm-muted" role="status">采购采集正在后台执行</span>
    </div>
    <dl class="purchase-collection-activity__summary" aria-live="polite">
      <div><dt>最近采集时间</dt><dd>{{ formatTime(lastCompleted) }}</dd></div>
      <div><dt>下次预计采集</dt><dd>{{ formatTime(activity?.nextRunAt) }}</dd></div>
      <div><dt>最近结果</dt><dd>{{ result }}</dd></div>
      <div v-if="status?.error && status.lastSuccess"><dt>最近成功时间</dt><dd>{{ formatTime(status.lastSuccess) }}</dd></div>
      <div><dt>有效采购快照</dt><dd>{{ status?.lastSuccess ? `${status.sourceCount.toLocaleString('zh-CN')} 条 · ${snapshotRange}` : '—' }}</dd></div>
    </dl>
    <el-alert v-if="statusError || startError" :title="statusError || startError" type="error" :closable="false" show-icon />
    <el-alert v-if="status?.error" :title="status.error" type="error" :closable="false" show-icon />
    <el-alert v-else-if="status?.lastSuccess && status.sourceCount === 0"
      title="采集成功但未读取到采购明细，请核对U9C组织、历史范围和订单状态。" type="warning" :closable="false" show-icon />
  </section>
</template>

<style scoped>
.purchase-collection-activity { display: grid; gap: 12px; margin-top: 18px; }
.purchase-collection-activity__actions { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.purchase-collection-activity__summary { display: flex; flex-wrap: wrap; gap: 12px 24px; margin: 0; }
.purchase-collection-activity__summary div { display: grid; gap: 4px; }
.purchase-collection-activity__summary dt { color: var(--pdm-muted); }
.purchase-collection-activity__summary dd { margin: 0; font-variant-numeric: tabular-nums; }
</style>
