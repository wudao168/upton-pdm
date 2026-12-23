<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { PdmApiError, readProjectWorkControl, setProjectWorkControl } from '../api'
import { ElMessage } from '../statusMessage'
import type { ProjectPlanStage, ProjectWorkControl } from '../types'

const props = defineProps<{ projectId: string; token: string }>()
const control = ref<ProjectWorkControl>()
const action = ref<'Paused' | 'Cancelled' | 'Terminated' | 'Restore' | ''>('')
const reason = ref('')
const notifyGroup = ref(false)
const loading = ref(false)
const saving = ref(false)
const error = ref('')
let request: AbortController | undefined
let active = true
const locked = computed(() => ['Cancelled', 'Terminated'].includes(control.value?.effectiveStage ?? ''))
const closing = computed(() => action.value === 'Cancelled' || action.value === 'Terminated')
const canSave = computed(() => control.value && !loading.value && !saving.value && !locked.value && action.value && reason.value.trim())
const labels: Partial<Record<ProjectPlanStage, string>> = { Paused: '已暂停', Cancelled: '已取消', Terminated: '已终止' }
function label(stage?: ProjectPlanStage | null) {
  return stage ? labels[stage] ?? '正常执行' : '正常执行'
}

async function load() {
  request?.abort()
  const controller = new AbortController()
  request = controller
  loading.value = true
  error.value = ''
  try {
    control.value = await readProjectWorkControl(props.projectId, props.token, controller.signal)
  } catch (cause) {
    if (!controller.signal.aborted) error.value = cause instanceof PdmApiError ? cause.message : '读取项目执行状态失败，请重试。'
  } finally {
    if (!controller.signal.aborted) loading.value = false
  }
}

async function save() {
  if (!canSave.value || !control.value || !action.value) return
  const stage = action.value === 'Restore' ? null : action.value
  error.value = ''
  saving.value = true
  try {
    const result = await setProjectWorkControl(props.projectId, {
      stage, reason: reason.value.trim(), notifyGroup: notifyGroup.value, expectedRowVersion: control.value.impact.rowVersion,
    }, props.token)
    if (!active) return
    control.value = result
    action.value = ''
    reason.value = ''
    notifyGroup.value = false
    window.dispatchEvent(new CustomEvent('pdm-project-work-control-updated', { detail: props.projectId }))
    ElMessage.success('项目执行状态已保存')
  } catch (cause) {
    if (!active) return
    if (cause instanceof PdmApiError && cause.status === 409) {
      action.value = ''
      await load()
    }
    if (!error.value) error.value = cause instanceof PdmApiError ? cause.message : '项目执行状态保存失败，请重试。'
  } finally {
    saving.value = false
  }
}

onMounted(load)
onBeforeUnmount(() => { active = false; request?.abort() })
</script>

<template>
  <section class="pdm-project-settings__section work-control" aria-label="项目执行状态">
    <p v-if="loading" role="status">正在核对项目执行状态和影响范围…</p>
    <p v-if="error" role="alert">{{ error }}</p>
    <button v-if="error && !control && !loading" type="button" class="pdm-secondary-action" @click="load">重试</button>
    <template v-if="control">
      <div class="work-control__status">
        <strong>{{ label(control.effectiveStage) }}</strong>
        <span v-if="control.effectiveStage && control.effectiveStage !== control.stage">沿用主项目状态</span>
        <span v-if="control.reason">本项目最近调整原因：{{ control.reason }}</span>
      </div>
      <p v-if="control.notice" role="status">{{ control.notice }}</p>
      <div class="pdm-table-scroll">
        <table class="pdm-data-table">
          <thead><tr><th>项目</th><th>执行状态</th><th>计划任务</th><th>OPL</th><th>发布审批</th><th>记录待办</th></tr></thead>
          <tbody><tr v-for="item in control.impact.projects" :key="item.id">
            <td>{{ item.code }} · {{ item.name }}</td><td>{{ label(item.currentStop) }}</td>
            <td>{{ item.planTasks }}</td><td>{{ item.oplTasks }}</td><td>{{ item.approvalTasks }}</td><td>{{ item.recordTasks }}</td>
          </tr></tbody>
        </table>
      </div>
      <p v-if="control.impact.restrictedProjectCount">另有 {{ control.impact.restrictedProjectCount }} 个子项目属于操作范围，明细按项目权限显示。</p>
      <form v-if="!locked" class="work-control__form" @submit.prevent="save">
        <label>操作
          <el-select v-model="action" aria-label="项目状态操作" placeholder="请选择操作" :disabled="saving">
            <el-option v-if="control.stage === 'Paused'" label="恢复" value="Restore" />
            <el-option v-else label="暂停" value="Paused" />
            <el-option label="取消" value="Cancelled" />
            <el-option label="终止" value="Terminated" />
          </el-select>
        </label>
        <p v-if="action === 'Restore'">恢复前请核对责任人和排期。单独停办的子项目保留自身状态。</p>
        <p v-else-if="closing">项目待办结束，审批中的发布单撤回。已下发的采购单和生产工单请由对应负责人处置。</p>
        <p v-else-if="action === 'Paused'">暂停期间保留未完成事项、责任人和审批节点，停止办理和推送。</p>
        <label>原因<el-input v-model="reason" aria-label="状态调整原因" type="textarea" :rows="3" maxlength="300" :disabled="saving" /></label>
        <el-checkbox v-model="notifyGroup" :disabled="saving">同步知会已绑定的钉钉项目群</el-checkbox>
        <button type="submit" :class="closing ? 'pdm-danger-action' : 'pdm-primary-action'" :data-pdm-primary="closing ? undefined : ''" :disabled="!canSave">{{ saving ? '正在保存…' : '确认调整' }}</button>
      </form>
    </template>
  </section>
</template>

<style scoped>
.work-control,.work-control__form{display:grid;gap:12px}
.work-control__status{display:flex;align-items:baseline;flex-wrap:wrap;gap:8px}
.work-control__form label{display:grid;gap:6px}
.work-control__form :deep(.el-select){width:min(100%, 240px)}
.work-control__form button{justify-self:start}
.work-control .pdm-table-scroll{max-height:280px}
.work-control .pdm-data-table{min-width:520px}
</style>
