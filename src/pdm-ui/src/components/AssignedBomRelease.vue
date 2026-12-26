<script setup lang="ts">
import { releaseDecisionMessage } from '../releaseApprovalFeedback'
import { onBeforeUnmount, ref, watch } from 'vue'
import { decideElectricalApproval, PdmApiError, readAssignedBomRelease, requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import type { MyApprovalTask } from '../types'
import ReleaseCenter from './ReleaseCenter.vue'
import ReleaseSurface from './ReleaseSurface.vue'

const props = defineProps<{ task: MyApprovalTask; token: string; username: string; showProjectHeading?: boolean }>()
const emit = defineEmits<{ done: [message?: string]; invalid: []; back: [] }>()
const detail = ref<Awaited<ReturnType<typeof readAssignedBomRelease>>>()
const loading = ref(false)
const saving = ref(false)
const error = ref('')
let generation = 0

function accessLost(error: unknown) {
  return error instanceof PdmApiError && [401, 403, 404, 409, 410].includes(error.status)
}

async function load() {
  const request = ++generation
  detail.value = undefined
  error.value = ''
  loading.value = true
  try {
    const current = await readAssignedBomRelease(props.task, props.token)
    if (request === generation) detail.value = current
  } catch (cause) {
    if (request !== generation) return
    if (accessLost(cause)) emit('invalid')
    else error.value = '发布审批明细读取失败，请重试。'
  } finally {
    if (request === generation) loading.value = false
  }
}

async function decide(taskId: string, decision: 'Approved' | 'Rejected', comment: string) {
  if (!detail.value || saving.value || loading.value || taskId !== props.task.id) return
  const { path, version } = detail.value
  const request = generation
  error.value = ''
  saving.value = true
  try {
    if (props.task.electricalApproval) await decideElectricalApproval(taskId, decision, comment, props.token)
    else await requestJson<void>(`${path}/decision`, { method: 'POST', body: JSON.stringify({ version, approve: decision === 'Approved', comment }) }, props.token)
    if (request === generation) emit('done', releaseDecisionMessage(props.task, decision))
  } catch (cause) {
    if (request !== generation) return
    if (accessLost(cause)) emit('invalid')
    else if (cause instanceof PdmApiError && [400, 422].includes(cause.status)) error.value = userErrorMessage(cause.message)
    else {
      detail.value = undefined
      error.value = '尚未确认审批结果。请重新读取发布单，再核对当前审批状态。'
    }
  } finally {
    if (request === generation) saving.value = false
  }
}

watch(() => [props.task.id, props.token], () => { saving.value = false; void load() }, { immediate: true })
onBeforeUnmount(() => { generation++ })
defineExpose({ canLeave: () => !saving.value })
</script>

<template>
  <ReleaseSurface inline :model-value="true" title="项目发布审批" :busy="saving" class="assigned-release" aria-label="项目发布审批" :aria-busy="loading || saving">
    <template #tabs>
      <div class="assigned-release__heading">
        <strong v-if="showProjectHeading">{{ task.projectCode }} · {{ task.projectName }} · 发布</strong>
        <strong v-else>{{ task.releasePackageNumber }}</strong>
        <button type="button" class="pdm-secondary-action" :disabled="saving" @click="$emit('back')">返回待办</button>
      </div>
    </template>
    <p v-if="loading" role="status">正在读取发布审批明细…</p>
    <p v-if="error" class="pdm-inline-error" role="alert">{{ error }} <button v-if="!detail" type="button" class="pdm-secondary-action" @click="load">重试</button></p>
    <ReleaseCenter v-if="detail" :release-package="detail.release" :previous-version-items="detail.removedItems"
      :username="username" :pending="saving" :progress="0" error="" :can-manage="false" :can-decide="false"
      :assigned-approval-task-id="task.id" :initiator-name="task.initiatorName" :token="token" @decide="decide" />
    <details v-if="detail?.release.confirmedRemovedBomItemIds?.length">
      <summary>本次确认移除 {{ detail.release.confirmedRemovedBomItemIds.length }} 个实例</summary>
      <ul v-if="detail.removedItems.length"><li v-for="item in detail.removedItems" :key="item.id">{{ item.drawingNumber }} {{ item.name }}</li></ul>
    </details>
  </ReleaseSurface>
</template>

<style scoped>
.assigned-release {height:100%;box-sizing:border-box;padding:8px}
.assigned-release__heading {display:flex;gap:10px;align-items:center;flex-wrap:wrap}
</style>
