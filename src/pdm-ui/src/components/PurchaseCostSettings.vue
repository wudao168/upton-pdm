<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { requestJson } from '../api'
import { formatMaterialReferencePrice } from '../materialPrice'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'

interface Settings {
  rowVersion: number
  displayMultiplier: number
  u9OrganizationCode: string
  currency: string
  autoSyncEnabled: boolean
  intervalMinutes: number
  batchSize: number
  startTime: string
}
interface CostSyncStatus {
  settings: Settings
  nextRunAt?: string | null
  run?: {
    status: 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Interrupted'
    startedAt?: string | null
    completedAt?: string | null
    lastSuccessAt?: string | null
    total: number
    processed: number
    matched: number
    lastError?: string | null
  } | null
}

const props = defineProps<{ token: string; active: boolean }>()
const path = '/api/purchase-cost'
const value = ref<CostSyncStatus | null>(null)
const form = ref<Settings | null>(null)
const loading = ref(false)
const saving = ref(false)
const queuing = ref(false)
const error = ref('')
let generation = 0
const pending = computed(() => ['Queued', 'Running'].includes(value.value?.run?.status ?? ''))
const dirty = computed(() => JSON.stringify(form.value) !== JSON.stringify(value.value?.settings ?? null))
const labels = { Queued: '等待同步', Running: '同步中', Succeeded: '已完成', Failed: '同步失败', Interrupted: '已中断' } as const
const state = computed(() => value.value?.run ? labels[value.value.run.status] : '尚未同步')
const progress = computed(() => {
  const run = value.value?.run
  if (run?.status === 'Succeeded') return 100
  return run?.total ? Math.min(99, Math.floor(run.processed * 100 / run.total)) : 0
})
const formatTime = (time?: string | null) => time ? new Date(time).toLocaleString('zh-CN', { hour12: false, timeZone: 'Asia/Shanghai' }) : '—'

function receive(latest: CostSyncStatus, reset: boolean) {
  if (reset || !form.value || !dirty.value) form.value = { ...latest.settings }
  value.value = latest
}
async function load(reset = true, signal?: AbortSignal) {
  if (loading.value || saving.value || queuing.value) return
  const request = generation
  if (reset) { loading.value = true; error.value = '' }
  try {
    const latest = await requestJson<CostSyncStatus>(path + '/settings', { signal }, props.token)
    if (request === generation && !signal?.aborted && !saving.value && !queuing.value) receive(latest, reset)
  } catch (reason) {
    if (request === generation && !signal?.aborted && reset) error.value = userErrorMessage(reason instanceof Error ? reason.message : '未税成本设置加载失败，请重试。')
  } finally { if (request === generation && reset) loading.value = false }
}
async function save() {
  if (!form.value || !dirty.value || saving.value || queuing.value || loading.value) return
  const request = ++generation
  saving.value = true
  error.value = ''
  try {
    const latest = await requestJson<CostSyncStatus>(path + '/settings', {
      method: 'PUT', body: JSON.stringify({ ...form.value, startTime: form.value.startTime || '02:00:00' }),
    }, props.token)
    if (request !== generation) return
    receive(latest, true)
    ElMessage.success('未税成本设置已保存')
  } catch (reason) {
    if (request === generation) error.value = userErrorMessage(reason instanceof Error ? reason.message : '保存未完成，请刷新后重试。')
  } finally { if (request === generation) saving.value = false }
}
async function start() {
  if (pending.value || dirty.value || queuing.value || saving.value || loading.value) return
  const request = ++generation
  queuing.value = true
  error.value = ''
  try {
    const latest = await requestJson<CostSyncStatus>(path + '/synchronize', { method: 'POST' }, props.token)
    if (request !== generation) return
    receive(latest, false)
    ElMessage.success('采购价同步已排队')
  } catch (reason) {
    if (request === generation) error.value = userErrorMessage(reason instanceof Error ? reason.message : '未能发起同步，请检查设置后重试。')
  } finally { if (request === generation) queuing.value = false }
}
watch([() => props.token, () => props.active], ([token, active], [previousToken], onCleanup) => {
  if (token !== previousToken) { generation++; value.value = null; form.value = null; loading.value = false; saving.value = false; queuing.value = false }
  if (!token || !active) return
  const controller = new AbortController()
  void load(!form.value, controller.signal)
  const timer = window.setInterval(() => void load(false, controller.signal), 5000)
  onCleanup(() => { controller.abort(); window.clearInterval(timer); loading.value = false })
}, { immediate: true })
</script>

<template>
  <section class="purchase-cost-settings pdm-panel" aria-label="未税成本同步" :aria-busy="loading">
    <header class="purchase-cost-settings__bar">
      <strong>U9C 采购成本同步</strong>
      <span role="status">{{ state }}</span>
      <el-button :loading="loading" :disabled="saving || queuing" @click="load()">刷新</el-button>
      <el-button type="primary" :loading="queuing" :disabled="!value || dirty || saving || loading || pending" @click="start">立即同步</el-button>
    </header>
    <p v-if="error || value?.run?.lastError" class="purchase-cost-settings__error" role="alert">{{ error || value?.run?.lastError }}</p>
    <div v-if="pending || value?.run?.total" class="purchase-cost-settings__progress">
      <span>已处理 {{ value?.run?.processed ?? 0 }} / {{ value?.run?.total ?? 0 }} 个料号 · 取得采购价 {{ value?.run?.matched ?? 0 }} 个</span>
      <el-progress :percentage="progress" :show-text="false" aria-label="采购成本同步进度" />
    </div>
    <dl v-if="value" class="purchase-cost-settings__metrics">
      <div><dt>最近开始</dt><dd>{{ formatTime(value.run?.startedAt) }}</dd></div>
      <div><dt>最近成功</dt><dd>{{ formatTime(value.run?.lastSuccessAt) }}</dd></div>
      <div><dt>下次自动同步</dt><dd>{{ formatTime(value.nextRunAt) }}</dd></div>
    </dl>
    <el-form v-if="form" label-position="top" :disabled="saving || loading" @submit.prevent="save">
      <div class="purchase-cost-settings__grid">
        <el-form-item label="成本显示倍率"><el-input-number v-model="form.displayMultiplier" :min="0.01" :max="10000" :precision="2" :step="0.01" aria-label="成本显示倍率" /></el-form-item>
        <el-form-item label="U9C 采购组织"><el-input v-model.trim="form.u9OrganizationCode" :maxlength="50" aria-label="U9C 采购组织" /></el-form-item>
        <el-form-item label="U9C 本位币"><el-input v-model.trim="form.currency" :maxlength="3" aria-label="U9C 本位币" /></el-form-item>
        <el-form-item label="自动同步"><el-switch v-model="form.autoSyncEnabled" aria-label="自动同步" /></el-form-item>
        <el-form-item label="计划基准时间（北京时间）"><el-time-picker v-model="form.startTime" :clearable="false" format="HH:mm" value-format="HH:mm:ss" aria-label="计划基准时间" /></el-form-item>
        <el-form-item label="同步间隔（分钟）"><el-input-number v-model="form.intervalMinutes" :min="15" :max="10080" :precision="0" aria-label="同步间隔" /></el-form-item>
        <el-form-item label="每批料号数">
          <el-input-number v-model="form.batchSize" :min="1" :max="75" :precision="0" aria-label="每批料号数" />
          <small class="purchase-cost-settings__field-hint">每次向 U9C 查询的料号上限，超过后自动分批查完。</small>
        </el-form-item>
      </div>
      <p class="purchase-cost-settings__hint">原始未税单价为 100 时，当前倍率显示 {{ formatMaterialReferencePrice(100 * form.displayMultiplier) }} {{ form.currency }}。备件自动售价采用原定价规则。</p>
      <el-button type="primary" native-type="submit" :loading="saving" :disabled="!dirty || pending">保存设置</el-button>
    </el-form>
  </section>
</template>

<style scoped>
.purchase-cost-settings { padding: 12px; display: grid; gap: 12px; }
.purchase-cost-settings__bar { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; }
.purchase-cost-settings__bar strong { margin-inline-end: auto; }
.purchase-cost-settings__metrics, .purchase-cost-settings__grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(180px, 100%), 1fr)); gap: 12px; }
.purchase-cost-settings__metrics, .purchase-cost-settings__metrics dd, .purchase-cost-settings__hint, .purchase-cost-settings__error { margin: 0; }
.purchase-cost-settings__metrics dt, .purchase-cost-settings__hint { color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); }
.purchase-cost-settings__field-hint { flex-basis: 100%; margin-top: 4px; color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); line-height: 1.4; }
.purchase-cost-settings__hint { margin-bottom: 10px; }
.purchase-cost-settings__error { color: var(--el-color-danger); }
.purchase-cost-settings__progress { display: grid; gap: 6px; }
</style>
