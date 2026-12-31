<script setup lang="ts">
import { ref } from 'vue'
import { ElMessageBox } from 'element-plus'
import { PdmApiError } from '../api'
import { ElMessage } from '../statusMessage'
import { canClaimMainProject } from '../projectStaffing'
import type { MainProjectStaffingUpdate, ProjectSummary } from '../types'

const props = defineProps<{
  project: ProjectSummary
  pending: boolean
  onSave: (id: string, input: MainProjectStaffingUpdate) => Promise<ProjectSummary>
}>()
const busy = ref(false)
async function claim() {
  if (props.pending || busy.value || !canClaimMainProject(props.project)) return
  const { id, code, name } = props.project
  busy.value = true
  try {
    await ElMessageBox.confirm(`确定由本人担任「${code} · ${name}」的项目经理吗？`, '认领主项目', {
      confirmButtonText: '确认认领', cancelButtonText: '取消', closeOnClickModal: false,
    })
    if (props.pending || id !== props.project.id || !canClaimMainProject(props.project)) {
      ElMessage.warning('项目信息已变化，请刷新后重新确认。')
      return
    }
    await props.onSave(id, 'claim-self')
    ElMessage.success(`已认领主项目 ${code}。`)
  } catch (cause) {
    if (cause === 'cancel' || cause === 'close') return
    ElMessage.error(cause instanceof PdmApiError ? cause.message : '认领结果未确认，请刷新查看项目经理。')
  } finally { busy.value = false }
}
</script>

<template>
  <button type="button" class="pdm-primary-action" :aria-label="`认领主项目 ${project.code}`" :disabled="pending || busy" @click="claim">认领</button>
</template>
