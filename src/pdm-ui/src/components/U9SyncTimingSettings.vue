<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import U9SyncCalendar, { type SyncCalendar } from './U9SyncCalendar.vue'
import U9SyncAttemptHistory from './U9SyncAttemptHistory.vue'

interface Policy {
  schedule: SyncCalendar
  ordinarySchedule: SyncCalendar
  ordinaryDocumentSchedule: SyncCalendar
  completedDocumentSchedule?: SyncCalendar
  historicalDocumentSchedule: SyncCalendar
  activeProjectDays: number
  automaticStartProjectCode?: string | null
  ordinaryProjectDays: number
  recentDocumentDays: number
  ordinaryDocumentDays: number
  historicalDocumentDays: number
  recentPurchaseDays: number
  timeoutMinutes: number
  requestTimeoutSeconds: number
  retryMinutes: number
  maximumRetries: number
  progressSeconds: number
  statusWriteSeconds: number
  requestRetries: number
  requestRetryMilliseconds: number
  datesPerRequest: number
  fullCheckHours: number
  staggerMinutes: number
  trackOpenDocuments: boolean
  resume: boolean
}
const props = defineProps<{ token: string; job: string; companyId?: string }>()
const emit = defineEmits<{ saved: [policy: Policy] }>()
const policy = ref<Policy>()
const busy = ref(false)
const message = ref('')
const failed = ref(false)
let generation = 0
function cycleText(schedule: SyncCalendar) {
  if (schedule.mode !== 'Manual' && !schedule.every) return '请填写间隔'
  const at = schedule.at.slice(0, 5)
  switch (schedule.mode) {
    case 'Manual': return '仅手动'
    case 'Interval': return `每 ${schedule.every} 分钟`
    case 'Daily': return `每 ${schedule.every} 天 ${at}`
    case 'Weekly': return `每 ${schedule.every} 周 · 星期${'日一二三四五六'[schedule.weekday]} ${at}`
    case 'Monthly': return `每 ${schedule.every} 个月 · ${schedule.monthDay} 日 ${at}`
  }
}

async function load() {
  const request = ++generation
  busy.value = true
  policy.value = undefined
  message.value = ''
  try {
    const value = await requestJson<Policy>(`/api/u9-sync-policy/${props.job}`, {}, props.token)
    if (request === generation) policy.value = value
    if (request === generation) emit('saved', value)
  } catch (error) {
    if (request === generation) {
      failed.value = true
      message.value = userErrorMessage(error instanceof Error ? error.message : '同步时间设置加载失败。')
    }
  } finally {
    if (request === generation) busy.value = false
  }
}

async function save() {
  if (!policy.value || busy.value) return
  const request = generation
  busy.value = true
  try {
    const value = await requestJson<Policy>(`/api/u9-sync-policy/${props.job}`,
      { method: 'PUT', body: JSON.stringify(policy.value) }, props.token)
    if (request !== generation) return
    policy.value = value
    failed.value = false
    message.value = '同步时间设置已保存。'
    emit('saved', value)
  } catch (error) {
    if (request === generation) {
      failed.value = true
      message.value = userErrorMessage(error instanceof Error ? error.message : '同步时间设置保存失败。')
    }
  } finally {
    if (request === generation) busy.value = false
  }
}
watch(() => [props.job, props.token, props.companyId], load, { immediate: true })
</script>

<template>
  <details class="sync-time">
    <summary>同步时间策略 <small v-if="policy">· {{ job === 'procurement' ? '活跃项目 ' : '' }}{{ cycleText(policy.schedule) }}</small></summary>
    <el-alert v-if="message" :title="message" :type="failed ? 'error' : 'success'" :closable="false" />
    <form v-if="policy" class="sync-time__form" @submit.prevent="save">
      <template v-if="job === 'procurement'">
        <fieldset class="sync-time__group">
          <legend>项目范围</legend>
          <div class="sync-time__fields">
            <label>活跃项目期限（天）<el-input-number v-model="policy.activeProjectDays" :min="1" :max="36500" :precision="0" /></label>
            <label>普通项目期限（天）<el-input-number v-model="policy.ordinaryProjectDays" :min="2" :max="36500" :precision="0" /></label>
            <label class="sync-time__project-code">自动同步起始主项目号
              <el-input :model-value="policy.automaticStartProjectCode ?? ''" placeholder="例如 P702245" :maxlength="30" clearable
                @update:model-value="policy.automaticStartProjectCode = $event" />
            </label>
          </div>
          <small>按北京时间从主、子项目中最晚的发货、历史更新或签订日期起算，均未填写时取最晚建档日期。</small>
          <small>起始号计入范围。同前缀的较早主项目及其子项目暂停自动同步。超过普通期限的项目可指定补查。</small>
        </fieldset>
        <fieldset class="sync-time__group">
          <legend>项目同步</legend>
          <div class="sync-time__schedules">
            <U9SyncCalendar v-model="policy.schedule" label="活跃项目" />
            <U9SyncCalendar v-model="policy.ordinarySchedule" label="普通项目" />
          </div>
        </fieldset>
        <fieldset class="sync-time__group">
          <legend>单据复核</legend>
          <div class="sync-time__fields">
            <label>近期单据期限（天）<el-input-number v-model="policy.recentDocumentDays" :min="1" :max="36500" :precision="0" /></label>
            <label>普通单据期限（天）<el-input-number v-model="policy.ordinaryDocumentDays" :min="2" :max="36500" :precision="0" /></label>
            <label>历史单据期限（天）<el-input-number v-model="policy.historicalDocumentDays" :min="3" :max="36500" :precision="0" /></label>
            <el-checkbox v-model="policy.trackOpenDocuments">优先补查较早的未结单据</el-checkbox>
          </div>
          <div class="sync-time__schedules">
            <div class="sync-time__recent">
              <strong>近期单据 · 随项目同步</strong>
              <span>活跃项目 {{ cycleText(policy.schedule) }}</span>
              <span>普通项目 {{ cycleText(policy.ordinarySchedule) }}</span>
              <small>在上方「项目同步」分别调整间隔。</small>
            </div>
            <U9SyncCalendar v-model="policy.ordinaryDocumentSchedule" label="普通单据" />
            <U9SyncCalendar v-model="policy.historicalDocumentSchedule" label="历史单据" />
            <U9SyncCalendar v-if="policy.completedDocumentSchedule" v-model="policy.completedDocumentSchedule" label="已完成单据复核" />
          </div>
          <small v-if="policy.completedDocumentSchedule">已完成单据到期后，随对应项目下一轮同步复核。期间仍检查新增和变更，退货、冲销、重新开立或增补形成缺口时恢复跟踪。</small>
          <small>期限按单据日期计算。项目同步时，按到期的最长期限复核，包含近期单据。</small>
        </fieldset>
      </template>
      <U9SyncCalendar v-else v-model="policy.schedule" label="自动执行周期" />
      <details>
        <summary>高级时间设置</summary>
        <div class="sync-time__fields">
          <label>{{ job === 'procurement' || job === 'materials' ? '无进展超时' : '任务超时' }}（分钟）
            <el-input-number v-model="policy.timeoutMinutes" :min="1" :max="1440" :precision="0" />
          </label>
          <label>自动任务错峰（分钟）<el-input-number v-model="policy.staggerMinutes" :min="0" :max="1440" :precision="0" /></label>
          <label>单次请求超时（秒，0 为接口默认）<el-input-number v-model="policy.requestTimeoutSeconds" :min="0" :max="3600" :precision="0" /></label>
          <label>自动任务重试间隔（分钟）<el-input-number v-model="policy.retryMinutes" :min="1" :max="1440" :precision="0" /></label>
          <label>自动任务最多重试次数<el-input-number v-model="policy.maximumRetries" :min="0" :max="20" :precision="0" /></label>
          <template v-if="job === 'procurement' || job === 'purchase-cost' || job === 'purchase-analysis'">
            <label>分页请求重试次数<el-input-number v-model="policy.requestRetries" :min="0" :max="8" :precision="0" /></label>
            <label>请求首次重试等待（毫秒）<el-input-number v-model="policy.requestRetryMilliseconds" :min="50" :max="30000" :precision="0" /></label>
          </template>
          <label v-if="job === 'procurement' || job === 'purchase-analysis'">每次请求日期上限（天）
            <el-input-number v-model="policy.datesPerRequest" :min="1" :max="31" :precision="0" />
          </label>
          <label>记录写入超时（秒）<el-input-number v-model="policy.statusWriteSeconds" :min="1" :max="300" :precision="0" /></label>
          <label>进度刷新（秒）
            <el-input-number v-model="policy.progressSeconds" :min="1" :max="120" :precision="0" />
          </label>
          <label v-if="job === 'purchase-cost'">近期采购范围（天）
            <el-input-number v-model="policy.recentPurchaseDays" :min="1" :max="36500" :precision="0" />
          </label>
          <label v-if="job === 'procurement' || job === 'materials' || job === 'purchase-cost'">完整复核周期（小时）
            <el-input-number v-model="policy.fullCheckHours" :min="1" :max="8760" :precision="0" />
          </label>
          <el-checkbox v-if="job === 'procurement' || job === 'materials'" v-model="policy.resume">中断后复用已核实数据</el-checkbox>
        </div>
      </details>
      <el-button type="primary" native-type="submit" :loading="busy">保存时间策略</el-button>
    </form>
  </details>
  <U9SyncAttemptHistory :token="token" :job="job" :company-id="companyId" :refresh-seconds="policy?.progressSeconds ?? 5" />
</template>

<style scoped>
.sync-time,.sync-time__form{display:grid;gap:8px;margin-block:8px}
.sync-time summary{cursor:pointer;font-weight:600}
.sync-time__group{
  display:grid;
  gap:6px;
  min-inline-size:0;
  margin:0;
  padding:8px 12px 12px;
  border:1px solid var(--pdm-container-border,var(--pdm-border));
  border-radius:8px;
}
.sync-time__group > legend{padding-inline:4px;font-size:var(--pdm-font-size-heading);font-weight:600}
.sync-time__group > small{font-size:var(--pdm-font-size-caption);color:var(--pdm-muted)}
.sync-time__group .sync-time__fields{margin-block:0}
.sync-time__project-code{width:min(100%,200px)}
.sync-time__schedules{display:flex;flex-wrap:wrap;align-items:start;gap:10px 24px}
.sync-time__recent{display:grid;gap:4px;min-inline-size:min(100%,240px)}
.sync-time__recent small{font-size:var(--pdm-font-size-caption);color:var(--pdm-muted)}
.sync-time__schedules :deep(.sync-calendar){min-inline-size:min(100%,420px);max-inline-size:100%;border:0;padding:0}
.sync-time__schedules :deep(.sync-calendar > legend){margin-block-end:4px;padding:0;font-weight:600}
.sync-time__fields{display:flex;flex-wrap:wrap;gap:8px;align-items:end;margin-block:6px}
.sync-time__fields > label:not(.el-checkbox){display:grid;gap:4px}
.sync-time__form>.el-button{justify-self:start}
</style>
